using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace FuelPro.Sync.Security;

/// <summary>
/// Shared signed HTTP dispatch helper for PyroSync Edge Functions.
/// Handles service_role key guards, raw-body ECDSA P-256 request signing,
/// and independent Operator / Developer authorization headers.
/// </summary>
public static class EdgeFunctionTransport
{
    public static async Task<HttpResponseMessage> PostSignedAsync(
        SupabaseHttpClient? supabaseHttpClient,
        HttpClient? fallbackHttpClient,
        IInstallationIdentityProvider identityProvider,
        IOperatorSessionService? operatorSessionService,
        string supabaseUrl,
        string supabaseAnonKey,
        string functionName,
        string action,
        string stationId,
        string machineId,
        string rawJsonBody,
        bool preferDeveloperJwt = true,
        bool includeDeviceSignature = true)
    {
        if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(supabaseAnonKey))
            throw new InvalidOperationException("Supabase URL and anon API key are required.");

        if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(supabaseAnonKey))
            throw new InvalidOperationException("Security violation: privileged service_role keys cannot be used on desktop clients.");

        var cleanFunction = functionName.TrimStart('/');
        var functionPath = $"/functions/v1/{cleanFunction}";
        var cleanUrl = supabaseUrl.Trim().TrimEnd('/');
        var cleanAnon = supabaseAnonKey.Trim();
        var normStation = (stationId ?? string.Empty).Trim().ToUpperInvariant();
        var cleanMachine = (machineId ?? string.Empty).Trim();

        var devSess = preferDeveloperJwt ? operatorSessionService?.CurrentDeveloperSession : null;
        if (devSess == null && operatorSessionService != null && !string.IsNullOrWhiteSpace(normStation) && !string.IsNullOrWhiteSpace(cleanMachine))
        {
            var curOp = operatorSessionService.CurrentOperatorSession;
            bool needsRenewal = curOp == null ||
                !string.Equals(curOp.StationId, normStation, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(curOp.MachineId, cleanMachine, StringComparison.OrdinalIgnoreCase) ||
                curOp.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddSeconds(30);

            if (needsRenewal && operatorSessionService.CurrentDesktopCredential != null)
            {
                await operatorSessionService.EnsureActiveOperatorSessionAsync(
                    cleanUrl, cleanAnon, normStation, cleanMachine, forceRefresh: false).ConfigureAwait(false);
            }
        }

        var response = await SendOnceAsync(
            supabaseHttpClient, fallbackHttpClient, identityProvider, operatorSessionService,
            cleanUrl, cleanAnon, cleanFunction, functionPath, action, normStation, cleanMachine, rawJsonBody,
            preferDeveloperJwt, includeDeviceSignature).ConfigureAwait(false);

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized &&
            devSess == null &&
            operatorSessionService?.CurrentDesktopCredential != null &&
            !string.IsNullOrWhiteSpace(normStation) &&
            !string.IsNullOrWhiteSpace(cleanMachine))
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (body.Contains("OPERATOR_SESSION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("OPERATOR_SESSION_INVALID", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("OPERATOR_SESSION_EXPIRED", StringComparison.OrdinalIgnoreCase))
            {
                operatorSessionService.InvalidateOperatorSession("OPERATOR_SESSION_EXPIRED");
                var renewRes = await operatorSessionService.EnsureActiveOperatorSessionAsync(
                    cleanUrl, cleanAnon, normStation, cleanMachine, forceRefresh: true).ConfigureAwait(false);
                if (renewRes.Success)
                {
                    response.Dispose();
                    response = await SendOnceAsync(
                        supabaseHttpClient, fallbackHttpClient, identityProvider, operatorSessionService,
                        cleanUrl, cleanAnon, cleanFunction, functionPath, action, normStation, cleanMachine, rawJsonBody,
                        preferDeveloperJwt, includeDeviceSignature).ConfigureAwait(false);
                }
                else
                {
                    response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }
            }
            else
            {
                response.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
        }

        return response;
    }

    private static async Task<HttpResponseMessage> SendOnceAsync(
        SupabaseHttpClient? supabaseHttpClient,
        HttpClient? fallbackHttpClient,
        IInstallationIdentityProvider identityProvider,
        IOperatorSessionService? operatorSessionService,
        string cleanUrl,
        string cleanAnon,
        string cleanFunction,
        string functionPath,
        string action,
        string normStation,
        string cleanMachine,
        string rawJsonBody,
        bool preferDeveloperJwt,
        bool includeDeviceSignature)
    {
        SignedDeviceRequest? signed = null;
        if (includeDeviceSignature)
        {
            signed = identityProvider.SignEdgeRequest(functionPath, action, normStation, cleanMachine, rawJsonBody);
        }

        string bearerToken = cleanAnon;
        var devSess = preferDeveloperJwt ? operatorSessionService?.CurrentDeveloperSession : null;
        if (devSess != null && !string.IsNullOrWhiteSpace(devSess.AccessToken))
        {
            bearerToken = devSess.AccessToken;
        }

        var opSess = operatorSessionService?.CurrentOperatorSession;
        string? operatorToken = null;
        if (opSess != null &&
            string.Equals(opSess.StationId, normStation, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(opSess.MachineId, cleanMachine, StringComparison.OrdinalIgnoreCase))
        {
            operatorToken = opSess.OperatorToken;
        }

        Action<HttpRequestMessage> customize = req =>
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (signed != null)
            {
                DeviceRequestSigner.AttachSignedHeaders(req, signed);
            }
            if (!string.IsNullOrWhiteSpace(operatorToken))
            {
                req.Headers.Remove("X-PyroSync-Operator-Token");
                req.Headers.Add("X-PyroSync-Operator-Token", operatorToken);
            }
        };

        if (supabaseHttpClient != null)
        {
            supabaseHttpClient.Configure(cleanUrl, cleanAnon);
            return await supabaseHttpClient.SendFunctionRequestAsync(cleanFunction, HttpMethod.Post, rawJsonBody, customize).ConfigureAwait(false);
        }

        var client = fallbackHttpClient ?? throw new ArgumentNullException(nameof(fallbackHttpClient));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{cleanUrl}{functionPath}");
        req.Headers.Add("apikey", cleanAnon);
        req.Content = new StringContent(rawJsonBody, Encoding.UTF8, "application/json");
        customize(req);
        return await client.SendAsync(req).ConfigureAwait(false);
    }
}
