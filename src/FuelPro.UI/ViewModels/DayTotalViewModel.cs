using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;
using System.Windows;
using Serilog;

using FuelPro.Core.Models.AGS;

namespace FuelPro.UI.ViewModels;

public partial class DayTotalViewModel : ObservableObject, IDisposable
{
    [ObservableProperty] private ObservableCollection<NozzleGroupDto> _nozzleGroups = new();
    private readonly IShiftRepository _shiftRepo;
    private readonly IDsmEntryRepository _dsmRepo;
    private readonly IExpenseRepository _expenseRepo;
    private readonly ISettingsRepository _settingsRepo;
    private readonly IShiftFuelRateRepository _fuelRateRepo;
    private readonly IShiftAggregationService _aggregation;
    private readonly ITidCalculationService _tidService;
    private readonly IAgsInventoryService _inventoryService;
    private readonly IReportService _reportService;
    private readonly IShiftCycleService _shiftCycleService;
    private readonly ILogger _logger = Log.ForContext<DayTotalViewModel>();
    private List<DsmEntry> _allEntries = new();
    private List<Expense> _lastLoadedExpenses = new();
    private List<CreditorRepayment> _lastLoadedRepayments = new();
    private Setting? _lastLoadedSettings;

    [ObservableProperty] private DateTime _selectedDate = DateTime.Today;
    [ObservableProperty] private DateTime _startDate = DateTime.Today;
    [ObservableProperty] private DateTime _endDate = DateTime.Today;
    [ObservableProperty] private string _selectedPreset = "Today";

    public string[] Presets { get; } = { "Today", "Yesterday", "This Week", "This Month", "Last 7 Days", "Last 30 Days", "Custom" };
    [ObservableProperty] private string _selectedShift1Manager = "";
    [ObservableProperty] private string _selectedShift2Manager = "";
    [ObservableProperty] private string _selectedShift3Manager = "";
    public ObservableCollection<string> ManagerOptions { get; } = new();
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasData;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private DayReportDto? _currentReport;

    // TABLE 1: Nozzle-wise Sale
    [ObservableProperty] private ObservableCollection<NozzleSummaryRowDto> _nozzleSaleRows = new();
    [ObservableProperty] private double _totalDayFuelSaleAmount;
    [ObservableProperty] private double _totalDayLitres;
    [ObservableProperty] private double _totalHsdLitres;
    [ObservableProperty] private double _totalMsILitres;
    [ObservableProperty] private double _totalMsIILitres;
    [ObservableProperty] private double _totalMsLitres;
    [ObservableProperty] private double _totalCngLitres;

    // TABLE 2: Collections
    [ObservableProperty] private double _phonePeMorningTotal;
    [ObservableProperty] private double _phonePeNightTotal;
    [ObservableProperty] private double _phonePeCardMorningTotal;
    [ObservableProperty] private double _phonePeCardNightTotal;
    [ObservableProperty] private double _creditCardMorningTotal;
    [ObservableProperty] private double _creditCardNightTotal;
    [ObservableProperty] private double _petroCardTotal;
    [ObservableProperty] private double _phonePeTotal;
    [ObservableProperty] private double _phonePeCardTotal;
    [ObservableProperty] private double _creditCardTotal;
    [ObservableProperty] private double _bankCashTotal;
    [ObservableProperty] private double _cashInHandTotal;
    // Cash Aggregate
    [ObservableProperty] private double _cash1Total;
    [ObservableProperty] private double _cash2Total;
    [ObservableProperty] private double _totalDigital;
    [ObservableProperty] private double _totalCash;
    [ObservableProperty] private double _totalDigitalAndCash;

    // Simplified splits
    [ObservableProperty] private double _splitCash;
    [ObservableProperty] private double _splitPhonePe;
    [ObservableProperty] private double _splitUpi;
    [ObservableProperty] private double _splitPineLabsCard;
    [ObservableProperty] private double _splitCredit;
    [ObservableProperty] private double _splitOther;
    [ObservableProperty] private double _othersTotal;

    // TABLE 3: Creditors / Debtors
    [ObservableProperty] private ObservableCollection<DebitRegisterRowDto> _creditorRows = new();
    [ObservableProperty] private double _creditorsTotal;

    // TABLE 4: Expenses
    [ObservableProperty] private ObservableCollection<ExpenseRegisterRowDto> _expenseRows = new();
    [ObservableProperty] private double _expensesTotal;

    // For printing: DSM rows tagged with their shift label
    public List<(string Shift, DsmSummaryRowDto Row)> DsmPrintRows { get; private set; } = new();

    // TABLE 5: Final Reconciliation
    [ObservableProperty] private double _reconciliationTotalAmount;
    [ObservableProperty] private double _grossDaySaleTotal;
    [ObservableProperty] private double _expectedCollectionTotal;
    [ObservableProperty] private double _difference;
    [ObservableProperty] private bool _isBalanced;
    [ObservableProperty] private double _totalDsmShort;
    [ObservableProperty] private ReportLoadingState _loadingState = ReportLoadingState.Empty;
    [ObservableProperty] private string _loadingErrorMessage = "";
    private int _activeLoadSequence = 0;
    [ObservableProperty] private double _oilDefSalesTotal;
    public bool HasOilDefSales => OilDefSalesTotal > 0.005;
    [ObservableProperty] private double _manualOilSaleTotal;
    public bool HasManualOilSale => ManualOilSaleTotal > 0.005;
    [ObservableProperty] private double _manualDefSaleTotal;
    public bool HasManualDefSale => ManualDefSaleTotal > 0.005;
    [ObservableProperty] private double _reconciliationDebtorRepaymentTotal;
    public bool HasReconciliationDebtorRepayment => ReconciliationDebtorRepaymentTotal > 0.005;
    [ObservableProperty] private double _includedDebtorRepaymentsTotal;
    public bool HasIncludedDebtorRepayment => IncludedDebtorRepaymentsTotal > 0.005;
    [ObservableProperty] private double _personalLedgerTotal;
    public bool HasPersonalLedger => PersonalLedgerTotal > 0.005;
    [ObservableProperty] private double _collectionReductionTotal;
    public bool HasCollectionReduction => Math.Abs(CollectionReductionTotal) > 0.005;
    [ObservableProperty] private double _dsmSettledRepaymentsTotal;
    public bool HasDsmSettledRepayments => Math.Abs(DsmSettledRepaymentsTotal) > 0.005;
    [ObservableProperty] private ObservableCollection<DsmPersonalDebtorPrintDto> _personalDebtorRows = new();
    [ObservableProperty] private double _totalDsmLoss;
    [ObservableProperty] private ObservableCollection<CreditorRepayment> _debtorRepayments = new();
    private readonly ICreditorRepaymentRepository _repaymentRepo;
    private readonly IDsmPersonalDebtorRepository _personalDebtorRepo;
    [ObservableProperty] private double _msTesting;
    [ObservableProperty] private double _hsdTesting;
    [ObservableProperty] private double _hsdTesting2;
    [ObservableProperty] private double _cngTesting;
    [ObservableProperty] private double _msTestingLitres;
    [ObservableProperty] private double _hsdTestingLitres;
    [ObservableProperty] private double _hsdTesting2Litres;
    [ObservableProperty] private double _cngTestingLitres;
    [ObservableProperty] private string _msTestingLabel = "MS Testing";
    [ObservableProperty] private string _hsdTestingLabel = "HSD Testing I";
    [ObservableProperty] private string _hsdTesting2Label = "HSD Testing II";
    [ObservableProperty] private string _cngTestingLabel = "CNG Testing";
    [ObservableProperty] private double _totalTesting;
    public ObservableCollection<TestingSummaryItem> TestingSummaryRows { get; } = new();

    private readonly IFeatureToggleService? _featureService;
    private readonly ICollectionTypeService? _collectionTypeService;
    private readonly Action? _featureChangedHandler;
    private readonly Action? _collectionTypesChangedHandler;
    public bool IsDsmPersonalDebtorVisible => _featureService?.IsFeatureEnabled("Admin_DsmPersonalDebtor", true) ?? true;
    public bool IsUnifiedDsmEntryEnabled => _featureService?.IsFeatureEnabled("UnifiedDsmEntryEnabled", false) ?? false;
    public bool IsShiftUiVisible => !IsUnifiedDsmEntryEnabled;
    public bool IncludeDebtorRepaymentInTotal => _featureService?.IsFeatureEnabled("Reconciliation_IncludeDebtorRepayment", false) ?? false;
    public string DebtorRepaymentHeaderTitle => IsUnifiedDsmEntryEnabled ? "3b. Debtor Repayment" : "3b. Day Debtor Recoveries (Collections)";
    public string DebtorRepaymentReconciliationLabel => IncludeDebtorRepaymentInTotal ? "Debtor Repayment" : "Debtor Repayment (Reference Only)";
    public string PersonalLedgerTitle => _featureService?.GetFeatureDisplayName("Operations_PersonalLedger", "Personal Ledger") ?? "Personal Ledger";
    public string PersonalLedgerRegisterHeader => $"4b. {PersonalLedgerTitle} Register";

    [ObservableProperty] private string _phonePeDisplayName = "PhonePe Direct";
    [ObservableProperty] private string _creditCardDisplayName = "PineLabs Card";
    [ObservableProperty] private string _petroCardDisplayName = "Petro Card";
    [ObservableProperty] private ObservableCollection<DayCollectionSummaryRow> _collectionRows = new();

    public DayTotalViewModel()
    {
        _shiftRepo = App.Services?.GetService<IShiftRepository>()!;
        _dsmRepo = App.Services?.GetService<IDsmEntryRepository>()!;
        _expenseRepo = App.Services?.GetService<IExpenseRepository>()!;
        _settingsRepo = App.Services?.GetService<ISettingsRepository>()!;
        _fuelRateRepo = App.Services?.GetService<IShiftFuelRateRepository>()!;
        _aggregation = App.Services?.GetService<IShiftAggregationService>()!;
        _repaymentRepo = App.Services?.GetService<ICreditorRepaymentRepository>()!;
        _personalDebtorRepo = App.Services?.GetService<IDsmPersonalDebtorRepository>()!;
        _tidService = App.Services?.GetService<ITidCalculationService>()!;
        _inventoryService = App.Services?.GetService<IAgsInventoryService>()!;
        _reportService = App.Services?.GetService<IReportService>()!;
        _shiftCycleService = App.Services?.GetService<IShiftCycleService>() ?? new ShiftCycleService();
        _featureService = App.Services?.GetService<IFeatureToggleService>()!;
        _collectionTypeService = App.Services?.GetService<ICollectionTypeService>();

        if (_featureService != null)
        {
            _featureChangedHandler = () =>
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    dispatcher.BeginInvoke(() =>
                    {
                        OnPropertyChanged(nameof(IsDsmPersonalDebtorVisible));
                        OnPropertyChanged(nameof(IsUnifiedDsmEntryEnabled));
                        OnPropertyChanged(nameof(IsShiftUiVisible));
                        OnPropertyChanged(nameof(IncludeDebtorRepaymentInTotal));
                        OnPropertyChanged(nameof(DebtorRepaymentHeaderTitle));
                        OnPropertyChanged(nameof(DebtorRepaymentReconciliationLabel));
                        OnPropertyChanged(nameof(PersonalLedgerTitle));
                        OnPropertyChanged(nameof(PersonalLedgerRegisterHeader));
                    });
                }
                else
                {
                    OnPropertyChanged(nameof(IsDsmPersonalDebtorVisible));
                    OnPropertyChanged(nameof(PersonalLedgerTitle));
                    OnPropertyChanged(nameof(PersonalLedgerRegisterHeader));
                }
            };
            _featureService.FeatureConfigurationChanged += _featureChangedHandler;
        }

        if (_collectionTypeService != null)
        {
            _collectionTypesChangedHandler = () =>
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    dispatcher.BeginInvoke(async () => await UpdateCollectionDisplayNamesAsync());
                }
                else
                {
                    _ = UpdateCollectionDisplayNamesAsync();
                }
            };
            _collectionTypeService.CollectionTypesChanged += _collectionTypesChangedHandler;
        }
        _ = UpdateCollectionDisplayNamesAsync();

        if (App.Services != null)
        {
            DsmEntryService.DsmEntryChanged += OnDataChanged;
            DsmEntryService.DebtorChanged += OnDataChanged;
            DsmEntryService.StationConfigurationChanged += OnDataChanged;
        }
    }

    private async Task UpdateCollectionDisplayNamesAsync()
    {
        if (_collectionTypeService == null) return;
        try
        {
            var types = await _collectionTypeService.GetActiveCollectionTypesAsync();
            var ph = types.FirstOrDefault(c => string.Equals(c.Code, "PHONEPE", StringComparison.OrdinalIgnoreCase));
            var cc = types.FirstOrDefault(c => {
                var nc = c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "";
                return nc.Contains("CREDITCARD") || nc.Contains("CREDITDEBITCARD") || nc == "CARD";
            });
            var pc = types.FirstOrDefault(c => string.Equals(c.Code, "PETROCARD", StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(c.Code, "PETRO_CARD", StringComparison.OrdinalIgnoreCase));

            PhonePeDisplayName = ph?.DisplayName ?? "PhonePe Direct";
            CreditCardDisplayName = cc?.DisplayName ?? "Credit / Debit Card";
            PetroCardDisplayName = pc?.DisplayName ?? "Petro Card";
        }
        catch { }
    }

    private int _pendingReloadQueued;

    private void OnDataChanged()
    {
        if (_shiftRepo == null) return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished && dispatcher.Thread.IsAlive)
        {
            if (System.Threading.Interlocked.Exchange(ref _pendingReloadQueued, 1) == 0)
            {
                dispatcher.InvokeAsync(async () =>
                {
                    System.Threading.Interlocked.Exchange(ref _pendingReloadQueued, 0);
                    await LoadDayDataAsync();
                });
            }
        }
        else
        {
            _ = LoadDayDataAsync();
        }
    }

    public void Dispose()
    {
        if (_featureService != null && _featureChangedHandler != null)
        {
            _featureService.FeatureConfigurationChanged -= _featureChangedHandler;
        }
        if (_collectionTypeService != null && _collectionTypesChangedHandler != null)
        {
            _collectionTypeService.CollectionTypesChanged -= _collectionTypesChangedHandler;
        }
        DsmEntryService.DsmEntryChanged -= OnDataChanged;
        DsmEntryService.DebtorChanged -= OnDataChanged;
        DsmEntryService.StationConfigurationChanged -= OnDataChanged;
        GC.SuppressFinalize(this);
    }

    private bool _isUpdatingPreset;

    partial void OnSelectedDateChanged(DateTime value)
    {
        if (!_isUpdatingPreset)
        {
            _isUpdatingPreset = true;
            StartDate = value;
            EndDate = value;
            _isUpdatingPreset = false;
            _ = LoadDayDataAsync();
        }
    }

    partial void OnSelectedPresetChanged(string value)
    {
        if (value == "Custom") return;

        _isUpdatingPreset = true;
        var today = DateTime.Today;
        DateTime newStart = today;
        DateTime newEnd = today;
        switch (value)
        {
            case "Today":
                newStart = today;
                newEnd = today;
                break;
            case "Yesterday":
                newStart = today.AddDays(-1);
                newEnd = today.AddDays(-1);
                break;
            case "This Week":
                int diff = (7 + (today.DayOfWeek - DayOfWeek.Monday)) % 7;
                newStart = today.AddDays(-1 * diff).Date;
                newEnd = today;
                break;
            case "This Month":
                newStart = new DateTime(today.Year, today.Month, 1);
                newEnd = today;
                break;
            case "Last 7 Days":
                newStart = today.AddDays(-6);
                newEnd = today;
                break;
            case "Last 30 Days":
                newStart = today.AddDays(-29);
                newEnd = today;
                break;
        }

        StartDate = newStart;
        EndDate = newEnd;
        SelectedDate = newEnd;
        _isUpdatingPreset = false;

        _ = LoadDayDataAsync();
    }

    partial void OnStartDateChanged(DateTime value)
    {
        if (!_isUpdatingPreset)
        {
            SelectedPreset = "Custom";
            _ = LoadDayDataAsync();
        }
    }

    partial void OnEndDateChanged(DateTime value)
    {
        SelectedDate = value;
        if (!_isUpdatingPreset)
        {
            SelectedPreset = "Custom";
            _ = LoadDayDataAsync();
        }
    }

    partial void OnSelectedShift1ManagerChanged(string value)
    {
        if (CurrentReport != null) CurrentReport.Shift1Manager = value;
    }

    partial void OnSelectedShift2ManagerChanged(string value)
    {
        if (CurrentReport != null) CurrentReport.Shift2Manager = value;
    }

    partial void OnSelectedShift3ManagerChanged(string value)
    {
        if (CurrentReport != null) CurrentReport.Shift3Manager = value;
    }

    [RelayCommand]
    private async Task LoadDayDataAsync()
    {
        IsLoading = true;
        StatusMessage = "";
        HasData = false;
        CurrentReport = null;
        int currentSeq = System.Threading.Interlocked.Increment(ref _activeLoadSequence);
        LoadingState = ReportLoadingState.Loading;
        LoadingErrorMessage = "";
        try
        {
            // Run independent queries in parallel
            var entriesTask = _dsmRepo.GetEntriesForDateRangeAsync(StartDate.Date, EndDate.Date.AddDays(1));
            var shiftsTask = _shiftRepo.GetShiftsByDateRangeAsync(StartDate.Date, EndDate.Date.AddDays(1));
            var repaymentsTask = _repaymentRepo.GetByDateRangeAsync(StartDate.Date, EndDate.Date.AddDays(1));
            var pdRepaymentsTask = _personalDebtorRepo.GetRepaymentsByDateRangeAsync(StartDate.Date, EndDate.Date.AddDays(1));
            var settingsTask = _settingsRepo.GetSettingsAsync();

            var shiftsResult = await shiftsTask;
            if (currentSeq != _activeLoadSequence) return;
            var shifts = shiftsResult.Success && shiftsResult.Data != null ? shiftsResult.Data : new List<Shift>();
            var todayShifts = shifts.Where(s => s.ShiftDate.Date >= StartDate.Date && s.ShiftDate.Date <= EndDate.Date).ToList();
            var todayShiftIds = todayShifts.Select(s => s.ShiftId).ToList();

            var expTask = _expenseRepo.GetExpensesByShiftIdsAsync(todayShiftIds);

            await Task.WhenAll(entriesTask, expTask, repaymentsTask, pdRepaymentsTask, settingsTask);
            if (currentSeq != _activeLoadSequence) return;

            var entriesResult = await entriesTask;
            var allEntries = entriesResult.Success && entriesResult.Data != null ? entriesResult.Data : new List<DsmEntry>();

            var expResult = await expTask;
            var allExpenses = expResult.Success && expResult.Data != null ? expResult.Data : new List<Expense>();

            if (allEntries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= StartDate.Date && e.Shift.ShiftDate.Date <= EndDate.Date).Count() == 0)
            {
                LoadingState = ReportLoadingState.Empty;
                StatusMessage = "No entries found for this date range.";
                ClearAll();
                return;
            }

            _allEntries = allEntries;
            _lastLoadedExpenses = allExpenses;
            DsmPrintRows = new List<(string Shift, DsmSummaryRowDto Row)>();

            // Load repayments for today + 1 day
            DebtorRepayments.Clear();
            var repaymentsRes = await repaymentsTask;
            var repayments = repaymentsRes.Success && repaymentsRes.Data != null 
                ? repaymentsRes.Data.Where(r => !r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)).ToList() 
                : new List<CreditorRepayment>();

            var pdRepaymentsRes = await pdRepaymentsTask;
            var pdRepayments = pdRepaymentsRes.Success && pdRepaymentsRes.Data != null 
                ? pdRepaymentsRes.Data 
                : new List<DsmPersonalDebtorRepayment>();

            foreach (var dsmRep in pdRepayments)
            {
                var dsmName = dsmRep.DsmPersonalDebtor?.DsmName ?? "DSM";
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(dsmRep.CardTid)) parts.Add($"TID: {dsmRep.CardTid}");
                if (!string.IsNullOrWhiteSpace(dsmRep.CardBatch)) parts.Add($"Batch: {dsmRep.CardBatch}");
                string refDisplay = string.Join(", ", parts);

                string? shiftType = dsmRep.Shift?.ShiftType;
                repayments.Add(new CreditorRepayment
                {
                    CreditorRepaymentId = dsmRep.Id,
                    CreditorName = $"DSM Loss ({dsmName})",
                    RepaymentDate = dsmRep.Date,
                    Amount = dsmRep.Amount,
                    PaymentMode = dsmRep.PaymentMethod ?? "Cash",
                    CardTid = dsmRep.CardTid ?? "",
                    CardBatch = dsmRep.CardBatch ?? "",
                    ShiftNumber = shiftType
                });
            }

            // Only add today's repayments to the UI list of debtor repayments on-screen (tomorrow's Shift A repayments are silently aggregated into the report)
            foreach (var r in repayments.Where(x => x.RepaymentDate.Date >= StartDate.Date && x.RepaymentDate.Date <= EndDate.Date))
            {
                DebtorRepayments.Add(r);
            }

            _lastLoadedRepayments = repayments;
            var settingsRes = await settingsTask;
            var settings = settingsRes.Success && settingsRes.Data != null ? settingsRes.Data : null;
            _lastLoadedSettings = settings;
            double defaultHsd = settings != null ? settings.HsdRate : 90.35;
            double defaultMsI = settings != null ? settings.MsIRate : 103.81;
            double defaultMsII = settings != null ? settings.MsIIRate : 103.81;
            double defaultCng = settings != null ? settings.CngRate : 85.0;
            string stationName = settings != null && !string.IsNullOrWhiteSpace(settings.PumpStationName) ? settings.PumpStationName : "Mitali Service Station";

            var report = _reportService.CalculateDayReport(
                StartDate,
                EndDate,
                _allEntries,
                allExpenses,
                repayments,
                defaultHsd, defaultMsI, defaultMsII, defaultCng,
                stationName);

            ReportReconciliationHelper.EnsureDayReportReconciliationParity(report);

            // Populate DsmPrintRows from report
            foreach (var r in report.DsmSummaryRows)
            {
                var entry = allEntries.FirstOrDefault(e => e.DsmName == r.DsmName && e.PumpId == r.PumpId && e.Shift?.ShiftType == r.Shift && e.Shift.ShiftDate.Date >= StartDate.Date && e.Shift.ShiftDate.Date <= EndDate.Date);
                if (entry == null)
                {
                    entry = allEntries.FirstOrDefault(e => e.DsmName == r.DsmName && e.PumpId == r.PumpId && e.Shift?.ShiftType == r.Shift && e.Shift.ShiftDate.Date == EndDate.Date.AddDays(1));
                }
                var shiftLabel = entry?.Shift != null ? $"{entry.Shift.ShiftDate:dd/MM} {r.Shift}" : $"Unknown {r.Shift}";
                DsmPrintRows.Add((shiftLabel, r));
            }

            CurrentReport = report;

            if (settings != null)
            {
                ManagerOptions.Clear();
                if (!string.IsNullOrWhiteSpace(settings.Shift1Manager)) ManagerOptions.Add(settings.Shift1Manager.Trim());
                if (!string.IsNullOrWhiteSpace(settings.Shift2Manager)) ManagerOptions.Add(settings.Shift2Manager.Trim());
                if (!string.IsNullOrWhiteSpace(settings.Shift3Manager)) ManagerOptions.Add(settings.Shift3Manager.Trim());

                if (string.IsNullOrWhiteSpace(SelectedShift1Manager))
                    SelectedShift1Manager = settings.Shift1Manager ?? "";
                if (string.IsNullOrWhiteSpace(SelectedShift2Manager))
                    SelectedShift2Manager = settings.Shift2Manager ?? "";
                if (string.IsNullOrWhiteSpace(SelectedShift3Manager))
                    SelectedShift3Manager = settings.Shift3Manager ?? "";
            }
            if (CurrentReport != null)
            {
                CurrentReport.Shift1Manager = SelectedShift1Manager;
                CurrentReport.Shift2Manager = SelectedShift2Manager;
                CurrentReport.Shift3Manager = SelectedShift3Manager;
            }

            // 1. Calculate Nozzle-wise Sale (filtered strictly to date range)
            var todayEntries = allEntries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= StartDate.Date && e.Shift.ShiftDate.Date <= EndDate.Date).ToList();
            CalculateNozzleWiseSale(todayEntries);

            var dsrSource = report.DsrFuelSales ?? report.FuelSales;

            TotalDayFuelSaleAmount = report.DsrFuelSales != null ? report.DsrTotalFuelAmount : report.TotalFuelAmount;
            TotalDayLitres = report.DsrFuelSales != null ? report.DsrTotalFuelLitres : report.TotalFuelLitres;
            TotalHsdLitres = dsrSource
                .Where(f => string.Equals(f.FuelType, "HSD", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "Diesel", StringComparison.OrdinalIgnoreCase) ||
                            (f.Description != null && f.Description.Contains("HSD", StringComparison.OrdinalIgnoreCase)))
                .Sum(f => f.Litres);

            TotalMsILitres = dsrSource
                .Where(f => (string.Equals(f.FuelType, "MS-I", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(f.FuelType, "MS", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(f.FuelType, "Petrol", StringComparison.OrdinalIgnoreCase) ||
                             (f.Description != null && (f.Description.Contains("MS", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("Petrol", StringComparison.OrdinalIgnoreCase))))
                            && !string.Equals(f.FuelType, "SPEED", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(f.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(f.FuelType, "MS-2", StringComparison.OrdinalIgnoreCase)
                            && !(f.Description != null && (f.Description.Contains("SPEED", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("MS-II", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("MS II", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("20KL II", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("XP", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("Power", StringComparison.OrdinalIgnoreCase))))
                .Sum(f => f.Litres);

            TotalMsIILitres = dsrSource
                .Where(f => string.Equals(f.FuelType, "SPEED", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "Power", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "XP", StringComparison.OrdinalIgnoreCase) ||
                            (f.Description != null && (f.Description.Contains("SPEED", StringComparison.OrdinalIgnoreCase) ||
                                                       f.Description.Contains("XP", StringComparison.OrdinalIgnoreCase) ||
                                                       f.Description.Contains("Power", StringComparison.OrdinalIgnoreCase) ||
                                                       f.Description.Contains("20KL II", StringComparison.OrdinalIgnoreCase))))
                .Sum(f => f.Litres);

            TotalMsLitres = TotalMsILitres + TotalMsIILitres;

            TotalCngLitres = dsrSource
                .Where(f => string.Equals(f.FuelType, "CNG", StringComparison.OrdinalIgnoreCase) ||
                            (f.Description != null && f.Description.Contains("CNG", StringComparison.OrdinalIgnoreCase)))
                .Sum(f => f.Litres);

            // Rebind Creditor and Expense rows
            CreditorRows = new ObservableCollection<DebitRegisterRowDto>(report.CreditorRows);
            CreditorsTotal = report.CreditorsTotal;

            ExpenseRows = new ObservableCollection<ExpenseRegisterRowDto>(report.ExpenseRows);
            ExpensesTotal = report.ExpensesTotal;

            // Mapping dynamic collections for UI bindings
            var breakdown = report.CollectionBreakdown ?? new List<CollectionCategoryDto>();
            CollectionRows.Clear();
            double digitalTotal = 0;
            double cashTotal = 0;
            double personalLedgerTotal = 0;
            double collectionReductionTotal = 0;
            double dsmSettledRepaymentsTotal = 0;

            foreach (var c in breakdown)
            {
                string cat = c.Category;
                if (cat.Contains("Kandhare", StringComparison.OrdinalIgnoreCase) ||
                    cat.Contains("Personal Ledger", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cat, PersonalLedgerTitle, StringComparison.OrdinalIgnoreCase))
                {
                    if (!c.IsInformational) personalLedgerTotal += c.Amount;
                    continue;
                }

                if (string.Equals(cat, "Collection Reduction", StringComparison.OrdinalIgnoreCase))
                {
                    if (!c.IsInformational) collectionReductionTotal += c.Amount;
                    continue;
                }

                if (string.Equals(cat, "DSM Debtor Recoveries Offset", StringComparison.OrdinalIgnoreCase))
                {
                    if (!c.IsInformational) dsmSettledRepaymentsTotal += c.Amount;
                    continue;
                }

                if (string.Equals(cat, "Debtor Repayment", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (cat.Contains("Testing", StringComparison.OrdinalIgnoreCase) ||
                    cat.Equals("Debtors", StringComparison.OrdinalIgnoreCase) ||
                    cat.Equals("Expenses", StringComparison.OrdinalIgnoreCase) ||
                    cat.Contains("DSM Short", StringComparison.OrdinalIgnoreCase) ||
                    ReportReconciliationHelper.IsOilOrDefCategory(cat) ||
                    ReportReconciliationHelper.IsInformationalRecoveryRow(c))
                {
                    continue;
                }

                bool isOthers = c.IsInformational || cat.StartsWith("Others", StringComparison.OrdinalIgnoreCase) || cat.Equals("Other", StringComparison.OrdinalIgnoreCase);
                bool isCash = !isOthers && cat.Contains("Cash", StringComparison.OrdinalIgnoreCase);

                if (!isOthers)
                {
                    if (isCash)
                    {
                        cashTotal += c.Amount;
                    }
                    else
                    {
                        digitalTotal += c.Amount;
                    }
                }

                string color = isOthers ? "#546E7A" :
                               isCash ? "#2E7D32" :
                               cat.Contains("Card", StringComparison.OrdinalIgnoreCase) ? "#E65100" :
                               cat.Contains("Petro", StringComparison.OrdinalIgnoreCase) ? "#6A1B9A" : "#1565C0";

                CollectionRows.Add(new DayCollectionSummaryRow
                {
                    CollectionMode = isOthers ? $"{cat} (Record)" : cat,
                    Amount = c.Amount,
                    DisplayColor = color
                });
            }

            TotalCash = cashTotal;
            TotalDigital = digitalTotal;
            TotalDigitalAndCash = cashTotal + digitalTotal;

            // Legacy individual properties preserved for any specific bindings
            double getAmt(string cat) => breakdown.FirstOrDefault(x => string.Equals(x.Category, cat, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
            BankCashTotal = getAmt("Cash Deposit") > 0 ? getAmt("Cash Deposit") : getAmt("Bank Cash");
            CashInHandTotal = getAmt("Cash In Hand");
            PhonePeTotal = breakdown.Where(x => x.Category.Contains("PhonePe", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Amount);
            CreditCardTotal = breakdown.Where(x => (x.Category.Contains("Credit", StringComparison.OrdinalIgnoreCase) || x.Category.Equals("Card", StringComparison.OrdinalIgnoreCase)) && !x.Category.Contains("Petro", StringComparison.OrdinalIgnoreCase) && !x.Category.Contains("PhonePe", StringComparison.OrdinalIgnoreCase) && !x.Category.Contains("Pine", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Amount);
            PetroCardTotal = breakdown.Where(x => x.Category.Contains("Petro", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Amount);

            // Splits
            SplitCash = TotalCash;
            SplitPhonePe = PhonePeTotal;
            SplitUpi = PhonePeCardTotal;
            SplitPineLabsCard = breakdown
                .Where(x => ReportReconciliationHelper.IsPineLabCodeOrName(x.Category) ||
                            ReportReconciliationHelper.IsPineLabCodeOrName(x.DescriptionWithBreakdown))
                .Sum(x => x.Amount);
            if (SplitPineLabsCard == 0 && CreditCardTotal > 0)
            {
                SplitPineLabsCard = CreditCardTotal;
            }
            SplitCredit = CreditorsTotal;
            SplitOther = PetroCardTotal + report.OtherCashTotal;
            OthersTotal = (report.DsmSummaryTotals?.Others ?? 0) > 0 ? report.DsmSummaryTotals!.Others : report.OtherCashTotal;

            TestingSummaryRows.Clear();
            if (report?.TestingSummaryItems != null)
            {
                foreach (var t in report.TestingSummaryItems)
                {
                    TestingSummaryRows.Add(t);
                }
            }

            TotalTesting = TestingSummaryRows.Sum(t => t.Amount);

            ReconciliationTotalAmount = report.ActualCollection;
            GrossDaySaleTotal = report.GrandTotalSaleAmount;
            ExpectedCollectionTotal = report.ExpectedCollection;
            OilDefSalesTotal = report.OilDefSalesTotal;
            OnPropertyChanged(nameof(HasOilDefSales));
            ManualOilSaleTotal = report.ManualOilSaleTotal;
            OnPropertyChanged(nameof(HasManualOilSale));
            ManualDefSaleTotal = report.ManualDefSaleTotal;
            OnPropertyChanged(nameof(HasManualDefSale));
            ReconciliationDebtorRepaymentTotal = report.DebtorRecoveriesTotal;
            OnPropertyChanged(nameof(HasReconciliationDebtorRepayment));
            IncludedDebtorRepaymentsTotal = report.IncludedDebtorRepaymentsTotal;
            OnPropertyChanged(nameof(HasIncludedDebtorRepayment));
            OnPropertyChanged(nameof(IncludeDebtorRepaymentInTotal));
            OnPropertyChanged(nameof(DebtorRepaymentReconciliationLabel));
            PersonalLedgerTotal = personalLedgerTotal;
            OnPropertyChanged(nameof(HasPersonalLedger));
            CollectionReductionTotal = collectionReductionTotal;
            OnPropertyChanged(nameof(HasCollectionReduction));
            DsmSettledRepaymentsTotal = dsmSettledRepaymentsTotal;
            OnPropertyChanged(nameof(HasDsmSettledRepayments));
            TotalDsmShort = report.TotalDsmShort;
            PersonalDebtorRows = new ObservableCollection<DsmPersonalDebtorPrintDto>(report.PersonalDebtors ?? new());
            TotalDsmLoss = PersonalDebtorRows.Sum(p => p.Amount);
            Difference = report.Difference;
            IsBalanced = report.IsBalanced;
            IsBalanced = Math.Abs(Difference) < 0.01;

            // Load AGS Nozzle readings for the day range
            var todayEntriesForNozzles = _allEntries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= StartDate.Date && e.Shift.ShiftDate.Date <= EndDate.Date).ToList();
            try
            {
                var nozzleGroupsList = await _inventoryService.BuildNozzleGroupsForDateRangeAsync(StartDate, EndDate, todayEntriesForNozzles);
                if (currentSeq != _activeLoadSequence) return;
                AttachTankCalibrationHandlers(nozzleGroupsList);
                NozzleGroups = new ObservableCollection<NozzleGroupDto>(nozzleGroupsList);
                if (report != null)
                {
                    report.TankSummary = nozzleGroupsList;
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to load AGS nozzle groups for day total");
                var fallbackGroups = await _inventoryService.BuildNozzleGroupsForDateRangeAsync(StartDate, EndDate, todayEntriesForNozzles);
                if (currentSeq != _activeLoadSequence) return;
                AttachTankCalibrationHandlers(fallbackGroups);
                NozzleGroups = new ObservableCollection<NozzleGroupDto>(fallbackGroups);
                if (report != null)
                {
                    report.TankSummary = fallbackGroups;
                }
            }

            if (currentSeq != _activeLoadSequence) return;
            LoadingState = ReportLoadingState.Loaded;
            HasData = true;
        }
        catch (Exception ex)
        {
            if (currentSeq == _activeLoadSequence)
            {
                LoadingState = ReportLoadingState.Error;
                LoadingErrorMessage = ex.Message;
                StatusMessage = $"Error loading data: {ex.Message}";
            }
            _logger.Error(ex, "Failed to load day data");
        }
        finally
        {
            if (currentSeq == _activeLoadSequence) IsLoading = false;
        }
    }

    private void CalculateNozzleWiseSale(List<DsmEntry> allEntries)
    {
        var nozzleRows = new List<NozzleSummaryRowDto>();

        // Filter entries strictly to requested date range
        var validEntries = allEntries
            .Where(e => e.Shift == null || (e.Shift.ShiftDate.Date >= StartDate.Date && e.Shift.ShiftDate.Date <= EndDate.Date))
            .ToList();

        // Group by Pump and fuel type, deduplicating readings per (ShiftId, NozzleNumber)
        var allReadings = validEntries.SelectMany(e => (e.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Select(r => new
        {
            e.PumpId,
            ShiftId = e.ShiftId,
            Reading = r,
            CanonicalFuelType = (!string.IsNullOrWhiteSpace(r.FuelType) && !int.TryParse(r.FuelType, out _))
                ? r.FuelType
                : FuelPro.Core.Common.PumpConfiguration.GetFuelTypeDisplayName(e.PumpId, r.NozzleNumber, e.Shift?.ShiftDate ?? SelectedDate)
        }))
        .GroupBy(x => new { x.ShiftId, x.Reading.NozzleNumber })
        .Select(g => g.OrderByDescending(x => x.Reading.SaleLitres > 0).ThenByDescending(x => x.Reading.ClosingReading).First())
        .ToList();

        var pumpGroups = allReadings.GroupBy(x => new { x.PumpId, FuelType = x.CanonicalFuelType });

        foreach (var group in pumpGroups)
        {
            var opening = group.Min(x => x.Reading.OpeningReading);
            var closing = group.Max(x => x.Reading.ClosingReading);
            var grossLitres = closing - opening;
            var netLitres = group.Sum(x => x.Reading.SaleLitres);
            var amount = group.Sum(x => x.Reading.Amount);
            double rate = netLitres > 0 ? amount / netLitres : group.Select(x => x.Reading.Rate).FirstOrDefault();

            nozzleRows.Add(new NozzleSummaryRowDto
            {
                PumpId = group.Key.PumpId,
                FuelType = group.Key.FuelType,
                OpeningReading = opening,
                ClosingReading = closing,
                GrossLitres = grossLitres,
                NetSaleLitres = netLitres,
                Rate = rate,
                Amount = amount
            });
        }

        NozzleSaleRows = new ObservableCollection<NozzleSummaryRowDto>(nozzleRows.OrderBy(r => r.PumpId).ThenBy(r => r.FuelType));
        TotalDayLitres = nozzleRows.Sum(r => r.NetSaleLitres);
        TotalHsdLitres = nozzleRows.Where(r => string.Equals(r.FuelType, "HSD", StringComparison.OrdinalIgnoreCase) || (r.FuelType != null && r.FuelType.Contains("HSD", StringComparison.OrdinalIgnoreCase))).Sum(r => r.NetSaleLitres);
        TotalMsILitres = nozzleRows.Where(r => (string.Equals(r.FuelType, "MS-I", StringComparison.OrdinalIgnoreCase) || (r.FuelType != null && (r.FuelType.Contains("MS-I", StringComparison.OrdinalIgnoreCase) || r.FuelType.Contains("MS- 20KL I", StringComparison.OrdinalIgnoreCase)))) && !string.Equals(r.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase) && !(r.FuelType != null && (r.FuelType.Contains("MS-II", StringComparison.OrdinalIgnoreCase) || r.FuelType.Contains("20KL II", StringComparison.OrdinalIgnoreCase)))).Sum(r => r.NetSaleLitres);
        TotalMsIILitres = nozzleRows.Where(r => string.Equals(r.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase) || (r.FuelType != null && (r.FuelType.Contains("MS-II", StringComparison.OrdinalIgnoreCase) || r.FuelType.Contains("20KL II", StringComparison.OrdinalIgnoreCase)))).Sum(r => r.NetSaleLitres);
        TotalCngLitres = nozzleRows.Where(r => string.Equals(r.FuelType, "CNG", StringComparison.OrdinalIgnoreCase) || (r.FuelType != null && r.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase))).Sum(r => r.NetSaleLitres);
        TotalMsLitres = TotalMsILitres + TotalMsIILitres;
        TotalDayFuelSaleAmount = nozzleRows.Sum(r => r.Amount);
    }

    private void ClearAll()
    {
        CurrentReport = null;
        LoadingErrorMessage = "";
        _allEntries.Clear();
        DsmPrintRows.Clear();
        CollectionRows.Clear();
        TestingSummaryRows.Clear();
        NozzleGroups.Clear();
        NozzleSaleRows.Clear();
        TotalDayLitres = 0;
        TotalHsdLitres = TotalMsILitres = TotalMsIILitres = TotalMsLitres = TotalCngLitres = 0;
        TotalDayFuelSaleAmount = 0;
        TotalTesting = 0;

        PhonePeMorningTotal = PhonePeNightTotal = PhonePeTotal = PhonePeCardMorningTotal = PhonePeCardNightTotal = PhonePeCardTotal = CreditCardMorningTotal = CreditCardNightTotal = CreditCardTotal = PetroCardTotal = BankCashTotal = CashInHandTotal = TotalDigital = TotalCash = TotalDigitalAndCash = OthersTotal = 0;
        SplitCash = SplitPhonePe = SplitUpi = SplitPineLabsCard = SplitCredit = SplitOther = 0;
        
        CreditorRows.Clear(); CreditorsTotal = 0;
        ExpenseRows.Clear(); ExpensesTotal = 0;
        
        ReconciliationTotalAmount = GrossDaySaleTotal = Difference = TotalDsmShort = OilDefSalesTotal = PersonalLedgerTotal = CollectionReductionTotal = DsmSettledRepaymentsTotal = 0;
        OnPropertyChanged(nameof(HasOilDefSales));
        OnPropertyChanged(nameof(HasPersonalLedger));
        OnPropertyChanged(nameof(HasCollectionReduction));
        OnPropertyChanged(nameof(HasDsmSettledRepayments));
        PersonalDebtorRows.Clear(); TotalDsmLoss = 0;
        IsBalanced = false;
        DebtorRepayments.Clear();
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadDayDataAsync();

    private readonly ExcelExportService? _excelExportService = App.Services?.GetService<ExcelExportService>();

    [RelayCommand]
    private async Task ExportExcelAsync()
    {
        if (CurrentReport == null)
        {
            MessageBox.Show("No day total data available to export.", "Export Notice", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"DayTotal_{StartDate:yyyyMMdd}_to_{EndDate:yyyyMMdd}.xlsx",
                DefaultExt = ".xlsx",
                Filter = "Excel Worksheets (*.xlsx)|*.xlsx"
            };

            if (dialog.ShowDialog() == true)
            {
                var filePath = await _excelExportService.ExportDayTotalReportAsync(CurrentReport, dialog.FileName);
                MessageBox.Show($"Day Total report exported successfully to:\n{filePath}", "Export Successful", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to export Day Total report to Excel");
            MessageBox.Show($"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task SaveTankStocksAsync()
    {
        try
        {
            var closingShift = _shiftCycleService?.GetClosingShiftForDate(EndDate) ?? "C";
            var saveResult = await _inventoryService.SaveClosingDipMeasurementsAsync(EndDate, closingShift, NozzleGroups.ToList());
            if (saveResult.Success)
            {
                var propResult = await _inventoryService.PropagateInventoryCalculationsAsync(EndDate, closingShift);
                if (propResult.Success)
                {
                    StatusMessage = "✅ Tank stocks saved and propagated successfully!";
                }
                else
                {
                    StatusMessage = $"⚠️ Saved, but propagation failed: {propResult.Error}";
                }
                await LoadDayDataAsync();
            }
            else
            {
                StatusMessage = $"❌ Save failed: {saveResult.Error}";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save tank stocks from day total");
            StatusMessage = $"❌ Error: {ex.Message}";
        }
    }

    private static void AttachTankCalibrationHandlers(IEnumerable<NozzleGroupDto> groups)
    {
        foreach (var group in groups)
        {
            group.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(NozzleGroupDto.Dip) &&
                    !group.IsCng &&
                    group.Dip.HasValue &&
                    group.Dip.Value > 0.001 &&
                    group.TankCapacityKL.HasValue &&
                    TankCalibrationService.TryConvertDipMmToLitres(group.TankCapacityKL.Value, group.Dip.Value, out var calibratedLitres))
                {
                    group.ManualStock = calibratedLitres;
                }
            };
        }
    }

    public async Task<DayTotalMdesPrintData?> BuildMdesPrintDataAsync()
    {
        if (CurrentReport == null) return null;

        var pumpMappings = new List<PumpMapping>();
        var tankDefinitions = new List<TankDefinition>();
        var shiftImports = new List<AgsShiftImport>();
        var tankers = new List<FuelTanker>();
        var collectionTypes = new List<CollectionTypeMaster>();

        var rootSp = App.Services;
        if (rootSp != null)
        {
            using var scope = rootSp.CreateScope();
            var db = scope.ServiceProvider.GetService<DbContext>();
            if (db != null)
            {
                pumpMappings = await db.Set<PumpMapping>()
                    .AsNoTracking()
                    .Where(m => m.IsActive)
                    .OrderBy(m => m.PumpId)
                    .ThenBy(m => m.NozzleNumber)
                    .ToListAsync();

                tankDefinitions = await db.Set<TankDefinition>()
                    .AsNoTracking()
                    .Where(t => t.IsActive)
                    .OrderBy(t => t.TankId)
                    .ToListAsync();

                var impStart = StartDate.Date.AddDays(-1);
                var impEnd = EndDate.Date;
                shiftImports = await db.Set<AgsShiftImport>()
                    .AsNoTracking()
                    .Include(i => i.TankStocks)
                    .Where(i => i.ImportDate >= impStart && i.ImportDate <= impEnd)
                    .ToListAsync();

                tankers = await db.Set<FuelTanker>()
                    .AsNoTracking()
                    .Where(t => t.TankerDate >= StartDate.Date && t.TankerDate < EndDate.Date.AddDays(1))
                    .ToListAsync();

                collectionTypes = await db.Set<CollectionTypeMaster>()
                    .AsNoTracking()
                    .ToListAsync();
            }
        }

        if (_lastLoadedSettings == null && _settingsRepo != null)
        {
            var sr = await _settingsRepo.GetSettingsAsync();
            if (sr.Success) _lastLoadedSettings = sr.Data;
        }

        return DayTotalMdesReportBuilder.Build(
            CurrentReport,
            StartDate,
            EndDate,
            _allEntries,
            pumpMappings,
            tankDefinitions,
            shiftImports,
            tankers,
            _lastLoadedExpenses,
            _lastLoadedRepayments,
            _lastLoadedSettings,
            collectionTypes);
    }
}

public partial class DayCollectionSummaryRow : ObservableObject
{
    [ObservableProperty] private string _collectionMode = string.Empty;
    [ObservableProperty] private double _amount;
    [ObservableProperty] private string _displayColor = "#1565C0";
}
