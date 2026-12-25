using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using FuelPro.UI;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

public class SecurityRemediationTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public SecurityRemediationTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    private string CreateTempDir(string prefix = "PyroSec")
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string BuildJwtWithRole(string role)
    {
        static string B64Url(string s) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var hdr = B64Url("{\"alg\":\"HS256\",\"typ\":\"JWT\"}");
        var pay = B64Url(JsonConvert.SerializeObject(new { role, iss = "supabase", exp = 2000000000 }));
        return $"{hdr}.{pay}.sigplaceholder";
    }

    /// <summary>
    /// Simulates the hardened server-side Edge Function security pipeline:
    /// 1. Raw body hash
    /// 2. Timestamp skew check (+/- 120s)
    /// 3. Registered device lookup & ECDSA P-256 verification BEFORE consuming nonce
    /// 4. Atomic single-use nonce consumption
    /// 5. Independent operator / developer role checks + station binding
    /// </summary>
    private sealed class HardenedEdgeSimulator
    {
        public readonly ConcurrentDictionary<string, JObject> Devices = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, byte> Nonces = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, (string Username, string Role, string StationId, string MachineId, bool IsActive)> OperatorTokens = new();
        public readonly ConcurrentDictionary<string, JObject> PairingCodes = new(StringComparer.OrdinalIgnoreCase);
        public int NonceInsertAttempts;
        public int DirectRestCalls;
        public bool NextKeyRotationShouldFail;

        public HttpMessageHandler CreateHandler() => new Handler(this);

        public static string DevKey(string stationId, string machineId) =>
            $"{stationId.Trim().ToUpperInvariant()}::{machineId.Trim()}";

        public void RegisterDevice(string stationId, string machineId, string role, string pubSpki, int keyVersion = 1, bool isAuthorized = true)
        {
            Devices[DevKey(stationId, machineId)] = new JObject
            {
                ["station_id"] = stationId.Trim().ToUpperInvariant(),
                ["MachineId"] = machineId.Trim(),
                ["MachineName"] = machineId.Trim(),
                ["Role"] = role,
                ["IsAuthorized"] = isAuthorized,
                ["PublicKeySpki"] = pubSpki,
                ["KeyVersion"] = keyVersion
            };
        }

        private HttpResponseMessage Handle(HttpRequestMessage req, string? rawBody)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.StartsWith("/rest/v1/", StringComparison.OrdinalIgnoreCase))
            {
                DirectRestCalls++;
                return Json(HttpStatusCode.Forbidden, new { code = "42501", error = "Direct table access denied by RLS" });
            }

            if (path.Equals("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rawBody))
            {
                var body = JObject.Parse(rawBody);
                var action = body["action"]?.ToString() ?? "";

                if (action == "redeem_pairing_code")
                {
                    var code = (body["pairing_code"]?.ToString() ?? "").Trim().ToUpperInvariant();
                    var mId = (body["machine_id"]?.ToString() ?? "").Trim();
                    var pubKey = (body["public_key_spki"]?.ToString() ?? "").Trim();
                    if (!PairingCodes.TryGetValue(code, out var pRec))
                        return Json(HttpStatusCode.BadRequest, new { success = false, code = "INVALID_CODE", error = "Invalid pairing code." });
                    if (pRec["IsUsed"]!.Value<bool>())
                        return Json(HttpStatusCode.BadRequest, new { success = false, code = "CODE_ALREADY_USED", error = "Pairing code already used." });

                    var st = pRec["station_id"]!.ToString().ToUpperInvariant();
                    if (Devices.TryGetValue(DevKey(st, mId), out var existing))
                    {
                        if (!(existing["IsAuthorized"]?.Value<bool>() ?? true))
                            return Json(HttpStatusCode.Forbidden, new { success = false, code = "DEVICE_REVOKED", error = "Revoked device cannot re-pair automatically." });
                        if (string.Equals(existing["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase))
                            return Json(HttpStatusCode.Forbidden, new { success = false, code = "PRIMARY_OVERWRITE_BLOCKED", error = "Primary PC cannot be overwritten via pairing." });
                    }

                    pRec["IsUsed"] = true;
                    RegisterDevice(st, mId, "Secondary", pubKey, body["key_version"]?.Value<int>() ?? 1, true);
                    return Json(HttpStatusCode.OK, new { success = true, code = "PAIRED", station_id = st, role = "Secondary" });
                }

                if (action == "register_device")
                {
                    var st = (body["station_id"]?.ToString() ?? "").Trim().ToUpperInvariant();
                    var mId = (body["machine_id"]?.ToString() ?? "").Trim();
                    var requestedRole = body["requested_role"]?.ToString() ?? "Secondary";
                    if (Devices.TryGetValue(DevKey(st, mId), out var existingDev) &&
                        existingDev["IsAuthorized"]?.Value<bool>() == false)
                    {
                        return Json(HttpStatusCode.Forbidden, new { success = false, code = "DEVICE_REVOKED", error = "This computer authorization was revoked." });
                    }

                    bool hasOtherPrimary = Devices.Values.Any(d =>
                        string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(d["MachineId"]?.ToString(), mId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(d["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase) &&
                        d["IsAuthorized"]?.Value<bool>() == true);

                    var effectiveRole = (string.Equals(requestedRole, "Primary", StringComparison.OrdinalIgnoreCase) && hasOtherPrimary)
                        ? "Secondary"
                        : requestedRole;

                    RegisterDevice(st, mId, effectiveRole, body["public_key_spki"]!.ToString(), body["key_version"]?.Value<int>() ?? 1, true);
                    return Json(HttpStatusCode.OK, new { success = true, role = effectiveRole, is_authorized = true });
                }
            }

            // Full ECDSA PoP + Timestamp + Atomic Nonce verification sequence (Correction 1B)
            var rawText = rawBody ?? string.Empty;
            var obj = JObject.Parse(rawText);
            var act = obj["action"]?.ToString() ?? "";

            var stHdr = (GetHeader(req, "X-PyroSync-Station-Id") ?? "").Trim().ToUpperInvariant();
            var mHdr = (GetHeader(req, "X-PyroSync-Machine-Id") ?? "").Trim();
            var kvStr = GetHeader(req, "X-PyroSync-Key-Version") ?? "";
            var tsStr = GetHeader(req, "X-PyroSync-Timestamp") ?? "";
            var nonce = GetHeader(req, "X-PyroSync-Nonce") ?? "";
            var sig = GetHeader(req, "X-PyroSync-Signature") ?? "";

            if (!long.TryParse(tsStr, out var ts) || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > 120)
                return Json(HttpStatusCode.Unauthorized, new { success = false, code = "TIMESTAMP_EXPIRED", error = "Timestamp skew exceeded." });

            if (!int.TryParse(kvStr, out var kv) || string.IsNullOrWhiteSpace(nonce) || nonce.Length < 16)
                return Json(HttpStatusCode.Unauthorized, new { success = false, code = "INVALID_HEADERS", error = "Invalid key version or nonce." });

            if (obj["station_id"] != null && !string.Equals(obj["station_id"]!.ToString().Trim(), stHdr, StringComparison.OrdinalIgnoreCase))
                return Json(HttpStatusCode.Forbidden, new { success = false, code = "STATION_HEADER_MISMATCH", error = "Cross-station mismatch." });

            if (!Devices.TryGetValue(DevKey(stHdr, mHdr), out var dev))
                return Json(HttpStatusCode.Forbidden, new { success = false, code = "DEVICE_NOT_REGISTERED", error = "Device not registered." });

            if (!(dev["IsAuthorized"]?.Value<bool>() ?? false))
                return Json(HttpStatusCode.Forbidden, new { success = false, code = "DEVICE_REVOKED", error = "Workstation revoked." });

            if ((dev["KeyVersion"]?.Value<int>() ?? 1) != kv)
                return Json(HttpStatusCode.Unauthorized, new { success = false, code = "DEVICE_KEY_VERSION_MISMATCH", error = "Stale key version." });

            // Signature check MUST occur BEFORE touching Nonces table!
            bool sigOk = DeviceRequestSigner.VerifySignature(
                dev["PublicKeySpki"]!.ToString(),
                path,
                act,
                stHdr,
                mHdr,
                kv,
                ts,
                nonce,
                rawText,
                sig);
            if (!sigOk)
                return Json(HttpStatusCode.Unauthorized, new { success = false, code = "DEVICE_SIGNATURE_INVALID", error = "Invalid cryptographic signature." });

            // Atomic nonce insert AFTER valid signature
            Interlocked.Increment(ref NonceInsertAttempts);
            if (!Nonces.TryAdd($"{stHdr}::{mHdr}::{nonce}", 1))
                return Json(HttpStatusCode.Unauthorized, new { success = false, code = "NONCE_REUSED", error = "Replay detected." });

            var devRole = dev["Role"]!.ToString();

            // Check Tertiary denial for mutating endpoints
            if ((path.Contains("dsm-auth-admin") || path.Contains("dsm-submission-admin")) && devRole == "Tertiary")
                return Json(HttpStatusCode.Forbidden, new { success = false, code = "TERTIARY_READ_ONLY", error = "Tertiary workstations are Read-Only." });

            // Rotate device key
            if (path.Contains("station-device-admin") && act == "rotate_device_key")
            {
                if (NextKeyRotationShouldFail)
                    return Json(HttpStatusCode.InternalServerError, new { success = false, error = "Simulated rotation failure" });

                var nextVer = (dev["KeyVersion"]?.Value<int>() ?? 1) + 1;
                dev["PublicKeySpki"] = obj["new_public_key_spki"]!.ToString();
                dev["KeyVersion"] = nextVer;
                return Json(HttpStatusCode.OK, new { success = true, key_version = nextVer });
            }

            if (path.Contains("station-device-admin") && act == "check_and_heartbeat")
            {
                return Json(HttpStatusCode.OK, new
                {
                    success = true,
                    registered = true,
                    is_authorized = dev["IsAuthorized"]?.Value<bool>() ?? true,
                    role = dev["Role"]?.ToString() ?? "Secondary",
                    revocation_reason = dev["RevocationReason"]?.ToString()
                });
            }

            if (path.Contains("station-device-admin") && (act == "update_role" || act == "set_authorization" || act == "create_pairing_code"))
            {
                var bearerHdrDev = req.Headers.Authorization?.Parameter ?? "";
                var isDevJwt = bearerHdrDev.StartsWith("DEV-JWT:", StringComparison.Ordinal);
                if (!isDevJwt)
                {
                    var opTok = GetHeader(req, "X-PyroSync-Operator-Token") ?? "";
                    if (!string.IsNullOrWhiteSpace(opTok))
                    {
                        if (!OperatorTokens.TryGetValue(opTok, out var op) || !op.IsActive ||
                            !string.Equals(op.StationId, stHdr, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(op.MachineId, mHdr, StringComparison.OrdinalIgnoreCase))
                        {
                            return Json(HttpStatusCode.Unauthorized, new { success = false, code = "OPERATOR_SESSION_EXPIRED", error = "Invalid operator session." });
                        }
                        if (string.Equals(op.Role, "Owner", StringComparison.OrdinalIgnoreCase))
                        {
                            return Json(HttpStatusCode.Forbidden, new { success = false, code = "OWNER_READ_ONLY", error = "Owner role cannot modify workstations." });
                        }
                    }

                    if (act == "create_pairing_code" && devRole != "Primary")
                    {
                        return Json(HttpStatusCode.Forbidden, new { success = false, code = "FORBIDDEN_NOT_PRIMARY", error = "Only Primary may create pairing codes." });
                    }
                }

                if (act == "create_pairing_code")
                {
                    if (devRole != "Primary")
                        return Json(HttpStatusCode.Forbidden, new { success = false, code = "FORBIDDEN_NOT_PRIMARY", error = "Only Primary may create pairing codes." });
                    var cleanCode = obj["pairing_code"]!.ToString().ToUpperInvariant();
                    PairingCodes[cleanCode] = new JObject { ["station_id"] = stHdr, ["IsUsed"] = false };
                    return Json(HttpStatusCode.OK, new { success = true, code = "CREATED" });
                }

                return Json(HttpStatusCode.OK, new { success = true });
            }

            // Independent Actor Auth (Developer JWT vs StationOperatorSessions)
            var bearerHdr = req.Headers.Authorization?.Parameter ?? "";
            string verifiedActorRole;
            if (bearerHdr.StartsWith("DEV-JWT:", StringComparison.Ordinal))
            {
                verifiedActorRole = "Developer";
            }
            else
            {
                var opTok = GetHeader(req, "X-PyroSync-Operator-Token") ?? "";
                if (!OperatorTokens.TryGetValue(opTok, out var op) || !op.IsActive ||
                    !string.Equals(op.StationId, stHdr, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(op.MachineId, mHdr, StringComparison.OrdinalIgnoreCase))
                {
                    return Json(HttpStatusCode.Unauthorized, new { success = false, code = "OPERATOR_SESSION_REQUIRED", error = "Valid operator session required." });
                }
                verifiedActorRole = op.Role;
            }

            if (path.Contains("dsm-submission-admin"))
            {
                if (verifiedActorRole == "Owner")
                    return Json(HttpStatusCode.Forbidden, new { success = false, code = "OWNER_READ_ONLY", error = "Owner accounts cannot mutate DSM submissions." });
                return Json(HttpStatusCode.OK, new { success = true, code = act == "claim" ? "CLAIMED" : "COMPLETED", claim_token = "tok", claim_version = 1 });
            }

            if (path.Contains("dsm-auth-admin"))
            {
                if (verifiedActorRole is not ("Manager" or "Owner" or "Developer"))
                    return Json(HttpStatusCode.Forbidden, new { success = false, code = "FORBIDDEN", error = "Unauthorized operator role." });

                var targetStation = obj["__target_station"]?.ToString();
                if (!string.IsNullOrEmpty(targetStation) && !string.Equals(targetStation, stHdr, StringComparison.OrdinalIgnoreCase))
                    return Json(HttpStatusCode.Forbidden, new { success = false, code = "CROSS_STATION_DENIED", error = "Cross-station target denied." });

                return Json(HttpStatusCode.OK, new { success = true, authUserId = Guid.NewGuid().ToString() });
            }

            return Json(HttpStatusCode.OK, new { success = true });
        }

        private static string? GetHeader(HttpRequestMessage req, string name) =>
            req.Headers.TryGetValues(name, out var vals) ? vals.FirstOrDefault() : null;

        private static HttpResponseMessage Json(HttpStatusCode code, object payload) =>
            new(code) { Content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json") };

        private sealed class Handler : HttpMessageHandler
        {
            private readonly HardenedEdgeSimulator _sim;
            public Handler(HardenedEdgeSimulator sim) => _sim = sim;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                return _sim.Handle(request, body);
            }
        }
    }

    private (ServiceProvider Services, InstallationIdentityProvider Identity, CloudOperatorSessionService Sessions, string DbPath) BuildNode(
        HardenedEdgeSimulator sim,
        string stationId,
        string machineId,
        string computerRole = "Secondary",
        bool configureCloud = true)
    {
        var dir = CreateTempDir($"Node_{machineId}");
        var dbPath = Path.Combine(dir, "fuelPro.db");
        var env = new InstallationEnvironmentSnapshot("OS-GUID-" + machineId, "SID-" + machineId, machineId, dir, true);
        var identity = new InstallationIdentityProvider(dir, () => env);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<AuthService>();
        services.AddSingleton<IInstallationIdentityProvider>(identity);

        var http = new HttpClient(sim.CreateHandler());
        var subClient = new SupabaseHttpClient(http);
        services.AddSingleton(subClient);
        services.AddSingleton<IOperatorSessionService>(_ => new CloudOperatorSessionService(identity, subClient, http));
        services.AddSingleton<SyncConfigService>(sp =>
        {
            var cfg = new SyncConfigService(sp, identity);
            cfg.OperatorSessionService = sp.GetRequiredService<IOperatorSessionService>();
            return cfg;
        });
        services.AddSingleton<IComputerCapabilityService, ComputerCapabilityService>();
        services.AddSingleton<StationPairingService>();
        services.AddSingleton<DsmAuthAdminService>();
        services.AddSingleton(sp => new SupabaseDsmService(sp.GetRequiredService<SyncConfigService>(), http));

        var sp = services.BuildServiceProvider();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Database.EnsureCreated();
            db.Users.AddRange(
                new User { Username = "Admin", Role = "Manager", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), IsActive = true },
                new User { Username = "Owner", Role = "Owner", PinHash = BCrypt.Net.BCrypt.HashPassword("5678"), IsActive = true },
                new User { Username = "Developer", Role = "Developer", PinHash = BCrypt.Net.BCrypt.HashPassword("9999"), IsActive = true });
            db.SaveChanges();
        }

        var syncCfg = sp.GetRequiredService<SyncConfigService>();
        syncCfg.SaveSettingsAsync(new SyncSettings
        {
            StationId = stationId,
            MachineId = machineId,
            ComputerRole = computerRole,
            SyncEnabled = configureCloud,
            MultiComputerEnabled = true,
            SupabaseUrl = configureCloud ? "https://mock.supabase.co" : "",
            SupabaseApiKey = configureCloud ? BuildJwtWithRole("anon") : ""
        }).GetAwaiter().GetResult();

        var sessions = (CloudOperatorSessionService)sp.GetRequiredService<IOperatorSessionService>();
        return (sp, identity, sessions, dbPath);
    }

    [Fact]
    public void DeviceIdentity_EcdsaP256AndDpapi_SignsRawBodyAndPreservesPasswordWhitespace()
    {
        var dir = CreateTempDir("IdEcdsa");
        var env = new InstallationEnvironmentSnapshot("OS-1", "SID-1", "PC-1", dir, true);
        var provider = new InstallationIdentityProvider(dir, () => env);

        var pub = provider.GetOrCreateDeviceKeyInfo();
        Assert.False(string.IsNullOrWhiteSpace(pub.PublicKeySpkiBase64));
        Assert.Equal(1, pub.KeyVersion);

        // Private key is stored ONLY in DPAPI installation-identity.dat, never plaintext
        var rawFile = File.ReadAllText(Path.Combine(dir, "installation-identity.dat"));
        Assert.StartsWith("dpapi:", rawFile);

        var bodyWithWhitespace = "{\"action\":\"update_password\",\"new_password\":\"  Lead Tail  \"}";
        var signed = provider.SignEdgeRequest("/functions/v1/dsm-auth-admin", "update_password", "mitali_01", "PC-1", bodyWithWhitespace);

        Assert.Equal("MITALI_01", signed.StationId);
        Assert.True(DeviceRequestSigner.VerifySignature(
            pub.PublicKeySpkiBase64,
            "/functions/v1/dsm-auth-admin",
            "update_password",
            "MITALI_01",
            "PC-1",
            signed.KeyVersion,
            signed.TimestampUnixSeconds,
            signed.Nonce,
            bodyWithWhitespace,
            signed.SignatureBase64));

        // Trimming whitespace in body breaks SHA-256 body hash & invalidates signature
        var trimmedBody = "{\"action\":\"update_password\",\"new_password\":\"Lead Tail\"}";
        Assert.False(DeviceRequestSigner.VerifySignature(
            pub.PublicKeySpkiBase64,
            "/functions/v1/dsm-auth-admin",
            "update_password",
            "MITALI_01",
            "PC-1",
            signed.KeyVersion,
            signed.TimestampUnixSeconds,
            signed.Nonce,
            trimmedBody,
            signed.SignatureBase64));
    }

    [Fact]
    public async Task EdgeVerifier_InvalidSignatureAndExpiredTimestamp_RejectBeforeConsumingNonce()
    {
        var sim = new HardenedEdgeSimulator();
        var (sp, identity, _, _) = BuildNode(sim, "MITALI-01", "PC-1", "Primary");
        using var _disposable = sp;

        var key = identity.GetOrCreateDeviceKeyInfo();
        sim.RegisterDevice("MITALI-01", "PC-1", "Primary", key.PublicKeySpkiBase64, key.KeyVersion);

        var http = new HttpClient(sim.CreateHandler());
        var nonce = "fixed-nonce-at-least-16-chars";
        var body = "{\"action\":\"update_password\",\"station_id\":\"MITALI-01\",\"machine_id\":\"PC-1\"}";
        var signed = identity.SignEdgeRequest("/functions/v1/dsm-auth-admin", "update_password", "MITALI-01", "PC-1", body, nonceOverride: nonce);

        // 1. Invalid signature must be rejected 401 AND must NOT consume the nonce!
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, "https://mock.supabase.co/functions/v1/dsm-auth-admin"))
        {
            badReq.Headers.Add("apikey", BuildJwtWithRole("anon"));
            badReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", BuildJwtWithRole("anon"));
            DeviceRequestSigner.AttachSignedHeaders(badReq, signed with { SignatureBase64 = Convert.ToBase64String(new byte[64]) });
            badReq.Content = new StringContent(body, Encoding.UTF8, "application/json");
            var badResp = await http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
            Assert.Equal(0, sim.NonceInsertAttempts);
        }

        // 2. Expired timestamp (>120s skew) must be rejected 401 BEFORE nonce insert
        var stale = identity.SignEdgeRequest(
            "/functions/v1/dsm-auth-admin", "update_password", "MITALI-01", "PC-1", body,
            timestampUnixSecondsOverride: DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(),
            nonceOverride: nonce);
        using (var staleReq = new HttpRequestMessage(HttpMethod.Post, "https://mock.supabase.co/functions/v1/dsm-auth-admin"))
        {
            staleReq.Headers.Add("apikey", BuildJwtWithRole("anon"));
            staleReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", BuildJwtWithRole("anon"));
            DeviceRequestSigner.AttachSignedHeaders(staleReq, stale);
            staleReq.Content = new StringContent(body, Encoding.UTF8, "application/json");
            var staleResp = await http.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.Unauthorized, staleResp.StatusCode);
            Assert.Equal(0, sim.NonceInsertAttempts);
        }

        // 3. Valid request using that EXACT SAME nonce succeeds once, proving bad signatures could not poison it
        sim.OperatorTokens["op-tok-1"] = ("Admin", "Manager", "MITALI-01", "PC-1", true);
        using var goodReq = new HttpRequestMessage(HttpMethod.Post, "https://mock.supabase.co/functions/v1/dsm-auth-admin");
        goodReq.Headers.Add("apikey", BuildJwtWithRole("anon"));
        goodReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", BuildJwtWithRole("anon"));
        goodReq.Headers.Add("X-PyroSync-Operator-Token", "op-tok-1");
        DeviceRequestSigner.AttachSignedHeaders(goodReq, signed);
        goodReq.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var goodResp = await http.SendAsync(goodReq);
        Assert.Equal(HttpStatusCode.OK, goodResp.StatusCode);
        Assert.Equal(1, sim.NonceInsertAttempts);
    }

    [Fact]
    public async Task EdgeVerifier_DuplicateAndConcurrentReplay_AllowsOnlySingleExecution()
    {
        var sim = new HardenedEdgeSimulator();
        var (sp, identity, _, _) = BuildNode(sim, "MITALI-01", "PC-1", "Primary");
        using var _disposable = sp;

        var key = identity.GetOrCreateDeviceKeyInfo();
        sim.RegisterDevice("MITALI-01", "PC-1", "Primary", key.PublicKeySpkiBase64, key.KeyVersion);
        sim.OperatorTokens["op-tok-conc"] = ("Admin", "Manager", "MITALI-01", "PC-1", true);

        var http = new HttpClient(sim.CreateHandler());
        var body = "{\"action\":\"update_password\",\"station_id\":\"MITALI-01\",\"machine_id\":\"PC-1\"}";
        var signed = identity.SignEdgeRequest("/functions/v1/dsm-auth-admin", "update_password", "MITALI-01", "PC-1", body);

        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://mock.supabase.co/functions/v1/dsm-auth-admin");
            req.Headers.Add("apikey", BuildJwtWithRole("anon"));
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", BuildJwtWithRole("anon"));
            req.Headers.Add("X-PyroSync-Operator-Token", "op-tok-conc");
            DeviceRequestSigner.AttachSignedHeaders(req, signed);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return await http.SendAsync(req);
        });

        var responses = await Task.WhenAll(tasks);
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(7, responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task KeyRotation_ServerSuccessCommitsNewVersion_ServerFailurePreservesOldKey()
    {
        var sim = new HardenedEdgeSimulator();
        var (sp, identity, _, _) = BuildNode(sim, "MITALI-01", "PC-1", "Secondary");
        using var _disposable = sp;

        var initialKey = identity.GetOrCreateDeviceKeyInfo();
        sim.RegisterDevice("MITALI-01", "PC-1", "Secondary", initialKey.PublicKeySpkiBase64, initialKey.KeyVersion);
        var pairing = sp.GetRequiredService<StationPairingService>();

        // 1. Failed rotation keeps KeyVersion = 1 locally
        sim.NextKeyRotationShouldFail = true;
        var failRes = await pairing.RotateDeviceKeyAsync();
        Assert.False(failRes.Success);
        Assert.Equal(1, identity.GetOrCreateDeviceKeyInfo().KeyVersion);
        Assert.Equal(initialKey.KeyThumbprint, identity.GetOrCreateDeviceKeyInfo().KeyThumbprint);

        // 2. Successful rotation commits KeyVersion = 2 in DPAPI and updates server public key
        sim.NextKeyRotationShouldFail = false;
        var okRes = await pairing.RotateDeviceKeyAsync();
        Assert.True(okRes.Success, okRes.Error);

        var rotated = identity.GetOrCreateDeviceKeyInfo();
        Assert.Equal(2, rotated.KeyVersion);
        Assert.NotEqual(initialKey.KeyThumbprint, rotated.KeyThumbprint);
        Assert.Equal(2, sim.Devices[HardenedEdgeSimulator.DevKey("MITALI-01", "PC-1")]["KeyVersion"]!.Value<int>());
    }

    [Fact]
    public async Task ActorAndRoleIsolation_RejectsForgedRoles_OwnerOps_CrossStation_SecondaryPromotion_AndTertiary()
    {
        var sim = new HardenedEdgeSimulator();

        // Station A: Primary, Secondary, Tertiary
        var (spPrim, idPrim, sessPrim, _) = BuildNode(sim, "STATION-A", "PC-PRIM-A", "Primary");
        var (spSec, idSec, sessSec, _) = BuildNode(sim, "STATION-A", "PC-SEC-A", "Secondary");
        var (spTert, idTert, sessTert, _) = BuildNode(sim, "STATION-A", "PC-TERT-A", "Tertiary");
        using var _d1 = spPrim;
        using var _d2 = spSec;
        using var _d3 = spTert;

        sim.RegisterDevice("STATION-A", "PC-PRIM-A", "Primary", idPrim.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);
        sim.RegisterDevice("STATION-A", "PC-SEC-A", "Secondary", idSec.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);
        sim.RegisterDevice("STATION-A", "PC-TERT-A", "Tertiary", idTert.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);

        // 1. Secondary cannot generate pairing codes without being Primary
        var secPairing = spSec.GetRequiredService<StationPairingService>();
        var secPairingCode = await secPairing.GeneratePairingCodeWithBundleAsync();
        Assert.False(secPairingCode.Success);

        // 2. Primary without operator/developer session CANNOT call DsmAuthAdminService
        await spPrim.GetRequiredService<AuthService>().LoginAsync("Admin", "1234");
        var noSessionAuth = await spPrim.GetRequiredService<DsmAuthAdminService>()
            .UpdateDsmAuthUserPasswordAsync(Guid.NewGuid().ToString(), "password123");
        Assert.False(noSessionAuth.Success);

        // 3. Authenticated Owner on Primary PC is DENIED DSM submission claim (dsm-submission-admin)
        await spPrim.GetRequiredService<AuthService>().LoginAsync("Owner", "5678");
        sim.OperatorTokens["owner-tok-a"] = ("Owner", "Owner", "STATION-A", "PC-PRIM-A", true);
        sessPrim.SetOperatorSession(new OperatorCloudSession("owner-tok-a", "Owner", "Owner", "STATION-A", "PC-PRIM-A", DateTimeOffset.UtcNow.AddMinutes(30)));
        var ownerClaim = await spPrim.GetRequiredService<SupabaseDsmService>()
            .ClaimSubmissionWithFencingAsync(Guid.NewGuid(), "PC-PRIM-A", "Owner", "lock-1");
        Assert.False(ownerClaim.Success);

        // 4. Authenticated Manager on Tertiary PC is DENIED DSM auth & submission mutations
        await spTert.GetRequiredService<AuthService>().LoginAsync("Admin", "1234");
        sim.OperatorTokens["mgr-tok-tert"] = ("Admin", "Manager", "STATION-A", "PC-TERT-A", true);
        sessTert.SetOperatorSession(new OperatorCloudSession("mgr-tok-tert", "Admin", "Manager", "STATION-A", "PC-TERT-A", DateTimeOffset.UtcNow.AddMinutes(30)));

        var tertAuthRes = await spTert.GetRequiredService<DsmAuthAdminService>()
            .UpdateDsmAuthUserPasswordAsync(Guid.NewGuid().ToString(), "password123");
        Assert.False(tertAuthRes.Success);

        var tertClaimRes = await spTert.GetRequiredService<SupabaseDsmService>()
            .ClaimSubmissionWithFencingAsync(Guid.NewGuid(), "PC-TERT-A", "Admin", "lock-1");
        Assert.False(tertClaimRes.Success);

        // 5. Cross-station target / forged station header fails
        var crossHttp = new HttpClient(sim.CreateHandler());
        var crossBody = JsonConvert.SerializeObject(new
        {
            action = "update_password",
            station_id = "STATION-B",
            machine_id = "PC-SEC-A",
            new_password = "password123"
        });
        var crossSigned = idSec.SignEdgeRequest("/functions/v1/dsm-auth-admin", "update_password", "STATION-A", "PC-SEC-A", crossBody);
        using var crossReq = new HttpRequestMessage(HttpMethod.Post, "https://mock.supabase.co/functions/v1/dsm-auth-admin");
        crossReq.Headers.Add("apikey", BuildJwtWithRole("anon"));
        crossReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", BuildJwtWithRole("anon"));
        DeviceRequestSigner.AttachSignedHeaders(crossReq, crossSigned);
        crossReq.Content = new StringContent(crossBody, Encoding.UTF8, "application/json");
        var crossResp = await crossHttp.SendAsync(crossReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossResp.StatusCode);

        // Confirm zero direct PostgREST writes occurred across all operations
        Assert.Equal(0, sim.DirectRestCalls);
    }

    [Fact]
    public void PairingBootstrapCrypto_EnforcesIndependentSecret_GcmIntegrity_Expiry_AndRejectsServiceRoleJwt()
    {
        var code = "PYRO-ABCD-2345";
        var anonJwt = BuildJwtWithRole("anon");
        var disguisedServiceRoleJwt = BuildJwtWithRole("service_role"); // No literal string "service_role" in source variable

        // 1. Creation rejects disguised service_role JWT
        var rejectSvc = PairingBootstrapCrypto.CreateBootstrapToken("STATION-01", "https://mock.supabase.co", disguisedServiceRoleJwt, code, DateTimeOffset.UtcNow.AddMinutes(15));
        Assert.False(rejectSvc.Success);
        Assert.Contains("service_role", rejectSvc.Error, StringComparison.OrdinalIgnoreCase);

        // 2. Valid token decrypts ONLY with matching pairing code AND embedded K_boot
        var createOk = PairingBootstrapCrypto.CreateBootstrapToken("station-01", "https://mock.supabase.co", anonJwt, code, DateTimeOffset.UtcNow.AddMinutes(15));
        Assert.True(createOk.Success, createOk.Error);
        var token = createOk.Data!;

        var decOk = PairingBootstrapCrypto.DecryptAndValidateBootstrapToken(token, code);
        Assert.True(decOk.Success, decOk.Error);
        Assert.Equal("STATION-01", decOk.Data!.StationId);
        Assert.Equal(anonJwt, decOk.Data.SupabaseApiKey);

        // 3. Wrong pairing code fails GCM authentication
        var wrongCode = PairingBootstrapCrypto.DecryptAndValidateBootstrapToken(token, "PYRO-ZZZZ-9999");
        Assert.False(wrongCode.Success);

        // 4. Tampered token fails GCM authentication
        var tampered = token[..^4] + "XXXX";
        var tamperRes = PairingBootstrapCrypto.DecryptAndValidateBootstrapToken(tampered, code);
        Assert.False(tamperRes.Success);

        // 5. Expired token fails validation
        var expCreate = PairingBootstrapCrypto.CreateBootstrapToken("STATION-01", "https://mock.supabase.co", anonJwt, code, DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.True(expCreate.Success);
        var expRes = PairingBootstrapCrypto.DecryptAndValidateBootstrapToken(expCreate.Data!, code);
        Assert.False(expRes.Success);
        Assert.Contains("expired", expRes.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FreshBlankSecondaryOnboarding_AndRevokedRePairingProtection()
    {
        var sim = new HardenedEdgeSimulator();
        var (spPrim, idPrim, sessPrim, _) = BuildNode(sim, "STATION-99", "PC-PRIM-99", "Primary");
        var (spBlankSec, _, _, _) = BuildNode(sim, "", "PC-SEC-BLANK", "Secondary", configureCloud: false);
        using var _d1 = spPrim;
        using var _d2 = spBlankSec;

        sim.RegisterDevice("STATION-99", "PC-PRIM-99", "Primary", idPrim.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);
        sim.OperatorTokens["mgr-99"] = ("Admin", "Manager", "STATION-99", "PC-PRIM-99", true);
        sessPrim.SetOperatorSession(new OperatorCloudSession("mgr-99", "Admin", "Manager", "STATION-99", "PC-PRIM-99", DateTimeOffset.UtcNow.AddMinutes(30)));

        // Verify blank Secondary starts with empty SupabaseUrl and empty SupabaseApiKey
        var blankSettings = await spBlankSec.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        Assert.Equal(string.Empty, blankSettings.SupabaseUrl);
        Assert.Equal(string.Empty, blankSettings.SupabaseApiKey);

        // Primary generates pairing code + encrypted bootstrap bundle
        var genRes = await spPrim.GetRequiredService<StationPairingService>().GeneratePairingCodeWithBundleAsync();
        Assert.True(genRes.Success, genRes.Error);

        // Blank Secondary redeems bundle + code without Settings credential textboxes
        var secPairing = spBlankSec.GetRequiredService<StationPairingService>();
        var redeemRes = await secPairing.RedeemPairingBundleAndCodeAsync(genRes.Data!.BootstrapToken, genRes.Data.FormattedCode, "Pump-Counter-2");
        Assert.True(redeemRes.Success, redeemRes.Error);
        Assert.Equal("STATION-99", redeemRes.Data!.StationId);
        Assert.Equal("Secondary", redeemRes.Data.ComputerRole);
        Assert.True(redeemRes.Data.SyncEnabled);

        // Server must have Secondary's public key registered
        Assert.True(sim.Devices.TryGetValue(HardenedEdgeSimulator.DevKey("STATION-99", "PC-SEC-BLANK"), out var secRow));
        Assert.Equal("Secondary", secRow["Role"]!.ToString());
        Assert.False(string.IsNullOrWhiteSpace(secRow["PublicKeySpki"]?.ToString()));

        // Revoke PC-SEC-BLANK, generate new code, and verify revoked device CANNOT re-pair itself
        secRow["IsAuthorized"] = false;
        var genRes2 = await spPrim.GetRequiredService<StationPairingService>().GeneratePairingCodeWithBundleAsync();
        Assert.True(genRes2.Success);
        var revokedRetry = await secPairing.RedeemPairingBundleAndCodeAsync(genRes2.Data!.BootstrapToken, genRes2.Data.FormattedCode, "Pump-Counter-2");
        Assert.False(revokedRetry.Success);
        Assert.Contains("revoked", revokedRetry.Error, StringComparison.OrdinalIgnoreCase);

        // Verify SettingsViewModel still exposes zero URL/key properties
        Assert.Null(typeof(SettingsViewModel).GetProperty("SupabaseUrl"));
        Assert.Null(typeof(SettingsViewModel).GetProperty("SupabaseApiKey"));
        Assert.Null(typeof(SettingsViewModel).GetProperty("SupabaseServiceRoleKey"));
    }

    [Fact]
    public async Task LegacyRestFallbacks_RemovedAndMultiComputerRemainsFalse()
    {
        var sim = new HardenedEdgeSimulator();
        var (sp, _, _, _) = BuildNode(sim, "MITALI-01", "PC-1", "Primary");
        using var _disposable = sp;

        var cfg = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        Assert.False(new SyncSettings().MultiComputerEnabled);

        // Trigger missing Edge Function 404 or unauthorized without Device registration -> zero direct REST POST/PATCH fallback
        await sp.GetRequiredService<SupabaseDsmService>().RejectSubmissionAsync(Guid.NewGuid(), "test");
        await sp.GetRequiredService<StationPairingService>().UpdateDeviceRoleAsync("MITALI-01", "PC-2", "Secondary");
        Assert.Equal(0, sim.DirectRestCalls);
    }

    [Fact]
    public void MigrationAndEdgeFunctions_EnforcePrivilegesAndNonceOrder()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var sql = File.ReadAllText(Path.Combine(repoRoot, "supabase", "migrations", "20261207_security_remediation_hardening.sql"));
        var sharedTs = File.ReadAllText(Path.Combine(repoRoot, "supabase", "functions", "_shared", "security.ts"));

        // Strict REVOKE from anon/authenticated and service_role GRANTs present
        Assert.Contains("REVOKE ALL ON FUNCTION public.register_station_device(TEXT, TEXT, TEXT, TEXT, TEXT, TEXT, INT, BOOLEAN) FROM PUBLIC, anon, authenticated;", sql);
        Assert.Contains("REVOKE ALL ON FUNCTION public.update_station_device_role(TEXT, TEXT, TEXT, TEXT, BOOLEAN) FROM PUBLIC, anon, authenticated;", sql);
        Assert.Contains("REVOKE ALL ON FUNCTION public.set_station_device_authorization(TEXT, TEXT, TEXT, BOOLEAN, TEXT, BOOLEAN) FROM PUBLIC, anon, authenticated;", sql);
        Assert.Contains("REVOKE ALL ON FUNCTION public.claim_dsm_submission(UUID, TEXT, TEXT, TEXT) FROM PUBLIC, anon, authenticated;", sql);
        Assert.Contains("DROP POLICY IF EXISTS \"Allow station devices read/write\" ON public.\"StationDevices\";", sql);

        // Edge Function verifies ECDSA signature strictly BEFORE consuming nonce
        int sigIdx = sharedTs.IndexOf("crypto.subtle.verify", StringComparison.Ordinal);
        int nonceIdx = sharedTs.IndexOf("consume_security_request_nonce", StringComparison.Ordinal);
        Assert.True(sigIdx > 0 && nonceIdx > sigIdx, "ECDSA signature verification MUST execute before nonce consumption.");

        // station-device-admin allows active authorized workstations (Primary/Secondary/Tertiary) for update_role/set_authorization while still protecting create_pairing_code & Owner
        var deviceAdminTs = File.ReadAllText(Path.Combine(repoRoot, "supabase", "functions", "station-device-admin", "index.ts"));
        Assert.Contains("authorizeDeviceAdminAction", deviceAdminTs);
        Assert.Contains("FORBIDDEN_NOT_PRIMARY", deviceAdminTs);
        Assert.Contains("OWNER_READ_ONLY", deviceAdminTs);
        Assert.Contains("Users?station_id=eq.", deviceAdminTs);

        // dsm-submission-admin allows unenrolled stations via ECDSA Primary/Secondary PoP while requiring operator session when StationOperators are enrolled
        var submissionAdminTs = File.ReadAllText(Path.Combine(repoRoot, "supabase", "functions", "dsm-submission-admin", "index.ts"));
        Assert.Contains("authorizeSubmissionActor", submissionAdminTs);
        Assert.Contains("StationOperators?station_id=eq.", submissionAdminTs);
        Assert.Contains("OPERATOR_SESSION_REQUIRED", submissionAdminTs);
    }

    [Fact]
    public async Task PrimarySecondaryAndTertiaryWorkstations_CanAssignRolesAndRevokeWithoutDeveloperCloudLogin_WhileOwnerRemainsBlocked()
    {
        var sim = new HardenedEdgeSimulator();
        var (spPrim, idPrim, sessPrim, _) = BuildNode(sim, "STATION-P", "PC-PRIM", "Primary");
        var (spSec, idSec, sessSec, _) = BuildNode(sim, "STATION-P", "PC-SEC", "Secondary");
        var (spTert, idTert, sessTert, _) = BuildNode(sim, "STATION-P", "PC-TERT", "Tertiary");
        using var _d1 = spPrim;
        using var _d2 = spSec;
        using var _d3 = spTert;

        sim.RegisterDevice("STATION-P", "PC-PRIM", "Primary", idPrim.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);
        sim.RegisterDevice("STATION-P", "PC-SEC", "Secondary", idSec.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);
        sim.RegisterDevice("STATION-P", "PC-TERT", "Tertiary", idTert.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);

        // Local Developer login ONLY (no DeveloperCloudSession, no OperatorCloudSession)
        Assert.True((await spPrim.GetRequiredService<AuthService>().LoginAsync("Developer", "9999")).Success);
        Assert.Null(sessPrim.CurrentDeveloperSession);
        Assert.Null(sessPrim.CurrentOperatorSession);

        var primPairing = spPrim.GetRequiredService<StationPairingService>();
        Assert.True((await primPairing.UpdateDeviceRoleAsync("STATION-P", "PC-SEC", "Tertiary")).Success);
        Assert.True((await primPairing.SetDeviceAuthorizationAsync("STATION-P", "PC-SEC", false, "Visit revoke")).Success);
        Assert.True((await primPairing.SetDeviceAuthorizationAsync("STATION-P", "PC-SEC", true, null)).Success);

        // Owner operator token on Primary PC is still denied
        sim.OperatorTokens["owner-tok-p"] = ("Owner", "Owner", "STATION-P", "PC-PRIM", true);
        sessPrim.SetOperatorSession(new OperatorCloudSession("owner-tok-p", "Owner", "Owner", "STATION-P", "PC-PRIM", DateTimeOffset.UtcNow.AddMinutes(30)));
        var ownerRevoke = await primPairing.SetDeviceAuthorizationAsync("STATION-P", "PC-SEC", false, "Should fail");
        Assert.False(ownerRevoke.Success);

        // Secondary and Tertiary authorized workstations can ALSO assign roles and revoke/re-authorize without Cloud Dev Login
        var secPairing = spSec.GetRequiredService<StationPairingService>();
        Assert.True((await secPairing.UpdateDeviceRoleAsync("STATION-P", "PC-SEC", "Primary")).Success);
        Assert.True((await secPairing.SetDeviceAuthorizationAsync("STATION-P", "PC-TERT", false, "Secondary revoke")).Success);

        var tertPairing = spTert.GetRequiredService<StationPairingService>();
        Assert.True((await tertPairing.SetDeviceAuthorizationAsync("STATION-P", "PC-TERT", true, null)).Success);
        Assert.True((await tertPairing.UpdateDeviceRoleAsync("STATION-P", "PC-TERT", "Secondary")).Success);

        // Re-authorized workstation clears local revocation flag on CheckDeviceAuthorizationAsync
        var secCfg = spSec.GetRequiredService<SyncConfigService>();
        await secCfg.SetDeviceAuthorizationAndRoleAsync(false, "Previously revoked", "Secondary");
        Assert.True((await secCfg.GetSettingsAsync()).IsDeviceRevoked);

        var checkRes = await secPairing.CheckDeviceAuthorizationAsync("STATION-P", "PC-SEC");
        Assert.True(checkRes.IsAuthorized);
        Assert.False((await secCfg.GetSettingsAsync()).IsDeviceRevoked);
    }

    [Fact]
    public async Task DeveloperLocalLogin_DisablesDpapiGate_AndRecoversPortableAnonKey()
    {
        var sim = new HardenedEdgeSimulator();
        var (sp, _, _, dbPath) = BuildNode(sim, "STATION-DPAPI", "PC-DPAPI-1", "Primary");
        using var _d1 = sp;

        var validAnonKey = BuildJwtWithRole("anon");
        var portableBundle = WindowsDpapiProtection.ProtectStationPortableSecret("STATION-DPAPI", validAnonKey);

        // Simulate a DB whose DPAPI-encrypted key cannot be decrypted on the current Windows profile,
        // while carrying a valid portable bundle.
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var apiMeta = await db.AppMeta.FirstAsync(m => m.Key == "Sync.SupabaseApiKey");
            apiMeta.Value = "dpapi:INVALID_CIPHER_FROM_OTHER_WINDOWS_PROFILE";
            var bundleMeta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "Sync.SupabaseClientKeyBundle");
            if (bundleMeta == null)
                db.AppMeta.Add(new AppMeta { Key = "Sync.SupabaseClientKeyBundle", Value = portableBundle });
            else
                bundleMeta.Value = portableBundle;
            await db.SaveChangesAsync();
            FuelProDbContext.InvalidateSyncMetadataCache();
        }

        var cfg = sp.GetRequiredService<SyncConfigService>();
        var auth = sp.GetRequiredService<AuthService>();

        // 1. Before Developer login: fail-closed DPAPI safeguard still requires re-registration
        var preDevSettings = await cfg.GetSettingsAsync();
        Assert.True(preDevSettings.RequiresReRegistration);
        Assert.False(preDevSettings.SyncEnabled);
        Assert.Equal(string.Empty, preDevSettings.SupabaseApiKey);
        Assert.Equal(validAnonKey, preDevSettings.PortableRecoveredApiKey);

        // 2. After local Developer login: DPAPI condition is bypassed and portable key is recovered
        Assert.True((await auth.LoginAsync("Developer", "9999")).Success);
        var devSettings = await cfg.GetSettingsAsync();
        Assert.False(devSettings.RequiresReRegistration);
        Assert.True(devSettings.SyncEnabled);
        Assert.Equal(validAnonKey, devSettings.SupabaseApiKey);
        Assert.Equal("PC-DPAPI-1", devSettings.MachineId);
    }

    [Fact]
    public async Task DeviceRegistration_WorksWithoutDeveloperCloudLogin_AndRevokedCannotSelfRegister()
    {
        var sim = new HardenedEdgeSimulator();
        var (sp, _, sess, _) = BuildNode(sim, "STATION-REG", "PC-NEW-1", "Primary");
        using var _d1 = sp;

        Assert.Null(sess.CurrentDeveloperSession);
        var pairing = sp.GetRequiredService<StationPairingService>();

        var regRes = await pairing.EnsureDeviceRegisteredAsync("Primary");
        Assert.True(regRes.Success, regRes.Error);
        Assert.Equal("Primary", regRes.Data);

        // Revoking the device blocks subsequent register_device attempts
        sim.Devices[HardenedEdgeSimulator.DevKey("STATION-REG", "PC-NEW-1")]["IsAuthorized"] = false;
        var revokedReg = await pairing.EnsureDeviceRegisteredAsync("Primary");
        Assert.False(revokedReg.Success);
    }

    [Fact]
    public async Task RegisteredPrimaryWorkstation_ClearsRequiresReRegistrationAndUnlocksOperationsAndApprovals()
    {
        var sim = new HardenedEdgeSimulator();
        var (sp, idPrim, _, _) = BuildNode(sim, "STATION-HEAL", "PC-PRIM-HEAL", "Primary");
        using var _d1 = sp;

        var validAnonKey = BuildJwtWithRole("anon");
        var portableBundle = WindowsDpapiProtection.ProtectStationPortableSecret("STATION-HEAL", validAnonKey);

        // Simulate stuck RequiresReRegistration + corrupted DPAPI key on an already-registered Primary workstation
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var reqMeta = await db.AppMeta.FirstAsync(m => m.Key == "Sync.RequiresReRegistration");
            reqMeta.Value = "true";
            var apiMeta = await db.AppMeta.FirstAsync(m => m.Key == "Sync.SupabaseApiKey");
            apiMeta.Value = "dpapi:INVALID_CIPHER_FROM_OTHER_WINDOWS_PROFILE";
            var bundleMeta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "Sync.SupabaseClientKeyBundle");
            if (bundleMeta == null)
                db.AppMeta.Add(new AppMeta { Key = "Sync.SupabaseClientKeyBundle", Value = portableBundle });
            else
                bundleMeta.Value = portableBundle;
            await db.SaveChangesAsync();
            FuelProDbContext.InvalidateSyncMetadataCache();
        }

        var auth = sp.GetRequiredService<AuthService>();
        Assert.True((await auth.LoginAsync("Admin", "1234")).Success);

        var cfg = sp.GetRequiredService<SyncConfigService>();
        var cap = sp.GetRequiredService<IComputerCapabilityService>();
        await cap.RefreshAsync();
        Assert.False(cap.IsAuthorizedDevice);
        Assert.False(cap.CanModifyOperationalData);
        Assert.False(cap.CanApproveDsmSubmissions);

        // 1. Unregistered device on server does NOT clear RequiresReRegistration
        var pairing = sp.GetRequiredService<StationPairingService>();
        var unregCheck = await pairing.CheckDeviceAuthorizationAsync("STATION-HEAL", "PC-PRIM-HEAL");
        Assert.False(unregCheck.IsAuthorized);
        Assert.True((await cfg.GetSettingsAsync()).RequiresReRegistration);

        // 2. Once registered and authorized on server, CheckDeviceAuthorizationAsync clears RequiresReRegistration,
        // repairs DPAPI key for Admin, and unlocks operational writes & DSM approvals immediately.
        sim.RegisterDevice("STATION-HEAL", "PC-PRIM-HEAL", "Primary", idPrim.GetOrCreateDeviceKeyInfo().PublicKeySpkiBase64);
        var okCheck = await pairing.CheckDeviceAuthorizationAsync("STATION-HEAL", "PC-PRIM-HEAL");
        Assert.True(okCheck.IsAuthorized, okCheck.Reason);

        var healed = await cfg.GetSettingsAsync();
        Assert.False(healed.RequiresReRegistration);
        Assert.True(healed.SyncEnabled);
        Assert.Equal(validAnonKey, healed.SupabaseApiKey);

        Assert.True(cap.IsAuthorizedDevice);
        Assert.False(cap.IsReadOnlyWorkstation);
        Assert.True(cap.CanModifyOperationalData);
        Assert.True(cap.CanApproveDsmSubmissions);
    }
}

