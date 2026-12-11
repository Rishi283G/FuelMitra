using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.UI;
using FuelPro.UI.ViewModels;
using FuelPro.UI.Views;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class DsmManagementAssignmentTests : IDisposable
{
    private static readonly object AppServicesLock = new();
    private readonly string _tempDir;
    private readonly string _dbPath;

    public DsmManagementAssignmentTests()
    {
        PumpConfiguration.ResetToDefaults();
        _tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_DsmMgmtTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "fuelPro_dsm_mgmt.db");
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task Scenario1_SelectingDsmThenSelectingPump_PreservesSelectedDsmUser()
    {
        await RunOnStaAsync(async () =>
        {
            using var env = CreateTestEnvironment();
            var (dsm1, _) = await SeedTwoActiveDsmsAsync(env.Provider);

            var vm = CreateViewModel(env.Provider);
            await vm.LoadDataAsync();

            var combo = BindComboBox(vm);

            // 1. User selects DSM
            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm1.DsmUserId);
            Assert.NotNull(vm.SelectedDsmUser);
            Assert.Equal(dsm1.DsmUserId, ((DsmUser)combo.SelectedItem).DsmUserId);

            // 2. User selects Pump
            vm.SelectedPumpId = 2;

            // 3. Selected DSM must remain preserved
            Assert.NotNull(vm.SelectedDsmUser);
            Assert.Equal(dsm1.DsmUserId, vm.SelectedDsmUser!.DsmUserId);
            Assert.NotNull(combo.SelectedItem);
            Assert.Equal(dsm1.DsmUserId, ((DsmUser)combo.SelectedItem).DsmUserId);
        });
    }

    [Fact]
    public async Task Scenario2_RefreshingDsmCollection_PreservesSelectedDsmById_AndPreservesConnectedPumps()
    {
        await RunOnStaAsync(async () =>
        {
            using var env = CreateTestEnvironment();
            var (dsm1, _) = await SeedTwoActiveDsmsAsync(env.Provider);

            var vm = CreateViewModel(env.Provider);
            await vm.LoadDataAsync();

            var combo = BindComboBox(vm);

            var initialSelection = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm1.DsmUserId);
            vm.SelectedDsmUser = initialSelection;
            vm.SelectedPumpId = 1;
            vm.ConnectedPumpOptions.First(c => c.PumpId == 2).IsSelected = true;
            vm.ConnectedPumpOptions.First(c => c.PumpId == 3).IsSelected = true;

            // Refresh collection (queries AsNoTracking -> produces brand-new DsmUser CLR instances)
            await vm.LoadDataAsync();

            Assert.NotNull(vm.SelectedDsmUser);
            Assert.Equal(dsm1.DsmUserId, vm.SelectedDsmUser!.DsmUserId);
            Assert.NotSame(initialSelection, vm.SelectedDsmUser);
            Assert.Contains(vm.SelectedDsmUser, vm.ActiveDsmOptions);
            Assert.Same(vm.SelectedDsmUser, combo.SelectedItem);

            // Connected pump selections must not be wiped during collection refresh
            Assert.True(vm.ConnectedPumpOptions.First(c => c.PumpId == 2).IsSelected);
            Assert.True(vm.ConnectedPumpOptions.First(c => c.PumpId == 3).IsSelected);
            Assert.False(vm.ConnectedPumpOptions.First(c => c.PumpId == 4).IsSelected);
        });
    }

    [Fact]
    public async Task Scenario3_BackgroundSyncRefresh_DoesNotClearValidSelectionOrConnectedPumps()
    {
        await RunOnStaAsync(async () =>
        {
            using var env = CreateTestEnvironment();
            var (dsm1, dsm2) = await SeedTwoActiveDsmsAsync(env.Provider);

            var vm = CreateViewModel(env.Provider);
            await vm.LoadDataAsync();

            var combo = BindComboBox(vm);

            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm2.DsmUserId);
            vm.SelectedPumpId = 3;
            vm.ConnectedPumpOptions.First(c => c.PumpId == 4).IsSelected = true;

            // Simulate background sync pulling a new active DSM / assignment and raising DsmProfileChanged
            using (var ctx = env.Provider.GetRequiredService<FuelProDbContext>())
            {
                ctx.DsmUsers.Add(new DsmUser
                {
                    EmployeeCode = "DSM003",
                    FullName = "Vikram Joshi",
                    MobileNumber = "9000000003",
                    Email = "vikram@test.local",
                    AuthUserId = "auth-3",
                    IsActive = true
                });
                ctx.DsmPumpAssignments.Add(new DsmPumpAssignment
                {
                    DsmUserId = dsm1.DsmUserId,
                    PumpId = 1,
                    ShiftType = "A",
                    IsActive = true
                });
                await ctx.SaveChangesAsync();
            }

            DsmEntryService.RaiseDsmProfileChanged();

            // Allow dispatched async LoadDataAsync to complete
            await WaitUntilAsync(() => vm.ActiveDsmOptions.Count == 3 && vm.PumpAssignments.Count == 1);

            Assert.NotNull(vm.SelectedDsmUser);
            Assert.Equal(dsm2.DsmUserId, vm.SelectedDsmUser!.DsmUserId);
            Assert.Same(vm.SelectedDsmUser, combo.SelectedItem);
            Assert.Equal(3, vm.SelectedPumpId);
            Assert.True(vm.ConnectedPumpOptions.First(c => c.PumpId == 4).IsSelected);
        });
    }

    [Fact]
    public async Task Scenario4_StaleAsyncRefresh_CannotOverwriteNewerSelectionOrNewerCollectionState()
    {
        await RunOnStaAsync(async () =>
        {
            var interceptor = new GateFirstDsmUsersQueryInterceptor();
            using var env = CreateTestEnvironment(interceptor);
            var (dsm1, dsm2) = await SeedTwoActiveDsmsAsync(env.Provider);

            var vm = CreateViewModel(env.Provider);
            // Complete constructor's initial load or wait for first gated load
            await interceptor.FirstQueryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // While load #1 (initial load with only [dsm1, dsm2]) is stalled mid-query:
            // Seed dsm3 in DB and run a newer refresh (#2) which completes immediately
            int dsm3Id;
            using (var ctx = env.Provider.GetRequiredService<FuelProDbContext>())
            {
                var dsm3 = new DsmUser
                {
                    EmployeeCode = "DSM003",
                    FullName = "Aarti Deshmukh",
                    MobileNumber = "9000000003",
                    Email = "aarti@test.local",
                    AuthUserId = "auth-3",
                    IsActive = true
                };
                ctx.DsmUsers.Add(dsm3);
                await ctx.SaveChangesAsync();
                dsm3Id = dsm3.DsmUserId;
            }

            // Newer refresh (#2) finishes first
            await vm.LoadDataAsync();
            Assert.Contains(vm.ActiveDsmOptions, u => u.DsmUserId == dsm3Id);

            // User selects DSM #3 and Pump 2
            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm3Id);
            vm.SelectedPumpId = 2;

            // Now release the stale #1 query whose snapshot did NOT have dsm3!
            interceptor.ReleaseFirstQuery();
            await Task.Delay(100);

            // Stale load #1 must be discarded: dsm3 stays in ActiveDsmOptions and remains selected
            Assert.Contains(vm.ActiveDsmOptions, u => u.DsmUserId == dsm3Id);
            Assert.NotNull(vm.SelectedDsmUser);
            Assert.Equal(dsm3Id, vm.SelectedDsmUser!.DsmUserId);
            Assert.Equal(2, vm.SelectedPumpId);
        });
    }

    [Fact]
    public async Task Scenario5_WhenSelectedDsmIsDeactivatedOrRemoved_SelectionIsClearedSafely()
    {
        await RunOnStaAsync(async () =>
        {
            using var env = CreateTestEnvironment();
            var (dsm1, dsm2) = await SeedTwoActiveDsmsAsync(env.Provider);

            var vm = CreateViewModel(env.Provider);
            await vm.LoadDataAsync();

            var combo = BindComboBox(vm);

            // Case A: Deactivate selected DSM (dsm1)
            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm1.DsmUserId);
            vm.SelectedPumpId = 1;
            vm.ConnectedPumpOptions.First(c => c.PumpId == 2).IsSelected = true;

            using (var ctx = env.Provider.GetRequiredService<FuelProDbContext>())
            {
                var dbUser = await ctx.DsmUsers.FirstAsync(u => u.DsmUserId == dsm1.DsmUserId);
                dbUser.IsActive = false;
                await ctx.SaveChangesAsync();
            }

            await vm.LoadDataAsync();

            Assert.Null(vm.SelectedDsmUser);
            Assert.Null(combo.SelectedItem);
            Assert.DoesNotContain(vm.ActiveDsmOptions, u => u.DsmUserId == dsm1.DsmUserId);
            Assert.All(vm.ConnectedPumpOptions, opt => Assert.False(opt.IsSelected));

            // Case B: Delete selected DSM (dsm2)
            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm2.DsmUserId);
            using (var ctx = env.Provider.GetRequiredService<FuelProDbContext>())
            {
                var dbUser = await ctx.DsmUsers.FirstAsync(u => u.DsmUserId == dsm2.DsmUserId);
                ctx.DsmUsers.Remove(dbUser);
                await ctx.SaveChangesAsync();
            }

            await vm.LoadDataAsync();

            Assert.Null(vm.SelectedDsmUser);
            Assert.Null(combo.SelectedItem);
            Assert.Empty(vm.ActiveDsmOptions);
        });
    }

    [Fact]
    public async Task Scenario6_AssignCommand_UsesRestoredDsmIdPumpIdShift_AndViewReusesDataContextWithoutDuplicateSubscriptions()
    {
        await RunOnStaAsync(async () =>
        {
            using var env = CreateTestEnvironment();
            var (dsm1, dsm2) = await SeedTwoActiveDsmsAsync(env.Provider);

            // Seed an existing active assignment on Pump 3 Shift B for dsm1 to verify replacement rule is preserved
            using (var ctx = env.Provider.GetRequiredService<FuelProDbContext>())
            {
                ctx.DsmPumpAssignments.Add(new DsmPumpAssignment
                {
                    DsmUserId = dsm1.DsmUserId,
                    PumpId = 3,
                    ShiftType = "B",
                    IsActive = true
                });
                await ctx.SaveChangesAsync();
            }

            var vm = CreateViewModel(env.Provider);
            await vm.LoadDataAsync();

            // Verify DsmManagementView reuses existing DataContext when already set (no duplicate VM / subscription)
            EnsureMaterialDesignResourcesLoaded();
            var view = new DsmManagementView { DataContext = vm };
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Assert.Same(vm, view.DataContext);

            // User selects DSM 2, Pump 3, Shift B, Connected Pump 4
            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm2.DsmUserId);
            vm.SelectedPumpId = 3;
            vm.SelectedShift = "B";
            vm.ConnectedPumpOptions.First(c => c.PumpId == 4).IsSelected = true;

            // Simulate background sync refresh right before clicking Assign
            DsmEntryService.RaiseDsmProfileChanged();
            await Task.Delay(80);

            // Click Assign
            await vm.CreateAssignmentCommand.ExecuteAsync(null);

            using (var verifyCtx = env.Provider.GetRequiredService<FuelProDbContext>())
            {
                var allForPump3ShiftB = await verifyCtx.DsmPumpAssignments
                    .Where(a => a.PumpId == 3 && a.ShiftType == "B")
                    .ToListAsync();

                Assert.Equal(2, allForPump3ShiftB.Count);
                Assert.Single(allForPump3ShiftB, a => a.IsActive);

                var active = allForPump3ShiftB.Single(a => a.IsActive);
                Assert.Equal(dsm2.DsmUserId, active.DsmUserId);
                Assert.Equal(3, active.PumpId);
                Assert.Equal("B", active.ShiftType);
                Assert.Equal(4, active.ConnectedPumpId);
            }

            // Disposing must unsubscribe cleanly so future profile events do not mutate disposed VM
            vm.Dispose();
            vm.SelectedDsmUser = null;
            DsmEntryService.RaiseDsmProfileChanged();
            await Task.Delay(50);
            Assert.Null(vm.SelectedDsmUser);
        });
    }

    private static void EnsureMaterialDesignResourcesLoaded()
    {
        if (Application.Current == null)
        {
            new Application();
        }
        var mdUri = new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesign2.Defaults.xaml");
        var merged = Application.Current!.Resources.MergedDictionaries;
        if (!merged.Any(d => d.Source == mdUri))
        {
            merged.Add(new MaterialDesignThemes.Wpf.BundledTheme
            {
                BaseTheme = MaterialDesignThemes.Wpf.BaseTheme.Light,
                PrimaryColor = MaterialDesignColors.PrimaryColor.Blue,
                SecondaryColor = MaterialDesignColors.SecondaryColor.LightBlue
            });
            merged.Add(new ResourceDictionary { Source = mdUri });
        }
    }

    private static ComboBox BindComboBox(DsmManagementViewModel vm)
    {
        var combo = new ComboBox
        {
            DataContext = vm,
            DisplayMemberPath = "FullName"
        };
        BindingOperations.SetBinding(combo, ItemsControl.ItemsSourceProperty, new Binding(nameof(DsmManagementViewModel.ActiveDsmOptions)));
        BindingOperations.SetBinding(combo, System.Windows.Controls.Primitives.Selector.SelectedItemProperty, new Binding(nameof(DsmManagementViewModel.SelectedDsmUser))
        {
            Mode = BindingMode.TwoWay
        });
        return combo;
    }

    private static DsmManagementViewModel CreateViewModel(IServiceProvider sp)
    {
        lock (AppServicesLock)
        {
            var prev = App.Services;
            try
            {
                typeof(App).GetProperty("Services")?.SetValue(null, sp);
                return sp.GetRequiredService<DsmManagementViewModel>();
            }
            finally
            {
                typeof(App).GetProperty("Services")?.SetValue(null, prev);
            }
        }
    }

    private TestEnvironment CreateTestEnvironment(IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(options =>
        {
            options.UseSqlite($"Data Source={_dbPath}");
            if (interceptor != null)
            {
                options.AddInterceptors(interceptor);
            }
        }, ServiceLifetime.Transient);

        services.AddLogging();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IUserRepository, UserRepository>();
        services.AddTransient<IDsmProfileRepository, DsmProfileRepository>();
        services.AddSingleton<AuthService>();
        services.AddSingleton<SyncConfigService>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddTransient<SupabaseDsmService>();
        services.AddTransient<DsmManagementViewModel>();

        var provider = services.BuildServiceProvider();
        using (var initCtx = provider.GetRequiredService<FuelProDbContext>())
        {
            initCtx.Database.EnsureCreated();
        }

        return new TestEnvironment(provider);
    }

    private static async Task<(DsmUser Dsm1, DsmUser Dsm2)> SeedTwoActiveDsmsAsync(IServiceProvider provider)
    {
        using var ctx = provider.GetRequiredService<FuelProDbContext>();
        var dsm1 = new DsmUser
        {
            EmployeeCode = "DSM001",
            FullName = "Ramesh Kumar",
            MobileNumber = "9000000001",
            Email = "ramesh@test.local",
            AuthUserId = "auth-1",
            IsActive = true
        };
        var dsm2 = new DsmUser
        {
            EmployeeCode = "DSM002",
            FullName = "Suresh Patil",
            MobileNumber = "9000000002",
            Email = "suresh@test.local",
            AuthUserId = "auth-2",
            IsActive = true
        };
        ctx.DsmUsers.AddRange(dsm1, dsm2);
        await ctx.SaveChangesAsync();
        return (dsm1, dsm2);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
    }

    private static Task RunOnStaAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource<object?>();
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Threading.SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));

            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                }
            });

            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private sealed class TestEnvironment : IDisposable
    {
        public ServiceProvider Provider { get; }
        public TestEnvironment(ServiceProvider provider) => Provider = provider;
        public void Dispose() => Provider.Dispose();
    }

    private sealed class GateFirstDsmUsersQueryInterceptor : DbCommandInterceptor
    {
        private int _dsmUserQueryCount;
        private readonly TaskCompletionSource<bool> _releaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> FirstQueryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseFirstQuery() => _releaseGate.TrySetResult(true);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"DsmUsers\"", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Increment(ref _dsmUserQueryCount) == 1)
            {
                FirstQueryStarted.TrySetResult(true);
                await _releaseGate.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
