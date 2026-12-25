using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Sync.Security;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace FuelPro.Sync;

public sealed record PairingCodeGenerationResult(
    string FormattedCode,
    string BootstrapToken,
    DateTimeOffset ExpiresAtUtc);

public sealed record CloudOperatorMetadata(
    string DisplayUsername,
    string UsernameNorm,
    string Role,
    bool IsActive,
    bool HasVerifier,
    DateTimeOffset? UpdatedAtUtc);

public sealed record OperatorEnrollmentItemResult(
    string Username,
    string Status,
    string? Reason);

public sealed record OperatorEnrollmentReport(
    int SyncedCount,
    int EnrolledCount,
    int UpdatedCount,
    int SkippedCount,
    int FailedCount,
    IReadOnlyList<OperatorEnrollmentItemResult> Items);

public sealed record StationLicenseProof(
    string CustomerName,
    string DeviceId,
    string LicenseKey,
    string ProductCode);

public interface IStationLicenseProofProvider
{
    StationLicenseProof? GetValidLicenseProof();
}

/// <summary>
/// Manages station workstation enrollment, cryptographic key lifecycle, pairing,
/// role administration, and heartbeat authorization via 'station-device-admin'.
/// Never issues direct REST writes to StationDevices or StationPairingCodes.
/// </summary>
public class StationPairingService
{
    public const string EdgeFunctionName = "station-device-admin";
    private const string PairingCodeAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    private readonly SyncConfigService _configService;
    private readonly SupabaseHttpClient _httpClient;
    private readonly IOperatorSessionService? _operatorSessionService;
    private readonly IStationLicenseProofProvider? _licenseProofProvider;
    private readonly ILogger _logger = Log.ForContext<StationPairingService>();
    private DateTimeOffset _lastAutoRegAttemptUtc = DateTimeOffset.MinValue;
    public bool LastListUsedOfflineCache { get; private set; }
    public string? LastListCacheNote { get; private set; }
    public string? LastListError { get; private set; }
    public string? LastListErrorCode { get; private set; }

    private static string ResolveEffectiveApiKey(SyncSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.SupabaseApiKey)
            ? settings.SupabaseApiKey
            : settings.PortableRecoveredApiKey;

    public StationPairingService(
        SyncConfigService configService,
        SupabaseHttpClient httpClient,
        IOperatorSessionService? operatorSessionService = null,
        IStationLicenseProofProvider? licenseProofProvider = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _operatorSessionService = operatorSessionService ?? configService.OperatorSessionService;
        _licenseProofProvider = licenseProofProvider;
    }

    private IOperatorSessionService? Sessions => _operatorSessionService ?? _configService.OperatorSessionService;

    public async Task<Result<string>> GeneratePairingCodeAsync(TimeSpan? validity = null)
    {
        var full = await GeneratePairingCodeWithBundleAsync(validity);
        return full.Success && full.Data != null
            ? Result<string>.Ok(full.Data.FormattedCode)
            : Result<string>.Fail(full.Error ?? "Failed to generate pairing code.");
    }

    public async Task<Result<PairingCodeGenerationResult>> GeneratePairingCodeWithBundleAsync(TimeSpan? validity = null)
    {
        try
        {
            var settings = await _configService.GetSettingsAsync();
            var effectiveApiKey = ResolveEffectiveApiKey(settings);
            if (string.IsNullOrWhiteSpace(settings.StationId) ||
                string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(effectiveApiKey))
            {
                return Result<PairingCodeGenerationResult>.Fail("Sync is not configured on this machine. Configure cloud connection before pairing secondary computers.");
            }

            if (string.IsNullOrWhiteSpace(settings.MachineId))
                return Result<PairingCodeGenerationResult>.Fail("Machine ID is missing on this workstation.");

            if (!string.Equals(settings.ComputerRole, "Primary", StringComparison.OrdinalIgnoreCase))
                return Result<PairingCodeGenerationResult>.Fail($"Only the station Primary computer can generate pairing codes (this workstation is '{settings.ComputerRole}').");

            if (!IsValidHttpUrl(settings.SupabaseUrl))
                return Result<PairingCodeGenerationResult>.Fail("Supabase Project URL is invalid. Expected a valid http:// or https:// URL.");

            if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(effectiveApiKey))
            {
                _logger.Error("Security violation: Station credentials contain a service_role key. Pairing only allows client-safe anon keys.");
                return Result<PairingCodeGenerationResult>.Fail("Security violation: Station credentials contain an administrative service_role key.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var cleanMachine = settings.MachineId.Trim();
            var validityDuration = validity ?? TimeSpan.FromMinutes(15);
            if (validityDuration <= TimeSpan.Zero || validityDuration > TimeSpan.FromMinutes(60))
                validityDuration = TimeSpan.FromMinutes(15);

            var cleanCode = GenerateRandomPairingCode();
            var formattedCode = $"PYRO-{cleanCode[..4]}-{cleanCode[4..8]}";
            var expiresAt = DateTimeOffset.UtcNow.Add(validityDuration);

            var bootstrapRes = PairingBootstrapCrypto.CreateBootstrapToken(
                normStation,
                settings.SupabaseUrl,
                effectiveApiKey,
                formattedCode,
                expiresAt);
            if (!bootstrapRes.Success || string.IsNullOrEmpty(bootstrapRes.Data))
                return Result<PairingCodeGenerationResult>.Fail(bootstrapRes.Error ?? "Failed to create secure bootstrap bundle.");

            var payload = JsonConvert.SerializeObject(new
            {
                action = "create_pairing_code",
                station_id = normStation,
                machine_id = cleanMachine,
                pairing_code = cleanCode,
                formatted_code = formattedCode,
                expires_at = expiresAt.ToString("O")
            });

            using var response = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                settings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "create_pairing_code",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var respText = await response.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respText);
            if (!response.IsSuccessStatusCode || parsed?["success"]?.Value<bool>() != true)
            {
                var err = ExtractError(response.StatusCode, parsed, respText, "publish pairing code");
                return Result<PairingCodeGenerationResult>.Fail(err);
            }

            _logger.Information("Generated pairing code for station {StationId} valid until {ExpiresAt:O}", normStation, expiresAt);
            return Result<PairingCodeGenerationResult>.Ok(new PairingCodeGenerationResult(formattedCode, bootstrapRes.Data, expiresAt));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to generate station pairing code");
            return Result<PairingCodeGenerationResult>.Fail($"Error generating pairing code: {ex.Message}");
        }
    }

    public async Task<Result<SyncSettings>> RedeemPairingBundleAndCodeAsync(string bundleTokenOrFileContent, string pairingCodeInput, string machineName)
    {
        var decrypted = PairingBootstrapCrypto.DecryptAndValidateBootstrapToken(bundleTokenOrFileContent, pairingCodeInput);
        if (!decrypted.Success || decrypted.Data == null)
            return Result<SyncSettings>.Fail(decrypted.Error ?? "Failed to verify setup bundle.");

        return await RedeemPairingCodeAsync(
            pairingCodeInput,
            machineName,
            decrypted.Data.SupabaseUrl,
            decrypted.Data.SupabaseApiKey,
            decrypted.Data.StationId);
    }

    public async Task<Result<SyncSettings>> RedeemPairingCodeAsync(string pairingCodeInput, string machineName)
    {
        var settings = await _configService.GetSettingsAsync();
        return await RedeemPairingCodeAsync(pairingCodeInput, machineName, settings.SupabaseUrl, settings.SupabaseApiKey);
    }

    public async Task<Result<SyncSettings>> RedeemPairingCodeAsync(
        string pairingCodeInput,
        string machineName,
        string supabaseUrl,
        string supabaseApiKey,
        string? expectedStationId = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(supabaseApiKey))
                return Result<SyncSettings>.Fail("Cloud URL and API key (or a valid Setup Bundle) are required before redeeming a pairing code.");

            if (!IsValidHttpUrl(supabaseUrl))
                return Result<SyncSettings>.Fail("Supabase Project URL is invalid.");

            if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(supabaseApiKey))
            {
                _logger.Error("Security violation: Attempted pairing redemption using a service_role key.");
                return Result<SyncSettings>.Fail("Security violation: Pairing only permits standard client API keys, not administrative service_role keys.");
            }

            var cleanCode = PairingBootstrapCrypto.NormalizePairingCode(pairingCodeInput);
            if (cleanCode.Length != 8)
                return Result<SyncSettings>.Fail("Invalid pairing code format. Expected PYRO-XXXX-XXXX or 8 characters.");

            var currentSettings = await _configService.GetSettingsAsync();
            if (string.IsNullOrWhiteSpace(currentSettings.MachineId))
                return Result<SyncSettings>.Fail("Machine ID is missing on this workstation. Restart before pairing.");

            var effectiveMachineName = string.IsNullOrWhiteSpace(machineName) ? Environment.MachineName : machineName.Trim();
            var deviceKey = _configService.IdentityProvider.GetOrCreateDeviceKeyInfo();

            var cleanUrl = supabaseUrl.Trim().TrimEnd('/');
            var cleanKey = supabaseApiKey.Trim();
            _httpClient.Configure(cleanUrl, cleanKey);

            var payload = JsonConvert.SerializeObject(new
            {
                action = "redeem_pairing_code",
                pairing_code = cleanCode,
                machine_id = currentSettings.MachineId.Trim(),
                machine_name = effectiveMachineName,
                public_key_spki = deviceKey.PublicKeySpkiBase64,
                key_thumbprint = deviceKey.KeyThumbprint,
                key_version = deviceKey.KeyVersion
            });

            using var resp = await _httpClient.SendFunctionRequestAsync(EdgeFunctionName, HttpMethod.Post, payload);
            var respBody = await resp.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respBody);

            if (!resp.IsSuccessStatusCode || parsed?["success"]?.Value<bool>() != true)
            {
                var err = ExtractError(resp.StatusCode, parsed, respBody, "redeem pairing code");
                return Result<SyncSettings>.Fail(err);
            }

            var pairedStation = (parsed["station_id"]?.ToString() ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(pairedStation))
                return Result<SyncSettings>.Fail("Server pairing response did not specify a station_id.");

            if (!string.IsNullOrWhiteSpace(expectedStationId) &&
                !string.Equals(pairedStation, expectedStationId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return Result<SyncSettings>.Fail("Security violation: Setup bundle station_id does not match the server pairing record.");
            }

            currentSettings.StationId = pairedStation;
            currentSettings.SupabaseUrl = cleanUrl;
            currentSettings.SupabaseApiKey = cleanKey;
            currentSettings.ComputerRole = "Secondary";
            currentSettings.SyncEnabled = true;
            currentSettings.IsDeviceRevoked = false;
            currentSettings.DeviceRevocationReason = null;
            currentSettings.RequiresReRegistration = false;
            currentSettings.IdentityDiagnostic = null;

            await _configService.SaveSettingsAsync(currentSettings);
            _logger.Information("Machine {MachineId} paired to station {StationId} as Secondary PC.", currentSettings.MachineId, pairedStation);
            return Result<SyncSettings>.Ok(currentSettings);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error redeeming pairing code");
            return Result<SyncSettings>.Fail($"Pairing error: {ex.Message}");
        }
    }

    public async Task<(bool IsAuthorized, string? Reason)> CheckDeviceAuthorizationAsync(string stationId, string machineId)
    {
        try
        {
            var localSettings = await _configService.GetSettingsAsync();
            var effectiveApiKey = ResolveEffectiveApiKey(localSettings);

            if (string.IsNullOrWhiteSpace(localSettings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(effectiveApiKey) ||
                string.IsNullOrWhiteSpace(stationId) ||
                string.IsNullOrWhiteSpace(machineId))
            {
                if (localSettings.IsDeviceRevoked)
                {
                    return (false, localSettings.DeviceRevocationReason ?? "Device access revoked by station administrator.");
                }
                return (true, null);
            }

            var normStation = stationId.Trim().ToUpperInvariant();
            var cleanMachine = machineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "check_and_heartbeat",
                station_id = normStation,
                machine_id = cleanMachine
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                localSettings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "check_and_heartbeat",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: false,
                includeDeviceSignature: true);

            var respBody = await resp.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respBody);
            var code = parsed?["code"]?.ToString();

            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden ||
                string.Equals(code, "DEVICE_REVOKED", StringComparison.OrdinalIgnoreCase) ||
                parsed?["is_authorized"]?.Value<bool?>() == false)
            {
                var remoteRole = parsed?["role"]?.ToString();
                var reason = parsed?["revocation_reason"]?.ToString()
                             ?? parsed?["error"]?.ToString()
                             ?? "Device access revoked or signature rejected.";

                if (string.Equals(code, "DEVICE_REVOKED", StringComparison.OrdinalIgnoreCase) ||
                    parsed?["registered"]?.Value<bool?>() == true && parsed?["is_authorized"]?.Value<bool?>() == false)
                {
                    await _configService.SetDeviceAuthorizationAndRoleAsync(false, reason, remoteRole);
                }

                return (false, reason);
            }

            if (!resp.IsSuccessStatusCode)
            {
                if (localSettings.IsDeviceRevoked)
                {
                    return (false, localSettings.DeviceRevocationReason ?? "Device access revoked by station administrator.");
                }
                if (localSettings.RequiresReRegistration)
                {
                    return (false, localSettings.IdentityDiagnostic ?? "Registration verification required on this workstation.");
                }
                return (true, null);
            }

            var resolvedRole = parsed?["role"]?.ToString();
            bool serverConfirmedRegistered =
                parsed?["registered"]?.Value<bool?>() == true &&
                parsed?["is_authorized"]?.Value<bool?>() == true;

            if (localSettings.RequiresReRegistration)
            {
                if (!serverConfirmedRegistered)
                {
                    return (false, localSettings.IdentityDiagnostic ?? "This workstation is not registered for the station.");
                }
                await _configService.SetDeviceAuthorizationAndRoleAsync(true, null, resolvedRole);
                return (true, null);
            }

            if (localSettings.IsDeviceRevoked ||
                (!string.IsNullOrWhiteSpace(resolvedRole) &&
                 !string.Equals(localSettings.ComputerRole, resolvedRole, StringComparison.OrdinalIgnoreCase)))
            {
                await _configService.SetDeviceAuthorizationAndRoleAsync(true, null, resolvedRole);
            }

            return (true, null);
        }
        catch (HttpRequestException ex)
        {
            _logger.Warning(ex, "Network unreachable while verifying device authorization; checking local state.");
            var localSettings = await _configService.GetSettingsAsync();
            if (localSettings.IsDeviceRevoked)
                return (false, localSettings.DeviceRevocationReason ?? "Device access revoked by station administrator.");
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to verify device authorization");
            var localSettings = await _configService.GetSettingsAsync();
            if (localSettings.IsDeviceRevoked)
                return (false, localSettings.DeviceRevocationReason ?? "Device access revoked by station administrator.");
            return (false, $"Device authorization check failed: {ex.Message}");
        }
    }

    public async Task<List<StationDevice>> ListStationDevicesAsync(string stationId)
    {
        var list = new List<StationDevice>();
        LastListUsedOfflineCache = false;
        LastListCacheNote = null;
        LastListError = null;
        LastListErrorCode = null;
        if (string.IsNullOrWhiteSpace(stationId)) return list;

        var normStation = stationId.Trim().ToUpperInvariant();
        try
        {
            var localSettings = await _configService.GetSettingsAsync();
            var effectiveApiKey = ResolveEffectiveApiKey(localSettings);
            if (string.IsNullOrWhiteSpace(localSettings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(effectiveApiKey) ||
                string.IsNullOrWhiteSpace(localSettings.MachineId))
            {
                LastListError = "Cloud URL, Client API Key, and Machine ID are required to load workstations.";
                return await LoadCachedDevicesAsync(normStation, list);
            }

            var cleanMachine = localSettings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "list_devices",
                station_id = normStation,
                machine_id = cleanMachine
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                localSettings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "list_devices",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var json = await resp.Content.ReadAsStringAsync();
            var obj = TryParseJson(json);

            if (!resp.IsSuccessStatusCode)
            {
                LastListErrorCode = obj?["code"]?.ToString();
                LastListError = ExtractError(resp.StatusCode, obj, json, "load station workstations");
                _logger.Warning("Failed to list station devices via Edge Function ({StatusCode}: {Error}); falling back to local cache.", (int)resp.StatusCode, LastListError);
                return await LoadCachedDevicesAsync(normStation, list);
            }

            if (obj?["devices"] is not JArray arr)
            {
                LastListError = "Unexpected response from workstation directory service.";
                return await LoadCachedDevicesAsync(normStation, list);
            }

            foreach (var item in arr.OfType<JObject>())
            {
                var dev = new StationDevice
                {
                    StationId = item["station_id"]?.ToString() ?? string.Empty,
                    MachineId = item["MachineId"]?.ToString() ?? string.Empty,
                    MachineName = item["MachineName"]?.ToString() ?? string.Empty,
                    Role = item["Role"]?.ToString() ?? "Secondary",
                    IsAuthorized = item["IsAuthorized"]?.Value<bool>() ?? true,
                    RevocationReason = item["RevocationReason"]?.ToString()
                };
                if (DateTime.TryParse(item["PairedAt"]?.ToString(), out var pAt)) dev.PairedAt = pAt;
                if (DateTime.TryParse(item["LastSeen"]?.ToString(), out var lAt)) dev.LastSeen = lAt;
                if (DateTime.TryParse(item["RevokedAt"]?.ToString(), out var rAt)) dev.RevokedAt = rAt;
                list.Add(dev);
            }

            await _configService.SaveStationDevicesCacheAsync(normStation, JsonConvert.SerializeObject(list));
            return list;
        }
        catch (Exception ex)
        {
            LastListError = ex.Message;
            _logger.Warning(ex, "Failed to list station devices from cloud; returning local cache if available.");
            return await LoadCachedDevicesAsync(normStation, list);
        }
    }

    private async Task<List<StationDevice>> LoadCachedDevicesAsync(string normStation, List<StationDevice> target)
    {
        var cachedJson = await _configService.GetStationDevicesCacheAsync(normStation);
        if (!string.IsNullOrWhiteSpace(cachedJson))
        {
            try
            {
                var cached = JsonConvert.DeserializeObject<List<StationDevice>>(cachedJson);
                if (cached != null && cached.Count > 0)
                {
                    target.AddRange(cached);
                    LastListUsedOfflineCache = true;
                    LastListCacheNote = $"Offline — showing {cached.Count} cached workstation(s).";
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Invalid cached StationDevices JSON for {Station}", normStation);
            }
        }
        return target;
    }

    public async Task<Result<string>> EnsureDeviceRegisteredAsync(string? requestedRole = null)
    {
        try
        {
            var settings = await _configService.GetSettingsAsync();
            var effectiveApiKey = ResolveEffectiveApiKey(settings);
            if (string.IsNullOrWhiteSpace(settings.StationId) ||
                string.IsNullOrWhiteSpace(settings.MachineId) ||
                string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(effectiveApiKey))
            {
                return Result<string>.Fail("Cloud connection and station identity must be configured before registering this computer.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var cleanMachine = settings.MachineId.Trim();
            var machineName = string.IsNullOrWhiteSpace(Environment.MachineName) ? cleanMachine : Environment.MachineName.Trim();
            var desiredRole = ComputerRoleExtensions.Parse(requestedRole ?? settings.ComputerRole, ComputerRole.Secondary).ToRoleString();
            var keyInfo = _configService.IdentityProvider.GetOrCreateDeviceKeyInfo();

            var payload = JsonConvert.SerializeObject(new
            {
                action = "register_device",
                station_id = normStation,
                machine_id = cleanMachine,
                machine_name = machineName,
                requested_role = desiredRole,
                public_key_spki = keyInfo.PublicKeySpkiBase64,
                key_thumbprint = keyInfo.KeyThumbprint,
                key_version = keyInfo.KeyVersion
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                settings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "register_device",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: false);

            var respJson = await resp.Content.ReadAsStringAsync();
            var dict = TryParseJson(respJson);

            if (resp.IsSuccessStatusCode && dict?["success"]?.Value<bool>() == true)
            {
                var assignedRole = ComputerRoleExtensions.Parse(dict["role"]?.ToString(), ComputerRole.Secondary).ToRoleString();
                var isAuth = dict["is_authorized"]?.Value<bool>() ?? true;
                var revReason = dict["revocation_reason"]?.ToString();
                await _configService.SetDeviceAuthorizationAndRoleAsync(isAuth, revReason, assignedRole);
                return isAuth ? Result<string>.Ok(assignedRole) : Result<string>.Fail(revReason ?? "Workstation is revoked.");
            }

            return Result<string>.Fail(ExtractError(resp.StatusCode, dict, respJson, "register workstation"));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to register workstation via station-device-admin");
            return Result<string>.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Automatically registers a copied or newly provisioned workstation under its existing StationId
    /// when the local machine holds a valid PyroSync station license and portable anon API key.
    /// Generates/uses this machine's own unique MachineId and ECDSA P-256 keypair.
    /// </summary>
    public async Task<Result<string>> TryAutoRegisterWithLicenseAsync(SyncSettings? currentSettings = null)
    {
        try
        {
            var settings = currentSettings ?? await _configService.GetSettingsAsync();
            if (!settings.RequiresReRegistration || settings.IsDeviceRevoked)
                return Result<string>.Ok(settings.ComputerRole);

            if ((DateTimeOffset.UtcNow - _lastAutoRegAttemptUtc) < TimeSpan.FromSeconds(30))
                return Result<string>.Fail("Automatic station registration cooldown active.");
            _lastAutoRegAttemptUtc = DateTimeOffset.UtcNow;

            var effectiveApiKey = !string.IsNullOrWhiteSpace(settings.SupabaseApiKey)
                ? settings.SupabaseApiKey
                : settings.PortableRecoveredApiKey;

            if (string.IsNullOrWhiteSpace(settings.StationId) ||
                string.IsNullOrWhiteSpace(settings.MachineId) ||
                string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(effectiveApiKey) ||
                PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(effectiveApiKey))
            {
                return Result<string>.Fail("Cloud URL, Station ID, and client API key are required for automatic re-registration.");
            }

            var licenseProof = _licenseProofProvider?.GetValidLicenseProof();
            if (licenseProof == null || string.IsNullOrWhiteSpace(licenseProof.LicenseKey))
            {
                return Result<string>.Fail("A valid activated PyroSync license is required on this computer for automatic station registration.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var cleanMachine = settings.MachineId.Trim();
            var machineName = string.IsNullOrWhiteSpace(Environment.MachineName) ? cleanMachine : Environment.MachineName.Trim();
            var keyInfo = _configService.IdentityProvider.GetOrCreateDeviceKeyInfo();

            var payload = JsonConvert.SerializeObject(new
            {
                action = "auto_register_licensed_device",
                station_id = normStation,
                machine_id = cleanMachine,
                machine_name = machineName,
                public_key_spki = keyInfo.PublicKeySpkiBase64,
                key_thumbprint = keyInfo.KeyThumbprint,
                key_version = keyInfo.KeyVersion,
                license_key = licenseProof.LicenseKey,
                license_customer = licenseProof.CustomerName,
                license_device_id = licenseProof.DeviceId,
                product_code = licenseProof.ProductCode
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                settings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "auto_register_licensed_device",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: false,
                includeDeviceSignature: false);

            var respJson = await resp.Content.ReadAsStringAsync();
            var dict = TryParseJson(respJson);

            if (resp.IsSuccessStatusCode && dict?["success"]?.Value<bool>() == true)
            {
                var assignedRole = ComputerRoleExtensions.Parse(dict["role"]?.ToString(), ComputerRole.Secondary).ToRoleString();
                var isAuth = dict["is_authorized"]?.Value<bool>() ?? true;
                var revReason = dict["revocation_reason"]?.ToString();
                if (!isAuth)
                {
                    await _configService.SetDeviceRevocationAsync(true, revReason);
                    return Result<string>.Fail(revReason ?? "Workstation is revoked.");
                }

                bool shouldEnableSync = settings.WasSyncEnabledInDb || settings.SyncEnabled;
                await _configService.CompleteAutoRegistrationAsync(effectiveApiKey, assignedRole, shouldEnableSync);
                _logger.Information("Auto-registered licensed workstation {MachineId} for station {StationId} as {Role} (SyncEnabled={Sync}).",
                    cleanMachine, normStation, assignedRole, shouldEnableSync);
                return Result<string>.Ok(assignedRole);
            }

            var code = dict?["code"]?.ToString();
            if (string.Equals(code, "DEVICE_REVOKED", StringComparison.OrdinalIgnoreCase))
            {
                await _configService.SetDeviceRevocationAsync(true, dict?["error"]?.ToString());
            }

            return Result<string>.Fail(ExtractError(resp.StatusCode, dict, respJson, "auto-register licensed workstation"));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Automatic licensed workstation registration failed; will retry on next sync cycle.");
            return Result<string>.Fail(ex.Message);
        }
    }

    public async Task<Result> RotateDeviceKeyAsync()
    {
        try
        {
            var settings = await _configService.GetSettingsAsync();
            var effectiveApiKey = ResolveEffectiveApiKey(settings);
            if (string.IsNullOrWhiteSpace(settings.StationId) ||
                string.IsNullOrWhiteSpace(settings.MachineId) ||
                string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(effectiveApiKey))
            {
                return Result.Fail("Cloud connection and station identity must be configured before rotating device keys.");
            }

            var currentKey = _configService.IdentityProvider.GetOrCreateDeviceKeyInfo();
            var nextVersion = currentKey.KeyVersion + 1;
            var (candidatePub, candidatePriv) = _configService.IdentityProvider.GenerateCandidateKeyPair(nextVersion);

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var cleanMachine = settings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "rotate_device_key",
                station_id = normStation,
                machine_id = cleanMachine,
                new_public_key_spki = candidatePub.PublicKeySpkiBase64,
                new_key_thumbprint = candidatePub.KeyThumbprint
            });

            // Signed with current (old) keypair; committed locally only after server confirms rotation
            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                settings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "rotate_device_key",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: false,
                includeDeviceSignature: true);

            var respJson = await resp.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respJson);
            if (!resp.IsSuccessStatusCode || parsed?["success"]?.Value<bool>() != true)
            {
                return Result.Fail(ExtractError(resp.StatusCode, parsed, respJson, "rotate device key"));
            }

            var serverVersion = parsed["key_version"]?.Value<int?>() ?? nextVersion;
            _configService.IdentityProvider.CommitRotatedDeviceKeyPair(candidatePub, candidatePriv, serverVersion);
            _logger.Information("Rotated ECDSA device keypair to KeyVersion={Version} for {MachineId}", serverVersion, cleanMachine);
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to rotate device ECDSA keypair");
            return Result.Fail($"Key rotation failed: {ex.Message}");
        }
    }

    public async Task<Result> UpdateDeviceRoleAsync(string stationId, string targetMachineId, string newRole)
    {
        if (string.IsNullOrWhiteSpace(stationId) || string.IsNullOrWhiteSpace(targetMachineId))
            return Result.Fail("Station ID and target Machine ID are required.");

        if (!ComputerRoleExtensions.TryParse(newRole, out var parsedRole))
            return Result.Fail("Computer role must be Primary, Secondary, or Tertiary.");

        var canonicalRole = parsedRole.ToRoleString();

        try
        {
            var localSettings = await _configService.GetSettingsAsync();
            var effectiveApiKey = ResolveEffectiveApiKey(localSettings);
            if (string.IsNullOrWhiteSpace(localSettings.SupabaseUrl) || string.IsNullOrWhiteSpace(effectiveApiKey))
                return Result.Fail("Cloud connection is not configured.");

            var normStation = stationId.Trim().ToUpperInvariant();
            var cleanMachine = localSettings.MachineId.Trim();
            var cleanTarget = targetMachineId.Trim();

            var payload = JsonConvert.SerializeObject(new
            {
                action = "update_role",
                station_id = normStation,
                machine_id = cleanMachine,
                target_machine_id = cleanTarget,
                new_role = canonicalRole
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                localSettings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "update_role",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var respJson = await resp.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respJson);

            if (resp.IsSuccessStatusCode && parsed?["success"]?.Value<bool>() == true)
            {
                if (string.Equals(cleanTarget, cleanMachine, StringComparison.OrdinalIgnoreCase))
                {
                    await _configService.SetDeviceAuthorizationAndRoleAsync(true, null, canonicalRole);
                }
                else if (parsedRole == ComputerRole.Primary &&
                         string.Equals(localSettings.ComputerRole, "Primary", StringComparison.OrdinalIgnoreCase))
                {
                    await _configService.SetDeviceAuthorizationAndRoleAsync(true, null, "Secondary");
                }
                return Result.Ok();
            }

            return Result.Fail(ExtractError(resp.StatusCode, parsed, respJson, "update device role"));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update device role for {MachineId}", targetMachineId);
            return Result.Fail($"Error updating device role: {ex.Message}");
        }
    }

    public async Task<bool> RevokeDeviceAsync(string stationId, string machineId, string? reason = null)
    {
        var result = await SetDeviceAuthorizationAsync(stationId, machineId, false, reason);
        return result.Success;
    }

    public async Task<Result> SetDeviceAuthorizationAsync(string stationId, string machineId, bool isAuthorized, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(stationId) || string.IsNullOrWhiteSpace(machineId))
            return Result.Fail("Station ID and Machine ID are required.");

        try
        {
            var localSettings = await _configService.GetSettingsAsync();
            var effectiveApiKey = ResolveEffectiveApiKey(localSettings);
            if (string.IsNullOrWhiteSpace(localSettings.SupabaseUrl) || string.IsNullOrWhiteSpace(effectiveApiKey))
                return Result.Fail("Cloud connection is not configured.");

            var normStation = stationId.Trim().ToUpperInvariant();
            var cleanActor = localSettings.MachineId.Trim();
            var cleanTarget = machineId.Trim();

            var payload = JsonConvert.SerializeObject(new
            {
                action = "set_authorization",
                station_id = normStation,
                machine_id = cleanActor,
                target_machine_id = cleanTarget,
                is_authorized = isAuthorized,
                reason = reason
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                localSettings.SupabaseUrl,
                effectiveApiKey,
                EdgeFunctionName,
                "set_authorization",
                normStation,
                cleanActor,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var respJson = await resp.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respJson);

            if (resp.IsSuccessStatusCode && parsed?["success"]?.Value<bool>() == true)
                return Result.Ok();

            return Result.Fail(ExtractError(resp.StatusCode, parsed, respJson, "update device authorization"));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update device authorization {MachineId}", machineId);
            return Result.Fail($"Error updating device authorization: {ex.Message}");
        }
    }

    public async Task<Result<List<CloudOperatorMetadata>>> ListStationOperatorsAsync()
    {
        try
        {
            var settings = await _configService.GetSettingsAsync();
            if (string.IsNullOrWhiteSpace(settings.StationId) ||
                string.IsNullOrWhiteSpace(settings.MachineId) ||
                string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
            {
                return Result<List<CloudOperatorMetadata>>.Fail("Cloud connection must be configured before listing station operators.");
            }

            if (Sessions?.CurrentDeveloperSession == null)
            {
                return Result<List<CloudOperatorMetadata>>.Fail("Developer Cloud Auth session is required to query station operators.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var cleanMachine = settings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "list_operators",
                station_id = normStation,
                machine_id = cleanMachine
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                EdgeFunctionName,
                "list_operators",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var respJson = await resp.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respJson);
            if (!resp.IsSuccessStatusCode || parsed?["success"]?.Value<bool>() != true)
            {
                return Result<List<CloudOperatorMetadata>>.Fail(ExtractError(resp.StatusCode, parsed, respJson, "list station operators"));
            }

            var list = new List<CloudOperatorMetadata>();
            if (parsed["operators"] is JArray arr)
            {
                foreach (var token in arr)
                {
                    var updated = DateTimeOffset.TryParse(token["updated_at"]?.ToString(), out var dt) ? dt : (DateTimeOffset?)null;
                    list.Add(new CloudOperatorMetadata(
                        token["display_username"]?.ToString() ?? string.Empty,
                        token["username_norm"]?.ToString() ?? string.Empty,
                        token["role"]?.ToString() ?? string.Empty,
                        token["is_active"]?.Value<bool>() ?? false,
                        token["has_verifier"]?.Value<bool>() ?? false,
                        updated));
                }
            }
            return Result<List<CloudOperatorMetadata>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to list cloud station operators");
            return Result<List<CloudOperatorMetadata>>.Fail($"Failed to list station operators: {ex.Message}");
        }
    }

    public async Task<Result<int>> SyncStationOperatorsAsync(IEnumerable<(string Username, string Role, bool IsActive, string? Pin)> operators)
    {
        var detailed = await SyncStationOperatorsDetailedAsync(operators);
        return detailed.Success && detailed.Data != null
            ? Result<int>.Ok(detailed.Data.SyncedCount)
            : Result<int>.Fail(detailed.Error ?? "Failed to sync station operators.");
    }

    public async Task<Result<OperatorEnrollmentReport>> SyncStationOperatorsDetailedAsync(
        IEnumerable<(string Username, string Role, bool IsActive, string? Pin)> operators)
    {
        try
        {
            var settings = await _configService.GetSettingsAsync();
            if (string.IsNullOrWhiteSpace(settings.StationId) ||
                string.IsNullOrWhiteSpace(settings.MachineId) ||
                string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
            {
                return Result<OperatorEnrollmentReport>.Fail("Cloud connection must be configured before syncing station operators.");
            }

            if (Sessions?.CurrentDeveloperSession == null)
            {
                return Result<OperatorEnrollmentReport>.Fail("Developer Cloud Auth session is required to enroll station operator credentials.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var cleanMachine = settings.MachineId.Trim();

            var opDtos = new List<object>();
            var preSkipped = new List<OperatorEnrollmentItemResult>();
            foreach (var op in operators)
            {
                if (string.IsNullOrWhiteSpace(op.Username)) continue;
                var mappedRole = string.Equals(op.Role, "Owner", StringComparison.OrdinalIgnoreCase)
                    ? "Owner"
                    : (string.Equals(op.Role, "Manager", StringComparison.OrdinalIgnoreCase) || string.Equals(op.Role, "Admin", StringComparison.OrdinalIgnoreCase))
                        ? "Manager"
                        : null;
                if (mappedRole == null)
                {
                    preSkipped.Add(new OperatorEnrollmentItemResult(op.Username.Trim(), "skipped", $"Role '{op.Role}' is excluded from StationOperators."));
                    continue;
                }

                opDtos.Add(new
                {
                    username = op.Username.Trim(),
                    role = mappedRole,
                    is_active = op.IsActive,
                    pin = op.Pin
                });
            }

            if (opDtos.Count == 0)
            {
                return Result<OperatorEnrollmentReport>.Ok(new OperatorEnrollmentReport(
                    0, 0, 0, preSkipped.Count, 0, preSkipped));
            }

            var payload = JsonConvert.SerializeObject(new
            {
                action = "upsert_operators",
                station_id = normStation,
                machine_id = cleanMachine,
                operators = opDtos
            });

            using var resp = await EdgeFunctionTransport.PostSignedAsync(
                _httpClient,
                null,
                _configService.IdentityProvider,
                Sessions,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                EdgeFunctionName,
                "upsert_operators",
                normStation,
                cleanMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var respJson = await resp.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respJson);
            if (!resp.IsSuccessStatusCode || parsed?["success"]?.Value<bool>() != true)
            {
                return Result<OperatorEnrollmentReport>.Fail(ExtractError(resp.StatusCode, parsed, respJson, "enroll station operators"));
            }

            var items = new List<OperatorEnrollmentItemResult>(preSkipped);
            if (parsed["results"] is JArray resArr)
            {
                foreach (var entry in resArr)
                {
                    items.Add(new OperatorEnrollmentItemResult(
                        entry["username"]?.ToString() ?? string.Empty,
                        entry["status"]?.ToString() ?? "unknown",
                        entry["reason"]?.ToString()));
                }
            }

            int syncedCount = parsed["synced_count"]?.Value<int?>() ?? opDtos.Count;
            int enrolledCount = items.Count(i => string.Equals(i.Status, "enrolled", StringComparison.OrdinalIgnoreCase));
            int updatedCount = items.Count(i => string.Equals(i.Status, "updated", StringComparison.OrdinalIgnoreCase) || string.Equals(i.Status, "deactivated", StringComparison.OrdinalIgnoreCase));
            int skippedCount = items.Count(i => string.Equals(i.Status, "skipped", StringComparison.OrdinalIgnoreCase));
            int failedCount = items.Count(i => string.Equals(i.Status, "failed", StringComparison.OrdinalIgnoreCase));

            return Result<OperatorEnrollmentReport>.Ok(new OperatorEnrollmentReport(
                syncedCount, enrolledCount, updatedCount, skippedCount, failedCount, items));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to sync station operators");
            return Result<OperatorEnrollmentReport>.Fail($"Failed to sync station operators: {ex.Message}");
        }
    }

    private static string GenerateRandomPairingCode()
    {
        var rawCodeChars = new char[8];
        var randomBytes = RandomNumberGenerator.GetBytes(8);
        for (int i = 0; i < 8; i++)
        {
            rawCodeChars[i] = PairingCodeAlphabet[randomBytes[i] % PairingCodeAlphabet.Length];
        }
        return new string(rawCodeChars);
    }

    private static bool IsValidHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static JObject? TryParseJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JObject.Parse(raw); } catch { return null; }
    }

    private static string ExtractError(HttpStatusCode statusCode, JObject? parsed, string? rawBody, string operation)
    {
        if (statusCode == HttpStatusCode.NotFound)
        {
            return $"Failed to {operation}: Cloud endpoint '{EdgeFunctionName}' is not deployed on Supabase yet.";
        }

        var msg = parsed?["error"]?.ToString() ?? parsed?["message"]?.ToString();
        if (!string.IsNullOrWhiteSpace(msg))
        {
            return msg;
        }

        if (statusCode == HttpStatusCode.Unauthorized || statusCode == HttpStatusCode.Forbidden)
        {
            return $"Failed to {operation}: Authorization denied (HTTP {(int)statusCode}).";
        }

        var summary = string.IsNullOrWhiteSpace(rawBody) ? statusCode.ToString() : rawBody.Trim();
        if (summary.Length > 240) summary = summary[..240] + "...";
        return $"Failed to {operation} (HTTP {(int)statusCode}): {summary}";
    }
}
