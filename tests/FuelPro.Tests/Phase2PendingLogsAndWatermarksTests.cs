using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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

public class Phase2PendingLogsAndWatermarksTests : IDisposable
{
    private readonly List<SqliteConnection> _openConnections = new();

    public Phase2PendingLogsAndWatermarksTests()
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

    private sealed class MockPhase2Server
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public List<string> RecordedGetQueries { get; } = new();
        public List<(string Table, List<JObject> Rows)> RecordedUpserts { get; } = new();
        public HashSet<string> Force409Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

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
                            existing[prop.Name] = prop.Value.DeepClone();
                        if (existing["updated_at"] == null || string.IsNullOrWhiteSpace(existing["updated_at"]?.ToString()))
                            existing["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                        return;
                    }
                }
                var clone = (JObject)row.DeepClone();
                if (clone["updated_at"] == null || string.IsNullOrWhiteSpace(clone["updated_at"]?.ToString()))
                    clone["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                rows.Add(clone);
            }
        }

        public List<JObject> GetRows(string tableName)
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
            var path = request.RequestUri?.AbsolutePath.TrimStart('/') ?? string.Empty;
            var tableName = path.Split('/').LastOrDefault() ?? string.Empty;
            var query = request.RequestUri?.Query ?? string.Empty;

            if (request.Method == HttpMethod.Post)
            {
                if (Force409Tables.Contains(tableName))
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("{\"code\":\"23505\",\"message\":\"duplicate key value violates unique constraint\"}", Encoding.UTF8, "application/json")
                    };
                }

                var incoming = string.IsNullOrWhiteSpace(body) ? new List<JObject>() : JArray.Parse(body).OfType<JObject>().ToList();
                lock (_gate)
                {
                    RecordedUpserts.Add((tableName, incoming.Select(r => (JObject)r.DeepClone()).ToList()));
                    foreach (var item in incoming)
                        SeedOrMergeRow(tableName, item);
                }
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(body ?? "[]", Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Get)
            {
                lock (_gate) { RecordedGetQueries.Add($"{tableName}{query}"); }
                List<JObject> snapshot;
                lock (_gate)
                {
                    snapshot = _tables.TryGetValue(tableName, out var rows)
                        ? rows.Select(r => (JObject)r.DeepClone()).ToList()
                        : new List<JObject>();
                }

                var qParams = ParseQuery(query);
                foreach (var (key, val) in qParams)
                {
                    if (string.Equals(key, "station_id", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => string.Equals(r["station_id"]?.ToString(), Uri.UnescapeDataString(val.Substring(3)), StringComparison.OrdinalIgnoreCase)).ToList();
                    else if (string.Equals(key, "SyncGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => string.Equals(r["SyncGuid"]?.ToString(), Uri.UnescapeDataString(val.Substring(3)), StringComparison.OrdinalIgnoreCase)).ToList();
                    else if (string.Equals(key, "TableName", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => string.Equals(r["TableName"]?.ToString(), Uri.UnescapeDataString(val.Substring(3)), StringComparison.OrdinalIgnoreCase)).ToList();
                    else if (string.Equals(key, "Operation", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => string.Equals(r["Operation"]?.ToString(), Uri.UnescapeDataString(val.Substring(3)), StringComparison.OrdinalIgnoreCase)).ToList();
                    else if (string.Equals(key, "PumpId", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => r["PumpId"]?.ToString() == val.Substring(3)).ToList();
                    else if (string.Equals(key, "NozzleNumber", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => r["NozzleNumber"]?.ToString() == val.Substring(3)).ToList();
                    else if (string.Equals(key, "DsmEntryId", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => string.Equals(r["DsmEntryId"]?.ToString(), Uri.UnescapeDataString(val.Substring(3)), StringComparison.OrdinalIgnoreCase)).ToList();
                    else if (string.Equals(key, "CashType", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => string.Equals(r["CashType"]?.ToString(), Uri.UnescapeDataString(val.Substring(3)), StringComparison.OrdinalIgnoreCase)).ToList();
                    else if (string.Equals(key, "Username", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                        snapshot = snapshot.Where(r => string.Equals(r["Username"]?.ToString(), Uri.UnescapeDataString(val.Substring(3)), StringComparison.OrdinalIgnoreCase)).ToList();
                    else if (string.Equals(key, "RecordGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("in.(") && val.EndsWith(")"))
                    {
                        var set = new HashSet<string>(val.Substring(4, val.Length - 5).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => Uri.UnescapeDataString(s.Trim().Trim('"'))), StringComparer.OrdinalIgnoreCase);
                        snapshot = snapshot.Where(r => set.Contains(r["RecordGuid"]?.ToString() ?? string.Empty)).ToList();
                    }
                    else if (string.Equals(key, "SyncGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("in.(") && val.EndsWith(")"))
                    {
                        var set = new HashSet<string>(val.Substring(4, val.Length - 5).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => Uri.UnescapeDataString(s.Trim().Trim('"'))), StringComparer.OrdinalIgnoreCase);
                        snapshot = snapshot.Where(r => set.Contains(r["SyncGuid"]?.ToString() ?? string.Empty)).ToList();
                    }
                    else if (string.Equals(key, "updated_at", StringComparison.OrdinalIgnoreCase) && val.StartsWith("gt."))
                    {
                        var gtDt = ParseUtc(Uri.UnescapeDataString(val.Substring(3)));
                        snapshot = snapshot.Where(r => ParseUtc(r["updated_at"]?.ToString()) > gtDt).ToList();
                    }
                }

                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(new JArray(snapshot).ToString(), Encoding.UTF8, "application/json")
                };
                resp.Headers.Date = DateTimeOffset.UtcNow;
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
        }

        private static List<(string Key, string Value)> ParseQuery(string query)
        {
            var result = new List<(string, string)>();
            if (string.IsNullOrWhiteSpace(query)) return result;
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = part.IndexOf('=');
                if (idx > 0) result.Add((Uri.UnescapeDataString(part.Substring(0, idx)), part.Substring(idx + 1)));
            }
            return result;
        }

        private static DateTime ParseUtc(string? val) =>
            DateTime.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? dt : DateTime.MinValue;

        private sealed class Handler : HttpMessageHandler
        {
            private readonly MockPhase2Server _server;
            public Handler(MockPhase2Server server) => _server = server;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(ct) : null;
                return _server.Handle(request, body);
            }
        }
    }

    private static SyncSettings CreateSettings(string machineId = "BOOK-PC", string stationId = "MITALI", DateTime? lastPull = null) => new()
    {
        SyncEnabled = true,
        MultiComputerEnabled = false,
        ComputerRole = "Primary",
        InstallationId = Guid.NewGuid().ToString("N"),
        SupabaseUrl = "https://mock.supabase.co",
        SupabaseApiKey = "mock-key",
        StationId = stationId,
        MachineId = machineId,
        LastPullTime = lastPull ?? DateTime.MinValue,
        LastSyncTime = lastPull ?? DateTime.MinValue
    };

    private static ServiceProvider BuildServices(MockPhase2Server server, SqliteConnection conn, SyncSettings settings)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<AuthService>();
        services.AddSingleton<SyncConfigService>();
        var client = new SupabaseHttpClient(new HttpClient(server.CreateHandler()));
        client.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
        services.AddSingleton(client);
        services.AddSingleton<SyncEngine>();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(settings).GetAwaiter().GetResult();
        return sp;
    }

    private static async Task InvokePerformPushAsync(SyncEngine engine, SyncSettings settings)
    {
        var m = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(SyncSettings), typeof(bool) });
        await (Task)m!.Invoke(engine, new object[] { settings, true })!;
    }

    private static async Task InvokePerformPullAsync(SyncEngine engine, SyncSettings settings, bool forcePull = false)
    {
        var m = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(SyncSettings), typeof(bool) });
        await (Task)m!.Invoke(engine, new object[] { settings, forcePull })!;
    }

    [Fact]
    public async Task FixD_DryRunFirstAndApplyWithBackup_ReconcilesAllStatesAndSupportsKeepRemoteAndKeepLocal()
    {
        var server = new MockPhase2Server();
        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings();
        using var sp = BuildServices(server, conn, settings);

        var credIdenticalGuid = Guid.NewGuid().ToString();
        var credDiffersGuid = Guid.NewGuid().ToString();
        var credDeletedRemotelyGuid = Guid.NewGuid().ToString();
        var credPendingDeleteGuid = Guid.NewGuid().ToString();

        // Seed Supabase:
        server.SeedOrMergeRow("Creditors", new JObject { ["SyncGuid"] = credIdenticalGuid, ["station_id"] = "MITALI", ["Name"] = "IDENTICAL CO", ["Phone"] = "9999", ["IsActive"] = true });
        server.SeedOrMergeRow("Creditors", new JObject { ["SyncGuid"] = credDiffersGuid, ["station_id"] = "MITALI", ["Name"] = "DIFFERS CO", ["Phone"] = "8888", ["IsActive"] = true });
        server.SeedOrMergeRow("Creditors", new JObject { ["SyncGuid"] = credPendingDeleteGuid, ["station_id"] = "MITALI", ["Name"] = "STILL REMOTE CO", ["Phone"] = "7777", ["IsActive"] = true });
        server.SeedOrMergeRow("SyncChangeLogs", new JObject
        {
            ["SyncGuid"] = Guid.NewGuid().ToString(),
            ["station_id"] = "MITALI",
            ["TableName"] = "Creditors",
            ["Operation"] = "DELETE",
            ["RecordGuid"] = credDeletedRemotelyGuid,
            ["Timestamp"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture)
        });

        int identicalId, differsId, tombstoneLocalId;
        int diffLogId;
        using (var ctx = new FuelProDbContext(opt))
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var c1 = new Creditor { Name = "IDENTICAL CO", Phone = "9999", IsActive = true };
                var c2 = new Creditor { Name = "DIFFERS CO", Phone = "1111", IsActive = true }; // Phone differs locally!
                var c3 = new Creditor { Name = "TOMBSTONED CO", Phone = "2222", IsActive = true };
                ctx.Creditors.AddRange(c1, c2, c3);
                await ctx.SaveChangesAsync();
                identicalId = c1.CreditorId; differsId = c2.CreditorId; tombstoneLocalId = c3.CreditorId;

                ctx.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Creditors", LocalId = identicalId, RemoteGuid = credIdenticalGuid, StationId = "MITALI" },
                    new SyncIdMapping { TableName = "Creditors", LocalId = differsId, RemoteGuid = credDiffersGuid, StationId = "MITALI" },
                    new SyncIdMapping { TableName = "Creditors", LocalId = tombstoneLocalId, RemoteGuid = credDeletedRemotelyGuid, StationId = "MITALI" }
                );

                var lIdent = new SyncChangeLog { TableName = "Creditors", RecordId = identicalId, Operation = "UPDATE", RecordGuid = credIdenticalGuid, StationId = "MITALI", IsSynced = false };
                var lDiff = new SyncChangeLog { TableName = "Creditors", RecordId = differsId, Operation = "UPDATE", RecordGuid = credDiffersGuid, StationId = "MITALI", IsSynced = false };
                var lTomb = new SyncChangeLog { TableName = "Creditors", RecordId = tombstoneLocalId, Operation = "UPDATE", RecordGuid = credDeletedRemotelyGuid, StationId = "MITALI", IsSynced = false };
                var lDelKeep = new SyncChangeLog { TableName = "Creditors", RecordId = 9991, Operation = "DELETE", RecordGuid = credPendingDeleteGuid, StationId = "MITALI", IsSynced = false };
                var lMissBoth = new SyncChangeLog { TableName = "Creditors", RecordId = 9992, Operation = "UPDATE", RecordGuid = Guid.NewGuid().ToString(), StationId = "MITALI", IsSynced = false };
                ctx.SyncChangeLogs.AddRange(lIdent, lDiff, lTomb, lDelKeep, lMissBoth);
                await ctx.SaveChangesAsync();
                diffLogId = lDiff.Id;
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        var engine = sp.GetRequiredService<SyncEngine>();

        // 1. DRY-RUN MUST NOT modify ANY table or create backup!
        var dryReport = await engine.ReconcileStalePendingLogsAsync(dryRun: true);
        Assert.True(dryReport.IsDryRun);
        Assert.Null(dryReport.BackupTableName);
        Assert.Equal(5, dryReport.TotalPendingExamined);
        Assert.Equal(1, dryReport.ClearedCount);
        Assert.Equal(1, dryReport.NeedsReviewCount);
        Assert.Equal(1, dryReport.RemoteTombstoneCount);
        Assert.Equal(1, dryReport.KeptDeletePushCount);
        Assert.Equal(1, dryReport.MissingBothSidesCount);

        using (var ctx = new FuelProDbContext(opt))
        {
            Assert.Equal(5, await ctx.SyncChangeLogs.CountAsync(l => !l.IsSynced && !l.NeedsReview));
            Assert.Equal(0, await ctx.AuditLogs.CountAsync());
        }

        // 2. APPLY MODE creates SyncChangeLogs_Backup_* and applies all transitions cleanly
        var applyReport = await engine.ReconcileStalePendingLogsAsync(dryRun: false);
        Assert.False(applyReport.IsDryRun);
        Assert.StartsWith("SyncChangeLogs_Backup_", applyReport.BackupTableName);

        using (var ctx = new FuelProDbContext(opt))
        {
            // Pending DELETE (credPendingDeleteGuid) MUST remain pending!
            var remainingAutoPending = await ctx.SyncChangeLogs.Where(l => !l.IsSynced && !l.NeedsReview).ToListAsync();
            Assert.Single(remainingAutoPending);
            Assert.Equal("DELETE", remainingAutoPending[0].Operation);

            // Differing row MUST be flagged NeedsReview!
            var reviewLog = await ctx.SyncChangeLogs.SingleAsync(l => l.Id == diffLogId);
            Assert.True(reviewLog.NeedsReview);
            Assert.Contains("Phone", reviewLog.ReviewReason);

            // Tombstoned local entity removed & AuditLogs written for cleared logs
            Assert.Null(await ctx.Creditors.FindAsync(tombstoneLocalId));
            Assert.True(await ctx.AuditLogs.CountAsync() >= 3);
        }

        // 3. Resolve NeedsReview with KeepRemote -> Phone updates to 8888 and log clears!
        var (keepRemOk, _) = await engine.ResolveReviewLogKeepRemoteAsync(diffLogId);
        Assert.True(keepRemOk);
        using (var ctx = new FuelProDbContext(opt))
        {
            Assert.Equal("8888", (await ctx.Creditors.FindAsync(differsId))!.Phone);
            var resolved = await ctx.SyncChangeLogs.SingleAsync(l => l.Id == diffLogId);
            Assert.True(resolved.IsSynced);
            Assert.False(resolved.NeedsReview);
        }
    }

    [Fact]
    public async Task FixD_HistoricalRequeueSkipsUsers_And409FlagsUsersAndDifferingCashAndAdoptsIdenticalPumpMapping()
    {
        var server = new MockPhase2Server();
        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings();
        using var sp = BuildServices(server, conn, settings);

        int shiftId, dsmId, cashId, pmDiffId, pmSameId;
        var pmSameGuid = Guid.NewGuid().ToString();
        var pmDiffGuid = Guid.NewGuid().ToString();
        var dsmGuid = Guid.NewGuid().ToString();
        var cashRemoteGuid = Guid.NewGuid().ToString();

        server.SeedOrMergeRow("PumpMappings", new JObject
        {
            ["SyncGuid"] = pmSameGuid, ["station_id"] = "MITALI", ["PumpId"] = 1, ["NozzleNumber"] = 1, ["FuelType"] = "HSD", ["TankName"] = "HSD-1", ["IsActive"] = true
        });
        server.SeedOrMergeRow("PumpMappings", new JObject
        {
            ["SyncGuid"] = pmDiffGuid, ["station_id"] = "MITALI", ["PumpId"] = 2, ["NozzleNumber"] = 4, ["FuelType"] = "PETROL", ["TankName"] = "MS-1", ["IsActive"] = true
        });
        server.SeedOrMergeRow("DsmEntries", new JObject { ["SyncGuid"] = dsmGuid, ["station_id"] = "MITALI", ["DsmName"] = "RAVI" });
        server.SeedOrMergeRow("CashDenominations", new JObject
        {
            ["SyncGuid"] = cashRemoteGuid, ["station_id"] = "MITALI", ["DsmEntryId"] = dsmGuid, ["CashType"] = "Cash1", ["TotalAmount"] = 5000.0
        });

        using (var ctx = new FuelProDbContext(opt))
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                ctx.Users.Add(new User { Username = "admin", PinHash = "hash", Role = "Admin", IsActive = true });
                var sh = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A", CreatedAt = DateTime.Now };
                ctx.Shifts.Add(sh);
                await ctx.SaveChangesAsync();
                shiftId = sh.ShiftId;

                var dsm = new DsmEntry { ShiftId = shiftId, PumpId = 1, DsmName = "RAVI", GrossSales = 5000m };
                ctx.DsmEntries.Add(dsm);
                await ctx.SaveChangesAsync();
                dsmId = dsm.DsmEntryId;

                var cash = new CashDenomination { DsmEntryId = dsmId, CashType = "Cash1", TotalAmount = 4200.0 }; // differs from remote 5000
                var pmSame = new PumpMapping { PumpId = 1, NozzleNumber = 1, FuelType = "HSD", TankName = "HSD-1", IsActive = true };
                var pmDiff = new PumpMapping { PumpId = 2, NozzleNumber = 4, FuelType = "MS-1", TankName = "MS-1", IsActive = true }; // differs!
                ctx.CashDenominations.Add(cash);
                ctx.PumpMappings.AddRange(pmSame, pmDiff);
                await ctx.SaveChangesAsync();
                cashId = cash.CashDenomId; pmSameId = pmSame.PumpMappingId; pmDiffId = pmDiff.PumpMappingId;

                ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = dsmId, RemoteGuid = dsmGuid, StationId = "MITALI" });
                await ctx.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        await engine.QueueAllHistoricalRecordsForStationAsync("MITALI");

        using (var ctx = new FuelProDbContext(opt))
        {
            // Users MUST NOT be queued by QueueAllHistoricalRecordsForStationAsync!
            Assert.False(await ctx.SyncChangeLogs.AnyAsync(l => l.TableName == "Users"));
        }

        // Simulate 409 on PumpMappings & CashDenominations during Push
        server.Force409Tables.Add("PumpMappings");
        server.Force409Tables.Add("CashDenominations");
        await InvokePerformPushAsync(engine, settings);

        using (var ctx = new FuelProDbContext(opt))
        {
            // Identical PumpMapping adopted canonical GUID & cleared; differing PumpMapping + differing CashDenomination -> NeedsReview!
            var adoptedMap = await ctx.SyncIdMappings.FirstOrDefaultAsync(m => m.TableName == "PumpMappings" && m.LocalId == pmSameId);
            Assert.NotNull(adoptedMap);
            Assert.Equal(pmSameGuid, adoptedMap!.RemoteGuid);

            Assert.True(await ctx.SyncChangeLogs.AnyAsync(l => l.TableName == "PumpMappings" && l.RecordId == pmDiffId && l.NeedsReview));
            Assert.True(await ctx.SyncChangeLogs.AnyAsync(l => l.TableName == "CashDenominations" && l.RecordId == cashId && l.NeedsReview));
        }

        // Now resolve CashDenominations via KeepLocal (clears NeedsReview & adopts remote natural SyncGuid)
        server.Force409Tables.Remove("CashDenominations");
        int cashLogId;
        using (var ctx = new FuelProDbContext(opt))
        {
            cashLogId = (await ctx.SyncChangeLogs.FirstAsync(l => l.TableName == "CashDenominations" && l.RecordId == cashId && l.NeedsReview)).Id;
        }
        var (keepLocOk, _) = await engine.ResolveReviewLogKeepLocalAsync(cashLogId);
        Assert.True(keepLocOk);
        var remoteCash = server.GetRows("CashDenominations").Single();
        Assert.Equal(4200.0, Convert.ToDouble(remoteCash["TotalAmount"]));
    }

    [Fact]
    public async Task FixE_AdvancesSyncChangeLogsAndZeroRowCheckpoints_AndPersistsDeferredGuidsAcrossRestart()
    {
        var server = new MockPhase2Server();
        var (conn, opt) = CreateInMemoryDb();
        var t0 = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);
        var settings = CreateSettings(lastPull: t0);
        using var sp = BuildServices(server, conn, settings);

        var entryGuid = Guid.NewGuid().ToString();
        server.SeedOrMergeRow("Shifts", new JObject
        {
            ["SyncGuid"] = DeterministicGuid.CreateCanonicalShiftGuid("MITALI", new DateTime(2026, 12, 1), "A"),
            ["station_id"] = "MITALI",
            ["ShiftDate"] = "2026-12-01",
            ["ShiftType"] = "A"
        });
        server.SeedOrMergeRow("DsmEntries", new JObject
        {
            ["SyncGuid"] = entryGuid,
            ["station_id"] = "MITALI",
            ["ShiftId"] = DeterministicGuid.CreateCanonicalShiftGuid("MITALI", new DateTime(2026, 12, 1), "A"),
            ["PumpId"] = 1,
            ["DsmName"] = "AJAY",
            ["GrossSales"] = 9999.0
        });

        // Create local pending edit on DsmEntries so remote DsmEntries conflicts & defers without failing the table fetch
        using (var ctx = new FuelProDbContext(opt))
        {
            var sh = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();
            var dsm = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "AJAY", GrossSales = 5000m };
            ctx.DsmEntries.Add(dsm);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = dsm.DsmEntryId, RemoteGuid = entryGuid, StationId = "MITALI" });
            await ctx.SaveChangesAsync();
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engine, settings, forcePull: false);

        // Simulate app restart by reading a brand-new SyncConfigService against same SQLite connection
        var cfg2 = sp.GetRequiredService<SyncConfigService>();
        var persisted = await cfg2.GetSettingsAsync();

        // Global LastPullTime MUST advance (> t0), SyncChangeLogs & 0-row TestingEntries MUST have checkpoints > t0,
        // and deferred DsmEntries SyncGuid MUST persist in DB!
        Assert.True(persisted.LastPullTime > t0);
        Assert.True(persisted.TableLastPullTimes.TryGetValue("SyncChangeLogs", out var sclPull) && sclPull > t0);
        Assert.True(persisted.TableLastPullTimes.TryGetValue("TestingEntries", out var emptyTblPull) && emptyTblPull > t0);
        Assert.Contains(entryGuid, persisted.GetDeferredPullGuids("DsmEntries"));

        // Second pull MUST query TestingEntries incrementally (> MinValue), NOT reset to 0001-01-01!
        server.RecordedGetQueries.Clear();
        await InvokePerformPullAsync(engine, persisted, forcePull: false);
        var testingQuery = server.RecordedGetQueries.FirstOrDefault(q => q.StartsWith("TestingEntries?", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(testingQuery);
        Assert.DoesNotContain("updated_at=gt.0001-", testingQuery!);
    }
}
