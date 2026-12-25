using System;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Services;
using Serilog;

namespace FuelPro.Sync;

/// <summary>
/// Evaluates runtime workstation permissions by combining the station-authoritative
/// computer role (Primary / Secondary / Tertiary), cloud revocation state,
/// and the currently authenticated PyroSync user role.
/// </summary>
public sealed class ComputerCapabilityService : IComputerCapabilityService, IDisposable
{
    private readonly SyncConfigService _syncConfigService;
    private readonly AuthService? _authService;
    private readonly ILogger _logger = Log.ForContext<ComputerCapabilityService>();
    private readonly object _stateLock = new();

    private ComputerRole _currentRole = ComputerRole.Primary;
    private bool _isAuthorizedDevice = true;
    private string? _revocationReason;
    private bool _requiresReRegistration;
    private bool _initialized;

    public event Action? CapabilityChanged;

    public ComputerCapabilityService(SyncConfigService syncConfigService, AuthService? authService = null)
    {
        _syncConfigService = syncConfigService ?? throw new ArgumentNullException(nameof(syncConfigService));
        _authService = authService;
        _syncConfigService.SettingsChanged += OnSyncSettingsChanged;
    }

    private void OnSyncSettingsChanged(SyncSettings settings)
    {
        ApplySettings(settings, notify: true);
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;

        try
        {
            var settings = _syncConfigService.GetSettingsAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            ApplySettings(settings, notify: false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not load computer capability state synchronously; keeping safe defaults.");
            lock (_stateLock)
            {
                _initialized = true;
            }
        }
    }

    private void ApplySettings(SyncSettings settings, bool notify)
    {
        var role = ComputerRoleExtensions.Parse(settings.ComputerRole, ComputerRole.Secondary);
        bool isAuthorized = !settings.IsDeviceRevoked && !settings.RequiresReRegistration;
        string? reason = settings.IsDeviceRevoked
            ? (string.IsNullOrWhiteSpace(settings.DeviceRevocationReason) ? "This computer's authorization was revoked by an administrator." : settings.DeviceRevocationReason)
            : (settings.RequiresReRegistration ? "Database copy or hardware change detected. Re-register this computer before making changes." : null);

        bool changed;
        lock (_stateLock)
        {
            changed = !_initialized ||
                      _currentRole != role ||
                      _isAuthorizedDevice != isAuthorized ||
                      _requiresReRegistration != settings.RequiresReRegistration ||
                      !string.Equals(_revocationReason, reason, StringComparison.Ordinal);

            _currentRole = role;
            _isAuthorizedDevice = isAuthorized;
            _requiresReRegistration = settings.RequiresReRegistration;
            _revocationReason = reason;
            _initialized = true;
        }

        if (notify && changed)
        {
            CapabilityChanged?.Invoke();
        }
    }

    public ComputerRole CurrentComputerRole
    {
        get
        {
            EnsureInitialized();
            lock (_stateLock) return _currentRole;
        }
    }

    public string CurrentComputerRoleDisplay => CurrentComputerRole.ToRoleString();
    public bool IsPrimaryComputer => CurrentComputerRole == ComputerRole.Primary;
    public bool IsSecondaryComputer => CurrentComputerRole == ComputerRole.Secondary;
    public bool IsTertiaryComputer => CurrentComputerRole == ComputerRole.Tertiary;

    public bool IsAuthorizedDevice
    {
        get
        {
            EnsureInitialized();
            lock (_stateLock) return _isAuthorizedDevice;
        }
    }

    public string? RevocationReason
    {
        get
        {
            EnsureInitialized();
            lock (_stateLock) return _revocationReason;
        }
    }

    private bool HasUnrecognizedUserRole =>
        _authService?.CurrentUser != null && _authService.CurrentUser.ParsedRole == UserRole.Unknown;

    public bool IsReadOnlyWorkstation => !IsAuthorizedDevice || IsTertiaryComputer;

    public bool CanModifyOperationalData =>
        !IsReadOnlyWorkstation && !HasUnrecognizedUserRole && !(_authService?.IsOwner ?? false);

    public bool CanApproveDsmSubmissions =>
        !IsReadOnlyWorkstation && !HasUnrecognizedUserRole && !(_authService?.IsOwner ?? false);

    public bool CanManageDsmAccounts =>
        !IsReadOnlyWorkstation &&
        (_authService?.CurrentUser == null || _authService.IsManager || _authService.IsOwner || _authService.IsDeveloper);

    public bool CanPushCloudSync =>
        !IsReadOnlyWorkstation && !HasUnrecognizedUserRole && !(_authService?.IsOwner ?? false);

    public bool CanManagePairing =>
        IsAuthorizedDevice && IsPrimaryComputer && !HasUnrecognizedUserRole && !(_authService?.IsOwner ?? false);

    public bool CanManageStationDevices =>
        IsAuthorizedDevice && !HasUnrecognizedUserRole &&
        ((_authService?.IsDeveloper ?? false) || (IsPrimaryComputer && !(_authService?.IsOwner ?? false)));

    public string CapabilityBannerMessage
    {
        get
        {
            if (!IsAuthorizedDevice)
            {
                return $"⚠️ Workstation Access Restricted: {RevocationReason ?? "Computer not authorized."}";
            }

            return CurrentComputerRole switch
            {
                ComputerRole.Primary => "Primary Computer — Full Station Administration & Operations",
                ComputerRole.Secondary => "Secondary Computer — Operational Entry, Approvals & DSM Account Management",
                ComputerRole.Tertiary => "Tertiary Computer (Read-Only View Mode) — Operational edits and sync uploads are disabled",
                _ => "Secondary Computer"
            };
        }
    }

    public void UpdateDeviceState(ComputerRole role, bool isAuthorized = true, string? revocationReason = null)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = !_initialized ||
                      _currentRole != role ||
                      _isAuthorizedDevice != isAuthorized ||
                      !string.Equals(_revocationReason, revocationReason, StringComparison.Ordinal);

            _currentRole = role;
            _isAuthorizedDevice = isAuthorized;
            _revocationReason = isAuthorized ? null : revocationReason;
            _requiresReRegistration = false;
            _initialized = true;
        }

        if (changed)
        {
            CapabilityChanged?.Invoke();
        }
    }

    public async Task RefreshAsync()
    {
        var settings = await _syncConfigService.GetSettingsAsync().ConfigureAwait(false);
        ApplySettings(settings, notify: true);
    }

    public Result EnsureCanModifyOperationalData(string? actionDescription = null)
    {
        if (CanModifyOperationalData) return Result.Ok();
        var action = string.IsNullOrWhiteSpace(actionDescription) ? "This operation" : actionDescription;
        if (!IsAuthorizedDevice)
        {
            return Result.Fail($"{action} is blocked: {RevocationReason ?? "This computer is not authorized for station writes."}");
        }
        if (IsTertiaryComputer)
        {
            return Result.Fail($"{action} is disabled: Tertiary workstations operate in Read-Only mode.");
        }
        return Result.Fail($"{action} is disabled for the current Owner user role (read-only).");
    }

    public Result EnsureCanApproveDsmSubmissions(string? actionDescription = null)
    {
        if (CanApproveDsmSubmissions) return Result.Ok();
        var action = string.IsNullOrWhiteSpace(actionDescription) ? "DSM submission approval" : actionDescription;
        if (!IsAuthorizedDevice)
        {
            return Result.Fail($"{action} is blocked: {RevocationReason ?? "This computer is not authorized."}");
        }
        if (IsTertiaryComputer)
        {
            return Result.Fail($"{action} is disabled: Tertiary workstations are Read-Only and cannot approve or claim DSM submissions.");
        }
        return Result.Fail($"{action} is disabled for the current user role.");
    }

    public Result EnsureCanManageDsmAccounts(string? actionDescription = null)
    {
        if (CanManageDsmAccounts) return Result.Ok();
        var action = string.IsNullOrWhiteSpace(actionDescription) ? "DSM account administration" : actionDescription;
        if (!IsAuthorizedDevice)
        {
            return Result.Fail($"{action} is blocked: {RevocationReason ?? "This computer is not authorized."}");
        }
        if (IsTertiaryComputer)
        {
            return Result.Fail($"{action} is disabled: Tertiary workstations are Read-Only and cannot modify DSM accounts or passwords.");
        }
        return Result.Fail($"{action} is restricted to authorized Manager, Owner, or Developer users.");
    }

    public Result EnsureCanPushCloudSync()
    {
        if (CanPushCloudSync) return Result.Ok();
        if (!IsAuthorizedDevice)
        {
            return Result.Fail(RevocationReason ?? "Cloud push disabled: workstation is revoked or unregistered.");
        }
        if (IsTertiaryComputer)
        {
            return Result.Fail("Cloud push disabled: Tertiary workstations operate in pull-only / read-only mode.");
        }
        return Result.Fail("Cloud push disabled for read-only user role.");
    }

    public Result EnsureCanManagePairing()
    {
        if (CanManagePairing) return Result.Ok();
        if (!IsAuthorizedDevice)
        {
            return Result.Fail(RevocationReason ?? "Pairing disabled: workstation is not authorized.");
        }
        return Result.Fail($"Pairing management is restricted to the station's Primary computer (this workstation is {CurrentComputerRoleDisplay}).");
    }

    public void Dispose()
    {
        _syncConfigService.SettingsChanged -= OnSyncSettingsChanged;
    }
}
