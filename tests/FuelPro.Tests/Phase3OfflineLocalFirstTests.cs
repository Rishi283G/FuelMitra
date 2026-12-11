using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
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
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class Phase3OfflineLocalFirstTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public Phase3OfflineLocalFirstTests()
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

    private sealed class MockPhase3Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> _fn;
        public MockPhase3Handler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return await _fn(request, body, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonOk(string json)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        resp.Headers.Date = DateTimeOffset.UtcNow;
        return resp;
    }

    private (ServiceProvider Services, string DbPath, string TempDir) BuildServices(
        HttpMessageHandler httpHandler,
        SyncSettings settings)
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyroSync_Phase3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        var dbPath = Path.Combine(dir, "fuelPro.db");

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o =>
            o.UseSqlite($"Data Source={dbPath}"),
            ServiceLifetime.Transient);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());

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
        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddTransient<IDuplicateDataInspectionService, DuplicateDataInspectionService>();
        services.AddTransient<DuplicateResolutionService>();
        services.AddTransient<DraftService>();
        services.AddTransient<PrintService>();

        var idDir = Path.Combine(dir, "identity");
        IInstallationIdentityProvider idProvider = new InstallationIdentityProvider(idDir, () => new InstallationEnvironmentSnapshot(
            "TEST-HW-GUID", "testuser", "TEST-PC", idDir, HasPriorLocalHistory: true));
        services.AddSingleton(idProvider);
        var httpWrapper = new SupabaseHttpClient(new HttpClient(httpHandler));
        services.AddSingleton(httpWrapper);
        services.AddSingleton<IOperatorSessionService>(sp => new CloudOperatorSessionService(idProvider, httpWrapper));
        services.AddSingleton<SyncConfigService>(sp =>
        {
            var cfg = new SyncConfigService(sp, idProvider);
            cfg.OperatorSessionService = sp.GetRequiredService<IOperatorSessionService>();
            return cfg;
        });
        services.AddSingleton<StationPairingService>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddTransient<SupabaseDsmService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<ISyncSaveCoordinator>(sp => sp.GetRequiredService<SyncEngine>());

        services.AddTransient<DsmEntryViewModel>();
        services.AddTransient<DsmManagementViewModel>();

        var sp = services.BuildServiceProvider();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Database.EnsureCreated();
        }
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(settings).GetAwaiter().GetResult();

        typeof(App).GetProperty("Services")?.SetValue(null, sp);
        typeof(App).GetProperty("DbPath")?.SetValue(null, dbPath);
        return (sp, dbPath, dir);
    }

    private static SyncSettings CreateSettings(bool multiComputer = false) => new()
    {
        SyncEnabled = true,
        SupabaseUrl = "https://mock.supabase.co",
        SupabaseApiKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig",
        StationId = "MITALI",
        MachineId = "PC-MAIN",
        ComputerRole = "Primary",
        MultiComputerEnabled = multiComputer,
        LastPullTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        LastSyncTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    [Fact]
    public async Task DsmEntrySave_WhileSyncHttpIsStalledOffline_PreemptsHttpWaitAndFlushesEditsAndRecoversUncertainty()
    {
        var httpStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var httpCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new MockPhase3Handler(async (req, _, ct) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/SyncChangeLogs", StringComparison.OrdinalIgnoreCase))
            {
                httpStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException)
                {
                    httpCancelled.TrySetResult(true);
                    throw;
                }
            }
            return JsonOk("[]");
        });

        var settings = CreateSettings();
        var (sp, _, _) = BuildServices(handler, settings);
        using (sp)
        {
            var testDate = new DateTime(2026, 12, 5);
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                db.Users.Add(new User { Username = "dev", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), Role = "Developer", IsActive = true });
                db.Shifts.Add(new Shift { ShiftDate = testDate, ShiftType = "A", CreatedAt = DateTime.Now });
                db.PumpMappings.Add(new PumpMapping { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS-1", IsActive = true });
                await db.SaveChangesAsync();

                var auth = sp.GetRequiredService<AuthService>();
                typeof(AuthService).GetProperty(nameof(AuthService.CurrentUser))!.SetValue(auth, db.Users.First());
            }

            PumpConfiguration.InitializeFromDb(new List<PumpMapping>
            {
                new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS-1", IsActive = true }
            });

            var syncEngine = sp.GetRequiredService<SyncEngine>();
            // Start background pull stuck on a 30s slow/offline HTTP request
            var stalledSync = syncEngine.ForceSyncAsync();
            await httpStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var vm = sp.GetRequiredService<DsmEntryViewModel>();
            vm.SelectedDate = testDate;
            vm.SelectedShift = "A";
            vm.DsmName = "OFFLINE DSM";
            await vm.LoadSuggestionsAsync();
            vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);

            bool flushed = false;
            vm.FlushPendingUiEditsAction = () =>
            {
                flushed = true;
                var row = vm.NozzleReadings.First();
                row.OpeningReading = 100.0;
                row.ClosingReading = 110.0;
                row.Rate = 95.0;
                vm.Cash1.Denom500 = 1;
                vm.Cash1.TotalAmount = 950.0;
            };

            Assert.True(vm.CanSaveCurrentEntry);
            await vm.SaveEntryCommand.ExecuteAsync(null);

            Assert.True(flushed);
            Assert.True(await httpCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(vm.IsSaved, vm.StatusMessage);
            Assert.False(vm.IsSaveOutcomeUncertain);
            Assert.NotNull(vm.EditingEntryId);

            // Simulate uncertain save state & verify recovery unlocks cleanly and re-attaches existing local record
            vm.IsSaveOutcomeUncertain = true;
            Assert.False(vm.CanSaveCurrentEntry);
            await vm.RecoverSaveOutcomeCommand.ExecuteAsync(null);
            Assert.False(vm.IsSaveOutcomeUncertain);
            Assert.True(vm.EditingEntryId > 0);

            await stalledSync;
        }
    }

    [Fact]
    public async Task FeatureToggleService_InitializesSynchronously_SavesOffline_AndOlderRemoteDoesNotOverwritePendingLocalSettings()
    {
        var olderRemoteUtc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var remoteFeatures = new List<AppFeatureSetting>
        {
            new() { FeatureKey = "Operations_AllowManagerEditOpeningReadings", TargetRole = "Manager", DisplayName = "Allow Manager", Category = "Operations", DisplayOrder = 1, IsEnabled = false }
        };

        var handler = new MockPhase3Handler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                var row = new JArray
                {
                    new JObject
                    {
                        ["SyncGuid"] = Guid.NewGuid().ToString(),
                        ["station_id"] = "MITALI",
                        ["StationName"] = "OLD REMOTE NAME",
                        ["AppFeatureSettingsJson"] = JsonConvert.SerializeObject(remoteFeatures),
                        ["LastUpdated"] = olderRemoteUtc.ToString("o"),
                        ["updated_at"] = olderRemoteUtc.ToString("o")
                    }
                };
                return Task.FromResult(JsonOk(row.ToString()));
            }
            return Task.FromResult(JsonOk("[]"));
        });

        var settings = CreateSettings();
        var (sp, _, _) = BuildServices(handler, settings);
        using (sp)
        {
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                db.AppFeatureSettings.Add(new AppFeatureSetting
                {
                    FeatureKey = "Operations_AllowManagerEditOpeningReadings",
                    TargetRole = "Manager",
                    DisplayName = "Allow Manager",
                    Category = "Operations",
                    DisplayOrder = 1,
                    IsEnabled = false
                });
                db.Settings.Add(new Setting
                {
                    PumpStationName = "MITALI LOCAL",
                    LastUpdated = DateTime.Now
                });
                await db.SaveChangesAsync();
            }

            // Toggle feature offline and save locally
            var featureSvc = sp.GetRequiredService<IFeatureToggleService>();
            var list = await featureSvc.GetAllFeaturesAsync();
            list.Single(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings").IsEnabled = true;
            Assert.True(await featureSvc.SaveFeaturesAsync(list));

            // Brand-new synchronous FeatureToggleService instance reads true immediately on first call without async race
            var freshSvc = new FeatureToggleService(sp);
            Assert.True(freshSvc.IsFeatureEnabled("Operations_AllowManagerEditOpeningReadings", false));

            // Pull an OLDER remote Settings snapshot -> must NOT overwrite pending newer local Settings!
            var syncEngine = sp.GetRequiredService<SyncEngine>();
            var (pullOk, msg) = await syncEngine.PullStationSnapshotFromCloudAsync("MITALI");
            Assert.False(pullOk);
            Assert.Contains("Preserved newer pending local Settings", msg, StringComparison.OrdinalIgnoreCase);

            using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
            var persistedFlag = await verifyDb.AppFeatureSettings.SingleAsync(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings");
            Assert.True(persistedFlag.IsEnabled);
            Assert.True(await verifyDb.SyncChangeLogs.AnyAsync(l => l.TableName == "Settings" && !l.IsSynced));
        }
    }

    [Fact]
    public async Task OfflineDsmCreation_StoresHashAndDpapi_WipesOnReconnectAutoSync_AndStationDevicesCachesOffline()
    {
        bool online = false;
        var provisionedAuthId = Guid.NewGuid().ToString();
        var pushedDsmPayloads = new List<JObject>();
        var nonAuthPayloads = new List<string>();

        var handler = new MockPhase3Handler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (!online)
            {
                throw new HttpRequestException("Simulated offline network");
            }

            if (!string.IsNullOrWhiteSpace(body) &&
                !path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                nonAuthPayloads.Add(body);
            }

            if (path.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
            {
                var reqObj = JObject.Parse(body!);
                var action = reqObj["action"]?.ToString();
                if (action == "verify_developer")
                {
                    return Task.FromResult(JsonOk("{\"success\":true}"));
                }
                if (action == "list_devices")
                {
                    var resp = new JObject
                    {
                        ["success"] = true,
                        ["devices"] = new JArray
                        {
                            new JObject
                            {
                                ["station_id"] = "MITALI",
                                ["MachineId"] = "PC-MAIN",
                                ["MachineName"] = "BOOK-PC",
                                ["Role"] = "Primary",
                                ["IsAuthorized"] = true
                            }
                        }
                    };
                    return Task.FromResult(JsonOk(resp.ToString()));
                }
            }

            if (path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonOk(JsonConvert.SerializeObject(new
                {
                    success = true,
                    authUserId = provisionedAuthId
                })));
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/DsmUsers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                foreach (var obj in JArray.Parse(body).OfType<JObject>())
                    pushedDsmPayloads.Add(obj);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }

            return Task.FromResult(JsonOk("[]"));
        });

        var settings = CreateSettings(multiComputer: false);
        var (sp, _, _) = BuildServices(handler, settings);
        using (sp)
        {
            var auth = sp.GetRequiredService<AuthService>();
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var dev = new User { Username = "devadmin", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), Role = "Developer", IsActive = true };
                db.Users.Add(dev);
                await db.SaveChangesAsync();
                typeof(AuthService).GetProperty(nameof(AuthService.CurrentUser))!.SetValue(auth, dev);
            }

            var opSessions = sp.GetRequiredService<IOperatorSessionService>();
            typeof(CloudOperatorSessionService).GetField("_developerSession", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(opSessions, new DeveloperCloudSession("dev-jwt", "devadmin@pyrosync.app", DateTimeOffset.UtcNow.AddHours(1)));

            // 1. Offline StationDevices cache test: load online first -> caches to AppMeta -> then load offline -> returns cached row!
            var pairing = sp.GetRequiredService<StationPairingService>();
            online = true;
            var onlineDevices = await pairing.ListStationDevicesAsync("MITALI");
            Assert.Single(onlineDevices);
            Assert.False(pairing.LastListUsedOfflineCache);

            online = false;
            var offlineDevices = await pairing.ListStationDevicesAsync("MITALI");
            Assert.Single(offlineDevices);
            Assert.True(pairing.LastListUsedOfflineCache);
            Assert.Equal("PC-MAIN", offlineDevices[0].MachineId);

            // 2. Create DSM user OFFLINE
            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            vm.NewEmployeeCode = "D101";
            vm.NewFullName = "OFFLINE WORKER";
            vm.NewEmail = "offline.worker@pump.in";
            vm.NewMobileNumber = "9876500001";
            vm.NewPassword = "Secret@123";
            await vm.CreateAccountCommand.ExecuteAsync(null);

            Assert.Contains("created successfully", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

            int dsmUserId;
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var created = await db.DsmUsers.SingleAsync();
                dsmUserId = created.DsmUserId;
                Assert.True(string.IsNullOrEmpty(created.AuthUserId));
                Assert.False(created.IsCloudAuthSynced);
                Assert.True(created.HasPendingCloudAuthSync);
                Assert.True(BCrypt.Net.BCrypt.Verify("Secret@123", created.LocalPasswordHash));
                Assert.False(string.IsNullOrEmpty(created.PendingSyncPasswordProtected));
                Assert.StartsWith("DPAPI:", created.PendingSyncPasswordProtected, StringComparison.Ordinal);
                Assert.Equal("Pending Cloud", created.CloudSyncStatusText);
            }

            // Verify MainWindowViewModel & OwnerMainWindowViewModel offline indicator
            MainWindowViewModel.SyncStatusPresentation pres = MainWindowViewModel.MapSyncStatusDisplay(DateTime.UtcNow, 2, false, "Offline");
            Assert.Contains("changes will sync", pres.ToolTip, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Offline — Waiting to reconnect (2 pending)", pres.StatusText);

            // 3. Reconnect -> trigger HandleConnectivityRestoredAsync -> pushes DsmUsers directly without leaking secrets
            online = true;
            var syncEngine = sp.GetRequiredService<SyncEngine>();
            syncEngine.Start();
            try
            {
                await syncEngine.HandleConnectivityRestoredAsync();
            }
            finally
            {
                syncEngine.Stop();
            }

            using (var verifyDb = sp.GetRequiredService<FuelProDbContext>())
            {
                var synced = await verifyDb.DsmUsers.SingleAsync(u => u.DsmUserId == dsmUserId);
                Assert.Equal(provisionedAuthId, synced.AuthUserId);
                Assert.True(synced.IsCloudAuthSynced);
                Assert.Null(synced.PendingSyncPasswordProtected);
                Assert.Equal("Synced", synced.CloudSyncStatusText);
            }

            Assert.Contains(pushedDsmPayloads, p => p["AuthUserId"]?.ToString() == provisionedAuthId);
            Assert.Null(pushedDsmPayloads[0]["LocalPasswordHash"]);
            Assert.Null(pushedDsmPayloads[0]["PendingSyncPasswordProtected"]);
            Assert.Null(pushedDsmPayloads[0]["IsCloudAuthSynced"]);
            Assert.NotEmpty(nonAuthPayloads);
            foreach (var payload in nonAuthPayloads)
            {
                Assert.DoesNotContain("Secret@123", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("LocalPasswordHash", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("PendingSyncPasswordProtected", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("IsCloudAuthSynced", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("DPAPI:", payload, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task OfflineDsmEditAndToggle_SavesLocallyWithLocalPasswordHash_AndSyncsDsmUsersOnReconnect()
    {
        bool online = false;
        var existingAuthId = Guid.NewGuid().ToString();
        var authActions = new List<JObject>();
        var pushedDsmPayloads = new List<JObject>();
        var nonAuthPayloads = new List<string>();

        var handler = new MockPhase3Handler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (!online)
                throw new HttpRequestException("Simulated offline network");

            if (!string.IsNullOrWhiteSpace(body) &&
                !path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                nonAuthPayloads.Add(body);
            }

            if (path.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
            {
                var reqObj = JObject.Parse(body!);
                authActions.Add(reqObj);
                return Task.FromResult(JsonOk("{\"success\":true}"));
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/DsmUsers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                foreach (var obj in JArray.Parse(body).OfType<JObject>())
                    pushedDsmPayloads.Add(obj);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }

            return Task.FromResult(JsonOk("[]"));
        });

        var settings = CreateSettings(multiComputer: false);
        var (sp, _, _) = BuildServices(handler, settings);
        using (sp)
        {
            var auth = sp.GetRequiredService<AuthService>();
            int dsmUserId;
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var admin = new User { Username = "mgr", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), Role = "Manager", IsActive = true };
                db.Users.Add(admin);
                var existing = new DsmUser
                {
                    EmployeeCode = "E500",
                    FullName = "OLD DSM",
                    MobileNumber = "9876511111",
                    Email = "old@pump.in",
                    AuthUserId = existingAuthId,
                    IsActive = true,
                    IsCloudAuthSynced = true
                };
                db.DsmUsers.Add(existing);
                await db.SaveChangesAsync();
                dsmUserId = existing.DsmUserId;
                typeof(AuthService).GetProperty(nameof(AuthService.CurrentUser))!.SetValue(auth, admin);
            }

            // 1. While OFFLINE: unlock password edit via local PIN, edit profile + password, AND toggle active off
            using var vm = sp.GetRequiredService<DsmManagementViewModel>();
            await vm.LoadDataAsync();

            var target = vm.DsmUsers.Single(u => u.DsmUserId == dsmUserId);
            vm.StartEditUserCommand.Execute(target);
            vm.EditingFullName = "RENAMED OFFLINE";
            vm.EditingEmail = "renamed@pump.in";
            vm.AdminUnlockPin = "1234";
            await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
            Assert.True(vm.IsPasswordEditUnlocked);
            vm.EditingNewPassword = "NewOfflinePass!1";
            await vm.SaveUserEditCommand.ExecuteAsync(null);

            Assert.Contains("updated", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

            await vm.LoadDataAsync();
            var updatedLocal = vm.DsmUsers.Single(u => u.DsmUserId == dsmUserId);
            await vm.ToggleUserActiveCommand.ExecuteAsync(updatedLocal);
            Assert.Contains("active state updated", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var u = await db.DsmUsers.SingleAsync(x => x.DsmUserId == dsmUserId);
                Assert.Equal("RENAMED OFFLINE", u.FullName);
                Assert.False(u.IsActive);
                Assert.False(u.IsCloudAuthSynced);
                Assert.True(BCrypt.Net.BCrypt.Verify("NewOfflinePass!1", u.LocalPasswordHash));
                Assert.False(string.IsNullOrEmpty(u.PendingSyncPasswordProtected));
            }

            // 2. Reconnect -> auto-sync provisions cloud update/toggle, wipes DPAPI, and pushes DsmUsers without leaking secrets
            online = true;
            var syncEngine = sp.GetRequiredService<SyncEngine>();
            syncEngine.Start();
            try
            {
                await syncEngine.HandleConnectivityRestoredAsync();
            }
            finally
            {
                syncEngine.Stop();
            }

            Assert.Contains(authActions, a => a["action"]?.ToString() == "update_profile");
            Assert.Contains(authActions, a => a["action"]?.ToString() == "toggle_active");

            using (var verifyDb = sp.GetRequiredService<FuelProDbContext>())
            {
                var synced = await verifyDb.DsmUsers.SingleAsync(u => u.DsmUserId == dsmUserId);
                Assert.True(synced.IsCloudAuthSynced);
                Assert.Null(synced.PendingSyncPasswordProtected);
                Assert.False(synced.IsActive);
            }

            Assert.NotEmpty(pushedDsmPayloads);
            Assert.Null(pushedDsmPayloads.Last()["LocalPasswordHash"]);
            Assert.Null(pushedDsmPayloads.Last()["PendingSyncPasswordProtected"]);
            Assert.Null(pushedDsmPayloads.Last()["IsCloudAuthSynced"]);
            Assert.NotEmpty(nonAuthPayloads);
            foreach (var payload in nonAuthPayloads)
            {
                Assert.DoesNotContain("NewOfflinePass!1", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("LocalPasswordHash", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("PendingSyncPasswordProtected", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("IsCloudAuthSynced", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("DPAPI:", payload, StringComparison.Ordinal);
            }
        }
    }
}
