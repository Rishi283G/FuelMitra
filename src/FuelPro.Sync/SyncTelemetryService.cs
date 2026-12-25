using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Sync.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace FuelPro.Sync;

public enum SyncTelemetryStatus
{
    Unknown = 0,
    Recent = 1,
    Delayed = 2,
    Stale = 3
}

public sealed record SyncTelemetrySnapshot(
    string StationId,
    string MachineId,
    string InstallationId,
    string DeviceRole,
    DateTimeOffset? LastHeartbeatAtUtc,
    DateTimeOffset? LastSuccessfulSyncAtUtc,
    DateTimeOffset? LastSuccessfulPushAtUtc,
    DateTimeOffset? LastSuccessfulPullAtUtc,
    int PendingChangeCount,
    int NeedsReviewCount,
    string DesktopVersion,
    SyncTelemetryStatus SyncStatus,
    string? LastErrorCode,
    DateTimeOffset? LastErrorAtUtc,
    DateTimeOffset TelemetryReportedAtUtc);

public sealed record SyncTelemetryReportOptions(
    TimeSpan? DelayedThreshold = null,
    TimeSpan? StaleThreshold = null,
    DateTimeOffset? ExplicitLastHeartbeatAtUtc = null,
    DateTimeOffset? ExplicitLastPushAtUtc = null,
    DateTimeOffset? ExplicitLastPullAtUtc = null,
    string? LastErrorCode = null,
    DateTimeOffset? LastErrorAtUtc = null,
    string? DesktopVersionOverride = null);

public interface ISyncTelemetryService
{
    Task<Result<SyncTelemetrySnapshot>> BuildSnapshotAsync(
        SyncTelemetryReportOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<Result<SyncTelemetrySnapshot>> ReportTelemetryAsync(
        SyncTelemetryReportOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure status evaluator matching the PostgreSQL compute_station_sync_status contract.
/// Connectivity heartbeats (StationDevices.LastSeen) MUST NOT be passed or used as sync proof.
/// </summary>
public static class SyncTelemetryStatusEvaluator
{
    public static readonly TimeSpan DefaultDelayedThreshold = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultStaleThreshold = TimeSpan.FromHours(3);
    public static readonly DateTime BaselinePlaceholderSyncUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static SyncTelemetryStatus Evaluate(
        DateTimeOffset? lastSuccessfulSyncAtUtc,
        DateTimeOffset? lastSuccessfulPushAtUtc,
        DateTimeOffset? lastSuccessfulPullAtUtc,
        DateTimeOffset referenceNowUtc,
        TimeSpan? delayedThreshold = null,
        TimeSpan? staleThreshold = null)
    {
        var delayed = delayedThreshold.HasValue && delayedThreshold.Value > TimeSpan.Zero
            ? delayedThreshold.Value
            : DefaultDelayedThreshold;
        var stale = staleThreshold.HasValue && staleThreshold.Value > delayed
            ? staleThreshold.Value
            : (DefaultStaleThreshold > delayed ? DefaultStaleThreshold : delayed.Add(TimeSpan.FromMinutes(1)));

        DateTimeOffset? latestConfirmed = null;
        foreach (var candidate in new[] { lastSuccessfulSyncAtUtc, lastSuccessfulPushAtUtc, lastSuccessfulPullAtUtc })
        {
            if (!candidate.HasValue) continue;
            var utc = candidate.Value.ToUniversalTime();
            if (utc <= BaselinePlaceholderSyncUtc) continue;
            if (!latestConfirmed.HasValue || utc > latestConfirmed.Value)
            {
                latestConfirmed = utc;
            }
        }

        if (!latestConfirmed.HasValue)
            return SyncTelemetryStatus.Unknown;

        var age = referenceNowUtc.ToUniversalTime() - latestConfirmed.Value;
        if (age <= delayed)
            return SyncTelemetryStatus.Recent;
        if (age <= stale)
            return SyncTelemetryStatus.Delayed;
        return SyncTelemetryStatus.Stale;
    }
}

/// <summary>
/// Standalone, opt-in cloud telemetry service (Phase 6 / ISS-11).
/// Reads local SQLite synchronization state read-only and submits signed telemetry
/// to station-device-admin ('report_sync_telemetry'). Deliberately isolated from
/// SyncEngine.RunSyncCycleAsync until Desktop integration is separately approved.
/// </summary>
public sealed class SyncTelemetryService : ISyncTelemetryService
{
    public const string EdgeFunctionName = StationPairingService.EdgeFunctionName;
    public const string TelemetryActionName = "report_sync_telemetry";
    public const string LastPushMetaKey = "Sync.LastPushTime";
    public const string LastPullMetaKey = "Sync.LastPullTime";
    public const string LastSyncMetaKey = "Sync.LastSyncTime";

    private static readonly Regex UnsafeErrorSegmentRegex = new(
        @"(eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|https?://\S+|Bearer\s+\S+|apikey[=:]\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly SyncConfigService _configService;
    private readonly IServiceProvider _serviceProvider;
    private readonly SupabaseHttpClient? _supabaseHttpClient;
    private readonly HttpClient? _fallbackHttpClient;
    private readonly IOperatorSessionService? _operatorSessionService;
    private readonly Func<DateTimeOffset> _utcClock;
    private readonly ILogger _logger = Log.ForContext<SyncTelemetryService>();

    public SyncTelemetryService(
        SyncConfigService configService,
        IServiceProvider serviceProvider,
        SupabaseHttpClient? supabaseHttpClient = null,
        HttpClient? fallbackHttpClient = null,
        IOperatorSessionService? operatorSessionService = null,
        Func<DateTimeOffset>? utcClock = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _supabaseHttpClient = supabaseHttpClient;
        _fallbackHttpClient = fallbackHttpClient;
        _operatorSessionService = operatorSessionService ?? configService.OperatorSessionService;
        _utcClock = utcClock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<Result<SyncTelemetrySnapshot>> BuildSnapshotAsync(
        SyncTelemetryReportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
            var stationId = StationIdNormalizer.Normalize(settings.StationId);
            var machineId = (settings.MachineId ?? string.Empty).Trim();
            var installationId = (settings.InstallationId ?? string.Empty).Trim();
            var deviceRole = NormalizeDeviceRole(settings.ComputerRole);

            if (string.IsNullOrWhiteSpace(stationId))
                return Result<SyncTelemetrySnapshot>.Fail("StationId is not configured for sync telemetry.");
            if (string.IsNullOrWhiteSpace(machineId))
                return Result<SyncTelemetrySnapshot>.Fail("MachineId is not configured for sync telemetry.");

            var nowUtc = _utcClock().ToUniversalTime();

            DateTimeOffset? lastSyncAtUtc = null;
            DateTimeOffset? lastPushAtUtc = options?.ExplicitLastPushAtUtc?.ToUniversalTime();
            DateTimeOffset? lastPullAtUtc = options?.ExplicitLastPullAtUtc?.ToUniversalTime();
            int pendingCount = 0;
            int needsReviewCount = 0;

            using (var scope = _serviceProvider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

                var metaKeys = new[] { LastSyncMetaKey, LastPushMetaKey, LastPullMetaKey };
                var metaRows = await db.AppMeta
                    .AsNoTracking()
                    .Where(m => metaKeys.Contains(m.Key))
                    .ToDictionaryAsync(m => m.Key, m => m.Value ?? string.Empty, cancellationToken)
                    .ConfigureAwait(false);

                if (metaRows.TryGetValue(LastSyncMetaKey, out var rawLastSync))
                {
                    lastSyncAtUtc = ParseConfirmedUtcTimestamp(rawLastSync);
                }

                if (!lastPushAtUtc.HasValue && metaRows.TryGetValue(LastPushMetaKey, out var rawLastPush))
                {
                    lastPushAtUtc = ParseConfirmedUtcTimestamp(rawLastPush);
                }

                if (!lastPullAtUtc.HasValue && metaRows.TryGetValue(LastPullMetaKey, out var rawLastPull))
                {
                    lastPullAtUtc = ParseConfirmedUtcTimestamp(rawLastPull);
                }

                var pendingTableNames = await db.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => !l.IsSynced && !l.NeedsReview)
                    .Select(l => l.TableName)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                pendingCount = pendingTableNames.Count(t => SyncEngine.SyncedTables.Contains(t));

                var reviewTableNames = await db.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => !l.IsSynced && l.NeedsReview)
                    .Select(l => l.TableName)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                needsReviewCount = reviewTableNames.Count(t => SyncEngine.SyncedTables.Contains(t));
            }

            if (lastPushAtUtc.HasValue && lastPushAtUtc.Value <= SyncTelemetryStatusEvaluator.BaselinePlaceholderSyncUtc)
                lastPushAtUtc = null;
            if (lastPullAtUtc.HasValue && lastPullAtUtc.Value <= SyncTelemetryStatusEvaluator.BaselinePlaceholderSyncUtc)
                lastPullAtUtc = null;

            // Keep aggregate LastSuccessfulSyncAtUtc aligned with any confirmed push/pull without inventing timestamps on untouched installs.
            lastSyncAtUtc = MaxTimestamp(lastSyncAtUtc, lastPushAtUtc, lastPullAtUtc);

            var status = SyncTelemetryStatusEvaluator.Evaluate(
                lastSyncAtUtc,
                lastPushAtUtc,
                lastPullAtUtc,
                nowUtc,
                options?.DelayedThreshold,
                options?.StaleThreshold);

            var safeErrorCode = SanitizeErrorCode(options?.LastErrorCode);
            DateTimeOffset? errorAtUtc = safeErrorCode != null
                ? (options?.LastErrorAtUtc?.ToUniversalTime() ?? nowUtc)
                : null;

            var snapshot = new SyncTelemetrySnapshot(
                StationId: stationId,
                MachineId: machineId,
                InstallationId: installationId,
                DeviceRole: deviceRole,
                LastHeartbeatAtUtc: options?.ExplicitLastHeartbeatAtUtc?.ToUniversalTime(),
                LastSuccessfulSyncAtUtc: lastSyncAtUtc,
                LastSuccessfulPushAtUtc: lastPushAtUtc,
                LastSuccessfulPullAtUtc: lastPullAtUtc,
                PendingChangeCount: pendingCount,
                NeedsReviewCount: needsReviewCount,
                DesktopVersion: ResolveDesktopVersion(options?.DesktopVersionOverride),
                SyncStatus: status,
                LastErrorCode: safeErrorCode,
                LastErrorAtUtc: errorAtUtc,
                TelemetryReportedAtUtc: nowUtc);

            return Result<SyncTelemetrySnapshot>.Ok(snapshot);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to build sync telemetry snapshot cleanly.");
            return Result<SyncTelemetrySnapshot>.Fail($"TELEMETRY_BUILD_FAILED: {SanitizeErrorCode(ex.GetType().Name) ?? "ERROR"}");
        }
    }

    public async Task<Result<SyncTelemetrySnapshot>> ReportTelemetryAsync(
        SyncTelemetryReportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
            if (settings.IsDeviceRevoked)
                return Result<SyncTelemetrySnapshot>.Fail("DEVICE_REVOKED: Revoked devices cannot publish telemetry.");
            if (settings.RequiresReRegistration)
                return Result<SyncTelemetrySnapshot>.Fail("RE_REGISTRATION_REQUIRED: Re-registration is required before publishing telemetry.");
            if (string.IsNullOrWhiteSpace(settings.SupabaseUrl) || string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
                return Result<SyncTelemetrySnapshot>.Fail("CLOUD_NOT_CONFIGURED: Supabase URL or anon API key is missing.");
            if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(settings.SupabaseApiKey))
                return Result<SyncTelemetrySnapshot>.Fail("FORBIDDEN_KEY: Privileged service_role keys are not permitted.");

            var buildResult = await BuildSnapshotAsync(options, cancellationToken).ConfigureAwait(false);
            if (!buildResult.Success || buildResult.Data == null)
                return buildResult;

            var snapshot = buildResult.Data;
            var payload = new JObject
            {
                ["action"] = TelemetryActionName,
                ["station_id"] = snapshot.StationId,
                ["machine_id"] = snapshot.MachineId,
                ["installation_id"] = string.IsNullOrWhiteSpace(snapshot.InstallationId) ? null : snapshot.InstallationId,
                ["device_role"] = snapshot.DeviceRole,
                ["last_heartbeat_at"] = snapshot.LastHeartbeatAtUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["last_successful_sync_at"] = snapshot.LastSuccessfulSyncAtUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["last_successful_push_at"] = snapshot.LastSuccessfulPushAtUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["last_successful_pull_at"] = snapshot.LastSuccessfulPullAtUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["pending_change_count"] = snapshot.PendingChangeCount,
                ["needs_review_count"] = snapshot.NeedsReviewCount,
                ["desktop_version"] = snapshot.DesktopVersion,
                ["sync_status"] = snapshot.SyncStatus.ToString(),
                ["last_error_code"] = snapshot.LastErrorCode,
                ["last_error_at"] = snapshot.LastErrorAtUtc?.ToString("O", CultureInfo.InvariantCulture)
            };

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _supabaseHttpClient,
                _fallbackHttpClient,
                _configService.IdentityProvider,
                _operatorSessionService ?? _configService.OperatorSessionService,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                EdgeFunctionName,
                TelemetryActionName,
                snapshot.StationId,
                snapshot.MachineId,
                payload.ToString(Formatting.None),
                preferDeveloperJwt: false,
                includeDeviceSignature: true).ConfigureAwait(false);

            var respText = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var errCode = ExtractSafeEdgeErrorCode(respText, (int)resp.StatusCode);
                _logger.Warning("Telemetry endpoint returned HTTP {StatusCode} ({Code}). Business sync unaffected.", (int)resp.StatusCode, errCode);
                return Result<SyncTelemetrySnapshot>.Fail($"TELEMETRY_REJECTED_{errCode}");
            }

            return Result<SyncTelemetrySnapshot>.Ok(snapshot);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Non-blocking sync telemetry delivery failed cleanly.");
            return Result<SyncTelemetrySnapshot>.Fail($"TELEMETRY_TRANSPORT_FAILED: {SanitizeErrorCode(ex.GetType().Name) ?? "ERROR"}");
        }
    }

    public static string? SanitizeErrorCode(string? rawError)
    {
        if (string.IsNullOrWhiteSpace(rawError)) return null;
        var scrubbed = UnsafeErrorSegmentRegex.Replace(rawError.Trim(), "REDACTED");
        var normalized = Regex.Replace(scrubbed, @"[^A-Za-z0-9_.:-]+", "_").Trim('_');
        if (string.IsNullOrEmpty(normalized)) return null;
        return normalized.Length <= 80 ? normalized : normalized[..80];
    }

    public static string ResolveDesktopVersion(string? overrideVersion = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideVersion))
        {
            var clean = Regex.Replace(overrideVersion.Trim(), @"[^0-9A-Za-z._+-]", "");
            if (!string.IsNullOrEmpty(clean))
                return clean.Length <= 40 ? clean : clean[..40];
        }

        var uiAsm = AppDomain.CurrentDomain
            .GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "FuelPro.UI", StringComparison.OrdinalIgnoreCase));
        var candidate = ReadVersionFromAssembly(uiAsm) ?? ReadVersionFromAssembly(Assembly.GetEntryAssembly());
        if (!string.IsNullOrWhiteSpace(candidate) && candidate != "1.0.0.0" && candidate != "1.0.0")
        {
            return candidate;
        }

        return typeof(SyncTelemetryService).Assembly.GetName().Version?.ToString() ?? "unknown";
    }

    private static string? ReadVersionFromAssembly(Assembly? assembly)
    {
        if (assembly == null) return null;
        var name = assembly.GetName().Name ?? string.Empty;
        if (name.Contains("testhost", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("xunit", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("vstest", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            var clean = (plusIdx >= 0 ? infoVer[..plusIdx] : infoVer).Trim();
            if (!string.IsNullOrWhiteSpace(clean))
                return clean.Length <= 40 ? clean : clean[..40];
        }

        var ver = assembly.GetName().Version?.ToString();
        return string.IsNullOrWhiteSpace(ver) ? null : ver;
    }

    private static string NormalizeDeviceRole(string? role) =>
        (role ?? string.Empty).Trim() switch
        {
            "Primary" => "Primary",
            "Tertiary" => "Tertiary",
            _ => "Secondary"
        };

    private static DateTimeOffset? ParseConfirmedUtcTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            return null;
        if (dt == default) return null;

        var utcDt = dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
        };
        var dto = new DateTimeOffset(utcDt, TimeSpan.Zero);
        return dto <= SyncTelemetryStatusEvaluator.BaselinePlaceholderSyncUtc ? null : dto;
    }

    private static DateTimeOffset? MaxTimestamp(params DateTimeOffset?[] values)
    {
        DateTimeOffset? max = null;
        foreach (var v in values)
        {
            if (!v.HasValue) continue;
            if (!max.HasValue || v.Value > max.Value) max = v.Value;
        }
        return max;
    }

    private static string ExtractSafeEdgeErrorCode(string responseBody, int statusCode)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                var obj = JObject.Parse(responseBody);
                var code = obj["code"]?.ToString();
                var clean = SanitizeErrorCode(code);
                if (!string.IsNullOrWhiteSpace(clean)) return clean!;
            }
        }
        catch
        {
        }
        return $"HTTP_{statusCode}";
    }
}
