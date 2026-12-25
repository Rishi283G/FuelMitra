using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Serilog;

namespace FuelPro.Sync.Security;

/// <summary>
/// Provides DPAPI (Data Protection API) encryption for sensitive local credentials on Windows.
/// Falls back safely with a clear warning on non-Windows/test environments.
/// </summary>
public static class WindowsDpapiProtection
{
    private static readonly ILogger Logger = Log.ForContext(typeof(WindowsDpapiProtection));
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PyroSync.StationCredentials.Entropy.v1");

    /// <summary>
    /// Encrypts a sensitive plaintext string using Windows DPAPI scoped to the local machine/user.
    /// Returns a base64 encoded string with a DPAPI marker prefix.
    /// </summary>
    public static string Protect(string plaintext, DataProtectionScope scope = DataProtectionScope.CurrentUser)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var plainBytes = Encoding.UTF8.GetBytes(plaintext);
                var encryptedBytes = ProtectedData.Protect(plainBytes, Entropy, scope);
                return "dpapi:" + Convert.ToBase64String(encryptedBytes);
            }
            else
            {
                Logger.Warning("Non-Windows OS detected; DPAPI is not available. Using encoded fallback.");
                return "plain:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to DPAPI-protect sensitive credential. Returning original value.");
            return plaintext;
        }
    }

    /// <summary>
    /// Decrypts a ciphertext string produced by Protect.
    /// If the string is not DPAPI-protected (e.g. legacy plaintext), returns it as-is.
    /// </summary>
    public static string Unprotect(string ciphertext, DataProtectionScope scope = DataProtectionScope.CurrentUser)
    {
        if (string.IsNullOrEmpty(ciphertext)) return string.Empty;

        if (ciphertext.StartsWith("dpapi:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var base64 = ciphertext.Substring(6);
                    var encryptedBytes = Convert.FromBase64String(base64);
                    var plainBytes = ProtectedData.Unprotect(encryptedBytes, Entropy, scope);
                    return Encoding.UTF8.GetString(plainBytes);
                }
                else
                {
                    Logger.Warning("Cannot unprotect DPAPI ciphertext on non-Windows OS.");
                    return string.Empty;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to unprotect DPAPI credential.");
                return string.Empty;
            }
        }

        if (ciphertext.StartsWith("plain:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var base64 = ciphertext.Substring(6);
                var plainBytes = Convert.FromBase64String(base64);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return ciphertext;
            }
        }

        // Legacy or unencrypted plaintext
        return ciphertext;
    }

    /// <summary>
    /// Encrypts a station-scoped non-privileged client key (e.g., public anon key) using AES-256-GCM
    /// derived from the normalized StationId so an authorized copied database can recover it on
    /// another licensed station computer without relying on the original PC's Windows DPAPI user key.
    /// </summary>
    public static string ProtectStationPortableSecret(string stationId, string plaintext)
    {
        if (string.IsNullOrWhiteSpace(stationId) || string.IsNullOrEmpty(plaintext))
            return string.Empty;
        if (PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(plaintext))
            throw new InvalidOperationException("Privileged service_role keys cannot be stored in portable bundles.");

        var key = DeriveStationPortableKey(stationId);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[16];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag);
        }

        var combined = new byte[nonce.Length + tag.Length + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, combined, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipherBytes, 0, combined, nonce.Length + tag.Length, cipherBytes.Length);
        return "stport:" + Convert.ToBase64String(combined);
    }

    public static string UnprotectStationPortableSecret(string stationId, string ciphertext)
    {
        if (string.IsNullOrWhiteSpace(stationId) || string.IsNullOrWhiteSpace(ciphertext))
            return string.Empty;
        if (!ciphertext.StartsWith("stport:", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        try
        {
            var raw = Convert.FromBase64String(ciphertext.Substring(7));
            if (raw.Length <= 28) return string.Empty;

            var nonce = raw.AsSpan(0, 12);
            var tag = raw.AsSpan(12, 16);
            var cipherBytes = raw.AsSpan(28);
            var plainBytes = new byte[cipherBytes.Length];
            var key = DeriveStationPortableKey(stationId);

            using (var aes = new AesGcm(key, 16))
            {
                aes.Decrypt(nonce, cipherBytes, tag, plainBytes);
            }

            var result = Encoding.UTF8.GetString(plainBytes);
            return PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(result) ? string.Empty : result;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to unprotect portable station key bundle for station {StationId}", stationId);
            return string.Empty;
        }
    }

    private static byte[] DeriveStationPortableKey(string stationId)
    {
        var norm = stationId.Trim().ToUpperInvariant();
        return SHA256.HashData(Encoding.UTF8.GetBytes("PyroSync.StationPortableAnonKey.v1|" + norm));
    }
}
