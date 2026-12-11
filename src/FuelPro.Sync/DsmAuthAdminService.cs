using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Services;
using FuelPro.Sync.Security;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace FuelPro.Sync;

public enum DsmCloudAuthFailureKind
{
    None = 0,
    Validation,
    PermissionDenied,
    SyncDisabled,
    Unconfigured,
    CloudServiceNotConfigured,
    OperatorSessionMissingOrExpired,
    DeveloperSessionRequired,
    NetworkUnavailable,
    ServerRejected,
    UnexpectedError
}

public sealed record DsmAuthOutcome(
    bool Success,
    DsmCloudAuthFailureKind FailureKind = DsmCloudAuthFailureKind.None,
    string Error = "")
{
    public static DsmAuthOutcome Ok() => new(true);
    public static DsmAuthOutcome Fail(DsmCloudAuthFailureKind kind, string error) => new(false, kind, error);
    public Result ToResult() => Success ? Result.Ok() : Result.Fail(Error);
}

public sealed record DsmAuthOutcome<T>(
    bool Success,
    T? Data = default,
    DsmCloudAuthFailureKind FailureKind = DsmCloudAuthFailureKind.None,
    string Error = "")
{
    public static DsmAuthOutcome<T> Ok(T data) => new(true, data);
    public static DsmAuthOutcome<T> Fail(DsmCloudAuthFailureKind kind, string error) => new(false, default, kind, error);
    public Result<T> ToResult() => Success ? Result<T>.Ok(Data!) : Result<T>.Fail(Error);
}

/// <summary>
/// Administers mobile DSM Supabase Auth users through the hardened server-side
/// 'dsm-auth-admin' Supabase Edge Function using ECDSA P-256 device signatures
/// and independent Operator / Developer authorization.
/// </summary>
public class DsmAuthAdminService
{
    public const string EdgeFunctionName = "dsm-auth-admin";

    private static readonly HttpClient SharedFallbackHttpClient = SupabaseHttpClient.CreateHttpClient(TimeSpan.FromSeconds(30));

    private readonly SyncConfigService _syncConfigService;
    private readonly AuthService? _authService;
    private readonly SupabaseHttpClient? _supabaseHttpClient;
    private readonly IComputerCapabilityService? _capabilityService;
    private readonly IOperatorSessionService? _operatorSessionService;
    private readonly ILogger _logger = Log.ForContext<DsmAuthAdminService>();

    public DsmAuthAdminService(
        SyncConfigService syncConfigService,
        AuthService? authService = null,
        SupabaseHttpClient? supabaseHttpClient = null,
        IComputerCapabilityService? capabilityService = null,
        IOperatorSessionService? operatorSessionService = null)
    {
        _syncConfigService = syncConfigService ?? throw new ArgumentNullException(nameof(syncConfigService));
        _authService = authService;
        _supabaseHttpClient = supabaseHttpClient;
        _capabilityService = capabilityService;
        _operatorSessionService = operatorSessionService ?? syncConfigService.OperatorSessionService;
    }

    public static string FormatScopedAuthEmail(string stationId, string emailOrUsername, string mobileNumber = "", string employeeCode = "")
    {
        var cleanStation = (stationId ?? "default").Trim().ToLowerInvariant().Replace(" ", "_");
        var trimmed = (emailOrUsername ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(trimmed))
        {
            if (trimmed.StartsWith($"{cleanStation}.") || trimmed.StartsWith($"{cleanStation}_"))
                return trimmed;

            var atIdx = trimmed.IndexOf('@');
            if (atIdx > 0)
            {
                return $"{cleanStation}.{trimmed[..atIdx]}@{trimmed[(atIdx + 1)..]}";
            }
            return $"{cleanStation}.{trimmed}@fuelpro.local";
        }

        var mobileDigits = new string((mobileNumber ?? "").Where(char.IsDigit).ToArray());
        if (!string.IsNullOrEmpty(mobileDigits))
        {
            return $"{cleanStation}.{mobileDigits}@fuelpro.local";
        }

        var empSlug = new string((employeeCode ?? "dsm").Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
        return $"{cleanStation}.{(string.IsNullOrEmpty(empSlug) ? "dsm" : empSlug)}@fuelpro.local";
    }

    public virtual async Task<Result<string>> CreateDsmAuthUserAsync(
        string email,
        string mobileNumber,
        string password,
        string fullName,
        string employeeCode)
        => (await CreateDsmAuthUserDetailedAsync(email, mobileNumber, password, fullName, employeeCode)).ToResult();

    public virtual async Task<DsmAuthOutcome<string>> CreateDsmAuthUserDetailedAsync(
        string email,
        string mobileNumber,
        string password,
        string fullName,
        string employeeCode)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 6)
            return DsmAuthOutcome<string>.Fail(DsmCloudAuthFailureKind.Validation, "Password must be at least 6 characters.");

        var trimmedEmail = email?.Trim() ?? string.Empty;
        var mobileDigits = new string((mobileNumber ?? "").Where(char.IsDigit).ToArray());
        if (!string.IsNullOrWhiteSpace(mobileNumber) && mobileDigits.Length < 10)
            return DsmAuthOutcome<string>.Fail(DsmCloudAuthFailureKind.Validation, "A valid mobile number (min 10 digits) is required.");

        if (string.IsNullOrEmpty(trimmedEmail) && mobileDigits.Length < 10)
            return DsmAuthOutcome<string>.Fail(DsmCloudAuthFailureKind.Validation, "An email/username or valid mobile number (min 10 digits) is required to provision a PWA account.");

        var response = await InvokeEdgeFunctionAsync(
            "create",
            new Dictionary<string, object?>
            {
                ["personal_email"] = trimmedEmail,
                ["mobile_number"] = mobileNumber?.Trim() ?? string.Empty,
                ["password"] = password, // Preserve exact characters; do NOT trim passwords
                ["full_name"] = fullName?.Trim() ?? string.Empty,
                ["employee_code"] = employeeCode?.Trim() ?? string.Empty
            });

        if (!response.Success)
            return DsmAuthOutcome<string>.Fail(response.FailureKind, response.Error);

        var authUserId = response.Data?.AuthUserId;
        if (string.IsNullOrWhiteSpace(authUserId))
            return DsmAuthOutcome<string>.Fail(DsmCloudAuthFailureKind.ServerRejected, "Server Edge Function did not return a created Auth user ID.");

        _logger.Information("Created DSM auth user {AuthUserId} via Edge Function.", authUserId);
        return DsmAuthOutcome<string>.Ok(authUserId);
    }

    public virtual async Task<Result> ToggleDsmAuthUserActiveAsync(string? authUserId, bool isActive)
        => (await ToggleDsmAuthUserActiveDetailedAsync(authUserId, isActive)).ToResult();

    public virtual async Task<DsmAuthOutcome> ToggleDsmAuthUserActiveDetailedAsync(string? authUserId, bool isActive)
    {
        if (string.IsNullOrWhiteSpace(authUserId))
            return DsmAuthOutcome.Ok();

        var response = await InvokeEdgeFunctionAsync(
            "toggle_active",
            new Dictionary<string, object?>
            {
                ["auth_user_id"] = authUserId.Trim(),
                ["is_active"] = isActive
            });

        return response.Success
            ? DsmAuthOutcome.Ok()
            : DsmAuthOutcome.Fail(response.FailureKind, response.Error);
    }

    public virtual async Task<Result> DeleteDsmAuthUserAsync(string? authUserId)
        => (await DeleteDsmAuthUserDetailedAsync(authUserId)).ToResult();

    public virtual async Task<DsmAuthOutcome> DeleteDsmAuthUserDetailedAsync(string? authUserId)
    {
        if (string.IsNullOrWhiteSpace(authUserId))
            return DsmAuthOutcome.Ok();

        var response = await InvokeEdgeFunctionAsync(
            "delete",
            new Dictionary<string, object?>
            {
                ["auth_user_id"] = authUserId.Trim()
            });

        return response.Success
            ? DsmAuthOutcome.Ok()
            : DsmAuthOutcome.Fail(response.FailureKind, response.Error);
    }

    public virtual async Task<Result> UpdateDsmAuthUserPasswordAsync(string? authUserId, string newPassword)
        => (await UpdateDsmAuthUserPasswordDetailedAsync(authUserId, newPassword)).ToResult();

    public virtual async Task<DsmAuthOutcome> UpdateDsmAuthUserPasswordDetailedAsync(string? authUserId, string newPassword)
    {
        if (string.IsNullOrWhiteSpace(authUserId))
            return DsmAuthOutcome.Fail(DsmCloudAuthFailureKind.Validation, "No Supabase Auth User ID is linked to this DSM profile.");

        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 6)
            return DsmAuthOutcome.Fail(DsmCloudAuthFailureKind.Validation, "Password must be at least 6 characters.");

        var response = await InvokeEdgeFunctionAsync(
            "update_password",
            new Dictionary<string, object?>
            {
                ["auth_user_id"] = authUserId.Trim(),
                ["new_password"] = newPassword // Preserve exact characters; do NOT trim passwords
            });

        return response.Success
            ? DsmAuthOutcome.Ok()
            : DsmAuthOutcome.Fail(response.FailureKind, response.Error);
    }

    public virtual async Task<Result> UpdateDsmAuthUserProfileAsync(
        string? authUserId,
        string fullName,
        string employeeCode,
        string? mobileNumber = null,
        string? personalEmail = null,
        string? newPassword = null)
        => (await UpdateDsmAuthUserProfileDetailedAsync(authUserId, fullName, employeeCode, mobileNumber, personalEmail, newPassword)).ToResult();

    public virtual async Task<DsmAuthOutcome> UpdateDsmAuthUserProfileDetailedAsync(
        string? authUserId,
        string fullName,
        string employeeCode,
        string? mobileNumber = null,
        string? personalEmail = null,
        string? newPassword = null)
    {
        if (string.IsNullOrWhiteSpace(authUserId))
            return DsmAuthOutcome.Fail(DsmCloudAuthFailureKind.Validation, "No Supabase Auth User ID is linked to this DSM profile.");

        if (newPassword != null && newPassword.Length < 6)
            return DsmAuthOutcome.Fail(DsmCloudAuthFailureKind.Validation, "Password must be at least 6 characters.");

        var fields = new Dictionary<string, object?>
        {
            ["auth_user_id"] = authUserId.Trim(),
            ["full_name"] = fullName?.Trim() ?? string.Empty,
            ["employee_code"] = employeeCode?.Trim() ?? string.Empty,
            ["personal_email"] = personalEmail?.Trim() ?? string.Empty
        };

        if (!string.IsNullOrWhiteSpace(mobileNumber))
        {
            fields["mobile_number"] = mobileNumber.Trim();
        }

        if (newPassword != null)
        {
            fields["new_password"] = newPassword; // Exact string, untouched
        }

        var response = await InvokeEdgeFunctionAsync("update_profile", fields);
        return response.Success
            ? DsmAuthOutcome.Ok()
            : DsmAuthOutcome.Fail(response.FailureKind, response.Error);
    }

    private sealed class EdgeAdminResponse
    {
        public bool Success { get; set; }
        public string? AuthUserId { get; set; }
        public string? Code { get; set; }
        public string? Error { get; set; }
    }

    private async Task<DsmAuthOutcome<EdgeAdminResponse>> InvokeEdgeFunctionAsync(string action, Dictionary<string, object?> fields)
    {
        try
        {
            if (_authService == null || _authService.CurrentUser == null)
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.PermissionDenied,
                    "Authentication is required before administering DSM accounts.");

            if (!(_authService.IsManager || _authService.IsOwner || _authService.IsDeveloper))
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.PermissionDenied,
                    "Only authorized Manager, Owner, or Developer users can manage DSM accounts.");

            if (_capabilityService != null)
            {
                var capCheck = _capabilityService.EnsureCanManageDsmAccounts("DSM account administration");
                if (!capCheck.Success)
                    return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                        DsmCloudAuthFailureKind.PermissionDenied,
                        capCheck.Error ?? "This workstation is not permitted to administer DSM accounts.");
            }

            var settings = await _syncConfigService.GetSettingsAsync();
            if (!settings.SyncEnabled)
            {
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.SyncDisabled,
                    "Cloud sync is disabled on this computer. Account changes will remain local (pending cloud provisioning) until cloud sync is enabled.");
            }

            if (string.IsNullOrWhiteSpace(settings.SupabaseUrl) || string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.Unconfigured,
                    "Cloud connection is not configured on this computer. Pair or configure cloud sync first.");

            if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(settings.SupabaseApiKey))
            {
                _logger.Error("Blocked DSM auth request because client API key appears to be a privileged service_role key.");
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.PermissionDenied,
                    "Invalid client configuration: privileged keys cannot be used on desktop clients.");
            }

            if (string.IsNullOrWhiteSpace(settings.StationId) || string.IsNullOrWhiteSpace(settings.MachineId))
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.Unconfigured,
                    "Station ID and Machine ID are required before contacting the authentication service.");

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var cleanMachine = settings.MachineId.Trim();
            var sessions = _operatorSessionService ?? _syncConfigService.OperatorSessionService;

            bool hasCloudOpSession = false;
            DesktopOperatorCredential? desktopCred = null;

            if (_authService.IsDeveloper)
            {
                if (sessions?.CurrentDeveloperSession == null)
                {
                    return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                        DsmCloudAuthFailureKind.DeveloperSessionRequired,
                        "Developer cloud session required. Sign in to Developer Cloud Auth in Developer Control Center before administering DSM accounts.");
                }
            }
            else
            {
                hasCloudOpSession =
                    sessions?.CurrentOperatorSession != null &&
                    string.Equals(sessions.CurrentOperatorSession.StationId, normStation, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(sessions.CurrentOperatorSession.MachineId, cleanMachine, StringComparison.OrdinalIgnoreCase);

                desktopCred = sessions?.CurrentDesktopCredential;
                bool hasDesktopOpCred =
                    desktopCred != null &&
                    !string.IsNullOrWhiteSpace(desktopCred.Username) &&
                    !string.IsNullOrEmpty(desktopCred.Pin) &&
                    !string.Equals(desktopCred.Role, "Developer", StringComparison.OrdinalIgnoreCase);

                if (!hasCloudOpSession && !hasDesktopOpCred)
                {
                    return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                        DsmCloudAuthFailureKind.OperatorSessionMissingOrExpired,
                        "Operator cloud session is missing or expired. Unlock password/account access using your Manager or Owner PIN.");
                }
            }

            var actorUsername = (!hasCloudOpSession && !_authService.IsDeveloper && desktopCred != null)
                ? desktopCred.Username
                : _authService.CurrentUser.Username;

            var payload = new Dictionary<string, object?>(fields)
            {
                ["action"] = action,
                ["station_id"] = normStation,
                ["machine_id"] = cleanMachine,
                ["actor_username"] = actorUsername
            };

            if (!hasCloudOpSession && !_authService.IsDeveloper && desktopCred != null && !string.IsNullOrEmpty(desktopCred.Pin))
            {
                payload["operator_pin"] = desktopCred.Pin;
            }

            var payloadJson = JsonConvert.SerializeObject(payload);
            using var response = await EdgeFunctionTransport.PostSignedAsync(
                _supabaseHttpClient,
                SharedFallbackHttpClient,
                _syncConfigService.IdentityProvider,
                sessions,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                EdgeFunctionName,
                action,
                normStation,
                cleanMachine,
                payloadJson,
                preferDeveloperJwt: _authService.IsDeveloper,
                includeDeviceSignature: true);

            var respContent = await response.Content.ReadAsStringAsync();
            EdgeAdminResponse? parsed = null;
            if (!string.IsNullOrWhiteSpace(respContent))
            {
                try
                {
                    var obj = JObject.Parse(respContent);
                    parsed = new EdgeAdminResponse
                    {
                        Success = obj["success"]?.Value<bool>() ?? false,
                        AuthUserId = obj["authUserId"]?.Value<string>(),
                        Code = obj["code"]?.Value<string>(),
                        Error = obj["error"]?.Value<string>() ?? obj["message"]?.Value<string>()
                    };
                }
                catch
                {
                    // Non-JSON gateway / HTML error fallback
                }
            }

            if (response.IsSuccessStatusCode && parsed?.Success == true)
                return DsmAuthOutcome<EdgeAdminResponse>.Ok(parsed);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.Warning("DSM auth Edge Function returned 404 for station {StationId} action {Action}", normStation, action);
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.CloudServiceNotConfigured,
                    "Authentication service ('dsm-auth-admin') is not deployed on Supabase yet. Ask support to deploy the Edge Function.");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden &&
                !settings.MultiComputerEnabled &&
                (string.Equals(parsed?.Code, "DEVICE_NOT_REGISTERED", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parsed?.Code, "DEVICE_KEY_NOT_ENROLLED", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.Warning(
                    "Workstation device auth is not configured on Supabase for single-computer station {StationId} ({Code}).",
                    normStation, parsed?.Code);
                return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                    DsmCloudAuthFailureKind.CloudServiceNotConfigured,
                    parsed?.Error ?? "Cloud device/operator administration is not configured on this station yet.");
            }

            var message = !string.IsNullOrWhiteSpace(parsed?.Error)
                ? parsed!.Error!
                : $"Authentication service returned HTTP {(int)response.StatusCode} ({response.StatusCode}).";

            var kind = ClassifyHttpFailure(response.StatusCode, parsed?.Code, message);

            _logger.Warning(
                "DSM auth action {Action} failed for station {StationId} machine {MachineId}: HTTP {StatusCode} Code={Code} Kind={FailureKind}",
                action, normStation, cleanMachine, (int)response.StatusCode, parsed?.Code ?? "NONE", kind);

            return DsmAuthOutcome<EdgeAdminResponse>.Fail(kind, message);
        }
        catch (TaskCanceledException)
        {
            return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                DsmCloudAuthFailureKind.NetworkUnavailable,
                "Authentication service request timed out. Please check your internet connection and retry.");
        }
        catch (HttpRequestException ex)
        {
            _logger.Warning(ex, "Network error while calling DSM auth Edge Function for action {Action}", action);
            return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                DsmCloudAuthFailureKind.NetworkUnavailable,
                "Network error while reaching cloud authentication service. Please check your connection and retry.");
        }
        catch (Exception ex) when (ex is SocketException || ex is IOException || ex.InnerException is HttpRequestException || ex.InnerException is SocketException)
        {
            _logger.Warning(ex, "Transport error while calling DSM auth Edge Function for action {Action}", action);
            return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                DsmCloudAuthFailureKind.NetworkUnavailable,
                "Network error while reaching cloud authentication service. Please check your connection and retry.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Unexpected error in DsmAuthAdminService for action {Action}", action);
            return DsmAuthOutcome<EdgeAdminResponse>.Fail(
                DsmCloudAuthFailureKind.UnexpectedError,
                $"Authentication error: {ex.Message}");
        }
    }

    private DsmCloudAuthFailureKind ClassifyHttpFailure(HttpStatusCode statusCode, string? code, string message)
    {
        if (statusCode == HttpStatusCode.Unauthorized || statusCode == HttpStatusCode.Forbidden)
        {
            if (string.Equals(code, "OPERATOR_SESSION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "OPERATOR_SESSION_EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "OPERATOR_TOKEN_INVALID", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "OPERATOR_TOKEN_EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("operator session", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("operator token", StringComparison.OrdinalIgnoreCase))
            {
                return _authService?.IsDeveloper == true
                    ? DsmCloudAuthFailureKind.DeveloperSessionRequired
                    : DsmCloudAuthFailureKind.OperatorSessionMissingOrExpired;
            }

            if (string.Equals(code, "DEVELOPER_SESSION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("Developer", StringComparison.OrdinalIgnoreCase))
            {
                return DsmCloudAuthFailureKind.DeveloperSessionRequired;
            }
        }

        if (statusCode == HttpStatusCode.BadGateway ||
            statusCode == HttpStatusCode.ServiceUnavailable ||
            statusCode == HttpStatusCode.GatewayTimeout)
        {
            return DsmCloudAuthFailureKind.NetworkUnavailable;
        }

        return DsmCloudAuthFailureKind.ServerRejected;
    }
}
