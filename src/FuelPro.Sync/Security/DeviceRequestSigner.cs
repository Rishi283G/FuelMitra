using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace FuelPro.Sync.Security;

/// <summary>
/// Canonical ECDSA P-256 (SHA-256, IEEE P1363 fixed r||s) signer and verifier
/// matching WebCrypto crypto.subtle.verify in Supabase Edge Functions.
/// </summary>
public static class DeviceRequestSigner
{
    public static (string PrivateKeyPkcs8Base64, DeviceKeyInfo PublicInfo) GenerateKeyPair(int keyVersion = 1)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
        var spki = ecdsa.ExportSubjectPublicKeyInfo();
        var thumb = ComputeKeyThumbprint(spki);
        return (
            Convert.ToBase64String(pkcs8),
            new DeviceKeyInfo(Convert.ToBase64String(spki), thumb, Math.Max(1, keyVersion))
        );
    }

    public static string ComputeKeyThumbprint(byte[] spkiBytes)
    {
        return Convert.ToHexString(SHA256.HashData(spkiBytes)).ToLowerInvariant();
    }

    public static string ComputeBodySha256Hex(string rawUtf8Body)
    {
        var bytes = Encoding.UTF8.GetBytes(rawUtf8Body ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static string BuildCanonicalMessage(
        string functionPath,
        string action,
        string stationId,
        string machineId,
        int keyVersion,
        long timestampUnixSeconds,
        string nonce,
        string bodySha256Hex)
    {
        var normalizedStation = (stationId ?? string.Empty).Trim().ToUpperInvariant();
        var normalizedMachine = (machineId ?? string.Empty).Trim();
        var cleanPath = functionPath.StartsWith('/') ? functionPath : $"/{functionPath}";
        return $"POST\n{cleanPath}\n{action.Trim()}\n{normalizedStation}\n{normalizedMachine}\n{keyVersion}\n{timestampUnixSeconds}\n{nonce.Trim()}\n{bodySha256Hex}";
    }

    public static SignedDeviceRequest SignRequest(
        string privateKeyPkcs8Base64,
        int keyVersion,
        string functionPath,
        string action,
        string stationId,
        string machineId,
        string rawUtf8Body,
        long? timestampUnixSecondsOverride = null,
        string? nonceOverride = null)
    {
        if (string.IsNullOrWhiteSpace(privateKeyPkcs8Base64))
            throw new InvalidOperationException("Device ECDSA private key is not initialized.");

        var normalizedStation = (stationId ?? string.Empty).Trim().ToUpperInvariant();
        var normalizedMachine = (machineId ?? string.Empty).Trim();
        var ts = timestampUnixSecondsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = string.IsNullOrWhiteSpace(nonceOverride)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
            : nonceOverride.Trim();
        var bodyHashHex = ComputeBodySha256Hex(rawUtf8Body);
        var canonical = BuildCanonicalMessage(functionPath, action, normalizedStation, normalizedMachine, keyVersion, ts, nonce, bodyHashHex);

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyPkcs8Base64), out _);
        var sigBytes = ecdsa.SignData(
            Encoding.UTF8.GetBytes(canonical),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        return new SignedDeviceRequest(
            normalizedStation,
            normalizedMachine,
            keyVersion,
            ts,
            nonce,
            bodyHashHex,
            Convert.ToBase64String(sigBytes));
    }

    public static bool VerifySignature(
        string publicKeySpkiBase64,
        string functionPath,
        string action,
        string stationId,
        string machineId,
        int keyVersion,
        long timestampUnixSeconds,
        string nonce,
        string rawUtf8Body,
        string signatureBase64)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(publicKeySpkiBase64) || string.IsNullOrWhiteSpace(signatureBase64))
                return false;

            var bodyHashHex = ComputeBodySha256Hex(rawUtf8Body);
            var canonical = BuildCanonicalMessage(functionPath, action, stationId, machineId, keyVersion, timestampUnixSeconds, nonce, bodyHashHex);

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpkiBase64), out _);
            return ecdsa.VerifyData(
                Encoding.UTF8.GetBytes(canonical),
                Convert.FromBase64String(signatureBase64),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch
        {
            return false;
        }
    }

    public static void AttachSignedHeaders(HttpRequestMessage request, SignedDeviceRequest signed)
    {
        request.Headers.Remove("X-PyroSync-Station-Id");
        request.Headers.Remove("X-PyroSync-Machine-Id");
        request.Headers.Remove("X-PyroSync-Key-Version");
        request.Headers.Remove("X-PyroSync-Timestamp");
        request.Headers.Remove("X-PyroSync-Nonce");
        request.Headers.Remove("X-PyroSync-Signature");

        request.Headers.Add("X-PyroSync-Station-Id", signed.StationId);
        request.Headers.Add("X-PyroSync-Machine-Id", signed.MachineId);
        request.Headers.Add("X-PyroSync-Key-Version", signed.KeyVersion.ToString());
        request.Headers.Add("X-PyroSync-Timestamp", signed.TimestampUnixSeconds.ToString());
        request.Headers.Add("X-PyroSync-Nonce", signed.Nonce);
        request.Headers.Add("X-PyroSync-Signature", signed.SignatureBase64);
    }
}
