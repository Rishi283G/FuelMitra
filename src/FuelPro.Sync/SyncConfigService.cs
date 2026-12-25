using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using FuelPro.Data;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Sync.Security;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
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

    public IInstallationIdentityProvider IdentityProvider => _identityProvider;
    public IOperatorSessionService? OperatorSessionService { get; set; }
    private readonly object _settingsCacheLock = new();
    private (long Epoch, string Fingerprint, bool IsDeveloper, SyncSettings Settings)? _cachedSettings;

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

        var entryIdsByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dsmEntryMappings = await context.SyncIdMappings
            .AsNoTracking()
            .Where(m => m.TableName == "DsmEntries" && !string.IsNullOrWhiteSpace(m.RemoteGuid))
            .OrderByDescending(m => m.Id)
            .ToListAsync();
        foreach (var map in dsmEntryMappings)
        {
            if (existingEntryIds.Contains(map.LocalId) && !entryIdsByGuid.ContainsKey(map.RemoteGuid))
            {
                entryIdsByGuid[map.RemoteGuid] = map.LocalId;
            }
        }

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
            string? entrySyncGuid = null;
            try
            {
                var obj = JObject.Parse(audit.ApprovedDataJson);
                var tok = obj["DsmEntryId"] ?? obj["dsmEntryId"];
                if (tok != null && tok.Type != JTokenType.Null)
                {
                    entryId = tok.Value<int>();
                }
                var guidTok = obj["DsmEntrySyncGuid"] ?? obj["dsmEntrySyncGuid"];
                if (guidTok != null && guidTok.Type != JTokenType.Null)
                {
                    entrySyncGuid = guidTok.ToString();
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

            int resolvedEntryId = 0;
            if (!string.IsNullOrWhiteSpace(entrySyncGuid) && entryIdsByGuid.TryGetValue(entrySyncGuid.Trim(), out var mappedByGuid))
            {
                resolvedEntryId = mappedByGuid;
            }
            else if (string.IsNullOrWhiteSpace(entrySyncGuid) && entryId > 0 && existingEntryIds.Contains(entryId))
            {
                resolvedEntryId = entryId;
            }
            else if (string.IsNullOrWhiteSpace(entrySyncGuid))
            {
                // Cross-PC legacy ApprovedDataJson only carries source machine's DsmEntryId; resolve via deterministic GUID mapping if entry exists locally.
                for (int pumpId = 1; pumpId <= 16; pumpId++)
                {
                    var detGuid = DeterministicGuid.CreateDsmEntryGuid(audit.SubmissionId, pumpId);
                    if (entryIdsByGuid.TryGetValue(detGuid, out var detLocalId))
                    {
                        resolvedEntryId = detLocalId;
                        break;
                    }
                }
            }

            if (resolvedEntryId <= 0 && entryId <= 0 && string.IsNullOrWhiteSpace(entrySyncGuid))
            {
                log.Warning(
                    "Ignoring incomplete DsmApprovalAudit {AuditId} for SubmissionId {SubId}: missing positive DsmEntryId in ApprovedDataJson ({Json}).",
                    audit.DsmApprovalAuditId, audit.SubmissionId, audit.ApprovedDataJson);
                continue;
            }

            if (resolvedEntryId <= 0 || !existingEntryIds.Contains(resolvedEntryId))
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
                    resolvedEntryId,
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
        bool isDeveloper = _serviceProvider.GetService<AuthService>()?.IsDeveloper == true;

        if (metaDict.TryGetValue("Sync.StationId", out var cachedStation) && !string.IsNullOrEmpty(cachedStation))
        {
            lock (_settingsCacheLock)
            {
                if (_cachedSettings is { } cached
                    && cached.Epoch == currentEpoch
                    && cached.IsDeveloper == isDeveloper
                    && string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return cached.Settings.Clone();
                }
            }
        }

        string GetFromDict(string key, string defaultValue)
            => metaDict.TryGetValue(key, out var v) && v != null ? v : defaultValue;

        bool metaUpdated = false;
        var url = GetFromDict("Sync.SupabaseUrl", "");
        var apiKeyRaw = GetFromDict("Sync.SupabaseApiKey", "");
        var apiKey = Security.WindowsDpapiProtection.Unprotect(apiKeyRaw);
        // Desktop clients must never load or retain privileged service_role keys.
        var serviceRoleKey = string.Empty;
        if (!string.IsNullOrEmpty(GetFromDict("Sync.SupabaseServiceRoleKey", "")))
        {
            await SetMetaValueAsync(context, "Sync.SupabaseServiceRoleKey", "").ConfigureAwait(false);
            metaDict["Sync.SupabaseServiceRoleKey"] = "";
            metaUpdated = true;
        }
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
        var computerRoleStr = GetFromDict("Sync.ComputerRole", "");

        bool hasEncryptedApiKey = apiKeyRaw.StartsWith("dpapi:", StringComparison.OrdinalIgnoreCase);
        bool dpapiDecryptionSucceeded = !hasEncryptedApiKey || !string.IsNullOrEmpty(apiKey);
        var portableBundleRaw = GetFromDict("Sync.SupabaseClientKeyBundle", "");
        var portableRecoveredApiKey = string.Empty;
        if (!dpapiDecryptionSucceeded && !string.IsNullOrWhiteSpace(stationId))
        {
            portableRecoveredApiKey = Security.WindowsDpapiProtection.UnprotectStationPortableSecret(stationId, portableBundleRaw);
            if (isDeveloper && !string.IsNullOrWhiteSpace(portableRecoveredApiKey))
            {
                apiKey = portableRecoveredApiKey;
            }
        }
        else if (dpapiDecryptionSucceeded && !string.IsNullOrWhiteSpace(apiKey) &&
                 !string.IsNullOrWhiteSpace(stationId) && string.IsNullOrWhiteSpace(portableBundleRaw) &&
                 !Security.PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(apiKey))
        {
            // Backfill portable bundle on original machine so future DB copies can auto-register on licensed PCs
            var bundle = Security.WindowsDpapiProtection.ProtectStationPortableSecret(stationId, apiKey);
            if (!string.IsNullOrEmpty(bundle))
            {
                await SetMetaValueAsync(context, "Sync.SupabaseClientKeyBundle", bundle).ConfigureAwait(false);
                metaDict["Sync.SupabaseClientKeyBundle"] = bundle;
                metaUpdated = true;
            }
        }

        if (string.IsNullOrEmpty(stationId))
        {
            // Auto-generate a unique StationId if not configured yet
            stationId = StationIdNormalizer.Normalize("pump-" + Guid.NewGuid().ToString("n").Substring(0, 12));
            await SetMetaValueAsync(context, "Sync.StationId", stationId).ConfigureAwait(false);
            await context.SaveChangesAsync().ConfigureAwait(false);
            metaDict["Sync.StationId"] = stationId;
            metaUpdated = true;
        }

        // Disable the DPAPI failure restriction when Developer is logged in locally
        bool effectiveDpapiSucceeded = dpapiDecryptionSucceeded || isDeveloper;
        var identityResolution = _identityProvider.ResolveOrBindIdentity(
            machineId,
            dbInstallId,
            dbBinding,
            hasEncryptedApiKey,
            effectiveDpapiSucceeded);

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
            await SetMetaValueAsync(context, "Sync.ComputerRole", "Secondary").ConfigureAwait(false);
            lastSyncStr = "";
            lastPullStr = "";
            isRevokedStr = "false";
            revocationReason = "";
            requiresReRegStr = "true";
            computerRoleStr = "Secondary";
            metaDict["Sync.LastSyncTime"] = "";
            metaDict["Sync.LastPullTime"] = "";
            metaDict["Sync.IsDeviceRevoked"] = "false";
            metaDict["Sync.DeviceRevocationReason"] = "";
            metaDict["Sync.RequiresReRegistration"] = "true";
            metaDict["Sync.ComputerRole"] = "Secondary";

            var dynamicPullKeys = metaDict.Keys
                .Where(k => k.StartsWith("Sync.LastPullTime.", StringComparison.Ordinal) ||
                            k.StartsWith("Sync.DeferredPullGuids.", StringComparison.Ordinal))
                .ToList();
            foreach (var dynKey in dynamicPullKeys)
            {
                await SetMetaValueAsync(context, dynKey, "").ConfigureAwait(false);
                metaDict[dynKey] = "";
            }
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
        bool wasSyncEnabledInDb = isEnabled;
        bool.TryParse(multiComputerStr, out var multiComputerEnabled);
        bool.TryParse(isRevokedStr, out var isRevoked);
        bool.TryParse(requiresReRegStr, out var requiresReRegistration);
        DateTime.TryParse(lastSyncStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastSync);
        DateTime.TryParse(lastPullStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastPull);

        var effectiveLastSync = lastSync == default ? new DateTime(2026, 1, 1) : lastSync;
        var effectiveLastPull = lastPull == default ? effectiveLastSync : lastPull;

        var tableLastPullTimes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var deferredPullGuidsByTable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        const string tablePullPrefix = "Sync.LastPullTime.";
        const string deferredGuidsPrefix = "Sync.DeferredPullGuids.";

        foreach (var kv in metaDict)
        {
            if (kv.Key.StartsWith(tablePullPrefix, StringComparison.Ordinal) && kv.Key.Length > tablePullPrefix.Length)
            {
                var tableName = kv.Key.Substring(tablePullPrefix.Length).Trim();
                if (!string.IsNullOrEmpty(tableName) &&
                    !string.IsNullOrWhiteSpace(kv.Value) &&
                    DateTime.TryParse(kv.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTablePull) &&
                    parsedTablePull != default)
                {
                    tableLastPullTimes[tableName] = parsedTablePull;
                }
            }
            else if (kv.Key.StartsWith(deferredGuidsPrefix, StringComparison.Ordinal) && kv.Key.Length > deferredGuidsPrefix.Length)
            {
                var tableName = kv.Key.Substring(deferredGuidsPrefix.Length).Trim();
                if (!string.IsNullOrEmpty(tableName) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    var guids = ParseGuidSet(kv.Value);
                    if (guids.Count > 0)
                    {
                        deferredPullGuidsByTable[tableName] = guids;
                    }
                }
            }
        }

        // Fail safely: if identity is ambiguous or cloned/undecryptable, require controlled verification before syncing
        // (bypass the DPAPI-only gate when Developer is logged in locally).
        if (identityResolution.RequiresReRegistration || (!isDeveloper && hasEncryptedApiKey && !dpapiDecryptionSucceeded))
        {
            requiresReRegistration = true;
            isEnabled = false;
        }

        var effectiveComputerRole = ComputerRoleExtensions.TryParse(computerRoleStr, out var parsedComputerRole)
            ? parsedComputerRole.ToRoleString()
            : (requiresReRegistration ? "Secondary" : "Primary");

        var resolved = new SyncSettings
        {
            SupabaseUrl = url,
            SupabaseApiKey = apiKey,
            PortableRecoveredApiKey = portableRecoveredApiKey,
            SupabaseServiceRoleKey = serviceRoleKey,
            StationId = stationId,
            MachineId = machineId,
            InstallationId = identityResolution.InstallationId,
            ComputerRole = effectiveComputerRole,
            SyncEnabled = isEnabled,
            WasSyncEnabledInDb = wasSyncEnabledInDb,
            MultiComputerEnabled = multiComputerEnabled,
            IsDeviceRevoked = isRevoked,
            DeviceRevocationReason = string.IsNullOrWhiteSpace(revocationReason) ? null : revocationReason,
            RequiresReRegistration = requiresReRegistration,
            IdentityDiagnostic = identityResolution.DiagnosticReason,
            LastSyncTime = effectiveLastSync,
            LastPullTime = effectiveLastPull,
            TableLastPullTimes = tableLastPullTimes,
            DeferredPullGuidsByTable = deferredPullGuidsByTable
        };

        lock (_settingsCacheLock)
        {
            _cachedSettings = (currentEpoch, fingerprint, isDeveloper, resolved.Clone());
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
        var updated = await GetSettingsAsync().ConfigureAwait(false);
        SettingsChanged?.Invoke(updated);
    }

    public async Task SetDeviceAuthorizationAndRoleAsync(bool isAuthorized, string? revocationReason, string? role)
    {
        using var context = CreateDbContext();
        await SetMetaValueAsync(context, "Sync.IsDeviceRevoked", (!isAuthorized).ToString()).ConfigureAwait(false);
        await SetMetaValueAsync(context, "Sync.DeviceRevocationReason", isAuthorized ? "" : (revocationReason ?? "")).ConfigureAwait(false);
        if (isAuthorized)
        {
            await SetMetaValueAsync(context, "Sync.RequiresReRegistration", "false").ConfigureAwait(false);
            var apiKeyRaw = await GetMetaValueAsync(context, "Sync.SupabaseApiKey", "").ConfigureAwait(false);
            var decryptedApiKey = Security.WindowsDpapiProtection.Unprotect(apiKeyRaw);
            if (string.IsNullOrWhiteSpace(decryptedApiKey))
            {
                var stationId = StationIdNormalizer.Normalize(await GetMetaValueAsync(context, "Sync.StationId", "").ConfigureAwait(false));
                var bundleRaw = await GetMetaValueAsync(context, "Sync.SupabaseClientKeyBundle", "").ConfigureAwait(false);
                var recovered = Security.WindowsDpapiProtection.UnprotectStationPortableSecret(stationId, bundleRaw);
                if (!string.IsNullOrWhiteSpace(recovered) &&
                    !Security.PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(recovered))
                {
                    await SetMetaValueAsync(context, "Sync.SupabaseApiKey", Security.WindowsDpapiProtection.Protect(recovered)).ConfigureAwait(false);
                }
            }
        }
        if (ComputerRoleExtensions.TryParse(role, out var parsedRole))
        {
            await SetMetaValueAsync(context, "Sync.ComputerRole", parsedRole.ToRoleString()).ConfigureAwait(false);
        }
        await context.SaveChangesAsync().ConfigureAwait(false);
        FuelProDbContext.InvalidateSyncMetadataCache();
        InvalidateCache();
        var updated = await GetSettingsAsync().ConfigureAwait(false);
        SettingsChanged?.Invoke(updated);
    }

    public async Task CompleteAutoRegistrationAsync(string recoveredApiKey, string assignedRole, bool enableSync)
    {
        if (string.IsNullOrWhiteSpace(recoveredApiKey) ||
            Security.PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(recoveredApiKey))
        {
            throw new InvalidOperationException("Valid non-privileged Supabase client API key is required.");
        }

        using var context = CreateDbContext();
        var stationId = StationIdNormalizer.Normalize(await GetMetaValueAsync(context, "Sync.StationId", "").ConfigureAwait(false));
        var protectedApiKey = Security.WindowsDpapiProtection.Protect(recoveredApiKey.Trim());
        var normalizedRole = ComputerRoleExtensions.TryParse(assignedRole, out var parsedRole)
            ? parsedRole.ToRoleString()
            : "Secondary";

        await SetMetaValueAsync(context, "Sync.SupabaseApiKey", protectedApiKey).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(stationId))
        {
            var bundle = Security.WindowsDpapiProtection.ProtectStationPortableSecret(stationId, recoveredApiKey.Trim());
            await SetMetaValueAsync(context, "Sync.SupabaseClientKeyBundle", bundle).ConfigureAwait(false);
        }
        await SetMetaValueAsync(context, "Sync.RequiresReRegistration", "false").ConfigureAwait(false);
        await SetMetaValueAsync(context, "Sync.IsDeviceRevoked", "false").ConfigureAwait(false);
        await SetMetaValueAsync(context, "Sync.DeviceRevocationReason", "").ConfigureAwait(false);
        await SetMetaValueAsync(context, "Sync.ComputerRole", normalizedRole).ConfigureAwait(false);
        await SetMetaValueAsync(context, "Sync.MultiComputerEnabled", "true").ConfigureAwait(false);
        if (enableSync)
        {
            await SetMetaValueAsync(context, "Sync.IsEnabled", "True").ConfigureAwait(false);
        }

        await context.SaveChangesAsync().ConfigureAwait(false);
        FuelProDbContext.InvalidateSyncMetadataCache();
        InvalidateCache();
        var updated = await GetSettingsAsync().ConfigureAwait(false);
        SettingsChanged?.Invoke(updated);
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
        existing.StationId = StationIdNormalizer.Normalize(stationId);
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
        // Service role keys are prohibited on desktop clients (DSM auth runs via Edge Function).
        existing.SupabaseServiceRoleKey = string.Empty;
        existing.StationId = StationIdNormalizer.Normalize(stationId);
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
        settings.SupabaseServiceRoleKey = string.Empty;

        var normalizedRole = ComputerRoleExtensions.TryParse(settings.ComputerRole, out var parsedSaveRole)
            ? parsedSaveRole.ToRoleString()
            : "Primary";
        settings.ComputerRole = normalizedRole;
        settings.InstallationId = refreshedBinding.InstallationId;

        settings.StationId = StationIdNormalizer.Normalize(settings.StationId);
        await SetMetaValueAsync(context, "Sync.SupabaseUrl", settings.SupabaseUrl);
        await SetMetaValueAsync(context, "Sync.SupabaseApiKey", protectedApiKey);
        if (!string.IsNullOrWhiteSpace(settings.SupabaseApiKey) &&
            !string.IsNullOrWhiteSpace(settings.StationId) &&
            !Security.PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(settings.SupabaseApiKey))
        {
            var portableBundle = Security.WindowsDpapiProtection.ProtectStationPortableSecret(settings.StationId, settings.SupabaseApiKey);
            await SetMetaValueAsync(context, "Sync.SupabaseClientKeyBundle", portableBundle);
        }
        await SetMetaValueAsync(context, "Sync.SupabaseServiceRoleKey", string.Empty);
        await SetMetaValueAsync(context, "Sync.StationId", settings.StationId);
        await SetMetaValueAsync(context, "Sync.MachineId", resolvedMachineId);
        await SetMetaValueAsync(context, "Sync.InstallationId", refreshedBinding.InstallationId);
        await SetMetaValueAsync(context, "Sync.InstallationBinding", refreshedBinding.BindingDigest);
        await SetMetaValueAsync(context, "Sync.ComputerRole", normalizedRole);
        await SetMetaValueAsync(context, "Sync.IsEnabled", settings.SyncEnabled.ToString());
        await SetMetaValueAsync(context, "Sync.MultiComputerEnabled", settings.MultiComputerEnabled.ToString());
        await SetMetaValueAsync(context, "Sync.IsDeviceRevoked", settings.IsDeviceRevoked.ToString());
        await SetMetaValueAsync(context, "Sync.DeviceRevocationReason", settings.DeviceRevocationReason ?? "");
        await SetMetaValueAsync(context, "Sync.RequiresReRegistration", settings.RequiresReRegistration.ToString());
        await SetMetaValueAsync(context, "Sync.LastSyncTime", settings.LastSyncTime.ToString("o"));
        await SetMetaValueAsync(context, "Sync.LastPullTime", settings.LastPullTime.ToString("o"));

        const string tablePullPrefix = "Sync.LastPullTime.";
        const string deferredGuidsPrefix = "Sync.DeferredPullGuids.";

        var existingPullKeys = await context.AppMeta
            .Where(m => m.Key.StartsWith(tablePullPrefix) || m.Key.StartsWith(deferredGuidsPrefix))
            .ToListAsync()
            .ConfigureAwait(false);
        var existingByKey = existingPullKeys.ToDictionary(m => m.Key, StringComparer.Ordinal);

        var targetPullKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (settings.TableLastPullTimes != null)
        {
            foreach (var kv in settings.TableLastPullTimes)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != default)
                {
                    targetPullKeys[tablePullPrefix + kv.Key.Trim()] = kv.Value.ToString("o", CultureInfo.InvariantCulture);
                }
            }
        }
        if (settings.DeferredPullGuidsByTable != null)
        {
            foreach (var kv in settings.DeferredPullGuidsByTable)
            {
                var normalizedGuids = (kv.Value ?? Enumerable.Empty<string>())
                    .Select(g => g?.Trim())
                    .Where(g => !string.IsNullOrWhiteSpace(g))
                    .Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (!string.IsNullOrWhiteSpace(kv.Key) && normalizedGuids.Count > 0)
                {
                    targetPullKeys[deferredGuidsPrefix + kv.Key.Trim()] = JsonConvert.SerializeObject(normalizedGuids);
                }
            }
        }

        foreach (var stale in existingPullKeys)
        {
            if (!targetPullKeys.ContainsKey(stale.Key))
            {
                context.AppMeta.Remove(stale);
            }
        }
        foreach (var target in targetPullKeys)
        {
            if (existingByKey.TryGetValue(target.Key, out var existing))
            {
                if (!string.Equals(existing.Value, target.Value, StringComparison.Ordinal))
                {
                    existing.Value = target.Value;
                    context.Entry(existing).State = EntityState.Modified;
                }
            }
            else
            {
                context.AppMeta.Add(new AppMeta { Key = target.Key, Value = target.Value });
            }
        }
        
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

    private static HashSet<string> ParseGuidSet(string raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return set;

        try
        {
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                var arr = JsonConvert.DeserializeObject<List<string>>(trimmed);
                if (arr != null)
                {
                    foreach (var item in arr)
                    {
                        var clean = item?.Trim();
                        if (!string.IsNullOrEmpty(clean)) set.Add(clean);
                    }
                }
                return set;
            }
        }
        catch
        {
            // Fall through to comma/whitespace splitting
        }

        foreach (var part in trimmed.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = part.Trim();
            if (!string.IsNullOrEmpty(clean)) set.Add(clean);
        }
        return set;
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

    public async Task<string?> GetStationDevicesCacheAsync(string stationId)
    {
        if (string.IsNullOrWhiteSpace(stationId)) return null;
        var norm = stationId.Trim().ToUpperInvariant();
        try
        {
            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            return await GetMetaValueAsync(context, $"StationDevicesCache.{norm}", string.Empty).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Could not read local StationDevices cache for station {StationId}", norm);
            return null;
        }
    }

    public async Task SaveStationDevicesCacheAsync(string stationId, string json)
    {
        if (string.IsNullOrWhiteSpace(stationId)) return;
        var norm = stationId.Trim().ToUpperInvariant();
        try
        {
            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            await SetMetaValueAsync(context, $"StationDevicesCache.{norm}", json ?? "[]").ConfigureAwait(false);
            await context.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Could not write local StationDevices cache for station {StationId}", norm);
        }
    }
}

public class SyncSettings
{
    public string SupabaseUrl { get; set; } = string.Empty;
    public string SupabaseApiKey { get; set; } = string.Empty;
    public string PortableRecoveredApiKey { get; set; } = string.Empty;
    public string SupabaseServiceRoleKey { get; set; } = string.Empty;
    public string StationId { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public string InstallationId { get; set; } = string.Empty;
    public string ComputerRole { get; set; } = "Primary";
    public bool SyncEnabled { get; set; }
    public bool WasSyncEnabledInDb { get; set; }
    public bool MultiComputerEnabled { get; set; }
    public bool IsDeviceRevoked { get; set; }
    public string? DeviceRevocationReason { get; set; }
    public bool RequiresReRegistration { get; set; }
    public string? IdentityDiagnostic { get; set; }
    public DateTime LastSyncTime { get; set; }
    public DateTime LastPullTime { get; set; }
    public Dictionary<string, DateTime> TableLastPullTimes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HashSet<string>> DeferredPullGuidsByTable { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTime GetEffectiveTablePullTime(string tableName)
    {
        if (!string.IsNullOrWhiteSpace(tableName) &&
            TableLastPullTimes != null &&
            TableLastPullTimes.TryGetValue(tableName.Trim(), out var tableCursor) &&
            tableCursor != default)
        {
            return tableCursor;
        }

        return LastPullTime == default ? LastSyncTime : LastPullTime;
    }

    public IReadOnlyCollection<string> GetDeferredPullGuids(string tableName)
    {
        if (!string.IsNullOrWhiteSpace(tableName) &&
            DeferredPullGuidsByTable != null &&
            DeferredPullGuidsByTable.TryGetValue(tableName.Trim(), out var set) &&
            set.Count > 0)
        {
            return set;
        }

        return Array.Empty<string>();
    }

    public string ShortMachineId => MaskOrShortenIdentifier(MachineId);
    public string ShortInstallationId => MaskOrShortenIdentifier(InstallationId);
    public string MaskedSupabaseUrl => MaskUrl(SupabaseUrl);
    public string MaskedSupabaseApiKey => MaskSecret(SupabaseApiKey);

    public static string MaskOrShortenIdentifier(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return "—";
        if (text.Length <= 14) return text;
        return $"{text[..6]}...{text[^4..]}";
    }

    public static string MaskUrl(string? url)
    {
        var text = (url ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return "Not configured";
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (host.Length > 10)
            {
                host = $"{host[..4]}...{host[^6..]}";
            }
            return $"{uri.Scheme}://{host}";
        }
        return "Configured";
    }

    public static string MaskSecret(string? secret)
    {
        var text = (secret ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return "Not configured";
        if (text.Length <= 8) return "Configured (********)";
        return $"Configured ({text[..6]}...{text[^4..]})";
    }

    public SyncSettings Clone()
    {
        var copy = (SyncSettings)MemberwiseClone();
        copy.TableLastPullTimes = new Dictionary<string, DateTime>(
            TableLastPullTimes ?? new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        copy.DeferredPullGuidsByTable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (DeferredPullGuidsByTable != null)
        {
            foreach (var kvp in DeferredPullGuidsByTable)
            {
                copy.DeferredPullGuidsByTable[kvp.Key] = new HashSet<string>(
                    kvp.Value ?? Enumerable.Empty<string>(),
                    StringComparer.OrdinalIgnoreCase);
            }
        }
        return copy;
    }
}
