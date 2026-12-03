using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.UI;
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class MitaliShiftBOpeningRegressionTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public MitaliShiftBOpeningRegressionTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        SqliteConnection.ClearAllPools();
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch
            {
            }
        }
    }

    private (IServiceProvider ServiceProvider, string DbPath) CreateSqliteServiceProvider(
        string? existingSourceDbPath = null,
        string stationName = "MITALI SERVICE STATION",
        bool initializeDefaultMappings = true)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_MitaliShiftB_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);

        var dbPath = Path.Combine(tempDir, "fuelPro.db");
        if (!string.IsNullOrEmpty(existingSourceDbPath))
        {
            File.Copy(existingSourceDbPath, dbPath, overwrite: true);
        }

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(
            options => options.UseSqlite($"Data Source={dbPath}"),
            ServiceLifetime.Transient);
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
        services.AddTransient<IFeatureToggleService, FeatureToggleService>();
        services.AddTransient<ICollectionTypeService, CollectionTypeService>();
        services.AddTransient<IStationConfigurationService, StationConfigurationService>();
        services.AddTransient<IDuplicateDataInspectionService, DuplicateDataInspectionService>();
        services.AddTransient<DuplicateResolutionService>();
        services.AddTransient<DraftService>();
        services.AddTransient<PrintService>();
        services.AddTransient<IShiftCycleService, ShiftCycleService>();
        services.AddTransient<DsmEntryViewModel>();

        var sp = services.BuildServiceProvider();
        typeof(App).GetProperty("Services")?.SetValue(null, sp);
        typeof(App).GetProperty("DbPath")?.SetValue(null, dbPath);

        if (string.IsNullOrEmpty(existingSourceDbPath))
        {
            using var context = sp.GetRequiredService<FuelProDbContext>();
            context.Database.EnsureCreated();
            context.Settings.Add(new Setting
            {
                PumpStationName = stationName,
                MsIRate = 104.50,
                HsdRate = 92.10,
                MsIIRate = 108.00,
                CngRate = 89.50
            });
            if (initializeDefaultMappings)
            {
                var mappings = new List<PumpMapping>
                {
                    new() { PumpMappingId = 1, PumpId = 1, NozzleNumber = 1, FuelType = "HSD", IsActive = true },
                    new() { PumpMappingId = 2, PumpId = 1, NozzleNumber = 2, FuelType = "SPEED", IsActive = true },
                    new() { PumpMappingId = 3, PumpId = 2, NozzleNumber = 3, FuelType = "MS-I", IsActive = true },
                    new() { PumpMappingId = 4, PumpId = 2, NozzleNumber = 4, FuelType = "HSD", IsActive = true }
                };
                context.PumpMappings.AddRange(mappings);
                PumpConfiguration.InitializeFromDb(mappings);
            }
            context.SaveChanges();
        }
        else
        {
            using var context = sp.GetRequiredService<FuelProDbContext>();
            var dbMappings = context.PumpMappings.AsNoTracking().Where(p => p.IsActive).ToList();
            if (dbMappings.Count > 0)
            {
                PumpConfiguration.InitializeFromDb(dbMappings);
            }
        }

        return (sp, dbPath);
    }

    private static async Task<Shift> SeedShiftAsync(FuelProDbContext context, DateTime date, string shiftType)
    {
        var shift = new Shift
        {
            ShiftDate = date.Date,
            ShiftType = shiftType,
            IsLocked = false,
            CreatedAt = DateTime.UtcNow
        };
        context.Shifts.Add(shift);
        await context.SaveChangesAsync();
        return shift;
    }

    private static async Task<DsmEntry> SeedPumpReadingsAsync(
        FuelProDbContext context,
        Shift shift,
        int pumpId,
        string dsmName,
        params (int NozzleNumber, string FuelType, double Opening, double Closing)[] readings)
    {
        var entry = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            PumpId = pumpId,
            DsmName = dsmName,
            CreatedAt = shift.ShiftDate.Date.AddHours(shift.ShiftType == "A" ? 8 : shift.ShiftType == "B" ? 16 : 23)
        };
        context.DsmEntries.Add(entry);
        await context.SaveChangesAsync();

        foreach (var (nozzle, fuelType, opening, closing) in readings)
        {
            context.NozzleReadings.Add(new NozzleReading
            {
                DsmEntryId = entry.DsmEntryId,
                NozzleNumber = nozzle,
                FuelType = fuelType,
                OpeningReading = opening,
                ClosingReading = closing,
                SaleLitres = Math.Round(closing - opening, 2),
                Rate = 100.0
            });
        }
        await context.SaveChangesAsync();
        return entry;
    }

    [Fact]
    public void Scenario01_ShiftCycleService_CanonicalAbcChain_PreservedForMitali()
    {
        var svc = new ShiftCycleService();
        var dec1 = new DateTime(2026, 12, 1);

        Assert.Equal(new[] { "A", "B", "C" }, svc.GetShiftsForDate(dec1));
        Assert.Equal(new[] { "A", "B", "C" }, svc.GetDisplayShifts());
        Assert.Equal("A", svc.GetOpeningShiftForDate(dec1));
        Assert.Equal("C", svc.GetClosingShiftForDate(dec1));

        // Canonical chain: C(D-1) -> A(D) -> B(D) -> C(D) -> A(D+1)
        Assert.Equal((dec1.AddDays(-1), "C"), svc.GetPreviousShift(dec1, "A"));
        Assert.Equal((dec1, "A"), svc.GetPreviousShift(dec1, "B"));
        Assert.Equal((dec1, "B"), svc.GetPreviousShift(dec1, "C"));

        Assert.Equal((dec1, "B"), svc.GetNextShift(dec1, "A"));
        Assert.Equal((dec1, "C"), svc.GetNextShift(dec1, "B"));
        Assert.Equal((dec1.AddDays(1), "A"), svc.GetNextShift(dec1, "C"));

        // Roman numeral normalization
        Assert.Equal((dec1, "A"), svc.GetPreviousShift(dec1, "II"));
        Assert.Equal((dec1, "B"), svc.GetPreviousShift(dec1, "III"));
        Assert.Equal((dec1.AddDays(-1), "C"), svc.GetPreviousShift(dec1, "I"));

        Assert.Equal(
            ShiftCycleMode.StandardThreeShiftAbc,
            ShiftCycleService.DetermineCycleMode("MITALI SERVICE STATION", hasShiftC: true));
    }

    [Fact]
    public async Task Scenario02_StationAwareCycleIsolation_PreservesTwoShiftStations()
    {
        // Pure 2-shift unrelated station retains A -> B -> A(D+1) without Shift C
        Assert.Equal(
            ShiftCycleMode.StandardTwoShiftAb,
            ShiftCycleService.DetermineCycleMode("RAMA FUEL STATION", hasShiftC: false));
        Assert.Equal(
            ShiftCycleMode.StandardThreeShiftAbc,
            ShiftCycleService.DetermineCycleMode("RAMA FUEL STATION", hasShiftC: true));

        var twoShiftMode = ShiftCycleMode.StandardTwoShiftAb;
        var dec1 = new DateTime(2026, 12, 1);
        Assert.Equal((dec1.AddDays(-1), "B"), ShiftCycleService.GetPreviousShift(dec1, "A", twoShiftMode));
        Assert.Equal((dec1, "A"), ShiftCycleService.GetPreviousShift(dec1, "B", twoShiftMode));

        // Repository level verification on a 2-shift DB (only A and B ever exist for RAMA FUEL STATION)
        var (sp, _) = CreateSqliteServiceProvider(stationName: "RAMA FUEL STATION");
        using var context = sp.GetRequiredService<FuelProDbContext>();
        var nov30 = new DateTime(2026, 11, 30);
        var s30A = await SeedShiftAsync(context, nov30, "A");
        var s30B = await SeedShiftAsync(context, nov30, "B");
        await SeedPumpReadingsAsync(context, s30A, 1, "Att 1", (1, "HSD", 100, 200));
        await SeedPumpReadingsAsync(context, s30B, 1, "Att 1", (1, "HSD", 200, 350));

        var repo = sp.GetRequiredService<INozzleReadingRepository>();
        // Opening Dec 1 Shift A on a 2-shift station inherits Nov 30 Shift B
        var dec1A = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "A", 1);
        Assert.True(dec1A.Success);
        Assert.Equal(350.0, dec1A.Data![1].ClosingReading, 2);
        Assert.Equal("B", dec1A.Data[1].ShiftType);
        Assert.Equal(nov30.Date, dec1A.Data[1].ShiftDate.Date);

        // Once Dec 1 Shift A is saved, opening Dec 1 Shift B inherits Dec 1 Shift A
        var s01A = await SeedShiftAsync(context, dec1, "A");
        await SeedPumpReadingsAsync(context, s01A, 1, "Att 1", (1, "HSD", 350, 500));

        var dec1B = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "B", 1);
        Assert.True(dec1B.Success);
        Assert.Equal(500.0, dec1B.Data![1].ClosingReading, 2);
        Assert.Equal("A", dec1B.Data[1].ShiftType);
        Assert.Equal(dec1.Date, dec1B.Data[1].ShiftDate.Date);
    }

    [Fact]
    public async Task Scenario03_EmptyShiftB_InheritsSameDayShiftAClosings_ViaRepositoryAndViewModel()
    {
        var (sp, _) = CreateSqliteServiceProvider();
        using var context = sp.GetRequiredService<FuelProDbContext>();

        var nov30 = new DateTime(2026, 11, 30);
        var dec1 = new DateTime(2026, 12, 1);

        // Seed Nov 30 Shift A (older, must NOT be picked when Dec 1 Shift A exists!)
        var sNov30A = await SeedShiftAsync(context, nov30, "A");
        await SeedPumpReadingsAsync(context, sNov30A, 1, "Raju", (1, "HSD", 575000.00, 576623.47), (2, "SPEED", 64200.00, 64372.41));

        // Seed Dec 1 Shift A (authoritative predecessor for Dec 1 Shift B)
        var sDec1A = await SeedShiftAsync(context, dec1, "A");
        await SeedPumpReadingsAsync(context, sDec1A, 1, "Raju", (1, "HSD", 576623.47, 577330.87), (2, "SPEED", 64372.41, 64412.61));

        // Empty Shift B row exists in Shifts (like production DB ShiftId=31)
        await SeedShiftAsync(context, dec1, "B");

        var repo = sp.GetRequiredService<INozzleReadingRepository>();
        var res = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "B", 1);
        Assert.True(res.Success, res.Error);
        Assert.Equal(577330.87, res.Data![1].ClosingReading, 2);
        Assert.Equal(64412.61, res.Data![2].ClosingReading, 2);
        Assert.Equal(dec1.Date, res.Data[1].ShiftDate.Date);
        Assert.Equal("A", res.Data[1].ShiftType);

        // Verify through DsmEntryViewModel selecting Shift B
        var vm = sp.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = dec1;
        vm.SelectedShift = "B";
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        await vm.RefreshOnNavigateAsync();

        var noz1 = vm.NozzleReadings.First(n => n.NozzleNumber == 1);
        var noz2 = vm.NozzleReadings.First(n => n.NozzleNumber == 2);
        Assert.Equal(577330.87, noz1.OpeningReading ?? 0, 2);
        Assert.Equal(64412.61, noz2.OpeningReading ?? 0, 2);
    }

    [Fact]
    public async Task Scenario04_RepeatedShiftBSelection_DoesNotChangeOpeningOrCreateDuplicates()
    {
        var (sp, _) = CreateSqliteServiceProvider();
        using var context = sp.GetRequiredService<FuelProDbContext>();
        var dec1 = new DateTime(2026, 12, 1);

        var sDec1A = await SeedShiftAsync(context, dec1, "A");
        await SeedPumpReadingsAsync(context, sDec1A, 1, "DSM1", (1, "HSD", 1000.00, 1250.50), (2, "SPEED", 2000.00, 2150.25));

        var vm = sp.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = dec1;
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);

        for (int attempt = 0; attempt < 4; attempt++)
        {
            vm.SelectedShift = "B";
            await vm.RefreshOnNavigateAsync();
            Assert.Equal(1250.50, vm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);
            Assert.Equal(2150.25, vm.NozzleReadings.First(n => n.NozzleNumber == 2).OpeningReading ?? 0, 2);

            // Switch away and back to B
            vm.SelectedShift = "C";
            await vm.RefreshOnNavigateAsync();
            vm.SelectedShift = "B";
            await vm.RefreshOnNavigateAsync();
            Assert.Equal(1250.50, vm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);
            Assert.Equal(2150.25, vm.NozzleReadings.First(n => n.NozzleNumber == 2).OpeningReading ?? 0, 2);
        }

        // Browsing Shift B must never create duplicate Shift or DsmEntry rows
        using var verifyCtx = sp.GetRequiredService<FuelProDbContext>();
        Assert.Equal(1, await verifyCtx.DsmEntries.CountAsync());
        Assert.Equal(2, await verifyCtx.NozzleReadings.CountAsync());
    }

    [Fact]
    public async Task Scenario05_CrossDayChain_A_to_B_to_C_to_NextDayA_AndSwitchingShifts()
    {
        var (sp, _) = CreateSqliteServiceProvider();
        using var context = sp.GetRequiredService<FuelProDbContext>();
        var dec1 = new DateTime(2026, 12, 1);
        var dec2 = new DateTime(2026, 12, 2);

        var repo = sp.GetRequiredService<INozzleReadingRepository>();

        var s1A = await SeedShiftAsync(context, dec1, "A");
        await SeedPumpReadingsAsync(context, s1A, 1, "A1", (1, "HSD", 100.0, 200.0), (2, "SPEED", 500.0, 550.0));

        // B(Dec1) <- A(Dec1) before Shift B has entries
        var bPrev = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "B", 1);
        Assert.Equal(200.0, bPrev.Data![1].ClosingReading, 2);

        var s1B = await SeedShiftAsync(context, dec1, "B");
        await SeedPumpReadingsAsync(context, s1B, 1, "B1", (1, "HSD", 200.0, 320.0), (2, "SPEED", 550.0, 620.0));

        // C(Dec1) <- B(Dec1) before Shift C has entries
        var cPrev = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "C", 1);
        Assert.Equal(320.0, cPrev.Data![1].ClosingReading, 2);

        var s1C = await SeedShiftAsync(context, dec1, "C");
        await SeedPumpReadingsAsync(context, s1C, 1, "C1", (1, "HSD", 320.0, 410.0), (2, "SPEED", 620.0, 700.0));

        // A(Dec2) <- C(Dec1)
        var nextDayAPrev = await repo.GetPreviousShiftClosingDetailsAsync(dec2, "A", 1);
        Assert.Equal(410.0, nextDayAPrev.Data![1].ClosingReading, 2);
        Assert.Equal(dec1.Date, nextDayAPrev.Data[1].ShiftDate.Date);
        Assert.Equal("C", nextDayAPrev.Data[1].ShiftType);

        // Switching A -> B -> A on Dec 2 in ViewModel loads C(Dec1) for A, then falls back through A(Dec2 empty) -> C(Dec1) for B
        var vm = sp.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = dec2;
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        vm.SelectedShift = "A";
        await vm.RefreshOnNavigateAsync();
        Assert.Equal(410.0, vm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);

        vm.SelectedShift = "B";
        await vm.RefreshOnNavigateAsync();
        Assert.Equal(410.0, vm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);

        vm.SelectedShift = "A";
        await vm.RefreshOnNavigateAsync();
        Assert.Equal(410.0, vm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);
    }

    [Fact]
    public async Task Scenario06_ExistingPersistedShiftBReadings_ArePreserved_NotOverwritten()
    {
        var (sp, _) = CreateSqliteServiceProvider();
        using var context = sp.GetRequiredService<FuelProDbContext>();
        var dec1 = new DateTime(2026, 12, 1);

        var sDec1A = await SeedShiftAsync(context, dec1, "A");
        await SeedPumpReadingsAsync(context, sDec1A, 1, "DSM A", (1, "HSD", 1000.0, 1500.0), (2, "SPEED", 2000.0, 2200.0));

        var sDec1B = await SeedShiftAsync(context, dec1, "B");
        await SeedPumpReadingsAsync(context, sDec1B, 1, "DSM B", (1, "HSD", 1525.0, 1800.0), (2, "SPEED", 2200.0, 2450.0));

        // Opening an existing saved Shift B entry must load its persisted opening (1525.0) and closing (1800.0)
        var vm = sp.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = dec1;
        vm.SelectedShift = "B";
        await vm.RefreshOnNavigateAsync();

        Assert.Single(vm.ShiftEntries);
        await vm.EditEntryCommand.ExecuteAsync(vm.ShiftEntries[0].DsmEntryId);

        var noz1 = vm.NozzleReadings.First(n => n.NozzleNumber == 1);
        var noz2 = vm.NozzleReadings.First(n => n.NozzleNumber == 2);
        Assert.Equal(1525.0, noz1.OpeningReading ?? 0, 2);
        Assert.Equal(1800.0, noz1.ClosingReading ?? 0, 2);
        Assert.Equal(2200.0, noz2.OpeningReading ?? 0, 2);
        Assert.Equal(2450.0, noz2.ClosingReading ?? 0, 2);
    }

    [Fact]
    public async Task Scenario07_NozzleIdentityAndPumpIsolation_NeverCrossesNozzleOrPump()
    {
        var (sp, _) = CreateSqliteServiceProvider();
        using var context = sp.GetRequiredService<FuelProDbContext>();
        var dec1 = new DateTime(2026, 12, 1);

        var sDec1A = await SeedShiftAsync(context, dec1, "A");
        // Pump 1 only recorded Nozzle 2 (Nozzle 1 missing); Pump 2 recorded Nozzle 3 & 4
        await SeedPumpReadingsAsync(context, sDec1A, 1, "Att1", (2, "SPEED", 200.0, 300.0));
        await SeedPumpReadingsAsync(context, sDec1A, 2, "Att2", (3, "MS-I", 400.0, 500.0), (4, "HSD", 600.0, 700.0));

        var repo = sp.GetRequiredService<INozzleReadingRepository>();
        var pump1Prev = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "B", 1);

        Assert.True(pump1Prev.Success);
        Assert.True(pump1Prev.Data!.ContainsKey(2));
        Assert.Equal(300.0, pump1Prev.Data[2].ClosingReading, 2);
        Assert.False(pump1Prev.Data.ContainsKey(1));
        Assert.False(pump1Prev.Data.ContainsKey(3));
        Assert.False(pump1Prev.Data.ContainsKey(4));
    }

    [Fact]
    public async Task Scenario08_BoundedBackwardSearch_ForMissingPredecessorShiftOrNozzle_StillWorks()
    {
        var (sp, _) = CreateSqliteServiceProvider();
        using var context = sp.GetRequiredService<FuelProDbContext>();

        var nov26 = new DateTime(2026, 11, 26);
        var dec1 = new DateTime(2026, 12, 1);

        // Nozzle 2 last ran on Nov 26 Shift B (within 15-shift search from Dec 1 Shift B: 26 B -> ... -> 01 A -> 01 B = 15 shifts)
        var sNov26B = await SeedShiftAsync(context, nov26, "B");
        await SeedPumpReadingsAsync(context, sNov26B, 1, "Att26", (1, "HSD", 100.0, 150.0), (2, "SPEED", 427000.0, 427915.35));

        // On Dec 1 Shift A only Nozzle 1 ran; Nozzle 2 did not run
        var sDec1A = await SeedShiftAsync(context, dec1, "A");
        await SeedPumpReadingsAsync(context, sDec1A, 1, "Att1A", (1, "HSD", 150.0, 300.0));

        var repo = sp.GetRequiredService<INozzleReadingRepository>();
        var res = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "B", 1);

        Assert.True(res.Success);
        // Nozzle 1 comes from Dec 1 Shift A
        Assert.Equal(300.0, res.Data![1].ClosingReading, 2);
        Assert.Equal(dec1.Date, res.Data[1].ShiftDate.Date);
        Assert.Equal("A", res.Data[1].ShiftType);

        // Nozzle 2 carries forward cleanly from Nov 26 Shift B
        Assert.Equal(427915.35, res.Data[2].ClosingReading, 2);
        Assert.Equal(nov26.Date, res.Data[2].ShiftDate.Date);
        Assert.Equal("B", res.Data[2].ShiftType);
    }

    [Fact]
    public async Task Scenario09_SaveCloseReopen_ShiftB_PreservesReadingsAndPropagatesToShiftC()
    {
        var (sp, _) = CreateSqliteServiceProvider();
        using (var context = sp.GetRequiredService<FuelProDbContext>())
        {
            var dec1 = new DateTime(2026, 12, 1);
            var sDec1A = await SeedShiftAsync(context, dec1, "A");
            await SeedPumpReadingsAsync(context, sDec1A, 1, "DSM A", (1, "HSD", 5000.0, 5200.0), (2, "SPEED", 8000.0, 8100.0));
        }

        var testDate = new DateTime(2026, 12, 1);

        // Session 1: Open Shift B, confirm inherited opening readings from Shift A, enter Shift B closings & save
        var vm1 = sp.GetRequiredService<DsmEntryViewModel>();
        vm1.SelectedDate = testDate;
        vm1.SelectedShift = "B";
        await vm1.LoadSuggestionsAsync();
        vm1.SelectedPump = vm1.PumpOptions.First(p => p.PumpId == 1);
        await vm1.RefreshOnNavigateAsync();

        var bNoz1 = vm1.NozzleReadings.First(n => n.NozzleNumber == 1);
        var bNoz2 = vm1.NozzleReadings.First(n => n.NozzleNumber == 2);
        Assert.Equal(5200.0, bNoz1.OpeningReading ?? 0, 2);
        Assert.Equal(8100.0, bNoz2.OpeningReading ?? 0, 2);

        bNoz1.ClosingReading = 5450.0;
        bNoz1.Rate = 92.10;
        bNoz2.ClosingReading = 8250.0;
        bNoz2.Rate = 108.0;
        vm1.DsmName = "SURESH";
        vm1.Cash1.Denom500 = 50;
        vm1.Cash1.TotalAmount = 25000;

        await vm1.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm1.IsSaved, vm1.StatusMessage);

        // Session 2: Fresh ViewModel reopens Shift B (preserved), and switching to Shift C inherits Shift B closings
        var vm2 = sp.GetRequiredService<DsmEntryViewModel>();
        vm2.SelectedDate = testDate;
        vm2.SelectedShift = "B";
        await vm2.RefreshOnNavigateAsync();
        Assert.Single(vm2.ShiftEntries);
        await vm2.EditEntryCommand.ExecuteAsync(vm2.ShiftEntries[0].DsmEntryId);
        Assert.Equal(5200.0, vm2.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);
        Assert.Equal(5450.0, vm2.NozzleReadings.First(n => n.NozzleNumber == 1).ClosingReading ?? 0, 2);

        var vm3 = sp.GetRequiredService<DsmEntryViewModel>();
        vm3.SelectedDate = testDate;
        vm3.SelectedShift = "C";
        vm3.SelectedPump = vm3.PumpOptions.First(p => p.PumpId == 1);
        await vm3.RefreshOnNavigateAsync();

        Assert.Equal(5450.0, vm3.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);
        Assert.Equal(8250.0, vm3.NozzleReadings.First(n => n.NozzleNumber == 2).OpeningReading ?? 0, 2);
    }

    [Fact]
    public async Task Scenario10_ControlledDisposableMitaliDatabaseCopy_All48NozzlesVerified_AndSourceUnchanged()
    {
        const string sourceDbPath = @"C:\Users\jadha\Downloads\y-mitali-2dec-database\y-mitali-2dec-database\fuelPro.db";
        const string expectedSha256 = "DE7E5C7E9AE9CD4A0D1B4AE66DF34D41194105870EB3839987E1035B082E0130";

        if (!File.Exists(sourceDbPath))
        {
            return;
        }

        Assert.Equal(expectedSha256, ComputeSha256(sourceDbPath));

        var (sp, cloneDbPath) = CreateSqliteServiceProvider(existingSourceDbPath: sourceDbPath);
        using var context = sp.GetRequiredService<FuelProDbContext>();
        var repo = sp.GetRequiredService<INozzleReadingRepository>();

        var dec1 = new DateTime(2026, 12, 1);

        int preShifts = await context.Shifts.CountAsync();
        int preEntries = await context.DsmEntries.CountAsync();
        int preReadings = await context.NozzleReadings.CountAsync();

        // Ground-truth Shift A closings from Dec 1 Shift A (ShiftId=33) in the disposable clone
        var shiftADec1Closings = await context.NozzleReadings
            .AsNoTracking()
            .Where(nr => nr.DsmEntry != null
                && nr.DsmEntry.Shift != null
                && nr.DsmEntry.Shift.ShiftDate.Date == dec1.Date
                && nr.DsmEntry.Shift.ShiftType == "A"
                && nr.ClosingReading > 0)
            .ToDictionaryAsync(nr => nr.NozzleNumber, nr => nr.ClosingReading);

        Assert.Equal(42, shiftADec1Closings.Count); // Nozzles 1..40, 45, 46

        var activeMappings = await context.PumpMappings
            .AsNoTracking()
            .Where(m => m.IsActive)
            .OrderBy(m => m.NozzleNumber)
            .ToListAsync();
        Assert.Equal(48, activeMappings.Count); // All 48 nozzles across 22 pumps

        var resolvedNozzles = new Dictionary<int, PredecessorClosingDetail>();
        foreach (var pumpGroup in activeMappings.GroupBy(m => m.PumpId).OrderBy(g => g.Key))
        {
            var res = await repo.GetPreviousShiftClosingDetailsAsync(dec1, "B", pumpGroup.Key);
            if (res.Success && res.Data != null)
            {
                foreach (var kv in res.Data)
                {
                    resolvedNozzles[kv.Key] = kv.Value;
                }
            }
        }

        // 1. All 42 nozzles operated on 2026-12-01 Shift A must match 2026-12-01 Shift A closing exactly
        foreach (var (nozzleNumber, expectedClosing) in shiftADec1Closings.OrderBy(kv => kv.Key))
        {
            Assert.True(resolvedNozzles.TryGetValue(nozzleNumber, out var detail), $"Nozzle {nozzleNumber} missing");
            Assert.Equal(expectedClosing, detail.ClosingReading, 2);
            Assert.Equal(dec1.Date, detail.ShiftDate.Date);
            Assert.Equal("A", detail.ShiftType);
        }

        // 2. Nozzles 47 & 48 (not run on Dec 1 Shift A) must carry forward from 2026-11-26 Shift B
        Assert.True(resolvedNozzles.TryGetValue(47, out var n47));
        Assert.Equal(427915.35, n47.ClosingReading, 2);
        Assert.Equal(new DateTime(2026, 11, 26), n47.ShiftDate.Date);
        Assert.Equal("B", n47.ShiftType);

        Assert.True(resolvedNozzles.TryGetValue(48, out var n48));
        Assert.Equal(431915.79, n48.ClosingReading, 2);
        Assert.Equal(new DateTime(2026, 11, 26), n48.ShiftDate.Date);
        Assert.Equal("B", n48.ShiftType);

        // 3. Nozzles 41..44 (Pumps 17 & 18) have zero historical readings in DB and must not cross-contaminate
        foreach (var neverRecorded in new[] { 41, 42, 43, 44 })
        {
            Assert.False(resolvedNozzles.ContainsKey(neverRecorded));
        }

        // 4. Verify DsmEntryViewModel UI hydration on representative pumps (1, 9, 21)
        var vm = sp.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = dec1;
        vm.SelectedShift = "B";

        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        await vm.RefreshOnNavigateAsync();
        Assert.Equal(577330.87, vm.NozzleReadings.First(n => n.NozzleNumber == 1).OpeningReading ?? 0, 2);

        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 9);
        await vm.RefreshOnNavigateAsync();
        Assert.Equal(826308.87, vm.NozzleReadings.First(n => n.NozzleNumber == 25).OpeningReading ?? 0, 2);

        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 21);
        await vm.RefreshOnNavigateAsync();
        Assert.Equal(427915.35, vm.NozzleReadings.First(n => n.NozzleNumber == 47).OpeningReading ?? 0, 2);

        // 5. Read-only clone audit + original Downloads copy SHA-256 unchanged
        Assert.Equal(preShifts, await context.Shifts.CountAsync());
        Assert.Equal(preEntries, await context.DsmEntries.CountAsync());
        Assert.Equal(preReadings, await context.NozzleReadings.CountAsync());
        Assert.True(File.Exists(cloneDbPath));
        Assert.Equal(expectedSha256, ComputeSha256(sourceDbPath));
    }

    private static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }
}
