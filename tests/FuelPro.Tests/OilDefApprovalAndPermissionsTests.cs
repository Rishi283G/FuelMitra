using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class OilDefApprovalAndPermissionsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly ServiceProvider _serviceProvider;
    private readonly IServiceProvider? _prevServices;
    private readonly string? _prevDbPath;
    private readonly TestSupabaseDsmService _supabaseService;

    public OilDefApprovalAndPermissionsTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _prevServices = App.Services;
        _prevDbPath = App.DbPath;

        _tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_OilDefApprovalPerm_" + Guid.NewGuid().ToString("N"));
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
        services.AddSingleton<TestSupabaseDsmService>();
        services.AddSingleton<SupabaseDsmService>(sp => sp.GetRequiredService<TestSupabaseDsmService>());
        services.AddSingleton<DraftService>();

        services.AddTransient<DsmApprovalQueueViewModel>();
        services.AddTransient<OilDefDailyLogViewModel>();
        services.AddTransient<OilDefInventoryViewModel>();
        services.AddTransient<OilDefSummaryViewModel>();
        services.AddTransient<FinalCalculationViewModel>();
        services.AddTransient<DayTotalViewModel>();

        _serviceProvider = services.BuildServiceProvider();
        _supabaseService = _serviceProvider.GetRequiredService<TestSupabaseDsmService>();

        typeof(App).GetProperty("Services")?.SetValue(null, _serviceProvider);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _dbPath);

        var now = DateTime.Now;
        PumpConfiguration.InitializeFromDb(new List<PumpMapping>
        {
            new PumpMapping { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new PumpMapping { PumpId = 1, NozzleNumber = 2, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true, CreatedAt = now },
            new PumpMapping { PumpId = 2, NozzleNumber = 4, FuelType = "MS-II", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
        });

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();
        SeedUsers(db);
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
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    private static void SeedUsers(FuelProDbContext db)
    {
        db.Users.AddRange(
            new User { Username = "admin_user", Role = "Admin", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), IsActive = true },
            new User { Username = "manager_user", Role = "Manager", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), IsActive = true },
            new User { Username = "owner_user", Role = "Owner", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), IsActive = true });
        db.SaveChanges();
    }

    private async Task<AuthService> LoginAsync(string username)
    {
        var auth = _serviceProvider.GetRequiredService<AuthService>();
        var result = await auth.LoginAsync(username, "1234");
        Assert.True(result.Success, result.Error);
        return auth;
    }

    private async Task<List<ProductMaster>> SeedProductsAsync(params (int id, string name, string category, string unit, double rate)[] items)
    {
        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var list = new List<ProductMaster>();
        foreach (var item in items)
        {
            var prod = new ProductMaster
            {
                Id = item.id,
                ProductName = item.name,
                Category = item.category,
                Unit = item.unit,
                DefaultSaleRate = item.rate,
                IsActive = true
            };
            db.ProductMasters.Add(prod);
            list.Add(prod);
        }
        await db.SaveChangesAsync();
        return list;
    }

    private static DsmPendingSubmission BuildSubmission(
        Guid subId,
        DateTime date,
        string shiftType,
        int pumpId,
        string dsmName,
        params object[] oilDefSales)
    {
        var metadata = new
        {
            fuelRates = new Dictionary<string, double> { { "MS-I", 100.0 }, { "HSD", 90.0 }, { "MS-II", 100.0 } },
            oilDefSales
        };

        return new DsmPendingSubmission
        {
            Id = subId,
            DsmName = dsmName,
            DsmUserId = Guid.NewGuid().ToString(),
            PumpId = pumpId,
            ShiftDate = date.Date,
            ShiftType = shiftType,
            SubmittedAt = DateTime.UtcNow,
            Status = "Pending",
            MetadataJson = JsonConvert.SerializeObject(metadata)
        };
    }

    private void RegisterFakeSubmissionReads(Guid subId, int pumpId, double fuelLitres = 10, double rate = 100, double cash = 1000, int nozzleId = 1)
    {
        dynamic r1 = new ExpandoObject();
        r1.NozzleId = nozzleId;
        r1.OpeningReading = 100.0;
        r1.ClosingReading = 100.0 + fuelLitres;
        r1.Rate = rate;
        r1.PumpId = pumpId;
        _supabaseService.CustomReadings[subId] = new List<dynamic> { r1 };

        dynamic coll = new ExpandoObject();
        coll.Cash = cash;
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
        _supabaseService.CustomCollections[subId] = coll;
    }

    private async Task<DsmApprovalQueueViewModel> CreateReadyApprovalVmAsync()
    {
        var vm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await vm.RefreshQueueAsync();
        await vm.LoadProductsAsync();
        return vm;
    }

    // -------------------------------------------------------------------------
    // Category 1: PWA submission -> Approval resolution, mismatch guard, Owner approval, errors
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PwaOilDefApproval_ResolvesMismatchedLocalProductId_ByNormalizedName_AndPreservesAcrossRefresh()
    {
        await LoginAsync("owner_user"); // Owner CAN approve DSM submissions with submitted Oil & DEF
        await SeedProductsAsync(
            (1, "Servo 4T 1L", "Oil", "Bottle", 420),
            (7, "Castrol CRB 20W40", "Oil", "Litre", 350));

        var subId = Guid.NewGuid();
        var shiftDate = new DateTime(2026, 11, 15);
        // PWA sent ProductId = 1 (which points to Servo 4T on this PC), but ProductName = "  castrol   crb 20w40 "
        var sub = BuildSubmission(subId, shiftDate, "A", 1, "Ramesh",
            new { productId = 1, productName = "  castrol   crb 20w40 ", category = "Oil", quantity = 3.0, price = 350.0, unit = "Litre" });
        RegisterFakeSubmissionReads(subId, pumpId: 1, fuelLitres: 10, rate: 100, cash: 2050);

        var vm = await CreateReadyApprovalVmAsync();
        vm.PendingSubmissions.Add(sub);
        vm.SelectedSubmission = sub;
        await vm.ActiveDetailsLoadTask;

        // Pre-resolved to local Id = 7 (Castrol CRB 20W40), NOT Id = 1 (Servo 4T)
        Assert.Single(vm.OilDefSales);
        Assert.Equal(7, vm.OilDefSales[0].ProductId);
        Assert.Equal("Castrol CRB 20W40", vm.OilDefSales[0].ProductName);

        // Simulated refresh of AvailableProducts MUST preserve the selected Oil & DEF row
        await vm.LoadProductsAsync();
        Assert.Single(vm.OilDefSales);
        Assert.Equal(7, vm.OilDefSales[0].ProductId);
        Assert.Equal("Castrol CRB 20W40", vm.OilDefSales[0].ProductName);
        Assert.Equal(350.0, vm.OilDefSales[0].Price);

        await vm.ApproveCommand.ExecuteAsync(null);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var savedLog = await db.OilDefDailyLogs.Include(o => o.Product).SingleAsync();
        Assert.Equal(7, savedLog.ProductId);
        Assert.Equal("Castrol CRB 20W40", savedLog.Product!.ProductName);
        Assert.Equal(3.0, savedLog.SoldQuantity);

        var audit = await db.DsmApprovalAudits.SingleAsync(a => a.SubmissionId == subId);
        Assert.Contains("Castrol CRB 20W40", audit.ApprovedDataJson);
        Assert.Contains("oilDefSales", audit.OriginalDataJson);

        var oilMapping = await db.SyncIdMappings.SingleAsync(m => m.TableName == "OilDefDailyLogs");
        Assert.Equal(savedLog.Id, oilMapping.LocalId);
    }

    [Fact]
    public async Task PwaOilDefApproval_StopsWithClearError_WhenProductIsMissingOrAmbiguous()
    {
        await LoginAsync("admin_user");
        await SeedProductsAsync(
            (10, "DEF 10L", "DEF", "Bucket", 600),
            (11, "  def   10l ", "DEF", "Bucket", 610)); // Ambiguous duplicate normalized name

        var shiftDate = new DateTime(2026, 11, 16);

        // 1. Ambiguous case
        var ambiguousSubId = Guid.NewGuid();
        var ambiguousSub = BuildSubmission(ambiguousSubId, shiftDate, "A", 1, "Suresh",
            new { productId = 999, productName = "DEF 10L", category = "DEF", quantity = 2.0, price = 600.0, unit = "Bucket" });
        RegisterFakeSubmissionReads(ambiguousSubId, pumpId: 1);

        var vm = await CreateReadyApprovalVmAsync();
        vm.PendingSubmissions.Add(ambiguousSub);
        vm.SelectedSubmission = ambiguousSub;
        await vm.ActiveDetailsLoadTask;
        await vm.ApproveCommand.ExecuteAsync(null);

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            Assert.Empty(await db.DsmApprovalAudits.ToListAsync());
            Assert.Empty(await db.OilDefDailyLogs.ToListAsync());
            Assert.Empty(await db.DsmEntries.ToListAsync());
        }

        // 2. Missing product case
        var missingSubId = Guid.NewGuid();
        var missingSub = BuildSubmission(missingSubId, shiftDate, "B", 1, "Mahesh",
            new { productId = 888, productName = "NonExistent Coolant", category = "Oil", quantity = 1.0, price = 250.0, unit = "Bottle" });
        RegisterFakeSubmissionReads(missingSubId, pumpId: 1);

        vm.PendingSubmissions.Add(missingSub);
        vm.SelectedSubmission = missingSub;
        await vm.ActiveDetailsLoadTask;
        await vm.ApproveCommand.ExecuteAsync(null);

        using (var db2 = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            Assert.Empty(await db2.DsmApprovalAudits.ToListAsync());
            Assert.Empty(await db2.OilDefDailyLogs.ToListAsync());
            Assert.Empty(await db2.DsmEntries.ToListAsync());
        }
    }

    // -------------------------------------------------------------------------
    // Category 2: Approved History Reopening (online, offline, multi-submission shift)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ApprovedHistory_ReopensFromPersistedLogsOffline_AndSeparatesMultiSubmissionShiftWithoutDoubleCount()
    {
        await LoginAsync("admin_user");
        await SeedProductsAsync(
            (5, "MAK 4T 900ml", "Oil", "Bottle", 380),
            (6, "AdBlue 20L", "DEF", "Bucket", 1100));

        var shiftDate = new DateTime(2026, 11, 17);
        var sub1Id = Guid.NewGuid();
        var sub2Id = Guid.NewGuid();

        var sub1 = BuildSubmission(sub1Id, shiftDate, "A", 1, "DSM One",
            new { productId = 5, productName = "MAK 4T 900ml", category = "Oil", quantity = 2.0, price = 380.0, unit = "Bottle" });
        RegisterFakeSubmissionReads(sub1Id, pumpId: 1, fuelLitres: 10, rate: 100, cash: 1760);

        var vm1 = await CreateReadyApprovalVmAsync();
        vm1.PendingSubmissions.Add(sub1);
        vm1.SelectedSubmission = sub1;
        await vm1.ActiveDetailsLoadTask;
        // Simulate Admin editing qty before approving (so persisted DB + audit differs from raw metadata)
        vm1.OilDefSales[0].Quantity = 3.0;
        await vm1.ApproveCommand.ExecuteAsync(null);

        var sub2 = BuildSubmission(sub2Id, shiftDate, "A", 2, "DSM Two",
            new { productId = 6, productName = "AdBlue 20L", category = "DEF", quantity = 1.0, price = 1100.0, unit = "Bucket" });
        RegisterFakeSubmissionReads(sub2Id, pumpId: 2, fuelLitres: 10, rate: 100, cash: 2100, nozzleId: 4);

        var vm2 = await CreateReadyApprovalVmAsync();
        vm2.PendingSubmissions.Add(sub2);
        vm2.SelectedSubmission = sub2;
        await vm2.ActiveDetailsLoadTask;
        if (vm2.HasContinuityWarnings)
        {
            vm2.OverrideContinuity = true;
            vm2.OverrideRemark = "Multi-submission shift verification";
        }
        await vm2.ApproveCommand.ExecuteAsync(null);

        using (var auditCheckDb = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            Assert.True(
                await auditCheckDb.DsmApprovalAudits.CountAsync() == 2,
                $"Expected 2 audits; vm1={vm1.StatusMessage}; vm2={vm2.StatusMessage}; reason2={vm2.SubmissionIncompleteReason}; hasCont2={vm2.HasContinuityWarnings}; sel2={(vm2.SelectedSubmission?.Id.ToString() ?? "<null>")}; entries={await auditCheckDb.DsmEntries.CountAsync()}");
        }

        // Simulate offline reopening (empty MetadataJson)
        _supabaseService.ForceOfflineApprovedFallback = true;
        var historyVm = await CreateReadyApprovalVmAsync();
        await historyVm.LoadApprovedHistoryAsync();

        Assert.Equal(2, historyVm.FilteredApprovedSubmissions.Count);
        // Expected total Oil & DEF = (3 * 380) + (1 * 1100) = 1140 + 1100 = 2240 (NO double-counting!)
        Assert.Equal(2240.0, historyVm.SummaryTotalOilDefSales, 2);

        var dto1 = historyVm.FilteredApprovedSubmissions.First(a => a.SubmissionId == sub1Id);
        Assert.True(string.IsNullOrEmpty(dto1.MetadataJson));
        await historyVm.LoadApprovedSubmissionDetailsAsync(dto1);
        Assert.Single(historyVm.OilDefSales);
        Assert.Equal("MAK 4T 900ml", historyVm.OilDefSales[0].ProductName);
        Assert.Equal(3.0, historyVm.OilDefSales[0].Quantity);

        var dto2 = historyVm.FilteredApprovedSubmissions.First(a => a.SubmissionId == sub2Id);
        await historyVm.LoadApprovedSubmissionDetailsAsync(dto2);
        Assert.Single(historyVm.OilDefSales);
        Assert.Equal("AdBlue 20L", historyVm.OilDefSales[0].ProductName);
        Assert.Equal(1.0, historyVm.OilDefSales[0].Quantity);
    }

    // -------------------------------------------------------------------------
    // Category 3: Duplicate approval / replay idempotency
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DuplicateApprovalAndReplayIdempotency_DoesNotDoubleAddOilDefQuantity()
    {
        await LoginAsync("admin_user");
        var prods = await SeedProductsAsync((2, "Castrol Activ 1L", "Oil", "Bottle", 450));
        var shiftDate = new DateTime(2026, 11, 18);
        var subId = Guid.NewGuid();

        var sub = BuildSubmission(subId, shiftDate, "A", 1, "Replay DSM",
            new { productId = 2, productName = "Castrol Activ 1L", category = "Oil", quantity = 4.0, price = 450.0, unit = "Bottle" });
        RegisterFakeSubmissionReads(subId, pumpId: 1, fuelLitres: 10, rate: 100, cash: 2800);

        var vm = await CreateReadyApprovalVmAsync();
        vm.PendingSubmissions.Add(sub);
        vm.SelectedSubmission = sub;
        await vm.ActiveDetailsLoadTask;
        await vm.ApproveCommand.ExecuteAsync(null);

        // Re-invoking ApproveCommand with the same submission must stop because alreadyApproved == true
        vm.SelectedSubmission = sub;
        await vm.ApproveCommand.ExecuteAsync(null);

        // Direct deterministic persistence replay must also refuse to double-accumulate
        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var shift = await db.Shifts.SingleAsync(s => s.ShiftDate == shiftDate && s.ShiftType == "A");
        var guid = DeterministicGuid.CreateOilDefSaleGuid(subId, prods[0].Id, 0);
        var (replayedLog, wasAlreadyMapped) = await DsmOilDefSalePersistence.AddOrAccumulateForSubmissionAsync(
            db, guid, shift.ShiftId, shiftDate, prods[0], 4.0, 450.0);

        Assert.True(wasAlreadyMapped);
        Assert.Equal(4.0, replayedLog.SoldQuantity);

        var totalSold = await db.OilDefDailyLogs.SumAsync(l => l.SoldQuantity);
        Assert.Equal(4.0, totalSold);
    }

    // -------------------------------------------------------------------------
    // Category 4: Admin Full CRUD across Oil & DEF management
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AdminRole_HasFullOilDefCrudAccess_AcrossViewModelsAndService()
    {
        var auth = await LoginAsync("admin_user");
        var products = await SeedProductsAsync((3, "Servo Diesel Engine Oil", "Oil", "Litre", 300));
        var date = new DateTime(2026, 11, 19);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var finCalc = _serviceProvider.GetRequiredService<IFinancialCalculationService>();
        var shiftRepo = new ShiftRepository(db);
        var shiftCycle = new ShiftCycleService();
        var mgmt = new OilDefManagementService(auth);

        var dailyVm = new OilDefDailyLogViewModel(db, finCalc, shiftRepo, shiftCycle, auth, mgmt, autoInit: false);
        Assert.True(dailyVm.CanManageOilDef);
        Assert.False(dailyVm.IsReadOnlyMode);

        // Add Catalog Product via Admin Daily Log VM
        dailyVm.NewProductName = "Gulf Multi G 1L";
        dailyVm.NewProductCategory = "Oil";
        dailyVm.NewProductUnit = "Bottle";
        dailyVm.NewProductDefaultSaleRate = 410;
        Assert.True(dailyVm.SaveProductMasterCommand.CanExecute(null));
        await dailyVm.SaveProductMasterCommand.ExecuteAsync(null);

        Assert.True(await db.ProductMasters.AnyAsync(p => p.ProductName == "Gulf Multi G 1L"));

        // Save Sale via Admin Daily Log VM
        dailyVm.SaleDate = date;
        await Task.Yield();
        await dailyVm.LoadSaleShiftsAsync();
        await dailyVm.LoadProductsAsync();
        dailyVm.SelectedProduct = dailyVm.ActiveProducts.First(p => p.ProductName == "Gulf Multi G 1L");
        dailyVm.SelectedSaleShift = dailyVm.SaleShifts.First(s => s.ShiftType == "A");
        Assert.NotNull(dailyVm.SelectedSaleShift);
        dailyVm.SaleQty = 2;
        dailyVm.SaleRate = 410;
        Assert.True(dailyVm.SaveSaleCommand.CanExecute(null));
        await dailyVm.SaveSaleCommand.ExecuteAsync(null);

        var savedSale = await db.OilDefDailyLogs.SingleAsync(l => l.Product!.ProductName == "Gulf Multi G 1L");
        Assert.Equal(2, savedSale.SoldQuantity);

        // Admin Stock Take & Purchase permissions + full OilDefManagementService CRUD (Purchase / Adjustment / Rate / Delete)
        var invVm = new OilDefInventoryViewModel(db, auth, mgmt, autoLoad: false);
        Assert.True(invVm.CanManageOilDef);
        Assert.True(invVm.SaveStockTakeCommand.CanExecute(null));
        Assert.True(invVm.AddPurchaseCommand.CanExecute(null));

        var prodCreated = await db.ProductMasters.SingleAsync(p => p.ProductName == "Gulf Multi G 1L");
        await mgmt.UpdateProductDefaultRateAsync(db, prodCreated.Id, 425);
        await mgmt.SavePurchaseAsync(db, date, prodCreated, addedQuantity: 10, remainingStock: 8, remarks: "Admin purchase");
        await mgmt.SaveAdjustmentAsync(db, date, prodCreated, adjustmentQuantity: -1, adjustmentType: "Physical Count Correction", remarks: "Admin adj", remainingStock: 7);
        Assert.True(await mgmt.DeleteLogAsync(db, savedSale.Id));
        Assert.Equal(425, (await db.ProductMasters.FindAsync(prodCreated.Id))!.DefaultSaleRate);

        // Admin Approval Catalog controls enabled
        var approvalVm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        Assert.True(approvalVm.CanManageOilDef);
        Assert.True(approvalVm.AddOilDefSaleCommand.CanExecute(null));
        Assert.True(approvalVm.ToggleProductCatalogPanelCommand.CanExecute(null));

        // Admin Summary Edit/Delete CanExecute == true
        var summaryVm = new OilDefSummaryViewModel(db, finCalc, _serviceProvider.GetRequiredService<ExcelExportService>(), auth, mgmt, autoLoad: false);
        Assert.True(summaryVm.CanManageOilDef);
        Assert.True(summaryVm.DeleteSaleLogCommand.CanExecute(savedSale));
        Assert.True(summaryVm.EditSaleLogCommand.CanExecute(savedSale));
    }

    // -------------------------------------------------------------------------
    // Category 5: Owner Role Read-Only Mode across all ViewModels
    // -------------------------------------------------------------------------

    [Fact]
    public async Task OwnerRole_IsReadOnly_AcrossAllOilDefViewModelsAndApprovalManualControls()
    {
        var auth = await LoginAsync("owner_user");
        var products = await SeedProductsAsync((4, "HP Milcy 5L", "Oil", "Can", 1500));

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var shift = new Shift { ShiftDate = new DateTime(2026, 11, 20), ShiftType = "A" };
        db.Shifts.Add(shift);
        await db.SaveChangesAsync();

        var existingSale = new OilDefDailyLog
        {
            LogDate = shift.ShiftDate,
            ProductId = products[0].Id,
            ProductType = "Oil",
            SoldQuantity = 1,
            OverrideSaleRate = 1500,
            ShiftId = shift.ShiftId
        };
        db.OilDefDailyLogs.Add(existingSale);
        await db.SaveChangesAsync();

        var finCalc = _serviceProvider.GetRequiredService<IFinancialCalculationService>();
        var mgmt = new OilDefManagementService(auth);

        var summaryVm = new OilDefSummaryViewModel(db, finCalc, _serviceProvider.GetRequiredService<ExcelExportService>(), auth, mgmt, autoLoad: false);
        Assert.False(summaryVm.CanManageOilDef);
        Assert.True(summaryVm.IsReadOnlyMode);
        Assert.False(summaryVm.EditSaleLogCommand.CanExecute(existingSale));
        Assert.False(summaryVm.DeleteSaleLogCommand.CanExecute(existingSale));
        Assert.False(summaryVm.EditPurchaseCommand.CanExecute(new OilDefPurchase()));
        Assert.False(summaryVm.DeletePurchaseCommand.CanExecute(new OilDefPurchase()));
        Assert.False(summaryVm.EditAdjustmentCommand.CanExecute(new AdjustmentSummaryRow()));
        Assert.False(summaryVm.DeleteAdjustmentCommand.CanExecute(new AdjustmentSummaryRow()));

        var invVm = new OilDefInventoryViewModel(db, auth, mgmt, autoLoad: false);
        Assert.False(invVm.CanManageOilDef);
        Assert.True(invVm.IsReadOnlyMode);
        Assert.False(invVm.SaveStockTakeCommand.CanExecute(null));
        Assert.False(invVm.AddPurchaseCommand.CanExecute(null));
        Assert.False(invVm.DeletePurchaseCommand.CanExecute(new OilDefPurchase()));

        var dailyVm = new OilDefDailyLogViewModel(db, finCalc, new ShiftRepository(db), new ShiftCycleService(), auth, mgmt, autoInit: false);
        Assert.False(dailyVm.CanManageOilDef);
        Assert.True(dailyVm.IsReadOnlyMode);
        Assert.False(dailyVm.SaveProductRatesCommand.CanExecute(null));
        Assert.False(dailyVm.SaveSaleCommand.CanExecute(null));
        Assert.False(dailyVm.SavePurchaseCommand.CanExecute(null));
        Assert.False(dailyVm.SaveAdjustmentCommand.CanExecute(null));
        Assert.False(dailyVm.SaveProductMasterCommand.CanExecute(null));
        Assert.False(dailyVm.DeleteProductCommand.CanExecute(products[0]));
        Assert.False(dailyVm.DeleteSaleLogCommand.CanExecute(existingSale));
        Assert.False(dailyVm.EditSaleLogCommand.CanExecute(existingSale));

        var approvalVm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        Assert.False(approvalVm.CanManageOilDef);
        Assert.True(approvalVm.IsOilDefReadOnly);
        Assert.False(approvalVm.CanEditPendingOilDef);
        Assert.False(approvalVm.AddOilDefSaleCommand.CanExecute(null));
        Assert.False(approvalVm.DeleteOilDefSaleCommand.CanExecute(new DsmOilDefSaleRow()));
        Assert.False(approvalVm.ToggleProductCatalogPanelCommand.CanExecute(null));
        Assert.False(approvalVm.AddProductMasterCommand.CanExecute(null));
        Assert.False(approvalVm.DeleteProductMasterCommand.CanExecute(products[0]));
    }

    // -------------------------------------------------------------------------
    // Category 6: Unauthorized command + service/persistence bypass rejection
    // -------------------------------------------------------------------------

    [Fact]
    public async Task UnauthorizedAndNullAuth_RejectsServiceAndPersistenceMutations_FailClosed()
    {
        var products = await SeedProductsAsync((8, "Castrol GTX 3.5L", "Oil", "Can", 1200));
        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var date = new DateTime(2026, 11, 21);

        var unauthAuth = new AuthService(new UserRepository(db)); // CurrentUser == null
        var ownerAuth = await LoginAsync("owner_user");

        foreach (AuthService? authCandidate in new AuthService?[] { null, unauthAuth, ownerAuth })
        {
            var svc = new OilDefManagementService(authCandidate);
            Assert.False(svc.CanManageOilDef);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                svc.AddProductAsync(db, "Bypass Oil", "Oil", "Litre", 100));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                svc.SaveSaleAsync(db, date, products[0], 5, 1200, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                svc.SavePurchaseAsync(db, date, products[0], 10, 10, "Bypass"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                svc.SaveAdjustmentAsync(db, date, products[0], -1, "Damaged Stock", "Bypass", 9));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                svc.UpdateProductDefaultRateAsync(db, products[0].Id, 999));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                svc.DeleteOrDeactivateProductAsync(db, products[0].Id));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                OilDefAdminSalePersistence.SaveAuthorizedAsync(db, authCandidate, date, products[0], 2, 1200, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                OilDefAdminSalePersistence.DeleteAuthorizedLogAsync(db, authCandidate, 1));
        }

        // Verify direct VM construction with null AuthService also fails closed
        var finCalc = _serviceProvider.GetRequiredService<IFinancialCalculationService>();
        var nullAuthDailyVm = new OilDefDailyLogViewModel(db, finCalc, new ShiftRepository(db), new ShiftCycleService(), authService: null, autoInit: false);
        Assert.False(nullAuthDailyVm.CanManageOilDef);
        Assert.False(nullAuthDailyVm.SaveSaleCommand.CanExecute(null));

        Assert.Single(await db.ProductMasters.ToListAsync());
        Assert.Empty(await db.OilDefDailyLogs.ToListAsync());
    }

    // -------------------------------------------------------------------------
    // Category 7: Shift Total & Day Total Financial Single-Count Integrity (with Testing)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ShiftTotalAndDayTotal_CountApprovedOilDefSaleOnce_AndPreserveTestingDeduction()
    {
        await LoginAsync("owner_user");
        await SeedProductsAsync((9, "Mobil Super 1L", "Oil", "Bottle", 400));

        var shiftDate = new DateTime(2026, 11, 22);
        var subId = Guid.NewGuid();
        var sub = BuildSubmission(subId, shiftDate, "A", 1, "Finance DSM",
            new { productId = 9, productName = "Mobil Super 1L", category = "Oil", quantity = 2.0, price = 400.0, unit = "Bottle" });

        // Inject Testing + Fuel reading cleanly via submission
        dynamic r1 = new ExpandoObject();
        r1.NozzleId = 1;
        r1.OpeningReading = 100.0;
        r1.ClosingReading = 150.0; // 50L * 100 = 5000 gross fuel
        r1.Rate = 100.0;
        r1.PumpId = 1;
        _supabaseService.CustomReadings[subId] = new List<dynamic> { r1 };

        dynamic coll = new ExpandoObject();
        coll.Cash = 4500.0; // Fuel collection after 500 Testing; Oil & DEF (+800) added via persisted OilDefDailyLog = 5300 total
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
        _supabaseService.CustomCollections[subId] = coll;

        var metaObj = JObject.Parse(sub.MetadataJson);
        metaObj["testingEntries"] = JArray.FromObject(new[]
        {
            new { nozzleId = 1, fuelType = "MS-I", amount = 5.0, rate = 100.0, pumpId = 1 }
        });
        sub.MetadataJson = metaObj.ToString(Formatting.None);

        var vm = await CreateReadyApprovalVmAsync();
        vm.PendingSubmissions.Add(sub);
        vm.SelectedSubmission = sub;
        await vm.ActiveDetailsLoadTask;
        await vm.ApproveCommand.ExecuteAsync(null);

        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = shiftDate;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);
        Assert.NotNull(finalVm.CurrentReport);
        Assert.Equal(5000.0, finalVm.CurrentReport!.TotalFuelAmount, 2);
        Assert.Equal(4500.0, finalVm.CurrentReport.DsrTotalFuelAmount, 2);
        Assert.Equal(800.0, finalVm.CurrentReport.OilDefSalesTotal, 2);
        Assert.Equal(5300.0, finalVm.CurrentReport.ExpectedCollection, 2);
        Assert.Equal(5300.0, finalVm.ReconciliationTotal, 2);
        Assert.Equal(0.0, finalVm.Difference, 2);

        using var dayVm = new DayTotalViewModel();
        dayVm.SelectedPreset = "Custom";
        dayVm.StartDate = shiftDate;
        dayVm.EndDate = shiftDate;
        await dayVm.RefreshCommand.ExecuteAsync(null);
        Assert.NotNull(dayVm.CurrentReport);
        Assert.Equal(800.0, dayVm.OilDefSalesTotal, 2);
        Assert.Equal(5300.0, dayVm.CurrentReport!.ExpectedCollection, 2);
        Assert.Equal(0.0, dayVm.Difference, 2);
    }

    // -------------------------------------------------------------------------
    // Category 8: Historical ShiftId == null record preservation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HistoricalNullShiftOilDefLogs_ArePreservedAcrossApprovals_AndIsolatedFromShiftReports()
    {
        await LoginAsync("admin_user");
        var products = await SeedProductsAsync((12, "Legacy Coolant", "Oil", "Bottle", 250));
        var histDate = new DateTime(2026, 11, 10);
        var newDate = new DateTime(2026, 11, 23);

        // Save historical ShiftId == null dated log via existing legacy-compatible method
        var historicalLog = await OilDefAdminSalePersistence.SaveAsync(
            _serviceProvider.GetRequiredService<FuelProDbContext>(),
            histDate,
            products[0],
            quantity: 3,
            saleRate: 250,
            shiftId: null);

        var subId = Guid.NewGuid();
        var sub = BuildSubmission(subId, newDate, "A", 1, "New Shift DSM",
            new { productId = 12, productName = "Legacy Coolant", category = "Oil", quantity = 1.0, price = 250.0, unit = "Bottle" });
        RegisterFakeSubmissionReads(subId, pumpId: 1, fuelLitres: 10, rate: 100, cash: 1250);

        var vm = await CreateReadyApprovalVmAsync();
        vm.PendingSubmissions.Add(sub);
        vm.SelectedSubmission = sub;
        await vm.ActiveDetailsLoadTask;
        await vm.ApproveCommand.ExecuteAsync(null);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var preservedHist = await db.OilDefDailyLogs.AsNoTracking().SingleAsync(l => l.Id == historicalLog.Id);
        Assert.Null(preservedHist.ShiftId);
        Assert.Equal(3.0, preservedHist.SoldQuantity);

        using var dayOnNewDate = new DayTotalViewModel();
        dayOnNewDate.SelectedPreset = "Custom";
        dayOnNewDate.StartDate = newDate;
        dayOnNewDate.EndDate = newDate;
        await dayOnNewDate.RefreshCommand.ExecuteAsync(null);
        Assert.NotNull(dayOnNewDate.CurrentReport);
        Assert.Equal(250.0, dayOnNewDate.OilDefSalesTotal, 2); // Does not include Nov 10 historical log
    }

    // -------------------------------------------------------------------------
    // Category 9: SyncEngine Push/Pull Preservation via Fake HTTP Handler
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SyncEngine_PushAndPull_PreservesApprovedOilDefDailyLogAndShiftMapping()
    {
        var syncTempDb = Path.Combine(_tempDir, $"sync-roundtrip-{Guid.NewGuid():N}.db");
        var postedBodies = new List<(string Table, string Body)>();
        var remoteProductGuid = Guid.NewGuid().ToString();
        var remoteShiftGuid = Guid.NewGuid().ToString();
        var remoteOilLogGuid = Guid.NewGuid().ToString();
        var testDate = new DateTime(2026, 11, 24);

        var requestedUrls = new List<string>();
        var handler = new LocalMockHttpHandler(async req =>
        {
            var table = req.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            var body = req.Content != null ? await req.Content.ReadAsStringAsync() : "";
            requestedUrls.Add($"{req.Method} {req.RequestUri}");
            if (req.Method == HttpMethod.Post)
            {
                postedBodies.Add((table, body));
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && table == "OilDefDailyLogs")
            {
                var pullPayload = JsonConvert.SerializeObject(new[]
                {
                    new
                    {
                        SyncGuid = remoteOilLogGuid,
                        station_id = "TEST-STATION",
                        machine_id = "REMOTE-PC",
                        LogDate = testDate.AddDays(1).ToString("yyyy-MM-ddTHH:mm:ss"),
                        ProductType = "Oil",
                        ProductId = remoteProductGuid,
                        ShiftId = remoteShiftGuid,
                        OverrideSaleRate = 360.0,
                        AddedQuantity = 0.0,
                        SoldQuantity = 3.0,
                        RemainingStock = 15.0,
                        AdjustmentQuantity = 0.0
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(pullPayload, Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && table == "Shifts")
            {
                var shiftPayload = JsonConvert.SerializeObject(new[]
                {
                    new { SyncGuid = remoteShiftGuid, station_id = "TEST-STATION", ShiftDate = testDate.ToString("yyyy-MM-ddTHH:mm:ss"), ShiftType = "A" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(shiftPayload, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        });

        var syncIdentityDir = Path.Combine(_tempDir, $"sync-id-{Guid.NewGuid():N}");
        Directory.CreateDirectory(syncIdentityDir);
        var sc = new ServiceCollection();
        sc.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={syncTempDb};Default Timeout=5"), ServiceLifetime.Transient);
        sc.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
        sc.AddSingleton<IUserRepository, UserRepository>();
        sc.AddSingleton<AuthService>();
        sc.AddSingleton<FuelPro.Sync.Security.IInstallationIdentityProvider>(
            new FuelPro.Sync.Security.InstallationIdentityProvider(syncIdentityDir, () =>
                new FuelPro.Sync.Security.InstallationEnvironmentSnapshot(
                    "TEST-MACHINE", "test", "TEST-HOST", syncIdentityDir, HasPriorLocalHistory: false)));
        sc.AddSingleton<SyncConfigService>();
        using var sp = sc.BuildServiceProvider();

        int localProductId;
        int localShiftId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            await db.Database.EnsureCreatedAsync();
            FuelProDbContext.BypassTracking = true;
            try
            {
                db.AppMeta.AddRange(
                    new AppMeta { Key = "Sync.SupabaseUrl", Value = "https://offline.invalid" },
                    new AppMeta { Key = "Sync.SupabaseApiKey", Value = "offline-test-key" },
                    new AppMeta { Key = "Sync.StationId", Value = "TEST-STATION" },
                    new AppMeta { Key = "Sync.IsEnabled", Value = "true" },
                    new AppMeta { Key = "Sync.LastSyncTime", Value = new DateTime(2026, 1, 1).ToString("o") });

                var prod = new ProductMaster { ProductName = "Mobilube GX 1L", Category = "Oil", Unit = "Bottle", DefaultSaleRate = 360, IsActive = true };
                db.ProductMasters.Add(prod);
                var shift = new Shift { ShiftDate = testDate, ShiftType = "A" };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();

                localProductId = prod.Id;
                localShiftId = shift.ShiftId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "ProductMasters", RemoteGuid = remoteProductGuid, LocalId = localProductId },
                    new SyncIdMapping { TableName = "Shifts", RemoteGuid = remoteShiftGuid, LocalId = localShiftId });

                var log = await DsmOilDefSalePersistence.AddOrAccumulateAsync(db, localShiftId, testDate, prod, 2.0, 360.0);
                var detGuid = DeterministicGuid.CreateOilDefSaleGuid(Guid.NewGuid(), localProductId, 0);
                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "OilDefDailyLogs", RemoteGuid = detGuid, LocalId = log.Id });
                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "OilDefDailyLogs",
                    RecordId = log.Id,
                    SyncGuid = detGuid,
                    Operation = "INSERT",
                    CreatedAt = DateTime.UtcNow,
                    IsSynced = false
                });
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
            FuelProDbContext.InvalidateSyncMetadataCache();
        }

        // Pull as Owner using Fake HTTP handler after Push as Manager
        var auth = sp.GetRequiredService<AuthService>();
        typeof(AuthService).GetProperty(nameof(AuthService.CurrentUser))!
            .SetValue(auth, new User { Username = "sync_owner", Role = "Owner" });

        using var httpClient = new HttpClient(handler);
        var supabase = new SupabaseHttpClient(httpClient);
        var engine = new SyncEngine(sp, supabase);
        await engine.ForceSyncAsync();

        // Owner pull brings remote OilDefDailyLogs into local SQLite mapped cleanly to local ShiftId & ProductId
        using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
        var pulled = await verifyDb.OilDefDailyLogs
            .Include(l => l.Product)
            .FirstOrDefaultAsync(l => l.ShiftId == localShiftId && l.ProductId == localProductId && Math.Abs(l.SoldQuantity - 3.0) < 0.01);
        Assert.True(pulled != null, $"Remote oil log not pulled. Logs={string.Join("; ", verifyDb.OilDefDailyLogs.Select(x => $"{x.Id}:{x.LogDate:d}:{x.SoldQuantity}"))}; Reqs={string.Join(" | ", requestedUrls)}");
        Assert.Equal("Mobilube GX 1L", pulled!.Product!.ProductName);
        Assert.Contains(await verifyDb.SyncIdMappings.ToListAsync(), m => m.TableName == "OilDefDailyLogs" && m.RemoteGuid == remoteOilLogGuid);
    }

    private sealed class LocalMockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;
        public LocalMockHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _responder(request);
    }

    public sealed class TestSupabaseDsmService : SupabaseDsmService
    {
        public ConcurrentDictionary<Guid, List<dynamic>> CustomReadings { get; } = new();
        public ConcurrentDictionary<Guid, dynamic> CustomCollections { get; } = new();
        public bool ForceOfflineApprovedFallback { get; set; }

        public TestSupabaseDsmService(SyncConfigService syncConfigService) : base(syncConfigService) { }

        public override Task<Result<List<dynamic>>> FetchPendingSubmissionsAsync() =>
            Task.FromResult(Result<List<dynamic>>.Ok(new List<dynamic>()));

        public override Task<Result<List<dynamic>>> FetchApprovedSubmissionsAsync() =>
            ForceOfflineApprovedFallback
                ? Task.FromResult(Result<List<dynamic>>.Fail("Simulated offline mode"))
                : Task.FromResult(Result<List<dynamic>>.Ok(new List<dynamic>()));

        public override Task<Result<List<dynamic>>> FetchSubmissionReadingsAsync(Guid submissionId) =>
            Task.FromResult(Result<List<dynamic>>.Ok(
                CustomReadings.TryGetValue(submissionId, out var list) ? list : new List<dynamic>()));

        public override Task<Result<dynamic>> FetchSubmissionCollectionAsync(Guid submissionId) =>
            Task.FromResult(Result<dynamic>.Ok(
                CustomCollections.TryGetValue(submissionId, out var coll) ? coll : new ExpandoObject()));

        public override Task<Result<DsmClaimResult>> ClaimSubmissionWithFencingAsync(
            Guid submissionId, string machineId, string approvedBy, string lockId) =>
            Task.FromResult(Result<DsmClaimResult>.Ok(new DsmClaimResult
            {
                Success = true,
                ClaimToken = "claim-" + Guid.NewGuid().ToString("N"),
                ClaimVersion = 1
            }));

        public override Task<Result> RenewLeaseAsync(
            Guid submissionId, string machineId, string claimToken, int? claimVersion = null) =>
            Task.FromResult(Result.Ok());

        public override Task<Result> CompleteSubmissionApprovalAsync(
            Guid submissionId, string machineId, string lockId, string? claimToken, int? claimVersion, string? approvedBy, DateTime? approvedAt) =>
            Task.FromResult(Result.Ok());

        public override Task<Result> SendNotificationAsync(string stationId, string userId, string targetRole, string message) =>
            Task.FromResult(Result.Ok());
    }
}
