using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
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
public class Group4ReportingParityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly ServiceProvider _serviceProvider;
    private readonly object? _previousAppServices;
    private readonly object? _previousDbPath;
    private readonly string? _previousFuelProEnv;
    private readonly List<IDisposable> _trackedDisposables = new();

    public Group4ReportingParityTests()
    {
        _previousFuelProEnv = Environment.GetEnvironmentVariable("FUELPRO_ENV");
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");

        _tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_Group4Tests_" + Guid.NewGuid().ToString("N"));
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

        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());

        var credDir = Path.Combine(_tempDir, "creds");
        services.AddSingleton<ICredentialFileService>(new LocalCredentialFileService(credDir));

        // Repositories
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
        services.AddTransient<IOpeningBalanceRepository, OpeningBalanceRepository>();

        // Services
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
        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddTransient<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();

        // Sync services (needed by OwnerDashboardViewModel)
        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<DsmSubmissionPollingService>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddTransient<SupabaseDsmService, FakeSupabaseDsmService>();
        services.AddSingleton<DraftService>();

        // ViewModels
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<OwnerDashboardViewModel>();

        _serviceProvider = services.BuildServiceProvider();

        _previousAppServices = typeof(App).GetProperty("Services")?.GetValue(null);
        _previousDbPath = typeof(App).GetProperty("DbPath")?.GetValue(null);

        typeof(App).GetProperty("Services")?.SetValue(null, _serviceProvider);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _dbPath);

        SeedBaseStationData();
    }

    public void Dispose()
    {
        foreach (var item in _trackedDisposables)
        {
            try { item.Dispose(); } catch { }
        }
        _trackedDisposables.Clear();

        PumpConfiguration.ResetToDefaults();
        Environment.SetEnvironmentVariable("FUELPRO_ENV", _previousFuelProEnv);

        typeof(App).GetProperty("Services")?.SetValue(null, _previousAppServices);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _previousDbPath);

        try { _serviceProvider.Dispose(); } catch { }
        try { SqliteConnection.ClearAllPools(); } catch { }

        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    private void SeedBaseStationData()
    {
        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();

        db.Settings.Add(new Setting
        {
            PumpStationName = "Mitali Service Station",
            HsdRate = 90.0,
            MsIRate = 100.0,
            MsIIRate = 110.0,
            CngRate = 85.0
        });

        db.AppMeta.Add(new AppMeta { Key = "Sync.StationId", Value = "STN-G4-TEST" });

        var now = DateTime.Now;
        var mappings = new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 1, NozzleNumber = 3, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 2, NozzleNumber = 2, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 2, NozzleNumber = 4, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 3, NozzleNumber = 5, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 3, NozzleNumber = 7, FuelType = "MS-II", TankName = "HSD - 20KL II", IsActive = true, CreatedAt = now },
            new() { PumpId = 4, NozzleNumber = 6, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 4, NozzleNumber = 8, FuelType = "MS-II", TankName = "HSD - 20KL II", IsActive = true, CreatedAt = now },
            new() { PumpId = 5, NozzleNumber = 9, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 5, NozzleNumber = 11, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 6, NozzleNumber = 10, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new() { PumpId = 6, NozzleNumber = 12, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true, CreatedAt = now }
        };
        db.PumpMappings.AddRange(mappings);

        foreach (var canonical in AppFeatureSetting.GetCanonicalDefaults())
        {
            db.AppFeatureSettings.Add(new AppFeatureSetting
            {
                FeatureKey = canonical.FeatureKey,
                DisplayName = canonical.DisplayName,
                Description = canonical.Description,
                Category = canonical.Category,
                TargetRole = canonical.TargetRole,
                IsEnabled = canonical.IsEnabled
            });
        }

        db.SaveChanges();
        PumpConfiguration.InitializeFromDb(mappings);
    }

    private async Task SetFeatureFlagsAsync(bool unifiedEnabled, bool includeDebtorRepayment)
    {
        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var unified = await db.AppFeatureSettings.FirstAsync(f => f.FeatureKey == "UnifiedDsmEntryEnabled");
            unified.IsEnabled = unifiedEnabled;

            var repayment = await db.AppFeatureSettings.FirstAsync(f => f.FeatureKey == "Reconciliation_IncludeDebtorRepayment");
            repayment.IsEnabled = includeDebtorRepayment;

            await db.SaveChangesAsync();
        }

        var toggleService = (FeatureToggleService)_serviceProvider.GetRequiredService<IFeatureToggleService>();
        await toggleService.RefreshCacheAsync();
    }

    private async Task<DashboardViewModel> CreateAndLoadDashboardAsync(DateTime startDate, DateTime? endDate = null)
    {
        var vm = _serviceProvider.GetRequiredService<DashboardViewModel>();
        _trackedDisposables.Add(vm);
        await LoadDashboardRangeAsync(vm, startDate, endDate ?? startDate);
        return vm;
    }

    private static async Task WaitForLoadingIdleAsync(DashboardViewModel vm)
    {
        for (int i = 0; i < 200 && vm.IsLoading; i++)
        {
            await Task.Delay(10);
        }
        await Task.Delay(20);
    }

    private static async Task LoadDashboardRangeAsync(DashboardViewModel vm, DateTime startDate, DateTime endDate)
    {
        await WaitForLoadingIdleAsync(vm);

        if (startDate.Date == endDate.Date)
        {
            vm.SelectedDate = startDate.Date;
            await WaitForLoadingIdleAsync(vm);
        }
        else
        {
            vm.StartDate = startDate.Date;
            await WaitForLoadingIdleAsync(vm);
            vm.EndDate = endDate.Date;
            await WaitForLoadingIdleAsync(vm);
        }

        await InvokeLoadDataAsync(vm);
        await InvokeLoadAgsDataAsync(vm);
    }

    private static Task InvokeLoadDataAsync(DashboardViewModel vm)
    {
        var method = vm.GetType().GetMethod("LoadDataAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("LoadDataAsync not found on DashboardViewModel.");
        return (Task)method.Invoke(vm, null)!;
    }

    private static Task InvokeLoadAgsDataAsync(DashboardViewModel vm)
    {
        var method = vm.GetType().GetMethod("LoadAgsDataAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("LoadAgsDataAsync not found on DashboardViewModel.");
        return (Task)method.Invoke(vm, null)!;
    }

    private static NozzleReading CreateReading(int nozzleNumber, string fuelType, double litres, double rate) =>
        new()
        {
            NozzleNumber = nozzleNumber,
            FuelType = fuelType,
            OpeningReading = 100.0,
            ClosingReading = 100.0 + litres,
            SaleLitres = litres,
            Rate = rate,
            Amount = litres * rate
        };

    private async Task<DayReportDto> CalculateCanonicalDayReportAsync(DateTime start, DateTime end)
    {
        var dsmRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        var shiftRepo = _serviceProvider.GetRequiredService<IShiftRepository>();
        var expRepo = _serviceProvider.GetRequiredService<IExpenseRepository>();
        var repRepo = _serviceProvider.GetRequiredService<ICreditorRepaymentRepository>();
        var settingsRepo = _serviceProvider.GetRequiredService<ISettingsRepository>();
        var reportService = _serviceProvider.GetRequiredService<IReportService>();

        var entriesRes = await dsmRepo.GetEntriesForDateRangeAsync(start.Date, end.Date);
        var entries = (entriesRes.Data ?? new List<DsmEntry>())
            .Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= start.Date && e.Shift.ShiftDate.Date <= end.Date)
            .ToList();

        var shiftsRes = await shiftRepo.GetShiftsByDateRangeAsync(start.Date, end.Date);
        var shiftIds = (shiftsRes.Data ?? new List<Shift>())
            .Where(s => s.ShiftDate.Date >= start.Date && s.ShiftDate.Date <= end.Date)
            .Select(s => s.ShiftId)
            .ToList();

        var expRes = shiftIds.Count > 0 ? await expRepo.GetExpensesByShiftIdsAsync(shiftIds) : Result<List<Expense>>.Ok(new List<Expense>());
        var repRes = await repRepo.GetByDateRangeAsync(start.Date, end.Date.AddDays(1));
        var settings = (await settingsRepo.GetSettingsAsync()).Data!;

        return reportService.CalculateDayReport(
            start.Date,
            end.Date,
            entries,
            expRes.Data ?? new List<Expense>(),
            repRes.Data ?? new List<CreditorRepayment>(),
            settings.HsdRate,
            settings.MsIRate,
            settings.MsIIRate,
            settings.CngRate,
            settings.PumpStationName);
    }

    // -------------------------------------------------------------------------
    // 1. Shift A, B and C inclusion
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario01_ShiftA_B_And_C_Inclusion_UpdatesShiftSummariesAndDayTotals()
    {
        var date = new DateTime(2026, 9, 10);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A", IsLocked = true };
            var shiftB = new Shift { ShiftDate = date, ShiftType = "B" };
            var shiftC = new Shift { ShiftDate = date, ShiftType = "C" };
            db.Shifts.AddRange(shiftA, shiftB, shiftC);
            await db.SaveChangesAsync();

            var entryA = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM A",
                PumpId = 1,
                GrossSales = 1000m,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = 1000 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1000 } }
            };

            var entryB = new DsmEntry
            {
                ShiftId = shiftB.ShiftId,
                DsmName = "DSM B",
                PumpId = 1,
                GrossSales = 1800m,
                NozzleReadings = new List<NozzleReading> { CreateReading(3, "HSD", 20, 90) },
                PaymentCollection = new PaymentCollection { PhonePeDay = 300 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash2", TotalAmount = 1500 } }
            };

            var entryC = new DsmEntry
            {
                ShiftId = shiftC.ShiftId,
                DsmName = "DSM C",
                PumpId = 1,
                GrossSales = 2400m,
                NozzleReadings = new List<NozzleReading>
                {
                    CreateReading(1, "MS-I", 15, 100),
                    CreateReading(3, "HSD", 10, 90)
                },
                PaymentCollection = new PaymentCollection { CashDeposit = 1200, PhonePeNight = 1100 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1200 } }
            };

            db.DsmEntries.AddRange(entryA, entryB, entryC);
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.NotNull(vm.MorningShift);
        Assert.NotNull(vm.AfternoonShift);
        Assert.NotNull(vm.NightShift);

        Assert.Equal("A", vm.MorningShift!.ShiftType);
        Assert.Equal("B", vm.AfternoonShift!.ShiftType);
        Assert.Equal("C", vm.NightShift!.ShiftType);

        Assert.Equal(1, vm.NightShift.TotalDsmEntries);
        Assert.Equal(2400, vm.NightShift.TotalFuelSale, 2);
        Assert.Equal(15, vm.NightShift.TotalMsILitres, 2);
        Assert.Equal(10, vm.NightShift.TotalHsdLitres, 2);
        Assert.Equal(1200, vm.NightShift.TotalCash, 2);
        Assert.Equal(1100, vm.NightShift.TotalDigitalPayments, 2);

        Assert.Equal(5200, vm.TodayTotalSale, 2);
        Assert.Equal(55, vm.TodayTotalLitres, 2);
        Assert.Equal(5100, vm.TodayCollection, 2);
        Assert.Equal(-100, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 2. Shift type normalization
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData("I", "II", "III")]
    [InlineData("a", "b", "Shift C")]
    public async Task Scenario02_ShiftTypeNormalization_HandlesAliasesAndCaseInsensitivity(
        string shiftALabel,
        string shiftBLabel,
        string shiftCLabel)
    {
        var date = new DateTime(2026, 9, 11);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var sA = new Shift { ShiftDate = date, ShiftType = shiftALabel };
            var sB = new Shift { ShiftDate = date, ShiftType = shiftBLabel };
            var sC = new Shift { ShiftDate = date, ShiftType = shiftCLabel };
            db.Shifts.AddRange(sA, sB, sC);
            await db.SaveChangesAsync();

            db.DsmEntries.AddRange(
                new DsmEntry
                {
                    ShiftId = sA.ShiftId,
                    DsmName = "Op A",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 5, 100) },
                    PaymentCollection = new PaymentCollection { CashDeposit = 500 },
                    CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 500 } }
                },
                new DsmEntry
                {
                    ShiftId = sB.ShiftId,
                    DsmName = "Op B",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 7, 100) },
                    PaymentCollection = new PaymentCollection { CashDeposit = 700 },
                    CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 700 } }
                },
                new DsmEntry
                {
                    ShiftId = sC.ShiftId,
                    DsmName = "Op C",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(3, "HSD", 10, 90) },
                    PaymentCollection = new PaymentCollection { CashDeposit = 900 },
                    CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 900 } }
                });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.NotNull(vm.MorningShift);
        Assert.NotNull(vm.AfternoonShift);
        Assert.NotNull(vm.NightShift);
        Assert.Equal("A", vm.MorningShift!.ShiftType);
        Assert.Equal("B", vm.AfternoonShift!.ShiftType);
        Assert.Equal("C", vm.NightShift!.ShiftType);
        Assert.Equal(500, vm.MorningShift.TotalFuelSale, 2);
        Assert.Equal(700, vm.AfternoonShift.TotalFuelSale, 2);
        Assert.Equal(900, vm.NightShift.TotalFuelSale, 2);

        Assert.Equal(2100, vm.TodayTotalSale, 2);
        Assert.Equal(22, vm.TodayTotalLitres, 2);
        Assert.Equal(2100, vm.TodayCollection, 2);
        Assert.Equal(0, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 3. Missing Shift C behavior
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario03_MissingShiftC_LeavesNightShiftNullWithoutInventedData()
    {
        var date = new DateTime(2026, 9, 12);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            var shiftB = new Shift { ShiftDate = date, ShiftType = "B" };
            db.Shifts.AddRange(shiftA, shiftB);
            await db.SaveChangesAsync();

            db.DsmEntries.AddRange(
                new DsmEntry
                {
                    ShiftId = shiftA.ShiftId,
                    DsmName = "Op A",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                    PaymentCollection = new PaymentCollection { CashDeposit = 1000 },
                    CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1000 } }
                },
                new DsmEntry
                {
                    ShiftId = shiftB.ShiftId,
                    DsmName = "Op B",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(3, "HSD", 10, 90) },
                    PaymentCollection = new PaymentCollection { PhonePeDay = 900 }
                });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.NotNull(vm.MorningShift);
        Assert.NotNull(vm.AfternoonShift);
        Assert.Null(vm.NightShift);
        Assert.Equal(1900, vm.TodayTotalSale, 2);
        Assert.Equal(20, vm.TodayTotalLitres, 2);
        Assert.Equal(1900, vm.TodayCollection, 2);
        Assert.Equal(0, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 4. Connected master/slave aggregation
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario04_ConnectedMasterSlaveAggregation_PreventsDoubleCountingAndDuplicateAlerts()
    {
        var date = new DateTime(2026, 9, 13);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            var master = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "Raju",
                PumpId = 1,
                ConnectedPumpId = 2,
                ConnectedPumpIdsJson = "[2]",
                GrossSales = 4300m,
                TotalCollection = 4200m,
                Mismatch = -100m,
                NozzleReadings = new List<NozzleReading>
                {
                    CreateReading(1, "MS-I", 10, 100),
                    CreateReading(3, "HSD", 10, 90)
                },
                PaymentCollection = new PaymentCollection { CashDeposit = 4200 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 4200 } }
            };
            db.DsmEntries.Add(master);
            await db.SaveChangesAsync();

            // Slave with Pump 2 readings (including a duplicate reading for Nozzle 2) and redundant payment/cash rows
            var slave = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "Raju",
                PumpId = 2,
                ReconciledToPumpId = master.DsmEntryId,
                GrossSales = 2400m,
                TotalCollection = 2400m,
                NozzleReadings = new List<NozzleReading>
                {
                    CreateReading(2, "MS-I", 15, 100),
                    CreateReading(2, "MS-I", 15, 100), // duplicate nozzle reading on same physical pump
                    CreateReading(4, "HSD", 10, 90)
                },
                PaymentCollection = new PaymentCollection { CashDeposit = 2400, PhonePeMorning = 500 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 2400 } }
            };
            db.DsmEntries.Add(slave);
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.NotNull(vm.MorningShift);
        Assert.Equal(1, vm.MorningShift!.TotalDsmEntries);
        Assert.Equal(4300, vm.TodayTotalSale, 2);   // 1000 + 900 + 1500 + 900
        Assert.Equal(45, vm.TodayTotalLitres, 2);   // 10 + 10 + 15 + 10
        Assert.Equal(4200, vm.TodayCollection, 2);  // Master Cash1 only (slave Cash1/PhonePe ignored)
        Assert.Equal(-100, vm.TodayTotalMismatch, 2);
        Assert.Equal(1, vm.PendingMismatchCount);   // Single merged entry alert, never 2
    }

    // -------------------------------------------------------------------------
    // 5. Complete financial DTO mapping
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario05_CompleteFinancialDtoMapping_AgreesWithDsmEntryCalculationBuilder()
    {
        await SetFeatureFlagsAsync(unifiedEnabled: true, includeDebtorRepayment: true);
        var date = new DateTime(2026, 9, 14);

        DsmEntry entry1;
        DsmEntry entry2;

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            entry1 = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "Unified",
                PumpId = 1,
                OilSale = 350m,
                DefSale = 150m,
                IsRepaymentAddedSeparately = true,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection
                {
                    CashDeposit = 1200,
                    CollectionReduction = 50,
                    CollectionReductionRemark = "Meter adjustment"
                },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1200 } }
            };

            entry2 = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "Unified",
                PumpId = 2,
                OilSale = 100m,
                DefSale = 0m,
                NozzleReadings = new List<NozzleReading> { CreateReading(2, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = 1000 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1000 } }
            };

            db.DsmEntries.AddRange(entry1, entry2);
            await db.SaveChangesAsync();

            db.CreditorRepayments.Add(new CreditorRepayment
            {
                CreditorName = "Debtor X",
                RepaymentDate = date.AddHours(4),
                ShiftNumber = "A",
                PaymentMode = "Cash",
                ChequeNo = $"[Entry:{entry1.DsmEntryId}:Cash]",
                Amount = 200
            });
            await db.SaveChangesAsync();
        }

        // Verify direct DsmEntryCalculationBuilder contract on entry1
        var calcService = _serviceProvider.GetRequiredService<IDsmCalculationService>();
        var dsmRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        var loaded = (await dsmRepo.GetEntriesForDateRangeAsync(date, date)).Data!;
        var loaded1 = loaded.Single(e => e.DsmEntryId == entry1.DsmEntryId);
        var loaded2 = loaded.Single(e => e.DsmEntryId == entry2.DsmEntryId);

        var dto1 = DsmEntryCalculationBuilder.FromEntryGroup(
            new[] { loaded1 },
            splitSettings: new DsmPaymentSplitSettings("A", true),
            oilSale: loaded1.OilSale,
            defSale: loaded1.DefSale,
            settledDebtorRepayments: 200m,
            includeSettledDebtorRepaymentsInCollection: true);
        var calc1 = calcService.Calculate(dto1);

        var dto2 = DsmEntryCalculationBuilder.FromEntryGroup(
            new[] { loaded2 },
            splitSettings: new DsmPaymentSplitSettings("A", true),
            oilSale: loaded2.OilSale,
            defSale: loaded2.DefSale,
            settledDebtorRepayments: 0m,
            includeSettledDebtorRepaymentsInCollection: true);
        var calc2 = calcService.Calculate(dto2);

        Assert.Equal(50m, dto1.PaymentCollection.CollectionReduction);
        Assert.Equal(200m, dto1.SettledDebtorRepayments);
        Assert.Equal(350m, dto1.OilSale);
        Assert.Equal(150m, dto1.DefSale);
        Assert.Equal(150m, calc1.Mismatch); // (1200 - 50 + 200 + 500) - (1000 + 500 + 200) = +150
        Assert.Equal(0m, calc2.Mismatch);

        var expectedPendingCount = (calc1.Mismatch > 0.01m ? 1 : 0) + (calc2.Mismatch > 0.01m ? 1 : 0);

        var vm = await CreateAndLoadDashboardAsync(date);
        var dayReport = await CalculateCanonicalDayReportAsync(date, date);

        Assert.Equal(expectedPendingCount, vm.PendingMismatchCount);
        Assert.Equal(dayReport.Difference, vm.TodayTotalMismatch, 2);
        Assert.Equal(dayReport.ActualCollection, vm.TodayCollection, 2);
    }

    // -------------------------------------------------------------------------
    // 6. CollectionReduction handling
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario06_CollectionReduction_MatchesReportServiceDayReport()
    {
        var date = new DateTime(2026, 9, 15);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Reduction",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 20, 100) },
                PaymentCollection = new PaymentCollection
                {
                    CollectionReduction = 250,
                    CollectionReductionRemark = "Short meter rebate"
                },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash2", TotalAmount = 2000 } }
            });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);
        var dayReport = await CalculateCanonicalDayReportAsync(date, date);

        Assert.Equal(250, dayReport.CollectionReduction, 2);
        Assert.Equal(1750, dayReport.ActualCollection, 2);
        Assert.Equal(-250, dayReport.Difference, 2);

        Assert.Equal(dayReport.ActualCollection, vm.TodayCollection, 2);
        Assert.Equal(dayReport.Difference, vm.TodayTotalMismatch, 2);
        Assert.Equal(2000, vm.TodayTotalCash, 2);
    }

    // -------------------------------------------------------------------------
    // 7. Settled debtor repayment handling (Legacy offset vs Toggle ON + D/D+1)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario07_SettledDebtorRepayment_MatchesLegacyOffsetAndUnifiedRepaymentWindow()
    {
        var date = new DateTime(2026, 9, 16);
        int entryId;

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            var entry = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Repay",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = 1300 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1300 } }
            };
            db.DsmEntries.Add(entry);
            await db.SaveChangesAsync();
            entryId = entry.DsmEntryId;

            db.CreditorRepayments.Add(new CreditorRepayment
            {
                CreditorName = "Debtor A",
                RepaymentDate = date.AddHours(4),
                ShiftNumber = "A",
                PaymentMode = "Cash",
                ChequeNo = $"[Entry:{entryId}:Cash]",
                Amount = 300
            });
            await db.SaveChangesAsync();
        }

        // Mode 1: Legacy OFF (DSM-collected repayment inside Cash1 is offset)
        await SetFeatureFlagsAsync(unifiedEnabled: false, includeDebtorRepayment: false);
        var vmLegacy = await CreateAndLoadDashboardAsync(date);
        var reportLegacy = await CalculateCanonicalDayReportAsync(date, date);

        Assert.Equal(1000, reportLegacy.ActualCollection, 2);
        Assert.Equal(0, reportLegacy.Difference, 2);
        Assert.Equal(reportLegacy.ActualCollection, vmLegacy.TodayCollection, 2);
        Assert.Equal(reportLegacy.Difference, vmLegacy.TodayTotalMismatch, 2);

        // Mode 2: Reconciliation_IncludeDebtorRepayment ON + Office repayment on D + D+1 Shift A morning repayment
        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.CreditorRepayments.AddRange(
                new CreditorRepayment
                {
                    CreditorName = "Office Debtor",
                    RepaymentDate = date.AddHours(12),
                    ShiftNumber = "B",
                    PaymentMode = "Cash",
                    ChequeNo = "Office-Receipt-1",
                    Amount = 400
                },
                new CreditorRepayment
                {
                    CreditorName = "Next Day Early Debtor",
                    RepaymentDate = date.AddDays(1).AddHours(4),
                    ShiftNumber = "A",
                    PaymentMode = "Cash",
                    ChequeNo = "DPlus1-ShiftA",
                    Amount = 500
                });
            await db.SaveChangesAsync();
        }

        await SetFeatureFlagsAsync(unifiedEnabled: false, includeDebtorRepayment: true);
        await LoadDashboardRangeAsync(vmLegacy, date, date);
        var reportDayD = await CalculateCanonicalDayReportAsync(date, date);

        // On D: 1300 Cash1 - 300 DSM offset + 700 (300 DSM + 400 Office) = 1700; D+1 Shift A resolves to BusinessDate D+1
        Assert.Equal(1700, reportDayD.ActualCollection, 2);
        Assert.Equal(reportDayD.ActualCollection, vmLegacy.TodayCollection, 2);
        Assert.Equal(reportDayD.Difference, vmLegacy.TodayTotalMismatch, 2);

        // On D+1: D+1 early-morning Shift A repayment is classified and included via SettlementWindowResolver
        await LoadDashboardRangeAsync(vmLegacy, date.AddDays(1), date.AddDays(1));
        var reportDayDPlus1 = await CalculateCanonicalDayReportAsync(date.AddDays(1), date.AddDays(1));
        Assert.Equal(500, reportDayDPlus1.ActualCollection, 2);
        Assert.Equal(reportDayDPlus1.ActualCollection, vmLegacy.TodayCollection, 2);
        Assert.Equal(reportDayDPlus1.Difference, vmLegacy.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 8. Oil, DEF and product sales handling (Legacy OilDefDailyLogs & Unified)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario08_OilDefAndProductSales_HandlesLegacyLogsAndUnifiedMode()
    {
        var legacyDate = new DateTime(2026, 9, 17);
        var unifiedDate = new DateTime(2026, 9, 18);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var oilProduct = new ProductMaster { ProductName = "2T Oil", Category = "Oil", Unit = "Litre", DefaultSaleRate = 200, IsActive = true };
            var defProduct = new ProductMaster { ProductName = "AdBlue DEF", Category = "DEF", Unit = "Litre", DefaultSaleRate = 100, IsActive = true };
            db.ProductMasters.AddRange(oilProduct, defProduct);

            var legacyShift = new Shift { ShiftDate = legacyDate, ShiftType = "A" };
            var unifiedShift = new Shift { ShiftDate = unifiedDate, ShiftType = "A" };
            db.Shifts.AddRange(legacyShift, unifiedShift);
            await db.SaveChangesAsync();

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = legacyShift.ShiftId,
                DsmName = "Legacy DSM",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = 1600 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1600 } }
            });

            db.OilDefDailyLogs.AddRange(
                new OilDefDailyLog { LogDate = legacyDate, ProductType = "Oil", ProductId = oilProduct.Id, ShiftId = legacyShift.ShiftId, SoldQuantity = 2 },
                new OilDefDailyLog { LogDate = legacyDate, ProductType = "DEF", ProductId = defProduct.Id, ShiftId = legacyShift.ShiftId, SoldQuantity = 2 }
            );

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = unifiedShift.ShiftId,
                DsmName = "Unified",
                PumpId = 1,
                OilSale = 450m,
                DefSale = 250m,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = 1000 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1000 } }
            });

            await db.SaveChangesAsync();
        }

        // Legacy OilDefDailyLogs
        await SetFeatureFlagsAsync(unifiedEnabled: false, includeDebtorRepayment: false);
        var vm = await CreateAndLoadDashboardAsync(legacyDate);
        var legacyReport = await CalculateCanonicalDayReportAsync(legacyDate, legacyDate);

        Assert.Equal(600, legacyReport.OilDefSalesTotal, 2);
        Assert.Equal(1600, vm.TodayTotalSale, 2);
        Assert.Equal(legacyReport.ActualCollection, vm.TodayCollection, 2);
        Assert.Equal(legacyReport.Difference, vm.TodayTotalMismatch, 2);

        // Unified OilSale / DefSale (in Unified mode, Cash1 holds pure fuel cash; OilSale/DefSale are added on top)
        await SetFeatureFlagsAsync(unifiedEnabled: true, includeDebtorRepayment: false);
        await LoadDashboardRangeAsync(vm, unifiedDate, unifiedDate);
        var unifiedReport = await CalculateCanonicalDayReportAsync(unifiedDate, unifiedDate);

        Assert.Equal(450, unifiedReport.ManualOilSaleTotal, 2);
        Assert.Equal(250, unifiedReport.ManualDefSaleTotal, 2);
        Assert.Equal(1000, vm.TodayTotalSale, 2);
        Assert.Equal(1700, vm.TodayCollection, 2);
        Assert.Equal(unifiedReport.ActualCollection, vm.TodayCollection, 2);
        Assert.Equal(unifiedReport.Difference, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 9. Repeated LoadDataAsync idempotency
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario09_RepeatedLoadDataAsync_IsStrictlyIdempotent()
    {
        var date = new DateTime(2026, 9, 19);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var sA = new Shift { ShiftDate = date, ShiftType = "A" };
            var sB = new Shift { ShiftDate = date, ShiftType = "B" };
            var sC = new Shift { ShiftDate = date, ShiftType = "C" };
            db.Shifts.AddRange(sA, sB, sC);
            await db.SaveChangesAsync();

            var eA = new DsmEntry
            {
                ShiftId = sA.ShiftId,
                DsmName = "DSM A",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = 300, PhonePeMorning = 200 },
                CashDenominations = new List<CashDenomination>
                {
                    new() { CashType = "Cash1", TotalAmount = 300 },
                    new() { CashType = "Cash2", TotalAmount = 100 },
                    new() { CashType = "Cash3", TotalAmount = 50 }
                },
                DebitEntries = new List<DebitEntry> { new() { DebtorName = "Debtor 1", Amount = 250 } },
                Expenses = new List<Expense> { new() { Description = "Tea", Amount = 50 } },
                KhandharePetroleumEntries = new List<KhandharePetroleumEntry> { new() { DsmName = "DSM A", Name = "KP", SlipNumber = "S1", Amount = 50, Date = date } }
            };
            var eB = new DsmEntry
            {
                ShiftId = sB.ShiftId,
                DsmName = "DSM B",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(3, "HSD", 10, 90) },
                PaymentCollection = new PaymentCollection { PhonePeDay = 900 }
            };
            var eC = new DsmEntry
            {
                ShiftId = sC.ShiftId,
                DsmName = "DSM C",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 5, 100) },
                PaymentCollection = new PaymentCollection { PhonePeNight = 500 }
            };
            db.DsmEntries.AddRange(eA, eB, eC);

            db.AgsShiftImports.Add(new AgsShiftImport
            {
                ImportDate = date,
                ShiftType = "C",
                IsActive = true,
                HsdOpeningStock = 5000,
                HsdClosingStock = 4900,
                NozzleReadings = new List<AgsNozzleReading>
                {
                    new() { PumpNumber = 1, NozzleNumber = 3, FuelType = "HSD", NetSaleLitres = 100 }
                }
            });

            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        var snapshot1 = CaptureSnapshot(vm);

        await InvokeLoadDataAsync(vm);
        await InvokeLoadAgsDataAsync(vm);
        var snapshot2 = CaptureSnapshot(vm);

        await InvokeLoadDataAsync(vm);
        await InvokeLoadAgsDataAsync(vm);
        var snapshot3 = CaptureSnapshot(vm);

        Assert.Equal(snapshot1, snapshot2);
        Assert.Equal(snapshot1, snapshot3);
    }

    private static (
        double Sale,
        double Litres,
        double Cash,
        double Digital,
        double Collection,
        double Mismatch,
        int PendingMismatch,
        double Creditors,
        double PhonePe,
        double CreditCard,
        double PetroCard,
        double BankCash,
        double CashInHand,
        double Expenses,
        int DebtorsCount,
        int RepaymentsCount,
        double AgsTotal,
        int AgsNozzleCount) CaptureSnapshot(DashboardViewModel vm) =>
        (
            vm.TodayTotalSale,
            vm.TodayTotalLitres,
            vm.TodayTotalCash,
            vm.TodayTotalDigital,
            vm.TodayCollection,
            vm.TodayTotalMismatch,
            vm.PendingMismatchCount,
            vm.TotalCreditorsToday,
            vm.TodayTotalPhonePe,
            vm.TodayTotalCreditCard,
            vm.TodayTotalPetroCard,
            vm.TodayTotalBankCash,
            vm.TodayTotalCashInHand,
            vm.TodayTotalExpenses,
            vm.TodayDebtorsList.Count,
            vm.Repayments.Count,
            vm.AgsDayTotal,
            vm.NozzleDaySummaries.Count
        );

    // -------------------------------------------------------------------------
    // 10. TotalCreditorsToday reset
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario10_TotalCreditorsToday_ResetsOnReloadAndEmptyDateSwitch()
    {
        var populatedDate = new DateTime(2026, 9, 20);
        var emptyDate = new DateTime(2026, 9, 21);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = populatedDate, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Creditors",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 5, 100) },
                DebitEntries = new List<DebitEntry>
                {
                    new() { DebtorName = "Alpha Transport", Amount = 300 },
                    new() { DebtorName = "Beta Logistics", Amount = 200 }
                }
            });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(populatedDate);

        Assert.Equal(500, vm.TotalCreditorsToday, 2);
        Assert.Equal(2, vm.TodayDebtorsList.Count);

        await InvokeLoadDataAsync(vm);
        await InvokeLoadDataAsync(vm);
        Assert.Equal(500, vm.TotalCreditorsToday, 2);
        Assert.Equal(2, vm.TodayDebtorsList.Count);

        await LoadDashboardRangeAsync(vm, emptyDate, emptyDate);
        Assert.Equal(0, vm.TotalCreditorsToday, 2);
        Assert.Empty(vm.TodayDebtorsList);
    }

    // -------------------------------------------------------------------------
    // 11. TID/OTP itemized collections (with scalars = 0)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario11_TidOtpItemizedCollections_AggregatesWhenScalarsAreZero()
    {
        var date = new DateTime(2026, 9, 22);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Itemized",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 14.5, 100) },
                PaymentCollection = new PaymentCollection
                {
                    PhonePeMorning = 0,
                    PhonePeDay = 0,
                    PhonePeNight = 0,
                    CreditCardMorning = 0,
                    CreditCardDay = 0,
                    CreditCardNight = 0,
                    PetroCardMorning = 0,
                    PetroCardDay = 0,
                    PetroCardNight = 0,
                    Items = new List<PaymentCollectionItem>
                    {
                        new() { CollectionTypeCode = "PHONEPE", Amount = 400, Tid = "TID-PH1", Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") },
                        new() { CollectionTypeCode = "PHONEPE", Amount = 150, Otp = "1234", Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") },
                        new() { CollectionTypeCode = "CREDIT_CARD", Amount = 350, Tid = "TID-CC1", Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") },
                        new() { CollectionTypeCode = "PINELABS_CARD", Amount = 250, Otp = "5678", Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") },
                        new() { CollectionTypeCode = "PETROCARD", Amount = 200, Tid = "TID-PC1", Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") },
                        new() { CollectionTypeCode = "PETROCARD", Amount = 100, Otp = "9012", Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") }
                    }
                }
            });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.Equal(550, vm.TodayTotalPhonePe, 2);
        Assert.Equal(600, vm.TodayTotalCreditCard, 2); // 350 CreditCard + 250 PineLabsCard
        Assert.Equal(300, vm.TodayTotalPetroCard, 2);
        Assert.Equal(1450, vm.TodayTotalDigital, 2);
        Assert.Equal(1450, vm.TodayCollection, 2);
        Assert.Equal(0, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 12. QR payment aggregation
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario12_QrPaymentAggregation_IncludesQrInPhonePeDigitalAndShiftTotals()
    {
        var date = new DateTime(2026, 9, 23);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            var shiftC = new Shift { ShiftDate = date, ShiftType = "C" };
            db.Shifts.AddRange(shiftA, shiftC);
            await db.SaveChangesAsync();

            db.DsmEntries.AddRange(
                new DsmEntry
                {
                    ShiftId = shiftA.ShiftId,
                    DsmName = "DSM QR A",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 5, 100) },
                    PaymentCollection = new PaymentCollection { PhonePeMorning = 250 },
                    QrPayments = new List<DsmQrPaymentEntry>
                    {
                        new() { DsmName = "DSM QR A", TargetDsmName = "DSM QR A", Amount = 250, Slot = "Morning", Date = date }
                    }
                },
                new DsmEntry
                {
                    ShiftId = shiftC.ShiftId,
                    DsmName = "DSM QR C",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(3, "HSD", 10, 90) },
                    PaymentCollection = new PaymentCollection { PhonePeNight = 550 },
                    QrPayments = new List<DsmQrPaymentEntry>
                    {
                        new() { DsmName = "DSM QR C", TargetDsmName = "DSM QR C", Amount = 350, Slot = "Night", Date = date }
                    }
                });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.Equal(1400, vm.TodayTotalPhonePe, 2); // (250+250) + (550+350)
        Assert.Equal(1400, vm.TodayTotalDigital, 2);
        Assert.Equal(1400, vm.TodayCollection, 2);
        Assert.Equal(500, vm.MorningShift!.TotalDigitalPayments, 2);
        Assert.Equal(900, vm.NightShift!.TotalDigitalPayments, 2);
        Assert.Equal(0, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 13. PhonePeDay and Shift C digital payment handling
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario13_PhonePeDayAndShiftCDigitalPayments_AggregateCorrectly()
    {
        var date = new DateTime(2026, 9, 24);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            var shiftC = new Shift { ShiftDate = date, ShiftType = "C" };
            db.Shifts.AddRange(shiftA, shiftC);
            await db.SaveChangesAsync();

            db.DsmEntries.AddRange(
                new DsmEntry
                {
                    ShiftId = shiftA.ShiftId,
                    DsmName = "DSM A",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 5, 100) },
                    PaymentCollection = new PaymentCollection
                    {
                        PhonePeMorning = 100,
                        PhonePeDay = 400
                    }
                },
                new DsmEntry
                {
                    ShiftId = shiftC.ShiftId,
                    DsmName = "DSM C",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(3, "HSD", 10, 90) },
                    PaymentCollection = new PaymentCollection
                    {
                        PhonePeNight = 300,
                        PhonePeCardNight = 150,
                        CreditCardNight = 250,
                        PetroCardNight = 200
                    }
                });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);
        var dayReport = await CalculateCanonicalDayReportAsync(date, date);

        Assert.Equal(800, vm.TodayTotalPhonePe, 2);
        Assert.Equal(150, vm.TodayTotalPhonePeCardNight, 2);
        Assert.Equal(250, vm.TodayTotalCreditCard, 2);
        Assert.Equal(200, vm.TodayTotalPetroCard, 2);
        Assert.Equal(1400, vm.TodayTotalDigital, 2);
        Assert.Equal(500, vm.MorningShift!.TotalDigitalPayments, 2);
        Assert.Equal(900, vm.NightShift!.TotalDigitalPayments, 2);
        Assert.Equal(dayReport.ActualCollection, vm.TodayCollection, 2);
        Assert.Equal(dayReport.Difference, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 14. Cash3 and dynamic payment breakdowns
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario14_Cash3AndDynamicPayments_AggregateIntoCashDigitalAndCollection()
    {
        var date = new DateTime(2026, 9, 25);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.CollectionTypes.AddRange(
                new CollectionTypeMaster { Code = "SBI_REDEEM", DisplayName = "SBI Redeem", Category = "Online", DisplayOrder = 10, IsActive = true },
                new CollectionTypeMaster { Code = "PAYTM", DisplayName = "Paytm", Category = "Online", DisplayOrder = 11, IsActive = true },
                new CollectionTypeMaster { Code = "PINELABS_CARD", DisplayName = "PineLabs Card", Category = "Card", HasTidBatch = true, DisplayOrder = 12, IsActive = true }
            );

            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Dynamic",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 18, 100) },
                CashDenominations = new List<CashDenomination>
                {
                    new() { CashType = "Cash1", TotalAmount = 500 },
                    new() { CashType = "Cash2", TotalAmount = 300 },
                    new() { CashType = "Cash3", TotalAmount = 200 }
                },
                PaymentCollection = new PaymentCollection
                {
                    CashDeposit = 500,
                    Items = new List<PaymentCollectionItem>
                    {
                        new() { CollectionTypeCode = "SBI_REDEEM", Amount = 150, Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") },
                        new() { CollectionTypeCode = "PAYTM", Amount = 250, Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") },
                        new() { CollectionTypeCode = "PINELABS_CARD", Amount = 400, Tid = "PL-01", Slot = "Morning", TransactionId = Guid.NewGuid().ToString("N") }
                    }
                }
            });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.Equal(500, vm.TodayTotalBankCash, 2);
        Assert.Equal(500, vm.TodayTotalCashInHand, 2); // Cash2 (300) + Cash3 (200)
        Assert.Equal(1000, vm.TodayTotalCash, 2);
        Assert.Equal(400, vm.TodayTotalCreditCard, 2);
        Assert.Equal(800, vm.TodayTotalDigital, 2);
        Assert.Equal(1800, vm.TodayCollection, 2);
        Assert.Equal(0, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 15. Gross sales vs testing sales
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario15_GrossSalesVsTestingSales_PreservesGrossSaleAndExcludesTestingFromCollection()
    {
        var date = new DateTime(2026, 9, 26);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var oilProduct = new ProductMaster { ProductName = "Engine Oil", Category = "Oil", Unit = "Bottle", DefaultSaleRate = 200, IsActive = true };
            db.ProductMasters.Add(oilProduct);

            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Testing",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 30, 100) },
                TestingEntries = new List<TestingEntry>
                {
                    new() { FuelType = "1", Litres = 0.5, Rate = 100, Amount = 50 }
                },
                PaymentCollection = new PaymentCollection { CashDeposit = 3150 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 3150 } }
            });

            db.ShiftOtherCash.Add(new ShiftOtherCash
            {
                ShiftId = shiftA.ShiftId,
                ShiftDate = date,
                ShiftNumber = "A",
                Description = "Misc Other Cash",
                Amount = 100
            });

            db.OilDefDailyLogs.Add(new OilDefDailyLog
            {
                LogDate = date,
                ProductType = "Oil",
                ProductId = oilProduct.Id,
                ShiftId = shiftA.ShiftId,
                SoldQuantity = 1
            });

            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);
        var dayReport = await CalculateCanonicalDayReportAsync(date, date);

        // Q1 preserved: TotalFuelAmount (3000 incl. 50 testing) + OtherCash (100) + OilDefSalesTotal (200) = 3300
        Assert.Equal(3300, vm.TodayTotalSale, 2);
        // Testing is excluded from collection; Oil (200) + Net Fuel (2950) = 3150
        Assert.Equal(3150, vm.TodayCollection, 2);
        Assert.Equal(dayReport.Difference, vm.TodayTotalMismatch, 2);
        Assert.Equal(0, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 16. KhandharePetroleumEntries & shift-level expenses
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario16_KhandharePetroleumAndShiftLevelExpenses_MatchCanonicalRules()
    {
        var date = new DateTime(2026, 9, 27);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            var entry = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Expenses",
                PumpId = 1,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 20, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = 1500 },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1500 } },
                Expenses = new List<Expense>
                {
                    new() { ShiftId = shiftA.ShiftId, Description = "DSM Tea", Amount = 100 }
                },
                KhandharePetroleumEntries = new List<KhandharePetroleumEntry>
                {
                    new() { DsmName = "DSM Expenses", Name = "Khandhare Self", SlipNumber = "KP-101", Amount = 400, Date = date }
                }
            };
            db.DsmEntries.Add(entry);

            // Shift-level expense (ShiftId != null, DsmEntryId == null): must NOT inflate TodayCollection or TodayTotalExpenses
            db.Expenses.Add(new Expense
            {
                ShiftId = shiftA.ShiftId,
                DsmEntryId = null,
                Description = "Shift Generator Maintenance",
                Amount = 300
            });

            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.Equal(500, vm.TodayTotalExpenses, 2); // 100 entry-level + 400 KhandharePetroleum
        Assert.Equal(2000, vm.TodayCollection, 2);    // 1500 Cash1 + 100 entry expense + 400 KhandharePetroleum
        Assert.Equal(0, vm.TodayTotalMismatch, 2);
    }

    // -------------------------------------------------------------------------
    // 17. Canonical mismatch parity (Balanced, Short, Excess + OwnerDashboardViewModel)
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(1000.0, 0.0)]
    [InlineData(850.0, -150.0)]
    [InlineData(1120.0, 120.0)]
    public async Task Scenario17_CanonicalMismatchParity_MatchesReportServiceAndOwnerDashboard(
        double cashCollected,
        double expectedMismatch)
    {
        var date = new DateTime(2026, 9, 28);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftA = new Shift { ShiftDate = date, ShiftType = "A" };
            db.Shifts.Add(shiftA);
            await db.SaveChangesAsync();

            db.DsmEntries.Add(new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "DSM Parity",
                PumpId = 1,
                GrossSales = 1000m,
                TotalCollection = (decimal)cashCollected,
                Mismatch = (decimal)expectedMismatch,
                NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                PaymentCollection = new PaymentCollection { CashDeposit = cashCollected },
                CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = cashCollected } }
            });
            await db.SaveChangesAsync();
        }

        var dashboardVm = await CreateAndLoadDashboardAsync(date);
        var dayReport = await CalculateCanonicalDayReportAsync(date, date);

        var ownerVm = _serviceProvider.GetRequiredService<OwnerDashboardViewModel>();
        _trackedDisposables.Add(ownerVm);
        ownerVm.StartDate = date;
        ownerVm.EndDate = date;
        await ownerVm.LoadDataAsync(false);

        Assert.Equal(expectedMismatch, dayReport.Difference, 2);
        Assert.Equal(dayReport.Difference, dashboardVm.TodayTotalMismatch, 2);
        Assert.Equal(dayReport.Difference, ownerVm.TodayTotalMismatch, 2);
        Assert.Equal(dayReport.ActualCollection, dashboardVm.TodayCollection, 2);
        Assert.Equal(dayReport.ActualCollection, ownerVm.TodayTotalCollection, 2);
    }

    // -------------------------------------------------------------------------
    // 18. AGS Shift C litres
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario18_AgsShiftCLitres_PopulatesShiftCTotalsNozzleRowsAndClosingStock()
    {
        var date = new DateTime(2026, 9, 29);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.AgsShiftImports.AddRange(
                new AgsShiftImport
                {
                    ImportDate = date,
                    ShiftType = "A",
                    IsActive = true,
                    HsdOpeningStock = 10000,
                    HsdClosingStock = 9800,
                    MsIOpeningStock = 8000,
                    MsIClosingStock = 7900,
                    MsIIOpeningStock = 4000,
                    MsIIClosingStock = 3950,
                    NozzleReadings = new List<AgsNozzleReading>
                    {
                        new() { PumpNumber = 1, NozzleNumber = 3, FuelType = "HSD", NetSaleLitres = 200 },
                        new() { PumpNumber = 1, NozzleNumber = 1, FuelType = "MS-I", NetSaleLitres = 100 },
                        new() { PumpNumber = 3, NozzleNumber = 7, FuelType = "MS-II", NetSaleLitres = 50 }
                    }
                },
                new AgsShiftImport
                {
                    ImportDate = date,
                    ShiftType = "B",
                    IsActive = true,
                    HsdOpeningStock = 9800,
                    HsdClosingStock = 9500,
                    MsIOpeningStock = 7900,
                    MsIClosingStock = 7750,
                    MsIIOpeningStock = 3950,
                    MsIIClosingStock = 3875,
                    NozzleReadings = new List<AgsNozzleReading>
                    {
                        new() { PumpNumber = 1, NozzleNumber = 3, FuelType = "HSD", NetSaleLitres = 300 },
                        new() { PumpNumber = 1, NozzleNumber = 1, FuelType = "MS-I", NetSaleLitres = 150 },
                        new() { PumpNumber = 3, NozzleNumber = 7, FuelType = "MS-II", NetSaleLitres = 75 }
                    }
                },
                new AgsShiftImport
                {
                    ImportDate = date,
                    ShiftType = "C",
                    IsActive = true,
                    HsdOpeningStock = 9500,
                    HsdClosingStock = 9050,
                    MsIOpeningStock = 7750,
                    MsIClosingStock = 7525,
                    MsIIOpeningStock = 3875,
                    MsIIClosingStock = 3750,
                    NozzleReadings = new List<AgsNozzleReading>
                    {
                        new() { PumpNumber = 1, NozzleNumber = 3, FuelType = "HSD", NetSaleLitres = 450 },
                        new() { PumpNumber = 1, NozzleNumber = 1, FuelType = "MS-I", NetSaleLitres = 225 },
                        new() { PumpNumber = 3, NozzleNumber = 7, FuelType = "MS-II", NetSaleLitres = 125 }
                    }
                });
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(date);

        Assert.True(vm.HasAgsData);
        Assert.True(vm.AgsShiftCImported);
        Assert.Equal(450, vm.AgsShiftCHsd, 2);
        Assert.Equal(225, vm.AgsShiftCMsI, 2);
        Assert.Equal(125, vm.AgsShiftCMsII, 2);
        Assert.Equal(800, vm.AgsShiftCTotal, 2);

        Assert.Equal(950, vm.AgsDayHsd, 2);
        Assert.Equal(475, vm.AgsDayMsI, 2);
        Assert.Equal(250, vm.AgsDayMsII, 2);
        Assert.Equal(1675, vm.AgsDayTotal, 2);

        var hsdNozzleRow = vm.NozzleDaySummaries.Single(r => r.PumpNumber == 1 && r.NozzleNumber == 3);
        Assert.Equal(200, hsdNozzleRow.ShiftALitres, 2);
        Assert.Equal(300, hsdNozzleRow.ShiftBLitres, 2);
        Assert.Equal(450, hsdNozzleRow.ShiftCLitres, 2);
        Assert.Equal(950, hsdNozzleRow.DayTotal, 2);

        Assert.Equal(10000, vm.HsdOpeningStock, 2);
        Assert.Equal(9050, vm.HsdClosingStock, 2); // From Shift C, not Shift A
    }

    // -------------------------------------------------------------------------
    // 19. AGS status formatting
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Scenario19_AgsStatusFormatting_HandlesFullPartialMultiDayAndEmptyReset()
    {
        var day1 = new DateTime(2026, 10, 1);
        var day2 = new DateTime(2026, 10, 2);
        var emptyDay = new DateTime(2026, 10, 3);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            db.AgsShiftImports.AddRange(
                new AgsShiftImport { ImportDate = day1, ShiftType = "A", IsActive = true, TotalHsdLitres = 100 },
                new AgsShiftImport { ImportDate = day1, ShiftType = "B", IsActive = true, TotalHsdLitres = 100 },
                new AgsShiftImport { ImportDate = day1, ShiftType = "C", IsActive = true, TotalHsdLitres = 100 },
                new AgsShiftImport { ImportDate = day2, ShiftType = "A", IsActive = true, TotalHsdLitres = 100 },
                new AgsShiftImport { ImportDate = day2, ShiftType = "B", IsActive = true, TotalHsdLitres = 100 }
            );
            await db.SaveChangesAsync();
        }

        var vm = await CreateAndLoadDashboardAsync(day1);
        Assert.True(vm.AgsAllShiftsImported);
        Assert.Contains("All 3 shifts imported", vm.AgsStatusLabel);

        await LoadDashboardRangeAsync(vm, day2, day2);
        Assert.False(vm.AgsAllShiftsImported);
        Assert.Contains("2/3 shifts imported (partial)", vm.AgsStatusLabel);

        await LoadDashboardRangeAsync(vm, day1, day2);
        Assert.False(vm.AgsAllShiftsImported);
        Assert.Contains("5/6 shifts imported (partial)", vm.AgsStatusLabel);

        await LoadDashboardRangeAsync(vm, emptyDay, emptyDay);
        Assert.False(vm.HasAgsData);
        Assert.False(vm.AgsAllShiftsImported);
        Assert.Equal("No AGS data imported for this date range", vm.AgsStatusLabel);
        Assert.Equal(0, vm.AgsDayTotal, 2);
        Assert.Equal(0, vm.AgsShiftCTotal, 2);
        Assert.Empty(vm.NozzleDaySummaries);
    }

    // -------------------------------------------------------------------------
    // 20. Date-range boundaries (month-end & year-end + D+1 Shift A repayments)
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(2026, 1, 31)]  // Month-end: 2026-01-31 -> 2026-02-01
    [InlineData(2026, 12, 31)] // Year-end: 2026-12-31 -> 2027-01-01
    public async Task Scenario20_DateRangeBoundaries_ExcludesDPlus1OperationalDataAcrossMonthAndYearEnd(
        int year,
        int month,
        int day)
    {
        await SetFeatureFlagsAsync(unifiedEnabled: false, includeDebtorRepayment: true);

        var dateD = new DateTime(year, month, day);
        var dateDPlus1 = dateD.AddDays(1);

        await using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shiftD = new Shift { ShiftDate = dateD, ShiftType = "A" };
            var shiftDPlus1 = new Shift { ShiftDate = dateDPlus1, ShiftType = "A" };
            db.Shifts.AddRange(shiftD, shiftDPlus1);
            await db.SaveChangesAsync();

            db.DsmEntries.AddRange(
                new DsmEntry
                {
                    ShiftId = shiftD.ShiftId,
                    DsmName = "DSM D",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 10, 100) },
                    PaymentCollection = new PaymentCollection { CashDeposit = 1000 },
                    CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 1000 } }
                },
                new DsmEntry
                {
                    ShiftId = shiftDPlus1.ShiftId,
                    DsmName = "DSM D+1",
                    PumpId = 1,
                    NozzleReadings = new List<NozzleReading> { CreateReading(1, "MS-I", 50, 100) },
                    PaymentCollection = new PaymentCollection { CashDeposit = 5000 },
                    CashDenominations = new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 5000 } }
                });

            db.ShiftOtherCash.AddRange(
                new ShiftOtherCash { ShiftId = shiftD.ShiftId, ShiftDate = dateD, ShiftNumber = "A", Description = "D Cash", Amount = 50 },
                new ShiftOtherCash { ShiftId = shiftDPlus1.ShiftId, ShiftDate = dateDPlus1, ShiftNumber = "A", Description = "D+1 Cash", Amount = 900 }
            );

            db.CreditorRepayments.AddRange(
                new CreditorRepayment
                {
                    CreditorName = "Debtor Day D",
                    RepaymentDate = dateD.AddHours(4),
                    ShiftNumber = "A",
                    PaymentMode = "Cash",
                    ChequeNo = "D-Early-A",
                    Amount = 200
                },
                new CreditorRepayment
                {
                    CreditorName = "Debtor Day D+1 Early",
                    RepaymentDate = dateDPlus1.AddHours(4),
                    ShiftNumber = "A",
                    PaymentMode = "Cash",
                    ChequeNo = "DPlus1-Early-A",
                    Amount = 300
                });

            await db.SaveChangesAsync();
        }

        // Single-day range [D, D] excludes D+1 DsmEntries, Shifts, and ShiftOtherCash
        var vm = await CreateAndLoadDashboardAsync(dateD);
        var dayDReport = await CalculateCanonicalDayReportAsync(dateD, dateD);

        Assert.Equal(1, vm.MorningShift!.TotalDsmEntries);
        Assert.Equal(1050, vm.TodayTotalSale, 2); // 1000 fuel + 50 ShiftOtherCash on D (excludes D+1 5000 + 900)
        Assert.Equal(10, vm.TodayTotalLitres, 2);
        Assert.Equal(dayDReport.ActualCollection, vm.TodayCollection, 2);
        Assert.Equal(dayDReport.Difference, vm.TodayTotalMismatch, 2);

        // Multi-day range [D, D+1] includes D+1 Shift A early-morning repayment via SettlementWindowResolver
        await LoadDashboardRangeAsync(vm, dateD, dateDPlus1);
        var combinedReport = await CalculateCanonicalDayReportAsync(dateD, dateDPlus1);

        Assert.Equal(6950, vm.TodayTotalSale, 2); // 1000 + 50 + 5000 + 900
        Assert.Equal(60, vm.TodayTotalLitres, 2);
        Assert.Equal(6500, combinedReport.ActualCollection, 2); // 1000 + 5000 + 200 + 300
        Assert.Equal(combinedReport.ActualCollection, vm.TodayCollection, 2);
        Assert.Equal(combinedReport.Difference, vm.TodayTotalMismatch, 2);
    }
}
