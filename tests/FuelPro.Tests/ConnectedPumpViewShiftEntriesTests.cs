using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class ConnectedPumpViewShiftEntriesTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public ConnectedPumpViewShiftEntriesTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    private (ServiceProvider Sp, string DbPath) BuildServices()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyroSync_ConnPump_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        var dbPath = Path.Combine(dir, "fuelPro.db");

        var sc = new ServiceCollection();
        sc.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        sc.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());

        sc.AddTransient<ISettingsRepository, SettingsRepository>();
        sc.AddTransient<IUserRepository, UserRepository>();
        sc.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
        sc.AddTransient<INozzleReadingRepository, NozzleReadingRepository>();
        sc.AddTransient<IPaymentRepository, PaymentRepository>();
        sc.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
        sc.AddTransient<ITestingEntryRepository, TestingEntryRepository>();
        sc.AddTransient<IExpenseRepository, ExpenseRepository>();
        sc.AddTransient<ICashDenominationRepository, CashDenominationRepository>();
        sc.AddTransient<IShiftRepository, ShiftRepository>();
        sc.AddTransient<ICreditorRepository, CreditorRepository>();
        sc.AddTransient<ICreditorRepaymentRepository, CreditorRepaymentRepository>();
        sc.AddTransient<IDsmProfileRepository, DsmProfileRepository>();
        sc.AddTransient<IAgsImportRepository, AgsImportRepository>();
        sc.AddTransient<IPumpExpenseRepository, PumpExpenseRepository>();
        sc.AddTransient<IDebtorVehicleRepository, DebtorVehicleRepository>();
        sc.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
        sc.AddScoped<IShiftOtherCashRepository, ShiftOtherCashRepository>();
        sc.AddScoped<IShiftFuelRateRepository, ShiftFuelRateRepository>();

        sc.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        sc.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        sc.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        sc.AddSingleton<IShiftCycleService, ShiftCycleService>();
        sc.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        sc.AddTransient<DsmEntryService>();

        var sp = sc.BuildServiceProvider();
        using var db = sp.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();

        // Configure Shree Mahakaleshwar Pump 1+2 (nozzles 1..4) and Pump 5+6 (nozzles 13, 15, 17)
        PumpConfiguration.InitializeFromDb(new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 2, NozzleNumber = 2, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 2, NozzleNumber = 3, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 6, NozzleNumber = 13, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 6, NozzleNumber = 15, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 6, NozzleNumber = 17, FuelType = "MS-I", TankName = "MS-I", IsActive = true }
        });

        return (sp, dbPath);
    }

    [Fact]
    public async Task Test1_ConfirmedAkshayCase_WithStaleConnectedPumpId2_AndPump2SlaveCollision_ProducesExactMinus241Point40()
    {
        var (sp, _) = BuildServices();
        using (sp)
        {
            int shiftId;
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var shift = new Shift { ShiftDate = new DateTime(2026, 12, 6), ShiftType = "A", IsLocked = false };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();
                shiftId = shift.ShiftId;

                // Akshay Bhishe Entry (PumpId = 6, stale ConnectedPumpId = 2, GrossSales = 89949.6752, TotalCollection = 89708.28)
                var akshay = new DsmEntry
                {
                    DsmEntryId = 788,
                    ShiftId = shiftId,
                    DsmName = "Akshay Bhishe",
                    PumpId = 6,
                    ConnectedPumpId = 2,
                    GrossSales = 89949.6752m,
                    TotalInDirect = 89608.28m,
                    TotalCollection = 89708.28m,
                    Mismatch = -241.3952m,
                    IsReconciled = false
                };
                db.DsmEntries.Add(akshay);

                // Separate Pump 1 + 2 entries (with ~60,000 sales on Pump 2)
                var pump1Primary = new DsmEntry
                {
                    DsmEntryId = 789,
                    ShiftId = shiftId,
                    DsmName = "Rohan Patil",
                    PumpId = 1,
                    ConnectedPumpId = 2,
                    GrossSales = 100000m,
                    TotalCollection = 100000m,
                    Mismatch = 0m
                };
                db.DsmEntries.Add(pump1Primary);

                // Even if Pump 2 slave on another machine had ReconciledToPumpId = 788 (cross-PC ID collision!)
                // OR pointed to Rohan's Pump 1, Akshay (DsmName = Akshay Bhishe) must NOT absorb Rohan's Pump 2!
                var pump2Slave = new DsmEntry
                {
                    DsmEntryId = 790,
                    ShiftId = shiftId,
                    DsmName = "Rohan Patil",
                    PumpId = 2,
                    ReconciledToPumpId = 788, // cross-PC collision with Akshay's DsmEntryId!
                    GrossSales = 60000m,
                    TotalCollection = 0m,
                    Mismatch = 0m
                };
                db.DsmEntries.Add(pump2Slave);

                await db.SaveChangesAsync();

                db.NozzleReadings.AddRange(
                    new NozzleReading { DsmEntryId = 788, NozzleNumber = 13, SaleLitres = 0, Rate = 90.0, Amount = 0.0 },
                    new NozzleReading { DsmEntryId = 788, NozzleNumber = 15, SaleLitres = 38.0, Rate = 105.97263, Amount = 4026.96 },
                    new NozzleReading { DsmEntryId = 788, NozzleNumber = 17, SaleLitres = 827.7, Rate = 103.809, Amount = 85922.7152 },
                    new NozzleReading { DsmEntryId = 789, NozzleNumber = 1, SaleLitres = 400, Rate = 100, Amount = 40000 },
                    new NozzleReading { DsmEntryId = 790, NozzleNumber = 2, SaleLitres = 600, Rate = 100, Amount = 60000 });

                var pay = new PaymentCollection
                {
                    DsmEntryId = 788,
                    CashDeposit = 21000.0,
                    DynamicItemsJson = "[{\"CollectionTypeCode\":\"MOBIKWIK\",\"Amount\":65722.28,\"Slot\":\"General\"}]"
                };
                db.PaymentCollections.Add(pay);
                db.CashDenominations.AddRange(
                    new CashDenomination { DsmEntryId = 788, CashType = "Cash1", TotalAmount = 21000.0 },
                    new CashDenomination { DsmEntryId = 788, CashType = "Cash2", TotalAmount = 0.0 },
                    new CashDenomination { DsmEntryId = 788, CashType = "Cash3", TotalAmount = 2886.0 });
                db.Expenses.Add(new Expense { DsmEntryId = 788, Description = "Shift expense", Amount = 100.0 });

                db.PaymentCollections.Add(new PaymentCollection { DsmEntryId = 789, CashDeposit = 100000.0 });
                db.CashDenominations.Add(new CashDenomination { DsmEntryId = 789, CashType = "Cash1", TotalAmount = 100000.0 });
                await db.SaveChangesAsync();
            }

            var dsmService = sp.GetRequiredService<DsmEntryService>();
            var summaries = (await dsmService.GetShiftEntrySummariesAsync(shiftId)).Data!;
            var akshaySummary = summaries.Single(s => s.DsmEntryId == 788);

            Assert.Null(akshaySummary.ConnectedPumpId);
            Assert.Equal("Pump 6", akshaySummary.PumpDisplay);
            Assert.Equal(89949.68, Math.Round(akshaySummary.GrossSales, 2), 2);
            Assert.Equal(89708.28, akshaySummary.TotalPaymentIn, 2);
            Assert.Equal(-241.40, Math.Round(akshaySummary.Difference, 2), 2);
        }
    }

    [Fact]
    public async Task Test2_ConnectedPumpWithSeparateDsmEntry_SameOrDifferentDsm_DoesNotContaminateAkshay()
    {
        var (sp, _) = BuildServices();
        using (sp)
        {
            int shiftId;
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var shift = new Shift { ShiftDate = new DateTime(2026, 12, 6), ShiftType = "A" };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();
                shiftId = shift.ShiftId;

                var akshayPump6 = new DsmEntry { ShiftId = shiftId, DsmName = "Akshay Bhishe", PumpId = 6, ConnectedPumpId = 2 };
                var otherOrSeparatePump2 = new DsmEntry { ShiftId = shiftId, DsmName = "Akshay Bhishe", PumpId = 2 }; // separate independent primary!
                db.DsmEntries.AddRange(akshayPump6, otherOrSeparatePump2);
                await db.SaveChangesAsync();

                db.NozzleReadings.AddRange(
                    new NozzleReading { DsmEntryId = akshayPump6.DsmEntryId, NozzleNumber = 17, Amount = 89949.68 },
                    new NozzleReading { DsmEntryId = otherOrSeparatePump2.DsmEntryId, NozzleNumber = 2, Amount = 60000.00 });
                db.CashDenominations.AddRange(
                    new CashDenomination { DsmEntryId = akshayPump6.DsmEntryId, CashType = "Cash1", TotalAmount = 89708.28 },
                    new CashDenomination { DsmEntryId = otherOrSeparatePump2.DsmEntryId, CashType = "Cash1", TotalAmount = 60000.00 });
                await db.SaveChangesAsync();
            }

            var dsmService = sp.GetRequiredService<DsmEntryService>();
            var summaries = (await dsmService.GetShiftEntrySummariesAsync(shiftId)).Data!;

            Assert.Equal(2, summaries.Count);
            var p6 = summaries.Single(s => s.PumpId == 6);
            var p2 = summaries.Single(s => s.PumpId == 2);
            Assert.Null(p6.ConnectedPumpId);
            Assert.Equal("Pump 6", p6.PumpDisplay);
            Assert.Equal(89949.68, p6.GrossSales, 2);
            Assert.Equal(-241.40, p6.Difference, 2);
            Assert.Equal(60000.00, p2.GrossSales, 2);
            Assert.Equal(0.00, p2.Difference, 2);
        }
    }

    [Fact]
    public async Task Test3_And_Test4_And_Test5_And_Test6_MultiPumpAndSinglePumpAndSyncedVsLocal_NeverDoubleCountNozzles()
    {
        var (sp, _) = BuildServices();
        using (sp)
        {
            var dsmService = sp.GetRequiredService<DsmEntryService>();
            var shiftDate = new DateTime(2026, 12, 6);

            // Legitimate Multi-Pump Save (Pump 1 primary + Pump 2 slave) + Independent Single Pump (Pump 6)
            var resMulti = await dsmService.SaveCompleteEntryAsync(
                shiftDate, "A", "MultiDsm", 1,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 500, Rate = 100, Amount = 40000 },
                    new() { NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 200, ClosingReading = 800, Rate = 100, Amount = 60000 }
                },
                new PaymentCollection { CashDeposit = 100000 },
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 100000 } },
                connectedPumpId: 2);

            Assert.True(resMulti.Success, resMulti.Error);

            var resSingle = await dsmService.SaveCompleteEntryAsync(
                shiftDate, "A", "SingleDsm", 6,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 500, Rate = 100, Amount = 50000 }
                },
                new PaymentCollection { CashDeposit = 49900 },
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 49900 } });

            Assert.True(resSingle.Success, resSingle.Error);

            int shiftId = resMulti.Data!.ShiftId;

            // Simulate synced duplicate nozzle scenario: even if primary accidentally also holds Pump 2's nozzle row alongside Pump 2's slave
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                db.NozzleReadings.Add(new NozzleReading { DsmEntryId = resMulti.Data.DsmEntryId, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 200, ClosingReading = 800, Rate = 100, Amount = 60000 });
                await db.SaveChangesAsync();
            }

            var summaries = (await dsmService.GetShiftEntrySummariesAsync(shiftId)).Data!;
            Assert.Equal(2, summaries.Count);

            var multiSummary = summaries.Single(s => s.DsmEntryId == resMulti.Data.DsmEntryId);
            var singleSummary = summaries.Single(s => s.DsmEntryId == resSingle.Data!.DsmEntryId);

            Assert.Equal(100000.00, multiSummary.GrossSales, 2); // NOT 160000!
            Assert.Equal(0.00, multiSummary.Difference, 2);

            Assert.Equal(50000.00, singleSummary.GrossSales, 2);
            Assert.Equal(-100.00, singleSummary.Difference, 2);
        }
    }
}
