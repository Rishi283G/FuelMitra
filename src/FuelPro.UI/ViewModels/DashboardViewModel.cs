using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;
using System.Linq;

namespace FuelPro.UI.ViewModels;

public partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly ShiftCalculationService _calcService;
    private readonly IShiftRepository _shiftRepository;
    private readonly IDsmEntryRepository _dsmEntryRepository;
    private readonly IDsmCalculationService _dsmCalculationService;
    private readonly ICreditorRepaymentRepository _repaymentRepo;
    private readonly ICreditorRepository _creditorRepo;

    [ObservableProperty] private ShiftSummaryDto? _morningShift;
    [ObservableProperty] private ShiftSummaryDto? _afternoonShift;
    [ObservableProperty] private ShiftSummaryDto? _nightShift;
    [ObservableProperty] private double _todayTotalSale;
    [ObservableProperty] private double _todayTotalLitres;
    [ObservableProperty] private double _todayTotalCash;
    [ObservableProperty] private double _todayTotalDigital;
    [ObservableProperty] private double _todayCollection;
    [ObservableProperty] private int _pendingMismatchCount;
    [ObservableProperty] private double _todayTotalMismatch;

    [ObservableProperty] private double _todayTotalPhonePe;
    [ObservableProperty] private double _todayTotalPhonePeCardMorning;
    [ObservableProperty] private double _todayTotalPhonePeCardNight;
    [ObservableProperty] private double _todayTotalCreditCard;
    [ObservableProperty] private double _todayTotalPetroCard;
    [ObservableProperty] private double _todayTotalBankCash;
    [ObservableProperty] private double _todayTotalCashInHand;
    [ObservableProperty] private double _todayTotalExpenses;
    public System.Collections.ObjectModel.ObservableCollection<DebitRegisterRowDto> TodayDebtorsList { get; } = new();
    [ObservableProperty] private double _totalCreditorsToday;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private DateTime _selectedDate = DateTime.Today;
    [ObservableProperty] private DateTime _startDate = DateTime.Today;
    [ObservableProperty] private DateTime _endDate = DateTime.Today;
    [ObservableProperty] private string _selectedPreset = "Today";

    public string[] Presets { get; } = { "Today", "Yesterday", "This Week", "This Month", "Last 7 Days", "Last 30 Days", "Custom" };

    // Creditor Repayment & Tracker tracking
    public System.Collections.ObjectModel.ObservableCollection<FuelPro.Core.Models.Creditor> Creditors { get; } = new();
    public System.Collections.ObjectModel.ObservableCollection<FuelPro.Core.Models.CreditorRepayment> Repayments { get; } = new();
    public System.Collections.ObjectModel.ObservableCollection<CreditorBalanceDto> OutstandingCreditors { get; } = new();
    [ObservableProperty] private string _newCreditorName = "";
    [ObservableProperty] private string _newRepaymentMode = "Cash";
    [ObservableProperty] private string _newChequeNumber = "";
    [ObservableProperty] private double _newRepaymentAmount;
    [ObservableProperty] private string _newRepaymentShift = "Shift A";
    public string[] RepaymentShiftOptions { get; } = { "Shift A", "Shift B", "Shift C" };
    [ObservableProperty] private string _repaymentStatusMessage = "";

    public string[] PaymentModes { get; } = { "Cash", "PhonePe", "PineLabs Card", "PetroCard", "Bank Transfer", "Cheque" };

    // ─── AGS Tank Stock & Shift Status ─────────────────────────────────────
    // Shift import status
    [ObservableProperty] private bool _agsShiftAImported;
    [ObservableProperty] private bool _agsShiftBImported;
    [ObservableProperty] private bool _agsShiftCImported;
    [ObservableProperty] private string _agsShiftATime = "Pending";
    [ObservableProperty] private string _agsShiftBTime = "Pending";
    [ObservableProperty] private string _agsShiftCTime = "Pending";
    [ObservableProperty] private int _agsShiftsImported;
    [ObservableProperty] private bool _agsAllShiftsImported;

    // Day totals from AGS
    [ObservableProperty] private double _agsDayHsd;
    [ObservableProperty] private double _agsDayMsI;
    [ObservableProperty] private double _agsDayMsII;
    [ObservableProperty] private double _agsDayTotal;

    // Tank stock
    [ObservableProperty] private double _hsdOpeningStock;
    [ObservableProperty] private double _hsdClosingStock;
    [ObservableProperty] private double _hsdDispensed;
    [ObservableProperty] private double _msIOpeningStock;
    [ObservableProperty] private double _msIClosingStock;
    [ObservableProperty] private double _msIDispensed;
    [ObservableProperty] private double _msIIOpeningStock;
    [ObservableProperty] private double _msIIClosingStock;
    [ObservableProperty] private double _msIIDispensed;

    // Tank level %
    [ObservableProperty] private double _hsdLevelPct;
    [ObservableProperty] private double _msILevelPct;
    [ObservableProperty] private double _msIILevelPct;

    // Per-shift breakdown
    [ObservableProperty] private double _agsShiftAHsd;
    [ObservableProperty] private double _agsShiftBHsd;
    [ObservableProperty] private double _agsShiftCHsd;
    [ObservableProperty] private double _agsShiftAMsI;
    [ObservableProperty] private double _agsShiftBMsI;
    [ObservableProperty] private double _agsShiftCMsI;
    [ObservableProperty] private double _agsShiftAMsII;
    [ObservableProperty] private double _agsShiftBMsII;
    [ObservableProperty] private double _agsShiftCMsII;
    [ObservableProperty] private double _agsShiftATotal;
    [ObservableProperty] private double _agsShiftBTotal;
    [ObservableProperty] private double _agsShiftCTotal;

    // Nozzle day summary
    public ObservableCollection<NozzleDaySummaryRow> NozzleDaySummaries { get; } = new();

    // AGS status label
    [ObservableProperty] private string _agsStatusLabel = "No AGS data";
    [ObservableProperty] private bool _hasAgsData;

    // Database Integrity warning banner
    [ObservableProperty] private bool _showIntegrityWarning;
    [ObservableProperty] private string _integrityWarningMessage = "";

    private int _pendingReloadQueued;
    private bool _disposed;

    public DashboardViewModel()
    {
        _calcService = App.Services.GetRequiredService<ShiftCalculationService>();
        _shiftRepository = App.Services.GetRequiredService<IShiftRepository>();
        _dsmEntryRepository = App.Services.GetRequiredService<IDsmEntryRepository>();
        _dsmCalculationService = App.Services.GetRequiredService<IDsmCalculationService>();
        _repaymentRepo = App.Services.GetRequiredService<ICreditorRepaymentRepository>();
        _creditorRepo = App.Services.GetRequiredService<ICreditorRepository>();

        if (App.StartupIntegrityReport != null && App.StartupIntegrityReport.HasIssues)
        {
            ShowIntegrityWarning = true;
            IntegrityWarningMessage = $"⚠️ Database integrity issues detected: {App.StartupIntegrityReport.DuplicateDsmEntries} duplicate DSM entries, {App.StartupIntegrityReport.DuplicateDebitEntries} duplicate debits, {App.StartupIntegrityReport.OrphanRecords} orphans. Please contact administrator or check Developer Tools → Data Integrity.";
        }

        if (App.Services != null)
        {
            DsmEntryService.DsmEntryChanged += OnOperationalDataChanged;
            DsmEntryService.DebtorChanged += OnOperationalDataChanged;
        }

        _ = LoadDataAsync();
        _ = LoadAgsDataAsync();
    }

    private void OnOperationalDataChanged()
    {
        if (_disposed) return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished && dispatcher.Thread.IsAlive)
        {
            if (System.Threading.Interlocked.Exchange(ref _pendingReloadQueued, 1) == 0)
            {
                dispatcher.InvokeAsync(async () =>
                {
                    System.Threading.Interlocked.Exchange(ref _pendingReloadQueued, 0);
                    if (!_disposed)
                    {
                        await LoadDataAsync();
                    }
                });
            }
        }
        else
        {
            _ = LoadDataAsync();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DsmEntryService.DsmEntryChanged -= OnOperationalDataChanged;
        DsmEntryService.DebtorChanged -= OnOperationalDataChanged;
        GC.SuppressFinalize(this);
    }

    [RelayCommand]
    private void DismissIntegrityWarning()
    {
        ShowIntegrityWarning = false;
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
            _ = LoadDataAsync();
            _ = LoadAgsDataAsync();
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

        _ = LoadDataAsync();
        _ = LoadAgsDataAsync();
    }

    partial void OnStartDateChanged(DateTime value)
    {
        if (!_isUpdatingPreset)
        {
            SelectedPreset = "Custom";
            _ = LoadDataAsync();
            _ = LoadAgsDataAsync();
        }
    }

    partial void OnEndDateChanged(DateTime value)
    {
        if (!_isUpdatingPreset)
        {
            _isUpdatingPreset = true;
            SelectedDate = value;
            SelectedPreset = "Custom";
            _isUpdatingPreset = false;
            _ = LoadDataAsync();
            _ = LoadAgsDataAsync();
        }
    }

    [RelayCommand]
    private async Task LoadDataAsync()
    {
        IsLoading = true;
        try
        {
            var start = StartDate.Date;
            var end = EndDate.Date;

            var reportService = App.Services.GetService<IReportService>();
            var shiftCycleService = App.Services.GetService<IShiftCycleService>() ?? new ShiftCycleService();
            var collectionTypeService = App.Services.GetService<ICollectionTypeService>();
            if (reportService == null)
            {
                reportService = new ReportService(new ShiftAggregationService(shiftCycleService, collectionTypeService), App.Services);
            }

            var settingsRepo = App.Services.GetService<ISettingsRepository>();
            var otherCashRepo = App.Services.GetService<IShiftOtherCashRepository>();
            var expenseRepo = App.Services.GetService<IExpenseRepository>();
            var featureToggleService = App.Services.GetService<IFeatureToggleService>();

            // Reset all calculated metrics up front so repeated LoadDataAsync calls are strictly idempotent
            MorningShift = null;
            AfternoonShift = null;
            NightShift = null;
            TodayTotalSale = 0;
            TodayTotalLitres = 0;
            TodayTotalCash = 0;
            TodayTotalDigital = 0;
            TodayCollection = 0;
            PendingMismatchCount = 0;
            TodayTotalMismatch = 0;
            TotalCreditorsToday = 0;
            TodayTotalPhonePe = 0;
            TodayTotalPhonePeCardMorning = 0;
            TodayTotalPhonePeCardNight = 0;
            TodayTotalCreditCard = 0;
            TodayTotalPetroCard = 0;
            TodayTotalBankCash = 0;
            TodayTotalCashInHand = 0;
            TodayTotalExpenses = 0;
            TodayDebtorsList.Clear();
            Repayments.Clear();

            // Repositories apply inclusive [start, end] semantics (< end.AddDays(1)) for operational tables
            var entriesResult = await _dsmEntryRepository.GetEntriesForDateRangeAsync(start, end);
            var rawEntries = entriesResult.Success && entriesResult.Data != null ? entriesResult.Data : new List<DsmEntry>();
            var entries = rawEntries
                .Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= start && e.Shift.ShiftDate.Date <= end)
                .ToList();

            var shiftsResult = await _shiftRepository.GetShiftsByDateRangeAsync(start, end);
            var rawShifts = shiftsResult.Success && shiftsResult.Data != null ? shiftsResult.Data : new List<Shift>();
            var todayShifts = rawShifts
                .Where(s => s.ShiftDate.Date >= start && s.ShiftDate.Date <= end)
                .ToList();
            var todayShiftIds = todayShifts.Select(s => s.ShiftId).ToHashSet();

            var otherCashList = new List<ShiftOtherCash>();
            if (otherCashRepo != null)
            {
                var otherCashResult = await otherCashRepo.GetByDateRangeAsync(start, end);
                if (otherCashResult.Success && otherCashResult.Data != null)
                {
                    otherCashList = otherCashResult.Data
                        .Where(o => o.ShiftDate.Date >= start && o.ShiftDate.Date <= end)
                        .ToList();
                }
            }

            var shiftExpenses = new List<Expense>();
            if (expenseRepo != null && todayShiftIds.Count > 0)
            {
                var shiftExpensesResult = await expenseRepo.GetExpensesByShiftIdsAsync(todayShiftIds.ToList());
                if (shiftExpensesResult.Success && shiftExpensesResult.Data != null)
                {
                    shiftExpenses = shiftExpensesResult.Data;
                }
            }

            // Repayments require D..D+1 window so D+1 Shift A repayments settling onto date D via SettlementWindowResolver are included
            var repaymentsResult = await _repaymentRepo.GetByDateRangeAsync(start, end.AddDays(1));
            var repayments = repaymentsResult.Success && repaymentsResult.Data != null
                ? repaymentsResult.Data
                : new List<CreditorRepayment>();

            double defaultHsd = 90.35;
            double defaultMsI = 103.81;
            double defaultMsII = 103.81;
            double defaultCng = 85.0;
            string stationName = "Mitali Service Station";
            if (settingsRepo != null)
            {
                var settingsResult = await settingsRepo.GetSettingsAsync();
                if (settingsResult.Success && settingsResult.Data != null)
                {
                    defaultHsd = settingsResult.Data.HsdRate;
                    defaultMsI = settingsResult.Data.MsIRate;
                    defaultMsII = settingsResult.Data.MsIIRate;
                    defaultCng = settingsResult.Data.CngRate;
                    if (!string.IsNullOrWhiteSpace(settingsResult.Data.PumpStationName))
                    {
                        stationName = settingsResult.Data.PumpStationName;
                    }
                }
            }

            // Canonical shift summaries (including Shift A, B, and normalized Shift C; missing Shift C remains null)
            MorningShift = BuildShiftSummary(
                todayShifts, entries, otherCashList, shiftExpenses, repayments,
                reportService, shiftCycleService,
                defaultHsd, defaultMsI, defaultMsII, defaultCng, stationName,
                "A", returnNullWhenEmpty: false);

            AfternoonShift = BuildShiftSummary(
                todayShifts, entries, otherCashList, shiftExpenses, repayments,
                reportService, shiftCycleService,
                defaultHsd, defaultMsI, defaultMsII, defaultCng, stationName,
                "B", returnNullWhenEmpty: false);

            NightShift = BuildShiftSummary(
                todayShifts, entries, otherCashList, shiftExpenses, repayments,
                reportService, shiftCycleService,
                defaultHsd, defaultMsI, defaultMsII, defaultCng, stationName,
                "C", returnNullWhenEmpty: true);

            // Canonical day calculation via ReportService + ReportReconciliationHelper
            var dayReport = reportService.CalculateDayReport(
                start,
                end,
                entries,
                shiftExpenses,
                repayments,
                defaultHsd, defaultMsI, defaultMsII, defaultCng,
                stationName);

            double otherCashTotal = otherCashList.Sum(o => o.Amount);
            double effectiveOtherCash = Math.Max(dayReport.OtherCashTotal, otherCashTotal);

            // Preserve Q1: TodayTotalSale = TotalFuelAmount + OtherCashTotal + OilDefSalesTotal (Gross meter fuel + other cash + legacy Oil/DEF)
            TodayTotalSale = dayReport.TotalFuelAmount + effectiveOtherCash + dayReport.OilDefSalesTotal;
            TodayTotalLitres = dayReport.TotalFuelLitres;
            TodayCollection = dayReport.ActualCollection;
            TodayTotalMismatch = dayReport.Difference;

            TodayTotalBankCash = dayReport.Cash1.GrandTotal;
            TodayTotalCashInHand = dayReport.Cash2.GrandTotal + dayReport.Cash3.GrandTotal;
            TodayTotalCash = TodayTotalBankCash + TodayTotalCashInHand;

            var summaryRows = dayReport.DsmSummaryRows ?? new List<DsmSummaryRowDto>();
            var summaryTotals = dayReport.DsmSummaryTotals ?? new DsmSummaryRowDto();

            TodayTotalPhonePe = summaryRows.Sum(r => Math.Max(r.PhonePe, r.PhonePeTotal));
            TodayTotalPhonePeCardMorning = summaryTotals.PhonePeCardMorning + summaryTotals.PhonePeCardDay;
            TodayTotalPhonePeCardNight = summaryTotals.PhonePeCardNight;
            TodayTotalCreditCard = summaryTotals.CreditCardPureTotal + summaryTotals.PineLabsCard;
            TodayTotalPetroCard = summaryTotals.PetroCardTotal;
            TodayTotalDigital = TodayTotalPhonePe
                + summaryTotals.PhonePeCardTotal
                + summaryTotals.CreditCardPureTotal
                + summaryTotals.PetroCardTotal
                + summaryTotals.DynamicCollectionsTotal;

            // Entry-level expenses + KhandharePetroleumEntries (shift-level expenses remain excluded from TodayCollection and ExpensesTotal)
            double personalLedgerTotal = dayReport.KhandhareEntries?.Sum(k => k.Amount) ?? 0;
            TodayTotalExpenses = dayReport.ExpensesTotal + personalLedgerTotal;

            TotalCreditorsToday = dayReport.CreditorsTotal;
            if (dayReport.CreditorRows != null)
            {
                foreach (var row in dayReport.CreditorRows)
                {
                    TodayDebtorsList.Add(row);
                }
            }

            // Compute entry-group pending mismatch alerts on merged connected-pump entries using DsmEntryCalculationBuilder
            bool isUnifiedMode = featureToggleService?.IsFeatureEnabled("UnifiedDsmEntryEnabled", false) ?? false;

            var mergedEntries = ReportService.MergeConnectedPumpEntries(entries);
            var validCustomerRepayments = repayments
                .Where(r => r != null
                    && r.Amount > 0.0001
                    && !r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals((r.PaymentMode ?? string.Empty).Trim(), "Pending", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals((r.PaymentMode ?? string.Empty).Trim(), "Rejected", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals((r.PaymentMode ?? string.Empty).Trim(), "Cancelled", StringComparison.OrdinalIgnoreCase)
                    && !(r.ChequeNo ?? string.Empty).Contains("[Pending]", StringComparison.OrdinalIgnoreCase)
                    && !(r.ChequeNo ?? string.Empty).Contains("[Rejected]", StringComparison.OrdinalIgnoreCase)
                    && !(r.ChequeNo ?? string.Empty).Contains("[Cancelled]", StringComparison.OrdinalIgnoreCase)
                    && !(r.ChequeNo ?? string.Empty).Contains("[Canceled]", StringComparison.OrdinalIgnoreCase)
                    && !(r.ChequeNo ?? string.Empty).Contains("[Unsettled]", StringComparison.OrdinalIgnoreCase)
                    && !(r.ChequeNo ?? string.Empty).Contains("[Draft]", StringComparison.OrdinalIgnoreCase))
                .Where(r =>
                {
                    var classified = SettlementWindowResolver.Classify(r);
                    var bizDate = classified.IsValid ? classified.BusinessDate : r.RepaymentDate.Date;
                    return bizDate >= start && bizDate <= end;
                })
                .ToList();

            foreach (var merged in mergedEntries)
            {
                var normShift = shiftCycleService.NormalizeShiftType(merged.Shift?.ShiftType ?? string.Empty);
                decimal entryRepayments = 0m;
                if (merged.DsmEntryId > 0)
                {
                    entryRepayments = (decimal)validCustomerRepayments
                        .Where(r => DebtorRepaymentAccountingHelper.IsDsmCollectedRepayment(r)
                            && (r.ChequeNo ?? string.Empty).Contains($"[Entry:{merged.DsmEntryId}:", StringComparison.OrdinalIgnoreCase))
                        .Sum(r => r.Amount);
                }

                var dto = DsmEntryCalculationBuilder.FromEntryGroup(
                    new[] { merged },
                    splitSettings: new DsmPaymentSplitSettings(normShift, true),
                    oilSale: isUnifiedMode ? merged.OilSale : 0m,
                    defSale: isUnifiedMode ? merged.DefSale : 0m,
                    settledDebtorRepayments: entryRepayments,
                    includeSettledDebtorRepaymentsInCollection: isUnifiedMode);
                var calc = _dsmCalculationService.Calculate(dto);
                if (calc.Mismatch > 0.01m)
                {
                    PendingMismatchCount++;
                }
            }

            if (Math.Abs(TodayTotalMismatch) > 0.01 && PendingMismatchCount == 0)
            {
                PendingMismatchCount = 1;
            }

            foreach (var r in repayments.Where(r => r.RepaymentDate.Date >= start && r.RepaymentDate.Date <= end))
            {
                Repayments.Add(r);
            }

            // Feature 3: Creditor Balance Tracker (Outstanding this month)
            await LoadOutstandingCreditorsAsync();

            var creditorsResult = await _creditorRepo.GetAllActiveAsync();
            Creditors.Clear();
            if (creditorsResult.Success && creditorsResult.Data != null)
            {
                foreach (var c in creditorsResult.Data) Creditors.Add(c);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Error loading dashboard data");
        }
        finally { IsLoading = false; }
    }

    private ShiftSummaryDto? BuildShiftSummary(
        List<Shift> shifts,
        List<DsmEntry> entries,
        List<ShiftOtherCash> otherCashList,
        List<Expense> shiftExpenses,
        List<CreditorRepayment> repayments,
        IReportService reportService,
        IShiftCycleService shiftCycleService,
        double defaultHsd,
        double defaultMsI,
        double defaultMsII,
        double defaultCng,
        string stationName,
        string shiftType,
        bool returnNullWhenEmpty)
    {
        var canonicalShift = shiftCycleService.NormalizeShiftType(shiftType);
        var shiftTypeShifts = shifts
            .Where(s => string.Equals(shiftCycleService.NormalizeShiftType(s.ShiftType), canonicalShift, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var shiftIds = shiftTypeShifts.Select(s => s.ShiftId).ToHashSet();

        var shiftEntries = entries
            .Where(e => shiftIds.Contains(e.ShiftId)
                        || (e.Shift != null && string.Equals(shiftCycleService.NormalizeShiftType(e.Shift.ShiftType), canonicalShift, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var shiftOtherCash = otherCashList
            .Where(o => string.Equals(shiftCycleService.NormalizeShiftType(o.ShiftNumber), canonicalShift, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var typeShiftExpenses = shiftExpenses
            .Where(e => e.ShiftId != null && shiftIds.Contains(e.ShiftId.Value))
            .ToList();

        if (returnNullWhenEmpty
            && shiftTypeShifts.Count == 0
            && shiftEntries.Count == 0
            && shiftOtherCash.Count == 0
            && typeShiftExpenses.Count == 0)
        {
            return null;
        }

        var shiftReport = reportService.CalculateShiftReport(
            EndDate.Date,
            canonicalShift,
            shiftEntries,
            typeShiftExpenses,
            shiftOtherCash,
            repayments,
            defaultHsd, defaultMsI, defaultMsII, defaultCng,
            new BusinessDayTidSheet(), new BusinessDayTidSheet(),
            stationName);

        var summaryRows = shiftReport.DsmSummaryRows ?? new List<DsmSummaryRowDto>();
        var summaryTotals = shiftReport.DsmSummaryTotals ?? new DsmSummaryRowDto();

        double hsdLitres = shiftReport.FuelSales
            .Where(f => string.Equals(f.FuelType, "HSD", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.FuelType, "Diesel", StringComparison.OrdinalIgnoreCase)
                        || (f.Description != null && f.Description.Contains("HSD", StringComparison.OrdinalIgnoreCase)))
            .Sum(f => f.Litres);

        double msILitres = shiftReport.FuelSales
            .Where(f => (string.Equals(f.FuelType, "MS-I", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(f.FuelType, "MS", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(f.FuelType, "Petrol", StringComparison.OrdinalIgnoreCase)
                         || (f.Description != null && (f.Description.Contains("MS", StringComparison.OrdinalIgnoreCase) || f.Description.Contains("Petrol", StringComparison.OrdinalIgnoreCase))))
                        && !string.Equals(f.FuelType, "SPEED", StringComparison.OrdinalIgnoreCase)
                        && !(f.Description != null && (f.Description.Contains("SPEED", StringComparison.OrdinalIgnoreCase)
                                                       || f.Description.Contains("XP", StringComparison.OrdinalIgnoreCase)
                                                       || f.Description.Contains("Power", StringComparison.OrdinalIgnoreCase)
                                                       || f.Description.Contains("20KL II", StringComparison.OrdinalIgnoreCase))))
            .Sum(f => f.Litres);

        double msIILitres = shiftReport.FuelSales
            .Where(f => string.Equals(f.FuelType, "SPEED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.FuelType, "Power", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.FuelType, "XP", StringComparison.OrdinalIgnoreCase)
                        || (f.Description != null && (f.Description.Contains("SPEED", StringComparison.OrdinalIgnoreCase)
                                                       || f.Description.Contains("XP", StringComparison.OrdinalIgnoreCase)
                                                       || f.Description.Contains("Power", StringComparison.OrdinalIgnoreCase)
                                                       || f.Description.Contains("20KL II", StringComparison.OrdinalIgnoreCase))))
            .Sum(f => f.Litres);

        double cngLitres = shiftReport.FuelSales
            .Where(f => string.Equals(f.FuelType, "CNG", StringComparison.OrdinalIgnoreCase)
                        || (f.Description != null && f.Description.Contains("CNG", StringComparison.OrdinalIgnoreCase)))
            .Sum(f => f.Litres);

        double phonePeTotal = summaryRows.Sum(r => Math.Max(r.PhonePe, r.PhonePeTotal));
        double totalDigital = phonePeTotal
            + summaryTotals.PhonePeCardTotal
            + summaryTotals.CreditCardPureTotal
            + summaryTotals.PetroCardTotal
            + summaryTotals.DynamicCollectionsTotal;

        double totalExpenses = shiftReport.ExpensesTotal + (shiftReport.KhandhareEntries?.Sum(k => k.Amount) ?? 0);

        return new ShiftSummaryDto
        {
            ShiftDate = EndDate.Date,
            ShiftType = canonicalShift,
            TotalDsmEntries = summaryRows.Count,
            IsLocked = shiftTypeShifts.Any() && shiftTypeShifts.All(s => s.IsLocked),
            TotalFuelSale = shiftReport.TotalFuelAmount + shiftReport.OtherCashTotal + shiftReport.OilDefSalesTotal,
            TotalCash = shiftReport.Cash1.GrandTotal + shiftReport.Cash2.GrandTotal + shiftReport.Cash3.GrandTotal,
            TotalDigitalPayments = totalDigital,
            TotalDebit = shiftReport.CreditorsTotal,
            TotalExpenses = totalExpenses,
            TotalHsdLitres = hsdLitres,
            TotalMsILitres = msILitres,
            TotalMsIILitres = msIILitres,
            TotalCngLitres = cngLitres
        };
    }

    private ShiftSummaryDto AggregateShiftSummary(
        List<Shift> shifts,
        List<DsmEntry> entries,
        List<ShiftOtherCash> otherCashList,
        List<Expense> shiftExpenses,
        string shiftType)
    {
        var shiftCycleService = App.Services.GetService<IShiftCycleService>() ?? new ShiftCycleService();
        var collectionTypeService = App.Services.GetService<ICollectionTypeService>();
        var reportService = App.Services.GetService<IReportService>()
            ?? new ReportService(new ShiftAggregationService(shiftCycleService, collectionTypeService), App.Services);

        return BuildShiftSummary(
            shifts, entries, otherCashList, shiftExpenses, new List<CreditorRepayment>(),
            reportService, shiftCycleService,
            90.35, 103.81, 103.81, 85.0, "Mitali Service Station",
            shiftType, returnNullWhenEmpty: false)!;
    }

    private async Task LoadOutstandingCreditorsAsync()
    {
        OutstandingCreditors.Clear();
        
        var result = await _dsmEntryRepository.GetEntriesForMonthAsync(EndDate.Year, EndDate.Month);
        if (!result.Success || result.Data == null) return;

        var unreturnedDebits = result.Data
            .Where(e => !e.IsReconciled)
            .SelectMany(e => e.DebitEntries)
            .GroupBy(d => d.DebtorName.Trim())
            .ToDictionary(g => g.Key, g => g.Sum(d => d.Amount), StringComparer.OrdinalIgnoreCase);

        var allRepaymentsThisMonth = await _repaymentRepo.GetByMonthAsync(EndDate.Year, EndDate.Month);
        if (allRepaymentsThisMonth.Success && allRepaymentsThisMonth.Data != null)
        {
            var repaymentsByName = allRepaymentsThisMonth.Data
                .GroupBy(r => r.CreditorName.Trim())
                .ToDictionary(g => g.Key, g => g.Sum(r => r.Amount), StringComparer.OrdinalIgnoreCase);

            foreach (var rep in repaymentsByName)
            {
                if (unreturnedDebits.ContainsKey(rep.Key))
                {
                    unreturnedDebits[rep.Key] -= (double)rep.Value;
                }
            }
        }

        foreach (var kvp in unreturnedDebits.Where(k => k.Value > 0).OrderBy(k => k.Key))
        {
            OutstandingCreditors.Add(new CreditorBalanceDto
            {
                DebtorName = kvp.Key,
                TotalDebitAmount = (double)kvp.Value
            });
        }
    }

    [RelayCommand]
    private async Task AddRepaymentAsync()
    {
        if (string.IsNullOrWhiteSpace(NewCreditorName) || NewRepaymentAmount <= 0)
        {
            RepaymentStatusMessage = "❌ Name and Amount are required";
            return;
        }

        var shiftNumber = (NewRepaymentShift ?? "Shift A").Contains("C") ? "C" : ((NewRepaymentShift ?? "Shift A").Contains("B") ? "B" : "A");
        var repaymentDate = SettlementWindowResolver.GetRepaymentDateTime(SelectedDate, shiftNumber);

        var repayment = new FuelPro.Core.Models.CreditorRepayment
        {
            CreditorName = NewCreditorName.Trim(),
            RepaymentDate = repaymentDate,
            PaymentMode = NewRepaymentMode,
            ChequeNo = NewRepaymentMode == "Cheque" ? NewChequeNumber?.Trim() : null,
            Amount = NewRepaymentAmount,
            ShiftNumber = shiftNumber,
            CreatedAt = DateTime.Now
        };

        var result = await _repaymentRepo.AddAsync(repayment);
        if (result.Success)
        {
            RepaymentStatusMessage = "✅ Repayment logged";
            NewCreditorName = "";
            NewRepaymentAmount = 0;
            NewChequeNumber = "";
            NewRepaymentMode = "Cash";
            DsmEntryService.RaiseDsmEntryChanged();
            _ = LoadDataAsync();
        }
        else
        {
            RepaymentStatusMessage = $"❌ {result.Error}";
        }
    }

    [RelayCommand]
    private async Task DeleteRepaymentAsync(FuelPro.Core.Models.CreditorRepayment? repayment)
    {
        if (repayment == null) return;
        var result = await _repaymentRepo.DeleteAsync(repayment.CreditorRepaymentId);
        if (result.Success)
        {
            DsmEntryService.RaiseDsmEntryChanged();
            _ = LoadDataAsync();
        }
    }

    // ─── AGS Daily Summary Loading ──────────────────────────────────────────

    [RelayCommand]
    private async Task LoadAgsDataAsync()
    {
        try
        {
            var agsRepo = App.Services.GetRequiredService<IAgsImportRepository>();
            var shiftCycleService = App.Services.GetService<IShiftCycleService>() ?? new ShiftCycleService();

            AgsShiftAImported = false;
            AgsShiftBImported = false;
            AgsShiftCImported = false;
            AgsShiftATime = "Pending";
            AgsShiftBTime = "Pending";
            AgsShiftCTime = "Pending";
            AgsShiftsImported = 0;
            AgsAllShiftsImported = false;
            AgsDayHsd = 0;
            AgsDayMsI = 0;
            AgsDayMsII = 0;
            AgsDayTotal = 0;
            HsdOpeningStock = 0;
            HsdClosingStock = 0;
            HsdDispensed = 0;
            MsIOpeningStock = 0;
            MsIClosingStock = 0;
            MsIDispensed = 0;
            MsIIOpeningStock = 0;
            MsIIClosingStock = 0;
            MsIIDispensed = 0;
            HsdLevelPct = 0;
            MsILevelPct = 0;
            MsIILevelPct = 0;
            AgsShiftAHsd = 0; AgsShiftAMsI = 0; AgsShiftAMsII = 0; AgsShiftATotal = 0;
            AgsShiftBHsd = 0; AgsShiftBMsI = 0; AgsShiftBMsII = 0; AgsShiftBTotal = 0;
            AgsShiftCHsd = 0; AgsShiftCMsI = 0; AgsShiftCMsII = 0; AgsShiftCTotal = 0;
            NozzleDaySummaries.Clear();

            var allShifts = new List<AgsShiftImport>();
            var allSummaries = new List<AgsDailySummary>();
            var totalDays = Math.Max(1, (EndDate.Date - StartDate.Date).Days + 1);

            for (var dt = StartDate.Date; dt <= EndDate.Date; dt = dt.AddDays(1))
            {
                var shiftsRes = await agsRepo.GetShiftsForDateAsync(dt);
                if (shiftsRes.Success && shiftsRes.Data != null)
                {
                    allShifts.AddRange(shiftsRes.Data.Where(s => s.IsActive));
                }
                var summaryRes = await agsRepo.GetDailySummaryAsync(dt);
                if (summaryRes.Success && summaryRes.Data != null)
                {
                    allSummaries.Add(summaryRes.Data);
                }
            }

            if (!allShifts.Any())
            {
                HasAgsData = false;
                AgsStatusLabel = "No AGS data imported for this date range";
                return;
            }

            static int GetAgsShiftOrder(string? normalizedShift) => normalizedShift switch
            {
                "A" => 0,
                "B" => 1,
                "C" => 2,
                _ => 3
            };

            string NormalizeAgsShift(string? raw) => shiftCycleService.NormalizeShiftType(raw ?? string.Empty);

            // Shift status
            AgsShiftAImported = allShifts.Any(s => NormalizeAgsShift(s.ShiftType) == "A");
            AgsShiftBImported = allShifts.Any(s => NormalizeAgsShift(s.ShiftType) == "B");
            AgsShiftCImported = allShifts.Any(s => NormalizeAgsShift(s.ShiftType) == "C");
            AgsShiftsImported = allShifts.Count;
            AgsAllShiftsImported = allShifts.Count >= totalDays * 3;

            if (StartDate.Date == EndDate.Date)
            {
                var shiftA = allShifts.FirstOrDefault(s => NormalizeAgsShift(s.ShiftType) == "A");
                var shiftB = allShifts.FirstOrDefault(s => NormalizeAgsShift(s.ShiftType) == "B");
                var shiftC = allShifts.FirstOrDefault(s => NormalizeAgsShift(s.ShiftType) == "C");
                AgsShiftATime = shiftA != null ? shiftA.ImportedAt.ToString("hh:mm tt") : "Pending";
                AgsShiftBTime = shiftB != null ? shiftB.ImportedAt.ToString("hh:mm tt") : "Pending";
                AgsShiftCTime = shiftC != null ? shiftC.ImportedAt.ToString("hh:mm tt") : "Pending";
            }
            else
            {
                var countA = allShifts.Count(s => NormalizeAgsShift(s.ShiftType) == "A");
                var countB = allShifts.Count(s => NormalizeAgsShift(s.ShiftType) == "B");
                var countC = allShifts.Count(s => NormalizeAgsShift(s.ShiftType) == "C");
                AgsShiftATime = $"{countA}/{totalDays} Days";
                AgsShiftBTime = $"{countB}/{totalDays} Days";
                AgsShiftCTime = $"{countC}/{totalDays} Days";
            }

            // Day totals & per-shift breakdown (including Shift C)
            foreach (var s in allShifts)
            {
                double hsd = 0, msI = 0, msII = 0;
                if (s.NozzleReadings != null && s.NozzleReadings.Any())
                {
                    hsd  = s.NozzleReadings.Where(r => PumpConfiguration.GetFuelTypeDisplayName(r.PumpNumber, r.NozzleNumber, s.ImportDate) == "HSD"  ).Sum(r => r.NetSaleLitres);
                    msI  = s.NozzleReadings.Where(r => PumpConfiguration.GetFuelTypeDisplayName(r.PumpNumber, r.NozzleNumber, s.ImportDate) == "MS-I" ).Sum(r => r.NetSaleLitres);
                    msII = s.NozzleReadings.Where(r => PumpConfiguration.GetFuelTypeDisplayName(r.PumpNumber, r.NozzleNumber, s.ImportDate) == "MS-II").Sum(r => r.NetSaleLitres);
                }
                else
                {
                    hsd  = s.TotalHsdLitres;
                    msI  = s.TotalMsILitres;
                    msII = s.TotalMsIILitres;
                }

                AgsDayHsd += hsd;
                AgsDayMsI += msI;
                AgsDayMsII += msII;
                AgsDayTotal += (hsd + msI + msII);

                var normShift = NormalizeAgsShift(s.ShiftType);
                if (normShift == "A")
                {
                    AgsShiftAHsd += hsd; AgsShiftAMsI += msI; AgsShiftAMsII += msII; AgsShiftATotal += (hsd + msI + msII);
                }
                else if (normShift == "B")
                {
                    AgsShiftBHsd += hsd; AgsShiftBMsI += msI; AgsShiftBMsII += msII; AgsShiftBTotal += (hsd + msI + msII);
                }
                else if (normShift == "C")
                {
                    AgsShiftCHsd += hsd; AgsShiftCMsI += msI; AgsShiftCMsII += msII; AgsShiftCTotal += (hsd + msI + msII);
                }
            }

            // Tank stock (Opening from earliest shift A->B->C, closing from latest shift A->B->C)
            var sortedShifts = allShifts
                .OrderBy(s => s.ImportDate)
                .ThenBy(s => GetAgsShiftOrder(NormalizeAgsShift(s.ShiftType)))
                .ToList();
            var firstShift = sortedShifts.FirstOrDefault();
            var lastShift = sortedShifts.LastOrDefault();

            HsdOpeningStock = firstShift?.HsdOpeningStock ?? 0;
            HsdClosingStock = lastShift?.HsdClosingStock ?? 0;
            HsdDispensed    = AgsDayHsd;

            MsIOpeningStock  = firstShift?.MsIOpeningStock ?? 0;
            MsIClosingStock  = lastShift?.MsIClosingStock ?? 0;
            MsIDispensed     = AgsDayMsI;

            MsIIOpeningStock = firstShift?.MsIIOpeningStock ?? 0;
            MsIIClosingStock = lastShift?.MsIIClosingStock ?? 0;
            MsIIDispensed    = AgsDayMsII;

            // Tank level % (closing/opening)
            HsdLevelPct  = HsdOpeningStock  > 0 ? HsdClosingStock  / HsdOpeningStock  * 100 : 0;
            MsILevelPct  = MsIOpeningStock  > 0 ? MsIClosingStock  / MsIOpeningStock  * 100 : 0;
            MsIILevelPct = MsIIOpeningStock > 0 ? MsIIClosingStock / MsIIOpeningStock * 100 : 0;

            // Nozzle summary (including Shift C)
            foreach (var nozzleInfo in PumpConfiguration.AllNozzles)
            {
                int n = nozzleInfo.NozzleNumber;
                int p = nozzleInfo.PumpId;
                double shiftA = 0, shiftB = 0, shiftC = 0;
                foreach (var shift in allShifts)
                {
                    var nozzleReading = shift.NozzleReadings.FirstOrDefault(r => r.NozzleNumber == n && r.PumpNumber == p);
                    if (nozzleReading == null) continue;
                    var normShift = NormalizeAgsShift(shift.ShiftType);
                    if (normShift == "A") shiftA += nozzleReading.NetSaleLitres;
                    else if (normShift == "B") shiftB += nozzleReading.NetSaleLitres;
                    else if (normShift == "C") shiftC += nozzleReading.NetSaleLitres;
                }

                NozzleDaySummaries.Add(new NozzleDaySummaryRow
                {
                    NozzleNumber = n,
                    FuelType     = PumpConfiguration.GetFuelTypeDisplayName(p, n, EndDate),
                    PumpNumber   = p,
                    ShiftALitres = shiftA,
                    ShiftBLitres = shiftB,
                    ShiftCLitres = shiftC,
                    DayTotal     = shiftA + shiftB + shiftC,
                });
            }

            if (StartDate.Date == EndDate.Date)
            {
                AgsStatusLabel = allShifts.Count >= 3
                    ? $"{StartDate:dd-MMM-yyyy} — All 3 shifts imported"
                    : $"{StartDate:dd-MMM-yyyy} — {allShifts.Count}/3 shifts imported (partial)";
            }
            else
            {
                var totalExpected = totalDays * 3;
                AgsStatusLabel = allShifts.Count >= totalExpected
                    ? $"{StartDate:dd-MMM-yyyy} to {EndDate:dd-MMM-yyyy} — All {allShifts.Count} shifts imported"
                    : $"{StartDate:dd-MMM-yyyy} to {EndDate:dd-MMM-yyyy} — {allShifts.Count}/{totalExpected} shifts imported (partial)";
            }
            HasAgsData = true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "AGS dashboard load failed");
            HasAgsData = false;
            AgsStatusLabel = "AGS data unavailable";
        }
    }
}

// ─── Supporting Row Model for Nozzle Table ─────────────────────────────────
public class NozzleDaySummaryRow
{
    public int    NozzleNumber { get; set; }
    public string FuelType     { get; set; } = string.Empty;
    public int    PumpNumber   { get; set; }
    public double ShiftALitres { get; set; }
    public double ShiftBLitres { get; set; }
    public double ShiftCLitres { get; set; }
    public double DayTotal     { get; set; }
    public string PumpDisplay  => $"P{PumpNumber}";
}

