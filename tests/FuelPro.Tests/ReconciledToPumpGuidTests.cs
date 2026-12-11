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
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Models;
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

public class ReconciledToPumpGuidTests : IDisposable
{
    private readonly List<SqliteConnection> _openConnections = new();

    public ReconciledToPumpGuidTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
    }

    public void Dispose()
    {
        foreach (var conn in _openConnections)
        {
            try { conn.Dispose(); } catch { }
        }
    }

    private (SqliteConnection Conn, DbContextOptions<FuelProDbContext> Options) CreateInMemoryDb()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        _openConnections.Add(conn);
        var options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite(conn)
            .Options;
        using var ctx = new FuelProDbContext(options);
        ctx.Database.EnsureCreated();
        return (conn, options);
    }

    private sealed class StrictAdditiveSupabaseServer
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public bool FailWith42703OnReconciledToPumpGuid { get; set; }
        public bool EnforceStrictPostgresTypesAndFk { get; set; } = true;
        public List<(string Table, List<JObject> Rows)> RecordedUpserts { get; } = new();
        public int DsmEntriesPostCount { get; private set; }

        public HttpMessageHandler CreateHandler() => new Handler(this);

        public void SeedOrMergeRow(string tableName, JObject row)
        {
            lock (_gate)
            {
                var rows = _tables.GetOrAdd(tableName, _ => new List<JObject>());
                var syncGuid = row["SyncGuid"]?.ToString();
                if (!string.IsNullOrWhiteSpace(syncGuid))
                {
                    var existing = rows.FirstOrDefault(r => string.Equals(r["SyncGuid"]?.ToString(), syncGuid, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        foreach (var prop in row.Properties())
                        {
                            existing[prop.Name] = prop.Value.DeepClone();
                        }
                        if (existing["updated_at"] == null || string.IsNullOrWhiteSpace(existing["updated_at"]?.ToString()))
                        {
                            existing["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                        }
                        return;
                    }
                }

                var clone = (JObject)row.DeepClone();
                if (clone["updated_at"] == null || string.IsNullOrWhiteSpace(clone["updated_at"]?.ToString()))
                {
                    clone["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                }
                rows.Add(clone);
            }
        }

        public List<JObject> SnapshotTable(string tableName)
        {
            lock (_gate)
            {
                return _tables.TryGetValue(tableName, out var rows)
                    ? rows.Select(r => (JObject)r.DeepClone()).ToList()
                    : new List<JObject>();
            }
        }

        private HttpResponseMessage Handle(HttpRequestMessage request, string? body)
        {
            var path = request.RequestUri!.AbsolutePath.Trim('/');
            var tableName = path.StartsWith("rest/v1/", StringComparison.OrdinalIgnoreCase)
                ? path.Substring("rest/v1/".Length)
                : path;
            var query = request.RequestUri.Query;

            if (request.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                {
                    DsmEntriesPostCount++;
                }

                using var sr = new StringReader(body);
                using var jtr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
                var token = JToken.ReadFrom(jtr);
                var incoming = token is JArray arr
                    ? arr.OfType<JObject>().ToList()
                    : token is JObject single
                        ? new List<JObject> { single }
                        : new List<JObject>();

                if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && FailWith42703OnReconciledToPumpGuid)
                {
                    if (incoming.Any(r => r.ContainsKey("ReconciledToPumpGuid")))
                    {
                        return JsonResp(HttpStatusCode.BadRequest, new
                        {
                            code = "42703",
                            message = "column \"ReconciledToPumpGuid\" of relation \"DsmEntries\" does not exist"
                        });
                    }
                }

                if (EnforceStrictPostgresTypesAndFk && string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                {
                    lock (_gate)
                    {
                        var existingDsm = _tables.GetOrAdd("DsmEntries", _ => new List<JObject>());
                        var batchGuids = new HashSet<string>(
                            incoming.Select(r => r["SyncGuid"]?.ToString() ?? string.Empty).Where(g => !string.IsNullOrEmpty(g)),
                            StringComparer.OrdinalIgnoreCase);

                        foreach (var item in incoming)
                        {
                            var rtpInt = item["ReconciledToPumpId"];
                            if (rtpInt != null && rtpInt.Type != JTokenType.Null)
                            {
                                if (rtpInt.Type != JTokenType.Integer && !int.TryParse(rtpInt.ToString(), out _))
                                {
                                    return JsonResp(HttpStatusCode.BadRequest, new
                                    {
                                        code = "22P02",
                                        message = $"invalid input syntax for type integer: \"{rtpInt}\""
                                    });
                                }
                            }

                            var rtpGuid = item["ReconciledToPumpGuid"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(rtpGuid))
                            {
                                if (!Guid.TryParse(rtpGuid, out _))
                                {
                                    return JsonResp(HttpStatusCode.BadRequest, new
                                    {
                                        code = "22P02",
                                        message = $"invalid input syntax for type uuid: \"{rtpGuid}\""
                                    });
                                }

                                bool parentExistsRemotely = existingDsm.Any(r => string.Equals(r["SyncGuid"]?.ToString(), rtpGuid, StringComparison.OrdinalIgnoreCase));
                                bool parentInSameBatch = batchGuids.Contains(rtpGuid);
                                if (!parentExistsRemotely && !parentInSameBatch)
                                {
                                    return JsonResp(HttpStatusCode.Conflict, new
                                    {
                                        code = "23503",
                                        message = $"insert or update on table \"DsmEntries\" violates foreign key constraint: key ({rtpGuid}) not present"
                                    });
                                }
                            }
                        }
                    }
                }

                lock (_gate)
                {
                    RecordedUpserts.Add((tableName, incoming.Select(r => (JObject)r.DeepClone()).ToList()));
                    foreach (var item in incoming)
                    {
                        SeedOrMergeRow(tableName, item);
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Get)
            {
                List<JObject> snapshot;
                lock (_gate)
                {
                    snapshot = _tables.TryGetValue(tableName, out var rows)
                        ? rows.Select(r => (JObject)r.DeepClone()).ToList()
                        : new List<JObject>();
                }

                var queryParams = ParseQueryParameters(query);
                foreach (var (key, val) in queryParams)
                {
                    if (string.Equals(key, "station_id", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                    {
                        var expected = Uri.UnescapeDataString(val.Substring(3));
                        snapshot = snapshot.Where(r => string.Equals(r["station_id"]?.ToString(), expected, StringComparison.OrdinalIgnoreCase)).ToList();
                    }
                    else if (string.Equals(key, "SyncGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                    {
                        var expected = Uri.UnescapeDataString(val.Substring(3));
                        snapshot = snapshot.Where(r => string.Equals(r["SyncGuid"]?.ToString(), expected, StringComparison.OrdinalIgnoreCase)).ToList();
                    }
                    else if (string.Equals(key, "SyncGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("in.(") && val.EndsWith(")"))
                    {
                        var inner = val.Substring(4, val.Length - 5);
                        var set = new HashSet<string>(
                            inner.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => Uri.UnescapeDataString(s.Trim().Trim('"'))),
                            StringComparer.OrdinalIgnoreCase);
                        snapshot = snapshot.Where(r => set.Contains(r["SyncGuid"]?.ToString() ?? string.Empty)).ToList();
                    }
                    else if (string.Equals(key, "SyncGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("gt."))
                    {
                        var gtGuid = Uri.UnescapeDataString(val.Substring(3));
                        snapshot = snapshot.Where(r => string.Compare(r["SyncGuid"]?.ToString() ?? string.Empty, gtGuid, StringComparison.Ordinal) > 0).ToList();
                    }
                    else if (string.Equals(key, "updated_at", StringComparison.OrdinalIgnoreCase) && val.StartsWith("gt."))
                    {
                        var gtDt = ParseUtc(Uri.UnescapeDataString(val.Substring(3)));
                        snapshot = snapshot.Where(r => ParseUtc(r["updated_at"]?.ToString()) > gtDt).ToList();
                    }
                    else if (string.Equals(key, "updated_at", StringComparison.OrdinalIgnoreCase) && val.StartsWith("gte."))
                    {
                        var gteDt = ParseUtc(Uri.UnescapeDataString(val.Substring(4)));
                        snapshot = snapshot.Where(r => ParseUtc(r["updated_at"]?.ToString()) >= gteDt).ToList();
                    }
                    else if (string.Equals(key, "updated_at", StringComparison.OrdinalIgnoreCase) && val.StartsWith("lte."))
                    {
                        var lteDt = ParseUtc(Uri.UnescapeDataString(val.Substring(4)));
                        snapshot = snapshot.Where(r => ParseUtc(r["updated_at"]?.ToString()) <= lteDt).ToList();
                    }
                    else if (string.Equals(key, "or", StringComparison.OrdinalIgnoreCase))
                    {
                        // Match PostgREST keyset filter: or=(updated_at.gt.<ts>,SyncGuid.gt.<guid>)
                        var decoded = Uri.UnescapeDataString(val);
                        var tsMatch = System.Text.RegularExpressions.Regex.Match(decoded, @"updated_at\.gt\.([^,\)]+)");
                        var guidMatch = System.Text.RegularExpressions.Regex.Match(decoded, @"SyncGuid\.gt\.([^,\)]+)");
                        if (tsMatch.Success && guidMatch.Success)
                        {
                            var gtTs = ParseUtc(tsMatch.Groups[1].Value);
                            var gtGuid = guidMatch.Groups[1].Value;
                            snapshot = snapshot.Where(r =>
                            {
                                var rTs = ParseUtc(r["updated_at"]?.ToString());
                                var rGuid = r["SyncGuid"]?.ToString() ?? string.Empty;
                                return rTs > gtTs || (rTs == gtTs && string.Compare(rGuid, gtGuid, StringComparison.Ordinal) > 0);
                            }).ToList();
                        }
                    }
                }

                snapshot = snapshot
                    .OrderBy(r => r["updated_at"]?.ToString() ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(r => r["SyncGuid"]?.ToString() ?? string.Empty, StringComparer.Ordinal)
                    .ToList();

                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(new JArray(snapshot).ToString(), Encoding.UTF8, "application/json")
                };
                resp.Headers.Date = DateTimeOffset.UtcNow;
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        }

        private static List<(string Key, string Value)> ParseQueryParameters(string query)
        {
            var result = new List<(string, string)>();
            if (string.IsNullOrWhiteSpace(query)) return result;
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = part.IndexOf('=');
                if (idx > 0)
                    result.Add((Uri.UnescapeDataString(part.Substring(0, idx)), part.Substring(idx + 1)));
            }
            return result;
        }

        private static DateTime ParseUtc(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return DateTime.MinValue;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                ? dt
                : DateTime.MinValue;
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly StrictAdditiveSupabaseServer _server;
            public Handler(StrictAdditiveSupabaseServer server) => _server = server;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                return _server.Handle(request, body);
            }
        }
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode code, object body) =>
        new(code) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };

    private static SyncSettings CreateSettings(string machineId, string stationId = "MITALI") => new()
    {
        SyncEnabled = true,
        MultiComputerEnabled = false,
        ComputerRole = "Primary",
        InstallationId = Guid.NewGuid().ToString("N"),
        SupabaseUrl = "https://mock.supabase.co",
        SupabaseApiKey = "mock-key",
        StationId = stationId,
        MachineId = machineId,
        LastPullTime = DateTime.MinValue,
        LastSyncTime = DateTime.MinValue
    };

    private static ServiceProvider BuildSyncServices(StrictAdditiveSupabaseServer server, SqliteConnection conn, SyncSettings initialSettings)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<AuthService>();
        services.AddSingleton<SyncConfigService>();
        var client = new SupabaseHttpClient(new HttpClient(server.CreateHandler()));
        client.Configure(initialSettings.SupabaseUrl, initialSettings.SupabaseApiKey);
        services.AddSingleton(client);
        services.AddSingleton<SyncEngine>();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(initialSettings).GetAwaiter().GetResult();
        return sp;
    }

    private static async Task InvokePerformPushAsync(SyncEngine engine, SyncSettings settings, bool ignoreBackoff = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(SyncSettings), typeof(bool) });
        Assert.NotNull(method);
        await (Task)method!.Invoke(engine, new object[] { settings, ignoreBackoff })!;
    }

    private static async Task InvokePerformPullAsync(SyncEngine engine, SyncSettings settings, bool forcePull = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(SyncSettings), typeof(bool) });
        Assert.NotNull(method);
        await (Task)method!.Invoke(engine, new object[] { settings, forcePull })!;
    }

    [Fact]
    public async Task MixedBatchPush_IncludesGuidKeyForPrimariesAndSlaves_DualWrites_OrdersPrimariesFirst_AndSkipsSelfReference()
    {
        var server = new StrictAdditiveSupabaseServer();
        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("BOOK-PC1");
        using var spA = BuildSyncServices(server, connA, settingsA);

        int primaryId;
        int selfRefId;
        using (var ctx = new FuelProDbContext(optA))
        {
            var sh = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            var primary = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, ConnectedPumpId = 2, DsmName = "MAULI", GrossSales = 5000m, TotalCollection = 5000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(primary);
            await ctx.SaveChangesAsync();
            primaryId = primary.DsmEntryId;

            var slave = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 2, ReconciledToPumpId = primaryId, DsmName = "MAULI", GrossSales = 2000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(slave);
            await ctx.SaveChangesAsync();

            var selfRef = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 3, DsmName = "SELF-BAD", GrossSales = 100m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(selfRef);
            await ctx.SaveChangesAsync();
            selfRef.ReconciledToPumpId = selfRef.DsmEntryId;
            await ctx.SaveChangesAsync();
            selfRefId = selfRef.DsmEntryId;
        }

        var engineA = spA.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engineA, settingsA, false);

        var dsmPosts = server.RecordedUpserts.Where(x => x.Table == "DsmEntries").ToList();
        Assert.Equal(2, dsmPosts.Count); // Batch 1 = primary, Batch 2 = valid slave

        var primaryRow = Assert.Single(dsmPosts[0].Rows);
        Assert.True(primaryRow.ContainsKey("ReconciledToPumpGuid"));
        Assert.Null(primaryRow["ReconciledToPumpGuid"]?.Value<string>());
        Assert.Null(primaryRow["ReconciledToPumpId"]?.Value<int?>());

        var slaveRow = Assert.Single(dsmPosts[1].Rows);
        Assert.Equal(primaryRow["SyncGuid"]!.ToString(), slaveRow["ReconciledToPumpGuid"]!.ToString());
        Assert.Equal(primaryId, slaveRow["ReconciledToPumpId"]!.Value<int>());

        // Self-reference was skipped and never pushed
        var cloudDsm = server.SnapshotTable("DsmEntries");
        Assert.Equal(2, cloudDsm.Count);
        Assert.DoesNotContain(cloudDsm, r => r["DsmName"]?.ToString() == "SELF-BAD");
        Assert.Contains($"LocalId={selfRefId}", engineA.LastPushErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OldBuildPush_WithoutReconciledToPumpGuidKey_DoesNotNullExistingRemoteGuid()
    {
        var server = new StrictAdditiveSupabaseServer();
        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("BOOK-PC1");
        using var spA = BuildSyncServices(server, connA, settingsA);

        int primaryIdA;
        using (var ctx = new FuelProDbContext(optA))
        {
            var sh = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            var p = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "RAJU", GrossSales = 4000m, TotalCollection = 4000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(p);
            await ctx.SaveChangesAsync();
            primaryIdA = p.DsmEntryId;

            var s = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 2, ReconciledToPumpId = primaryIdA, DsmName = "RAJU", GrossSales = 1500m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(s);
            await ctx.SaveChangesAsync();
        }

        await InvokePerformPushAsync(spA.GetRequiredService<SyncEngine>(), settingsA, false);

        var cloudRows = server.SnapshotTable("DsmEntries");
        var primaryGuid = cloudRows.Single(r => r["ReconciledToPumpGuid"]?.Type == JTokenType.Null)["SyncGuid"]!.ToString();
        var slaveRow = cloudRows.Single(r => r["ReconciledToPumpGuid"]?.Type != JTokenType.Null);
        var slaveGuid = slaveRow["SyncGuid"]!.ToString();
        Assert.Equal(primaryGuid, slaveRow["ReconciledToPumpGuid"]!.ToString());

        // Simulate unpatched v1.3.84 push omitting "ReconciledToPumpGuid" completely, sending only integer ReconciledToPumpId
        var oldBuildPayload = new JObject
        {
            ["SyncGuid"] = slaveGuid,
            ["ReconciledToPumpId"] = primaryIdA,
            ["GrossSales"] = 1600m,
            ["station_id"] = "MITALI",
            ["machine_id"] = "OLD-KANDHARE-84",
            ["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture)
        };
        server.SeedOrMergeRow("DsmEntries", oldBuildPayload);

        var afterOldPush = server.SnapshotTable("DsmEntries").Single(r => r["SyncGuid"]!.ToString() == slaveGuid);
        Assert.Equal(primaryGuid, afterOldPush["ReconciledToPumpGuid"]!.ToString());
        Assert.Equal(1600m, afterOldPush["GrossSales"]!.Value<decimal>());

        // Fresh PC-2 pulls and still links slave accurately via preserved ReconciledToPumpGuid
        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("SECOND-PC");
        using var spB = BuildSyncServices(server, connB, settingsB);
        await InvokePerformPullAsync(spB.GetRequiredService<SyncEngine>(), settingsB, forcePull: true);

        using var verifyB = new FuelProDbContext(optB);
        var pB = await verifyB.DsmEntries.SingleAsync(e => e.ReconciledToPumpId == null);
        var sB = await verifyB.DsmEntries.SingleAsync(e => e.ReconciledToPumpId != null);
        Assert.Equal(pB.DsmEntryId, sB.ReconciledToPumpId);
        Assert.Equal(1600m, sB.GrossSales);
    }

    [Fact]
    public async Task BookWithHistory_PlusFreshSecondPc_Last3Shifts_MatchIdenticalSlaveSales_GrossSales_AndTotalCollection()
    {
        var server = new StrictAdditiveSupabaseServer();
        var (connBook, optBook) = CreateInMemoryDb();
        var settingsBook = CreateSettings("BOOK-PC");
        using var spBook = BuildSyncServices(server, connBook, settingsBook);

        using (var ctxBook = new FuelProDbContext(optBook))
        {
            // Seed prior history on BOOK so BOOK's local DsmEntryId primary keys are shifted +10 vs fresh PC2
            var histShift = new Shift { ShiftDate = DateTime.Today.AddDays(-10), ShiftType = "A", CreatedAt = DateTime.Now };
            ctxBook.Shifts.Add(histShift);
            await ctxBook.SaveChangesAsync();
            for (int i = 1; i <= 10; i++)
            {
                ctxBook.DsmEntries.Add(new DsmEntry { ShiftId = histShift.ShiftId, PumpId = 1, DsmName = $"HIST_{i}", GrossSales = 100m, TotalCollection = 100m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now });
            }
            await ctxBook.SaveChangesAsync();

            // Last 3 shifts: Shift C (yesterday), Shift A (today), Shift B (today)
            var s1 = new Shift { ShiftDate = DateTime.Today.AddDays(-1), ShiftType = "C", CreatedAt = DateTime.Now };
            var s2 = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            var s3 = new Shift { ShiftDate = DateTime.Today, ShiftType = "B", CreatedAt = DateTime.Now };
            ctxBook.Shifts.AddRange(s1, s2, s3);
            await ctxBook.SaveChangesAsync();

            foreach (var (shift, idx) in new[] { (s1, 1), (s2, 2), (s3, 3) })
            {
                var p = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 2, ConnectedPumpId = 3, DsmName = $"DSM_{idx}", GrossSales = 5000m + idx * 100m, TotalCollection = 7500m + idx * 100m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                ctxBook.DsmEntries.Add(p);
                await ctxBook.SaveChangesAsync();

                var sl = new DsmEntry { ShiftId = shift.ShiftId, PumpId = 3, ReconciledToPumpId = p.DsmEntryId, DsmName = $"DSM_{idx}", GrossSales = 2500m, TotalCollection = 0m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                ctxBook.DsmEntries.Add(sl);
                await ctxBook.SaveChangesAsync();
            }
        }

        await InvokePerformPushAsync(spBook.GetRequiredService<SyncEngine>(), settingsBook, false);

        var (connPc2, optPc2) = CreateInMemoryDb();
        var settingsPc2 = CreateSettings("SECOND-PC");
        using var spPc2 = BuildSyncServices(server, connPc2, settingsPc2);
        await InvokePerformPullAsync(spPc2.GetRequiredService<SyncEngine>(), settingsPc2, forcePull: true);

        using var verifyBook = new FuelProDbContext(optBook);
        using var verifyPc2 = new FuelProDbContext(optPc2);

        foreach (var (date, type) in new[] { (DateTime.Today.AddDays(-1), "C"), (DateTime.Today, "A"), (DateTime.Today, "B") })
        {
            var bShift = await verifyBook.Shifts.SingleAsync(s => s.ShiftDate == date && s.ShiftType == type);
            var pShift = await verifyPc2.Shifts.SingleAsync(s => s.ShiftDate == date && s.ShiftType == type);

            var bEntries = await verifyBook.DsmEntries.Where(e => e.ShiftId == bShift.ShiftId).ToListAsync();
            var pEntries = await verifyPc2.DsmEntries.Where(e => e.ShiftId == pShift.ShiftId).ToListAsync();

            Assert.Equal(2, bEntries.Count);
            Assert.Equal(2, pEntries.Count);

            var bPrimary = bEntries.Single(e => e.ReconciledToPumpId == null);
            var bSlave = bEntries.Single(e => e.ReconciledToPumpId != null);
            var pPrimary = pEntries.Single(e => e.ReconciledToPumpId == null);
            var pSlave = pEntries.Single(e => e.ReconciledToPumpId != null);

            Assert.Equal(bPrimary.DsmEntryId, bSlave.ReconciledToPumpId);
            Assert.Equal(pPrimary.DsmEntryId, pSlave.ReconciledToPumpId);
            Assert.Equal(bSlave.GrossSales, pSlave.GrossSales);
            Assert.Equal(bPrimary.GrossSales, pPrimary.GrossSales);
            Assert.Equal(bPrimary.TotalCollection, pPrimary.TotalCollection);
        }
    }

    [Fact]
    public async Task FourDuplicatePrimaryGroups_SyncToSecondPc_ShowSecondPcVsBook_WithoutAutoDeletingDuplicates()
    {
        var server = new StrictAdditiveSupabaseServer();
        var (connBook, optBook) = CreateInMemoryDb();
        var settingsBook = CreateSettings("BOOK-PC");
        using var spBook = BuildSyncServices(server, connBook, settingsBook);

        using (var ctx = new FuelProDbContext(optBook))
        {
            var sh = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            DsmEntry? group1Canonical = null;
            for (int g = 1; g <= 4; g++)
            {
                var p1 = new DsmEntry { ShiftId = sh.ShiftId, PumpId = g, DsmName = $"DUP_{g}", GrossSales = 1000m * g, TotalCollection = 1000m * g, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                var p2 = new DsmEntry { ShiftId = sh.ShiftId, PumpId = g, DsmName = $"DUP_{g}", GrossSales = 1000m * g + 50m, TotalCollection = 1000m * g + 50m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                ctx.DsmEntries.AddRange(p1, p2);
                await ctx.SaveChangesAsync();
                if (g == 1) group1Canonical = p2;
            }

            // Slave explicitly linked via ReconciledToPumpGuid to group1Canonical must attach cleanly without deleting duplicates
            ctx.DsmEntries.Add(new DsmEntry
            {
                ShiftId = sh.ShiftId,
                PumpId = 5,
                ReconciledToPumpId = group1Canonical!.DsmEntryId,
                DsmName = "DUP_1",
                GrossSales = 500m,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            await ctx.SaveChangesAsync();
        }

        await InvokePerformPushAsync(spBook.GetRequiredService<SyncEngine>(), settingsBook, false);

        var (connPc2, optPc2) = CreateInMemoryDb();
        var settingsPc2 = CreateSettings("SECOND-PC");
        using var spPc2 = BuildSyncServices(server, connPc2, settingsPc2);
        await InvokePerformPullAsync(spPc2.GetRequiredService<SyncEngine>(), settingsPc2, forcePull: true);

        using var verifyBook = new FuelProDbContext(optBook);
        using var verifyPc2 = new FuelProDbContext(optPc2);

        // Zero auto-deletes: all 4 duplicate primary groups (8 primaries) + 1 slave exist identically on both PCs
        Assert.Equal(8, await verifyBook.DsmEntries.CountAsync(e => e.ReconciledToPumpId == null));
        Assert.Equal(8, await verifyPc2.DsmEntries.CountAsync(e => e.ReconciledToPumpId == null));
        Assert.Equal(await verifyBook.DsmEntries.SumAsync(e => (double)e.GrossSales), await verifyPc2.DsmEntries.SumAsync(e => (double)e.GrossSales), 2);
        Assert.Equal(await verifyBook.DsmEntries.SumAsync(e => (double)e.TotalCollection), await verifyPc2.DsmEntries.SumAsync(e => (double)e.TotalCollection), 2);

        var pc2Slave = await verifyPc2.DsmEntries.SingleAsync(e => e.ReconciledToPumpId != null);
        var pc2LinkedPrimary = await verifyPc2.DsmEntries.FindAsync(pc2Slave.ReconciledToPumpId);
        Assert.NotNull(pc2LinkedPrimary);
        Assert.Equal(1050m, pc2LinkedPrimary!.GrossSales);
    }

    [Fact]
    public async Task TwoComputer_BidirectionalEdits_No22P02Or23503_AndLegacyIntegerOnlySlaves_DoNotBlockWatermark()
    {
        var server = new StrictAdditiveSupabaseServer { EnforceStrictPostgresTypesAndFk = true };
        var (connA, optA) = CreateInMemoryDb();
        var (connB, optB) = CreateInMemoryDb();
        var settingsA = CreateSettings("BOOK-PC");
        var settingsB = CreateSettings("SECOND-PC");
        using var spA = BuildSyncServices(server, connA, settingsA);
        using var spB = BuildSyncServices(server, connB, settingsB);

        int primaryIdA;
        using (var ctxA = new FuelProDbContext(optA))
        {
            var sh = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            ctxA.Shifts.Add(sh);
            await ctxA.SaveChangesAsync();

            var p = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "BIDIR", GrossSales = 2000m, TotalCollection = 2000m, CreatedAt = DateTime.Now.AddMinutes(-5), UpdatedAt = DateTime.Now.AddMinutes(-5) };
            ctxA.DsmEntries.Add(p);
            await ctxA.SaveChangesAsync();
            primaryIdA = p.DsmEntryId;

            ctxA.DsmEntries.Add(new DsmEntry { ShiftId = sh.ShiftId, PumpId = 2, ReconciledToPumpId = primaryIdA, DsmName = "BIDIR", GrossSales = 1000m, CreatedAt = DateTime.Now.AddMinutes(-5), UpdatedAt = DateTime.Now.AddMinutes(-5) });
            await ctxA.SaveChangesAsync();
        }

        var engineA = spA.GetRequiredService<SyncEngine>();
        var engineB = spB.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engineA, settingsA, false);
        Assert.Null(engineA.LastPushErrorMessage);

        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        // PC-B edits the slave (increasing GrossSales to 1250), pushes, and PC-A pulls -> ZERO 22P02 / 23503!
        using (var ctxB = new FuelProDbContext(optB))
        {
            var slB = await ctxB.DsmEntries.SingleAsync(e => e.ReconciledToPumpId != null);
            slB.GrossSales = 1250m;
            slB.UpdatedAt = DateTime.Now;
            await ctxB.SaveChangesAsync();
        }

        await InvokePerformPushAsync(engineB, settingsB, false);
        Assert.Null(engineB.LastPushErrorMessage);
        await InvokePerformPullAsync(engineA, settingsA, forcePull: false);

        using (var verifyA = new FuelProDbContext(optA))
        {
            var slA = await verifyA.DsmEntries.SingleAsync(e => e.ReconciledToPumpId != null);
            Assert.Equal(primaryIdA, slA.ReconciledToPumpId);
            Assert.Equal(1250m, slA.GrossSales);
        }

        // Now seed an unresolved legacy integer-only slave (ReconciledToPumpGuid == null, ReconciledToPumpId == 759, unknown DsmName)
        var shiftGuid = server.SnapshotTable("Shifts").Single()["SyncGuid"]!.ToString();
        var legacyUnresolvedGuid = Guid.NewGuid().ToString();
        server.SeedOrMergeRow("DsmEntries", new JObject
        {
            ["SyncGuid"] = legacyUnresolvedGuid,
            ["ShiftId"] = shiftGuid,
            ["DsmName"] = "UNKNOWN-OLD-DSM",
            ["PumpId"] = 7,
            ["ReconciledToPumpId"] = 759,
            ["ReconciledToPumpGuid"] = null,
            ["GrossSales"] = 999m,
            ["station_id"] = "MITALI",
            ["machine_id"] = "OLD-BUILD",
            ["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture)
        });

        var cfgB = spB.GetRequiredService<SyncConfigService>();
        var beforeWatermark = (await cfgB.GetSettingsAsync()).TableLastPullTimes.GetValueOrDefault("DsmEntries");
        await InvokePerformPullAsync(engineB, await cfgB.GetSettingsAsync(), forcePull: false);
        var updatedSettingsB = await cfgB.GetSettingsAsync();

        // Watermark MUST advance even though integer-only slave deferred; unresolved slave MUST NOT become a primary (null)!
        Assert.True(updatedSettingsB.TableLastPullTimes.TryGetValue("DsmEntries", out var newWatermark));
        Assert.True(newWatermark > beforeWatermark);
        Assert.Contains(legacyUnresolvedGuid, updatedSettingsB.DeferredPullGuidsByTable["DsmEntries"]);

        using (var verifyB = new FuelProDbContext(optB))
        {
            Assert.DoesNotContain(verifyB.DsmEntries, e => e.DsmName == "UNKNOWN-OLD-DSM");
            Assert.Equal(primaryIdA, (await verifyB.DsmEntries.SingleAsync(e => e.ReconciledToPumpId != null)).ReconciledToPumpId);
        }
    }

    [Fact]
    public async Task OneTimePostUpgradeRepair_AndManualTrigger_CurrentStationOnly_PrimariesFirst_SkipsSelfRefMissingAndAmbiguous()
    {
        var server = new StrictAdditiveSupabaseServer();
        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("UPGRADED-PC", stationId: "MITALI");
        using var sp = BuildSyncServices(server, conn, settings);

        int validPrimaryId;
        int validSlaveId;
        using (var ctx = new FuelProDbContext(opt))
        {
            var sh = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            var validPrimary = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "VALID", GrossSales = 3000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var foreignPrimary = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 2, DsmName = "FOREIGN", GrossSales = 100m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var ambigPrimary = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 3, DsmName = "AMBIG", GrossSales = 200m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.AddRange(validPrimary, foreignPrimary, ambigPrimary);
            await ctx.SaveChangesAsync();
            validPrimaryId = validPrimary.DsmEntryId;

            var validSlave = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 4, ReconciledToPumpId = validPrimaryId, DsmName = "VALID", GrossSales = 1200m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var selfRefSlave = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 5, DsmName = "SELF", GrossSales = 10m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var missingPrimarySlave = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 6, ReconciledToPumpId = 99999, DsmName = "MISSING", GrossSales = 20m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var ambigSlave = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 7, ReconciledToPumpId = ambigPrimary.DsmEntryId, DsmName = "AMBIG", GrossSales = 30m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            var foreignSlave = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 8, ReconciledToPumpId = foreignPrimary.DsmEntryId, DsmName = "FOREIGN", GrossSales = 40m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };

            ctx.DsmEntries.AddRange(validSlave, selfRefSlave, missingPrimarySlave, ambigSlave, foreignSlave);
            await ctx.SaveChangesAsync();
            validSlaveId = validSlave.DsmEntryId;

            selfRefSlave.ReconciledToPumpId = selfRefSlave.DsmEntryId;
            await ctx.SaveChangesAsync();

            // Foreign station ownership & ambiguous primary mappings
            ctx.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "DsmEntries", LocalId = foreignPrimary.DsmEntryId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "OTHER-STATION" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = foreignSlave.DsmEntryId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "OTHER-STATION" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = ambigPrimary.DsmEntryId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "MITALI" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = ambigPrimary.DsmEntryId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "MITALI" });
            await ctx.SaveChangesAsync();

            // Mark all SyncChangeLogs already synced (simulates existing upgraded local DB)
            await ctx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        var runCycleMethod = typeof(SyncEngine).GetMethod("RunSyncCycleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Trigger first sync cycle after upgrade -> one-time repair runs once, pushes valid primary then valid slave, skips 4 bad/foreign rows
        await (Task)runCycleMethod.Invoke(engine, new object[] { false, true })!;

        using (var verify = new FuelProDbContext(opt))
        {
            var meta = await verify.AppMeta.FirstOrDefaultAsync(m => m.Key == "Sync.ReconciledToPumpGuidRepairDone:MITALI");
            Assert.NotNull(meta);
            Assert.Equal("true", meta!.Value);
        }

        var dsmCloud = server.SnapshotTable("DsmEntries");
        Assert.Equal(2, dsmCloud.Count); // Only validPrimary and validSlave
        var cloudPri = dsmCloud.Single(r => r["DsmName"]!.ToString() == "VALID" && r["ReconciledToPumpGuid"]?.Type == JTokenType.Null);
        var cloudSl = dsmCloud.Single(r => r["DsmName"]!.ToString() == "VALID" && r["ReconciledToPumpGuid"]?.Type != JTokenType.Null);
        Assert.Equal(cloudPri["SyncGuid"]!.ToString(), cloudSl["ReconciledToPumpGuid"]!.ToString());
        Assert.Equal(validPrimaryId, cloudSl["ReconciledToPumpId"]!.Value<int>());

        int postsAfterFirstSync = server.DsmEntriesPostCount;
        await (Task)runCycleMethod.Invoke(engine, new object[] { false, true })!;
        Assert.Equal(postsAfterFirstSync, server.DsmEntriesPostCount); // Flag prevents repeat auto-repair

        // Manual "Repair Connected Slaves" button forces re-run cleanly
        var (ok, repairedCount, skippedCount, _) = await engine.RepairConnectedSlavesAsync(forceRun: true);
        Assert.True(ok);
        Assert.Equal(1, repairedCount);
        Assert.Equal(4, skippedCount);
        Assert.True(server.DsmEntriesPostCount > postsAfterFirstSync);
        Assert.True(validSlaveId > 0);
    }

    [Fact]
    public async Task MissingReconciledToPumpGuidColumn_42703_FailsClearly_WithNoEndlessRetry()
    {
        var server = new StrictAdditiveSupabaseServer { FailWith42703OnReconciledToPumpGuid = true };
        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("BOOK-PC");
        using var sp = BuildSyncServices(server, conn, settings);

        using (var ctx = new FuelProDbContext(opt))
        {
            var sh = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            var p = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "SCHEMA42703", GrossSales = 1000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(p);
            await ctx.SaveChangesAsync();

            ctx.DsmEntries.Add(new DsmEntry { ShiftId = sh.ShiftId, PumpId = 2, ReconciledToPumpId = p.DsmEntryId, DsmName = "SCHEMA42703", GrossSales = 500m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now });
            await ctx.SaveChangesAsync();

            // Pre-mark repair done so only PerformPushAsync runs
            ctx.AppMeta.Add(new AppMeta { Key = "Sync.ReconciledToPumpGuidRepairDone:MITALI", Value = "true" });
            await ctx.SaveChangesAsync();
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engine, settings, ignoreBackoff: false);

        Assert.Contains("ReconciledToPumpGuid", engine.LastPushErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("migration required", engine.LastPushErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, server.DsmEntriesPostCount); // Must NOT strip & retry internally

        // Second background push immediately skips DsmEntries with clear error and 0 extra POSTs (no endless retry)
        await InvokePerformPushAsync(engine, settings, ignoreBackoff: false);
        Assert.Equal(1, server.DsmEntriesPostCount);
        Assert.Contains("ReconciledToPumpGuid", engine.LastPushErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }
}
