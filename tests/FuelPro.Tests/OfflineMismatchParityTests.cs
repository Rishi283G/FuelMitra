using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using FuelPro.UI;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class OfflineMismatchParityTests : IDisposable
{
    private readonly List<string> _tempDirs = new();
    private readonly IServiceProvider? _prevServices;
    private readonly string? _prevDbPath;

    public OfflineMismatchParityTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _prevServices = App.Services;
        _prevDbPath = App.DbPath;
        PumpConfiguration.ResetToDefaults();
        if (System.Windows.Application.Current == null)
        {
            new System.Windows.Application();
        }
    }

    public void Dispose()
    {
        typeof(App).GetProperty("Services")?.SetValue(null, _prevServices);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _prevDbPath);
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

    private string CreateTempDbPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyroSync_MismatchTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return Path.Combine(dir, "fuelPro.db");
    }

    private static ServiceProvider BuildProvider(string dbPath, bool syncEnabled)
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

        sc.AddSingleton<AuthService>();
        sc.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        sc.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        sc.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        sc.AddSingleton<IShiftCycleService, ShiftCycleService>();
        sc.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        sc.AddTransient<DsmEntryService>();
        sc.AddTransient<DsmEntryViewModel>();

        var idDir = Path.Combine(Path.GetDirectoryName(dbPath)!, "identity");
        IInstallationIdentityProvider idProvider = new InstallationIdentityProvider(idDir, () => new InstallationEnvironmentSnapshot(
            "TEST-HW-PARITY", "tester", "PC-TEST-1", idDir, HasPriorLocalHistory: true));
        sc.AddSingleton(idProvider);
        sc.AddSingleton(new SupabaseHttpClient(new HttpClient()));
        sc.AddSingleton<SyncConfigService>(sp => new SyncConfigService(sp, idProvider));

        var sp = sc.BuildServiceProvider();
        typeof(App).GetProperty("Services")?.SetValue(null, sp);
        typeof(App).GetProperty("DbPath")?.SetValue(null, dbPath);

        using (var initScope = sp.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            db.Database.EnsureCreated();
        }

        PumpConfiguration.InitializeFromDb(new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = DateTime.Now },
            new() { PumpId = 2, NozzleNumber = 2, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = DateTime.Now }
        });

        var cfg = sp.GetRequiredService<SyncConfigService>();
        cfg.SaveSettingsAsync(new SyncSettings
        {
            SyncEnabled = syncEnabled,
            StationId = "OFFLINE-PARITY-TEST",
            MachineId = "PC-TEST-1"
        }).GetAwaiter().GetResult();

        return sp;
    }

    private static async Task<(int ShiftId, int PrimaryPumpId, int SlavePumpId)> SeedStationCatalogAsync(ServiceProvider sp, DateTime shiftDate, string shiftType)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

        if (!await db.PumpMappings.AnyAsync())
        {
            db.PumpMappings.AddRange(
                new PumpMapping { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = DateTime.Now },
                new PumpMapping { PumpId = 2, NozzleNumber = 2, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = DateTime.Now });
        }

        if (!await db.Creditors.AnyAsync())
        {
            db.Creditors.Add(new Creditor { Name = "ACME LOGISTICS", IsActive = true, CreatedAt = DateTime.Now });
        }

        if (!await db.ProductMasters.AnyAsync())
        {
            db.ProductMasters.AddRange(
                new ProductMaster { ProductName = "2T Engine Oil", Category = "Oil", Unit = "Litre", DefaultSaleRate = 200.0, IsActive = true },
                new ProductMaster { ProductName = "AdBlue DEF", Category = "DEF", Unit = "Litre", DefaultSaleRate = 150.0, IsActive = true });
        }

        var shift = await db.Shifts.FirstOrDefaultAsync(s => s.ShiftDate.Date == shiftDate.Date && s.ShiftType == shiftType);
        if (shift == null)
        {
            shift = new Shift { ShiftDate = shiftDate.Date, ShiftType = shiftType, IsLocked = false };
            db.Shifts.Add(shift);
        }

        await db.SaveChangesAsync();
        var stationCfg = sp.GetRequiredService<IStationConfigurationService>();
        await stationCfg.SavePumpConnectionConfigurationAsync(new PumpConnectionConfiguration
        {
            IsEnabled = true,
            ConnectionSize = ConnectionSize.Two,
            Groups = new List<PumpConnectionGroup>
            {
                new() { GroupId = 1, GroupName = "P1+P2", PrimaryPumpId = 1, ConnectedPumpIds = new List<int> { 2 } }
            }
        });
        stationCfg.NotifyConfigurationChanged();
        return (shift.ShiftId, 1, 2);
    }

    [Fact]
    public async Task OfflineLifecycle_PhonePeCard_StandardOtpTid_Cash123Cleared_Dynamic_Qr_Reduction_Repayment_OilDef_SlaveTesting_AgreeAcrossRestart()
    {
        var dbPath = CreateTempDbPath();
        var shiftDate = new DateTime(2026, 12, 8);
        const string shiftType = "A";
        int shiftId;
        int entryId;

        // 1 & 2. Create DSM entry while connected, save locally
        using (var onlineSp = BuildProvider(dbPath, syncEnabled: true))
        {
            (shiftId, _, _) = await SeedStationCatalogAsync(onlineSp, shiftDate, shiftType);

            using (var scope = onlineSp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
                var oilProd = await db.ProductMasters.FirstAsync(p => p.Category == "Oil");
                var defProd = await db.ProductMasters.FirstAsync(p => p.Category == "DEF");
                db.OilDefDailyLogs.AddRange(
                    new OilDefDailyLog { ProductId = oilProd.Id, ShiftId = shiftId, LogDate = shiftDate, SoldQuantity = 1, OverrideSaleRate = 200.0, ProductType = "Oil" },
                    new OilDefDailyLog { ProductId = defProd.Id, ShiftId = shiftId, LogDate = shiftDate, SoldQuantity = 1, OverrideSaleRate = 150.0, ProductType = "DEF" });
                await db.SaveChangesAsync();
            }

            var vm = onlineSp.GetRequiredService<DsmEntryViewModel>();
            vm.SelectedDate = shiftDate;
            vm.SelectedShift = shiftType;
            vm.DsmName = "OfflineParityDsm";
            vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
            await vm.RefreshOnNavigateAsync();

            var n1 = vm.NozzleReadings.First(n => n.NozzleNumber == 1);
            n1.OpeningReading = 100;
            n1.ClosingReading = 160; // 60 * 100 = 6000
            n1.Rate = 100;

            var n2 = vm.NozzleReadings.First(n => n.NozzleNumber == 2);
            n2.OpeningReading = 200;
            n2.ClosingReading = 240; // 40 * 100 = 4000
            n2.Rate = 100;

            // Connected slave testing on nozzle 2 (5 L * 100 = 500)
            var t2 = vm.TestingRows.First(t => t.NozzleNumber == 2);
            t2.Litres = 5;
            t2.Rate = 100;
            // Net Fuel Sales = 10000 - 500 = 9500; Oil+DEF = 350; Repay = 400 -> Liability = 10250

            // PhonePeCard + standard PHONEPE TID & OTP + Cash1/Cash2/Cash3 + Dynamic Manual + QR + Reduction + Debtor + Expense
            vm.PhonePeCardMorning = 500;
            vm.PhonePeMorning = 1000;
            vm.TidTransactions.Add(new DsmTidTransactionRow { CollectionTypeCode = "PHONEPE", Amount = 1000, Tid = "TID-PH-1", Slot = "Morning" });
            vm.OtpTransactions.Add(new DsmOtpTransactionRow { CollectionTypeCode = "PHONEPE", Amount = 250, Otp = "OTP991", Slot = "Morning" });

            vm.Cash1 = new CashDenomRow { CashType = "Cash1", Denom500 = 2, OnTotalChanged = () => vm.RecalculateAll() }; // 1000
            vm.Cash2 = new CashDenomRow { CashType = "Cash2", Denom500 = 4, OnTotalChanged = () => vm.RecalculateAll() }; // 2000
            vm.Cash3 = new CashDenomRow { CashType = "Cash3", Denom500 = 1, Coins = 50, OnTotalChanged = () => vm.RecalculateAll() }; // 550

            var paytmManual = vm.ManualCollections.FirstOrDefault(m => PaymentCollection.NormalizeCollectionTypeCode(m.Code) == "PAYTM")
                              ?? vm.DynamicCollections.FirstOrDefault(d => PaymentCollection.NormalizeCollectionTypeCode(d.Code) == "PAYTM") as object;
            if (paytmManual is ManualCollectionEntryRow mRow)
                mRow.Amount = 800;
            else if (paytmManual is DynamicCollectionEntryRow dRow)
                dRow.ManualAmount = 800;
            else
                vm.ManualCollections.Add(new ManualCollectionEntryRow { Code = "PAYTM", DisplayName = "Paytm", Amount = 800, OnValueChangedAction = vm.RecalculateAll });

            vm.QrPayments.Add(new QrPaymentRow { TargetDsmName = "QR-Desk", Amount = 300, Tid = "QR-1", Slot = "Morning", OnRowChanged = vm.RecalculateAll });
            vm.Debits.Add(new DebitRow(vm.Creditors, vm.RecalculateAll) { DebtorName = "ACME LOGISTICS", Amount = 3500 });
            vm.Expenses.Add(new ExpenseRow { Description = "Tea", Amount = 200, OnRowChanged = vm.RecalculateAll });
            vm.CollectionReduction = 100;
            vm.CollectionReductionRemark = "Adjustment";

            vm.DebtorRepayments.Add(new DsmDebtorRepaymentRow { DebtorName = "ACME LOGISTICS", Amount = 400, PaymentMode = "Cash" });

            vm.OilSalesTotal = 200;
            vm.DefSalesTotal = 150;
            vm.RecalculateAll();

            // Expected TotalInDirect = (1250 + 500 + 300) + 1000 + 2000 + 550 + 800 = 6400
            // Expected TotalCollection = 6400 + 3500 + 200 - 100 = 10000
            // Expected Mismatch = 10000 - (9500 + 350 + 400) = -250.00
            Assert.Equal(-250.00, vm.Difference, 2);

            await vm.SaveEntryCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaved, vm.StatusMessage);
            entryId = vm.EditingEntryId!.Value;

            var summaryOnline = vm.ShiftEntries.First(s => s.DsmEntryId == entryId);
            Assert.Equal(vm.Difference, summaryOnline.Difference, 2);
            Assert.Equal(10000.00, summaryOnline.TotalPaymentIn, 2);
        }

        // 3, 4, 5, 6. Disable sync/network, reopen in BOTH DSM Entry & View Shift Entries
        using (var offlineSp1 = BuildProvider(dbPath, syncEnabled: false))
        {
            var dsmService = offlineSp1.GetRequiredService<DsmEntryService>();
            var repo = offlineSp1.GetRequiredService<IDsmEntryRepository>();

            var full = (await repo.GetFullEntryAsync(entryId)).Data!;
            var vmReopened = offlineSp1.GetRequiredService<DsmEntryViewModel>();
            await vmReopened.HydrateFromEntryAsync(full);

            var shiftSummaries = (await dsmService.GetShiftEntrySummariesAsync(shiftId)).Data!;
            var summaryRow = shiftSummaries.First(s => s.DsmEntryId == entryId);

            Assert.Equal(-250.00, vmReopened.Difference, 2);
            Assert.Equal(vmReopened.Difference, summaryRow.Difference, 2);
            Assert.Equal(vmReopened.FinalAdjusted, summaryRow.TotalPaymentIn, 2);
            Assert.Equal(vmReopened.NetGrossSales, summaryRow.NetSales, 2);

            // 7 & 8. Modify offline: clear Cash2 to zero and update Oil sale in OilDefDailyLogs
            vmReopened.Cash2 = new CashDenomRow { CashType = "Cash2", OnTotalChanged = vmReopened.RecalculateAll }; // Cash2 cleared to 0 (-2000)
            vmReopened.RecalculateAll();
            Assert.Equal(-2250.00, vmReopened.Difference, 2);
            await vmReopened.SaveEntryCommand.ExecuteAsync(null);
            Assert.True(vmReopened.IsSaved, vmReopened.StatusMessage);

            using (var scope = offlineSp1.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
                var oilLog = await db.OilDefDailyLogs.FirstAsync(l => l.ShiftId == shiftId && l.ProductType == "Oil");
                oilLog.SoldQuantity = 3; // 3 * 200 = 600 (+400 oil -> Mismatch -2650.00)
                await db.SaveChangesAsync();
            }

            await vmReopened.HydrateFromEntryAsync((await repo.GetFullEntryAsync(entryId)).Data!);
            await vmReopened.LoadShiftEntriesCommand.ExecuteAsync(null);
            var afterOfflineEditSummary = vmReopened.ShiftEntries.First(s => s.DsmEntryId == entryId);
            Assert.Equal(-2650.00, vmReopened.Difference, 2);
            Assert.Equal(vmReopened.Difference, afterOfflineEditSummary.Difference, 2);
        }

        // 9 & 10. Simulate close and reopen app offline (brand-new ServiceProvider on same SQLite DB)
        using (var restartedSp = BuildProvider(dbPath, syncEnabled: false))
        {
            var dsmService = restartedSp.GetRequiredService<DsmEntryService>();
            var repo = restartedSp.GetRequiredService<IDsmEntryRepository>();
            var vmRestarted = restartedSp.GetRequiredService<DsmEntryViewModel>();

            await vmRestarted.HydrateFromEntryAsync((await repo.GetFullEntryAsync(entryId)).Data!);
            var summariesRestarted = (await dsmService.GetShiftEntrySummariesAsync(shiftId)).Data!;
            var rowRestarted = summariesRestarted.First(s => s.DsmEntryId == entryId);

            Assert.Equal(-2650.00, vmRestarted.Difference, 2);
            Assert.Equal(vmRestarted.Difference, rowRestarted.Difference, 2);
            Assert.Equal(vmRestarted.FinalAdjusted, rowRestarted.TotalPaymentIn, 2);
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(425.50)]
    [InlineData(-310.75)]
    public async Task BalancedPositiveAndNegativeMismatches_ZeroPhonePeCardAndOtp_AgreeBetweenDsmEntryAndShiftSummary(double delta)
    {
        var dbPath = CreateTempDbPath();
        var shiftDate = new DateTime(2026, 12, 9);
        const string shiftType = "A";

        using var sp = BuildProvider(dbPath, syncEnabled: false);
        var (shiftId, _, _) = await SeedStationCatalogAsync(sp, shiftDate, shiftType);

        var vm = sp.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = shiftDate;
        vm.SelectedShift = shiftType;
        vm.DsmName = "SignParityDsm";
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        await vm.RefreshOnNavigateAsync();

        var n1 = vm.NozzleReadings.First(n => n.NozzleNumber == 1);
        n1.OpeningReading = 1000;
        n1.ClosingReading = 1050; // 50 * 100 = 5000
        n1.Rate = 100;

        var n2 = vm.NozzleReadings.FirstOrDefault(n => n.NozzleNumber == 2);
        if (n2 != null)
        {
            n2.OpeningReading = 200;
            n2.ClosingReading = 200;
            n2.Rate = 100;
        }

        vm.PhonePeCardMorning = 1000;
        vm.Cash1 = new CashDenomRow { CashType = "Cash1", TotalAmount = 4000 + delta, OnTotalChanged = vm.RecalculateAll };
        vm.RecalculateAll();

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);

        var dsmService = sp.GetRequiredService<DsmEntryService>();
        var summary = (await dsmService.GetShiftEntrySummariesAsync(shiftId)).Data!.First(s => s.DsmEntryId == vm.EditingEntryId);

        Assert.Equal(delta, vm.Difference, 2);
        Assert.Equal(delta, summary.Difference, 2);
        Assert.Equal(5000.0 + delta, summary.TotalPaymentIn, 2);
    }
}
