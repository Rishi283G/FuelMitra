using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Sync;
using FuelPro.UI;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

public class DsmAssignmentPerformanceAndSyncTests : IDisposable
{
    private static readonly object AppServicesLock = new();
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _connStr;

    public DsmAssignmentPerformanceAndSyncTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
        _tempDir = Path.Combine(Path.GetTempPath(), $"fuelpro_dsm_perf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
        _connStr = $"Data Source={_dbPath};Pooling=False";

        using var db = new FuelProDbContext(new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite(_connStr).Options);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    private ServiceProvider BuildServices(HttpMessageHandler handler, SyncSettings? initialSettings = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(_connStr), ServiceLifetime.Transient);
        services.AddLogging();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IDsmProfileRepository, DsmProfileRepository>();
        services.AddTransient<IUserRepository, UserRepository>();
        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<AuthService>();

        var syncSettings = initialSettings ?? new SyncSettings
        {
            SyncEnabled = true,
            MultiComputerEnabled = false,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-anon-key",
            StationId = "MITALI-PERF-TEST",
            MachineId = "TEST-PC-01"
        };

        var supabaseHttp = new SupabaseHttpClient(new HttpClient(handler));
        supabaseHttp.Configure(syncSettings.SupabaseUrl, syncSettings.SupabaseApiKey);

        services.AddSingleton(supabaseHttp);
        services.AddSingleton<StationPairingService>();
        services.AddSingleton<SyncEngine>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddSingleton(sp => new SupabaseDsmService(sp.GetRequiredService<SyncConfigService>(), new HttpClient(handler)));
        services.AddTransient<DsmManagementViewModel>();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(syncSettings).GetAwaiter().GetResult();
        return sp;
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

    private sealed class AsyncDelegatingStubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> _responder;

        public AsyncDelegatingStubHandler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public AsyncDelegatingStubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = (req, body, _) => Task.FromResult(responder(req, body));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return await _responder(request, body, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonOk(object payload)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(payload is string s ? s : JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        };

    private static async Task<(DsmUser Dsm1, DsmUser Dsm2)> SeedDsmsAsync(IServiceProvider sp)
    {
        using var db = sp.GetRequiredService<FuelProDbContext>();
        var dsm1 = new DsmUser
        {
            EmployeeCode = "DSM001",
            FullName = "Ramesh Kumar",
            MobileNumber = "9000000001",
            Email = "ramesh@test.local",
            AuthUserId = "auth-1",
            IsActive = true,
            CreatedAt = DateTime.Now
        };
        var dsm2 = new DsmUser
        {
            EmployeeCode = "DSM002",
            FullName = "Suresh Patil",
            MobileNumber = "9000000002",
            Email = "suresh@test.local",
            AuthUserId = "auth-2",
            IsActive = true,
            CreatedAt = DateTime.Now
        };
        db.DsmUsers.AddRange(dsm1, dsm2);
        await db.SaveChangesAsync();
        return (dsm1, dsm2);
    }

    private static Task RunOnStaAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource<object?>();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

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
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });

            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ForceSyncAndVerifyRecordAsync_IsTargeted_DoesNotPull45Tables_AndIgnoresUnrelatedSettingsConflict()
    {
        const string settingsGuid = "11111111-1111-1111-1111-111111111111";
        var requestedPaths = new List<string>();
        var postedAssignments = new List<JObject>();

        var handler = new AsyncDelegatingStubHandler((req, body) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            requestedPaths.Add($"{req.Method} {path}");

            if (req.Method == HttpMethod.Get && path.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                if (path.Contains("or=("))
                    return JsonOk("[]");
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = settingsGuid,
                        station_id = "MITALI-PERF-TEST",
                        updated_at = "2026-11-30T18:00:00.000000+00:00", // newer than local
                        machine_id = "REMOTE-PC"
                    }
                });
            }

            if (req.Method == HttpMethod.Post && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                lock (postedAssignments)
                {
                    var tok = JToken.Parse(body);
                    if (tok is JArray arr)
                    {
                        foreach (var item in arr.OfType<JObject>()) postedAssignments.Add(item);
                    }
                    else if (tok is JObject obj)
                    {
                        postedAssignments.Add(obj);
                    }
                }
                return JsonOk(body);
            }

            if (req.Method == HttpMethod.Get && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
            {
                lock (postedAssignments)
                {
                    return JsonOk(new JArray(postedAssignments).ToString(Formatting.None));
                }
            }

            if (req.Method == HttpMethod.Post)
            {
                return JsonOk("[]");
            }

            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var (dsm1, _) = await SeedDsmsAsync(sp);

        int assignmentId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var existingSetting = await db.Settings.FirstOrDefaultAsync(s => s.SettingId == 1);
                if (existingSetting != null)
                {
                    existingSetting.PumpStationName = "Mitali Service Station";
                    existingSetting.LastUpdated = new DateTime(2026, 11, 30, 10, 0, 0);
                }
                else
                {
                    db.Settings.Add(new Setting
                    {
                        SettingId = 1,
                        PumpStationName = "Mitali Service Station",
                        LastUpdated = new DateTime(2026, 11, 30, 10, 0, 0)
                    });
                }
                var existingMap = await db.SyncIdMappings.FirstOrDefaultAsync(m => m.TableName == "Settings" && m.LocalId == 1);
                if (existingMap != null)
                {
                    existingMap.RemoteGuid = settingsGuid;
                    existingMap.StationId = "MITALI-PERF-TEST";
                }
                else
                {
                    db.SyncIdMappings.Add(new SyncIdMapping
                    {
                        TableName = "Settings",
                        LocalId = 1,
                        RemoteGuid = settingsGuid,
                        StationId = "MITALI-PERF-TEST"
                    });
                }
                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "Settings",
                    RecordId = 1,
                    Operation = "UPDATE",
                    CreatedAt = new DateTime(2026, 11, 30, 10, 0, 0),
                    IsSynced = false,
                    StationId = "MITALI-PERF-TEST",
                    MachineId = "TEST-PC-01",
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = settingsGuid
                });
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            var assignment = new DsmPumpAssignment
            {
                DsmUserId = dsm1.DsmUserId,
                PumpId = 1,
                ShiftType = "A",
                IsActive = true,
                AssignedDate = DateTime.Now
            };
            db.DsmPumpAssignments.Add(assignment);
            await db.SaveChangesAsync();
            assignmentId = assignment.DsmPumpAssignmentId;
        }

        var syncEngine = sp.GetRequiredService<SyncEngine>();

        // Run a full background cycle first so Settings conflict populates engine status
        var runCycleMethod = typeof(SyncEngine).GetMethod("RunSyncCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(runCycleMethod);
        await (Task)runCycleMethod!.Invoke(syncEngine, new object[] { false, false })!;
        Assert.Contains("conflict", syncEngine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);

        requestedPaths.Clear();

        // Now run targeted verification for DsmPumpAssignments
        var (ok, err) = await syncEngine.ForceSyncAndVerifyRecordAsync("DsmPumpAssignments", assignmentId);

        Assert.True(ok, err);
        Assert.Null(err);

        // Must NOT perform full 45-table historical pull (no GETs to Shifts, DsmEntries, Settings, etc.)
        Assert.DoesNotContain(requestedPaths, p => p.StartsWith("GET ", StringComparison.OrdinalIgnoreCase) && p.Contains("/Shifts"));
        Assert.DoesNotContain(requestedPaths, p => p.StartsWith("GET ", StringComparison.OrdinalIgnoreCase) && p.Contains("/DsmEntries"));
        Assert.DoesNotContain(requestedPaths, p => p.StartsWith("GET ", StringComparison.OrdinalIgnoreCase) && p.Contains("/NozzleReadings"));
        Assert.DoesNotContain(requestedPaths, p => p.StartsWith("GET ", StringComparison.OrdinalIgnoreCase) && p.Contains("/Settings"));

        // Verify DsmPumpAssignments is synced while genuine Settings conflict log was NOT discarded
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var assignLogs = await db.SyncChangeLogs
                .Where(l => l.TableName == "DsmPumpAssignments" && l.RecordId == assignmentId)
                .ToListAsync();
            Assert.NotEmpty(assignLogs);
            Assert.All(assignLogs, l => Assert.True(l.IsSynced));

            var settingsLog = await db.SyncChangeLogs.SingleAsync(l => l.TableName == "Settings" && l.RecordId == 1);
            Assert.False(settingsLog.IsSynced);
        }

        Assert.Equal(1, syncEngine.CurrentStatus.PendingRecords);
        Assert.Contains("conflict", syncEngine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateAssignmentCommand_ReturnsImmediately_WithoutWaitingForSlowNetworkSync_AndUpdatesStatusAsync()
    {
        var networkPushStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNetworkPush = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new AsyncDelegatingStubHandler(async (req, _, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.PathAndQuery.Contains("DsmPumpAssignments"))
            {
                networkPushStarted.TrySetResult(true);
                await releaseNetworkPush.Task.WaitAsync(ct);
            }
            return JsonOk("[]");
        });

        await RunOnStaAsync(async () =>
        {
            using var sp = BuildServices(handler);
            var (dsm1, _) = await SeedDsmsAsync(sp);

            var vm = CreateViewModel(sp);
            await vm.LoadDataAsync();

            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm1.DsmUserId);
            vm.SelectedPumpId = 2;
            vm.SelectedShift = "B";

            var sw = Stopwatch.StartNew();
            await vm.CreateAssignmentCommand.ExecuteAsync(null);
            sw.Stop();

            // UI command must return quickly even while network push is still blocked!
            Assert.True(sw.ElapsedMilliseconds < 2000, $"CreateAssignmentCommand took {sw.ElapsedMilliseconds}ms");
            Assert.False(vm.IsAssigning);
            Assert.True(vm.CreateAssignmentCommand.CanExecute(null));
            Assert.Single(vm.PumpAssignments, a => a.PumpId == 2 && a.ShiftType == "B" && a.IsActive);
            Assert.Contains("saved locally", vm.AssignmentStatusMessage, StringComparison.OrdinalIgnoreCase);

            // Wait for background async push to reach HTTP layer, then release it
            await networkPushStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            releaseNetworkPush.TrySetResult(true);

            await WaitUntilAsync(() => vm.AssignmentStatusMessage.Contains("synced to cloud", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("synced to cloud", vm.AssignmentStatusMessage, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task CreateAssignmentCommand_Offline_PersistsLocally_RetainsPendingLog_AndReportsPendingRetry()
    {
        var handler = new AsyncDelegatingStubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                throw new HttpRequestException("Simulated offline network failure.");
            }
            return JsonOk("[]");
        });

        await RunOnStaAsync(async () =>
        {
            using var sp = BuildServices(handler);
            var (dsm1, dsm2) = await SeedDsmsAsync(sp);

            // Seed prior active assignment (already synced) on Pump 1 Shift A to verify replacement rule still works offline
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                FuelProDbContext.BypassTracking = true;
                try
                {
                    db.DsmPumpAssignments.Add(new DsmPumpAssignment
                    {
                        DsmUserId = dsm1.DsmUserId,
                        PumpId = 1,
                        ShiftType = "A",
                        IsActive = true,
                        AssignedDate = DateTime.Now.AddHours(-1)
                    });
                    await db.SaveChangesAsync();
                }
                finally
                {
                    FuelProDbContext.BypassTracking = false;
                }
            }

            var vm = CreateViewModel(sp);
            await vm.LoadDataAsync();

            vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm2.DsmUserId);
            vm.SelectedPumpId = 1;
            vm.SelectedShift = "A";

            await vm.CreateAssignmentCommand.ExecuteAsync(null);

            // Immediate local UI reflects new active DSM assignment
            Assert.Single(vm.PumpAssignments, a => a.PumpId == 1 && a.ShiftType == "A" && a.IsActive && a.DsmUserId == dsm2.DsmUserId);

            // Wait for background sync attempt to report offline pending state
            await WaitUntilAsync(() => vm.AssignmentStatusMessage.Contains("pending", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("saved locally", vm.AssignmentStatusMessage, StringComparison.OrdinalIgnoreCase);

            using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
            var pendingAssignLogs = await verifyDb.SyncChangeLogs
                .Where(l => l.TableName == "DsmPumpAssignments" && !l.IsSynced)
                .ToListAsync();
            Assert.Equal(2, pendingAssignLogs.Count); // 1 deactivation UPDATE + 1 new INSERT
        });
    }

    [Fact]
    public async Task SnapshotPushAndPull_MaintainUtcConsistency_NoSpuriousConflict_AndRetainOfflineChanges()
    {
        var remoteSettings = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        bool failRemote = false;

        var handler = new AsyncDelegatingStubHandler((req, body) =>
        {
            if (failRemote)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"message\":\"offline\"}")
                };
            }

            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Method == HttpMethod.Post)
                {
                    var token = JToken.Parse(body!);
                    var rows = token is JArray arr ? arr.Cast<JObject>() : new[] { (JObject)token };
                    foreach (var row in rows)
                    {
                        var sg = row["SyncGuid"]!.ToString();
                        remoteSettings[sg] = (JObject)row.DeepClone();
                    }
                    return JsonOk("[]");
                }

                if (req.Method == HttpMethod.Get)
                {
                    return JsonOk(remoteSettings.Values.ToList());
                }
            }

            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Settings.Add(new Setting
            {
                SettingId = 1,
                PumpStationName = "Mitali Service Station",
                LastUpdated = new DateTime(2026, 11, 29, 9, 0, 0)
            });
            await db.SaveChangesAsync();
        }

        var syncEngine = sp.GetRequiredService<SyncEngine>();

        // 1. Online snapshot push should update local LastUpdated to match pushed snapshot and leave 0 pending Settings conflict logs
        var onlineRes = await syncEngine.PushStationSnapshotToCloudAsync("MITALI-PERF-TEST");
        Assert.True(onlineRes.Success, onlineRes.Message);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var pendingSettings = await db.SyncChangeLogs
                .Where(l => l.TableName == "Settings" && !l.IsSynced)
                .ToListAsync();
            Assert.Empty(pendingSettings);
        }

        // 2. Offline snapshot push MUST NOT discard local Settings change log when remote fails
        failRemote = true;
        var offlineRes = await syncEngine.PushStationSnapshotToCloudAsync("MITALI-PERF-TEST");
        Assert.False(offlineRes.Success);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var pendingSettings = await db.SyncChangeLogs
                .Where(l => l.TableName == "Settings" && !l.IsSynced)
                .ToListAsync();
            Assert.NotEmpty(pendingSettings);
        }

        // 3. Pulling snapshot on a secondary DB must bypass tracking (0 outbound logs) and adopt remote timestamp
        failRemote = false;
        var dir2 = Path.Combine(Path.GetTempPath(), $"fuelpro_dsm_perf2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir2);
        try
        {
            var conn2 = $"Data Source={Path.Combine(dir2, "test2.db")};Pooling=False";
            var sc2 = new ServiceCollection();
            sc2.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn2), ServiceLifetime.Transient);
            sc2.AddSingleton<SyncConfigService>();
            sc2.AddSingleton<AuthService>();
            sc2.AddTransient<IUserRepository, UserRepository>();
            var http2 = new SupabaseHttpClient(new HttpClient(new AsyncDelegatingStubHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Get && req.RequestUri!.PathAndQuery.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
                    return JsonOk(remoteSettings.Values.ToList());
                return JsonOk("[]");
            })));
            http2.Configure("https://mock.supabase.co", "mock-anon-key");
            sc2.AddSingleton(http2);
            sc2.AddSingleton<StationPairingService>();
            sc2.AddSingleton<SyncEngine>();
            using var provider2 = sc2.BuildServiceProvider();
            using (var db2 = provider2.GetRequiredService<FuelProDbContext>())
            {
                await db2.Database.EnsureCreatedAsync();
            }
            await provider2.GetRequiredService<SyncConfigService>().SaveSettingsAsync(new SyncSettings
            {
                SyncEnabled = true,
                SupabaseUrl = "https://mock.supabase.co",
                SupabaseApiKey = "mock-anon-key",
                StationId = "MITALI-PERF-TEST",
                MachineId = "TEST-PC-02"
            });

            var engine2 = provider2.GetRequiredService<SyncEngine>();
            var pullRes = await engine2.PullStationSnapshotFromCloudAsync("MITALI-PERF-TEST");
            Assert.True(pullRes.Success, pullRes.Message);

            using (var db2 = provider2.GetRequiredService<FuelProDbContext>())
            {
                var outboundSettingsLogs = await db2.SyncChangeLogs
                    .Where(l => l.TableName == "Settings" && !l.IsSynced)
                    .ToListAsync();
                Assert.Empty(outboundSettingsLogs);

                var pulledSetting = await db2.Settings.FirstOrDefaultAsync();
                Assert.NotNull(pulledSetting);
                var remoteRaw = remoteSettings.Values.First()["updated_at"]!;
                var remoteUpdatedUtc = remoteRaw.Type == JTokenType.Date
                    ? remoteRaw.Value<DateTime>().ToUniversalTime()
                    : DateTimeOffset.Parse(remoteRaw.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal).UtcDateTime;
                var localUtc = SyncTimestampHelper.ToUtcDateTime(pulledSetting!.LastUpdated, SyncTimestampSemantics.LocalInstant);
                Assert.True(Math.Abs((remoteUpdatedUtc - localUtc).TotalSeconds) < 2.0,
                    $"Expected remoteUtc ({remoteUpdatedUtc:o}) ~ localUtc ({localUtc:o}), raw={remoteRaw}");
            }
        }
        finally
        {
            try { Directory.Delete(dir2, true); } catch { }
        }
    }

    [Fact]
    public async Task ConcurrentSyncTriggers_SerializeCleanly_WithoutDeadlockOrLostSync()
    {
        int activePushCalls = 0;
        int maxConcurrentPushCalls = 0;
        var postedAssignments = new List<JObject>();

        var handler = new AsyncDelegatingStubHandler(async (req, body, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.Contains("DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
            {
                int current = Interlocked.Increment(ref activePushCalls);
                maxConcurrentPushCalls = Math.Max(maxConcurrentPushCalls, current);
                await Task.Delay(120, ct);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    lock (postedAssignments)
                    {
                        var tok = JToken.Parse(body);
                        if (tok is JArray arr)
                        {
                            foreach (var item in arr.OfType<JObject>()) postedAssignments.Add(item);
                        }
                        else if (tok is JObject obj)
                        {
                            postedAssignments.Add(obj);
                        }
                    }
                }
                Interlocked.Decrement(ref activePushCalls);
                return JsonOk(body ?? "[]");
            }
            if (req.Method == HttpMethod.Get && path.Contains("DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
            {
                lock (postedAssignments)
                {
                    return JsonOk(new JArray(postedAssignments).ToString(Formatting.None));
                }
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var (dsm1, _) = await SeedDsmsAsync(sp);

        int assignId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var a = new DsmPumpAssignment
            {
                DsmUserId = dsm1.DsmUserId,
                PumpId = 3,
                ShiftType = "C",
                IsActive = true,
                AssignedDate = DateTime.Now
            };
            db.DsmPumpAssignments.Add(a);
            await db.SaveChangesAsync();
            assignId = a.DsmPumpAssignmentId;
        }

        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var t1 = syncEngine.ForceSyncAndVerifyRecordAsync("DsmPumpAssignments", assignId);
        var t2 = syncEngine.ForceSyncAsync();
        var t3 = syncEngine.ForceSyncAndVerifyRecordAsync("DsmPumpAssignments", assignId);

        await Task.WhenAll(t1, t2, t3);
        var r1 = await t1;
        var r3 = await t3;

        Assert.True(r1.Success, r1.ErrorMessage);
        Assert.True(r3.Success, r3.ErrorMessage);
        Assert.Equal(1, maxConcurrentPushCalls);
    }

    [Fact]
    public async Task SyncConfigService_CacheInvalidates_WhenAppMetaChangesDirectlyOrViaSave()
    {
        var handler = new AsyncDelegatingStubHandler((_, _) => JsonOk("[]"));
        using var sp = BuildServices(handler);
        var cfgSvc = sp.GetRequiredService<SyncConfigService>();

        var s1 = await cfgSvc.GetSettingsAsync();
        Assert.Equal("MITALI-PERF-TEST", s1.StationId);

        // Mutating returned object must NOT corrupt cached settings
        s1.StationId = "MUTATED-BY-CALLER";
        var s2 = await cfgSvc.GetSettingsAsync();
        Assert.Equal("MITALI-PERF-TEST", s2.StationId);

        // Direct AppMeta update must be observed immediately
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var meta = await db.AppMeta.FirstAsync(m => m.Key == "Sync.StationId");
            meta.Value = "DIRECT-UPDATED";
            await db.SaveChangesAsync();
        }

        var s3 = await cfgSvc.GetSettingsAsync();
        Assert.Equal("DIRECT-UPDATED", s3.StationId);
    }

    [Fact]
    public async Task ForceSyncAndVerifyRecordAsync_WhenTargetedPushClearsQueue_DoesNotAdvanceLastSyncTimeOrReportFullSynced()
    {
        var initialLastSyncUtc = new DateTime(2026, 11, 29, 8, 30, 0, DateTimeKind.Utc);
        var handler = new AsyncDelegatingStubHandler((_, _) => JsonOk("[]"));
        var initialSettings = new SyncSettings
        {
            SyncEnabled = true,
            MultiComputerEnabled = false,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-anon-key",
            StationId = "MITALI-PERF-TEST",
            MachineId = "TEST-PC-01",
            LastSyncTime = initialLastSyncUtc
        };

        using var sp = BuildServices(handler, initialSettings);
        var (dsm1, _) = await SeedDsmsAsync(sp);

        // Drain seed DsmUsers logs via full sync so only the upcoming assignment is pending, then reset LastSyncTime
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var cfgSvc = sp.GetRequiredService<SyncConfigService>();
        await syncEngine.ForceSyncAsync();
        var resetSettings = await cfgSvc.GetSettingsAsync();
        resetSettings.LastSyncTime = initialLastSyncUtc;
        await cfgSvc.SaveSettingsAsync(resetSettings);

        int assignmentId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var assignment = new DsmPumpAssignment
            {
                DsmUserId = dsm1.DsmUserId,
                PumpId = 2,
                ShiftType = "B",
                IsActive = true,
                AssignedDate = DateTime.Now
            };
            db.DsmPumpAssignments.Add(assignment);
            await db.SaveChangesAsync();
            assignmentId = assignment.DsmPumpAssignmentId;
        }

        var observedStatuses = new List<(DateTime LastSyncTime, int Pending, bool Connected, string Message)>();
        syncEngine.SyncStatusChanged += s =>
            observedStatuses.Add((s.LastSyncTime, s.PendingRecords, s.IsConnected, s.StatusMessage));

        var (ok, err) = await syncEngine.ForceSyncAndVerifyRecordAsync("DsmPumpAssignments", assignmentId);

        Assert.True(ok, err);
        Assert.Null(err);
        Assert.Equal(initialLastSyncUtc, syncEngine.CurrentStatus.LastSyncTime);
        Assert.DoesNotContain(observedStatuses, s => string.Equals(s.Message, "Synced", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(observedStatuses, s => s.Message == "Online (targeted push complete)");

        var persistedSettings = await cfgSvc.GetSettingsAsync();
        Assert.Equal(initialLastSyncUtc, persistedSettings.LastSyncTime);

        var uiPresentation = MainWindowViewModel.MapSyncStatusDisplay(
            syncEngine.CurrentStatus.LastSyncTime,
            syncEngine.CurrentStatus.PendingRecords,
            syncEngine.CurrentStatus.IsConnected,
            syncEngine.CurrentStatus.StatusMessage);
        Assert.Equal("Online", uiPresentation.VisualState);
        Assert.NotEqual("Synced", uiPresentation.StatusText);
    }

    [Fact]
    public async Task TargetedRetrySuccess_WhenSettingsConflictRemains_RefreshesErrorSummaryPreservesTotalPendingAndRetainsOfflineQueue()
    {
        const string settingsGuid = "22222222-2222-2222-2222-222222222222";
        var initialLastSyncUtc = new DateTime(2026, 11, 29, 7, 0, 0, DateTimeKind.Utc);
        bool failAssignmentWith422 = true;
        bool simulateOffline = false;

        var handler = new AsyncDelegatingStubHandler((req, _) =>
        {
            if (simulateOffline)
                throw new HttpRequestException("Simulated offline network failure");

            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                if (path.Contains("or=("))
                    return JsonOk("[]");
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = settingsGuid,
                        station_id = "MITALI-PERF-TEST",
                        updated_at = "2026-11-30T19:00:00.000000+00:00",
                        machine_id = "OTHER-PC"
                    }
                });
            }

            if (req.Method == HttpMethod.Post && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase) && failAssignmentWith422)
            {
                return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("{\"message\":\"Simulated DsmPumpAssignments 422 constraint\"}")
                };
            }

            return JsonOk("[]");
        });

        var initialSettings = new SyncSettings
        {
            SyncEnabled = true,
            MultiComputerEnabled = false,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-anon-key",
            StationId = "MITALI-PERF-TEST",
            MachineId = "TEST-PC-01",
            LastSyncTime = initialLastSyncUtc
        };

        using var sp = BuildServices(handler, initialSettings);
        var (dsm1, dsm2) = await SeedDsmsAsync(sp);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var cfgSvc = sp.GetRequiredService<SyncConfigService>();
        await syncEngine.ForceSyncAsync(); // drains DsmUsers
        var resetSettings = await cfgSvc.GetSettingsAsync();
        resetSettings.LastSyncTime = initialLastSyncUtc;
        await cfgSvc.SaveSettingsAsync(resetSettings);

        int assignmentId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var existingSetting = await db.Settings.FirstOrDefaultAsync(s => s.SettingId == 1);
                if (existingSetting != null)
                {
                    existingSetting.PumpStationName = "Mitali Service Station";
                    existingSetting.LastUpdated = new DateTime(2026, 11, 30, 10, 0, 0);
                }
                else
                {
                    db.Settings.Add(new Setting
                    {
                        SettingId = 1,
                        PumpStationName = "Mitali Service Station",
                        LastUpdated = new DateTime(2026, 11, 30, 10, 0, 0)
                    });
                }
                var existingMap = await db.SyncIdMappings.FirstOrDefaultAsync(m => m.TableName == "Settings" && m.LocalId == 1);
                if (existingMap != null)
                {
                    existingMap.RemoteGuid = settingsGuid;
                    existingMap.StationId = "MITALI-PERF-TEST";
                }
                else
                {
                    db.SyncIdMappings.Add(new SyncIdMapping
                    {
                        TableName = "Settings",
                        LocalId = 1,
                        RemoteGuid = settingsGuid,
                        StationId = "MITALI-PERF-TEST"
                    });
                }
                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "Settings",
                    RecordId = 1,
                    Operation = "UPDATE",
                    CreatedAt = new DateTime(2026, 11, 30, 10, 0, 0),
                    IsSynced = false,
                    StationId = "MITALI-PERF-TEST",
                    MachineId = "TEST-PC-01",
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = settingsGuid
                });
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            var assignment = new DsmPumpAssignment
            {
                DsmUserId = dsm1.DsmUserId,
                PumpId = 1,
                ShiftType = "A",
                IsActive = true,
                AssignedDate = DateTime.Now
            };
            db.DsmPumpAssignments.Add(assignment);
            await db.SaveChangesAsync();
            assignmentId = assignment.DsmPumpAssignmentId;
        }

        // First push puts Settings in conflict and fails DsmPumpAssignments with 422
        var runCycleMethod = typeof(SyncEngine).GetMethod("RunSyncCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)runCycleMethod.Invoke(syncEngine, new object[] { false, false })!;

        // Targeted attempt #1: DsmPumpAssignments still fails with 422 (overwriting scalar summary temporarily)
        var (failOk, failErr) = await syncEngine.ForceSyncAndVerifyRecordAsync("DsmPumpAssignments", assignmentId);
        Assert.False(failOk);
        Assert.Contains("422", failErr ?? string.Empty);

        // Now allow DsmPumpAssignments push to succeed on targeted retry while Settings remains in conflict
        failAssignmentWith422 = false;
        var syncingPendingCounts = new List<int>();
        syncEngine.SyncStatusChanged += s =>
        {
            if (s.StatusMessage == "Syncing...")
                syncingPendingCounts.Add(s.PendingRecords);
        };

        var (retryOk, retryErr) = await syncEngine.ForceSyncAndVerifyRecordAsync("DsmPumpAssignments", assignmentId);
        Assert.True(retryOk, retryErr);
        Assert.Null(retryErr);

        // Total pending count (>= 2 before DsmPumpAssignments marked synced) must be preserved during targeted "Syncing..."
        Assert.Contains(syncingPendingCounts, c => c >= 2);
        // Active global error summary must revert to Settings conflict rather than retaining resolved 422 error
        Assert.Contains("Settings", syncEngine.LastPushErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("conflict", syncEngine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(initialLastSyncUtc, syncEngine.CurrentStatus.LastSyncTime);

        // Now verify offline behavior retains pending logs without falsely marking synced
        simulateOffline = true;
        int offlineAssignmentId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var a2 = new DsmPumpAssignment
            {
                DsmUserId = dsm2.DsmUserId,
                PumpId = 2,
                ShiftType = "A",
                IsActive = true,
                AssignedDate = DateTime.Now
            };
            db.DsmPumpAssignments.Add(a2);
            await db.SaveChangesAsync();
            offlineAssignmentId = a2.DsmPumpAssignmentId;
        }

        var (offOk, offErr) = await syncEngine.ForceSyncAndVerifyRecordAsync("DsmPumpAssignments", offlineAssignmentId);
        Assert.False(offOk);
        Assert.Contains("Offline", offErr ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(syncEngine.CurrentStatus.IsConnected);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.True(await db.SyncChangeLogs.AnyAsync(l => l.TableName == "DsmPumpAssignments" && l.RecordId == offlineAssignmentId && !l.IsSynced));
            Assert.True(await db.SyncChangeLogs.AnyAsync(l => l.TableName == "Settings" && l.RecordId == 1 && !l.IsSynced));
            Assert.False(await db.SyncChangeLogs.AnyAsync(l => l.TableName == "DsmPumpAssignments" && l.RecordId == assignmentId && !l.IsSynced));
        }
    }

    [Fact]
    public async Task DsmManagementViewModel_DeactivateAndCreateLifecycle_SerializesCommandsAndIgnoresStaleBackgroundVerification()
    {
        var firstVerifyStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstVerify = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int assignmentPostCount = 0;

        var handler = new AsyncDelegatingStubHandler(async (req, _, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.PathAndQuery.Contains("DsmPumpAssignments"))
            {
                int callNum = Interlocked.Increment(ref assignmentPostCount);
                if (callNum == 1)
                {
                    firstVerifyStarted.TrySetResult(true);
                    await releaseFirstVerify.Task.WaitAsync(ct);
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("{\"message\":\"Simulated slow failure for stale verification\"}")
                    };
                }
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var (dsm1, dsm2) = await SeedDsmsAsync(sp);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.DsmPumpAssignments.Add(new DsmPumpAssignment
            {
                DsmUserId = dsm1.DsmUserId,
                PumpId = 1,
                ShiftType = "A",
                IsActive = true,
                AssignedDate = DateTime.Now
            });
            await db.SaveChangesAsync();
        }

        await RunOnStaAsync(async () =>
        {
            var vm = CreateViewModel(sp);
            try
            {
                await WaitUntilAsync(() => vm.PumpAssignments.Count == 1 && vm.ActiveDsmOptions.Count == 2);

                var active = vm.PumpAssignments.Single();
                vm.DeactivateAssignmentCommand.Execute(active);
                await WaitUntilAsync(() => firstVerifyStarted.Task.IsCompleted);

                // Trigger newer assignment while first background verification is still blocked
                vm.SelectedDsmUser = vm.ActiveDsmOptions.First(u => u.DsmUserId == dsm2.DsmUserId);
                vm.SelectedPumpId = 2;
                vm.SelectedShift = "B";
                vm.CreateAssignmentCommand.Execute(null);
                await WaitUntilAsync(() => vm.AssignmentStatusMessage.Contains("Assignment saved", StringComparison.OrdinalIgnoreCase));

                // Release first (now stale) deactivation verification with HTTP 500
                releaseFirstVerify.TrySetResult(true);

                // Wait until newer assignment sync completes
                await WaitUntilAsync(() => vm.AssignmentStatusMessage.Contains("synced to cloud", StringComparison.OrdinalIgnoreCase));
                await Task.Delay(100);

                // Stale error from first verification must NOT overwrite newer completion message
                Assert.Equal("✅ Assignment saved and synced to cloud.", vm.AssignmentStatusMessage);
                Assert.False(vm.IsAssigning);
                Assert.True(vm.DeactivateAssignmentCommand.CanExecute(null));
                Assert.True(vm.CreateAssignmentCommand.CanExecute(null));
            }
            finally
            {
                vm.Dispose();
            }
        });

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var activeRows = await db.DsmPumpAssignments.Where(a => a.IsActive).ToListAsync();
            Assert.Single(activeRows);
            Assert.Equal(dsm2.DsmUserId, activeRows[0].DsmUserId);
            Assert.Equal(2, activeRows[0].PumpId);
            Assert.Equal("B", activeRows[0].ShiftType);
        }
    }

    [Fact]
    public async Task ForceSyncAndVerifyRecordDetailedAsync_WhenSyncLockContended_ReturnsPendingLockContention_AndReactiveReverifyConfirms()
    {
        var pullStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePull = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var postedAssignments = new List<JObject>();

        var handler = new AsyncDelegatingStubHandler(async (req, body, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                pullStarted.TrySetResult(true);
                await releasePull.Task.WaitAsync(ct);
                return JsonOk("[]");
            }
            if (req.Method == HttpMethod.Post && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                lock (postedAssignments)
                {
                    var tok = JToken.Parse(body);
                    if (tok is JArray arr)
                    {
                        foreach (var item in arr.OfType<JObject>()) postedAssignments.Add(item);
                    }
                    else if (tok is JObject obj)
                    {
                        postedAssignments.Add(obj);
                    }
                }
                return JsonOk(body);
            }
            if (req.Method == HttpMethod.Get && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
            {
                lock (postedAssignments)
                {
                    return JsonOk(new JArray(postedAssignments).ToString(Formatting.None));
                }
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var (dsm1, _) = await SeedDsmsAsync(sp);
        var syncEngine = sp.GetRequiredService<SyncEngine>();

        // Start long pull cycle holding _syncLock INSIDE GET /Settings before assignment exists
        var pullTask = syncEngine.ForceSyncAsync();
        await pullStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        int assignId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var a = new DsmPumpAssignment
            {
                DsmUserId = dsm1.DsmUserId,
                PumpId = 2,
                ShiftType = "A",
                IsActive = true,
                AssignedDate = DateTime.Now
            };
            db.DsmPumpAssignments.Add(a);
            await db.SaveChangesAsync();
            assignId = a.DsmPumpAssignmentId;
        }

        // Immediate verification under short contention window must return PendingLockContention, never Failed
        var contendedResult = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync(
            "DsmPumpAssignments",
            assignId,
            TimeSpan.FromMilliseconds(80));
        Assert.Equal(RecordSyncVerificationState.PendingLockContention, contendedResult.State);
        Assert.False(contendedResult.Success);
        Assert.True(contendedResult.Message?.Contains("pending", StringComparison.OrdinalIgnoreCase) == true);

        // Release pull so active cycle finishes and SyncEngine can push + verify remote station record
        releasePull.TrySetResult(true);
        await pullTask;

        // Re-verification against confirmed remote station record now returns Synced
        var confirmedResult = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync("DsmPumpAssignments", assignId);
        Assert.Equal(RecordSyncVerificationState.Synced, confirmedResult.State);
        Assert.True(confirmedResult.Success);
    }

    [Fact]
    public async Task ForceSyncAndVerifyRecordDetailedAsync_WhenPendingZero_VerifiesExactRemoteStationRecord()
    {
        var remoteRows = new List<object>();

        var handler = new AsyncDelegatingStubHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
            {
                lock (remoteRows)
                {
                    return JsonOk(JsonConvert.SerializeObject(remoteRows));
                }
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var (dsm1, _) = await SeedDsmsAsync(sp);
        var syncEngine = sp.GetRequiredService<SyncEngine>();

        int assignId;
        string assignGuid = Guid.NewGuid().ToString();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var a = new DsmPumpAssignment
                {
                    DsmUserId = dsm1.DsmUserId,
                    PumpId = 2,
                    ShiftType = "A",
                    IsActive = true,
                    AssignedDate = DateTime.Now
                };
                db.DsmPumpAssignments.Add(a);
                await db.SaveChangesAsync();
                assignId = a.DsmPumpAssignmentId;

                db.SyncIdMappings.Add(new SyncIdMapping
                {
                    TableName = "DsmPumpAssignments",
                    LocalId = assignId,
                    RemoteGuid = assignGuid,
                    StationId = "MITALI-PERF-TEST"
                });
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        // 1) Missing remotely even though local pending == 0 -> must NOT claim Synced
        var missingResult = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync("DsmPumpAssignments", assignId);
        Assert.Equal(RecordSyncVerificationState.PendingLockContention, missingResult.State);
        Assert.False(missingResult.Success);

        // 2) Wrong station or mismatched IsActive -> must NOT claim Synced
        lock (remoteRows)
        {
            remoteRows.Add(new
            {
                SyncGuid = assignGuid,
                station_id = "OTHER-STATION",
                PumpId = 2,
                ShiftType = "A",
                IsActive = true
            });
        }
        var wrongStationResult = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync("DsmPumpAssignments", assignId);
        Assert.False(wrongStationResult.Success);

        // 3) Exact match at current station -> confirmed Synced
        lock (remoteRows)
        {
            remoteRows.Clear();
            remoteRows.Add(new
            {
                SyncGuid = assignGuid,
                station_id = "MITALI-PERF-TEST",
                PumpId = 2,
                ShiftType = "A",
                IsActive = true
            });
        }
        var confirmedResult = await syncEngine.ForceSyncAndVerifyRecordDetailedAsync("DsmPumpAssignments", assignId);
        Assert.Equal(RecordSyncVerificationState.Synced, confirmedResult.State);
        Assert.True(confirmedResult.Success);
    }

    [Fact]
    public async Task DsmManagementViewModel_WhenVerificationInitiallyContended_TransitionsToSyncedAfterActiveCycleFinishes()
    {
        var pullStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePull = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var postedAssignments = new List<JObject>();

        var handler = new AsyncDelegatingStubHandler(async (req, body, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                pullStarted.TrySetResult(true);
                await releasePull.Task.WaitAsync(ct);
                return JsonOk("[]");
            }
            if (req.Method == HttpMethod.Post && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                lock (postedAssignments)
                {
                    var tok = JToken.Parse(body);
                    if (tok is JArray arr)
                    {
                        foreach (var item in arr.OfType<JObject>()) postedAssignments.Add(item);
                    }
                    else if (tok is JObject obj)
                    {
                        postedAssignments.Add(obj);
                    }
                }
                return JsonOk(body);
            }
            if (req.Method == HttpMethod.Get && path.Contains("/DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
            {
                lock (postedAssignments)
                {
                    return JsonOk(new JArray(postedAssignments).ToString(Formatting.None));
                }
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var (dsm1, _) = await SeedDsmsAsync(sp);
        var syncEngine = sp.GetRequiredService<SyncEngine>();

        await RunOnStaAsync(async () =>
        {
            var vm = CreateViewModel(sp);
            try
            {
                await WaitUntilAsync(() => vm.ActiveDsmOptions.Count == 2);

                var pullTask = syncEngine.ForceSyncAsync();
                await pullStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                int assignId;
                using (var db = sp.GetRequiredService<FuelProDbContext>())
                {
                    var a = new DsmPumpAssignment
                    {
                        DsmUserId = dsm1.DsmUserId,
                        PumpId = 2,
                        ShiftType = "A",
                        IsActive = true,
                        AssignedDate = DateTime.Now
                    };
                    db.DsmPumpAssignments.Add(a);
                    await db.SaveChangesAsync();
                    assignId = a.DsmPumpAssignmentId;
                }

                var verifyMethod = typeof(DsmManagementViewModel).GetMethod("VerifyAssignmentSyncAsync", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(verifyMethod);

                // Trigger ViewModel verification while pull holds _syncLock -> hits PendingLockContention first
                var verifyTask = (Task)verifyMethod!.Invoke(vm, new object?[]
                {
                    syncEngine,
                    assignId,
                    false,
                    TimeSpan.FromMilliseconds(60)
                })!;

                await WaitUntilAsync(() => vm.AssignmentStatusMessage.Contains("Cloud verification is still pending", StringComparison.OrdinalIgnoreCase));

                // Complete active pull so reactive re-verification pushes and confirms remote station record
                releasePull.TrySetResult(true);
                await pullTask;
                await verifyTask;

                await WaitUntilAsync(() => vm.AssignmentStatusMessage == "✅ Assignment saved and synced to cloud.");
                Assert.Equal("✅ Assignment saved and synced to cloud.", vm.AssignmentStatusMessage);
            }
            finally
            {
                vm.Dispose();
            }
        });
    }

    [Fact]
    public async Task Setting_And_SyncEngine_ExportHsd20Kl2DeclaredAsHsd_AtHsdRate_WhilePreservingGenuineMsII()
    {
        var pushedSettingsPayloads = new List<string>();
        var handler = new AsyncDelegatingStubHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.PathAndQuery.Contains("/Settings", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                pushedSettingsPayloads.Add(body);
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var setting = new Setting
        {
            PumpStationName = "MITALI SERVICE STATION",
            HsdRate = 90.35,
            MsIRate = 103.81,
            MsIIRate = 103.81,
            CngRate = 93.0,
            FuelRatesJson = JsonConvert.SerializeObject(new Dictionary<string, double>
            {
                ["CNG"] = 93.0,
                ["HSD"] = 90.35,
                ["MS-I"] = 103.81,
                ["MS-II"] = 103.81,
                ["HSD - 20KL II"] = 103.81 // Simulated historical contamination
            }),
            TankDefinitionsJson = JsonConvert.SerializeObject(new[]
            {
                new TankDefinition { TankName = "HSD - 20KL", FuelType = "HSD", Rate = 90.35 },
                new TankDefinition { TankName = "HSD - 20KL II", FuelType = "HSD", Rate = 103.81 },
                new TankDefinition { TankName = "MS - 20KL", FuelType = "MS-I", Rate = 103.81 },
                new TankDefinition { TankName = "MS - 20KL II", FuelType = "MS-II", Rate = 103.81 }
            }),
            LastUpdated = DateTime.Now
        };

        // Tank-aware resolution must obey declared FuelType "HSD" (90.35), never "20KL II" -> MsIIRate (103.81)
        Assert.Equal(90.35, setting.GetRateForTank("HSD - 20KL II", "HSD", 0.0), 2);
        Assert.Equal(90.35, setting.GetRateFor("HSD - 20KL II"), 2);
        Assert.Equal(103.81, setting.GetRateForTank("MS - 20KL II", "MS-II", 0.0), 2);
        Assert.Equal(90.35, setting.FuelRates["HSD - 20KL II"], 2);
        Assert.Equal(103.81, setting.FuelRates["MS - 20KL II"], 2);

        // Genuine MS-II tank even with legacy naming must preserve MsIIRate when declared as MS-II
        var genuineMs2Setting = new Setting
        {
            HsdRate = 90.35,
            MsIRate = 103.81,
            MsIIRate = 106.50,
            TankDefinitionsJson = JsonConvert.SerializeObject(new[]
            {
                new TankDefinition { TankName = "MS - 20KL II", FuelType = "MS-II", Rate = 106.50 }
            })
        };
        Assert.Equal(106.50, genuineMs2Setting.GetRateForTank("MS - 20KL II", "MS-II", 0.0), 2);
        Assert.Equal(0.0, genuineMs2Setting.GetRateForTank("UNKNOWN TANK", "XP95", 0.0), 2);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Settings.Add(setting);
            db.TankDefinitions.AddRange(
                new TankDefinition { TankName = "HSD - 20KL", FuelType = "HSD", Rate = 90.35 },
                new TankDefinition { TankName = "HSD - 20KL II", FuelType = "HSD", Rate = 103.81 },
                new TankDefinition { TankName = "MS - 20KL", FuelType = "MS-I", Rate = 103.81 },
                new TankDefinition { TankName = "MS - 20KL II", FuelType = "MS-II", Rate = 103.81 });
            await db.SaveChangesAsync();
        }

        var syncEngine = sp.GetRequiredService<SyncEngine>();
        await syncEngine.ForceSyncAsync();

        Assert.NotEmpty(pushedSettingsPayloads);
        var pushedArray = JArray.Parse(pushedSettingsPayloads.Last());
        var settingsRow = pushedArray.OfType<JObject>().First();
        var tankDefsJson = settingsRow["TankDefinitionsJson"]?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(tankDefsJson));

        var exportedTanks = JArray.Parse(tankDefsJson!);
        var hsdTank2 = exportedTanks.OfType<JObject>().First(t => string.Equals(t["TankName"]?.ToString(), "HSD - 20KL II", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("HSD", hsdTank2["FuelType"]?.ToString());
        Assert.Equal(90.35, hsdTank2["Rate"]!.Value<double>(), 2);
    }

    [Fact]
    public async Task PerformPullCoreAsync_DeduplicatesMissingParentRequests_WithinSamePullCycle()
    {
        var missingShiftGuid = Guid.NewGuid().ToString();
        int missingShiftFetchCount = 0;

        var handler = new AsyncDelegatingStubHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path.Contains("/Shifts", StringComparison.OrdinalIgnoreCase))
            {
                if (path.Contains(missingShiftGuid, StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref missingShiftFetchCount);
                }
                return JsonOk("[]");
            }

            if (req.Method == HttpMethod.Get && path.Contains("/DsmEntries", StringComparison.OrdinalIgnoreCase) && !path.Contains("or=("))
            {
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = Guid.NewGuid().ToString(),
                        station_id = "MITALI-PERF-TEST",
                        ShiftId = missingShiftGuid,
                        DsmName = "DSM 1",
                        PumpId = 1,
                        GrossSales = 1000.0,
                        NetSales = 1000.0,
                        TotalSales = 1000.0,
                        updated_at = "2026-12-01T08:00:00Z"
                    },
                    new
                    {
                        SyncGuid = Guid.NewGuid().ToString(),
                        station_id = "MITALI-PERF-TEST",
                        ShiftId = missingShiftGuid,
                        DsmName = "DSM 2",
                        PumpId = 2,
                        GrossSales = 2000.0,
                        NetSales = 2000.0,
                        TotalSales = 2000.0,
                        updated_at = "2026-12-01T08:01:00Z"
                    }
                });
            }

            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        await syncEngine.ForceSyncAsync();

        // Two DsmEntries referencing the same unresolvable ShiftGuid must trigger at most 1 on-demand fetch per pull cycle
        Assert.Equal(1, missingShiftFetchCount);
    }
}
