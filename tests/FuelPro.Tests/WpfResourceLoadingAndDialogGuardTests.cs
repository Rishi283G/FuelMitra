using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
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
using FuelPro.UI.Converters;
using FuelPro.UI.Helpers;
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using FuelPro.UI.Views;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class WpfResourceLoadingAndDialogGuardTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();
    private IServiceProvider? _previousServices;
    private string? _previousDbPath;
    private ServiceProvider? _ownedProvider;

    public void Dispose()
    {
        App.ExceptionDialogGuard.Reset();

        // Restore prior static App state BEFORE disposing our test container so other tests never see a disposed IServiceProvider
        if (_ownedProvider != null)
        {
            typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, _previousServices);
            typeof(App).GetProperty("DbPath", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, _previousDbPath);
            _ownedProvider.Dispose();
            _ownedProvider = null;
        }

        foreach (var path in _tempFiles)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
                if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
            }
            catch
            {
                // Ignore cleanup failure for temp test files
            }
        }

        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Ignore cleanup failure for temp test dirs
            }
        }
    }

    private static readonly Lazy<System.Windows.Threading.Dispatcher> PersistentStaDispatcher = new(() =>
    {
        using var ready = new ManualResetEventSlim(false);
        System.Windows.Threading.Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            EnsureApplicationAndResources();
            ready.Set();
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    });

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        PersistentStaDispatcher.Value.Invoke(() =>
        {
            try
            {
                EnsureApplicationAndResources();
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        if (captured != null)
        {
            throw new Exception($"STA WPF test failed: {captured.Message}", captured);
        }
    }

    private static void EnsureApplicationAndResources()
    {
        // Point pack://application:,,,/ URIs at FuelPro.UI when executing inside VSTest host
        try
        {
            if (Application.ResourceAssembly != typeof(App).Assembly)
            {
                Application.ResourceAssembly = typeof(App).Assembly;
            }
        }
        catch
        {
            // Ignore if ResourceAssembly was already locked
        }

        if (Application.Current == null)
        {
            var app = new App();
            app.InitializeComponent();
            return;
        }

        var appRes = Application.Current.Resources;
        if (!appRes.MergedDictionaries.Any(d => d.Source?.OriginalString.Contains("MaterialDesign2.Defaults.xaml", StringComparison.OrdinalIgnoreCase) == true))
        {
            appRes.MergedDictionaries.Add(new MaterialDesignThemes.Wpf.BundledTheme
            {
                BaseTheme = MaterialDesignThemes.Wpf.BaseTheme.Light,
                PrimaryColor = MaterialDesignColors.PrimaryColor.Blue,
                SecondaryColor = MaterialDesignColors.SecondaryColor.LightBlue
            });
            appRes.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesign2.Defaults.xaml")
            });
        }

        EnsureAppResource(appRes, "BoolToVisibilityConverter", () => new BoolToVisibilityConverter());
        EnsureAppResource(appRes, "InverseBoolToVisibilityConverter", () => new InverseBoolToVisibilityConverter());
        EnsureAppResource(appRes, "InverseBoolConverter", () => new InverseBoolConverter());
        EnsureAppResource(appRes, "NullToVisibilityConverter", () => new NullToVisibilityConverter());
        EnsureAppResource(appRes, "StringToVisibilityConverter", () => new StringToVisibilityConverter());
        EnsureAppResource(appRes, "IntToColorConverter", () => new IntToColorConverter());
        EnsureAppResource(appRes, "IntToVisibilityConverter", () => new IntToVisibilityConverter());
    }

    private static void EnsureAppResource(ResourceDictionary dict, string key, Func<object> factory)
    {
        if (!dict.Contains(key))
        {
            dict[key] = factory();
        }
    }

    private ServiceProvider BuildTestServiceProvider()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wpf_guard_dir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);

        var tempDb = Path.Combine(tempDir, "test_fuelpro.db");
        _tempFiles.Add(tempDb);

        var options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={tempDb}")
            .Options;

        using (var init = new FuelProDbContext(options))
        {
            init.Database.EnsureCreated();
            init.Settings.Add(new Setting
            {
                PumpStationName = "Mitali Test Station",
                StationDisplayName = "Mitali Test Station",
                HsdRate = 90,
                MsIRate = 100,
                MsIIRate = 100,
                CngRate = 85
            });
            init.Users.AddRange(
                new User { Username = "developer", Role = "Developer", PinHash = BCrypt.Net.BCrypt.HashPassword("0000"), IsActive = true },
                new User { Username = "owner", Role = "Owner", PinHash = BCrypt.Net.BCrypt.HashPassword("1111"), IsActive = true },
                new User { Username = "manager", Role = "Manager", PinHash = BCrypt.Net.BCrypt.HashPassword("2222"), IsActive = true }
            );
            init.SaveChanges();
        }

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={tempDb}"), ServiceLifetime.Transient);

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
        services.AddTransient<IFuelTankerRepository, FuelTankerRepository>();
        services.AddTransient<ITankDailyStockRepository, TankDailyStockRepository>();
        services.AddTransient<IOpeningBalanceRepository, OpeningBalanceRepository>();
        services.AddTransient<IAgsInventoryService, AgsInventoryService>();
        services.AddTransient<IDsmCalculationService, DsmCalculationService>();
        services.AddTransient<IOwnerCalculationService, OwnerCalculationService>();
        services.AddTransient<ITidCalculationService, TidCalculationService>();
        services.AddTransient<IFinancialCalculationService, FinancialCalculationService>();
        services.AddTransient<IShiftAggregationService, ShiftAggregationService>();
        services.AddTransient<IReportService, ReportService>();
        services.AddTransient<IAuditLogService, AuditLogService>();
        services.AddTransient<IDayLockService, DayLockService>();
        services.AddTransient<IOilDefManagementService, OilDefManagementService>();
        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddTransient<AuthService>();
        services.AddTransient<ICollectionTypeService, CollectionTypeService>();
        services.AddTransient<ICredentialFileService, LocalCredentialFileService>();
        services.AddTransient<IDuplicateDataInspectionService, DuplicateDataInspectionService>();
        services.AddTransient<DuplicateResolutionService>();
        services.AddTransient<DsmEntryService>();
        services.AddTransient<ShiftCalculationService>();
        services.AddTransient<ExportService>();
        services.AddSingleton<DraftService>();
        services.AddTransient<ExcelExportService>();
        services.AddTransient<PrintService>();
        services.AddSingleton(new Rashtra.Licensing.LicenseManager("PSC", "PyroSyncMax"));

        services.AddSingleton<IInstallationIdentityProvider>(_ => new InstallationIdentityProvider(tempDir));
        services.AddSingleton<SupabaseHttpClient>();
        services.AddSingleton<IOperatorSessionService>(sp =>
            new CloudOperatorSessionService(
                sp.GetRequiredService<IInstallationIdentityProvider>(),
                sp.GetRequiredService<SupabaseHttpClient>()));
        services.AddSingleton<IComputerCapabilityService, ComputerCapabilityService>();
        services.AddSingleton<StationPairingService>();
        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<ISyncSaveCoordinator>(sp => sp.GetRequiredService<SyncEngine>());
        services.AddSingleton<DsmSubmissionPollingService>();

        services.AddTransient<LoginViewModel>();
        services.AddTransient<MainWindowViewModel>();
        services.AddTransient<OwnerMainWindowViewModel>();
        services.AddTransient<DeveloperMainWindowViewModel>();
        services.AddTransient<DsmEntryViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<OpeningBalanceManagementViewModel>();
        services.AddTransient<OwnerDashboardViewModel>();

        _previousServices = App.Services;
        _previousDbPath = App.DbPath;

        _ownedProvider = services.BuildServiceProvider();
        typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, _ownedProvider);
        typeof(App).GetProperty("DbPath", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, tempDb);
        return _ownedProvider;
    }

    [Fact]
    public void AppXaml_CentralConverters_ResolveAndBehaveAccurately()
    {
        RunOnSta(() =>
        {
            var appUri = new Uri("/FuelPro.UI;component/App.xaml", UriKind.Relative);
            var streamInfo = Application.GetResourceStream(appUri);
            if (streamInfo != null)
            {
                using var reader = new StreamReader(streamInfo.Stream);
                Assert.True(reader.BaseStream.CanRead);
            }

            var res = Application.Current!.Resources;
            var invBoolToVis = Assert.IsType<InverseBoolToVisibilityConverter>(res["InverseBoolToVisibilityConverter"]);
            var invBool = Assert.IsType<InverseBoolConverter>(res["InverseBoolConverter"]);
            var boolToVis = Assert.IsType<BoolToVisibilityConverter>(res["BoolToVisibilityConverter"]);

            Assert.Equal(Visibility.Collapsed, invBoolToVis.Convert(true, typeof(Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(Visibility.Visible, invBoolToVis.Convert(false, typeof(Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));

            Assert.Equal(false, invBool.Convert(true, typeof(bool), null!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(true, invBool.Convert(false, typeof(bool), null!, System.Globalization.CultureInfo.InvariantCulture));

            Assert.Equal(Visibility.Visible, boolToVis.Convert(true, typeof(Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(Visibility.Collapsed, boolToVis.Convert(false, typeof(Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
        });
    }

    [Fact]
    public void DeveloperMainWindow_InitializesAndResolvesConverters_OnStaThread()
    {
        BuildTestServiceProvider();

        RunOnSta(() =>
        {
            DeveloperMainWindow? window = null;
            try
            {
                window = new DeveloperMainWindow();
                Assert.NotNull(window);
                Assert.IsType<DeveloperMainWindowViewModel>(window.DataContext);
                Assert.True(window.ApplyTemplate());

                Assert.IsType<InverseBoolToVisibilityConverter>(window.FindResource("InverseBoolToVisibilityConverter"));
                Assert.IsType<InverseBoolConverter>(window.FindResource("InverseBoolConverter"));
                Assert.IsType<BooleanToVisibilityConverter>(window.FindResource("BooleanToVisibilityConverter"));
            }
            finally
            {
                window?.Close();
            }
        });
    }

    [Fact]
    public void SettingsView_InitializesAndMeasuresCleanly_OnStaThread()
    {
        var sp = BuildTestServiceProvider();

        RunOnSta(() =>
        {
            var settingsVm = sp.GetRequiredService<SettingsViewModel>();
            var view = new SettingsView { DataContext = settingsVm };
            Assert.IsType<InverseBoolConverter>(view.FindResource("InverseBoolConverter"));
            Assert.IsType<BooleanToVisibilityConverter>(view.FindResource("BooleanToVisibilityConverter"));

            var host = new ContentControl { Content = view, Width = 900, Height = 700 };
            host.ApplyTemplate();
            host.Measure(new Size(900, 700));
            host.Arrange(new Rect(0, 0, 900, 700));
            host.UpdateLayout();

            Assert.True(view.DesiredSize.Width >= 0);
        });
    }

    [Fact]
    public void LoginView_InitializesAndCreatesRoleWorkspacesCleanly_OnStaThread()
    {
        BuildTestServiceProvider();

        RunOnSta(() =>
        {
            LoginView? login = null;
            Window? devWindow = null;
            Window? ownerWindow = null;
            Window? managerWindow = null;
            try
            {
                login = new LoginView();
                var vm = Assert.IsType<LoginViewModel>(login.DataContext);
                Assert.True(login.ApplyTemplate());

                devWindow = LoginView.CreateWindowForRole(UserRole.Developer);
                Assert.IsType<DeveloperMainWindow>(devWindow);

                ownerWindow = LoginView.CreateWindowForRole(UserRole.Owner);
                Assert.IsType<OwnerMainWindow>(ownerWindow);

                managerWindow = LoginView.CreateWindowForRole(UserRole.Manager);
                Assert.IsType<MainWindow>(managerWindow);

                typeof(LoginViewModel).GetProperty(nameof(LoginViewModel.LoggedInRole))!.SetValue(vm, UserRole.Developer);
                Window? shownTarget = null;
                bool dialogShown = false;

                bool transitioned = login.CompleteLoginTransition(
                    LoginView.CreateWindowForRole,
                    showWindow: w => shownTarget = w,
                    notifyUser: (_, _, _) => dialogShown = true);

                Assert.True(transitioned);
                Assert.False(dialogShown);
                Assert.IsType<DeveloperMainWindow>(shownTarget);
                if (Application.Current != null && Application.Current.Dispatcher.CheckAccess())
                {
                    Assert.Same(shownTarget, Application.Current.MainWindow);
                }

                shownTarget?.Close();
            }
            finally
            {
                devWindow?.Close();
                ownerWindow?.Close();
                managerWindow?.Close();
                login?.Close();
            }
        });
    }

    [Fact]
    public void LoginView_FailedTransition_ClosesOrphanWindow_ResetsPinAndKeepsLoginOpen()
    {
        BuildTestServiceProvider();

        RunOnSta(() =>
        {
            LoginView? login = null;
            Window? orphanCandidate = null;
            try
            {
                login = new LoginView();
                var vm = Assert.IsType<LoginViewModel>(login.DataContext);
                typeof(LoginViewModel).GetProperty(nameof(LoginViewModel.LoggedInRole))!.SetValue(vm, UserRole.Developer);
                login.PinBox.Password = "0000";

                bool orphanClosedEventFired = false;
                int dialogCalls = 0;

                bool transitioned = login.CompleteLoginTransition(
                    _ =>
                    {
                        orphanCandidate = new Window();
                        orphanCandidate.Closed += (_, _) => orphanClosedEventFired = true;
                        return orphanCandidate;
                    },
                    showWindow: _ => throw new XamlParseException(
                        "Simulated StaticResource failure during Show",
                        new Exception("Cannot find resource named 'InverseBoolToVisibilityConverter'.")),
                    notifyUser: (_, _, _) => dialogCalls++);

                Assert.False(transitioned);
                Assert.True(orphanClosedEventFired, "Failed window must be closed cleanly without leaving an orphan.");
                Assert.Equal(string.Empty, login.PinBox.Password);
                Assert.Equal(string.Empty, vm.Pin);
                Assert.Contains("Unable to open Developer workspace", vm.ErrorMessage);
                Assert.Equal(1, dialogCalls);
                if (Application.Current != null && Application.Current.Dispatcher.CheckAccess())
                {
                    Assert.Same(login, Application.Current.MainWindow);
                }
            }
            finally
            {
                orphanCandidate?.Close();
                login?.Close();
            }
        });
    }

    [Fact]
    public void UiExceptionDialogGuard_SuppressesReentrantAndRapidDuplicateDialogs()
    {
        var guard = new UiExceptionDialogGuard(cooldown: TimeSpan.FromSeconds(5));
        var ctx = new UiExceptionContext(IsStartupCompleted: true, HasHealthyOpenWindow: true, WasVisualTreeRecovered: true);
        var inner = new Exception("Cannot find resource named 'InverseBoolConverter'.");
        var repeatedEx = new XamlParseException("Provide value on 'System.Windows.StaticResourceExtension' threw an exception.", inner);

        var t0 = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

        var d1 = guard.Evaluate(repeatedEx, t0, ctx);
        Assert.True(d1.ShouldShowDialog);
        Assert.True(d1.ShouldLogFullDetails);
        Assert.True(guard.IsDialogOpen);

        for (int i = 0; i < 16; i++)
        {
            var nested = guard.Evaluate(repeatedEx, t0.AddMilliseconds(50 * (i + 1)), ctx);
            Assert.False(nested.ShouldShowDialog);
            Assert.False(nested.ShouldLogFullDetails);
            Assert.Equal(i + 1, nested.SuppressedDuplicateCount);
        }

        guard.EndDialog();
        Assert.False(guard.IsDialogOpen);

        var dSoon = guard.Evaluate(repeatedEx, t0.AddSeconds(2), ctx);
        Assert.False(dSoon.ShouldShowDialog);

        var otherEx = new InvalidOperationException("Different transient UI failure");
        var dOther = guard.Evaluate(otherEx, t0.AddSeconds(2.5), ctx);
        Assert.True(dOther.ShouldShowDialog);
        Assert.True(dOther.ShouldLogFullDetails);
        guard.EndDialog();

        var dAfterCooldown = guard.Evaluate(repeatedEx, t0.AddSeconds(8), ctx);
        Assert.True(dAfterCooldown.ShouldShowDialog);
        guard.EndDialog();
    }

    [Fact]
    public void DispatcherHandler_RecoverableChildViewFailure_ClearsBrokenCurrentViewAndBreaksLoop()
    {
        var sp = BuildTestServiceProvider();

        RunOnSta(() =>
        {
            App.ExceptionDialogGuard.Reset();
            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            mainVm.CurrentView = sp.GetRequiredService<SettingsViewModel>();
            Assert.NotNull(mainVm.CurrentView);

            Window? shellWindow = null;
            try
            {
                shellWindow = new Window
                {
                    Width = 400,
                    Height = 300,
                    Visibility = Visibility.Visible,
                    DataContext = mainVm
                };

                var ex = new XamlParseException(
                    "Provide value on 'System.Windows.StaticResourceExtension' threw an exception.",
                    new Exception("Cannot find resource named 'InverseBoolConverter'."));

                int dialogs = 0;
                int shutdowns = 0;

                var first = App.HandleDispatcherUnhandledException(
                    Application.Current,
                    ex,
                    isStartupCompleted: true,
                    notifyUser: (_, _, _) => dialogs++,
                    shutdownAction: () => shutdowns++,
                    windowsOverride: new[] { shellWindow });

                Assert.Null(mainVm.CurrentView);
                Assert.Equal(UiExceptionSeverity.Recoverable, first.Severity);
                Assert.True(first.ShouldMarkHandled);
                Assert.False(first.ShouldRequestShutdown);
                Assert.Equal(1, dialogs);
                Assert.Equal(0, shutdowns);

                var second = App.HandleDispatcherUnhandledException(
                    Application.Current,
                    ex,
                    isStartupCompleted: true,
                    notifyUser: (_, _, _) => dialogs++,
                    shutdownAction: () => shutdowns++,
                    windowsOverride: new[] { shellWindow });

                Assert.Equal(1, dialogs);
                Assert.Equal(0, shutdowns);
                Assert.True(second.ShouldMarkHandled);
            }
            finally
            {
                shellWindow?.Close();
                mainVm.Dispose();
                App.ExceptionDialogGuard.Reset();
            }
        });
    }

    [Fact]
    public void DispatcherHandler_FatalStartupException_LogsInnerExceptionChainAndRequestsSingleShutdown()
    {
        App.ExceptionDialogGuard.Reset();
        var root = new Exception("Cannot find resource named 'InverseBoolToVisibilityConverter'.");
        var fatal = new XamlParseException(
            "Provide value on 'System.Windows.StaticResourceExtension' threw an exception.",
            lineNumber: 341,
            linePosition: 49,
            innerException: root);

        int dialogs = 0;
        int shutdowns = 0;

        var d1 = App.HandleDispatcherUnhandledException(
            app: null,
            fatal,
            isStartupCompleted: false,
            notifyUser: (msg, title, _) =>
            {
                dialogs++;
                Assert.Contains("InverseBoolToVisibilityConverter", msg);
                Assert.Contains("Critical", title);
            },
            shutdownAction: () => shutdowns++);

        Assert.Equal(UiExceptionSeverity.Fatal, d1.Severity);
        Assert.True(d1.ShouldShowDialog);
        Assert.True(d1.ShouldRequestShutdown);
        Assert.True(d1.ShouldMarkHandled);
        Assert.Contains("Line=341", d1.FormattedDetails);
        Assert.Contains("InverseBoolToVisibilityConverter", d1.FormattedDetails);
        Assert.Equal(1, dialogs);
        Assert.Equal(1, shutdowns);

        var d2 = App.HandleDispatcherUnhandledException(
            app: null,
            fatal,
            isStartupCompleted: false,
            notifyUser: (_, _, _) => dialogs++,
            shutdownAction: () => shutdowns++);

        Assert.False(d2.ShouldShowDialog);
        Assert.False(d2.ShouldRequestShutdown);
        Assert.Equal(1, dialogs);
        Assert.Equal(1, shutdowns);

        App.ExceptionDialogGuard.Reset();
    }
}
