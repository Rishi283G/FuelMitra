using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.AppMigration;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.UI.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class DsmHistoricalIntegrityTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public DsmHistoricalIntegrityTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
    }

    public void Dispose()
    {
        FuelProDbContext.BypassTracking = false;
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

    private string CreateTempDbPath(string name = "fuelPro.db")
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyroSync_HistIntegrity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return Path.Combine(dir, name);
    }

    private static SyncSettings CreateSyncSettings(string machineId, string stationId = "RASHTRA-74A837") => new()
    {
        SupabaseUrl = "https://mock.supabase.co",
        SupabaseApiKey = "mock-anon-key",
        StationId = stationId,
        MachineId = machineId,
        InstallationId = Guid.NewGuid().ToString("N"),
        ComputerRole = "Primary",
        SyncEnabled = true,
        MultiComputerEnabled = false,
        LastPullTime = DateTime.MinValue,
        LastSyncTime = DateTime.MinValue
    };

    private static ServiceProvider BuildServices(string dbPath, HttpMessageHandler? handler = null, SyncSettings? settings = null)
    {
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
        sc.AddTransient<IDsmHistoricalIntegrityService, DsmHistoricalIntegrityService>();
        sc.AddScoped<AuthService>();

        if (handler != null && settings != null)
        {
            sc.AddSingleton<SyncConfigService>();
            var rawHttp = new HttpClient(handler);
            sc.AddSingleton(rawHttp);
            var subClient = new SupabaseHttpClient(rawHttp);
            subClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
            sc.AddSingleton(subClient);
            sc.AddSingleton<SyncEngine>();
        }

        var sp = sc.BuildServiceProvider();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Database.EnsureCreated();
        }
        if (handler != null && settings != null)
        {
            sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(settings).GetAwaiter().GetResult();
        }
        return sp;
    }

    private static void SeedShreeMahakaleshwarPumpLayout(FuelProDbContext db, string stationId = "RASHTRA-74A837", string machineId = "BOOK-TEST")
    {
        var mappings = new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 2, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 1, NozzleNumber = 4, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 1, NozzleNumber = 6, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 2, NozzleNumber = 1, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 2, NozzleNumber = 3, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 2, NozzleNumber = 5, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 3, NozzleNumber = 8, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 3, NozzleNumber = 10, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 3, NozzleNumber = 12, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 4, NozzleNumber = 7, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 4, NozzleNumber = 9, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 4, NozzleNumber = 11, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 5, NozzleNumber = 14, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 5, NozzleNumber = 16, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 5, NozzleNumber = 18, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 6, NozzleNumber = 13, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 6, NozzleNumber = 15, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 6, NozzleNumber = 17, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 7, NozzleNumber = 20, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 7, NozzleNumber = 22, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 8, NozzleNumber = 19, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 8, NozzleNumber = 21, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
        };
        if (!db.PumpMappings.Any())
        {
            db.PumpMappings.AddRange(mappings);
        }
        if (!db.AppMeta.Any(m => m.Key == "Sync.StationId"))
        {
            db.AppMeta.Add(new AppMeta { Key = "Sync.StationId", Value = stationId });
        }
        if (!db.AppMeta.Any(m => m.Key == "Sync.MachineId"))
        {
            db.AppMeta.Add(new AppMeta { Key = "Sync.MachineId", Value = machineId });
        }
        db.SaveChanges();
        PumpConfiguration.InitializeFromDb(mappings);
    }

    private static Task InvokePerformPushAsync(SyncEngine engine, SyncSettings settings)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(SyncSettings), typeof(bool) }, null)!;
        return (Task)method.Invoke(engine, new object[] { settings, false })!;
    }

    private static Task InvokePerformPullAsync(SyncEngine engine, SyncSettings settings, bool forcePull = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(engine, new object[] { settings, forcePull })!;
    }

    private static Task InvokeHealCorruptedNozzleReadingsAsync(RecalculationMigrationService svc)
    {
        var method = typeof(RecalculationMigrationService).GetMethod("HealCorruptedNozzleReadingsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(svc, null)!;
    }

    // ─── Test 1: Akshay Bhishe E828 (Runtime prevention + Scanner + Repair + Re-scan) ─────────────────────

    [Fact]
    public async Task Test01_AkshayBhishe_08DecA_ForeignPump5AndStalePump2_ExcludedAtRuntime_AndRepairedSafely()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int shiftId, akshayId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "A", CreatedAt = DateTime.Now };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();
            shiftId = shift.ShiftId;

            // Independent Pump 2 & Pump 5 entries in same shift proving Akshay did not operate Pump 2 or Pump 5
            var suvarnaP1 = new DsmEntry { ShiftId = shiftId, PumpId = 1, ConnectedPumpId = 2, DsmName = "SUVARNA SHELKE", GrossSales = 315625.27m, TotalCollection = 315625.22m };
            var karanP5 = new DsmEntry { ShiftId = shiftId, PumpId = 5, DsmName = "KARAN KAMBLE", GrossSales = 126158.14m, TotalCollection = 125940.02m };
            var akshay = new DsmEntry
            {
                ShiftId = shiftId,
                PumpId = 6,
                ConnectedPumpId = 2,
                ConnectedPumpIdsJson = null,
                DsmName = "AKSHAY BHISHE",
                GrossSales = 105141.93m,
                TotalInDirect = 104865.39m,
                TotalCollection = 104865.39m,
                Mismatch = -276.54m
            };
            db.DsmEntries.AddRange(suvarnaP1, karanP5, akshay);
            await db.SaveChangesAsync();
            akshayId = akshay.DsmEntryId;

            db.NozzleReadings.AddRange(
                // Karan Pump 5 own readings
                new NozzleReading { DsmEntryId = karanP5.DsmEntryId, NozzleNumber = 14, FuelType = "HSD", OpeningReading = 60486.45, ClosingReading = 60486.45, SaleLitres = 0, Rate = 98.19, Amount = 0 },
                new NozzleReading { DsmEntryId = karanP5.DsmEntryId, NozzleNumber = 16, FuelType = "SPEED", OpeningReading = 21368.05, ClosingReading = 21442.47, SaleLitres = 74.42, Rate = 120.64, Amount = 8978.03 },
                new NozzleReading { DsmEntryId = karanP5.DsmEntryId, NozzleNumber = 18, FuelType = "MS-I", OpeningReading = 212462.21, ClosingReading = 213512.87, SaleLitres = 1050.66, Rate = 111.53, Amount = 117180.11 },
                // Akshay Pump 6 own readings
                new NozzleReading { DsmEntryId = akshayId, NozzleNumber = 13, FuelType = "HSD", OpeningReading = 20769.61, ClosingReading = 20769.61, SaleLitres = 0, Rate = 98.19, Amount = 0 },
                new NozzleReading { DsmEntryId = akshayId, NozzleNumber = 15, FuelType = "SPEED", OpeningReading = 10715.29, ClosingReading = 10762.22, SaleLitres = 46.93, Rate = 120.64, Amount = 5661.63 },
                new NozzleReading { DsmEntryId = akshayId, NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 127189.24, ClosingReading = 128081.20, SaleLitres = 891.96, Rate = 111.53, Amount = 99480.30 },
                // Stray foreign Pump 5 nozzles injected onto Akshay E828
                new NozzleReading { DsmEntryId = akshayId, NozzleNumber = 14, FuelType = "HSD", OpeningReading = 60486.45, ClosingReading = 60486.50, SaleLitres = 0.05, Rate = 98.19, Amount = 4.91 },
                new NozzleReading { DsmEntryId = akshayId, NozzleNumber = 16, FuelType = "SPEED", OpeningReading = 21368.05, ClosingReading = 21442.47, SaleLitres = 74.42, Rate = 120.64, Amount = 8978.03 },
                new NozzleReading { DsmEntryId = akshayId, NozzleNumber = 18, FuelType = "MS-I", OpeningReading = 212462.21, ClosingReading = 213512.87, SaleLitres = 1050.66, Rate = 111.53, Amount = 117180.11 }
            );
            db.PaymentCollections.Add(new PaymentCollection { DsmEntryId = akshayId, CashDeposit = 104865.39 });
            await db.SaveChangesAsync();
        }

        // 1. Verify Phase 1 runtime fix immediately prevents ₹231,304.98 and "Pump 6 + Pump 2" display
        var dsmService = sp.GetRequiredService<DsmEntryService>();
        var summaryRes = await dsmService.GetShiftEntrySummariesAsync(shiftId);
        Assert.True(summaryRes.Success);
        var akshaySummary = Assert.Single(summaryRes.Data!, s => s.DsmEntryId == akshayId);
        Assert.Equal("Pump 6", akshaySummary.PumpDisplay);
        Assert.Equal(105141.93, akshaySummary.GrossSales, 2);
        Assert.Equal(-276.54, akshaySummary.Difference, 2);

        // 2. Scan reports ForeignNozzleReadingsAttached as Safe Auto-Repair (deleting Pump 5 NRs + clearing stale Pump 2)
        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scanRes = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(scanRes.Success);
        var finding = Assert.Single(scanRes.Data!.Findings, f => f.DsmEntryId == akshayId);
        Assert.Equal(HistoricalIntegrityCategory.ForeignNozzleReadingsAttached, finding.Category);
        Assert.True(finding.IsSafeForAutoRepair);
        Assert.Equal(HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump, finding.ProposedAction);
        Assert.Equal(3, finding.TargetNozzleReadingIdsToDelete.Count);

        // 3. Apply repair -> deletes 3 foreign NRs, clears ConnectedPumpId, creates backup + tombstones + audit log
        var repairRes = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false);
        Assert.True(repairRes.Success);
        Assert.Equal(1, repairRes.Data!.AppliedCount);
        Assert.True(File.Exists(repairRes.Data.BackupFilePath));
        Assert.True(File.Exists(repairRes.Data.AuditLogFilePath));

        using (var verifyDb = sp.GetRequiredService<FuelProDbContext>())
        {
            var repaired = await verifyDb.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmEntryId == akshayId);
            Assert.Null(repaired.ConnectedPumpId);
            Assert.Equal(3, repaired.NozzleReadings.Count);
            Assert.All(repaired.NozzleReadings, nr => Assert.Contains(nr.NozzleNumber, new[] { 13, 15, 17 }));
        }

        // 4. Re-scan shows 0 findings for Akshay
        var rescan = await integrity.ScanHistoricalEntriesAsync();
        Assert.DoesNotContain(rescan.Data!.Findings, f => f.DsmEntryId == akshayId);
    }

    // ─── Test 2: Satish Wagh E829/E830 (Legitimate Pump 1+2 preserved, Foreign Pump 7 removed) ──────────

    [Fact]
    public async Task Test02_SatishWagh_08DecB_PreservesLegitimatePump1And2Slave_RemovesOnlyForeignPump7Nozzles()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int shiftId, primaryId, slaveId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "B", CreatedAt = DateTime.Now };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();
            shiftId = shift.ShiftId;

            var satish = new DsmEntry
            {
                ShiftId = shiftId,
                PumpId = 1,
                ConnectedPumpId = 2,
                ConnectedPumpIdsJson = "[2]",
                DsmName = "SATISH WAGH",
                GrossSales = 196416.47m,
                TotalInDirect = 196413.32m,
                TotalCollection = 196413.32m,
                Mismatch = -3.15m
            };
            db.DsmEntries.Add(satish);
            await db.SaveChangesAsync();
            primaryId = satish.DsmEntryId;

            var satishSlave = new DsmEntry
            {
                ShiftId = shiftId,
                PumpId = 2,
                ReconciledToPumpId = primaryId,
                DsmName = "SATISH WAGH",
                GrossSales = 79508.59m
            };
            db.DsmEntries.Add(satishSlave);
            await db.SaveChangesAsync();
            slaveId = satishSlave.DsmEntryId;

            db.NozzleReadings.AddRange(
                // Pump 1 own
                new NozzleReading { DsmEntryId = primaryId, NozzleNumber = 2, FuelType = "HSD", OpeningReading = 127414.46, ClosingReading = 128315.27, SaleLitres = 900.81, Rate = 98.19, Amount = 88450.53 },
                new NozzleReading { DsmEntryId = primaryId, NozzleNumber = 4, FuelType = "SPEED", OpeningReading = 5570.55, ClosingReading = 5618.47, SaleLitres = 47.92, Rate = 120.64, Amount = 5781.07 },
                new NozzleReading { DsmEntryId = primaryId, NozzleNumber = 6, FuelType = "MS-I", OpeningReading = 46458.75, ClosingReading = 46662.07, SaleLitres = 203.32, Rate = 111.53, Amount = 22676.28 },
                // Foreign Pump 7 injected onto primary
                new NozzleReading { DsmEntryId = primaryId, NozzleNumber = 20, FuelType = "SPEED", OpeningReading = 13042.60, ClosingReading = 13096.85, SaleLitres = 54.25, Rate = 120.64, Amount = 6544.72 },
                new NozzleReading { DsmEntryId = primaryId, NozzleNumber = 22, FuelType = "MS-I", OpeningReading = 156704.55, ClosingReading = 157577.36, SaleLitres = 872.81, Rate = 111.53, Amount = 97344.50 },
                // Slave Pump 2 legitimate readings
                new NozzleReading { DsmEntryId = slaveId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 63631.59, ClosingReading = 64332.71, SaleLitres = 701.12, Rate = 98.19, Amount = 68842.97 },
                new NozzleReading { DsmEntryId = slaveId, NozzleNumber = 3, FuelType = "SPEED", OpeningReading = 2727.68, ClosingReading = 2727.68, SaleLitres = 0, Rate = 120.64, Amount = 0 },
                new NozzleReading { DsmEntryId = slaveId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 14617.54, ClosingReading = 14713.17, SaleLitres = 95.63, Rate = 111.53, Amount = 10665.62 }
            );
            db.PaymentCollections.Add(new PaymentCollection { DsmEntryId = primaryId, CashDeposit = 196413.32 });
            await db.SaveChangesAsync();
        }

        // 1. Runtime View Shift Entries preserves Pump 1 + Pump 2 = ₹196,416.47 (excludes Pump 7 ₹103,889.22)
        var dsmService = sp.GetRequiredService<DsmEntryService>();
        var sumRes = await dsmService.GetShiftEntrySummariesAsync(shiftId);
        var row = Assert.Single(sumRes.Data!, s => s.DsmEntryId == primaryId);
        Assert.Equal("Pump 1 + Pump 2", row.PumpDisplay);
        Assert.Equal(196416.47, row.GrossSales, 2);

        // 2. Repair removes ONLY Pump 7 (20, 22), preserving ConnectedPump=[2] and slave E830
        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        var finding = Assert.Single(scan.Data!.Findings, f => f.DsmEntryId == primaryId && f.Category == HistoricalIntegrityCategory.ForeignNozzleReadingsAttached);
        Assert.True(finding.IsSafeForAutoRepair);
        Assert.Equal(HistoricalRepairAction.DeleteForeignNozzleReadings, finding.ProposedAction);
        Assert.Equal(2, finding.TargetNozzleReadingIdsToDelete.Count);

        var repair = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false);
        Assert.True(repair.Success);

        using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
        var repaired = await verifyDb.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmEntryId == primaryId);
        Assert.Equal(2, repaired.ConnectedPumpId);
        Assert.Equal(3, repaired.NozzleReadings.Count);
        Assert.NotNull(await verifyDb.DsmEntries.FindAsync(slaveId));
    }

    // ─── Test 3, 4, 5: Nirjala (E729/E749), Raju (E715/E723/E750), Satish (E727) ─────────────────────────

    [Fact]
    public async Task Test03_NirjalaRajuAndSatish01Dec_SafeMetadataCleared_AmbiguousCrossShiftAndDuplicateSlavesAndWrongOwnReadingsBlocked()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int nirjalaPrimaryId, nirjalaCrossSlaveId, rajuAId, rajuBPrimaryId, rajuBDupSlaveId, satishBId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var s124 = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "B" };
            var s126 = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A" };
            var s127 = new Shift { ShiftDate = new DateTime(2026, 12, 2), ShiftType = "A" };
            db.Shifts.AddRange(s124, s126, s127);
            await db.SaveChangesAsync();

            // 01-Dec A: Rugved Pump 1+2 and Raju Pump 8 with stale Conn=2
            var rugved126 = new DsmEntry { ShiftId = s126.ShiftId, PumpId = 1, ConnectedPumpId = 2, DsmName = "RUGVED BHISE", GrossSales = 169118.75m };
            var raju126 = new DsmEntry { ShiftId = s126.ShiftId, PumpId = 8, ConnectedPumpId = 2, DsmName = "RAJU TAILKOTE", GrossSales = 54398.31m };
            // 01-Dec B: Satish Pump 3 wrong NRs + Raju Pump 4 with duplicate/unconfigured slave
            var satish124 = new DsmEntry { ShiftId = s124.ShiftId, PumpId = 3, DsmName = "SATISH WAGH", GrossSales = 79527.80m, TotalInDirect = 79528.46m, TotalCollection = 79528.46m, Mismatch = 0.66m };
            var raju124 = new DsmEntry { ShiftId = s124.ShiftId, PumpId = 4, DsmName = "RAJU TAILKOTE", GrossSales = 37493.17m, TotalInDirect = 37493.29m, TotalCollection = 37493.29m };
            // 02-Dec A: Nirjala Pump 5 stale Conn=2 + Suvarna Pump 3 + Rugved Pump 1+2
            var nirjala127 = new DsmEntry { ShiftId = s127.ShiftId, PumpId = 5, ConnectedPumpId = 2, DsmName = "NIRJALA GAVADE", GrossSales = 115267.50m, TotalInDirect = 115268.11m, TotalCollection = 115268.11m };
            var suvarna127 = new DsmEntry { ShiftId = s127.ShiftId, PumpId = 3, DsmName = "SUVARNA SHELKE", GrossSales = 164181.48m };
            var rugved127 = new DsmEntry { ShiftId = s127.ShiftId, PumpId = 1, ConnectedPumpId = 2, DsmName = "RUGVED BHISE", GrossSales = 245737.07m };
            db.DsmEntries.AddRange(rugved126, raju126, satish124, raju124, nirjala127, suvarna127, rugved127);
            await db.SaveChangesAsync();

            var rugved126Slave = new DsmEntry { ShiftId = s126.ShiftId, PumpId = 2, ReconciledToPumpId = rugved126.DsmEntryId, DsmName = "RUGVED BHISE", GrossSales = 53730.59m };
            var rugved127Slave = new DsmEntry { ShiftId = s127.ShiftId, PumpId = 2, ReconciledToPumpId = rugved127.DsmEntryId, DsmName = "RUGVED BHISE", GrossSales = 82514.34m };
            var nirjala127CrossSlave = new DsmEntry { ShiftId = s127.ShiftId, PumpId = 2, ReconciledToPumpId = rugved126.DsmEntryId, DsmName = "NIRJALA GAVADE", GrossSales = 53730.59m };
            var raju124DupSlave = new DsmEntry { ShiftId = s124.ShiftId, PumpId = 2, ReconciledToPumpId = raju124.DsmEntryId, DsmName = "RAJU TAILKOTE", GrossSales = 82514.34m };
            db.DsmEntries.AddRange(rugved126Slave, rugved127Slave, nirjala127CrossSlave, raju124DupSlave);
            await db.SaveChangesAsync();

            db.NozzleReadings.AddRange(
                // Raju 01-Dec A Pump 8
                new NozzleReading { DsmEntryId = raju126.DsmEntryId, NozzleNumber = 19, FuelType = "SPEED", OpeningReading = 5951.22, ClosingReading = 5990.47, Rate = 120.64, Amount = 4735.12 },
                new NozzleReading { DsmEntryId = raju126.DsmEntryId, NozzleNumber = 21, FuelType = "MS-I", OpeningReading = 70647.87, ClosingReading = 71093.16, Rate = 111.53, Amount = 49663.19 },
                // Rugved 01-Dec A Pump 2 slave
                new NozzleReading { DsmEntryId = rugved126Slave.DsmEntryId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 53726.84, ClosingReading = 54056.05, Rate = 98.19, Amount = 32325.13 },
                // Nirjala 02-Dec A Pump 5
                new NozzleReading { DsmEntryId = nirjala127.DsmEntryId, NozzleNumber = 14, FuelType = "HSD", OpeningReading = 59891.57, ClosingReading = 59928.03, Rate = 98.19, Amount = 3580.01 },
                new NozzleReading { DsmEntryId = nirjala127.DsmEntryId, NozzleNumber = 16, FuelType = "SPEED", OpeningReading = 20351.83, ClosingReading = 20729.05, Rate = 120.64, Amount = 45507.82 },
                new NozzleReading { DsmEntryId = nirjala127.DsmEntryId, NozzleNumber = 18, FuelType = "MS-I", OpeningReading = 203665.20, ClosingReading = 204258.58, Rate = 111.53, Amount = 66179.67 },
                // Suvarna 02-Dec A Pump 3 (exact readings also on Satish 01-Dec B)
                new NozzleReading { DsmEntryId = suvarna127.DsmEntryId, NozzleNumber = 8, FuelType = "HSD", OpeningReading = 239908.00, ClosingReading = 240919.80, Rate = 98.19, Amount = 99348.64 },
                new NozzleReading { DsmEntryId = suvarna127.DsmEntryId, NozzleNumber = 10, FuelType = "SPEED", OpeningReading = 14568.81, ClosingReading = 14794.00, Rate = 120.64, Amount = 27166.92 },
                new NozzleReading { DsmEntryId = suvarna127.DsmEntryId, NozzleNumber = 12, FuelType = "MS-I", OpeningReading = 141656.32, ClosingReading = 141994.04, Rate = 111.53, Amount = 37665.92 },
                // Satish 01-Dec B Pump 3 (matching Suvarna 02-Dec A!)
                new NozzleReading { DsmEntryId = satish124.DsmEntryId, NozzleNumber = 8, FuelType = "HSD", OpeningReading = 239908.00, ClosingReading = 240919.80, Rate = 98.19, Amount = 99348.64 },
                new NozzleReading { DsmEntryId = satish124.DsmEntryId, NozzleNumber = 10, FuelType = "SPEED", OpeningReading = 14568.81, ClosingReading = 14794.00, Rate = 120.64, Amount = 27166.92 },
                new NozzleReading { DsmEntryId = satish124.DsmEntryId, NozzleNumber = 12, FuelType = "MS-I", OpeningReading = 141656.32, ClosingReading = 141994.04, Rate = 111.53, Amount = 37665.92 },
                // Raju 01-Dec B Pump 4
                new NozzleReading { DsmEntryId = raju124.DsmEntryId, NozzleNumber = 7, FuelType = "HSD", OpeningReading = 132775.47, ClosingReading = 132785.65, Rate = 98.19, Amount = 999.57 },
                new NozzleReading { DsmEntryId = raju124.DsmEntryId, NozzleNumber = 9, FuelType = "SPEED", OpeningReading = 8050.80, ClosingReading = 8113.10, Rate = 120.64, Amount = 7515.87 },
                new NozzleReading { DsmEntryId = raju124.DsmEntryId, NozzleNumber = 11, FuelType = "MS-I", OpeningReading = 47226.44, ClosingReading = 47486.26, Rate = 111.53, Amount = 28977.73 },
                // Rugved 02-Dec A Pump 2 & duplicate Raju 01-Dec B slave E750
                new NozzleReading { DsmEntryId = rugved127Slave.DsmEntryId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 54056.05, ClosingReading = 54727.77, Rate = 98.19, Amount = 65956.19 },
                new NozzleReading { DsmEntryId = rugved127Slave.DsmEntryId, NozzleNumber = 3, FuelType = "SPEED", OpeningReading = 2232.57, ClosingReading = 2323.70, Rate = 120.64, Amount = 10993.92 },
                new NozzleReading { DsmEntryId = rugved127Slave.DsmEntryId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 12433.00, ClosingReading = 12482.89, Rate = 111.53, Amount = 5564.23 },
                new NozzleReading { DsmEntryId = raju124DupSlave.DsmEntryId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 54056.05, ClosingReading = 54727.77, Rate = 98.19, Amount = 65956.19 },
                new NozzleReading { DsmEntryId = raju124DupSlave.DsmEntryId, NozzleNumber = 3, FuelType = "SPEED", OpeningReading = 2232.57, ClosingReading = 2323.70, Rate = 120.64, Amount = 10993.92 },
                new NozzleReading { DsmEntryId = raju124DupSlave.DsmEntryId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 12433.00, ClosingReading = 12482.89, Rate = 111.53, Amount = 5564.23 }
            );
            db.PaymentCollections.AddRange(
                new PaymentCollection { DsmEntryId = satish124.DsmEntryId, CashDeposit = 79528.46 },
                new PaymentCollection { DsmEntryId = raju124.DsmEntryId, CashDeposit = 37493.29 },
                new PaymentCollection { DsmEntryId = nirjala127.DsmEntryId, CashDeposit = 115268.11 }
            );
            await db.SaveChangesAsync();

            nirjalaPrimaryId = nirjala127.DsmEntryId;
            nirjalaCrossSlaveId = nirjala127CrossSlave.DsmEntryId;
            rajuAId = raju126.DsmEntryId;
            rajuBPrimaryId = raju124.DsmEntryId;
            rajuBDupSlaveId = raju124DupSlave.DsmEntryId;
            satishBId = satish124.DsmEntryId;
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(scan.Success);
        var findings = scan.Data!.Findings;

        // Safe stale ConnectedPumpId=2 clear on E715 (Raju 01-Dec A) and E729 (Nirjala 02-Dec A)
        var rajuAFinding = Assert.Single(findings, f => f.DsmEntryId == rajuAId && f.Category == HistoricalIntegrityCategory.StaleConnectedPumpMetadata);
        Assert.True(rajuAFinding.IsSafeForAutoRepair);
        var nirjalaFinding = Assert.Single(findings, f => f.DsmEntryId == nirjalaPrimaryId && f.Category == HistoricalIntegrityCategory.StaleConnectedPumpMetadata);
        Assert.True(nirjalaFinding.IsSafeForAutoRepair);

        // Manual Review ONLY for E749 (Nirjala cross-shift slave), E750 (Raju duplicate slave), E727 (Satish wrong readings)
        var nirjalaCrossFinding = Assert.Single(findings, f => f.DsmEntryId == nirjalaCrossSlaveId && f.Category == HistoricalIntegrityCategory.MismatchedOrDuplicateSlaveLink);
        Assert.True(nirjalaCrossFinding.IsManualReviewOnly);
        Assert.False(nirjalaCrossFinding.IsSafeForAutoRepair);

        var rajuDupSlaveFinding = Assert.Single(findings, f => f.DsmEntryId == rajuBDupSlaveId && f.Category == HistoricalIntegrityCategory.MismatchedOrDuplicateSlaveLink);
        Assert.True(rajuDupSlaveFinding.IsManualReviewOnly);
        Assert.False(rajuDupSlaveFinding.IsSafeForAutoRepair);

        var satishWrongNrFinding = Assert.Single(findings, f => f.DsmEntryId == satishBId && f.Category == HistoricalIntegrityCategory.SummaryVsStoredHeaderDiscrepancy);
        Assert.True(satishWrongNrFinding.IsManualReviewOnly);
        Assert.Null(satishWrongNrFinding.ExpectedSummaryGrossSales);

        // Attempted apply with Ambiguous items blocks them while applying only Safe ones
        var attempt = await integrity.ApplyRepairsAsync(
            new[] { rajuAFinding, nirjalaFinding, nirjalaCrossFinding, rajuDupSlaveFinding, satishWrongNrFinding },
            dryRun: false);
        Assert.True(attempt.Success);
        Assert.Equal(2, attempt.Data!.AppliedCount);
        Assert.Equal(3, attempt.Data.BlockedAmbiguousCount);
    }

    // ─── Test 6 & 7: Duplicate Nozzle Rows + Self-Referencing Slaves (E701/E705) ─────────────────────────

    [Fact]
    public async Task Test04_DuplicateNozzlesAndSelfReferencingSlaves_IdenticalAutoRepaired_AmbiguousBlocked()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int dupIdenticalId, dupDiffId, selfSafePrimaryId, selfSafeSlaveId, selfAmbiguousSlaveId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shift = new Shift { ShiftDate = new DateTime(2026, 11, 30), ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var eDupIdent = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 8, DsmName = "DUP IDENTICAL", GrossSales = 1000m };
            var eDupDiff = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 7, DsmName = "DUP DIFF", GrossSales = 1000m };
            var ePrimary = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 1, ConnectedPumpId = 2, ConnectedPumpIdsJson = "[2]", DsmName = "RUGVED BHISE", GrossSales = 3000m };
            var eSelfSlave = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 2, DsmName = "RUGVED BHISE", GrossSales = 1000m };
            var eSelfAmbig = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 4, DsmName = "UNKNOWN DSM", GrossSales = 500m };
            db.DsmEntries.AddRange(eDupIdent, eDupDiff, ePrimary, eSelfSlave, eSelfAmbig);
            await db.SaveChangesAsync();

            eSelfSlave.ReconciledToPumpId = eSelfSlave.DsmEntryId;
            eSelfAmbig.ReconciledToPumpId = eSelfAmbig.DsmEntryId;
            db.NozzleReadings.AddRange(
                // Exact duplicate nozzle 19
                new NozzleReading { DsmEntryId = eDupIdent.DsmEntryId, NozzleNumber = 19, FuelType = "SPEED", OpeningReading = 100, ClosingReading = 110, Rate = 100, Amount = 1000 },
                new NozzleReading { DsmEntryId = eDupIdent.DsmEntryId, NozzleNumber = 19, FuelType = "SPEED", OpeningReading = 100, ClosingReading = 110, Rate = 100, Amount = 1000 },
                // Differing duplicate nozzle 20
                new NozzleReading { DsmEntryId = eDupDiff.DsmEntryId, NozzleNumber = 20, FuelType = "SPEED", OpeningReading = 100, ClosingReading = 110, Rate = 100, Amount = 1000 },
                new NozzleReading { DsmEntryId = eDupDiff.DsmEntryId, NozzleNumber = 20, FuelType = "SPEED", OpeningReading = 100, ClosingReading = 120, Rate = 100, Amount = 2000 },
                // Primary + self-ref slave matching GrossSales = 2000 + 1000 = 3000
                new NozzleReading { DsmEntryId = ePrimary.DsmEntryId, NozzleNumber = 2, FuelType = "HSD", OpeningReading = 10, ClosingReading = 30, Rate = 100, Amount = 2000 },
                new NozzleReading { DsmEntryId = eSelfSlave.DsmEntryId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 10, ClosingReading = 20, Rate = 100, Amount = 1000 }
            );
            await db.SaveChangesAsync();

            dupIdenticalId = eDupIdent.DsmEntryId;
            dupDiffId = eDupDiff.DsmEntryId;
            selfSafePrimaryId = ePrimary.DsmEntryId;
            selfSafeSlaveId = eSelfSlave.DsmEntryId;
            selfAmbiguousSlaveId = eSelfAmbig.DsmEntryId;
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(scan.Success);

        var identFinding = Assert.Single(scan.Data!.Findings, f => f.DsmEntryId == dupIdenticalId && f.Category == HistoricalIntegrityCategory.DuplicateNozzleRowsInEntry);
        Assert.True(identFinding.IsSafeForAutoRepair);

        var diffFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == dupDiffId && f.Category == HistoricalIntegrityCategory.DuplicateNozzleRowsInEntry);
        Assert.True(diffFinding.IsManualReviewOnly);

        var selfSafeFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == selfSafeSlaveId && f.Category == HistoricalIntegrityCategory.SelfReferencingSlave);
        Assert.True(selfSafeFinding.IsSafeForAutoRepair);
        Assert.Equal(selfSafePrimaryId, selfSafeFinding.ProposedReconciledToPumpId);

        var selfAmbigFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == selfAmbiguousSlaveId && f.Category == HistoricalIntegrityCategory.SelfReferencingSlave);
        Assert.True(selfAmbigFinding.IsManualReviewOnly);

        var repair = await integrity.ApplyRepairsAsync(new[] { identFinding, selfSafeFinding }, dryRun: false);
        Assert.True(repair.Success);
        Assert.Equal(2, repair.Data!.AppliedCount);

        using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
        Assert.Single(verifyDb.NozzleReadings.Where(n => n.DsmEntryId == dupIdenticalId));
        var relinked = await verifyDb.DsmEntries.FindAsync(selfSafeSlaveId);
        Assert.Equal(selfSafePrimaryId, relinked!.ReconciledToPumpId);
    }

    // ─── Test 8 & 9: Safeguards A & C + Genuine Multi-Pump Preservation ──────────────────────────────────

    [Fact]
    public async Task Test05_SafeguardsAandC_PreserveGenuineMultiPump_BlockMissingSlaveAndZeroGrossHeaderRecalc()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int genuineId, missingSlaveId, zeroHeaderId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shift = new Shift { ShiftDate = new DateTime(2026, 11, 13), ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            // 1. Genuine Pump 1 + Pump 2 entry with slave -> 0 findings
            var eGenuine = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 1, ConnectedPumpId = 2, ConnectedPumpIdsJson = "[2]", DsmName = "GENUINE DSM", GrossSales = 3000m, TotalCollection = 3000m };
            // 2. E480-style: ConnectedPumpIdsJson="[2]", missing slave, GrossSales > own nozzles -> Safeguard A Manual Review
            var eMissingSlave = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 3, ConnectedPumpId = 4, ConnectedPumpIdsJson = "[4]", DsmName = "S GADHAVE", GrossSales = 197150.65m, TotalCollection = 196947.69m };
            // 3. Safeguard C: Zero GrossSales + Zero TotalCollection + no confirming audit -> Manual Review
            var eZeroGross = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 5, DsmName = "LEGACY ZERO", GrossSales = 0m, TotalCollection = 0m };
            db.DsmEntries.AddRange(eGenuine, eMissingSlave, eZeroGross);
            await db.SaveChangesAsync();

            var eGenuineSlave = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 2, ReconciledToPumpId = eGenuine.DsmEntryId, DsmName = "GENUINE DSM", GrossSales = 1000m };
            db.DsmEntries.Add(eGenuineSlave);
            await db.SaveChangesAsync();

            db.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = eGenuine.DsmEntryId, NozzleNumber = 2, FuelType = "HSD", OpeningReading = 0, ClosingReading = 20, Rate = 100, Amount = 2000 },
                new NozzleReading { DsmEntryId = eGenuineSlave.DsmEntryId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 0, ClosingReading = 10, Rate = 100, Amount = 1000 },
                new NozzleReading { DsmEntryId = eMissingSlave.DsmEntryId, NozzleNumber = 8, FuelType = "HSD", OpeningReading = 0, ClosingReading = 1432.63, Rate = 100, Amount = 143263.49 },
                new NozzleReading { DsmEntryId = eZeroGross.DsmEntryId, NozzleNumber = 14, FuelType = "HSD", OpeningReading = 0, ClosingReading = 100, Rate = 100, Amount = 10000 }
            );
            db.PaymentCollections.Add(new PaymentCollection { DsmEntryId = eGenuine.DsmEntryId, CashDeposit = 3000 });
            await db.SaveChangesAsync();

            genuineId = eGenuine.DsmEntryId;
            missingSlaveId = eMissingSlave.DsmEntryId;
            zeroHeaderId = eZeroGross.DsmEntryId;
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(scan.Success);

        // Genuine multi-pump entry has ZERO findings
        Assert.DoesNotContain(scan.Data!.Findings, f => f.DsmEntryId == genuineId);

        // E480-style missing slave stays Manual Review Only (never clears ConnectedPumpId!)
        var missingSlaveFindings = scan.Data.Findings.Where(f => f.DsmEntryId == missingSlaveId).ToList();
        Assert.NotEmpty(missingSlaveFindings);
        Assert.All(missingSlaveFindings, f => Assert.True(f.IsManualReviewOnly));

        // Zero GrossSales header with zero TotalCollection stays Manual Review Only (Safeguard C)
        var zeroFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == zeroHeaderId && f.Category == HistoricalIntegrityCategory.ZeroGrossSalesHeaderWithChildReadings);
        Assert.True(zeroFinding.IsManualReviewOnly);
        Assert.False(zeroFinding.IsSafeForAutoRepair);
    }

    // ─── Test 10: Backup, Rollback, Audit Log & Idempotency ──────────────────────────────────────────────

    [Fact]
    public async Task Test06_DryRun_RollbackOnFailure_Backup_AuditLog_AndIdempotency()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int entryId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var e = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 6, ConnectedPumpId = 2, DsmName = "IDEMPOTENT USER", GrossSales = 1000m, TotalCollection = 1000m };
            db.DsmEntries.Add(e);
            await db.SaveChangesAsync();
            entryId = e.DsmEntryId;
            db.NozzleReadings.Add(new NozzleReading { DsmEntryId = entryId, NozzleNumber = 13, FuelType = "HSD", OpeningReading = 0, ClosingReading = 10, Rate = 100, Amount = 1000 });
            await db.SaveChangesAsync();
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        var finding = Assert.Single(scan.Data!.Findings, f => f.DsmEntryId == entryId);
        Assert.True(finding.IsSafeForAutoRepair);

        // 1. Dry-run preview must NOT modify DB or create backup
        var dryRes = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: true);
        Assert.True(dryRes.Success);
        Assert.True(dryRes.Data!.IsDryRun);
        Assert.Equal(0, dryRes.Data.AppliedCount);
        Assert.Null(dryRes.Data.BackupFilePath);
        using (var dbCheck1 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.Equal(2, (await dbCheck1.DsmEntries.FindAsync(entryId))!.ConnectedPumpId);
        }

        // 2. Simulated failure before commit rolls back cleanly
        var failRes = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false, simulateFailureBeforeCommit: true);
        Assert.False(failRes.Success);
        using (var dbCheck2 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.Equal(2, (await dbCheck2.DsmEntries.FindAsync(entryId))!.ConnectedPumpId);
        }

        // 3. Real commit creates backup + audit log
        var applyRes = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false);
        Assert.True(applyRes.Success);
        Assert.Equal(1, applyRes.Data!.AppliedCount);
        Assert.True(File.Exists(applyRes.Data.BackupFilePath));
        Assert.True(File.Exists(applyRes.Data.AuditLogFilePath));

        // 4. Re-applying exact same finding is idempotent (AppliedCount=0, SkippedOrAlreadyRepairedCount=1)
        var secondApply = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false);
        Assert.True(secondApply.Success);
        Assert.Equal(0, secondApply.Data!.AppliedCount);
        Assert.Equal(1, secondApply.Data.SkippedOrAlreadyRepairedCount);
    }

    // ─── Test 11: Three-Computer Propagation + Old-Client Reconnect + Startup Healer Protection ───────────

    [Fact]
    public async Task Test07_ThreeComputerPropagation_OlderClientReconnect_AndStartupHealer_PreventResurrectionAndAgreeOnSummaries()
    {
        var server = new InMemoryRepairSyncServer();

        var dbPathA = CreateTempDbPath("pcA.db");
        var dbPathB = CreateTempDbPath("pcB.db");
        var dbPathC = CreateTempDbPath("pcC.db");

        var settingsA = CreateSyncSettings("PC-A");
        var settingsB = CreateSyncSettings("PC-B");
        var settingsC = CreateSyncSettings("PC-C");

        using var spA = BuildServices(dbPathA, server.CreateHandler(), settingsA);
        using var spB = BuildServices(dbPathB, server.CreateHandler(), settingsB);
        using var spC = BuildServices(dbPathC, server.CreateHandler(), settingsC);

        int entryIdA;
        string entryGuid;
        string foreignNrGuid;
        using (var dbA = spA.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(dbA, "RASHTRA-74A837", "PC-A");
            var shiftA = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "A", CreatedAt = DateTime.Now };
            dbA.Shifts.Add(shiftA);
            await dbA.SaveChangesAsync();

            var entryA = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                PumpId = 6,
                ConnectedPumpId = 2,
                DsmName = "AKSHAY BHISHE",
                GrossSales = 105141.93m,
                TotalInDirect = 104865.39m,
                TotalCollection = 104865.39m,
                Mismatch = -276.54m,
                CreatedAt = new DateTime(2026, 12, 8, 20, 0, 0),
                UpdatedAt = new DateTime(2026, 12, 8, 20, 5, 0)
            };
            var karanA = new DsmEntry { ShiftId = shiftA.ShiftId, PumpId = 5, DsmName = "KARAN KAMBLE", GrossSales = 126158.14m };
            dbA.DsmEntries.AddRange(entryA, karanA);
            await dbA.SaveChangesAsync();
            entryIdA = entryA.DsmEntryId;

            var ownNr = new NozzleReading { DsmEntryId = entryIdA, NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 127189.24, ClosingReading = 128081.20, SaleLitres = 891.96, Rate = 111.53, Amount = 105141.93 };
            var foreignNr = new NozzleReading { DsmEntryId = entryIdA, NozzleNumber = 18, FuelType = "MS-I", OpeningReading = 212462.21, ClosingReading = 213512.87, SaleLitres = 1050.66, Rate = 111.53, Amount = 117180.11 };
            var karanNr = new NozzleReading { DsmEntryId = karanA.DsmEntryId, NozzleNumber = 18, FuelType = "MS-I", OpeningReading = 212462.21, ClosingReading = 213512.87, SaleLitres = 1050.66, Rate = 111.53, Amount = 117180.11 };
            dbA.NozzleReadings.AddRange(ownNr, foreignNr, karanNr);
            dbA.PaymentCollections.Add(new PaymentCollection { DsmEntryId = entryIdA, CashDeposit = 104865.39 });
            await dbA.SaveChangesAsync();

            var engA = spA.GetRequiredService<SyncEngine>();
            server.UtcNow = DateTime.UtcNow.AddMinutes(-10);
            await InvokePerformPushAsync(engA, settingsA);

            entryGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == entryIdA)).RemoteGuid;
            foreignNrGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "NozzleReadings" && m.LocalId == foreignNr.NozzleReadingId)).RemoteGuid;
        }

        // Seed B and C layouts; pull initially while un-repaired to replicate PCs B & C receiving stale ConnectedPumpId
        using (var dbB = spB.GetRequiredService<FuelProDbContext>()) SeedShreeMahakaleshwarPumpLayout(dbB, "RASHTRA-74A837", "PC-B");
        using (var dbC = spC.GetRequiredService<FuelProDbContext>()) SeedShreeMahakaleshwarPumpLayout(dbC, "RASHTRA-74A837", "PC-C");

        var engineA = spA.GetRequiredService<SyncEngine>();
        var engineB = spB.GetRequiredService<SyncEngine>();
        var engineC = spC.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        // Notice Phase 1 already blocked foreignNr (Pump 5) during pull on B and C!
        using (var dbB = spB.GetRequiredService<FuelProDbContext>())
        {
            var eb = await dbB.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.PumpId == 6);
            Assert.Single(eb.NozzleReadings); // Only Pump 6 N17, NEVER Pump 5 N18!
        }

        // Now PC-A runs Historical Repair Utility -> deletes foreign Pump 5 NR + clears ConnectedPumpId=2 -> NULL
        var integrityA = spA.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scanA = await integrityA.ScanHistoricalEntriesAsync();
        var akshayFindingA = Assert.Single(scanA.Data!.Findings, f => f.DsmEntryId == entryIdA);
        var repairA = await integrityA.ApplyRepairsAsync(new[] { akshayFindingA }, dryRun: false);
        Assert.True(repairA.Success);

        // Add an older-style approval audit on PC-A referencing Nozzle 18 and invoke startup healer:
        // Safeguard D must prevent startup healer from reverting repaired entry or resurrecting foreign nozzle!
        using (var dbA = spA.GetRequiredService<FuelProDbContext>())
        {
            dbA.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = Guid.NewGuid(),
                ApprovedBy = "LegacyOldClient",
                ApprovedAt = DateTime.UtcNow.AddDays(-1),
                OriginalDataJson = "{\"Readings\":[{\"NozzleId\":17,\"OpeningReading\":127189.24,\"ClosingReading\":128081.20,\"Rate\":111.53}]}",
                ApprovedDataJson = $"{{\"DsmEntryId\":{entryIdA},\"DsmEntrySyncGuid\":\"{entryGuid}\",\"Readings\":[{{\"NozzleId\":17,\"OpeningReading\":127189.24,\"ClosingReading\":128081.20,\"Rate\":111.53}},{{\"NozzleId\":18,\"OpeningReading\":212462.21,\"ClosingReading\":213512.87,\"Rate\":111.53}}]}}"
            });
            await dbA.SaveChangesAsync();

            var healer = new RecalculationMigrationService(dbA, new DsmCalculationService());
            await InvokeHealCorruptedNozzleReadingsAsync(healer);
            var stillCleanA = await dbA.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmEntryId == entryIdA);
            Assert.Null(stillCleanA.ConnectedPumpId);
            Assert.Single(stillCleanA.NozzleReadings);
        }

        // PC-A pushes DELETE tombstone + UPDATED DsmEntry; then older client re-pushes deleted foreign GUID AND raw integer DsmEntryId
        server.UtcNow = DateTime.UtcNow;
        await InvokePerformPushAsync(engineA, settingsA);
        Assert.False(server.ContainsRecord("NozzleReadings", foreignNrGuid));

        // Simulate older client re-pushing stale deleted GUID + stale integer-FK NozzleReading
        server.InjectOldClientRow("NozzleReadings", new Dictionary<string, object?>
        {
            ["SyncGuid"] = foreignNrGuid,
            ["station_id"] = "RASHTRA-74A837",
            ["DsmEntryId"] = entryGuid,
            ["NozzleNumber"] = 18,
            ["FuelType"] = "MS-I",
            ["OpeningReading"] = 212462.21,
            ["ClosingReading"] = 213512.87,
            ["SaleLitres"] = 1050.66,
            ["Rate"] = 111.53,
            ["Amount"] = 117180.11,
            ["updated_at"] = DateTime.UtcNow.ToString("o")
        });
        server.InjectOldClientRow("NozzleReadings", new Dictionary<string, object?>
        {
            ["SyncGuid"] = Guid.NewGuid().ToString(),
            ["station_id"] = "RASHTRA-74A837",
            ["DsmEntryId"] = 1, // legacy raw integer FK!
            ["NozzleNumber"] = 18,
            ["FuelType"] = "MS-I",
            ["OpeningReading"] = 212462.21,
            ["ClosingReading"] = 213512.87,
            ["SaleLitres"] = 1050.66,
            ["Rate"] = 111.53,
            ["Amount"] = 117180.11,
            ["updated_at"] = DateTime.UtcNow.ToString("o")
        });

        // Re-pull on A, B, and C: none of the three PCs may resurrect the foreign nozzle or restore stale ConnectedPumpId
        await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        foreach (var (nodeName, spNode) in new[] { ("PC-A", spA), ("PC-B", spB), ("PC-C", spC) })
        {
            using var dbNode = spNode.GetRequiredService<FuelProDbContext>();
            var akshayNode = await dbNode.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.PumpId == 6);
            Assert.True(akshayNode.ConnectedPumpId == null, $"{nodeName} still has ConnectedPumpId={akshayNode.ConnectedPumpId}, UpdatedAt={akshayNode.UpdatedAt:o}");
            Assert.Single(akshayNode.NozzleReadings);
            Assert.Equal(17, akshayNode.NozzleReadings.Single().NozzleNumber);

            var sumNode = await spNode.GetRequiredService<DsmEntryService>().GetShiftEntrySummariesAsync(akshayNode.ShiftId);
            var sumRow = Assert.Single(sumNode.Data!, s => s.DsmEntryId == akshayNode.DsmEntryId);
            Assert.Equal("Pump 6", sumRow.PumpDisplay);
            Assert.Equal(105141.93, sumRow.GrossSales, 2);
        }
    }

    // ─── Test 12: Whole-Snapshot Dry-Run Verification (Read-Only on Disposable Temp Copy) ────────────────

    [Fact]
    public async Task Test08_WholeSnapshotDryRun_TempCopyOfForensicDb_MatchesAuditedCountsWithoutMutatingSource()
    {
        const string sourceSnapshot = @"C:\Users\jadha\.gemini\antigravity\brain\b36aa42b-ba8f-4696-ad06-583792e8e688\scratch\forensic_fuelPro.db";
        if (!File.Exists(sourceSnapshot))
            return; // Skip gracefully if forensic snapshot is not present on another test host

        string hashBefore = ComputeSha256(sourceSnapshot);
        var tempCopy = CreateTempDbPath("forensic_ro_copy.db");
        File.Copy(sourceSnapshot, tempCopy, overwrite: true);

        using var sp = BuildServices(tempCopy);
        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();

        Assert.True(scan.Success, scan.Error);
        var data = scan.Data!;
        Assert.Equal(102, data.TotalShiftsScanned);
        Assert.Equal(697, data.TotalEntriesScanned);

        // Verify key audited historical counts & classifications
        Assert.Equal(2, data.CountsByCategory[HistoricalIntegrityCategory.ForeignNozzleReadingsAttached]); // E828 & E829
        Assert.Equal(6, data.CountsByCategory[HistoricalIntegrityCategory.DuplicateNozzleRowsInEntry]);
        Assert.Equal(2, data.CountsByCategory[HistoricalIntegrityCategory.SelfReferencingSlave]);

        // E828 & E829 Safe; E729 & E715 Safe; E749, E750 & E727 Manual Review Only
        Assert.True(Assert.Single(data.Findings, f => f.DsmEntryId == 828 && f.Category == HistoricalIntegrityCategory.ForeignNozzleReadingsAttached).IsSafeForAutoRepair);
        Assert.True(Assert.Single(data.Findings, f => f.DsmEntryId == 829 && f.Category == HistoricalIntegrityCategory.ForeignNozzleReadingsAttached).IsSafeForAutoRepair);
        Assert.True(Assert.Single(data.Findings, f => f.DsmEntryId == 715 && f.Category == HistoricalIntegrityCategory.StaleConnectedPumpMetadata).IsSafeForAutoRepair);
        Assert.True(Assert.Single(data.Findings, f => f.DsmEntryId == 729 && f.Category == HistoricalIntegrityCategory.StaleConnectedPumpMetadata).IsSafeForAutoRepair);
        Assert.True(Assert.Single(data.Findings, f => f.DsmEntryId == 749 && f.Category == HistoricalIntegrityCategory.MismatchedOrDuplicateSlaveLink).IsManualReviewOnly);
        Assert.True(Assert.Single(data.Findings, f => f.DsmEntryId == 750 && f.Category == HistoricalIntegrityCategory.MismatchedOrDuplicateSlaveLink).IsManualReviewOnly);
        Assert.True(Assert.Single(data.Findings, f => f.DsmEntryId == 727 && f.Category == HistoricalIntegrityCategory.SummaryVsStoredHeaderDiscrepancy).IsManualReviewOnly);

        string hashAfter = ComputeSha256(sourceSnapshot);
        Assert.Equal(hashBefore, hashAfter);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class InMemoryRepairSyncServer
    {
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        public DateTime UtcNow { get; set; } = DateTime.UtcNow;

        public void InjectOldClientRow(string table, Dictionary<string, object?> row)
        {
            var dict = _tables.GetOrAdd(table, _ => new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase));
            var obj = JObject.FromObject(row);
            dict[row["SyncGuid"]!.ToString()!] = obj;
        }

        public bool ContainsRecord(string table, string guid)
            => _tables.TryGetValue(table, out var dict) && dict.ContainsKey(guid);

        public HttpMessageHandler CreateHandler() => new HandlerImpl(this);

        private sealed class HandlerImpl : HttpMessageHandler
        {
            private readonly InMemoryRepairSyncServer _server;
            public HandlerImpl(InMemoryRepairSyncServer server) => _server = server;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                return _server.Handle(request, body);
            }
        }

        private HttpResponseMessage Handle(HttpRequestMessage req, string? body)
        {
            var path = (req.RequestUri?.AbsolutePath ?? "").TrimStart('/');
            if (path.StartsWith("rest/v1/", StringComparison.OrdinalIgnoreCase))
                path = path.Substring("rest/v1/".Length);
            var tableName = path.Split('?')[0].Trim('/');
            var query = req.RequestUri?.Query ?? "";

            var table = _tables.GetOrAdd(tableName, _ => new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase));

            if (req.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                var token = JToken.Parse(body);
                var items = token.Type == JTokenType.Array ? token.Children<JObject>().ToList() : new List<JObject> { (JObject)token };
                foreach (var item in items)
                {
                    var guid = item["SyncGuid"]?.ToString() ?? Guid.NewGuid().ToString();
                    item["SyncGuid"] = guid;
                    item["updated_at"] = UtcNow.ToString("o");
                    table[guid] = item;
                }
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(items), Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Delete)
            {
                var m = System.Text.RegularExpressions.Regex.Match(query, @"SyncGuid=eq\.([^&]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    table.TryRemove(Uri.UnescapeDataString(m.Groups[1].Value), out _);
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Get)
            {
                IEnumerable<JObject> rows = table.Values;
                var eqGuid = System.Text.RegularExpressions.Regex.Match(query, @"SyncGuid=eq\.([^&]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (eqGuid.Success)
                {
                    var g = Uri.UnescapeDataString(eqGuid.Groups[1].Value);
                    rows = rows.Where(r => string.Equals(r["SyncGuid"]?.ToString(), g, StringComparison.OrdinalIgnoreCase));
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(rows.ToList()), Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    // ─── Manual Verification, Approval, Anti-Staleness & Multi-Computer Tests ──────────────────────────

    [Fact]
    public async Task Test09_ManualReviewStates_AndSelectionGuard_EnforceApprovalBeforeExecution()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int zeroEntryId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shift = new Shift { ShiftDate = new DateTime(2026, 11, 14), ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var eZero = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 5, DsmName = "REVIEW GUARD", GrossSales = 0m, TotalCollection = 0m };
            db.DsmEntries.Add(eZero);
            await db.SaveChangesAsync();
            zeroEntryId = eZero.DsmEntryId;
            db.NozzleReadings.Add(new NozzleReading { DsmEntryId = zeroEntryId, NozzleNumber = 14, FuelType = "HSD", OpeningReading = 0, ClosingReading = 50, Rate = 100, Amount = 5000 });
            await db.SaveChangesAsync();
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan1 = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(scan1.Success);
        var finding = Assert.Single(scan1.Data!.Findings, f => f.DsmEntryId == zeroEntryId);
        Assert.True(finding.IsManualReviewOnly);
        Assert.True(finding.CanSelectForRepair);

        // 1. Direct selection is allowed immediately on Manual Review findings in VM (without multi-step Review gate)
        var vm = new HistoricalIntegrityFindingVm(finding, () => { });
        Assert.True(vm.CanSelectForRepair);
        vm.IsSelected = true;
        Assert.True(vm.IsSelected);

        // 2. Service validation still blocks raw manual findings when NEITHER DirectUserOverride NOR persisted AppMeta approval is supplied
        finding.ReviewStatus = ManualReviewStatus.ReviewedRepairApproved;
        finding.ManualApproval = new ManualReviewRecord
        {
            FindingId = finding.FindingId,
            DsmEntryId = finding.DsmEntryId,
            ReviewStatus = ManualReviewStatus.ReviewedRepairApproved,
            ApprovedAction = HistoricalRepairAction.RecalculateStoredFinancialHeader,
            ReviewedBy = "Attacker",
            ReviewReason = "Bypass",
            EvidenceReference = "None",
            StateFingerprintAtReview = finding.StateFingerprint,
            OverrideSpec = new ManualRepairOverrideSpec
            {
                ApprovedAction = HistoricalRepairAction.RecalculateStoredFinancialHeader,
                SecondaryFinancialConfirmation = true
            }
        };
        var bypassRes = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false);
        Assert.False(bypassRes.Success);

        // Re-scan cleanly for service-backed checks
        scan1 = await integrity.ScanHistoricalEntriesAsync();
        finding = Assert.Single(scan1.Data!.Findings, f => f.DsmEntryId == zeroEntryId);
        vm = new HistoricalIntegrityFindingVm(finding, () => { });

        // 3. Mark Reviewed without approving a repair keeps ReviewStatus=PendingReview and blocks un-overridden ApplyRepairsAsync
        var markRev = await integrity.SaveManualReviewDecisionAsync(
            finding,
            ManualReviewStatus.PendingReview,
            "Admin1",
            "Checked screen values",
            "ShiftRegister#14",
            markReviewedOnly: true);
        Assert.True(markRev.Success);
        Assert.True(finding.IsMarkedReviewed);
        Assert.Equal(ManualReviewStatus.PendingReview, finding.ReviewStatus);
        var afterMarkRevApply = await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false);
        Assert.False(afterMarkRevApply.Success);

        // 4. ReviewedNoChange & NeedsMoreEvidence remain un-applied unless directly overridden
        var noChange = await integrity.SaveManualReviewDecisionAsync(
            finding,
            ManualReviewStatus.ReviewedNoChange,
            "Admin1",
            "Confirmed valid zero-sale shift",
            "PhysicalBook#1");
        Assert.True(noChange.Success);
        Assert.Equal(ManualReviewStatus.ReviewedNoChange, finding.ReviewStatus);
        Assert.False((await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false)).Success);

        var moreEv = await integrity.SaveManualReviewDecisionAsync(
            finding,
            ManualReviewStatus.NeedsMoreEvidence,
            "Admin1",
            "Awaiting physical nozzle slip",
            "Ticket#99");
        Assert.True(moreEv.Success);
        Assert.Equal(ManualReviewStatus.NeedsMoreEvidence, finding.ReviewStatus);
        Assert.False((await integrity.ApplyRepairsAsync(new[] { finding }, dryRun: false)).Success);

        // 5. Approving a specific verified repair sets IsManuallyApproved and executes cleanly
        var approve = await integrity.SaveManualReviewDecisionAsync(
            finding,
            ManualReviewStatus.ReviewedRepairApproved,
            "Admin1",
            "Verified closing meter matches physical dispenser sheet",
            "Slip#2026-11-14",
            new ManualRepairOverrideSpec
            {
                ApprovedAction = HistoricalRepairAction.RecalculateStoredFinancialHeader,
                SecondaryFinancialConfirmation = true
            });
        Assert.True(approve.Success);
        Assert.Equal(ManualReviewStatus.ReviewedRepairApproved, finding.ReviewStatus);
        Assert.True(finding.IsManualReviewOnly); // Auto-eligibility stays distinct!
        Assert.True(finding.IsManuallyApproved);
        Assert.True(finding.CanSelectForRepair);

        vm.NotifyReviewStateChanged();
        Assert.True(vm.CanSelectForRepair);
        vm.IsSelected = true;
        Assert.True(vm.IsSelected);

        var scanAfterApprove = await integrity.ScanHistoricalEntriesAsync();
        Assert.Equal(1, scanAfterApprove.Data!.ManuallyApprovedCount);
        Assert.Equal(0, scanAfterApprove.Data.PendingManualReviewCount);
    }

    [Fact]
    public async Task Test10_StaleManualApproval_RejectedAcrossChildNozzle_PumpMapping_Slave_AndAuditChanges()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int primaryId, slaveId, nrId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 3), ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var pri = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 1, ConnectedPumpId = 2, DsmName = "STALE TEST", GrossSales = 5000m, TotalCollection = 5000m };
            db.DsmEntries.Add(pri);
            await db.SaveChangesAsync();
            primaryId = pri.DsmEntryId;

            var nr = new NozzleReading { DsmEntryId = primaryId, NozzleNumber = 2, FuelType = "HSD", OpeningReading = 10, ClosingReading = 30, Rate = 100, Amount = 2000 };
            var slv = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 2, ReconciledToPumpId = primaryId, DsmName = "STALE TEST", GrossSales = 1000m };
            db.NozzleReadings.Add(nr);
            db.DsmEntries.Add(slv);
            await db.SaveChangesAsync();
            nrId = nr.NozzleReadingId;
            slaveId = slv.DsmEntryId;
            db.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = Guid.NewGuid(),
                ApprovedBy = "Mgr",
                ApprovedAt = DateTime.UtcNow,
                OriginalDataJson = "{}",
                ApprovedDataJson = $"{{\"DsmEntryId\":{primaryId},\"GrossSales\":5000,\"Readings\":[{{\"NozzleId\":2}}]}}"
            });
            await db.SaveChangesAsync();
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        async Task<HistoricalIntegrityFinding> ScanAndApproveAsync()
        {
            var s = await integrity.ScanHistoricalEntriesAsync();
            var f = Assert.Single(s.Data!.Findings, x => x.DsmEntryId == primaryId && x.Category == HistoricalIntegrityCategory.SummaryVsStoredHeaderDiscrepancy);
            var app = await integrity.SaveManualReviewDecisionAsync(
                f, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Verified recalc", "AuditRef",
                new ManualRepairOverrideSpec
                {
                    ApprovedAction = HistoricalRepairAction.RecalculateStoredFinancialHeader,
                    SecondaryFinancialConfirmation = true
                });
            Assert.True(app.Success, app.Error);
            return f;
        }

        // Case A: Mutate child NozzleReading after approval -> fingerprint invalidated -> rejected as stale
        var f1 = await ScanAndApproveAsync();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var nr = await db.NozzleReadings.FindAsync(nrId);
            nr!.ClosingReading = 35;
            nr.Amount = 2500;
            await db.SaveChangesAsync();
        }
        var stale1 = await integrity.ApplyRepairsAsync(new[] { f1 }, dryRun: false);
        Assert.False(stale1.Success);
        Assert.Contains("stale", stale1.Error!, StringComparison.OrdinalIgnoreCase);

        // Case B: Mutate PumpMapping after approval -> fingerprint invalidated -> rejected as stale
        var f2 = await ScanAndApproveAsync();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.PumpMappings.Add(new PumpMapping { PumpId = 1, NozzleNumber = 99, FuelType = "HSD", IsActive = true });
            await db.SaveChangesAsync();
        }
        var stale2 = await integrity.ApplyRepairsAsync(new[] { f2 }, dryRun: false);
        Assert.False(stale2.Success);
        Assert.Contains("stale", stale2.Error!, StringComparison.OrdinalIgnoreCase);

        // Case C: Mutate linked slave after approval -> fingerprint invalidated -> rejected as stale
        var f3 = await ScanAndApproveAsync();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var slv = await db.DsmEntries.FindAsync(slaveId);
            slv!.GrossSales = 1200m;
            await db.SaveChangesAsync();
        }
        var stale3 = await integrity.ApplyRepairsAsync(new[] { f3 }, dryRun: false);
        Assert.False(stale3.Success);
        Assert.Contains("stale", stale3.Error!, StringComparison.OrdinalIgnoreCase);

        // Case D: Mutate DsmApprovalAudit after approval -> fingerprint invalidated -> rejected as stale
        var f4 = await ScanAndApproveAsync();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var aud = await db.DsmApprovalAudits.FirstAsync();
            aud.ApprovedDataJson = $"{{\"DsmEntryId\":{primaryId},\"GrossSales\":5100,\"Readings\":[{{\"NozzleId\":2}}]}}";
            await db.SaveChangesAsync();
        }
        var stale4 = await integrity.ApplyRepairsAsync(new[] { f4 }, dryRun: false);
        Assert.False(stale4.Success);
        Assert.Contains("stale", stale4.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Test11_ScenarioA_SlaveRelationships_Validation_Relink_Unlink_AndDeleteWithTombstones()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int shiftAId, shiftBId, sameShiftValidPrimaryId, crossDsmPrimaryId, conflictingPumpPrimaryId, otherShiftPrimaryId;
        int relinkSlaveId, unlinkSlaveId, dupDeleteSlaveId, dupSlaveNrId, slaveWithFinancialChildId;
        string dupSlaveGuid = Guid.NewGuid().ToString();
        string dupSlaveNrGuid = Guid.NewGuid().ToString();

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var shiftA = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A" };
            var shiftB = new Shift { ShiftDate = new DateTime(2026, 12, 2), ShiftType = "A" };
            db.Shifts.AddRange(shiftA, shiftB);
            await db.SaveChangesAsync();
            shiftAId = shiftA.ShiftId;
            shiftBId = shiftB.ShiftId;

            var pOtherShift = new DsmEntry { ShiftId = shiftAId, PumpId = 1, ConnectedPumpId = 2, DsmName = "NIRJALA", GrossSales = 2000m, TotalCollection = 2000m };
            var pSameShiftValid = new DsmEntry { ShiftId = shiftBId, PumpId = 5, ConnectedPumpId = 2, DsmName = "NIRJALA", GrossSales = 6000m, TotalCollection = 6000m };
            var pCrossDsm = new DsmEntry { ShiftId = shiftBId, PumpId = 1, ConnectedPumpId = 2, DsmName = "OTHER DSM", GrossSales = 4000m, TotalCollection = 4000m };
            var pConflictingPump = new DsmEntry { ShiftId = shiftBId, PumpId = 3, ConnectedPumpId = 4, DsmName = "NIRJALA", GrossSales = 3000m, TotalCollection = 3000m };
            db.DsmEntries.AddRange(pOtherShift, pSameShiftValid, pCrossDsm, pConflictingPump);
            await db.SaveChangesAsync();

            otherShiftPrimaryId = pOtherShift.DsmEntryId;
            sameShiftValidPrimaryId = pSameShiftValid.DsmEntryId;
            crossDsmPrimaryId = pCrossDsm.DsmEntryId;
            conflictingPumpPrimaryId = pConflictingPump.DsmEntryId;

            // Cross-shift slave (relink target will be pSameShiftValid), unlink slave, clean duplicate slave to delete, and slave with financial child
            var sRelink = new DsmEntry { ShiftId = shiftBId, PumpId = 2, ReconciledToPumpId = otherShiftPrimaryId, DsmName = "NIRJALA", GrossSales = 1000m };
            var sUnlink = new DsmEntry { ShiftId = shiftBId, PumpId = 4, ReconciledToPumpId = pOtherShift.DsmEntryId, DsmName = "SOLO DSM", GrossSales = 1500m };
            var sDupDelete = new DsmEntry { ShiftId = shiftBId, PumpId = 8, ReconciledToPumpId = pSameShiftValid.DsmEntryId, DsmName = "DUP DSM", GrossSales = 1000m };
            var sWithFin = new DsmEntry { ShiftId = shiftBId, PumpId = 7, ReconciledToPumpId = pOtherShift.DsmEntryId, DsmName = "FIN SLAVE", GrossSales = 500m };
            db.DsmEntries.AddRange(sRelink, sUnlink, sDupDelete, sWithFin);
            await db.SaveChangesAsync();

            relinkSlaveId = sRelink.DsmEntryId;
            unlinkSlaveId = sUnlink.DsmEntryId;
            dupDeleteSlaveId = sDupDelete.DsmEntryId;
            slaveWithFinancialChildId = sWithFin.DsmEntryId;

            var nrRelink = new NozzleReading { DsmEntryId = relinkSlaveId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 10, ClosingReading = 20, Rate = 100, Amount = 1000 };
            var nrUnlink = new NozzleReading { DsmEntryId = unlinkSlaveId, NozzleNumber = 7, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 15, Rate = 100, Amount = 1500 };
            var nrDupDel = new NozzleReading { DsmEntryId = dupDeleteSlaveId, NozzleNumber = 22, FuelType = "MS-II", OpeningReading = 50, ClosingReading = 60, Rate = 100, Amount = 1000 };
            db.NozzleReadings.AddRange(nrRelink, nrUnlink, nrDupDel);
            db.DebitEntries.Add(new DebitEntry { DsmEntryId = slaveWithFinancialChildId, DebtorName = "TEST DEBTOR", Amount = 250.0, VehicleNumber = "MH12" });
            await db.SaveChangesAsync();
            dupSlaveNrId = nrDupDel.NozzleReadingId;

            // Cross-station mapping for pSameShiftValid? No, same station; plus add a second cross-station entry
            var pOtherStation = new DsmEntry { ShiftId = shiftBId, PumpId = 6, ConnectedPumpId = 2, DsmName = "NIRJALA", GrossSales = 1000m };
            db.DsmEntries.Add(pOtherStation);
            await db.SaveChangesAsync();

            db.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "DsmEntries", LocalId = dupDeleteSlaveId, RemoteGuid = dupSlaveGuid, StationId = "RASHTRA-74A837" },
                new SyncIdMapping { TableName = "NozzleReadings", LocalId = dupSlaveNrId, RemoteGuid = dupSlaveNrGuid, StationId = "RASHTRA-74A837" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = pOtherStation.DsmEntryId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "OTHER-STATION" }
            );
            await db.SaveChangesAsync();
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        var relinkFinding = Assert.Single(scan.Data!.Findings, f => f.DsmEntryId == relinkSlaveId);
        var unlinkFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == unlinkSlaveId);
        var dupDelFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == dupDeleteSlaveId);
        var finDelFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == slaveWithFinancialChildId);

        Assert.Contains(relinkFinding.CandidateParentEntries, c => c.DsmEntryId == sameShiftValidPrimaryId);

        // 1. Validation rejections: self-reference, slave-to-slave cycle, cross-shift, cross-DSM, conflicting pump, cross-station
        foreach (int badParent in new[] { relinkSlaveId, unlinkSlaveId, otherShiftPrimaryId, crossDsmPrimaryId, conflictingPumpPrimaryId })
        {
            var badRes = await integrity.SaveManualReviewDecisionAsync(
                relinkFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Test", "Ref",
                new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.RelinkSlaveToVerifiedPrimary, VerifiedParentEntryId = badParent });
            Assert.False(badRes.Success);
        }

        // Cross-station target also rejected
        var otherStationParent = relinkFinding.CandidateParentEntries.First(c => c.PumpId == 6);
        var crossStationRes = await integrity.SaveManualReviewDecisionAsync(
            relinkFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Cross-station test", "Ref",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.RelinkSlaveToVerifiedPrimary, VerifiedParentEntryId = otherStationParent.DsmEntryId });
        Assert.False(crossStationRes.Success);

        // Slave with financial child rows cannot be deleted
        var finDelRes = await integrity.SaveManualReviewDecisionAsync(
            finDelFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Try delete", "Ref",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.DeleteVerifiedSlaveEntry });
        Assert.False(finDelRes.Success);

        // 2. Valid Relink + Unlink + DeleteVerifiedSlaveEntry approvals
        Assert.True((await integrity.SaveManualReviewDecisionAsync(
            relinkFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Verified Nirjala slave belongs to Pump 5 entry", "ShiftSheet#1",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.RelinkSlaveToVerifiedPrimary, VerifiedParentEntryId = sameShiftValidPrimaryId })).Success);

        Assert.True((await integrity.SaveManualReviewDecisionAsync(
            unlinkFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Independent standalone pump 4 entry", "ShiftSheet#2",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.UnlinkSlaveToStandalone })).Success);

        Assert.True((await integrity.SaveManualReviewDecisionAsync(
            dupDelFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Duplicate orphan slave confirmed", "ShiftSheet#3",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.DeleteVerifiedSlaveEntry })).Success);

        var applyRes = await integrity.ApplyRepairsAsync(new[] { relinkFinding, unlinkFinding, dupDelFinding }, dryRun: false);
        Assert.True(applyRes.Success, applyRes.Error);
        Assert.Equal(3, applyRes.Data!.AppliedCount);
        Assert.Equal(3, applyRes.Data.ManuallyApprovedAppliedCount);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var relinked = await db.DsmEntries.FindAsync(relinkSlaveId);
            Assert.Equal(sameShiftValidPrimaryId, relinked!.ReconciledToPumpId);
            Assert.Contains(db.SyncIdMappings, m => m.TableName == "DsmEntries" && m.LocalId == sameShiftValidPrimaryId);

            var unlinked = await db.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmEntryId == unlinkSlaveId);
            Assert.Null(unlinked.ReconciledToPumpId);
            Assert.Single(unlinked.NozzleReadings); // Preserved genuine nozzle readings

            // Deleted slave + child nozzles removed with tombstones and zero orphaned mappings
            Assert.Null(await db.DsmEntries.FindAsync(dupDeleteSlaveId));
            Assert.Null(await db.NozzleReadings.FindAsync(dupSlaveNrId));
            Assert.Contains(db.SyncTombstones, t => t.TableName == "DsmEntries" && t.RecordGuid == dupSlaveGuid);
            Assert.Contains(db.SyncTombstones, t => t.TableName == "NozzleReadings" && t.RecordGuid == dupSlaveNrGuid);
            Assert.DoesNotContain(db.SyncIdMappings, m => m.TableName == "DsmEntries" && m.LocalId == dupDeleteSlaveId);
            Assert.DoesNotContain(db.SyncIdMappings, m => m.TableName == "NozzleReadings" && m.LocalId == dupSlaveNrId);
        }
    }

    [Fact]
    public async Task Test12_ScenariosBCD_PreserveCollectionsAndAudits_SecondaryConfirmation_ConcurrentGuard()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int e727Id, nr8Id, dupEntryId, dupNrKeepId, dupNrDropId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var sPrev = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A" };
            var sCurr = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "B" };
            var sNext = new Shift { ShiftDate = new DateTime(2026, 12, 2), ShiftType = "A" };
            db.Shifts.AddRange(sPrev, sCurr, sNext);
            await db.SaveChangesAsync();

            var prevE = new DsmEntry { ShiftId = sPrev.ShiftId, PumpId = 3, DsmName = "SUVARNA", GrossSales = 1000m, TotalCollection = 1000m };
            var currE = new DsmEntry { ShiftId = sCurr.ShiftId, PumpId = 3, DsmName = "SATISH", GrossSales = 2000m, TotalCollection = 2000m, Mismatch = 0m };
            var nextE = new DsmEntry { ShiftId = sNext.ShiftId, PumpId = 3, DsmName = "SUVARNA", GrossSales = 9000m, TotalCollection = 9000m };
            var dupE = new DsmEntry { ShiftId = sCurr.ShiftId, PumpId = 6, DsmName = "DUP DIFF", GrossSales = 500m, TotalCollection = 500m };
            db.DsmEntries.AddRange(prevE, currE, nextE, dupE);
            await db.SaveChangesAsync();
            e727Id = currE.DsmEntryId;
            dupEntryId = dupE.DsmEntryId;

            db.NozzleReadings.Add(new NozzleReading { DsmEntryId = prevE.DsmEntryId, NozzleNumber = 8, FuelType = "HSD", OpeningReading = 100, ClosingReading = 110, Rate = 100, Amount = 1000 });
            var wrongNr8 = new NozzleReading { DsmEntryId = e727Id, NozzleNumber = 8, FuelType = "HSD", OpeningReading = 200, ClosingReading = 290, Rate = 100, Amount = 9000 };
            db.NozzleReadings.Add(wrongNr8);
            db.NozzleReadings.Add(new NozzleReading { DsmEntryId = nextE.DsmEntryId, NozzleNumber = 8, FuelType = "HSD", OpeningReading = 200, ClosingReading = 290, Rate = 100, Amount = 9000 });

            var nrKeep = new NozzleReading { DsmEntryId = dupEntryId, NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 5, Rate = 100, Amount = 500 };
            var nrDrop = new NozzleReading { DsmEntryId = dupEntryId, NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 9, Rate = 100, Amount = 900 };
            db.NozzleReadings.AddRange(nrKeep, nrDrop);

            db.PaymentCollections.Add(new PaymentCollection { DsmEntryId = e727Id, CashDeposit = 2000 });
            db.CashDenominations.Add(new CashDenomination { DsmEntryId = e727Id, CashType = "Cash1", Denom500 = 4, TotalAmount = 2000.0 });
            db.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = Guid.NewGuid(),
                ApprovedBy = "OrigMgr",
                ApprovedAt = DateTime.UtcNow.AddHours(-2),
                OriginalDataJson = "{}",
                ApprovedDataJson = $"{{\"DsmEntryId\":{e727Id},\"GrossSales\":2000,\"Readings\":[{{\"NozzleId\":8}}]}}"
            });
            await db.SaveChangesAsync();
            nr8Id = wrongNr8.NozzleReadingId;
            dupNrKeepId = nrKeep.NozzleReadingId;
            dupNrDropId = nrDrop.NozzleReadingId;
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        var e727Finding = Assert.Single(scan.Data!.Findings, f => f.DsmEntryId == e727Id);
        Assert.NotNull(e727Finding.ContinuityContext);
        Assert.True(e727Finding.ContinuityContext!.HasContinuityGap);
        Assert.Contains(e727Finding.ContinuityContext.Lines, l => l.NozzleNumber == 8 && Math.Abs((l.PreviousClosingReading ?? 0) - 110) < 0.01);

        var dupFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == dupEntryId && f.Category == HistoricalIntegrityCategory.DuplicateNozzleRowsInEntry);

        // Scenario D: blocking delete of BOTH rows (must preserve >= 1 survivor)
        var dupAllDelete = await integrity.SaveManualReviewDecisionAsync(
            dupFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Bad delete all", "Ref",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.DeduplicateIdenticalNozzleRows, VerifiedNozzleReadingIdsToDelete = new List<int> { dupNrKeepId, dupNrDropId } });
        Assert.False(dupAllDelete.Success);

        // Valid survivor choice for Scenario D
        Assert.True((await integrity.SaveManualReviewDecisionAsync(
            dupFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin", "Drop stale duplicate N17 row", "ShiftLog#D",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.DeduplicateIdenticalNozzleRows, VerifiedNozzleReadingIdsToDelete = new List<int> { dupNrDropId } })).Success);

        // Scenario B: replace N8 reading 110 -> 130 @ 100 = 2000 with secondary financial confirmation
        Assert.True((await integrity.SaveManualReviewDecisionAsync(
            e727Finding, ManualReviewStatus.ReviewedRepairApproved, "Admin2", "Restored physical pump 3 closing 130", "PhysicalLog#727",
            new ManualRepairOverrideSpec
            {
                ApprovedAction = HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings,
                VerifiedNozzleReplacements = new List<VerifiedNozzleReplacementSpec>
                {
                    new() { NozzleReadingId = nr8Id, NozzleNumber = 8, OpeningReading = 110, ClosingReading = 130, Rate = 100 }
                },
                SecondaryFinancialConfirmation = true
            })).Success);

        // Pre-commit rollback on manual repair must leave DB untouched & NOT mark RepairApplied
        var rollbackManualRes = await integrity.ApplyRepairsAsync(new[] { e727Finding, dupFinding }, dryRun: false, simulateFailureBeforeCommit: true);
        Assert.False(rollbackManualRes.Success);
        using (var dbCheckRollback = sp.GetRequiredService<FuelProDbContext>())
        {
            var nrBefore = await dbCheckRollback.NozzleReadings.FindAsync(nr8Id);
            Assert.Equal(200, nrBefore!.OpeningReading); // Rolled back cleanly!
        }

        // Simultaneous repair attempts must apply exact findings only ONCE (Concurrency guard)
        var t1 = integrity.ApplyRepairsAsync(new[] { e727Finding, dupFinding }, dryRun: false);
        var t2 = integrity.ApplyRepairsAsync(new[] { e727Finding, dupFinding }, dryRun: false);
        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(2, results.Sum(r => r.Data?.AppliedCount ?? 0));

        // Scenario C: secondary confirmation mandatory; preserves TotalCollection & CashDenominations & ApprovalAudits
        using (var dbC = sp.GetRequiredService<FuelProDbContext>())
        {
            var shC = await dbC.Shifts.FirstAsync();
            var eZeroC = new DsmEntry { ShiftId = shC.ShiftId, PumpId = 8, DsmName = "SCENARIO C", GrossSales = 0m, TotalCollection = 0m, Mismatch = 0m };
            dbC.DsmEntries.Add(eZeroC);
            await dbC.SaveChangesAsync();
            dbC.NozzleReadings.Add(new NozzleReading { DsmEntryId = eZeroC.DsmEntryId, NozzleNumber = 19, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 40, Rate = 100, Amount = 4000 });
            await dbC.SaveChangesAsync();
        }
        var scanC = await integrity.ScanHistoricalEntriesAsync();
        var zeroCFinding = Assert.Single(scanC.Data!.Findings, f => f.DsmName == "SCENARIO C" && f.Category == HistoricalIntegrityCategory.ZeroGrossSalesHeaderWithChildReadings);
        Assert.False((await integrity.SaveManualReviewDecisionAsync(
            zeroCFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin2", "Missing 2nd confirm", "SlipC",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.RecalculateStoredFinancialHeader, SecondaryFinancialConfirmation = false })).Success);
        Assert.True((await integrity.SaveManualReviewDecisionAsync(
            zeroCFinding, ManualReviewStatus.ReviewedRepairApproved, "Admin2", "Confirmed header recalc", "SlipC",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.RecalculateStoredFinancialHeader, SecondaryFinancialConfirmation = true })).Success);
        var applyZeroC = await integrity.ApplyRepairsAsync(new[] { zeroCFinding }, dryRun: false);
        Assert.True(applyZeroC.Success, applyZeroC.Error);
        Assert.Equal(0m, applyZeroC.Data!.AppliedItems.Single().BeforeTotalCollection);
        Assert.Equal(0m, applyZeroC.Data.AppliedItems.Single().AfterTotalCollection); // Preserved!
        Assert.Equal(4000m, applyZeroC.Data.AppliedItems.Single().AfterGrossSales);
        Assert.Equal(-4000m, applyZeroC.Data.AppliedItems.Single().AfterMismatch);

        var winner = results.First(r => r.Data!.AppliedCount == 2);
        Assert.True(File.Exists(winner.Data!.BackupFilePath));
        Assert.True(File.Exists(winner.Data.AuditLogFilePath));
        var auditJson = File.ReadAllText(winner.Data.AuditLogFilePath!);
        Assert.Contains("Admin2", auditJson);
        Assert.Contains("PhysicalLog#727", auditJson);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var e = await db.DsmEntries.Include(x => x.NozzleReadings).Include(x => x.PaymentCollection).Include(x => x.CashDenominations).SingleAsync(x => x.DsmEntryId == e727Id);
            Assert.Equal(2000m, e.TotalCollection); // PRESERVED!
            Assert.Equal(2000m, e.GrossSales);
            Assert.Equal(0m, e.Mismatch);
            Assert.Equal(2000, e.PaymentCollection!.CashDeposit);
            Assert.Equal(2000.0, Assert.Single(e.CashDenominations).TotalAmount);
            Assert.Single(db.DsmApprovalAudits); // Preserved!
            var nr = Assert.Single(e.NozzleReadings);
            Assert.Equal(110, nr.OpeningReading);
            Assert.Equal(130, nr.ClosingReading);

            var d = await db.DsmEntries.Include(x => x.NozzleReadings).SingleAsync(x => x.DsmEntryId == dupEntryId);
            Assert.Equal(dupNrKeepId, Assert.Single(d.NozzleReadings).NozzleReadingId);
        }
    }

    [Fact]
    public async Task Test13_ManuallyApprovedRepairs_ThreeComputerSyncPropagation_AndNoResurrection()
    {
        var server = new InMemoryRepairSyncServer();
        var dbPathA = CreateTempDbPath("manual_A.db");
        var dbPathB = CreateTempDbPath("manual_B.db");
        var dbPathC = CreateTempDbPath("manual_C.db");

        var settingsA = CreateSyncSettings("PC-BOOK");
        var settingsB = CreateSyncSettings("PC-DESK2");
        var settingsC = CreateSyncSettings("PC-DESK3");

        using var spA = BuildServices(dbPathA, server.CreateHandler(), settingsA);
        using var spB = BuildServices(dbPathB, server.CreateHandler(), settingsB);
        using var spC = BuildServices(dbPathC, server.CreateHandler(), settingsC);

        int relinkSlaveIdA, deleteSlaveIdA, validPrimaryIdA;
        string relinkSlaveGuid;
        string validPrimaryGuid;
        string deleteSlaveGuid;
        string deleteSlaveNrGuid;
        string shift2Guid;

        using (var dbA = spA.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(dbA, "RASHTRA-74A837", "PC-BOOK");
            var sh1 = new Shift { ShiftDate = new DateTime(2026, 12, 5), ShiftType = "A", CreatedAt = DateTime.Now };
            var sh2 = new Shift { ShiftDate = new DateTime(2026, 12, 6), ShiftType = "A", CreatedAt = DateTime.Now };
            dbA.Shifts.AddRange(sh1, sh2);
            await dbA.SaveChangesAsync();

            var wrongPrevPri = new DsmEntry { ShiftId = sh1.ShiftId, PumpId = 1, ConnectedPumpId = 2, DsmName = "NIRJALA", GrossSales = 1000m, TotalCollection = 1000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var validPri = new DsmEntry { ShiftId = sh2.ShiftId, PumpId = 5, ConnectedPumpId = 2, DsmName = "NIRJALA", GrossSales = 5000m, TotalCollection = 5000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            dbA.DsmEntries.AddRange(wrongPrevPri, validPri);
            await dbA.SaveChangesAsync();
            validPrimaryIdA = validPri.DsmEntryId;

            var sRelink = new DsmEntry { ShiftId = sh2.ShiftId, PumpId = 2, ReconciledToPumpId = wrongPrevPri.DsmEntryId, DsmName = "NIRJALA", GrossSales = 2000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var sDupDelete = new DsmEntry { ShiftId = sh2.ShiftId, PumpId = 4, ReconciledToPumpId = wrongPrevPri.DsmEntryId, DsmName = "DUP ENTRY", GrossSales = 800m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            dbA.DsmEntries.AddRange(sRelink, sDupDelete);
            await dbA.SaveChangesAsync();
            relinkSlaveIdA = sRelink.DsmEntryId;
            deleteSlaveIdA = sDupDelete.DsmEntryId;

            var nrRel = new NozzleReading { DsmEntryId = relinkSlaveIdA, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 0, ClosingReading = 20, Rate = 100, Amount = 2000 };
            var nrDel = new NozzleReading { DsmEntryId = deleteSlaveIdA, NozzleNumber = 7, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 8, Rate = 100, Amount = 800 };
            dbA.NozzleReadings.AddRange(nrRel, nrDel);
            await dbA.SaveChangesAsync();

            var engInitial = spA.GetRequiredService<SyncEngine>();
            server.UtcNow = DateTime.UtcNow.AddMinutes(-10);
            await InvokePerformPushAsync(engInitial, settingsA);

            shift2Guid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "Shifts" && m.LocalId == sh2.ShiftId)).RemoteGuid;
            validPrimaryGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == validPrimaryIdA)).RemoteGuid;
            relinkSlaveGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == relinkSlaveIdA)).RemoteGuid;
            deleteSlaveGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == deleteSlaveIdA)).RemoteGuid;
            deleteSlaveNrGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "NozzleReadings" && m.LocalId == nrDel.NozzleReadingId)).RemoteGuid;
        }

        using (var dbB = spB.GetRequiredService<FuelProDbContext>()) SeedShreeMahakaleshwarPumpLayout(dbB, "RASHTRA-74A837", "PC-DESK2");
        using (var dbC = spC.GetRequiredService<FuelProDbContext>()) SeedShreeMahakaleshwarPumpLayout(dbC, "RASHTRA-74A837", "PC-DESK3");

        var engineA = spA.GetRequiredService<SyncEngine>();
        var engineB = spB.GetRequiredService<SyncEngine>();
        var engineC = spC.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        // PC-A reviews and approves manual relink + duplicate slave delete
        var integrityA = spA.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scanA = await integrityA.ScanHistoricalEntriesAsync();
        var relinkF = Assert.Single(scanA.Data!.Findings, f => f.DsmEntryId == relinkSlaveIdA);
        var deleteF = Assert.Single(scanA.Data.Findings, f => f.DsmEntryId == deleteSlaveIdA);

        Assert.True((await integrityA.SaveManualReviewDecisionAsync(
            relinkF, ManualReviewStatus.ReviewedRepairApproved, "AdminA", "Relink verified", "Slip#A1",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.RelinkSlaveToVerifiedPrimary, VerifiedParentEntryId = validPrimaryIdA })).Success);
        Assert.True((await integrityA.SaveManualReviewDecisionAsync(
            deleteF, ManualReviewStatus.ReviewedRepairApproved, "AdminA", "Delete confirmed dup slave", "Slip#A2",
            new ManualRepairOverrideSpec { ApprovedAction = HistoricalRepairAction.DeleteVerifiedSlaveEntry })).Success);

        var applyRes = await integrityA.ApplyRepairsAsync(new[] { relinkF, deleteF }, dryRun: false);
        Assert.True(applyRes.Success, applyRes.Error);
        Assert.Equal(2, applyRes.Data!.AppliedCount);

        // PC-A pushes updated ReconciledToPumpId/Guid + DELETE tombstones
        server.UtcNow = DateTime.UtcNow.AddSeconds(5);
        await InvokePerformPushAsync(engineA, settingsA);
        Assert.False(server.ContainsRecord("DsmEntries", deleteSlaveGuid));
        Assert.False(server.ContainsRecord("NozzleReadings", deleteSlaveNrGuid));

        // PC-B and PC-C pull changes without ever needing PC-A's local AppMeta approval record
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        foreach (var spPeer in new[] { spB, spC })
        {
            using var dbPeer = spPeer.GetRequiredService<FuelProDbContext>();
            Assert.Empty(dbPeer.AppMeta.Where(m => m.Key.StartsWith("HistoricalReview.State:")));
            Assert.False(dbPeer.SyncIdMappings.Any(m => m.RemoteGuid == deleteSlaveGuid));
            Assert.Contains(dbPeer.SyncTombstones, t => t.TableName == "DsmEntries" && t.RecordGuid == deleteSlaveGuid);

            var relinkMap = await dbPeer.SyncIdMappings.SingleAsync(m => m.RemoteGuid == relinkSlaveGuid);
            var primaryMap = await dbPeer.SyncIdMappings.SingleAsync(m => m.RemoteGuid == validPrimaryGuid);
            var relinkedPeer = await dbPeer.DsmEntries.FindAsync(relinkMap.LocalId);
            Assert.Equal(primaryMap.LocalId, relinkedPeer!.ReconciledToPumpId);
        }

        // Old client injects stale deleted slave -> PC-A & PC-B tombstones prevent resurrection
        server.InjectOldClientRow("DsmEntries", new Dictionary<string, object?>
        {
            ["SyncGuid"] = deleteSlaveGuid,
            ["station_id"] = "RASHTRA-74A837",
            ["ShiftId"] = shift2Guid,
            ["PumpId"] = 4,
            ["ReconciledToPumpId"] = 999,
            ["DsmName"] = "DUP ENTRY",
            ["GrossSales"] = 800m,
            ["UpdatedAt"] = DateTime.UtcNow.AddMinutes(-10).ToString("o")
        });
        await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        using (var dbA = spA.GetRequiredService<FuelProDbContext>())
        {
            Assert.DoesNotContain(dbA.SyncIdMappings, m => m.RemoteGuid == deleteSlaveGuid);
        }
        using (var dbB = spB.GetRequiredService<FuelProDbContext>())
        {
            Assert.DoesNotContain(dbB.SyncIdMappings, m => m.RemoteGuid == deleteSlaveGuid);
        }
    }

    [Fact]
    public async Task Test14_DirectSelectionFlow_AllowsCheckingManualFindingsAndApplyingChosenActionDirectly()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int headerEntryId, crossSlaveId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            var sh1 = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A" };
            var sh2 = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "A" };
            db.Shifts.AddRange(sh1, sh2);
            await db.SaveChangesAsync();

            var prevPri = new DsmEntry { ShiftId = sh1.ShiftId, PumpId = 1, DsmName = "DSM1", GrossSales = 1000m, TotalCollection = 1000m };
            var headerDiff = new DsmEntry { ShiftId = sh2.ShiftId, PumpId = 6, DsmName = "AKSHAY", GrossSales = 1000m, TotalCollection = 2500m, Mismatch = 1500m };
            db.DsmEntries.AddRange(prevPri, headerDiff);
            await db.SaveChangesAsync();
            headerEntryId = headerDiff.DsmEntryId;

            var slaveCross = new DsmEntry { ShiftId = sh2.ShiftId, PumpId = 4, ReconciledToPumpId = prevPri.DsmEntryId, DsmName = "NIRJALA", GrossSales = 800m };
            db.DsmEntries.Add(slaveCross);
            await db.SaveChangesAsync();
            crossSlaveId = slaveCross.DsmEntryId;

            db.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = headerEntryId, NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 25, Rate = 100, Amount = 2500 },
                new NozzleReading { DsmEntryId = crossSlaveId, NozzleNumber = 7, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 8, Rate = 100, Amount = 800 }
            );
            await db.SaveChangesAsync();
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(scan.Success);

        var headerFinding = Assert.Single(scan.Data!.Findings, f => f.DsmEntryId == headerEntryId);
        var slaveFinding = Assert.Single(scan.Data.Findings, f => f.DsmEntryId == crossSlaveId);
        Assert.True(headerFinding.IsManualReviewOnly);
        Assert.True(slaveFinding.IsManualReviewOnly);

        // Directly wrap in UI ViewModels and check them immediately without multi-step Review ceremony
        var headerVm = new HistoricalIntegrityFindingVm(headerFinding, () => { });
        var slaveVm = new HistoricalIntegrityFindingVm(slaveFinding, () => { });
        Assert.True(headerVm.CanSelectForRepair);
        Assert.True(slaveVm.CanSelectForRepair);

        headerVm.IsSelected = true;
        slaveVm.IsSelected = true;
        Assert.True(headerVm.IsSelected);
        Assert.True(slaveVm.IsSelected);
        Assert.Equal(HistoricalRepairAction.RecalculateStoredFinancialHeader, headerVm.SelectedDirectAction);
        Assert.Equal(HistoricalRepairAction.UnlinkSlaveToStandalone, slaveVm.SelectedDirectAction);

        headerFinding.DirectUserOverride = headerVm.BuildDirectUserOverride();
        slaveFinding.DirectUserOverride = slaveVm.BuildDirectUserOverride();

        var applyRes = await integrity.ApplyRepairsAsync(new[] { headerFinding, slaveFinding }, dryRun: false);
        Assert.True(applyRes.Success, applyRes.Error);
        Assert.Equal(2, applyRes.Data!.AppliedCount);
        Assert.True(File.Exists(applyRes.Data.BackupFilePath));
        Assert.True(File.Exists(applyRes.Data.AuditLogFilePath));

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var repairedHeader = await db.DsmEntries.FindAsync(headerEntryId);
            Assert.Equal(2500m, repairedHeader!.GrossSales);
            Assert.Equal(2500m, repairedHeader.TotalCollection); // Preserved
            Assert.Equal(0m, repairedHeader.Mismatch);

            var unlinkedSlave = await db.DsmEntries.FindAsync(crossSlaveId);
            Assert.Null(unlinkedSlave!.ReconciledToPumpId);
        }

        // Rescan marks both RepairApplied and non-selectable
        var rescan = await integrity.ScanHistoricalEntriesAsync();
        Assert.Empty(rescan.Data!.Findings.Where(f => f.DsmEntryId == crossSlaveId || f.DsmEntryId == headerEntryId));
    }

    [Fact]
    public async Task Test15_FaultyAutoConnectedPump2_YashAndRaju_DetachesPump2AndRecalculatesWithoutTouchingPump1()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int suvarnaSlaveId, yashSlaveId, rajuSlaveId;
        string yashSlaveGuid, rajuSlaveGuid;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            db.Shifts.Add(new Shift { ShiftId = 1, ShiftDate = new DateTime(2026, 12, 10), ShiftType = "A" });
            db.Shifts.Add(new Shift { ShiftId = 2, ShiftDate = new DateTime(2026, 12, 1), ShiftType = "B" });
            await db.SaveChangesAsync();

            // 1. Legitimate Pump 1 + Pump 2 (SUVARNA SHELKE, mismatch -0.05) -> MUST NOT BE TOUCHED
            var suvarnaGuid = Guid.NewGuid().ToString();
            var suvarnaPrimary = new DsmEntry
            {
                ShiftId = 1,
                PumpId = 1,
                ConnectedPumpId = 2,
                ConnectedPumpIdsJson = "[2]",
                DsmName = "SUVARNA SHELKE",
                GrossSales = 315625.27m,
                TotalCollection = 315625.22m,
                Mismatch = -0.05m,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 6, FuelType = "MS-I", OpeningReading = 1000, ClosingReading = 2000, SaleLitres = 1000, Rate = 100, Amount = 100000 }
                },
                PaymentCollection = new PaymentCollection { Others = 315625.22 }
            };
            db.DsmEntries.Add(suvarnaPrimary);
            await db.SaveChangesAsync();

            var suvarnaSlave = new DsmEntry
            {
                ShiftId = 1,
                PumpId = 2,
                DsmName = "SUVARNA SHELKE",
                ReconciledToPumpId = suvarnaPrimary.DsmEntryId,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 1000, ClosingReading = 3156.2527, SaleLitres = 2156.2527, Rate = 100, Amount = 215625.27 }
                }
            };
            db.DsmEntries.Add(suvarnaSlave);
            await db.SaveChangesAsync();
            suvarnaSlaveId = suvarnaSlave.DsmEntryId;

            // 2. Yash Shinde (Pump 7 + unwanted Pump 2 whose mismatch is ~-131,985.62 even after previous header calc)
            var yashPrimary = new DsmEntry
            {
                ShiftId = 1,
                PumpId = 7,
                ConnectedPumpId = 2,
                ConnectedPumpIdsJson = "[2]",
                DsmName = "YASH SHINDE",
                GrossSales = 235873.87m,
                TotalCollection = 103888.25m,
                Mismatch = -131985.62m,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 22, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 1038.8825, SaleLitres = 1038.8825, Rate = 100, Amount = 103888.25 }
                },
                PaymentCollection = new PaymentCollection { Others = 103888.25 }
            };
            db.DsmEntries.Add(yashPrimary);
            await db.SaveChangesAsync();

            var yashFaultySlave = new DsmEntry
            {
                ShiftId = 1,
                PumpId = 2,
                DsmName = "YASH SHINDE",
                ReconciledToPumpId = yashPrimary.DsmEntryId,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 1319.8562, SaleLitres = 1319.8562, Rate = 100, Amount = 131985.62 }
                }
            };
            db.DsmEntries.Add(yashFaultySlave);
            await db.SaveChangesAsync();
            yashSlaveId = yashFaultySlave.DsmEntryId;
            yashSlaveGuid = Guid.NewGuid().ToString();

            // 3. Raju Tailkote (Pump 4 + unwanted Pump 2 slave -> mismatch -82,514.22, collection matches Pump 4 ~37,493.29)
            var rajuPrimary = new DsmEntry
            {
                ShiftId = 2,
                PumpId = 4,
                ConnectedPumpId = 2,
                ConnectedPumpIdsJson = "[2]",
                DsmName = "RAJU TAILKOTE",
                GrossSales = 120007.51m,
                TotalCollection = 37493.29m,
                Mismatch = -82514.22m,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 7, FuelType = "HSD", OpeningReading = 1000, ClosingReading = 1374.9317, SaleLitres = 374.9317, Rate = 100, Amount = 37493.17 }
                },
                PaymentCollection = new PaymentCollection { Others = 37493.29 }
            };
            db.DsmEntries.Add(rajuPrimary);
            await db.SaveChangesAsync();

            var rajuFaultySlave = new DsmEntry
            {
                ShiftId = 2,
                PumpId = 2,
                DsmName = "RAJU TAILKOTE",
                ReconciledToPumpId = rajuPrimary.DsmEntryId,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 0, ClosingReading = 825.1434, SaleLitres = 825.1434, Rate = 100, Amount = 82514.34 }
                }
            };
            db.DsmEntries.Add(rajuFaultySlave);
            await db.SaveChangesAsync();
            rajuSlaveId = rajuFaultySlave.DsmEntryId;
            rajuSlaveGuid = Guid.NewGuid().ToString();

            db.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "DsmEntries", LocalId = suvarnaPrimary.DsmEntryId, RemoteGuid = suvarnaGuid, StationId = "RASHTRA-74A837" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = yashSlaveId, RemoteGuid = yashSlaveGuid, StationId = "RASHTRA-74A837" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = rajuSlaveId, RemoteGuid = rajuSlaveGuid, StationId = "RASHTRA-74A837" });
            await db.SaveChangesAsync();
        }

        var integrity = sp.GetRequiredService<IDsmHistoricalIntegrityService>();
        var scan = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(scan.Success, scan.Error);
        var findings = scan.Data!.Findings;

        // Suvarna (Pump 1 + Pump 2) must remain clean
        Assert.DoesNotContain(findings, f => f.DsmName == "SUVARNA SHELKE");

        // Yash & Raju must be flagged as safe auto-repair FaultyAutoConnectedPump
        var faultyPump2Findings = findings
            .Where(f => f.Category == HistoricalIntegrityCategory.FaultyAutoConnectedPump)
            .ToList();
        Assert.Equal(2, faultyPump2Findings.Count);
        Assert.All(faultyPump2Findings, f =>
        {
            Assert.True(f.IsSafeForAutoRepair);
            Assert.True(f.CanSelectForRepair);
            Assert.Equal(HistoricalRepairAction.DetachConnectedPumpAndRecalculate, f.ProposedAction);
        });

        var repair = await integrity.ApplyRepairsAsync(faultyPump2Findings, dryRun: false);
        Assert.True(repair.Success, repair.Error);
        Assert.Equal(2, repair.Data!.AppliedCount);
        Assert.Equal(2, repair.Data.AutomaticAppliedCount);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var suvarna = await db.DsmEntries.SingleAsync(e => e.DsmName == "SUVARNA SHELKE" && e.PumpId == 1);
            Assert.Equal(2, suvarna.ConnectedPumpId);
            Assert.Equal(315625.27m, suvarna.GrossSales);
            Assert.Equal(-0.05m, suvarna.Mismatch);
            Assert.NotNull(await db.DsmEntries.FindAsync(suvarnaSlaveId));

            var yash = await db.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmName == "YASH SHINDE" && e.PumpId == 7);
            Assert.Null(yash.ConnectedPumpId);
            Assert.Null(yash.ConnectedPumpIdsJson);
            Assert.Equal(103888.25m, yash.GrossSales);
            Assert.Equal(103888.25m, yash.TotalCollection);
            Assert.Equal(0m, yash.Mismatch);
            Assert.Null(await db.DsmEntries.FindAsync(yashSlaveId));

            var raju = await db.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmName == "RAJU TAILKOTE" && e.PumpId == 4);
            Assert.Null(raju.ConnectedPumpId);
            Assert.Null(raju.ConnectedPumpIdsJson);
            Assert.Equal(37493.17m, raju.GrossSales);
            Assert.Equal(37493.29m, raju.TotalCollection);
            Assert.Equal(0.12m, raju.Mismatch);
            var rajuSlave = await db.DsmEntries.FindAsync(rajuSlaveId);
            Assert.NotNull(rajuSlave);
            Assert.Null(rajuSlave!.ReconciledToPumpId); // Unique Pump 2 entry in Shift 2 is safely unlinked rather than deleted

            // Sync tombstone created for deleted duplicate Pump 2 slave entry (yashSlave)
            var tombstones = await db.SyncTombstones.Where(t => t.TableName == "DsmEntries").ToListAsync();
            Assert.Contains(tombstones, t => t.RecordGuid == yashSlaveGuid);
        }

        // Rescan is clean
        var rescan = await integrity.ScanHistoricalEntriesAsync();
        Assert.True(rescan.Success);
        Assert.DoesNotContain(rescan.Data!.Findings, f => f.Category == HistoricalIntegrityCategory.FaultyAutoConnectedPump);
    }

    [Fact]
    public async Task Test16_DsmEntryViewModel_ClickConnectedPumpAgain_DetachesAndClearsSlavesOnSave()
    {
        var dbPath = CreateTempDbPath();
        using var sp = BuildServices(dbPath);
        int primaryEntryId;
        int legacySlaveId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            SeedShreeMahakaleshwarPumpLayout(db);
            db.Shifts.Add(new Shift { ShiftId = 1, ShiftDate = new DateTime(2026, 12, 10), ShiftType = "A" });
            await db.SaveChangesAsync();

            var dsmService = sp.GetRequiredService<DsmEntryService>();
            var saveRes = await dsmService.SaveCompleteEntryAsync(
                new DateTime(2026, 12, 10), "A", "CLICK DETACH TEST", 4,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 7, FuelType = "HSD", OpeningReading = 100, ClosingReading = 120, Rate = 100 },
                    new() { NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 200, ClosingReading = 250, Rate = 100 }
                },
                new PaymentCollection { Others = 7000 },
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination>(),
                connectedPumpId: 2,
                connectedPumpIds: new[] { 2 });
            Assert.True(saveRes.Success, saveRes.Error);
            primaryEntryId = saveRes.Data!.DsmEntryId;

            // Also seed a legacy slave linked by raw PumpId (ReconciledToPumpId == 4)
            var legacySlave = new DsmEntry
            {
                ShiftId = 1,
                PumpId = 2,
                DsmName = "CLICK DETACH TEST",
                ReconciledToPumpId = 4,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 10, ClosingReading = 15, Rate = 100, SaleLitres = 5, Amount = 500 }
                }
            };
            db.DsmEntries.Add(legacySlave);
            await db.SaveChangesAsync();
            legacySlaveId = legacySlave.DsmEntryId;
        }

        // Verify ToggleOrClearConnectedPump toggles off an already-selected connected pump in edit mode
        var prevServices = typeof(FuelPro.UI.App).GetProperty("Services")?.GetValue(null);
        typeof(FuelPro.UI.App).GetProperty("Services")?.SetValue(null, sp);
        try
        {
            var vm = new FuelPro.UI.ViewModels.DsmEntryViewModel(sp);
            var repo = sp.GetRequiredService<IDsmEntryRepository>();
            var loaded = (await repo.GetFullEntryAsync(primaryEntryId)).Data!;
            await vm.HydrateFromEntryAsync(loaded);

            var pump4Option = new PumpDisplayItem { PumpId = 4, DisplayText = "Pump 4" };
            var pump2Option = new PumpDisplayItem { PumpId = 2, DisplayText = "Pump 2" };
            vm.PumpOptions.Add(pump4Option);
            vm.ConnectablePumpOptions.Add(pump2Option);
            vm.SelectedPump = pump4Option;
            vm.SelectedConnectedPump = pump2Option;
            vm.ActiveConnectedPumpIds = new List<int> { 2 };
            if (!vm.NozzleReadings.Any(r => r.PumpId == 4))
                vm.NozzleReadings.Add(new FuelPro.UI.ViewModels.NozzleReadingRow { PumpId = 4, NozzleNumber = 7, FuelType = "HSD", OpeningReading = 100, ClosingReading = 120, Rate = 100 });
            if (!vm.NozzleReadings.Any(r => r.PumpId == 2))
                vm.NozzleReadings.Add(new FuelPro.UI.ViewModels.NozzleReadingRow { PumpId = 2, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 200, ClosingReading = 250, Rate = 100 });

            // Clicking the already-selected Pump 2 item again detaches it and removes Pump 2 rows
            vm.ToggleOrClearConnectedPump(pump2Option);

            Assert.Null(vm.SelectedConnectedPump);
            Assert.Empty(vm.ActiveConnectedPumpIds);
            Assert.DoesNotContain(vm.NozzleReadings, r => r.PumpId == 2);
            Assert.Contains(vm.NozzleReadings, r => r.PumpId == 4);
            Assert.True(vm.IsDirty);
        }
        finally
        {
            typeof(FuelPro.UI.App).GetProperty("Services")?.SetValue(null, prevServices);
        }

        // Save detached state via DsmEntryService and verify both primary & legacy slaves are cleaned up
        var dsmServiceSave = sp.GetRequiredService<DsmEntryService>();
        var updateRes = await dsmServiceSave.SaveCompleteEntryAsync(
            new DateTime(2026, 12, 10), "A", "CLICK DETACH TEST", 4,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 7, FuelType = "HSD", OpeningReading = 100, ClosingReading = 120, Rate = 100 }
            },
            new PaymentCollection { Others = 2000 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination>(),
            connectedPumpId: null,
            existingEntryId: primaryEntryId,
            connectedPumpIds: Array.Empty<int>());
        Assert.True(updateRes.Success, updateRes.Error);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var primary = await db.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmEntryId == primaryEntryId);
            Assert.Null(primary.ConnectedPumpId);
            Assert.Null(primary.ConnectedPumpIdsJson);
            Assert.Equal(2000m, primary.GrossSales);
            Assert.DoesNotContain(primary.NozzleReadings, n => n.NozzleNumber == 5 || n.NozzleNumber == 1);

            var activeSlaves = await db.DsmEntries
                .Where(e => e.ShiftId == primary.ShiftId && e.DsmName == "CLICK DETACH TEST" && e.PumpId == 2)
                .ToListAsync();
            Assert.Empty(activeSlaves);

            Assert.Null(await db.DsmEntries.FindAsync(legacySlaveId));
        }
    }
}
