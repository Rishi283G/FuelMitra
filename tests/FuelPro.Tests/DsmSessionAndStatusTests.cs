using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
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
using FuelPro.UI.ViewModels;
using FuelPro.UI.Views;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class DsmSessionAndStatusTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public DsmSessionAndStatusTests()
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

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> _fn;
        public CapturingHandler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return await _fn(request, body, cancellationToken);
        }
    }

    private sealed class CapturingSerilogSink : ILogEventSink
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public void Emit(LogEvent logEvent) => Messages.Enqueue(logEvent.RenderMessage());
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode code, object payload)
        => new(code)
        {
            Content = new StringContent(JsonConvert.SerializeObject(payload), System.Text.Encoding.UTF8, "application/json")
        };

    private (ServiceProvider Services, string DbPath) BuildServices(
        HttpMessageHandler handler,
        SyncSettings settings,
        string activeRole = "Manager",
        string activeUser = "mgr1",
        string activePin = "1234")
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyroSync_SessTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        var dbPath = Path.Combine(dir, "fuelPro.db");

        var sc = new ServiceCollection();
        sc.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        sc.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
        sc.AddTransient<ISettingsRepository, SettingsRepository>();
        sc.AddTransient<IUserRepository, UserRepository>();
        sc.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
        sc.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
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
        sc.AddSingleton(_ => new Rashtra.Licensing.LicenseManager("PSC", "PyroSyncMax"));
        sc.AddTransient<IDuplicateDataInspectionService, DuplicateDataInspectionService>();
        sc.AddTransient<DuplicateResolutionService>();

        var idDir = Path.Combine(dir, "identity");
        IInstallationIdentityProvider idProvider = new InstallationIdentityProvider(idDir, () => new InstallationEnvironmentSnapshot(
            "TEST-HW-GUID", "testuser", "TEST-PC", idDir, HasPriorLocalHistory: true));
        sc.AddSingleton(idProvider);

        var httpWrapper = new SupabaseHttpClient(new HttpClient(handler));
        sc.AddSingleton(httpWrapper);
        sc.AddSingleton<IOperatorSessionService>(sp => new CloudOperatorSessionService(idProvider, httpWrapper));
        sc.AddSingleton<SyncConfigService>(sp =>
        {
            var cfg = new SyncConfigService(sp, idProvider);
            cfg.OperatorSessionService = sp.GetRequiredService<IOperatorSessionService>();
            var auth = sp.GetService<AuthService>();
            if (auth != null)
            {
                auth.LoggedOut += () => cfg.OperatorSessionService?.ClearSessions();
            }
            return cfg;
        });
        sc.AddSingleton<IComputerCapabilityService, ComputerCapabilityService>();
        sc.AddSingleton<StationPairingService>();
        sc.AddTransient<DsmAuthAdminService>();
        sc.AddTransient<SupabaseDsmService>();
        sc.AddSingleton<SyncEngine>();
        sc.AddSingleton<ISyncSaveCoordinator>(sp => sp.GetRequiredService<SyncEngine>());
        sc.AddTransient<DsmManagementViewModel>();
        sc.AddTransient<LoginViewModel>();
        sc.AddTransient<DeveloperMainWindowViewModel>();

        var sp = sc.BuildServiceProvider();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Database.EnsureCreated();
            db.Users.Add(new User
            {
                Username = activeUser,
                Role = activeRole,
                PinHash = BCrypt.Net.BCrypt.HashPassword(activePin),
                IsActive = true
            });
            db.SaveChanges();
        }

        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(settings).GetAwaiter().GetResult();
        sp.GetRequiredService<AuthService>().LoginAsync(activeUser, activePin).GetAwaiter().GetResult();
        typeof(App).GetProperty("Services")?.SetValue(null, sp);
        typeof(App).GetProperty("DbPath")?.SetValue(null, dbPath);
        return (sp, dbPath);
    }

    private static SyncSettings MakeSettings(bool syncEnabled = true, bool includeUrlAndKey = true, bool includeStationAndMachine = true) => new()
    {
        SyncEnabled = syncEnabled,
        SupabaseUrl = includeUrlAndKey ? "https://mock.supabase.co" : "",
        SupabaseApiKey = includeUrlAndKey ? "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig" : "",
        StationId = includeStationAndMachine ? "MITALI" : "",
        MachineId = includeStationAndMachine ? "PC-MAIN" : "",
        ComputerRole = "Primary",
        MultiComputerEnabled = false
    };

    [Fact]
    public async Task Case01_NormalDesktopDsmCreation_DesktopOperatorPinSyncsPwaAuthWithoutDevCloudAuth()
    {
        var edgeRequests = new List<JObject>();
        var pushedDsmPayloads = new List<string>();
        const string secretPw = " ValidDsm!99 ";
        var expectedAuthId = Guid.NewGuid().ToString();

        var sink = new CapturingSerilogSink();
        var prevLogger = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        try
        {
            var handler = new CapturingHandler((req, body, _) =>
            {
                if (req.Method == HttpMethod.Options)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
                {
                    edgeRequests.Add(JObject.Parse(body));
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new { success = true, authUserId = expectedAuthId }));
                }
                if (req.Method == HttpMethod.Post && path.Contains("/rest/v1/DsmUsers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
                {
                    pushedDsmPayloads.Add(body);
                    return Task.FromResult(JsonResp(HttpStatusCode.Created, body));
                }
                return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
            });

            var settings = MakeSettings(syncEnabled: true);
            settings.StationId = "DEFOIL";
            var (sp, _) = BuildServices(handler, settings, activeRole: "Manager", activeUser: "Admin", activePin: "1234");
            using (sp)
            {
                // Simulate desktop LoginViewModel capturing Admin's PIN in memory (no Dev Cloud Auth / no StationOperators)
                var sessions = sp.GetRequiredService<IOperatorSessionService>();
                sessions.SetDesktopOperatorCredential("Admin", "1234", "Manager");

                using var vm = sp.GetRequiredService<DsmManagementViewModel>();
                await vm.LoadDataAsync();

                // 1. Create WITH password -> calls dsm-auth-admin with Admin PIN, saves AuthUserId, and immediately pushes DsmUsers
                vm.NewEmployeeCode = "005";
                vm.NewFullName = "aryan";
                vm.NewEmail = "aryan@gmail.com";
                vm.NewMobileNumber = "9999999933";
                vm.NewPassword = secretPw;

                await vm.CreateAccountCommand.ExecuteAsync(null);
                Assert.Contains("created successfully", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Single(edgeRequests);
                Assert.Equal("create", edgeRequests[0]["action"]?.ToString());
                Assert.Equal("Admin", edgeRequests[0]["actor_username"]?.ToString());
                Assert.Equal("1234", edgeRequests[0]["operator_pin"]?.ToString());
                Assert.Equal("aryan@gmail.com", edgeRequests[0]["personal_email"]?.ToString());
                Assert.Equal(secretPw, edgeRequests[0]["password"]?.ToString());

                using (var db = sp.GetRequiredService<FuelProDbContext>())
                {
                    var u = await db.DsmUsers.SingleAsync();
                    Assert.Equal(expectedAuthId, u.AuthUserId);
                    Assert.True(u.IsCloudAuthSynced);
                    Assert.True(BCrypt.Net.BCrypt.Verify(secretPw, u.LocalPasswordHash));
                    Assert.Null(u.PendingSyncPasswordProtected);
                    Assert.Equal("Synced", u.CloudSyncStatusText);
                }

                // Immediate push ran on CreateAccountAsync without waiting for full sync
                Assert.NotEmpty(pushedDsmPayloads);
                Assert.Contains(expectedAuthId, pushedDsmPayloads[0], StringComparison.Ordinal);
                Assert.DoesNotContain(secretPw, pushedDsmPayloads[0], StringComparison.Ordinal);
                Assert.DoesNotContain("LocalPasswordHash", pushedDsmPayloads[0], StringComparison.Ordinal);
                Assert.DoesNotContain("PendingSyncPasswordProtected", pushedDsmPayloads[0], StringComparison.Ordinal);
                Assert.DoesNotContain("IsCloudAuthSynced", pushedDsmPayloads[0], StringComparison.Ordinal);
            }

            Assert.DoesNotContain(sink.Messages, m => m.Contains(secretPw, StringComparison.Ordinal));
            Assert.DoesNotContain(sink.Messages, m => m.Contains("1234", StringComparison.Ordinal));
        }
        finally
        {
            Log.Logger = prevLogger;
        }
    }

    [Fact]
    public async Task Case05_WrongPin_FailsClosedOnEditPasswordUnlock_WithoutCloudCall()
    {
        int httpCalls = 0;
        const string realPin = "1234";
        const string wrongPin = "9999";

        var handler = new CapturingHandler((_, _, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activePin: realPin);
        using (sp)
        {
            using var dbSeed = sp.GetRequiredService<FuelProDbContext>();
            var existing = new DsmUser
            {
                EmployeeCode = "E301",
                FullName = "EDIT TARGET",
                Email = "edit@pump.in",
                MobileNumber = "9111122222",
                AuthUserId = "",
                IsActive = true,
                IsCloudAuthSynced = true
            };
            dbSeed.DsmUsers.Add(existing);
            await dbSeed.SaveChangesAsync();

            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            // Edit PIN unlock checks local Admin/Manager/Owner PIN: wrong PIN fails closed; valid local PIN unlocks cleanly
            vm.StartEditUserCommand.Execute(vm.DsmUsers.Single());
            vm.AdminUnlockPin = wrongPin;
            await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
            Assert.Equal(string.Empty, vm.AdminUnlockPin);
            Assert.False(vm.IsPasswordEditUnlocked);
            Assert.Contains("Invalid", vm.PasswordUnlockError, StringComparison.OrdinalIgnoreCase);

            vm.AdminUnlockPin = realPin;
            await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
            Assert.Equal(string.Empty, vm.AdminUnlockPin);
            Assert.True(vm.IsPasswordEditUnlocked);
            Assert.Equal(0, httpCalls);

            sp.GetRequiredService<AuthService>().Logout();
            Assert.False(vm.IsPasswordEditUnlocked);

            using var dbVerify = sp.GetRequiredService<FuelProDbContext>();
            Assert.Single(await dbVerify.DsmUsers.ToListAsync());
        }
    }

    [Theory]
    [InlineData(false, true, true)]   // Case 6: Sync disabled WITH URL/API key still configured
    [InlineData(false, false, false)] // Case 7a: Sync disabled AND incomplete cloud configuration
    [InlineData(true, false, true)]   // Case 7b: SyncEnabled=true BUT URL/key missing (unconfigured)
    public async Task Case06And07_SyncDisabledOrUnconfigured_SavesLocally_SkipsCloud_AndNeverShowsSessionError(
        bool syncEnabled,
        bool includeUrlAndKey,
        bool includeStationAndMachine)
    {
        int httpCalls = 0;
        var handler = new CapturingHandler((_, _, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var settings = MakeSettings(syncEnabled: syncEnabled, includeUrlAndKey: includeUrlAndKey, includeStationAndMachine: includeStationAndMachine);
        var (sp, _) = BuildServices(handler, settings);
        using (sp)
        {
            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            vm.NewEmployeeCode = "E401";
            vm.NewFullName = "LOCAL PENDING DSM";
            vm.NewEmail = "localpending@pump.in";
            vm.NewMobileNumber = "9876500444";
            vm.NewPassword = "LocalPass#1";

            await vm.CreateAccountCommand.ExecuteAsync(null);

            Assert.Equal(0, httpCalls);
            Assert.Contains("created successfully", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

            using var db = sp.GetRequiredService<FuelProDbContext>();
            var saved = await db.DsmUsers.SingleAsync();
            Assert.False(saved.IsCloudAuthSynced);
            Assert.True(string.IsNullOrEmpty(saved.AuthUserId));
            Assert.True(BCrypt.Net.BCrypt.Verify("LocalPass#1", saved.LocalPasswordHash));
            Assert.False(string.IsNullOrEmpty(saved.PendingSyncPasswordProtected));
            Assert.Equal("Pending Cloud", saved.CloudSyncStatusText);
        }
    }

    [Fact]
    public async Task Case08And09And12_OfflineCreateEditToggle_SyncsDsmUsersOnReconnect_WithNoSensitiveLeak()
    {
        bool online = false;
        var pushedDsmPayloads = new List<string>();
        var edgeActions = new List<string>();
        const string secretPw = "OutagePass!7";
        var provisionedId = Guid.NewGuid().ToString();

        var handler = new CapturingHandler((req, body, _) =>
        {
            if (!online)
                throw new HttpRequestException("Simulated genuine network outage");

            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                edgeActions.Add(JObject.Parse(body)["action"]?.ToString() ?? "");
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new { success = true, authUserId = provisionedId }));
            }
            if (req.Method == HttpMethod.Post && path.Contains("/rest/v1/DsmUsers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                pushedDsmPayloads.Add(body);
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true));
        using (sp)
        {
            sp.GetRequiredService<IOperatorSessionService>().SetDesktopOperatorCredential("mgr1", "1234", "Manager");

            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            vm.NewEmployeeCode = "E501";
            vm.NewFullName = "OUTAGE DSM";
            vm.NewEmail = "outage@pump.in";
            vm.NewMobileNumber = "9876500555";
            vm.NewPassword = secretPw;
            await vm.CreateAccountCommand.ExecuteAsync(null);

            Assert.Contains("created successfully", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var u = await db.DsmUsers.SingleAsync();
                Assert.False(u.IsCloudAuthSynced);
                Assert.True(BCrypt.Net.BCrypt.Verify(secretPw, u.LocalPasswordHash));
                Assert.False(string.IsNullOrEmpty(u.PendingSyncPasswordProtected));
            }

            // Restore network and trigger reconnect auto-sync -> provisions AuthUserId, wipes DPAPI, pushes DsmUsers directly
            online = true;
            var engine = sp.GetRequiredService<SyncEngine>();
            engine.Start();
            try
            {
                await engine.HandleConnectivityRestoredAsync();
            }
            finally
            {
                engine.Stop();
            }

            Assert.Contains("create", edgeActions);
            Assert.NotEmpty(pushedDsmPayloads);
            Assert.Contains(provisionedId, pushedDsmPayloads.Last());
            Assert.DoesNotContain(secretPw, pushedDsmPayloads.Last(), StringComparison.Ordinal);
            Assert.DoesNotContain("LocalPasswordHash", pushedDsmPayloads.Last(), StringComparison.Ordinal);
            Assert.DoesNotContain("PendingSyncPasswordProtected", pushedDsmPayloads.Last(), StringComparison.Ordinal);
            Assert.DoesNotContain("IsCloudAuthSynced", pushedDsmPayloads.Last(), StringComparison.Ordinal);

            using (var dbAfter = sp.GetRequiredService<FuelProDbContext>())
            {
                var synced = await dbAfter.DsmUsers.SingleAsync();
                Assert.Equal(provisionedId, synced.AuthUserId);
                Assert.True(synced.IsCloudAuthSynced);
                Assert.Null(synced.PendingSyncPasswordProtected);
            }
        }
    }

    [Fact]
    public void Case14_HeaderSyncStatus_DistinguishesDisabledRevokedOfflineConflictAndConnected_WithoutSpuriousOfflinePill()
    {
        var t = new DateTime(2026, 12, 9, 10, 0, 0);

        var disabled = MainWindowViewModel.MapSyncStatusDisplay(t, 0, false, "Sync disabled or unconfigured");
        Assert.Equal("Disabled", disabled.VisualState);
        Assert.Equal("Sync disabled or unconfigured", disabled.StatusText);
        Assert.False(disabled.IsConnected);
        Assert.False(disabled.ShowOfflineBanner);
        Assert.DoesNotContain("Offline — changes will sync", disabled.ToolTip, StringComparison.OrdinalIgnoreCase);

        var disabledStation = MainWindowViewModel.MapSyncStatusDisplay(t, 0, false, "Sync disabled: Station ID required");
        Assert.Equal("Disabled", disabledStation.VisualState);
        Assert.False(disabledStation.ShowOfflineBanner);

        var revoked = MainWindowViewModel.MapSyncStatusDisplay(t, 2, false, "Access Revoked: Workstation disabled");
        Assert.Equal("Revoked", revoked.VisualState);
        Assert.Equal("Access Revoked: Workstation disabled", revoked.StatusText);
        Assert.False(revoked.ShowOfflineBanner);

        var offline = MainWindowViewModel.MapSyncStatusDisplay(t, 3, false, "Offline");
        Assert.Equal("Offline", offline.VisualState);
        Assert.Equal("Offline — Waiting to reconnect (3 pending)", offline.StatusText);
        Assert.False(offline.IsConnected);
        Assert.True(offline.ShowOfflineBanner);

        var conflict = MainWindowViewModel.MapSyncStatusDisplay(t, 1, true, "Sync conflict (1 pending): Conflict on Settings");
        Assert.Equal("Conflict", conflict.VisualState);
        Assert.True(conflict.IsConnected);
        Assert.False(conflict.ShowOfflineBanner);

        var synced = MainWindowViewModel.MapSyncStatusDisplay(t, 0, true, "Synced");
        Assert.Equal("Synced", synced.VisualState);
        Assert.True(synced.IsConnected);
        Assert.False(synced.ShowOfflineBanner);
    }

    [Fact]
    public async Task Case14b_DeveloperRole_CreatesNormalDesktopDsmProfile_WithoutDevCloudAuthSession()
    {
        var (sp, _) = BuildServices(
            new CapturingHandler((_, _, _) => Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()))),
            MakeSettings(syncEnabled: true),
            activeRole: "Developer",
            activeUser: "Developer",
            activePin: "9999");

        using (sp)
        {
            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            vm.NewEmployeeCode = "E601";
            vm.NewFullName = "DEV CHECK";
            vm.NewEmail = "devcheck@pump.in";
            vm.NewMobileNumber = "9876500666";
            vm.NewPassword = "DevCheck!1";

            await vm.CreateAccountCommand.ExecuteAsync(null);

            Assert.Contains("created successfully", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

            vm.StartEditUserCommand.Execute(vm.DsmUsers.Single());
            vm.AdminUnlockPin = "9999";
            await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
            Assert.True(vm.IsPasswordEditUnlocked);
            sp.GetRequiredService<AuthService>().Logout();
            Assert.False(vm.IsPasswordEditUnlocked);
        }
    }

    [Fact]
    public async Task Case10And11And12_SyncDisabledEditPasswordAndToggle_UpdatesLocallyAndSyncsDsmUsersOnReenable()
    {
        var pushedPayloads = new List<string>();
        var edgeActions = new List<string>();
        var createdId = Guid.NewGuid().ToString();

        var handler = new CapturingHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(body))
                    edgeActions.Add(JObject.Parse(body)["action"]?.ToString() ?? "");
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new { success = true, authUserId = createdId }));
            }
            if (req.Method == HttpMethod.Post && path.Contains("/rest/v1/DsmUsers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                pushedPayloads.Add(body);
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: false));
        using (sp)
        {
            int userId;
            using (var dbSeed = sp.GetRequiredService<FuelProDbContext>())
            {
                var u = new DsmUser
                {
                    EmployeeCode = "E701",
                    FullName = "SYNC OFF TARGET",
                    Email = "offedit@pump.in",
                    MobileNumber = "9876500777",
                    AuthUserId = "",
                    IsActive = true,
                    IsCloudAuthSynced = true
                };
                dbSeed.DsmUsers.Add(u);
                await dbSeed.SaveChangesAsync();
                userId = u.DsmUserId;
            }

            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            var target = vm.DsmUsers.Single(u => u.DsmUserId == userId);
            vm.StartEditUserCommand.Execute(target);
            vm.AdminUnlockPin = "1234";
            await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
            Assert.True(vm.IsPasswordEditUnlocked);
            Assert.Equal(string.Empty, vm.AdminUnlockPin);
            Assert.Empty(edgeActions);

            vm.EditingFullName = "RENAMED LOCAL ONLY";
            vm.EditingNewPassword = "DisabledSyncPw!9";
            await vm.SaveUserEditCommand.ExecuteAsync(null);
            Assert.Contains("updated", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

            await vm.LoadDataAsync();
            await vm.ToggleUserActiveCommand.ExecuteAsync(vm.DsmUsers.Single(u => u.DsmUserId == userId));
            Assert.Contains("active state updated", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(edgeActions);

            using (var dbMid = sp.GetRequiredService<FuelProDbContext>())
            {
                var u = await dbMid.DsmUsers.SingleAsync(x => x.DsmUserId == userId);
                Assert.False(u.IsCloudAuthSynced);
                Assert.False(u.IsActive);
                Assert.True(BCrypt.Net.BCrypt.Verify("DisabledSyncPw!9", u.LocalPasswordHash));
                Assert.False(string.IsNullOrEmpty(u.PendingSyncPasswordProtected));
            }

            // Enable sync -> reconnect cycle provisions cloud auth + inactive state, wipes DPAPI, and pushes updated DsmUsers
            var cfg = sp.GetRequiredService<SyncConfigService>();
            var cur = await cfg.GetSettingsAsync();
            cur.SyncEnabled = true;
            await cfg.SaveSettingsAsync(cur);

            var engine = sp.GetRequiredService<SyncEngine>();
            engine.Start();
            try
            {
                await engine.HandleConnectivityRestoredAsync();
            }
            finally
            {
                engine.Stop();
            }

            Assert.Contains("create", edgeActions);
            Assert.Contains("toggle_active", edgeActions);
            Assert.NotEmpty(pushedPayloads);
            Assert.Contains("RENAMED LOCAL ONLY", pushedPayloads.Last());
            Assert.Contains(createdId, pushedPayloads.Last());
            Assert.DoesNotContain("DisabledSyncPw!9", pushedPayloads.Last(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Phase2_DuplicateEmployeeCode_BlocksDuplicateBeforeSave_AndHandlesSqliteFailureCleanly()
    {
        int edgeCalls = 0;
        var handler = new CapturingHandler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref edgeCalls);
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Owner", activeUser: "owner1", activePin: "9876");
        using (sp)
        {
            using (var vm = sp.GetRequiredService<DsmManagementViewModel>())
            {
                await vm.LoadDataAsync();

                vm.NewEmployeeCode = "EMP-DUP";
                vm.NewFullName = "First DSM";
                vm.NewEmail = "first@pump.in";
                vm.NewMobileNumber = "9999000111";
                vm.NewPassword = "Password#1";
                await vm.CreateAccountCommand.ExecuteAsync(null);
                Assert.Contains("created successfully", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("#2E7D32", vm.AccountStatusForeground);

                vm.NewEmployeeCode = "emp-dup";
                vm.NewFullName = "Second DSM";
                vm.NewEmail = "second@pump.in";
                vm.NewMobileNumber = "9999000222";
                vm.NewPassword = "Password#2";
                await vm.CreateAccountCommand.ExecuteAsync(null);
                Assert.Contains("Employee Code", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("#D32F2F", vm.AccountStatusForeground);
            }

            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                await db.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER trg_fail_dsm_insert BEFORE INSERT ON DsmUsers BEGIN SELECT RAISE(ABORT, 'simulated local sqlite failure'); END;");
            }

            using (var vm2 = sp.GetRequiredService<DsmManagementViewModel>())
            {
                vm2.NewEmployeeCode = "EMP-ROLLBACK";
                vm2.NewFullName = "Rollback User";
                vm2.NewEmail = "rb@pump.in";
                vm2.NewMobileNumber = "9999000333";
                vm2.NewPassword = "Password#3";
                await vm2.CreateAccountCommand.ExecuteAsync(null);
                Assert.Contains("Local save failed", vm2.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Equal(0, edgeCalls);

            using (var dbCheck = sp.GetRequiredService<FuelProDbContext>())
            {
                await dbCheck.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS trg_fail_dsm_insert;");
                Assert.False(await dbCheck.DsmUsers.AnyAsync(u => u.EmployeeCode == "EMP-ROLLBACK"));
            }
        }
    }

    [Fact]
    public async Task LegacyPendingDsmUsers_WithPendingProtectedPasswords_ProvisionAndPushToCloud()
    {
        var pushedPayloads = new List<string>();
        int edgeCalls = 0;

        var handler = new CapturingHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Options)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            if (path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                var seq = Interlocked.Increment(ref edgeCalls);
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new { success = true, authUserId = Guid.NewGuid().ToString() }));
            }
            if (req.Method == HttpMethod.Post && path.Contains("/rest/v1/DsmUsers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                pushedPayloads.Add(body);
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Manager", activeUser: "Admin", activePin: "1234");
        using (sp)
        {
            sp.GetRequiredService<IOperatorSessionService>().SetDesktopOperatorCredential("Admin", "1234", "Manager");

            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                db.DsmUsers.Add(new DsmUser
                {
                    EmployeeCode = "002",
                    FullName = "shivam sol",
                    Email = "shivam@gmail.com",
                    MobileNumber = "8383838383",
                    AuthUserId = "",
                    IsActive = true,
                    IsCloudAuthSynced = false,
                    LocalPasswordHash = BCrypt.Net.BCrypt.HashPassword("Shivam@123"),
                    PendingSyncPasswordProtected = OfflineCredentialProtector.Protect("Shivam@123")
                });
                db.DsmUsers.Add(new DsmUser
                {
                    EmployeeCode = "003",
                    FullName = "vishal dhavse",
                    Email = "vishal@gmail.com",
                    MobileNumber = "9383938293",
                    AuthUserId = "",
                    IsActive = true,
                    IsCloudAuthSynced = false,
                    LocalPasswordHash = BCrypt.Net.BCrypt.HashPassword("Vishal@123"),
                    PendingSyncPasswordProtected = OfflineCredentialProtector.Protect("Vishal@123")
                });
                await db.SaveChangesAsync();
            }

            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            Assert.Equal(2, vm.DsmUsers.Count);
            Assert.All(vm.DsmUsers, u => Assert.Equal("Pending Cloud", u.CloudSyncStatusText));

            var engine = sp.GetRequiredService<SyncEngine>();
            engine.Start();
            try
            {
                await engine.ForceSyncAsync();
            }
            finally
            {
                engine.Stop();
            }

            Assert.Equal(2, edgeCalls);
            Assert.NotEmpty(pushedPayloads);
            Assert.Contains("shivam sol", pushedPayloads.Last());
            Assert.Contains("vishal dhavse", pushedPayloads.Last());

            using var dbVerify = sp.GetRequiredService<FuelProDbContext>();
            Assert.Equal(0, await dbVerify.SyncChangeLogs.CountAsync(l => l.TableName == "DsmUsers" && !l.IsSynced));
            Assert.All(await dbVerify.DsmUsers.ToListAsync(), u =>
            {
                Assert.False(string.IsNullOrWhiteSpace(u.AuthUserId));
                Assert.True(u.IsCloudAuthSynced);
                Assert.Null(u.PendingSyncPasswordProtected);
                Assert.Equal("Synced", u.CloudSyncStatusText);
            });
        }
    }

    [Fact]
    public async Task Phase2_DeveloperOperatorEnrollmentTool_RequiresDeveloperAuth_EnrollsVerifiedOnly_AndReportsStatuses()
    {
        var upsertBodies = new List<JObject>();

        var handler = new CapturingHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
            {
                var obj = JObject.Parse(body!);
                var action = obj["action"]?.ToString();
                if (action == "list_operators")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        success = true,
                        operators = new[]
                        {
                            new { display_username = "existing_owner", username_norm = "existing_owner", role = "Owner", is_active = true, has_verifier = true }
                        }
                    }));
                }
                if (action == "upsert_operators")
                {
                    upsertBodies.Add(obj);
                    var ops = (obj["operators"] as JArray) ?? new JArray();
                    var resList = ops.Select(o => new
                    {
                        username = o["username"]?.ToString(),
                        status = string.IsNullOrEmpty(o["pin"]?.ToString()) ? "updated" : "enrolled"
                    }).ToList();
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        success = true,
                        synced_count = ops.Count,
                        results = resList
                    }));
                }
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        // First verify Manager CANNOT run SyncEnrollStationOperatorsCoreAsync (fails closed)
        var (mgrSp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Manager", activeUser: "mgr_caller", activePin: "1111");
        using (mgrSp)
        {
            var mgrDevVm = new DeveloperMainWindowViewModel();
            var denied = await mgrDevVm.SyncEnrollStationOperatorsCoreAsync();
            Assert.False(denied.Success);
            Assert.Empty(upsertBodies);
        }

        // Now verify Developer without DeveloperCloudSession FAILS CLOSED
        var (devSp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Developer", activeUser: "devuser", activePin: "9999");
        using (devSp)
        {
            using (var db = devSp.GetRequiredService<FuelProDbContext>())
            {
                db.Users.AddRange(
                    new User { Username = "existing_owner", Role = "Owner", PinHash = BCrypt.Net.BCrypt.HashPassword("2222"), IsActive = true },
                    new User { Username = "new_mgr", Role = "Manager", PinHash = BCrypt.Net.BCrypt.HashPassword("3333"), IsActive = true },
                    new User { Username = "wrongpin_mgr", Role = "Manager", PinHash = BCrypt.Net.BCrypt.HashPassword("4444"), IsActive = true },
                    new User { Username = "disabled_mgr", Role = "Manager", PinHash = BCrypt.Net.BCrypt.HashPassword("5555"), IsActive = false });
                await db.SaveChangesAsync();
            }

            var devVm = new DeveloperMainWindowViewModel();
            var noSessionRes = await devVm.SyncEnrollStationOperatorsCoreAsync();
            Assert.False(noSessionRes.Success);
            Assert.Contains("Developer Cloud Auth session", noSessionRes.Error, StringComparison.OrdinalIgnoreCase);

            // Establish Developer Cloud Session and run enrollment with valid PIN for new_mgr and wrong PIN for wrongpin_mgr
            devSp.GetRequiredService<IOperatorSessionService>().SetDeveloperSession(
                new DeveloperCloudSession("dev-jwt-token", "dev@pyrosync.app", DateTimeOffset.UtcNow.AddHours(1)));

            devVm.OperatorEnrollmentUsername = "new_mgr";
            devVm.OperatorEnrollmentPin = "3333";

            var okRes = await devVm.SyncEnrollStationOperatorsCoreAsync(new Dictionary<string, string>
            {
                ["wrongpin_mgr"] = "0000" // mismatch vs local hash!
            });
            Assert.True(okRes.Success, okRes.Error);
            Assert.Equal(string.Empty, devVm.OperatorEnrollmentPin); // Cleared!

            Assert.Single(upsertBodies);
            var sentOps = (upsertBodies[0]["operators"] as JArray)!;
            Assert.Contains(sentOps, o => o["username"]?.ToString() == "new_mgr" && o["pin"]?.ToString() == "3333");
            Assert.Contains(sentOps, o => o["username"]?.ToString() == "existing_owner");
            Assert.DoesNotContain(sentOps, o => o["username"]?.ToString() == "devuser");
            Assert.DoesNotContain(sentOps, o => o["username"]?.ToString() == "disabled_mgr");
            Assert.DoesNotContain(sentOps, o => o["username"]?.ToString() == "wrongpin_mgr");

            Assert.Contains(devVm.OperatorEnrollmentResults, r => r.Username == "wrongpin_mgr" && r.Status == "failed");
            Assert.Contains(devVm.OperatorEnrollmentResults, r => r.Username == "disabled_mgr" && r.Status == "skipped");
            Assert.Contains(devVm.OperatorEnrollmentResults, r => r.Username == "devuser" && r.Status == "skipped");
            Assert.Contains(devVm.OperatorEnrollmentResults, r => r.Username == "new_mgr" && r.Status == "enrolled");
        }
    }

    [Fact]
    public void Phase2_EdgeFunctionSource_EnforcesVerifiedGoTrueRecovery_AndNoPlaintextSecretsLogged()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dsmAuthSource = File.ReadAllText(Path.Combine(root, "supabase", "functions", "dsm-auth-admin", "index.ts"));
        var stationAdminSource = File.ReadAllText(Path.Combine(root, "supabase", "functions", "station-device-admin", "index.ts"));

        Assert.Contains("findVerifiedOrphanDsmAccount", dsmAuthSource);
        Assert.Contains("GOTRUE_IDENTITY_CONFLICT", dsmAuthSource);
        Assert.Contains("verifyStationDsmTarget", dsmAuthSource);
        Assert.Contains("app_metadata", dsmAuthSource);
        Assert.Contains("recoveredExisting: true", dsmAuthSource);
        Assert.Contains("resolveScopedAuthEmail", dsmAuthSource);
        Assert.Contains("resolveDeviceContext", dsmAuthSource);
        Assert.Contains("bcrypt.compareSync", dsmAuthSource);
        Assert.Contains("check_operator_auth_rate_limit", dsmAuthSource);
        Assert.DoesNotContain("console.log(rawPassword", dsmAuthSource);
        Assert.DoesNotContain("console.info(rawPassword", dsmAuthSource);
        Assert.DoesNotContain("console.log(rawPin", dsmAuthSource);
        Assert.DoesNotContain("console.info(rawPin", dsmAuthSource);

        Assert.Contains("list_operators", stationAdminSource);
        Assert.Contains("verifyDeveloperJwt", stationAdminSource);
        Assert.Contains("has_verifier", stationAdminSource);
    }

    [Fact]
    public void EdgeFunctions_UseApiKeyFallback_AndTreatLegacyAnonJwtAsOperatorPath()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var securitySource = File.ReadAllText(Path.Combine(root, "supabase", "functions", "_shared", "security.ts"));
        var stationAdminSource = File.ReadAllText(Path.Combine(root, "supabase", "functions", "station-device-admin", "index.ts"));
        var submissionAdminSource = File.ReadAllText(Path.Combine(root, "supabase", "functions", "dsm-submission-admin", "index.ts"));

        Assert.Contains("validateApiKeyHeaderWithFallback(req, env)", stationAdminSource);
        Assert.DoesNotContain("validateApiKeyHeader(req, env)", stationAdminSource);
        Assert.Contains("keyCheck.apiKeyHeader", stationAdminSource);

        Assert.Contains("validateApiKeyHeaderWithFallback(req, env)", submissionAdminSource);
        Assert.DoesNotContain("validateApiKeyHeader(req, env)", submissionAdminSource);
        Assert.Contains("keyCheck.apiKeyHeader", submissionAdminSource);

        Assert.Contains("isAnonJwt(bearerToken)", securitySource);
    }

    private static readonly Lazy<Dispatcher> StaDispatcher = new(() =>
    {
        using var ready = new ManualResetEventSlim(false);
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            EnsureWpfApplicationResources();
            ready.Set();
            Dispatcher.Run();
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    });

    private static void EnsureWpfApplicationResources()
    {
        try
        {
            if (Application.ResourceAssembly != typeof(App).Assembly)
            {
                Application.ResourceAssembly = typeof(App).Assembly;
            }
        }
        catch { }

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

        void EnsureConverter(string key, Func<object> factory)
        {
            if (!appRes.Contains(key))
            {
                appRes[key] = factory();
            }
        }

        EnsureConverter("BoolToVisibilityConverter", () => new BoolToVisibilityConverter());
        EnsureConverter("InverseBoolToVisibilityConverter", () => new InverseBoolToVisibilityConverter());
        EnsureConverter("InverseBoolConverter", () => new InverseBoolConverter());
        EnsureConverter("NullToVisibilityConverter", () => new NullToVisibilityConverter());
        EnsureConverter("StringToVisibilityConverter", () => new StringToVisibilityConverter());
        EnsureConverter("IntToColorConverter", () => new IntToColorConverter());
        EnsureConverter("IntToVisibilityConverter", () => new IntToVisibilityConverter());
    }

    private static Task RunOnStaAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        StaDispatcher.Value.InvokeAsync(async () =>
        {
            try
            {
                EnsureWpfApplicationResources();
                await action();
                tcs.TrySetResult(null);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private static IEnumerable<DependencyObject> EnumerateLogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                yield return dep;
                foreach (var nested in EnumerateLogicalDescendants(dep))
                {
                    yield return nested;
                }
            }
        }
    }

    [Fact]
    public async Task WpfView_StaThread_CreateDsmProfileWithoutPassword_AndEditPasswordWithLocalAdminPin_ProvisionsCloudAuth()
    {
        var edgeCalls = 0;
        var provisionedAuthId = Guid.NewGuid().ToString();

        var handler = new CapturingHandler((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Options)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            if (path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref edgeCalls);
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                {
                    success = true,
                    authUserId = provisionedAuthId
                }));
            }
            if (req.Method == HttpMethod.Post && path.Contains("/rest/v1/DsmUsers", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.Created, Array.Empty<object>()));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        await RunOnStaAsync(async () =>
        {
            var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Owner", activeUser: "owner1", activePin: "1234");
            using (sp)
            {
                using var vm = sp.GetRequiredService<DsmManagementViewModel>();
                var view = new DsmManagementView
                {
                    DataContext = vm
                };

                await vm.LoadDataAsync();

                var scrollViewers = EnumerateLogicalDescendants(view).OfType<ScrollViewer>().ToList();
                Assert.Contains(scrollViewers, sv => Grid.GetColumn(sv) == 0);

                var editPinBox = Assert.IsType<PasswordBox>(view.FindName("EditUnlockPinBox"));

                // 1. Create DSM profile WITHOUT password, email, mobile, or cloud operator session -> works immediately
                vm.NewEmployeeCode = "001";
                vm.NewFullName = "KARAN SUHAG";
                vm.NewEmail = "";
                vm.NewMobileNumber = "";
                vm.NewPassword = "";

                await vm.CreateAccountCommand.ExecuteAsync(null);

                Assert.Equal(0, edgeCalls);
                Assert.Contains("created successfully", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(vm.DsmUsers, u => u.EmployeeCode == "001" && u.FullName == "KARAN SUHAG");
                Assert.Contains(vm.ActiveDsmOptions, u => u.EmployeeCode == "001");

                DsmUser created;
                using (var db = sp.GetRequiredService<FuelProDbContext>())
                {
                    created = await db.DsmUsers.SingleAsync(u => u.EmployeeCode == "001");
                    Assert.Equal(string.Empty, created.AuthUserId);
                    Assert.True(created.IsCloudAuthSynced);
                    Assert.False(created.HasPendingCloudAuthSync);
                    Assert.Equal("Desktop Only", created.CloudSyncStatusText);
                    Assert.Null(created.LocalPasswordHash);
                    Assert.Null(created.PendingSyncPasswordProtected);
                }

                // 2. Local Owner/Manager/Admin PIN unlocks PasswordBox AND authorizes cloud provisioning
                vm.StartEditUserCommand.Execute(vm.DsmUsers.Single(u => u.EmployeeCode == "001"));

                editPinBox.Password = "9999";
                await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
                Assert.False(vm.IsPasswordEditUnlocked);
                Assert.Contains("Invalid", vm.PasswordUnlockError, StringComparison.OrdinalIgnoreCase);

                editPinBox.Password = "1234";
                Assert.Equal("1234", vm.AdminUnlockPin);
                await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
                Assert.True(vm.IsPasswordEditUnlocked);
                Assert.Equal(string.Empty, vm.AdminUnlockPin);
                Assert.Equal(string.Empty, editPinBox.Password);

                // 3. Edit the DSM profile with email + mobile + password -> creates Supabase Auth user & flips to Synced
                vm.EditingEmail = "karan@gmail.com";
                vm.EditingMobileNumber = "9876543210";
                vm.EditingNewPassword = "karan@123";
                await vm.SaveUserEditCommand.ExecuteAsync(null);

                Assert.False(vm.IsEditingUser);
                Assert.Equal(1, edgeCalls);
                using (var dbAfter = sp.GetRequiredService<FuelProDbContext>())
                {
                    var updated = await dbAfter.DsmUsers.SingleAsync(u => u.EmployeeCode == "001");
                    Assert.Equal(provisionedAuthId, updated.AuthUserId);
                    Assert.True(updated.IsCloudAuthSynced);
                    Assert.False(updated.HasPendingCloudAuthSync);
                    Assert.Equal("Synced", updated.CloudSyncStatusText);
                    Assert.True(BCrypt.Net.BCrypt.Verify("karan@123", updated.LocalPasswordHash));
                    Assert.Null(updated.PendingSyncPasswordProtected);
                }
            }
        });
    }

    [Fact]
    public void DsmAuthAdminService_FormatScopedAuthEmail_MatchesPwaConvention()
    {
        Assert.Equal("defoil.aryan@gmail.com",
            DsmAuthAdminService.FormatScopedAuthEmail("DEFOIL", "aryan@gmail.com", "9999999933", "005"));
        Assert.Equal("mitali-service-station.karan@gmail.com",
            DsmAuthAdminService.FormatScopedAuthEmail("MITALI-SERVICE-STATION", "karan@gmail.com", "9876543210", "001"));
        Assert.Equal("defoil.aryan@fuelpro.local",
            DsmAuthAdminService.FormatScopedAuthEmail("DEFOIL", "aryan", "9999999933", "005"));
        Assert.Equal("defoil.9999999933@fuelpro.local",
            DsmAuthAdminService.FormatScopedAuthEmail("DEFOIL", "", "9999999933", "005"));
    }

    [Fact]
    public async Task LoginViewModel_CapturesDesktopOperatorCredentialInMemory_AndLogoutClearsIt()
    {
        var handler = new CapturingHandler((_, _, _) =>
            Task.FromResult(JsonResp(HttpStatusCode.Unauthorized, new { success = false, code = "OPERATOR_NOT_ENROLLED" })));

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Manager", activeUser: "Admin", activePin: "1234");
        using (sp)
        {
            sp.GetRequiredService<AuthService>().Logout();
            var sessions = sp.GetRequiredService<IOperatorSessionService>();
            Assert.Null(sessions.CurrentDesktopCredential);

            var loginVm = new LoginViewModel
            {
                Username = "Admin",
                Pin = "1234"
            };
            await loginVm.LoginCommand.ExecuteAsync(null);

            Assert.Equal(string.Empty, loginVm.Pin);
            Assert.NotNull(sessions.CurrentDesktopCredential);
            Assert.Equal("Admin", sessions.CurrentDesktopCredential!.Username);
            Assert.Equal("1234", sessions.CurrentDesktopCredential.Pin);

            sp.GetRequiredService<AuthService>().Logout();
            Assert.Null(sessions.CurrentDesktopCredential);
        }
    }

    [Fact]
    public async Task PasswordlessDsmProfile_SyncsNormallyViaSyncEngine_WithoutAuthUserIdDeferral()
    {
        var pushedTables = new List<string>();
        var handler = new CapturingHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Options)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            if (req.Method == HttpMethod.Post && path.Contains("/rest/v1/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                var table = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
                pushedTables.Add(table);
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var settings = MakeSettings(syncEnabled: true);
        settings.MultiComputerEnabled = false;
        settings.ComputerRole = "Primary";

        var (sp, _) = BuildServices(handler, settings, activeRole: "Manager", activeUser: "mgr1", activePin: "1234");
        using (sp)
        {
            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            vm.NewEmployeeCode = "001";
            vm.NewFullName = "KARAN SUHAG";
            vm.NewPassword = "";
            await vm.CreateAccountCommand.ExecuteAsync(null);

            var engine = sp.GetRequiredService<SyncEngine>();
            engine.Start();
            try
            {
                await engine.ForceSyncAsync();
                Assert.True(engine.CurrentStatus.IsConnected);
                Assert.DoesNotContain("error", engine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("DsmUsers", pushedTables);

                using var dbVerify = sp.GetRequiredService<FuelProDbContext>();
                var unsyncedDsmLogs = await dbVerify.SyncChangeLogs
                    .CountAsync(l => l.TableName == "DsmUsers" && !l.IsSynced);
                Assert.Equal(0, unsyncedDsmLogs);
            }
            finally
            {
                engine.Stop();
            }
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "NOT_FOUND", "Requested function was not found", "EDGE_FUNCTION_NOT_DEPLOYED")]
    [InlineData(HttpStatusCode.Forbidden, "DEVICE_REVOKED", "Revoked by admin", "DEVICE_REVOKED")]
    [InlineData(HttpStatusCode.Unauthorized, "INVALID_OPERATOR_CREDENTIALS", "Invalid credentials", "INVALID_OPERATOR_CREDENTIALS")]
    public async Task CloudOperatorSessionService_NormalizesSupabase404NotFoundCode_AndFailsClosedOnRejections(
        HttpStatusCode statusCode,
        string serverCode,
        string serverMessage,
        string expectedFailureCode)
    {
        var handler = new CapturingHandler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResp(statusCode, new
                {
                    code = serverCode,
                    message = serverMessage
                }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Manager", activeUser: "mgr1", activePin: "1234");
        using (sp)
        {
            var sessions = sp.GetRequiredService<IOperatorSessionService>();
            var res = await sessions.AuthenticateOperatorWithPinAsync(
                "https://mock.supabase.co",
                "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig",
                "MITALI",
                "PC-MAIN",
                "mgr1",
                "1234");

            Assert.False(res.Success);
            Assert.Null(sessions.CurrentOperatorSession);
            Assert.Equal(expectedFailureCode, sessions.LastOperatorAuthFailureCode);
        }
    }

    [Fact]
    public async Task ToggleEditAndDeleteDsmProfile_WithoutCloudOperatorSession_NeverBlocksOrOpensPrompt()
    {
        var handler = new CapturingHandler((req, _, _) =>
        {
            if (req.Method == HttpMethod.Options)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.Unauthorized, new
                {
                    success = false,
                    code = "OPERATOR_SESSION_REQUIRED",
                    error = "Operator authentication session is required."
                }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (sp, _) = BuildServices(handler, MakeSettings(syncEnabled: true), activeRole: "Admin", activeUser: "admin1", activePin: "1234");
        using (sp)
        {
            int desktopOnlyId;
            int cloudLinkedId;
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var u1 = new DsmUser
                {
                    EmployeeCode = "D101",
                    FullName = "DESKTOP DSM",
                    AuthUserId = "",
                    IsActive = true,
                    IsCloudAuthSynced = true
                };
                var u2 = new DsmUser
                {
                    EmployeeCode = "D102",
                    FullName = "CLOUD DSM",
                    Email = "c102@pump.in",
                    MobileNumber = "9876540102",
                    AuthUserId = Guid.NewGuid().ToString(),
                    IsActive = true,
                    IsCloudAuthSynced = true
                };
                db.DsmUsers.AddRange(u1, u2);
                await db.SaveChangesAsync();
                desktopOnlyId = u1.DsmUserId;
                cloudLinkedId = u2.DsmUserId;
            }

            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            // 1. Toggle active states cleanly without cloud auth
            await vm.ToggleUserActiveCommand.ExecuteAsync(vm.DsmUsers.Single(u => u.DsmUserId == desktopOnlyId));
            await vm.ToggleUserActiveCommand.ExecuteAsync(vm.DsmUsers.Single(u => u.DsmUserId == cloudLinkedId));

            // 2. Edit desktopOnly profile name cleanly
            vm.StartEditUserCommand.Execute(vm.DsmUsers.Single(u => u.DsmUserId == desktopOnlyId));
            vm.EditingFullName = "DESKTOP DSM RENAMED";
            await vm.SaveUserEditCommand.ExecuteAsync(null);
            Assert.False(vm.IsEditingUser);

            // 3. Delete cloud-linked user locally cleanly
            await vm.DeleteUserWithoutConfirmationAsync(vm.DsmUsers.Single(u => u.DsmUserId == cloudLinkedId));

            using var dbVerify = sp.GetRequiredService<FuelProDbContext>();
            var remaining = await dbVerify.DsmUsers.SingleAsync();
            Assert.Equal("DESKTOP DSM RENAMED", remaining.FullName);
            Assert.False(remaining.IsActive);
            Assert.True(remaining.IsCloudAuthSynced);
        }
    }
}
