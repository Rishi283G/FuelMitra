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
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class ConnectedPumpNozzleLoadingTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public ConnectedPumpNozzleLoadingTests()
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

    private ServiceProvider BuildServices()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyroSync_ConnNozzle_" + Guid.NewGuid().ToString("N"));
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
        sc.AddScoped<AuthService>();

        var sp = sc.BuildServiceProvider();
        using var db = sp.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();
        SeedShreeMahakaleshwarPump3And4(db);
        return sp;
    }

    private static void SeedShreeMahakaleshwarPump3And4(FuelProDbContext db)
    {
        var mappings = new List<PumpMapping>
        {
            new() { PumpId = 3, NozzleNumber = 8, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 3, NozzleNumber = 10, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 3, NozzleNumber = 12, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 4, NozzleNumber = 7, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 4, NozzleNumber = 9, FuelType = "SPEED", TankName = "SPEED", IsActive = true },
            new() { PumpId = 4, NozzleNumber = 11, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
        };
        db.PumpMappings.AddRange(mappings);
        db.Settings.Add(new Setting
        {
            HsdRate = 98.19,
            MsIRate = 111.53,
            MsIIRate = 120.64,
            CngRate = 85.0
        });
        db.SaveChanges();
        PumpConfiguration.InitializeFromDb(mappings);
    }

    [Fact]
    public async Task NewEntry_AttachingConnectedPump_ShowsBothPrimaryAndConnectedNozzles()
    {
        using var sp = BuildServices();
        var vm = new DsmEntryViewModel(sp);
        await vm.LastNozzleLoadTask;

        var pump3 = vm.PumpOptions.Single(p => p.PumpId == 3);
        vm.SelectedPump = pump3;
        await vm.LastNozzleLoadTask;

        Assert.Equal(new[] { 8, 10, 12 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());

        var pump4 = vm.ConnectablePumpOptions.Single(p => p.PumpId == 4);
        vm.SelectedConnectedPump = pump4;
        await vm.LastNozzleLoadTask;

        Assert.Equal(new[] { 7, 8, 9, 10, 11, 12 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());
        Assert.Equal(4, vm.NozzleReadings.Single(r => r.NozzleNumber == 7).PumpId);
        Assert.Equal(4, vm.NozzleReadings.Single(r => r.NozzleNumber == 9).PumpId);
        Assert.Equal(4, vm.NozzleReadings.Single(r => r.NozzleNumber == 11).PumpId);
    }

    [Fact]
    public async Task NewEntry_WithEnteredPrimaryReadings_AttachingConnectedPump_PreservesEditsAndAddsConnectedNozzles()
    {
        using var sp = BuildServices();
        var vm = new DsmEntryViewModel(sp);
        await vm.LastNozzleLoadTask;

        vm.SelectedPump = vm.PumpOptions.Single(p => p.PumpId == 3);
        await vm.LastNozzleLoadTask;

        var n8 = vm.NozzleReadings.Single(r => r.NozzleNumber == 8);
        n8.OpeningReading = 245195.32;
        n8.ClosingReading = 245300.00;
        n8.Rate = 98.19;

        vm.SelectedConnectedPump = vm.ConnectablePumpOptions.Single(p => p.PumpId == 4);
        await vm.LastNozzleLoadTask;

        Assert.Equal(new[] { 7, 8, 9, 10, 11, 12 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());
        var preserved8 = vm.NozzleReadings.Single(r => r.NozzleNumber == 8);
        Assert.Equal(245195.32, preserved8.OpeningReading);
        Assert.Equal(245300.00, preserved8.ClosingReading);
    }

    [Fact]
    public async Task SavedOrHydratedEntry_AttachingConnectedPump_LoadsConnectedNozzles_AndPreservesSavedReadings()
    {
        using var sp = BuildServices();
        var prevServices = typeof(FuelPro.UI.App).GetProperty("Services")?.GetValue(null);
        typeof(FuelPro.UI.App).GetProperty("Services")?.SetValue(null, sp);
        try
        {
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                db.Shifts.Add(new Shift { ShiftId = 1, ShiftDate = new DateTime(2026, 12, 11), ShiftType = "B" });
                await db.SaveChangesAsync();
            }

            var dsmService = sp.GetRequiredService<DsmEntryService>();
            var saveRes = await dsmService.SaveCompleteEntryAsync(
                new DateTime(2026, 12, 11), "B", "SATISH WAGH", 3,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 8, FuelType = "HSD", OpeningReading = 245195.32, ClosingReading = 245295.32, Rate = 98.19 },
                    new() { NozzleNumber = 10, FuelType = "SPEED", OpeningReading = 15574.36, ClosingReading = 15674.36, Rate = 120.64 },
                    new() { NozzleNumber = 12, FuelType = "MS-I", OpeningReading = 149556.68, ClosingReading = 149656.68, Rate = 111.53 }
                },
                new PaymentCollection { Others = 33036 },
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination>());
            Assert.True(saveRes.Success, saveRes.Error);

            var vm = new DsmEntryViewModel(sp);
            var repo = sp.GetRequiredService<IDsmEntryRepository>();
            var loaded = (await repo.GetFullEntryAsync(saveRes.Data!.DsmEntryId)).Data!;
            await vm.HydrateFromEntryAsync(loaded);

            Assert.Equal(new[] { 8, 10, 12 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());

            // Now operator selects Pump 4 as Connect Pump while EditingEntryId.HasValue
            vm.SelectedConnectedPump = vm.ConnectablePumpOptions.Single(p => p.PumpId == 4);
            await vm.LastNozzleLoadTask;

            Assert.Equal(new[] { 7, 8, 9, 10, 11, 12 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());
            Assert.Equal(245195.32, vm.NozzleReadings.Single(r => r.NozzleNumber == 8).OpeningReading);
            Assert.Equal(245295.32, vm.NozzleReadings.Single(r => r.NozzleNumber == 8).ClosingReading);
            Assert.Equal(4, vm.NozzleReadings.Single(r => r.NozzleNumber == 7).PumpId);

            // Detaching removes only Pump 4 nozzles and keeps Pump 3 readings intact
            vm.ToggleOrClearConnectedPump(vm.SelectedConnectedPump);
            Assert.Equal(new[] { 8, 10, 12 }, vm.NozzleReadings.Select(r => r.NozzleNumber).ToArray());
            Assert.Equal(245295.32, vm.NozzleReadings.Single(r => r.NozzleNumber == 8).ClosingReading);
        }
        finally
        {
            typeof(FuelPro.UI.App).GetProperty("Services")?.SetValue(null, prevServices);
        }
    }
}
