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

public class Phase1DataCorrectnessTests : IDisposable
{
    private readonly List<SqliteConnection> _openConnections = new();

    public Phase1DataCorrectnessTests()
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

    private sealed class MockPhase1SupabaseServer
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public List<(string Table, List<JObject> Rows)> RecordedUpserts { get; } = new();
        public List<JObject> RecordedSyncChangeLogs { get; } = new();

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

        public List<JObject> GetRows(string tableName)
        {
            lock (_gate)
            {
                return _tables.TryGetValue(tableName, out var rows)
                    ? rows.Select(r => (JObject)r.DeepClone()).ToList()
                    : new List<JObject>();
            }
        }

        public void DeleteRemoteRowByGuid(string tableName, string syncGuid, string stationId, string machineId, DateTime? deleteUtc = null)
        {
            var delIso = (deleteUtc ?? DateTime.UtcNow).ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
            lock (_gate)
            {
                if (_tables.TryGetValue(tableName, out var rows))
                {
                    rows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), syncGuid, StringComparison.OrdinalIgnoreCase));
                }

                var log = new JObject
                {
                    ["SyncGuid"] = Guid.NewGuid().ToString(),
                    ["station_id"] = stationId,
                    ["machine_id"] = machineId,
                    ["TableName"] = tableName,
                    ["Operation"] = "DELETE",
                    ["RecordGuid"] = syncGuid,
                    ["Timestamp"] = delIso,
                    ["CreatedAt"] = delIso,
                    ["updated_at"] = delIso
                };
                SeedOrMergeRow("SyncChangeLogs", log);
                RecordedSyncChangeLogs.Add((JObject)log.DeepClone());
            }
        }

        private HttpResponseMessage Handle(HttpRequestMessage request, string? body)
        {
            var path = request.RequestUri?.AbsolutePath.TrimStart('/') ?? string.Empty;
            var tableName = path.Split('/').LastOrDefault() ?? string.Empty;
            var query = request.RequestUri?.Query ?? string.Empty;

            if (request.Method == HttpMethod.Post && string.Equals(tableName, "SyncChangeLogs", StringComparison.OrdinalIgnoreCase))
            {
                var incoming = string.IsNullOrWhiteSpace(body)
                    ? new List<JObject>()
                    : JArray.Parse(body).OfType<JObject>().ToList();
                lock (_gate)
                {
                    foreach (var log in incoming)
                    {
                        if (string.Equals(log["Operation"]?.ToString(), "DELETE", StringComparison.OrdinalIgnoreCase))
                        {
                            var tbl = log["TableName"]?.ToString();
                            var rg = log["RecordGuid"]?.ToString();
                            if (!string.IsNullOrEmpty(tbl) && !string.IsNullOrEmpty(rg) && _tables.TryGetValue(tbl, out var tblRows))
                            {
                                tblRows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), rg, StringComparison.OrdinalIgnoreCase));
                            }
                        }
                        SeedOrMergeRow("SyncChangeLogs", log);
                        RecordedSyncChangeLogs.Add((JObject)log.DeepClone());
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(body ?? "[]", Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Post)
            {
                var incoming = string.IsNullOrWhiteSpace(body)
                    ? new List<JObject>()
                    : JArray.Parse(body).OfType<JObject>().ToList();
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
                    Content = new StringContent(body ?? "[]", Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Delete)
            {
                var queryParams = ParseQueryParameters(query);
                string? targetGuid = queryParams.FirstOrDefault(p => string.Equals(p.Key, "SyncGuid", StringComparison.OrdinalIgnoreCase)).Value;
                if (!string.IsNullOrEmpty(targetGuid) && targetGuid.StartsWith("eq."))
                {
                    var guidVal = Uri.UnescapeDataString(targetGuid.Substring(3));
                    lock (_gate)
                    {
                        if (_tables.TryGetValue(tableName, out var rows))
                        {
                            rows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), guidVal, StringComparison.OrdinalIgnoreCase));
                        }
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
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
                    else if (string.Equals(key, "TableName", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                    {
                        var expected = Uri.UnescapeDataString(val.Substring(3));
                        snapshot = snapshot.Where(r => string.Equals(r["TableName"]?.ToString(), expected, StringComparison.OrdinalIgnoreCase)).ToList();
                    }
                    else if (string.Equals(key, "Operation", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                    {
                        var expected = Uri.UnescapeDataString(val.Substring(3));
                        snapshot = snapshot.Where(r => string.Equals(r["Operation"]?.ToString(), expected, StringComparison.OrdinalIgnoreCase)).ToList();
                    }
                    else if (string.Equals(key, "SyncGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("eq."))
                    {
                        var expected = Uri.UnescapeDataString(val.Substring(3));
                        snapshot = snapshot.Where(r => string.Equals(r["SyncGuid"]?.ToString(), expected, StringComparison.OrdinalIgnoreCase)).ToList();
                    }
                    else if (string.Equals(key, "SyncGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("in.(") && val.EndsWith(")"))
                    {
                        var inner = val.Substring(4, val.Length - 5);
                        var set = new HashSet<string>(inner.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => Uri.UnescapeDataString(s.Trim().Trim('"'))), StringComparer.OrdinalIgnoreCase);
                        snapshot = snapshot.Where(r => set.Contains(r["SyncGuid"]?.ToString() ?? string.Empty)).ToList();
                    }
                    else if (string.Equals(key, "RecordGuid", StringComparison.OrdinalIgnoreCase) && val.StartsWith("in.(") && val.EndsWith(")"))
                    {
                        var inner = val.Substring(4, val.Length - 5);
                        var set = new HashSet<string>(inner.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => Uri.UnescapeDataString(s.Trim().Trim('"'))), StringComparer.OrdinalIgnoreCase);
                        snapshot = snapshot.Where(r => set.Contains(r["RecordGuid"]?.ToString() ?? string.Empty)).ToList();
                    }
                    else if (string.Equals(key, "Timestamp", StringComparison.OrdinalIgnoreCase) && val.StartsWith("gt."))
                    {
                        var gtDt = ParseUtc(Uri.UnescapeDataString(val.Substring(3)));
                        snapshot = snapshot.Where(r => ParseUtc(r["Timestamp"]?.ToString()) > gtDt).ToList();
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
            private readonly MockPhase1SupabaseServer _server;
            public Handler(MockPhase1SupabaseServer server) => _server = server;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                return _server.Handle(request, body);
            }
        }
    }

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

    private static ServiceProvider BuildServices(MockPhase1SupabaseServer server, SqliteConnection conn, SyncSettings initialSettings)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<AuthService>();
        services.AddScoped<IDuplicateDataInspectionService, DuplicateDataInspectionService>();
        services.AddScoped<DuplicateResolutionService>();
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
    public async Task FixF_20261207_CrossMachineRawLocalId802Mismatch_BlockedOnPullRepairAndPush_AndReportedReadOnly()
    {
        var server = new MockPhase1SupabaseServer();
        var (connBook, optBook) = CreateInMemoryDb();
        var settingsBook = CreateSettings("BOOK-PC");
        using var spBook = BuildServices(server, connBook, settingsBook);

        string shiftGuid = DeterministicGuid.CreateCanonicalShiftGuid("MITALI", new DateTime(2026, 12, 7), "A");
        string karanPrimaryGuid = "a914816e-0000-0000-0000-000000000802";

        server.SeedOrMergeRow("Shifts", new JObject
        {
            ["SyncGuid"] = shiftGuid,
            ["station_id"] = "MITALI",
            ["machine_id"] = "BOOK-PC",
            ["ShiftDate"] = "2026-12-07",
            ["ShiftType"] = "A",
            ["IsCompleted"] = false,
            ["CreatedAt"] = "2026-12-07T06:00:00Z"
        });

        // BOOK owns local DsmEntryId=802 for KARAN KAMBLE Pump 5 primary
        using (var ctx = new FuelProDbContext(optBook))
        {
            var sh = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = new DateTime(2026, 12, 7, 6, 0, 0) };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            var karan = new DsmEntry
            {
                DsmEntryId = 802,
                ShiftId = sh.ShiftId,
                PumpId = 5,
                DsmName = "KARAN KAMBLE",
                GrossSales = 50000m,
                TotalCollection = 50000m,
                CreatedAt = new DateTime(2026, 12, 7, 14, 0, 0),
                UpdatedAt = new DateTime(2026, 12, 7, 14, 0, 0)
            };
            ctx.DsmEntries.Add(karan);
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "Shifts", LocalId = sh.ShiftId, RemoteGuid = shiftGuid, StationId = "MITALI" });
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = 802, RemoteGuid = karanPrimaryGuid, StationId = "MITALI" });
            await ctx.SaveChangesAsync();

            // Clear auto change logs on BOOK so we isolate pull behavior cleanly
            var logs = await ctx.SyncChangeLogs.ToListAsync();
            foreach (var l in logs) { l.IsSynced = true; l.SyncedAt = DateTime.Now; }
            await ctx.SaveChangesAsync();
        }

        // Legacy DESKTOP pushed SUVARNA SHELKE slave with integer-only ReconciledToPumpId=802 and NO ReconciledToPumpGuid
        string suvarnaSlaveGuid = "bf105c02-0000-0000-0000-000000000803";
        server.SeedOrMergeRow("DsmEntries", new JObject
        {
            ["SyncGuid"] = suvarnaSlaveGuid,
            ["station_id"] = "MITALI",
            ["machine_id"] = "DESKTOP-PC",
            ["ShiftId"] = shiftGuid,
            ["PumpId"] = 2,
            ["DsmName"] = "SUVARNA SHELKE",
            ["ReconciledToPumpId"] = 802,
            ["ReconciledToPumpGuid"] = JValue.CreateNull(),
            ["GrossSales"] = 100946.47,
            ["TotalCollection"] = 0,
            ["CreatedAt"] = "2026-12-07T14:15:00Z",
            ["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture)
        });

        // Also seed a corrupted remote slave pointing by ReconciledToPumpGuid directly to KARAN KAMBLE!
        string corruptedSlaveGuid = "5a002b28-0000-0000-0000-000000000900";
        server.SeedOrMergeRow("DsmEntries", new JObject
        {
            ["SyncGuid"] = corruptedSlaveGuid,
            ["station_id"] = "MITALI",
            ["machine_id"] = "DESKTOP-PC",
            ["ShiftId"] = shiftGuid,
            ["PumpId"] = 3,
            ["DsmName"] = "SUVARNA SHELKE",
            ["ReconciledToPumpId"] = 802,
            ["ReconciledToPumpGuid"] = karanPrimaryGuid,
            ["GrossSales"] = 12000.00,
            ["TotalCollection"] = 0,
            ["CreatedAt"] = "2026-12-07T14:20:00Z",
            ["updated_at"] = DateTime.UtcNow.AddSeconds(1).ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture)
        });

        var engineBook = spBook.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engineBook, settingsBook, forcePull: false);

        using (var ctx = new FuelProDbContext(optBook))
        {
            // Neither SUVARNA SHELKE row may attach to KARAN KAMBLE (#802) on BOOK
            var allEntries = await ctx.DsmEntries.ToListAsync();
            Assert.Single(allEntries);
            Assert.Equal("KARAN KAMBLE", allEntries[0].DsmName);
            Assert.DoesNotContain(allEntries, e => e.ReconciledToPumpId == 802);

            // TableLastPullTimes MUST still advance so deferred integer/mismatched slaves do not stall pull checkpoints
            var updatedSettings = await spBook.GetRequiredService<SyncConfigService>().GetSettingsAsync();
            Assert.True(updatedSettings.TableLastPullTimes.TryGetValue("DsmEntries", out var dsmPullCursor));
            Assert.True(dsmPullCursor > DateTime.MinValue);

            // Now simulate an already-corrupted local slave row (#803) pointing to #802 KARAN KAMBLE, plus duplicate (ShiftId, DsmName, PumpId)
            ctx.DsmEntries.Add(new DsmEntry
            {
                DsmEntryId = 803,
                ShiftId = allEntries[0].ShiftId,
                PumpId = 2,
                DsmName = "SUVARNA SHELKE",
                ReconciledToPumpId = 802,
                GrossSales = 100946.47m,
                CreatedAt = DateTime.Now
            });
            ctx.DsmEntries.Add(new DsmEntry
            {
                DsmEntryId = 804,
                ShiftId = allEntries[0].ShiftId,
                PumpId = 5,
                DsmName = "KARAN KAMBLE",
                GrossSales = 49000m,
                CreatedAt = DateTime.Now.AddMinutes(5)
            });
            await ctx.SaveChangesAsync();
        }

        // Verify Push & Repair block pushing #803 with ReconciledToPumpGuid = karanPrimaryGuid
        await InvokePerformPushAsync(engineBook, settingsBook, ignoreBackoff: true);
        var pushedSlaves = server.RecordedUpserts
            .Where(u => u.Table == "DsmEntries")
            .SelectMany(u => u.Rows)
            .Where(r => Convert.ToInt32(r["local_id"] ?? 0) == 803)
            .ToList();
        Assert.Empty(pushedSlaves);

        var (ok, pushedCount, skippedCount, _) = await engineBook.RepairConnectedSlavesAsync();
        Assert.True(ok);
        Assert.Equal(0, pushedCount);
        Assert.True(skippedCount >= 1);

        // Verify Read-Only Integrity Report catches BOTH the mismatched slave AND the differing-reading duplicate group without modifying data
        using var scope = spBook.CreateScope();
        var inspector = scope.ServiceProvider.GetRequiredService<IDuplicateDataInspectionService>();
        var mismatched = await inspector.FindMismatchedSlavePrimariesAsync();
        var dupGroups = await inspector.FindDuplicateShiftDsmGroupsAsync();

        Assert.Single(mismatched);
        Assert.Equal(803, mismatched[0].SlaveDsmEntryId);
        Assert.Equal("KARAN KAMBLE", mismatched[0].PrimaryDsmName);
        Assert.Contains("DsmName differs", mismatched[0].MismatchReason);

        Assert.Single(dupGroups);
        Assert.Equal("KARAN KAMBLE", dupGroups[0].DsmName);
        Assert.Equal(5, dupGroups[0].PumpId);
        Assert.Equal(2, dupGroups[0].EntryCount);
        Assert.True(dupGroups[0].ReadingsDiffer);

        using (var ctx = new FuelProDbContext(optBook))
        {
            Assert.Equal(3, await ctx.DsmEntries.CountAsync()); // Strictly read-only — zero auto-fixes
        }
    }

    [Fact]
    public async Task FixA_InPlaceChildReconciliation_PreservesIdsAndDistinctSameAmountRows_AndReusesCash3Guid()
    {
        var server = new MockPhase1SupabaseServer();
        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("DESK-1");
        using var sp = BuildServices(server, conn, settings);

        int entryId;
        int debit1Id, debit2Id, exp1Id, pdId, kpId, qrId;
        string debit1Guid = Guid.NewGuid().ToString();
        string debit2Guid = Guid.NewGuid().ToString();
        string exp1Guid = Guid.NewGuid().ToString();
        string pd1Guid = Guid.NewGuid().ToString();
        string kp1Guid = Guid.NewGuid().ToString();
        string qr1Guid = Guid.NewGuid().ToString();

        using (var ctx = new FuelProDbContext(opt))
        {
            var sh = new Shift { ShiftDate = new DateTime(2026, 12, 4), ShiftType = "B", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            var entry = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "RAHUL", GrossSales = 50000m, CreatedAt = DateTime.Now };
            ctx.DsmEntries.Add(entry);
            await ctx.SaveChangesAsync();
            entryId = entry.DsmEntryId;

            var d1 = new DebitEntry { DsmEntryId = entryId, DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, ChequeNo = "1010", VehicleNumber = "MH12AA1010" };
            var d2 = new DebitEntry { DsmEntryId = entryId, DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, ChequeNo = "1011", VehicleNumber = "MH12BB1011" };
            var exp = new Expense { DsmEntryId = entryId, Description = "Tea & Snacks", Amount = 120 };
            var pd = new DsmPersonalDebtor { DsmEntryId = entryId, DsmName = "RAHUL", Date = sh.ShiftDate, Amount = 350, Remarks = "Auto Shift Shortage", SyncGuid = pd1Guid };
            var kp = new KhandharePetroleumEntry { DsmEntryId = entryId, DsmName = "RAHUL", Name = "KP", SlipNumber = "501", Amount = 1000, Date = sh.ShiftDate, SyncGuid = kp1Guid };
            var qr = new DsmQrPaymentEntry { DsmEntryId = entryId, DsmName = "RAHUL", TargetDsmName = "AJAY", Amount = 500, Slot = "Night", Date = sh.ShiftDate, SyncGuid = qr1Guid };
            var cash3 = new CashDenomination { DsmEntryId = entryId, CashType = "Cash3", TotalAmount = 1500, Denom500 = 3 };

            ctx.DebitEntries.AddRange(d1, d2);
            ctx.Expenses.Add(exp);
            ctx.DsmPersonalDebtors.Add(pd);
            ctx.KhandharePetroleumEntries.Add(kp);
            ctx.Set<DsmQrPaymentEntry>().Add(qr);
            ctx.CashDenominations.Add(cash3);
            await ctx.SaveChangesAsync();

            debit1Id = d1.DebitId; debit2Id = d2.DebitId;
            exp1Id = exp.ExpenseId; pdId = pd.Id; kpId = kp.Id; qrId = qr.Id;

            ctx.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "DebitEntries", LocalId = debit1Id, RemoteGuid = debit1Guid, StationId = "MITALI" },
                new SyncIdMapping { TableName = "DebitEntries", LocalId = debit2Id, RemoteGuid = debit2Guid, StationId = "MITALI" },
                new SyncIdMapping { TableName = "Expenses", LocalId = exp1Id, RemoteGuid = exp1Guid, StationId = "MITALI" }
            );
            await ctx.SaveChangesAsync();
        }

        // Reconcile AGAIN without changing rows (even without passing PKs for two same-amount debits!) -> must keep BOTH rows & exact PKs + SyncGuids!
        using (var ctx = new FuelProDbContext(opt))
        {
            await ChildCollectionReconciler.ReconcileDebitEntriesAsync(ctx, entryId, new[]
            {
                new DebitEntry { DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, ChequeNo = "1010", VehicleNumber = "MH12AA1010" },
                new DebitEntry { DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, ChequeNo = "1011", VehicleNumber = "MH12BB1011" }
            });
            await ChildCollectionReconciler.ReconcileExpensesAsync(ctx, entryId, new[]
            {
                new Expense { ExpenseId = exp1Id, Description = "Tea & Snacks", Amount = 150 }
            });
            await ChildCollectionReconciler.ReconcilePersonalDebtorsAsync(ctx, entryId, "RAHUL", new DateTime(2026, 12, 4), new[]
            {
                new DsmPersonalDebtor { Amount = 400, Remarks = "Auto Shift Shortage (Pump 1, Shift B)" }
            });
            await ChildCollectionReconciler.ReconcileKhandharePetroleumEntriesAsync(ctx, entryId, "RAHUL", new DateTime(2026, 12, 4), new[]
            {
                new KhandharePetroleumEntry { Name = "KP", SlipNumber = "501", Amount = 1200 }
            });
            await ChildCollectionReconciler.ReconcileQrPaymentEntriesAsync(ctx, entryId, "RAHUL", new DateTime(2026, 12, 4), new[]
            {
                new DsmQrPaymentEntry { TargetDsmName = "AJAY", Amount = 700, Slot = "Night" }
            });
            await ctx.SaveChangesAsync();

            var debits = await ctx.DebitEntries.Where(d => d.DsmEntryId == entryId).OrderBy(d => d.DebitId).ToListAsync();
            Assert.Equal(2, debits.Count);
            Assert.Equal(debit1Id, debits[0].DebitId);
            Assert.Equal(debit2Id, debits[1].DebitId);

            Assert.Equal(exp1Id, (await ctx.Expenses.SingleAsync(e => e.DsmEntryId == entryId)).ExpenseId);
            var updatedPd = await ctx.DsmPersonalDebtors.SingleAsync(p => p.DsmEntryId == entryId);
            Assert.Equal(pdId, updatedPd.Id);
            Assert.Equal(pd1Guid, updatedPd.SyncGuid);

            var updatedKp = await ctx.KhandharePetroleumEntries.SingleAsync(k => k.DsmEntryId == entryId);
            Assert.Equal(kpId, updatedKp.Id);
            Assert.Equal(kp1Guid, updatedKp.SyncGuid);

            var updatedQr = await ctx.Set<DsmQrPaymentEntry>().SingleAsync(q => q.DsmEntryId == entryId);
            Assert.Equal(qrId, updatedQr.Id);
            Assert.Equal(qr1Guid, updatedQr.SyncGuid);
        }

        // Also test Cash3 GUID preservation when removed and later re-enabled:
        var engine = sp.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engine, settings, ignoreBackoff: true);

        string cash3OriginalGuid;
        int newCash3Id;
        using (var ctx = new FuelProDbContext(opt))
        {
            var oldCash3 = await ctx.CashDenominations.SingleAsync(c => c.DsmEntryId == entryId && c.CashType == "Cash3");
            var map = await ctx.SyncIdMappings.SingleAsync(m => m.TableName == "CashDenominations" && m.LocalId == oldCash3.CashDenomId);
            cash3OriginalGuid = map.RemoteGuid;

            // Remove Cash3 (disabling it)
            ctx.CashDenominations.Remove(oldCash3);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Remove(map);
            await ctx.SaveChangesAsync();
        }

        await InvokePerformPushAsync(engine, settings, ignoreBackoff: true);

        using (var ctx = new FuelProDbContext(opt))
        {
            // Re-enable Cash3 later (brand new PK!)
            var newCash3 = new CashDenomination { DsmEntryId = entryId, CashType = "Cash3", TotalAmount = 2000, Denom500 = 4 };
            ctx.CashDenominations.Add(newCash3);
            await ctx.SaveChangesAsync();
            newCash3Id = newCash3.CashDenomId;
        }

        await InvokePerformPushAsync(engine, settings, ignoreBackoff: true);

        using (var ctx = new FuelProDbContext(opt))
        {
            var remapped = await ctx.SyncIdMappings.SingleAsync(m => m.TableName == "CashDenominations" && m.LocalId == newCash3Id);
            Assert.Equal(cash3OriginalGuid, remapped.RemoteGuid);
        }

        var remoteCash = server.GetRows("CashDenominations");
        Assert.Single(remoteCash);
        Assert.Equal(cash3OriginalGuid, remoteCash[0]["SyncGuid"]?.ToString());
        Assert.Equal(2000.0, Convert.ToDouble(remoteCash[0]["TotalAmount"]));
    }

    [Fact]
    public async Task FixB_AllDebtorChildDuplicateFinder_AndAntiResurrectionFromStaleWorkstation()
    {
        var server = new MockPhase1SupabaseServer();
        var (connBook, optBook) = CreateInMemoryDb();
        var (connDesk, optDesk) = CreateInMemoryDb();
        var settingsBook = CreateSettings("BOOK-PC");
        var settingsDesk = CreateSettings("DESKTOP-PC");
        using var spBook = BuildServices(server, connBook, settingsBook);
        using var spDesk = BuildServices(server, connDesk, settingsDesk);

        string shiftGuid = DeterministicGuid.CreateCanonicalShiftGuid("MITALI", new DateTime(2026, 12, 4), "A");
        string entryGuid = Guid.NewGuid().ToString();
        string canonDebitGuid = Guid.NewGuid().ToString();
        string dupDebitGuid = Guid.NewGuid().ToString();
        string dupOtherDebtorGuid = Guid.NewGuid().ToString();

        // Seed BOOK with duplicate debits across multiple debtors + possible legitimate expense repeat + CashDenomination + PersonalDebtor duplicates
        int dupSairajId, dupOtherId;
        using (var ctx = new FuelProDbContext(optBook))
        {
            var sh = new Shift { ShiftDate = new DateTime(2026, 12, 4), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(sh);
            await ctx.SaveChangesAsync();

            var entry = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "GANESH", GrossSales = 30000m, CreatedAt = new DateTime(2026, 12, 4, 10, 0, 0) };
            ctx.DsmEntries.Add(entry);
            await ctx.SaveChangesAsync();

            var dOrig = new DebitEntry { DsmEntryId = entry.DsmEntryId, DebtorName = "SAIRAJ TRANSPORT", Amount = 5000, ChequeNo = "1010", CreatedAt = entry.CreatedAt };
            var dDup = new DebitEntry { DsmEntryId = entry.DsmEntryId, DebtorName = "SAIRAJ TRANSPORT", Amount = 5000, ChequeNo = "1010", CreatedAt = entry.CreatedAt.AddMinutes(3) };
            var dOtherOrig = new DebitEntry { DsmEntryId = entry.DsmEntryId, DebtorName = "PATIL CONSTRUCTIONS", Amount = 2500, SlipNumber = "88", CreatedAt = entry.CreatedAt };
            var dOtherDup = new DebitEntry { DsmEntryId = entry.DsmEntryId, DebtorName = "PATIL CONSTRUCTIONS", Amount = 2500, SlipNumber = "88", CreatedAt = entry.CreatedAt.AddMinutes(2) };
            var e1 = new Expense { DsmEntryId = entry.DsmEntryId, Description = "Tea", Amount = 40 };
            var e2 = new Expense { DsmEntryId = entry.DsmEntryId, Description = "Tea", Amount = 40 };

            ctx.DebitEntries.AddRange(dOrig, dDup, dOtherOrig, dOtherDup);
            ctx.Expenses.AddRange(e1, e2);
            await ctx.SaveChangesAsync();
            dupSairajId = dDup.DebitId;
            dupOtherId = dOtherDup.DebitId;

            ctx.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "Shifts", LocalId = sh.ShiftId, RemoteGuid = shiftGuid, StationId = "MITALI" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = entry.DsmEntryId, RemoteGuid = entryGuid, StationId = "MITALI" },
                new SyncIdMapping { TableName = "DebitEntries", LocalId = dOrig.DebitId, RemoteGuid = canonDebitGuid, StationId = "MITALI" },
                new SyncIdMapping { TableName = "DebitEntries", LocalId = dupSairajId, RemoteGuid = dupDebitGuid, StationId = "MITALI" },
                new SyncIdMapping { TableName = "DebitEntries", LocalId = dupOtherId, RemoteGuid = dupOtherDebtorGuid, StationId = "MITALI" }
            );
            await ctx.SaveChangesAsync();
        }

        // Verify FindDuplicateChildRowsAsync reports ALL debtors + "Possible legitimate repeat" on same-timestamp expenses
        using (var scope = spBook.CreateScope())
        {
            var inspector = scope.ServiceProvider.GetRequiredService<IDuplicateDataInspectionService>();
            var scan = await inspector.FindDuplicateChildRowsAsync();

            Assert.Equal(2, scan.DebtorSummaries.Count);
            Assert.Contains(scan.DebtorSummaries, s => s.DebtorName == "SAIRAJ TRANSPORT" && Math.Abs(s.TotalExtraAmount - 5000) < 0.01);
            Assert.Contains(scan.DebtorSummaries, s => s.DebtorName == "PATIL CONSTRUCTIONS" && Math.Abs(s.TotalExtraAmount - 2500) < 0.01);
            Assert.All(scan.DebitGroups.SelectMany(g => g.DuplicateDetails), row => Assert.False(string.IsNullOrWhiteSpace(row.SyncGuid)));

            Assert.Single(scan.ExpenseGroups);
            Assert.True(scan.ExpenseGroups[0].IsPossibleLegitimateRepeat);
            Assert.Contains("Possible legitimate repeat", scan.ExpenseGroups[0].Reason);
        }

        // Push BOOK state to server, then Pull onto DESKTOP so both have the duplicate row
        var engineBook = spBook.GetRequiredService<SyncEngine>();
        var engineDesk = spDesk.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engineBook, settingsBook, ignoreBackoff: true);
        await InvokePerformPullAsync(engineDesk, settingsDesk, forcePull: false);

        // Now BOOK deletes dupSairajId through DuplicateResolutionService (app path!) and pushes DELETE to Supabase
        using (var scope = spBook.CreateScope())
        {
            var resolver = scope.ServiceProvider.GetRequiredService<DuplicateResolutionService>();
            var delRes = await resolver.DeleteDuplicateDebitEntriesAsync(new List<int> { dupSairajId });
            Assert.True(delRes.Success);
        }
        await InvokePerformPushAsync(engineBook, settingsBook, ignoreBackoff: true);

        // Meanwhile STALE DESKTOP edits/re-queues the deleted duplicate row offline and attempts to Push -> must NOT resurrect!
        using (var ctxDesk = new FuelProDbContext(optDesk))
        {
            var deskDupMap = await ctxDesk.SyncIdMappings.FirstAsync(m => m.TableName == "DebitEntries" && m.RemoteGuid == dupDebitGuid);
            var staleDebit = await ctxDesk.DebitEntries.FindAsync(deskDupMap.LocalId);
            Assert.NotNull(staleDebit);
            staleDebit!.VehicleNumber = "MH12STALE";
            await ctxDesk.SaveChangesAsync();
        }

        await InvokePerformPushAsync(engineDesk, settingsDesk, ignoreBackoff: true);
        await InvokePerformPullAsync(engineDesk, settingsDesk, forcePull: false);

        // Deleted duplicate must remain ABSENT from server AND from DESKTOP AND from BOOK!
        Assert.DoesNotContain(server.GetRows("DebitEntries"), r => string.Equals(r["SyncGuid"]?.ToString(), dupDebitGuid, StringComparison.OrdinalIgnoreCase));
        using (var ctxDesk = new FuelProDbContext(optDesk))
        {
            Assert.False(await ctxDesk.SyncChangeLogs.AnyAsync(l => !l.IsSynced && l.TableName == "DebitEntries" && l.RecordGuid == dupDebitGuid));
            Assert.False(await ctxDesk.DebitEntries.AnyAsync(d => d.VehicleNumber == "MH12STALE"));
        }
    }
}
