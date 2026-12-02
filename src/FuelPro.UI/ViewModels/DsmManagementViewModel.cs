using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Sync;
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
    private int _activeLoadSequence;
    private int _activeAssignmentSyncSequence;
    private int? _selectedDsmUserId;
    private bool _isRefreshingDsmOptions;
    private bool _disposed;

    // DSM Accounts
    public ObservableCollection<DsmUser> DsmUsers { get; } = new();
    [ObservableProperty] private string _newEmployeeCode = "";
    [ObservableProperty] private string _newFullName = "";
    [ObservableProperty] private string _newEmail = "";
    [ObservableProperty] private string _newMobileNumber = "";
    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty] private string _accountStatusMessage = "";
    [ObservableProperty] private bool _isCreatingAccount;
    [ObservableProperty] private bool _isEditingUser;
    [ObservableProperty] private DsmUser? _editingUser;
    [ObservableProperty] private string _editingEmployeeCode = "";
    [ObservableProperty] private string _editingFullName = "";
    [ObservableProperty] private string _editingMobileNumber = "";
    [ObservableProperty] private string _editingEmail = "";

    // Password Editing (Locked by default, unlocked with Admin/Manager PIN)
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

    public DsmManagementViewModel()
    {
        _serviceProvider = App.Services;
        _authAdminService = _serviceProvider.GetRequiredService<DsmAuthAdminService>();
        _supabaseDsmService = _serviceProvider.GetRequiredService<SupabaseDsmService>();

        RefreshPumpAndFuelOptions();

        _profileChangedHandler = () =>
        {
            if (_disposed) return;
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

            // Load DsmUsers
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
        if (string.IsNullOrWhiteSpace(NewEmployeeCode) || 
            string.IsNullOrWhiteSpace(NewFullName) || 
            string.IsNullOrWhiteSpace(NewEmail) || 
            string.IsNullOrWhiteSpace(NewMobileNumber) || 
            string.IsNullOrWhiteSpace(NewPassword))
        {
            AccountStatusMessage = "❌ All fields are required.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewEmail) || NewEmail.Trim().Length < 3)
        {
            AccountStatusMessage = "❌ Invalid email address or username (min 3 characters).";
            return;
        }

        if (NewMobileNumber.Trim().Length < 10)
        {
            AccountStatusMessage = "❌ Invalid mobile number (min 10 digits).";
            return;
        }

        if (NewPassword.Trim().Length < 6)
        {
            AccountStatusMessage = "❌ Password must be at least 6 characters.";
            return;
        }

        IsCreatingAccount = true;
        AccountStatusMessage = "⏳ Provisioning Supabase Auth account...";

        try
        {
            // 1. Provision user via Admin API
            var authResult = await _authAdminService.CreateDsmAuthUserAsync(
                NewEmail.Trim(),
                NewMobileNumber.Trim(),
                NewPassword.Trim(),
                NewFullName.Trim(),
                NewEmployeeCode.Trim()
            );

            if (!authResult.Success)
            {
                AccountStatusMessage = $"❌ {authResult.Error}";
                return;
            }

            string authUserId = authResult.Data!;

            // 2. Save DsmUser in local SQLite
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            
            // Check for local duplicate mobile number
            var dupMobile = await context.DsmUsers.FirstOrDefaultAsync(u => u.MobileNumber == NewMobileNumber.Trim());
            if (dupMobile != null)
            {
                AccountStatusMessage = "❌ A user with this mobile number already exists locally.";
                return;
            }

            // Check for local duplicate email
            var dupEmail = await context.DsmUsers.FirstOrDefaultAsync(u => u.Email == NewEmail.Trim());
            if (dupEmail != null)
            {
                AccountStatusMessage = "❌ A user with this email address already exists locally.";
                return;
            }

            var dsmUser = new DsmUser
            {
                EmployeeCode = NewEmployeeCode.Trim(),
                FullName = NewFullName.Trim(),
                Email = NewEmail.Trim(),
                MobileNumber = NewMobileNumber.Trim(),
                AuthUserId = authUserId,
                IsActive = true,
                CreatedAt = DateTime.Now
            };

            context.DsmUsers.Add(dsmUser);
            await context.SaveChangesAsync();

            // Clear inputs
            NewEmployeeCode = "";
            NewFullName = "";
            NewEmail = "";
            NewMobileNumber = "";
            NewPassword = "";

            AccountStatusMessage = $"✅ Account created! Share password with {dsmUser.FullName}.";
            FuelPro.Core.Services.DsmEntryService.RaiseDsmProfileChanged();
            await LoadDataAsync();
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

        try
        {
            AccountStatusMessage = "⏳ Updating account status...";
            var nextActiveState = !user.IsActive;

            // 1. Update in Supabase Auth
            var authResult = await _authAdminService.ToggleDsmAuthUserActiveAsync(user.AuthUserId, nextActiveState);
            if (!authResult.Success)
            {
                AccountStatusMessage = $"❌ Auth update failed: {authResult.Error}";
                return;
            }

            // 2. Update local SQLite DB
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var dbUser = await context.DsmUsers.FirstOrDefaultAsync(u => u.DsmUserId == user.DsmUserId);
            if (dbUser != null)
            {
                dbUser.IsActive = nextActiveState;
                context.Entry(dbUser).State = EntityState.Modified;
                await context.SaveChangesAsync();
            }

            AccountStatusMessage = $"✅ Account active state updated to: {nextActiveState}";
            FuelPro.Core.Services.DsmEntryService.RaiseDsmProfileChanged();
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

    [RelayCommand]
    private async Task UnlockPasswordEditAsync()
    {
        PasswordUnlockError = "";
        var pin = AdminUnlockPin?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(pin))
        {
            PasswordUnlockError = "❌ Please enter Admin / Manager PIN.";
            return;
        }

        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var activeUsers = await context.Users
                .AsNoTracking()
                .Where(u => u.IsActive)
                .ToListAsync();

            var eligibleUsers = activeUsers
                .Where(u => u.Role == "Owner" || u.Role == "Admin" || u.Role == "Manager" || u.Role == "Developer" || u.IsDeveloper || u.IsOwner || u.IsManager)
                .ToList();

            bool isVerified = false;
            foreach (var user in eligibleUsers)
            {
                if (!string.IsNullOrEmpty(user.PinHash) && BCrypt.Net.BCrypt.Verify(pin, user.PinHash))
                {
                    isVerified = true;
                    break;
                }
            }

            var authService = _serviceProvider.GetService<AuthService>();
            if (!isVerified && authService?.CurrentUser != null && !string.IsNullOrEmpty(authService.CurrentUser.PinHash))
            {
                if (BCrypt.Net.BCrypt.Verify(pin, authService.CurrentUser.PinHash))
                {
                    isVerified = true;
                }
            }

            if (isVerified)
            {
                IsPasswordEditUnlocked = true;
                AdminUnlockPin = "";
                PasswordUnlockError = "";
            }
            else
            {
                PasswordUnlockError = "❌ Invalid Admin / Manager PIN.";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to verify admin PIN for password unlock");
            PasswordUnlockError = $"❌ Verification error: {ex.Message}";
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

        try
        {
            AccountStatusMessage = "⏳ Updating DSM profile...";
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();

            // Duplicate check for EmployeeCode among other active users (case-insensitive)
            var empCodeDuplicate = await context.DsmUsers
                .AnyAsync(u => u.DsmUserId != EditingUser.DsmUserId && u.EmployeeCode.ToLower() == newEmpCode.ToLower() && u.IsActive);
            if (empCodeDuplicate)
            {
                AccountStatusMessage = $"❌ A DSM with Employee Code '{newEmpCode}' already exists.";
                return;
            }

            // Duplicate check among other active users
            var duplicateExists = await context.DsmUsers
                .AnyAsync(u => u.DsmUserId != EditingUser.DsmUserId && u.FullName.ToLower() == newName.ToLower() && u.IsActive);
            if (duplicateExists)
            {
                AccountStatusMessage = $"❌ A DSM with the name '{newName}' already exists.";
                return;
            }

            var oldName = EditingUser.FullName;
            var dbUser = await context.DsmUsers.FirstOrDefaultAsync(u => u.DsmUserId == EditingUser.DsmUserId);
            if (dbUser != null)
            {
                dbUser.EmployeeCode = newEmpCode;
                dbUser.FullName = newName;
                if (!string.IsNullOrWhiteSpace(EditingMobileNumber))
                {
                    dbUser.MobileNumber = EditingMobileNumber.Trim();
                }
                context.Entry(dbUser).State = EntityState.Modified;
                await context.SaveChangesAsync();
            }

            // Propagate across profile repository (which updates DsmProfiles, DsmPersonalDebtors, OpeningBalances, DsmEntries, DsmSalaryAdjustments, DsmQrPayments, KhandharePetroleumEntries)
            var profileRepo = _serviceProvider.GetService<Core.Repositories.IDsmProfileRepository>();
            if (profileRepo != null && !string.IsNullOrWhiteSpace(oldName) && !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            {
                var profile = await context.DsmProfiles.FirstOrDefaultAsync(p => p.DsmName.ToLower() == oldName.ToLower());
                if (profile != null)
                {
                    profile.DsmName = newName;
                    await profileRepo.UpdateAsync(profile);
                }
                else
                {
                    // If no DsmProfile exists, propagate manually to ensure historical entries and balances stay consistent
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

            // Update DSM Password in Supabase Auth if unlocked and a new password was provided
            bool passwordChanged = false;
            if (IsPasswordEditUnlocked && !string.IsNullOrWhiteSpace(EditingNewPassword))
            {
                var newPw = EditingNewPassword.Trim();
                if (newPw.Length < 6)
                {
                    AccountStatusMessage = "❌ Password must be at least 6 characters.";
                    return;
                }

                if (!string.IsNullOrWhiteSpace(EditingUser.AuthUserId))
                {
                    AccountStatusMessage = "⏳ Updating Supabase Auth password...";
                    var pwResult = await _authAdminService.UpdateDsmAuthUserPasswordAsync(EditingUser.AuthUserId, newPw);
                    if (!pwResult.Success)
                    {
                        AccountStatusMessage = $"❌ Password update failed: {pwResult.Error}";
                        return;
                    }
                    passwordChanged = true;
                }
                else
                {
                    AccountStatusMessage = "❌ Cannot update password: No Supabase Auth ID linked.";
                    return;
                }
            }

            IsEditingUser = false;
            EditingUser = null;
            IsPasswordEditUnlocked = false;
            AdminUnlockPin = "";
            EditingNewPassword = "";
            PasswordUnlockError = "";
            AccountStatusMessage = passwordChanged
                ? $"✅ DSM profile and password updated for '{newName}'."
                : $"✅ DSM profile updated for '{newName}'.";
            FuelPro.Core.Services.DsmEntryService.RaiseDsmProfileChanged();
            await LoadDataAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update DSM user details");
            AccountStatusMessage = $"❌ Update failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteUserAsync(DsmUser? user)
    {
        if (user == null) return;

        var result = MessageBox.Show(
            $"Are you sure you want to permanently delete DSM: {user.FullName}?\nThis will delete their local user record, active assignments, registered devices, and attendance, and delete their account from Supabase Auth.",
            "Confirm Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            AccountStatusMessage = "⏳ Deleting Supabase Auth account...";
            
            // 1. Delete from Supabase Auth
            var authResult = await _authAdminService.DeleteDsmAuthUserAsync(user.AuthUserId);
            if (!authResult.Success)
            {
                var localResult = MessageBox.Show(
                    $"Supabase deletion failed: {authResult.Error}\nDo you still want to delete the user profile locally?",
                    "Supabase Deletion Failed",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                
                if (localResult != MessageBoxResult.Yes)
                {
                    AccountStatusMessage = $"❌ Deletion cancelled: {authResult.Error}";
                    return;
                }
            }

            // 2. Delete local records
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

            AccountStatusMessage = $"✅ Successfully deleted user {user.FullName}.";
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_profileChangedHandler != null)
        {
            FuelPro.Core.Services.DsmEntryService.DsmProfileChanged -= _profileChangedHandler;
        }
    }
}
