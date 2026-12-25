        using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rashtra.Licensing;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace FuelPro.UI.ViewModels;

public partial class DeveloperMainWindowViewModel : ObservableObject
{
    private readonly IServiceProvider _serviceProvider;
    private readonly AuthService _authService;
    private readonly IUserRepository _userRepo;
    private readonly SyncConfigService _syncConfigService;
    private readonly SyncEngine _syncEngine;
    private readonly Rashtra.Licensing.LicenseManager _licenseManager;
    private readonly IDuplicateDataInspectionService _inspectionService;
    private readonly DuplicateResolutionService _resolutionService;
    private readonly IDsmHistoricalIntegrityService? _historicalIntegrityService;
    private readonly IDsmPersonalDebtorReconciler? _personalDebtorReconciler;
    private readonly IFeatureToggleService _featureToggleService;
    private readonly ICollectionTypeService _collectionTypeService;
    private readonly IStationConfigurationService _stationConfigService;
    private readonly StationPairingService? _pairingService;
    private readonly IComputerCapabilityService? _capabilityService;
    private readonly FuelPro.Sync.Security.IOperatorSessionService? _operatorSessionService;
    private bool _isSavingLayout;

    [ObservableProperty] private object? _currentView;

    partial void OnCurrentViewChanged(object? oldValue, object? newValue)
    {
        if (oldValue is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private string _currentUser = "";
    [ObservableProperty] private string _currentDateTime = DateTime.Now.ToString("dd MMM yyyy  hh:mm tt");

    // Tab 5: Client Features
    public ObservableCollection<AppFeatureSetting> FeatureSettings { get; } = new();
    public ObservableCollection<AppFeatureSetting> FilteredFeatureSettings { get; } = new();
    [ObservableProperty] private string _selectedFeatureRoleFilter = "All";
    [ObservableProperty] private string _featureSearchText = "";
    public string[] FeatureRoleFilterOptions { get; } = { "All", "Manager", "Owner", "Global" };
    [ObservableProperty] private string _featureStatusMessage = "";

    // Tab 6: Station & Collections
    public ObservableCollection<PumpCardVm> ConfiguredPumps { get; } = new();
    public ObservableCollection<TankDefinition> ConfiguredTanks { get; } = new();
    public ObservableCollection<ProductMaster> ConfiguredProducts { get; } = new();
    public ObservableCollection<CollectionTypeMaster> ConfiguredCollectionTypes { get; } = new();
    public ObservableCollection<string> AvailableTankNames { get; } = new();
    public ObservableCollection<string> AvailableFuelTypes { get; } = new();
    public ObservableCollection<StationLayoutPreset> SavedPresets { get; } = new();
    [ObservableProperty] private string _stationStatusMessage = "";
    [ObservableProperty] private bool _isLayoutDirty;
    [ObservableProperty] private bool _isLayoutSaving;
    [ObservableProperty] private string _layoutSaveStatus = "Saved";
    [ObservableProperty] private string _layoutLastSavedTimestamp = "";
    [ObservableProperty] private string _collectionStatusMessage = "";
    [ObservableProperty] private string _shiftCycleStatusMessage = "";
    [ObservableProperty] private string _selectedShiftCycleOption = "2_SHIFT (Standard Date-to-Date: Shift A & Shift B)";
    public string[] ShiftCycleOptions { get; } = { "2_SHIFT (Standard Date-to-Date: Shift A & Shift B)", "3_SLOT_SPLIT (Overnight Midnight Split: Morning, Day, Night)" };
    [ObservableProperty] private string _presetCode = "";
    [ObservableProperty] private string _presetName = "";
    [ObservableProperty] private string _presetDescription = "";
    [ObservableProperty] private StationLayoutPreset? _selectedPreset;
    [ObservableProperty] private string _searchPresetCode = "";
    [ObservableProperty] private string _presetStatusMessage = "";
    public string[] AvailableCollectionCategories { get; } = { "Online", "Card", "Cash", "Other" };

    private bool _isLoadingPresetInternal;

    partial void OnSelectedPresetChanged(StationLayoutPreset? value)
    {
        if (value != null && !_isLoadingPresetInternal)
        {
            SearchPresetCode = value.PresetCode;
            PresetCode = value.PresetCode;
            PresetName = value.PresetName;
            PresetDescription = value.Description;
            PresetStatusMessage = $"Selected preset '{value.PresetName}' ({value.PresetCode}). Click '⚡ Load Code' to load onto canvas.";
        }
    }



    // Tab 1: User Management
    public ObservableCollection<User> Users { get; } = new();
    [ObservableProperty] private string _newUsername = "";
    [ObservableProperty] private string _newPin = "";
    [ObservableProperty] private UserRole _newRole = UserRole.Manager;
    [ObservableProperty] private string _userStatusMessage = "";
    public UserRole[] RoleOptions { get; } = { UserRole.Manager, UserRole.Owner, UserRole.Developer };

    [ObservableProperty] private string _operatorEnrollmentUsername = "";
    [ObservableProperty] private string _operatorEnrollmentPin = "";
    [ObservableProperty] private string _operatorEnrollmentStatusMessage = "";
    public ObservableCollection<OperatorEnrollmentItemResult> OperatorEnrollmentResults { get; } = new();

    // Tab 2: Cloud Config & Computer Management
    [ObservableProperty] private string _supabaseUrl = "";
    [ObservableProperty] private string _supabaseApiKey = "";
    [ObservableProperty] private string _maskedSupabaseUrl = "";
    [ObservableProperty] private string _maskedSupabaseApiKey = "";
    [ObservableProperty] private string _stationId = "";
    [ObservableProperty] private string _machineId = "";
    [ObservableProperty] private string _shortMachineId = "";
    [ObservableProperty] private string _shortInstallationId = "";
    [ObservableProperty] private string _currentComputerRoleDisplay = "Primary";
    [ObservableProperty] private int _registeredDeviceCount;
    [ObservableProperty] private string _deviceManagementStatusMessage = "";
    [ObservableProperty] private string _developerCloudEmail = "";
    [ObservableProperty] private string _developerCloudPassword = "";
    [ObservableProperty] private bool _isDeveloperCloudAuthenticated;
    [ObservableProperty] private string _developerCloudStatusMessage = "Not signed in to Developer Cloud Auth";
    [ObservableProperty] private StationDevice? _selectedStationDevice;
    [ObservableProperty] private string _selectedDeviceRoleOption = "Secondary";
    public ObservableCollection<StationDevice> StationDevices { get; } = new();
    public string[] ComputerRoleOptions { get; } = { "Primary", "Secondary", "Tertiary" };
    [ObservableProperty] private bool _syncEnabled;
    [ObservableProperty] private bool _isConfigLocked = true;
    [ObservableProperty] private string _configStatusMessage = "";
    [ObservableProperty] private bool _isCloudConnected;

    partial void OnSelectedStationDeviceChanged(StationDevice? value)
    {
        if (value != null && !string.IsNullOrWhiteSpace(value.Role))
        {
            SelectedDeviceRoleOption = value.Role;
        }
    }

    // Application Branding
    [ObservableProperty] private string _applicationLogoPath = "";
    [ObservableProperty] private string _applicationLogoDarkPath = "";
    [ObservableProperty] private string _logoStatusMessage = "";


    // Tab 3: Diagnostics
    public ObservableCollection<TableCountDto> TableCounts { get; } = new();
    [ObservableProperty] private string _diagnosticsMessage = "";
    [ObservableProperty] private string _syncLogsText = "";
    [ObservableProperty] private string _connectionStatus = "Disconnected";
    [ObservableProperty] private string _lastSyncTime = "—";
    [ObservableProperty] private int _pendingRecords;
    [ObservableProperty] private int _needsReviewSyncCount;
    [ObservableProperty] private string _syncReviewSummaryText = "Run Dry-Run scan to classify pending SyncChangeLogs without modifying any data.";
    public ObservableCollection<SyncReviewItemVm> NeedsReviewSyncLogs { get; } = new();

    // Tab 4: License Management
    [ObservableProperty] private string _licenseStatus = "Unknown";
    [ObservableProperty] private string _licenseProductName = "FuelPro Lite";
    [ObservableProperty] private string _licenseCustomerName = "";
    [ObservableProperty] private string _licenseBusinessName = "";
    [ObservableProperty] private string _licenseMobileNumber = "";
    [ObservableProperty] private string _licenseType = "";
    [ObservableProperty] private string _licenseActivationDate = "";
    [ObservableProperty] private string _licenseExpiryDate = "";
    [ObservableProperty] private string _licenseDeviceId = "";

    // Tab 5: Data Integrity
    [ObservableProperty] private bool _isRunningIntegrityScan;
    [ObservableProperty] private string _integrityScanMessage = "Run a scan to check data integrity.";
    [ObservableProperty] private string _integrityScanTimestamp = "Never scanned";
    [ObservableProperty] private bool _integrityHasIssues;
    [ObservableProperty] private int _integrityDsmDuplicates;
    [ObservableProperty] private int _integrityDebitDuplicates;
    [ObservableProperty] private int _integrityExpenseDuplicates;
    [ObservableProperty] private int _integrityRepaymentDuplicates;
    [ObservableProperty] private int _integrityOrphans;
    [ObservableProperty] private int _integrityBrokenFks;
    [ObservableProperty] private int _integritySlavePrimaryMismatches;
    [ObservableProperty] private int _integrityShiftDsmDuplicateGroups;
    [ObservableProperty] private int _integrityChildDuplicateRowsCount;
    [ObservableProperty] private int _integrityChildDuplicateDebtorSummariesCount;
    public ObservableCollection<DsmEntryDuplicateGroupVm> DuplicateDsmGroups { get; } = new();
    public ObservableCollection<DebitEntryDuplicateGroupVm> DuplicateDebitGroups { get; } = new();
    public ObservableCollection<ExpenseDuplicateGroupVm> DuplicateExpenseGroups { get; } = new();
    public ObservableCollection<RepaymentDuplicateGroupVm> DuplicateRepaymentGroups { get; } = new();
    public ObservableCollection<OrphanRecord> OrphanRecords { get; } = new();
    public ObservableCollection<SlavePrimaryMismatchReportItem> MismatchedSlavePrimaries { get; } = new();
    public ObservableCollection<DuplicateShiftDsmGroupReportItem> DuplicateShiftDsmGroups { get; } = new();
    public ObservableCollection<DebtorDuplicateSummaryItem> ChildDuplicateDebtorSummaries { get; } = new();
    public ObservableCollection<ChildDuplicateRowVm> ChildDuplicateRows { get; } = new();

    // DSM Historical Integrity Scanner & Repair Utility (Admin-Only, Dry-Run Default)
    [ObservableProperty] private DateTime? _historicalScanFromDate;
    [ObservableProperty] private DateTime? _historicalScanToDate;
    [ObservableProperty] private bool _isRunningHistoricalScan;
    [ObservableProperty] private string _historicalScanStatusMessage = "Click 'Scan All (Dry-Run)' or set a date range to run a read-only audit.";
    [ObservableProperty] private int _historicalTotalScanned;
    [ObservableProperty] private int _historicalTotalFindings;
    [ObservableProperty] private int _historicalSafeRepairCount;
    [ObservableProperty] private int _historicalManualReviewCount;
    [ObservableProperty] private int _historicalPendingReviewCount;
    [ObservableProperty] private int _historicalManuallyApprovedCount;
    [ObservableProperty] private int _historicalAppliedCount;
    [ObservableProperty] private int _historicalUnresolvedCount;
    [ObservableProperty] private int _selectedHistoricalRepairsCount;
    [ObservableProperty] private int _selectedAutoRepairsCount;
    [ObservableProperty] private int _selectedManualRepairsCount;
    [ObservableProperty] private string _selectedHistoricalFilter = "All Findings";
    [ObservableProperty] private HistoricalIntegrityFindingVm? _selectedHistoricalFinding;
    [ObservableProperty] private bool _hasSelectedHistoricalFinding;
    [ObservableProperty] private string _lastHistoricalRepairAuditPath = "";
    [ObservableProperty] private string _lastHistoricalRepairBackupPath = "";

    // Manual Review Inspection & Approval Workspace
    [ObservableProperty] private string _manualReviewerName = Environment.UserName;
    [ObservableProperty] private string _manualReviewReason = "";
    [ObservableProperty] private string _manualEvidenceReference = "";
    [ObservableProperty] private HistoricalRepairAction? _selectedManualRepairAction;
    [ObservableProperty] private HistoricalCandidateParentOption? _selectedCandidateParent;
    [ObservableProperty] private bool _manualClearConnectedPump;
    [ObservableProperty] private bool _manualSecondaryFinancialConfirmed;
    [ObservableProperty] private string _manualProposedPreviewText = "";

    private HistoricalIntegrityScanResult? _lastHistoricalScanResult;
    private HistoricalIntegrityRepairResult? _lastHistoricalRepairResult;
    private readonly List<HistoricalIntegrityFindingVm> _allHistoricalFindings = new();
    public ObservableCollection<HistoricalIntegrityFindingVm> HistoricalIntegrityFindings { get; } = new();
    public ObservableCollection<string> HistoricalFilterOptions { get; } = new()
    {
        "All Findings",
        "Safe Automatic Repairs",
        "Manual Review Findings",
        "Applied Repairs"
    };
    public ObservableCollection<HistoricalRepairAction> AvailableManualActionsForSelected { get; } = new();
    public ObservableCollection<HistoricalCandidateParentOption> CandidateParentOptionsForSelected { get; } = new();
    public ObservableCollection<ManualNozzleReviewRowVm> EditableNozzleRowsForSelected { get; } = new();

    public string HistoricalApplyButtonText => SelectedHistoricalRepairsCount > 0
        ? $"Apply Selected (Auto: {SelectedAutoRepairsCount}, Manual: {SelectedManualRepairsCount})"
        : "Apply Selected Repairs (0)";

    partial void OnSelectedHistoricalFilterChanged(string value) => ApplyHistoricalFilter();

    partial void OnSelectedHistoricalFindingChanged(HistoricalIntegrityFindingVm? value)
    {
        HasSelectedHistoricalFinding = value != null;
        LoadManualReviewWorkspaceForSelected(value);
    }

    partial void OnSelectedManualRepairActionChanged(HistoricalRepairAction? value)
    {
        if (SelectedHistoricalFinding != null && value.HasValue)
            SelectedHistoricalFinding.SelectedDirectAction = value.Value;
        UpdateManualProposedPreview();
    }

    partial void OnSelectedCandidateParentChanged(HistoricalCandidateParentOption? value)
    {
        if (SelectedHistoricalFinding != null)
            SelectedHistoricalFinding.SelectedDirectParent = value;
        UpdateManualProposedPreview();
    }

    partial void OnManualClearConnectedPumpChanged(bool value)
    {
        if (SelectedHistoricalFinding != null)
            SelectedHistoricalFinding.ClearConnectedPumpWithRepair = value;
        UpdateManualProposedPreview();
    }
    partial void OnManualSecondaryFinancialConfirmedChanged(bool value) => UpdateManualProposedPreview();

    // Data Integrity Selection States
    [ObservableProperty] private bool _isAllDsmSelected;
    [ObservableProperty] private int _selectedDsmCount;

    [ObservableProperty] private bool _isAllDebitSelected;
    [ObservableProperty] private int _selectedDebitCount;

    [ObservableProperty] private bool _isAllExpenseSelected;
    [ObservableProperty] private int _selectedExpenseCount;

    [ObservableProperty] private bool _isAllRepaymentSelected;
    [ObservableProperty] private int _selectedRepaymentCount;

    // DSM Entry Inspector & Repair Tools
    [ObservableProperty] private string _dsmSearchText = "";
    [ObservableProperty] private bool _isLoadingRecentDsmEntries;
    public ObservableCollection<RecentDsmEntryInspectorDto> RecentDsmEntries { get; } = new();
    public ObservableCollection<RecentDsmEntryInspectorDto> FilteredRecentDsmEntries { get; } = new();

    partial void OnDsmSearchTextChanged(string value)
    {
        FilterRecentDsmEntries();
    }

    partial void OnSelectedNavIndexChanged(int value)
    {
        if (value == 4)
        {
            _ = LoadRecentDsmEntriesAsync();
        }
    }

    private void FilterRecentDsmEntries()
    {
        FilteredRecentDsmEntries.Clear();
        var text = (DsmSearchText ?? "").Trim();

        var query = RecentDsmEntries.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(text))
        {
            query = query.Where(e =>
                e.IdDisplay.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                e.DsmName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                e.PumpLabel.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                e.ShiftDate.ToString("dd-MMM-yyyy").Contains(text, StringComparison.OrdinalIgnoreCase) ||
                e.StatusMessage.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                e.Origin.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in query)
        {
            FilteredRecentDsmEntries.Add(item);
        }
    }

    private bool _isUpdatingSelection;

    partial void OnIsAllDsmSelectedChanged(bool value)
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        foreach (var group in DuplicateDsmGroups)
            group.IsSelected = value;
        _isUpdatingSelection = false;
        SelectedDsmCount = value ? DuplicateDsmGroups.Count : 0;
    }

    partial void OnIsAllDebitSelectedChanged(bool value)
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        foreach (var group in DuplicateDebitGroups)
            group.IsSelected = value;
        _isUpdatingSelection = false;
        SelectedDebitCount = value ? DuplicateDebitGroups.Count : 0;
    }

    partial void OnIsAllExpenseSelectedChanged(bool value)
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        foreach (var group in DuplicateExpenseGroups)
            group.IsSelected = value;
        _isUpdatingSelection = false;
        SelectedExpenseCount = value ? DuplicateExpenseGroups.Count : 0;
    }

    partial void OnIsAllRepaymentSelectedChanged(bool value)
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        foreach (var group in DuplicateRepaymentGroups)
            group.IsSelected = value;
        _isUpdatingSelection = false;
        SelectedRepaymentCount = value ? DuplicateRepaymentGroups.Count : 0;
    }

    private void UpdateDsmSelectionState()
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        SelectedDsmCount = DuplicateDsmGroups.Count(g => g.IsSelected);
        IsAllDsmSelected = DuplicateDsmGroups.Count > 0 && SelectedDsmCount == DuplicateDsmGroups.Count;
        _isUpdatingSelection = false;
    }

    private void UpdateDebitSelectionState()
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        SelectedDebitCount = DuplicateDebitGroups.Count(g => g.IsSelected);
        IsAllDebitSelected = DuplicateDebitGroups.Count > 0 && SelectedDebitCount == DuplicateDebitGroups.Count;
        _isUpdatingSelection = false;
    }

    private void UpdateExpenseSelectionState()
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        SelectedExpenseCount = DuplicateExpenseGroups.Count(g => g.IsSelected);
        IsAllExpenseSelected = DuplicateExpenseGroups.Count > 0 && SelectedExpenseCount == DuplicateExpenseGroups.Count;
        _isUpdatingSelection = false;
    }

    private void UpdateRepaymentSelectionState()
    {
        if (_isUpdatingSelection) return;
        _isUpdatingSelection = true;
        SelectedRepaymentCount = DuplicateRepaymentGroups.Count(g => g.IsSelected);
        IsAllRepaymentSelected = DuplicateRepaymentGroups.Count > 0 && SelectedRepaymentCount == DuplicateRepaymentGroups.Count;
        _isUpdatingSelection = false;
    }

    public DeveloperMainWindowViewModel(IFeatureToggleService featureToggleService)
    {
        _featureToggleService = featureToggleService;
        _serviceProvider = null!;
        _authService = null!;
        _userRepo = null!;
        _syncConfigService = null!;
        _syncEngine = null!;
        _licenseManager = null!;
        _inspectionService = null!;
        _resolutionService = null!;
        _collectionTypeService = null!;
        _stationConfigService = null!;
    }

    [ActivatorUtilitiesConstructor]
    public DeveloperMainWindowViewModel()
    {
        _serviceProvider = App.Services;
        _authService = _serviceProvider.GetRequiredService<AuthService>();
        _userRepo = _serviceProvider.GetRequiredService<IUserRepository>();
        _syncConfigService = _serviceProvider.GetRequiredService<SyncConfigService>();
        _syncEngine = _serviceProvider.GetRequiredService<SyncEngine>();
        _licenseManager = _serviceProvider.GetRequiredService<Rashtra.Licensing.LicenseManager>();
        _inspectionService = _serviceProvider.GetRequiredService<IDuplicateDataInspectionService>();
        _resolutionService = _serviceProvider.GetRequiredService<DuplicateResolutionService>();
        _historicalIntegrityService = _serviceProvider.GetService<IDsmHistoricalIntegrityService>();
        _personalDebtorReconciler = _serviceProvider.GetService<IDsmPersonalDebtorReconciler>();

        _featureToggleService = _serviceProvider.GetRequiredService<IFeatureToggleService>();
        _collectionTypeService = _serviceProvider.GetRequiredService<ICollectionTypeService>();
        _stationConfigService = _serviceProvider.GetRequiredService<IStationConfigurationService>();
        _pairingService = _serviceProvider.GetService<StationPairingService>();
        _capabilityService = _serviceProvider.GetService<IComputerCapabilityService>();
        _operatorSessionService = _serviceProvider.GetService<FuelPro.Sync.Security.IOperatorSessionService>() ?? _syncConfigService.OperatorSessionService;
        RefreshDeveloperCloudSessionState();

        _stationConfigService.StationConfigurationChanged += () =>
        {
            if (_isSavingLayout) return;
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                if (_isSavingLayout) return;
                _ = LoadStationAndCollectionsAsync();
            });
        };

        CurrentUser = _authService.CurrentUser?.Username ?? "Developer";

        static string FormatSyncTimeDisplay(DateTime dt) =>
            dt == DateTime.MinValue
                ? "Never"
                : (dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt).ToString("dd MMM yyyy hh:mm tt");

        // Listen to sync engine
        _syncEngine.SyncStatusChanged += (status) =>
        {
            void ApplyStatus()
            {
                ConnectionStatus = status.IsConnected ? "Connected" : "Offline";
                LastSyncTime = FormatSyncTimeDisplay(status.LastSyncTime);
                PendingRecords = status.PendingRecords;
                IsCloudConnected = status.IsConnected;
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.BeginInvoke(ApplyStatus);
            }
            else
            {
                ApplyStatus();
            }
        };

        var currentStatus = _syncEngine.CurrentStatus;
        ConnectionStatus = currentStatus.IsConnected ? "Connected" : "Offline";
        LastSyncTime = FormatSyncTimeDisplay(currentStatus.LastSyncTime);
        PendingRecords = currentStatus.PendingRecords;
        IsCloudConnected = currentStatus.IsConnected;

        _ = RefreshUsersAsync();
        _ = LoadCloudConfigAsync();
        _ = LoadDiagnosticsAsync();
        _ = LoadFeaturesAsync();
        _ = LoadStationAndCollectionsAsync();
        LoadLicenseInfo();
    }

    // Nav commands
    [RelayCommand]
    private void SelectTab(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx))
        {
            SelectedNavIndex = idx;
            if (idx == 1) // Cloud Config & Computers
            {
                _ = LoadCloudConfigAsync();
            }
            else if (idx == 2) // Diagnostics
            {
                _ = LoadDiagnosticsAsync();
            }
            else if (idx == 4) // Data Integrity
            {
                _ = LoadRecentDsmEntriesAsync();
            }
            else if (idx == 5) // Client Features
            {
                _ = LoadFeaturesAsync();
            }
        }
    }



    // User Management actions
    [RelayCommand]
    private async Task RefreshUsersAsync()
    {
        var result = await _userRepo.GetAllUsersAsync();
        Users.Clear();
        if (result.Success && result.Data != null)
        {
            foreach (var u in result.Data)
            {
                Users.Add(u);
            }
        }
    }

    [RelayCommand]
    private async Task CreateUserAsync()
    {
        UserStatusMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(NewUsername) || string.IsNullOrWhiteSpace(NewPin))
        {
            UserStatusMessage = "❌ Username and PIN are required";
            return;
        }

        var result = await _authService.CreateUserAsync(NewUsername, NewPin, NewRole.ToString());
        if (result.Success)
        {
            var createdUsername = NewUsername.Trim();
            var createdPin = NewPin;
            var createdRole = NewRole.ToString();
            NewUsername = ""; NewPin = "";

            var cloudNotice = string.Empty;
            if (_pairingService != null && _operatorSessionService?.CurrentDeveloperSession != null &&
                (NewRole == UserRole.Manager || NewRole == UserRole.Owner))
            {
                var syncRes = await _pairingService.SyncStationOperatorsAsync(new[]
                {
                    (createdUsername, createdRole, true, (string?)createdPin)
                });
                cloudNotice = syncRes.Success
                    ? " Cloud operator credential enrolled."
                    : $" (Local created; cloud enrollment pending: {syncRes.Error})";
            }

            UserStatusMessage = $"✅ User created successfully!{cloudNotice}";
            await RefreshUsersAsync();
        }
        else
        {
            UserStatusMessage = $"❌ {result.Error}";
        }
    }

    [RelayCommand]
    private async Task ToggleUserActiveAsync(User? user)
    {
        if (user == null) return;
        user.IsActive = !user.IsActive;
        var result = await _userRepo.UpdateUserAsync(user);
        if (!result.Success)
        {
            UserStatusMessage = $"❌ Failed to update user active state: {result.Error}";
            user.IsActive = !user.IsActive; // revert
        }
        else
        {
            if (_pairingService != null && _operatorSessionService?.CurrentDeveloperSession != null &&
                (user.IsManager || user.IsOwner))
            {
                await _pairingService.SyncStationOperatorsAsync(new[]
                {
                    (user.Username, user.Role, user.IsActive, (string?)null)
                });
            }
            await RefreshUsersAsync();
        }
    }

    [RelayCommand]
    private async Task ResetUserPinAsync(User? user)
    {
        if (user == null) return;

        // Prevent accidental reset of Developer credentials
        if (string.Equals(user.Role, "Developer", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(user.Username, "Developer", StringComparison.OrdinalIgnoreCase))
        {
            System.Windows.MessageBox.Show(
                "Developer PIN cannot be reset from the UI.\nUse the FuelPro.Maintenance tool if a reset is absolutely necessary.",
                "Operation Blocked", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }
        
        var randomPin = Random.Shared.Next(1000, 9999).ToString("D4");
        user.PinHash = BCrypt.Net.BCrypt.HashPassword(randomPin);
        user.MustChangePin = true;
        
        var result = await _userRepo.UpdateUserAsync(user);
        if (result.Success)
        {
            var cloudSyncText = string.Empty;
            if (_pairingService != null && _operatorSessionService?.CurrentDeveloperSession != null &&
                (user.IsManager || user.IsOwner))
            {
                var syncRes = await _pairingService.SyncStationOperatorsAsync(new[]
                {
                    (user.Username, user.Role, user.IsActive, (string?)randomPin)
                });
                cloudSyncText = syncRes.Success
                    ? "\n\nCloud operator verifier was also synchronized."
                    : $"\n\nNote: Cloud operator sync pending ({syncRes.Error}).";
            }

            System.Windows.MessageBox.Show($"PIN for {user.Username} has been reset to: {randomPin}\n\nThey will be prompted to change it at next login.{cloudSyncText}",
                "PIN Reset Successful", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            await RefreshUsersAsync();
        }
        else
        {
            UserStatusMessage = $"❌ Failed to reset PIN: {result.Error}";
        }
    }

    // Cloud Config actions
    private async Task LoadCloudConfigAsync()
    {
        var settings = await _syncConfigService.GetSettingsAsync();
        var effectiveApiKey = !string.IsNullOrWhiteSpace(settings.SupabaseApiKey)
            ? settings.SupabaseApiKey
            : settings.PortableRecoveredApiKey;
        SupabaseUrl = settings.SupabaseUrl;
        SupabaseApiKey = effectiveApiKey;
        MaskedSupabaseUrl = settings.MaskedSupabaseUrl;
        MaskedSupabaseApiKey = SyncSettings.MaskSecret(effectiveApiKey);
        StationId = settings.StationId;
        MachineId = settings.MachineId;
        ShortMachineId = settings.ShortMachineId;
        ShortInstallationId = settings.ShortInstallationId;
        CurrentComputerRoleDisplay = settings.ComputerRole;
        SyncEnabled = settings.SyncEnabled;
        IsCloudConnected = _syncEngine.CurrentStatus.IsConnected;
        await LoadStationDevicesAsync();

        // Load Application Logo Path from AppMeta
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var logoMeta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "ApplicationLogoPath");
            if (logoMeta == null)
            {
                var appDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuelPro");
                ApplicationLogoPath = Path.Combine(appDataFolder, "logo_light.png");
            }
            else
            {
                ApplicationLogoPath = logoMeta.Value;
            }

            var logoDarkMeta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "ApplicationLogoDarkPath");
            if (logoDarkMeta == null)
            {
                var appDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuelPro");
                ApplicationLogoDarkPath = Path.Combine(appDataFolder, "logo_dark.png");
            }
            else
            {
                ApplicationLogoDarkPath = logoDarkMeta.Value;
            }
        }
    }

    [RelayCommand]
    private void UnlockConfiguration()
    {
        IsConfigLocked = false;
        ConfigStatusMessage = "🔓 Configuration Unlocked. Be careful making edits to production values.";
    }

    [RelayCommand]
    private void GenerateStationId()
    {
        if (IsConfigLocked) return;
        var suffix = Guid.NewGuid().ToString("n").Substring(0, 6).ToUpperInvariant();
        StationId = $"RASHTRA-{suffix}";
        ConfigStatusMessage = "Generated new Station ID.";
    }

    [RelayCommand]
    private void CopyStationId()
    {
        if (!string.IsNullOrEmpty(StationId))
        {
            System.Windows.Clipboard.SetText(StationId);
            System.Windows.MessageBox.Show("Station ID copied to clipboard!", "Developer Tools", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (string.IsNullOrWhiteSpace(SupabaseUrl) || string.IsNullOrWhiteSpace(SupabaseApiKey))
        {
            ConfigStatusMessage = "❌ Supabase URL and Anon API Key are required to test connection.";
            return;
        }
        if (FuelPro.Sync.Security.PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(SupabaseApiKey))
        {
            ConfigStatusMessage = "❌ Administrative service_role keys are not permitted on desktop clients. Use the public anon key.";
            return;
        }

        ConfigStatusMessage = "⏳ Testing connection to Supabase...";
        try
        {
            var testClient = new SupabaseHttpClient();
            testClient.Configure(SupabaseUrl.Trim(), SupabaseApiKey.Trim());
            
            var response = await testClient.SendRequestAsync(System.Net.Http.HttpMethod.Get, "Users?limit=1");
            if (response.IsSuccessStatusCode)
            {
                ConfigStatusMessage = "✅ Connection successful! Supabase is reachable.";
                IsCloudConnected = true;
            }
            else
            {
                var error = await response.Content.ReadAsStringAsync();
                ConfigStatusMessage = $"❌ Connection failed (Status: {response.StatusCode}): {error}";
                IsCloudConnected = false;
            }
        }
        catch (Exception ex)
        {
            ConfigStatusMessage = $"❌ Connection exception: {ex.Message}";
            IsCloudConnected = false;
        }
    }

    [RelayCommand]
    private async Task SaveCloudConfigAsync()
    {
        if (IsConfigLocked) return;

        try
        {
            if (SyncEnabled && string.IsNullOrWhiteSpace(StationId))
            {
                ConfigStatusMessage = "❌ Station ID is required when Cloud Sync is enabled.";
                return;
            }

            var currentSettings = await _syncConfigService.GetSettingsAsync();
            var normalizedStationId = System.Text.RegularExpressions.Regex.Replace(StationId.Trim(), @"\s+", "_").ToUpperInvariant();
            StationId = normalizedStationId;

            if (!string.IsNullOrEmpty(currentSettings.StationId) && 
                !string.Equals(currentSettings.StationId, normalizedStationId, StringComparison.OrdinalIgnoreCase))
            {
                var confirmResult = System.Windows.MessageBox.Show(
                    "Warning: Changing the Station ID will move this computer to a different data partition.\n\nDo you want to continue?",
                    "Confirm Station ID Change",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning);
                
                if (confirmResult != System.Windows.MessageBoxResult.Yes)
                {
                    ConfigStatusMessage = "Change cancelled.";
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(SupabaseApiKey) && FuelPro.Sync.Security.PairingBootstrapCrypto.IsPrivilegedServiceRoleKey(SupabaseApiKey))
            {
                ConfigStatusMessage = "❌ Administrative service_role keys cannot be stored on desktop clients. Enter the standard anon key.";
                return;
            }

            SyncConfigService.ApplyDeveloperCloudSettings(
                currentSettings,
                SupabaseUrl,
                SupabaseApiKey,
                string.Empty,
                normalizedStationId,
                MachineId,
                SyncEnabled,
                _syncEngine.CurrentStatus.LastSyncTime);

            await _syncConfigService.SaveSettingsAsync(currentSettings);
            MaskedSupabaseUrl = currentSettings.MaskedSupabaseUrl;
            MaskedSupabaseApiKey = currentSettings.MaskedSupabaseApiKey;
            ShortMachineId = currentSettings.ShortMachineId;
            ShortInstallationId = currentSettings.ShortInstallationId;
            CurrentComputerRoleDisplay = currentSettings.ComputerRole;

            // Register / refresh this workstation cleanly in StationDevices if sync is configured
            string registrationNote = string.Empty;
            if (_pairingService != null && SyncEnabled && !string.IsNullOrWhiteSpace(SupabaseUrl) && !string.IsNullOrWhiteSpace(SupabaseApiKey))
            {
                var regRes = await _pairingService.EnsureDeviceRegisteredAsync(currentSettings.ComputerRole);
                registrationNote = regRes.Success
                    ? $" Device enrolled as '{regRes.Data}'."
                    : $" (Workstation registration pending: {regRes.Error})";
            }
            if (_capabilityService != null)
            {
                await _capabilityService.RefreshAsync();
            }

            // Dynamically queue all historical data under the new Station ID so they sync immediately
            await _syncEngine.QueueAllHistoricalRecordsForStationAsync(normalizedStationId);

            IsConfigLocked = true;
            ConfigStatusMessage = $"✅ Cloud settings saved (DPAPI protected) and locked!{registrationNote}";

            await _syncEngine.ForceSyncAsync();
            await LoadStationDevicesAsync();
        }
        catch (Exception ex)
        {
            ConfigStatusMessage = $"❌ Save error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveLogoPathAsync()
    {
        try
        {
            using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
            
            // Save light logo
            var logoMeta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "ApplicationLogoPath");
            if (logoMeta == null)
            {
                db.AppMeta.Add(new AppMeta { Key = "ApplicationLogoPath", Value = ApplicationLogoPath });
            }
            else
            {
                logoMeta.Value = ApplicationLogoPath;
                db.Entry(logoMeta).State = EntityState.Modified;
            }

            // Save dark logo
            var logoDarkMeta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "ApplicationLogoDarkPath");
            if (logoDarkMeta == null)
            {
                db.AppMeta.Add(new AppMeta { Key = "ApplicationLogoDarkPath", Value = ApplicationLogoDarkPath });
            }
            else
            {
                logoDarkMeta.Value = ApplicationLogoDarkPath;
                db.Entry(logoDarkMeta).State = EntityState.Modified;
            }

            await db.SaveChangesAsync();

            // Notify main windows to reload branding
            if (System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w is Views.MainWindow) is System.Windows.Window mw && mw.DataContext is MainWindowViewModel mwVm)
            {
                mwVm.RefreshBranding();
            }
            if (System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w is Views.OwnerMainWindow) is System.Windows.Window omw && omw.DataContext is OwnerMainWindowViewModel omwVm)
            {
                omwVm.RefreshBranding();
            }

            LogoStatusMessage = "✅ Logo paths saved!";
        }
        catch (Exception ex)
        {
            LogoStatusMessage = $"❌ Save error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void BrowseLogo()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Application Light Logo",
            Filter = "Image Files|*.png;*.jpg;*.jpeg;*.bmp;*.ico|All Files|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            ApplicationLogoPath = dialog.FileName;
        }
    }

    [RelayCommand]
    private void BrowseDarkLogo()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Application Dark Logo",
            Filter = "Image Files|*.png;*.jpg;*.jpeg;*.bmp;*.ico|All Files|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            ApplicationLogoDarkPath = dialog.FileName;
        }
    }


    // Diagnostics actions
    [RelayCommand]
    private async Task LoadDiagnosticsAsync()
    {
        DiagnosticsMessage = "⏳ Querying database table records...";
        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            TableCounts.Clear();

            TableCounts.Add(new TableCountDto { TableName = "Users", Count = await context.Users.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "Shifts", Count = await context.Shifts.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "DsmEntries", Count = await context.DsmEntries.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "NozzleReadings", Count = await context.NozzleReadings.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "PaymentCollections", Count = await context.PaymentCollections.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "DebitEntries", Count = await context.DebitEntries.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "TestingEntries", Count = await context.TestingEntries.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "Expenses", Count = await context.Expenses.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "CashDenominations", Count = await context.CashDenominations.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "Settings", Count = await context.Settings.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "ShiftOtherCash", Count = await context.ShiftOtherCash.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "ShiftFuelRates", Count = await context.ShiftFuelRates.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "DsmProfiles", Count = await context.DsmProfiles.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "Creditors", Count = await context.Creditors.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "CreditorRepayments", Count = await context.CreditorRepayments.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "AgsShiftImports", Count = await context.AgsShiftImports.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "AgsNozzleReadings", Count = await context.AgsNozzleReadings.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "AgsTankStocks", Count = await context.AgsTankStocks.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "AgsDailySummaries", Count = await context.AgsDailySummaries.CountAsync() });
            TableCounts.Add(new TableCountDto { TableName = "SyncChangeLogs (Pending)", Count = await context.SyncChangeLogs.CountAsync(l => !l.IsSynced && !l.NeedsReview) });
            TableCounts.Add(new TableCountDto { TableName = "SyncChangeLogs (NeedsReview)", Count = await context.SyncChangeLogs.CountAsync(l => !l.IsSynced && l.NeedsReview) });
            TableCounts.Add(new TableCountDto { TableName = "SyncChangeLogs (Total)", Count = await context.SyncChangeLogs.CountAsync() });

            await LoadNeedsReviewSyncLogsAsync();
            DiagnosticsMessage = "✅ Database counts updated successfully.";
            LoadSyncLogs();
        }
        catch (Exception ex)
        {
            DiagnosticsMessage = $"❌ Diagnostics query failed: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task LoadNeedsReviewSyncLogsAsync()
    {
        try
        {
            var reviewLogs = await _syncEngine.GetNeedsReviewLogsAsync();
            NeedsReviewSyncLogs.Clear();
            foreach (var l in reviewLogs)
            {
                NeedsReviewSyncLogs.Add(new SyncReviewItemVm
                {
                    Id = l.Id,
                    TableName = l.TableName,
                    RecordId = l.RecordId,
                    Operation = l.Operation,
                    SyncGuid = l.RecordGuid ?? l.SyncGuid ?? "",
                    CreatedAt = l.CreatedAt,
                    ReviewReason = l.ReviewReason ?? "Differs from remote"
                });
            }
            NeedsReviewSyncCount = NeedsReviewSyncLogs.Count;
        }
        catch (Exception ex)
        {
            DiagnosticsMessage = $"❌ Failed to load sync review items: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DryRunStalePendingLogsAsync()
    {
        DiagnosticsMessage = "⏳ Running read-only dry-run comparison of pending SyncChangeLogs vs Supabase...";
        try
        {
            var report = await _syncEngine.ReconcileStalePendingLogsAsync(dryRun: true);
            SyncReviewSummaryText =
                $"DRY-RUN RESULT ({report.TotalPendingExamined} pending examined, 0 modified): " +
                $"Cleared(Identical)={report.ClearedCount}, MissingBoth={report.MissingBothSidesCount}, " +
                $"RemoteTombstone={report.RemoteTombstoneCount}, KeepDelete={report.KeptDeletePushCount}, " +
                $"NeedsReview(Differs)={report.NeedsReviewCount}, StillPendingNew={report.StillPendingPushCount}.";
            DiagnosticsMessage = "✅ Dry-run stale pending log scan complete.";
            await LoadNeedsReviewSyncLogsAsync();
        }
        catch (Exception ex)
        {
            DiagnosticsMessage = $"❌ Dry-run scan failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ResolveSyncReviewKeepRemoteAsync(SyncReviewItemVm? item)
    {
        if (item == null) return;
        var confirm = MessageBox.Show(
            $"Replace local {item.TableName} #{item.RecordId} with remote Supabase values and clear pending log #{item.Id}?\n\nReason: {item.ReviewReason}",
            "Confirm Keep Remote",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var (ok, msg) = await _syncEngine.ResolveReviewLogKeepRemoteAsync(item.Id);
        DiagnosticsMessage = ok ? $"✅ {msg}" : $"❌ {msg}";
        await LoadDiagnosticsAsync();
    }

    [RelayCommand]
    private async Task ResolveSyncReviewKeepLocalAsync(SyncReviewItemVm? item)
    {
        if (item == null) return;
        var confirm = MessageBox.Show(
            $"Push local {item.TableName} #{item.RecordId} values to overwrite remote Supabase row for log #{item.Id}?\n\nReason: {item.ReviewReason}",
            "Confirm Keep Local",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var (ok, msg) = await _syncEngine.ResolveReviewLogKeepLocalAsync(item.Id);
        DiagnosticsMessage = ok ? $"✅ {msg}" : $"❌ {msg}";
        await LoadDiagnosticsAsync();
    }

    [RelayCommand]
    private void LoadSyncLogs()
    {
        try
        {
            var logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuelPro", "logs");
            if (Directory.Exists(logFolder))
            {
                var files = Directory.GetFiles(logFolder, "app-*.log")
                    .OrderByDescending(f => f)
                    .ToList();
                if (files.Count > 0)
                {
                    var latestFile = files.First();
                    using (var fs = new FileStream(latestFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var reader = new StreamReader(fs))
                    {
                        var allLines = new List<string>();
                        while (!reader.EndOfStream)
                        {
                            var line = reader.ReadLine();
                            if (line != null) allLines.Add(line);
                        }
                        var lines = allLines.TakeLast(200);
                        SyncLogsText = string.Join(Environment.NewLine, lines);
                    }
                }
                else
                {
                    SyncLogsText = "No log files found in logs directory.";
                }
            }
            else
            {
                SyncLogsText = $"Log directory does not exist at: {logFolder}";
            }
        }
        catch (Exception ex)
        {
            SyncLogsText = $"Failed to read logs: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ForceSyncNowAsync()
    {
        DiagnosticsMessage = "⏳ Syncing...";
        try
        {
            await _syncEngine.ForceSyncAsync();
            DiagnosticsMessage = "✅ Sync cycle triggered. Check status below.";
            await LoadDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            DiagnosticsMessage = $"❌ Sync trigger error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ForceFullResyncAsync()
    {
        var result = System.Windows.MessageBox.Show(
            "Warning: This will force a full resynchronization of ALL local database records to Supabase. This may take several minutes depending on data size. Do you wish to continue?",
            "Confirm Full Resync",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning);

        if (result != System.Windows.MessageBoxResult.Yes) return;

        DiagnosticsMessage = "⏳ Generating resync logs for all database tables. Please wait...";
        try
        {
            using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
            
            // Delete all existing change logs first to avoid duplicates
            await context.Database.ExecuteSqlRawAsync("DELETE FROM SyncChangeLogs");

            FuelProDbContext.BypassTracking = true;
            try
            {
                foreach (var entityType in context.Model.GetEntityTypes())
                {
                    var tableName = entityType.GetTableName();
                    if (tableName == null || tableName == "SyncChangeLogs" || tableName == "AppMeta") continue;

                    var primaryKey = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
                    if (primaryKey == null) continue;

                    var clrType = entityType.ClrType;
                    var dbSetMethod = typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!.MakeGenericMethod(clrType);
                    var dbSet = (IQueryable)dbSetMethod.Invoke(context, null)!;

                    foreach (var rec in dbSet.Cast<object>())
                    {
                        var propInfo = entityType.FindProperty(primaryKey.Name)?.PropertyInfo;
                        if (propInfo == null) continue;
                        
                        var id = Convert.ToInt32(propInfo.GetValue(rec));
                        if (id <= 0) continue;

                        context.SyncChangeLogs.Add(new SyncChangeLog
                        {
                            TableName = tableName,
                            RecordId = id,
                            Operation = "INSERT",
                            CreatedAt = DateTime.Now,
                            IsSynced = false
                        });
                    }
                }
                await context.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            DiagnosticsMessage = "✅ Resync logs generated! Starting background upload...";
            await _syncEngine.ForceSyncAsync();
            await LoadDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            DiagnosticsMessage = $"❌ Full resync failure: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RetryFailedSyncAsync()
    {
        // Simple retry trigger
        await ForceSyncNowAsync();
    }

    // License Management actions
    private void LoadLicenseInfo()
    {
        LicenseDeviceId = DeviceIdentifier.GetDeviceId();
        var validation = _licenseManager.ValidateLicense();
        if (validation.IsValid && validation.License != null)
        {
            var lic = validation.License;
            LicenseProductName = lic.ProductName switch
            {
                "FPL" => "FuelPro Lite",
                "VKD" => "PyroSync",
                "ZPA" => "ZP Automation",
                "PSC" => "PyroSync",
                _ => lic.ProductName
            };
            LicenseCustomerName = lic.CustomerName;
            LicenseBusinessName = lic.BusinessName;
            LicenseMobileNumber = lic.MobileNumber;
            LicenseType = lic.LicenseType;
            LicenseActivationDate = lic.ActivationDate.ToString("dd MMM yyyy");
            LicenseExpiryDate = lic.ExpiryDate.HasValue ? lic.ExpiryDate.Value.ToString("dd MMM yyyy") : "N/A (Lifetime)";
            
            if (lic.LicenseType == "Trial" || lic.LicenseType == "Annual" || lic.LicenseType == "Demo")
            {
                var daysLeft = (lic.ExpiryDate!.Value - DateTime.Now).Days;
                LicenseStatus = $"{lic.LicenseType} Active ({daysLeft} days left)";
            }
            else
            {
                LicenseStatus = "Active (Lifetime)";
            }
        }
        else
        {
            LicenseStatus = $"Unlicensed/Invalid ({validation.ErrorMessage})";
        }
    }

    [RelayCommand]
    private void CopyLicenseInfo()
    {
        var text = $"Product: {LicenseProductName}\n" +
                   $"Status: {LicenseStatus}\n" +
                   $"Device ID: {LicenseDeviceId}\n" +
                   $"Customer Name: {LicenseCustomerName}\n" +
                   $"Business Name: {LicenseBusinessName}\n" +
                   $"Mobile: {LicenseMobileNumber}\n" +
                   $"Type: {LicenseType}\n" +
                   $"Activated: {LicenseActivationDate}\n" +
                   $"Expires: {LicenseExpiryDate}";
        
        System.Windows.Clipboard.SetText(text);
        System.Windows.MessageBox.Show("License details copied to clipboard!", "PyroSync — License Management", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
    }

    [RelayCommand]
    private void Exit()
    {
        _authService.Logout();
        
        // Open login view
        var loginView = new Views.LoginView();
        loginView.Show();
        
        // Close current developer window
        foreach (System.Windows.Window window in System.Windows.Application.Current.Windows)
        {
            if (window is Views.DeveloperMainWindow)
            {
                window.Close();
                break;
            }
        }
    }

    // ══════════════════════════════════════════════════════════
    // Tab 5 — Data Integrity commands
    // ══════════════════════════════════════════════════════════

    [RelayCommand]
    private async Task RunIntegrityScanAsync()
    {
        IsRunningIntegrityScan = true;
        IntegrityScanMessage = "⏳ Scanning database for integrity issues...";
        DuplicateDsmGroups.Clear();
        DuplicateDebitGroups.Clear();
        DuplicateExpenseGroups.Clear();
        DuplicateRepaymentGroups.Clear();
        OrphanRecords.Clear();
        MismatchedSlavePrimaries.Clear();
        DuplicateShiftDsmGroups.Clear();

        try
        {
            await LoadRecentDsmEntriesAsync();
            var report = await _inspectionService.RunFullScanAsync();

            IntegrityDsmDuplicates = report.DuplicateDsmEntries;
            IntegrityDebitDuplicates = report.DuplicateDebitEntries;
            IntegrityExpenseDuplicates = report.DuplicateExpenses;
            IntegrityRepaymentDuplicates = report.DuplicateRepayments;
            IntegrityOrphans = report.OrphanRecords;
            IntegrityBrokenFks = report.BrokenForeignKeys;
            IntegritySlavePrimaryMismatches = report.MismatchedSlavePrimaries.Count;
            IntegrityShiftDsmDuplicateGroups = report.DuplicateShiftDsmGroups.Count;
            IntegrityHasIssues = report.HasIssues || IntegritySlavePrimaryMismatches > 0 || IntegrityShiftDsmDuplicateGroups > 0;
            IntegrityScanTimestamp = $"Last scanned: {report.ScannedAt:dd MMM yyyy  hh:mm tt}";

            foreach (var g in report.DsmEntryGroups)
            {
                var vm = DsmEntryDuplicateGroupVm.FromModel(g);
                vm.SelectionChangedAction = UpdateDsmSelectionState;
                DuplicateDsmGroups.Add(vm);
            }
            UpdateDsmSelectionState();

            foreach (var g in report.DebitEntryGroups)
            {
                var vm = DebitEntryDuplicateGroupVm.FromModel(g);
                vm.SelectionChangedAction = UpdateDebitSelectionState;
                DuplicateDebitGroups.Add(vm);
            }
            UpdateDebitSelectionState();

            foreach (var g in report.ExpenseGroups)
            {
                var vm = ExpenseDuplicateGroupVm.FromModel(g);
                vm.SelectionChangedAction = UpdateExpenseSelectionState;
                DuplicateExpenseGroups.Add(vm);
            }
            UpdateExpenseSelectionState();

            foreach (var g in report.RepaymentGroups)
            {
                var vm = RepaymentDuplicateGroupVm.FromModel(g);
                vm.SelectionChangedAction = UpdateRepaymentSelectionState;
                DuplicateRepaymentGroups.Add(vm);
            }
            UpdateRepaymentSelectionState();

            foreach (var o in report.Orphans)
                OrphanRecords.Add(o);

            foreach (var m in report.MismatchedSlavePrimaries)
                MismatchedSlavePrimaries.Add(m);

            foreach (var g in report.DuplicateShiftDsmGroups)
                DuplicateShiftDsmGroups.Add(g);

            IntegrityScanMessage = (report.HasIssues || IntegritySlavePrimaryMismatches > 0 || IntegrityShiftDsmDuplicateGroups > 0)
                ? $"⚠️  Issues found — {report.DuplicateDsmEntries} duplicate DSM entries, " +
                  $"{report.DuplicateDebitEntries} duplicate debits, {report.DuplicateExpenses} duplicate expenses, {report.OrphanRecords} orphans, " +
                  $"{IntegritySlavePrimaryMismatches} slave/primary mismatches, {IntegrityShiftDsmDuplicateGroups} duplicate (Shift,DSM,Pump) groups."
                : "✅ No integrity issues found. Database is clean.";
        }
        catch (Exception ex)
        {
            Log.ForContext<DeveloperMainWindowViewModel>().Error(ex, "Integrity scan failed");
            IntegrityScanMessage = $"❌ Scan failed: {ex.Message}";
        }
        finally
        {
            IsRunningIntegrityScan = false;
        }
    }

    [RelayCommand]
    public async Task FindDuplicateChildRowsAsync()
    {
        IsRunningIntegrityScan = true;
        IntegrityScanMessage = "⏳ Scanning all debtors & child tables for duplicate child rows...";
        ChildDuplicateDebtorSummaries.Clear();
        ChildDuplicateRows.Clear();

        try
        {
            var scan = await _inspectionService.FindDuplicateChildRowsAsync();
            foreach (var s in scan.DebtorSummaries)
                ChildDuplicateDebtorSummaries.Add(s);

            void AddRows(IEnumerable<ChildDuplicateRowDetail> details)
            {
                foreach (var d in details)
                    ChildDuplicateRows.Add(ChildDuplicateRowVm.FromModel(d));
            }

            AddRows(scan.DebitGroups.SelectMany(g => g.DuplicateDetails));
            AddRows(scan.CashDenomGroups.SelectMany(g => g.DuplicateDetails));
            AddRows(scan.PaymentCollectionGroups.SelectMany(g => g.DuplicateDetails));
            AddRows(scan.ExpenseGroups.SelectMany(g => g.DuplicateDetails));
            AddRows(scan.PersonalDebtorGroups.SelectMany(g => g.DuplicateDetails));

            IntegrityChildDuplicateDebtorSummariesCount = ChildDuplicateDebtorSummaries.Count;
            IntegrityChildDuplicateRowsCount = ChildDuplicateRows.Count;
            IntegrityScanTimestamp = $"Last child scan: {scan.ScannedAt:dd MMM yyyy  hh:mm tt}";

            IntegrityScanMessage = ChildDuplicateRows.Count > 0
                ? $"⚠️ Found {ChildDuplicateRows.Count} duplicate child row(s) across {ChildDuplicateDebtorSummaries.Count} debtor(s) and child tables. Select rows explicitly to delete."
                : "✅ No duplicate child rows found across debtors, cash, payments, expenses, or personal debtors.";
        }
        catch (Exception ex)
        {
            Log.ForContext<DeveloperMainWindowViewModel>().Error(ex, "FindDuplicateChildRowsAsync failed");
            IntegrityScanMessage = $"❌ Child scan failed: {ex.Message}";
        }
        finally
        {
            IsRunningIntegrityScan = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedChildDuplicateRowsAsync()
    {
        var selected = ChildDuplicateRows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Select at least one specific child duplicate row first.", "Nothing Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var rowLines = string.Join("\n", selected.Take(15).Select(r =>
            $"• [{r.TableName}] #{r.EntityId} | {r.PrimaryLabel} | ₹{r.Amount:N2} | GUID={r.SyncGuid} | {r.Notes}"));
        if (selected.Count > 15)
            rowLines += $"\n... and {selected.Count - 15} more row(s).";

        var confirm = MessageBox.Show(
            $"CONFIRM DELETE OF {selected.Count} SELECTED CHILD ROW(S):\n\n" +
            $"{rowLines}\n\n" +
            $"Total Extra Amount: ₹{selected.Sum(r => r.Amount):N2}\n\n" +
            "Deletions run through EF Core and emit sync tombstones so other workstations will not resurrect these rows.\n" +
            "Proceed?",
            "Confirm Delete Selected Child Duplicate Rows",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var results = new List<string>();
        var errors = new List<string>();

        async Task DeleteGroupAsync(string tableName, Func<List<int>, Task<FuelPro.Core.Common.Result<string>>> executor)
        {
            var ids = selected.Where(r => r.TableName == tableName).Select(r => r.EntityId).Distinct().ToList();
            if (ids.Count == 0) return;
            var res = await executor(ids);
            if (res.Success && res.Data != null) results.Add(res.Data);
            else if (!res.Success) errors.Add($"{tableName}: {res.Error}");
        }

        await DeleteGroupAsync("DebitEntries", _resolutionService.DeleteDuplicateDebitEntriesAsync);
        await DeleteGroupAsync("CashDenominations", _resolutionService.DeleteDuplicateCashDenominationsAsync);
        await DeleteGroupAsync("PaymentCollections", _resolutionService.DeleteDuplicatePaymentCollectionsAsync);
        await DeleteGroupAsync("Expenses", _resolutionService.DeleteDuplicateExpensesAsync);
        await DeleteGroupAsync("DsmPersonalDebtors", _resolutionService.DeleteDuplicatePersonalDebtorsAsync);

        await FindDuplicateChildRowsAsync();
        if (errors.Count > 0)
            MessageBox.Show(string.Join("\n", errors), "Partial Delete Errors", MessageBoxButton.OK, MessageBoxImage.Error);
        if (results.Count > 0)
            IntegrityScanMessage = "✅ " + string.Join(" | ", results);
    }

    // ── DSM Historical Integrity Scanner & Repair Utility Commands ───────────

    [RelayCommand]
    public async Task ScanHistoricalIntegrityAllAsync()
    {
        await RunHistoricalIntegrityScanAsync(useDateFilter: false);
    }

    [RelayCommand]
    public async Task ScanHistoricalIntegrityFilteredAsync()
    {
        await RunHistoricalIntegrityScanAsync(useDateFilter: true);
    }

    private async Task RunHistoricalIntegrityScanAsync(bool useDateFilter)
    {
        if (_historicalIntegrityService == null)
        {
            HistoricalScanStatusMessage = "❌ Historical integrity service is unavailable.";
            return;
        }

        IsRunningHistoricalScan = true;
        HistoricalScanStatusMessage = "⏳ Running read-only dry-run integrity scan across historical DSM entries...";
        HistoricalIntegrityFindings.Clear();
        SelectedHistoricalFinding = null;
        SelectedHistoricalRepairsCount = 0;

        try
        {
            DateTime? from = useDateFilter ? HistoricalScanFromDate : null;
            DateTime? to = useDateFilter ? HistoricalScanToDate : null;
            var res = await _historicalIntegrityService.ScanHistoricalEntriesAsync(from, to);
            if (!res.Success || res.Data == null)
            {
                HistoricalScanStatusMessage = $"❌ Historical scan failed: {res.Error}";
                return;
            }

            _lastHistoricalScanResult = res.Data;
            _allHistoricalFindings.Clear();
            foreach (var f in res.Data.Findings)
            {
                _allHistoricalFindings.Add(new HistoricalIntegrityFindingVm(f, RefreshSelectedHistoricalRepairCount));
            }

            RefreshHistoricalSummaryCounters();
            ApplyHistoricalFilter();

            if (HistoricalIntegrityFindings.Count > 0)
            {
                SelectedHistoricalFinding = HistoricalIntegrityFindings[0];
            }

            HistoricalScanStatusMessage = res.Data.TotalFindings > 0
                ? $"[DRY-RUN] Scanned {res.Data.TotalEntriesScanned} entries across {res.Data.TotalShiftsScanned} shifts: found {res.Data.TotalFindings} issue(s) (Auto Safe: {HistoricalSafeRepairCount}, Manual Selectable: {HistoricalManualReviewCount}). Check any rows to repair and click Apply."
                : $"[DRY-RUN] ✅ Scanned {res.Data.TotalEntriesScanned} entries across {res.Data.TotalShiftsScanned} shifts — no historical integrity issues found.";
        }
        catch (Exception ex)
        {
            Log.ForContext<DeveloperMainWindowViewModel>().Error(ex, "Historical integrity scan failed");
            HistoricalScanStatusMessage = $"❌ Historical scan error: {ex.Message}";
        }
        finally
        {
            IsRunningHistoricalScan = false;
        }
    }

    private void ApplyHistoricalFilter()
    {
        HistoricalIntegrityFindings.Clear();
        IEnumerable<HistoricalIntegrityFindingVm> query = _allHistoricalFindings;
        query = SelectedHistoricalFilter switch
        {
            "Safe Automatic Repairs" => query.Where(f => f.IsSafeForAutoRepair && f.Model.ReviewStatus != ManualReviewStatus.RepairApplied),
            "Manual Review Findings" => query.Where(f => !f.IsSafeForAutoRepair && f.Model.ReviewStatus != ManualReviewStatus.RepairApplied),
            "Applied Repairs" => query.Where(f => f.Model.ReviewStatus == ManualReviewStatus.RepairApplied),
            _ => query
        };
        foreach (var item in query)
            HistoricalIntegrityFindings.Add(item);

        if (SelectedHistoricalFinding == null || !HistoricalIntegrityFindings.Contains(SelectedHistoricalFinding))
        {
            SelectedHistoricalFinding = HistoricalIntegrityFindings.FirstOrDefault();
        }
    }

    private void RefreshHistoricalSummaryCounters()
    {
        HistoricalTotalScanned = _lastHistoricalScanResult?.TotalEntriesScanned ?? 0;
        HistoricalTotalFindings = _allHistoricalFindings.Count;
        HistoricalSafeRepairCount = _allHistoricalFindings.Count(f => f.IsSafeForAutoRepair && f.Model.ReviewStatus != ManualReviewStatus.RepairApplied);
        HistoricalManualReviewCount = _allHistoricalFindings.Count(f => f.Model.IsManualReviewOnly);
        HistoricalPendingReviewCount = _allHistoricalFindings.Count(f => f.Model.IsManualReviewOnly && f.Model.ReviewStatus == ManualReviewStatus.PendingReview);
        HistoricalManuallyApprovedCount = _allHistoricalFindings.Count(f => f.IsManuallyApproved);
        HistoricalAppliedCount = _allHistoricalFindings.Count(f => f.Model.ReviewStatus == ManualReviewStatus.RepairApplied);
        HistoricalUnresolvedCount = _allHistoricalFindings.Count(f => f.Model.ReviewStatus != ManualReviewStatus.RepairApplied && f.Model.ReviewStatus != ManualReviewStatus.ReviewedNoChange);
    }

    private void LoadManualReviewWorkspaceForSelected(HistoricalIntegrityFindingVm? vm)
    {
        AvailableManualActionsForSelected.Clear();
        CandidateParentOptionsForSelected.Clear();
        EditableNozzleRowsForSelected.Clear();
        ManualSecondaryFinancialConfirmed = false;
        ManualClearConnectedPump = false;

        if (vm == null)
        {
            ManualReviewReason = "";
            ManualEvidenceReference = "";
            ManualProposedPreviewText = "";
            SelectedManualRepairAction = null;
            SelectedCandidateParent = null;
            return;
        }

        var m = vm.Model;
        foreach (var act in vm.AvailableDirectActions)
            AvailableManualActionsForSelected.Add(act);
        foreach (var cp in m.CandidateParentEntries)
            CandidateParentOptionsForSelected.Add(cp);

        foreach (var row in vm.EditableNozzleRows)
            EditableNozzleRowsForSelected.Add(row);

        SelectedManualRepairAction = vm.SelectedDirectAction;
        SelectedCandidateParent = vm.SelectedDirectParent;
        ManualClearConnectedPump = vm.ClearConnectedPumpWithRepair;

        if (m.ManualApproval != null && !string.IsNullOrWhiteSpace(m.ManualApproval.ReviewedBy))
            ManualReviewerName = m.ManualApproval.ReviewedBy;

        UpdateManualProposedPreview();
    }

    private ManualRepairOverrideSpec BuildOverrideSpecFromWorkspace(HistoricalIntegrityFindingVm vm)
    {
        var act = SelectedManualRepairAction ?? HistoricalRepairAction.NoneManualReview;
        var spec = new ManualRepairOverrideSpec
        {
            ApprovedAction = act,
            VerifiedParentEntryId = SelectedCandidateParent?.DsmEntryId,
            VerifiedParentRemoteGuid = SelectedCandidateParent?.RemoteGuid,
            VerifiedNozzleReadingIdsToDelete = EditableNozzleRowsForSelected
                .Where(r => r.IsMarkedForDeletion)
                .Select(r => r.NozzleReadingId)
                .ToList(),
            UpdateConnectedPumpMetadata = ManualClearConnectedPump || act == HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump || act == HistoricalRepairAction.ClearStaleConnectedPumpMetadata,
            VerifiedConnectedPumpId = (ManualClearConnectedPump || act == HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump || act == HistoricalRepairAction.ClearStaleConnectedPumpMetadata)
                ? null
                : vm.Model.StoredConnectedPumpId,
            VerifiedConnectedPumpIdsJson = (ManualClearConnectedPump || act == HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump || act == HistoricalRepairAction.ClearStaleConnectedPumpMetadata)
                ? null
                : vm.Model.StoredConnectedPumpIdsJson,
            SecondaryFinancialConfirmation = ManualSecondaryFinancialConfirmed
        };

        if (act == HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings)
        {
            spec.VerifiedNozzleReplacements = EditableNozzleRowsForSelected
                .Where(r => r.HasModifiedMeterValues && !r.IsMarkedForDeletion)
                .Select(r => new VerifiedNozzleReplacementSpec
                {
                    NozzleReadingId = r.NozzleReadingId,
                    NozzleNumber = r.NozzleNumber,
                    OpeningReading = r.EditOpeningReading,
                    ClosingReading = r.EditClosingReading,
                    Rate = r.EditRate
                })
                .ToList();
        }

        return spec;
    }

    private void UpdateManualProposedPreview()
    {
        if (SelectedHistoricalFinding == null)
        {
            ManualProposedPreviewText = "";
            return;
        }

        var m = SelectedHistoricalFinding.Model;
        var act = SelectedManualRepairAction ?? HistoricalRepairAction.NoneManualReview;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Entry #{m.DsmEntryId} (GUID: {m.RemoteGuid ?? "local"}) | {m.ShiftLabel} | {m.DsmName} | Pump {m.PrimaryPumpId}");
        sb.AppendLine($"Selected Verified Action: {act}");

        switch (act)
        {
            case HistoricalRepairAction.RelinkSlaveToVerifiedPrimary:
            case HistoricalRepairAction.RelinkSelfReferencingSlave:
                sb.AppendLine($"Before: ReconciledToPumpId = {m.ReconciledToPumpId?.ToString() ?? "NULL"} (GUID: {m.ReconciledToPumpGuid ?? "none"})");
                sb.AppendLine(SelectedCandidateParent != null
                    ? $"After:  ReconciledToPumpId = #{SelectedCandidateParent.DsmEntryId} (Pump {SelectedCandidateParent.PumpId}, {SelectedCandidateParent.DsmName}, GUID: {SelectedCandidateParent.RemoteGuid ?? "pending-sync-guid"})"
                    : "After:  <Select a verified candidate primary parent above>");
                break;

            case HistoricalRepairAction.UnlinkSlaveToStandalone:
                sb.AppendLine($"Before: ReconciledToPumpId = {m.ReconciledToPumpId?.ToString() ?? "NULL"} (GUID: {m.ReconciledToPumpGuid ?? "none"})");
                sb.AppendLine("After:  ReconciledToPumpId = NULL, ReconciledToPumpGuid = NULL (genuine nozzle readings preserved)");
                break;

            case HistoricalRepairAction.DeleteVerifiedSlaveEntry:
                sb.AppendLine($"Before: Slave DsmEntry #{m.DsmEntryId} with {m.ActualNozzles.Count} NozzleReading(s)");
                sb.AppendLine($"After:  Sync-safe tombstone + DELETE of DsmEntry #{m.DsmEntryId} and child NozzleReadings [{string.Join(", ", m.ActualNozzles.Select(n => n.NozzleReadingId))}]");
                break;

            case HistoricalRepairAction.RecalculateStoredFinancialHeader:
                sb.AppendLine($"Before: GrossSales = ₹{m.StoredHeaderGrossSales:N2} | TotalCollection = ₹{m.StoredHeaderTotalCollection:N2} | Mismatch = ₹{m.StoredHeaderMismatch:N2}");
                sb.AppendLine($"After:  GrossSales = ₹{(m.ExpectedSummaryGrossSales ?? 0m):N2} | TotalCollection = ₹{m.StoredHeaderTotalCollection:N2} (PRESERVED) | Mismatch = ₹{(m.ExpectedSummaryMismatch ?? 0m):N2}");
                break;

            default:
                var delIds = EditableNozzleRowsForSelected.Where(r => r.IsMarkedForDeletion).Select(r => $"{r.NozzleReadingId}(N{r.NozzleNumber})").ToList();
                var modRows = EditableNozzleRowsForSelected.Where(r => r.HasModifiedMeterValues && !r.IsMarkedForDeletion).ToList();
                sb.AppendLine($"Nozzles to Delete (Tombstone): {(delIds.Count > 0 ? string.Join(", ", delIds) : "None")}");
                sb.AppendLine($"Nozzles Modified: {(modRows.Count > 0 ? string.Join("; ", modRows.Select(r => $"#{r.NozzleReadingId} N{r.NozzleNumber}: {r.EditOpeningReading:N2}->{r.EditClosingReading:N2} @ {r.EditRate:N2} = ₹{r.PreviewAmount:N2}")) : "None")}");
                sb.AppendLine($"TotalCollection preserved unchanged: ₹{m.StoredHeaderTotalCollection:N2}");
                break;
        }

        if (m.ManualApproval?.StaleInvalidationNote is string stale && !string.IsNullOrWhiteSpace(stale))
            sb.AppendLine($"⚠ {stale}");

        ManualProposedPreviewText = sb.ToString().TrimEnd();
    }

    [RelayCommand]
    public void InspectHistoricalFinding(HistoricalIntegrityFindingVm? item)
    {
        if (item == null) return;
        SelectedHistoricalFinding = item;
        HistoricalScanStatusMessage = $"🔎 Inspecting Entry #{item.DsmEntryId} ({item.CategoryLabel} | {item.ManualReviewStatusLabel}). Review evidence below and click 'Approve Verified Repair' before selecting it for execution.";
    }

    [RelayCommand]
    public async Task ReviewFindingAsync()
    {
        if (_historicalIntegrityService == null || SelectedHistoricalFinding == null) return;
        var res = await _historicalIntegrityService.SaveManualReviewDecisionAsync(
            SelectedHistoricalFinding.Model,
            ManualReviewStatus.PendingReview,
            ManualReviewerName,
            ManualReviewReason,
            ManualEvidenceReference,
            overrideSpec: null,
            markReviewedOnly: true);

        if (!res.Success)
        {
            MessageBox.Show($"Could not record review inspection:\n{res.Error}", "Review Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectedHistoricalFinding.NotifyReviewStateChanged();
        RefreshHistoricalSummaryCounters();
        HistoricalScanStatusMessage = $"👁 Marked Entry #{SelectedHistoricalFinding.DsmEntryId} as Reviewed (no repair approved yet — remains unselectable).";
    }

    [RelayCommand]
    public async Task ApproveVerifiedRepairAsync()
    {
        if (_historicalIntegrityService == null || SelectedHistoricalFinding == null) return;
        var vm = SelectedHistoricalFinding;
        var spec = BuildOverrideSpecFromWorkspace(vm);

        if (spec.ApprovedAction == HistoricalRepairAction.NoneManualReview)
        {
            MessageBox.Show("Select a specific repair action first.", "Action Required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        bool financiallySignificant =
            spec.ApprovedAction == HistoricalRepairAction.RecalculateStoredFinancialHeader ||
            spec.ApprovedAction == HistoricalRepairAction.DeleteVerifiedSlaveEntry ||
            spec.ApprovedAction == HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings;

        var firstConfirm = MessageBox.Show(
            $"CONFIRM VERIFYING MANUAL REPAIR FOR ENTRY #{vm.DsmEntryId}:\n\n" +
            $"{ManualProposedPreviewText}\n\n" +
            $"Reviewer: {ManualReviewerName}\n" +
            $"Reason: {ManualReviewReason}\n" +
            $"Evidence: {ManualEvidenceReference}\n\n" +
            "This records local approval only; nothing will mutate until you apply selected repairs.",
            "Confirm Manual Repair Verification",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (firstConfirm != MessageBoxResult.Yes) return;

        if (financiallySignificant)
        {
            var secondConfirm = MessageBox.Show(
                $"SECONDARY FINANCIAL CONFIRMATION REQUIRED\n\n" +
                $"Action '{spec.ApprovedAction}' affects financial headers or meter readings on Entry #{vm.DsmEntryId}.\n" +
                $"TotalCollection (₹{vm.Model.StoredHeaderTotalCollection:N2}), CashDenominations, PaymentCollections, and ApprovalAudits will NOT be altered.\n\n" +
                "Proceed with second financial confirmation?",
                "Secondary Financial Confirmation",
                MessageBoxButton.YesNo,
                MessageBoxImage.Exclamation);
            if (secondConfirm != MessageBoxResult.Yes) return;
            spec.SecondaryFinancialConfirmation = true;
            ManualSecondaryFinancialConfirmed = true;
        }

        var res = await _historicalIntegrityService.SaveManualReviewDecisionAsync(
            vm.Model,
            ManualReviewStatus.ReviewedRepairApproved,
            ManualReviewerName,
            ManualReviewReason,
            ManualEvidenceReference,
            overrideSpec: spec,
            markReviewedOnly: false);

        if (!res.Success)
        {
            MessageBox.Show($"Verified repair approval rejected:\n{res.Error}", "Approval Rejected", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        vm.NotifyReviewStateChanged();
        RefreshHistoricalSummaryCounters();
        ApplyHistoricalFilter();
        HistoricalScanStatusMessage = $"✅ Manually approved '{spec.ApprovedAction}' for Entry #{vm.DsmEntryId}. You can now select it for repair execution.";
    }

    [RelayCommand]
    public async Task MarkNoChangeRequiredAsync()
    {
        if (_historicalIntegrityService == null || SelectedHistoricalFinding == null) return;
        var res = await _historicalIntegrityService.SaveManualReviewDecisionAsync(
            SelectedHistoricalFinding.Model,
            ManualReviewStatus.ReviewedNoChange,
            ManualReviewerName,
            string.IsNullOrWhiteSpace(ManualReviewReason) ? "Reviewed: no change required." : ManualReviewReason,
            ManualEvidenceReference);

        if (!res.Success)
        {
            MessageBox.Show($"Could not update status:\n{res.Error}", "Review Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectedHistoricalFinding.IsSelected = false;
        SelectedHistoricalFinding.NotifyReviewStateChanged();
        RefreshHistoricalSummaryCounters();
        RefreshSelectedHistoricalRepairCount();
        ApplyHistoricalFilter();
        HistoricalScanStatusMessage = $"Marked Entry #{SelectedHistoricalFinding.DsmEntryId} as ReviewedNoChange (unselectable).";
    }

    [RelayCommand]
    public async Task RequestMoreEvidenceAsync()
    {
        if (_historicalIntegrityService == null || SelectedHistoricalFinding == null) return;
        var res = await _historicalIntegrityService.SaveManualReviewDecisionAsync(
            SelectedHistoricalFinding.Model,
            ManualReviewStatus.NeedsMoreEvidence,
            ManualReviewerName,
            string.IsNullOrWhiteSpace(ManualReviewReason) ? "Pending physical slip or external verification." : ManualReviewReason,
            ManualEvidenceReference);

        if (!res.Success)
        {
            MessageBox.Show($"Could not update status:\n{res.Error}", "Review Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectedHistoricalFinding.IsSelected = false;
        SelectedHistoricalFinding.NotifyReviewStateChanged();
        RefreshHistoricalSummaryCounters();
        RefreshSelectedHistoricalRepairCount();
        ApplyHistoricalFilter();
        HistoricalScanStatusMessage = $"Marked Entry #{SelectedHistoricalFinding.DsmEntryId} as NeedsMoreEvidence (unselectable).";
    }

    [RelayCommand]
    public void SelectAllSafeHistoricalRepairs()
    {
        foreach (var item in _allHistoricalFindings)
        {
            if (item.IsSafeForAutoRepair && item.CanSelectForRepair)
                item.IsSelected = true;
        }
        RefreshSelectedHistoricalRepairCount();
    }

    [RelayCommand]
    public void SelectAllManuallyApprovedRepairs()
    {
        foreach (var item in _allHistoricalFindings)
        {
            if (item.IsManuallyApproved && item.CanSelectForRepair)
                item.IsSelected = true;
        }
        RefreshSelectedHistoricalRepairCount();
    }

    [RelayCommand]
    public void SelectAllHistoricalFindings()
    {
        foreach (var item in _allHistoricalFindings)
        {
            if (item.CanSelectForRepair)
                item.IsSelected = true;
        }
        RefreshSelectedHistoricalRepairCount();
    }

    [RelayCommand]
    public void ClearHistoricalRepairSelection()
    {
        foreach (var item in _allHistoricalFindings)
            item.IsSelected = false;
        RefreshSelectedHistoricalRepairCount();
    }

    private void RefreshSelectedHistoricalRepairCount()
    {
        SelectedAutoRepairsCount = _allHistoricalFindings.Count(f => f.IsSelected && f.IsSafeForAutoRepair && f.CanSelectForRepair);
        SelectedManualRepairsCount = _allHistoricalFindings.Count(f => f.IsSelected && !f.IsSafeForAutoRepair && f.CanSelectForRepair);
        SelectedHistoricalRepairsCount = SelectedAutoRepairsCount + SelectedManualRepairsCount;
        OnPropertyChanged(nameof(HistoricalApplyButtonText));
    }

    // ── DSM Loss / Auto Shift Shortage Reconciler Commands ───────────────

    public ObservableCollection<DsmShortageReconcileItem> ShortageReconcileItems { get; } = new();
    [ObservableProperty] private bool _isRunningShortageReconcile;
    [ObservableProperty] private string _shortageReconcileStatusMessage = "Click 'Scan Stale Shortages' to inspect Auto Shift Shortage rows against canonical shift calculations.";
    [ObservableProperty] private int _shortageReconcileSafeCount;
    [ObservableProperty] private int _shortageReconcileManualCount;
    [ObservableProperty] private string _lastShortageReconcileBackupPath = "";

    [RelayCommand]
    public async Task ScanShortageReconcileAsync()
    {
        if (IsRunningShortageReconcile) return;
        IsRunningShortageReconcile = true;
        ShortageReconcileItems.Clear();
        ShortageReconcileStatusMessage = "⏳ Scanning DsmPersonalDebtors Auto Shift Shortage rows against canonical shift calculations...";
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var reconciler = scope.ServiceProvider.GetService<IDsmPersonalDebtorReconciler>() ?? _personalDebtorReconciler;
            if (reconciler == null)
            {
                ShortageReconcileStatusMessage = "❌ Shortage reconciler service is unavailable.";
                return;
            }

            var res = await reconciler.ScanAsync();
            if (!res.Success || res.Data == null)
            {
                ShortageReconcileStatusMessage = $"❌ Scan failed: {res.Error}";
                return;
            }

            foreach (var item in res.Data.Items)
            {
                ShortageReconcileItems.Add(item);
            }

            ShortageReconcileSafeCount = res.Data.SafeAutoCount;
            ShortageReconcileManualCount = res.Data.ManualReviewCount;
            ShortageReconcileStatusMessage = $"[DRY-RUN] {res.Data.StatusMessage}";
        }
        catch (Exception ex)
        {
            Log.ForContext<DeveloperMainWindowViewModel>().Error(ex, "ScanShortageReconcileAsync failed");
            ShortageReconcileStatusMessage = $"❌ Scan error: {ex.Message}";
        }
        finally
        {
            IsRunningShortageReconcile = false;
        }
    }

    [RelayCommand]
    public void SelectAllSafeShortageRepairs()
    {
        foreach (var item in ShortageReconcileItems)
        {
            item.IsSelected = item.CanAutoRepair;
        }
        var copy = ShortageReconcileItems.ToList();
        ShortageReconcileItems.Clear();
        foreach (var item in copy) ShortageReconcileItems.Add(item);
    }

    [RelayCommand]
    public void ClearShortageReconcileSelection()
    {
        foreach (var item in ShortageReconcileItems)
        {
            item.IsSelected = false;
        }
        var copy = ShortageReconcileItems.ToList();
        ShortageReconcileItems.Clear();
        foreach (var item in copy) ShortageReconcileItems.Add(item);
    }

    [RelayCommand]
    public async Task ApplyShortageReconcileAsync()
    {
        var selected = ShortageReconcileItems.Where(i => i.CanAutoRepair && i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Select at least one safe auto-fixable shortage issue first.", "Nothing Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Reconcile {selected.Count} Auto Shift Shortage ledger item(s)?\n\n" +
            "• Automatic SQLite backup will be created before changes.\n" +
            "• Stale/excess/duplicate shortage rows are removed with SyncTombstones & ChangeLogs.\n" +
            "• Rows with child repayments are protected and never deleted.",
            "Confirm DSM Shortage Ledger Repair",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsRunningShortageReconcile = true;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var reconciler = scope.ServiceProvider.GetService<IDsmPersonalDebtorReconciler>() ?? _personalDebtorReconciler;
            if (reconciler == null) return;

            var res = await reconciler.ApplyAsync(selected, createBackup: true);
            if (!res.Success || res.Data == null)
            {
                MessageBox.Show($"Shortage reconcile failed:\n{res.Error}", "Repair Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            LastShortageReconcileBackupPath = res.Data.BackupFilePath ?? "";
            ShortageReconcileStatusMessage = $"✅ {res.Data.SummaryMessage}";
            DsmEntryService.RaiseDsmEntryChanged();

            MessageBox.Show(
                $"{res.Data.SummaryMessage}\n\nBackup: {res.Data.BackupFilePath}",
                "DSM Shortage Reconcile Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            await ScanShortageReconcileAsync();
        }
        catch (Exception ex)
        {
            Log.ForContext<DeveloperMainWindowViewModel>().Error(ex, "ApplyShortageReconcileAsync failed");
            MessageBox.Show($"Repair error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsRunningShortageReconcile = false;
        }
    }

    [RelayCommand]
    public async Task ApplySelectedHistoricalRepairsAsync()
    {
        if (_historicalIntegrityService == null) return;

        var selectedVms = _allHistoricalFindings
            .Where(f => f.IsSelected && f.CanSelectForRepair)
            .ToList();

        if (selectedVms.Count == 0)
        {
            MessageBox.Show("Check at least one row to repair first.", "Nothing Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Attach each manually selected row's chosen action/override directly
        foreach (var vm in selectedVms)
        {
            vm.Model.DirectUserOverride = !vm.IsSafeForAutoRepair ? vm.BuildDirectUserOverride() : null;
        }
        var selected = selectedVms.Select(f => f.Model).ToList();

        int autoCount = selectedVms.Count(f => f.IsSafeForAutoRepair);
        int manualCount = selectedVms.Count(f => !f.IsSafeForAutoRepair);

        var previewLines = string.Join("\n", selectedVms.Take(15).Select(vm =>
        {
            var f = vm.Model;
            var tag = vm.IsSafeForAutoRepair ? "[AUTO]" : "[MANUAL]";
            var summary = vm.IsSafeForAutoRepair ? f.ProposedChanges : vm.DirectActionSummary;
            return $"• {tag} Entry #{f.DsmEntryId} | {f.ShiftLabel} | {f.DsmName} | {summary}";
        }));
        if (selected.Count > 15)
            previewLines += $"\n... and {selected.Count - 15} more finding(s).";

        var confirm = MessageBox.Show(
            $"CONFIRM APPLYING {selected.Count} HISTORICAL REPAIR(S)\n" +
            $"({autoCount} Automatic Safe, {manualCount} Manually Verified & Approved):\n\n" +
            $"{previewLines}\n\n" +
            "Safety Guarantees:\n" +
            "• Automatic SQLite backup created BEFORE changes.\n" +
            "• Live state fingerprints revalidated inside atomic transaction (stale approvals rejected).\n" +
            "• TotalCollection, CashDenominations, and ApprovalAudits preserved.\n" +
            "• Sync tombstones and ChangeLogs propagate repairs across computers.\n" +
            "• Immutable JSON audit log will be saved.\n\n" +
            "Proceed with repair?",
            "Confirm Historical DSM Repairs",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsRunningHistoricalScan = true;
        try
        {
            var repairRes = await _historicalIntegrityService.ApplyRepairsAsync(selected, dryRun: false);
            if (!repairRes.Success || repairRes.Data == null)
            {
                MessageBox.Show($"Repair failed (transaction rolled back cleanly):\n{repairRes.Error}", "Repair Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _lastHistoricalRepairResult = repairRes.Data;
            LastHistoricalRepairBackupPath = repairRes.Data.BackupFilePath ?? "";
            LastHistoricalRepairAuditPath = repairRes.Data.AuditLogFilePath ?? "";

            MessageBox.Show(
                $"Applied {repairRes.Data.AppliedCount} repair(s) " +
                $"(Auto: {repairRes.Data.AutomaticAppliedCount}, Manual: {repairRes.Data.ManuallyApprovedAppliedCount}).\n" +
                $"Skipped/Already Repaired: {repairRes.Data.SkippedOrAlreadyRepairedCount}\n" +
                $"Blocked Unapproved: {repairRes.Data.BlockedAmbiguousCount}\n" +
                $"Rejected Stale Approvals: {repairRes.Data.RejectedStaleApprovalCount}\n\n" +
                $"Backup: {repairRes.Data.BackupFilePath}\n" +
                $"Audit Log: {repairRes.Data.AuditLogFilePath}",
                "Historical Repair Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            FuelPro.Core.Services.DsmEntryService.RaiseDsmEntryChanged();
            await RunHistoricalIntegrityScanAsync(useDateFilter: HistoricalScanFromDate.HasValue || HistoricalScanToDate.HasValue);
        }
        catch (Exception ex)
        {
            Log.ForContext<DeveloperMainWindowViewModel>().Error(ex, "ApplySelectedHistoricalRepairsAsync failed");
            MessageBox.Show($"Unexpected error applying repairs: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsRunningHistoricalScan = false;
        }
    }

    [RelayCommand]
    public void ExportHistoricalScanJson()
    {
        if (_lastHistoricalScanResult == null)
        {
            MessageBox.Show("Run a historical integrity scan first before exporting.", "No Scan Result", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON Report (*.json)|*.json",
            FileName = $"PyroSync_Historical_Integrity_{DateTime.Now:yyyyMMdd_HHmmss}.json"
        };
        if (dlg.ShowDialog() != true) return;

        var payload = new
        {
            Scan = _lastHistoricalScanResult,
            LastRepairExecution = _lastHistoricalRepairResult
        };
        var json = System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(dlg.FileName, json);
        HistoricalScanStatusMessage = $"✅ Exported JSON integrity report to {dlg.FileName}";
    }

    [RelayCommand]
    public void ExportHistoricalScanCsv()
    {
        if (_lastHistoricalScanResult == null)
        {
            MessageBox.Show("Run a historical integrity scan first before exporting.", "No Scan Result", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV Report (*.csv)|*.csv",
            FileName = $"PyroSync_Historical_Integrity_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dlg.ShowDialog() != true) return;

        static string Esc(string? s) => "\"" + (s ?? string.Empty).Replace("\"", "\"\"") + "\"";
        var lines = new List<string>
        {
            "FindingId,Date,Shift,DsmName,DsmEntryId,RemoteGuid,PrimaryPump,StoredConnected,Category,Severity,Confidence,SafeForAutoRepair,StoredGrossSales,UnscopedSummaryGross,ExpectedGrossSales,ActualNozzles,ProposedChanges,Reason"
        };
        foreach (var f in _lastHistoricalScanResult.Findings)
        {
            lines.Add(string.Join(",",
                Esc(f.FindingId),
                Esc(f.ShiftDate.ToString("yyyy-MM-dd")),
                Esc(f.ShiftType),
                Esc(f.DsmName),
                f.DsmEntryId,
                Esc(f.RemoteGuid),
                f.PrimaryPumpId,
                Esc(f.StoredConnectedLabel),
                Esc(f.Category.ToString()),
                Esc(f.SeverityLabel),
                Esc(f.ConfidenceLabel),
                f.IsSafeForAutoRepair,
                f.StoredHeaderGrossSales.ToString("F2"),
                f.UnscopedSummaryGrossSales.ToString("F2"),
                f.ExpectedSummaryGrossSales?.ToString("F2") ?? "",
                Esc(f.ActualNozzlesSummary),
                Esc(f.ProposedChanges),
                Esc(f.Reason)));
        }
        File.WriteAllLines(dlg.FileName, lines);
        HistoricalScanStatusMessage = $"✅ Exported CSV integrity report to {dlg.FileName}";
    }

    [RelayCommand]
    public async Task LoadRecentDsmEntriesAsync()
    {
        IsLoadingRecentDsmEntries = true;
        try
        {
            var items = await _resolutionService.GetRecentDsmEntriesAsync(100);
            RecentDsmEntries.Clear();
            foreach (var item in items)
            {
                RecentDsmEntries.Add(item);
            }
            FilterRecentDsmEntries();
        }
        catch (Exception ex)
        {
            Log.ForContext<DeveloperMainWindowViewModel>().Error(ex, "Failed to load recent DSM entries");
        }
        finally
        {
            IsLoadingRecentDsmEntries = false;
        }
    }

    [RelayCommand]
    private async Task FixCorruptedDsmEntryAsync(RecentDsmEntryInspectorDto entry)
    {
        if (entry == null) return;

        var result = await _resolutionService.FixCorruptedDsmEntryAsync(entry.EntryIds);
        if (result.Success)
        {
            MessageBox.Show(result.Data, "Entry Repaired", MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadRecentDsmEntriesAsync();
        }
        else
        {
            MessageBox.Show(result.Error, "Repair Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteAnyDsmEntryAsync(RecentDsmEntryInspectorDto entry)
    {
        if (entry == null) return;

        var confirm = MessageBox.Show(
            $"Are you sure you want to PERMANENTLY DELETE DsmEntry record(s) #{entry.IdDisplay}?\n\n" +
            $"DSM Name: {entry.DsmName}\n" +
            $"Shift Date: {entry.ShiftDate:dd MMM yyyy} (Shift {entry.ShiftType})\n" +
            $"Pump(s): {entry.PumpLabel}\n" +
            $"Origin: {entry.Origin}\n" +
            $"Gross Sales: ₹{entry.GrossSales:N2}\n\n" +
            "⚠️ WARNING: This will delete all connected entries and ALL associated nozzle readings, payments, debit entries, and expenses. This action CANNOT be undone.",
            "Confirm Delete DSM Entry",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteAnyDsmEntryAsync(entry.EntryIds);
        if (result.Success)
        {
            MessageBox.Show(result.Data, "Entry Deleted", MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadRecentDsmEntriesAsync();
            await RunIntegrityScanAsync();
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteAllRecentDsmEntriesAsync()
    {
        if (RecentDsmEntries.Count == 0)
        {
            MessageBox.Show("No DSM entries found to delete.", "Information", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Are you sure you want to PURGE ALL {RecentDsmEntries.Count} DSM entry records and all associated readings, collections, debits, and expenses from the database?\n\n" +
            "⚠️ WARNING: This will permanently wipe all current DSM entries in the local database. Use this after testing or when changing station setups.",
            "Confirm Purge All DSM Entries",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteAllDsmEntriesAsync();
        if (result.Success)
        {
            MessageBox.Show(result.Data, "All Entries Purged", MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadRecentDsmEntriesAsync();
            await RunIntegrityScanAsync();
        }
        else
        {
            MessageBox.Show(result.Error, "Purge Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteDuplicateDsmEntryAsync(DsmEntryDuplicateGroupVm group)
    {
        if (group == null) return;

        if (group.IsAmbiguousConflict)
        {
            MessageBox.Show(
                $"Automatic duplicate deletion is blocked for Shift {group.ShiftId} | Pump {group.PumpId} | DSM {group.DsmName}.\n\n" +
                $"Reason: {group.AmbiguityReason}\n\n" +
                $"Survivor #{group.OriginalEntryId} (Coll: ₹{group.OriginalTotalCollection:N2}, Nozzles: {group.OriginalNozzleCount})\n" +
                $"Candidate #{group.DuplicateEntryId} (Coll: ₹{group.DuplicateTotalCollection:N2}, Nozzles: {group.DuplicateNozzleCount})\n\n" +
                "Please inspect both entries manually before deleting any record.",
                "Manual Review Required",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete duplicate DsmEntry {group.DuplicateEntryId}?\n\n" +
            $"DSM: {group.DsmName}  |  Pump: {group.PumpId}\n" +
            $"Surviving entry: #{group.OriginalEntryId} (Coll: ₹{group.OriginalTotalCollection:N2}, Nozzles: {group.OriginalNozzleCount}, created {group.OriginalCreatedAt:dd MMM yyyy})\n" +
            $"Deleting entry: #{group.DuplicateEntryId} (Coll: ₹{group.DuplicateTotalCollection:N2}, Nozzles: {group.DuplicateNozzleCount}, created {group.DuplicateCreatedAt:dd MMM yyyy})\n\n" +
            "This will permanently delete the duplicate and all its child rows.\n" +
            "The surviving record will not be affected.",
            "Confirm Delete Duplicate",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateDsmEntryAsync(
            group.DuplicateEntryId, group.OriginalEntryId);

        if (result.Success)
        {
            DuplicateDsmGroups.Remove(group);
            IntegrityDsmDuplicates = DuplicateDsmGroups.Count;
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteDuplicateDebitGroupAsync(DebitEntryDuplicateGroupVm group)
    {
        if (group == null) return;

        var ids = group.DuplicateIds;
        var confirm = MessageBox.Show(
            "CONFIRM DUPLICATE DEBIT DELETION:\n\n" +
            $"• Affected DSM Entry: #{group.DsmEntryId}\n" +
            $"• Debtor: {group.DebtorName}\n" +
            $"• Amount: ₹{group.Amount:N2}\n\n" +
            $"CANONICAL RECORD PRESERVED:\n" +
            $"• Debit ID: #{group.OriginalEntryId} (Slip: {group.OriginalSlip ?? "None"}, Created: {group.OriginalCreatedAt})\n\n" +
            $"DUPLICATE RECORDS TO PERMANENTLY DELETE:\n" +
            $"• Duplicate IDs: [{string.Join(", #", ids)}]\n" +
            $"• Duplicate Count: {ids.Count}\n" +
            $"• Duplicate Inflation Removed: ₹{group.DuplicateInflationAmount:N2}\n\n" +
            "Do you want to proceed with permanent deletion?",
            "Confirm Delete Duplicate Debits",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateDebitEntriesAsync(ids);

        if (result.Success)
        {
            DuplicateDebitGroups.Remove(group);
            IntegrityDebitDuplicates = DuplicateDebitGroups.Sum(g => g.DuplicateCount);
            UpdateDebitSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityExpenseDuplicates > 0 || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteDuplicateExpenseGroupAsync(ExpenseDuplicateGroupVm group)
    {
        if (group == null) return;

        var ids = group.DuplicateIds;
        var confirm = MessageBox.Show(
            "CONFIRM DUPLICATE EXPENSE DELETION:\n\n" +
            $"• Affected DSM Entry: #{group.DsmEntryId}\n" +
            $"• Description: {group.Description}\n" +
            $"• Amount: ₹{group.Amount:N2}\n\n" +
            $"CANONICAL RECORD PRESERVED:\n" +
            $"• Expense ID: #{group.OriginalExpenseId} (Original Lineage)\n\n" +
            $"DUPLICATE RECORDS TO PERMANENTLY DELETE:\n" +
            $"• Duplicate IDs: [{string.Join(", #", ids)}]\n" +
            $"• Duplicate Count: {ids.Count}\n" +
            $"• Duplicate Inflation Removed: ₹{group.DuplicateInflationAmount:N2}\n\n" +
            "Do you want to proceed with permanent deletion?",
            "Confirm Delete Duplicate Expenses",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateExpensesAsync(ids);

        if (result.Success)
        {
            DuplicateExpenseGroups.Remove(group);
            IntegrityExpenseDuplicates = DuplicateExpenseGroups.Sum(g => g.DuplicateCount);
            UpdateExpenseSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityExpenseDuplicates > 0 || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteDuplicateRepaymentGroupAsync(RepaymentDuplicateGroupVm group)
    {
        if (group == null) return;

        var ids = group.DuplicateIds;
        var confirm = MessageBox.Show(
            $"Delete {ids.Count} duplicate CreditorRepayment row(s)?\n" +
            $"IDs: [{string.Join(", ", ids)}]\n\n" +
            $"The original repayment (ID {group.OriginalRepaymentId}) will be kept.",
            "Confirm Delete Duplicates",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateRepaymentsAsync(ids);

        if (result.Success)
        {
            DuplicateRepaymentGroups.Remove(group);
            IntegrityRepaymentDuplicates = DuplicateRepaymentGroups.Sum(g => g.DuplicateCount);
            UpdateRepaymentSelectionState();
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedDsmEntriesAsync()
    {
        var selected = DuplicateDsmGroups.Where(g => g.IsSelected).ToList();
        if (selected.Count == 0) return;

        var ambiguous = selected.Where(g => g.IsAmbiguousConflict).ToList();
        if (ambiguous.Count > 0)
        {
            MessageBox.Show(
                $"{ambiguous.Count} selected group(s) are flagged for manual review (both records hold collections/audits or distinct readings).\n\n" +
                $"First conflict: {ambiguous[0].BusinessKey} — {ambiguous[0].AmbiguityReason}\n\n" +
                "Deselect ambiguous groups or resolve them manually.",
                "Manual Review Required",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete {selected.Count} selected duplicate DsmEntry record(s)?\n\n" +
            "This will permanently delete all selected duplicates and their child rows.\n" +
            "The original surviving records will not be affected.",
            "Confirm Delete Selected Duplicates",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var pairs = selected.Select(g => (g.DuplicateEntryId, g.OriginalEntryId));
        var result = await _resolutionService.DeleteMultipleDuplicateDsmEntriesAsync(pairs);

        if (result.Success)
        {
            foreach (var item in selected)
                DuplicateDsmGroups.Remove(item);

            IntegrityDsmDuplicates = DuplicateDsmGroups.Count;
            UpdateDsmSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteAllDsmEntriesAsync()
    {
        if (DuplicateDsmGroups.Count == 0) return;

        if (DuplicateDsmGroups.Any(g => g.IsAmbiguousConflict))
        {
            var safeGroups = DuplicateDsmGroups.Where(g => !g.IsAmbiguousConflict).ToList();
            if (safeGroups.Count == 0)
            {
                MessageBox.Show(
                    "All detected DSM duplicate groups require manual review because both records hold significant data or audit links. Automatic batch deletion is blocked.",
                    "Manual Review Required",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var confirmSafe = MessageBox.Show(
                $"{DuplicateDsmGroups.Count - safeGroups.Count} ambiguous group(s) will be skipped for safety.\n\n" +
                $"Delete only the {safeGroups.Count} verified safe duplicate DsmEntry record(s)?",
                "Confirm Safe Duplicate Deletion",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirmSafe != MessageBoxResult.Yes) return;

            var safePairs = safeGroups.Select(g => (g.DuplicateEntryId, g.OriginalEntryId)).ToList();
            var safeResult = await _resolutionService.DeleteMultipleDuplicateDsmEntriesAsync(safePairs);
            if (safeResult.Success)
            {
                foreach (var item in safeGroups)
                    DuplicateDsmGroups.Remove(item);
                IntegrityDsmDuplicates = DuplicateDsmGroups.Count;
                UpdateDsmSelectionState();
                IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                    || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
                IntegrityScanMessage = $"✅ {safeResult.Data}";
            }
            else
            {
                MessageBox.Show(safeResult.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete ALL {DuplicateDsmGroups.Count} duplicate DsmEntry record(s)?\n\n" +
            "This will permanently delete ALL duplicate DsmEntries and their child rows.\n" +
            "The original surviving records will not be affected.",
            "Confirm Delete ALL Duplicate DsmEntries",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var pairs = DuplicateDsmGroups.Select(g => (g.DuplicateEntryId, g.OriginalEntryId)).ToList();
        var result = await _resolutionService.DeleteMultipleDuplicateDsmEntriesAsync(pairs);

        if (result.Success)
        {
            DuplicateDsmGroups.Clear();
            IntegrityDsmDuplicates = 0;
            UpdateDsmSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedDebitGroupsAsync()
    {
        var selected = DuplicateDebitGroups.Where(g => g.IsSelected).ToList();
        if (selected.Count == 0) return;

        var allSelectedIds = selected.SelectMany(g => g.DuplicateIds).ToList();
        double totalInflation = selected.Sum(g => g.DuplicateInflationAmount);
        var affectedDsm = string.Join(", ", selected.Select(g => $"#{g.DsmEntryId}").Distinct());

        var confirm = MessageBox.Show(
            "CONFIRM BATCH DUPLICATE DEBIT DELETION:\n\n" +
            $"• Affected DSM Entries: {affectedDsm}\n" +
            $"• Selected Groups: {selected.Count}\n" +
            $"• Duplicate Records to Delete: {allSelectedIds.Count} (IDs: [{string.Join(", ", allSelectedIds)}])\n" +
            $"• Total Duplicate Inflation Removed: ₹{totalInflation:N2}\n\n" +
            "The original canonical debit records will be preserved.\n" +
            "Do you want to proceed with permanent deletion?",
            "Confirm Delete Selected Duplicate Debits",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateDebitEntriesAsync(allSelectedIds);

        if (result.Success)
        {
            foreach (var item in selected)
                DuplicateDebitGroups.Remove(item);

            IntegrityDebitDuplicates = DuplicateDebitGroups.Sum(g => g.DuplicateCount);
            UpdateDebitSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityExpenseDuplicates > 0 || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteAllDebitGroupsAsync()
    {
        if (DuplicateDebitGroups.Count == 0) return;

        var allIds = DuplicateDebitGroups.SelectMany(g => g.DuplicateIds).ToList();
        double totalInflation = DuplicateDebitGroups.Sum(g => g.DuplicateInflationAmount);
        var affectedDsm = string.Join(", ", DuplicateDebitGroups.Select(g => $"#{g.DsmEntryId}").Distinct());

        var confirm = MessageBox.Show(
            "CONFIRM ALL DUPLICATE DEBIT DELETION:\n\n" +
            $"• Affected DSM Entries: {affectedDsm}\n" +
            $"• Total Groups: {DuplicateDebitGroups.Count}\n" +
            $"• Duplicate Records to Delete: {allIds.Count} (IDs: [{string.Join(", ", allIds)}])\n" +
            $"• Total Duplicate Inflation Removed: ₹{totalInflation:N2}\n\n" +
            "The original canonical debit records will be preserved.\n" +
            "Do you want to proceed with permanent deletion?",
            "Confirm Delete ALL Duplicate Debits",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateDebitEntriesAsync(allIds);

        if (result.Success)
        {
            DuplicateDebitGroups.Clear();
            IntegrityDebitDuplicates = 0;
            UpdateDebitSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityExpenseDuplicates > 0 || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedExpenseGroupsAsync()
    {
        var selected = DuplicateExpenseGroups.Where(g => g.IsSelected).ToList();
        if (selected.Count == 0) return;

        var allSelectedIds = selected.SelectMany(g => g.DuplicateIds).ToList();
        double totalInflation = selected.Sum(g => g.DuplicateInflationAmount);
        var affectedDsm = string.Join(", ", selected.Select(g => $"#{g.DsmEntryId}").Distinct());

        var confirm = MessageBox.Show(
            "CONFIRM BATCH DUPLICATE EXPENSE DELETION:\n\n" +
            $"• Affected DSM Entries: {affectedDsm}\n" +
            $"• Selected Groups: {selected.Count}\n" +
            $"• Duplicate Records to Delete: {allSelectedIds.Count} (IDs: [{string.Join(", ", allSelectedIds)}])\n" +
            $"• Total Duplicate Inflation Removed: ₹{totalInflation:N2}\n\n" +
            "The original canonical expense records will be preserved.\n" +
            "Do you want to proceed with permanent deletion?",
            "Confirm Delete Selected Duplicate Expenses",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateExpensesAsync(allSelectedIds);

        if (result.Success)
        {
            foreach (var item in selected)
                DuplicateExpenseGroups.Remove(item);

            IntegrityExpenseDuplicates = DuplicateExpenseGroups.Sum(g => g.DuplicateCount);
            UpdateExpenseSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityExpenseDuplicates > 0 || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteAllExpenseGroupsAsync()
    {
        if (DuplicateExpenseGroups.Count == 0) return;

        var allIds = DuplicateExpenseGroups.SelectMany(g => g.DuplicateIds).ToList();
        double totalInflation = DuplicateExpenseGroups.Sum(g => g.DuplicateInflationAmount);
        var affectedDsm = string.Join(", ", DuplicateExpenseGroups.Select(g => $"#{g.DsmEntryId}").Distinct());

        var confirm = MessageBox.Show(
            "CONFIRM ALL DUPLICATE EXPENSE DELETION:\n\n" +
            $"• Affected DSM Entries: {affectedDsm}\n" +
            $"• Total Groups: {DuplicateExpenseGroups.Count}\n" +
            $"• Duplicate Records to Delete: {allIds.Count} (IDs: [{string.Join(", ", allIds)}])\n" +
            $"• Total Duplicate Inflation Removed: ₹{totalInflation:N2}\n\n" +
            "The original canonical expense records will be preserved.\n" +
            "Do you want to proceed with permanent deletion?",
            "Confirm Delete ALL Duplicate Expenses",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateExpensesAsync(allIds);

        if (result.Success)
        {
            DuplicateExpenseGroups.Clear();
            IntegrityExpenseDuplicates = 0;
            UpdateExpenseSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityExpenseDuplicates > 0 || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedRepaymentGroupsAsync()
    {
        var selected = DuplicateRepaymentGroups.Where(g => g.IsSelected).ToList();
        if (selected.Count == 0) return;

        var allSelectedIds = selected.SelectMany(g => g.DuplicateIds).ToList();
        var confirm = MessageBox.Show(
            $"Delete {allSelectedIds.Count} duplicate CreditorRepayment row(s) across {selected.Count} selected group(s)?\n\n" +
            "The original repayment records will be preserved.",
            "Confirm Delete Selected Duplicate Repayments",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateRepaymentsAsync(allSelectedIds);

        if (result.Success)
        {
            foreach (var item in selected)
                DuplicateRepaymentGroups.Remove(item);

            IntegrityRepaymentDuplicates = DuplicateRepaymentGroups.Sum(g => g.DuplicateCount);
            UpdateRepaymentSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteAllRepaymentGroupsAsync()
    {
        if (DuplicateRepaymentGroups.Count == 0) return;

        var allIds = DuplicateRepaymentGroups.SelectMany(g => g.DuplicateIds).ToList();
        var confirm = MessageBox.Show(
            $"Delete ALL {allIds.Count} duplicate CreditorRepayment row(s) across all {DuplicateRepaymentGroups.Count} group(s)?\n\n" +
            "The original repayment records will be preserved.",
            "Confirm Delete ALL Duplicate Repayments",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteDuplicateRepaymentsAsync(allIds);

        if (result.Success)
        {
            DuplicateRepaymentGroups.Clear();
            IntegrityRepaymentDuplicates = 0;
            UpdateRepaymentSelectionState();
            IntegrityHasIssues = IntegrityDsmDuplicates > 0 || IntegrityDebitDuplicates > 0
                || IntegrityRepaymentDuplicates > 0 || IntegrityOrphans > 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteAllOrphansAsync()
    {
        if (OrphanRecords.Count == 0) return;

        var confirm = MessageBox.Show(
            $"Delete all {OrphanRecords.Count} orphan child records?\n\n" +
            "These are rows whose parent DsmEntry no longer exists.\n" +
            "They are not visible in any report and are safe to remove.",
            "Confirm Delete Orphans",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await _resolutionService.DeleteOrphanRecordsAsync(OrphanRecords.ToList());

        if (result.Success)
        {
            OrphanRecords.Clear();
            IntegrityOrphans = 0;
            IntegrityScanMessage = $"✅ {result.Data}";
        }
        else
        {
            MessageBox.Show(result.Error, "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

// ─── View-Model wrappers for the Data Integrity DataGrids ─────────────────────

public partial class DsmEntryDuplicateGroupVm : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    public Action? SelectionChangedAction { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        SelectionChangedAction?.Invoke();
    }

    public int OriginalEntryId { get; set; }
    public int DuplicateEntryId { get; set; }
    public string DsmName { get; set; } = string.Empty;
    public int PumpId { get; set; }
    public int ShiftId { get; set; }
    public DateTime OriginalCreatedAt { get; set; }
    public DateTime DuplicateCreatedAt { get; set; }
    public int OriginalNozzleCount { get; set; }
    public decimal OriginalTotalCollection { get; set; }
    public bool OriginalHasPayment { get; set; }
    public int DuplicateNozzleCount { get; set; }
    public int DuplicateDebitCount { get; set; }
    public decimal DuplicateTotalCollection { get; set; }
    public bool DuplicateHasPayment { get; set; }
    public bool IsAmbiguousConflict { get; set; }
    public string AmbiguityReason { get; set; } = string.Empty;
    public string SafetyStatus => IsAmbiguousConflict ? $"Review: {AmbiguityReason}" : "Safe (complete survivor)";
    public string BusinessKey => $"Shift {ShiftId} | DSM: {DsmName} | Pump: {PumpId}";

    public static DsmEntryDuplicateGroupVm FromModel(DsmEntryDuplicateGroup g)
    {
        var dup = g.DuplicateRecords.First();
        return new DsmEntryDuplicateGroupVm
        {
            OriginalEntryId = g.OriginalRecord.DsmEntryId,
            DuplicateEntryId = dup.DsmEntryId,
            DsmName = g.OriginalRecord.DsmName ?? string.Empty,
            PumpId = g.OriginalRecord.PumpId,
            ShiftId = g.OriginalRecord.ShiftId,
            OriginalCreatedAt = g.OriginalRecord.CreatedAt,
            DuplicateCreatedAt = dup.CreatedAt,
            OriginalNozzleCount = g.OriginalNozzleCount,
            OriginalTotalCollection = g.OriginalTotalCollection,
            OriginalHasPayment = g.OriginalHasNonEmptyPayment,
            DuplicateNozzleCount = dup.NozzleReadings?.Count ?? 0,
            DuplicateDebitCount = dup.DebitEntries?.Count ?? 0,
            DuplicateTotalCollection = g.DuplicateTotalCollection,
            DuplicateHasPayment = g.DuplicateHasNonEmptyPayment,
            IsAmbiguousConflict = g.IsAmbiguousConflict,
            AmbiguityReason = g.AmbiguityReason
        };
    }
}

public partial class DebitEntryDuplicateGroupVm : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    public Action? SelectionChangedAction { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        SelectionChangedAction?.Invoke();
    }

    public int OriginalEntryId { get; set; }
    public List<int> DuplicateIds { get; set; } = new();
    public int DuplicateCount => DuplicateIds.Count;
    public string DebtorName { get; set; } = string.Empty;
    public double Amount { get; set; }
    public int DsmEntryId { get; set; }
    public string? OriginalSlip { get; set; }
    public string OriginalCreatedAt { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public double DuplicateInflationAmount => Amount * DuplicateCount;

    public static DebitEntryDuplicateGroupVm FromModel(DebitEntryDuplicateGroup g)
    {
        return new DebitEntryDuplicateGroupVm
        {
            OriginalEntryId = g.OriginalRecord.DebitId,
            DuplicateIds = g.DuplicateRecords.Select(d => d.DebitId).ToList(),
            DebtorName = g.OriginalRecord.DebtorName ?? string.Empty,
            Amount = g.OriginalRecord.Amount,
            DsmEntryId = g.OriginalRecord.DsmEntryId,
            OriginalSlip = g.OriginalRecord.SlipNumber,
            OriginalCreatedAt = g.OriginalRecord.CreatedAt.ToString("dd-MM-yyyy HH:mm:ss"),
            Reason = g.Reason
        };
    }
}

public partial class ExpenseDuplicateGroupVm : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    public Action? SelectionChangedAction { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        SelectionChangedAction?.Invoke();
    }

    public int OriginalExpenseId { get; set; }
    public List<int> DuplicateIds { get; set; } = new();
    public int DuplicateCount => DuplicateIds.Count;
    public string Description { get; set; } = string.Empty;
    public double Amount { get; set; }
    public int DsmEntryId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public double DuplicateInflationAmount => Amount * DuplicateCount;

    public static ExpenseDuplicateGroupVm FromModel(ExpenseDuplicateGroup g)
    {
        return new ExpenseDuplicateGroupVm
        {
            OriginalExpenseId = g.OriginalRecord.ExpenseId,
            DuplicateIds = g.DuplicateRecords.Select(e => e.ExpenseId).ToList(),
            Description = g.OriginalRecord.Description ?? string.Empty,
            Amount = g.OriginalRecord.Amount,
            DsmEntryId = g.OriginalRecord.DsmEntryId ?? 0,
            Reason = g.Reason
        };
    }
}

public partial class RepaymentDuplicateGroupVm : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    public Action? SelectionChangedAction { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        SelectionChangedAction?.Invoke();
    }

    public int OriginalRepaymentId { get; set; }
    public List<int> DuplicateIds { get; set; } = new();
    public int DuplicateCount => DuplicateIds.Count;
    public string CreditorName { get; set; } = string.Empty;
    public double Amount { get; set; }
    public DateTime RepaymentDate { get; set; }
    public string PaymentMode { get; set; } = string.Empty;

    public static RepaymentDuplicateGroupVm FromModel(RepaymentDuplicateGroup g)
    {
        return new RepaymentDuplicateGroupVm
        {
            OriginalRepaymentId = g.OriginalRecord.CreditorRepaymentId,
            DuplicateIds = g.DuplicateRecords.Select(r => r.CreditorRepaymentId).ToList(),
            CreditorName = g.OriginalRecord.CreditorName ?? string.Empty,
            Amount = g.OriginalRecord.Amount,
            RepaymentDate = g.OriginalRecord.RepaymentDate,
            PaymentMode = g.OriginalRecord.PaymentMode ?? string.Empty
        };
    }
}

public class TableCountDto
{
    public string TableName { get; set; } = "";
    public int Count { get; set; }
}

public partial class NozzleItemVm : ObservableObject
{
    public int PumpMappingId { get; set; }
    [ObservableProperty] private int _nozzleNumber;

    private string _fuelType = "MS-I";
    public string FuelType
    {
        get => _fuelType;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (SetProperty(ref _fuelType, value))
            {
                OnFuelTypeChangedCallback?.Invoke(this, value);
            }
        }
    }

    private string _tankName = "";
    public string TankName
    {
        get => _tankName;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (SetProperty(ref _tankName, value))
            {
                OnTankNameChangedCallback?.Invoke(this, value);
            }
        }
    }

    public Action<NozzleItemVm, string>? OnTankNameChangedCallback { get; set; }
    public Action<NozzleItemVm, string>? OnFuelTypeChangedCallback { get; set; }
}

public partial class PumpCardVm : ObservableObject
{
    [ObservableProperty] private int _pumpId;
    public ObservableCollection<NozzleItemVm> Nozzles { get; } = new();
}

public partial class PumpCandidateVm : ObservableObject
{
    [ObservableProperty] private int _pumpId;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private string _disabledReason = string.Empty;

    public Action? OnSelectionChangedCallback { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        OnSelectionChangedCallback?.Invoke();
    }
}

public partial class PumpConnectionGroupVm : ObservableObject
{
    [ObservableProperty] private int _groupId = 1;
    [ObservableProperty] private string _groupName = "Group 1";
    [ObservableProperty] private int _primaryPumpId = 1;
    [ObservableProperty] private string _validationMessage = string.Empty;
    [ObservableProperty] private bool _hasError;

    public ObservableCollection<int> AvailablePrimaryPumps { get; } = new();
    public ObservableCollection<PumpCandidateVm> CandidateSlaves { get; } = new();

    public Action? OnGroupChangedCallback { get; set; }

    partial void OnPrimaryPumpIdChanged(int value)
    {
        OnGroupChangedCallback?.Invoke();
    }

    public List<int> GetSelectedConnectedPumpIds()
    {
        return CandidateSlaves
            .Where(c => c.IsSelected && c.PumpId != PrimaryPumpId)
            .Select(c => c.PumpId)
            .ToList();
    }
}

public partial class DeveloperMainWindowViewModel
{
    private static readonly bool MainWindowViewModelIsTestHost = AppDomain.CurrentDomain.GetAssemblies()
        .Any(a => string.Equals(a.GetName().Name, "FuelPro.Tests", StringComparison.OrdinalIgnoreCase));

    // ───────────────────────────────────────────────
    // TAB 5: CLIENT FEATURES & PAGE ACCESS
    // ───────────────────────────────────────────────

    partial void OnSelectedFeatureRoleFilterChanged(string value)
    {
        FilterFeatures();
    }

    partial void OnFeatureSearchTextChanged(string value)
    {
        FilterFeatures();
    }

    [RelayCommand]
    public async Task LoadFeaturesAsync()
    {
        FeatureStatusMessage = "⏳ Loading feature settings...";
        try
        {
            var features = await _featureToggleService.GetAllFeaturesAsync();
            var canonicalDefaults = AppFeatureSetting.GetCanonicalDefaults();
            foreach (var requiredKey in new[] { "Operations_AllowManagerEditOpeningReadings", "UnifiedDsmEntryEnabled", "Reconciliation_IncludeDebtorRepayment" })
            {
                var canonicalFeature = canonicalDefaults
                    .FirstOrDefault(f => string.Equals(f.FeatureKey, requiredKey, StringComparison.OrdinalIgnoreCase));
                if (canonicalFeature != null
                    && !features.Any(f => string.Equals(f.FeatureKey, canonicalFeature.FeatureKey, StringComparison.OrdinalIgnoreCase)))
                {
                    features.Add(canonicalFeature);
                }
            }
            features = features
                .OrderBy(f => f.TargetRole)
                .ThenBy(f => f.Category)
                .ThenBy(f => f.DisplayOrder)
                .ToList();
            void UpdateUi()
            {
                FeatureSettings.Clear();
                foreach (var f in features)
                {
                    FeatureSettings.Add(f);
                }
                FilterFeatures();
                if (features.Count > 0)
                {
                    FeatureStatusMessage = $"✅ Loaded {features.Count} feature settings.";
                }
                else
                {
                    FeatureStatusMessage = "⚠️ No feature settings found in database.";
                }
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (!MainWindowViewModelIsTestHost && dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.Invoke(UpdateUi);
            }
            else
            {
                UpdateUi();
            }
        }
        catch (Exception ex)
        {
            FeatureStatusMessage = $"❌ Failed to load features: {ex.Message}";
        }
    }

    private void FilterFeatures()
    {
        void UpdateFilter()
        {
            FilteredFeatureSettings.Clear();
            var filter = SelectedFeatureRoleFilter;
            var query = FeatureSettings.AsEnumerable();

            if (!string.Equals(filter, "All", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(f => string.Equals(f.TargetRole, filter, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(FeatureSearchText))
            {
                var search = FeatureSearchText.Trim();
                query = query.Where(f =>
                    (!string.IsNullOrEmpty(f.FeatureKey) && f.FeatureKey.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(f.DisplayName) && f.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(f.Category) && f.Category.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(f.Description) && f.Description.Contains(search, StringComparison.OrdinalIgnoreCase)));
            }

            foreach (var item in query)
            {
                FilteredFeatureSettings.Add(item);
            }
        }

        var filterDispatcher = System.Windows.Application.Current?.Dispatcher;
        if (!MainWindowViewModelIsTestHost && filterDispatcher != null && !filterDispatcher.CheckAccess())
        {
            filterDispatcher.Invoke(UpdateFilter);
        }
        else
        {
            UpdateFilter();
        }
    }

    [RelayCommand]
    public async Task SaveFeaturesAsync()
    {
        FeatureStatusMessage = "⏳ Saving feature settings...";
        try
        {
            // Core Dependency Guardrail: Ensure essential operations features remain enabled to prevent logical breakage
            var dsmEntryFeature = FeatureSettings.FirstOrDefault(f => f.FeatureKey == "Admin_DsmEntry");
            if (dsmEntryFeature != null && !dsmEntryFeature.IsEnabled)
            {
                dsmEntryFeature.IsEnabled = true;
                MessageBox.Show("DSM Entry is a core operational module and must remain enabled to capture pump sales.", "Core Protection", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            var finalCalcFeature = FeatureSettings.FirstOrDefault(f => f.FeatureKey == "Admin_FinalCalculation");
            if (finalCalcFeature != null && !finalCalcFeature.IsEnabled)
            {
                finalCalcFeature.IsEnabled = true;
                MessageBox.Show("Final Calculation is a core module required to reconcile shifts and calculate day sales.", "Core Protection", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            var unifiedFeature = FeatureSettings.FirstOrDefault(f => string.Equals(f.FeatureKey, "UnifiedDsmEntryEnabled", StringComparison.OrdinalIgnoreCase));
            if (unifiedFeature != null)
            {
                if (unifiedFeature.IsEnabled)
                {
                    var effectiveStationId = StationId;
                    if (string.IsNullOrWhiteSpace(effectiveStationId) && _syncConfigService != null)
                    {
                        try
                        {
                            var syncSettings = await _syncConfigService.GetSettingsAsync();
                            effectiveStationId = syncSettings.StationId;
                        }
                        catch { }
                    }
                    unifiedFeature.ConfigurationJson = !string.IsNullOrWhiteSpace(effectiveStationId)
                        ? System.Text.Json.JsonSerializer.Serialize(new { scopedStationId = effectiveStationId.Trim() })
                        : null;
                }
                else
                {
                    unifiedFeature.ConfigurationJson = null;
                }
            }

            var success = await _featureToggleService.SaveFeaturesAsync(FeatureSettings);
            if (success)
            {
                bool isOnlineNow = _syncEngine?.CurrentStatus.IsConnected == true;
                FeatureStatusMessage = isOnlineNow
                    ? "✅ Feature matrix saved & applied! Syncing with cloud..."
                    : "✅ Feature matrix saved locally (offline — applied immediately, will sync when online).";
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _syncEngine.ForceSyncAsync();
                        var (pushOk, pushMsg) = await _syncEngine.PushStationSnapshotToCloudAsync(StationId);
                        if (!pushOk)
                        {
                            Log.Warning("Background feature cloud push did not succeed for station {StationId}: {Message}", StationId, pushMsg);
                        }
                    }
                    catch (Exception bgEx)
                    {
                        Log.Warning(bgEx, "Background feature sync failed for station {StationId}", StationId);
                    }
                });
                if (!string.Equals(Environment.GetEnvironmentVariable("FUELPRO_ENV"), "TEST", StringComparison.OrdinalIgnoreCase))
                {
                    System.Windows.MessageBox.Show(
                        isOnlineNow
                            ? "Client feature configuration saved successfully!\nAdmin and Owner interfaces will now reflect these settings."
                            : "Client feature configuration saved locally and applied immediately.\nChanges will automatically sync to Supabase once online.",
                        "Features Saved", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            else
            {
                FeatureStatusMessage = "❌ Failed to save feature settings.";
            }
        }
        catch (Exception ex)
        {
            FeatureStatusMessage = $"❌ Save error: {ex.Message}";
        }
    }

    [RelayCommand]
    public void ApplyClientPreset(string presetName)
    {
        if (FeatureSettings.Count == 0)
        {
            FeatureStatusMessage = "⚠️ No feature settings loaded to apply preset.";
            return;
        }

        if (presetName == "CurrentClient")
        {
            // Current client requirements:
            // Daily sales, fuel/oil sales, debtor management, DSM salary, collections.
            // Disable AGS Import, Profit & Loss, Mismatch Ledger if not needed.
            foreach (var f in FeatureSettings)
            {
                if (f.FeatureKey == "Admin_AgsImport" || f.FeatureKey == "Owner_ProfitLoss" || f.FeatureKey == "Owner_MismatchLedger")
                {
                    f.IsEnabled = false;
                }
                else if (f.FeatureKey == "Collection_UseMorningNight")
                {
                    f.IsEnabled = false; // No morning/night split
                }
                else if (string.Equals(f.FeatureKey, "UnifiedDsmEntryEnabled", StringComparison.OrdinalIgnoreCase))
                {
                    f.IsEnabled = false; // Station-specific; never auto-enable via preset
                    f.ConfigurationJson = null;
                }
                else if (string.Equals(f.FeatureKey, "Reconciliation_IncludeDebtorRepayment", StringComparison.OrdinalIgnoreCase))
                {
                    f.IsEnabled = false; // Independent reconciliation option; never auto-enable via preset
                }
                else
                {
                    f.IsEnabled = true;
                }
            }
            FeatureStatusMessage = "Applied 'Current Client' configuration preset. Click 'Save All Features' to persist.";
        }
        else if (presetName == "Full")
        {
            foreach (var f in FeatureSettings)
            {
                if (string.Equals(f.FeatureKey, "UnifiedDsmEntryEnabled", StringComparison.OrdinalIgnoreCase))
                {
                    f.IsEnabled = false; // Station-specific; must be explicitly enabled per station
                    f.ConfigurationJson = null;
                    continue;
                }
                if (string.Equals(f.FeatureKey, "Reconciliation_IncludeDebtorRepayment", StringComparison.OrdinalIgnoreCase))
                {
                    f.IsEnabled = false; // Independent reconciliation option; never auto-enable via preset
                    continue;
                }
                f.IsEnabled = true;
            }
            FeatureStatusMessage = "Applied 'All Features Enabled' preset. Click 'Save All Features' to persist.";
        }
        FilterFeatures();
    }

    // ───────────────────────────────────────────────
    // TAB 6: STATION LAYOUT & COLLECTIONS MASTER
    // ───────────────────────────────────────────────

    [RelayCommand]
    public async Task LoadStationAndCollectionsAsync()
    {
        StationStatusMessage = "⏳ Loading station layout...";
        CollectionStatusMessage = "⏳ Loading collection types...";
        try
        {
            // Load Tanks
            var tanks = await _stationConfigService.GetAllTanksAsync();
            ConfiguredTanks.Clear();
            foreach (var t in tanks)
            {
                ConfiguredTanks.Add(t);
            }
            RefreshAvailableTankNames();

            // Load Products
            var products = await _stationConfigService.GetAllProductsAsync();
            ConfiguredProducts.Clear();
            foreach (var p in products)
            {
                ConfiguredProducts.Add(p);
            }

            // Load Pump Mappings
            var mappings = await _stationConfigService.GetAllPumpMappingsAsync();
            ConfiguredPumps.Clear();

            var grouped = mappings
                .GroupBy(m => m.PumpId)
                .OrderBy(g => g.Key);

            foreach (var g in grouped)
            {
                var pumpVm = new PumpCardVm { PumpId = g.Key };
                foreach (var nozzle in g.OrderBy(n => n.NozzleNumber))
                {
                    var nozzleVm = new NozzleItemVm
                    {
                        PumpMappingId = nozzle.PumpMappingId,
                        NozzleNumber = nozzle.NozzleNumber,
                        FuelType = nozzle.FuelType,
                        TankName = string.IsNullOrWhiteSpace(nozzle.TankName) ? (AvailableTankNames.FirstOrDefault() ?? "Tank 1") : nozzle.TankName,
                        OnTankNameChangedCallback = HandleNozzleTankChanged,
                        OnFuelTypeChangedCallback = HandleNozzleFuelTypeChanged
                    };
                    pumpVm.Nozzles.Add(nozzleVm);
                }
                ConfiguredPumps.Add(pumpVm);
            }

            // Load Collection Types
            var collectionTypes = await _collectionTypeService.GetAllCollectionTypesAsync();
            ConfiguredCollectionTypes.Clear();
            foreach (var c in collectionTypes)
            {
                ConfiguredCollectionTypes.Add(c);
            }

            // Load Saved Presets
            _isLoadingPresetInternal = true;
            try
            {
                await LoadAllPresetsAsync();
            }
            finally
            {
                _isLoadingPresetInternal = false;
            }

            // Load Shift Cycle Setting
            bool useMorningNight = _featureToggleService.IsFeatureEnabled("Collection_UseMorningNight", false);
            SelectedShiftCycleOption = useMorningNight 
                ? "3_SLOT_SPLIT (Overnight Midnight Split: Morning, Day, Night)" 
                : "2_SHIFT (Standard Date-to-Date: Shift A & Shift B)";

            RefreshAvailableFuelTypes();

            _isLoadingPresetInternal = true;
            SelectedPreset = null;
            _isLoadingPresetInternal = false;

            StationStatusMessage = $"✅ Loaded {ConfiguredPumps.Count} pumps, {ConfiguredTanks.Count} tanks.";
            CollectionStatusMessage = $"✅ Loaded {ConfiguredCollectionTypes.Count} collection types.";
            ShiftCycleStatusMessage = $"Current cycle: {(useMorningNight ? "3-Slot Split" : "Standard 2-Shift")}";

            // Load Dynamic Pump Connection Rules
            await LoadPumpConnectionConfigurationAsync();
        }
        catch (Exception ex)
        {
            StationStatusMessage = $"❌ Load error: {ex.Message}";
            CollectionStatusMessage = $"❌ Load error: {ex.Message}";
        }
    }

    public void RefreshAvailableFuelTypes()
    {
        // STRICTLY from Configured Storage Tanks only (excluding all lubricants, DEF, oils, etc.)
        var targetTypes = ConfiguredTanks
            .Select(t => t.FuelType?.Trim())
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f)
            .ToList();

        if (targetTypes.Count == 0)
        {
            targetTypes = new List<string> { "MS-I", "HSD", "MS-II", "CNG" };
        }

        // In-place synchronization to prevent WPF ComboBoxes from clearing selections
        for (int i = AvailableFuelTypes.Count - 1; i >= 0; i--)
        {
            if (!targetTypes.Contains(AvailableFuelTypes[i], StringComparer.OrdinalIgnoreCase))
            {
                AvailableFuelTypes.RemoveAt(i);
            }
        }

        foreach (var t in targetTypes)
        {
            if (!AvailableFuelTypes.Contains(t, StringComparer.OrdinalIgnoreCase))
            {
                AvailableFuelTypes.Add(t);
            }
        }
    }

    private void RefreshAvailableTankNames()
    {
        var targetTanks = ConfiguredTanks
            .Select(t => t.TankName?.Trim())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targetTanks.Count == 0)
        {
            targetTanks = new List<string> { "MS - 20KL", "HSD - 20KL", "HSD - 20KL II", "CNG Line" };
        }

        for (int i = AvailableTankNames.Count - 1; i >= 0; i--)
        {
            if (!targetTanks.Contains(AvailableTankNames[i], StringComparer.OrdinalIgnoreCase))
            {
                AvailableTankNames.RemoveAt(i);
            }
        }

        foreach (var t in targetTanks)
        {
            if (!AvailableTankNames.Contains(t, StringComparer.OrdinalIgnoreCase))
            {
                AvailableTankNames.Add(t);
            }
        }

        RefreshAvailableFuelTypes();
    }

    private void HandleNozzleTankChanged(NozzleItemVm nozzle, string tankName)
    {
        if (nozzle == null || string.IsNullOrWhiteSpace(tankName)) return;
        var tankMatch = ConfiguredTanks.FirstOrDefault(t => string.Equals(t.TankName, tankName, StringComparison.OrdinalIgnoreCase));
        if (tankMatch != null && !string.IsNullOrWhiteSpace(tankMatch.FuelType))
        {
            if (!string.Equals(nozzle.FuelType, tankMatch.FuelType, StringComparison.OrdinalIgnoreCase))
            {
                nozzle.FuelType = tankMatch.FuelType;
            }
        }
    }

    private void HandleNozzleFuelTypeChanged(NozzleItemVm nozzle, string fuelType)
    {
        if (nozzle == null || string.IsNullOrWhiteSpace(fuelType)) return;
        var currentTank = ConfiguredTanks.FirstOrDefault(t => string.Equals(t.TankName, nozzle.TankName, StringComparison.OrdinalIgnoreCase));
        if (currentTank != null && string.Equals(currentTank.FuelType, fuelType, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var matchingTank = ConfiguredTanks.FirstOrDefault(t => string.Equals(t.FuelType, fuelType, StringComparison.OrdinalIgnoreCase));
        if (matchingTank != null)
        {
            nozzle.TankName = matchingTank.TankName;
        }
    }

    [RelayCommand]
    public void AddPump()
    {
        var nextPumpId = ConfiguredPumps.Select(p => p.PumpId).DefaultIfEmpty(0).Max() + 1;
        var newPump = new PumpCardVm { PumpId = nextPumpId };
        
        var nextNozzle = ConfiguredPumps.SelectMany(p => p.Nozzles).Select(n => n.NozzleNumber).DefaultIfEmpty(0).Max() + 1;
        var defaultTank = AvailableTankNames.FirstOrDefault() ?? (ConfiguredTanks.FirstOrDefault()?.TankName ?? "Tank 1");
        var defaultFuel = ConfiguredTanks.FirstOrDefault(t => t.TankName == defaultTank)?.FuelType ?? (AvailableFuelTypes.FirstOrDefault() ?? "HSD");

        newPump.Nozzles.Add(new NozzleItemVm
        {
            NozzleNumber = nextNozzle,
            FuelType = defaultFuel,
            TankName = defaultTank,
            OnTankNameChangedCallback = HandleNozzleTankChanged,
            OnFuelTypeChangedCallback = HandleNozzleFuelTypeChanged
        });

        ConfiguredPumps.Add(newPump);
        StationStatusMessage = $"Added Pump {nextPumpId}. Remember to click 'Save Station Layout'.";
    }

    [RelayCommand]
    public void RemovePump(PumpCardVm? pump)
    {
        if (pump == null) return;
        ConfiguredPumps.Remove(pump);
        StationStatusMessage = $"Removed Pump {pump.PumpId}. Remember to click 'Save Station Layout'.";
    }

    [RelayCommand]
    public void AddNozzle(PumpCardVm? pump)
    {
        if (pump == null) return;
        var nextNozzle = ConfiguredPumps.SelectMany(p => p.Nozzles).Select(n => n.NozzleNumber).DefaultIfEmpty(0).Max() + 1;
        var defaultTank = AvailableTankNames.FirstOrDefault() ?? (ConfiguredTanks.FirstOrDefault()?.TankName ?? "Tank 1");
        var defaultFuel = ConfiguredTanks.FirstOrDefault(t => t.TankName == defaultTank)?.FuelType ?? (AvailableFuelTypes.FirstOrDefault() ?? "MS-I");

        pump.Nozzles.Add(new NozzleItemVm
        {
            NozzleNumber = nextNozzle,
            FuelType = defaultFuel,
            TankName = defaultTank,
            OnTankNameChangedCallback = HandleNozzleTankChanged,
            OnFuelTypeChangedCallback = HandleNozzleFuelTypeChanged
        });
        StationStatusMessage = $"Added Nozzle {nextNozzle} to Pump {pump.PumpId}.";
    }

    [RelayCommand]
    public void RemoveNozzle(NozzleItemVm? nozzle)
    {
        if (nozzle == null) return;
        foreach (var p in ConfiguredPumps)
        {
            if (p.Nozzles.Contains(nozzle))
            {
                p.Nozzles.Remove(nozzle);
                StationStatusMessage = $"Removed Nozzle {nozzle.NozzleNumber} from Pump {p.PumpId}.";
                break;
            }
        }
    }

    [RelayCommand]
    public void SetNozzleTank((NozzleItemVm Nozzle, string TankName) param)
    {
        if (param.Nozzle != null && !string.IsNullOrWhiteSpace(param.TankName))
        {
            param.Nozzle.TankName = param.TankName;
            HandleNozzleTankChanged(param.Nozzle, param.TankName);
            StationStatusMessage = $"Attached Nozzle {param.Nozzle.NozzleNumber} to {param.TankName}.";
        }
    }

    [RelayCommand]
    public void AutoSequenceNozzles()
    {
        int num = 1;
        foreach (var pump in ConfiguredPumps.OrderBy(p => p.PumpId))
        {
            foreach (var nozzle in pump.Nozzles)
            {
                nozzle.NozzleNumber = num++;
            }
        }
        StationStatusMessage = $"✅ Auto-sequenced all nozzles from 1 to {num - 1}. Click 'Save Station Layout' to persist.";
    }

    [RelayCommand]
    public async Task SaveStationLayoutAsync()
    {
        if (IsLayoutSaving) return;
        StationStatusMessage = "⏳ Saving station layout...";
        IsLayoutSaving = true;
        LayoutSaveStatus = "Saving...";
        try
        {
            _isSavingLayout = true;

            // Check for duplicate nozzle numbers
            var duplicateNumbers = ConfiguredPumps
                .SelectMany(p => p.Nozzles)
                .GroupBy(n => n.NozzleNumber)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            if (duplicateNumbers.Count > 0)
            {
                var dupStr = string.Join(", ", duplicateNumbers);
                var result = MessageBox.Show(
                    $"Duplicate Nozzle Number(s) detected: [{dupStr}].\n\nEvery nozzle must have a unique number across all pumps.\n\nWould you like to automatically re-sequence all nozzles (1, 2, 3...) and proceed with saving?",
                    "Duplicate Nozzle Numbers Detected",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result == MessageBoxResult.Yes)
                {
                    AutoSequenceNozzles();
                }
                else
                {
                    StationStatusMessage = $"❌ Save cancelled due to duplicate nozzle numbers: [{dupStr}].";
                    LayoutSaveStatus = "Save Cancelled";
                    return;
                }
            }

            var flatMappings = new List<PumpMapping>();
            var allNozzleNumbers = new HashSet<int>();

            foreach (var pump in ConfiguredPumps)
            {
                foreach (var nozzle in pump.Nozzles)
                {
                    if (allNozzleNumbers.Contains(nozzle.NozzleNumber))
                    {
                        StationStatusMessage = $"❌ Duplicate Nozzle Number {nozzle.NozzleNumber} detected! Each nozzle must be unique.";
                        LayoutSaveStatus = "Save Failed (Duplicate Nozzle)";
                        MessageBox.Show($"Duplicate Nozzle Number {nozzle.NozzleNumber} detected across pumps.\nEach nozzle number must be unique.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    allNozzleNumbers.Add(nozzle.NozzleNumber);

                    flatMappings.Add(new PumpMapping
                    {
                        PumpMappingId = nozzle.PumpMappingId,
                        PumpId = pump.PumpId,
                        NozzleNumber = nozzle.NozzleNumber,
                        FuelType = string.IsNullOrWhiteSpace(nozzle.FuelType) ? "MS-I" : nozzle.FuelType.Trim(),
                        TankName = nozzle.TankName ?? "",
                        IsActive = true,
                        CreatedAt = DateTime.Now
                    });
                }
            }

            // 1. Batch Save Tanks to DB
            await _stationConfigService.SaveTanksAsync(ConfiguredTanks);

            // 2. Save Pump Mappings to DB
            var success = await _stationConfigService.SavePumpMappingsAsync(flatMappings);
            if (success)
            {
                // 3. Automatically persist this configuration as an active layout preset
                if (string.IsNullOrWhiteSpace(PresetCode))
                {
                    GeneratePresetCode();
                }
                if (string.IsNullOrWhiteSpace(PresetName))
                {
                    PresetName = $"{ConfiguredPumps.Count}-Pump Layout";
                }

                var presetData = new StationPresetData
                {
                    PresetCode = PresetCode.Trim().ToUpperInvariant(),
                    PresetName = PresetName.Trim(),
                    Description = PresetDescription?.Trim() ?? "Active Station Layout",
                    Tanks = ConfiguredTanks.Select(t => new TankPresetItem
                    {
                        TankName = t.TankName,
                        CapacityKL = t.CapacityKL,
                        FuelType = t.FuelType,
                        IsActive = t.IsActive,
                        HasTesting = t.HasTesting
                    }).ToList(),
                    Pumps = ConfiguredPumps.Select(p => new PumpPresetItem
                    {
                        PumpId = p.PumpId,
                        Nozzles = p.Nozzles.Select(n => new NozzlePresetItem
                        {
                            NozzleNumber = n.NozzleNumber,
                            FuelType = n.FuelType,
                            TankName = n.TankName
                        }).ToList()
                    }).ToList()
                };

                var json = System.Text.Json.JsonSerializer.Serialize(presetData, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                var entity = new StationLayoutPreset
                {
                    PresetCode = PresetCode.Trim().ToUpperInvariant(),
                    PresetName = PresetName.Trim(),
                    Description = PresetDescription?.Trim() ?? "Active Station Layout",
                    LayoutJson = json,
                    PumpCount = ConfiguredPumps.Count,
                    NozzleCount = ConfiguredPumps.SelectMany(p => p.Nozzles).Count(),
                    TankCount = ConfiguredTanks.Count,
                    IsActive = true
                };
                await _stationConfigService.SavePresetAsync(entity);
                await LoadAllPresetsAsync();

                RefreshAvailableTankNames();
                RefreshAvailableFuelTypes();

                IsLayoutDirty = false;
                LayoutSaveStatus = "Saved Successfully";
                LayoutLastSavedTimestamp = DateTime.Now.ToString("dd-MMM-yyyy hh:mm:ss tt");
                StationStatusMessage = $"✅ Station layout and tanks successfully saved at {LayoutLastSavedTimestamp} ({flatMappings.Count} nozzles, {ConfiguredTanks.Count} tanks configured)";
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _syncEngine.ForceSyncAsync();
                    }
                    catch
                    {
                    }
                });
                MessageBox.Show("Station layout and storage tanks successfully saved to active database and runtime cache.", "Station Saved", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                LayoutSaveStatus = "Save Failed";
                StationStatusMessage = "❌ Failed to save station layout.";
            }
        }
        catch (Exception ex)
        {
            LayoutSaveStatus = "Save Failed";
            StationStatusMessage = $"❌ Save error: {ex.Message}";
        }
        finally
        {
            _isSavingLayout = false;
            IsLayoutSaving = false;
        }
    }

    // ── Tanks ──
    [RelayCommand]
    public async Task AddTankAsync()
    {
        var nextNum = ConfiguredTanks.Count + 1;
        var defaultFuel = AvailableFuelTypes.FirstOrDefault() ?? "HSD";
        var newTank = new TankDefinition
        {
            TankName = $"Tank {nextNum} - 20KL",
            CapacityKL = 20.0,
            FuelType = defaultFuel,
            IsActive = true,
            CreatedAt = DateTime.Now
        };
        ConfiguredTanks.Add(newTank);
        RefreshAvailableTankNames();

        try
        {
            _isSavingLayout = true;
            await _stationConfigService.SaveTankAsync(newTank);
            StationStatusMessage = $"✅ Added and saved {newTank.TankName}.";
        }
        catch (Exception ex)
        {
            StationStatusMessage = $"Added tank, save note: {ex.Message}";
        }
        finally
        {
            _isSavingLayout = false;
        }
    }

    [RelayCommand]
    public async Task DeleteTankAsync(TankDefinition? tank)
    {
        if (tank == null) return;
        try
        {
            _isSavingLayout = true;
            if (tank.TankId > 0)
            {
                await _stationConfigService.DeleteTankAsync(tank.TankId);
            }
            ConfiguredTanks.Remove(tank);
            RefreshAvailableTankNames();
            StationStatusMessage = $"Deleted tank: {tank.TankName}";
        }
        catch (Exception ex)
        {
            StationStatusMessage = $"Error deleting tank: {ex.Message}";
        }
        finally
        {
            _isSavingLayout = false;
        }
    }

    [RelayCommand]
    public async Task SaveTanksAsync()
    {
        StationStatusMessage = "⏳ Saving tanks...";
        try
        {
            _isSavingLayout = true;
            var success = await _stationConfigService.SaveTanksAsync(ConfiguredTanks);
            if (success)
            {
                RefreshAvailableTankNames();
                StationStatusMessage = "✅ Tanks saved successfully! Nozzles can now be attached to these tanks.";
                _ = Task.Run(async () =>
                {
                    try { await _syncEngine.ForceSyncAsync(); } catch { }
                });
                MessageBox.Show("Storage tanks successfully saved to database and runtime cache.", "Tanks Saved", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                StationStatusMessage = "❌ Failed to save storage tanks.";
            }
        }
        catch (Exception ex)
        {
            StationStatusMessage = $"❌ Save error: {ex.Message}";
        }
        finally
        {
            _isSavingLayout = false;
        }
    }

    // ── PRESET MANAGEMENT ──

    [RelayCommand]
    public void GeneratePresetCode()
    {
        var rand = new Random();
        var letters = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        var code = $"{letters[rand.Next(letters.Length)]}{letters[rand.Next(letters.Length)]}{letters[rand.Next(letters.Length)]}-{rand.Next(100, 999)}";
        PresetCode = code;
        PresetName = $"{ConfiguredPumps.Count}-Pump Layout";
    }

    [RelayCommand]
    public async Task LoadAllPresetsAsync()
    {
        try
        {
            _isLoadingPresetInternal = true;
            var presets = await _stationConfigService.GetAllPresetsAsync();
            SavedPresets.Clear();
            foreach (var p in presets)
            {
                SavedPresets.Add(p);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load presets");
        }
        finally
        {
            _isLoadingPresetInternal = false;
        }
    }

    [RelayCommand]
    public async Task SavePresetAsync()
    {
        if (string.IsNullOrWhiteSpace(PresetCode))
        {
            GeneratePresetCode();
        }

        if (string.IsNullOrWhiteSpace(PresetName))
        {
            PresetName = $"{ConfiguredPumps.Count}-Pump Layout";
        }

        PresetStatusMessage = "⏳ Saving preset...";
        try
        {
            var presetData = new StationPresetData
            {
                PresetCode = PresetCode.Trim().ToUpperInvariant(),
                PresetName = PresetName.Trim(),
                Description = PresetDescription?.Trim() ?? "",
                Tanks = ConfiguredTanks.Select(t => new TankPresetItem
                {
                    TankName = t.TankName,
                    CapacityKL = t.CapacityKL,
                    FuelType = t.FuelType,
                    IsActive = t.IsActive,
                    HasTesting = t.HasTesting
                }).ToList(),
                Pumps = ConfiguredPumps.Select(p => new PumpPresetItem
                {
                    PumpId = p.PumpId,
                    Nozzles = p.Nozzles.Select(n => new NozzlePresetItem
                    {
                        NozzleNumber = n.NozzleNumber,
                        FuelType = n.FuelType,
                        TankName = n.TankName
                    }).ToList()
                }).ToList()
            };

            var json = System.Text.Json.JsonSerializer.Serialize(presetData, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

            var entity = new StationLayoutPreset
            {
                PresetCode = PresetCode.Trim().ToUpperInvariant(),
                PresetName = PresetName.Trim(),
                Description = PresetDescription?.Trim() ?? "",
                LayoutJson = json,
                PumpCount = ConfiguredPumps.Count,
                NozzleCount = ConfiguredPumps.SelectMany(p => p.Nozzles).Count(),
                TankCount = ConfiguredTanks.Count,
                IsActive = true
            };

            var success = await _stationConfigService.SavePresetAsync(entity);
            if (success)
            {
                await LoadAllPresetsAsync();
                SelectedPreset = SavedPresets.FirstOrDefault(p => p.PresetCode.Equals(entity.PresetCode, StringComparison.OrdinalIgnoreCase));
                PresetStatusMessage = $"✅ Preset '{PresetName}' ({entity.PresetCode}) successfully saved!";
                MessageBox.Show($"Station layout preset successfully saved with code:\n\n{entity.PresetCode}\n\nYou can use this code anytime to restore this mapping.",
                    "Preset Saved", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                PresetStatusMessage = "❌ Failed to save preset.";
            }
        }
        catch (Exception ex)
        {
            PresetStatusMessage = $"❌ Error: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task LoadPresetByCodeAsync(string? codeParam)
    {
        var targetCode = (codeParam ?? SearchPresetCode ?? SelectedPreset?.PresetCode ?? PresetCode ?? "").Trim();
        if (string.IsNullOrWhiteSpace(targetCode))
        {
            PresetStatusMessage = "❌ Please enter a Preset Code to load.";
            MessageBox.Show("Please enter or select a Preset Code.", "Preset Code Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PresetStatusMessage = $"⏳ Loading preset '{targetCode}'...";
        try
        {
            var preset = await _stationConfigService.GetPresetByCodeAsync(targetCode);
            if (preset == null)
            {
                PresetStatusMessage = $"❌ Preset code '{targetCode}' not found in database.";
                MessageBox.Show($"Preset with code '{targetCode}' was not found in saved presets.", "Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            await LoadPresetDirectAsync(preset);
            MessageBox.Show($"Preset '{preset.PresetName}' ({preset.PresetCode}) loaded onto canvas.\n\nClick 'Save Station Layout' when ready to apply to active station database.",
                "Preset Loaded", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            PresetStatusMessage = $"❌ Error loading preset: {ex.Message}";
        }
    }

    private async Task LoadPresetDirectAsync(StationLayoutPreset preset)
    {
        if (preset == null) return;
        try
        {
            var presetData = System.Text.Json.JsonSerializer.Deserialize<StationPresetData>(preset.LayoutJson);
            if (presetData == null)
            {
                PresetStatusMessage = "❌ Corrupt preset layout data.";
                return;
            }

            // Populate Tanks
            ConfiguredTanks.Clear();
            foreach (var t in presetData.Tanks)
            {
                ConfiguredTanks.Add(new TankDefinition
                {
                    TankName = t.TankName,
                    CapacityKL = t.CapacityKL,
                    FuelType = t.FuelType,
                    IsActive = t.IsActive,
                    HasTesting = t.HasTesting,
                    CreatedAt = DateTime.Now
                });
            }
            RefreshAvailableTankNames();

            // Populate Pumps & Nozzles
            ConfiguredPumps.Clear();
            foreach (var p in presetData.Pumps)
            {
                var pumpVm = new PumpCardVm { PumpId = p.PumpId };
                foreach (var n in p.Nozzles)
                {
                    var nozzleVm = new NozzleItemVm
                    {
                        NozzleNumber = n.NozzleNumber,
                        FuelType = n.FuelType,
                        TankName = n.TankName,
                        OnTankNameChangedCallback = HandleNozzleTankChanged,
                        OnFuelTypeChangedCallback = HandleNozzleFuelTypeChanged
                    };
                    pumpVm.Nozzles.Add(nozzleVm);
                }
                ConfiguredPumps.Add(pumpVm);
            }

            RefreshAvailableFuelTypes();

            _isLoadingPresetInternal = true;
            PresetCode = preset.PresetCode;
            PresetName = preset.PresetName;
            PresetDescription = preset.Description;
            SearchPresetCode = preset.PresetCode;
            SelectedPreset = SavedPresets.FirstOrDefault(p => p.PresetCode.Equals(preset.PresetCode, StringComparison.OrdinalIgnoreCase));
            _isLoadingPresetInternal = false;

            StationStatusMessage = $"✅ Loaded preset '{preset.PresetName}' ({preset.PresetCode}). Click 'Save Station Layout' to commit.";
            PresetStatusMessage = $"✅ Preset '{preset.PresetCode}' loaded ({ConfiguredPumps.Count} pumps, {ConfiguredTanks.Count} tanks).";
        }
        catch (Exception ex)
        {
            PresetStatusMessage = $"❌ Error loading preset: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task DeletePresetAsync(StationLayoutPreset? preset)
    {
        var target = preset ?? SelectedPreset;
        if (target == null) return;

        var result = MessageBox.Show($"Are you sure you want to delete preset '{target.PresetName}' ({target.PresetCode})?",
            "Confirm Delete Preset", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        try
        {
            await _stationConfigService.DeletePresetAsync(target.PresetId);
            SavedPresets.Remove(target);
            PresetStatusMessage = $"Deleted preset: {target.PresetCode}";
        }
        catch (Exception ex)
        {
            PresetStatusMessage = $"❌ Error deleting preset: {ex.Message}";
        }
    }

    private async Task EnsureCloudSettingsPersistedAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(SupabaseUrl) && !string.IsNullOrWhiteSpace(SupabaseApiKey))
            {
                var normalizedStationId = string.IsNullOrWhiteSpace(StationId) ? "" : System.Text.RegularExpressions.Regex.Replace(StationId.Trim(), @"\s+", "_").ToUpperInvariant();
                var current = await _syncConfigService.GetSettingsAsync();
                current.SupabaseUrl = SupabaseUrl.Trim();
                if (!SupabaseApiKey.Contains("service_role", StringComparison.OrdinalIgnoreCase))
                {
                    current.SupabaseApiKey = SupabaseApiKey.Trim();
                }
                current.SupabaseServiceRoleKey = string.Empty;
                if (!string.IsNullOrWhiteSpace(normalizedStationId))
                    current.StationId = normalizedStationId;
                if (!string.IsNullOrWhiteSpace(MachineId))
                    current.MachineId = MachineId.Trim();
                await _syncConfigService.SaveSettingsAsync(current);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to auto-persist cloud settings before cloud operation");
        }
    }

    private async Task SaveAllTabsLocallyAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(PresetCode))
            {
                await SavePresetAsync();
            }

            await SaveStationLayoutAsync();

            for (int i = 0; i < ConfiguredCollectionTypes.Count; i++)
            {
                ConfiguredCollectionTypes[i].DisplayOrder = i + 1;
                await _collectionTypeService.SaveCollectionTypeAsync(ConfiguredCollectionTypes[i]);
            }

            await SaveFeaturesAsync();
            await SaveShiftCycleConfigurationAsync();
            await SavePumpConnectionInternalAsync(showDialogs: false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to auto-save all tabs locally before cloud snapshot");
        }
    }

    [RelayCommand]
    public async Task SavePresetToCloudAsync()
    {
        PresetStatusMessage = "☁️ Saving preset & layout to Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();
            await SaveAllTabsLocallyAsync();

            var (success, message) = await _syncEngine.PushStationSnapshotToCloudAsync(StationId);
            if (success)
            {
                PresetStatusMessage = $"☁️ Preset & station layout saved to Cloud for station '{StationId}'!";
                MessageBox.Show($"Station layout and preset have been successfully pushed to Supabase Cloud for Station ID:\n\n{StationId}\n\nAny remote machine can now click 'Load from Cloud' to restore this exact configuration.",
                    "Cloud Preset Saved", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                PresetStatusMessage = $"❌ {message}";
                MessageBox.Show($"Failed to push layout to cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            PresetStatusMessage = $"❌ Cloud save error: {ex.Message}";
            MessageBox.Show($"Exception saving preset to cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task LoadPresetFromCloudAsync()
    {
        PresetStatusMessage = "☁️ Fetching preset & layout from Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();

            var (success, message) = await _syncEngine.PullStationSnapshotFromCloudAsync(StationId);
            if (success)
            {
                await LoadStationAndCollectionsAsync();
                PresetStatusMessage = $"☁️ Successfully loaded preset & layout from Cloud for station '{StationId}'!";
                MessageBox.Show($"Station layout (pumps, nozzles, tanks, and fuel mapping) successfully loaded and applied from Supabase Cloud for Station ID:\n\n{StationId}",
                    "Cloud Preset Loaded", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                PresetStatusMessage = $"❌ {message}";
                MessageBox.Show($"Could not load preset from cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            PresetStatusMessage = $"❌ Cloud fetch error: {ex.Message}";
            MessageBox.Show($"Exception loading preset from cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task SaveStationLayoutToCloudAsync()
    {
        StationStatusMessage = "☁️ Pushing station layout to Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();
            await SaveAllTabsLocallyAsync();

            var (success, message) = await _syncEngine.PushStationSnapshotToCloudAsync(StationId);
            if (success)
            {
                StationStatusMessage = $"☁️ Station layout saved to Cloud for station '{StationId}'!";
                MessageBox.Show($"Station layout (pumps, nozzles, tanks) successfully pushed to Supabase Cloud for Station ID:\n\n{StationId}",
                    "Layout Pushed to Cloud", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                StationStatusMessage = $"❌ {message}";
                MessageBox.Show($"Failed to push layout to cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            StationStatusMessage = $"❌ Cloud push error: {ex.Message}";
            MessageBox.Show($"Exception pushing layout to cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task LoadStationLayoutFromCloudAsync()
    {
        StationStatusMessage = "☁️ Pulling station layout from Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();

            var (success, message) = await _syncEngine.PullStationSnapshotFromCloudAsync(StationId);
            if (success)
            {
                await LoadStationAndCollectionsAsync();
                StationStatusMessage = $"☁️ Station layout loaded from Cloud for station '{StationId}'!";
                MessageBox.Show($"Station layout successfully loaded from Supabase Cloud for Station ID:\n\n{StationId}",
                    "Layout Pulled from Cloud", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                StationStatusMessage = $"❌ {message}";
                MessageBox.Show($"Failed to pull layout from cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            StationStatusMessage = $"❌ Cloud pull error: {ex.Message}";
            MessageBox.Show($"Exception pulling layout from cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task SaveFeaturesToCloudAsync()
    {
        FeatureStatusMessage = "☁️ Saving client features to Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();
            await SaveAllTabsLocallyAsync();

            var (success, message) = await _syncEngine.PushStationSnapshotToCloudAsync(StationId);
            if (success)
            {
                FeatureStatusMessage = $"☁️ Client feature toggles saved to Cloud for station '{StationId}'!";
                MessageBox.Show($"Client feature toggles and page access settings successfully pushed to Supabase Cloud for Station ID:\n\n{StationId}",
                    "Features Pushed to Cloud", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                Log.Warning("SaveFeaturesToCloudAsync failed for station {StationId}: {Message}", StationId, message);
                var friendlyMessage = FormatCloudFeatureError(message);
                FeatureStatusMessage = $"❌ {friendlyMessage}";
                MessageBox.Show($"Failed to push features to cloud:\n\n{friendlyMessage}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception in SaveFeaturesToCloudAsync for station {StationId}", StationId);
            FeatureStatusMessage = $"❌ Cloud push error: {ex.Message}";
            MessageBox.Show($"Exception saving features to cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string FormatCloudFeatureError(string? rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
            return "Unable to synchronize feature settings to Supabase. Check logs for details.";

        if (rawMessage.Contains("23502", StringComparison.OrdinalIgnoreCase) &&
            rawMessage.Contains("Settings", StringComparison.OrdinalIgnoreCase))
        {
            return "Supabase Settings table rejected a required column (NOT NULL constraint). Please verify your Settings schema and logs.";
        }

        if (rawMessage.Contains("PGRST205", StringComparison.OrdinalIgnoreCase))
        {
            return "Required Supabase configuration table is missing from schema cache. Ensure Supabase schema migrations are applied.";
        }

        return rawMessage;
    }

    [RelayCommand]
    public async Task LoadFeaturesFromCloudAsync()
    {
        FeatureStatusMessage = "☁️ Fetching client features from Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();

            var (success, message) = await _syncEngine.PullStationSnapshotFromCloudAsync(StationId);
            if (success)
            {
                await LoadFeaturesAsync();
                FeatureStatusMessage = $"☁️ Client feature toggles loaded from Cloud for station '{StationId}'!";
                MessageBox.Show($"Client feature toggles successfully loaded from Supabase Cloud for Station ID:\n\n{StationId}",
                    "Features Loaded from Cloud", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                FeatureStatusMessage = $"❌ {message}";
                MessageBox.Show($"Failed to fetch feature toggles from cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            FeatureStatusMessage = $"❌ Cloud fetch error: {ex.Message}";
            MessageBox.Show($"Exception loading features from cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task SaveCollectionsToCloudAsync()
    {
        CollectionStatusMessage = "☁️ Saving collection types to Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();
            await SaveAllTabsLocallyAsync();

            var (success, message) = await _syncEngine.PushStationSnapshotToCloudAsync(StationId);
            if (success)
            {
                CollectionStatusMessage = $"☁️ Dynamic collection types saved to Cloud for station '{StationId}'!";
                MessageBox.Show($"Payment collection types successfully pushed to Supabase Cloud for Station ID:\n\n{StationId}",
                    "Collections Pushed to Cloud", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                CollectionStatusMessage = $"❌ {message}";
                MessageBox.Show($"Failed to push collections to cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            CollectionStatusMessage = $"❌ Cloud push error: {ex.Message}";
            MessageBox.Show($"Exception saving collections to cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task LoadCollectionsFromCloudAsync()
    {
        CollectionStatusMessage = "☁️ Fetching collection types from Supabase Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();

            var (success, message) = await _syncEngine.PullStationSnapshotFromCloudAsync(StationId);
            if (success)
            {
                await LoadStationAndCollectionsAsync();
                CollectionStatusMessage = $"☁️ Dynamic collection types loaded from Cloud for station '{StationId}'!";
                MessageBox.Show($"Payment collection types successfully loaded from Supabase Cloud for Station ID:\n\n{StationId}",
                    "Collections Loaded from Cloud", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                CollectionStatusMessage = $"❌ {message}";
                MessageBox.Show($"Failed to fetch collection types from cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            CollectionStatusMessage = $"❌ Cloud fetch error: {ex.Message}";
            MessageBox.Show($"Exception loading collections from cloud:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task PullCompleteStationSnapshotAsync()
    {
        DiagnosticsMessage = "☁️ Downloading complete Station Image from Cloud...";
        try
        {
            await EnsureCloudSettingsPersistedAsync();

            var (success, message) = await _syncEngine.PullStationSnapshotFromCloudAsync(StationId);
            if (success)
            {
                await LoadStationAndCollectionsAsync();
                await LoadFeaturesAsync();
                DiagnosticsMessage = $"☁️ Station Image loaded from Cloud for '{StationId}'!";
                MessageBox.Show($"Complete Station Snapshot (Pumps, Nozzles, Tanks, Presets, Client Features, and Payment Collections) has been successfully downloaded and applied for Station ID:\n\n{StationId}",
                    "Station Image Synchronized", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                DiagnosticsMessage = $"❌ {message}";
                MessageBox.Show($"Failed to download station snapshot from cloud:\n\n{message}",
                    "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsMessage = $"❌ Error: {ex.Message}";
            MessageBox.Show($"Exception downloading complete station image:\n\n{ex.Message}", "Cloud Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Collections ──
    [RelayCommand]
    public void AddCollectionType()
    {
        var nextOrder = ConfiguredCollectionTypes.Select(c => c.DisplayOrder).DefaultIfEmpty(0).Max() + 1;
        ConfiguredCollectionTypes.Add(new CollectionTypeMaster
        {
            Code = $"NEW_COLLECTION_{nextOrder}",
            DisplayName = "New Collection Method",
            Category = "Online",
            HasTidBatch = true,
            HasOtp = true,
            DisplayOrder = nextOrder,
            IsActive = true,
            IsSystem = false,
            CreatedAt = DateTime.Now
        });
        CollectionStatusMessage = "Added new Collection Type. Fill details and click 'Save Collection Types'.";
    }

    [RelayCommand]
    public async Task DeleteCollectionTypeAsync(CollectionTypeMaster? col)
    {
        if (col == null) return;
        try
        {
            if (col.CollectionTypeId > 0)
            {
                await _collectionTypeService.DeleteCollectionTypeAsync(col.CollectionTypeId);
            }
            ConfiguredCollectionTypes.Remove(col);
            CollectionStatusMessage = $"Removed collection type '{col.DisplayName}'.";
            await LoadStationAndCollectionsAsync();
        }
        catch (Exception ex)
        {
            CollectionStatusMessage = $"❌ Error removing collection type: {ex.Message}";
        }
    }

    [RelayCommand]
    public void MoveCollectionUp(CollectionTypeMaster? col)
    {
        if (col == null) return;
        var idx = ConfiguredCollectionTypes.IndexOf(col);
        if (idx > 0)
        {
            ConfiguredCollectionTypes.Move(idx, idx - 1);
            for (int i = 0; i < ConfiguredCollectionTypes.Count; i++)
            {
                ConfiguredCollectionTypes[i].DisplayOrder = i + 1;
            }
        }
    }

    [RelayCommand]
    public void MoveCollectionDown(CollectionTypeMaster? col)
    {
        if (col == null) return;
        var idx = ConfiguredCollectionTypes.IndexOf(col);
        if (idx < ConfiguredCollectionTypes.Count - 1)
        {
            ConfiguredCollectionTypes.Move(idx, idx + 1);
            for (int i = 0; i < ConfiguredCollectionTypes.Count; i++)
            {
                ConfiguredCollectionTypes[i].DisplayOrder = i + 1;
            }
        }
    }

    [RelayCommand]
    public async Task SaveCollectionsAsync()
    {
        CollectionStatusMessage = "⏳ Saving collection types...";
        try
        {
            for (int i = 0; i < ConfiguredCollectionTypes.Count; i++)
            {
                ConfiguredCollectionTypes[i].DisplayOrder = i + 1;
                await _collectionTypeService.SaveCollectionTypeAsync(ConfiguredCollectionTypes[i]);
            }
            CollectionStatusMessage = "✅ Collection types saved successfully!";
            _ = Task.Run(async () =>
            {
                try { await _syncEngine.ForceSyncAsync(); } catch { }
            });
            MessageBox.Show("Collection types successfully saved! DSM Entry and TID sheets will now use these types.", "Collections Saved", MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadStationAndCollectionsAsync();
        }
        catch (Exception ex)
        {
            CollectionStatusMessage = $"❌ Save error: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task SaveShiftCycleConfigurationAsync()
    {
        ShiftCycleStatusMessage = "⏳ Saving shift cycle configuration...";
        try
        {
            bool useMorningNight = SelectedShiftCycleOption.StartsWith("3_SLOT");
            var allFeatures = await _featureToggleService.GetAllFeaturesAsync();
            
            var morningNightFeature = allFeatures.FirstOrDefault(f => f.FeatureKey == "Collection_UseMorningNight");
            if (morningNightFeature != null)
            {
                morningNightFeature.IsEnabled = useMorningNight;
            }
            else
            {
                allFeatures.Add(new AppFeatureSetting
                {
                    FeatureKey = "Collection_UseMorningNight",
                    DisplayName = "Use Morning / Night Settlement Slots",
                    Description = "Enable 3-slot midnight split for collections (Morning, Day, Night)",
                    Category = "Collections",
                    TargetRole = "Global",
                    IsEnabled = useMorningNight,
                    DisplayOrder = 1
                });
            }

            var shiftCycleFeature = allFeatures.FirstOrDefault(f => f.FeatureKey == "Station_ShiftCycleMode");
            if (shiftCycleFeature != null)
            {
                shiftCycleFeature.IsEnabled = useMorningNight;
                shiftCycleFeature.DisplayName = useMorningNight ? "3_SLOT_SPLIT" : "2_SHIFT";
            }
            else
            {
                allFeatures.Add(new AppFeatureSetting
                {
                    FeatureKey = "Station_ShiftCycleMode",
                    DisplayName = useMorningNight ? "3_SLOT_SPLIT" : "2_SHIFT",
                    Description = "Station Shift Cycle Mode (2_SHIFT vs 3_SLOT_SPLIT)",
                    Category = "Station",
                    TargetRole = "Global",
                    IsEnabled = useMorningNight,
                    DisplayOrder = 2
                });
            }

            await _featureToggleService.SaveFeaturesAsync(allFeatures);
            await _featureToggleService.RefreshCacheAsync();

            ShiftCycleStatusMessage = $"✅ Shift cycle set to {(useMorningNight ? "3-Slot Split (Morning/Day/Night)" : "Standard 2-Shift (Shift A & Shift B)")}!";
            _ = Task.Run(async () =>
            {
                try { await _syncEngine.ForceSyncAsync(); } catch { }
            });
            MessageBox.Show($"Shift cycle schedule successfully configured as: {(useMorningNight ? "3-Slot Split (Morning/Day/Night)" : "Standard 2-Shift (Shift A & Shift B)")}.\n\nTID sheets, reports, and Debtor Repayments will now align accordingly.", "Shift Cycle Updated", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShiftCycleStatusMessage = $"❌ Save error: {ex.Message}";
            MessageBox.Show($"Failed to save shift cycle configuration: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ───────────────────────────────────────────────
    // TAB 6: PUMP CONNECTION CONFIGURATION (MULTI-PUMP GROUPS)
    // ───────────────────────────────────────────────

    [ObservableProperty] private bool _isPumpConnectionEnabled;
    [ObservableProperty] private string _selectedPumpConnectionMode = PumpConnectionModes.Off;
    public ObservableCollection<PumpConnectionGroupVm> PumpConnectionGroups { get; } = new();
    [ObservableProperty] private string _pumpConnectionStatusMessage = string.Empty;
    [ObservableProperty] private string _pumpConnectionValidationSummary = string.Empty;
    [ObservableProperty] private bool _hasPumpConnectionValidationError;

    public bool IsModeOff
    {
        get => SelectedPumpConnectionMode == PumpConnectionModes.Off;
        set { if (value) SetPumpConnectionMode(PumpConnectionModes.Off); }
    }

    public bool IsMode2Pumps
    {
        get => SelectedPumpConnectionMode == PumpConnectionModes.TwoPumps;
        set { if (value) SetPumpConnectionMode(PumpConnectionModes.TwoPumps); }
    }

    public bool IsMode3Pumps
    {
        get => SelectedPumpConnectionMode == PumpConnectionModes.ThreePumps;
        set { if (value) SetPumpConnectionMode(PumpConnectionModes.ThreePumps); }
    }

    public bool IsMode4Pumps
    {
        get => SelectedPumpConnectionMode == PumpConnectionModes.FourPumps;
        set { if (value) SetPumpConnectionMode(PumpConnectionModes.FourPumps); }
    }

    partial void OnIsPumpConnectionEnabledChanged(bool value)
    {
        if (!value)
        {
            SelectedPumpConnectionMode = PumpConnectionModes.Off;
        }
        else if (SelectedPumpConnectionMode == PumpConnectionModes.Off)
        {
            SelectedPumpConnectionMode = PumpConnectionModes.TwoPumps;
        }

        NotifyModeProperties();
        ReevaluatePumpConnectionConstraints();
    }

    [RelayCommand]
    public void SetPumpConnectionMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) mode = PumpConnectionModes.Off;
        SelectedPumpConnectionMode = mode;
        IsPumpConnectionEnabled = mode != PumpConnectionModes.Off;
        NotifyModeProperties();
        ReevaluatePumpConnectionConstraints();
    }

    private void NotifyModeProperties()
    {
        OnPropertyChanged(nameof(IsModeOff));
        OnPropertyChanged(nameof(IsMode2Pumps));
        OnPropertyChanged(nameof(IsMode3Pumps));
        OnPropertyChanged(nameof(IsMode4Pumps));
    }

    public void ReevaluatePumpConnectionConstraints()
    {
        var physicalPumps = ConfiguredPumps.Select(p => p.PumpId).Distinct().OrderBy(id => id).ToList();
        if (physicalPumps.Count == 0) physicalPumps = new List<int> { 1, 2, 3, 4 };

        // Ensure available pumps and candidates are present in all groups
        foreach (var group in PumpConnectionGroups)
        {
            // Sync available primary pumps
            for (int i = group.AvailablePrimaryPumps.Count - 1; i >= 0; i--)
            {
                if (!physicalPumps.Contains(group.AvailablePrimaryPumps[i]))
                    group.AvailablePrimaryPumps.RemoveAt(i);
            }
            foreach (var pid in physicalPumps)
            {
                if (!group.AvailablePrimaryPumps.Contains(pid))
                    group.AvailablePrimaryPumps.Add(pid);
            }

            // Sync candidate slaves
            for (int i = group.CandidateSlaves.Count - 1; i >= 0; i--)
            {
                if (!physicalPumps.Contains(group.CandidateSlaves[i].PumpId))
                    group.CandidateSlaves.RemoveAt(i);
            }
            foreach (var pid in physicalPumps)
            {
                if (!group.CandidateSlaves.Any(c => c.PumpId == pid))
                {
                    group.CandidateSlaves.Add(new PumpCandidateVm
                    {
                        PumpId = pid,
                        IsSelected = false,
                        OnSelectionChangedCallback = ReevaluatePumpConnectionConstraints
                    });
                }
            }
        }

        if (!IsPumpConnectionEnabled || SelectedPumpConnectionMode == PumpConnectionModes.Off)
        {
            foreach (var g in PumpConnectionGroups)
            {
                g.HasError = false;
                g.ValidationMessage = string.Empty;
                foreach (var c in g.CandidateSlaves)
                {
                    c.IsEnabled = false;
                    c.DisabledReason = "Pump connections are disabled (OFF).";
                }
            }
            HasPumpConnectionValidationError = false;
            PumpConnectionValidationSummary = "Connection mode is OFF. Standalone single-pump operation is active.";
            return;
        }

        int maxConnected = PumpConnectionModes.GetMaxConnectedPumps(SelectedPumpConnectionMode);
        var summaryErrors = new List<string>();

        // Map each pump ID to group names it is assigned to (either as Primary or as selected Slave)
        var pumpUsage = new Dictionary<int, List<string>>();

        foreach (var group in PumpConnectionGroups)
        {
            var groupLabel = string.IsNullOrWhiteSpace(group.GroupName) ? $"Group {group.GroupId}" : group.GroupName;

            if (group.PrimaryPumpId > 0)
            {
                if (!pumpUsage.TryGetValue(group.PrimaryPumpId, out var list))
                {
                    list = new List<string>();
                    pumpUsage[group.PrimaryPumpId] = list;
                }
                list.Add($"{groupLabel} (Primary)");
            }

            var selectedSlaves = group.CandidateSlaves
                .Where(c => c.IsSelected && c.PumpId != group.PrimaryPumpId)
                .Select(c => c.PumpId)
                .ToList();

            foreach (var slaveId in selectedSlaves)
            {
                if (!pumpUsage.TryGetValue(slaveId, out var list))
                {
                    list = new List<string>();
                    pumpUsage[slaveId] = list;
                }
                list.Add($"{groupLabel} (Connected)");
            }
        }

        // Evaluate each group and configure candidate controls
        foreach (var group in PumpConnectionGroups)
        {
            var groupLabel = string.IsNullOrWhiteSpace(group.GroupName) ? $"Group {group.GroupId}" : group.GroupName;
            var groupErrors = new List<string>();

            if (group.PrimaryPumpId <= 0)
            {
                groupErrors.Add("Please select a Primary Pump.");
            }

            int expectedTotal = PumpConnectionModes.GetMaxGroupSize(SelectedPumpConnectionMode);
            int expectedConnected = expectedTotal - 1;
            int selectedSlavesCount = group.CandidateSlaves.Count(c => c.IsSelected && c.PumpId != group.PrimaryPumpId);
            if (selectedSlavesCount != expectedConnected)
            {
                groupErrors.Add($"Mode {SelectedPumpConnectionMode} requires {expectedTotal} pumps (1 Primary + {expectedConnected} Connected). Currently selected: {selectedSlavesCount}.");
            }

            // Check if primary pump is used elsewhere
            if (group.PrimaryPumpId > 0 && pumpUsage.TryGetValue(group.PrimaryPumpId, out var pUsages) && pUsages.Count > 1)
            {
                groupErrors.Add($"Primary Pump #{group.PrimaryPumpId} is assigned in multiple locations: {string.Join(", ", pUsages)}.");
            }

            // Check if any selected slave is used elsewhere
            var selectedSlaves = group.CandidateSlaves.Where(c => c.IsSelected && c.PumpId != group.PrimaryPumpId).ToList();
            foreach (var slave in selectedSlaves)
            {
                if (pumpUsage.TryGetValue(slave.PumpId, out var sUsages) && sUsages.Count > 1)
                {
                    groupErrors.Add($"Connected Pump #{slave.PumpId} is assigned in multiple locations: {string.Join(", ", sUsages)}.");
                }
            }

            group.HasError = groupErrors.Count > 0;
            group.ValidationMessage = string.Join(" ", groupErrors);
            if (group.HasError)
            {
                summaryErrors.Add($"{groupLabel}: {group.ValidationMessage}");
            }

            // Set enablements on candidates
            foreach (var candidate in group.CandidateSlaves)
            {
                if (candidate.PumpId == group.PrimaryPumpId)
                {
                    candidate.IsEnabled = false;
                    candidate.IsSelected = false;
                    candidate.DisabledReason = "Configured as Primary for this group.";
                }
                else
                {
                    // Check if candidate pump is used in another group
                    bool usedInOtherGroup = false;
                    string usedInLabel = "";
                    foreach (var otherGroup in PumpConnectionGroups)
                    {
                        if (otherGroup == group) continue;
                        if (otherGroup.PrimaryPumpId == candidate.PumpId)
                        {
                            usedInOtherGroup = true;
                            usedInLabel = $"{otherGroup.GroupName} (Primary)";
                            break;
                        }
                        if (otherGroup.CandidateSlaves.Any(c => c.IsSelected && c.PumpId == candidate.PumpId))
                        {
                            usedInOtherGroup = true;
                            usedInLabel = $"{otherGroup.GroupName} (Connected)";
                            break;
                        }
                    }

                    if (usedInOtherGroup)
                    {
                        candidate.IsEnabled = false;
                        candidate.DisabledReason = $"Pump #{candidate.PumpId} is assigned in {usedInLabel}.";
                    }
                    else if (!candidate.IsSelected && selectedSlavesCount >= maxConnected)
                    {
                        candidate.IsEnabled = false;
                        candidate.DisabledReason = $"Mode {SelectedPumpConnectionMode} permits maximum {maxConnected} connected pump(s).";
                    }
                    else
                    {
                        candidate.IsEnabled = true;
                        candidate.DisabledReason = string.Empty;
                    }
                }
            }
        }

        HasPumpConnectionValidationError = summaryErrors.Count > 0;
        PumpConnectionValidationSummary = HasPumpConnectionValidationError
            ? string.Join(" | ", summaryErrors)
            : $"✅ Topology valid: Mode '{SelectedPumpConnectionMode}' active. Each group allows 1 Primary + up to {maxConnected} connected pump(s).";
    }

    [RelayCommand]
    public void AddPumpConnectionGroup()
    {
        var physicalPumps = ConfiguredPumps.Select(p => p.PumpId).Distinct().OrderBy(id => id).ToList();
        if (physicalPumps.Count == 0) physicalPumps = new List<int> { 1, 2, 3, 4 };

        var usedPumps = new HashSet<int>();
        foreach (var g in PumpConnectionGroups)
        {
            if (g.PrimaryPumpId > 0) usedPumps.Add(g.PrimaryPumpId);
            foreach (var s in g.CandidateSlaves.Where(c => c.IsSelected))
                usedPumps.Add(s.PumpId);
        }

        var defaultPrimary = physicalPumps.FirstOrDefault(id => !usedPumps.Contains(id));
        if (defaultPrimary == 0) defaultPrimary = physicalPumps.FirstOrDefault();

        int newGroupId = PumpConnectionGroups.Select(g => g.GroupId).DefaultIfEmpty(0).Max() + 1;
        var newGroup = new PumpConnectionGroupVm
        {
            GroupId = newGroupId,
            GroupName = $"Group {newGroupId}",
            PrimaryPumpId = defaultPrimary,
            OnGroupChangedCallback = ReevaluatePumpConnectionConstraints
        };

        foreach (var pumpId in physicalPumps)
        {
            newGroup.AvailablePrimaryPumps.Add(pumpId);
            newGroup.CandidateSlaves.Add(new PumpCandidateVm
            {
                PumpId = pumpId,
                IsSelected = false,
                OnSelectionChangedCallback = ReevaluatePumpConnectionConstraints
            });
        }

        PumpConnectionGroups.Add(newGroup);
        ReevaluatePumpConnectionConstraints();
        PumpConnectionStatusMessage = $"Added {newGroup.GroupName}. Select Primary and connected pumps, then save.";
    }

    [RelayCommand]
    public void RemovePumpConnectionGroup(PumpConnectionGroupVm? group)
    {
        if (group == null) return;
        PumpConnectionGroups.Remove(group);
        ReevaluatePumpConnectionConstraints();
        PumpConnectionStatusMessage = $"Removed {group.GroupName}.";
    }

    [RelayCommand]
    public async Task SavePumpConnectionConfigurationAsync()
    {
        await SavePumpConnectionInternalAsync(showDialogs: true);
    }

    public async Task<bool> SavePumpConnectionInternalAsync(bool showDialogs)
    {
        PumpConnectionStatusMessage = "⏳ Saving pump connection rules...";
        try
        {
            ReevaluatePumpConnectionConstraints();
            if (HasPumpConnectionValidationError)
            {
                if (showDialogs)
                {
                    MessageBox.Show(
                        $"Cannot save pump connection configuration due to validation errors:\n\n{PumpConnectionValidationSummary}",
                        "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                PumpConnectionStatusMessage = "❌ Save aborted: Fix topology errors.";
                return false;
            }

            var connectionSize = PumpConnectionModes.ModeToConnectionSize(SelectedPumpConnectionMode);
            var config = new PumpConnectionConfiguration
            {
                IsEnabled = IsPumpConnectionEnabled && SelectedPumpConnectionMode != PumpConnectionModes.Off,
                ConnectionSize = connectionSize,
                Mode = SelectedPumpConnectionMode,
                Groups = PumpConnectionGroups.Select(g => new PumpConnectionGroup
                {
                    GroupId = g.GroupId,
                    GroupName = g.GroupName,
                    PrimaryPumpId = g.PrimaryPumpId,
                    ConnectedPumpIds = g.GetSelectedConnectedPumpIds()
                }).ToList()
            };

            if (!config.Validate(out var validationErrors))
            {
                var errorText = string.Join("\n", validationErrors);
                if (showDialogs)
                {
                    MessageBox.Show($"Topology Validation Failed:\n\n{errorText}", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                PumpConnectionStatusMessage = "❌ Validation failed.";
                return false;
            }

            bool success = await _stationConfigService.SavePumpConnectionConfigurationAsync(config);
            if (success)
            {
                PumpConnectionStatusMessage = $"✅ Connection configuration saved! Mode: {config.Mode}, {config.Groups.Count} group(s).";
                if (showDialogs)
                {
                    MessageBox.Show(
                        $"Pump Connection Configuration successfully saved!\n\nMode: {config.Mode}\nActive Groups: {config.Groups.Count}",
                        "Configuration Saved", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return true;
            }
            else
            {
                PumpConnectionStatusMessage = "❌ Failed to persist configuration.";
                return false;
            }
        }
        catch (Exception ex)
        {
            PumpConnectionStatusMessage = $"❌ Error: {ex.Message}";
            Log.Error(ex, "Failed to save pump connection configuration");
            return false;
        }
    }

    public async Task LoadPumpConnectionConfigurationAsync()
    {
        try
        {
            var config = await _stationConfigService.GetPumpConnectionConfigurationAsync();
            IsPumpConnectionEnabled = config.IsEnabled;
            SelectedPumpConnectionMode = string.IsNullOrWhiteSpace(config.Mode) ? PumpConnectionModes.Off : config.Mode;

            NotifyModeProperties();

            var physicalPumps = ConfiguredPumps.Select(p => p.PumpId).Distinct().OrderBy(id => id).ToList();
            if (physicalPumps.Count == 0) physicalPumps = new List<int> { 1, 2, 3, 4 };

            PumpConnectionGroups.Clear();

            foreach (var groupConfig in config.Groups)
            {
                var groupVm = new PumpConnectionGroupVm
                {
                    GroupId = groupConfig.GroupId,
                    GroupName = string.IsNullOrWhiteSpace(groupConfig.GroupName) ? $"Group {groupConfig.GroupId}" : groupConfig.GroupName,
                    PrimaryPumpId = groupConfig.PrimaryPumpId,
                    OnGroupChangedCallback = ReevaluatePumpConnectionConstraints
                };

                foreach (var pid in physicalPumps)
                {
                    groupVm.AvailablePrimaryPumps.Add(pid);
                    var isSelected = groupConfig.ConnectedPumpIds.Contains(pid) && pid != groupConfig.PrimaryPumpId;
                    groupVm.CandidateSlaves.Add(new PumpCandidateVm
                    {
                        PumpId = pid,
                        IsSelected = isSelected,
                        OnSelectionChangedCallback = ReevaluatePumpConnectionConstraints
                    });
                }

                PumpConnectionGroups.Add(groupVm);
            }

            ReevaluatePumpConnectionConstraints();
            PumpConnectionStatusMessage = config.IsEnabled 
                ? $"✅ Loaded configuration: Mode {config.Mode}, {PumpConnectionGroups.Count} group(s)."
                : "Pump connections are currently OFF.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load pump connection configuration");
            PumpConnectionStatusMessage = $"❌ Error loading connections: {ex.Message}";
        }
    }

    // ── Computer Management Commands (Issue 6) ───────────────────────────────────

    [RelayCommand]
    public async Task LoadStationDevicesAsync()
    {
        if (_pairingService == null || string.IsNullOrWhiteSpace(StationId))
        {
            StationDevices.Clear();
            RegisteredDeviceCount = 0;
            return;
        }

        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            var devices = await _pairingService.ListStationDevicesAsync(StationId.Trim());
            if (devices.Count == 0 &&
                !_pairingService.LastListUsedOfflineCache &&
                (string.Equals(_pairingService.LastListErrorCode, "DEVICE_NOT_REGISTERED", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(_pairingService.LastListErrorCode, "DEVICE_KEY_NOT_ENROLLED", StringComparison.OrdinalIgnoreCase)))
            {
                var autoReg = await _pairingService.EnsureDeviceRegisteredAsync(CurrentComputerRoleDisplay);
                if (autoReg.Success)
                {
                    devices = await _pairingService.ListStationDevicesAsync(StationId.Trim());
                }
            }

            var previousSelectedMachine = SelectedStationDevice?.MachineId;

            StationDevices.Clear();
            foreach (var d in devices)
            {
                StationDevices.Add(d);
            }
            RegisteredDeviceCount = StationDevices.Count;

            if (_pairingService.LastListUsedOfflineCache)
            {
                DeviceManagementStatusMessage = _pairingService.LastListCacheNote ?? $"Offline — showing {StationDevices.Count} cached workstation(s).";
            }
            else if (StationDevices.Count == 0 && !string.IsNullOrWhiteSpace(_pairingService.LastListError))
            {
                DeviceManagementStatusMessage = $"❌ {_pairingService.LastListError}";
            }

            if (!string.IsNullOrWhiteSpace(previousSelectedMachine))
            {
                SelectedStationDevice = StationDevices.FirstOrDefault(d => string.Equals(d.MachineId, previousSelectedMachine, StringComparison.OrdinalIgnoreCase));
            }
            if (SelectedStationDevice == null && StationDevices.Count > 0)
            {
                SelectedStationDevice =
                    StationDevices.FirstOrDefault(d => string.Equals(d.MachineId, settings.MachineId, StringComparison.OrdinalIgnoreCase))
                    ?? StationDevices[0];
            }

            var self = StationDevices.FirstOrDefault(d => string.Equals(d.MachineId, settings.MachineId, StringComparison.OrdinalIgnoreCase));
            if (self != null)
            {
                await _syncConfigService.SetDeviceAuthorizationAndRoleAsync(self.IsAuthorized, self.RevocationReason, self.Role);
                CurrentComputerRoleDisplay = self.Role;
                if (_capabilityService != null)
                {
                    await _capabilityService.RefreshAsync();
                }
            }
            else
            {
                CurrentComputerRoleDisplay = settings.ComputerRole;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load station devices in Developer Control Center");
            DeviceManagementStatusMessage = $"❌ Could not load workstations: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task RegisterCurrentDeviceAsync()
    {
        if (_pairingService == null) return;
        DeviceManagementStatusMessage = "⏳ Registering current computer in StationDevices...";
        var res = await _pairingService.EnsureDeviceRegisteredAsync(CurrentComputerRoleDisplay);
        if (res.Success)
        {
            CurrentComputerRoleDisplay = res.Data!;
            DeviceManagementStatusMessage = $"✅ Computer registered as '{res.Data}'.";
            await LoadStationDevicesAsync();
        }
        else
        {
            DeviceManagementStatusMessage = $"❌ {res.Error}";
        }
    }

    [RelayCommand]
    public async Task AssignSelectedDeviceRoleAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDeviceRoleOption))
        {
            DeviceManagementStatusMessage = "❌ Choose a role (Primary, Secondary, or Tertiary).";
            return;
        }

        if (SelectedStationDevice != null && _pairingService != null)
        {
            DeviceManagementStatusMessage = $"⏳ Updating '{SelectedStationDevice.MachineName}' to {SelectedDeviceRoleOption}...";
            var res = await _pairingService.UpdateDeviceRoleAsync(StationId, SelectedStationDevice.MachineId, SelectedDeviceRoleOption);
            if (res.Success)
            {
                DeviceManagementStatusMessage = $"✅ Role updated to '{SelectedDeviceRoleOption}' for '{SelectedStationDevice.MachineName}'.";
                await LoadStationDevicesAsync();
            }
            else
            {
                DeviceManagementStatusMessage = $"❌ {res.Error}";
            }
            return;
        }

        // No row selected (e.g., empty list or not yet registered) -> apply selected dropdown role directly to this PC
        var settings = await _syncConfigService.GetSettingsAsync();
        var effectiveKey = !string.IsNullOrWhiteSpace(settings.SupabaseApiKey)
            ? settings.SupabaseApiKey
            : settings.PortableRecoveredApiKey;
        bool hasCloud = _pairingService != null &&
                        !string.IsNullOrWhiteSpace(StationId) &&
                        !string.IsNullOrWhiteSpace(settings.SupabaseUrl) &&
                        !string.IsNullOrWhiteSpace(effectiveKey);

        if (hasCloud)
        {
            DeviceManagementStatusMessage = $"⏳ Assigning '{SelectedDeviceRoleOption}' to this workstation...";
            var regRes = await _pairingService!.EnsureDeviceRegisteredAsync(SelectedDeviceRoleOption);
            if (!regRes.Success)
            {
                DeviceManagementStatusMessage = $"❌ {regRes.Error}";
                return;
            }

            if (!string.Equals(regRes.Data, SelectedDeviceRoleOption, StringComparison.OrdinalIgnoreCase))
            {
                var roleRes = await _pairingService.UpdateDeviceRoleAsync(StationId, settings.MachineId, SelectedDeviceRoleOption);
                if (!roleRes.Success)
                {
                    DeviceManagementStatusMessage = $"❌ {roleRes.Error}";
                    await LoadStationDevicesAsync();
                    return;
                }
            }

            CurrentComputerRoleDisplay = SelectedDeviceRoleOption;
            DeviceManagementStatusMessage = $"✅ Workstation role set to '{SelectedDeviceRoleOption}'.";
            await LoadStationDevicesAsync();
            return;
        }

        await _syncConfigService.SetDeviceAuthorizationAndRoleAsync(true, null, SelectedDeviceRoleOption);
        CurrentComputerRoleDisplay = SelectedDeviceRoleOption;
        if (_capabilityService != null)
        {
            await _capabilityService.RefreshAsync();
        }
        DeviceManagementStatusMessage = $"✅ Local workstation role set to '{SelectedDeviceRoleOption}'.";
    }

    [RelayCommand]
    public async Task RevokeSelectedDeviceAsync()
    {
        if (_pairingService == null || SelectedStationDevice == null)
        {
            DeviceManagementStatusMessage = "❌ Select a workstation first.";
            return;
        }

        DeviceManagementStatusMessage = $"⏳ Revoking '{SelectedStationDevice.MachineName}'...";
        var res = await _pairingService.SetDeviceAuthorizationAsync(StationId, SelectedStationDevice.MachineId, false, "Revoked in Developer Control Center");
        if (res.Success)
        {
            DeviceManagementStatusMessage = $"✅ Revoked access for '{SelectedStationDevice.MachineName}'.";
            await LoadStationDevicesAsync();
        }
        else
        {
            DeviceManagementStatusMessage = $"❌ {res.Error}";
        }
    }

    [RelayCommand]
    public async Task ReauthorizeSelectedDeviceAsync()
    {
        if (_pairingService == null || SelectedStationDevice == null)
        {
            DeviceManagementStatusMessage = "❌ Select a workstation first.";
            return;
        }

        DeviceManagementStatusMessage = $"⏳ Re-authorizing '{SelectedStationDevice.MachineName}'...";
        var res = await _pairingService.SetDeviceAuthorizationAsync(StationId, SelectedStationDevice.MachineId, true, null);
        if (res.Success)
        {
            DeviceManagementStatusMessage = $"✅ Re-authorized '{SelectedStationDevice.MachineName}'.";
            await LoadStationDevicesAsync();
        }
        else
        {
            DeviceManagementStatusMessage = $"❌ {res.Error}";
        }
    }

    private void RefreshDeveloperCloudSessionState()
    {
        var devSess = _operatorSessionService?.CurrentDeveloperSession;
        IsDeveloperCloudAuthenticated = devSess != null;
        DeveloperCloudStatusMessage = devSess != null
            ? $"✅ Developer Cloud Session active ({devSess.Email}, expires {devSess.ExpiresAtUtc.ToLocalTime():HH:mm})"
            : "Not signed in — role assignment, revocation, and re-authorization work directly from the Primary PC without Cloud sign-in.";
    }

    [RelayCommand]
    public async Task SignInDeveloperCloudAsync()
    {
        if (_operatorSessionService == null)
        {
            DeveloperCloudStatusMessage = "❌ Cloud session service is not available.";
            return;
        }

        var settings = await _syncConfigService.GetSettingsAsync();
        var effectiveUrl = !string.IsNullOrWhiteSpace(SupabaseUrl) ? SupabaseUrl : settings.SupabaseUrl;
        var effectiveKey = !string.IsNullOrWhiteSpace(SupabaseApiKey)
            ? SupabaseApiKey
            : (!string.IsNullOrWhiteSpace(settings.SupabaseApiKey) ? settings.SupabaseApiKey : settings.PortableRecoveredApiKey);

        var authRes = await _operatorSessionService.AuthenticateDeveloperAsync(
            effectiveUrl,
            effectiveKey,
            DeveloperCloudEmail,
            DeveloperCloudPassword);
        DeveloperCloudPassword = string.Empty;

        if (authRes.Success)
        {
            RefreshDeveloperCloudSessionState();
            await LoadStationDevicesAsync();
        }
        else
        {
            IsDeveloperCloudAuthenticated = false;
            DeveloperCloudStatusMessage = $"❌ {authRes.Error}";
        }
    }

    [RelayCommand]
    public void SignOutDeveloperCloud()
    {
        DeveloperCloudPassword = string.Empty;
        _operatorSessionService?.ClearDeveloperSession();
        RefreshDeveloperCloudSessionState();
    }

    [RelayCommand]
    public Task SyncEnrollStationOperatorsAsync()
        => SyncEnrollStationOperatorsCoreAsync();

    public async Task<Result<OperatorEnrollmentReport>> SyncEnrollStationOperatorsCoreAsync(
        IReadOnlyDictionary<string, string>? suppliedOperatorPins = null)
    {
        OperatorEnrollmentResults.Clear();
        OperatorEnrollmentStatusMessage = string.Empty;

        try
        {
            if (_authService == null || _authService.CurrentUser == null || !_authService.IsDeveloper)
            {
                const string msg = "Only an authenticated Developer can sync or enroll station operators.";
                OperatorEnrollmentStatusMessage = $"❌ {msg}";
                return Result<OperatorEnrollmentReport>.Fail(msg);
            }

            if (_operatorSessionService?.CurrentDeveloperSession == null)
            {
                const string msg = "Developer Cloud Auth session is required before enrolling station operators.";
                OperatorEnrollmentStatusMessage = $"❌ {msg}";
                return Result<OperatorEnrollmentReport>.Fail(msg);
            }

            if (_pairingService == null || _userRepo == null)
            {
                const string msg = "Pairing or user repository service is unavailable.";
                OperatorEnrollmentStatusMessage = $"❌ {msg}";
                return Result<OperatorEnrollmentReport>.Fail(msg);
            }

            var usersResult = await _userRepo.GetAllUsersAsync();
            if (!usersResult.Success || usersResult.Data == null)
            {
                var err = usersResult.Error ?? "Failed to load local station users.";
                OperatorEnrollmentStatusMessage = $"❌ {err}";
                return Result<OperatorEnrollmentReport>.Fail(err);
            }

            // Query existing cloud StationOperators metadata (read-only; falls back cleanly if older Edge Function returns UNSUPPORTED_ACTION)
            var cloudOps = new Dictionary<string, CloudOperatorMetadata>(StringComparer.OrdinalIgnoreCase);
            var listRes = await _pairingService.ListStationOperatorsAsync();
            if (listRes.Success && listRes.Data != null)
            {
                foreach (var c in listRes.Data)
                {
                    var key = !string.IsNullOrWhiteSpace(c.UsernameNorm)
                        ? c.UsernameNorm.Trim().ToLowerInvariant()
                        : c.DisplayUsername.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(key))
                    {
                        cloudOps[key] = c;
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(listRes.Error) &&
                     !listRes.Error.Contains("Unsupported action", StringComparison.OrdinalIgnoreCase))
            {
                OperatorEnrollmentStatusMessage = $"❌ {listRes.Error}";
                return Result<OperatorEnrollmentReport>.Fail(listRes.Error);
            }

            var pinMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (suppliedOperatorPins != null)
            {
                foreach (var kv in suppliedOperatorPins)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                    {
                        pinMap[kv.Key.Trim()] = kv.Value;
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(OperatorEnrollmentUsername) && !string.IsNullOrEmpty(OperatorEnrollmentPin))
            {
                pinMap[OperatorEnrollmentUsername.Trim()] = OperatorEnrollmentPin;
            }

            var toSync = new List<(string Username, string Role, bool IsActive, string? Pin)>();
            var reportItems = new List<OperatorEnrollmentItemResult>();

            foreach (var u in usersResult.Data.OrderBy(x => x.Username, StringComparer.OrdinalIgnoreCase))
            {
                var uname = (u.Username ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(uname)) continue;

                if (u.IsDeveloper || string.Equals(u.Role, "Developer", StringComparison.OrdinalIgnoreCase))
                {
                    reportItems.Add(new OperatorEnrollmentItemResult(uname, "skipped", "Developer accounts use Developer Cloud Auth JWT and are never enrolled in StationOperators."));
                    continue;
                }

                var mappedRole = string.Equals(u.Role, "Owner", StringComparison.OrdinalIgnoreCase)
                    ? "Owner"
                    : (string.Equals(u.Role, "Manager", StringComparison.OrdinalIgnoreCase) || string.Equals(u.Role, "Admin", StringComparison.OrdinalIgnoreCase))
                        ? "Manager"
                        : null;

                if (mappedRole == null)
                {
                    reportItems.Add(new OperatorEnrollmentItemResult(uname, "skipped", $"Role '{u.Role}' is not authorized for cloud operator PIN authentication."));
                    continue;
                }

                var normUser = uname.ToLowerInvariant();
                cloudOps.TryGetValue(normUser, out var existingCloud);
                bool hasCloudVerifier = existingCloud?.HasVerifier == true;

                if (!u.IsActive)
                {
                    if (existingCloud != null && existingCloud.IsActive)
                    {
                        toSync.Add((uname, mappedRole, false, null));
                    }
                    else
                    {
                        reportItems.Add(new OperatorEnrollmentItemResult(uname, "skipped", "Account is inactive/disabled locally."));
                    }
                    continue;
                }

                if (pinMap.TryGetValue(uname, out var suppliedPin))
                {
                    if (string.IsNullOrEmpty(u.PinHash) || !BCrypt.Net.BCrypt.Verify(suppliedPin, u.PinHash))
                    {
                        reportItems.Add(new OperatorEnrollmentItemResult(uname, "failed", "Supplied PIN does not match local account PIN hash."));
                        continue;
                    }
                    toSync.Add((uname, mappedRole, true, suppliedPin));
                    continue;
                }

                if (hasCloudVerifier)
                {
                    toSync.Add((uname, mappedRole, true, null));
                }
                else
                {
                    reportItems.Add(new OperatorEnrollmentItemResult(uname, "skipped", "Not yet enrolled in cloud StationOperators; enter this operator's current PIN or use Reset PIN to enroll."));
                }
            }

            int syncedCount = 0;
            if (toSync.Count > 0)
            {
                var syncRes = await _pairingService.SyncStationOperatorsDetailedAsync(toSync);
                if (!syncRes.Success || syncRes.Data == null)
                {
                    var err = syncRes.Error ?? "Failed to sync station operators.";
                    foreach (var op in toSync)
                    {
                        reportItems.Add(new OperatorEnrollmentItemResult(op.Username, "failed", err));
                    }
                    foreach (var item in reportItems)
                    {
                        OperatorEnrollmentResults.Add(item);
                    }
                    OperatorEnrollmentStatusMessage = $"❌ {err}";
                    return Result<OperatorEnrollmentReport>.Fail(err);
                }

                syncedCount = syncRes.Data.SyncedCount;
                reportItems.AddRange(syncRes.Data.Items);
            }

            foreach (var item in reportItems)
            {
                OperatorEnrollmentResults.Add(item);
            }

            int enrolledCount = reportItems.Count(i => string.Equals(i.Status, "enrolled", StringComparison.OrdinalIgnoreCase));
            int updatedCount = reportItems.Count(i => string.Equals(i.Status, "updated", StringComparison.OrdinalIgnoreCase) || string.Equals(i.Status, "deactivated", StringComparison.OrdinalIgnoreCase));
            int skippedCount = reportItems.Count(i => string.Equals(i.Status, "skipped", StringComparison.OrdinalIgnoreCase));
            int failedCount = reportItems.Count(i => string.Equals(i.Status, "failed", StringComparison.OrdinalIgnoreCase));

            var finalReport = new OperatorEnrollmentReport(
                syncedCount, enrolledCount, updatedCount, skippedCount, failedCount, reportItems);

            OperatorEnrollmentStatusMessage = failedCount > 0
                ? $"⚠️ Operator enrollment completed with {failedCount} failure(s): Enrolled={enrolledCount}, Verified/Updated={updatedCount}, Skipped={skippedCount}, Failed={failedCount}."
                : $"✅ Operator sync complete: Enrolled={enrolledCount}, Verified/Updated={updatedCount}, Skipped={skippedCount}.";

            return Result<OperatorEnrollmentReport>.Ok(finalReport);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to sync/enroll station operators");
            OperatorEnrollmentStatusMessage = $"❌ Operator enrollment error: {ex.Message}";
            return Result<OperatorEnrollmentReport>.Fail(ex.Message);
        }
        finally
        {
            OperatorEnrollmentPin = string.Empty;
        }
    }

    [RelayCommand]
    public async Task RotateCurrentDeviceKeyAsync()
    {
        if (_pairingService == null) return;
        DeviceManagementStatusMessage = "⏳ Rotating workstation ECDSA P-256 keypair...";
        var res = await _pairingService.RotateDeviceKeyAsync();
        DeviceManagementStatusMessage = res.Success
            ? "✅ Workstation ECDSA keypair rotated and registered on server."
            : $"❌ {res.Error}";
    }
}

public partial class HistoricalIntegrityFindingVm : ObservableObject
{
    private readonly Action _onSelectionChanged;
    public HistoricalIntegrityFinding Model { get; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private HistoricalRepairAction _selectedDirectAction;
    [ObservableProperty] private HistoricalCandidateParentOption? _selectedDirectParent;
    [ObservableProperty] private bool _clearConnectedPumpWithRepair;

    public List<HistoricalRepairAction> AvailableDirectActions { get; } = new();
    public ObservableCollection<ManualNozzleReviewRowVm> EditableNozzleRows { get; } = new();

    public HistoricalIntegrityFindingVm(HistoricalIntegrityFinding model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;

        if (model.IsAutoRepairEligible && model.ProposedAction != HistoricalRepairAction.NoneManualReview)
        {
            AvailableDirectActions.Add(model.ProposedAction);
            _selectedDirectAction = model.ProposedAction;
        }
        else
        {
            if (model.AvailableManualActions.Count > 0)
                AvailableDirectActions.AddRange(model.AvailableManualActions);
            else
                AvailableDirectActions.Add(HistoricalRepairAction.RecalculateStoredFinancialHeader);

            _selectedDirectParent = model.CandidateParentEntries.FirstOrDefault(c => c.SameShift && c.SameDsmName)
                ?? model.CandidateParentEntries.FirstOrDefault();

            if (model.ManualApproval?.ApprovedAction is HistoricalRepairAction ma && ma != HistoricalRepairAction.NoneManualReview)
            {
                _selectedDirectAction = ma;
            }
            else
            {
                _selectedDirectAction = PickDefaultDirectAction(model, _selectedDirectParent);
            }
        }

        // Pre-populate editable nozzle rows and smart delete flags for foreign / duplicate rows
        var seenDuplicateNozzles = new HashSet<int>();
        var orderedNozzles = model.ActualNozzles
            .OrderBy(n => n.NozzleNumber)
            .ThenByDescending(n => !string.IsNullOrWhiteSpace(n.RemoteGuid))
            .ThenBy(n => n.NozzleReadingId);

        foreach (var nr in orderedNozzles)
        {
            bool markDelete = model.ManualApproval?.OverrideSpec?.VerifiedNozzleReadingIdsToDelete.Contains(nr.NozzleReadingId) == true;
            if (!markDelete && !nr.IsInEntryPumpScope && model.Category == HistoricalIntegrityCategory.ForeignNozzleReadingsAttached)
            {
                markDelete = true;
            }
            else if (!markDelete && nr.IsDuplicateNozzleNumber && !seenDuplicateNozzles.Add(nr.NozzleNumber))
            {
                // Keep first row of duplicate nozzle group as survivor, mark extra rows
                markDelete = true;
            }

            EditableNozzleRows.Add(new ManualNozzleReviewRowVm(nr, () => OnPropertyChanged(nameof(DirectActionSummary)))
            {
                IsMarkedForDeletion = markDelete
            });
        }
    }

    private static HistoricalRepairAction PickDefaultDirectAction(HistoricalIntegrityFinding model, HistoricalCandidateParentOption? bestParent)
    {
        return model.Category switch
        {
            HistoricalIntegrityCategory.MismatchedOrDuplicateSlaveLink or HistoricalIntegrityCategory.SelfReferencingSlave
                => (bestParent != null && bestParent.SameDsmName && bestParent.SameShift && (bestParent.PumpConfiguredOnPrimary || !bestParent.ConnectedPumpId.HasValue))
                    ? HistoricalRepairAction.RelinkSlaveToVerifiedPrimary
                    : HistoricalRepairAction.UnlinkSlaveToStandalone,
            HistoricalIntegrityCategory.StaleConnectedPumpMetadata => HistoricalRepairAction.ClearStaleConnectedPumpMetadata,
            HistoricalIntegrityCategory.ForeignNozzleReadingsAttached => model.AvailableManualActions.Contains(HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump)
                ? HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump
                : HistoricalRepairAction.DeleteForeignNozzleReadings,
            HistoricalIntegrityCategory.DuplicateNozzleRowsInEntry => HistoricalRepairAction.DeduplicateIdenticalNozzleRows,
            HistoricalIntegrityCategory.FaultyAutoConnectedPump => HistoricalRepairAction.DetachConnectedPumpAndRecalculate,
            _ => HistoricalRepairAction.RecalculateStoredFinancialHeader
        };
    }

    partial void OnSelectedDirectActionChanged(HistoricalRepairAction value)
    {
        OnPropertyChanged(nameof(ApprovedActionLabel));
        OnPropertyChanged(nameof(DirectActionSummary));
    }

    partial void OnSelectedDirectParentChanged(HistoricalCandidateParentOption? value)
    {
        OnPropertyChanged(nameof(DirectActionSummary));
    }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && !Model.CanSelectForRepair)
        {
            _isSelected = false;
            OnPropertyChanged(nameof(IsSelected));
            return;
        }
        _onSelectionChanged();
    }

    public ManualRepairOverrideSpec BuildDirectUserOverride()
    {
        var act = SelectedDirectAction;
        bool clearConn = ClearConnectedPumpWithRepair ||
            act == HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump ||
            act == HistoricalRepairAction.ClearStaleConnectedPumpMetadata;

        var spec = new ManualRepairOverrideSpec
        {
            ApprovedAction = act,
            VerifiedParentEntryId = SelectedDirectParent?.DsmEntryId,
            VerifiedParentRemoteGuid = SelectedDirectParent?.RemoteGuid,
            VerifiedNozzleReadingIdsToDelete = EditableNozzleRows.Where(r => r.IsMarkedForDeletion).Select(r => r.NozzleReadingId).ToList(),
            UpdateConnectedPumpMetadata = clearConn,
            VerifiedConnectedPumpId = clearConn ? null : Model.StoredConnectedPumpId,
            VerifiedConnectedPumpIdsJson = clearConn ? null : Model.StoredConnectedPumpIdsJson,
            SecondaryFinancialConfirmation = true
        };

        if (act == HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings)
        {
            spec.VerifiedNozzleReplacements = EditableNozzleRows
                .Where(r => r.HasModifiedMeterValues && !r.IsMarkedForDeletion)
                .Select(r => new VerifiedNozzleReplacementSpec
                {
                    NozzleReadingId = r.NozzleReadingId,
                    NozzleNumber = r.NozzleNumber,
                    OpeningReading = r.EditOpeningReading,
                    ClosingReading = r.EditClosingReading,
                    Rate = r.EditRate
                })
                .ToList();
        }

        return spec;
    }

    public string DirectActionSummary => SelectedDirectAction switch
    {
        HistoricalRepairAction.RelinkSlaveToVerifiedPrimary or HistoricalRepairAction.RelinkSelfReferencingSlave
            => SelectedDirectParent != null
                ? $"Relink to #{SelectedDirectParent.DsmEntryId} (Pump {SelectedDirectParent.PumpId} {SelectedDirectParent.DsmName})"
                : "Relink (select parent below)",
        HistoricalRepairAction.UnlinkSlaveToStandalone => "Unlink Slave (clear ReconciledToPumpId)",
        HistoricalRepairAction.DeleteVerifiedSlaveEntry => $"Delete Slave DsmEntry #{Model.DsmEntryId} + tombstones",
        HistoricalRepairAction.RecalculateStoredFinancialHeader => $"Recalculate GrossSales -> ₹{(Model.ExpectedSummaryGrossSales ?? Model.StoredHeaderGrossSales):N2} (TotalCollection preserved)",
        HistoricalRepairAction.ClearStaleConnectedPumpMetadata => "Clear stale ConnectedPumpId -> NULL",
        HistoricalRepairAction.DeduplicateIdenticalNozzleRows => $"Delete {EditableNozzleRows.Count(r => r.IsMarkedForDeletion)} duplicate NozzleRow(s)",
        HistoricalRepairAction.DeleteForeignNozzleReadings => $"Delete {EditableNozzleRows.Count(r => r.IsMarkedForDeletion)} foreign NozzleRow(s)",
        HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump => $"Delete {EditableNozzleRows.Count(r => r.IsMarkedForDeletion)} foreign NozzleRow(s) + Clear ConnectedPump",
        HistoricalRepairAction.DetachConnectedPumpAndRecalculate => $"Detach Pump 2 & recalc GrossSales -> ₹{(Model.ExpectedSummaryGrossSales ?? Model.StoredHeaderGrossSales):N2} (Collection preserved)",
        _ => SelectedDirectAction.ToString()
    };

    public void NotifyReviewStateChanged()
    {
        if (!Model.CanSelectForRepair && _isSelected)
        {
            _isSelected = false;
            OnPropertyChanged(nameof(IsSelected));
        }
        OnPropertyChanged(nameof(IsSafeForAutoRepair));
        OnPropertyChanged(nameof(IsManuallyApproved));
        OnPropertyChanged(nameof(CanSelectForRepair));
        OnPropertyChanged(nameof(EligibilityLabel));
        OnPropertyChanged(nameof(ManualReviewStatusLabel));
        OnPropertyChanged(nameof(ApprovedActionLabel));
        OnPropertyChanged(nameof(ExecutionStatusLabel));
    }

    public string ShiftLabel => Model.ShiftLabel;
    public string DsmName => Model.DsmName;
    public int DsmEntryId => Model.DsmEntryId;
    public string PrimaryPumpLabel => Model.PrimaryPumpLabel;
    public string StoredConnectedLabel => Model.StoredConnectedLabel;
    public string CategoryLabel => Model.Category.ToString();
    public string SeverityLabel => Model.SeverityLabel;
    public string ConfidenceLabel => Model.ConfidenceLabel;
    public bool IsSafeForAutoRepair => Model.IsAutoRepairEligible;
    public bool IsManuallyApproved => Model.IsManuallyApproved;
    public bool CanSelectForRepair => Model.CanSelectForRepair;
    public string EligibilityLabel => IsSafeForAutoRepair ? "Safe Auto-Repair" : "Manual Review Only";
    public string ManualReviewStatusLabel => Model.ReviewStatus switch
    {
        ManualReviewStatus.PendingReview when Model.IsMarkedReviewed => "Reviewed (No Approval)",
        _ => Model.ReviewStatus.ToString()
    };
    public string ApprovedActionLabel => IsSafeForAutoRepair ? Model.ProposedAction.ToString() : SelectedDirectAction.ToString();
    public string ExecutionStatusLabel => Model.ReviewStatus switch
    {
        ManualReviewStatus.RepairApplied => "Applied",
        _ => IsSafeForAutoRepair ? "Ready (Auto)" : "Selectable (Manual)"
    };
    public decimal UnscopedSummaryGrossSales => Model.UnscopedSummaryGrossSales;
    public decimal? ExpectedSummaryGrossSales => Model.ExpectedSummaryGrossSales;
    public decimal StoredHeaderGrossSales => Model.StoredHeaderGrossSales;
    public decimal StoredHeaderTotalCollection => Model.StoredHeaderTotalCollection;
    public decimal StoredHeaderMismatch => Model.StoredHeaderMismatch;
    public string ProposedChanges => Model.ProposedChanges;
    public string Reason => Model.Reason;
    public string AmbiguityExplanation => Model.AmbiguityExplanation;
    public string MissingEvidenceSummary => Model.MissingEvidenceSummary;
    public string ActualNozzlesSummary => Model.ActualNozzlesSummary;
    public string AuditComparisonNote => Model.AuditComparisonNote;
    public string? RemoteGuid => Model.RemoteGuid;
    public int? ReconciledToPumpId => Model.ReconciledToPumpId;
    public string? ReconciledToPumpGuid => Model.ReconciledToPumpGuid;
    public string LinkedSlavesText => Model.LinkedSlaveSummaries.Count > 0 ? string.Join(" | ", Model.LinkedSlaveSummaries) : "None";
    public HistoricalContinuityContext? ContinuityContext => Model.ContinuityContext;
    public List<HistoricalNozzleOwnershipItem> ActualNozzles => Model.ActualNozzles;
}

public partial class ManualNozzleReviewRowVm : ObservableObject
{
    private readonly Action _onEdited;
    public HistoricalNozzleOwnershipItem Model { get; }

    [ObservableProperty] private bool _isMarkedForDeletion;
    [ObservableProperty] private double _editOpeningReading;
    [ObservableProperty] private double _editClosingReading;
    [ObservableProperty] private double _editRate;

    public ManualNozzleReviewRowVm(HistoricalNozzleOwnershipItem model, Action onEdited)
    {
        Model = model;
        _onEdited = onEdited;
        _editOpeningReading = model.OpeningReading;
        _editClosingReading = model.ClosingReading;
        _editRate = model.Rate;
    }

    partial void OnIsMarkedForDeletionChanged(bool value) => _onEdited();
    partial void OnEditOpeningReadingChanged(double value) { OnPropertyChanged(nameof(PreviewAmount)); _onEdited(); }
    partial void OnEditClosingReadingChanged(double value) { OnPropertyChanged(nameof(PreviewAmount)); _onEdited(); }
    partial void OnEditRateChanged(double value) { OnPropertyChanged(nameof(PreviewAmount)); _onEdited(); }

    public int NozzleReadingId => Model.NozzleReadingId;
    public int NozzleNumber => Model.NozzleNumber;
    public int PhysicalPumpId => Model.PhysicalPumpId;
    public string FuelType => Model.FuelType;
    public double OpeningReading => Model.OpeningReading;
    public double ClosingReading => Model.ClosingReading;
    public double Rate => Model.Rate;
    public double Amount => Model.Amount;
    public double PreviewAmount => Math.Max(0, Math.Round((EditClosingReading - EditOpeningReading) * EditRate, 2));
    public string OwnershipNote => Model.OwnershipNote;
    public string? RemoteGuid => Model.RemoteGuid;
    public bool HasModifiedMeterValues =>
        Math.Abs(EditOpeningReading - Model.OpeningReading) > 0.001 ||
        Math.Abs(EditClosingReading - Model.ClosingReading) > 0.001 ||
        Math.Abs(EditRate - Model.Rate) > 0.001;
}

public partial class ChildDuplicateRowVm : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    public string TableName { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public int? DsmEntryId { get; set; }
    public string PrimaryLabel { get; set; } = string.Empty;
    public string SecondaryLabel { get; set; } = string.Empty;
    public double Amount { get; set; }
    public string SyncGuid { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string MachineId { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public bool IsPossibleLegitimateRepeat { get; set; }

    public static ChildDuplicateRowVm FromModel(ChildDuplicateRowDetail d) => new()
    {
        IsSelected = false,
        TableName = d.TableName,
        EntityId = d.EntityId,
        DsmEntryId = d.DsmEntryId,
        PrimaryLabel = d.PrimaryLabel,
        SecondaryLabel = d.SecondaryLabel,
        Amount = d.Amount,
        SyncGuid = d.SyncGuid,
        CreatedAt = d.CreatedAt,
        MachineId = d.MachineId,
        Notes = d.Notes,
        IsPossibleLegitimateRepeat = d.IsPossibleLegitimateRepeat
    };
}

public class SyncReviewItemVm
{
    public int Id { get; set; }
    public string TableName { get; set; } = string.Empty;
    public int RecordId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string SyncGuid { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string ReviewReason { get; set; } = string.Empty;
}



