using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.UI.Printing;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using FuelPro.Data;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.UI.ViewModels;

/// <summary>
/// DSM-wise performance with date range presets, filter options, and search capabilities.
/// </summary>
public partial class DsmPerformanceViewModel : ObservableObject
{
    private readonly IDsmEntryRepository _dsmEntryRepo;
    private readonly IDsmCalculationService _calcService;
    private readonly IOwnerCalculationService _ownerCalcService;
    private readonly PrintService _printService;
    private readonly ExcelExportService _excelExportService;

    [ObservableProperty] private DateTime _startDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
    [ObservableProperty] private DateTime _endDate = DateTime.Today;
    [ObservableProperty] private string _selectedPreset = "Monthly";
    [ObservableProperty] private bool _isLoading;

    // Search and filter properties
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedDsmFilter = "All DSMs";
    public ObservableCollection<string> DsmFilterOptions { get; } = new() { "All DSMs" };

    public ObservableCollection<DsmMonthlyRow> DsmRows { get; } = new();
    private readonly List<DsmMonthlyRow> _allDsmRows = new();

    [ObservableProperty] private double _totalSale;
    [ObservableProperty] private double _totalLitres;
    [ObservableProperty] private double _totalMismatch;
    [ObservableProperty] private int _totalShifts;

    public bool IsCustomRange => SelectedPreset == "Custom";

    public DsmPerformanceViewModel()
    {
        _dsmEntryRepo = App.Services.GetRequiredService<IDsmEntryRepository>();
        _calcService = App.Services.GetRequiredService<IDsmCalculationService>();
        _ownerCalcService = App.Services.GetRequiredService<IOwnerCalculationService>();
        _printService = App.Services.GetRequiredService<PrintService>();
        _excelExportService = App.Services.GetRequiredService<ExcelExportService>();
        _ = LoadAsync();
    }

    partial void OnSelectedPresetChanged(string value) => OnPropertyChanged(nameof(IsCustomRange));

    partial void OnStartDateChanged(DateTime value)
    {
        if (SelectedPreset == "Custom") _ = LoadAsync();
    }

    partial void OnEndDateChanged(DateTime value)
    {
        if (SelectedPreset == "Custom") _ = LoadAsync();
    }

    partial void OnSearchTextChanged(string value) => FilterAndCalculate();
    partial void OnSelectedDsmFilterChanged(string value) => FilterAndCalculate();

    [RelayCommand]
    private void SetPreset(string preset)
    {
        SelectedPreset = preset;
        switch (preset)
        {
            case "Daily":
                StartDate = DateTime.Today;
                EndDate = DateTime.Today;
                break;
            case "Weekly":
                StartDate = DateTime.Today.AddDays(-6);
                EndDate = DateTime.Today;
                break;
            case "Monthly":
                StartDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                EndDate = DateTime.Today;
                break;
            case "Custom":
                // Don't change dates, let the user change
                break;
        }
        _ = LoadAsync();
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var entriesResult = await _dsmEntryRepo.GetEntriesForDateRangeAsync(StartDate, EndDate);
            var entries = entriesResult.Success && entriesResult.Data != null ? entriesResult.Data : new List<DsmEntry>();

            _allDsmRows.Clear();

            var byDsm = entries.GroupBy(e => e.DsmName ?? "Unknown");
            foreach (var dsmGroup in byDsm.OrderBy(g => g.Key))
            {
                int shortCount = 0;
                double totalShort = 0;
                double highestShort = 0;
                int mismatchCount = 0;

                foreach (var entry in dsmGroup)
                {
                    var entryResult = _ownerCalcService.Calculate(new[] { entry }, Array.Empty<Expense>(), Array.Empty<ShiftOtherCash>());
                    var mismatch = entryResult.Mismatch;

                    if (Math.Abs(mismatch) > 0.01)
                    {
                        mismatchCount++;
                    }

                    if (mismatch < -0.01)
                    {
                        shortCount++;
                        var shortAmt = Math.Abs(mismatch);
                        totalShort += shortAmt;
                        if (shortAmt > highestShort)
                        {
                            highestShort = shortAmt;
                        }
                    }
                }

                var dsmResult = _ownerCalcService.Calculate(dsmGroup, Array.Empty<Expense>(), Array.Empty<ShiftOtherCash>());
                var totalExpenses = dsmGroup.Sum(e => e.Expenses.Sum(x => x.Amount) + (e.KhandharePetroleumEntries != null ? e.KhandharePetroleumEntries.Sum(kp => kp.Amount) : 0));

                var allNozzles = dsmGroup.SelectMany(e => e.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).ToList();
                double msILitres = allNozzles.Where(n => string.Equals(n.FuelType, "MS-I", StringComparison.OrdinalIgnoreCase) || string.Equals(n.FuelType, "MS", StringComparison.OrdinalIgnoreCase) || string.Equals(n.FuelType, "Petrol", StringComparison.OrdinalIgnoreCase)).Sum(n => n.SaleLitres);
                double hsdLitres = allNozzles.Where(n => string.Equals(n.FuelType, "HSD", StringComparison.OrdinalIgnoreCase) || string.Equals(n.FuelType, "Diesel", StringComparison.OrdinalIgnoreCase)).Sum(n => n.SaleLitres);
                double msIILitres = allNozzles.Where(n => string.Equals(n.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase) || string.Equals(n.FuelType, "Speed", StringComparison.OrdinalIgnoreCase)).Sum(n => n.SaleLitres);
                double cngKg = allNozzles.Where(n => string.Equals(n.FuelType, "CNG", StringComparison.OrdinalIgnoreCase)).Sum(n => n.SaleLitres);

                _allDsmRows.Add(new DsmMonthlyRow
                {
                    DsmName = dsmGroup.Key,
                    ShiftCount = dsmGroup.Count(),
                    TotalSale = dsmResult.GrossSales,
                    TotalLitres = dsmResult.TotalLitres,
                    TotalCollection = dsmResult.AdjustedCollection,
                    Mismatch = dsmResult.Mismatch,
                    ShortCount = shortCount,
                    TotalShortAmount = totalShort,
                    HighestShort = highestShort,
                    MismatchCount = mismatchCount,
                    CashDeposit = dsmResult.CashDeposit,
                    CashInHand = dsmResult.CashInHand,
                    PhonePe = dsmResult.PhonePeDirect,
                    PhonePeCard = dsmResult.PhonePeCard,
                    CreditCard = dsmResult.CreditCard,
                    PetroCard = dsmResult.PetroCard,
                    Debit = dsmResult.Debit,
                    Expenses = totalExpenses,
                    PetrolLitres = msILitres,
                    DieselLitres = hsdLitres,
                    SpeedLitres = msIILitres,
                    CngKg = cngKg
                });
            }

            // Update DSM Filter Options
            var currentSelected = SelectedDsmFilter;
            
            DsmFilterOptions.Clear();
            DsmFilterOptions.Add("All DSMs");
            
            var distinctNames = entries
                .Select(e => e.DsmName)
                .Where(name => !string.IsNullOrEmpty(name))
                .Distinct()
                .OrderBy(name => name);

            foreach (var name in distinctNames)
            {
                DsmFilterOptions.Add(name);
            }

            if (DsmFilterOptions.Contains(currentSelected))
            {
                SelectedDsmFilter = currentSelected;
            }
            else
            {
                SelectedDsmFilter = "All DSMs";
            }

            FilterAndCalculate();
            await LoadPersonalSummariesAsync();
        }
        finally { IsLoading = false; }
    }

    private void FilterAndCalculate()
    {
        DsmRows.Clear();
        TotalSale = 0;
        TotalLitres = 0;
        TotalMismatch = 0;
        TotalShifts = 0;

        var filtered = _allDsmRows.AsEnumerable();

        if (!string.IsNullOrEmpty(SelectedDsmFilter) && SelectedDsmFilter != "All DSMs")
        {
            filtered = filtered.Where(r => string.Equals(r.DsmName, SelectedDsmFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(SearchText))
        {
            filtered = filtered.Where(r => r.DsmName.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var row in filtered)
        {
            DsmRows.Add(row);
            TotalSale += row.TotalSale;
            TotalLitres += row.TotalLitres;
            TotalMismatch += row.Mismatch;
            TotalShifts += row.ShiftCount;
        }
    }

    [RelayCommand]
    private void Print()
    {
        try
        {
            var summaryCards = new List<GenericGridPrintCard>
            {
                new() { Label = "Total Sales", Value = "₹" + TotalSale.ToString("N2") },
                new() { Label = "Total Volume", Value = TotalLitres.ToString("N2") + " L" },
                new() { Label = "Total Mismatch", Value = "₹" + TotalMismatch.ToString("N2"), Highlight = Math.Abs(TotalMismatch) > 1 },
                new() { Label = "Total Shifts", Value = TotalShifts.ToString() }
            };

            var headers = new List<string> { "DSM Name", "Shifts Worked", "Total Sales", "Total Collection", "Total Short", "Avg Short", "Highest Short", "Accuracy", "Mismatch Count" };
            var rows = new List<List<string>>();

            foreach (var r in DsmRows)
            {
                rows.Add(new List<string>
                {
                    r.DsmName,
                    r.ShiftCount.ToString(),
                    "₹" + r.TotalSale.ToString("N2"),
                    "₹" + r.TotalCollection.ToString("N2"),
                    "₹" + r.TotalShortAmount.ToString("N2"),
                    "₹" + r.AverageShort.ToString("N2"),
                    "₹" + r.HighestShort.ToString("N2"),
                    r.CollectionAccuracy.ToString("F2") + "%",
                    r.MismatchCount.ToString()
                });
            }

            var printData = new GenericGridPrintData
            {
                Title = "DSM Performance Report",
                Subtitle = $"Period: {StartDate:dd-MMM-yyyy} to {EndDate:dd-MMM-yyyy}" + 
                           (string.IsNullOrWhiteSpace(SearchText) ? "" : $" (Filtered by: '{SearchText}')"),
                SummaryCards = summaryCards,
                Headers = headers,
                Rows = rows,
                ShowSignatures = true
            };

            _printService.PrintGenericGrid(printData);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to print DSM performance");
            MessageBox.Show($"Failed to print report: {ex.Message}", "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task ExportExcelAsync()
    {
        try
        {
            var summaryCards = new List<GenericGridPrintCard>
            {
                new() { Label = "Total Sales", Value = "₹" + TotalSale.ToString("N2"), Highlight = true },
                new() { Label = "Total Volume", Value = TotalLitres.ToString("N2") + " L", Highlight = false },
                new() { Label = "Total Collection", Value = "₹" + TotalMismatch.ToString("N2"), Highlight = false },
                new() { Label = "Total Shifts", Value = TotalShifts.ToString(), Highlight = false }
            };

            var headers = new List<string> { "DSM Name", "Shifts Worked", "Total Sales", "Total Collection", "Total Short", "Avg Short", "Highest Short", "Accuracy", "Mismatch Count" };
            var rows = new List<List<string>>();

            foreach (var r in DsmRows)
            {
                rows.Add(new List<string>
                {
                    r.DsmName,
                    r.ShiftCount.ToString(),
                    "₹" + r.TotalSale.ToString("N2"),
                    "₹" + r.TotalCollection.ToString("N2"),
                    "₹" + r.TotalShortAmount.ToString("N2"),
                    "₹" + r.AverageShort.ToString("N2"),
                    "₹" + r.HighestShort.ToString("N2"),
                    r.CollectionAccuracy.ToString("F2") + "%",
                    r.MismatchCount.ToString()
                });
            }

            var printData = new GenericGridPrintData
            {
                Title = "DSM Performance Report",
                Subtitle = $"Period: {StartDate:dd-MMM-yyyy} to {EndDate:dd-MMM-yyyy}" + 
                           (string.IsNullOrWhiteSpace(SearchText) ? "" : $" (Filtered by: '{SearchText}')"),
                SummaryCards = summaryCards,
                Headers = headers,
                Rows = rows,
                ShowSignatures = true
            };

            var path = await _excelExportService.ExportGenericGridAsync(printData, "DsmPerformance");
            MessageBox.Show($"Report exported successfully to:\n{path}", "Export Success", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to export DSM performance to Excel");
            MessageBox.Show($"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // --- Personal Debtors Dashboard (Owner side) ---
    [ObservableProperty] private ObservableCollection<DsmPersonalDebtorSummaryRow> _personalDsmSummaries = new();
    [ObservableProperty] private DsmPersonalDebtorSummaryRow? _selectedPersonalSummary;
    [ObservableProperty] private ObservableCollection<DsmPersonalDebtorLedgerRow> _personalLedger = new();
    [ObservableProperty] private DateTime _personalLedgerStartDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
    [ObservableProperty] private DateTime _personalLedgerEndDate = DateTime.Today;
    [ObservableProperty] private double _personalLedgerOpeningBalance;
    [ObservableProperty] private double _personalLedgerTotalDebt;
    [ObservableProperty] private double _personalLedgerTotalRepayments;
    [ObservableProperty] private double _personalLedgerOutstandingBalance;
    [ObservableProperty] private string _personalLedgerStatus = "";

    partial void OnSelectedPersonalSummaryChanged(DsmPersonalDebtorSummaryRow? value)
    {
        _ = LoadPersonalLedgerAsync();
    }

    public async Task LoadPersonalSummariesAsync()
    {
        var currentDsmName = SelectedPersonalSummary?.DsmName;
        try
        {
            using var context = App.Services.GetRequiredService<FuelProDbContext>();
            var summary = await DsmPersonalLedgerHelper.LoadSummariesAsync(context);

            PersonalDsmSummaries.Clear();
            foreach (var s in summary)
            {
                PersonalDsmSummaries.Add(s);
            }

            if (!string.IsNullOrEmpty(currentDsmName))
            {
                SelectedPersonalSummary = PersonalDsmSummaries.FirstOrDefault(s =>
                    string.Equals(s.DsmName, DsmPersonalLedgerHelper.NormalizeDsmName(currentDsmName), StringComparison.OrdinalIgnoreCase))
                    ?? PersonalDsmSummaries.FirstOrDefault();
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load owner personal summaries");
        }
    }

    [RelayCommand]
    public async Task SetPersonalCurrentMonthRangeAsync()
    {
        var today = DateTime.Today;
        PersonalLedgerStartDate = new DateTime(today.Year, today.Month, 1);
        PersonalLedgerEndDate = today;
        await LoadPersonalLedgerAsync();
    }

    [RelayCommand]
    public async Task SetPersonalAllHistoryRangeAsync()
    {
        using var context = App.Services.GetRequiredService<FuelProDbContext>();
        var (start, end) = await DsmPersonalLedgerHelper.GetAllHistoryRangeAsync(context, SelectedPersonalSummary?.DsmName);
        PersonalLedgerStartDate = start;
        PersonalLedgerEndDate = end;
        await LoadPersonalLedgerAsync();
    }

    [RelayCommand]
    public async Task LoadPersonalLedgerAsync()
    {
        PersonalLedger.Clear();
        PersonalLedgerOpeningBalance = 0;
        PersonalLedgerTotalDebt = 0;
        PersonalLedgerTotalRepayments = 0;
        PersonalLedgerOutstandingBalance = 0;
        if (SelectedPersonalSummary == null) return;

        try
        {
            using var context = App.Services.GetRequiredService<FuelProDbContext>();
            var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(
                context,
                SelectedPersonalSummary.DsmName,
                PersonalLedgerStartDate,
                PersonalLedgerEndDate);

            foreach (var item in result.Rows)
            {
                PersonalLedger.Add(item);
            }

            PersonalLedgerOpeningBalance = result.OpeningBalance;
            PersonalLedgerTotalDebt = result.TotalBorrowed;
            PersonalLedgerTotalRepayments = result.TotalRepaid;
            PersonalLedgerOutstandingBalance = result.ClosingOutstanding;
            PersonalLedgerStatus = result.StatusMessage;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load owner personal ledger");
            PersonalLedgerStatus = $"Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void PrintPersonalLedger()
    {
        if (SelectedPersonalSummary == null) return;
        if (PersonalLedger == null || PersonalLedger.Count == 0) return;

        try
        {
            var printRows = PersonalLedger.Select(t => new DebtorLedgerPrintRow
            {
                Date = t.Date.ToString("dd-MMM-yyyy"),
                Shift = t.Shift,
                Description = t.Description,
                Debit = t.Debit,
                Credit = t.Credit,
                RunningBalance = t.RunningBalance
            }).ToList();

            var printData = new DebtorLedgerPrintData
            {
                Title = "DSM PERSONAL LEDGER",
                Subtitle = "Auto-compiled from DSM loss & shortage records",
                DebtorName = SelectedPersonalSummary.DsmName,
                DebtorPhone = "N/A",
                StartDate = PersonalLedgerStartDate.ToString("dd-MMM-yyyy"),
                EndDate = PersonalLedgerEndDate.ToString("dd-MMM-yyyy"),
                OpeningBalance = PersonalLedgerOpeningBalance,
                TotalDebt = PersonalLedgerTotalDebt,
                TotalRepayments = PersonalLedgerTotalRepayments,
                ClosingBalance = PersonalLedgerOutstandingBalance,
                Transactions = printRows
            };

            _printService.PrintDebtorLedger(printData);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to print personal ledger");
        }
    }
}

public class DsmMonthlyRow
{
    public string DsmName { get; set; } = "";
    public int ShiftCount { get; set; }
    public double TotalSale { get; set; }
    public double TotalLitres { get; set; }
    public double TotalCollection { get; set; }
    public double Mismatch { get; set; }
    public int ShortCount { get; set; }
    public double TotalShortAmount { get; set; }
    public double AverageShort => ShiftCount > 0 ? TotalShortAmount / ShiftCount : 0;
    public double HighestShort { get; set; }
    public double CollectionAccuracy => TotalSale > 0 ? (TotalCollection / TotalSale) * 100 : 0;
    public int MismatchCount { get; set; }

    // Detailed collections split
    public double CashDeposit { get; set; }
    public double CashInHand { get; set; }
    public double PhonePe { get; set; }
    public double PhonePeCard { get; set; }
    public double CreditCard { get; set; }
    public double PetroCard { get; set; }
    public double Debit { get; set; }
    public double TotalCash => CashDeposit + CashInHand;

    // Fuel breakdown & expenses
    public double Expenses { get; set; }
    public double PetrolLitres { get; set; }
    public double DieselLitres { get; set; }
    public double SpeedLitres { get; set; }
    public double CngKg { get; set; }
}
