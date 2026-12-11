using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

public class SyncReliabilityAndTimestampFixesTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<FuelProDbContext> _options;
    private readonly List<string> _tempDirs = new();

    private static readonly TimeZoneInfo IstTimeZone = CreateIstTimeZone();

    public SyncReliabilityAndTimestampFixesTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var ctx = new FuelProDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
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

    private static readonly JsonSerializerSettings RawJsonSettings = new()
    {
        DateParseHandling = DateParseHandling.None
    };

    private static IServiceProvider BuildServices(HttpMessageHandler handler, SqliteConnection conn, SyncSettings settings)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<AuthService>();
        services.AddSingleton<SyncConfigService>();
        var subClient = new SupabaseHttpClient(new HttpClient(handler));
        subClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
        services.AddSingleton(subClient);
        services.AddSingleton<SyncEngine>();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(settings).GetAwaiter().GetResult();
        return sp;
    }

    private static Task InvokePerformPullAsync(SyncEngine engine, SyncSettings settings, bool forcePull = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(engine, new object[] { settings, forcePull })!;
    }

    private static Task InvokeRunSyncCycleAsync(SyncEngine engine, bool forcePull = false)
    {
        var method = typeof(SyncEngine).GetMethod("RunSyncCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(engine, new object[] { forcePull, true })!;
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> _fn;
        public List<(HttpMethod Method, string Url, string? Body)> RecordedRequests { get; } = new();

        public MockHttpHandler(Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> fn) => _fn = fn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            lock (RecordedRequests)
            {
                RecordedRequests.Add((request.Method, request.RequestUri!.ToString(), body));
            }
            return await _fn(request, body);
        }
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode code, object payload, DateTimeOffset? serverDate = null)
    {
        var msg = new HttpResponseMessage(code)
        {
            Content = new StringContent(payload is string s ? s : JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        };
        if (serverDate.HasValue) msg.Headers.Date = serverDate.Value;
        return msg;
    }

    // ─── Timestamp Integrity (Issue 2: Cases 11–15) ──────────────────────────

    [Fact]
    public void DsmEntryUpdatedAt_OffsetlessUtcAndOffsetsAndHistoricalValues_ParsedConsistently()
    {
        // Case 11: Offsetless UTC string from Postgres TIMESTAMP WITHOUT TIME ZONE -> IST local instant
        const string offsetlessUtc = "2026-12-03T14:51:55.148966";
        var parsedOffsetless = SyncTimestampHelper.ParseForPull(
            typeof(DsmEntry), nameof(DsmEntry.UpdatedAt), offsetlessUtc, IstTimeZone);
        Assert.Equal(DateTimeKind.Local, parsedOffsetless.Kind);
        Assert.Equal(new DateTime(2026, 12, 3, 20, 21, 55, 148, DateTimeKind.Local).AddTicks(9660), parsedOffsetless);

        // Case 12: Explicit UTC 'Z'
        var parsedZ = SyncTimestampHelper.ParseForPull(
            typeof(DsmEntry), nameof(DsmEntry.UpdatedAt), "2026-12-03T14:51:55.148966Z", IstTimeZone);
        Assert.Equal(parsedOffsetless, parsedZ);

        // Case 13: Explicit positive (+05:30) and negative (-05:00) offsets
        var parsedPlus = SyncTimestampHelper.ParseForPull(
            typeof(DsmEntry), nameof(DsmEntry.UpdatedAt), "2026-12-03T20:21:55.148966+05:30", IstTimeZone);
        var parsedMinus = SyncTimestampHelper.ParseForPull(
            typeof(DsmEntry), nameof(DsmEntry.UpdatedAt), "2026-12-03T09:51:55.148966-05:00", IstTimeZone);
        Assert.Equal(parsedZ, parsedPlus);
        Assert.Equal(parsedZ, parsedMinus);

        // Case 14 & 15: Authority reconciliation against remote TIMESTAMPTZ updated_at
        // Group B: offsetless UTC matches TIMESTAMPTZ -> converted UTC->IST cleanly
        var groupB = SyncTimestampHelper.ParseAuthorityTimestampForPull(
            typeof(DsmEntry), nameof(DsmEntry.UpdatedAt),
            "2026-12-03T14:51:55.148966",
            "2026-12-03T14:51:55.000000+00:00",
            IstTimeZone);
        Assert.Equal(DateTimeKind.Local, groupB.Kind);
        Assert.Equal(20, groupB.Hour);

        // Group A legacy remote row: pre-UTC client wrote IST (13:17:04) into UpdatedAt while updated_at is 07:47:04Z -> preserves local wall-clock instant without +05:30 shift!
        var groupA = SyncTimestampHelper.ParseAuthorityTimestampForPull(
            typeof(DsmEntry), nameof(DsmEntry.UpdatedAt),
            "2026-10-08T13:17:04.222536",
            "2026-10-08T07:47:04.000000+00:00",
            IstTimeZone);
        Assert.Equal(DateTimeKind.Unspecified, groupA.Kind);
        Assert.Equal(13, groupA.Hour);

        // Other Postgres TIMESTAMP WITHOUT TIME ZONE audit columns also round-trip UTC safely
        Assert.Equal(
            new DateTime(2026, 12, 3, 20, 21, 55, 148, DateTimeKind.Local).AddTicks(9660),
            SyncTimestampHelper.ParseForPull(typeof(OpeningBalance), nameof(OpeningBalance.UpdatedAt), offsetlessUtc, IstTimeZone));
        Assert.Equal(
            new DateTime(2026, 12, 3, 20, 21, 55, 148, DateTimeKind.Local).AddTicks(9660),
            SyncTimestampHelper.ParseForPull(typeof(FuelTanker), nameof(FuelTanker.UpdatedAt), offsetlessUtc, IstTimeZone));
        Assert.Equal(
            new DateTime(2026, 12, 3, 20, 21, 55, 148, DateTimeKind.Local).AddTicks(9660),
            SyncTimestampHelper.ParseForPull(typeof(DsmSalaryPayment), nameof(DsmSalaryPayment.UpdatedAt), offsetlessUtc, IstTimeZone));
        Assert.Equal(
            new DateTime(2026, 12, 3, 20, 21, 55, 148, DateTimeKind.Local).AddTicks(9660),
            SyncTimestampHelper.ParseForPull(typeof(TankDailyStock), nameof(TankDailyStock.LastUpdated), offsetlessUtc, IstTimeZone));
        Assert.Equal(
            new DateTime(2026, 12, 3, 20, 21, 55, 148, DateTimeKind.Local).AddTicks(9660),
            SyncTimestampHelper.ParseForPull(typeof(AgsDailySummary), nameof(AgsDailySummary.LastUpdatedAt), offsetlessUtc, IstTimeZone));

        // BusinessDate semantics unchanged
        Assert.Equal(new DateTime(2026, 12, 3), SyncTimestampHelper.ParseForPull(typeof(Shift), nameof(Shift.ShiftDate), "2026-12-03T00:00:00", IstTimeZone));
        // Unspecified DateTime value via FormatForPush -> ParseForPull round-trip matches instant
        var localUnspecified = new DateTime(2026, 12, 3, 20, 21, 55, DateTimeKind.Unspecified);
        var wire = SyncTimestampHelper.FormatForPush(typeof(DsmEntry), nameof(DsmEntry.UpdatedAt), localUnspecified, IstTimeZone);
        Assert.Equal("2026-12-03T14:51:55.000000Z", wire);
        var strippedPostgres = wire.TrimEnd('Z');
        var pulledBack = SyncTimestampHelper.ParseForPull(typeof(DsmEntry), nameof(DsmEntry.UpdatedAt), strippedPostgres, IstTimeZone);
        var reUtc = SyncTimestampHelper.ToUtcDateTime(pulledBack, SyncTimestampSemantics.LocalInstant, IstTimeZone);
        Assert.Equal(new DateTime(2026, 12, 3, 14, 51, 55, DateTimeKind.Utc), reUtc);
    }

    [Fact]
    public async Task DsmEntryGroupB_PushThenPullWithOffsetlessUpdatedAt_DoesNotCreateFiveAndHalfHourDeadlock()
    {
        var remoteShiftGuid = Guid.NewGuid().ToString();
        var remoteEntryGuid = Guid.NewGuid().ToString();
        var instantUtc = new DateTime(2026, 12, 3, 14, 51, 55, DateTimeKind.Utc);
        var basePullUtc = instantUtc.AddMinutes(-10);

        var handler = new MockHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            var serverNow = new DateTimeOffset(instantUtc.AddMinutes(5), TimeSpan.Zero);
            if (url.Contains("/Shifts?"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["SyncGuid"] = remoteShiftGuid,
                        ["ShiftDate"] = "2026-12-03T00:00:00",
                        ["ShiftType"] = "A",
                        ["updated_at"] = instantUtc.ToString("o")
                    }
                }, serverNow));
            }
            if (url.Contains("/DsmEntries?"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["SyncGuid"] = remoteEntryGuid,
                        ["station_id"] = "DEFOIL",
                        ["machine_id"] = "BOOK-KDLP2CVFNN",
                        ["ShiftId"] = remoteShiftGuid,
                        ["PumpId"] = 1,
                        ["DsmName"] = "GROUP B DSM",
                        ["GrossSales"] = 12000m,
                        ["TotalCollection"] = 12000m,
                        // Simulate Postgres TIMESTAMP WITHOUT TIME ZONE stripping 'Z' while TIMESTAMPTZ keeps +00:00
                        ["UpdatedAt"] = "2026-12-03T14:51:55.148966",
                        ["updated_at"] = "2026-12-03T14:51:55.000000+00:00"
                    }
                }, serverNow));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", serverNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = basePullUtc,
            LastSyncTime = basePullUtc
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(syncEngine, settings, forcePull: false);

        using var verify = sp.GetRequiredService<FuelProDbContext>();
        var pulled = await verify.DsmEntries.SingleAsync(e => e.DsmName == "GROUP B DSM");
        var authorityUtc = SyncTimestampHelper.ToUtcDateTime(pulled.UpdatedAt, SyncTimestampSemantics.LocalInstant);
        // Local authority UTC MUST match remote instant (~14:51:55Z), NOT shifted -05:30 to 09:21:55Z!
        Assert.True(Math.Abs((authorityUtc - instantUtc).TotalSeconds) <= 2, $"Expected ~14:51:55Z, got {authorityUtc:o}");
    }

    // ─── Resilience, Batch Isolation & Retry Policy (Cases 1–10) ──────────────

    [Fact]
    public async Task CashDenominations409_DoesNotStopOtherTablesOrPull()
    {
        var remoteShiftGuid = Guid.NewGuid().ToString();
        var remoteEntryGuid = Guid.NewGuid().ToString();
        var canonicalCashGuid = Guid.NewGuid().ToString();
        var pushedCreditorGuids = new List<string>();
        bool pulledSettings = false;

        int cashId;
        int credId;
        var spSeed = new ServiceCollection()
            .AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection))
            .BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = new Shift { ShiftDate = DateTime.Today, ShiftType = "A" };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();

                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "ISOLATION DSM", PumpId = 1 };
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();

                var cash = new CashDenomination { DsmEntryId = entry.DsmEntryId, CashType = "Cash1", Denom500 = 2, TotalAmount = 1000 };
                db.CashDenominations.Add(cash);
                var cred = new Creditor { Name = "Healthy Creditor After 409", IsActive = true };
                db.Creditors.Add(cred);
                await db.SaveChangesAsync();

                cashId = cash.CashDenomId;
                credId = cred.CreditorId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = remoteShiftGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entry.DsmEntryId, RemoteGuid = remoteEntryGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "CashDenominations", LocalId = cashId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL" }
                );
                db.SyncChangeLogs.AddRange(
                    new SyncChangeLog { TableName = "CashDenominations", RecordId = cashId, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now },
                    new SyncChangeLog { TableName = "Creditors", RecordId = credId, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now }
                );
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        var handler = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var url = req.RequestUri.ToString();
            if (req.Method == HttpMethod.Post && path.EndsWith("/CashDenominations"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.Conflict, "{\"code\":\"23505\",\"message\":\"duplicate key value violates unique constraint \\\"idx_cash_denoms_dsm_type\\\"\"}"));
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/DsmEntries") && url.Contains(remoteEntryGuid))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[] { new Dictionary<string, object?> { ["SyncGuid"] = remoteEntryGuid, ["station_id"] = "DEFOIL" } }));
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/CashDenominations") && url.Contains("DsmEntryId=eq."))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["SyncGuid"] = canonicalCashGuid,
                        ["station_id"] = "DEFOIL",
                        ["DsmEntryId"] = remoteEntryGuid,
                        ["CashType"] = "Cash1",
                        ["Denom500"] = 4,
                        ["TotalAmount"] = 2000.0,
                        ["updated_at"] = DateTime.UtcNow.AddMinutes(-5).ToString("o")
                    }
                }));
            }
            if (req.Method == HttpMethod.Post && path.EndsWith("/Creditors"))
            {
                var arr = JArray.Parse(body!);
                pushedCreditorGuids.Add(arr[0]["SyncGuid"]!.ToString());
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body!));
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/Settings"))
            {
                pulledSettings = true;
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", DateTimeOffset.UtcNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            LastSyncTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);

        // Case 1 & 4: Creditor pushed cleanly and Pull ran despite CashDenominations 409!
        Assert.Single(pushedCreditorGuids);
        Assert.True(pulledSettings);

        using var verify = sp.GetRequiredService<FuelProDbContext>();
        Assert.False(await verify.SyncChangeLogs.Where(l => l.TableName == "Creditors").AnyAsync(l => !l.IsSynced));
        Assert.True(await verify.SyncChangeLogs.Where(l => l.TableName == "CashDenominations" && l.RecordId == cashId).AnyAsync(l => !l.IsSynced));

        // Honest global LastSyncTime must NOT advance while CashDenominations conflict remains unresolved!
        var afterSettings = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), afterSettings.LastSyncTime.ToUniversalTime());
    }

    [Fact]
    public async Task MultiRecordBatch_WhenOneRecordFailsConstraint_IsolatesFailingRecordAndMarksHealthyRecordsSynced()
    {
        // Case 2 & 10: One DsmEntry fails HTTP 400/23503 FK constraint inside a 3-record batch; the 2 healthy DsmEntries mark synced and retry resolves the failed one!
        int shiftId;
        int id1, id2, idFail;
        var spSeed = new ServiceCollection().AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var s = new Shift { ShiftDate = DateTime.Today, ShiftType = "B" };
                db.Shifts.Add(s);
                await db.SaveChangesAsync();
                shiftId = s.ShiftId;

                var e1 = new DsmEntry { ShiftId = shiftId, DsmName = "DSM OK 1", PumpId = 1 };
                var eBad = new DsmEntry { ShiftId = shiftId, DsmName = "DSM BAD RECORD", PumpId = 2 };
                var e2 = new DsmEntry { ShiftId = shiftId, DsmName = "DSM OK 2", PumpId = 3 };
                db.DsmEntries.AddRange(e1, eBad, e2);
                await db.SaveChangesAsync();
                id1 = e1.DsmEntryId;
                idFail = eBad.DsmEntryId;
                id2 = e2.DsmEntryId;

                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "Shifts", LocalId = shiftId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL" });
                db.SyncChangeLogs.AddRange(
                    new SyncChangeLog { TableName = "DsmEntries", RecordId = id1, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now },
                    new SyncChangeLog { TableName = "DsmEntries", RecordId = idFail, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now },
                    new SyncChangeLog { TableName = "DsmEntries", RecordId = id2, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now }
                );
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        bool failBadRecord = true;
        var handler = new MockHttpHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/DsmEntries"))
            {
                var arr = JArray.Parse(body!);
                if (failBadRecord && arr.Any(x => x["DsmName"]?.ToString() == "DSM BAD RECORD"))
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.BadRequest, "{\"code\":\"23503\",\"message\":\"insert or update on table violates foreign key constraint\"}"));
                }
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body!));
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/Shifts"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body!));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", DateTimeOffset.UtcNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            LastSyncTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var nowUtc = new DateTime(2026, 12, 6, 19, 5, 0, DateTimeKind.Utc);
        syncEngine.ConfigureConflictRetryForTesting(TimeSpan.FromSeconds(60), () => nowUtc);

        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);

        using (var dbCheck1 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.False(await dbCheck1.SyncChangeLogs.Where(l => l.TableName == "DsmEntries" && l.RecordId == id1).AnyAsync(l => !l.IsSynced));
            Assert.False(await dbCheck1.SyncChangeLogs.Where(l => l.TableName == "DsmEntries" && l.RecordId == id2).AnyAsync(l => !l.IsSynced));
            Assert.True(await dbCheck1.SyncChangeLogs.Where(l => l.TableName == "DsmEntries" && l.RecordId == idFail).AnyAsync(l => !l.IsSynced));
        }

        // Case 6: Once remote condition fixes and cooldown expires, retry resolves only the failed record without re-pushing DSM OK 1/2
        failBadRecord = false;
        nowUtc = nowUtc.AddSeconds(61);
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);

        using (var dbCheck2 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.False(await dbCheck2.SyncChangeLogs.Where(l => l.TableName == "DsmEntries").AnyAsync(l => !l.IsSynced));
        }
    }

    [Fact]
    public async Task TransientHttp429And500_NeverFanOutBatchIntoSingleRequests_BacksOffAndRecovers()
    {
        // Cases 3 & Transient Recovery: 429/500 must NOT split a 4-item Creditors batch into 4 individual HTTP requests,
        // must allow Shifts to push & pull to run, must respect backoff window, and must recover when cleared.
        var creditorPosts = new List<int>();
        int shiftPosts = 0;

        var spSeed = new ServiceCollection().AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = new Shift { ShiftDate = DateTime.Today, ShiftType = "C" };
                db.Shifts.Add(shift);
                var creds = Enumerable.Range(1, 4).Select(i => new Creditor { Name = $"Cred {i}", IsActive = true }).ToList();
                db.Creditors.AddRange(creds);
                await db.SaveChangesAsync();

                db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "Shifts", RecordId = shift.ShiftId, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now });
                foreach (var c in creds)
                {
                    db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "Creditors", RecordId = c.CreditorId, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now });
                }
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        bool return429 = true;
        var handler = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path.EndsWith("/Creditors"))
            {
                var arr = JArray.Parse(body!);
                creditorPosts.Add(arr.Count);
                if (return429)
                {
                    var r = JsonResp(HttpStatusCode.TooManyRequests, "{\"message\":\"rate limit exceeded\"}");
                    r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                    return Task.FromResult(r);
                }
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body!));
            }
            if (req.Method == HttpMethod.Post && path.EndsWith("/Shifts"))
            {
                shiftPosts++;
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body!));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", DateTimeOffset.UtcNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            LastSyncTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var nowUtc = new DateTime(2026, 12, 6, 19, 10, 0, DateTimeKind.Utc);
        syncEngine.ConfigureConflictRetryForTesting(TimeSpan.FromSeconds(60), () => nowUtc, TimeSpan.FromSeconds(5));

        // Cycle 1: Creditors returns 429 -> exactly ONE batch request of 4 (NO 4x single fan-out!), Shifts still succeeds!
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.Equal(new[] { 4 }, creditorPosts);
        Assert.Equal(1, shiftPosts);

        // Cycle 2 inside 30s Retry-After backoff -> Creditors skipped cleanly (zero extra HTTP calls)
        nowUtc = nowUtc.AddSeconds(10);
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.Equal(new[] { 4 }, creditorPosts);

        // Cycle 3 after backoff expires and rate limit lifts -> automatic recovery succeeds!
        return429 = false;
        nowUtc = nowUtc.AddSeconds(25);
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.Equal(new[] { 4, 4 }, creditorPosts);

        using var verify = sp.GetRequiredService<FuelProDbContext>();
        Assert.False(await verify.SyncChangeLogs.AnyAsync(l => !l.IsSynced));
    }

    [Fact]
    public async Task NetworkTimeout_PreservesAllPendingLogs_AndRecoversWhenConnectivityReturns()
    {
        // Case 5: TaskCanceledException timeout preserves pending logs cleanly and transitions safely to Offline -> recovers next cycle.
        int credId;
        var spSeed = new ServiceCollection().AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var c = new Creditor { Name = "Timeout Safe Creditor", IsActive = true };
                db.Creditors.Add(c);
                await db.SaveChangesAsync();
                credId = c.CreditorId;

                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "Creditors",
                    RecordId = credId,
                    Operation = "INSERT",
                    IsSynced = false,
                    SyncGuid = Guid.NewGuid().ToString(),
                    StationId = "DEFOIL",
                    MachineId = "DEV-PC",
                    CreatedAt = DateTime.Now
                });
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        bool shouldTimeout = true;
        var handler = new MockHttpHandler((req, body) =>
        {
            if (shouldTimeout)
            {
                throw new TaskCanceledException("Simulated HTTP request timeout");
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/Creditors"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body!));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", DateTimeOffset.UtcNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            LastSyncTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();

        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.False(syncEngine.CurrentStatus.IsConnected);
        Assert.Equal(1, syncEngine.CurrentStatus.PendingRecords);

        using (var check1 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.True(await check1.SyncChangeLogs.AnyAsync(l => l.TableName == "Creditors" && l.RecordId == credId && !l.IsSynced));
        }

        shouldTimeout = false;
        await InvokeRunSyncCycleAsync(syncEngine, forcePull: false);
        Assert.True(syncEngine.CurrentStatus.IsConnected);
        Assert.Equal(0, syncEngine.CurrentStatus.PendingRecords);
        using (var check2 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.False(await check2.SyncChangeLogs.AnyAsync(l => !l.IsSynced));
        }
    }

    // ─── CashDenominations Edge Cases (Cases 16–20) ───────────────────────────

    [Fact]
    public async Task CashDenominations409_EquivalentValues_IdempotentCanonicalAdoptionWithoutStationFilter()
    {
        // Cases 16, 17, 20: Remote row exists on (DsmEntryId, CashType) with equivalent amounts;
        // lookup finds it cleanly and adopts canonical SyncGuid idempotently without overwriting/duplicating remote.
        var remoteShiftGuid = Guid.NewGuid().ToString();
        var remoteEntryGuid = Guid.NewGuid().ToString();
        var canonicalCashGuid = Guid.NewGuid().ToString();
        int cashPostAttempts = 0;

        int cashId;
        var spSeed = new ServiceCollection().AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = new Shift { ShiftDate = DateTime.Today, ShiftType = "A" };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();

                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "EQUIV CASH DSM", PumpId = 1 };
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();

                var cash = new CashDenomination
                {
                    DsmEntryId = entry.DsmEntryId,
                    CashType = "Cash1",
                    Denom500 = 2,
                    Denom100 = 3,
                    Coins = 5,
                    TotalAmount = 1305
                };
                db.CashDenominations.Add(cash);
                await db.SaveChangesAsync();
                cashId = cash.CashDenomId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = remoteShiftGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entry.DsmEntryId, RemoteGuid = remoteEntryGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "CashDenominations", LocalId = cashId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL" }
                );
                db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "CashDenominations", RecordId = cashId, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now });
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        var handler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var url = req.RequestUri.ToString();
            if (req.Method == HttpMethod.Post && path.EndsWith("/CashDenominations"))
            {
                cashPostAttempts++;
                return Task.FromResult(JsonResp(HttpStatusCode.Conflict, "{\"code\":\"23505\",\"message\":\"idx_cash_denoms_dsm_type\"}"));
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/DsmEntries"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[] { new Dictionary<string, object?> { ["SyncGuid"] = remoteEntryGuid, ["station_id"] = "DEFOIL" } }));
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/CashDenominations") && url.Contains("DsmEntryId=eq."))
            {
                // Verify natural-key query does NOT restrict by station_id filter in URL
                Assert.DoesNotContain("station_id=eq.", url);
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["SyncGuid"] = canonicalCashGuid,
                        ["station_id"] = "DEFOIL",
                        ["DsmEntryId"] = remoteEntryGuid,
                        ["CashType"] = "Cash1",
                        ["Denom500"] = 2,
                        ["Denom200"] = 0,
                        ["Denom100"] = 3,
                        ["Denom50"] = 0,
                        ["Denom20"] = 0,
                        ["Denom10"] = 0,
                        ["Coins"] = 5,
                        ["TotalAmount"] = 1305.0,
                        ["updated_at"] = DateTime.UtcNow.AddMinutes(-20).ToString("o")
                    }
                }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", DateTimeOffset.UtcNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            LastSyncTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        await syncEngine.ForceSyncAsync();

        // Exactly 1 initial POST -> 409 -> canonical GUID adopted without overwriting remote
        Assert.Equal(1, cashPostAttempts);
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var mapping = await db.SyncIdMappings.SingleAsync(m => m.TableName == "CashDenominations" && m.LocalId == cashId);
            Assert.Equal(canonicalCashGuid, mapping.RemoteGuid);
            Assert.False(await db.SyncChangeLogs.AnyAsync(l => l.TableName == "CashDenominations" && !l.IsSynced));
        }

        // Second sync is a clean no-op (idempotent)
        await syncEngine.ForceSyncAsync();
        Assert.Equal(1, cashPostAttempts);
    }

    [Fact]
    public async Task CashDenominations409_CrossStationOrMissingParentMapping_PreservesLocalPendingLog()
    {
        // Case 19: Remote row belongs to another station -> rejected cleanly as cross-station conflict without adopting or overwriting.
        var remoteShiftGuid = Guid.NewGuid().ToString();
        var remoteEntryGuid = Guid.NewGuid().ToString();
        var foreignCashGuid = Guid.NewGuid().ToString();

        int cashId;
        var spSeed = new ServiceCollection().AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = new Shift { ShiftDate = DateTime.Today, ShiftType = "A" };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();
                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "CROSS STATION CASH", PumpId = 1 };
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();
                var cash = new CashDenomination { DsmEntryId = entry.DsmEntryId, CashType = "Cash1", Denom500 = 1, TotalAmount = 500 };
                db.CashDenominations.Add(cash);
                await db.SaveChangesAsync();
                cashId = cash.CashDenomId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = remoteShiftGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entry.DsmEntryId, RemoteGuid = remoteEntryGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "CashDenominations", LocalId = cashId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL" }
                );
                db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "CashDenominations", RecordId = cashId, Operation = "INSERT", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now });
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        var handler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path.EndsWith("/CashDenominations"))
                return Task.FromResult(JsonResp(HttpStatusCode.Conflict, "{\"code\":\"23505\"}"));
            if (req.Method == HttpMethod.Get && path.EndsWith("/DsmEntries"))
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[] { new Dictionary<string, object?> { ["SyncGuid"] = remoteEntryGuid, ["station_id"] = "OTHER-STATION" } }));
            if (req.Method == HttpMethod.Get && path.EndsWith("/CashDenominations"))
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[] { new Dictionary<string, object?> { ["SyncGuid"] = foreignCashGuid, ["station_id"] = "OTHER-STATION", ["DsmEntryId"] = remoteEntryGuid, ["CashType"] = "Cash1", ["Denom500"] = 1, ["TotalAmount"] = 500.0 } }));
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", DateTimeOffset.UtcNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            LastSyncTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var sp = BuildServices(handler, _connection, settings);
        await sp.GetRequiredService<SyncEngine>().ForceSyncAsync();

        using var verify = sp.GetRequiredService<FuelProDbContext>();
        Assert.True(await verify.SyncChangeLogs.AnyAsync(l => l.TableName == "CashDenominations" && l.RecordId == cashId && !l.IsSynced));
        Assert.DoesNotContain(await verify.SyncIdMappings.ToListAsync(), m => m.RemoteGuid == foreignCashGuid);
    }

    // ─── Parent-Child Preservation + Per-Table Cursor + Pagination + Duplicate Guard (Cases 8, 9, 21–25 & Duplicate Identity) ────

    [Fact]
    public async Task PerTableCheckpoints_FailedTablePinned_CleanTableProgresses_AndDeferredChildrenRetryAfterParentReconciles()
    {
        // Covers:
        // - Case 21/22/23: ProductMasters fails with HTTP 500 -> its per-table checkpoint stays pinned & global LastPullTime stays pinned;
        //   Shifts succeeds cleanly -> TableLastPullTimes["Shifts"] advances independently!
        // - Case 8/9/25: DsmEntries has a pending local change -> NozzleReadings child is preserved ("parent DsmEntry preserved")
        //   and its GUID is saved in DeferredPullGuidsByTable["NozzleReadings"]; on next cycle after parent log is cleared,
        //   even though NozzleReadings' checkpoint is newer than remote updated_at, the deferred child GUID is retried & updated!
        var shiftGuid = Guid.NewGuid().ToString();
        var dsmGuid = Guid.NewGuid().ToString();
        var nozzleGuid = Guid.NewGuid().ToString();

        var initialCursorUtc = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);
        var remoteRowUtc = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var serverCycle1Utc = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var serverCycle2Utc = new DateTime(2026, 12, 6, 13, 0, 0, DateTimeKind.Utc);

        int entryId;
        int nozzleId;
        var spSeed = new ServiceCollection().AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = new Shift { ShiftDate = new DateTime(2026, 12, 5), ShiftType = "A" };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();

                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "PARENT DSM", PumpId = 1, GrossSales = 1000m, UpdatedAt = new DateTime(2026, 12, 5, 15, 30, 0, DateTimeKind.Local) };
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();
                entryId = entry.DsmEntryId;

                var nozzle = new NozzleReading { DsmEntryId = entryId, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 110, SaleLitres = 10, Rate = 100, Amount = 1000 };
                db.NozzleReadings.Add(nozzle);
                await db.SaveChangesAsync();
                nozzleId = nozzle.NozzleReadingId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = shiftGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = dsmGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "NozzleReadings", LocalId = nozzleId, RemoteGuid = nozzleGuid, StationId = "DEFOIL" }
                );
                // Local pending change on parent DsmEntry blocks both parent AND child NozzleReading on Cycle 1
                db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "DsmEntries", RecordId = entryId, Operation = "UPDATE", IsSynced = false, SyncGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL", MachineId = "DEV-PC", CreatedAt = DateTime.Now });
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        bool failProductMasters = true;
        int currentCycle = 1;
        var nozzleRetryQueries = new List<string>();

        var handler = new MockHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            var path = req.RequestUri.AbsolutePath;
            var srvNow = new DateTimeOffset(currentCycle == 1 ? serverCycle1Utc : serverCycle2Utc, TimeSpan.Zero);

            if (path.EndsWith("/ProductMasters") && failProductMasters)
            {
                return Task.FromResult(JsonResp(HttpStatusCode.InternalServerError, "{\"message\":\"product service down\"}", srvNow));
            }
            if (path.EndsWith("/DsmEntries"))
            {
                bool matchesRange = url.Contains("SyncGuid=in.") || currentCycle == 1;
                var rows = matchesRange
                    ? new[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["SyncGuid"] = dsmGuid,
                            ["station_id"] = "DEFOIL",
                            ["ShiftId"] = shiftGuid,
                            ["PumpId"] = 1,
                            ["DsmName"] = "PARENT DSM",
                            ["GrossSales"] = 2000m,
                            ["UpdatedAt"] = remoteRowUtc.ToString("yyyy-MM-ddTHH:mm:ss"),
                            ["updated_at"] = remoteRowUtc.ToString("o")
                        }
                    }
                    : Array.Empty<Dictionary<string, object?>>();
                return Task.FromResult(JsonResp(HttpStatusCode.OK, rows, srvNow));
            }
            if (path.EndsWith("/NozzleReadings"))
            {
                if (url.Contains("SyncGuid=in."))
                {
                    nozzleRetryQueries.Add(url);
                }
                bool matches = url.Contains("SyncGuid=in.") || currentCycle == 1;
                var rows = matches
                    ? new[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["SyncGuid"] = nozzleGuid,
                            ["station_id"] = "DEFOIL",
                            ["DsmEntryId"] = dsmGuid,
                            ["NozzleNumber"] = 1,
                            ["FuelType"] = "MS-I",
                            ["OpeningReading"] = 100.0,
                            ["ClosingReading"] = 120.0,
                            ["SaleLitres"] = 20.0,
                            ["Rate"] = 100.0,
                            ["Amount"] = 2000.0,
                            ["updated_at"] = remoteRowUtc.ToString("o")
                        }
                    }
                    : Array.Empty<Dictionary<string, object?>>();
                return Task.FromResult(JsonResp(HttpStatusCode.OK, rows, srvNow));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", srvNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = initialCursorUtc,
            LastSyncTime = initialCursorUtc
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var cfgSvc = sp.GetRequiredService<SyncConfigService>();

        // Cycle 1: ProductMasters fails (500), DsmEntries + NozzleReadings defer due to pending parent DsmEntry, Shifts succeeds!
        await InvokePerformPullAsync(syncEngine, settings, forcePull: false);

        var after1 = await cfgSvc.GetSettingsAsync();
        // Global LastPullTime remains conservative at initialCursorUtc
        Assert.Equal(initialCursorUtc, after1.LastPullTime.ToUniversalTime());
        // Failed ProductMasters MUST NOT advance its per-table checkpoint
        Assert.False(after1.TableLastPullTimes.ContainsKey("ProductMasters"));
        // Independent clean Shifts table advanced its per-table checkpoint to serverCycle1Utc
        Assert.True(after1.TableLastPullTimes.TryGetValue("Shifts", out var shiftsPull1));
        Assert.Equal(serverCycle1Utc, shiftsPull1.ToUniversalTime());
        // Deferred child NozzleReadings preserved locally (still 10L) and queued in DeferredPullGuidsByTable even though checkpoint advanced
        Assert.Contains(nozzleGuid, after1.GetDeferredPullGuids("NozzleReadings"));
        using (var dbCheck1 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.Equal(10.0, (await dbCheck1.NozzleReadings.SingleAsync(n => n.NozzleReadingId == nozzleId)).SaleLitres, 2);
        }

        // Reconcile parent pending log & heal ProductMasters before Cycle 2
        using (var dbClear = sp.GetRequiredService<FuelProDbContext>())
        {
            await dbClear.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1 WHERE TableName = 'DsmEntries'");
        }
        failProductMasters = false;
        currentCycle = 2;

        await InvokePerformPullAsync(syncEngine, after1, forcePull: false);

        var after2 = await cfgSvc.GetSettingsAsync();
        // Deferred child was explicitly retried by SyncGuid=in.(...) even though its updated_at < TableLastPullTimes["NozzleReadings"]!
        Assert.NotEmpty(nozzleRetryQueries);
        Assert.Empty(after2.GetDeferredPullGuids("NozzleReadings"));
        Assert.Empty(after2.GetDeferredPullGuids("DsmEntries"));
        Assert.Equal(serverCycle2Utc, after2.LastPullTime.ToUniversalTime());
        Assert.True(after2.TableLastPullTimes.ContainsKey("ProductMasters"));

        using (var dbCheck2 = sp.GetRequiredService<FuelProDbContext>())
        {
            Assert.Equal(2000m, (await dbCheck2.DsmEntries.SingleAsync(e => e.DsmEntryId == entryId)).GrossSales);
            Assert.Equal(20.0, (await dbCheck2.NozzleReadings.SingleAsync(n => n.NozzleReadingId == nozzleId)).SaleLitres, 2);
        }
    }

    [Fact]
    public async Task DuplicateRemoteIdentities_DsmEntriesAndPaymentCollections_IsolatedSafelyWithoutLocalCorruptionOrFullRescans()
    {
        // Issue 5:
        // 1. DsmEntries LocalId has two remote GUIDs in SyncIdMappings (primary + duplicate artifact) -> duplicate remote row is isolated without overwriting local record, and table checkpoint advances without endless full-history scans.
        // 2. PaymentCollections natural-key match already mapped to canonical GUID -> incoming secondary remote row NEVER creates a duplicate local 1:1 PaymentCollection.
        var shiftGuid = Guid.NewGuid().ToString();
        var canonicalEntryGuid = Guid.NewGuid().ToString();
        var duplicateEntryGuid = Guid.NewGuid().ToString();
        var canonicalPayGuid = Guid.NewGuid().ToString();
        var secondaryPayGuid = Guid.NewGuid().ToString();

        var pullWindowStart = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var remoteRowUtc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var serverNowCycle1 = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        var serverNowCycle2 = new DateTime(2026, 12, 6, 10, 5, 0, DateTimeKind.Utc);

        int entryId;
        var spSeed = new ServiceCollection().AddDbContext<FuelProDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using (var db = spSeed.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A" };
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();

                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "DSM 408", PumpId = 1, GrossSales = 5000m, UpdatedAt = DateTime.SpecifyKind(new DateTime(2026, 12, 1, 13, 30, 0), DateTimeKind.Unspecified) };
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();
                entryId = entry.DsmEntryId;

                var pc = new PaymentCollection { DsmEntryId = entryId, CashDeposit = 5000.0 };
                db.PaymentCollections.Add(pc);
                await db.SaveChangesAsync();

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = shiftGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = canonicalEntryGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = duplicateEntryGuid, StationId = "DEFOIL" },
                    new SyncIdMapping { TableName = "PaymentCollections", LocalId = pc.PaymentId, RemoteGuid = canonicalPayGuid, StationId = "DEFOIL" }
                );
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        int cycle = 1;
        var dsmGetUrls = new List<string>();
        var handler = new MockHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            var path = req.RequestUri.AbsolutePath;
            var srvNow = new DateTimeOffset(cycle == 1 ? serverNowCycle1 : serverNowCycle2, TimeSpan.Zero);

            if (path.EndsWith("/DsmEntries"))
            {
                dsmGetUrls.Add(url);
                var gtMatch = Regex.Match(url, @"updated_at=gt\.([^&]+)");
                var gtUtc = gtMatch.Success
                    ? DateTimeOffset.Parse(Uri.UnescapeDataString(gtMatch.Groups[1].Value), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime
                    : DateTime.MinValue;
                if (remoteRowUtc <= gtUtc)
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", srvNow));

                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["SyncGuid"] = duplicateEntryGuid,
                        ["station_id"] = "DEFOIL",
                        ["ShiftId"] = shiftGuid,
                        ["PumpId"] = 1,
                        ["DsmName"] = "DSM 408",
                        ["GrossSales"] = 99999m,
                        ["UpdatedAt"] = remoteRowUtc.ToString("yyyy-MM-ddTHH:mm:ss"),
                        ["updated_at"] = remoteRowUtc.ToString("o")
                    }
                }, srvNow));
            }
            if (path.EndsWith("/PaymentCollections"))
            {
                var gtMatch = Regex.Match(url, @"updated_at=gt\.([^&]+)");
                var gtUtc = gtMatch.Success
                    ? DateTimeOffset.Parse(Uri.UnescapeDataString(gtMatch.Groups[1].Value), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime
                    : DateTime.MinValue;
                if (remoteRowUtc <= gtUtc)
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", srvNow));

                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["SyncGuid"] = secondaryPayGuid,
                        ["station_id"] = "DEFOIL",
                        ["DsmEntryId"] = canonicalEntryGuid,
                        ["CashDeposit"] = 88888.0,
                        ["updated_at"] = remoteRowUtc.ToString("o")
                    }
                }, srvNow));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", srvNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = pullWindowStart,
            LastSyncTime = pullWindowStart
        };

        var sp = BuildServices(handler, _connection, settings);
        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var cfgSvc = sp.GetRequiredService<SyncConfigService>();

        await InvokePerformPullAsync(syncEngine, settings, forcePull: false);

        using (var dbVerify = sp.GetRequiredService<FuelProDbContext>())
        {
            // Canonical local values untouched and strictly ONE 1:1 PaymentCollection preserved!
            Assert.Equal(5000m, (await dbVerify.DsmEntries.SingleAsync(e => e.DsmEntryId == entryId)).GrossSales);
            var pcs = await dbVerify.PaymentCollections.Where(p => p.DsmEntryId == entryId).ToListAsync();
            Assert.Single(pcs);
            Assert.Equal(5000.0, pcs[0].CashDeposit, 2);
            // Secondary remote GUID was never attached
            Assert.False(await dbVerify.SyncIdMappings.AnyAsync(m => m.RemoteGuid == secondaryPayGuid));
        }

        // Cycle 2: TableLastPullTimes["DsmEntries"] & ["PaymentCollections"] advanced past historical Dec 1 duplicates, preventing endless history re-downloads!
        cycle = 2;
        var after1 = await cfgSvc.GetSettingsAsync();
        Assert.Equal(serverNowCycle1, after1.TableLastPullTimes["DsmEntries"].ToUniversalTime());
        Assert.Equal(serverNowCycle1, after1.TableLastPullTimes["PaymentCollections"].ToUniversalTime());

        await InvokePerformPullAsync(syncEngine, after1, forcePull: false);
        Assert.Contains("updated_at=gt.2026-12-06T09:55:00", dsmGetUrls.Last());
    }

    [Fact]
    public async Task Pagination_NewRecordsArrivingDuringOrAcrossPages_AreNotMissed()
    {
        // Case 24: Multi-page pull with >500 items + identical boundary timestamps and late item up to upperWatermark -> zero rows skipped!
        var basePullUtc = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var sharedTs = "2026-12-06T08:05:00.000000Z";
        var arrivingLateTs = "2026-12-06T08:10:00.000000Z";
        var serverNow = new DateTimeOffset(2026, 12, 6, 8, 10, 0, TimeSpan.Zero);

        var allCreditors = Enumerable.Range(1, 505)
            .Select(i => new Dictionary<string, object?>
            {
                ["SyncGuid"] = $"00000000-0000-0000-0000-{i:D12}",
                ["station_id"] = "DEFOIL",
                ["Name"] = $"Paginated Creditor {i:D3}",
                ["IsActive"] = true,
                ["updated_at"] = i <= 503 ? sharedTs : arrivingLateTs
            })
            .ToList();

        var handler = new MockHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (req.RequestUri.AbsolutePath.EndsWith("/Creditors"))
            {
                var orMatch = Regex.Match(url, @"SyncGuid\.gt\.([^,\)]+)");
                List<Dictionary<string, object?>> slice;
                if (orMatch.Success)
                {
                    var lastGuid = Uri.UnescapeDataString(orMatch.Groups[1].Value);
                    var gteMatch = Regex.Match(url, @"updated_at=gte\.([^&]+)");
                    var cursorTs = Uri.UnescapeDataString(gteMatch.Groups[1].Value);
                    slice = allCreditors
                        .Where(r => string.CompareOrdinal(r["updated_at"]!.ToString(), cursorTs) > 0 ||
                                    (string.Equals(r["updated_at"]!.ToString(), cursorTs, StringComparison.Ordinal) &&
                                     string.CompareOrdinal(r["SyncGuid"]!.ToString(), lastGuid) > 0))
                        .Take(500)
                        .ToList();
                }
                else
                {
                    slice = allCreditors.Take(500).ToList();
                }
                return Task.FromResult(JsonResp(HttpStatusCode.OK, slice, serverNow));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]", serverNow));
        });

        var settings = new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "DEFOIL",
            MachineId = "DEV-PC",
            LastPullTime = basePullUtc,
            LastSyncTime = basePullUtc
        };

        var sp = BuildServices(handler, _connection, settings);
        await InvokePerformPullAsync(sp.GetRequiredService<SyncEngine>(), settings, forcePull: false);

        using var dbVerify = sp.GetRequiredService<FuelProDbContext>();
        Assert.Equal(505, await dbVerify.Creditors.CountAsync());
    }
}
