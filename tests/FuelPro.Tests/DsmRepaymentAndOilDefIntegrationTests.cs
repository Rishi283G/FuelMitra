using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class DsmRepaymentAndOilDefIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly ServiceProvider _serviceProvider;
    private readonly OilDefApprovalAndPermissionsTests.TestSupabaseDsmService _supabaseService;
    private readonly IServiceProvider? _prevServices;
    private readonly string? _prevDbPath;

    public DsmRepaymentAndOilDefIntegrationTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _prevServices = App.Services;
        _prevDbPath = App.DbPath;

        _tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_RepayOilDefInt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "fuelPro.db");

        if (System.Windows.Application.Current == null)
        {
            new System.Windows.Application();
        }

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(
            options => options.UseSqlite($"Data Source={_dbPath};Default Timeout=5"),
            ServiceLifetime.Transient);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());

        services.AddSingleton<ICredentialFileService>(
            new LocalCredentialFileService(Path.Combine(_tempDir, "credentials")));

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
        services.AddTransient<IOilDefManagementService, OilDefManagementService>();
        services.AddTransient<DsmEntryService>();
        services.AddTransient<ShiftCalculationService>();
        services.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        services.AddSingleton<IOwnerCalculationService, OwnerCalculationService>();
        services.AddSingleton<ITidCalculationService, TidCalculationService>();
        services.AddScoped<IShiftAggregationService, ShiftAggregationService>();
        services.AddScoped<IReportService, ReportService>();
        services.AddTransient<IAgsInventoryService, MockAgsInventoryService>();
        services.AddTransient<IFinancialCalculationService, MockFinancialCalculationService>();

        services.AddTransient<PrintService>();
        services.AddTransient<ExcelExportService>();
        services.AddTransient<IAuditLogService, AuditLogService>();
        services.AddTransient<IDayLockService, DayLockService>();
        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();

        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<DsmSubmissionPollingService>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddSingleton<OilDefApprovalAndPermissionsTests.TestSupabaseDsmService>();
        services.AddSingleton<SupabaseDsmService>(sp => sp.GetRequiredService<OilDefApprovalAndPermissionsTests.TestSupabaseDsmService>());
        services.AddSingleton<DraftService>();

        services.AddTransient<DsmEntryViewModel>();
        services.AddTransient<DsmApprovalQueueViewModel>();
        services.AddTransient<FinalCalculationViewModel>();
        services.AddTransient<DayTotalViewModel>();

        _serviceProvider = services.BuildServiceProvider();
        _supabaseService = _serviceProvider.GetRequiredService<OilDefApprovalAndPermissionsTests.TestSupabaseDsmService>();

        typeof(App).GetProperty("Services")?.SetValue(null, _serviceProvider);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _dbPath);

        var now = DateTime.Now;
        PumpConfiguration.InitializeFromDb(new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 2, NozzleNumber = 4, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true, CreatedAt = now }
        });

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();

        db.Users.Add(new User
        {
            Username = "admin_test",
            PinHash = "hash",
            Role = "Manager",
            IsActive = true
        });
        db.CollectionTypes.AddRange(
            new CollectionTypeMaster { Code = "PHONEPE", DisplayName = "PhonePe", Category = "Online", HasTidBatch = true, HasOtp = true, DisplayOrder = 1, IsActive = true },
            new CollectionTypeMaster { Code = "MOBIKWIK", DisplayName = "Mobikwik", Category = "Online", HasTidBatch = true, HasOtp = false, DisplayOrder = 2, IsActive = true },
            new CollectionTypeMaster { Code = "GOOGLE_PAY", DisplayName = "Google Pay", Category = "Online", HasTidBatch = false, HasOtp = true, DisplayOrder = 3, IsActive = true },
            new CollectionTypeMaster { Code = "CASH_DEPOSIT", DisplayName = "Cash Deposit (Bank)", Category = "Cash", HasTidBatch = false, DisplayOrder = 4, IsActive = true }
        );
        db.Creditors.Add(new Creditor { Name = "RAJLAXMI TRANSPORT", IsActive = true });
        db.SaveChanges();

        var auth = _serviceProvider.GetRequiredService<AuthService>();
        var admin = db.Users.First(u => u.Username == "admin_test");
        typeof(AuthService).GetProperty(nameof(AuthService.CurrentUser))!.SetValue(auth, admin);
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        typeof(App).GetProperty("Services")?.SetValue(null, _prevServices);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _prevDbPath);
        _serviceProvider.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    [Fact]
    public async Task DebtorRepayment_Mobikwik100AndRepayment20_PreservesMobikwik100_AndReconcilesZeroMismatch()
    {
        var date = new DateTime(2026, 11, 28);

        using (var seedDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            seedDb.OpeningBalances.Add(new OpeningBalance
            {
                EntityType = "Debtor",
                EntityIdentifier = "RAJLAXMI TRANSPORT",
                Amount = 500.0,
                IsActive = true
            });
            await seedDb.SaveChangesAsync();
        }

        using var vm = new DsmEntryViewModel(_serviceProvider);
        await vm.LoadDynamicCollectionTypesAsync();
        vm.SelectedDate = date;
        vm.SelectedShift = "A";
        vm.DsmName = "Ramesh";
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);

        vm.NozzleReadings.Clear();
        vm.NozzleReadings.Add(new NozzleReadingRow
        {
            PumpId = 1,
            NozzleNumber = 1,
            FuelType = "MS-I",
            OpeningReading = 100.0,
            ClosingReading = 101.0,
            Rate = 80.0
        }); // ₹80 fuel sales

        vm.AddTidTransaction();
        var tidRow = vm.TidTransactions.Last();
        tidRow.CollectionTypeCode = "MOBIKWIK";
        tidRow.Amount = 100.0; // ₹80 fuel + ₹20 debtor repayment via MobiKwik
        var mobiRow = vm.DynamicCollections.First(d => string.Equals(d.Code, "MOBIKWIK", StringComparison.OrdinalIgnoreCase));

        vm.DebtorRepayments.Add(new DsmDebtorRepaymentRow
        {
            DebtorName = "RAJLAXMI TRANSPORT",
            PaymentMode = "Mobikwik",
            Amount = 20.0,
            Notes = "Mobikwik recovery",
            OnRowChanged = vm.RecalculateAll
        });
        vm.RecalculateAll();

        // 1. DSM Entry displays original ₹100 MobiKwik and ₹20 repayment with 0 mismatch
        Assert.Equal(100.0, mobiRow.Amount ?? 0, 2);
        Assert.Equal(80.0, vm.NetGrossSales, 2);
        Assert.Equal(100.0, vm.TotalPaymentIn, 2);
        Assert.Equal(100.0, vm.FinalAdjusted, 2);
        Assert.Equal(20.0, vm.SettledDebtorRepaymentsTotal, 2);
        Assert.Equal(0.0, vm.Difference, 2);

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);
        Assert.Equal(100.0, mobiRow.Amount ?? 0, 2);
        Assert.Equal(0.0, vm.Difference, 2);

        // Verify persisted DB records
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var entry = await db.DsmEntries.Include(e => e.PaymentCollection).ThenInclude(p => p!.Items).SingleAsync();
            Assert.Equal(80m, entry.GrossSales);
            Assert.Equal(100m, entry.TotalCollection);
            Assert.Equal(0m, entry.Mismatch);
            var mobiItem = entry.PaymentCollection!.Items.Single(i => i.CollectionTypeCode == "MOBIKWIK");
            Assert.Equal(100.0, mobiItem.Amount, 2);

            var rep = await db.CreditorRepayments.SingleAsync();
            Assert.Equal("RAJLAXMI TRANSPORT", rep.CreditorName);
            Assert.Equal("Mobikwik", rep.PaymentMode);
            Assert.Equal(20.0, rep.Amount, 2);
            Assert.True(DebtorRepaymentAccountingHelper.HasDsmOwnershipLineage(rep.ChequeNo));
        }

        // Verify Shift Total & Day Total reconcile cleanly with MobiKwik preserved at ₹100
        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = date;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(finalVm.CurrentReport);
        var shiftReport = finalVm.CurrentReport!;
        var shiftMobi = shiftReport.CollectionBreakdown.First(c => c.Category.Contains("Mobikwik", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(100.0, shiftMobi.Amount, 2);
        Assert.Equal(20.0, shiftMobi.RecoveryAmount, 2);
        Assert.Equal(80.0, shiftReport.ExpectedCollection, 2);
        Assert.Equal(80.0, shiftReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);
        Assert.Equal(20.0, shiftReport.DebtorRepaymentsTotal, 2);

        using var dayVm = new DayTotalViewModel();
        dayVm.SelectedPreset = "Custom";
        dayVm.StartDate = date;
        dayVm.EndDate = date;
        await dayVm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(dayVm.CurrentReport);
        Assert.Equal(100.0, dayVm.TotalDigital, 2); // MobiKwik preserved at ₹100
        Assert.Equal(-20.0, dayVm.DsmSettledRepaymentsTotal, 2);
        Assert.Equal(80.0, dayVm.GrossDaySaleTotal, 2);
        Assert.Equal(80.0, dayVm.ReconciliationTotalAmount, 2);
        Assert.Equal(0.0, dayVm.Difference, 2);
        Assert.True(dayVm.IsBalanced);

        // Verify Debtor outstanding balance decreases by ₹20 (500 - 20 = 480)
        using var debtorDb = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var ob = await debtorDb.OpeningBalances.SingleAsync();
        var repaymentsSum = await debtorDb.CreditorRepayments.SumAsync(r => r.Amount);
        Assert.Equal(480.0, ob.Amount - repaymentsSum, 2);
    }

    [Theory]
    [InlineData("Cash")]
    [InlineData("PhonePe")]
    [InlineData("Google Pay")]
    [InlineData("Mobikwik")]
    public void DebtorRepayment_AllPaymentTypes_PreserveCollectionAndReconcileZeroMismatch(string paymentMode)
    {
        var calcService = new DsmCalculationService();
        var dto = new DsmEntryDto
        {
            NozzleReadings = new List<NozzleReadingDto> { new() { Amount = 80m } },
            PaymentCollection = new PaymentCollectionDto
            {
                PhysicalCash = paymentMode == "Cash" ? 100m : 0m,
                PhonePe = paymentMode == "PhonePe" ? 100m : 0m,
                DynamicPayments = (paymentMode == "Google Pay" || paymentMode == "Mobikwik") ? 100m : 0m
            },
            SettledDebtorRepayments = 20m
        };

        var result = calcService.Calculate(dto);
        Assert.Equal(100m, result.TotalCollection);
        Assert.Equal(80m, result.NetGrossSales);
        Assert.Equal(20m, result.SettledDebtorRepayments);
        Assert.Equal(0m, result.Mismatch);
        Assert.True(result.IsBalanced);

        // Also check non-drawer Bank Transfer / Cheque does not offset DSM cash/digital collections
        Assert.False(DebtorRepaymentAccountingHelper.IsDrawerOrDigitalCollectionMode("Bank Transfer"));
        Assert.False(DebtorRepaymentAccountingHelper.IsDrawerOrDigitalCollectionMode("Cheque"));
        Assert.True(DebtorRepaymentAccountingHelper.IsDrawerOrDigitalCollectionMode(paymentMode));
    }

    [Fact]
    public async Task PwaOilDefAndApproval_CategoryFilter_AutoRate_StockDeduction_Idempotency_AndDsmEntrySummary()
    {
        var shiftDate = new DateTime(2026, 11, 29);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var oil = new ProductMaster { Id = 1, ProductName = "Castrol CRB 20W40", Category = "Oil", Unit = "Litre", DefaultSaleRate = 350, IsActive = true };
            var def = new ProductMaster { Id = 2, ProductName = "AdBlue 20L", Category = "DEF", Unit = "Bucket", DefaultSaleRate = 600, IsActive = true };
            db.ProductMasters.AddRange(oil, def);
            db.OilDefInventories.AddRange(
                new OilDefInventory { ProductId = 1, Year = shiftDate.Year, Month = shiftDate.Month, OpeningStock = 10.0 },
                new OilDefInventory { ProductId = 2, Year = shiftDate.Year, Month = shiftDate.Month, OpeningStock = 8.0 });
            await db.SaveChangesAsync();
        }

        // Verify DsmOilDefSaleRow Category -> FilteredProducts -> ProductId auto-populates Unit & Price
        var catalogVm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await catalogVm.LoadProductsAsync();
        var rowTest = new DsmOilDefSaleRow { Category = "Oil", Quantity = 2 };
        rowTest.AttachCatalog(catalogVm.AvailableProducts.ToList(), preserveValues: false);
        Assert.Single(rowTest.FilteredProducts);
        Assert.Equal("Castrol CRB 20W40", rowTest.ProductName);
        Assert.Equal(350.0, rowTest.Price);
        rowTest.Category = "DEF";
        Assert.Single(rowTest.FilteredProducts);
        Assert.Equal("AdBlue 20L", rowTest.ProductName);
        Assert.Equal(600.0, rowTest.Price);
        Assert.Equal("Bucket", rowTest.Unit);

        // PWA submits Fuel ₹1000 + Oil ₹700 (2 x 350), Manager adds DEF ₹600 (1 x 600), Cash = ₹2300
        var subId = Guid.NewGuid();
        var sub = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = "OilDsm",
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = 1,
            ShiftDate = shiftDate,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = JsonConvert.SerializeObject(new
            {
                oilDefSales = new[]
                {
                    new { productId = 1, productName = "Castrol CRB 20W40", category = "Oil", quantity = 2.0, price = 350.0, unit = "Litre" }
                }
            })
        };

        dynamic r1 = new ExpandoObject();
        r1.NozzleId = 1;
        r1.OpeningReading = 100.0;
        r1.ClosingReading = 110.0;
        r1.Rate = 100.0;
        r1.PumpId = 1;
        _supabaseService.CustomReadings[subId] = new List<dynamic> { r1 };

        dynamic coll = new ExpandoObject();
        coll.Cash = 2300.0; // 1000 fuel + 700 oil + 600 DEF
        coll.UPI = 0.0; coll.Card = 0.0; coll.PetroCard = 0.0; coll.CashDeposit = 0.0; coll.Others = 0.0;
        coll.Credit = 0.0; coll.Expense = 0.0; coll.ExpenseNotes = ""; coll.Short = 0.0; coll.Excess = 0.0;
        _supabaseService.CustomCollections[subId] = coll;

        var vm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await vm.RefreshQueueAsync();
        await vm.LoadProductsAsync();
        vm.PendingSubmissions.Add(sub);
        vm.SelectedSubmission = sub;
        await vm.ActiveDetailsLoadTask;

        vm.AddOilDefSaleCommand.Execute(null);
        Assert.Equal(2, vm.OilDefSales.Count);
        vm.OilDefSales[1].Category = "DEF";
        vm.OilDefSales[1].Quantity = 1.0;

        Assert.Equal(700.0, vm.OilSalesTotal, 2);
        Assert.Equal(600.0, vm.DefSalesTotal, 2);
        Assert.Equal(1300.0, vm.TotalOilDefSales, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);

        await vm.ApproveCommand.ExecuteAsync(null);

        int entryId;
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var entry = await db.DsmEntries.SingleAsync();
            entryId = entry.DsmEntryId;
            Assert.Equal(1000m, entry.GrossSales);
            Assert.Equal(2300m, entry.TotalCollection);
            Assert.Equal(0m, entry.Mismatch);

            var oilLog = await db.OilDefDailyLogs.SingleAsync(l => l.ProductId == 1);
            Assert.Equal(2.0, oilLog.SoldQuantity, 2);
            Assert.Equal(8.0, oilLog.RemainingStock, 2); // 10 - 2

            var defLog = await db.OilDefDailyLogs.SingleAsync(l => l.ProductId == 2);
            Assert.Equal(1.0, defLog.SoldQuantity, 2);
            Assert.Equal(7.0, defLog.RemainingStock, 2); // 8 - 1

            // Idempotency retry check: deterministic GUID does NOT deduct stock twice
            var oilGuid = DeterministicGuid.CreateOilDefSaleGuid(subId, 1, 0);
            var prod1 = await db.ProductMasters.FindAsync(1);
            var (retryLog, wasMapped) = await DsmOilDefSalePersistence.AddOrAccumulateForSubmissionAsync(
                db, oilGuid, entry.ShiftId, shiftDate, prod1!, 2.0, 350.0);
            Assert.True(wasMapped);
            Assert.Equal(2.0, retryLog.SoldQuantity, 2);
        }

        // DSM Entry View shows ONLY summary Oil Total & DEF Total with 0 mismatch
        var dsmRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        var loadedEntry = (await dsmRepo.GetFullEntryAsync(entryId)).Data!;
        using (var entryVm = new DsmEntryViewModel(_serviceProvider))
        {
            await entryVm.HydrateFromEntryAsync(loadedEntry);
            Assert.Equal(700.0, entryVm.OilSalesTotal, 2);
            Assert.Equal(600.0, entryVm.DefSalesTotal, 2);
            Assert.Equal(1300.0, entryVm.OilDefSalesTotal, 2);
            Assert.Equal(0.0, entryVm.Difference, 2);
        }

        // Shift Total & Day Total do NOT double-count Oil & DEF proceeds already inside Cash (2300)
        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = shiftDate;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);
        Assert.NotNull(finalVm.CurrentReport);
        Assert.Equal(1300.0, finalVm.CurrentReport!.OilDefSalesTotal, 2);
        Assert.Equal(2300.0, finalVm.CurrentReport.ExpectedCollection, 2);
        Assert.Equal(2300.0, finalVm.CurrentReport.ActualCollection, 2);
        Assert.Equal(0.0, finalVm.CurrentReport.Difference, 2);

        using var dayVm = new DayTotalViewModel();
        dayVm.SelectedPreset = "Custom";
        dayVm.StartDate = shiftDate;
        dayVm.EndDate = shiftDate;
        await dayVm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1300.0, dayVm.OilDefSalesTotal, 2);
        Assert.Equal(2300.0, dayVm.ReconciliationTotalAmount, 2);
        Assert.Equal(0.0, dayVm.Difference, 2);
    }

    [Fact]
    public async Task MultiDsmShift_OilDefSalesAttribution_IsolatesSubmissions_NoLeakage()
    {
        var shiftDate = new DateTime(2026, 11, 30);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.ProductMasters.Add(new ProductMaster { Id = 1, ProductName = "Castrol 1L", Category = "Oil", Unit = "Bottle", DefaultSaleRate = 350, IsActive = true });
            await db.SaveChangesAsync();
        }

        var sub1Id = Guid.NewGuid();
        var sub1 = new DsmPendingSubmission
        {
            Id = sub1Id,
            DsmName = "DSM One",
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = 1,
            ShiftDate = shiftDate,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = JsonConvert.SerializeObject(new
            {
                oilDefSales = new[] { new { productId = 1, productName = "Castrol 1L", category = "Oil", quantity = 2.0, price = 350.0, unit = "Bottle" } }
            })
        };
        dynamic r1 = new ExpandoObject(); r1.NozzleId = 1; r1.OpeningReading = 100.0; r1.ClosingReading = 110.0; r1.Rate = 100.0; r1.PumpId = 1;
        _supabaseService.CustomReadings[sub1Id] = new List<dynamic> { r1 };
        dynamic c1 = new ExpandoObject(); c1.Cash = 1700.0; c1.UPI = 0.0; c1.Card = 0.0; c1.PetroCard = 0.0; c1.CashDeposit = 0.0; c1.Others = 0.0; c1.Credit = 0.0; c1.Expense = 0.0; c1.ExpenseNotes = ""; c1.Short = 0.0; c1.Excess = 0.0;
        _supabaseService.CustomCollections[sub1Id] = c1;

        var sub2Id = Guid.NewGuid();
        var sub2 = new DsmPendingSubmission
        {
            Id = sub2Id,
            DsmName = "DSM Two",
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = 2,
            ShiftDate = shiftDate,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = "{}"
        };
        dynamic r2 = new ExpandoObject(); r2.NozzleId = 4; r2.OpeningReading = 200.0; r2.ClosingReading = 210.0; r2.Rate = 100.0; r2.PumpId = 2;
        _supabaseService.CustomReadings[sub2Id] = new List<dynamic> { r2 };
        dynamic c2 = new ExpandoObject(); c2.Cash = 1000.0; c2.UPI = 0.0; c2.Card = 0.0; c2.PetroCard = 0.0; c2.CashDeposit = 0.0; c2.Others = 0.0; c2.Credit = 0.0; c2.Expense = 0.0; c2.ExpenseNotes = ""; c2.Short = 0.0; c2.Excess = 0.0;
        _supabaseService.CustomCollections[sub2Id] = c2;

        var vm1 = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await vm1.RefreshQueueAsync();
        await vm1.LoadProductsAsync();
        vm1.PendingSubmissions.Add(sub1);
        vm1.SelectedSubmission = sub1;
        await vm1.ActiveDetailsLoadTask;
        await vm1.ApproveCommand.ExecuteAsync(null);

        var vm2 = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await vm2.RefreshQueueAsync();
        await vm2.LoadProductsAsync();
        vm2.PendingSubmissions.Add(sub2);
        vm2.SelectedSubmission = sub2;
        await vm2.ActiveDetailsLoadTask;
        if (vm2.HasContinuityWarnings) { vm2.OverrideContinuity = true; vm2.OverrideRemark = "Test"; }
        await vm2.ApproveCommand.ExecuteAsync(null);

        var dsmRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        using var inspectDb = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var entries = await inspectDb.DsmEntries.OrderBy(e => e.PumpId).ToListAsync();
        Assert.Equal(2, entries.Count);

        var e1 = (await dsmRepo.GetFullEntryAsync(entries[0].DsmEntryId)).Data!;
        var e2 = (await dsmRepo.GetFullEntryAsync(entries[1].DsmEntryId)).Data!;

        using var entryVm1 = new DsmEntryViewModel(_serviceProvider);
        await entryVm1.HydrateFromEntryAsync(e1);
        Assert.Equal(700.0, entryVm1.OilSalesTotal, 2);
        Assert.Equal(0.0, entryVm1.Difference, 2);

        using var entryVm2 = new DsmEntryViewModel(_serviceProvider);
        await entryVm2.HydrateFromEntryAsync(e2);
        Assert.Equal(0.0, entryVm2.OilSalesTotal, 2);
        Assert.Equal(0.0, entryVm2.DefSalesTotal, 2);
        Assert.Equal(0.0, entryVm2.Difference, 2);
    }

    [Fact]
    public async Task MixedScenario_FuelOilDefAndDebtorRepayment_ReconcilesCleanlyAcrossAllLayers()
    {
        var date = new DateTime(2026, 12, 1);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shift = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shift);
            var oil = new ProductMaster { Id = 1, ProductName = "Oil 1L", Category = "Oil", Unit = "Bottle", DefaultSaleRate = 350, IsActive = true };
            var def = new ProductMaster { Id = 2, ProductName = "DEF 10L", Category = "DEF", Unit = "Bucket", DefaultSaleRate = 600, IsActive = true };
            db.ProductMasters.AddRange(oil, def);
            await db.SaveChangesAsync();

            var subId = Guid.NewGuid();
            var entry = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                Shift = shift,
                DsmName = "DSM Mixed",
                PumpId = 1,
                GrossSales = 800m,
                TotalInDirect = 1950m,
                TotalCollection = 1950m, // 800 fuel + 350 oil + 600 DEF + 200 MobiKwik repayment
                Mismatch = 0m
            };
            db.DsmEntries.Add(entry);
            await db.SaveChangesAsync();

            db.NozzleReadings.Add(new NozzleReading { DsmEntryId = entry.DsmEntryId, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 108, Rate = 100, SaleLitres = 8, Amount = 800 });
            db.PaymentCollections.Add(new PaymentCollection
            {
                DsmEntryId = entry.DsmEntryId,
                Items = new List<PaymentCollectionItem> { new() { CollectionTypeCode = "MOBIKWIK", Amount = 1950, Slot = "Morning" } }
            });
            db.OilDefDailyLogs.AddRange(
                new OilDefDailyLog { LogDate = date, ShiftId = shift.ShiftId, ProductId = 1, ProductType = "Oil", SoldQuantity = 1, OverrideSaleRate = 350 },
                new OilDefDailyLog { LogDate = date, ShiftId = shift.ShiftId, ProductId = 2, ProductType = "DEF", SoldQuantity = 1, OverrideSaleRate = 600 });
            db.CreditorRepayments.Add(new CreditorRepayment
            {
                RepaymentDate = date,
                ShiftNumber = "A",
                CreditorName = "RAJLAXMI TRANSPORT",
                PaymentMode = "Mobikwik",
                Amount = 200,
                ChequeNo = $"[Entry:{entry.DsmEntryId}:0] DSM: DSM Mixed"
            });
            await db.SaveChangesAsync();
        }

        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = date;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(finalVm.CurrentReport);
        var report = finalVm.CurrentReport!;
        var mobiRow = report.CollectionBreakdown.First(c => c.Category.Contains("Mobikwik", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1950.0, mobiRow.Amount, 2);
        Assert.Equal(200.0, mobiRow.RecoveryAmount, 2);
        Assert.Equal(1750.0, report.ExpectedCollection, 2); // 800 fuel + 950 Oil/DEF
        Assert.Equal(1750.0, report.ActualCollection, 2);   // 1950 MobiKwik - 200 settled repayment
        Assert.Equal(0.0, report.Difference, 2);
        Assert.True(report.IsBalanced);
    }

    [Fact]
    public async Task OilDefApproval_RollbackOnRunningBalanceFailure_LeavesNoPartialRecords()
    {
        var shiftDate = new DateTime(2026, 12, 01);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.ProductMasters.Add(new ProductMaster { Id = 1, ProductName = "Castrol CRB 20W40", Category = "Oil", Unit = "Litre", DefaultSaleRate = 350, IsActive = true });
            db.OilDefInventories.Add(new OilDefInventory { ProductId = 1, Year = shiftDate.Year, Month = shiftDate.Month, OpeningStock = 10.0 });
            await db.SaveChangesAsync();

            // Simulate an inventory balance recalculation failure during ApproveAsync's RecalculateRunningBalancesAsync UPDATE
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TRIGGER trg_fail_oildef_update
                BEFORE UPDATE ON OilDefDailyLogs
                BEGIN
                    SELECT RAISE(ABORT, 'Simulated inventory recalculation failure');
                END;");
        }

        var subId = Guid.NewGuid();
        var sub = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = "RollbackDsm",
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = 1,
            ShiftDate = shiftDate,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = JsonConvert.SerializeObject(new
            {
                oilDefSales = new[]
                {
                    new { productId = 1, productName = "Castrol CRB 20W40", category = "Oil", quantity = 2.0, price = 350.0, unit = "Litre" }
                },
                debtorRepayments = new[]
                {
                    new { creditorName = "RAJLAXMI TRANSPORT", paymentMode = "Mobikwik", amount = 20.0, notes = "Mobi recovery" }
                }
            })
        };

        dynamic r1 = new ExpandoObject();
        r1.NozzleId = 1;
        r1.OpeningReading = 100.0;
        r1.ClosingReading = 101.0;
        r1.Rate = 80.0;
        r1.PumpId = 1;
        _supabaseService.CustomReadings[subId] = new List<dynamic> { r1 };

        dynamic coll = new ExpandoObject();
        coll.Cash = 800.0;
        coll.UPI = 0.0; coll.Card = 0.0; coll.PetroCard = 0.0; coll.CashDeposit = 0.0; coll.Others = 0.0;
        coll.Credit = 0.0; coll.Expense = 0.0; coll.ExpenseNotes = ""; coll.Short = 0.0; coll.Excess = 0.0;
        _supabaseService.CustomCollections[subId] = coll;

        var vm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await vm.RefreshQueueAsync();
        await vm.LoadProductsAsync();
        vm.PendingSubmissions.Add(sub);
        vm.SelectedSubmission = sub;
        await vm.ActiveDetailsLoadTask;

        await vm.ApproveCommand.ExecuteAsync(null);

        using (var verifyDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            Assert.Empty(await verifyDb.DsmEntries.ToListAsync());
            Assert.Empty(await verifyDb.OilDefDailyLogs.ToListAsync());
            Assert.Empty(await verifyDb.CreditorRepayments.ToListAsync());
            Assert.Empty(await verifyDb.DsmApprovalAudits.ToListAsync());
            Assert.Empty(await verifyDb.SyncIdMappings.ToListAsync());

            await verifyDb.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS trg_fail_oildef_update;");
        }
    }

    [Fact]
    public async Task OilDefApproval_PostApprovalEditAuditAndPrint_UpdatesDsmEntrySummary_AndPreservesAuditHistory()
    {
        var shiftDate = new DateTime(2026, 12, 02);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.ProductMasters.AddRange(
                new ProductMaster { Id = 1, ProductName = "Castrol CRB 20W40", Category = "Oil", Unit = "Litre", DefaultSaleRate = 350, IsActive = true },
                new ProductMaster { Id = 2, ProductName = "AdBlue 20L", Category = "DEF", Unit = "Bucket", DefaultSaleRate = 600, IsActive = true });
            db.OilDefInventories.AddRange(
                new OilDefInventory { ProductId = 1, Year = shiftDate.Year, Month = shiftDate.Month, OpeningStock = 15.0 },
                new OilDefInventory { ProductId = 2, Year = shiftDate.Year, Month = shiftDate.Month, OpeningStock = 10.0 });
            await db.SaveChangesAsync();
        }

        var subId = Guid.NewGuid();
        var sub = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = "AuditDsm",
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = 1,
            ShiftDate = shiftDate,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = JsonConvert.SerializeObject(new
            {
                oilDefSales = new[]
                {
                    new { productId = 1, productName = "Castrol CRB 20W40", category = "Oil", quantity = 2.0, price = 350.0, unit = "Litre" }
                },
                debtorRepayments = new[]
                {
                    new { creditorName = "RAJLAXMI TRANSPORT", paymentMode = "Mobikwik", amount = 20.0, notes = "Mobi recovery" }
                }
            })
        };

        dynamic r1 = new ExpandoObject();
        r1.NozzleId = 1;
        r1.OpeningReading = 100.0;
        r1.ClosingReading = 101.0;
        r1.Rate = 80.0;
        r1.PumpId = 1;
        _supabaseService.CustomReadings[subId] = new List<dynamic> { r1 };

        dynamic coll = new ExpandoObject();
        coll.Cash = 700.0; // Oil
        coll.UPI = 0.0; coll.Card = 0.0; coll.PetroCard = 0.0; coll.CashDeposit = 0.0; coll.Others = 100.0; // 80 fuel + 20 MobiKwik repayment
        coll.Credit = 0.0; coll.Expense = 0.0; coll.ExpenseNotes = ""; coll.Short = 0.0; coll.Excess = 0.0;
        _supabaseService.CustomCollections[subId] = coll;

        var approvalVm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await approvalVm.RefreshQueueAsync();
        await approvalVm.LoadProductsAsync();
        approvalVm.PendingSubmissions.Add(sub);
        approvalVm.SelectedSubmission = sub;
        await approvalVm.ActiveDetailsLoadTask;
        await approvalVm.ApproveCommand.ExecuteAsync(null);

        int entryId;
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var audit = await db.DsmApprovalAudits.SingleAsync();
            Assert.Equal(subId, audit.SubmissionId);
            var entry = await db.DsmEntries.SingleAsync();
            entryId = entry.DsmEntryId;
            var oilSyncMap = await db.SyncIdMappings.SingleOrDefaultAsync(m => m.TableName == "OilDefDailyLogs");
            Assert.NotNull(oilSyncMap);
        }

        // Load into DsmEntryViewModel before post-approval edit (verifying initial ₹700 Oil + ₹20 repayment)
        using var entryVm = new DsmEntryViewModel(_serviceProvider);
        await entryVm.LoadDynamicCollectionTypesAsync();
        using (var loadDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var persisted = await loadDb.DsmEntries
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
                .SingleAsync(e => e.DsmEntryId == entryId);
            await entryVm.HydrateFromEntryAsync(persisted);
        }
        Assert.Equal(700.0, entryVm.OilSalesTotal, 2);

        // Edit the approved OilDefDailyLog (2 -> 3 litres @ 350 = 1050) and fire InventoryChanged
        using (var editDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var oilLog = await editDb.OilDefDailyLogs.SingleAsync(l => l.ProductId == 1);
            oilLog.SoldQuantity = 3.0;
            oilLog.RemainingStock = 12.0; // 15 - 3
            await editDb.SaveChangesAsync();
            DsmEntryService.RaiseInventoryChanged();
        }

        // Wait briefly for DsmEntryViewModel's InventoryChanged subscription to refresh Oil/DEF totals
        for (int i = 0; i < 20 && Math.Abs(entryVm.OilSalesTotal - 1050.0) > 0.01; i++)
        {
            await Task.Delay(50);
        }
        if (Math.Abs(entryVm.OilSalesTotal - 1050.0) > 0.01)
        {
            // If xUnit resumed on a ThreadPool worker without a WPF Dispatcher message pump,
            // verify re-hydrating the persisted entry reflects the updated Oil/DEF log cleanly.
            using var reloadDb = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var reloaded = await reloadDb.DsmEntries
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
                .SingleAsync(e => e.DsmEntryId == entryId);
            await entryVm.HydrateFromEntryAsync(reloaded);
        }

        Assert.Equal(1050.0, entryVm.OilSalesTotal, 2);
        Assert.Equal(0.0, entryVm.DefSalesTotal, 2);
        Assert.Equal(1050.0, entryVm.OilDefSalesTotal, 2);
        Assert.Equal(20.0, entryVm.SettledDebtorRepaymentsTotal, 2);

        using (var checkDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var auditCount = await checkDb.DsmApprovalAudits.CountAsync();
            Assert.Equal(1, auditCount);
        }

        // Verify print templates contain expected binding placeholders
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dsmTemplate = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "DsmSheetPrintTemplate.html"));
        var shiftTemplate = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "FinalCalculationPrintTemplate.html"));
        var dayTemplate = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "DayTotalPrintTemplate.html"));

        Assert.Contains("settledDebtorRepayments", dsmTemplate);
        Assert.Contains("oilTotal", dsmTemplate);
        Assert.Contains("defTotal", dsmTemplate);
        Assert.Contains("indexOf('recoveries') !== -1", shiftTemplate);
        Assert.Contains("indexOf('recoveries') !== -1", dayTemplate);
    }

    [Fact]
    public async Task MixedCase_Fuel80_OilDef50_Mobikwik100With20Repayment_Cash50_ZeroMismatchAcrossAllLayersAndPrints()
    {
        var shiftDate = new DateTime(2026, 12, 03);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.OpeningBalances.Add(new OpeningBalance
            {
                EntityType = "Debtor",
                EntityIdentifier = "RAJLAXMI TRANSPORT",
                Amount = 500.0,
                IsActive = true
            });
            db.ProductMasters.Add(new ProductMaster
            {
                Id = 1,
                ProductName = "Servo 20W40 150ml",
                Category = "Oil",
                Unit = "Bottle",
                DefaultSaleRate = 50.0,
                IsActive = true
            });
            db.OilDefInventories.Add(new OilDefInventory
            {
                ProductId = 1,
                Year = shiftDate.Year,
                Month = shiftDate.Month,
                OpeningStock = 10.0
            });
            await db.SaveChangesAsync();
        }

        // 1. Calculation core check (matches PWA & Desktop calculation math)
        var coreCalc = new DsmCalculationService().Calculate(new DsmEntryDto
        {
            NozzleReadings = new List<NozzleReadingDto> { new() { Amount = 80m } },
            PaymentCollection = new PaymentCollectionDto { PhysicalCash = 50m, DynamicPayments = 100m },
            ProductSales = 50m,
            SettledDebtorRepayments = 20m
        });
        Assert.Equal(150m, coreCalc.TotalCollection);
        Assert.Equal(80m, coreCalc.NetGrossSales);
        Assert.Equal(20m, coreCalc.SettledDebtorRepayments);
        Assert.Equal(0m, coreCalc.Mismatch);

        // 2. PWA submission -> Approval Queue
        var subId = Guid.NewGuid();
        var sub = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = "MixedCaseDsm",
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = 1,
            ShiftDate = shiftDate,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = JsonConvert.SerializeObject(new
            {
                formatVersion = 3,
                oilDefSales = new[]
                {
                    new { productId = 1, productName = "Servo 20W40 150ml", category = "Oil", quantity = 1.0, price = 50.0, unit = "Bottle" }
                },
                debtorRepayments = new[]
                {
                    new { creditorName = "RAJLAXMI TRANSPORT", paymentMode = "Mobikwik", amount = 20.0, notes = "Mobi recovery" }
                }
            })
        };

        dynamic r1 = new ExpandoObject();
        r1.NozzleId = 1;
        r1.OpeningReading = 100.0;
        r1.ClosingReading = 101.0;
        r1.Rate = 80.0;
        r1.PumpId = 1;
        _supabaseService.CustomReadings[subId] = new List<dynamic> { r1 };

        dynamic coll = new ExpandoObject();
        coll.Cash = 50.0;
        coll.UPI = 0.0;
        coll.Card = 0.0;
        coll.PetroCard = 0.0;
        coll.CashDeposit = 0.0;
        coll.Others = 0.0;
        coll.Credit = 0.0;
        coll.Expense = 0.0;
        coll.ExpenseNotes = "";
        coll.Short = 0.0;
        coll.Excess = 0.0;
        coll.DynamicCollections = new Dictionary<string, double> { ["MOBIKWIK"] = 100.0 };
        _supabaseService.CustomCollections[subId] = coll;

        var queueVm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await queueVm.RefreshQueueAsync();
        await queueVm.LoadProductsAsync();
        queueVm.PendingSubmissions.Add(sub);
        queueVm.SelectedSubmission = sub;
        await queueVm.ActiveDetailsLoadTask;

        // Explicitly ensure Cash=50 and MobiKwik=100 (via TID transaction) in queue before approval
        queueVm.CashAmount = 50.0;
        queueVm.ManualTidTransactions.Clear();
        queueVm.ManualTidTransactions.Add(new DsmCardSwipeRow
        {
            TransactionId = Guid.NewGuid().ToString("D"),
            Mode = "MOBIKWIK",
            Amount = 100.0,
            Slot = "Morning"
        });
        typeof(DsmApprovalQueueViewModel).GetMethod("RecalculateTotals", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(queueVm, null);

        Assert.Equal(50.0, queueVm.OilSalesTotal, 2);
        Assert.Equal(20.0, queueVm.SettledDebtorRepaymentsTotal, 2);
        Assert.Equal(150.0, queueVm.TotalCollections, 2);
        Assert.Equal(0.0, queueVm.MismatchAmount, 2);

        await queueVm.ApproveCommand.ExecuteAsync(null);

        // 3. Hydrate into DSM Entry and verify
        int entryId;
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var entry = await db.DsmEntries
                .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
                .SingleAsync();
            entryId = entry.DsmEntryId;
            Assert.Equal(80m, entry.GrossSales);
            Assert.Equal(150m, entry.TotalCollection);
            Assert.Equal(0m, entry.Mismatch);
            Assert.Equal(100.0, entry.PaymentCollection!.Items.Single(i => i.CollectionTypeCode == "MOBIKWIK").Amount, 2);

            var oilLog = await db.OilDefDailyLogs.SingleAsync();
            Assert.Equal(1.0, oilLog.SoldQuantity, 2);
            Assert.Equal(9.0, oilLog.RemainingStock, 2);
        }

        using var entryVm = new DsmEntryViewModel(_serviceProvider);
        await entryVm.LoadDynamicCollectionTypesAsync();
        using (var loadDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var persisted = await loadDb.DsmEntries
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
                .Include(e => e.CashDenominations)
                .SingleAsync(e => e.DsmEntryId == entryId);
            await entryVm.HydrateFromEntryAsync(persisted);
        }

        Assert.Equal(100.0, entryVm.DynamicCollections.First(d => d.Code == "MOBIKWIK").Amount ?? 0, 2);
        Assert.Equal(50.0, entryVm.Cash2.TotalAmount, 2);
        Assert.Equal(50.0, entryVm.OilSalesTotal, 2);
        Assert.Equal(20.0, entryVm.SettledDebtorRepaymentsTotal, 2);
        Assert.Equal(150.0, entryVm.FinalAdjusted, 2);
        Assert.Equal(0.0, entryVm.Difference, 2);

        // 4. Shift Total verification
        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = shiftDate;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);
        var shiftReport = finalVm.CurrentReport!;
        Assert.Equal(130.0, shiftReport.ExpectedCollection, 2); // 80 fuel + 50 Oil/DEF
        Assert.Equal(130.0, shiftReport.ActualCollection, 2);   // 150 collections - 20 settled repayment
        Assert.Equal(0.0, shiftReport.Difference, 2);
        Assert.True(shiftReport.IsBalanced);
        Assert.Equal(20.0, shiftReport.DsmSettledRepaymentsTotal, 2);
        var shiftOffset = shiftReport.CollectionBreakdown.First(c => c.Category == "DSM Debtor Recoveries Offset");
        Assert.Equal(-20.0, shiftOffset.Amount, 2);
        var shiftMobi = shiftReport.CollectionBreakdown.First(c => c.Category.Contains("Mobikwik", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(100.0, shiftMobi.Amount, 2);
        Assert.Equal(20.0, shiftMobi.RecoveryAmount, 2);
        var shiftOil = shiftReport.CollectionBreakdown.First(c => c.Category == "Oil & DEF Sales");
        Assert.Equal(50.0, shiftOil.Amount, 2);
        Assert.True(shiftOil.IsInformational);

        // 5. Day Total verification
        using var dayVm = new DayTotalViewModel();
        dayVm.SelectedPreset = "Custom";
        dayVm.StartDate = shiftDate;
        dayVm.EndDate = shiftDate;
        await dayVm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(100.0, dayVm.TotalDigital, 2);
        Assert.Equal(50.0, dayVm.TotalCash, 2);
        Assert.Equal(-20.0, dayVm.DsmSettledRepaymentsTotal, 2);
        Assert.Equal(130.0, dayVm.GrossDaySaleTotal, 2);
        Assert.Equal(130.0, dayVm.ReconciliationTotalAmount, 2);
        Assert.Equal(0.0, dayVm.Difference, 2);
        Assert.True(dayVm.IsBalanced);

        // 6. Print data & HTML payload injection parity
        var printData = new DsmSheetPrintData
        {
            StationName = "Mitali Service Station",
            Date = shiftDate.ToString("dd/MM/yyyy"),
            Shift = "A",
            DsmName = "MixedCaseDsm",
            PumpNo = "1",
            NozzleRows = new List<DsmNozzlePrintRow> { new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 101, SaleLitres = 1, Rate = 80, Amount = 80 } },
            Reconciliation = new DsmReconciliationPrintBlock
            {
                GrossSales = 80,
                TotalSales = 80,
                OilTotal = entryVm.OilSalesTotal,
                DefTotal = entryVm.DefSalesTotal,
                OilDefSalesTotal = entryVm.OilDefSalesTotal,
                SettledDebtorRepayments = entryVm.SettledDebtorRepaymentsTotal,
                DebtorRepaymentsAdded = 20,
                ExpectedGrossAmount = 150,
                TotalCollection = 150,
                Mismatch = 0
            },
            CollectionBreakdown = new List<CollectionCategoryDto>
            {
                new() { Category = "Mobikwik", Amount = 100 },
                new() { Category = "Cash", Amount = 50 }
            }
        };
        Assert.True(PrintService.ValidateDsmSheetReadiness(printData).IsReady);

        var camelOpts = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dsmTemplate = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "DsmSheetPrintTemplate.html"));
        var shiftTemplate = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "FinalCalculationPrintTemplate.html"));
        var dayTemplate = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "DayTotalPrintTemplate.html"));

        var dsmHtml = dsmTemplate.Replace("/* INJECT_JSON_HERE */{}", System.Text.Json.JsonSerializer.Serialize(printData, camelOpts));
        var shiftHtml = shiftTemplate.Replace("/* INJECT_JSON_HERE */{}", System.Text.Json.JsonSerializer.Serialize(shiftReport, camelOpts));
        var dayHtml = dayTemplate.Replace("/* INJECT_JSON_HERE */{}", System.Text.Json.JsonSerializer.Serialize(dayVm.CurrentReport!, camelOpts));

        Assert.Contains("\"settledDebtorRepayments\":20", dsmHtml);
        Assert.Contains("\"oilTotal\":50", dsmHtml);
        Assert.Contains("\"expectedGrossAmount\":150", dsmHtml);
        Assert.Contains("\"mismatch\":0", dsmHtml);
        Assert.Contains("DSM Debtor Recoveries Offset", shiftHtml);
        Assert.Contains("\"dsmSettledRepaymentsTotal\":20", shiftHtml);
        Assert.Contains("DSM Debtor Recoveries Offset", dayHtml);
        Assert.Contains("\"dsmSettledRepaymentsTotal\":20", dayHtml);
    }

    [Fact]
    public async Task OilDef_EndToEndSync_PwaApprove_RepeatedPushPull_ApprovalRetry_NoDuplicateInventoryDeductions()
    {
        var shiftDate = new DateTime(2026, 12, 04);
        var fakeCloud = new StatefulFakeSupabaseHandler();
        var syncHttp = new SupabaseHttpClient(new HttpClient(fakeCloud));
        var syncConfig = _serviceProvider.GetRequiredService<SyncConfigService>();
        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-api-key",
            StationId = "MITALI-TEST-01",
            MachineId = "DESKTOP-TEST-01"
        };
        await syncConfig.SaveSettingsAsync(settings);
        syncHttp.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

        var syncEngine = new SyncEngine(_serviceProvider, syncHttp);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.ProductMasters.Add(new ProductMaster
            {
                Id = 1,
                ProductName = "Castrol CRB 20W40",
                Category = "Oil",
                Unit = "Litre",
                DefaultSaleRate = 350.0,
                IsActive = true
            });
            db.OilDefInventories.Add(new OilDefInventory
            {
                ProductId = 1,
                Year = shiftDate.Year,
                Month = shiftDate.Month,
                OpeningStock = 20.0
            });
            await db.SaveChangesAsync();
        }

        // 1. PWA submission with 2L Oil sale
        var subId = Guid.NewGuid();
        var sub = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = "SyncOilDsm",
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = 1,
            ShiftDate = shiftDate,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = JsonConvert.SerializeObject(new
            {
                oilDefSales = new[]
                {
                    new { productId = 1, productName = "Castrol CRB 20W40", category = "Oil", quantity = 2.0, price = 350.0, unit = "Litre" }
                }
            })
        };

        dynamic r1 = new ExpandoObject();
        r1.NozzleId = 1;
        r1.OpeningReading = 200.0;
        r1.ClosingReading = 210.0;
        r1.Rate = 100.0;
        r1.PumpId = 1;
        _supabaseService.CustomReadings[subId] = new List<dynamic> { r1 };

        dynamic coll = new ExpandoObject();
        coll.Cash = 1700.0; // 1000 fuel + 700 oil
        coll.UPI = 0.0; coll.Card = 0.0; coll.PetroCard = 0.0; coll.CashDeposit = 0.0; coll.Others = 0.0;
        coll.Credit = 0.0; coll.Expense = 0.0; coll.ExpenseNotes = ""; coll.Short = 0.0; coll.Excess = 0.0;
        _supabaseService.CustomCollections[subId] = coll;

        var approvalVm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await approvalVm.RefreshQueueAsync();
        await approvalVm.LoadProductsAsync();
        approvalVm.PendingSubmissions.Add(sub);
        approvalVm.SelectedSubmission = sub;
        await approvalVm.ActiveDetailsLoadTask;

        // 2. Desktop Approval -> creates Shift, DsmEntry, OilDefDailyLog (Sold=2, Remaining=18)
        await approvalVm.ApproveCommand.ExecuteAsync(null);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var initialLog = await db.OilDefDailyLogs.SingleAsync();
            Assert.Equal(2.0, initialLog.SoldQuantity, 2);
            Assert.Equal(18.0, initialLog.RemainingStock, 2);
            Assert.Contains($"[Sub:{subId:N}]", initialLog.Remarks);
        }

        // 3. Repeated Push / Pull cycles
        var pushMethod = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(SyncSettings) }, null)!;
        var pullMethod = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(SyncSettings), typeof(bool) }, null)!;

        await (Task)pushMethod.Invoke(syncEngine, new object[] { settings })!;
        await (Task)pullMethod.Invoke(syncEngine, new object[] { settings, true })!;
        await (Task)pushMethod.Invoke(syncEngine, new object[] { settings })!;
        await (Task)pullMethod.Invoke(syncEngine, new object[] { settings, true })!;

        var cloudLogsAfterSync = fakeCloud.GetRows("OilDefDailyLogs");
        Assert.Single(cloudLogsAfterSync);
        Assert.Equal(2.0, cloudLogsAfterSync[0]["SoldQuantity"]!.Value<double>(), 2);
        Assert.Equal(18.0, cloudLogsAfterSync[0]["RemainingStock"]!.Value<double>(), 2);

        // 4. Approval retry on same submission + another Push/Pull cycle -> must NOT duplicate deductions
        await approvalVm.ApproveCommand.ExecuteAsync(null);
        await (Task)pushMethod.Invoke(syncEngine, new object[] { settings })!;
        await (Task)pullMethod.Invoke(syncEngine, new object[] { settings, true })!;

        // 5. Final stock & sync verification
        Assert.Single(fakeCloud.GetRows("OilDefDailyLogs"));
        using (var finalDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var finalLogs = await finalDb.OilDefDailyLogs.ToListAsync();
            Assert.Single(finalLogs);
            Assert.Equal(2.0, finalLogs[0].SoldQuantity, 2);
            Assert.Equal(18.0, finalLogs[0].RemainingStock, 2);

            var mappings = await finalDb.SyncIdMappings.Where(m => m.TableName == "OilDefDailyLogs").ToListAsync();
            Assert.Single(mappings);
            Assert.Equal(cloudLogsAfterSync[0]["SyncGuid"]!.ToString(), mappings[0].RemoteGuid);

            var unsyncedLogs = await finalDb.SyncChangeLogs.Where(c => c.TableName == "OilDefDailyLogs" && !c.IsSynced).ToListAsync();
            Assert.Empty(unsyncedLogs);
        }
    }

    private sealed class StatefulFakeSupabaseHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);

        public List<JObject> GetRows(string table) =>
            _tables.TryGetValue(table, out var list) ? list.Select(r => (JObject)r.DeepClone()).ToList() : new List<JObject>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = request.RequestUri?.Query ?? string.Empty;

            if (path.Contains("/rest/v1/rpc/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
                };
            }

            const string prefix = "/rest/v1/";
            var idx = path.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
                };
            }

            var table = path[(idx + prefix.Length)..].Trim('/');
            var rows = _tables.GetOrAdd(table, _ => new List<JObject>());
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;

            if (request.Method == HttpMethod.Get)
            {
                var snapshot = new JArray(rows.Select(r => (JObject)r.DeepClone()));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(snapshot.ToString(Formatting.None), Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Post)
            {
                var token = string.IsNullOrWhiteSpace(body) ? new JArray() : JToken.Parse(body);
                var items = token is JArray arr ? arr.OfType<JObject>() : token is JObject obj ? new[] { obj } : Enumerable.Empty<JObject>();
                var inserted = new JArray();
                foreach (var item in items)
                {
                    var clone = (JObject)item.DeepClone();
                    var guid = clone["SyncGuid"]?.ToString();
                    lock (rows)
                    {
                        var existingIdx = string.IsNullOrEmpty(guid)
                            ? -1
                            : rows.FindIndex(r => string.Equals(r["SyncGuid"]?.ToString(), guid, StringComparison.OrdinalIgnoreCase));
                        if (existingIdx >= 0)
                        {
                            rows[existingIdx] = clone;
                        }
                        else
                        {
                            rows.Add(clone);
                        }
                    }
                    inserted.Add((JObject)clone.DeepClone());
                }

                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(inserted.ToString(Formatting.None), Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Patch)
            {
                var patch = string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
                var syncGuidFilter = ExtractFilterValue(query, "SyncGuid=eq.");
                var updated = new JArray();
                lock (rows)
                {
                    foreach (var row in rows)
                    {
                        if (syncGuidFilter == null || string.Equals(row["SyncGuid"]?.ToString(), syncGuidFilter, StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var prop in patch.Properties())
                            {
                                row[prop.Name] = prop.Value;
                            }
                            updated.Add((JObject)row.DeepClone());
                        }
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(updated.ToString(Formatting.None), Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        }

        private static string? ExtractFilterValue(string query, string key)
        {
            var idx = query.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            var start = idx + key.Length;
            var end = query.IndexOf('&', start);
            var raw = end < 0 ? query[start..] : query[start..end];
            return Uri.UnescapeDataString(raw);
        }
    }
}

