using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Sync;
using FuelPro.UI.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

public class SyncConflictAndSettingsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _connStr;
    private readonly DbContextOptions<FuelProDbContext> _options;

    private static readonly TimeZoneInfo IstTimeZone = CreateIstTimeZone();

    public SyncConflictAndSettingsTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _tempDir = Path.Combine(Path.GetTempPath(), $"fuelpro_sync_fix_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
        _connStr = $"Data Source={_dbPath};Pooling=False";
        _options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite(_connStr)
            .Options;

        using var db = new FuelProDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
        }
    }

    private static TimeZoneInfo CreateIstTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
            catch { return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "IST", "IST"); }
        }
    }

    private ServiceProvider BuildServices(HttpMessageHandler handler, SyncSettings? initialSettings = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(_connStr), ServiceLifetime.Transient);
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<AuthService>();

        var client = new HttpClient(handler);
        var supabaseHttp = new SupabaseHttpClient(client);
        var syncSettings = initialSettings ?? new SyncSettings
        {
            SyncEnabled = true,
            MultiComputerEnabled = false,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-anon-key",
            StationId = "OILDEF",
            MachineId = "TEST-PC-01"
        };
        supabaseHttp.Configure(syncSettings.SupabaseUrl, syncSettings.SupabaseApiKey);

        services.AddSingleton(supabaseHttp);
        services.AddSingleton<StationPairingService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton(sp => new SupabaseDsmService(sp.GetRequiredService<SyncConfigService>(), new HttpClient(handler)));
        services.AddSingleton(sp => new DsmSubmissionPollingService(
            sp.GetRequiredService<SyncConfigService>(),
            httpClient: new HttpClient(handler),
            syncEngine: sp.GetRequiredService<SyncEngine>()));

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(syncSettings).GetAwaiter().GetResult();
        return sp;
    }

    private static async Task InvokePerformPushAsync(SyncEngine engine, SyncSettings settings, bool ignoreBackoff = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(SyncSettings), typeof(bool) }, null);
        Assert.NotNull(method);
        await (Task)method!.Invoke(engine, new object[] { settings, ignoreBackoff })!;
    }

    private static async Task InvokePerformPullAsync(SyncEngine engine, SyncSettings settings, bool forcePull = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        await (Task)method!.Invoke(engine, new object[] { settings, forcePull })!;
    }

    private static async Task InvokeRunSyncCycleAsync(SyncEngine engine, bool forcePull = false)
    {
        var method = typeof(SyncEngine).GetMethod("RunSyncCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        await (Task)method!.Invoke(engine, new object[] { forcePull, false })!;
    }

    private sealed class DelegatingStubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public DelegatingStubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return _responder(request, body);
        }
    }

    private static HttpResponseMessage JsonOk(object payload)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(payload is string s ? s : JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        };

    // ─── 1. Timestamp Tests ──────────────────────────────────────────────

    [Fact]
    public void SettingsLastUpdated_OffsetlessUtcFromPostgres_ConvertsToLocalWithoutShiftAndRoundTrips()
    {
        // PostgreSQL TIMESTAMP WITHOUT TIME ZONE strips 'Z', returning UTC wall-clock without offset.
        const string offsetlessUtc = "2026-11-30T07:27:55.950384";
        var parsedLocal = SyncTimestampHelper.ParseForPull(typeof(Setting), nameof(Setting.LastUpdated), offsetlessUtc, IstTimeZone);

        Assert.Equal(DateTimeKind.Local, parsedLocal.Kind);
        Assert.Equal(new DateTime(2026, 11, 30, 12, 57, 55, 950, DateTimeKind.Local).AddTicks(3840), parsedLocal);

        // Repeated push -> pull round-trips must stay invariant in UTC.
        var localUnspecified = DateTime.SpecifyKind(parsedLocal, DateTimeKind.Unspecified);
        for (int i = 0; i < 4; i++)
        {
            var pushed = SyncTimestampHelper.FormatForPush(typeof(Setting), nameof(Setting.LastUpdated), localUnspecified, IstTimeZone);
            Assert.Equal("2026-11-30T07:27:55.950384Z", pushed);

            var strippedWire = pushed.TrimEnd('Z'); // Simulate Postgres TIMESTAMP WITHOUT TIME ZONE
            var repulled = SyncTimestampHelper.ParseForPull(typeof(Setting), nameof(Setting.LastUpdated), strippedWire, IstTimeZone);
            Assert.Equal(parsedLocal, repulled);
            localUnspecified = DateTime.SpecifyKind(repulled, DateTimeKind.Unspecified);
        }
    }

    [Fact]
    public void SettingsLastUpdated_ExplicitUtcAndIstAndAuthoritativeUpdatedAt_HandledDeterministically()
    {
        var fromExplicitUtc = SyncTimestampHelper.ParseSettingsLastUpdatedForPull(
            "2026-11-30T07:27:55.950384Z",
            "2026-11-30T07:27:55.950384+00:00",
            IstTimeZone);
        Assert.Equal(new DateTime(2026, 11, 30, 12, 57, 55, 950).AddTicks(3840), fromExplicitUtc);

        var fromExplicitIst = SyncTimestampHelper.ParseSettingsLastUpdatedForPull(
            "2026-11-30T12:57:55.950384+05:30",
            "2026-11-30T07:27:55.950384+00:00",
            IstTimeZone);
        Assert.Equal(fromExplicitUtc, fromExplicitIst);

        // Previously corrupted offsetless LastUpdated (01:57:55) heals using authoritative timezone-aware updated_at.
        var healedFromUpdatedAt = SyncTimestampHelper.ParseSettingsLastUpdatedForPull(
            "2026-11-30T01:57:55.950384",
            "2026-11-30T07:27:55.950384+00:00",
            IstTimeZone);
        Assert.Equal(fromExplicitUtc, healedFromUpdatedAt);

        // Non-Settings LocalInstant entity (Shift.CreatedAt) preserves offsetless local wall-clock semantics unchanged.
        var shiftCreated = SyncTimestampHelper.ParseForPull(typeof(Shift), nameof(Shift.CreatedAt), "2026-11-30T12:57:55.000000", IstTimeZone);
        Assert.Equal(DateTimeKind.Unspecified, shiftCreated.Kind);
        Assert.Equal(new DateTime(2026, 11, 30, 12, 57, 55), shiftCreated);

        // v1.3.85 Defect 3: DsmEntry.CreatedAt is stored as UTC TIMESTAMP WITHOUT TIME ZONE in Supabase and converts cleanly to IST.
        var dsmCreated = SyncTimestampHelper.ParseAuthorityTimestampForPull(typeof(DsmEntry), nameof(DsmEntry.CreatedAt), "2026-11-30T07:27:55.000000", null, IstTimeZone);
        Assert.Equal(DateTimeKind.Local, dsmCreated.Kind);
        Assert.Equal(new DateTime(2026, 11, 30, 12, 57, 55), dsmCreated);
    }

    // ─── 2. Station Identity, Migration & Preserving Original Remote ──────

    [Fact]
    public async Task IsolatedDbCopy_MigrationAddsStationId_BackfillsSyncedStation_PreservesPendingOildefLog()
    {
        var scratchCopy = @"C:\Users\jadha\.gemini\antigravity\brain\59be08ea-b8ea-4caa-9d65-017e28a0c32c\scratch\fuelPro_conflict_audit.db";
        if (!File.Exists(scratchCopy))
        {
            // Fall back cleanly if scratch DB is not present outside this environment: simulate exact schema & rows.
            await VerifySimulatedMigrationAsync();
            return;
        }

        var isolatedDb = Path.Combine(_tempDir, "isolated_conflict_migration.db");
        File.Copy(scratchCopy, isolatedDb, overwrite: true);

        var isolatedOpts = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={isolatedDb};Pooling=False")
            .Options;

        using (var ctx = new FuelProDbContext(isolatedOpts))
        {
            await SeedData.InitializeAsync(ctx, null);

            var settingsMap = await ctx.SyncIdMappings.AsNoTracking()
                .FirstOrDefaultAsync(m => m.TableName == "Settings" && m.LocalId == 1);
            Assert.NotNull(settingsMap);
            Assert.Equal("d6970d22-bbc0-4a17-9473-5a5d05cbe625", settingsMap!.RemoteGuid);
            Assert.Equal("pump-35bcb5fff29a", settingsMap.StationId);

            // Pre-existing pending Settings SyncChangeLog (Id=254) for OILDEF must stay untouched!
            var pendingOildefLog = await ctx.SyncChangeLogs.AsNoTracking()
                .FirstOrDefaultAsync(l => l.TableName == "Settings" && !l.IsSynced && l.StationId == "OILDEF");
            Assert.NotNull(pendingOildefLog);
            Assert.Equal("d6970d22-bbc0-4a17-9473-5a5d05cbe625", pendingOildefLog!.RecordGuid);
        }
    }

    private async Task VerifySimulatedMigrationAsync()
    {
        var simDb = Path.Combine(_tempDir, "sim_pre_migration.db");
        using (var fullCtx = new FuelProDbContext(new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite($"Data Source={simDb};Pooling=False").Options))
        {
            await fullCtx.Database.MigrateAsync();
        }
        // Reverse only our new migration cleanly to simulate pre-migration database state
        using (var conn = new SqliteConnection($"Data Source={simDb};Pooling=False"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                DROP INDEX IF EXISTS IX_SyncIdMappings_TableName_LocalId_StationId;
                ALTER TABLE SyncIdMappings DROP COLUMN StationId;
                DELETE FROM __EFMigrationsHistory WHERE MigrationId = '20261130100000_AddStationIdToSyncIdMappings';
                INSERT INTO SyncIdMappings (TableName, RemoteGuid, LocalId) VALUES ('Settings', 'd6970d22-bbc0-4a17-9473-5a5d05cbe625', 1);
                INSERT INTO SyncChangeLogs (TableName, RecordId, Operation, CreatedAt, IsSynced, SyncedAt, StationId, MachineId, SyncGuid)
                VALUES ('Settings', 1, 'INSERT', '2026-11-30 12:57:56', 1, '2026-11-30 12:58:04', 'pump-35bcb5fff29a', 'PC1', 'g1');
                INSERT INTO SyncChangeLogs (TableName, RecordId, Operation, CreatedAt, IsSynced, StationId, MachineId, SyncGuid, RecordGuid)
                VALUES ('Settings', 1, 'INSERT', '2026-11-30 14:22:46', 0, 'OILDEF', 'PC1', 'g2', 'd6970d22-bbc0-4a17-9473-5a5d05cbe625');
            ";
            await cmd.ExecuteNonQueryAsync();
        }

        using var ctx = new FuelProDbContext(new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite($"Data Source={simDb};Pooling=False").Options);
        await SeedData.InitializeAsync(ctx, null);

        var map = await ctx.SyncIdMappings.AsNoTracking().SingleAsync(m => m.TableName == "Settings");
        Assert.Equal("pump-35bcb5fff29a", map.StationId);
        var pending = await ctx.SyncChangeLogs.AsNoTracking().SingleAsync(l => l.TableName == "Settings" && !l.IsSynced);
        Assert.Equal("OILDEF", pending.StationId);
        Assert.Equal("d6970d22-bbc0-4a17-9473-5a5d05cbe625", pending.RecordGuid);
    }

    [Fact]
    public async Task SettingsIdentity_DefaultCreation_StationSwitch_SwitchBack_AndRepeatedStartup_PreservesBothStations()
    {
        var remoteSettings = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var postedSettingsRequests = new List<JObject>();

        var handler = new DelegatingStubHandler((req, body) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                var arr = JArray.Parse(body!);
                foreach (JObject row in arr)
                {
                    postedSettingsRequests.Add(row);
                    var sg = row["SyncGuid"]!.ToString();
                    var clone = (JObject)row.DeepClone();
                    clone["updated_at"] = "2026-11-30T10:00:00.000000+00:00";
                    remoteSettings[sg] = clone;
                }
                return JsonOk("[]");
            }

            if (req.Method == HttpMethod.Get && path.Contains("/Settings", StringComparison.OrdinalIgnoreCase))
            {
                if (path.Contains("SyncGuid=in.", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(remoteSettings.Values.ToList());
                }
                if (path.Contains("station_id=eq.", StringComparison.OrdinalIgnoreCase))
                {
                    var match = remoteSettings.Values
                        .Where(r => path.Contains($"station_id=eq.{r["station_id"]}", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    return JsonOk(match);
                }
            }

            return JsonOk("[]");
        });

        using var sp = BuildServices(handler, new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "", // Force default station ID creation
            MachineId = "TEST-PC"
        });

        // 1. Fresh install generates default pump-* station ID cleanly
        var configSvc = sp.GetRequiredService<SyncConfigService>();
        var defaultSettings = await configSvc.GetSettingsAsync();
        Assert.StartsWith("pump-", defaultSettings.StationId);
        var originalStationId = defaultSettings.StationId;

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                db.Settings.Add(new Setting { PumpStationName = "Station A", LastUpdated = DateTime.Now });
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            Assert.True(await SyncEngine.EnsureStartupSettingsSyncQueuedAsync(db, defaultSettings));
            // Repeated startup creates ZERO duplicate Settings records or queue logs
            Assert.False(await SyncEngine.EnsureStartupSettingsSyncQueuedAsync(db, defaultSettings));
            Assert.Single(await db.Settings.ToListAsync());
            Assert.Single(await db.SyncChangeLogs.Where(l => l.TableName == "Settings").ToListAsync());
        }

        var syncEngine = sp.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(syncEngine, defaultSettings);

        string originalGuid;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var mapA = await db.SyncIdMappings.SingleAsync(m => m.TableName == "Settings" && m.StationId == originalStationId);
            originalGuid = mapA.RemoteGuid;
            Assert.True(remoteSettings.ContainsKey(originalGuid));
            Assert.Equal(originalStationId, remoteSettings[originalGuid]["station_id"]!.ToString());
        }

        // 2. Switch station to OILDEF
        defaultSettings.StationId = "OILDEF";
        await configSvc.SaveSettingsAsync(defaultSettings);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.True(await SyncEngine.EnsureStartupSettingsSyncQueuedAsync(db, defaultSettings));
            // Repeated startup on OILDEF is idempotent
            Assert.False(await SyncEngine.EnsureStartupSettingsSyncQueuedAsync(db, defaultSettings));

            var maps = await db.SyncIdMappings.Where(m => m.TableName == "Settings").ToListAsync();
            Assert.Equal(2, maps.Count);
            Assert.Contains(maps, m => m.StationId == originalStationId && m.RemoteGuid == originalGuid);
            Assert.Contains(maps, m => m.StationId == "OILDEF" && m.RemoteGuid != originalGuid);
        }

        await InvokePerformPushAsync(syncEngine, defaultSettings);

        string oildefGuid;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            oildefGuid = (await db.SyncIdMappings.SingleAsync(m => m.TableName == "Settings" && m.StationId == "OILDEF")).RemoteGuid;
            Assert.NotEqual(originalGuid, oildefGuid);
            // Both remote rows exist independently; original station row was NEVER overwritten!
            Assert.Equal(2, remoteSettings.Count);
            Assert.Equal(originalStationId, remoteSettings[originalGuid]["station_id"]!.ToString());
            Assert.Equal("OILDEF", remoteSettings[oildefGuid]["station_id"]!.ToString());
        }

        // 3. Switch BACK to original pump-* station -> must recover originalGuid cleanly, never create a 3rd remote row!
        defaultSettings.StationId = originalStationId;
        await configSvc.SaveSettingsAsync(defaultSettings);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.False(await SyncEngine.EnsureStartupSettingsSyncQueuedAsync(db, defaultSettings));
            var recovered = SyncEngine.SelectStationScopedSettingsMapping(
                await db.SyncIdMappings.ToListAsync(), 1, originalStationId,
                await db.SyncChangeLogs.Where(l => l.TableName == "Settings").ToListAsync());
            Assert.NotNull(recovered);
            Assert.Equal(originalGuid, recovered!.RemoteGuid);

            // Simulate manual Setting edit and push -> updates originalGuid, NOT oildefGuid and NOT a 3rd row
            db.SyncChangeLogs.Add(new SyncChangeLog
            {
                TableName = "Settings",
                RecordId = 1,
                Operation = "UPDATE",
                CreatedAt = DateTime.Now,
                IsSynced = false,
                StationId = originalStationId,
                MachineId = defaultSettings.MachineId,
                SyncGuid = Guid.NewGuid().ToString(),
                RecordGuid = originalGuid
            });
            await db.SaveChangesAsync();
        }

        await InvokePerformPushAsync(syncEngine, defaultSettings);
        Assert.Equal(2, remoteSettings.Count);
    }

    [Fact]
    public async Task CrossStationSettingsGuid_ProtectedFromOverwrite_AndPendingLogRetained()
    {
        const string sharedGuid = "d6970d22-bbc0-4a17-9473-5a5d05cbe625";
        int postCount = 0;

        var handler = new DelegatingStubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post) postCount++;
            if (req.Method == HttpMethod.Get && req.RequestUri!.PathAndQuery.Contains("SyncGuid=in."))
            {
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = sharedGuid,
                        station_id = "pump-35bcb5fff29a",
                        updated_at = "2026-11-30T07:27:55.950384+00:00",
                        machine_id = "OTHER-OR-OLD-PC"
                    }
                });
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                db.Settings.Add(new Setting { SettingId = 1, PumpStationName = "Testing Station", LastUpdated = new DateTime(2026, 11, 30, 12, 57, 55) });
                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "Settings", LocalId = 1, RemoteGuid = sharedGuid, StationId = "pump-35bcb5fff29a" });
                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "Settings",
                    RecordId = 1,
                    Operation = "INSERT",
                    CreatedAt = DateTime.Now,
                    IsSynced = false,
                    StationId = "OILDEF",
                    MachineId = "TEST-PC-01",
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = sharedGuid
                });
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var settings = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        await InvokePerformPushAsync(syncEngine, settings);

        Assert.Equal(0, postCount);
        Assert.True(syncEngine.CurrentStatus.IsConnected); // Online, not Offline!
        Assert.Equal(1, syncEngine.CurrentStatus.PendingRecords);
        Assert.Contains("conflict", syncEngine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var pending = await db.SyncChangeLogs.SingleAsync(l => l.TableName == "Settings" && l.StationId == "OILDEF");
            Assert.False(pending.IsSynced);
            Assert.Equal(sharedGuid, pending.RecordGuid);
        }
    }

    // ─── 3. Status Separation, Pending Count & Backoff ───────────────────

    [Fact]
    public async Task ConflictStatus_StaysOnline_PullPreservesPendingCount_AndBackoffSkips3sRetries()
    {
        const string conflictGuid = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        int metadataGetCalls = 0;

        var handler = new DelegatingStubHandler((req, _) =>
        {
            var q = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && q.Contains("/Settings", StringComparison.OrdinalIgnoreCase) && q.Contains("SyncGuid=in."))
            {
                metadataGetCalls++;
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = conflictGuid,
                        station_id = "OILDEF",
                        updated_at = "2026-11-30T18:00:00.000000+00:00", // Newer than local
                        machine_id = "REMOTE-PC"
                    }
                });
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                db.Settings.Add(new Setting { SettingId = 1, PumpStationName = "Station", LastUpdated = new DateTime(2026, 11, 30, 12, 0, 0) });
                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "Settings", LocalId = 1, RemoteGuid = conflictGuid, StationId = "OILDEF" });
                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "Settings",
                    RecordId = 1,
                    Operation = "UPDATE",
                    CreatedAt = new DateTime(2026, 11, 30, 12, 0, 0),
                    IsSynced = false,
                    StationId = "OILDEF",
                    MachineId = "TEST-PC-01",
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = conflictGuid
                });
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        var utcNow = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        syncEngine.ConfigureConflictRetryForTesting(TimeSpan.FromSeconds(60), () => utcNow);

        var observedStatuses = new List<(bool Connected, int Pending, string Msg)>();
        syncEngine.SyncStatusChanged += s => observedStatuses.Add((s.IsConnected, s.PendingRecords, s.StatusMessage));

        // Cycle 1: checks remote metadata (1 call) -> conflict reported WITH IsConnected = true, Pending = 1
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.Equal(1, metadataGetCalls);
        Assert.True(syncEngine.CurrentStatus.IsConnected);
        Assert.Equal(1, syncEngine.CurrentStatus.PendingRecords);
        Assert.Contains("conflict", syncEngine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Even after PerformPullAsync runs in Cycle 1, no status event must emit Pending = 0 or "Synced"!
        Assert.DoesNotContain(observedStatuses, s => s.Pending == 0);
        Assert.DoesNotContain(observedStatuses, s => s.Msg == "Synced");

        // Advance only 3 seconds -> backoff skips remote metadata GET while preserving Pending = 1 & Conflict status
        utcNow = utcNow.AddSeconds(3);
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.Equal(1, metadataGetCalls);
        Assert.Equal(1, syncEngine.CurrentStatus.PendingRecords);
        Assert.True(syncEngine.CurrentStatus.IsConnected);

        // Explicit/Manual sync (forcePull = true) MUST bypass 60s cooldown immediately
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: true);
        Assert.Equal(2, metadataGetCalls);

        // Advance past 60s cooldown -> automatic cycle retries again
        utcNow = utcNow.AddSeconds(61);
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.Equal(3, metadataGetCalls);
    }

    [Fact]
    public void MainWindowViewModel_MapsDistinctOnlineConflictSyncingAndOfflineStates()
    {
        var t = new DateTime(2026, 11, 30, 15, 0, 0);

        var synced = MainWindowViewModel.MapSyncStatusDisplay(t, 0, true, "Synced");
        Assert.Equal("Synced", synced.VisualState);
        Assert.True(synced.IsConnected);

        var syncing = MainWindowViewModel.MapSyncStatusDisplay(t, 1, true, "Syncing...");
        Assert.Equal("Syncing", syncing.VisualState);
        Assert.True(syncing.IsConnected);

        var conflict = MainWindowViewModel.MapSyncStatusDisplay(t, 1, true, "Sync conflict (1 pending): Conflict pushing Settings");
        Assert.Equal("Conflict", conflict.VisualState);
        Assert.Equal("Online — Sync conflict (1 pending)", conflict.StatusText);
        Assert.Contains("Conflict pushing Settings", conflict.ToolTip);
        Assert.True(conflict.IsConnected);

        var error = MainWindowViewModel.MapSyncStatusDisplay(t, 2, true, "Sync error (2 pending): BadRequest");
        Assert.Equal("Error", error.VisualState);
        Assert.Equal("Online — Sync error (2 pending)", error.StatusText);
        Assert.True(error.IsConnected);

        var offline = MainWindowViewModel.MapSyncStatusDisplay(t, 1, false, "Offline");
        Assert.Equal("Offline", offline.VisualState);
        Assert.Equal("Offline — Waiting to reconnect (1 pending)", offline.StatusText);
        Assert.False(offline.IsConnected);
    }

    // ─── 4. DSM Polling & OpeningBalances Schema Capability Caching ───────

    [Fact]
    public async Task DsmPollingAndService_CachesMissingProcessingStatusColumnPerSession()
    {
        int processingStatusQueries = 0;
        int fallbackPendingQueries = 0;

        var handler = new DelegatingStubHandler((req, _) =>
        {
            var q = req.RequestUri!.PathAndQuery;
            if (q.Contains("ProcessingStatus", StringComparison.OrdinalIgnoreCase))
            {
                processingStatusQueries++;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"code\":\"42703\",\"message\":\"column DsmSubmissions.ProcessingStatus does not exist\"}", Encoding.UTF8, "application/json")
                };
            }

            if (q.Contains("Status=eq.Pending", StringComparison.OrdinalIgnoreCase))
            {
                fallbackPendingQueries++;
                return JsonOk("[]");
            }

            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var poller = sp.GetRequiredService<DsmSubmissionPollingService>();

        // Poll 1: tries ProcessingStatus -> 400 -> falls back to Status=eq.Pending
        await poller.ForceRefreshAsync(bypassThrottle: true);
        // Poll 2 & 3: must skip ProcessingStatus and query Status=eq.Pending directly!
        await poller.ForceRefreshAsync(bypassThrottle: true);
        await poller.ForceRefreshAsync(bypassThrottle: true);

        Assert.Equal(1, processingStatusQueries);
        Assert.Equal(3, fallbackPendingQueries);

        // SupabaseDsmService also caches ProcessingStatus unsupported after 1st 400
        var dsmSvc = sp.GetRequiredService<SupabaseDsmService>();
        var res1 = await dsmSvc.FetchPendingSubmissionsAsync();
        var res2 = await dsmSvc.FetchPendingSubmissionsAsync();
        Assert.True(res1.Success);
        Assert.True(res2.Success);
        Assert.Equal(2, processingStatusQueries); // 1 from poller + 1 from dsmSvc
        Assert.Equal(5, fallbackPendingQueries);  // 3 from poller + 2 from dsmSvc
    }

    [Fact]
    public async Task SyncEngine_OpeningBalancesPgrst205_CachedPerSessionWithoutBlockingSync()
    {
        int openingBalanceGets = 0;
        var handler = new DelegatingStubHandler((req, _) =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("/OpeningBalances", StringComparison.OrdinalIgnoreCase))
            {
                openingBalanceGets++;
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"code\":\"PGRST205\",\"message\":\"Could not find the table 'public.OpeningBalances' in the schema cache\"}", Encoding.UTF8, "application/json")
                };
            }
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var settings = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();

        await InvokePerformPullAsync(syncEngine, settings, forcePull: true);
        await InvokePerformPullAsync(syncEngine, settings, forcePull: true);

        Assert.Equal(1, openingBalanceGets);
        Assert.Equal("Synced", syncEngine.CurrentStatus.StatusMessage);
        Assert.True(syncEngine.CurrentStatus.IsConnected);
    }

    [Fact]
    public async Task StationSwitch_CreatesIndependentSyncIdMappings_ForPumpMappings_And_ProductMasters_And_RepairsOilDefFks()
    {
        var remoteTables = new Dictionary<string, Dictionary<string, JObject>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Settings"] = new(StringComparer.OrdinalIgnoreCase),
            ["PumpMappings"] = new(StringComparer.OrdinalIgnoreCase),
            ["ProductMasters"] = new(StringComparer.OrdinalIgnoreCase),
            ["OilDefPurchases"] = new(StringComparer.OrdinalIgnoreCase),
            ["OilDefDailyLogs"] = new(StringComparer.OrdinalIgnoreCase),
        };

        var handler = new DelegatingStubHandler((req, body) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            foreach (var table in remoteTables.Keys)
            {
                if (!path.Contains($"/{table}", StringComparison.OrdinalIgnoreCase)) continue;
                var store = remoteTables[table];

                if (req.Method == HttpMethod.Post)
                {
                    var arr = JArray.Parse(body!);
                    foreach (JObject row in arr)
                    {
                        var sg = row["SyncGuid"]!.ToString();
                        var clone = (JObject)row.DeepClone();
                        clone["updated_at"] = "2026-11-30T11:35:00.000000+00:00";
                        store[sg] = clone;
                    }
                    return JsonOk("[]");
                }

                if (req.Method == HttpMethod.Get)
                {
                    if (path.Contains("SyncGuid=in.", StringComparison.OrdinalIgnoreCase))
                    {
                        var matching = store.Values
                            .Where(r => path.Contains(r["SyncGuid"]!.ToString(), StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        return JsonOk(matching);
                    }
                    if (path.Contains("station_id=eq.", StringComparison.OrdinalIgnoreCase))
                    {
                        var matching = store.Values
                            .Where(r => path.Contains($"station_id=eq.{r["station_id"]}", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        return JsonOk(matching);
                    }
                }
            }

            return JsonOk("[]");
        });

        using var sp = BuildServices(handler, new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "pump-0f4313d8c892",
            MachineId = "ORION-PRIME-TEST"
        });

        var configSvc = sp.GetRequiredService<SyncConfigService>();
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var initialSettings = await configSvc.GetSettingsAsync();

        // 1. Seed initial defaults under temporary station pump-0f4313d8c892 and sync them
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Settings.Add(new Setting { SettingId = 1, PumpStationName = "Mitali Service Station", LastUpdated = DateTime.Now });
            db.PumpMappings.Add(new PumpMapping { PumpMappingId = 1, PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", IsActive = true, CreatedAt = DateTime.Now });
            db.PumpMappings.Add(new PumpMapping { PumpMappingId = 2, PumpId = 1, NozzleNumber = 3, FuelType = "HSD", IsActive = true, CreatedAt = DateTime.Now });
            db.ProductMasters.Add(new ProductMaster { Id = 1, ProductName = "Castrol CRB 20W40", Category = "Oil", Unit = "Bottle", DefaultSaleRate = 350, IsActive = true });
            db.ProductMasters.Add(new ProductMaster { Id = 2, ProductName = "DEF 10L Can", Category = "DEF", Unit = "Bottle", DefaultSaleRate = 850, IsActive = true });
            await db.SaveChangesAsync();
        }

        await syncEngine.QueueAllHistoricalRecordsForStationAsync("pump-0f4313d8c892");
        await InvokePerformPushAsync(syncEngine, initialSettings);

        Assert.Equal(2, remoteTables["PumpMappings"].Values.Count(r => r["station_id"]!.ToString() == "PUMP-0F4313D8C892"));
        Assert.Equal(2, remoteTables["ProductMasters"].Values.Count(r => r["station_id"]!.ToString() == "PUMP-0F4313D8C892"));

        // 2. Simulate Oil & DEF purchase recorded while ProductMasters still lacked DEFOIL mapping (legacy bug repair case)
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var oldProdGuid = (await db.SyncIdMappings.FirstAsync(m => m.TableName == "ProductMasters" && m.LocalId == 1)).RemoteGuid;
            FuelProDbContext.BypassTracking = true;
            try
            {
                var p = new OilDefPurchase { Id = 1, ProductId = 1, ProductType = "Oil", Quantity = 50, UnitPrice = 200, TotalCost = 10000, PurchaseDate = DateTime.Today };
                var l = new OilDefDailyLog { Id = 1, LogDate = DateTime.Today, ProductId = 1, ProductType = "Oil", AddedQuantity = 50, RemainingStock = 50 };
                db.OilDefPurchases.Add(p);
                db.OilDefDailyLogs.Add(l);
                await db.SaveChangesAsync();

                var pGuid = Guid.NewGuid().ToString();
                var lGuid = Guid.NewGuid().ToString();
                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "OilDefPurchases", LocalId = 1, RemoteGuid = pGuid, StationId = "DEFOIL" });
                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "OilDefDailyLogs", LocalId = 1, RemoteGuid = lGuid, StationId = "DEFOIL" });
                db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "OilDefPurchases", RecordId = 1, Operation = "INSERT", CreatedAt = DateTime.Now, IsSynced = true, SyncedAt = DateTime.Now, StationId = "DEFOIL", SyncGuid = Guid.NewGuid().ToString(), RecordGuid = pGuid });
                db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "OilDefDailyLogs", RecordId = 1, Operation = "INSERT", CreatedAt = DateTime.Now, IsSynced = true, SyncedAt = DateTime.Now, StationId = "DEFOIL", SyncGuid = Guid.NewGuid().ToString(), RecordGuid = lGuid });
                await db.SaveChangesAsync();

                remoteTables["OilDefDailyLogs"][lGuid] = new JObject
                {
                    ["SyncGuid"] = lGuid,
                    ["station_id"] = "DEFOIL",
                    ["ProductId"] = oldProdGuid, // Foreign pump-0f4313d8c892 ProductId
                    ["RemainingStock"] = 50
                };
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        // 3. Switch station to DEFOIL
        initialSettings.StationId = "DEFOIL";
        await configSvc.SaveSettingsAsync(initialSettings);
        await syncEngine.QueueAllHistoricalRecordsForStationAsync("DEFOIL");
        var defoilSettings = await configSvc.GetSettingsAsync();
        await InvokePerformPushAsync(syncEngine, defoilSettings);

        // Verify DEFOIL created its own distinct PumpMappings and ProductMasters remotely without touching pump-0f4313d8c892
        var defoilPumps = remoteTables["PumpMappings"].Values.Where(r => r["station_id"]!.ToString() == "DEFOIL").ToList();
        var oldPumps = remoteTables["PumpMappings"].Values.Where(r => r["station_id"]!.ToString() == "PUMP-0F4313D8C892").ToList();
        Assert.Equal(2, defoilPumps.Count);
        Assert.Equal(2, oldPumps.Count);
        Assert.Empty(defoilPumps.Select(r => r["SyncGuid"]!.ToString()).Intersect(oldPumps.Select(r => r["SyncGuid"]!.ToString())));

        var defoilProducts = remoteTables["ProductMasters"].Values.Where(r => r["station_id"]!.ToString() == "DEFOIL").ToList();
        var oldProducts = remoteTables["ProductMasters"].Values.Where(r => r["station_id"]!.ToString() == "PUMP-0F4313D8C892").ToList();
        Assert.Equal(2, defoilProducts.Count);
        Assert.Equal(2, oldProducts.Count);

        var defoilCastrolGuid = defoilProducts.Single(r => r["local_id"]!.Value<int>() == 1)["SyncGuid"]!.ToString();
        var oldCastrolGuid = oldProducts.Single(r => r["local_id"]!.Value<int>() == 1)["SyncGuid"]!.ToString();
        Assert.NotEqual(oldCastrolGuid, defoilCastrolGuid);

        // Verify OilDefDailyLogs for DEFOIL was automatically repaired to reference DEFOIL's ProductMasters SyncGuid!
        var defoilDailyLog = remoteTables["OilDefDailyLogs"].Values.Single(r => r["station_id"]!.ToString() == "DEFOIL");
        Assert.Equal(defoilCastrolGuid, defoilDailyLog["ProductId"]!.ToString());

        Assert.Equal("Synced", syncEngine.CurrentStatus.StatusMessage);
        Assert.Equal(0, syncEngine.CurrentStatus.PendingRecords);
    }

    [Fact]
    public async Task CrossStationPumpMappingGuid_ProtectedFromOverwrite_WhenPendingLogBelongsToDifferentStation()
    {
        const string foreignGuid = "4f88e293-b7de-40e0-b18a-71c892c1f15d";
        int postCount = 0;

        var handler = new DelegatingStubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post) postCount++;
            return JsonOk("[]");
        });

        using var sp = BuildServices(handler, new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "ORION-PRIME-TEST"
        });

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                db.PumpMappings.Add(new PumpMapping { PumpMappingId = 1, PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", IsActive = true, CreatedAt = DateTime.Now });
                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "PumpMappings", LocalId = 1, RemoteGuid = foreignGuid, StationId = "pump-0f4313d8c892" });
                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "PumpMappings",
                    RecordId = 1,
                    Operation = "INSERT",
                    CreatedAt = DateTime.Now,
                    IsSynced = false,
                    StationId = "DEFOIL",
                    MachineId = "ORION-PRIME-TEST",
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = foreignGuid
                });
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var settings = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        await InvokePerformPushAsync(syncEngine, settings);

        Assert.Equal(0, postCount);
        Assert.Equal(1, syncEngine.CurrentStatus.PendingRecords);
        Assert.Contains("Cross-station conflict pushing PumpMappings", syncEngine.CurrentStatus.StatusMessage);
    }
}
