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
/// Local installation identity persisted outside SQLite.
/// </summary>
public sealed class LocalInstallationIdentity
{
    public string InstallationId { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public string BindingDigest { get; set; } = string.Empty;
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
/// Resolves, verifies, and binds a unique installation identity across OS installations and Windows profiles.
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
}
