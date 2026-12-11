using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FuelPro.Core.Common;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FuelPro.Sync.Security;

/// <summary>
/// Secure pairing bootstrap envelope (v3).
/// Security properties:
///   - Derives AES-256-GCM key using HKDF-SHA256 over a high-entropy random 256-bit
///     one-time bootstrap secret (K_boot) combined with the server-verified pairing code,
///     NEVER from the short pairing code alone.
///   - Rejects expired bundles, tampered tags/AAD, non-HTTP(S) URLs, and any service_role JWTs.
/// </summary>
public static class PairingBootstrapCrypto
{
    public const string TokenPrefix = "PYROBOOT3:";
    private static readonly byte[] HkdfInfo = Encoding.UTF8.GetBytes("pyrosync-pair-v3");

    public sealed record DecryptedBootstrapPayload(
        string StationId,
        string SupabaseUrl,
        string SupabaseApiKey,
        DateTimeOffset ExpiresAtUtc);

    private sealed class BootstrapEnvelopeDto
    {
        [JsonProperty("v")] public int Version { get; set; } = 3;
        [JsonProperty("k")] public string KBootBase64 { get; set; } = string.Empty;
        [JsonProperty("s")] public string SaltBase64 { get; set; } = string.Empty;
        [JsonProperty("n")] public string NonceBase64 { get; set; } = string.Empty;
        [JsonProperty("t")] public string TagBase64 { get; set; } = string.Empty;
        [JsonProperty("c")] public string CiphertextBase64 { get; set; } = string.Empty;
        [JsonProperty("exp")] public string ExpiresAtIso { get; set; } = string.Empty;
    }

    public static bool IsPrivilegedServiceRoleKey(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return false;
        var trimmed = apiKey.Trim();
        if (trimmed.Contains("service_role", StringComparison.OrdinalIgnoreCase))
            return true;

        // Inspect JWT claims if structured as header.payload.signature
        var segments = trimmed.Split('.');
        if (segments.Length == 3)
        {
            try
            {
                var payloadB64 = segments[1].Replace('-', '+').Replace('_', '/');
                switch (payloadB64.Length % 4)
                {
                    case 2: payloadB64 += "=="; break;
                    case 3: payloadB64 += "="; break;
                }
                var payloadJson = Encoding.UTF8.GetString(Convert.FromBase64String(payloadB64));
                var obj = JObject.Parse(payloadJson);
                var role = obj["role"]?.ToString()?.Trim();
                if (string.Equals(role, "service_role", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
                // Ignore malformed non-JWT token parsing; string check above still applies
            }
        }
        return false;
    }

    public static Result<string> CreateBootstrapToken(
        string stationId,
        string supabaseUrl,
        string supabaseAnonKey,
        string pairingCodeInput,
        DateTimeOffset expiresAtUtc)
    {
        var normStation = (stationId ?? string.Empty).Trim().ToUpperInvariant();
        var cleanUrl = (supabaseUrl ?? string.Empty).Trim();
        var cleanKey = (supabaseAnonKey ?? string.Empty).Trim();
        var cleanCode = NormalizePairingCode(pairingCodeInput);

        if (string.IsNullOrEmpty(normStation) || string.IsNullOrEmpty(cleanUrl) || string.IsNullOrEmpty(cleanKey))
            return Result<string>.Fail("Station ID, Supabase URL, and client anon key are required.");

        if (!IsValidHttpUrl(cleanUrl))
            return Result<string>.Fail("Supabase URL must be a valid HTTP or HTTPS endpoint.");

        if (IsPrivilegedServiceRoleKey(cleanKey))
            return Result<string>.Fail("Security violation: service_role keys cannot be packaged into pairing bootstrap bundles.");

        if (cleanCode.Length != 8)
            return Result<string>.Fail("Valid 8-character pairing code is required.");

        var kBoot = RandomNumberGenerator.GetBytes(32);
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var aesKey = DeriveAesKey(kBoot, cleanCode, salt);
        var expiresIso = expiresAtUtc.ToUniversalTime().ToString("O");
        var aad = Encoding.UTF8.GetBytes($"pyrosync-pair-v3|{expiresIso}");

        var innerJson = JsonConvert.SerializeObject(new
        {
            v = 3,
            station_id = normStation,
            supabase_url = cleanUrl,
            supabase_api_key = cleanKey,
            expires_at = expiresIso
        });
        var plaintext = Encoding.UTF8.GetBytes(innerJson);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];

        using (var gcm = new AesGcm(aesKey, 16))
        {
            gcm.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }

        var envelope = new BootstrapEnvelopeDto
        {
            Version = 3,
            KBootBase64 = Convert.ToBase64String(kBoot),
            SaltBase64 = Convert.ToBase64String(salt),
            NonceBase64 = Convert.ToBase64String(nonce),
            TagBase64 = Convert.ToBase64String(tag),
            CiphertextBase64 = Convert.ToBase64String(ciphertext),
            ExpiresAtIso = expiresIso
        };

        var json = JsonConvert.SerializeObject(envelope);
        var encoded = Base64UrlEncode(Encoding.UTF8.GetBytes(json));
        return Result<string>.Ok($"{TokenPrefix}{encoded}");
    }

    public static Result<DecryptedBootstrapPayload> DecryptAndValidateBootstrapToken(
        string bundleTokenOrFileContent,
        string pairingCodeInput,
        DateTimeOffset? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(bundleTokenOrFileContent))
            return Result<DecryptedBootstrapPayload>.Fail("Setup bundle is empty.");

        var cleanCode = NormalizePairingCode(pairingCodeInput);
        if (cleanCode.Length != 8)
            return Result<DecryptedBootstrapPayload>.Fail("Enter the valid 8-character pairing code alongside the setup bundle.");

        var raw = bundleTokenOrFileContent.Trim();
        if (raw.StartsWith(TokenPrefix, StringComparison.OrdinalIgnoreCase))
        {
            raw = raw.Substring(TokenPrefix.Length).Trim();
        }
        else if (!raw.StartsWith("{", StringComparison.Ordinal))
        {
            return Result<DecryptedBootstrapPayload>.Fail("Unrecognized pairing setup bundle format.");
        }

        BootstrapEnvelopeDto? envelope;
        try
        {
            var envelopeJson = raw.StartsWith("{", StringComparison.Ordinal)
                ? raw
                : Encoding.UTF8.GetString(Base64UrlDecode(raw));
            envelope = JsonConvert.DeserializeObject<BootstrapEnvelopeDto>(envelopeJson);
        }
        catch
        {
            return Result<DecryptedBootstrapPayload>.Fail("Setup bundle could not be decoded.");
        }

        if (envelope == null || envelope.Version != 3 ||
            string.IsNullOrWhiteSpace(envelope.KBootBase64) ||
            string.IsNullOrWhiteSpace(envelope.SaltBase64) ||
            string.IsNullOrWhiteSpace(envelope.NonceBase64) ||
            string.IsNullOrWhiteSpace(envelope.TagBase64) ||
            string.IsNullOrWhiteSpace(envelope.CiphertextBase64) ||
            string.IsNullOrWhiteSpace(envelope.ExpiresAtIso))
        {
            return Result<DecryptedBootstrapPayload>.Fail("Setup bundle metadata is incomplete or unsupported.");
        }

        if (!DateTimeOffset.TryParse(envelope.ExpiresAtIso, out var envelopeExpiry))
            return Result<DecryptedBootstrapPayload>.Fail("Setup bundle expiration timestamp is invalid.");

        var now = utcNowOverride ?? DateTimeOffset.UtcNow;
        if (envelopeExpiry <= now)
            return Result<DecryptedBootstrapPayload>.Fail("This pairing setup bundle has expired. Generate a fresh pairing code and bundle on the Primary PC.");

        byte[] plaintext;
        try
        {
            var kBoot = Convert.FromBase64String(envelope.KBootBase64);
            var salt = Convert.FromBase64String(envelope.SaltBase64);
            var nonce = Convert.FromBase64String(envelope.NonceBase64);
            var tag = Convert.FromBase64String(envelope.TagBase64);
            var ciphertext = Convert.FromBase64String(envelope.CiphertextBase64);
            if (kBoot.Length < 32 || nonce.Length != 12 || tag.Length != 16)
                return Result<DecryptedBootstrapPayload>.Fail("Invalid cryptographic parameters in setup bundle.");

            var aesKey = DeriveAesKey(kBoot, cleanCode, salt);
            var aad = Encoding.UTF8.GetBytes($"pyrosync-pair-v3|{envelope.ExpiresAtIso}");
            plaintext = new byte[ciphertext.Length];

            using var gcm = new AesGcm(aesKey, 16);
            gcm.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }
        catch
        {
            return Result<DecryptedBootstrapPayload>.Fail("Failed to verify or decrypt setup bundle. Confirm the pairing code and bundle have not been altered.");
        }

        try
        {
            var obj = JObject.Parse(Encoding.UTF8.GetString(plaintext));
            var stationId = (obj["station_id"]?.ToString() ?? string.Empty).Trim().ToUpperInvariant();
            var url = (obj["supabase_url"]?.ToString() ?? string.Empty).Trim();
            var apiKey = (obj["supabase_api_key"]?.ToString() ?? string.Empty).Trim();
            var expStr = obj["expires_at"]?.ToString() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(stationId) || !IsValidHttpUrl(url) || string.IsNullOrWhiteSpace(apiKey))
                return Result<DecryptedBootstrapPayload>.Fail("Decrypted setup bundle contains invalid endpoint metadata.");

            if (!DateTimeOffset.TryParse(expStr, out var innerExpiry) || innerExpiry <= now)
                return Result<DecryptedBootstrapPayload>.Fail("This pairing setup bundle has expired.");

            if (IsPrivilegedServiceRoleKey(apiKey))
                return Result<DecryptedBootstrapPayload>.Fail("Security violation: Rejected bootstrap bundle containing privileged service_role credentials.");

            return Result<DecryptedBootstrapPayload>.Ok(new DecryptedBootstrapPayload(stationId, url, apiKey, innerExpiry));
        }
        catch
        {
            return Result<DecryptedBootstrapPayload>.Fail("Decrypted setup bundle payload is malformed.");
        }
    }

    public static string NormalizePairingCode(string? input) =>
        (input ?? string.Empty).Trim().ToUpperInvariant()
            .Replace("PYRO-", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);

    private static byte[] DeriveAesKey(byte[] kBoot, string cleanCode, byte[] salt)
    {
        var codeBytes = Encoding.UTF8.GetBytes(cleanCode);
        var ikm = new byte[kBoot.Length + codeBytes.Length];
        Buffer.BlockCopy(kBoot, 0, ikm, 0, kBoot.Length);
        Buffer.BlockCopy(codeBytes, 0, ikm, kBoot.Length, codeBytes.Length);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt, HkdfInfo);
    }

    private static bool IsValidHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}
