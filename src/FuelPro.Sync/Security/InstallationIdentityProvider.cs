using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Newtonsoft.Json;
using Serilog;

namespace FuelPro.Sync.Security;

/// <summary>
/// Persists a DPAPI-protected per-installation + per-Windows-profile identity file
/// outside the SQLite database so cloned databases cannot inherit another installation's MachineId.
/// </summary>
public sealed class InstallationIdentityProvider : IInstallationIdentityProvider
{
    private const string IdentityFileName = "installation-identity.dat";
    private static readonly ILogger Logger = Log.ForContext<InstallationIdentityProvider>();

    private readonly string _identityFilePath;
    private readonly Func<InstallationEnvironmentSnapshot> _environmentProvider;
    private readonly object _fileLock = new();

    public InstallationIdentityProvider()
        : this(GetDefaultAppDataDir(), CaptureCurrentEnvironment)
    {
    }

    public InstallationIdentityProvider(
        string appDataDirectory,
        Func<InstallationEnvironmentSnapshot>? environmentProvider = null)
    {
        if (string.IsNullOrWhiteSpace(appDataDirectory))
            throw new ArgumentException("AppData directory is required.", nameof(appDataDirectory));

        _identityFilePath = Path.Combine(appDataDirectory, IdentityFileName);
        _environmentProvider = environmentProvider ?? (() => CaptureEnvironmentForDirectory(appDataDirectory));
    }

    public IdentityResolutionResult ResolveOrBindIdentity(
        string? dbMachineId,
        string? dbInstallationId,
        string? dbBindingDigest,
        bool hasEncryptedApiKey,
        bool dpapiDecryptionSucceeded)
    {
        lock (_fileLock)
        {
            var env = _environmentProvider();
            var existingLocal = TryLoadLocalIdentity(env);

            var cleanDbMachineId = (dbMachineId ?? string.Empty).Trim();
            var cleanDbInstallId = (dbInstallationId ?? string.Empty).Trim();
            var cleanDbBinding = (dbBindingDigest ?? string.Empty).Trim();

            // Case 1: Hardened DB carrying installation binding metadata
            if (!string.IsNullOrEmpty(cleanDbInstallId) && !string.IsNullOrEmpty(cleanDbBinding))
            {
                var expectedDigestForDb = ComputeBindingDigest(env, cleanDbInstallId);
                bool bindingMatchesEnv = string.Equals(cleanDbBinding, expectedDigestForDb, StringComparison.OrdinalIgnoreCase);

                if (existingLocal != null
                    && string.Equals(existingLocal.InstallationId, cleanDbInstallId, StringComparison.OrdinalIgnoreCase)
                    && bindingMatchesEnv)
                {
                    // Verified same installation + same Windows profile
                    var stableMachineId = !string.IsNullOrWhiteSpace(cleanDbMachineId)
                        ? cleanDbMachineId
                        : existingLocal.MachineId;

                    if (!string.Equals(existingLocal.MachineId, stableMachineId, StringComparison.Ordinal) ||
                        EnsureKeyPairInitialized(existingLocal))
                    {
                        existingLocal.MachineId = stableMachineId;
                        SaveLocalIdentity(existingLocal);
                    }

                    return new IdentityResolutionResult
                    {
                        EffectiveMachineId = stableMachineId,
                        InstallationId = existingLocal.InstallationId,
                        BindingDigest = existingLocal.BindingDigest,
                        WasCloneDetected = false,
                        OwnershipAmbiguous = false,
                        RequiresReRegistration = false,
                        ShouldPersistDbBinding = string.IsNullOrWhiteSpace(cleanDbMachineId)
                    };
                }

                // Binding mismatch OR missing/unreadable local identity alongside bound DB -> copied database
                var replacement = existingLocal ?? CreateNewLocalIdentity(env);
                Logger.Warning(
                    "Database installation mismatch detected (DB InstallationId={DbInstallId}, BindingMatch={BindingMatch}, HasLocalFile={HasLocal}). Isolating under local MachineId={LocalMachineId}.",
                    cleanDbInstallId, bindingMatchesEnv, existingLocal != null, replacement.MachineId);

                return new IdentityResolutionResult
                {
                    EffectiveMachineId = replacement.MachineId,
                    InstallationId = replacement.InstallationId,
                    BindingDigest = replacement.BindingDigest,
                    WasCloneDetected = true,
                    OwnershipAmbiguous = false,
                    RequiresReRegistration = true,
                    ShouldPersistDbBinding = true,
                    DiagnosticReason = "Database installation binding does not match this Windows profile and computer."
                };
            }

            // Case 2: Local installation file already exists, DB lacks binding metadata (e.g. restored legacy backup onto this machine)
            if (existingLocal != null)
            {
                bool legacyMatchesHostOrUnset = string.IsNullOrEmpty(cleanDbMachineId)
                    || string.Equals(cleanDbMachineId, existingLocal.MachineId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cleanDbMachineId, env.MachineName, StringComparison.OrdinalIgnoreCase);

                if (legacyMatchesHostOrUnset && (!hasEncryptedApiKey || dpapiDecryptionSucceeded))
                {
                    var adoptedId = !string.IsNullOrEmpty(cleanDbMachineId) ? cleanDbMachineId : existingLocal.MachineId;
                    if (!string.Equals(existingLocal.MachineId, adoptedId, StringComparison.Ordinal) ||
                        EnsureKeyPairInitialized(existingLocal))
                    {
                        existingLocal.MachineId = adoptedId;
                        SaveLocalIdentity(existingLocal);
                    }

                    return new IdentityResolutionResult
                    {
                        EffectiveMachineId = adoptedId,
                        InstallationId = existingLocal.InstallationId,
                        BindingDigest = existingLocal.BindingDigest,
                        ShouldPersistDbBinding = true
                    };
                }

                // Legacy DB from elsewhere opened on an already initialized installation -> fail safely
                return new IdentityResolutionResult
                {
                    EffectiveMachineId = existingLocal.MachineId,
                    InstallationId = existingLocal.InstallationId,
                    BindingDigest = existingLocal.BindingDigest,
                    WasCloneDetected = true,
                    OwnershipAmbiguous = true,
                    RequiresReRegistration = true,
                    ShouldPersistDbBinding = true,
                    DiagnosticReason = "Legacy database identity conflicts with existing local installation identity."
                };
            }

            // Case 3: Neither local identity file nor DB binding exists yet
            // Determine whether this is a fresh install, an authentic pre-hardening upgrade, or an ambiguous/copied legacy DB.
            if (string.IsNullOrEmpty(cleanDbMachineId))
            {
                var fresh = CreateNewLocalIdentity(env);
                return new IdentityResolutionResult
                {
                    EffectiveMachineId = fresh.MachineId,
                    InstallationId = fresh.InstallationId,
                    BindingDigest = fresh.BindingDigest,
                    ShouldPersistDbBinding = true
                };
            }

            // Pre-hardening DB with existing MachineId:
            // Safeguard: NEVER destructively wipe data on DPAPI failure alone; distinguish verified upgrade vs ambiguous ownership.
            if (hasEncryptedApiKey && !dpapiDecryptionSucceeded)
            {
                // DPAPI-protected credentials could not be decrypted by this Windows user profile/machine.
                // Do not inherit the old MachineId cleanly, and do not guess ownership; require controlled re-registration.
                var isolated = CreateNewLocalIdentity(env);
                Logger.Warning(
                    "Ambiguous legacy database ownership: DPAPI credential decryption failed under current profile while adopting pre-hardening DB (OldMachineId={OldMachineId}). Assigning isolated local MachineId={NewMachineId} and requiring re-registration.",
                    cleanDbMachineId, isolated.MachineId);

                return new IdentityResolutionResult
                {
                    EffectiveMachineId = isolated.MachineId,
                    InstallationId = isolated.InstallationId,
                    BindingDigest = isolated.BindingDigest,
                    WasCloneDetected = true,
                    OwnershipAmbiguous = true,
                    RequiresReRegistration = true,
                    ShouldPersistDbBinding = true,
                    DiagnosticReason = "DPAPI credentials could not be verified for this Windows profile; controlled re-registration is required."
                };
            }

            bool machineNameCompatible = string.IsNullOrWhiteSpace(env.MachineName)
                || string.Equals(cleanDbMachineId, env.MachineName, StringComparison.OrdinalIgnoreCase)
                || cleanDbMachineId.StartsWith(env.MachineName + "-", StringComparison.OrdinalIgnoreCase);

            bool strongLocalOwnership = (hasEncryptedApiKey && dpapiDecryptionSucceeded)
                || (machineNameCompatible && env.HasPriorLocalHistory);

            if (strongLocalOwnership)
            {
                // Legitimate in-place upgrade on original machine & Windows profile: preserve existing paired MachineId.
                var adopted = CreateLocalIdentityWithMachineId(env, cleanDbMachineId);
                Logger.Information("Adopted pre-hardening installation MachineId={MachineId} onto local installation binding.", adopted.MachineId);
                return new IdentityResolutionResult
                {
                    EffectiveMachineId = adopted.MachineId,
                    InstallationId = adopted.InstallationId,
                    BindingDigest = adopted.BindingDigest,
                    ShouldPersistDbBinding = true
                };
            }

            // Ambiguous pre-hardening DB (e.g. unconfigured or plaintext DB from another machine/new profile with no local history)
            var ambiguousIsolated = CreateNewLocalIdentity(env);
            Logger.Warning(
                "Ambiguous pre-hardening database ownership (DbMachineId={DbMachineId}, LocalHost={LocalHost}, PriorHistory={PriorHistory}). Isolating local MachineId={NewMachineId} and requiring verification.",
                cleanDbMachineId, env.MachineName, env.HasPriorLocalHistory, ambiguousIsolated.MachineId);

            return new IdentityResolutionResult
            {
                EffectiveMachineId = ambiguousIsolated.MachineId,
                InstallationId = ambiguousIsolated.InstallationId,
                BindingDigest = ambiguousIsolated.BindingDigest,
                WasCloneDetected = false,
                OwnershipAmbiguous = true,
                RequiresReRegistration = true,
                ShouldPersistDbBinding = true,
                DiagnosticReason = "Installation ownership could not be verified from local profile provenance; controlled device verification required."
            };
        }
    }

    public void PersistBoundMachineId(string machineId, string? preferredInstallationId = null)
    {
        var trimmed = (machineId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        lock (_fileLock)
        {
            var env = _environmentProvider();
            var current = TryLoadLocalIdentity(env);
            var installId = current?.InstallationId;
            if (string.IsNullOrWhiteSpace(installId))
            {
                installId = string.IsNullOrWhiteSpace(preferredInstallationId)
                    ? Guid.NewGuid().ToString("N")
                    : preferredInstallationId.Trim();
            }

            var identity = new LocalInstallationIdentity
            {
                InstallationId = installId,
                MachineId = trimmed,
                BindingDigest = ComputeBindingDigest(env, installId),
                DevicePrivateKeyPkcs8Base64 = current?.DevicePrivateKeyPkcs8Base64 ?? string.Empty,
                DevicePublicKeySpkiBase64 = current?.DevicePublicKeySpkiBase64 ?? string.Empty,
                DeviceKeyThumbprint = current?.DeviceKeyThumbprint ?? string.Empty,
                DeviceKeyVersion = current?.DeviceKeyVersion > 0 ? current.DeviceKeyVersion : 1
            };
            EnsureKeyPairInitialized(identity);
            SaveLocalIdentity(identity);
        }
    }

    public DeviceKeyInfo GetOrCreateDeviceKeyInfo()
    {
        lock (_fileLock)
        {
            var env = _environmentProvider();
            var existing = TryLoadLocalIdentity(env);
            if (existing == null)
            {
                existing = CreateNewLocalIdentity(env);
            }
            else if (EnsureKeyPairInitialized(existing))
            {
                SaveLocalIdentity(existing);
            }

            return new DeviceKeyInfo(
                existing.DevicePublicKeySpkiBase64,
                existing.DeviceKeyThumbprint,
                Math.Max(1, existing.DeviceKeyVersion));
        }
    }

    public (DeviceKeyInfo PublicInfo, string PrivateKeyPkcs8Base64) GenerateCandidateKeyPair(int nextVersion)
    {
        var (priv, pub) = DeviceRequestSigner.GenerateKeyPair(Math.Max(1, nextVersion));
        return (pub, priv);
    }

    public DeviceKeyInfo CreatePendingRotationKeyPair()
    {
        lock (_fileLock)
        {
            var current = GetOrCreateDeviceKeyInfo();
            var (_, pub) = DeviceRequestSigner.GenerateKeyPair(current.KeyVersion + 1);
            return pub;
        }
    }

    public void CommitRotatedDeviceKeyPair(DeviceKeyInfo publicInfo, string privateKeyPkcs8Base64, int newVersion)
    {
        lock (_fileLock)
        {
            var env = _environmentProvider();
            var existing = TryLoadLocalIdentity(env) ?? CreateNewLocalIdentity(env);
            existing.DevicePrivateKeyPkcs8Base64 = privateKeyPkcs8Base64;
            existing.DevicePublicKeySpkiBase64 = publicInfo.PublicKeySpkiBase64;
            existing.DeviceKeyThumbprint = publicInfo.KeyThumbprint;
            existing.DeviceKeyVersion = Math.Max(1, newVersion);
            SaveLocalIdentity(existing);
        }
    }

    public SignedDeviceRequest SignEdgeRequest(
        string functionPath,
        string action,
        string stationId,
        string machineId,
        string rawUtf8Body,
        long? timestampUnixSecondsOverride = null,
        string? nonceOverride = null)
    {
        lock (_fileLock)
        {
            var env = _environmentProvider();
            var existing = TryLoadLocalIdentity(env);
            if (existing == null)
            {
                existing = CreateNewLocalIdentity(env);
            }
            else if (EnsureKeyPairInitialized(existing))
            {
                SaveLocalIdentity(existing);
            }

            return DeviceRequestSigner.SignRequest(
                existing.DevicePrivateKeyPkcs8Base64,
                Math.Max(1, existing.DeviceKeyVersion),
                functionPath,
                action,
                stationId,
                machineId,
                rawUtf8Body,
                timestampUnixSecondsOverride,
                nonceOverride);
        }
    }

    private static bool EnsureKeyPairInitialized(LocalInstallationIdentity identity)
    {
        if (!string.IsNullOrWhiteSpace(identity.DevicePrivateKeyPkcs8Base64) &&
            !string.IsNullOrWhiteSpace(identity.DevicePublicKeySpkiBase64) &&
            !string.IsNullOrWhiteSpace(identity.DeviceKeyThumbprint) &&
            identity.DeviceKeyVersion >= 1)
        {
            return false;
        }

        var (privB64, pubInfo) = DeviceRequestSigner.GenerateKeyPair(Math.Max(1, identity.DeviceKeyVersion));
        identity.DevicePrivateKeyPkcs8Base64 = privB64;
        identity.DevicePublicKeySpkiBase64 = pubInfo.PublicKeySpkiBase64;
        identity.DeviceKeyThumbprint = pubInfo.KeyThumbprint;
        identity.DeviceKeyVersion = pubInfo.KeyVersion;
        return true;
    }

    private LocalInstallationIdentity? TryLoadLocalIdentity(InstallationEnvironmentSnapshot env)
    {
        try
        {
            if (!File.Exists(_identityFilePath))
                return null;

            var protectedContent = File.ReadAllText(_identityFilePath, Encoding.UTF8);
            var plaintext = WindowsDpapiProtection.Unprotect(protectedContent);
            if (string.IsNullOrWhiteSpace(plaintext))
            {
                Logger.Warning("Failed to decrypt installation identity file at {Path}.", _identityFilePath);
                return null;
            }

            var identity = JsonConvert.DeserializeObject<LocalInstallationIdentity>(plaintext);
            if (identity == null || string.IsNullOrWhiteSpace(identity.InstallationId) || string.IsNullOrWhiteSpace(identity.MachineId))
                return null;

            var expectedDigest = ComputeBindingDigest(env, identity.InstallationId);
            if (!string.Equals(identity.BindingDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Warning("Installation identity file binding mismatch (possibly copied from another profile/machine). Ignoring stale file.");
                return null;
            }

            return identity;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Error reading local installation identity file at {Path}.", _identityFilePath);
            return null;
        }
    }

    private void SaveLocalIdentity(LocalInstallationIdentity identity)
    {
        var dir = Path.GetDirectoryName(_identityFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonConvert.SerializeObject(identity);
        var protectedPayload = WindowsDpapiProtection.Protect(json);
        File.WriteAllText(_identityFilePath, protectedPayload, Encoding.UTF8);
    }

    private LocalInstallationIdentity CreateNewLocalIdentity(InstallationEnvironmentSnapshot env)
    {
        var installId = Guid.NewGuid().ToString("N");
        var host = SanitizeHostPrefix(env.MachineName);
        var generatedMachineId = $"{host}-{installId[..8].ToUpperInvariant()}";
        return CreateLocalIdentityWithMachineId(env, generatedMachineId, installId);
    }

    private LocalInstallationIdentity CreateLocalIdentityWithMachineId(
        InstallationEnvironmentSnapshot env,
        string machineId,
        string? installId = null)
    {
        var effectiveInstallId = installId ?? Guid.NewGuid().ToString("N");
        var identity = new LocalInstallationIdentity
        {
            InstallationId = effectiveInstallId,
            MachineId = machineId,
            BindingDigest = ComputeBindingDigest(env, effectiveInstallId)
        };
        EnsureKeyPairInitialized(identity);
        SaveLocalIdentity(identity);
        return identity;
    }

    private static string SanitizeHostPrefix(string? machineName)
    {
        if (string.IsNullOrWhiteSpace(machineName))
            return "MC";
        var cleaned = new string(machineName.Trim()
            .Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_')
            .ToArray());
        return string.IsNullOrEmpty(cleaned) ? "MC" : cleaned;
    }

    public static string ComputeBindingDigest(InstallationEnvironmentSnapshot env, string installationId)
    {
        var normalizedDir = NormalizePath(env.AppDataDirectory);
        var payload = $"{env.OsMachineGuid}|{env.UserSid}|{normalizedDir}|{installationId}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        }
        catch
        {
            return (path ?? string.Empty).Trim().ToUpperInvariant();
        }
    }

    private static string GetDefaultAppDataDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuelPro");

    private static InstallationEnvironmentSnapshot CaptureCurrentEnvironment() =>
        CaptureEnvironmentForDirectory(GetDefaultAppDataDir());

    private static InstallationEnvironmentSnapshot CaptureEnvironmentForDirectory(string appDataDir)
    {
        string machineGuid = OperatingSystem.IsWindows() ? ReadWindowsMachineGuid() : string.Empty;
        string userSid = OperatingSystem.IsWindows() ? ReadWindowsUserSid() : Environment.UserName;
        bool hasPriorHistory = DetectPriorLocalProfileHistory(appDataDir);

        return new InstallationEnvironmentSnapshot(
            machineGuid,
            userSid,
            Environment.MachineName ?? string.Empty,
            appDataDir,
            hasPriorHistory);
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWindowsMachineGuid()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid")?.ToString()?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWindowsUserSid()
    {
        try
        {
            return WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        }
        catch
        {
            return Environment.UserName;
        }
    }

    private static bool DetectPriorLocalProfileHistory(string appDataDir)
    {
        try
        {
            var backupDir = Path.Combine(appDataDir, "backups");
            if (Directory.Exists(backupDir) && Directory.EnumerateFiles(backupDir).Skip(1).Any())
                return true;

            var logsDir = Path.Combine(appDataDir, "logs");
            if (Directory.Exists(logsDir) && Directory.EnumerateFiles(logsDir).Skip(1).Any())
                return true;

            return false;
        }
        catch
        {
            return false;
        }
    }
}
