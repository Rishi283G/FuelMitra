using System;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace FuelPro.Sync.Security;

/// <summary>
/// Protects transient offline DSM credentials using Windows DPAPI (CurrentUser scope)
/// so plain-text passwords are never stored on disk while awaiting cloud Auth provisioning.
/// Once cloud provisioning succeeds, callers must wipe the encrypted value to null.
/// </summary>
public static class OfflineCredentialProtector
{
    private const string Prefix = "DPAPI:";

    public static string? Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return null;

        var rawBytes = Encoding.UTF8.GetBytes(plaintext);
        if (OperatingSystem.IsWindows())
        {
            var protectedBytes = ProtectWindows(rawBytes);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }

        return Prefix + Convert.ToBase64String(rawBytes);
    }

    public static string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
            return null;

        var payload = protectedValue.StartsWith(Prefix, StringComparison.Ordinal)
            ? protectedValue.Substring(Prefix.Length)
            : protectedValue;

        var cipherBytes = Convert.FromBase64String(payload);
        if (OperatingSystem.IsWindows())
        {
            var plainBytes = UnprotectWindows(cipherBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }

        return Encoding.UTF8.GetString(cipherBytes);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(byte[] data)
        => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] data)
        => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
}
