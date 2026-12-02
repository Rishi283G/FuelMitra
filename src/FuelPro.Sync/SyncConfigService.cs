using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using FuelPro.Data;
using FuelPro.Core.Models;
using FuelPro.Sync.Security;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Serilog;

namespace FuelPro.Sync;

public sealed record ValidatedApprovalAudit(
    Guid SubmissionId,
    int DsmEntryId,
    string ApprovedBy,
    DateTime ApprovedAt);

public class SyncConfigService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IInstallationIdentityProvider _identityProvider;
    private readonly ILogger _logger = Log.ForContext<SyncConfigService>();
    private readonly object _settingsCacheLock = new();
    private (long Epoch, string Fingerprint, SyncSettings Settings)? _cachedSettings;

    public event Action<SyncSettings>? SettingsChanged;

    public SyncConfigService(IServiceProvider serviceProvider)
        : this(serviceProvider, serviceProvider.GetService<IInstallationIdentityProvider>())
    {
    }

    public SyncConfigService(IServiceProvider serviceProvider, IInstallationIdentityProvider? identityProvider)
    {
        _serviceProvider = serviceProvider;
        _identityProvider = identityProvider ?? CreateDefaultIdentityProvider();
    }

    private static IInstallationIdentityProvider CreateDefaultIdentityProvider()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("FUELPRO_ENV"), "TEST", StringComparison.OrdinalIgnoreCase))
        {
            var testDir = Path.Combine(Path.GetTempPath(), "PyroSyncTestIdentities", Guid.NewGuid().ToString("N"));
            return new InstallationIdentityProvider(testDir, () => new InstallationEnvironmentSnapshot(
                "TEST-MACHINE-GUID",
                Environment.UserName,
                Environment.MachineName ?? "TEST-HOST",
                testDir,
                HasPriorLocalHistory: true));
        }

        return new InstallationIdentityProvider();
    }

    private FuelProDbContext CreateDbContext() => _serviceProvider.GetRequiredService<FuelProDbContext>();

    public virtual async Task<Dictionary<Guid, ValidatedApprovalAudit>> GetValidatedApprovedAuditsAsync()
    {
        using var context = CreateDbContext();
        return await ValidateApprovalAuditsAsync(context, _logger);
    }

    public static async Task<Dictionary<Guid, ValidatedApprovalAudit>> ValidateApprovalAuditsAsync(
        FuelProDbContext context,
        ILogger? logger = null)
    {
        var log = logger ?? Log.ForContext<SyncConfigService>();
        var result = new Dictionary<Guid, ValidatedApprovalAudit>();

        var audits = await context.DsmApprovalAudits
            .AsNoTracking()
            .OrderByDescending(a => a.ApprovedAt)
            .ThenByDescending(a => a.DsmApprovalAuditId)
            .ToListAsync();

        if (audits.Count == 0)
            return result;

        var existingEntryIds = new HashSet<int>(
            await context.DsmEntries
                .AsNoTracking()
                .Select(e => e.DsmEntryId)
                .ToListAsync());

        foreach (var audit in audits)
        {
            if (audit.SubmissionId == Guid.Empty)
            {
                log.Warning("Ignoring invalid DsmApprovalAudit {AuditId}: empty SubmissionId.", audit.DsmApprovalAuditId);
                continue;
            }

            if (string.IsNullOrWhiteSpace(audit.ApprovedBy) || audit.ApprovedAt == default)
            {
                log.Warning(
                    "Ignoring incomplete DsmApprovalAudit {AuditId} for SubmissionId {SubId}: missing ApprovedBy ('{ApprovedBy}') or ApprovedAt ({ApprovedAt}).",
                    audit.DsmApprovalAuditId, audit.SubmissionId, audit.ApprovedBy, audit.ApprovedAt);
                continue;
            }

            if (string.IsNullOrWhiteSpace(audit.ApprovedDataJson))
            {
                log.Warning(
                    "Ignoring incomplete DsmApprovalAudit {AuditId} for SubmissionId {SubId}: ApprovedDataJson is empty.",
                    audit.DsmApprovalAuditId, audit.SubmissionId);
                continue;
            }

            int entryId = 0;
            try
            {
                var obj = JObject.Parse(audit.ApprovedDataJson);
                var tok = obj["DsmEntryId"] ?? obj["dsmEntryId"];
                if (tok != null && tok.Type != JTokenType.Null)
                {
                    entryId = tok.Value<int>();
                }
            }
            catch (Exception ex)
            {
                log.Warning(
                    ex,
                    "Ignoring invalid DsmApprovalAudit {AuditId} for SubmissionId {SubId}: failed to parse ApprovedDataJson.",
                    audit.DsmApprovalAuditId, audit.SubmissionId);
                continue;
            }

            if (entryId <= 0)
            {
                log.Warning(
                    "Ignoring incomplete DsmApprovalAudit {AuditId} for SubmissionId {SubId}: missing positive DsmEntryId in ApprovedDataJson ({Json}).",
                    audit.DsmApprovalAuditId, audit.SubmissionId, audit.ApprovedDataJson);
                continue;
            }

            if (!existingEntryIds.Contains(entryId))
            {
                log.Warning(
                    "Ignoring orphaned DsmApprovalAudit {AuditId} for SubmissionId {SubId}: referenced DsmEntryId {EntryId} does not exist in local DsmEntries.",
                    audit.DsmApprovalAuditId, audit.SubmissionId, entryId);
                continue;
            }

            if (!result.ContainsKey(audit.SubmissionId))
            {
                result[audit.SubmissionId] = new ValidatedApprovalAudit(
                    audit.SubmissionId,
                    entryId,
                    audit.ApprovedBy.Trim(),
                    audit.ApprovedAt);
            }
        }

        return result;
    }

    public virtual async Task<HashSet<Guid>> GetApprovedSubmissionIdsAsync()
    {
        var validated = await GetValidatedApprovedAuditsAsync();
        return new HashSet<Guid>(validated.Keys);
    }

    public async Task<SyncSettings> GetSettingsAsync()
    {
        using var context = CreateDbContext();

        var metaRows = await context.AppMeta
            .AsNoTracking()
            .Where(m => m.Key.StartsWith("Sync."))
            .OrderBy(m => m.Key)
            .ToListAsync()
            .ConfigureAwait(false);

        var metaDict = new Dictionary<string, string>(StringComparer.Ordinal);
        var fpBuilder = new System.Text.StringBuilder();
        foreach (var row in metaRows)
        {
            var val = row.Value ?? string.Empty;
            metaDict[row.Key] = val;
            fpBuilder.Append(row.Key).Append('=').Append(val).Append('\n');
        }

        var currentEpoch = FuelProDbContext.CurrentSyncMetadataEpoch;
        var fingerprint = fpBuilder.ToString();

        if (metaDict.TryGetValue("Sync.StationId", out var cachedStation) && !string.IsNullOrEmpty(cachedStation))
        {
            lock (_settingsCacheLock)
            {
                if (_cachedSettings is { } cached
                    && cached.Epoch == currentEpoch
                    && string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return cached.Settings.Clone();
                }
            }
        }

        string GetFromDict(string key, string defaultValue)
            => metaDict.TryGetValue(key, out var v) && v != null ? v : defaultValue;

        var url = GetFromDict("Sync.SupabaseUrl", "");
        var apiKeyRaw = GetFromDict("Sync.SupabaseApiKey", "");
        var serviceRoleKeyRaw = GetFromDict("Sync.SupabaseServiceRoleKey", "");
        var apiKey = Security.WindowsDpapiProtection.Unprotect(apiKeyRaw);
        var serviceRoleKey = Security.WindowsDpapiProtection.Unprotect(serviceRoleKeyRaw);
        var stationId = GetFromDict("Sync.StationId", "");
        var machineId = GetFromDict("Sync.MachineId", "");
        var dbInstallId = GetFromDict("Sync.InstallationId", "");
        var dbBinding = GetFromDict("Sync.InstallationBinding", "");
        var isEnabledStr = GetFromDict("Sync.IsEnabled", "false");
        var multiComputerStr = GetFromDict("Sync.MultiComputerEnabled", "false");
        var lastSyncStr = GetFromDict("Sync.LastSyncTime", "");
        var lastPullStr = GetFromDict("Sync.LastPullTime", "");
        var isRevokedStr = GetFromDict("Sync.IsDeviceRevoked", "false");
        var revocationReason = GetFromDict("Sync.DeviceRevocationReason", "");
        var requiresReRegStr = GetFromDict("Sync.RequiresReRegistration", "false");

        bool hasEncryptedApiKey = apiKeyRaw.StartsWith("dpapi:", StringComparison.OrdinalIgnoreCase);
        bool dpapiDecryptionSucceeded = !hasEncryptedApiKey || !string.IsNullOrEmpty(apiKey);

        bool metaUpdated = false;
        if (string.IsNullOrEmpty(stationId))
        {
            // Auto-generate a unique StationId if not configured yet
            stationId = "pump-" + Guid.NewGuid().ToString("n").Substring(0, 12);
            await SetMetaValueAsync(context, "Sync.StationId", stationId).ConfigureAwait(false);
            await context.SaveChangesAsync().ConfigureAwait(false);
            metaDict["Sync.StationId"] = stationId;
            metaUpdated = true;
        }

        var identityResolution = _identityProvider.ResolveOrBindIdentity(
            machineId,
            dbInstallId,
            dbBinding,
            hasEncryptedApiKey,
            dpapiDecryptionSucceeded);

        var originalDbMachineId = machineId;
        machineId = identityResolution.EffectiveMachineId;

        if (identityResolution.ShouldPersistDbBinding || !string.Equals(originalDbMachineId, machineId, StringComparison.Ordinal))
        {
            await SetMetaValueAsync(context, "Sync.MachineId", machineId).ConfigureAwait(false);
            await SetMetaValueAsync(context, "Sync.InstallationId", identityResolution.InstallationId).ConfigureAwait(false);
            await SetMetaValueAsync(context, "Sync.InstallationBinding", identityResolution.BindingDigest).ConfigureAwait(false);
            metaDict["Sync.MachineId"] = machineId;
            metaDict["Sync.InstallationId"] = identityResolution.InstallationId;
            metaDict["Sync.InstallationBinding"] = identityResolution.BindingDigest;
            metaUpdated = true;
        }

        // Only reset synchronization watermarks/revocation when DB copy or ambiguous identity is detected.
        // Preserve all business records, SyncIdMappings, SupabaseUrl, StationId, and untouched metadata.
        if (identityResolution.WasCloneDetected || identityResolution.OwnershipAmbiguous)
        {
            await SetMetaValueAsync(context, "Sync.LastSyncTime", "").ConfigureAwait(false);
            await SetMetaValueAsync(context, "Sync.LastPullTime", "").ConfigureAwait(false);
            await SetMetaValueAsync(context, "Sync.IsDeviceRevoked", "false").ConfigureAwait(false);
            await SetMetaValueAsync(context, "Sync.DeviceRevocationReason", "").ConfigureAwait(false);
            await SetMetaValueAsync(context, "Sync.RequiresReRegistration", "true").ConfigureAwait(false);
            lastSyncStr = "";
            lastPullStr = "";
            isRevokedStr = "false";
            revocationReason = "";
            requiresReRegStr = "true";
            metaDict["Sync.LastSyncTime"] = "";
            metaDict["Sync.LastPullTime"] = "";
            metaDict["Sync.IsDeviceRevoked"] = "false";
            metaDict["Sync.DeviceRevocationReason"] = "";
            metaDict["Sync.RequiresReRegistration"] = "true";
            metaUpdated = true;
        }

        if (metaUpdated)
        {
            await context.SaveChangesAsync().ConfigureAwait(false);
            FuelProDbContext.InvalidateSyncMetadataCache();
            currentEpoch = FuelProDbContext.CurrentSyncMetadataEpoch;
            var updatedFp = new System.Text.StringBuilder();
            foreach (var kv in metaDict.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                updatedFp.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            }
            fingerprint = updatedFp.ToString();
        }

        bool.TryParse(isEnabledStr, out var isEnabled);
        bool.TryParse(multiComputerStr, out var multiComputerEnabled);
        bool.TryParse(isRevokedStr, out var isRevoked);
        bool.TryParse(requiresReRegStr, out var requiresReRegistration);
        DateTime.TryParse(lastSyncStr, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var lastSync);
        DateTime.TryParse(lastPullStr, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var lastPull);

        var effectiveLastSync = lastSync == default ? new DateTime(2026, 1, 1) : lastSync;
        var effectiveLastPull = lastPull == default ? effectiveLastSync : lastPull;

        // Fail safely: if identity is ambiguous or cloned/undecryptable, require controlled verification before syncing
        if (identityResolution.RequiresReRegistration || (hasEncryptedApiKey && !dpapiDecryptionSucceeded))
        {
            requiresReRegistration = true;
            isEnabled = false;
        }

        var resolved = new SyncSettings
        {
            SupabaseUrl = url,
            SupabaseApiKey = apiKey,
            SupabaseServiceRoleKey = serviceRoleKey,
            StationId = stationId,
            MachineId = machineId,
            SyncEnabled = isEnabled,
            MultiComputerEnabled = multiComputerEnabled,
            IsDeviceRevoked = isRevoked,
            DeviceRevocationReason = string.IsNullOrWhiteSpace(revocationReason) ? null : revocationReason,
            RequiresReRegistration = requiresReRegistration,
            IdentityDiagnostic = identityResolution.DiagnosticReason,
            LastSyncTime = effectiveLastSync,
            LastPullTime = effectiveLastPull
        };

        lock (_settingsCacheLock)
        {
            _cachedSettings = (currentEpoch, fingerprint, resolved.Clone());
        }

        return resolved;
    }

    public async Task SetDeviceRevocationAsync(bool isRevoked, string? reason = null)
    {
        using var context = CreateDbContext();
        await SetMetaValueAsync(context, "Sync.IsDeviceRevoked", isRevoked.ToString()).ConfigureAwait(false);
        await SetMetaValueAsync(context, "Sync.DeviceRevocationReason", reason ?? "").ConfigureAwait(false);
        await context.SaveChangesAsync().ConfigureAwait(false);
        InvalidateCache();
    }

    public static void ApplyAdminSyncSettings(
        SyncSettings existing,
        string supabaseUrl,
        string supabaseApiKey,
        string stationId,
        string machineId,
        bool syncEnabled,
        bool multiComputerEnabled,
        DateTime engineLastSyncTime)
    {
        ArgumentNullException.ThrowIfNull(existing);
        existing.SupabaseUrl = (supabaseUrl ?? string.Empty).Trim();
        existing.SupabaseApiKey = (supabaseApiKey ?? string.Empty).Trim();
        existing.StationId = (stationId ?? string.Empty).Trim();
        existing.MachineId = (machineId ?? string.Empty).Trim();
        existing.SyncEnabled = syncEnabled;
        existing.MultiComputerEnabled = multiComputerEnabled;
        existing.RequiresReRegistration = false;
        existing.IdentityDiagnostic = null;
        if (engineLastSyncTime != default)
        {
            existing.LastSyncTime = engineLastSyncTime;
        }
    }

    public static void ApplyDeveloperCloudSettings(
        SyncSettings existing,
        string supabaseUrl,
        string supabaseApiKey,
        string supabaseServiceRoleKey,
        string stationId,
        string machineId,
        bool syncEnabled,
        DateTime engineLastSyncTime)
    {
        ArgumentNullException.ThrowIfNull(existing);
        existing.SupabaseUrl = (supabaseUrl ?? string.Empty).Trim();
        existing.SupabaseApiKey = (supabaseApiKey ?? string.Empty).Trim();
        existing.SupabaseServiceRoleKey = (supabaseServiceRoleKey ?? string.Empty).Trim();
        existing.StationId = (stationId ?? string.Empty).Trim();
        existing.MachineId = (machineId ?? string.Empty).Trim();
        existing.SyncEnabled = syncEnabled;
        existing.RequiresReRegistration = false;
        existing.IdentityDiagnostic = null;
        if (engineLastSyncTime != default)
        {
            existing.LastSyncTime = engineLastSyncTime;
        }
    }

    public async Task SaveSettingsAsync(SyncSettings settings)
    {
        using var context = CreateDbContext();

        var resolvedMachineId = (settings.MachineId ?? string.Empty).Trim();
        var existingInstallId = await GetMetaValueAsync(context, "Sync.InstallationId", "");
        if (string.IsNullOrEmpty(resolvedMachineId))
        {
            var res = _identityProvider.ResolveOrBindIdentity(null, existingInstallId, null, false, true);
            resolvedMachineId = res.EffectiveMachineId;
            existingInstallId = res.InstallationId;
        }
        else
        {
            _identityProvider.PersistBoundMachineId(resolvedMachineId, existingInstallId);
        }

        var refreshedBinding = _identityProvider.ResolveOrBindIdentity(
            resolvedMachineId,
            existingInstallId,
            null,
            false,
            true);

        settings.MachineId = resolvedMachineId;

        var protectedApiKey = Security.WindowsDpapiProtection.Protect(settings.SupabaseApiKey);
        var protectedServiceRoleKey = Security.WindowsDpapiProtection.Protect(settings.SupabaseServiceRoleKey);

        await SetMetaValueAsync(context, "Sync.SupabaseUrl", settings.SupabaseUrl);
        await SetMetaValueAsync(context, "Sync.SupabaseApiKey", protectedApiKey);
        await SetMetaValueAsync(context, "Sync.SupabaseServiceRoleKey", protectedServiceRoleKey);
        await SetMetaValueAsync(context, "Sync.StationId", settings.StationId);
        await SetMetaValueAsync(context, "Sync.MachineId", resolvedMachineId);
        await SetMetaValueAsync(context, "Sync.InstallationId", refreshedBinding.InstallationId);
        await SetMetaValueAsync(context, "Sync.InstallationBinding", refreshedBinding.BindingDigest);
        await SetMetaValueAsync(context, "Sync.IsEnabled", settings.SyncEnabled.ToString());
        await SetMetaValueAsync(context, "Sync.MultiComputerEnabled", settings.MultiComputerEnabled.ToString());
        await SetMetaValueAsync(context, "Sync.IsDeviceRevoked", settings.IsDeviceRevoked.ToString());
        await SetMetaValueAsync(context, "Sync.DeviceRevocationReason", settings.DeviceRevocationReason ?? "");
        await SetMetaValueAsync(context, "Sync.RequiresReRegistration", settings.RequiresReRegistration.ToString());
        await SetMetaValueAsync(context, "Sync.LastSyncTime", settings.LastSyncTime.ToString("o"));
        await SetMetaValueAsync(context, "Sync.LastPullTime", settings.LastPullTime.ToString("o"));
        
        await context.SaveChangesAsync().ConfigureAwait(false);
        FuelProDbContext.InvalidateSyncMetadataCache();
        InvalidateCache();
        SettingsChanged?.Invoke(settings);
    }

    private void InvalidateCache()
    {
        lock (_settingsCacheLock)
        {
            _cachedSettings = null;
        }
    }

    private async Task<string> GetMetaValueAsync(FuelProDbContext context, string key, string defaultValue)
    {
        var meta = await context.AppMeta.FirstOrDefaultAsync(m => m.Key == key).ConfigureAwait(false);
        return meta?.Value ?? defaultValue;
    }

    private async Task SetMetaValueAsync(FuelProDbContext context, string key, string value)
    {
        var meta = await context.AppMeta.FirstOrDefaultAsync(m => m.Key == key).ConfigureAwait(false);
        if (meta == null)
        {
            meta = new AppMeta { Key = key, Value = value };
            context.AppMeta.Add(meta);
        }
        else
        {
            meta.Value = value;
            context.Entry(meta).State = EntityState.Modified;
        }
    }
}

public class SyncSettings
{
    public string SupabaseUrl { get; set; } = string.Empty;
    public string SupabaseApiKey { get; set; } = string.Empty;
    public string SupabaseServiceRoleKey { get; set; } = string.Empty;
    public string StationId { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public bool SyncEnabled { get; set; }
    public bool MultiComputerEnabled { get; set; }
    public bool IsDeviceRevoked { get; set; }
    public string? DeviceRevocationReason { get; set; }
    public bool RequiresReRegistration { get; set; }
    public string? IdentityDiagnostic { get; set; }
    public DateTime LastSyncTime { get; set; }
    public DateTime LastPullTime { get; set; }

    public SyncSettings Clone() => (SyncSettings)MemberwiseClone();
}
