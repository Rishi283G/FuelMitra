using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace FuelPro.Sync;

public class SupabaseHttpClient
{
    private readonly HttpClient _client;
    private readonly ILogger _logger = Log.ForContext<SupabaseHttpClient>();
    private string _url = string.Empty;
    private string _apiKey = string.Empty;
    private static readonly AsyncLocal<CancellationToken> AmbientCancellationToken = new();

    public IDisposable BeginCancellationScope(CancellationToken cancellationToken)
    {
        var previous = AmbientCancellationToken.Value;
        AmbientCancellationToken.Value = cancellationToken;
        return new CancellationScopeHandle(previous);
    }

    private sealed class CancellationScopeHandle : IDisposable
    {
        private readonly CancellationToken _previous;
        private bool _disposed;
        public CancellationScopeHandle(CancellationToken previous) => _previous = previous;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            AmbientCancellationToken.Value = _previous;
        }
    }

    public static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (connectionContext, cancellationToken) =>
            {
                var host = connectionContext.DnsEndPoint.Host;
                var port = connectionContext.DnsEndPoint.Port;
                
                var addresses = await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken);
                var ipv4Addresses = addresses.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToArray();
                
                if (ipv4Addresses.Length == 0)
                {
                    ipv4Addresses = addresses;
                }

                System.Net.Sockets.Socket? socket = null;
                Exception? lastException = null;
                
                foreach (var address in ipv4Addresses)
                {
                    socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                    socket.NoDelay = true;
                    try
                    {
                        await socket.ConnectAsync(new System.Net.IPEndPoint(address, port), cancellationToken);
                        lastException = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastException = ex;
                        socket.Dispose();
                        socket = null;
                    }
                }

                if (socket == null)
                {
                    throw lastException ?? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
                }

                return new System.Net.Sockets.NetworkStream(socket, true);
            }
        };
        return new HttpClient(handler) { Timeout = timeout };
    }

    public SupabaseHttpClient()
        : this(CreateHttpClient(TimeSpan.FromSeconds(30)))
    {
    }

    public SupabaseHttpClient(HttpClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public void Configure(string url, string apiKey)
    {
        _url = url.TrimEnd('/');
        _apiKey = apiKey;
    }

    public async Task<HttpResponseMessage> SendRequestAsync(HttpMethod method, string endpoint, string? jsonBody = null, bool isUpsert = false, string? onConflict = null, bool returnRepresentation = false)
    {
        if (string.IsNullOrEmpty(_url) || string.IsNullOrEmpty(_apiKey))
        {
            throw new InvalidOperationException("Supabase HTTP client is not configured");
        }

        var requestUrl = $"{_url}/rest/v1/{endpoint}";

        // If onConflict is specified, append it as a query parameter for PostgREST
        if (isUpsert && !string.IsNullOrEmpty(onConflict))
        {
            var separator = requestUrl.Contains('?') ? "&" : "?";
            requestUrl += $"{separator}on_conflict={onConflict}";
        }

        var request = new HttpRequestMessage(method, requestUrl);

        request.Headers.Add("apikey", _apiKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        if (isUpsert && returnRepresentation)
        {
            request.Headers.Add("Prefer", "resolution=merge-duplicates,return=representation");
        }
        else if (isUpsert)
        {
            // PostgREST upsert headers
            request.Headers.Add("Prefer", "resolution=merge-duplicates");
        }
        else if (returnRepresentation)
        {
            request.Headers.Add("Prefer", "return=representation");
        }

        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        _logger.Debug("Sending {Method} request to {Url}", method, requestUrl);
        
        var response = await _client.SendAsync(request, AmbientCancellationToken.Value);
        return response;
    }

    public Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request)
    {
        return _client.SendAsync(request, AmbientCancellationToken.Value);
    }

    public Task<HttpResponseMessage> SendFunctionRequestAsync(string functionName, HttpMethod method, string? jsonBody = null)
        => SendFunctionRequestAsync(functionName, method, jsonBody, null);

    public async Task<HttpResponseMessage> SendFunctionRequestAsync(
        string functionName,
        HttpMethod method,
        string? jsonBody,
        Action<HttpRequestMessage>? customizeRequest)
    {
        if (string.IsNullOrEmpty(_url) || string.IsNullOrEmpty(_apiKey))
        {
            throw new InvalidOperationException("Supabase HTTP client is not configured");
        }

        var cleanFunctionName = functionName.TrimStart('/');
        var requestUrl = $"{_url}/functions/v1/{cleanFunctionName}";
        using var request = new HttpRequestMessage(method, requestUrl);
        request.Headers.Add("apikey", _apiKey);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);

        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        customizeRequest?.Invoke(request);

        _logger.Debug("Sending {Method} Edge Function request to {Url}", method, requestUrl);
        return await _client.SendAsync(request);
    }
}
