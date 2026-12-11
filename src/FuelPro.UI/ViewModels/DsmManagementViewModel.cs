using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FuelPro.UI.ViewModels;

/// <summary>Editable row used in the Nozzle Config tab UI.</summary>
public partial class EditableNozzleRow : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private int _nozzleId;
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private string _fuelType = "MS-I";
    public int SortOrder { get; set; }
}

public partial class ConnectedPumpOption : ObservableObject
{
    [ObservableProperty] private int _pumpId;
    [ObservableProperty] private bool _isSelected;
    public string DisplayName => $"Pump {PumpId}";
}

public partial class DsmManagementViewModel : ObservableObject, IDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly DsmAuthAdminService _authAdminService;
    private readonly ILogger _logger = Log.ForContext<DsmManagementViewModel>();
    private readonly Action _profileChangedHandler;
    private readonly AuthService? _authService;
    private readonly Action? _loggedOutHandler;
    private int _activeLoadSequence;
    private int _activeAssignmentSyncSequence;
    private int? _selectedDsmUserId;
    private bool _isRefreshingDsmOptions;
    private bool _isSelfRaisingProfileChange;
    private bool _disposed;

    // DSM Accounts
    public ObservableCollection<DsmUser> DsmUsers { get; } = new();
    [ObservableProperty] private string _newEmployeeCode = "";
    [ObservableProperty] private string _newFullName = "";
    [ObservableProperty] private string _newEmail = "";
    [ObservableProperty] private string _newMobileNumber = "";
    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountStatusForeground))]
    private string _accountStatusMessage = "";
    public string AccountStatusForeground =>
        string.IsNullOrWhiteSpace(AccountStatusMessage) ? "#37474F"
        : AccountStatusMessage.StartsWith("✅", StringComparison.Ordinal) ? "#2E7D32"
        : (AccountStatusMessage.StartsWith("ℹ️", StringComparison.Ordinal) ||
           AccountStatusMessage.StartsWith("⏳", StringComparison.Ordinal) ||
           AccountStatusMessage.StartsWith("⚠️", StringComparison.Ordinal)) ? "#E65100"
        : "#D32F2F";
    [ObservableProperty] private bool _isCreatingAccount;
    [ObservableProperty] private bool _isEditingUser;
    [ObservableProperty] private DsmUser? _editingUser;
    [ObservableProperty] private string _editingEmployeeCode = "";
    [ObservableProperty] private string _editingFullName = "";
    [ObservableProperty] private string _editingMobileNumber = "";
    [ObservableProperty] private string _editingEmail = "";

    // Password Editing (Locked by default, unlocked with Admin/Manager/Owner PIN)
    [ObservableProperty] private bool _isPasswordEditUnlocked;
    [ObservableProperty] private string _adminUnlockPin = "";
    [ObservableProperty] private string _editingNewPassword = "";
    [ObservableProperty] private string _passwordUnlockError = "";

    // Pump Assignments
    public ObservableCollection<DsmPumpAssignment> PumpAssignments { get; } = new();
    public ObservableCollection<DsmUser> ActiveDsmOptions { get; } = new();
    public ObservableCollection<int> PumpOptions { get; } = new();
    public ObservableCollection<ConnectedPumpOption> ConnectedPumpOptions { get; } = new();
    public string[] ShiftOptions { get; } = { "A", "B", "C" };

    [ObservableProperty] private DsmUser? _selectedDsmUser;
    [ObservableProperty] private int? _selectedPumpId;
    [ObservableProperty] private int? _selectedConnectedPumpId;
    [ObservableProperty] private string _selectedShift = "A";
    [ObservableProperty] private DateTime _assignmentDate = DateTime.Today;
    [ObservableProperty] private string _assignmentStatusMessage = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateAssignmentCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeactivateAssignmentCommand))]
    private bool _isAssigning;

    private bool CanAssignPump() => !IsAssigning;

    // Device Registrations
    public ObservableCollection<DsmDevice> DsmDevices { get; } = new();
    [ObservableProperty] private string _deviceStatusMessage = "";

    // Nozzle Config (PWA)
    private readonly SupabaseDsmService _supabaseDsmService;
    public ObservableCollection<PumpNozzleConfigDto> PumpNozzleConfigs { get; } = new();
    public ObservableCollection<EditableNozzleRow> EditableNozzles { get; } = new();
    public ObservableCollection<string> FuelTypeOptions { get; } = new();
    [ObservableProperty] private int? _nozzleConfigPumpId;
    [ObservableProperty] private string _nozzleConfigStatusMessage = "";

    public DsmManagementViewModel() : this(App.Services)
    {
    }

    [ActivatorUtilitiesConstructor]
    public DsmManagementViewModel(IServiceProvider? serviceProvider)
    {
        _serviceProvider = serviceProvider ?? App.Services;
        _authAdminService = _serviceProvider.GetRequiredService<DsmAuthAdminService>();
        _supabaseDsmService = _serviceProvider.GetRequiredService<SupabaseDsmService>();

        RefreshPumpAndFuelOptions();

        _profileChangedHandler = () =>
        {
            if (_disposed || _isSelfRaisingProfileChange) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(async () => await LoadDataAsync());
            }
            else
            {
                _ = LoadDataAsync();
            }
        };
        FuelPro.Core.Services.DsmEntryService.DsmProfileChanged += _profileChangedHandler;

        _authService = _serviceProvider.GetService<AuthService>();
        if (_authService != null)
        {
            _loggedOutHandler = ResetSessionUnlockState;
            _authService.LoggedOut += _loggedOutHandler;
        }

        _ = LoadDataAsync();
        _ = LoadAllNozzleConfigsAsync();
    }

    public void RefreshPumpAndFuelOptions()
    {
        var preservedPumpId = SelectedPumpId;
        PumpOptions.Clear();
        var pumpKeys = PumpConfiguration.PumpNozzleMapping.Keys.OrderBy(k => k).ToList();
        if (pumpKeys.Count == 0)
        {
            for (int i = 1; i <= Math.Max(6, PumpConfiguration.TotalPumps); i++) PumpOptions.Add(i);
        }
        else
        {
            foreach (var p in pumpKeys) PumpOptions.Add(p);
        }

        if (preservedPumpId.HasValue && PumpOptions.Contains(preservedPumpId.Value))
        {
            SelectedPumpId = preservedPumpId;
        }

        FuelTypeOptions.Clear();
        var fuelSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var val in PumpConfiguration.NozzleFuelStringMap.Values)
        {
            if (!string.IsNullOrWhiteSpace(val)) fuelSet.Add(val);
        }
        foreach (var std in new[] { "MS-I", "MS-II", "HSD", "CNG", "XP95", "Power" })
        {
            fuelSet.Add(std);
        }
        foreach (var f in fuelSet.OrderBy(x => x))
        {
            FuelTypeOptions.Add(f);
        }

        UpdateConnectedPumpOptions();
    }

    partial void OnSelectedDsmUserChanged(DsmUser? value)
    {
        if (_isRefreshingDsmOptions) return;

        var previousId = _selectedDsmUserId;
        _selectedDsmUserId = value?.DsmUserId;
        if (previousId != _selectedDsmUserId)
        {
            UpdateConnectedPumpOptions(clearSelection: true);
        }
    }

    partial void OnSelectedPumpIdChanged(int? value)
    {
        UpdateConnectedPumpOptions(clearSelection: true);
    }

    public void UpdateConnectedPumpOptions(bool clearSelection = false)
    {
        var previouslySelected = clearSelection
            ? new HashSet<int>()
            : ConnectedPumpOptions.Where(c => c.IsSelected).Select(c => c.PumpId).ToHashSet();
        ConnectedPumpOptions.Clear();
        if (SelectedPumpId.HasValue)
        {
            foreach (var p in PumpOptions)
            {
                if (p != SelectedPumpId.Value)
                {
                    ConnectedPumpOptions.Add(new ConnectedPumpOption
                    {
                        PumpId = p,
                        IsSelected = !clearSelection && previouslySelected.Contains(p)
                    });
                }
            }
        }
    }

    [ObservableProperty] private bool _showCompletedAssignments;

    partial void OnShowCompletedAssignmentsChanged(bool value)
    {
        _ = LoadDataAsync();
    }

    public async Task LoadDataAsync()
    {
        if (_disposed) return;
        int currentSeq = System.Threading.Interlocked.Increment(ref _activeLoadSequence);

        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();

            // Load DsmUsers (preserving any pending offline cloud-auth provisioning rows)
            var users = await context.DsmUsers.AsNoTracking().OrderBy(u => u.FullName).ToListAsync();

            // Load Assignments
            var query = context.DsmPumpAssignments
                .AsNoTracking()
                .Include(a => a.DsmUser)
                .AsQueryable();

            if (!ShowCompletedAssignments)
            {
                query = query.Where(a => a.IsActive);
            }

            var assignments = await query
                .OrderByDescending(a => a.AssignedDate)
                .ToListAsync();

            // Load Device Logs
            var devices = await context.DsmDevices
                .AsNoTracking()
                .Include(d => d.DsmUser)
                .OrderByDescending(d => d.LastSeen)
                .ToListAsync();

            if (_disposed || currentSeq != _activeLoadSequence) return;

            int? preservedDsmUserId = SelectedDsmUser?.DsmUserId ?? _selectedDsmUserId;
            var restoredUser = preservedDsmUserId.HasValue
                ? users.FirstOrDefault(u => u.IsActive && u.DsmUserId == preservedDsmUserId.Value)
                : null;

            _isRefreshingDsmOptions = true;
            try
            {
                DsmUsers.Clear();
                ActiveDsmOptions.Clear();
                foreach (var u in users)
                {
                    DsmUsers.Add(u);
                    if (u.IsActive) ActiveDsmOptions.Add(u);
                }

                SelectedDsmUser = restoredUser;
                _selectedDsmUserId = restoredUser?.DsmUserId;
            }
            finally
            {
                _isRefreshingDsmOptions = false;
            }

            if (preservedDsmUserId.HasValue && restoredUser == null)
            {
                // Selected DSM was deleted or deactivated; clear stale connected-pump options safely
                UpdateConnectedPumpOptions(clearSelection: true);
            }

            PumpAssignments.Clear();
            foreach (var a in assignments)
            {
                PumpAssignments.Add(a);
            }

            DsmDevices.Clear();
            foreach (var d in devices)
            {
                DsmDevices.Add(d);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load DSM management data");
            AccountStatusMessage = "❌ Error loading database data.";
        }
    }

    [RelayCommand]
    private async Task CreateAccountAsync()
    {
        var capCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanManageDsmAccounts("Provision DSM account");
        if (capCheck != null && !capCheck.Success)
        {
            AccountStatusMessage = $"❌ {capCheck.Error}";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewEmployeeCode) || string.IsNullOrWhiteSpace(NewFullName))
        {
            AccountStatusMessage = "❌ Employee Code / ID and DSM Full Name are required.";
            return;
        }

        bool hasPassword = !string.IsNullOrEmpty(NewPassword);
        var trimmedMobile = NewMobileNumber?.Trim() ?? string.Empty;
        var mobileDigits = new string(trimmedMobile.Where(char.IsDigit).ToArray());
        var trimmedEmail = NewEmail?.Trim() ?? string.Empty;

        if (!string.IsNullOrEmpty(trimmedEmail) && trimmedEmail.Length < 3)
        {
            AccountStatusMessage = "❌ Invalid email address or username (min 3 characters).";
            return;
        }

        if (hasPassword && NewPassword.Length < 6)
        {
            AccountStatusMessage = "❌ Password must be at least 6 characters.";
            return;
        }

        if (!string.IsNullOrEmpty(trimmedMobile) && mobileDigits.Length < 10)
        {
            AccountStatusMessage = "❌ Invalid mobile number (min 10 digits).";
            return;
        }

        if (hasPassword && string.IsNullOrEmpty(trimmedEmail) && mobileDigits.Length < 10)
        {
            AccountStatusMessage = "❌ Enter an Email/Username or Mobile Number (min 10 digits) when setting a PWA password.";
            return;
        }

        IsCreatingAccount = true;
        AccountStatusMessage = hasPassword ? "⏳ Creating DSM profile & PWA login..." : "⏳ Creating DSM profile...";

        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();

            var trimmedEmpCode = NewEmployeeCode.Trim();

            var dupEmpCode = await context.DsmUsers.AsNoTracking()
                .AnyAsync(u => u.EmployeeCode.ToLower() == trimmedEmpCode.ToLower());
            if (dupEmpCode)
            {
                AccountStatusMessage = $"❌ A DSM with Employee Code '{trimmedEmpCode}' already exists locally.";
                return;
            }

            if (!string.IsNullOrWhiteSpace(trimmedMobile))
            {
                var dupMobile = await context.DsmUsers.AsNoTracking().FirstOrDefaultAsync(u => u.MobileNumber == trimmedMobile);
                if (dupMobile != null)
                {
                    AccountStatusMessage = "❌ A user with this mobile number already exists locally.";
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(trimmedEmail))
            {
                var dupEmail = await context.DsmUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Email.ToLower() == trimmedEmail.ToLower());
                if (dupEmail != null)
                {
                    AccountStatusMessage = "❌ A user with this email address already exists locally.";
                    return;
                }
            }

            string authUserId = string.Empty;
            string? pendingPasswordProtected = null;
            bool isCloudAuthSynced = true;
            string? deferredReason = null;

            if (hasPassword)
            {
                var cloudRes = await _authAdminService.CreateDsmAuthUserDetailedAsync(
                    trimmedEmail,
                    trimmedMobile,
                    NewPassword,
                    NewFullName.Trim(),
                    trimmedEmpCode);

                if (cloudRes.Success && !string.IsNullOrWhiteSpace(cloudRes.Data))
                {
                    authUserId = cloudRes.Data;
                    isCloudAuthSynced = true;
                    pendingPasswordProtected = null;
                }
                else if (IsDeferrableCloudFailure(cloudRes.FailureKind))
                {
                    pendingPasswordProtected = OfflineCredentialProtector.Protect(NewPassword);
                    isCloudAuthSynced = false;
                    deferredReason = DescribeDeferredCloudReason(cloudRes.FailureKind);
                }
                else
                {
                    AccountStatusMessage = $"❌ {cloudRes.Error}";
                    return;
                }
            }

            var dsmUser = new DsmUser
            {
                EmployeeCode = trimmedEmpCode,
                FullName = NewFullName.Trim(),
                Email = trimmedEmail,
                MobileNumber = trimmedMobile,
                AuthUserId = authUserId,
                IsActive = true,
                CreatedAt = DateTime.Now,
                LocalPasswordHash = hasPassword ? BCrypt.Net.BCrypt.HashPassword(NewPassword) : null,
                PendingSyncPasswordProtected = pendingPasswordProtected,
                IsCloudAuthSynced = isCloudAuthSynced
            };

            context.DsmUsers.Add(dsmUser);
            await context.SaveChangesAsync();

            NewEmployeeCode = "";
            NewFullName = "";
            NewEmail = "";
            NewMobileNumber = "";
            NewPassword = "";

            NotifyOtherViewsOfDsmProfileChange();
            await LoadDataAsync();

            if (hasPassword && !string.IsNullOrWhiteSpace(authUserId))
            {
                var syncState = await PushDsmUserNowAsync(dsmUser.DsmUserId);
                AccountStatusMessage = syncState == FuelPro.Sync.RecordSyncVerificationState.Synced
                    ? $"✅ DSM profile '{dsmUser.FullName}' created successfully and synced to cloud (PWA ready)."
                    : $"✅ DSM profile '{dsmUser.FullName}' created successfully (PWA auth ready; table sync pending).";
            }
            else if (hasPassword && !isCloudAuthSynced)
            {
                AccountStatusMessage = $"✅ DSM profile '{dsmUser.FullName}' created successfully ({deferredReason}).";
            }
            else
            {
                await PushDsmUserNowAsync(dsmUser.DsmUserId);
                AccountStatusMessage = $"✅ DSM profile '{dsmUser.FullName}' created successfully.";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to create DSM user profile locally");
            AccountStatusMessage = $"❌ Local save failed: {ex.Message}";
        }
        finally
        {
            IsCreatingAccount = false;
        }
    }

    [RelayCommand]
    private async Task ToggleUserActiveAsync(DsmUser? user)
    {
        if (user == null) return;

        var capCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanManageDsmAccounts("Update DSM account status");
        if (capCheck != null && !capCheck.Success)
        {
            AccountStatusMessage = $"❌ {capCheck.Error}";
            return;
        }

        try
        {
            AccountStatusMessage = "⏳ Updating account status...";
            var nextActiveState = !user.IsActive;

            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var dbUser = await context.DsmUsers.FirstOrDefaultAsync(u => u.DsmUserId == user.DsmUserId);
            if (dbUser != null)
            {
                bool hasPendingPw = !string.IsNullOrEmpty(dbUser.PendingSyncPasswordProtected);
                bool isCloudSynced = !hasPendingPw && dbUser.IsCloudAuthSynced;
                if (!string.IsNullOrWhiteSpace(dbUser.AuthUserId))
                {
                    var cloudToggle = await _authAdminService.ToggleDsmAuthUserActiveDetailedAsync(dbUser.AuthUserId, nextActiveState);
                    isCloudSynced = cloudToggle.Success && !hasPendingPw;
                }

                dbUser.IsActive = nextActiveState;
                dbUser.IsCloudAuthSynced = isCloudSynced;
                context.Entry(dbUser).State = EntityState.Modified;
                await context.SaveChangesAsync();
                await PushDsmUserNowAsync(dbUser.DsmUserId);
            }

            AccountStatusMessage = $"✅ Account active state updated to: {nextActiveState}";
            NotifyOtherViewsOfDsmProfileChange();
            await LoadDataAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to toggle DSM user active status");
            AccountStatusMessage = $"❌ Update failed: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanAssignPump))]
    private async Task CreateAssignmentAsync()
    {
        if (IsAssigning) return;

        var capCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanModifyOperationalData("Assign DSM pump");
        if (capCheck != null && !capCheck.Success)
        {
            AssignmentStatusMessage = $"❌ {capCheck.Error}";
            return;
        }

        if (SelectedDsmUser == null)
        {
            AssignmentStatusMessage = "❌ Please select a DSM user.";
            return;
        }

        if (SelectedPumpId == null)
        {
            AssignmentStatusMessage = "❌ Please select a Pump.";
            return;
        }

        if (string.IsNullOrEmpty(SelectedShift))
        {
            AssignmentStatusMessage = "❌ Please select a Shift.";
            return;
        }

        IsAssigning = true;
        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();

            // Validation Rule: One pump can only have one active DSM per Shift — deactivate any existing active matches
            var activeAssignments = await context.DsmPumpAssignments
                .Include(a => a.DsmUser)
                .Where(a => a.PumpId == SelectedPumpId.Value &&
                            a.ShiftType == SelectedShift &&
                            a.IsActive)
                .ToListAsync();

            foreach (var activeAssignment in activeAssignments)
            {
                // Deactivate the old active assignment to ensure only one active DSM exists at a time
                activeAssignment.IsActive = false;
                context.Entry(activeAssignment).State = EntityState.Modified;
                _logger.Information("Deactivating previous active assignment {AssignmentId} of {DsmName} on Pump {PumpId} Shift {Shift}",
                    activeAssignment.DsmPumpAssignmentId, activeAssignment.DsmUser?.FullName, activeAssignment.PumpId, activeAssignment.ShiftType);
            }

            var selectedConnected = ConnectedPumpOptions
                .Where(c => c.IsSelected && c.PumpId != SelectedPumpId.Value)
                .Select(c => c.PumpId)
                .Distinct()
                .Take(3)
                .ToList();

            // Backward compatibility fallback if user had selected legacy dropdown
            if (selectedConnected.Count == 0 && SelectedConnectedPumpId.HasValue && SelectedConnectedPumpId.Value != SelectedPumpId.Value)
            {
                selectedConnected.Add(SelectedConnectedPumpId.Value);
            }

            int? firstConnected = selectedConnected.Count > 0 ? selectedConnected[0] : null;
            string? connectedJson = selectedConnected.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(selectedConnected) : null;

            var assignment = new DsmPumpAssignment
            {
                DsmUserId = SelectedDsmUser.DsmUserId,
                PumpId = SelectedPumpId.Value,
                ConnectedPumpId = firstConnected,
                ConnectedPumpIdsJson = connectedJson,
                ShiftType = SelectedShift,
                IsActive = true,
                AssignedDate = AssignmentDate.Date + DateTime.Now.TimeOfDay
            };

            context.DsmPumpAssignments.Add(assignment);
            await context.SaveChangesAsync();

            // Reset selection fields and update UI immediately after local persistence
            foreach (var opt in ConnectedPumpOptions) opt.IsSelected = false;
            SelectedConnectedPumpId = null;

            var syncConfig = _serviceProvider.GetService(typeof(FuelPro.Sync.SyncConfigService)) as FuelPro.Sync.SyncConfigService
                ?? App.Services?.GetService(typeof(FuelPro.Sync.SyncConfigService)) as FuelPro.Sync.SyncConfigService;
            var syncSettings = syncConfig != null ? await syncConfig.GetSettingsAsync() : null;
            var syncEngine = _serviceProvider.GetService(typeof(FuelPro.Sync.SyncEngine)) as FuelPro.Sync.SyncEngine
                ?? App.Services?.GetService(typeof(FuelPro.Sync.SyncEngine)) as FuelPro.Sync.SyncEngine;

            bool cloudSyncActive = syncEngine != null && syncSettings?.SyncEnabled == true;
            System.Threading.Interlocked.Increment(ref _activeAssignmentSyncSequence);
            AssignmentStatusMessage = cloudSyncActive
                ? "✅ Assignment saved locally. Syncing to cloud..."
                : "✅ Assignment saved locally (cloud sync is disabled).";

            await LoadDataAsync();

            if (cloudSyncActive)
            {
                _ = VerifyAssignmentSyncAsync(syncEngine!, assignment.DsmPumpAssignmentId, isDeactivation: false);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to create pump assignment");
            System.Threading.Interlocked.Increment(ref _activeAssignmentSyncSequence);
            AssignmentStatusMessage = $"❌ Error: {ex.Message}";
        }
        finally
        {
            IsAssigning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAssignPump))]
    private async Task DeactivateAssignmentAsync(DsmPumpAssignment? assignment)
    {
        if (assignment == null || IsAssigning) return;

        IsAssigning = true;
        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var dbAssignment = await context.DsmPumpAssignments.FirstOrDefaultAsync(a => a.DsmPumpAssignmentId == assignment.DsmPumpAssignmentId);
            if (dbAssignment != null)
            {
                dbAssignment.IsActive = false;
                context.Entry(dbAssignment).State = EntityState.Modified;
                await context.SaveChangesAsync();

                var syncConfig = _serviceProvider.GetService(typeof(FuelPro.Sync.SyncConfigService)) as FuelPro.Sync.SyncConfigService
                    ?? App.Services?.GetService(typeof(FuelPro.Sync.SyncConfigService)) as FuelPro.Sync.SyncConfigService;
                var syncSettings = syncConfig != null ? await syncConfig.GetSettingsAsync() : null;
                var syncEngine = _serviceProvider.GetService(typeof(FuelPro.Sync.SyncEngine)) as FuelPro.Sync.SyncEngine
                    ?? App.Services?.GetService(typeof(FuelPro.Sync.SyncEngine)) as FuelPro.Sync.SyncEngine;

                bool cloudSyncActive = syncEngine != null && syncSettings?.SyncEnabled == true;
                System.Threading.Interlocked.Increment(ref _activeAssignmentSyncSequence);
                AssignmentStatusMessage = cloudSyncActive
                    ? "✅ Assignment deactivated locally. Syncing to cloud..."
                    : "✅ Assignment deactivated locally (cloud sync is disabled).";

                await LoadDataAsync();

                if (cloudSyncActive)
                {
                    _ = VerifyAssignmentSyncAsync(syncEngine!, dbAssignment.DsmPumpAssignmentId, isDeactivation: true);
                }
            }
            else
            {
                System.Threading.Interlocked.Increment(ref _activeAssignmentSyncSequence);
                AssignmentStatusMessage = "✅ Assignment deactivated locally.";
                await LoadDataAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to deactivate assignment");
            System.Threading.Interlocked.Increment(ref _activeAssignmentSyncSequence);
            AssignmentStatusMessage = $"❌ Error: {ex.Message}";
        }
        finally
        {
            IsAssigning = false;
        }
    }

    private async Task VerifyAssignmentSyncAsync(
        FuelPro.Sync.SyncEngine syncEngine,
        int assignmentId,
        bool isDeactivation,
        TimeSpan? lockTimeoutOverride = null)
    {
        var callerSyncContext = System.Threading.SynchronizationContext.Current;
        int seq = System.Threading.Interlocked.Increment(ref _activeAssignmentSyncSequence);

        void PublishStatus(string message)
        {
            if (_disposed || seq != System.Threading.Volatile.Read(ref _activeAssignmentSyncSequence))
                return;

            if (callerSyncContext == null)
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished && !dispatcher.CheckAccess())
                {
                    _ = dispatcher.BeginInvoke(() =>
                    {
                        if (!_disposed && seq == System.Threading.Volatile.Read(ref _activeAssignmentSyncSequence))
                        {
                            AssignmentStatusMessage = message;
                        }
                    });
                    return;
                }
            }

            AssignmentStatusMessage = message;
        }

        try
        {
            var verification = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync(
                "DsmPumpAssignments",
                assignmentId,
                lockTimeoutOverride);

            if (verification.State == FuelPro.Sync.RecordSyncVerificationState.PendingLockContention)
            {
                PublishStatus(isDeactivation
                    ? "⏳ Assignment deactivated locally. Cloud verification is still pending; automatic retry will continue."
                    : "⏳ Assignment saved locally. Cloud verification is still pending; automatic retry will continue.");

                verification = await WaitAndReverifyAfterActiveCycleAsync(syncEngine, assignmentId, seq);
            }

            if (_disposed || seq != System.Threading.Volatile.Read(ref _activeAssignmentSyncSequence))
                return;

            string finalMessage = verification.State switch
            {
                FuelPro.Sync.RecordSyncVerificationState.Synced => isDeactivation
                    ? "✅ Assignment deactivated and synced to cloud."
                    : "✅ Assignment saved and synced to cloud.",
                FuelPro.Sync.RecordSyncVerificationState.PendingLockContention => isDeactivation
                    ? "⏳ Assignment deactivated locally. Cloud verification is still pending; automatic retry will continue."
                    : "⏳ Assignment saved locally. Cloud verification is still pending; automatic retry will continue.",
                _ => isDeactivation
                    ? $"⚠️ Assignment deactivated locally; cloud sync pending ({verification.Message ?? "pending retry"})."
                    : $"⚠️ Assignment saved locally; cloud sync pending ({verification.Message ?? "pending retry"})."
            };

            PublishStatus(finalMessage);
        }
        catch (Exception syncEx)
        {
            _logger.Warning(syncEx, "Failed to verify assignment cloud sync after save (LocalId={Id})", assignmentId);
            PublishStatus(isDeactivation
                ? $"⚠️ Assignment deactivated locally; cloud sync pending ({syncEx.Message})."
                : $"⚠️ Assignment saved locally; cloud sync pending ({syncEx.Message}).");
        }
    }

    private async Task<FuelPro.Sync.RecordSyncVerificationResult> WaitAndReverifyAfterActiveCycleAsync(
        FuelPro.Sync.SyncEngine syncEngine,
        int assignmentId,
        int seq)
    {
        var overallDeadline = DateTime.UtcNow.AddSeconds(90);
        FuelPro.Sync.RecordSyncVerificationResult lastResult =
            new(FuelPro.Sync.RecordSyncVerificationState.PendingLockContention,
                "Cloud verification is still pending; automatic retry will continue.");

        while (!_disposed &&
               seq == System.Threading.Volatile.Read(ref _activeAssignmentSyncSequence) &&
               DateTime.UtcNow < overallDeadline)
        {
            if (syncEngine.IsSyncCycleBusy)
            {
                var statusAdvancedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnStatus(FuelPro.Sync.SyncStatusInfo _)
                {
                    if (!syncEngine.IsSyncCycleBusy)
                    {
                        statusAdvancedTcs.TrySetResult(true);
                    }
                }

                syncEngine.SyncStatusChanged += OnStatus;
                try
                {
                    if (!syncEngine.IsSyncCycleBusy)
                    {
                        statusAdvancedTcs.TrySetResult(true);
                    }
                    await Task.WhenAny(statusAdvancedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                }
                finally
                {
                    syncEngine.SyncStatusChanged -= OnStatus;
                }
            }
            else
            {
                await Task.Delay(250);
            }

            if (_disposed || seq != System.Threading.Volatile.Read(ref _activeAssignmentSyncSequence))
                return lastResult;

            lastResult = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync("DsmPumpAssignments", assignmentId);
            if (lastResult.State != FuelPro.Sync.RecordSyncVerificationState.PendingLockContention)
            {
                return lastResult;
            }
        }

        return lastResult;
    }

    [RelayCommand]
    private void StartEditUser(DsmUser? user)
    {
        if (user == null) return;
        EditingUser = user;
        EditingEmployeeCode = user.EmployeeCode ?? "";
        EditingFullName = user.FullName ?? "";
        EditingMobileNumber = user.MobileNumber ?? "";
        EditingEmail = user.Email ?? "";
        IsEditingUser = true;
        AccountStatusMessage = "";
        IsPasswordEditUnlocked = false;
        AdminUnlockPin = "";
        EditingNewPassword = "";
        PasswordUnlockError = "";
    }

    [RelayCommand]
    private void CancelEditUser()
    {
        IsEditingUser = false;
        EditingUser = null;
        EditingEmployeeCode = "";
        EditingFullName = "";
        EditingMobileNumber = "";
        EditingEmail = "";
        IsPasswordEditUnlocked = false;
        AdminUnlockPin = "";
        EditingNewPassword = "";
        PasswordUnlockError = "";
    }

    private void ResetSessionUnlockState()
    {
        IsPasswordEditUnlocked = false;
        AdminUnlockPin = "";
        EditingNewPassword = "";
        PasswordUnlockError = "";
    }

    [RelayCommand]
    private async Task UnlockPasswordEditAsync()
    {
        PasswordUnlockError = "";
        var pin = AdminUnlockPin?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(pin))
        {
            PasswordUnlockError = "❌ Please enter Admin / Manager / Owner PIN.";
            return;
        }

        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var (matchedCandidates, matchError) = await FindMatchingLocalOperatorsAsync(context, pin, allowDeveloper: true);

            if (matchedCandidates.Count == 0)
            {
                PasswordUnlockError = $"❌ {matchError ?? "Invalid Admin / Manager / Owner PIN."}";
                return;
            }

            var nonDevOperator = matchedCandidates.FirstOrDefault(u => !u.IsDeveloper && !string.Equals(u.Role, "Developer", StringComparison.OrdinalIgnoreCase));
            if (nonDevOperator != null)
            {
                var syncCfg = _serviceProvider.GetService<SyncConfigService>();
                var operatorSessions = _serviceProvider.GetService<IOperatorSessionService>() ?? syncCfg?.OperatorSessionService;
                operatorSessions?.SetDesktopOperatorCredential(nonDevOperator.Username, pin, nonDevOperator.Role);
            }

            IsPasswordEditUnlocked = true;
            PasswordUnlockError = "";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to verify admin PIN for password unlock");
            PasswordUnlockError = $"❌ Verification error: {ex.Message}";
        }
        finally
        {
            AdminUnlockPin = "";
        }
    }

    [RelayCommand]
    private void RelockPasswordEdit()
    {
        IsPasswordEditUnlocked = false;
        AdminUnlockPin = "";
        EditingNewPassword = "";
        PasswordUnlockError = "";
    }

    [RelayCommand]
    private async Task SaveUserEditAsync()
    {
        if (EditingUser == null) return;

        var capCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanManageDsmAccounts("Update DSM account");
        if (capCheck != null && !capCheck.Success)
        {
            AccountStatusMessage = $"❌ {capCheck.Error}";
            return;
        }

        var newEmpCode = EditingEmployeeCode?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(newEmpCode))
        {
            AccountStatusMessage = "❌ Employee Code / ID is required.";
            return;
        }

        var newName = EditingFullName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(newName))
        {
            AccountStatusMessage = "❌ Full Name is required.";
            return;
        }

        var newMobile = EditingMobileNumber?.Trim() ?? "";
        var newEmail = EditingEmail?.Trim() ?? "";
        var requestedPassword = IsPasswordEditUnlocked && !string.IsNullOrEmpty(EditingNewPassword)
            ? EditingNewPassword
            : null;

        if (requestedPassword != null && requestedPassword.Length < 6)
        {
            AccountStatusMessage = "❌ Password must be at least 6 characters.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(newEmail) && newEmail.Length < 3)
        {
            AccountStatusMessage = "❌ Invalid email address (min 3 characters).";
            return;
        }

        try
        {
            AccountStatusMessage = "⏳ Saving DSM profile...";
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();

            var empCodeDuplicate = await context.DsmUsers
                .AsNoTracking()
                .AnyAsync(u => u.DsmUserId != EditingUser.DsmUserId && u.EmployeeCode.ToLower() == newEmpCode.ToLower() && u.IsActive);
            if (empCodeDuplicate)
            {
                AccountStatusMessage = $"❌ A DSM with Employee Code '{newEmpCode}' already exists.";
                return;
            }

            var duplicateExists = await context.DsmUsers
                .AsNoTracking()
                .AnyAsync(u => u.DsmUserId != EditingUser.DsmUserId && u.FullName.ToLower() == newName.ToLower() && u.IsActive);
            if (duplicateExists)
            {
                AccountStatusMessage = $"❌ A DSM with the name '{newName}' already exists.";
                return;
            }

            if (!string.IsNullOrWhiteSpace(newMobile))
            {
                var mobileDup = await context.DsmUsers
                    .AsNoTracking()
                    .AnyAsync(u => u.DsmUserId != EditingUser.DsmUserId && u.MobileNumber == newMobile);
                if (mobileDup)
                {
                    AccountStatusMessage = $"❌ Mobile number '{newMobile}' is already assigned to another DSM.";
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(newEmail))
            {
                var emailDup = await context.DsmUsers
                    .AsNoTracking()
                    .AnyAsync(u => u.DsmUserId != EditingUser.DsmUserId && u.Email.ToLower() == newEmail.ToLower());
                if (emailDup)
                {
                    AccountStatusMessage = $"❌ Email '{newEmail}' is already assigned to another DSM.";
                    return;
                }
            }

            var oldName = EditingUser.FullName ?? "";
            bool passwordChanged = requestedPassword != null;
            var effectiveMobile = !string.IsNullOrWhiteSpace(newMobile) ? newMobile : (EditingUser.MobileNumber ?? "");
            var effectiveMobileDigits = new string(effectiveMobile.Where(char.IsDigit).ToArray());

            if (passwordChanged && string.IsNullOrWhiteSpace(newEmail) && effectiveMobileDigits.Length < 10)
            {
                AccountStatusMessage = "❌ Enter an Email/Username or Mobile Number (min 10 digits) before setting a PWA password.";
                return;
            }

            var targetAuthUserId = EditingUser.AuthUserId?.Trim() ?? string.Empty;
            bool isCloudSynced = true;
            string? pendingPasswordProtected = EditingUser.PendingSyncPasswordProtected;
            string? deferredReason = null;

            if (string.IsNullOrWhiteSpace(targetAuthUserId) && requestedPassword != null)
            {
                var cloudCreate = await _authAdminService.CreateDsmAuthUserDetailedAsync(
                    newEmail,
                    effectiveMobile,
                    requestedPassword,
                    newName,
                    newEmpCode);

                if (cloudCreate.Success && !string.IsNullOrWhiteSpace(cloudCreate.Data))
                {
                    targetAuthUserId = cloudCreate.Data;
                    isCloudSynced = true;
                    pendingPasswordProtected = null;
                }
                else if (IsDeferrableCloudFailure(cloudCreate.FailureKind))
                {
                    pendingPasswordProtected = OfflineCredentialProtector.Protect(requestedPassword);
                    isCloudSynced = false;
                    deferredReason = DescribeDeferredCloudReason(cloudCreate.FailureKind);
                }
                else
                {
                    AccountStatusMessage = $"❌ {cloudCreate.Error}";
                    return;
                }
            }
            else if (!string.IsNullOrWhiteSpace(targetAuthUserId))
            {
                var cloudUpdate = await _authAdminService.UpdateDsmAuthUserProfileDetailedAsync(
                    targetAuthUserId,
                    newName,
                    newEmpCode,
                    effectiveMobile,
                    newEmail,
                    requestedPassword);

                if (cloudUpdate.Success)
                {
                    isCloudSynced = true;
                    if (requestedPassword != null)
                    {
                        pendingPasswordProtected = null;
                    }
                }
                else if (IsDeferrableCloudFailure(cloudUpdate.FailureKind))
                {
                    isCloudSynced = false;
                    if (requestedPassword != null)
                    {
                        pendingPasswordProtected = OfflineCredentialProtector.Protect(requestedPassword);
                    }
                    deferredReason = DescribeDeferredCloudReason(cloudUpdate.FailureKind);
                }
                else
                {
                    AccountStatusMessage = $"❌ {cloudUpdate.Error}";
                    return;
                }
            }

            await using var tx = await context.Database.BeginTransactionAsync();
            var dbUser = await context.DsmUsers.FirstOrDefaultAsync(u => u.DsmUserId == EditingUser.DsmUserId);
            if (dbUser != null)
            {
                dbUser.EmployeeCode = newEmpCode;
                dbUser.FullName = newName;
                if (!string.IsNullOrWhiteSpace(newMobile))
                {
                    dbUser.MobileNumber = newMobile;
                }
                dbUser.Email = newEmail;
                if (!string.IsNullOrWhiteSpace(targetAuthUserId))
                {
                    dbUser.AuthUserId = targetAuthUserId;
                }
                if (requestedPassword != null)
                {
                    dbUser.LocalPasswordHash = BCrypt.Net.BCrypt.HashPassword(requestedPassword);
                }
                dbUser.PendingSyncPasswordProtected = pendingPasswordProtected;
                dbUser.IsCloudAuthSynced = isCloudSynced;
                context.Entry(dbUser).State = EntityState.Modified;
                await context.SaveChangesAsync();
            }

            if (!string.IsNullOrWhiteSpace(oldName) && !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            {
                var profile = await context.DsmProfiles.FirstOrDefaultAsync(p => p.DsmName.ToLower() == oldName.ToLower());
                if (profile != null)
                {
                    profile.DsmName = newName;
                    var scopedProfileRepo = new FuelPro.Data.Repositories.DsmProfileRepository(context);
                    var propagateResult = await scopedProfileRepo.UpdateAsync(profile);
                    if (!propagateResult.Success)
                    {
                        await tx.RollbackAsync();
                        AccountStatusMessage = $"❌ {propagateResult.Error}";
                        return;
                    }
                }
                else
                {
                    var entries = await context.DsmEntries.Where(e => e.DsmName.ToLower() == oldName.ToLower()).ToListAsync();
                    foreach (var e in entries) e.DsmName = newName;

                    var debtors = await context.DsmPersonalDebtors.Where(d => d.DsmName.ToLower() == oldName.ToLower()).ToListAsync();
                    foreach (var d in debtors) d.DsmName = newName;

                    var balances = await context.OpeningBalances
                        .Where(b => (b.EntityType == "DsmLoss" || b.EntityType == "DSM") && b.EntityIdentifier.ToLower() == oldName.ToLower())
                        .ToListAsync();
                    foreach (var b in balances) b.EntityIdentifier = newName;

                    await context.SaveChangesAsync();
                }
            }

            await tx.CommitAsync();

            var editedId = dbUser?.DsmUserId ?? EditingUser.DsmUserId;
            IsEditingUser = false;
            EditingUser = null;
            IsPasswordEditUnlocked = false;
            AdminUnlockPin = "";
            EditingNewPassword = "";
            PasswordUnlockError = "";
            NotifyOtherViewsOfDsmProfileChange();
            await LoadDataAsync();

            if (isCloudSynced && !string.IsNullOrWhiteSpace(targetAuthUserId))
            {
                var syncState = await PushDsmUserNowAsync(editedId);
                AccountStatusMessage = syncState == FuelPro.Sync.RecordSyncVerificationState.Synced
                    ? (passwordChanged
                        ? $"✅ DSM profile and password updated for '{newName}' and synced to cloud (PWA ready)."
                        : $"✅ DSM profile updated for '{newName}' and synced to cloud.")
                    : (passwordChanged
                        ? $"✅ DSM profile and password updated for '{newName}' (PWA auth ready; table sync pending)."
                        : $"✅ DSM profile updated for '{newName}' (table sync pending).");
            }
            else if (!isCloudSynced)
            {
                AccountStatusMessage = passwordChanged
                    ? $"✅ DSM profile and password updated locally for '{newName}' ({deferredReason})."
                    : $"✅ DSM profile updated locally for '{newName}' ({deferredReason}).";
            }
            else
            {
                await PushDsmUserNowAsync(editedId);
                AccountStatusMessage = passwordChanged
                    ? $"✅ DSM profile and password updated for '{newName}'."
                    : $"✅ DSM profile updated for '{newName}'.";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update DSM user details");
            AccountStatusMessage = $"❌ Update failed: {ex.Message}";
        }
    }

    private void NotifyOtherViewsOfDsmProfileChange()
    {
        _isSelfRaisingProfileChange = true;
        try
        {
            FuelPro.Core.Services.DsmEntryService.RaiseDsmProfileChanged();
        }
        finally
        {
            _isSelfRaisingProfileChange = false;
        }
    }

    private async Task<(List<User> MatchedUsers, string? ErrorMessage)> FindMatchingLocalOperatorsAsync(
        FuelProDbContext context,
        string pin,
        bool allowDeveloper)
    {
        var activeUsers = await context.Users
            .AsNoTracking()
            .Where(u => u.IsActive)
            .OrderBy(u => u.UserId)
            .ToListAsync();

        var orderedCandidates = new List<User>();
        var seenUserIds = new HashSet<int>();

        bool IsEligibleOperator(User u) =>
            u.Role == "Owner" || u.Role == "Admin" || u.Role == "Manager" || u.IsOwner || u.IsManager ||
            (allowDeveloper && (u.Role == "Developer" || u.IsDeveloper));

        var currentUser = _authService?.CurrentUser;
        if (currentUser != null && currentUser.IsActive && IsEligibleOperator(currentUser) &&
            !string.IsNullOrEmpty(currentUser.PinHash) && BCrypt.Net.BCrypt.Verify(pin, currentUser.PinHash))
        {
            orderedCandidates.Add(currentUser);
            seenUserIds.Add(currentUser.UserId);
        }

        foreach (var user in activeUsers.Where(IsEligibleOperator))
        {
            if (seenUserIds.Contains(user.UserId)) continue;
            if (!string.IsNullOrEmpty(user.PinHash) && BCrypt.Net.BCrypt.Verify(pin, user.PinHash))
            {
                orderedCandidates.Add(user);
                seenUserIds.Add(user.UserId);
            }
        }

        if (orderedCandidates.Count > 0)
        {
            return (orderedCandidates, null);
        }

        return (orderedCandidates, "Invalid Admin / Manager / Owner PIN.");
    }

    [RelayCommand]
    private Task DeleteUserAsync(DsmUser? user)
        => DeleteUserCoreAsync(user, skipConfirmation: false);

    internal Task DeleteUserWithoutConfirmationAsync(DsmUser? user)
        => DeleteUserCoreAsync(user, skipConfirmation: true);

    private async Task DeleteUserCoreAsync(DsmUser? user, bool skipConfirmation)
    {
        if (user == null) return;

        var capCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanManageDsmAccounts("Delete DSM account");
        if (capCheck != null && !capCheck.Success)
        {
            AccountStatusMessage = $"❌ {capCheck.Error}";
            return;
        }

        if (!skipConfirmation)
        {
            var result = MessageBox.Show(
                $"Are you sure you want to permanently delete DSM: {user.FullName}?\nThis will delete their local user record, active assignments, registered devices, and attendance.",
                "Confirm Delete",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(user.AuthUserId))
            {
                var delCloud = await _authAdminService.DeleteDsmAuthUserDetailedAsync(user.AuthUserId);
                if (!delCloud.Success)
                {
                    _logger.Warning("Cloud auth delete skipped/deferred for DSM {FullName} ({Kind}): {Error}",
                        user.FullName, delCloud.FailureKind, delCloud.Error);
                }
            }

            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();

            var assignments = await context.DsmPumpAssignments.Where(a => a.DsmUserId == user.DsmUserId).ToListAsync();
            context.DsmPumpAssignments.RemoveRange(assignments);

            var devices = await context.DsmDevices.Where(d => d.DsmUserId == user.DsmUserId).ToListAsync();
            context.DsmDevices.RemoveRange(devices);

            var attendance = await context.DsmAttendance.Where(a => a.DsmUserId == user.DsmUserId).ToListAsync();
            context.DsmAttendance.RemoveRange(attendance);

            var dbUser = await context.DsmUsers.FirstOrDefaultAsync(u => u.DsmUserId == user.DsmUserId);
            if (dbUser != null)
            {
                context.DsmUsers.Remove(dbUser);
            }
            await context.SaveChangesAsync();

            await PushDsmUserNowAsync(user.DsmUserId);
            AccountStatusMessage = $"✅ Successfully deleted user {user.FullName}.";
            NotifyOtherViewsOfDsmProfileChange();
            await LoadDataAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete DSM user");
            AccountStatusMessage = $"❌ Delete failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeactivateDeviceAsync(DsmDevice? device)
    {
        if (device == null) return;

        var result = MessageBox.Show(
            $"Are you sure you want to deactivate and log out device: {device.DeviceName} for DSM {device.DsmUser?.FullName}?",
            "Deactivate Device",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var dbDevice = await context.DsmDevices.FirstOrDefaultAsync(d => d.DsmDeviceId == device.DsmDeviceId);
            if (dbDevice != null)
            {
                dbDevice.IsActive = false;
                context.Entry(dbDevice).State = EntityState.Modified;
                await context.SaveChangesAsync();
            }

            DeviceStatusMessage = "✅ Device deactivated successfully.";
            await LoadDataAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to deactivate device");
            DeviceStatusMessage = $"❌ Error: {ex.Message}";
        }
    }

    // ── Nozzle Config Commands ──────────────────────────────────────────────

    private async Task LoadAllNozzleConfigsAsync()
    {
        try
        {
            var settings = await _serviceProvider.GetRequiredService<SyncConfigService>().GetSettingsAsync();
            if (string.IsNullOrEmpty(settings.StationId)) return;

            var result = await _supabaseDsmService.FetchPumpNozzleConfigAsync(settings.StationId);
            if (result.Success && result.Data != null)
            {
                PumpNozzleConfigs.Clear();
                foreach (var cfg in result.Data) PumpNozzleConfigs.Add(cfg);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load all nozzle configs from Supabase");
        }
    }

    [RelayCommand]
    private async Task LoadNozzleConfigAsync()
    {
        if (NozzleConfigPumpId == null)
        {
            NozzleConfigStatusMessage = "❌ Please select a pump first.";
            return;
        }

        NozzleConfigStatusMessage = "⏳ Loading from Supabase...";
        try
        {
            var settings = await _serviceProvider.GetRequiredService<SyncConfigService>().GetSettingsAsync();
            var result = await _supabaseDsmService.FetchPumpNozzleConfigAsync(settings.StationId);

            EditableNozzles.Clear();
            if (result.Success && result.Data != null)
            {
                var pumpRows = result.Data
                    .Where(c => c.PumpId == NozzleConfigPumpId.Value)
                    .OrderBy(c => c.SortOrder);

                foreach (var row in pumpRows)
                {
                    EditableNozzles.Add(new EditableNozzleRow
                    {
                        NozzleId = row.NozzleId,
                        FuelType = row.FuelType,
                        SortOrder = row.SortOrder
                    });
                }

                NozzleConfigStatusMessage = EditableNozzles.Count > 0
                    ? $"✅ Loaded {EditableNozzles.Count} nozzle(s) for Pump {NozzleConfigPumpId}."
                    : $"ℹ️ No nozzle config found for Pump {NozzleConfigPumpId}. Add rows below.";
            }
            else
            {
                NozzleConfigStatusMessage = $"⚠️ Could not load: {result.Error}";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load nozzle config for Pump {PumpId}", NozzleConfigPumpId);
            NozzleConfigStatusMessage = $"❌ Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void AddNozzleRow()
    {
        var nextId = EditableNozzles.Count > 0 ? EditableNozzles.Max(r => r.NozzleId) + 1 : 1;
        EditableNozzles.Add(new EditableNozzleRow
        {
            NozzleId = nextId,
            FuelType = "MS-I",
            SortOrder = EditableNozzles.Count + 1
        });
    }

    [RelayCommand]
    private void RemoveNozzleRow(EditableNozzleRow? row)
    {
        if (row != null) EditableNozzles.Remove(row);
    }

    [RelayCommand]
    private async Task SaveNozzleConfigAsync()
    {
        if (NozzleConfigPumpId == null)
        {
            NozzleConfigStatusMessage = "❌ Please select a pump first.";
            return;
        }

        // Validate: all nozzle IDs must be positive integers
        if (EditableNozzles.Any(r => r.NozzleId <= 0))
        {
            NozzleConfigStatusMessage = "❌ All Nozzle IDs must be positive numbers.";
            return;
        }

        if (EditableNozzles.Any(r => string.IsNullOrWhiteSpace(r.FuelType)))
        {
            NozzleConfigStatusMessage = "❌ All nozzles must have a Fuel Type selected.";
            return;
        }

        NozzleConfigStatusMessage = "⏳ Saving to Supabase...";
        try
        {
            var settings = await _serviceProvider.GetRequiredService<SyncConfigService>().GetSettingsAsync();

            var nozzleList = EditableNozzles
                .Select((r, i) => (r.NozzleId, r.FuelType, SortOrder: i + 1))
                .ToList();

            var result = await _supabaseDsmService.SavePumpNozzleConfigAsync(
                settings.StationId, NozzleConfigPumpId.Value, nozzleList);

            if (result.Success)
            {
                NozzleConfigStatusMessage = $"✅ Pump {NozzleConfigPumpId} nozzle config saved! DSM app will use this next time.";
                await LoadAllNozzleConfigsAsync();
            }
            else
            {
                NozzleConfigStatusMessage = $"❌ {result.Error}";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save nozzle config for Pump {PumpId}", NozzleConfigPumpId);
            NozzleConfigStatusMessage = $"❌ Error: {ex.Message}";
        }
    }

    private static bool IsDeferrableCloudFailure(DsmCloudAuthFailureKind kind) =>
        kind is DsmCloudAuthFailureKind.NetworkUnavailable
            or DsmCloudAuthFailureKind.SyncDisabled
            or DsmCloudAuthFailureKind.Unconfigured
            or DsmCloudAuthFailureKind.CloudServiceNotConfigured
            or DsmCloudAuthFailureKind.OperatorSessionMissingOrExpired
            or DsmCloudAuthFailureKind.DeveloperSessionRequired;

    private static string DescribeDeferredCloudReason(DsmCloudAuthFailureKind kind) => kind switch
    {
        DsmCloudAuthFailureKind.SyncDisabled or DsmCloudAuthFailureKind.Unconfigured => "pending cloud PWA sync (sync disabled)",
        DsmCloudAuthFailureKind.NetworkUnavailable => "offline — PWA login will sync automatically when online",
        _ => "saved locally — pending cloud PWA provisioning"
    };

    private async Task<FuelPro.Sync.RecordSyncVerificationState> PushDsmUserNowAsync(int dsmUserId)
    {
        try
        {
            var syncConfig = _serviceProvider.GetService(typeof(FuelPro.Sync.SyncConfigService)) as FuelPro.Sync.SyncConfigService
                ?? App.Services?.GetService(typeof(FuelPro.Sync.SyncConfigService)) as FuelPro.Sync.SyncConfigService;
            var settings = syncConfig != null ? await syncConfig.GetSettingsAsync() : null;
            var syncEngine = _serviceProvider.GetService(typeof(FuelPro.Sync.SyncEngine)) as FuelPro.Sync.SyncEngine
                ?? App.Services?.GetService(typeof(FuelPro.Sync.SyncEngine)) as FuelPro.Sync.SyncEngine;
            if (syncEngine == null || settings == null || !settings.SyncEnabled ||
                string.IsNullOrWhiteSpace(settings.SupabaseUrl) || string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
            {
                return FuelPro.Sync.RecordSyncVerificationState.Failed;
            }

            var res = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync(
                "DsmUsers",
                dsmUserId,
                TimeSpan.FromMilliseconds(250));
            return res.State;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Immediate push for DsmUsers LocalId={Id} deferred to background sync", dsmUserId);
            return FuelPro.Sync.RecordSyncVerificationState.Failed;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetSessionUnlockState();

        if (_authService != null && _loggedOutHandler != null)
        {
            _authService.LoggedOut -= _loggedOutHandler;
        }

        if (_profileChangedHandler != null)
        {
            FuelPro.Core.Services.DsmEntryService.DsmProfileChanged -= _profileChangedHandler;
        }
    }
}
