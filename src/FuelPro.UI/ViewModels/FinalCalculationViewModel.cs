using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Core.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using Serilog;

using FuelPro.Core.Models.AGS;

namespace FuelPro.UI.ViewModels;

public partial class FinalCalculationViewModel : ObservableObject, IDisposable
{
    private readonly IShiftRepository _shiftRepo;
    private readonly IDsmEntryRepository _dsmRepo;
    private readonly IExpenseRepository _expenseRepo;
    private readonly ISettingsRepository _settingsRepo;
    private readonly IShiftOtherCashRepository _otherCashRepo;
    private readonly IShiftFuelRateRepository _fuelRateRepo;
    private readonly IShiftAggregationService _aggregation;
    private readonly ICreditorRepository _creditorRepo;
    private readonly ICreditorRepaymentRepository _repaymentRepo;
    private readonly IDsmPersonalDebtorRepository _personalDebtorRepo;
    private readonly ITidCalculationService _tidService;
    private readonly IAgsInventoryService _inventoryService;
    private readonly IReportService _reportService;
    private readonly ILogger _logger = Log.ForContext<FinalCalculationViewModel>();

    [ObservableProperty] private DateTime _selectedDate = DateTime.Today;
    [ObservableProperty] private string _selectedShift = "A";
    [ObservableProperty] private string _selectedManager = "";
    public ObservableCollection<string> ManagerOptions { get; } = new();
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasData;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private bool _isShiftLocked;
    [ObservableProperty] private int _shiftId;
    [ObservableProperty] private ObservableCollection<NozzleGroupDto> _nozzleGroups = new();
    [ObservableProperty] private ShiftReportDto? _currentReport;

    // TABLE A
    [ObservableProperty] private ObservableCollection<DsmSummaryRowDto> _dsmSummaryRows = new();
    [ObservableProperty] private DsmSummaryRowDto? _dsmSummaryTotals;
    [ObservableProperty] private ObservableCollection<DsmShiftTotalDto> _dsmShiftTotals = new();
    [ObservableProperty] private ObservableCollection<CollectionCategoryDto> _collectionBreakdown = new();

    // TABLE B
    [ObservableProperty] private ObservableCollection<CashDenomDisplayRow> _cash1Rows = new();
    [ObservableProperty] private double _cash1Total;
    [ObservableProperty] private ObservableCollection<CashDenomDisplayRow> _cash2Rows = new();
    [ObservableProperty] private double _cash2Total;
    [ObservableProperty] private ObservableCollection<CashDenomDisplayRow> _cash3Rows = new();
    [ObservableProperty] private double _cash3Total;

    // TABLE C
    [ObservableProperty] private ObservableCollection<DebitRegisterRowDto> _creditorRows = new();
    [ObservableProperty] private double _creditorsTotal;

    // TABLE D
    [ObservableProperty] private ObservableCollection<ExpenseRegisterRowDto> _expenseRows = new();
    [ObservableProperty] private double _expensesTotal;
    [ObservableProperty] private string _newExpenseDescription = "";
    [ObservableProperty] private double _newExpenseAmount;

    // TABLE E
    [ObservableProperty] private double _hsdLitres;
    [ObservableProperty] private double _hsdRate;
    [ObservableProperty] private double _hsdAmount;
    [ObservableProperty] private double _msILitres;
    [ObservableProperty] private double _msIRate;
    [ObservableProperty] private double _msIAmount;
    [ObservableProperty] private double _msIILitres;
    [ObservableProperty] private double _msIIRate;
    [ObservableProperty] private double _msIIAmount;
    [ObservableProperty] private double _cngLitres;
    [ObservableProperty] private double _cngRate;
    [ObservableProperty] private double _cngAmount;

    // MS Totals
    [ObservableProperty] private double _msTotalLitres;
    [ObservableProperty] private double _msTotalAmount;

    [ObservableProperty] private double _totalLitres;
    [ObservableProperty] private double _totalFuelSaleAmount;
    [ObservableProperty] private ObservableCollection<OtherCashRowDto> _otherCashRows = new();
    [ObservableProperty] private double _otherCashTotal;
    [ObservableProperty] private double _grandTotalSaleAmount;
    [ObservableProperty] private string _newOtherCashDescription = "";
    [ObservableProperty] private double _newOtherCashAmount;

    // TABLE F
    [ObservableProperty] private ObservableCollection<ReconciliationRowDto> _reconciliationRows = new();
    [ObservableProperty] private double _reconciliationTotal;
    [ObservableProperty] private double _grossSaleTotal;
    [ObservableProperty] private double _expectedCollectionTotal;
    [ObservableProperty] private bool _hasIncludedDebtorRepayment;
    [ObservableProperty] private double _difference;
    [ObservableProperty] private bool _isBalanced;
    [ObservableProperty] private bool _includeOtherCashInGrossSale;
    [ObservableProperty] private double _totalDsmShort;
    [ObservableProperty] private ReportLoadingState _loadingState = ReportLoadingState.Empty;
    [ObservableProperty] private string _loadingErrorMessage = "";
    private int _activeLoadSequence = 0;

    // TABLE E: DSM LOSS (PERSONAL DEBTORS)
    [ObservableProperty] private ObservableCollection<DsmPersonalDebtorPrintDto> _personalDebtorRows = new();
    [ObservableProperty] private double _totalDsmLoss;

    // DEBTOR REPAYMENTS (Part 5)
    [ObservableProperty] private ObservableCollection<CreditorRepayment> _debtorRepayments = new();
    [ObservableProperty] private ObservableCollection<RepaymentBreakdownDto> _repaymentBreakdown = new();
    [ObservableProperty] private ObservableCollection<Creditor> _debtorsList = new();
    [ObservableProperty] private string _newDebtorName = "";
    [ObservableProperty] private string _newRepaymentMode = "Cash";
    [ObservableProperty] private double _newRepaymentAmount;
    [ObservableProperty] private string _newChequeNumber = "";
    [ObservableProperty] private string _repaymentStatusMessage = "";
    [ObservableProperty] private string _newCardTid = "";
    [ObservableProperty] private string _newCardBatch = "";

    // Denominations for debtor Cash repayment
    [ObservableProperty] private int? _newDenom500;
    [ObservableProperty] private int? _newDenom200;
    [ObservableProperty] private int? _newDenom100;
    [ObservableProperty] private int? _newDenom50;
    [ObservableProperty] private int? _newDenom20;
    [ObservableProperty] private int? _newDenom10;
    [ObservableProperty] private double? _newCoins;

    public string[] PaymentModes { get; } = { "Cash", "PhonePe", "PineLabs Card", "PetroCard", "Bank Transfer", "Cheque" };

    public string[] ShiftOptions { get; } = { "A", "B", "C" };

    private List<DsmEntry> _loadedEntries = new();
    public IReadOnlyList<DsmEntry> LoadedEntries => _loadedEntries;

    private readonly IFeatureToggleService? _featureService;
    private readonly ICollectionTypeService? _collectionTypeService;
    private readonly Action? _featureChangedHandler;
    private readonly Action? _collectionTypesChangedHandler;
    public bool IsDsmPersonalDebtorVisible => _featureService?.IsFeatureEnabled("Admin_DsmPersonalDebtor", true) ?? true;
    public bool IsUnifiedDsmEntryEnabled => _featureService?.IsFeatureEnabled("UnifiedDsmEntryEnabled", false) ?? false;
    public bool IsShiftUiVisible => !IsUnifiedDsmEntryEnabled;
    public bool IncludeDebtorRepaymentInTotal => _featureService?.IsFeatureEnabled("Reconciliation_IncludeDebtorRepayment", false) ?? false;
    public string DebtorRepaymentHeaderTitle => IsUnifiedDsmEntryEnabled ? "C2. Debtor Repayment" : "C2. Debtor Recoveries (Collections)";
    public bool IsDebtorManagementInShiftTotalVisible => !(_featureService?.IsFeatureEnabled("UI_DebtorManagement_AsNewPage", true) ?? true);
    public bool IsDebtorManagementAsNewPage => _featureService?.IsFeatureEnabled("UI_DebtorManagement_AsNewPage", true) ?? true;
    public string PersonalLedgerTitle => _featureService?.GetFeatureDisplayName("Operations_PersonalLedger", "Personal Ledger") ?? "Personal Ledger";
    public string PersonalLedgerRegisterHeader => $"E. {PersonalLedgerTitle} Register";

    [RelayCommand]
    public async Task ToggleDebtorManagementLocationAsync()
    {
        bool current = IsDebtorManagementAsNewPage;
        await _featureService.SaveFeaturesAsync(new[]
        {
            new AppFeatureSetting
            {
                FeatureKey = "UI_DebtorManagement_AsNewPage",
                IsEnabled = !current,
                DisplayName = "Debtor Management on Dedicated Page (vs Shift Total)",
                Category = "Navigation",
                TargetRole = "Global"
            }
        });
        OnPropertyChanged(nameof(IsDebtorManagementAsNewPage));
        OnPropertyChanged(nameof(IsDebtorManagementInShiftTotalVisible));
    }

    [ObservableProperty] private string _phonePeHeader = "PhonePe";
    [ObservableProperty] private string _creditCardHeader = "Credit / Debit Card";
    [ObservableProperty] private string _petroCardHeader = "PetroCard";
    [ObservableProperty] private ObservableCollection<FuelSaleRowDto> _fuelSaleRows = new();

    private DebtorManagementViewModel? _debtorManagementVm;
    public DebtorManagementViewModel DebtorManagementVm
    {
        get => _debtorManagementVm ??= App.Services?.GetService<DebtorManagementViewModel>()!;
        set => _debtorManagementVm = value;
    }

    public FinalCalculationViewModel()
    {
        _shiftRepo = App.Services?.GetService<IShiftRepository>()!;
        _dsmRepo = App.Services?.GetService<IDsmEntryRepository>()!;
        _expenseRepo = App.Services?.GetService<IExpenseRepository>()!;
        _settingsRepo = App.Services?.GetService<ISettingsRepository>()!;
        _otherCashRepo = App.Services?.GetService<IShiftOtherCashRepository>()!;
        _fuelRateRepo = App.Services?.GetService<IShiftFuelRateRepository>()!;
        _aggregation = App.Services?.GetService<IShiftAggregationService>()!;
        _creditorRepo = App.Services?.GetService<ICreditorRepository>()!;
        _repaymentRepo = App.Services?.GetService<ICreditorRepaymentRepository>()!;
        _personalDebtorRepo = App.Services?.GetService<IDsmPersonalDebtorRepository>()!;
        _tidService = App.Services?.GetService<ITidCalculationService>()!;
        _inventoryService = App.Services?.GetService<IAgsInventoryService>()!;
        _reportService = App.Services?.GetService<IReportService>()!;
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
                        OnPropertyChanged(nameof(IsDebtorManagementInShiftTotalVisible));
                        OnPropertyChanged(nameof(IsDebtorManagementAsNewPage));
                        OnPropertyChanged(nameof(PersonalLedgerTitle));
                        OnPropertyChanged(nameof(PersonalLedgerRegisterHeader));
                        OnPropertyChanged(nameof(IsUnifiedDsmEntryEnabled));
                        OnPropertyChanged(nameof(IsShiftUiVisible));
                        OnPropertyChanged(nameof(IncludeDebtorRepaymentInTotal));
                        OnPropertyChanged(nameof(DebtorRepaymentHeaderTitle));
                    });
                }
                else
                {
                    OnPropertyChanged(nameof(IsDsmPersonalDebtorVisible));
                    OnPropertyChanged(nameof(IsDebtorManagementInShiftTotalVisible));
                    OnPropertyChanged(nameof(IsDebtorManagementAsNewPage));
                    OnPropertyChanged(nameof(PersonalLedgerTitle));
                    OnPropertyChanged(nameof(PersonalLedgerRegisterHeader));
                    OnPropertyChanged(nameof(IsUnifiedDsmEntryEnabled));
                    OnPropertyChanged(nameof(IsShiftUiVisible));
                    OnPropertyChanged(nameof(IncludeDebtorRepaymentInTotal));
                    OnPropertyChanged(nameof(DebtorRepaymentHeaderTitle));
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
                    dispatcher.BeginInvoke(async () => await UpdateCollectionHeadersAsync());
                }
                else
                {
                    _ = UpdateCollectionHeadersAsync();
                }
            };
            _collectionTypeService.CollectionTypesChanged += _collectionTypesChangedHandler;
        }
        _ = UpdateCollectionHeadersAsync();

        if (App.Services != null)
        {
            DsmEntryService.DsmEntryChanged += OnDataChanged;
            DsmEntryService.DebtorChanged += OnDataChanged;
        }
    }

    public ObservableCollection<CollectionTypeMaster> ActiveCollectionTypes { get; } = new();
    public ObservableCollection<TestingSummaryItem> TestingSummaryRows { get; } = new();
    public event Action? DynamicColumnsRefreshed;

    private async Task UpdateCollectionHeadersAsync()
    {
        if (_collectionTypeService == null) return;
        try
        {
            var types = await _collectionTypeService.GetActiveCollectionTypesAsync();
            ActiveCollectionTypes.Clear();
            foreach (var t in types.OrderBy(t => t.DisplayOrder))
            {
                ActiveCollectionTypes.Add(t);
            }

            var ph = types.FirstOrDefault(c => string.Equals(c.Code, "PHONEPE", StringComparison.OrdinalIgnoreCase));
            var cc = types.FirstOrDefault(c => {
                var nc = c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "";
                return nc.Contains("CREDITCARD") || nc.Contains("CREDITDEBITCARD") || nc == "CARD";
            });
            var pc = types.FirstOrDefault(c => string.Equals(c.Code, "PETROCARD", StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(c.Code, "PETRO_CARD", StringComparison.OrdinalIgnoreCase));

            PhonePeHeader = ph?.DisplayName ?? "PhonePe Direct";
            CreditCardHeader = cc?.DisplayName ?? "Credit / Debit Card";
            PetroCardHeader = pc?.DisplayName ?? "PetroCard";

            DynamicColumnsRefreshed?.Invoke();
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
                    await LoadShiftDataAsync();
                });
            }
        }
        else
        {
            _ = LoadShiftDataAsync();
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
        GC.SuppressFinalize(this);
    }

    partial void OnSelectedDateChanged(DateTime value) => _ = LoadShiftDataAsync();
    partial void OnSelectedShiftChanged(string value) => _ = LoadShiftDataAsync();
    partial void OnSelectedManagerChanged(string value)
    {
        if (CurrentReport != null)
        {
            CurrentReport.ManagerName = value;
        }
    }
    partial void OnIncludeOtherCashInGrossSaleChanged(bool value) => RecalcReconciliation();

    [RelayCommand]
    private async Task LoadShiftDataAsync()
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
            // Launch parallel tasks for all independent queries
            var shiftTask = _shiftRepo.GetShiftAsync(SelectedDate, SelectedShift);
            var rateOverridesTask = _fuelRateRepo.GetByShiftAsync(SelectedDate, SelectedShift);
            var settingsTask = _settingsRepo.GetSettingsAsync();
            var otherCashTask = _otherCashRepo.GetByShiftAsync(SelectedDate, SelectedShift);
            var tidSheetTodayTask = _tidService.GetTidSheetAsync(SelectedDate.Date);
            var tidSheetTomorrowTask = _tidService.GetTidSheetAsync(SelectedDate.Date.AddDays(1));
            var repaymentsTask = _repaymentRepo.GetByDateRangeAsync(SelectedDate.Date, SelectedDate.Date.AddDays(1));
            var pdRepaymentsTask = _personalDebtorRepo.GetRepaymentsByDateAsync(SelectedDate.Date);

            var shiftResult = await shiftTask;
            if (currentSeq != _activeLoadSequence) return;
            if (!shiftResult.Success || shiftResult.Data == null)
            {
                LoadingState = ReportLoadingState.Empty;
                StatusMessage = "No DSM entries found for this date and shift.";
                ClearAll();
                return;
            }

            var shift = shiftResult.Data;

            // Fetch shift-dependent entries and expenses in parallel
            var entriesTask = _dsmRepo.GetEntriesForShiftAsync(shift.ShiftId);
            var shiftExpensesTask = _expenseRepo.GetByShiftIdAsync(shift.ShiftId);

            await Task.WhenAll(entriesTask, shiftExpensesTask, rateOverridesTask, settingsTask, otherCashTask, tidSheetTodayTask, tidSheetTomorrowTask, repaymentsTask, pdRepaymentsTask);
            if (currentSeq != _activeLoadSequence) return;

            var entriesResult = await entriesTask;
            if (!entriesResult.Success || entriesResult.Data == null || entriesResult.Data.Count == 0)
            {
                LoadingState = ReportLoadingState.Empty;
                StatusMessage = "No DSM entries found for this date and shift.";
                ClearAll();
                return;
            }

            ShiftId = shift.ShiftId;
            IsShiftLocked = shift.IsLocked;
            _loadedEntries = entriesResult.Data;

            var rateOverrides = await rateOverridesTask;
            var rateDict = rateOverrides.Success
                ? rateOverrides.Data!.ToDictionary(r => r.FuelType, r => r.OverrideRate)
                : new Dictionary<string, double>();

            var settings = await settingsTask;
            double defaultHsd = settings.Success ? settings.Data!.HsdRate : 90.35;
            double defaultMsI = settings.Success ? settings.Data!.MsIRate : 103.81;
            double defaultMsII = settings.Success ? settings.Data!.MsIIRate : 103.81;
            double defaultCng = settings.Success ? settings.Data!.CngRate : 85.0;

            double hsdRate = rateDict.TryGetValue("HSD", out var hr) ? hr : defaultHsd;
            double msIRate = rateDict.TryGetValue("MS-I", out var mr1) ? mr1 : defaultMsI;
            double msIIRate = rateDict.TryGetValue("MS-II", out var mr2) ? mr2 : defaultMsII;
            double cngRate = rateDict.TryGetValue("CNG", out var cr) ? cr : defaultCng;

            var shiftExpensesResult = await shiftExpensesTask;
            var shiftExpenses = shiftExpensesResult.Success ? shiftExpensesResult.Data! : new List<Expense>();

            var otherCashResult = await otherCashTask;
            var otherCash = otherCashResult.Success ? otherCashResult.Data! : new List<ShiftOtherCash>();

            var repaymentsRes = await repaymentsTask;
            var repayments = repaymentsRes.Success && repaymentsRes.Data != null 
                ? repaymentsRes.Data.Where(r => !r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)).ToList() 
                : new List<CreditorRepayment>();

            var pdRepaymentsRes = await pdRepaymentsTask;
            var pdRepayments = pdRepaymentsRes.Success && pdRepaymentsRes.Data != null 
                ? pdRepaymentsRes.Data 
                : new List<DsmPersonalDebtorRepayment>();

            var shiftPdRepayments = pdRepayments.Where(pdr =>
                pdr.ShiftId.HasValue && pdr.ShiftId.Value == shift.ShiftId
            ).ToList();

            foreach (var dsmRep in shiftPdRepayments)
            {
                var dsmName = dsmRep.DsmPersonalDebtor?.DsmName ?? "DSM";
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(dsmRep.CardTid)) parts.Add($"TID: {dsmRep.CardTid}");
                if (!string.IsNullOrWhiteSpace(dsmRep.CardBatch)) parts.Add($"Batch: {dsmRep.CardBatch}");
                string refDisplay = string.Join(", ", parts);

                repayments.Add(new CreditorRepayment
                {
                    CreditorRepaymentId = dsmRep.Id,
                    CreditorName = $"DSM Loss ({dsmName})",
                    RepaymentDate = dsmRep.Date,
                    Amount = dsmRep.Amount,
                    PaymentMode = dsmRep.PaymentMethod ?? "Cash",
                    CardTid = dsmRep.CardTid ?? "",
                    CardBatch = dsmRep.CardBatch ?? "",
                    ShiftNumber = shift.ShiftType
                });
            }

            DebtorRepayments.Clear();
            foreach (var r in repayments.Where(x => x.RepaymentDate.Date == SelectedDate.Date))
            {
                DebtorRepayments.Add(r);
            }

            var tidSheetToday = await tidSheetTodayTask;
            var tidSheetTomorrow = await tidSheetTomorrowTask;
            string stationName = settings.Success && !string.IsNullOrWhiteSpace(settings.Data?.PumpStationName) ? settings.Data.PumpStationName : "Mitali Service Station";

            var report = _reportService.CalculateShiftReport(
                SelectedDate,
                SelectedShift,
                _loadedEntries,
                shiftExpenses,
                otherCash,
                DebtorRepayments.ToList(),
                hsdRate, msIRate, msIIRate, cngRate,
                tidSheetToday, tidSheetTomorrow,
                stationName);

            ReportReconciliationHelper.EnsureShiftReportReconciliationParity(report);
            CurrentReport = report;

            if (settings.Success && settings.Data != null)
            {
                var set = settings.Data;
                ManagerOptions.Clear();
                if (!string.IsNullOrWhiteSpace(set.Shift1Manager)) ManagerOptions.Add(set.Shift1Manager.Trim());
                if (!string.IsNullOrWhiteSpace(set.Shift2Manager)) ManagerOptions.Add(set.Shift2Manager.Trim());
                if (!string.IsNullOrWhiteSpace(set.Shift3Manager)) ManagerOptions.Add(set.Shift3Manager.Trim());

                if (string.IsNullOrWhiteSpace(SelectedManager) || !ManagerOptions.Contains(SelectedManager))
                {
                    if (SelectedShift == "A" || SelectedShift == "1" || SelectedShift == "I")
                        SelectedManager = set.Shift1Manager ?? "";
                    else if (SelectedShift == "B" || SelectedShift == "2" || SelectedShift == "II")
                        SelectedManager = set.Shift2Manager ?? "";
                    else if (SelectedShift == "C" || SelectedShift == "3" || SelectedShift == "III")
                        SelectedManager = set.Shift3Manager ?? "";
                    else if (ManagerOptions.Count > 0)
                        SelectedManager = ManagerOptions[0];
                }
            }
            if (CurrentReport != null)
            {
                CurrentReport.ManagerName = SelectedManager;
            }

            // Bind values to existing properties so UI bindings don't break
            DsmSummaryRows = new ObservableCollection<DsmSummaryRowDto>(report.DsmSummaryRows);
            DsmSummaryTotals = report.DsmSummaryTotals;
            DsmShiftTotals = new ObservableCollection<DsmShiftTotalDto>(report.DsmShiftTotals ?? new List<DsmShiftTotalDto>());

            Cash1Rows = new ObservableCollection<CashDenomDisplayRow>(report.Cash1.ToDisplayRows(true));
            Cash1Total = report.Cash1.GrandTotal;

            Cash2Rows = new ObservableCollection<CashDenomDisplayRow>(report.Cash2.ToDisplayRows(false));
            Cash2Total = report.Cash2.GrandTotal;

            Cash3Rows = new ObservableCollection<CashDenomDisplayRow>(report.Cash3.ToDisplayRows(false));
            Cash3Total = report.Cash3.GrandTotal;

            CreditorRows = new ObservableCollection<DebitRegisterRowDto>(report.CreditorRows);
            CreditorsTotal = report.CreditorsTotal;

            // Re-bind expense rows
            ExpenseRows = new ObservableCollection<ExpenseRegisterRowDto>(report.ExpenseRows);
            ExpensesTotal = report.ExpensesTotal;

            var dsrSource = report.DsrFuelSales ?? report.FuelSales;

            var hsdSales = dsrSource
                .Where(f => string.Equals(f.FuelType, "HSD", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "Diesel", StringComparison.OrdinalIgnoreCase) ||
                            (f.Description != null && f.Description.Contains("HSD", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            HsdLitres = hsdSales.Sum(f => f.Litres);
            HsdAmount = hsdSales.Sum(f => f.Amount);
            HsdRate = HsdLitres > 0 ? Math.Round(HsdAmount / HsdLitres, 2) : (hsdSales.FirstOrDefault()?.Rate ?? hsdRate);

            var msISales = dsrSource
                .Where(f => (string.Equals(f.FuelType, "MS-I", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(f.FuelType, "MS", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(f.FuelType, "Petrol", StringComparison.OrdinalIgnoreCase) ||
                             (f.Description != null && (f.Description.Contains("MS", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("Petrol", StringComparison.OrdinalIgnoreCase))))
                            && !string.Equals(f.FuelType, "SPEED", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(f.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(f.FuelType, "MS-2", StringComparison.OrdinalIgnoreCase)
                            && !(f.Description != null && (f.Description.Contains("SPEED", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("MS-II", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("MS II", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("20KL II", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("XP", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("Power", StringComparison.OrdinalIgnoreCase))))
                .ToList();
            MsILitres = msISales.Sum(f => f.Litres);
            MsIAmount = msISales.Sum(f => f.Amount);
            MsIRate = MsILitres > 0 ? Math.Round(MsIAmount / MsILitres, 2) : (msISales.FirstOrDefault()?.Rate ?? msIRate);

            var msIISales = dsrSource
                .Where(f => string.Equals(f.FuelType, "SPEED", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "Power", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(f.FuelType, "XP", StringComparison.OrdinalIgnoreCase) ||
                            (f.Description != null && (f.Description.Contains("SPEED", StringComparison.OrdinalIgnoreCase) ||
                                                       f.Description.Contains("XP", StringComparison.OrdinalIgnoreCase) ||
                                                       f.Description.Contains("Power", StringComparison.OrdinalIgnoreCase) ||
                                                       f.Description.Contains("20KL II", StringComparison.OrdinalIgnoreCase))))
                .ToList();
            MsIILitres = msIISales.Sum(f => f.Litres);
            MsIIAmount = msIISales.Sum(f => f.Amount);
            MsIIRate = MsIILitres > 0 ? Math.Round(MsIIAmount / MsIILitres, 2) : (msIISales.FirstOrDefault()?.Rate ?? msIIRate);

            var cngSales = dsrSource
                .Where(f => string.Equals(f.FuelType, "CNG", StringComparison.OrdinalIgnoreCase) ||
                            (f.Description != null && f.Description.Contains("CNG", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            CngLitres = cngSales.Sum(f => f.Litres);
            CngAmount = cngSales.Sum(f => f.Amount);
            CngRate = CngLitres > 0 ? Math.Round(CngAmount / CngLitres, 2) : (cngSales.FirstOrDefault()?.Rate ?? cngRate);

            MsTotalLitres = MsILitres + MsIILitres;
            MsTotalAmount = MsIAmount + MsIIAmount;

            ApplyShiftReportReconciliationBindings(report);

            await UpdateCollectionHeadersAsync();
            if (currentSeq != _activeLoadSequence) return;

            // Load AGS Nozzle Readings
            try
            {
                var nozzleGroupsList = await _inventoryService.BuildNozzleGroupsAsync(SelectedDate, SelectedShift, _loadedEntries);
                if (currentSeq != _activeLoadSequence) return;
                AttachTankCalibrationHandlers(nozzleGroupsList);
                NozzleGroups = new ObservableCollection<NozzleGroupDto>(nozzleGroupsList);
                report.NozzleGroups = nozzleGroupsList;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to load AGS nozzle groups for calculation");
            }

            if (currentSeq != _activeLoadSequence) return;
            LoadingState = ReportLoadingState.Loaded;
            HasData = true;
            StatusMessage = IsShiftLocked ? "🔒 SHIFT LOCKED" : "";
        }
        catch (Exception ex)
        {
            if (currentSeq == _activeLoadSequence)
            {
                LoadingState = ReportLoadingState.Error;
                LoadingErrorMessage = ex.Message;
                StatusMessage = $"Error loading data: {ex.Message}";
            }
            _logger.Error(ex, "Failed to load shift data");
        }
        finally
        {
            if (currentSeq == _activeLoadSequence) IsLoading = false;
        }
    }

    private void RecalcReconciliation()
    {
        _ = RecalcReconciliationAsync();
    }

    private async Task RecalcReconciliationAsync()
    {
        if (_loadedEntries == null || _loadedEntries.Count == 0) return;
        int currentSeq = _activeLoadSequence;

        var settingsTask = _settingsRepo.GetSettingsAsync();
        var rateOverridesTask = _fuelRateRepo.GetByShiftAsync(SelectedDate, SelectedShift);
        var shiftExpensesTask = _expenseRepo.GetByShiftIdAsync(ShiftId);
        var otherCashTask = _otherCashRepo.GetByShiftAsync(SelectedDate, SelectedShift);
        var tidSheetTodayTask = _tidService.GetTidSheetAsync(SelectedDate.Date);
        var tidSheetTomorrowTask = _tidService.GetTidSheetAsync(SelectedDate.Date.AddDays(1));

        await Task.WhenAll(settingsTask, rateOverridesTask, shiftExpensesTask, otherCashTask, tidSheetTodayTask, tidSheetTomorrowTask);

        var settings = await settingsTask;
        string stationName = settings.Success && !string.IsNullOrWhiteSpace(settings.Data?.PumpStationName) ? settings.Data.PumpStationName : "Mitali Service Station";

        var rateOverrides = await rateOverridesTask;
        var rateDict = rateOverrides.Success
            ? rateOverrides.Data!.ToDictionary(r => r.FuelType, r => r.OverrideRate)
            : new Dictionary<string, double>();

        double defaultHsd = settings.Success ? settings.Data!.HsdRate : 90.35;
        double defaultMsI = settings.Success ? settings.Data!.MsIRate : 103.81;
        double defaultMsII = settings.Success ? settings.Data!.MsIIRate : 103.81;
        double defaultCng = settings.Success ? settings.Data!.CngRate : 85.0;

        double hsdRate = rateDict.TryGetValue("HSD", out var hr) ? hr : defaultHsd;
        double msIRate = rateDict.TryGetValue("MS-I", out var mr1) ? mr1 : defaultMsI;
        double msIIRate = rateDict.TryGetValue("MS-II", out var mr2) ? mr2 : defaultMsII;
        double cngRate = rateDict.TryGetValue("CNG", out var cr) ? cr : defaultCng;

        var shiftExpensesResult = await shiftExpensesTask;
        var shiftExpenses = shiftExpensesResult.Success ? shiftExpensesResult.Data! : new List<Expense>();

        var otherCashResult = await otherCashTask;
        var otherCash = otherCashResult.Success ? otherCashResult.Data! : new List<ShiftOtherCash>();

        var tidSheetToday = await tidSheetTodayTask;
        var tidSheetTomorrow = await tidSheetTomorrowTask;
        if (currentSeq != _activeLoadSequence) return;

        var report = _reportService.CalculateShiftReport(
            SelectedDate,
            SelectedShift,
            _loadedEntries,
            shiftExpenses,
            otherCash,
            DebtorRepayments.ToList(),
            hsdRate, msIRate, msIIRate, cngRate,
            tidSheetToday, tidSheetTomorrow,
            stationName);

        ApplyShiftReportReconciliationBindings(report);
    }

    private void ApplyShiftReportReconciliationBindings(ShiftReportDto report)
    {
        ReportReconciliationHelper.EnsureShiftReportReconciliationParity(report);
        CurrentReport = report;

        var dsrSource = report.DsrFuelSales ?? report.FuelSales;
        FuelSaleRows = new ObservableCollection<FuelSaleRowDto>(dsrSource);
        TotalLitres = report.DsrFuelSales != null ? report.DsrTotalFuelLitres : report.TotalFuelLitres;
        TotalFuelSaleAmount = report.DsrFuelSales != null ? report.DsrTotalFuelAmount : report.TotalFuelAmount;
        OtherCashTotal = report.OtherCashTotal;
        GrandTotalSaleAmount = report.GrandTotalSaleAmount;

        // Reconciliation rows — exclude legacy bank/cheque informational recovery rows so UI matches printed reconciliation table,
        // while keeping visible Debtor Repayment and Oil/DEF informational rows.
        var reconRows = new List<ReconciliationRowDto>();
        foreach (var category in report.CollectionBreakdown ?? Enumerable.Empty<CollectionCategoryDto>())
        {
            if (ReportReconciliationHelper.IsInformationalRecoveryRow(category)
                && !string.Equals(category.Category, "Debtor Repayment", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string desc = category.DescriptionWithBreakdown;
            if (category.IsInformational && (string.Equals(category.Category, "Debtor Repayment", StringComparison.OrdinalIgnoreCase)
                || ReportReconciliationHelper.IsManualInformationalOilOrDefRow(category)))
            {
                desc = $"{desc} (Info)";
            }
            reconRows.Add(new ReconciliationRowDto { Description = desc, Amount = category.Amount });
        }
        ReconciliationRows = new ObservableCollection<ReconciliationRowDto>(reconRows);
        ReconciliationTotal = report.ActualCollection;
        GrossSaleTotal = report.GrandTotalSaleAmount;
        ExpectedCollectionTotal = report.ExpectedCollection;
        HasIncludedDebtorRepayment = report.IncludedDebtorRepaymentsTotal > 0.005;
        TotalDsmShort = report.TotalDsmShort;
        PersonalDebtorRows = new ObservableCollection<DsmPersonalDebtorPrintDto>(report.PersonalDebtors ?? new());
        TotalDsmLoss = PersonalDebtorRows.Sum(p => p.Amount);
        Difference = report.Difference;
        IsBalanced = Math.Abs(Difference) < ReportReconciliationHelper.ReconciliationTolerance;

        // Bind repayment breakdown and collection breakdown consistently
        RepaymentBreakdown = new ObservableCollection<RepaymentBreakdownDto>(report.RepaymentBreakdown ?? new List<RepaymentBreakdownDto>());
        CollectionBreakdown = new ObservableCollection<CollectionCategoryDto>(report.CollectionBreakdown ?? new List<CollectionCategoryDto>());

        TestingSummaryRows.Clear();
        if (report.TestingSummaryItems != null)
        {
            foreach (var t in report.TestingSummaryItems)
            {
                TestingSummaryRows.Add(t);
            }
        }
    }

    private void ClearAll()
    {
        ShiftId = 0;
        CurrentReport = null;
        LoadingErrorMessage = "";
        _loadedEntries.Clear();
        DsmSummaryRows.Clear();
        DsmSummaryTotals = null;
        DsmShiftTotals.Clear();
        CollectionBreakdown.Clear();
        FuelSaleRows.Clear();
        TestingSummaryRows.Clear();
        RepaymentBreakdown.Clear();
        NozzleGroups.Clear();
        Cash1Rows.Clear(); Cash1Total = 0;
        Cash2Rows.Clear(); Cash2Total = 0;
        Cash3Rows.Clear(); Cash3Total = 0;
        CreditorRows.Clear(); CreditorsTotal = 0;
        ExpenseRows.Clear(); ExpensesTotal = 0;
        OtherCashRows.Clear(); OtherCashTotal = 0;
        ReconciliationRows.Clear(); ReconciliationTotal = 0;
        PersonalDebtorRows.Clear(); TotalDsmLoss = 0;
        HsdLitres = HsdRate = HsdAmount = 0;
        MsILitres = MsIRate = MsIAmount = 0;
        MsIILitres = MsIIRate = MsIIAmount = 0;
        CngLitres = CngRate = CngAmount = 0;
        TotalLitres = TotalFuelSaleAmount = MsTotalLitres = MsTotalAmount = 0;
        GrandTotalSaleAmount = GrossSaleTotal = Difference = TotalDsmShort = 0;
        IsBalanced = false;
        IsShiftLocked = false;
        DebtorRepayments.Clear();
        DebtorsList.Clear();
        NewDebtorName = "";
        NewRepaymentMode = "Cash";
        NewRepaymentAmount = 0;
        NewChequeNumber = "";
        RepaymentStatusMessage = "";
        NewCardTid = "";
        NewCardBatch = "";
        NewDenom500 = null;
        NewDenom200 = null;
        NewDenom100 = null;
        NewDenom50 = null;
        NewDenom20 = null;
        NewDenom10 = null;
        NewCoins = null;
    }

    [RelayCommand]
    private async Task AddShiftExpenseAsync()
    {
        if (IsShiftLocked) { StatusMessage = "❌ Shift is locked."; return; }
        if (string.IsNullOrWhiteSpace(NewExpenseDescription)) return;
        var result = await _expenseRepo.AddShiftExpenseAsync(ShiftId, NewExpenseDescription, NewExpenseAmount);
        if (result.Success && result.Data != null) 
        { 
            try
            {
                var db = App.Services.GetRequiredService<FuelPro.Data.FuelProDbContext>();
                var pTx = new PettyCashTransaction
                {
                    Date = SelectedDate,
                    Description = $"Shift Expense: {result.Data.Description}",
                    Amount = -result.Data.Amount,
                    Type = "Deduction",
                    ShiftExpenseId = result.Data.ExpenseId,
                    CreatedAt = DateTime.Now
                };
                db.PettyCashTransactions.Add(pTx);
                await db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to create petty cash deduction for expense");
            }

            NewExpenseDescription = ""; 
            NewExpenseAmount = 0; 
            await LoadShiftDataAsync(); 
        }
        else StatusMessage = $"❌ {result.Error}";
    }

    [RelayCommand]
    private async Task RemoveShiftExpenseAsync(int expenseId)
    {
        if (IsShiftLocked) { StatusMessage = "❌ Shift is locked."; return; }
        
        try
        {
            var db = App.Services.GetRequiredService<FuelPro.Data.FuelProDbContext>();
            var pTx = await db.PettyCashTransactions.FirstOrDefaultAsync(t => t.ShiftExpenseId == expenseId);
            if (pTx != null)
            {
                db.PettyCashTransactions.Remove(pTx);
                await db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to remove matching petty cash transaction for expense {ExpenseId}", expenseId);
        }

        var result = await _expenseRepo.DeleteExpenseAsync(expenseId);
        if (result.Success) await LoadShiftDataAsync();
        else StatusMessage = $"❌ {result.Error}";
    }

    [RelayCommand]
    private async Task AddOtherCashRowAsync()
    {
        if (IsShiftLocked) { StatusMessage = "❌ Shift is locked."; return; }
        if (string.IsNullOrWhiteSpace(NewOtherCashDescription)) return;
        var entry = new ShiftOtherCash
        {
            ShiftId = ShiftId > 0 ? ShiftId : null,
            ShiftDate = SelectedDate.Date,
            ShiftNumber = SelectedShift,
            Description = NewOtherCashDescription,
            Amount = NewOtherCashAmount,
            IsEditable = true
        };
        var result = await _otherCashRepo.AddAsync(entry);
        if (result.Success) { NewOtherCashDescription = ""; NewOtherCashAmount = 0; await LoadShiftDataAsync(); }
        else StatusMessage = $"❌ {result.Error}";
    }

    [RelayCommand]
    private async Task RemoveOtherCashRowAsync(int id)
    {
        if (IsShiftLocked) { StatusMessage = "❌ Shift is locked."; return; }
        var result = await _otherCashRepo.DeleteAsync(id);
        if (result.Success) await LoadShiftDataAsync();
        else StatusMessage = $"❌ {result.Error}";
    }

    [RelayCommand]
    private async Task LockShiftAsync()
    {
        if (ShiftId == 0) return;
        var shiftLabel = SelectedShift switch { "A" => "I", "B" => "II", "C" => "III", _ => SelectedShift };
        var confirm = MessageBox.Show(
            $"Lock Shift {shiftLabel} for {SelectedDate:dd MMM yyyy}?\nThis cannot be undone.",
            "Confirm Lock", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        // Auto-save tank stocks and propagate calculations before locking!
        var saveInvRes = await _inventoryService.SaveAndPersistInventoryAsync(SelectedDate, SelectedShift, NozzleGroups.ToList());
        if (!saveInvRes.Success)
        {
            StatusMessage = $"❌ Failed to save tank inventory before locking: {saveInvRes.Error}";
            return;
        }

        var propRes = await _inventoryService.PropagateInventoryCalculationsAsync(SelectedDate, SelectedShift);
        if (!propRes.Success)
        {
            _logger.Warning("Propagation failed during lock shift: {Error}", propRes.Error);
        }

        var result = await _shiftRepo.LockShiftAsync(ShiftId);
        if (result.Success) { StatusMessage = "✅ Shift locked successfully!"; await LoadShiftDataAsync(); }
        else StatusMessage = $"❌ {result.Error}";
    }

    private readonly ExcelExportService? _excelExportService = App.Services?.GetService<ExcelExportService>();

    [RelayCommand]
    private async Task ExportExcelAsync()
    {
        if (CurrentReport == null)
        {
            MessageBox.Show("No shift data available to export.", "Export Notice", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"ShiftTotal_Shift{SelectedShift}_{SelectedDate:yyyyMMdd}.xlsx",
                DefaultExt = ".xlsx",
                Filter = "Excel Worksheets (*.xlsx)|*.xlsx"
            };

            if (dialog.ShowDialog() == true)
            {
                var filePath = await _excelExportService.ExportShiftTotalReportAsync(CurrentReport, dialog.FileName);
                MessageBox.Show($"Shift Total report exported successfully to:\n{filePath}", "Export Successful", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to export Shift Total report to Excel");
            MessageBox.Show($"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (!HasData) return;
        try
        {
            var shiftLabel = SelectedShift switch { "A" => "1", "B" => "2", "C" => "3", _ => SelectedShift };
            var dateStr = SelectedDate.ToString("yyyyMMdd");
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "ZIP files (*.zip)|*.zip",
                FileName = $"ShiftReport_{dateStr}_Shift{shiftLabel}.zip"
            };
            if (dialog.ShowDialog() != true) return;

            using var zipStream = new FileStream(dialog.FileName, FileMode.Create);
            using var zip = new ZipArchive(zipStream, ZipArchiveMode.Create);

            WriteCsvEntry(zip, $"DSM_Summary_{dateStr}_Shift{shiftLabel}.csv", w =>
            {
                w.WriteLine("DSM Name,Pump No.,P.Pe Card (Morning),P.Pe Card (Night),Phone Pe,PineLab Card (Morning),PineLab Card (Night),Petro Card,Bank Cash,Debit,Expenses,Testing,Cash In Hand,Others,Gross Sale");
                foreach (var r in DsmSummaryRows)
                    w.WriteLine($"{r.DsmName},{r.PumpId},{r.PhonePeCardMorning:F2},{r.PhonePeCardNight:F2},{r.PhonePe:F2},{r.CreditCardMorning:F2},{r.CreditCardNight:F2},{r.PetroCard:F2},{r.CashDeposit:F2},{r.Debit:F2},{r.Expenses:F2},{r.Testing:F2},{r.CashInHand:F2},{r.Others:F2},{r.GrossSales:F2}");
                if (DsmSummaryTotals != null)
                    w.WriteLine($"TOTAL,,{DsmSummaryTotals.PhonePeCardMorning:F2},{DsmSummaryTotals.PhonePeCardNight:F2},{DsmSummaryTotals.PhonePe:F2},{DsmSummaryTotals.CreditCardMorning:F2},{DsmSummaryTotals.CreditCardNight:F2},{DsmSummaryTotals.PetroCard:F2},{DsmSummaryTotals.CashDeposit:F2},{DsmSummaryTotals.Debit:F2},{DsmSummaryTotals.Expenses:F2},{DsmSummaryTotals.Testing:F2},{DsmSummaryTotals.CashInHand:F2},{DsmSummaryTotals.Others:F2},{DsmSummaryTotals.GrossSales:F2}");
            });

            WriteCsvEntry(zip, $"Cash_Details_{dateStr}_Shift{shiftLabel}.csv", w =>
            {
                w.WriteLine("Type,Amount");
                w.WriteLine($"Cash 1,{Cash1Total:F2}");
                w.WriteLine($"Cash 2,{Cash2Total:F2}");
                w.WriteLine($"Cash 3,{Cash3Total:F2}");
            });

            WriteCsvEntry(zip, $"Debtors_{dateStr}_Shift{shiftLabel}.csv", w =>
            {
                w.WriteLine("DSM Name,Pump No.,Name,Cheque No.,Amount");
                foreach (var r in CreditorRows) w.WriteLine($"{r.DsmName},{r.PumpId},{r.DebtorName},{r.ChequeNo},{r.Amount:F2}");
                w.WriteLine($"TOTAL,,,,{CreditorsTotal:F2}");
            });

            WriteCsvEntry(zip, $"Expenses_{dateStr}_Shift{shiftLabel}.csv", w =>
            {
                w.WriteLine("DSM Name,Pump No.,Description,Amount");
                foreach (var r in ExpenseRows) w.WriteLine($"{r.DsmName},{r.PumpId},{r.Description},{r.Amount:F2}");
                w.WriteLine($"TOTAL,,,{ExpensesTotal:F2}");
            });

            WriteCsvEntry(zip, $"Fuel_Sale_{dateStr}_Shift{shiftLabel}.csv", w =>
            {
                w.WriteLine("Description,Litres,Rate,Amount");
                w.WriteLine($"HSD,{HsdLitres:F4},{HsdRate:F2},{HsdAmount:F2}");
                w.WriteLine($"MS-I,{MsILitres:F4},{MsIRate:F2},{MsIAmount:F2}");
                w.WriteLine($"MS-II,{MsIILitres:F4},{MsIIRate:F2},{MsIIAmount:F2}");
                foreach (var r in OtherCashRows) w.WriteLine($"{r.Description},,,{r.Amount:F2}");
                w.WriteLine($"TOTAL,{TotalLitres:F4},,{GrandTotalSaleAmount:F2}");
            });

            WriteCsvEntry(zip, $"Reconciliation_{dateStr}_Shift{shiftLabel}.csv", w =>
            {
                w.WriteLine("Description,Amount");
                foreach (var r in ReconciliationRows) w.WriteLine($"{r.Description},{r.Amount:F2}");
                w.WriteLine($"TOTAL,{ReconciliationTotal:F2}");
                w.WriteLine($"Gross Sale (Fuel),{GrossSaleTotal:F2}");
                w.WriteLine($"Difference,{Difference:F2}");
            });

            StatusMessage = $"✅ Exported to {dialog.FileName}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "CSV export failed");
            StatusMessage = $"❌ Export failed: {ex.Message}";
        }
    }

    private static void WriteCsvEntry(ZipArchive zip, string name, Action<StreamWriter> writeAction)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writeAction(writer);
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadShiftDataAsync();

    private async Task LoadDebtorRepaymentsAsync()
    {
        DebtorRepayments.Clear();
        DebtorsList.Clear();

        var debtorsRes = await _creditorRepo.GetAllActiveAsync();
        if (debtorsRes.Success && debtorsRes.Data != null)
        {
            foreach (var d in debtorsRes.Data)
            {
                DebtorsList.Add(d);
            }
        }

        var repaymentsRes = await _repaymentRepo.GetByDateRangeAsync(SelectedDate.Date.AddDays(-1), SelectedDate.Date.AddDays(1));
        if (repaymentsRes.Success && repaymentsRes.Data != null)
        {
            foreach (var r in repaymentsRes.Data)
            {
                var classified = SettlementWindowResolver.Classify(r);
                DateTime repDate = classified.IsValid ? classified.BusinessDate : r.RepaymentDate.Date;
                if (repDate == SelectedDate.Date)
                {
                    var cycleService = new ShiftCycleService();
                    var normRShift = !string.IsNullOrWhiteSpace(r.ShiftNumber) ? cycleService.NormalizeShiftType(r.ShiftNumber) : null;
                    var normSelShift = cycleService.NormalizeShiftType(SelectedShift);

                    bool match = false;
                    if (normRShift != null)
                    {
                        match = string.Equals(normRShift, normSelShift, StringComparison.OrdinalIgnoreCase);
                    }
                    else if (normSelShift == "B" && classified.SettlementWindow == "Day")
                    {
                        match = true;
                    }
                    else if (normSelShift == "C" && classified.SettlementWindow == "Night")
                    {
                        match = true;
                    }
                    else if (normSelShift == "A" && classified.SettlementWindow == "Morning")
                    {
                        match = true;
                    }

                    if (match)
                    {
                        DebtorRepayments.Add(r);
                    }
                }
            }
        }

        // Personal Debtor repayments are handled under DSM Loss section
    }

    [RelayCommand]
    private async Task AddDebtorRepaymentAsync()
    {
        if (IsShiftLocked)
        {
            RepaymentStatusMessage = "❌ Shift is locked.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewDebtorName))
        {
            RepaymentStatusMessage = "❌ Debtor Name is required.";
            return;
        }

        if (NewRepaymentAmount <= 0)
        {
            RepaymentStatusMessage = "❌ Amount must be greater than zero.";
            return;
        }

        // Validate outstanding balance: Outstanding Balance = Total Debit - Total Repayments
        var allEntriesResult = await _dsmRepo.GetEntriesForDateRangeAsync(new DateTime(2000, 1, 1), DateTime.Today.AddYears(1));
        double totalDebit = 0;
        if (allEntriesResult.Success && allEntriesResult.Data != null)
        {
            totalDebit = allEntriesResult.Data
                .SelectMany(e => e.DebitEntries)
                .Where(d => d.DebtorName.Trim().Equals(NewDebtorName.Trim(), StringComparison.OrdinalIgnoreCase))
                .Sum(d => d.Amount);
        }

        double totalRepayments = 0;
        var repaymentsResult = await _repaymentRepo.GetByDateRangeAsync(new DateTime(2000, 1, 1), DateTime.Today.AddYears(1));
        if (repaymentsResult.Success && repaymentsResult.Data != null)
        {
            totalRepayments = repaymentsResult.Data
                .Where(r => r.CreditorName.Trim().Equals(NewDebtorName.Trim(), StringComparison.OrdinalIgnoreCase))
                .Sum(r => r.Amount);
        }

        var repayment = new CreditorRepayment
        {
            CreditorName = NewDebtorName.Trim(),
            RepaymentDate = SettlementWindowResolver.GetRepaymentDateTime(SelectedDate.Date, SelectedShift, DateTime.Now),
            ShiftNumber = SelectedShift,
            PaymentMode = NewRepaymentMode,
            ChequeNo = NewRepaymentMode == "Cheque" ? NewChequeNumber?.Trim() : null,
            Amount = NewRepaymentAmount,
            CreatedAt = DateTime.Now,
            CardTid = (NewRepaymentMode == "PhonePe" || NewRepaymentMode == "Credit Card" || NewRepaymentMode == "PineLabs Card" || NewRepaymentMode == "PetroCard" || NewRepaymentMode == "Petro Card" || NewRepaymentMode == "Others") ? NewCardTid?.Trim() : null,
            CardBatch = (NewRepaymentMode == "PhonePe" || NewRepaymentMode == "Credit Card" || NewRepaymentMode == "PineLabs Card" || NewRepaymentMode == "PetroCard" || NewRepaymentMode == "Petro Card" || NewRepaymentMode == "Others") ? NewCardBatch?.Trim() : null,
            Denom500 = NewRepaymentMode == "Cash" ? (NewDenom500 ?? 0) : 0,
            Denom200 = NewRepaymentMode == "Cash" ? (NewDenom200 ?? 0) : 0,
            Denom100 = NewRepaymentMode == "Cash" ? (NewDenom100 ?? 0) : 0,
            Denom50 = NewRepaymentMode == "Cash" ? (NewDenom50 ?? 0) : 0,
            Denom20 = NewRepaymentMode == "Cash" ? (NewDenom20 ?? 0) : 0,
            Denom10 = NewRepaymentMode == "Cash" ? (NewDenom10 ?? 0) : 0,
            Coins = NewRepaymentMode == "Cash" ? (int)(NewCoins ?? 0.0) : 0
        };

        var result = await _repaymentRepo.AddAsync(repayment);
        if (result.Success)
        {
            RepaymentStatusMessage = "✅ Repayment logged successfully!";
            NewDebtorName = "";
            NewRepaymentAmount = 0;
            NewChequeNumber = "";
            NewRepaymentMode = "Cash";
            NewCardTid = "";
            NewCardBatch = "";
            NewDenom500 = null;
            NewDenom200 = null;
            NewDenom100 = null;
            NewDenom50 = null;
            NewDenom20 = null;
            NewDenom10 = null;
            NewCoins = null;
            DsmEntryService.RaiseDebtorChanged();
            DsmEntryService.RaiseDsmEntryChanged();
            await LoadShiftDataAsync();
        }
        else
        {
            RepaymentStatusMessage = $"❌ {result.Error}";
        }
    }

    [RelayCommand]
    private async Task DeleteDebtorRepaymentAsync(CreditorRepayment? repayment)
    {
        if (repayment == null) return;
        if (IsShiftLocked)
        {
            RepaymentStatusMessage = "❌ Shift is locked.";
            return;
        }

        var result = await _repaymentRepo.DeleteAsync(repayment.CreditorRepaymentId);
        if (result.Success)
        {
            RepaymentStatusMessage = "✅ Repayment deleted.";
            DsmEntryService.RaiseDebtorChanged();
            DsmEntryService.RaiseDsmEntryChanged();
            await LoadShiftDataAsync();
        }
        else
        {
            RepaymentStatusMessage = $"❌ {result.Error}";
        }
    }

    /// <summary>
    /// Returns shift display label: A→I, B→II, C→III
    /// </summary>
    public static string GetShiftDisplayLabel(string shiftType) => shiftType switch
    {
        "A" => "Shift I",
        "B" => "Shift II",
        "C" => "Shift III",
        _ => $"Shift {shiftType}"
    };

    [RelayCommand]
    private async Task SaveTankStocksAsync()
    {
        try
        {
            var saveResult = await _inventoryService.SaveAndPersistInventoryAsync(SelectedDate, SelectedShift, NozzleGroups.ToList());
            if (saveResult.Success)
            {
                var propResult = await _inventoryService.PropagateInventoryCalculationsAsync(SelectedDate, SelectedShift);
                if (propResult.Success)
                {
                    StatusMessage = "✅ Tank stocks saved and propagated successfully!";
                }
                else
                {
                    StatusMessage = $"⚠️ Saved, but propagation failed: {propResult.Error}";
                }
                await LoadShiftDataAsync();
            }
            else
            {
                StatusMessage = $"❌ Save failed: {saveResult.Error}";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save tank stocks");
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
}
