using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace FuelPro.Sync.Security;

public sealed record OperatorCloudSession(
    string OperatorToken,
    string Username,
    string ResolvedRole,
    string StationId,
    string MachineId,
    DateTimeOffset ExpiresAtUtc);

public sealed record DeveloperCloudSession(
    string AccessToken,
    string Email,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Ephemeral in-memory operator PIN captured at desktop login or Password Unlock
/// for stations without enrolled StationOperators/StationDevices.
/// Never written to SQLite or logged.
/// </summary>
public sealed record DesktopOperatorCredential(
    string Username,
    string Pin,
    string Role,
    DateTimeOffset CapturedAtUtc);

public interface IOperatorSessionService
{
    OperatorCloudSession? CurrentOperatorSession { get; }
    DeveloperCloudSession? CurrentDeveloperSession { get; }
    DesktopOperatorCredential? CurrentDesktopCredential { get; }
    string? LastOperatorAuthError { get; }
    string? LastOperatorAuthFailureCode { get; }
    bool LastOperatorAuthWasNetworkFailure { get; }

    void ClearSessions();
    void ClearDeveloperSession();
    void SetOperatorSession(OperatorCloudSession session);
    void SetDeveloperSession(DeveloperCloudSession session);
    void SetDesktopOperatorCredential(string username, string pin, string role);
    void RecordOperatorAuthAttemptOutcome(bool success, string? failureCode = null, string? error = null, bool wasNetworkFailure = false);

    Task<Result<OperatorCloudSession>> AuthenticateOperatorWithPinAsync(
        string supabaseUrl,
        string supabaseAnonKey,
        string stationId,
        string machineId,
        string username,
        string pin);

    Task<Result<DeveloperCloudSession>> AuthenticateDeveloperAsync(
        string supabaseUrl,
        string supabaseAnonKey,
        string email,
        string password);

    Task<Result<OperatorCloudSession>> EnsureActiveOperatorSessionAsync(
        string supabaseUrl,
        string supabaseAnonKey,
        string stationId,
        string machineId,
        bool forceRefresh = false)
        => Task.FromResult(Result<OperatorCloudSession>.Fail("Operator session renewal not supported."));

    void InvalidateOperatorSession(string? reasonCode = null) { }
}

/// <summary>
/// Holds short-lived, memory-only server-verified operator and developer cloud tokens.
/// Never persisted to SQLite or logged.
/// </summary>
public sealed class CloudOperatorSessionService : IOperatorSessionService
{
    private readonly IInstallationIdentityProvider _identityProvider;
    private readonly SupabaseHttpClient? _supabaseHttpClient;
    private readonly HttpClient _fallbackClient;
    private readonly object _lock = new();
    private readonly System.Threading.SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ILogger _logger = Log.ForContext<CloudOperatorSessionService>();

    private OperatorCloudSession? _operatorSession;
    private DeveloperCloudSession? _developerSession;
    private DesktopOperatorCredential? _desktopCredential;
    private string? _lastOperatorAuthError;
    private string? _lastOperatorAuthFailureCode;
    private bool _lastOperatorAuthWasNetworkFailure;
    private DateTimeOffset _lastNonNetworkFailureUtc = DateTimeOffset.MinValue;

    public CloudOperatorSessionService(
        IInstallationIdentityProvider identityProvider,
        SupabaseHttpClient? supabaseHttpClient = null,
        HttpClient? httpClient = null)
    {
        _identityProvider = identityProvider ?? throw new ArgumentNullException(nameof(identityProvider));
        _supabaseHttpClient = supabaseHttpClient;
        _fallbackClient = httpClient ?? SupabaseHttpClient.CreateHttpClient(TimeSpan.FromSeconds(30));
    }

    public OperatorCloudSession? CurrentOperatorSession
    {
        get
        {
            lock (_lock)
            {
                if (_operatorSession != null && _operatorSession.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddSeconds(10))
                {
                    _operatorSession = null;
                }
                return _operatorSession;
            }
        }
    }

    public DeveloperCloudSession? CurrentDeveloperSession
    {
        get
        {
            lock (_lock)
            {
                if (_developerSession != null && _developerSession.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddSeconds(10))
                {
                    _developerSession = null;
                }
                return _developerSession;
            }
        }
    }

    public string? LastOperatorAuthError
    {
        get { lock (_lock) { return _lastOperatorAuthError; } }
    }

    public DesktopOperatorCredential? CurrentDesktopCredential
    {
        get { lock (_lock) { return _desktopCredential; } }
    }

    public string? LastOperatorAuthFailureCode
    {
        get { lock (_lock) { return _lastOperatorAuthFailureCode; } }
    }

    public bool LastOperatorAuthWasNetworkFailure
    {
        get { lock (_lock) { return _lastOperatorAuthWasNetworkFailure; } }
    }

    public void InvalidateOperatorSession(string? reasonCode = null)
    {
        lock (_lock)
        {
            _operatorSession = null;
            if (!string.IsNullOrWhiteSpace(reasonCode))
            {
                _lastOperatorAuthFailureCode = reasonCode;
            }
        }
    }

    public async Task<Result<OperatorCloudSession>> EnsureActiveOperatorSessionAsync(
        string supabaseUrl,
        string supabaseAnonKey,
        string stationId,
        string machineId,
        bool forceRefresh = false)
    {
        var normStation = (stationId ?? string.Empty).Trim().ToUpperInvariant();
        var cleanMachine = (machineId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(supabaseAnonKey) ||
            string.IsNullOrWhiteSpace(normStation) || string.IsNullOrWhiteSpace(cleanMachine))
        {
            return Result<OperatorCloudSession>.Fail("Cloud configuration and station/machine identity are required.");
        }

        if (!forceRefresh)
        {
            var existing = CurrentOperatorSession;
            if (existing != null &&
                string.Equals(existing.StationId, normStation, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.MachineId, cleanMachine, StringComparison.OrdinalIgnoreCase) &&
                existing.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(30))
            {
                return Result<OperatorCloudSession>.Ok(existing);
            }
        }

        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!forceRefresh)
            {
                var existing = CurrentOperatorSession;
                if (existing != null &&
                    string.Equals(existing.StationId, normStation, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.MachineId, cleanMachine, StringComparison.OrdinalIgnoreCase) &&
                    existing.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(30))
                {
                    return Result<OperatorCloudSession>.Ok(existing);
                }
            }

            var cred = CurrentDesktopCredential;
            if (cred == null || string.IsNullOrWhiteSpace(cred.Username) || string.IsNullOrEmpty(cred.Pin))
            {
                return Result<OperatorCloudSession>.Fail("No desktop operator credential available for cloud session renewal. Please log in again.");
            }

            if (!forceRefresh &&
                _lastNonNetworkFailureUtc != DateTimeOffset.MinValue &&
                DateTimeOffset.UtcNow - _lastNonNetworkFailureUtc < TimeSpan.FromSeconds(15) &&
                (_lastOperatorAuthFailureCode is "INVALID_OPERATOR_CREDENTIALS" or "DEVICE_REVOKED" or "DEVICE_NOT_REGISTERED"))
            {
                return Result<OperatorCloudSession>.Fail(_lastOperatorAuthError ?? "Operator cloud session renewal paused after rejection.");
            }

            try
            {
                var authRes = await AuthenticateOperatorWithPinAsync(
                    supabaseUrl,
                    supabaseAnonKey,
                    normStation,
                    cleanMachine,
                    cred.Username,
                    cred.Pin).ConfigureAwait(false);

                if (authRes.Success && authRes.Data != null)
                {
                    lock (_lock)
                    {
                        _lastNonNetworkFailureUtc = DateTimeOffset.MinValue;
                    }
                    _logger.Information("Renewed operator cloud session for '{User}' on {Station}/{Machine} (expires {Exp:O}).",
                        authRes.Data.Username, normStation, cleanMachine, authRes.Data.ExpiresAtUtc);
                }
                else
                {
                    lock (_lock)
                    {
                        _lastNonNetworkFailureUtc = DateTimeOffset.UtcNow;
                    }
                }
                return authRes;
            }
            catch (Exception ex)
            {
                return Result<OperatorCloudSession>.Fail(ex.Message);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void ClearSessions()
    {
        lock (_lock)
        {
            _operatorSession = null;
            _developerSession = null;
            _desktopCredential = null;
            _lastOperatorAuthError = null;
            _lastOperatorAuthFailureCode = null;
            _lastOperatorAuthWasNetworkFailure = false;
        }
    }

    public void SetDesktopOperatorCredential(string username, string pin, string role)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(pin))
            return;
        if (string.Equals(role?.Trim(), "Developer", StringComparison.OrdinalIgnoreCase))
            return;

        lock (_lock)
        {
            _desktopCredential = new DesktopOperatorCredential(username.Trim(), pin, role?.Trim() ?? string.Empty, DateTimeOffset.UtcNow);
        }
    }

    public void ClearDeveloperSession()
    {
        lock (_lock)
        {
            _developerSession = null;
        }
    }

    public void SetOperatorSession(OperatorCloudSession session)
    {
        lock (_lock)
        {
            _operatorSession = session;
            _lastOperatorAuthError = null;
            _lastOperatorAuthFailureCode = null;
            _lastOperatorAuthWasNetworkFailure = false;
        }
    }

    public void RecordOperatorAuthAttemptOutcome(bool success, string? failureCode = null, string? error = null, bool wasNetworkFailure = false)
    {
        lock (_lock)
        {
            if (success)
            {
                _lastOperatorAuthError = null;
                _lastOperatorAuthFailureCode = null;
                _lastOperatorAuthWasNetworkFailure = false;
            }
            else
            {
                _lastOperatorAuthFailureCode = failureCode;
                _lastOperatorAuthError = error;
                _lastOperatorAuthWasNetworkFailure = wasNetworkFailure;
            }
        }
    }

    public void SetDeveloperSession(DeveloperCloudSession session)
    {
        lock (_lock)
        {
            _developerSession = session;
        }
    }

    public async Task<Result<OperatorCloudSession>> AuthenticateOperatorWithPinAsync(
        string supabaseUrl,
        string supabaseAnonKey,
        string stationId,
        string machineId,
        string username,
        string pin)
    {
        if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(supabaseAnonKey))
            return Result<OperatorCloudSession>.Fail("Cloud endpoint is not configured.");
        if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(supabaseAnonKey))
            return Result<OperatorCloudSession>.Fail("Security violation: service_role keys cannot be used on desktop clients.");

        var normStation = stationId.Trim().ToUpperInvariant();
        var cleanMachine = machineId.Trim();
        var bodyObj = new Dictionary<string, object?>
        {
            ["action"] = "verify_operator",
            ["station_id"] = normStation,
            ["machine_id"] = cleanMachine,
            ["operator_username"] = username.Trim(),
            ["operator_pin"] = pin
        };
        var rawBody = JsonConvert.SerializeObject(bodyObj);
        var signed = _identityProvider.SignEdgeRequest(
            "/functions/v1/station-device-admin",
            "verify_operator",
            normStation,
            cleanMachine,
            rawBody);

        var baseUrl = supabaseUrl.Trim().TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/functions/v1/station-device-admin");
        req.Headers.Add("apikey", supabaseAnonKey.Trim());
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", supabaseAnonKey.Trim());
        DeviceRequestSigner.AttachSignedHeaders(req, signed);
        req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");

        try
        {
            var resp = await SendAsync(req);
            var respBody = await resp.Content.ReadAsStringAsync();
            JObject? parsed = TryParseJson(respBody);

            if (!resp.IsSuccessStatusCode || parsed?["success"]?.Value<bool>() != true)
            {
                var code = parsed?["code"]?.ToString();
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound &&
                    (string.IsNullOrWhiteSpace(code) || string.Equals(code, "NOT_FOUND", StringComparison.OrdinalIgnoreCase)))
                {
                    code = "EDGE_FUNCTION_NOT_DEPLOYED";
                }
                var err = parsed?["error"]?.ToString()
                    ?? parsed?["message"]?.ToString()
                    ?? (resp.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? "Cloud operator authentication service ('station-device-admin') is not deployed yet."
                        : $"Operator verification failed (HTTP {(int)resp.StatusCode}).");
                RecordOperatorAuthAttemptOutcome(false, code, err, wasNetworkFailure: false);
                return Result<OperatorCloudSession>.Fail(err);
            }

            var token = parsed["operator_token"]?.ToString();
            var role = parsed["resolved_role"]?.ToString() ?? string.Empty;
            var resolvedUser = parsed["username"]?.ToString() ?? username.Trim();
            var expiresAt = DateTimeOffset.TryParse(parsed["expires_at"]?.ToString(), out var dt)
                ? dt
                : DateTimeOffset.UtcNow.AddMinutes(30);

            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(role))
            {
                const string incompleteMsg = "Server returned incomplete operator session.";
                RecordOperatorAuthAttemptOutcome(false, "INCOMPLETE_SESSION", incompleteMsg, wasNetworkFailure: false);
                return Result<OperatorCloudSession>.Fail(incompleteMsg);
            }

            var session = new OperatorCloudSession(token, resolvedUser, role, normStation, cleanMachine, expiresAt);
            SetOperatorSession(session);
            return Result<OperatorCloudSession>.Ok(session);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
                                     ex is System.Net.Sockets.SocketException ||
                                     ex is TaskCanceledException ||
                                     ex is System.IO.IOException ||
                                     ex.InnerException is HttpRequestException ||
                                     ex.InnerException is System.Net.Sockets.SocketException)
        {
            const string netErr = "Cloud operator authentication unreachable due to network error.";
            RecordOperatorAuthAttemptOutcome(false, "NETWORK_UNAVAILABLE", netErr, wasNetworkFailure: true);
            throw;
        }
    }

    public async Task<Result<DeveloperCloudSession>> AuthenticateDeveloperAsync(
        string supabaseUrl,
        string supabaseAnonKey,
        string email,
        string password)
    {
        if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(supabaseAnonKey))
            return Result<DeveloperCloudSession>.Fail("Supabase URL and Anon API Key are required.");
        if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(supabaseAnonKey))
            return Result<DeveloperCloudSession>.Fail("Security violation: service_role keys cannot be used on desktop clients.");
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            return Result<DeveloperCloudSession>.Fail("Developer email and password are required.");

        var baseUrl = supabaseUrl.Trim().TrimEnd('/');
        var body = JsonConvert.SerializeObject(new { email = email.Trim(), password });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/v1/token?grant_type=password");
        req.Headers.Add("apikey", supabaseAnonKey.Trim());
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        var resp = await SendAsync(req);
        var respBody = await resp.Content.ReadAsStringAsync();
        JObject? parsed = TryParseJson(respBody);

        if (!resp.IsSuccessStatusCode)
        {
            var msg = parsed?["error_description"]?.ToString()
                      ?? parsed?["msg"]?.ToString()
                      ?? parsed?["error"]?.ToString()
                      ?? $"Developer login failed (HTTP {(int)resp.StatusCode}).";
            return Result<DeveloperCloudSession>.Fail(msg);
        }

        var accessToken = parsed?["access_token"]?.ToString();
        var expiresIn = parsed?["expires_in"]?.Value<int?>() ?? 3600;
        var userRole = parsed?["user"]?["app_metadata"]?["role"]?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(accessToken))
            return Result<DeveloperCloudSession>.Fail("Authentication response did not return an access token.");

        if (!string.Equals(userRole, "DEVELOPER", StringComparison.OrdinalIgnoreCase))
            return Result<DeveloperCloudSession>.Fail("Account does not carry server-verified DEVELOPER authorization.");

        var session = new DeveloperCloudSession(
            accessToken,
            email.Trim(),
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn)));
        SetDeveloperSession(session);
        _logger.Information("Developer cloud session established for {Email}.", email.Trim());
        return Result<DeveloperCloudSession>.Ok(session);
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        if (_supabaseHttpClient != null)
        {
            return _supabaseHttpClient.SendRawAsync(request);
        }
        return _fallbackClient.SendAsync(request);
    }

    private static JObject? TryParseJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JObject.Parse(text); } catch { return null; }
    }
}
