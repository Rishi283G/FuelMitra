using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.UI;
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

[Collection("AppServicesSequential")]
public class UnifiedDsmReconciliationAndRepaymentTests : IDisposable
{
    private static readonly object AppServicesLock = new();
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _serviceProvider;
    private readonly object? _previousAppServices;
    private readonly string? _previousFuelProEnv;

    public UnifiedDsmReconciliationAndRepaymentTests()
    {
        _previousFuelProEnv = Environment.GetEnvironmentVariable("FUELPRO_ENV");
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");

        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(
            opts => opts.UseSqlite(_connection),
            ServiceLifetime.Transient,
            ServiceLifetime.Singleton);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());

        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IUserRepository, UserRepository>();
        services.AddTransient<IShiftRepository, ShiftRepository>();
        services.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
        services.AddTransient<INozzleReadingRepository, NozzleReadingRepository>();
        services.AddTransient<IPaymentRepository, PaymentRepository>();
        services.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
        services.AddTransient<ITestingEntryRepository, TestingEntryRepository>();
        services.AddTransient<IExpenseRepository, ExpenseRepository>();
        services.AddTransient<ICashDenominationRepository, CashDenominationRepository>();
        services.AddTransient<IDsmProfileRepository, DsmProfileRepository>();
        services.AddTransient<ICreditorRepaymentRepository, CreditorRepaymentRepository>();
        services.AddTransient<ICreditorRepository, CreditorRepository>();
        services.AddTransient<IAgsImportRepository, AgsImportRepository>();
        services.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
        services.AddTransient<IShiftOtherCashRepository, ShiftOtherCashRepository>();
        services.AddTransient<IShiftFuelRateRepository, ShiftFuelRateRepository>();
        services.AddTransient<IAuditLogService, AuditLogService>();

        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        services.AddSingleton<DraftService>();
        services.AddTransient<DsmEntryService>();
        services.AddTransient<IShiftAggregationService, ShiftAggregationService>();
        services.AddTransient<IReportService, ReportService>();
        services.AddTransient<PrintService>();

        _serviceProvider = services.BuildServiceProvider();

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();
        SeedBaseStationData(db, stationCode: "STN-TEST-UNIFIED", unifiedEnabled: false, includeRepaymentEnabled: false);

        _previousAppServices = App.Services;
        lock (AppServicesLock)
        {
            typeof(App).GetProperty("Services")?.SetValue(null, _serviceProvider);
        }
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        Environment.SetEnvironmentVariable("FUELPRO_ENV", _previousFuelProEnv);
        lock (AppServicesLock)
        {
            typeof(App).GetProperty("Services")?.SetValue(null, _previousAppServices);
        }
        _serviceProvider.Dispose();
        _connection.Dispose();
    }

    private static void SeedBaseStationData(
        FuelProDbContext db,
        string stationCode,
        bool unifiedEnabled,
        bool includeRepaymentEnabled)
    {
        db.Settings.Add(new Setting
        {
            PumpStationName = "Mitali Service Station",
            HsdRate = 90.0,
            MsIRate = 100.0,
            MsIIRate = 100.0,
            CngRate = 85.0
        });

        db.AppMeta.Add(new AppMeta { Key = "Sync.StationId", Value = stationCode });

        db.PumpMappings.AddRange(
            new PumpMapping { PumpId = 1, NozzleNumber = 1, FuelType = "HSD", IsActive = true },
            new PumpMapping { PumpId = 2, NozzleNumber = 2, FuelType = "MS-I", IsActive = true }
        );

        foreach (var canonical in AppFeatureSetting.GetCanonicalDefaults())
        {
            bool enabled = canonical.IsEnabled;
            if (canonical.FeatureKey == "UnifiedDsmEntryEnabled") enabled = unifiedEnabled;
            if (canonical.FeatureKey == "Reconciliation_IncludeDebtorRepayment") enabled = includeRepaymentEnabled;
            db.AppFeatureSettings.Add(new AppFeatureSetting
            {
                FeatureKey = canonical.FeatureKey,
                DisplayName = canonical.DisplayName,
                Description = canonical.Description,
                Category = canonical.Category,
                TargetRole = canonical.TargetRole,
                IsEnabled = enabled
            });
        }

        db.SaveChanges();
        PumpConfiguration.InitializeFromDb(db.PumpMappings.ToList());
    }

    private async Task SetFlagsAsync(bool unifiedEnabled, bool includeRepaymentEnabled, string? stationCode = null)
    {
        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            if (stationCode != null)
            {
                var meta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "Sync.StationId");
                if (meta != null) meta.Value = stationCode;
            }

            var unified = await db.AppFeatureSettings.FirstAsync(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
            unified.IsEnabled = unifiedEnabled;

            var repayment = await db.AppFeatureSettings.FirstAsync(f => f.FeatureKey == "Reconciliation_IncludeDebtorRepayment");
            repayment.IsEnabled = includeRepaymentEnabled;

            await db.SaveChangesAsync();
        }

        var toggleSvc = (FeatureToggleService)_serviceProvider.GetRequiredService<IFeatureToggleService>();
        await toggleSvc.RefreshCacheAsync();
    }

    private static DsmEntry CreatePumpEntry(
        int entryId,
        string dsmName,
        int pumpId,
        double fuelAmount,
        double cashDeposit,
        double settledRepaymentInCash = 0,
        decimal manualOilSale = 0m,
        decimal manualDefSale = 0m,
        bool isUnified = false)
    {
        double totalCash = isUnified ? cashDeposit : (cashDeposit + settledRepaymentInCash);
        decimal baseCol = (decimal)cashDeposit + (isUnified ? (decimal)settledRepaymentInCash : 0m);
        // In legacy mode, TotalCollection excludes repayment if Repayment is not added separately;
        // in unified mode, DsmCalculationService adds SettledDebtorRepayments to TotalCollection.
        return new DsmEntry
        {
            DsmEntryId = entryId,
            DsmName = dsmName,
            PumpId = pumpId,
            GrossSales = (decimal)fuelAmount,
            OilSale = manualOilSale,
            DefSale = manualDefSale,
            TotalCollection = baseCol,
            IsRepaymentAddedSeparately = isUnified && settledRepaymentInCash > 0,
            NozzleReadings = new List<NozzleReading>
            {
                new()
                {
                    NozzleNumber = pumpId,
                    FuelType = pumpId == 1 ? "HSD" : "MS-I",
                    SaleLitres = fuelAmount / 100.0,
                    Rate = 100.0,
                    Amount = fuelAmount
                }
            },
            PaymentCollection = new PaymentCollection { CashDeposit = totalCash },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash1", TotalAmount = totalCash }
            },
            DebitEntries = new List<DebitEntry>(),
            Expenses = new List<Expense>(),
            TestingEntries = new List<TestingEntry>()
        };
    }

    // -------------------------------------------------------------------------
    // TEST A: Unified OFF, Repayment Toggle OFF
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FeatureMatrix_TestA_UnifiedOff_RepaymentOff()
    {
        await SetFlagsAsync(unifiedEnabled: false, includeRepaymentEnabled: false);
        var calcService = _serviceProvider.GetRequiredService<IDsmCalculationService>();
        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var date = new DateTime(2026, 8, 1);

        var dsmVm = new DsmEntryViewModel(_serviceProvider);
        if (dsmVm.LastNozzleLoadTask != null) await dsmVm.LastNozzleLoadTask;

        Assert.False(dsmVm.IsUnifiedModeActive);
        Assert.True(dsmVm.IsShiftSelectorVisible);
        Assert.Equal("🤝 Debtor Repayments (Direct to DSM)", dsmVm.DebtorRepaymentSectionTitle);

        // Legacy DSM calculation does NOT add SettledDebtorRepayments to TotalCollection
        var legacyDto = new DsmEntryDto
        {
            NozzleReadings = new List<NozzleReadingDto>
            {
                new() { Amount = 10000m }
            },
            PaymentCollection = new PaymentCollectionDto { CashDeposit = 10000m },
            DebitEntries = new List<DebitEntryDto>(),
            TestingEntries = new List<TestingEntryDto>(),
            Expenses = new List<ExpenseDto>(),
            CashDenominations = new List<CashDenominationDto>(),
            SettledDebtorRepayments = 1500m,
            IncludeSettledDebtorRepaymentsInCollection = false
        };
        var legacyCalc = calcService.Calculate(legacyDto);
        Assert.Equal(10000m, legacyCalc.TotalCollection);
        Assert.Equal(10000m, legacyCalc.SalesLiability);
        Assert.Equal(-1500m, legacyCalc.Mismatch);

        // DayTotalViewModel & FinalCalculationViewModel keep Shift UI & legacy headers
        var dayVm = new DayTotalViewModel();
        var finalVm = new FinalCalculationViewModel();
        Assert.True(dayVm.IsShiftUiVisible);
        Assert.False(dayVm.IncludeDebtorRepaymentInTotal);
        Assert.Equal("3b. Day Debtor Recoveries (Collections)", dayVm.DebtorRepaymentHeaderTitle);
        Assert.True(finalVm.IsShiftUiVisible);
        Assert.False(finalVm.IncludeDebtorRepaymentInTotal);
        Assert.Equal("C2. Debtor Recoveries (Collections)", finalVm.DebtorRepaymentHeaderTitle);

        // ReportService with Repayment OFF keeps Fuel Sale = 10,000, subtracts DSM cash repayment offset (-1500) so ActualCollection = 10,000
        var entries = new List<DsmEntry>
        {
            CreatePumpEntry(1, "DSM 1", 1, fuelAmount: 10000, cashDeposit: 10000, settledRepaymentInCash: 1500, manualOilSale: 500m, manualDefSale: 300m, isUnified: false)
        };
        var repayments = new List<CreditorRepayment>
        {
            new() { CreditorRepaymentId = 1, CreditorName = "Debtor A", PaymentMode = "Cash", ChequeNo = "[Entry:1:DSM 1]", Amount = 1500, RepaymentDate = date, ShiftNumber = "A" },
            new() { CreditorRepaymentId = 2, CreditorName = "Debtor B", PaymentMode = "Bank Transfer", Amount = 2000, RepaymentDate = date }
        };

        var dayReport = reportService.CalculateDayReport(date, date, entries, new List<Expense>(), repayments, 90, 100, 100, 85, "Mitali Service Station");
        Assert.Equal(10000.0, dayReport.GrandTotalSaleAmount, precision: 2);
        Assert.Equal(10000.0, dayReport.ActualCollection, precision: 2);
        Assert.Equal(10000.0, dayReport.ExpectedCollection, precision: 2);
        Assert.Equal(0.0, dayReport.Difference, precision: 2);
        Assert.Equal(0.0, dayReport.IncludedDebtorRepaymentsTotal, precision: 2);
        // OilSale/DefSale NOT aggregated in legacy mode
        Assert.Equal(0.0, dayReport.ManualOilSaleTotal, precision: 2);
        Assert.Equal(0.0, dayReport.ManualDefSaleTotal, precision: 2);
    }

    // -------------------------------------------------------------------------
    // TEST B: Unified OFF, Repayment Toggle ON
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FeatureMatrix_TestB_UnifiedOff_RepaymentOn()
    {
        await SetFlagsAsync(unifiedEnabled: false, includeRepaymentEnabled: true);
        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var date = new DateTime(2026, 8, 2);

        // Unified UI must stay OFF even when Repayment Toggle is ON
        var dsmVm = new DsmEntryViewModel(_serviceProvider);
        if (dsmVm.LastNozzleLoadTask != null) await dsmVm.LastNozzleLoadTask;
        Assert.False(dsmVm.IsUnifiedModeActive);
        Assert.True(dsmVm.IsShiftSelectorVisible);
        Assert.Equal("🤝 Debtor Repayments (Direct to DSM)", dsmVm.DebtorRepaymentSectionTitle);

        var dayVm = new DayTotalViewModel();
        var finalVm = new FinalCalculationViewModel();
        Assert.True(dayVm.IsShiftUiVisible);
        Assert.True(dayVm.IncludeDebtorRepaymentInTotal);
        Assert.True(finalVm.IsShiftUiVisible);
        Assert.True(finalVm.IncludeDebtorRepaymentInTotal);

        // DSM cash drawer holds 10,000 fuel + 1,500 DSM-collected Cash repayment = 11,500.
        // Plus an Office Cash / Bank Transfer direct recovery of 2,000 (NOT in DSM drawer).
        var entries = new List<DsmEntry>
        {
            CreatePumpEntry(10, "DSM 1", 1, fuelAmount: 10000, cashDeposit: 10000, settledRepaymentInCash: 1500, isUnified: false)
        };
        var repayments = new List<CreditorRepayment>
        {
            new() { CreditorRepaymentId = 10, CreditorName = "Debtor A", PaymentMode = "Cash", ChequeNo = "[Entry:10:DSM 1]", Amount = 1500, RepaymentDate = date, ShiftNumber = "A" },
            new() { CreditorRepaymentId = 11, CreditorName = "Debtor B (Office)", PaymentMode = "Cash", ChequeNo = "Office Receipt", Amount = 2000, RepaymentDate = date }
        };

        var dayReport = reportService.CalculateDayReport(date, date, entries, new List<Expense>(), repayments, 90, 100, 100, 85, "Mitali Service Station");

        // Pure Fuel Sale remains 10,000 (never inflated)
        Assert.Equal(10000.0, dayReport.GrandTotalSaleAmount, precision: 2);
        // All eligible settled repayments = 1,500 + 2,000 = 3,500 (counted ONCE: 1,500 subtracted from cash drawer + 3,500 added once)
        Assert.Equal(3500.0, dayReport.DebtorRecoveriesTotal, precision: 2);
        Assert.Equal(3500.0, dayReport.IncludedDebtorRepaymentsTotal, precision: 2);
        Assert.Equal(13500.0, dayReport.ActualCollection, precision: 2);
        Assert.Equal(13500.0, dayReport.ExpectedCollection, precision: 2);
        Assert.Equal(0.0, dayReport.Difference, precision: 2);

        var repaymentRow = dayReport.CollectionBreakdown.Single(c => c.Category == "Debtor Repayment");
        Assert.False(repaymentRow.IsInformational);
        Assert.Equal(3500.0, repaymentRow.Amount, precision: 2);
    }

    // -------------------------------------------------------------------------
    // TEST C: Unified ON, Repayment Toggle OFF
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FeatureMatrix_TestC_UnifiedOn_RepaymentOff()
    {
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: false);
        var calcService = _serviceProvider.GetRequiredService<IDsmCalculationService>();
        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var date = new DateTime(2026, 8, 3);

        var dsmVm = new DsmEntryViewModel(_serviceProvider);
        if (dsmVm.LastNozzleLoadTask != null) await dsmVm.LastNozzleLoadTask;

        Assert.True(dsmVm.IsUnifiedModeActive);
        Assert.False(dsmVm.IsShiftSelectorVisible);
        Assert.Equal("A", dsmVm.SelectedShift);
        Assert.Equal("🤝 Debtor Repayment", dsmVm.DebtorRepaymentSectionTitle);

        // Unified DsmCalculationService ADDS SettledDebtorRepayments + OilSale + DefSale to TotalCollection & SalesLiability (Mismatch stays 0)
        var unifiedDto = new DsmEntryDto
        {
            NozzleReadings = new List<NozzleReadingDto>
            {
                new() { Amount = 10000m }
            },
            PaymentCollection = new PaymentCollectionDto { CashDeposit = 10000m },
            DebitEntries = new List<DebitEntryDto>(),
            TestingEntries = new List<TestingEntryDto>(),
            Expenses = new List<ExpenseDto>(),
            CashDenominations = new List<CashDenominationDto>(),
            OilSale = 950m,
            DefSale = 450m,
            SettledDebtorRepayments = 1500m,
            IncludeSettledDebtorRepaymentsInCollection = true
        };
        var calc = calcService.Calculate(unifiedDto);
        Assert.Equal(12900m, calc.TotalCollection);   // 10,000 + 1,500 + 950 + 450
        Assert.Equal(11400m, calc.SalesLiability);    // 10,000 + 950 + 450
        Assert.Equal(0m, calc.Mismatch);              // 12,900 - (11,400 + 1,500) = 0
        Assert.Equal(950m, calc.OilSale);
        Assert.Equal(450m, calc.DefSale);

        // Day Total & Final Calculation hide Shift UI and rename Debtor Repayment, while keeping Repayment Toggle OFF
        var dayVm = new DayTotalViewModel();
        var finalVm = new FinalCalculationViewModel();
        Assert.False(dayVm.IsShiftUiVisible);
        Assert.False(dayVm.IncludeDebtorRepaymentInTotal);
        Assert.Equal("3b. Debtor Repayment", dayVm.DebtorRepaymentHeaderTitle);
        Assert.False(finalVm.IsShiftUiVisible);
        Assert.False(finalVm.IncludeDebtorRepaymentInTotal);
        Assert.Equal("C2. Debtor Repayment", finalVm.DebtorRepaymentHeaderTitle);

        // ReportService with Unified ON + Repayment OFF:
        // Cash deposit entered on fuel = 10,000 + repayment 1,500 added separately -> entry.TotalCollection = 11,500
        // Oil Sale = 950, DEF Sale = 450 included in both ActualCollection and ExpectedCollection.
        var entries = new List<DsmEntry>
        {
            CreatePumpEntry(20, "Unified", 1, fuelAmount: 10000, cashDeposit: 10000, settledRepaymentInCash: 1500, manualOilSale: 950m, manualDefSale: 450m, isUnified: true)
        };
        var repayments = new List<CreditorRepayment>
        {
            new() { CreditorRepaymentId = 20, CreditorName = "Debtor A", PaymentMode = "Cash", Amount = 1500, RepaymentDate = date, ShiftNumber = "A" },
            new() { CreditorRepaymentId = 21, CreditorName = "Debtor Office", PaymentMode = "Bank Transfer", Amount = 2000, RepaymentDate = date }
        };

        var dayReport = reportService.CalculateDayReport(date, date, entries, new List<Expense>(), repayments, 90, 100, 100, 85, "Mitali Service Station");

        Assert.Equal(10000.0, dayReport.GrandTotalSaleAmount, precision: 2);
        Assert.Equal(950.0, dayReport.ManualOilSaleTotal, precision: 2);
        Assert.Equal(450.0, dayReport.ManualDefSaleTotal, precision: 2);
        Assert.Equal(0.0, dayReport.IncludedDebtorRepaymentsTotal, precision: 2);
        Assert.Equal(11400.0, dayReport.ActualCollection, precision: 2);   // 10,000 + 950 + 450 (Debtor Repayment excluded)
        Assert.Equal(11400.0, dayReport.ExpectedCollection, precision: 2);
        Assert.Equal(0.0, dayReport.Difference, precision: 2);

        var oilRow = dayReport.CollectionBreakdown.Single(c => c.Category == "Oil Sale");
        var defRow = dayReport.CollectionBreakdown.Single(c => c.Category == "DEF Sale");
        var repInfoRow = dayReport.CollectionBreakdown.Single(c => c.Category == "Debtor Repayment");
        Assert.False(oilRow.IsInformational);
        Assert.Equal(950.0, oilRow.Amount, precision: 2);
        Assert.False(defRow.IsInformational);
        Assert.Equal(450.0, defRow.Amount, precision: 2);
        Assert.True(repInfoRow.IsInformational);
        Assert.Equal(3500.0, repInfoRow.Amount, precision: 2);
    }

    // -------------------------------------------------------------------------
    // TEST D: Unified ON, Repayment Toggle ON
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FeatureMatrix_TestD_UnifiedOn_RepaymentOn()
    {
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: true);
        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var date = new DateTime(2026, 8, 4);

        var entries = new List<DsmEntry>
        {
            CreatePumpEntry(30, "Unified", 1, fuelAmount: 10000, cashDeposit: 10000, settledRepaymentInCash: 1500, manualOilSale: 1200m, manualDefSale: 800m, isUnified: true)
        };
        var repayments = new List<CreditorRepayment>
        {
            new() { CreditorRepaymentId = 30, CreditorName = "Debtor A", PaymentMode = "Cash", Amount = 1500, RepaymentDate = date, ShiftNumber = "A" },
            new() { CreditorRepaymentId = 31, CreditorName = "Debtor B (Office)", PaymentMode = "Bank Transfer", Amount = 2500, RepaymentDate = date },
            // Synthetic DSM Loss recovery must NOT be counted as customer Debtor Repayment
            new() { CreditorRepaymentId = 32, CreditorName = "DSM Loss (Raju)", PaymentMode = "Cash", Amount = 500, RepaymentDate = date }
        };

        var dayReport = reportService.CalculateDayReport(date, date, entries, new List<Expense>(), repayments, 90, 100, 100, 85, "Mitali Service Station");

        // Pure Fuel Sale = 10,000; Oil 1200 & DEF 800 included in both ActualCollection and ExpectedCollection
        Assert.Equal(10000.0, dayReport.GrandTotalSaleAmount, precision: 2);
        Assert.Equal(1200.0, dayReport.ManualOilSaleTotal, precision: 2);
        Assert.Equal(800.0, dayReport.ManualDefSaleTotal, precision: 2);
        // Eligible customer repayments = 1,500 + 2,500 = 4,000 (counted ONCE; DSM Loss excluded)
        Assert.Equal(4000.0, dayReport.DebtorRecoveriesTotal, precision: 2);
        Assert.Equal(4000.0, dayReport.IncludedDebtorRepaymentsTotal, precision: 2);
        Assert.Equal(16000.0, dayReport.ActualCollection, precision: 2);
        Assert.Equal(16000.0, dayReport.ExpectedCollection, precision: 2);
        Assert.Equal(0.0, dayReport.Difference, precision: 2);

        var repRow = dayReport.CollectionBreakdown.Single(c => c.Category == "Debtor Repayment");
        Assert.False(repRow.IsInformational);
        Assert.Equal(4000.0, repRow.Amount, precision: 2);
        Assert.False(dayReport.CollectionBreakdown.Single(c => c.Category == "Oil Sale").IsInformational);
        Assert.False(dayReport.CollectionBreakdown.Single(c => c.Category == "DEF Sale").IsInformational);
    }

    // -------------------------------------------------------------------------
    // Developer Toggle Persistence & Presets
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DeveloperToggle_ReconciliationIncludeDebtorRepayment_PersistsAcrossRestart_AndExcludedFromPresets()
    {
        var featureService = _serviceProvider.GetRequiredService<IFeatureToggleService>();

        // Verify canonical default metadata
        var canonical = AppFeatureSetting.GetCanonicalDefaults().Single(f => f.FeatureKey == "Reconciliation_IncludeDebtorRepayment");
        Assert.False(canonical.IsEnabled);
        Assert.Equal("Global", canonical.TargetRole);
        Assert.Equal("Financials", canonical.Category);
        Assert.Equal("Include Debtor Repayment in Final Reconciliation Total", canonical.DisplayName);

        // Simulate older database where Reconciliation_IncludeDebtorRepayment is missing, while UnifiedDsmEntryEnabled is true
        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var oldRow = await db.AppFeatureSettings.FirstAsync(f => f.FeatureKey == "Reconciliation_IncludeDebtorRepayment");
            db.AppFeatureSettings.Remove(oldRow);
            var unified = await db.AppFeatureSettings.FirstAsync(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
            unified.IsEnabled = true;
            await db.SaveChangesAsync();
        }
        await ((FeatureToggleService)featureService).RefreshCacheAsync();

        var devVm = new DeveloperMainWindowViewModel(featureService);
        await devVm.LoadFeaturesAsync();

        // Backfilled to false without clobbering existing UnifiedDsmEntryEnabled = true
        var repVm = devVm.FeatureSettings.Single(f => f.FeatureKey == "Reconciliation_IncludeDebtorRepayment");
        var uniVm = devVm.FeatureSettings.Single(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
        Assert.False(repVm.IsEnabled);
        Assert.True(uniVm.IsEnabled);

        // Presets must never auto-enable Reconciliation_IncludeDebtorRepayment
        devVm.ApplyClientPreset("CurrentClient");
        Assert.False(repVm.IsEnabled);
        devVm.ApplyClientPreset("Full");
        Assert.False(repVm.IsEnabled);

        // Toggle ON and save cleanly independently of UnifiedDsmEntryEnabled
        uniVm.IsEnabled = false;
        repVm.IsEnabled = true;
        await devVm.SaveFeaturesAsync();

        // Simulate restart with a brand-new FeatureToggleService instance reading from SQLite
        var restartedFeatureService = new FeatureToggleService(_serviceProvider);
        Assert.True(restartedFeatureService.IsFeatureEnabled("Reconciliation_IncludeDebtorRepayment", false));
        Assert.False(restartedFeatureService.IsFeatureEnabled("UnifiedDsmEntryEnabled", false));
    }

    // -------------------------------------------------------------------------
    // SQLite Schema Migration from Older Schema
    // -------------------------------------------------------------------------
    [Fact]
    public void SqliteMigration_AddsOilSaleAndDefSaleColumns_AndLoadsLegacyRowsAsZero()
    {
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"fuelpro_legacy_schema_{Guid.NewGuid():N}.db");
        try
        {
            var setupOpts = new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite($"Data Source={tempDbPath}").Options;
            using (var setupDb = new FuelProDbContext(setupOpts))
            {
                setupDb.Database.EnsureCreated();
                var shift = new Shift { ShiftDate = new DateTime(2026, 1, 1), ShiftType = "A" };
                setupDb.Shifts.Add(shift);
                setupDb.SaveChanges();
                setupDb.DsmEntries.Add(new DsmEntry
                {
                    ShiftId = shift.ShiftId,
                    DsmName = "Legacy DSM",
                    PumpId = 1,
                    GrossSales = 5000m,
                    TotalCollection = 5000m
                });
                setupDb.SaveChanges();
                setupDb.Database.ExecuteSqlRaw("ALTER TABLE DsmEntries DROP COLUMN OilSale;");
                setupDb.Database.ExecuteSqlRaw("ALTER TABLE DsmEntries DROP COLUMN DefSale;");
            }

            using (var legacyConn = new SqliteConnection($"Data Source={tempDbPath}"))
            {
                legacyConn.Open();

                var ensurerType = typeof(FuelProDbContext).Assembly.GetType("FuelPro.Data.SqliteLegacySchemaEnsurer", throwOnError: true)!;
                var ensureMethod = ensurerType.GetMethod("EnsureUpgradedIfExistingFile", BindingFlags.Public | BindingFlags.Static)!;
                ensureMethod.Invoke(null, new object[] { legacyConn });

                var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var pragmaCmd = legacyConn.CreateCommand())
                {
                    pragmaCmd.CommandText = "PRAGMA table_info('DsmEntries');";
                    using var reader = pragmaCmd.ExecuteReader();
                    while (reader.Read()) cols.Add(reader.GetString(1));
                }

                Assert.Contains("OilSale", cols);
                Assert.Contains("DefSale", cols);

                var verifyOpts = new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite(legacyConn).Options;
                using var verifyDb = new FuelProDbContext(verifyOpts);
                var loaded = verifyDb.DsmEntries.Single(e => e.DsmEntryId == 1);
                Assert.Equal(0m, loaded.OilSale);
                Assert.Equal(0m, loaded.DefSale);
                SqliteConnection.ClearPool(legacyConn);
            }
        }
        finally
        {
            if (File.Exists(tempDbPath))
            {
                try { File.Delete(tempDbPath); } catch { }
            }
        }
    }

    // -------------------------------------------------------------------------
    // DSM Entry Save, Reopen, Edit, ClearForm, Dirty-State & Legacy Coexistence
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DsmEntryViewModel_OilSaleAndDefSale_SaveReopenEditAndClearForm()
    {
        var date = new DateTime(2026, 8, 10);
        await SetFlagsAsync(unifiedEnabled: false, includeRepaymentEnabled: false);
        var dsmEntrySvc = _serviceProvider.GetRequiredService<DsmEntryService>();

        // Create a historical legacy entry first while Unified is OFF
        var legacySave = await dsmEntrySvc.SaveCompleteEntryAsync(
            date.AddDays(-1), "B", "Legacy Pump1", 1,
            new List<NozzleReading> { new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 100, ClosingReading = 120, SaleLitres = 20, Rate = 90, Amount = 1800 } },
            new PaymentCollection { CashDeposit = 1800 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination>());
        Assert.True(legacySave.Success, legacySave.Error);

        // Turn Unified ON
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: false);

        // Historical entry remains editable with Shift selector visible
        var histVm = new DsmEntryViewModel(_serviceProvider);
        if (histVm.LastNozzleLoadTask != null) await histVm.LastNozzleLoadTask;
        var fullHist = await _serviceProvider.GetRequiredService<IDsmEntryRepository>().GetFullEntryAsync(legacySave.Data!.DsmEntryId);
        await histVm.HydrateFromEntryAsync(fullHist.Data!);
        Assert.False(histVm.IsUnifiedModeActive);
        Assert.True(histVm.IsShiftSelectorVisible);
        Assert.Equal(0m, fullHist.Data!.OilSale);
        Assert.Equal(0m, fullHist.Data!.DefSale);

        // New Unified Entry with OilSale & DefSale
        var vm = new DsmEntryViewModel(_serviceProvider);
        if (vm.LastNozzleLoadTask != null) await vm.LastNozzleLoadTask;
        vm.SelectedDate = date;
        if (vm.LastNozzleLoadTask != null) await vm.LastNozzleLoadTask;

        Assert.True(vm.IsUnifiedModeActive);
        Assert.False(vm.IsShiftSelectorVisible);

        vm.NozzleReadings[0].OpeningReading = 100;
        vm.NozzleReadings[0].ClosingReading = 200;
        foreach (var nr in vm.NozzleReadings.Skip(1))
        {
            nr.OpeningReading ??= 0;
            nr.ClosingReading = nr.OpeningReading;
        }
        vm.RecalculateAll();
        double fuelAmt = vm.NozzleReadings[0].Amount;
        vm.PhonePeMorning = fuelAmt;
        vm.ManualOilSale = 1250.50;
        vm.ManualDefSale = 640.25;
        vm.RecalculateAll();

        Assert.Equal(1250.50, vm.EffectiveOilSaleDisplay, precision: 2);
        Assert.Equal(640.25, vm.EffectiveDefSaleDisplay, precision: 2);
        Assert.Equal(fuelAmt, vm.TotalPaymentIn, precision: 2);
        Assert.Equal(fuelAmt + 1250.50 + 640.25, vm.FinalAdjusted, precision: 2);
        Assert.Equal(0.0, vm.Difference, precision: 2);

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved);
        Assert.False(vm.IsDirty);

        vm.ManualOilSale = 1500;
        Assert.True(vm.IsDirty);
        vm.ManualOilSale = 1250.50;
        Assert.False(vm.IsDirty);

        List<DsmEntry> savedEntries;
        await using (var queryDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var targetShift = await queryDb.Shifts.FirstAsync(s => s.ShiftDate == date.Date && s.ShiftType == "A");
            savedEntries = await queryDb.DsmEntries.Where(e => e.ShiftId == targetShift.ShiftId).ToListAsync();
        }
        var primary = savedEntries.Single(e => e.PumpId == 1);
        var slave = savedEntries.Single(e => e.PumpId == 2);
        Assert.Equal(1250.50m, primary.OilSale);
        Assert.Equal(640.25m, primary.DefSale);
        Assert.Equal(0m, slave.OilSale);
        Assert.Equal(0m, slave.DefSale);

        // Reopen and edit Oil/DEF values
        var reopenVm = new DsmEntryViewModel(_serviceProvider);
        if (reopenVm.LastNozzleLoadTask != null) await reopenVm.LastNozzleLoadTask;
        var fullUnified = await _serviceProvider.GetRequiredService<IDsmEntryRepository>().GetFullEntryAsync(primary.DsmEntryId);
        await reopenVm.HydrateFromEntryAsync(fullUnified.Data!);
        Assert.Equal(1250.50, reopenVm.ManualOilSale);
        Assert.Equal(640.25, reopenVm.ManualDefSale);
        Assert.False(reopenVm.IsDirty);

        reopenVm.ManualOilSale = 2000;
        reopenVm.ManualDefSale = 900;
        Assert.True(reopenVm.IsDirty);
        await reopenVm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(reopenVm.IsSaved);

        await using (var verifyDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var dbPrimary = await verifyDb.DsmEntries.FirstAsync(e => e.DsmEntryId == primary.DsmEntryId);
            Assert.Equal(2000m, dbPrimary.OilSale);
            Assert.Equal(900m, dbPrimary.DefSale);
        }

        // ClearForm resets ManualOilSale & ManualDefSale cleanly
        reopenVm.ClearForm();
        if (reopenVm.LastNozzleLoadTask != null) await reopenVm.LastNozzleLoadTask;
        Assert.Null(reopenVm.ManualOilSale);
        Assert.Null(reopenVm.ManualDefSale);
    }

    // -------------------------------------------------------------------------
    // Supabase Missing-Column Retry Strategy (PGRST204 for OilSale / DefSale)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SyncEngine_MissingOilDefColumns_StripsColumnsOnPgrst204AndRetriesSuccessfully()
    {
        var seenBodies = new List<string>();
        int callCount = 0;
        var handler = new StubHttpHandler(async req =>
        {
            callCount++;
            string body = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;
            seenBodies.Add(body);

            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"code\":\"PGRST204\",\"message\":\"Could not find the 'OilSale' column of 'DsmEntries' in the schema cache\"}", Encoding.UTF8, "application/json")
                };
            }
            if (callCount == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"code\":\"PGRST204\",\"message\":\"Could not find the 'DefSale' column of 'DsmEntries' in the schema cache\"}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        });

        var httpClient = new SupabaseHttpClient(new HttpClient(handler));
        httpClient.Configure("https://unmigrated-test.supabase.co", "test-key");
        var services = new ServiceCollection();
        services.AddSingleton<SyncConfigService>();
        var sp = services.BuildServiceProvider();
        var engine = new SyncEngine(sp, httpClient);

        var payload = new List<Dictionary<string, object?>>
        {
            new()
            {
                ["SyncGuid"] = Guid.NewGuid().ToString(),
                ["DsmName"] = "Unified",
                ["OilSale"] = 1250m,
                ["DefSale"] = 450m,
                ["GrossSales"] = 9000m
            }
        };

        var method = typeof(SyncEngine).GetMethod("SendUpsertBatchWithMissingColumnRetryAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<HttpResponseMessage>)method.Invoke(engine, new object[] { "DsmEntries", payload })!;
        var response = await task;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, callCount);
        Assert.Contains("OilSale", seenBodies[0]);
        Assert.DoesNotContain("OilSale", seenBodies[1]);
        Assert.Contains("DefSale", seenBodies[1]);
        Assert.DoesNotContain("OilSale", seenBodies[2]);
        Assert.DoesNotContain("DefSale", seenBodies[2]);
        Assert.Contains("GrossSales", seenBodies[2]);
    }

    // -------------------------------------------------------------------------
    // Repayment Filtering, Deduplication & Date Scope
    // -------------------------------------------------------------------------
    [Fact]
    public async Task RepaymentFilteringAndDeduplication_ExcludesPendingRejectedCancelledDuplicatesAndOutOfDate()
    {
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: true);
        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var date = new DateTime(2026, 8, 12);

        var entries = new List<DsmEntry>
        {
            CreatePumpEntry(40, "Unified", 1, fuelAmount: 5000, cashDeposit: 5000, isUnified: true)
        };

        var repayments = new List<CreditorRepayment>
        {
            // Valid office recovery
            new() { CreditorRepaymentId = 1, CreditorName = "Valid Co", PaymentMode = "Cash", Amount = 1000, RepaymentDate = date, CreatedAt = date.AddHours(10) },
            // Duplicate representation with identical fields (non-identical IDs or same ID)
            new() { CreditorRepaymentId = 1, CreditorName = "Valid Co", PaymentMode = "Cash", Amount = 1000, RepaymentDate = date, CreatedAt = date.AddHours(10) },
            // Pending / Rejected / Cancelled / Unsettled excluded
            new() { CreditorRepaymentId = 2, CreditorName = "Pending Co", PaymentMode = "Cheque", ChequeNo = "[Pending] 1001", Amount = 500, RepaymentDate = date },
            new() { CreditorRepaymentId = 3, CreditorName = "Rejected Co", PaymentMode = "Cheque", ChequeNo = "[Rejected] 1002", Amount = 600, RepaymentDate = date },
            new() { CreditorRepaymentId = 4, CreditorName = "Cancelled Co", PaymentMode = "Cash", ChequeNo = "[Cancelled]", Amount = 700, RepaymentDate = date },
            new() { CreditorRepaymentId = 5, CreditorName = "Unsettled Co", PaymentMode = "Cash", ChequeNo = "[Unsettled]", Amount = 800, RepaymentDate = date },
            // Out-of-date excluded
            new() { CreditorRepaymentId = 6, CreditorName = "NextDay Co", PaymentMode = "Cash", Amount = 900, RepaymentDate = date.AddDays(1), CreatedAt = date.AddDays(1).AddHours(12) }
        };

        var dayReport = reportService.CalculateDayReport(date, date, entries, new List<Expense>(), repayments, 90, 100, 100, 85, "Mitali Service Station");

        Assert.Equal(5000.0, dayReport.GrandTotalSaleAmount, precision: 2);
        Assert.Equal(1000.0, dayReport.DebtorRecoveriesTotal, precision: 2);
        Assert.Equal(1000.0, dayReport.IncludedDebtorRepaymentsTotal, precision: 2);
        Assert.Equal(6000.0, dayReport.ActualCollection, precision: 2);
        Assert.Equal(6000.0, dayReport.ExpectedCollection, precision: 2);
        Assert.Equal(0.0, dayReport.Difference, precision: 2);
        Assert.Single(dayReport.DebtorRepayments);
    }

    // -------------------------------------------------------------------------
    // PrintService Feature-Flag JSON Injection & Print Templates Check
    // -------------------------------------------------------------------------
    [Fact]
    public async Task PrintServiceAndTemplates_InjectFeatureFlagsAndRespectUnifiedAndRepaymentToggles()
    {
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: true);

        var printService = new PrintService();
        var method = typeof(PrintService).GetMethod("GetSerializedJsonWithLogoAndStationName", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var json = (string)method.Invoke(printService, new object[] { new DayReportDto { DateString = "2026-08-12", ActualCollection = 14000, ExpectedCollection = 14000 } })!;

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("isUnifiedDsmEntryEnabled").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("includeDebtorRepaymentInFinalReconciliation").GetBoolean());

        var repoDir = FindRepoRoot();
        var printingDir = Path.Combine(repoDir, "src", "FuelPro.UI", "Printing");

        var dsmHtml = File.ReadAllText(Path.Combine(printingDir, "DsmSheetPrintTemplate.html"));
        Assert.Contains("isUnifiedDsmEntryEnabled", dsmHtml);
        Assert.Contains("Section 8 — Debtor Repayment", dsmHtml);
        Assert.Contains("${isUnifiedMode ? 'Oil Sale' : 'Oil Total'}", dsmHtml);
        Assert.Contains("${isUnifiedMode ? 'DEF Sale' : 'DEF Total'}", dsmHtml);
        Assert.DoesNotContain("Oil Sale (Info)", dsmHtml);
        Assert.DoesNotContain("DEF Sale (Info)", dsmHtml);

        var shiftHtml = File.ReadAllText(Path.Combine(printingDir, "FinalCalculationPrintTemplate.html"));
        Assert.Contains("isUnifiedDsmEntryEnabled", shiftHtml);
        Assert.Contains("includeDebtorRepaymentInFinalReconciliation", shiftHtml);
        Assert.Contains("'Debtor Repayment'", shiftHtml);
        Assert.Contains("!isManualOilDef", shiftHtml);

        var dayHtml = File.ReadAllText(Path.Combine(printingDir, "DayTotalPrintTemplate.html"));
        Assert.Contains("isUnifiedDsmEntryEnabled", dayHtml);
        Assert.Contains("includeDebtorRepaymentInFinalReconciliation", dayHtml);
        Assert.Contains("Unified Day Total Reconciliation", dayHtml);
        Assert.Contains("'Debtor Repayment'", dayHtml);
        Assert.Contains("!isManualOilDef", dayHtml);

        var mdesHtml = File.ReadAllText(Path.Combine(printingDir, "DayTotalMdesPrintTemplate.html"));
        Assert.Contains("isUnifiedDsmEntryEnabled", mdesHtml);
        Assert.Contains("thCredMdesDsm", mdesHtml);
    }

    [Fact]
    public async Task UnifiedMode_WithTestingAndDsmRepayment_DoesNotSubtractRecoveryOffsetOrIntroduce3kSummaryMismatch()
    {
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: true);
        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var date = new DateTime(2026, 8, 20);

        // Mirrors real Unified entry saved with Testing (12,048.60), Fuel Collections (45,150),
        // DSM-collected Settled Debtor Repayment (3,000), and OilSale (1,000) + DefSale (1,500) -> TotalCollection (50,650).
        // Net fuel liability = 57,222.55 - 12,048.60 = 45,173.95.
        // Expected mismatch = 50,650 - (45,173.95 + 1,000 + 1,500 + 3,000) = -23.95.
        var entry = new DsmEntry
        {
            DsmEntryId = 77,
            DsmName = "Unified",
            PumpId = 1,
            GrossSales = 57222.55m,
            TotalCollection = 50650.00m,
            Mismatch = -23.95m,
            OilSale = 1000m,
            DefSale = 1500m,
            Shift = new Shift { ShiftId = 1, ShiftDate = date, ShiftType = "A" },
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 0, ClosingReading = 565, SaleLitres = 565, Rate = 101.27885, Amount = 57222.55 }
            },
            TestingEntries = new List<TestingEntry>
            {
                new() { FuelType = "HSD", Litres = 120, Rate = 100.405, Amount = 12048.60 }
            },
            PaymentCollection = new PaymentCollection { CashDeposit = 34600 },
            CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 34600 } },
            DebitEntries = new List<DebitEntry> { new() { DebtorName = "Debtor X", Amount = 10000 } },
            Expenses = new List<Expense> { new() { Description = "Misc", Amount = 550 } }
        };

        var repayments = new List<CreditorRepayment>
        {
            new()
            {
                CreditorRepaymentId = 700,
                CreditorName = "Customer X",
                PaymentMode = "Cash",
                ChequeNo = "[Entry:77:Unified]",
                Amount = 3000.0,
                RepaymentDate = date,
                ShiftNumber = "A"
            }
        };

        var dayReport = reportService.CalculateDayReport(
            date, date, new List<DsmEntry> { entry }, new List<Expense>(), repayments, 90, 100, 100, 85, "Mitali Service Station");

        // 1. No "Less: DSM Debtor Recoveries (in Collections)" subtraction in Unified mode
        Assert.DoesNotContain(dayReport.CollectionBreakdown, c => c.Category == "DSM Debtor Recoveries Offset");

        // 2. Final Reconciliation: 45,150 + 3,000 + 1,000 + 1,500 = 50,650 vs 45,173.95 + 3,000 + 1,000 + 1,500 = 50,673.95 -> Difference = -23.95
        Assert.Equal(50650.00, dayReport.ActualCollection, precision: 2);
        Assert.Equal(50673.95, dayReport.ExpectedCollection, precision: 2);
        Assert.Equal(-23.95, dayReport.Difference, precision: 2);

        // 3. DSM / Pump Summary row preserves exact -23.95 mismatch (never overwritten to +2,976.05) and matches NetGrossSales
        var dsmRow = Assert.Single(dayReport.DsmSummaryRows);
        Assert.Equal(-23.95, dsmRow.Mismatch, precision: 2);
        Assert.Equal(45173.95, dsmRow.NetGrossSales, precision: 2);
        Assert.Equal(45173.95, dayReport.DsrTotalFuelAmount, precision: 2);
    }

    [Fact]
    public async Task ReportService_UnifiedModeEnabled_PreservesLegacyEntryRecoveryOffset_AndSkipsUnifiedEntryOffset()
    {
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: true);
        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var date = new DateTime(2026, 8, 22);

        // Legacy entry (IsRepaymentAddedSeparately = false): ₹10,000 fuel + ₹1,500 DSM cash repayment inside CashDeposit (₹11,500)
        var legacyEntry = CreatePumpEntry(
            501, "Legacy DSM", 1,
            fuelAmount: 10000,
            cashDeposit: 10000,
            settledRepaymentInCash: 1500,
            isUnified: false);
        // Unified entry (IsRepaymentAddedSeparately = true): ₹8,000 fuel in CashDeposit + ₹2,500 repayment separate
        var unifiedEntry = CreatePumpEntry(
            502, "Unified", 2,
            fuelAmount: 8000,
            cashDeposit: 8000,
            settledRepaymentInCash: 2500,
            isUnified: true);

        var legacyOnlyRepayments = new List<CreditorRepayment>
        {
            new() { CreditorRepaymentId = 801, CreditorName = "Debtor Legacy", PaymentMode = "Cash", ChequeNo = "DSM: Legacy DSM [Entry:501:0]", Amount = 1500, RepaymentDate = date, ShiftNumber = "A" }
        };

        var legacyReport = reportService.CalculateDayReport(
            date, date, new List<DsmEntry> { legacyEntry }, new List<Expense>(), legacyOnlyRepayments, 90, 100, 100, 85, "Mitali Service Station");

        Assert.Contains(legacyReport.CollectionBreakdown, c => c.Category == "DSM Debtor Recoveries Offset" && Math.Abs(c.Amount + 1500.0) < 0.01);
        Assert.Equal(11500.0, legacyReport.ActualCollection, precision: 2);
        Assert.Equal(11500.0, legacyReport.ExpectedCollection, precision: 2);
        Assert.Equal(0.0, legacyReport.Difference, precision: 2);

        // Mixed day: legacy entry offset (-1,500) applies ONLY to the legacy entry, never to the Unified entry (+2,500 separate)
        var mixedRepayments = new List<CreditorRepayment>
        {
            new() { CreditorRepaymentId = 801, CreditorName = "Debtor Legacy", PaymentMode = "Cash", ChequeNo = "DSM: Legacy DSM [Entry:501:0]", Amount = 1500, RepaymentDate = date, ShiftNumber = "A" },
            new() { CreditorRepaymentId = 802, CreditorName = "Debtor Unified", PaymentMode = "Cash", ChequeNo = "DSM: Unified [Entry:502:0]", Amount = 2500, RepaymentDate = date, ShiftNumber = "A" }
        };

        var mixedReport = reportService.CalculateDayReport(
            date, date, new List<DsmEntry> { legacyEntry, unifiedEntry }, new List<Expense>(), mixedRepayments, 90, 100, 100, 85, "Mitali Service Station");

        var offsetRow = Assert.Single(mixedReport.CollectionBreakdown, c => c.Category == "DSM Debtor Recoveries Offset");
        Assert.Equal(-1500.0, offsetRow.Amount, precision: 2);
        Assert.Equal(22000.0, mixedReport.ActualCollection, precision: 2);   // (11,500 + 8,000) - 1,500 + 4,000
        Assert.Equal(22000.0, mixedReport.ExpectedCollection, precision: 2); // 18,000 fuel + 4,000 repayments
        Assert.Equal(0.0, mixedReport.Difference, precision: 2);
    }

    [Fact]
    public async Task DsmPersonalDebtorReconciler_UnifiedEntryWithRepaymentAndManualOilDef_ComputesZeroMismatchAndNoFalseShortage()
    {
        await SetFlagsAsync(unifiedEnabled: true, includeRepaymentEnabled: false);
        var dsmEntryService = _serviceProvider.GetRequiredService<DsmEntryService>();
        var date = new DateTime(2026, 8, 25);

        var saveResult = await dsmEntryService.SaveCompleteEntryAsync(
            date, "A", "Unified", 1,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 100, ClosingReading = 200, Rate = 90, Amount = 9000 },
                new() { NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 50, ClosingReading = 60, Rate = 100, Amount = 1000 }
            },
            new PaymentCollection { CashDeposit = 10000 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 10000 } },
            connectedPumpIds: new[] { 2 },
            settledDebtorRepayments: 1500m,
            oilSale: 900m,
            defSale: 400m,
            includeSettledRepaymentsInCollection: true);

        Assert.True(saveResult.Success, saveResult.Error);
        var saved = saveResult.Data!;
        Assert.Equal(0m, saved.Mismatch);
        Assert.Equal(12800m, saved.TotalCollection); // 10,000 + 1,500 + 900 + 400

        await using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        db.CreditorRepayments.Add(new CreditorRepayment
        {
            CreditorName = "Customer Unified",
            PaymentMode = "Cash",
            ChequeNo = $"DSM: Unified [Entry:{saved.DsmEntryId}:0]",
            Amount = 1500,
            RepaymentDate = date,
            ShiftNumber = "A"
        });
        await db.SaveChangesAsync();

        var reconcilerWithToggle = new DsmPersonalDebtorReconciler(
            db,
            _serviceProvider.GetRequiredService<IDsmCalculationService>(),
            _serviceProvider.GetRequiredService<ICollectionTypeService>(),
            _serviceProvider.GetRequiredService<IFeatureToggleService>());
        var scanWithToggle = await reconcilerWithToggle.ScanAsync(date, date);
        Assert.True(scanWithToggle.Success, scanWithToggle.Error);
        Assert.Empty(scanWithToggle.Data!.Items);

        // Also verify DB fallback when IFeatureToggleService is not injected
        var reconcilerDbFallback = new DsmPersonalDebtorReconciler(
            db,
            _serviceProvider.GetRequiredService<IDsmCalculationService>(),
            _serviceProvider.GetRequiredService<ICollectionTypeService>(),
            featureToggleService: null);
        var scanFallback = await reconcilerDbFallback.ScanAsync(date, date);
        Assert.True(scanFallback.Success, scanFallback.Error);
        Assert.Empty(scanFallback.Data!.Items);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "FuelPro.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? AppDomain.CurrentDomain.BaseDirectory;
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request);
    }
}
