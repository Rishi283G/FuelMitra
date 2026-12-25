using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class UnifiedDsmEntryModeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly ServiceProvider _serviceProvider;

    public UnifiedDsmEntryModeTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_UnifiedDsmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "fuelPro.db");

        if (System.Windows.Application.Current == null)
        {
            new System.Windows.Application();
        }

        var services = new ServiceCollection();

        services.AddDbContext<FuelProDbContext>(options =>
            options.UseSqlite($"Data Source={_dbPath}"),
            ServiceLifetime.Transient);

        services.AddSingleton<ICredentialFileService>(new LocalCredentialFileService(Path.Combine(_tempDir, "credentials")));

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
        services.AddTransient<IAgsImportRepository, AgsImportRepository>();
        services.AddTransient<ICreditorRepository, CreditorRepository>();
        services.AddTransient<IPumpExpenseRepository, PumpExpenseRepository>();
        services.AddTransient<IDebtorVehicleRepository, DebtorVehicleRepository>();
        services.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
        services.AddScoped<IShiftOtherCashRepository, ShiftOtherCashRepository>();
        services.AddScoped<IShiftFuelRateRepository, ShiftFuelRateRepository>();

        services.AddSingleton<AuthService>();
        services.AddTransient<DsmEntryService>();
        services.AddTransient<ShiftCalculationService>();
        services.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        services.AddSingleton<IOwnerCalculationService, OwnerCalculationService>();
        services.AddSingleton<ITidCalculationService, TidCalculationService>();
        services.AddScoped<IShiftAggregationService, ShiftAggregationService>();
        services.AddScoped<IReportService, ReportService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddTransient<IAgsInventoryService, MockAgsInventoryService>();
        services.AddTransient<IFinancialCalculationService, MockFinancialCalculationService>();
        services.AddTransient<PrintService>();
        services.AddTransient<ExcelExportService>();
        services.AddTransient<IAuditLogService, AuditLogService>();
        services.AddTransient<IDayLockService, DayLockService>();
        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();

        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<DsmSubmissionPollingService>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddTransient<SupabaseDsmService, FakeSupabaseDsmService>();
        services.AddSingleton<DraftService>();

        services.AddTransient<DayTotalViewModel>();
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<OwnerDashboardViewModel>();
        services.AddTransient<DsmEntryViewModel>();
        services.AddTransient<DsmApprovalQueueViewModel>();

        _serviceProvider = services.BuildServiceProvider();

        typeof(App).GetProperty("Services")?.SetValue(null, _serviceProvider);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _dbPath);

        var testMappings = new List<PumpMapping>
        {
            new() { PumpMappingId = 1, PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true },
            new() { PumpMappingId = 2, PumpId = 1, NozzleNumber = 2, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true },
            new() { PumpMappingId = 3, PumpId = 2, NozzleNumber = 3, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true },
            new() { PumpMappingId = 4, PumpId = 3, NozzleNumber = 4, FuelType = "MS-II", TankName = "HSD - 20KL II", IsActive = true },
            new() { PumpMappingId = 5, PumpId = 4, NozzleNumber = 5, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true }
        };
        PumpConfiguration.InitializeFromDb(testMappings);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();
        db.Settings.Add(new Setting
        {
            PumpStationName = "Client Alpha Station",
            HsdRate = 90.0,
            MsIRate = 100.0,
            MsIIRate = 105.0,
            CngRate = 85.0
        });
        db.AppMeta.Add(new AppMeta { Key = "Sync.StationId", Value = "CLIENT_ALPHA" });
        db.PumpMappings.AddRange(testMappings);
        db.SaveChanges();
        SeedData.InitializeAsync(db, null).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        _serviceProvider.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch { }
    }

    private async Task SetUnifiedFlagAsync(bool enabled, string? stationIdScope = "CLIENT_ALPHA")
    {
        var toggleService = _serviceProvider.GetRequiredService<IFeatureToggleService>();
        var features = await toggleService.GetAllFeaturesAsync();
        var flag = features.First(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
        flag.IsEnabled = enabled;
        flag.ConfigurationJson = enabled && !string.IsNullOrWhiteSpace(stationIdScope)
            ? System.Text.Json.JsonSerializer.Serialize(new { scopedStationId = stationIdScope })
            : null;
        await toggleService.SaveFeaturesAsync(features);
    }

    [Fact]
    public async Task FeatureFlag_DefaultsToFalse_AndCannotBeActivatedByPresetsOrWrongStation()
    {
        var toggleService = _serviceProvider.GetRequiredService<IFeatureToggleService>();

        // 1. Default value must be false
        Assert.False(toggleService.IsFeatureEnabled("UnifiedDsmEntryEnabled", defaultIfMissing: false));

        // Remove UnifiedDsmEntryEnabled from DB to simulate an older station DB / cloud pull
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var row = await db.AppFeatureSettings.FirstOrDefaultAsync(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
            if (row != null)
            {
                db.AppFeatureSettings.Remove(row);
                await db.SaveChangesAsync();
            }
        }

        var devVm = new DeveloperMainWindowViewModel(toggleService)
        {
            StationId = "CLIENT_ALPHA"
        };
        await devVm.LoadFeaturesAsync();
        var devFlag = devVm.FeatureSettings.FirstOrDefault(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
        Assert.NotNull(devFlag);
        Assert.False(devFlag!.IsEnabled);
        Assert.Equal("Manager", devFlag.TargetRole);
        Assert.Equal("Operations", devFlag.Category);
        Assert.Equal("Unified DSM Entry Mode (All Pumps on One Page)", devFlag.DisplayName);

        // Verify visible in FilteredFeatureSettings under All, Manager, and search filter
        Assert.Contains(devVm.FilteredFeatureSettings, f => f.FeatureKey == "UnifiedDsmEntryEnabled");
        devVm.SelectedFeatureRoleFilter = "Manager";
        Assert.Contains(devVm.FilteredFeatureSettings, f => f.FeatureKey == "UnifiedDsmEntryEnabled");
        devVm.FeatureSearchText = "UnifiedDsmEntryEnabled";
        Assert.Single(devVm.FilteredFeatureSettings);
        devVm.FeatureSearchText = "";
        devVm.SelectedFeatureRoleFilter = "All";

        // 2. Presets ("CurrentClient" and "Full") must never enable UnifiedDsmEntryEnabled
        devVm.ApplyClientPreset("CurrentClient");
        Assert.False(devVm.FeatureSettings.First(f => f.FeatureKey == "UnifiedDsmEntryEnabled").IsEnabled);

        devVm.ApplyClientPreset("Full");
        Assert.False(devVm.FeatureSettings.First(f => f.FeatureKey == "UnifiedDsmEntryEnabled").IsEnabled);

        // 3. Explicit enable in Developer UI persists and scopes flag to CLIENT_ALPHA
        devFlag.IsEnabled = true;
        await devVm.SaveFeaturesAsync();
        Assert.True(toggleService.IsFeatureEnabled("UnifiedDsmEntryEnabled", defaultIfMissing: false));
        Assert.Contains("CLIENT_ALPHA", devFlag.ConfigurationJson ?? string.Empty);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var persisted = await db.AppFeatureSettings.FirstOrDefaultAsync(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
            Assert.NotNull(persisted);
            Assert.True(persisted!.IsEnabled);
            Assert.Contains("CLIENT_ALPHA", persisted.ConfigurationJson ?? string.Empty);
            var setting = await db.Settings.FirstAsync();
            Assert.Contains("UnifiedDsmEntryEnabled", setting.AppFeatureSettingsJson ?? string.Empty);
        }

        // 4. If another station (CLIENT_BETA) receives the same feature matrix, it must NOT activate
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var meta = await db.AppMeta.FirstAsync(m => m.Key == "Sync.StationId");
            meta.Value = "CLIENT_BETA";
            await db.SaveChangesAsync();
        }
        await toggleService.RefreshCacheAsync();
        Assert.False(toggleService.IsFeatureEnabled("UnifiedDsmEntryEnabled", defaultIfMissing: false));
    }

    [Fact]
    public async Task FeatureOff_PreservesOriginalSinglePumpWorkflow_AndTogglingOffRestoresIt()
    {
        var vm = _serviceProvider.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = new DateTime(2026, 7, 5);
        await vm.LastNozzleLoadTask;

        // Feature OFF: Pump selector, bottom testing, and classic reconciliation visible; only Pump 1's nozzles (1, 2) loaded
        Assert.False(vm.IsUnifiedDsmEntryEnabled);
        Assert.False(vm.IsUnifiedModeActive);
        Assert.True(vm.IsPumpSelectorVisible);
        Assert.True(vm.ShowBottomTestingSection);
        Assert.True(vm.IsClassicReconciliationVisible);
        Assert.Equal("", vm.DsmName);
        Assert.Equal(new[] { 1, 2 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());

        // Turn ON -> hides DSM/pump selectors, bottom testing & classic reconciliation; loads all 5 nozzles across Pumps 1..4
        await SetUnifiedFlagAsync(true);
        await vm.LastNozzleLoadTask;

        Assert.True(vm.IsUnifiedDsmEntryEnabled);
        Assert.True(vm.IsUnifiedModeActive);
        Assert.False(vm.IsPumpSelectorVisible);
        Assert.False(vm.ShowBottomTestingSection);
        Assert.False(vm.IsClassicReconciliationVisible);
        Assert.Equal("Unified", vm.DsmName);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());

        // Turn OFF -> immediately restores Pump 1's nozzles, DSM/pump selectors, bottom testing & classic reconciliation
        await SetUnifiedFlagAsync(false);
        await vm.LastNozzleLoadTask;

        Assert.False(vm.IsUnifiedDsmEntryEnabled);
        Assert.False(vm.IsUnifiedModeActive);
        Assert.True(vm.IsPumpSelectorVisible);
        Assert.True(vm.ShowBottomTestingSection);
        Assert.True(vm.IsClassicReconciliationVisible);
        Assert.Equal("", vm.DsmName);
        Assert.Equal(new[] { 1, 2 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());
    }

    [Fact]
    public async Task FeatureOn_LoadsAllMetersRetrievesOpeningReadings_CalculatesAndSubmitsAtomicallyWithoutDuplicates()
    {
        var prevDate = new DateTime(2026, 7, 10);
        var targetDate = new DateTime(2026, 7, 11);
        var dsmService = _serviceProvider.GetRequiredService<DsmEntryService>();

        // Seed previous shift C on 2026-07-10 across pumps so opening readings exist for 2026-07-11 Shift A
        await dsmService.SaveCompleteEntryAsync(
            prevDate, "C", "PrevOperator", 1,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 1000, ClosingReading = 1100, Rate = 100 },
                new() { NozzleNumber = 2, FuelType = "HSD", OpeningReading = 2000, ClosingReading = 2200, Rate = 90 },
                new() { NozzleNumber = 3, FuelType = "MS-I", OpeningReading = 3000, ClosingReading = 3050, Rate = 100 },
                new() { NozzleNumber = 4, FuelType = "MS-II", OpeningReading = 4000, ClosingReading = 4150, Rate = 105 },
                new() { NozzleNumber = 5, FuelType = "HSD", OpeningReading = 5000, ClosingReading = 5300, Rate = 90 }
            },
            new PaymentCollection { CashDeposit = 0 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination>(),
            connectedPumpIds: new[] { 2, 3, 4 });

        await SetUnifiedFlagAsync(true);

        var vm = _serviceProvider.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = targetDate;
        vm.SelectedShift = "A";
        await vm.LastNozzleLoadTask;

        // Verify all 5 nozzles across all 4 pumps are loaded with meter/tank labels, default DsmName, and opening readings
        Assert.True(vm.IsUnifiedModeActive);
        Assert.False(vm.IsPumpSelectorVisible);
        Assert.False(vm.ShowBottomTestingSection);
        Assert.False(vm.IsClassicReconciliationVisible);
        Assert.Equal("Unified", vm.DsmName);
        Assert.Equal(5, vm.NozzleReadings.Count);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, vm.NozzleReadings.Select(n => n.NozzleNumber).ToArray());
        Assert.Equal(1100, vm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading);
        Assert.Equal(2200, vm.NozzleReadings.First(n => n.NozzleNumber == 2).OpeningReading);
        Assert.Equal(3050, vm.NozzleReadings.First(n => n.NozzleNumber == 3).OpeningReading);
        Assert.Equal(4150, vm.NozzleReadings.First(n => n.NozzleNumber == 4).OpeningReading);
        Assert.Equal(5300, vm.NozzleReadings.First(n => n.NozzleNumber == 5).OpeningReading);
        Assert.Equal("P1-N1", vm.NozzleReadings.First(n => n.NozzleNumber == 1).MeterLabel);

        // Enter closing readings and inline testing for meters (do NOT manually set DsmName)
        vm.NozzleReadings.First(n => n.NozzleNumber == 1).ClosingReading = 1120; // 20 L * 100 = 2000
        vm.NozzleReadings.First(n => n.NozzleNumber == 1).TestingLitres = 5;     // 5 L * 100 = 500 testing
        vm.NozzleReadings.First(n => n.NozzleNumber == 2).ClosingReading = 2250; // 50 L * 90  = 4500
        vm.NozzleReadings.First(n => n.NozzleNumber == 3).ClosingReading = 3080; // 30 L * 100 = 3000
        vm.NozzleReadings.First(n => n.NozzleNumber == 4).ClosingReading = 4170; // 20 L * 105 = 2100
        vm.NozzleReadings.First(n => n.NozzleNumber == 5).ClosingReading = 5340; // 40 L * 90  = 3600
        // Gross Meter Sales = 15,200; Testing = 500; Net Sales = 14,700

        // Enter collections across multiple types totaling 14,700
        vm.PhonePeMorning = 2500;
        vm.CreditCardMorning = 2200;
        vm.PetroCardMorning = 1000;
        vm.Cash1.TotalAmount = 4000; // Cash 1 scalar
        vm.Cash2.Denom500 = 6;       // Cash 2 = 3000
        vm.Debits.Add(new DebitRow(vm.Creditors, vm.RecalculateAll) { DebtorName = "FleetCorp", Amount = 1500 });
        vm.Expenses.Add(new ExpenseRow { Description = "Tea", Amount = 500, OnRowChanged = vm.RecalculateAll });
        vm.RecalculateAll();

        Assert.Equal(160, vm.TotalLitres, 2);
        Assert.Equal(15200, vm.MeterGrossSales, 2);
        Assert.Equal(500, vm.TotalTestingAmount, 2);
        Assert.Equal(14700, vm.NetGrossSales, 2);
        Assert.Equal(12700, vm.TotalPaymentIn, 2);
        Assert.Equal(1500, vm.TotalDebtors, 2);
        Assert.Equal(500, vm.TotalExpensesDisplay, 2);
        Assert.Equal(14700, vm.FinalAdjusted, 2);
        Assert.Equal(0, vm.Difference, 2);

        // Save consolidated entry
        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved);
        Assert.True(vm.EditingEntryId > 0);

        // Verify persistence structure: 1 primary + 3 connected slave DsmEntry rows, 1 non-zero PaymentCollection, persisted TestingEntry
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shift = await db.Shifts.FirstAsync(s => s.ShiftDate == targetDate && s.ShiftType == "A");
            var entries = await db.DsmEntries
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                .Include(e => e.TestingEntries)
                .Where(e => e.ShiftId == shift.ShiftId)
                .ToListAsync();

            Assert.Equal(4, entries.Count);
            var primary = entries.Single(e => e.ReconciledToPumpId == null);
            var slaves = entries.Where(e => e.ReconciledToPumpId == primary.DsmEntryId).ToList();
            Assert.Equal(3, slaves.Count);
            Assert.Equal(1, primary.PumpId);
            Assert.Equal("Unified", primary.DsmName);
            Assert.Equal(new[] { 2, 3, 4 }, primary.GetEffectiveConnectedPumpIds().OrderBy(x => x).ToArray());
            Assert.Equal(15200m, primary.GrossSales);
            Assert.Equal(14700m, primary.TotalCollection);
            Assert.Equal(0m, primary.Mismatch);
            var persistedTesting = Assert.Single(primary.TestingEntries);
            Assert.Equal("1", persistedTesting.FuelType);
            Assert.Equal(5, persistedTesting.Litres, 2);
            Assert.Equal(500, persistedTesting.Amount, 2);

            var shiftPayments = await db.PaymentCollections
                .Where(p => entries.Select(e => e.DsmEntryId).Contains(p.DsmEntryId))
                .ToListAsync();
            var nonZeroPayments = shiftPayments
                .Where(p => p.TotalDigitalPayments > 0 || p.CashDeposit > 0 || p.Others > 0)
                .ToList();
            var primaryPayment = Assert.Single(nonZeroPayments);
            Assert.Equal(primary.DsmEntryId, primaryPayment.DsmEntryId);
            Assert.All(slaves, s =>
            {
                var sp = shiftPayments.FirstOrDefault(p => p.DsmEntryId == s.DsmEntryId);
                if (sp != null)
                {
                    Assert.Equal(0, sp.TotalDigitalPayments);
                    Assert.Equal(0, sp.CashDeposit);
                    Assert.Equal(0, sp.Others);
                }
            });

            // Verify downstream ReportService & ShiftEntrySummaries produce identical totals
            var summaries = await dsmService.GetShiftEntrySummariesAsync(shift.ShiftId);
            Assert.True(summaries.Success);
            var summary = Assert.Single(summaries.Data!);
            Assert.Equal(15200, summary.GrossSales, 2);
            Assert.Equal(500, summary.TestingAmount, 2);
            Assert.Equal(14700, summary.NetSales, 2);
            Assert.Equal(14700, summary.TotalPaymentIn, 2);
            Assert.Equal(0, summary.Difference, 2);

            var reportService = _serviceProvider.GetRequiredService<IReportService>();
            var settings = await db.Settings.FirstAsync();
            var fullEntries = await _serviceProvider.GetRequiredService<IDsmEntryRepository>().GetEntriesForShiftAsync(shift.ShiftId);
            var shiftReport = reportService.CalculateShiftReport(
                targetDate, "A", fullEntries.Data!, new List<Expense>(),
                new List<ShiftOtherCash>(), new List<CreditorRepayment>(),
                settings.HsdRate, settings.MsIRate, settings.MsIIRate, settings.CngRate,
                new BusinessDayTidSheet(), new BusinessDayTidSheet(), settings.PumpStationName);
            Assert.Equal(15200, shiftReport.TotalFuelAmount, 2);
            Assert.Equal(14700, shiftReport.ActualCollection, 2);
            Assert.Equal(0, shiftReport.Difference, 2);
        }

        // Verify partial failure / retry recovery does not duplicate records
        vm.IsSaveOutcomeUncertain = true;
        await vm.RecoverSaveOutcomeCommand.ExecuteAsync(null);
        Assert.False(vm.IsSaveOutcomeUncertain);
        Assert.True(vm.IsSaved);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shift = await db.Shifts.FirstAsync(s => s.ShiftDate == targetDate && s.ShiftType == "A");
            Assert.Equal(4, await db.DsmEntries.CountAsync(e => e.ShiftId == shift.ShiftId));
        }
    }

    [Fact]
    public async Task UnifiedAndHistoricalSinglePumpEntries_CanBothBeEditedSafely_AndDateChangeRefreshesLayout()
    {
        await SetUnifiedFlagAsync(true);
        var dsmService = _serviceProvider.GetRequiredService<DsmEntryService>();

        // 1. Create a historical single-pump entry on Pump 3 only (before/alongside unified mode)
        var legacyDate = new DateTime(2026, 7, 12);
        var legacyRes = await dsmService.SaveCompleteEntryAsync(
            legacyDate, "B", "LegacyOperator", 3,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 4, FuelType = "MS-II", OpeningReading = 4000, ClosingReading = 4020, Rate = 105 }
            },
            new PaymentCollection { PhonePeDay = 2100 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination>());
        Assert.True(legacyRes.Success);

        // Create a unified entry on 2026-07-13 Shift A (with testing on Nozzle 1)
        var unifiedDate = new DateTime(2026, 7, 13);
        var unifiedRes = await dsmService.SaveCompleteEntryAsync(
            unifiedDate, "A", "Unified", 1,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 110, Rate = 100 },
                new() { NozzleNumber = 2, FuelType = "HSD", OpeningReading = 200, ClosingReading = 210, Rate = 90 },
                new() { NozzleNumber = 3, FuelType = "MS-I", OpeningReading = 300, ClosingReading = 310, Rate = 100 },
                new() { NozzleNumber = 4, FuelType = "MS-II", OpeningReading = 4020, ClosingReading = 4030, Rate = 105 },
                new() { NozzleNumber = 5, FuelType = "HSD", OpeningReading = 500, ClosingReading = 510, Rate = 90 }
            },
            new PaymentCollection { PhonePeMorning = 4650 },
            new List<DebitEntry>(),
            new List<TestingEntry>
            {
                new() { FuelType = "1", Litres = 2, Rate = 100, Amount = 200 }
            },
            new List<Expense>(),
            new List<CashDenomination>(),
            connectedPumpIds: new[] { 2, 3, 4 });
        Assert.True(unifiedRes.Success);

        // 2. Edit historical single-pump entry while Unified Mode is ON: must preserve single-pump scope and classic UI sections
        var editLegacyVm = _serviceProvider.GetRequiredService<DsmEntryViewModel>();
        await editLegacyVm.HydrateFromEntryAsync(
            (await _serviceProvider.GetRequiredService<IDsmEntryRepository>().GetFullEntryAsync(legacyRes.Data!.DsmEntryId)).Data!);

        Assert.False(editLegacyVm.IsUnifiedModeActive);
        Assert.True(editLegacyVm.IsPumpSelectorVisible);
        Assert.True(editLegacyVm.ShowBottomTestingSection);
        Assert.True(editLegacyVm.IsClassicReconciliationVisible);
        Assert.Equal(3, editLegacyVm.SelectedPump.PumpId);
        Assert.Single(editLegacyVm.NozzleReadings);
        Assert.Equal(4, editLegacyVm.NozzleReadings[0].NozzleNumber);

        editLegacyVm.NozzleReadings[0].ClosingReading = 4025;
        editLegacyVm.PhonePeMorning = 2625;
        editLegacyVm.RecalculateAll();
        await editLegacyVm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(editLegacyVm.IsSaved);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var legacyShift = await db.Shifts.FirstAsync(s => s.ShiftDate == legacyDate && s.ShiftType == "B");
            var legacyEntries = await db.DsmEntries.Where(e => e.ShiftId == legacyShift.ShiftId).ToListAsync();
            Assert.Single(legacyEntries);
            Assert.Equal(3, legacyEntries[0].PumpId);
        }

        // ClearForm returns to Unified Mode for new entries
        editLegacyVm.ClearForm();
        await editLegacyVm.LastNozzleLoadTask;
        Assert.True(editLegacyVm.IsUnifiedModeActive);
        Assert.False(editLegacyVm.ShowBottomTestingSection);
        Assert.False(editLegacyVm.IsClassicReconciliationVisible);
        Assert.Equal("Unified", editLegacyVm.DsmName);
        Assert.Equal(5, editLegacyVm.NozzleReadings.Count);

        // 3. Reopen and edit Unified entry: loads all 5 nozzles & inline testing, updates all associated slave entries
        var editUnifiedVm = _serviceProvider.GetRequiredService<DsmEntryViewModel>();
        await editUnifiedVm.HydrateFromEntryAsync(
            (await _serviceProvider.GetRequiredService<IDsmEntryRepository>().GetFullEntryAsync(unifiedRes.Data!.DsmEntryId)).Data!);

        Assert.True(editUnifiedVm.IsUnifiedModeActive);
        Assert.False(editUnifiedVm.IsPumpSelectorVisible);
        Assert.False(editUnifiedVm.ShowBottomTestingSection);
        Assert.False(editUnifiedVm.IsClassicReconciliationVisible);
        Assert.Equal(5, editUnifiedVm.NozzleReadings.Count);
        Assert.Equal(2, editUnifiedVm.NozzleReadings.First(n => n.NozzleNumber == 1).TestingLitres);
        editUnifiedVm.NozzleReadings.First(n => n.NozzleNumber == 5).ClosingReading = 520; // +10L * 90 = +900
        editUnifiedVm.PhonePeMorning = 5550;
        editUnifiedVm.RecalculateAll();
        await editUnifiedVm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(editUnifiedVm.IsSaved);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var unifiedShift = await db.Shifts.FirstAsync(s => s.ShiftDate == unifiedDate && s.ShiftType == "A");
            var entries = await db.DsmEntries.Include(e => e.NozzleReadings).Where(e => e.ShiftId == unifiedShift.ShiftId).ToListAsync();
            Assert.Equal(4, entries.Count);
            var pump4Slave = entries.Single(e => e.PumpId == 4);
            Assert.Equal(520, pump4Slave.NozzleReadings.Single(r => r.NozzleNumber == 5).ClosingReading);
            Assert.Equal(1800m, pump4Slave.GrossSales);
        }

        // 4. Changing SelectedDate refreshes full pump/nozzle configuration & retrieves opening readings
        var navVm = _serviceProvider.GetRequiredService<DsmEntryViewModel>();
        navVm.SelectedDate = new DateTime(2026, 6, 10); // Before Legacy4PumpCutoffDate (20 nozzles across 4 pumps)
        await navVm.LastNozzleLoadTask;
        Assert.Equal(20, navVm.NozzleReadings.Count);

        navVm.SelectedDate = new DateTime(2026, 7, 14); // Active 4-pump, 5-nozzle configuration
        navVm.SelectedShift = "A";
        await navVm.LastNozzleLoadTask;
        Assert.Equal(5, navVm.NozzleReadings.Count);
        Assert.Equal(110, navVm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading);
        Assert.Equal(520, navVm.NozzleReadings.First(n => n.NozzleNumber == 5).OpeningReading);
    }
}
