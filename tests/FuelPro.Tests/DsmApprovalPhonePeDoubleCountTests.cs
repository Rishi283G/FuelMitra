using System;
using System.Collections.Generic;
using System.Dynamic;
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
using Newtonsoft.Json;
using Xunit;

namespace FuelPro.Tests;

public class DsmApprovalPhonePeDoubleCountTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly IServiceProvider _serviceProvider;
    private readonly ScopedPhonePeTestSupabaseService _fakeSupabase;

    public DsmApprovalPhonePeDoubleCountTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_PhonePeApprovalFix_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "fuelPro_phonepe_test.db");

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
        services.AddTransient<IAgsInventoryService, MockAgsInventoryService>();
        services.AddTransient<IFinancialCalculationService, MockFinancialCalculationService>();

        services.AddTransient<PrintService>();
        services.AddTransient<ExcelExportService>();
        services.AddTransient<IAuditLogService, AuditLogService>();
        services.AddTransient<IDayLockService, DayLockService>();
        services.AddTransient<IFeatureToggleService, FeatureToggleService>();
        services.AddTransient<ICollectionTypeService, CollectionTypeService>();
        services.AddTransient<IStationConfigurationService, StationConfigurationService>();
        services.AddTransient<IShiftCycleService, ShiftCycleService>();

        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<DsmSubmissionPollingService>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddSingleton<ScopedPhonePeTestSupabaseService>();
        services.AddSingleton<SupabaseDsmService>(sp => sp.GetRequiredService<ScopedPhonePeTestSupabaseService>());
        services.AddSingleton<DraftService>();

        services.AddTransient<DsmEntryViewModel>();
        services.AddTransient<DsmApprovalQueueViewModel>();

        _serviceProvider = services.BuildServiceProvider();
        _fakeSupabase = _serviceProvider.GetRequiredService<ScopedPhonePeTestSupabaseService>();

        typeof(App).GetProperty("Services")?.SetValue(null, _serviceProvider);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _dbPath);

        using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
        context.Database.EnsureCreated();

        var today = DateTime.Today;
        context.Shifts.AddRange(
            new Shift { ShiftDate = today, ShiftType = "A" },
            new Shift { ShiftDate = today, ShiftType = "B" },
            new Shift { ShiftDate = today, ShiftType = "C" }
        );

        context.Settings.Add(new Setting
        {
            PumpStationName = "Mitali Service Station",
            StationDisplayName = "Mitali Service Station",
            HsdRate = 90.0,
            MsIRate = 100.0,
            MsIIRate = 100.0,
            CngRate = 85.0,
            FuelRatesJson = JsonConvert.SerializeObject(new Dictionary<string, double>
            {
                ["MS-I"] = 100.00,
                ["HSD"] = 90.00
            })
        });

        var now = DateTime.Now;
        var mappings = new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 1, NozzleNumber = 5, FuelType = "Speed", TankName = "Speed - 20KL", IsActive = true, CreatedAt = now }
        };
        PumpConfiguration.InitializeFromDb(mappings);
        context.PumpMappings.AddRange(mappings);

        context.CollectionTypes.AddRange(
            new CollectionTypeMaster { Code = "PHONEPE", DisplayName = "PhonePe", Category = "Online", HasTidBatch = true, HasOtp = true, DisplayOrder = 1, IsActive = true, IsSystem = true, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
            new CollectionTypeMaster { Code = "CREDIT_CARD", DisplayName = "Credit / Debit Card", Category = "Card", HasTidBatch = true, HasOtp = true, DisplayOrder = 2, IsActive = true, IsSystem = true, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
            new CollectionTypeMaster { Code = "PETROCARD", DisplayName = "PetroCard", Category = "Card", HasTidBatch = true, HasOtp = true, DisplayOrder = 3, IsActive = true, IsSystem = true, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
            new CollectionTypeMaster { Code = "PINELABS_CARD", DisplayName = "Pine Labs Card", Category = "Card", HasTidBatch = true, HasOtp = true, DisplayOrder = 4, IsActive = true, IsSystem = false, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
            new CollectionTypeMaster { Code = "PAYTM", DisplayName = "Paytm", Category = "Online", HasTidBatch = false, HasOtp = false, DisplayOrder = 5, IsActive = true, IsSystem = false, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
            new CollectionTypeMaster { Code = "MOBIKWIK", DisplayName = "Mobikwik", Category = "Online", HasTidBatch = false, HasOtp = false, DisplayOrder = 6, IsActive = true, IsSystem = false, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
            new CollectionTypeMaster { Code = "SBI_REDEEM", DisplayName = "SBI Redeem", Category = "Card", HasTidBatch = false, HasOtp = false, DisplayOrder = 7, IsActive = true, IsSystem = false, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now }
        );

        context.ProductMasters.Add(new ProductMaster
        {
            ProductName = "2T Oil 500ml",
            Category = "Oil",
            Unit = "Nos",
            DefaultSaleRate = 50.0,
            IsActive = true
        });

        context.SaveChanges();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    private static dynamic CreateReadingsRow(double saleLitres, double rate = 100.0, int nozzleId = 1, int pumpId = 1)
    {
        dynamic r = new ExpandoObject();
        r.NozzleId = nozzleId;
        r.OpeningReading = 100.0;
        r.ClosingReading = 100.0 + saleLitres;
        r.Rate = rate;
        r.PumpId = pumpId;
        r.FuelType = "MS-I";
        return r;
    }

    private static ExpandoObject CreateCollectionPayload(
        double cash = 0,
        double upi = 0,
        double card = 0,
        double petroCard = 0,
        double cashDeposit = 0,
        double others = 0,
        double credit = 0,
        double expense = 0)
    {
        dynamic c = new ExpandoObject();
        c.Cash = cash;
        c.UPI = upi;
        c.Card = card;
        c.PetroCard = petroCard;
        c.CashDeposit = cashDeposit;
        c.Others = others;
        c.Credit = credit;
        c.Expense = expense;
        c.ExpenseNotes = "";
        c.Short = 0.0;
        c.Excess = 0.0;
        return (ExpandoObject)c;
    }

    private async Task<DsmApprovalQueueViewModel> LoadPendingAsync(Guid subId, string dsmName, string shiftType, object metadata, double saleLitres, ExpandoObject coll)
    {
        _fakeSupabase.ReadingsBySubmission[subId] = new List<dynamic> { CreateReadingsRow(saleLitres) };
        _fakeSupabase.CollectionsBySubmission[subId] = coll;

        var vm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        var submission = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = dsmName,
            PumpId = 1,
            ShiftDate = DateTime.Today,
            ShiftType = shiftType,
            SubmittedAt = DateTime.UtcNow,
            MetadataJson = JsonConvert.SerializeObject(metadata)
        };

        vm.SelectedSubmission = submission;
        await vm.ActiveDetailsLoadTask;
        return vm;
    }

    // 1. Exact reproduction: PhonePe ₹20 in scalar + dynamicCollectionValues + manualDynamicAmounts + manual-scalar
    [Fact]
    public async Task Test01_ExactReproduction_PhonePe20_ScalarAndDynamicMetadata_IsCountedOnce_ZeroMismatch()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            phonePeMorning = 20.0,
            cardSwipeDetails = new[] { new { mode = "PhonePe", amount = 20.0, tid = "", batch = "" } },
            settlements = new[] { new { paymentType = "PhonePe", period = "Morning", amount = 20.0, tid = "", batch = "" } },
            dynamicCollectionValues = new Dictionary<string, object>
            {
                ["PHONEPE"] = new { amount = 20.0, tid = "", batch = "", slot = "Morning" }
            },
            manualDynamicAmounts = new Dictionary<string, double>
            {
                ["PHONEPE"] = 20.0
            },
            manualTidTransactions = new[]
            {
                new { transactionId = "manual-scalar-PHONEPE", collectionTypeCode = "PHONEPE", amount = 20.0, tid = "", batch = "", slot = "Morning" }
            }
        };

        // Sale = 0.20 L @ ₹100 = ₹20.00 fuel sales; PhonePe = ₹20.00
        var vm = await LoadPendingAsync(subId, "Repro Operator", "A", metadata, 0.20, CreateCollectionPayload(upi: 20.0));

        Assert.Equal(20.0, vm.NetFuelSales, 2);
        Assert.Equal(20.0, vm.UpiAmount, 2);
        Assert.Equal(20.0, vm.TotalPaymentIn, 2);
        Assert.Equal(20.0, vm.TotalCollections, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);
        Assert.DoesNotContain(vm.DynamicCollectionSummaries, d => PaymentCollection.NormalizeCollectionTypeCode(d.Code) == "PHONEPE");
        Assert.DoesNotContain(vm.DynamicCollections, d => PaymentCollection.NormalizeCollectionTypeCode(d.Code) == "PHONEPE");

        // Approve and verify DSM Entry, Shift Total, and Day Total all agree on ₹20
        await vm.ApproveCommand.ExecuteAsync(null);
        Assert.Null(vm.SelectedSubmission);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var saved = await db.DsmEntries
            .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
            .Include(e => e.Shift)
            .FirstOrDefaultAsync(e => e.DsmName == "Repro Operator");
        Assert.NotNull(saved);
        Assert.Equal(20.0, saved!.PaymentCollection!.PhonePe, 2);
        Assert.Equal(0.0, saved.PaymentCollection.DynamicItemsTotal, 2);
        Assert.Equal(20m, saved.TotalCollection);
        Assert.DoesNotContain(saved.PaymentCollection.GetAllItems(), i => PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) == "PHONEPE");

        var entryRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        var fullEntry = (await entryRepo.GetFullEntryAsync(saved.DsmEntryId)).Data!;
        var editVm = _serviceProvider.GetRequiredService<DsmEntryViewModel>();
        await editVm.HydrateFromEntryAsync(fullEntry);
        Assert.Equal(20.0, editVm.PhonePeMorning ?? 0.0, 2);
        Assert.Equal(20.0, editVm.FinalAdjusted, 2);
        Assert.Equal(0.0, editVm.Difference, 2);

        var shiftAgg = _serviceProvider.GetRequiredService<IShiftAggregationService>();
        var shiftRows = shiftAgg.BuildDsmSummaryRows(new List<DsmEntry> { fullEntry });
        Assert.Equal(20.0, shiftRows.Sum(r => r.PhonePeMorning + r.PhonePeNight + r.PhonePeDay), 2);

        var reportService = _serviceProvider.GetRequiredService<IReportService>();
        var shiftReport = reportService.CalculateShiftReport(
            DateTime.Today,
            "A",
            new List<DsmEntry> { fullEntry },
            new List<Expense>(),
            new List<ShiftOtherCash>(),
            new List<CreditorRepayment>(),
            90.0, 100.0, 100.0, 85.0,
            new BusinessDayTidSheet(), new BusinessDayTidSheet(),
            "Mitali Service Station");
        Assert.Equal(20.0, shiftReport.DsmSummaryTotals.PhonePeTotal, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);

        var dayReport = reportService.CalculateDayReport(
            DateTime.Today,
            DateTime.Today,
            new List<DsmEntry> { fullEntry },
            new List<Expense>(),
            new List<CreditorRepayment>(),
            90.0, 100.0, 100.0, 85.0,
            "Mitali Service Station");
        Assert.Equal(20.0, dayReport.DsmSummaryTotals.PhonePeTotal, 2);
        Assert.Equal(0.0, dayReport.Difference, 2);
    }

    // 2. Standard PhonePe scalar ₹20 with phonePeMorning / phonePeDay
    [Fact]
    public async Task Test02_StandardPhonePeScalar_MorningAndDay_CountedOnce()
    {
        var subMorning = Guid.NewGuid();
        var vmA = await LoadPendingAsync(
            subMorning,
            "Scalar A",
            "A",
            new { formatVersion = 3, phonePeMorning = 20.0 },
            0.20,
            CreateCollectionPayload(upi: 20.0));

        Assert.Equal(20.0, vmA.PhonePeMorning, 2);
        Assert.Equal(20.0, vmA.TotalPaymentIn, 2);
        Assert.Equal(0.0, vmA.MismatchAmount, 2);

        var subDay = Guid.NewGuid();
        var vmB = await LoadPendingAsync(
            subDay,
            "Scalar B",
            "B",
            new { formatVersion = 3, phonePeDay = 20.0 },
            0.20,
            CreateCollectionPayload(upi: 20.0));

        Assert.Equal(20.0, vmB.PhonePeDay, 2);
        Assert.Equal(20.0, vmB.TotalPaymentIn, 2);
        Assert.Equal(0.0, vmB.MismatchAmount, 2);
    }

    // 3. PhonePe split across TID transactions
    [Fact]
    public async Task Test03_PhonePe_SplitAcrossTidTransactions_CountedOnce()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            manualTidTransactions = new[]
            {
                new { transactionId = "pp-tid-1", collectionTypeCode = "PHONEPE", amount = 12.0, tid = "TID01", batch = "B01", slot = "Morning" },
                new { transactionId = "pp-tid-2", collectionTypeCode = "PHONEPE", amount = 8.0, tid = "TID02", batch = "B01", slot = "Morning" }
            }
        };

        var vm = await LoadPendingAsync(subId, "Tid Operator", "A", metadata, 0.20, CreateCollectionPayload(upi: 0.0));

        Assert.Equal(2, vm.ManualTidTransactions.Count);
        Assert.Equal(20.0, vm.TotalPaymentIn, 2);
        Assert.Equal(20.0, vm.TotalCollections, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);
        Assert.Empty(vm.DynamicCollectionSummaries);
        Assert.DoesNotContain(vm.DynamicCollections, d => PaymentCollection.NormalizeCollectionTypeCode(d.Code) == "PHONEPE");
    }

    // 4. PhonePe itemized transactions without TID/Batch are preserved and counted once
    [Fact]
    public async Task Test04_PhonePe_ItemizedWithoutTidOrBatch_PreservedAndCountedOnce()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            manualTidTransactions = new[]
            {
                new { transactionId = "pp-notid-1", collectionTypeCode = "PHONEPE", amount = 12.0, tid = "", batch = "", slot = "Morning" },
                new { transactionId = "pp-notid-2", collectionTypeCode = "PHONEPE", amount = 8.0, tid = "", batch = "", slot = "Morning" }
            }
        };

        var vm = await LoadPendingAsync(subId, "NoTid Operator", "A", metadata, 0.20, CreateCollectionPayload(upi: 0.0));

        Assert.Equal(2, vm.ManualTidTransactions.Count);
        Assert.Equal(20.0, vm.TotalPaymentIn, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);
        Assert.Empty(vm.DynamicCollectionSummaries);

        // Even when coll.UPI also carries 20 alongside blank-TID itemized transactions, must stay ₹20
        var subIdWithScalar = Guid.NewGuid();
        var vmBoth = await LoadPendingAsync(subIdWithScalar, "NoTid+Scalar Operator", "A", metadata, 0.20, CreateCollectionPayload(upi: 20.0));
        Assert.Equal(20.0, vmBoth.TotalPaymentIn, 2);
        Assert.Equal(0.0, vmBoth.MismatchAmount, 2);
    }

    // 5. PhonePe OTP transactions counted once
    [Fact]
    public async Task Test05_PhonePe_OtpTransactions_CountedOnce()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            machineTransactions = new[]
            {
                new { transactionId = "otp-pp-1", collectionTypeCode = "PHONEPE", amount = 20.0, otp = "445566", tid = "M1", batch = "B1", slot = "Morning" }
            }
        };

        var vm = await LoadPendingAsync(subId, "Otp Operator", "A", metadata, 0.20, CreateCollectionPayload(upi: 20.0));

        Assert.Single(vm.CardSwipeDetails);
        Assert.Equal(20.0, vm.TotalPaymentIn, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);
        Assert.Empty(vm.DynamicCollectionSummaries);
    }

    // 6. Multiple legitimate dynamic payment methods continue working (PAYTM, MOBIKWIK, PINELABS_CARD, SBI_REDEEM)
    [Fact]
    public async Task Test06_PhonePe20_PlusLegitimateDynamicMethods_AllPreservedAccurately()
    {
        // Invariant check: PhonePe 20 + Mobikwik 100 = 120 (DynamicPayments 100)
        var subInvariant = Guid.NewGuid();
        var invMetadata = new
        {
            formatVersion = 3,
            phonePeMorning = 20.0,
            manualDynamicAmounts = new Dictionary<string, double>
            {
                ["PHONEPE"] = 20.0,
                ["MOBIKWIK"] = 100.0
            }
        };
        var vmInv = await LoadPendingAsync(subInvariant, "Invariant Dynamic", "A", invMetadata, 1.20, CreateCollectionPayload(upi: 20.0));
        Assert.Equal(120.0, vmInv.NetFuelSales, 2);
        Assert.Equal(20.0, vmInv.UpiAmount, 2);
        Assert.Equal(120.0, vmInv.TotalPaymentIn, 2);
        Assert.Equal(0.0, vmInv.MismatchAmount, 2);
        var mobikwikRow = vmInv.ManualCollections.FirstOrDefault(m => PaymentCollection.NormalizeCollectionTypeCode(m.Code) == "MOBIKWIK");
        Assert.NotNull(mobikwikRow);
        Assert.Equal(100.0, mobikwikRow!.Amount ?? 0.0, 2);
        Assert.DoesNotContain(vmInv.DynamicCollectionSummaries, s => PaymentCollection.NormalizeCollectionTypeCode(s.Code) == "PHONEPE");

        // Full combination: PhonePe 20 + PAYTM 50 + MOBIKWIK 100 + PINELABS_CARD 75 + SBI_REDEEM 25 = 270
        var subMulti = Guid.NewGuid();
        var multiMetadata = new
        {
            formatVersion = 3,
            phonePeMorning = 20.0,
            dynamicCollectionValues = new Dictionary<string, object>
            {
                ["PHONEPE"] = new { amount = 20.0, tid = "", batch = "", slot = "Morning" },
                ["PAYTM"] = new { amount = 50.0, tid = "", batch = "", slot = "Morning" }
            },
            manualDynamicAmounts = new Dictionary<string, double>
            {
                ["MOBIKWIK"] = 100.0,
                ["SBI_REDEEM"] = 25.0
            },
            manualTidTransactions = new[]
            {
                new { transactionId = "pl-1", collectionTypeCode = "PINELABS_CARD", amount = 75.0, tid = "PL1", batch = "B1", slot = "Morning" }
            }
        };

        var vmMulti = await LoadPendingAsync(subMulti, "Multi Dynamic", "A", multiMetadata, 2.70, CreateCollectionPayload(upi: 20.0));
        Assert.Equal(270.0, vmMulti.TotalPaymentIn, 2);
        Assert.Equal(0.0, vmMulti.MismatchAmount, 2);
        Assert.Equal(75.0, vmMulti.PineLabsAmount, 2);
        Assert.DoesNotContain(vmMulti.DynamicCollectionSummaries, s => PaymentCollection.NormalizeCollectionTypeCode(s.Code) == "PHONEPE");
    }

    // 7. Cash plus PhonePe calculates correctly
    [Fact]
    public async Task Test07_CashPlusPhonePe_CalculatesCorrectly()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            phonePeMorning = 20.0,
            manualDynamicAmounts = new Dictionary<string, double> { ["PHONEPE"] = 20.0 }
        };

        var vm = await LoadPendingAsync(subId, "Cash+PhonePe", "A", metadata, 1.00, CreateCollectionPayload(cash: 80.0, upi: 20.0));

        Assert.Equal(80.0, vm.CashAmount, 2);
        Assert.Equal(20.0, vm.UpiAmount, 2);
        Assert.Equal(100.0, vm.TotalPaymentIn, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);
    }

    // 8. QR payments plus PhonePe retain parity across approval, entry, shift, and day
    [Fact]
    public async Task Test08_QrPaymentsPlusPhonePe_RetainsParity()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            phonePeMorning = 20.0,
            dynamicCollectionValues = new Dictionary<string, object> { ["PHONEPE"] = new { amount = 20.0, tid = "", batch = "", slot = "Morning" } },
            qrPayments = new[] { new { targetDsmName = "DSM Two", amount = 30.0, tid = "", batch = "", slot = "Morning" } }
        };

        // 0.50 L @ 100 = 50 -> 20 PhonePe + 30 QR
        var vm = await LoadPendingAsync(subId, "QR+PhonePe", "A", metadata, 0.50, CreateCollectionPayload(upi: 20.0));

        Assert.Equal(50.0, vm.TotalPaymentIn, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);

        await vm.ApproveCommand.ExecuteAsync(null);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var saved = await db.DsmEntries
            .Include(e => e.PaymentCollection)
            .Include(e => e.QrPayments)
            .FirstOrDefaultAsync(e => e.DsmName == "QR+PhonePe");
        Assert.NotNull(saved);
        Assert.Equal(20.0, saved!.PaymentCollection!.PhonePe, 2);
        Assert.Equal(30.0, saved.QrPayments.Sum(q => q.Amount), 2);
        Assert.Equal(50m, saved.TotalCollection);

        var entryRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        var fullEntry = (await entryRepo.GetFullEntryAsync(saved.DsmEntryId)).Data!;

        var shiftAgg = _serviceProvider.GetRequiredService<IShiftAggregationService>();
        var shiftRows = shiftAgg.BuildDsmSummaryRows(new List<DsmEntry> { fullEntry });
        Assert.Equal(50.0, shiftRows.Sum(r => r.PhonePeMorning + r.PhonePeNight + r.PhonePeDay), 2);
    }

    // 9. Pending approval and approved-history reopening produce consistent totals
    [Fact]
    public async Task Test09_PendingAndApprovedHistoryReopen_ProduceConsistentTotals()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            manualTidTransactions = new[]
            {
                new { transactionId = "pp-item-1", collectionTypeCode = "PHONEPE", amount = 20.0, tid = "", batch = "", slot = "Morning" }
            }
        };

        var pendingVm = await LoadPendingAsync(subId, "Reopen Parity", "A", metadata, 0.20, CreateCollectionPayload(upi: 0.0));
        double pendingTotalIn = pendingVm.TotalPaymentIn;
        double pendingMismatch = pendingVm.MismatchAmount;

        Assert.Equal(20.0, pendingTotalIn, 2);
        Assert.Equal(0.0, pendingMismatch, 2);

        await pendingVm.ApproveCommand.ExecuteAsync(null);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var saved = await db.DsmEntries.FirstAsync(e => e.DsmName == "Reopen Parity");

        var reopenVm = _serviceProvider.GetRequiredService<DsmApprovalQueueViewModel>();
        await reopenVm.LoadApprovedSubmissionDetailsAsync(new DsmApprovedSubmissionDto
        {
            SubmissionId = subId,
            DsmEntryId = saved.DsmEntryId,
            DsmName = "Reopen Parity",
            PumpId = 1,
            ShiftDate = DateTime.Today,
            ShiftType = "A",
            MetadataJson = JsonConvert.SerializeObject(metadata),
            ApprovedAt = DateTime.UtcNow,
            ApprovedBy = "Admin"
        });

        Assert.Equal(pendingTotalIn, reopenVm.TotalPaymentIn, 2);
        Assert.Equal(pendingMismatch, reopenVm.MismatchAmount, 2);
        Assert.Empty(reopenVm.DynamicCollectionSummaries);
    }

    // 10. Reopening or retrying approval does not duplicate amounts or payment records
    [Fact]
    public async Task Test10_ReopeningOrRetryingApproval_DoesNotDuplicateAmountsOrRecords()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            phonePeMorning = 20.0,
            manualDynamicAmounts = new Dictionary<string, double> { ["PHONEPE"] = 20.0 }
        };

        var vm = await LoadPendingAsync(subId, "Retry Operator", "A", metadata, 0.20, CreateCollectionPayload(upi: 20.0));
        var originalSub = vm.SelectedSubmission!;
        await vm.LoadSubmissionDetailsAsync(originalSub);
        Assert.Equal(20.0, vm.TotalPaymentIn, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);

        await vm.ApproveCommand.ExecuteAsync(null);

        // Simulate retry call on same submission (re-select same submission and execute Approve again)
        vm.SelectedSubmission = originalSub;
        await vm.ActiveDetailsLoadTask;
        await vm.ApproveCommand.ExecuteAsync(null);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var entries = await db.DsmEntries
            .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
            .Where(e => e.DsmName == "Retry Operator")
            .ToListAsync();

        Assert.Single(entries);
        Assert.Equal(20m, entries[0].TotalCollection);
        Assert.NotNull(entries[0].PaymentCollection);
        Assert.Equal(20.0, entries[0].PaymentCollection!.PhonePe, 2);
        Assert.DoesNotContain(entries[0].PaymentCollection!.GetAllItems(), i => PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) == "PHONEPE");
    }

    // 11. Existing debtor repayment accounting remains unchanged alongside PhonePe fix
    [Fact]
    public async Task Test11_DebtorRepaymentAccounting_RemainsUnchanged()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            phonePeMorning = 100.0,
            dynamicCollectionValues = new Dictionary<string, object> { ["PHONEPE"] = new { amount = 100.0, tid = "", batch = "", slot = "Morning" } },
            debtorRepayments = new[]
            {
                new { debtorName = "Fleet Co", paymentMode = "PhonePe", amount = 20.0, notes = "Recovered by DSM" }
            }
        };

        // Fuel Sale = ₹80 + Debtor Repayment via PhonePe = ₹20; PhonePe collection = ₹100 -> Mismatch = ₹0
        var vm = await LoadPendingAsync(subId, "Repay Operator", "A", metadata, 0.80, CreateCollectionPayload(upi: 100.0));

        Assert.Equal(80.0, vm.NetFuelSales, 2);
        Assert.Equal(100.0, vm.UpiAmount, 2);
        Assert.Equal(20.0, vm.SettledDebtorRepaymentsTotal, 2);
        Assert.Equal(100.0, vm.TotalCollections, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);
    }

    // 12. Existing Oil/DEF approval calculations remain unchanged alongside PhonePe fix
    [Fact]
    public async Task Test12_OilDefApprovalCalculations_RemainUnchanged()
    {
        var subId = Guid.NewGuid();
        var metadata = new
        {
            formatVersion = 3,
            phonePeMorning = 20.0,
            manualDynamicAmounts = new Dictionary<string, double> { ["PHONEPE"] = 20.0 },
            oilDefSales = new[]
            {
                new { productName = "2T Oil 500ml", category = "Oil", unit = "Nos", quantity = 1.0, price = 50.0, total = 50.0 }
            }
        };

        // Fuel ₹80 + Oil ₹50 = ₹130 liability; Cash ₹110 + PhonePe ₹20 = ₹130 -> Mismatch = ₹0
        var vm = await LoadPendingAsync(subId, "OilDef Operator", "A", metadata, 0.80, CreateCollectionPayload(cash: 110.0, upi: 20.0));

        Assert.Equal(80.0, vm.NetFuelSales, 2);
        Assert.Equal(50.0, vm.TotalOilDefSales, 2);
        Assert.Equal(20.0, vm.UpiAmount, 2);
        Assert.Equal(110.0, vm.CashAmount, 2);
        Assert.Equal(130.0, vm.TotalPaymentIn, 2);
        Assert.Equal(0.0, vm.MismatchAmount, 2);
    }
}

internal sealed class ScopedPhonePeTestSupabaseService : SupabaseDsmService
{
    public Dictionary<Guid, List<dynamic>> ReadingsBySubmission { get; } = new();
    public Dictionary<Guid, dynamic> CollectionsBySubmission { get; } = new();

    public ScopedPhonePeTestSupabaseService(SyncConfigService syncConfigService) : base(syncConfigService) { }

    public override Task<Result<List<dynamic>>> FetchPendingSubmissionsAsync()
        => Task.FromResult(Result<List<dynamic>>.Ok(new List<dynamic>()));

    public override Task<Result<List<dynamic>>> FetchApprovedSubmissionsAsync()
        => Task.FromResult(Result<List<dynamic>>.Ok(new List<dynamic>()));

    public override Task<Result<List<dynamic>>> FetchSubmissionReadingsAsync(Guid submissionId)
    {
        return ReadingsBySubmission.TryGetValue(submissionId, out var list)
            ? Task.FromResult(Result<List<dynamic>>.Ok(list))
            : Task.FromResult(Result<List<dynamic>>.Ok(new List<dynamic>()));
    }

    public override Task<Result<dynamic>> FetchSubmissionCollectionAsync(Guid submissionId)
    {
        return CollectionsBySubmission.TryGetValue(submissionId, out var coll)
            ? Task.FromResult(Result<dynamic>.Ok(coll))
            : Task.FromResult(Result<dynamic>.Fail("Not found"));
    }

    public override Task<Result<DsmClaimResult>> ClaimSubmissionWithFencingAsync(Guid submissionId, string machineId, string approvedBy, string lockId)
        => Task.FromResult(Result<DsmClaimResult>.Ok(new DsmClaimResult
        {
            Success = true,
            Code = "CLAIMED",
            ClaimToken = Guid.NewGuid().ToString("N"),
            ClaimVersion = 1
        }));

    public override Task<Result> ClaimSubmissionAsync(Guid submissionId, string machineId, string approvedBy, string lockId)
        => Task.FromResult(Result.Ok());

    public override Task<Result> RenewLeaseAsync(Guid submissionId, string machineId, string claimToken, int? claimVersion = null)
        => Task.FromResult(Result.Ok());

    public override Task<Result> CompleteSubmissionApprovalAsync(Guid submissionId, string machineId, string lockId, string? claimToken = null, int? claimVersion = null)
        => Task.FromResult(Result.Ok());

    public override Task<Result> ApproveSubmissionAsync(Guid submissionId, string approvedBy, string lockId)
        => Task.FromResult(Result.Ok());

    public override Task<Result> RejectSubmissionAsync(Guid submissionId, string reason)
        => Task.FromResult(Result.Ok());

    public override Task<Result> ResetSubmissionToPendingAsync(Guid submissionId)
        => Task.FromResult(Result.Ok());

    public override Task<Result> SendNotificationAsync(string stationId, string userId, string role, string message)
        => Task.FromResult(Result.Ok());
}
