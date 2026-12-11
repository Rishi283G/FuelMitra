namespace FuelPro.Sync.Security;

/// <summary>
/// Environment fingerprint describing an OS installation and Windows user profile.
/// </summary>
public sealed record InstallationEnvironmentSnapshot(
    string OsMachineGuid,
    string UserSid,
    string MachineName,
    string AppDataDirectory,
    bool HasPriorLocalHistory);

/// <summary>
/// Public asymmetric identity of this workstation.
/// </summary>
public sealed record DeviceKeyInfo(
    string PublicKeySpkiBase64,
    string KeyThumbprint,
    int KeyVersion);

/// <summary>
/// Signed metadata headers produced for an Edge Function request.
/// </summary>
public sealed record SignedDeviceRequest(
    string StationId,
    string MachineId,
    int KeyVersion,
    long TimestampUnixSeconds,
    string Nonce,
    string BodySha256Hex,
    string SignatureBase64);

/// <summary>
/// Local installation identity persisted outside SQLite via DPAPI.
/// Private keys remain exclusively inside this DPAPI-protected store.
/// </summary>
public sealed class LocalInstallationIdentity
{
    public string InstallationId { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public string BindingDigest { get; set; } = string.Empty;
    public string DevicePrivateKeyPkcs8Base64 { get; set; } = string.Empty;
    public string DevicePublicKeySpkiBase64 { get; set; } = string.Empty;
    public string DeviceKeyThumbprint { get; set; } = string.Empty;
    public int DeviceKeyVersion { get; set; } = 1;
}

/// <summary>
/// Result of validating local DB identity metadata against the current installation.
/// </summary>
public sealed class IdentityResolutionResult
{
    public string EffectiveMachineId { get; set; } = string.Empty;
    public string InstallationId { get; set; } = string.Empty;
    public string BindingDigest { get; set; } = string.Empty;
    public bool WasCloneDetected { get; set; }
    public bool OwnershipAmbiguous { get; set; }
    public bool RequiresReRegistration { get; set; }
    public bool ShouldPersistDbBinding { get; set; }
    public string? DiagnosticReason { get; set; }
}

/// <summary>
/// Resolves, verifies, and binds a unique installation identity and ECDSA P-256 keypair
/// across OS installations and Windows profiles.
/// </summary>
public interface IInstallationIdentityProvider
{
    IdentityResolutionResult ResolveOrBindIdentity(
        string? dbMachineId,
        string? dbInstallationId,
        string? dbBindingDigest,
        bool hasEncryptedApiKey,
        bool dpapiDecryptionSucceeded);

    void PersistBoundMachineId(string machineId, string? preferredInstallationId = null);

    DeviceKeyInfo GetOrCreateDeviceKeyInfo();

    DeviceKeyInfo CreatePendingRotationKeyPair();

    void CommitRotatedDeviceKeyPair(DeviceKeyInfo publicInfo, string privateKeyPkcs8Base64, int newVersion);

    (DeviceKeyInfo PublicInfo, string PrivateKeyPkcs8Base64) GenerateCandidateKeyPair(int nextVersion);

    SignedDeviceRequest SignEdgeRequest(
        string functionPath,
        string action,
        string stationId,
        string machineId,
        string rawUtf8Body,
        long? timestampUnixSecondsOverride = null,
        string? nonceOverride = null);
}
