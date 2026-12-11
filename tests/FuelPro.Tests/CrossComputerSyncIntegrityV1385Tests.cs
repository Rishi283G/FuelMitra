using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.AppMigration;
using FuelPro.Data.Repositories;
using FuelPro.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

public class CrossComputerSyncIntegrityV1385Tests : IDisposable
{
    private readonly List<SqliteConnection> _connections = new();

    private static readonly TimeZoneInfo IstTimeZone = CreateIstTimeZone();

    public CrossComputerSyncIntegrityV1385Tests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
    }

    public void Dispose()
    {
        FuelProDbContext.BypassTracking = false;
        foreach (var conn in _connections)
        {
            try { conn.Dispose(); } catch { }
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

    private (SqliteConnection Conn, DbContextOptions<FuelProDbContext> Options) CreateInMemoryDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        _connections.Add(conn);
        var options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite(conn)
            .Options;
        using var ctx = new FuelProDbContext(options);
        ctx.Database.EnsureCreated();
        return (conn, options);
    }

    private static IServiceProvider BuildSyncServices(HttpMessageHandler handler, SqliteConnection conn, SyncSettings settings)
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

    private static SyncSettings CreateSettings(string machineId, string stationId = "DEFOIL") => new()
    {
        SupabaseUrl = "https://mock.supabase.co",
        SupabaseApiKey = "mock-anon-key",
        StationId = stationId,
        MachineId = machineId,
        InstallationId = Guid.NewGuid().ToString("N"),
        ComputerRole = "Primary",
        SyncEnabled = true,
        MultiComputerEnabled = false,
        LastPullTime = DateTime.MinValue,
        LastSyncTime = DateTime.MinValue
    };

    private static Task InvokePerformPushAsync(SyncEngine engine, SyncSettings settings, bool ignoreConflictBackoff = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(SyncSettings), typeof(bool) }, null)!;
        return (Task)method.Invoke(engine, new object[] { settings, ignoreConflictBackoff })!;
    }

    private static Task InvokePerformPullAsync(SyncEngine engine, SyncSettings settings, bool forcePull = false)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(engine, new object[] { settings, forcePull })!;
    }

    private static Task InvokeHealCorruptedNozzleReadingsAsync(RecalculationMigrationService svc)
    {
        var method = typeof(RecalculationMigrationService).GetMethod("HealCorruptedNozzleReadingsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(svc, null)!;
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

    private static HttpResponseMessage JsonResp(HttpStatusCode code, object payload) =>
        new(code)
        {
            Content = new StringContent(payload is string s ? s : JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        };

    // ─── Test 1 & 2: Cross-computer different local DsmEntryId + ReconciledToPumpId GUID push/pull ───

    [Fact]
    public async Task Case01_02_TwoComputersWithDifferentLocalIds_PushAndPullReconciledToPumpIdViaSyncGuid()
    {
        // Mock cloud store backing Laptop A push -> Laptop B pull
        var cloudShifts = new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var cloudDsmEntries = new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var cloudNozzles = new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);

        var pushedDsmPayloads = new List<JObject>();

        var cloudHandler = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post)
            {
                var rows = JArray.Parse(body!);
                foreach (JObject row in rows)
                {
                    row["updated_at"] = "2026-12-07T07:16:00.000000+00:00";
                    var sg = row["SyncGuid"]!.ToString();
                    if (path.Contains("/Shifts")) cloudShifts[sg] = row;
                    else if (path.Contains("/DsmEntries"))
                    {
                        cloudDsmEntries[sg] = (JObject)row.DeepClone();
                        pushedDsmPayloads.Add((JObject)row.DeepClone());
                    }
                    else if (path.Contains("/NozzleReadings")) cloudNozzles[sg] = row;
                }
                return Task.FromResult(JsonResp(HttpStatusCode.Created, new object[0]));
            }

            if (path.Contains("SyncGuid=in.("))
            {
                var m = Regex.Match(Uri.UnescapeDataString(path), @"SyncGuid=in\.\(([^)]+)\)");
                var guids = m.Success ? m.Groups[1].Value.Split(',') : Array.Empty<string>();
                if (path.Contains("/Shifts"))
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, guids.Where(cloudShifts.ContainsKey).Select(g => new { SyncGuid = g, updated_at = "2026-12-07T06:55:00Z", machine_id = "LAPTOP-A", station_id = "DEFOIL" })));
                if (path.Contains("/DsmEntries"))
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, guids.Where(cloudDsmEntries.ContainsKey).Select(g => cloudDsmEntries[g])));
                return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
            }

            if (path.Contains("/Shifts?")) return Task.FromResult(JsonResp(HttpStatusCode.OK, cloudShifts.Values.ToList()));
            if (path.Contains("/DsmEntries?")) return Task.FromResult(JsonResp(HttpStatusCode.OK, cloudDsmEntries.Values.ToList()));
            if (path.Contains("/NozzleReadings?")) return Task.FromResult(JsonResp(HttpStatusCode.OK, cloudNozzles.Values.ToList()));
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        // Laptop A: Seed 10 prior dummy DsmEntries so Dec 7 primary = LocalId 11 and slave = LocalId 12
        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("LAPTOP-A");
        var spA = BuildSyncServices(cloudHandler, connA, settingsA);

        int primaryLocalIdA;
        int slaveLocalIdA;
        using (var ctxA = new FuelProDbContext(optA))
        {
            var shiftA = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctxA.Shifts.Add(shiftA);
            await ctxA.SaveChangesAsync();

            for (int i = 1; i <= 10; i++)
            {
                ctxA.DsmEntries.Add(new DsmEntry { ShiftId = shiftA.ShiftId, DsmName = $"HIST_{i}", PumpId = 1, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now });
            }
            await ctxA.SaveChangesAsync();
            // Mark historical logs synced so only Dec 7 entries push
            await ctxA.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");

            var primaryA = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "MAULI SOLANKE",
                PumpId = 2,
                ConnectedPumpId = 3,
                GrossSales = 7766.4m,
                TotalCollection = 7766.0m,
                CreatedAt = new DateTime(2026, 12, 7, 12, 45, 59),
                UpdatedAt = new DateTime(2026, 12, 7, 12, 45, 59)
            };
            ctxA.DsmEntries.Add(primaryA);
            await ctxA.SaveChangesAsync();
            primaryLocalIdA = primaryA.DsmEntryId; // 11

            var slaveA = new DsmEntry
            {
                ShiftId = shiftA.ShiftId,
                DsmName = "MAULI SOLANKE",
                PumpId = 3,
                ReconciledToPumpId = primaryLocalIdA,
                GrossSales = 3883.2m,
                CreatedAt = new DateTime(2026, 12, 7, 12, 45, 59),
                UpdatedAt = new DateTime(2026, 12, 7, 12, 45, 59)
            };
            ctxA.DsmEntries.Add(slaveA);
            await ctxA.SaveChangesAsync();
            slaveLocalIdA = slaveA.DsmEntryId; // 12

            ctxA.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = primaryLocalIdA, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 80, ClosingReading = 100, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 },
                new NozzleReading { DsmEntryId = slaveLocalIdA, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 80, ClosingReading = 100, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 });
            await ctxA.SaveChangesAsync();
        }

        var engineA = spA.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engineA, settingsA, false);

        // Verify pushed DsmEntries: primary pushed first (ReconciledToPumpGuid: null), slave dual-writes ReconciledToPumpGuid (canonical GUID) + ReconciledToPumpId (integer)
        Assert.Equal(2, pushedDsmPayloads.Count);
        Assert.True(pushedDsmPayloads[0].ContainsKey("ReconciledToPumpGuid"));
        Assert.Null(pushedDsmPayloads[0]["ReconciledToPumpGuid"]?.Value<string>());
        Assert.Null(pushedDsmPayloads[0]["ReconciledToPumpId"]?.Value<int?>());
        var primaryGuid = pushedDsmPayloads[0]["SyncGuid"]!.ToString();
        var slaveGuid = pushedDsmPayloads[1]["SyncGuid"]!.ToString();
        Assert.Equal(primaryGuid, pushedDsmPayloads[1]["ReconciledToPumpGuid"]!.ToString());
        Assert.True(Guid.TryParse(pushedDsmPayloads[1]["ReconciledToPumpGuid"]!.ToString(), out _));
        Assert.Equal(primaryLocalIdA, pushedDsmPayloads[1]["ReconciledToPumpId"]!.Value<int>());

        // Reverse order in cloud response so slave arrives BEFORE primary in the SAME pull response!
        cloudHandler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("/Shifts?")) return Task.FromResult(JsonResp(HttpStatusCode.OK, cloudShifts.Values.ToList()));
            if (path.Contains("/DsmEntries?")) return Task.FromResult(JsonResp(HttpStatusCode.OK, new[] { cloudDsmEntries[slaveGuid], cloudDsmEntries[primaryGuid] }));
            if (path.Contains("/NozzleReadings?")) return Task.FromResult(JsonResp(HttpStatusCode.OK, cloudNozzles.Values.ToList()));
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        // Laptop B: Only 3 unrelated prior entries -> Dec 7 primary will get LocalId=4, slave LocalId=5 (NOT 11/12!)
        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("LAPTOP-B");
        var spB = BuildSyncServices(cloudHandler, connB, settingsB);
        using (var ctxB = new FuelProDbContext(optB))
        {
            var priorShift = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A", CreatedAt = DateTime.Now };
            ctxB.Shifts.Add(priorShift);
            await ctxB.SaveChangesAsync();
            for (int i = 1; i <= 3; i++)
                ctxB.DsmEntries.Add(new DsmEntry { ShiftId = priorShift.ShiftId, DsmName = $"OTHER_{i}", PumpId = 1, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now });
            await ctxB.SaveChangesAsync();
            await ctxB.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        var engineB = spB.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        using (var verifyB = new FuelProDbContext(optB))
        {
            var mapPrimary = await verifyB.SyncIdMappings.FirstAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == primaryGuid);
            var mapSlave = await verifyB.SyncIdMappings.FirstAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == slaveGuid);
            var localPrimary = await verifyB.DsmEntries.FindAsync(mapPrimary.LocalId);
            var localSlave = await verifyB.DsmEntries.FindAsync(mapSlave.LocalId);

            Assert.NotNull(localPrimary);
            Assert.NotNull(localSlave);
            Assert.NotEqual(primaryLocalIdA, localPrimary!.DsmEntryId); // Laptop B LocalId != 11
            Assert.Equal(localPrimary.DsmEntryId, localSlave!.ReconciledToPumpId); // Correctly translated to Laptop B's local primary ID!
            Assert.Equal(2, await verifyB.NozzleReadings.CountAsync());
            var slaveNozzle = await verifyB.NozzleReadings.FirstAsync(n => n.NozzleNumber == 5);
            Assert.Equal(localSlave.DsmEntryId, slaveNozzle.DsmEntryId);
        }
    }

    // ─── Test 2c & 3: Missing / Cross-station / Legacy integer ReconciledToPumpId + 22P02 detection ───

    [Fact]
    public async Task Case02c_OnDemandMissingPrimaryFetch_FiltersByStationAndImportsPrimaryWithoutDuplicate()
    {
        var primaryGuid = Guid.NewGuid().ToString();
        var slaveGuid = Guid.NewGuid().ToString();
        var shiftGuid = Guid.NewGuid().ToString();
        string? observedDsmParentQuery = null;

        var handler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains($"DsmEntries?SyncGuid=eq.{primaryGuid}"))
            {
                observedDsmParentQuery = path;
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = primaryGuid, ShiftId = shiftGuid, DsmName = "MAULI", PumpId = 2, ConnectedPumpId = 3, ReconciledToPumpId = (int?)null, ReconciledToPumpGuid = (string?)null, GrossSales = 100m, CreatedAt = "2026-12-07T07:15:59", UpdatedAt = "2026-12-07T07:15:59", updated_at = "2026-12-07T07:15:59Z", station_id = "DEFOIL", machine_id = "LAPTOP-A" }
                }));
            }
            if (path.Contains($"DsmEntries?") && path.Contains("station_id=eq.DEFOIL"))
            {
                // Delta batch delivers ONLY the slave row
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = slaveGuid, ShiftId = shiftGuid, DsmName = "MAULI", PumpId = 3, ConnectedPumpId = (int?)null, ReconciledToPumpId = 11, ReconciledToPumpGuid = primaryGuid, GrossSales = 50m, CreatedAt = "2026-12-07T07:15:59", UpdatedAt = "2026-12-07T07:15:59", updated_at = "2026-12-07T07:15:59Z", station_id = "DEFOIL", machine_id = "LAPTOP-A" }
                }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("LAPTOP-B");
        var sp = BuildSyncServices(handler, conn, settings);
        using (var ctx = new FuelProDbContext(opt))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "Shifts", LocalId = s.ShiftId, RemoteGuid = shiftGuid, StationId = "DEFOIL" });
            await ctx.SaveChangesAsync();
            await ctx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engine, settings, forcePull: true);

        Assert.NotNull(observedDsmParentQuery);
        Assert.Contains("station_id=eq.DEFOIL", observedDsmParentQuery);

        using var verify = new FuelProDbContext(opt);
        var entries = await verify.DsmEntries.OrderBy(e => e.DsmEntryId).ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.Null(entries[0].ReconciledToPumpId);
        Assert.Equal(entries[0].DsmEntryId, entries[1].ReconciledToPumpId);
    }

    [Fact]
    public async Task Case03_UnresolvedCrossStationLegacyIntReconciledToPumpId_And_Postgres22P02_HandledSafely()
    {
        var shiftGuid = Guid.NewGuid().ToString();
        var missingParentGuid = Guid.NewGuid().ToString();
        var legacySlaveGuid = Guid.NewGuid().ToString();
        var missingParentSlaveGuid = Guid.NewGuid().ToString();

        // 1. Pull test: legacy non-GUID "11" and missing remote primary must BOTH be deferred without guessing
        var pullHandler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains($"DsmEntries?SyncGuid=eq.{missingParentGuid}"))
                return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));

            if (path.Contains("/DsmEntries?"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new object[]
                {
                    new { SyncGuid = legacySlaveGuid, ShiftId = shiftGuid, DsmName = "MAULI", PumpId = 3, ReconciledToPumpId = 11, ReconciledToPumpGuid = (string?)null, GrossSales = 50m, updated_at = "2026-12-07T07:15:59Z", station_id = "DEFOIL", machine_id = "LAPTOP-A" },
                    new { SyncGuid = missingParentSlaveGuid, ShiftId = shiftGuid, DsmName = "MAULI", PumpId = 4, ReconciledToPumpId = 12, ReconciledToPumpGuid = missingParentGuid, GrossSales = 60m, updated_at = "2026-12-07T07:15:59Z", station_id = "DEFOIL", machine_id = "LAPTOP-A" }
                }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (connPull, optPull) = CreateInMemoryDb();
        var settingsPull = CreateSettings("LAPTOP-B");
        var spPull = BuildSyncServices(pullHandler, connPull, settingsPull);
        using (var ctx = new FuelProDbContext(optPull))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "Shifts", LocalId = s.ShiftId, RemoteGuid = shiftGuid, StationId = "DEFOIL" });
            await ctx.SaveChangesAsync();
            await ctx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        var enginePull = spPull.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(enginePull, settingsPull, forcePull: true);

        using (var verify = new FuelProDbContext(optPull))
        {
            // Neither ambiguous/legacy slave row may be inserted with a bogus integer FK
            Assert.Empty(await verify.DsmEntries.ToListAsync());
        }

        // 2. Push test: Postgres 42703 when ReconciledToPumpGuid column is missing reports explicit migration error & keeps pending logs without stripping
        var pushHandler42703 = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.Contains("/Shifts"))
                return Task.FromResult(JsonResp(HttpStatusCode.Created, new object[0]));
            if (req.Method == HttpMethod.Post && path.Contains("/DsmEntries"))
            {
                var arr = JArray.Parse(body!);
                if (arr.Any(x => x.Value<JObject>()?.ContainsKey("ReconciledToPumpGuid") == true || x["ReconciledToPumpGuid"] != null))
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.BadRequest, new { code = "42703", message = "column \"ReconciledToPumpGuid\" of relation \"DsmEntries\" does not exist" }));
                }
                return Task.FromResult(JsonResp(HttpStatusCode.Created, new object[0]));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (connPush, optPush) = CreateInMemoryDb();
        var settingsPush = CreateSettings("ORION-PRIME");
        var spPush = BuildSyncServices(pushHandler42703, connPush, settingsPush);
        using (var ctx = new FuelProDbContext(optPush))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            var p = new DsmEntry { ShiftId = s.ShiftId, DsmName = "MAULI", PumpId = 2, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(p);
            await ctx.SaveChangesAsync();
            var sl = new DsmEntry { ShiftId = s.ShiftId, DsmName = "MAULI", PumpId = 3, ReconciledToPumpId = p.DsmEntryId, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(sl);
            await ctx.SaveChangesAsync();
        }

        var enginePush = spPush.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(enginePush, settingsPush, false);

        Assert.Contains("schema migration required", enginePush.LastPushErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        using (var verify = new FuelProDbContext(optPush))
        {
            var pendingDsm = await verify.SyncChangeLogs.Where(l => l.TableName == "DsmEntries" && !l.IsSynced).ToListAsync();
            Assert.NotEmpty(pendingDsm);
        }

        // 3. Cross-station push guard: if local primary's only SyncIdMapping belongs to STATION-OTHER, slave defers cleanly
        var (connCross, optCross) = CreateInMemoryDb();
        var settingsCross = CreateSettings("ORION-PRIME", "DEFOIL");
        var spCross = BuildSyncServices(new MockHttpHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()))), connCross, settingsCross);
        using (var ctx = new FuelProDbContext(optCross))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            var p = new DsmEntry { ShiftId = s.ShiftId, DsmName = "MAULI", PumpId = 2, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(p);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = p.DsmEntryId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "OTHER-STATION" });
            await ctx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
            var sl = new DsmEntry { ShiftId = s.ShiftId, DsmName = "MAULI", PumpId = 3, ReconciledToPumpId = p.DsmEntryId, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(sl);
            await ctx.SaveChangesAsync();
        }

        var engineCross = spCross.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engineCross, settingsCross, false);
        Assert.Contains("another station", engineCross.LastPushErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    // ─── Test 4, 5 & 6: Deferred-parent protection (new & existing children + retry after resolution) ───

    [Fact]
    public async Task Case04_05_06_DeferredParent_BlocksNewAndExistingChildren_ThenRetriesCleanlyAfterResolution()
    {
        var shiftGuid = Guid.NewGuid().ToString();
        var dsmGuid = Guid.NewGuid().ToString();
        var existingNozzleGuid = Guid.NewGuid().ToString();
        var brandNewDuplicateNozzleGuid = Guid.NewGuid().ToString();
        var existingPaymentGuid = Guid.NewGuid().ToString();
        var brandNewCashGuid = Guid.NewGuid().ToString();

        bool allowRemoteNewNozzle = true;
        var remoteUpdatedIso = "2026-12-07T07:16:26.000000Z";

        var handler = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("SyncGuid=in.(") && path.Contains("/DsmEntries"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = dsmGuid, ShiftId = shiftGuid, DsmName = "MAULI", PumpId = 3, GrossSales = 4152.4m, TotalCollection = 0m, CreatedAt = "2026-12-01T08:17:59", UpdatedAt = "2026-12-01T13:48:00", updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" }
                }));
            }
            if (path.Contains("/DsmEntries?"))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = dsmGuid, ShiftId = shiftGuid, DsmName = "MAULI", PumpId = 3, GrossSales = 4152.4m, TotalCollection = 0m, CreatedAt = "2026-12-01T08:17:59", UpdatedAt = "2026-12-01T13:48:00", updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" }
                }));
            }
            if (path.Contains("/NozzleReadings?") && path.Contains("SyncGuid=in.("))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = existingNozzleGuid, DsmEntryId = dsmGuid, NozzleNumber = 5, FuelType = "HSD", OpeningReading = 0.0, ClosingReading = 20.0, SaleLitres = 20.0, Rate = 103.81, Amount = 2076.2, updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" },
                    new { SyncGuid = brandNewDuplicateNozzleGuid, DsmEntryId = dsmGuid, NozzleNumber = 5, FuelType = "HSD", OpeningReading = 0.0, ClosingReading = 20.0, SaleLitres = 20.0, Rate = 103.81, Amount = 2076.2, updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" }
                }));
            }
            if (path.Contains("/NozzleReadings?"))
            {
                if (!allowRemoteNewNozzle) return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = existingNozzleGuid, DsmEntryId = dsmGuid, NozzleNumber = 5, FuelType = "HSD", OpeningReading = 0.0, ClosingReading = 20.0, SaleLitres = 20.0, Rate = 103.81, Amount = 2076.2, updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" },
                    new { SyncGuid = brandNewDuplicateNozzleGuid, DsmEntryId = dsmGuid, NozzleNumber = 5, FuelType = "HSD", OpeningReading = 0.0, ClosingReading = 20.0, SaleLitres = 20.0, Rate = 103.81, Amount = 2076.2, updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" }
                }));
            }
            if (path.Contains("/PaymentCollections?") && (allowRemoteNewNozzle || path.Contains("SyncGuid=in.(")))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = existingPaymentGuid, DsmEntryId = dsmGuid, CashDeposit = 9999.0, updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" }
                }));
            }
            if (path.Contains("/CashDenominations?") && (allowRemoteNewNozzle || path.Contains("SyncGuid=in.(") || path.Contains("0001-01-01")))
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = brandNewCashGuid, DsmEntryId = dsmGuid, CashType = "Cash1", TotalAmount = 9999.0, updated_at = remoteUpdatedIso, station_id = "DEFOIL", machine_id = "LAPTOP-B" }
                }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("ORION-PRIME");
        var sp = BuildSyncServices(handler, conn, settings);

        int localDsmId;
        using (var ctx = new FuelProDbContext(opt))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "Shifts", LocalId = s.ShiftId, RemoteGuid = shiftGuid, StationId = "DEFOIL" });

            var dsm = new DsmEntry { ShiftId = s.ShiftId, DsmName = "MAULI", PumpId = 3, GrossSales = 3883.2m, CreatedAt = DateTime.Now, UpdatedAt = new DateTime(2026, 12, 1, 9, 46, 39) };
            ctx.DsmEntries.Add(dsm);
            await ctx.SaveChangesAsync();
            localDsmId = dsm.DsmEntryId;
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = localDsmId, RemoteGuid = dsmGuid, StationId = "DEFOIL" });

            var nr = new NozzleReading { DsmEntryId = localDsmId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 80, ClosingReading = 100, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 };
            ctx.NozzleReadings.Add(nr);
            var pc = new PaymentCollection { DsmEntryId = localDsmId, CashDeposit = 250.0 };
            ctx.PaymentCollections.Add(pc);
            await ctx.SaveChangesAsync();

            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "NozzleReadings", LocalId = nr.NozzleReadingId, RemoteGuid = existingNozzleGuid, StationId = "DEFOIL" });
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "PaymentCollections", LocalId = pc.PaymentId, RemoteGuid = existingPaymentGuid, StationId = "DEFOIL" });
            await ctx.SaveChangesAsync();

            // Leave ONLY an unsynced pending UPDATE on DsmEntries (marking child logs synced)
            await ctx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
            await ctx.Database.ExecuteSqlRawAsync($"UPDATE SyncChangeLogs SET IsSynced = 0 WHERE TableName = 'DsmEntries' AND RecordId = {localDsmId}");
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engine, settings, forcePull: false);

        using (var verify1 = new FuelProDbContext(opt))
        {
            // Case 4 & 5: NEITHER brand-new duplicate NozzleReading/CashDenomination NOR existing PaymentCollection/NozzleReading touched!
            var nozzles = await verify1.NozzleReadings.Where(n => n.DsmEntryId == localDsmId).ToListAsync();
            Assert.Single(nozzles);
            Assert.Equal("MS-I", nozzles[0].FuelType);
            Assert.Equal(80, nozzles[0].OpeningReading);
            Assert.Equal(0, await verify1.CashDenominations.CountAsync(c => c.DsmEntryId == localDsmId));
            var pay = await verify1.PaymentCollections.FirstAsync(p => p.DsmEntryId == localDsmId);
            Assert.Equal(250.0, pay.CashDeposit);
        }

        // Case 6: Resolve parent conflict, disable window feed so ONLY DeferredPullGuidsByTable retries via SyncGuid=in.(...)
        var updatedSettings = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        Assert.Contains(brandNewDuplicateNozzleGuid, updatedSettings.GetDeferredPullGuids("NozzleReadings"));
        Assert.Contains(brandNewCashGuid, updatedSettings.GetDeferredPullGuids("CashDenominations"));

        allowRemoteNewNozzle = false;
        using (var resolveCtx = new FuelProDbContext(opt))
        {
            await resolveCtx.Database.ExecuteSqlRawAsync($"UPDATE SyncChangeLogs SET IsSynced = 1 WHERE TableName = 'DsmEntries' AND RecordId = {localDsmId}");
        }

        await InvokePerformPullAsync(engine, updatedSettings, forcePull: false);

        using (var verify2 = new FuelProDbContext(opt))
        {
            var payAfter = await verify2.PaymentCollections.FirstAsync(p => p.DsmEntryId == localDsmId);
            Assert.Equal(9999.0, payAfter.CashDeposit);
            Assert.Equal(1, await verify2.CashDenominations.CountAsync(c => c.DsmEntryId == localDsmId && c.TotalAmount == 9999.0));
        }
    }

    // ─── Test 7 & 8: DsmEntry.CreatedAt round-trip fidelity + legacy timestamp preservation ───

    [Fact]
    public void Case07_08_DsmEntryCreatedAt_RoundTripsWithoutMinus530Drift_AndPreservesLegacyTimestamps()
    {
        // IST 12:45:59 on 2026-12-07 pushes to UTC 07:15:59.186388Z
        var localCreatedIst = TimeZoneInfo.ConvertTimeFromUtc(new DateTime(2026, 12, 7, 7, 15, 59, 186, DateTimeKind.Utc), IstTimeZone);
        var pushedIso = SyncTimestampHelper.FormatForPush(typeof(DsmEntry), nameof(DsmEntry.CreatedAt), localCreatedIst, IstTimeZone);
        Assert.StartsWith("2026-12-07T07:15:59.186", pushedIso);
        Assert.EndsWith("Z", pushedIso);

        // Postgres TIMESTAMP WITHOUT TIME ZONE strips 'Z'. Pull both right after creation AND 3 hours after an edit:
        const string offsetlessCreatedUtc = "2026-12-07T07:15:59.186388";
        var pulledImmediate = SyncTimestampHelper.ParseAuthorityTimestampForPull(
            typeof(DsmEntry), nameof(DsmEntry.CreatedAt), offsetlessCreatedUtc, "2026-12-07T07:15:59.365143+00:00", IstTimeZone);
        var pulledHoursLater = SyncTimestampHelper.ParseAuthorityTimestampForPull(
            typeof(DsmEntry), nameof(DsmEntry.CreatedAt), offsetlessCreatedUtc, "2026-12-07T10:30:00.000000+00:00", IstTimeZone);
        var pulledOffsetPlus = SyncTimestampHelper.ParseAuthorityTimestampForPull(
            typeof(DsmEntry), nameof(DsmEntry.CreatedAt), "2026-12-07T12:45:59.186388+05:30", "2026-12-07T07:15:59Z", IstTimeZone);
        var pulledExplicitZ = SyncTimestampHelper.ParseAuthorityTimestampForPull(
            typeof(DsmEntry), nameof(DsmEntry.CreatedAt), "2026-12-07T07:15:59.186388Z", "2026-12-07T07:15:59Z", IstTimeZone);

        Assert.Equal(12, pulledImmediate.Hour);
        Assert.Equal(45, pulledImmediate.Minute);
        Assert.Equal(pulledImmediate, pulledHoursLater);
        Assert.Equal(pulledImmediate, pulledOffsetPlus);
        Assert.Equal(pulledImmediate, pulledExplicitZ);

        // Re-push does NOT drift -05:30 again!
        var repushedIso = SyncTimestampHelper.FormatForPush(typeof(DsmEntry), nameof(DsmEntry.CreatedAt), pulledHoursLater, IstTimeZone);
        Assert.StartsWith("2026-12-07T07:15:59.186", repushedIso);

        // Legacy wall-clock local CreatedAt when matched against localDiff (<120s) preserves wall-clock without shift
        var legacyLocal = SyncTimestampHelper.ParseAuthorityTimestampForPull(
            typeof(DsmEntry), nameof(DsmEntry.CreatedAt), "2026-12-01T15:16:39.658637", "2026-12-01T09:46:39.842670+00:00", IstTimeZone);
        Assert.Equal(DateTimeKind.Unspecified, legacyLocal.Kind);
        Assert.Equal(15, legacyLocal.Hour);
    }

    // ─── Test 9 & 10: Startup HealCorruptedNozzleReadingsAsync idempotency & ShiftId=4 competing primaries ───

    [Fact]
    public async Task Case09_10_HealCorruptedNozzleReadings_CompetingPrimariesInShift4_IsIdempotentAndDoesNotStealSlave()
    {
        var (conn, opt) = CreateInMemoryDb();
        using (var seedCtx = new FuelProDbContext(opt))
        {
            seedCtx.PumpMappings.AddRange(
                new PumpMapping { PumpId = 2, NozzleNumber = 2, FuelType = "MS-I", IsActive = true },
                new PumpMapping { PumpId = 2, NozzleNumber = 4, FuelType = "HSD", IsActive = true },
                new PumpMapping { PumpId = 3, NozzleNumber = 5, FuelType = "MS-I", IsActive = true },
                new PumpMapping { PumpId = 3, NozzleNumber = 7, FuelType = "HSD", IsActive = true });
            PumpConfiguration.InitializeFromDb(await seedCtx.PumpMappings.ToListAsync());

            var shift4 = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A", CreatedAt = DateTime.Now };
            seedCtx.Shifts.Add(shift4);
            await seedCtx.SaveChangesAsync();

            var primary3 = new DsmEntry { ShiftId = shift4.ShiftId, DsmName = "MAULI SOLANKE", PumpId = 2, ConnectedPumpId = 3, GrossSales = 7766.4m, TotalCollection = 10120m, Mismatch = 2353.6m, CreatedAt = DateTime.Now, UpdatedAt = new DateTime(2026, 12, 1, 9, 46, 39) };
            seedCtx.DsmEntries.Add(primary3);
            await seedCtx.SaveChangesAsync();

            var primary9 = new DsmEntry { ShiftId = shift4.ShiftId, DsmName = "MAULI SOLANKE", PumpId = 2, ConnectedPumpId = 3, GrossSales = 7766.4m, TotalCollection = 12722m, Mismatch = 4955.6m, CreatedAt = DateTime.Now, UpdatedAt = new DateTime(2026, 12, 1, 13, 47, 59) };
            seedCtx.DsmEntries.Add(primary9);
            await seedCtx.SaveChangesAsync();

            var slave4 = new DsmEntry { ShiftId = shift4.ShiftId, DsmName = "MAULI SOLANKE", PumpId = 3, ReconciledToPumpId = primary9.DsmEntryId, GrossSales = 3883.2m, CreatedAt = DateTime.Now, UpdatedAt = new DateTime(2026, 12, 1, 9, 46, 39) };
            seedCtx.DsmEntries.Add(slave4);
            await seedCtx.SaveChangesAsync();

            seedCtx.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = primary3.DsmEntryId, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 20, ClosingReading = 40, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 },
                new NozzleReading { DsmEntryId = primary3.DsmEntryId, NozzleNumber = 4, FuelType = "HSD", OpeningReading = 20, ClosingReading = 40, SaleLitres = 20, Rate = 90.35, Amount = 1807.0 },
                new NozzleReading { DsmEntryId = primary9.DsmEntryId, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 80, ClosingReading = 100, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 },
                new NozzleReading { DsmEntryId = primary9.DsmEntryId, NozzleNumber = 4, FuelType = "HSD", OpeningReading = 80, ClosingReading = 100, SaleLitres = 20, Rate = 90.35, Amount = 1807.0 },
                new NozzleReading { DsmEntryId = slave4.DsmEntryId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 80, ClosingReading = 100, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 },
                new NozzleReading { DsmEntryId = slave4.DsmEntryId, NozzleNumber = 7, FuelType = "HSD", OpeningReading = 80, ClosingReading = 100, SaleLitres = 20, Rate = 90.35, Amount = 1807.0 });

            seedCtx.DsmApprovalAudits.AddRange(
                new DsmApprovalAudit
                {
                    SubmissionId = Guid.NewGuid(),
                    ApprovedAt = DateTime.Now,
                    OriginalDataJson = JsonConvert.SerializeObject(new
                    {
                        Readings = new[]
                        {
                            new { NozzleId = 2, OpeningReading = 20.0, ClosingReading = 40.0, Rate = 103.81 },
                            new { NozzleId = 4, OpeningReading = 20.0, ClosingReading = 40.0, Rate = 90.35 },
                            new { NozzleId = 5, OpeningReading = 0.0, ClosingReading = 20.0, Rate = 103.81 },
                            new { NozzleId = 7, OpeningReading = 0.0, ClosingReading = 20.0, Rate = 90.35 }
                        }
                    }),
                    ApprovedDataJson = JsonConvert.SerializeObject(new { DsmEntryId = primary3.DsmEntryId })
                },
                new DsmApprovalAudit
                {
                    SubmissionId = Guid.NewGuid(),
                    ApprovedAt = DateTime.Now,
                    OriginalDataJson = JsonConvert.SerializeObject(new
                    {
                        Readings = new[]
                        {
                            new { NozzleId = 2, OpeningReading = 80.0, ClosingReading = 100.0, Rate = 103.81 },
                            new { NozzleId = 4, OpeningReading = 80.0, ClosingReading = 100.0, Rate = 90.35 },
                            new { NozzleId = 5, OpeningReading = 80.0, ClosingReading = 100.0, Rate = 103.81 },
                            new { NozzleId = 7, OpeningReading = 80.0, ClosingReading = 100.0, Rate = 90.35 }
                        }
                    }),
                    ApprovedDataJson = JsonConvert.SerializeObject(new { DsmEntryId = primary9.DsmEntryId })
                });
            await seedCtx.SaveChangesAsync();
            await seedCtx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        // Run HealCorruptedNozzleReadingsAsync 3 consecutive times
        for (int run = 0; run < 3; run++)
        {
            using var runCtx = new FuelProDbContext(opt);
            var migrationSvc = new RecalculationMigrationService(runCtx, new DsmCalculationService());
            await InvokeHealCorruptedNozzleReadingsAsync(migrationSvc);
        }

        using (var verifyCtx = new FuelProDbContext(opt))
        {
            // Zero new SyncChangeLogs generated across repeated startup heals!
            Assert.Equal(0, await verifyCtx.SyncChangeLogs.CountAsync(l => !l.IsSynced));
            var slave = await verifyCtx.DsmEntries.FirstAsync(e => e.ReconciledToPumpId.HasValue);
            var primary9 = await verifyCtx.DsmEntries.Where(e => !e.ReconciledToPumpId.HasValue).OrderByDescending(e => e.DsmEntryId).FirstAsync();
            // Slave stays owned by primary9 (never stolen to primary3!) and readings stay 80..100
            Assert.Equal(primary9.DsmEntryId, slave.ReconciledToPumpId);
            var n5 = await verifyCtx.NozzleReadings.FirstAsync(n => n.DsmEntryId == slave.DsmEntryId && n.NozzleNumber == 5);
            Assert.Equal(80.0, n5.OpeningReading);
        }
    }

    // ─── Test 11, 12 & 13: FuelProDbContext dirty-checking, UPDATE coalescing & INSERT/DELETE integrity ───

    [Fact]
    public async Task Case11_12_13_DbContext_SkipsNoOpUpdates_CoalescesPendingUpdates_PreservesInsertAndDeleteSemantics()
    {
        var (conn, opt) = CreateInMemoryDb();
        int shiftId;
        int entryId;
        string remoteGuid = Guid.NewGuid().ToString();

        using (var ctx = new FuelProDbContext(opt))
        {
            ctx.AppMeta.Add(new AppMeta { Key = "Sync.StationId", Value = "DEFOIL" });
            ctx.AppMeta.Add(new AppMeta { Key = "Sync.MachineId", Value = "ORION-PRIME" });
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            shiftId = s.ShiftId;

            var dsm = new DsmEntry { ShiftId = shiftId, DsmName = "MAULI", PumpId = 2, GrossSales = 100m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(dsm);
            await ctx.SaveChangesAsync();
            entryId = dsm.DsmEntryId;

            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = remoteGuid, StationId = "DEFOIL" });
            await ctx.SaveChangesAsync();

            // Case 13a: INSERT semantics remain intact
            Assert.Equal(1, await ctx.SyncChangeLogs.CountAsync(l => l.TableName == "DsmEntries" && l.RecordId == entryId && l.Operation == "INSERT" && !l.IsSynced));
            await ctx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        // Case 11: Unchanged tracked State=Modified AND detached Update(identical) emit ZERO logs
        using (var noOpCtx = new FuelProDbContext(opt))
        {
            var tracked = await noOpCtx.DsmEntries.FindAsync(entryId);
            noOpCtx.Entry(tracked!).State = EntityState.Modified;
            await noOpCtx.SaveChangesAsync();
            Assert.Equal(0, await noOpCtx.SyncChangeLogs.CountAsync(l => !l.IsSynced));
        }

        // Case 12: Three consecutive edits coalesce into ONE pending UPDATE log
        for (int edit = 1; edit <= 3; edit++)
        {
            using var editCtx = new FuelProDbContext(opt);
            var tracked = await editCtx.DsmEntries.FindAsync(entryId);
            tracked!.GrossSales += 50m;
            tracked.UpdatedAt = DateTime.Now;
            await editCtx.SaveChangesAsync();
        }

        using (var checkCtx = new FuelProDbContext(opt))
        {
            var pendingUpdates = await checkCtx.SyncChangeLogs
                .Where(l => l.TableName == "DsmEntries" && l.RecordId == entryId && !l.IsSynced)
                .ToListAsync();
            Assert.Single(pendingUpdates);
            Assert.Equal("UPDATE", pendingUpdates[0].Operation);
            Assert.Equal("DEFOIL", pendingUpdates[0].StationId);

            // Case 13b: DELETE after pending UPDATE creates a DELETE tombstone log with RecordGuid (never coalesces across DELETE)
            var toDelete = await checkCtx.DsmEntries.FindAsync(entryId);
            checkCtx.DsmEntries.Remove(toDelete!);
            await checkCtx.SaveChangesAsync();

            var logs = await checkCtx.SyncChangeLogs
                .Where(l => l.TableName == "DsmEntries" && l.RecordId == entryId && !l.IsSynced)
                .OrderBy(l => l.Id)
                .ToListAsync();
            Assert.Equal(2, logs.Count);
            Assert.Equal("UPDATE", logs[0].Operation);
            Assert.Equal("DELETE", logs[1].Operation);
            Assert.Equal(remoteGuid, logs[1].RecordGuid);
        }
    }

    // ─── Test 14: Conflict cooldown suppresses redundant Syncing.../Sync conflict churn until expiry ───

    [Fact]
    public async Task Case14_ConflictCooldown_SuppressesIdenticalStatusAndLogChurnUntilExpiry()
    {
        var remoteTime = "2026-12-07T10:00:00.000000Z";
        var currentUtc = new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc);
        int remoteGetCount = 0;

        var handler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("SyncGuid=in.(") && path.Contains("/DsmEntries"))
            {
                remoteGetCount++;
                var m = Regex.Match(Uri.UnescapeDataString(path), @"SyncGuid=in\.\(([^)]+)\)");
                var guid = m.Success ? m.Groups[1].Value.Split(',')[0] : "";
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new[]
                {
                    new { SyncGuid = guid, updated_at = remoteTime, machine_id = "LAPTOP-B", station_id = "DEFOIL" }
                }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>()));
        });

        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("ORION-PRIME");
        var sp = BuildSyncServices(handler, conn, settings);

        using (var ctx = new FuelProDbContext(opt))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "Shifts", LocalId = s.ShiftId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL" });
            var d = new DsmEntry { ShiftId = s.ShiftId, DsmName = "MAULI", PumpId = 2, CreatedAt = DateTime.Now, UpdatedAt = new DateTime(2026, 12, 1, 9, 46, 39) };
            ctx.DsmEntries.Add(d);
            await ctx.SaveChangesAsync();
            ctx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = d.DsmEntryId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "DEFOIL" });
            await ctx.SaveChangesAsync();
            await ctx.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
            await ctx.Database.ExecuteSqlRawAsync($"UPDATE SyncChangeLogs SET IsSynced = 0 WHERE TableName = 'DsmEntries' AND RecordId = {d.DsmEntryId}");
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        engine.ConfigureConflictRetryForTesting(TimeSpan.FromSeconds(60), () => currentUtc);

        var emittedMessages = new List<(int Pending, string Msg)>();
        engine.SyncStatusChanged += st => emittedMessages.Add((st.PendingRecords, st.StatusMessage));

        // Cycle 1: Real conflict check hits Supabase -> emits Syncing... and Sync conflict (1 pending)
        await InvokePerformPushAsync(engine, settings, false);
        Assert.Equal(1, remoteGetCount);
        Assert.Equal(2, emittedMessages.Count);
        Assert.Equal("Syncing...", emittedMessages[0].Msg);
        Assert.StartsWith("Sync conflict (1 pending):", emittedMessages[1].Msg);

        // Cycles 2 & 3 inside active cooldown (+10s, +30s): zero Supabase calls, ZERO redundant Syncing/Sync conflict events!
        emittedMessages.Clear();
        currentUtc = currentUtc.AddSeconds(10);
        await InvokePerformPushAsync(engine, settings, false);
        currentUtc = currentUtc.AddSeconds(20);
        await InvokePerformPushAsync(engine, settings, false);

        Assert.Equal(1, remoteGetCount);
        Assert.Empty(emittedMessages);
        Assert.Equal(1, engine.CurrentStatus.PendingRecords);

        // Cycle 4 after cooldown expiry (+65s total): real check executes again (remoteGetCount increments)
        currentUtc = currentUtc.AddSeconds(35);
        await InvokePerformPushAsync(engine, settings, false);
        Assert.Equal(2, remoteGetCount);
        Assert.Contains(emittedMessages, e => e.Msg == "Syncing...");
    }

    // ─── Helper: Stateful multi-table mock Supabase server supporting upperWatermark & DsmEntryId=in.(...) ───

    private sealed class BidirectionalCloudServer
    {
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, JObject>> _tables =
            new(StringComparer.OrdinalIgnoreCase);

        public DateTime ServerUtcNow { get; set; } = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
        public Func<string, JObject, string>? UpdatedAtSelector { get; set; }
        public Func<string, JObject, (HttpStatusCode Status, string Body)?>? PostInterceptor { get; set; }
        public List<(string Table, string Query)> RecordedChildRecoveryQueries { get; } = new();

        public ConcurrentDictionary<string, JObject> Table(string tableName) =>
            _tables.GetOrAdd(tableName, _ => new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase));

        public MockHttpHandler CreateHandler() => new(HandleAsync);

        private Task<HttpResponseMessage> HandleAsync(HttpRequestMessage req, string? body)
        {
            var path = req.RequestUri!.AbsolutePath.Trim('/');
            var tableName = path.StartsWith("rest/v1/", StringComparison.OrdinalIgnoreCase)
                ? path.Substring("rest/v1/".Length)
                : path;
            var query = Uri.UnescapeDataString(req.RequestUri.Query ?? string.Empty);

            if (req.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                var incoming = JArray.Parse(body).OfType<JObject>().ToList();
                foreach (var item in incoming)
                {
                    if (PostInterceptor != null)
                    {
                        var intercepted = PostInterceptor(tableName, item);
                        if (intercepted.HasValue)
                        {
                            var interceptResp = JsonResp(intercepted.Value.Status, intercepted.Value.Body);
                            interceptResp.Headers.Date = ServerUtcNow;
                            return Task.FromResult(interceptResp);
                        }
                    }

                    var sg = item["SyncGuid"]!.ToString();
                    var clone = (JObject)item.DeepClone();
                    clone["updated_at"] = UpdatedAtSelector != null
                        ? UpdatedAtSelector(tableName, clone)
                        : ServerUtcNow.ToString(SyncTimestampHelper.UtcFormat);
                    Table(tableName)[sg] = clone;
                }

                var created = JsonResp(HttpStatusCode.Created, Array.Empty<object>());
                created.Headers.Date = ServerUtcNow;
                return Task.FromResult(created);
            }

            if (req.Method == HttpMethod.Get)
            {
                var rows = Table(tableName).Values.Select(r => (JObject)r.DeepClone()).ToList();

                var stationMatch = Regex.Match(query, @"station_id=eq\.([^&]+)");
                if (stationMatch.Success)
                {
                    var expectedStation = stationMatch.Groups[1].Value;
                    rows = rows.Where(r => string.Equals(r["station_id"]?.ToString(), expectedStation, StringComparison.OrdinalIgnoreCase)).ToList();
                }

                var syncGuidIn = Regex.Match(query, @"SyncGuid=in\.\(([^)]+)\)");
                if (syncGuidIn.Success)
                {
                    var guids = syncGuidIn.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    rows = rows.Where(r => guids.Contains(r["SyncGuid"]?.ToString() ?? "")).ToList();
                }

                var dsmEntryIn = Regex.Match(query, @"DsmEntryId=in\.\(([^)]+)\)");
                if (dsmEntryIn.Success)
                {
                    RecordedChildRecoveryQueries.Add((tableName, query));
                    var parentGuids = dsmEntryIn.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    rows = rows.Where(r => parentGuids.Contains(r["DsmEntryId"]?.ToString() ?? "")).ToList();
                }

                var gtMatch = Regex.Match(query, @"updated_at=gt\.([^&]+)");
                if (gtMatch.Success && TryParseUtc(gtMatch.Groups[1].Value, out var gtUtc))
                {
                    rows = rows.Where(r => TryParseUtc(r["updated_at"]?.ToString(), out var rowUtc) && rowUtc > gtUtc).ToList();
                }

                var lteMatch = Regex.Match(query, @"updated_at=lte\.([^&]+)");
                if (lteMatch.Success && TryParseUtc(lteMatch.Groups[1].Value, out var lteUtc))
                {
                    rows = rows.Where(r => TryParseUtc(r["updated_at"]?.ToString(), out var rowUtc) && rowUtc <= lteUtc).ToList();
                }

                rows = rows
                    .OrderBy(r => r["updated_at"]?.ToString() ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(r => r["SyncGuid"]?.ToString() ?? string.Empty, StringComparer.Ordinal)
                    .ToList();

                var resp = JsonResp(HttpStatusCode.OK, rows);
                resp.Headers.Date = ServerUtcNow;
                return Task.FromResult(resp);
            }

            var fallback = JsonResp(HttpStatusCode.OK, Array.Empty<object>());
            fallback.Headers.Date = ServerUtcNow;
            return Task.FromResult(fallback);
        }

        private static bool TryParseUtc(string? text, out DateTime utc)
        {
            utc = DateTime.MinValue;
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dto))
            {
                utc = dto.UtcDateTime;
                return true;
            }
            return false;
        }
    }

    // ─── Test 15: Staggered push across upperWatermark recovers all children & primary/slave graph on PC-B ───

    [Fact]
    public async Task Case15_StaggeredPushAcrossUpperWatermark_PrimaryAndSlaveWithAllChildren_RecoverAndMatchShiftTotalsOnComputerB()
    {
        var serverBaseUtc = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
        var cloud = new BidirectionalCloudServer
        {
            ServerUtcNow = serverBaseUtc,
            // DsmEntries get T0 (inside upperWatermark = T0+1s), whereas staggered children get T0+8s (outside upperWatermark!)
            UpdatedAtSelector = (table, _) =>
                string.Equals(table, "Shifts", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(table, "DsmEntries", StringComparison.OrdinalIgnoreCase)
                    ? serverBaseUtc.ToString(SyncTimestampHelper.UtcFormat)
                    : serverBaseUtc.AddSeconds(8).ToString(SyncTimestampHelper.UtcFormat)
        };

        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("ORION-PRIME");
        var spA = BuildSyncServices(cloud.CreateHandler(), connA, settingsA);

        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("LAPTOP-B");
        var spB = BuildSyncServices(cloud.CreateHandler(), connB, settingsB);

        // Offset SQLite IDs on PC-A (seed 5 historical rows) and PC-B (seed 2 historical rows)
        using (var ctxA = new FuelProDbContext(optA))
        {
            var histShiftA = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A", CreatedAt = DateTime.Now };
            ctxA.Shifts.Add(histShiftA);
            await ctxA.SaveChangesAsync();
            for (int i = 1; i <= 5; i++)
                ctxA.DsmEntries.Add(new DsmEntry { ShiftId = histShiftA.ShiftId, DsmName = $"OLD_A_{i}", PumpId = 1 });
            await ctxA.SaveChangesAsync();
            await ctxA.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");

            var shiftDec7 = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctxA.Shifts.Add(shiftDec7);
            await ctxA.SaveChangesAsync();

            var primary = new DsmEntry
            {
                ShiftId = shiftDec7.ShiftId,
                DsmName = "MAULI",
                PumpId = 2,
                ConnectedPumpId = 3,
                GrossSales = 4152.4m,
                TotalInDirect = 1500m,
                TotalCreditors = 200m,
                TotalCollection = 4152.4m,
                Mismatch = 0m,
                CreatedAt = new DateTime(2026, 12, 7, 14, 30, 0),
                UpdatedAt = new DateTime(2026, 12, 7, 14, 30, 0)
            };
            ctxA.DsmEntries.Add(primary);
            await ctxA.SaveChangesAsync();

            var slave = new DsmEntry
            {
                ShiftId = shiftDec7.ShiftId,
                DsmName = "MAULI",
                PumpId = 3,
                ReconciledToPumpId = primary.DsmEntryId,
                GrossSales = 2076.2m,
                CreatedAt = new DateTime(2026, 12, 7, 14, 30, 0),
                UpdatedAt = new DateTime(2026, 12, 7, 14, 30, 0)
            };
            ctxA.DsmEntries.Add(slave);
            await ctxA.SaveChangesAsync();

            ctxA.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = primary.DsmEntryId, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 120, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 },
                new NozzleReading { DsmEntryId = slave.DsmEntryId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 50, ClosingReading = 70, SaleLitres = 20, Rate = 103.81, Amount = 2076.2 });

            var pc = new PaymentCollection
            {
                DsmEntryId = primary.DsmEntryId,
                PhonePeMorning = 1500,
                CashDeposit = 2252.4,
                DynamicItemsJson = PaymentCollection.SerializeDynamicItemsJson(new[]
                {
                    new PaymentCollectionItem { CollectionTypeCode = "SBI_REDEEM", Tid = "TID1", Amount = 100, TransactionId = "tx-card-1" }
                })
            };
            ctxA.PaymentCollections.Add(pc);
            await ctxA.SaveChangesAsync();

            ctxA.PaymentCollectionItems.Add(new PaymentCollectionItem
            {
                PaymentId = pc.PaymentId,
                CollectionTypeCode = "SBI_REDEEM",
                Tid = "TID1",
                Amount = 100,
                TransactionId = "tx-card-1"
            });
            ctxA.CashDenominations.AddRange(
                new CashDenomination { DsmEntryId = primary.DsmEntryId, CashType = "Cash1", Denom500 = 4, Denom200 = 1, Denom50 = 1, TotalAmount = 2250 },
                new CashDenomination { DsmEntryId = primary.DsmEntryId, CashType = "Cash2", Denom500 = 1, TotalAmount = 500 });
            ctxA.DebitEntries.Add(new DebitEntry { DsmEntryId = primary.DsmEntryId, DebtorName = "PATIL TRANSPORT", Amount = 200 });
            ctxA.Expenses.Add(new Expense { DsmEntryId = primary.DsmEntryId, ShiftId = shiftDec7.ShiftId, Description = "Tea", Amount = 50 });
            ctxA.TestingEntries.Add(new TestingEntry { DsmEntryId = primary.DsmEntryId, FuelType = "MS-I", Litres = 1, Rate = 103.81, Amount = 103.81 });
            await ctxA.SaveChangesAsync();
        }

        using (var ctxB = new FuelProDbContext(optB))
        {
            var histShiftB = new Shift { ShiftDate = new DateTime(2026, 12, 2), ShiftType = "B", CreatedAt = DateTime.Now };
            ctxB.Shifts.Add(histShiftB);
            await ctxB.SaveChangesAsync();
            for (int i = 1; i <= 2; i++)
                ctxB.DsmEntries.Add(new DsmEntry { ShiftId = histShiftB.ShiftId, DsmName = $"OLD_B_{i}", PumpId = 1 });
            await ctxB.SaveChangesAsync();
            await ctxB.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        var engineA = spA.GetRequiredService<SyncEngine>();
        await InvokePerformPushAsync(engineA, settingsA, false);

        var engineB = spB.GetRequiredService<SyncEngine>();
        bool childrenPresentWhenDsmEventFired = false;
        void VerifyOnNotify()
        {
            using var checkNotifyCtx = new FuelProDbContext(optB);
            var mauliPrimary = checkNotifyCtx.DsmEntries.FirstOrDefault(d => d.DsmName == "MAULI" && d.ReconciledToPumpId == null);
            if (mauliPrimary != null)
            {
                var hasPc = checkNotifyCtx.PaymentCollections.Any(p => p.DsmEntryId == mauliPrimary.DsmEntryId && p.PhonePeMorning == 1500);
                var hasNozzles = checkNotifyCtx.NozzleReadings.Count(n => n.DsmEntryId == mauliPrimary.DsmEntryId) == 1;
                childrenPresentWhenDsmEventFired = hasPc && hasNozzles;
            }
        }
        DsmEntryService.DsmEntryChanged += VerifyOnNotify;
        try
        {
            await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        }
        finally
        {
            DsmEntryService.DsmEntryChanged -= VerifyOnNotify;
        }

        // Verify recovery pass queried missing children by DsmEntryId=in.(...) without waiting for another cycle
        Assert.NotEmpty(cloud.RecordedChildRecoveryQueries);
        Assert.True(childrenPresentWhenDsmEventFired, "DsmEntryChanged must fire only AFTER child recovery completes so UI never reads partial zero collections.");

        using (var verifyB = new FuelProDbContext(optB))
        {
            var repoB = new DsmEntryRepository(verifyB);
            var dec7Shift = await verifyB.Shifts.FirstAsync(s => s.ShiftDate == new DateTime(2026, 12, 7));
            var shiftEntriesRes = await repoB.GetEntriesForShiftAsync(dec7Shift.ShiftId);
            Assert.True(shiftEntriesRes.Success);
            var entries = shiftEntriesRes.Data!;
            Assert.Equal(2, entries.Count);

            var primaryB = entries.Single(e => e.ReconciledToPumpId == null);
            var slaveB = entries.Single(e => e.ReconciledToPumpId != null);
            Assert.Equal(primaryB.DsmEntryId, slaveB.ReconciledToPumpId);
            Assert.Equal(4152.4m, primaryB.TotalCollection);
            Assert.NotNull(primaryB.PaymentCollection);
            Assert.Equal(1500, primaryB.PaymentCollection!.PhonePeMorning);
            Assert.Equal(2252.4, primaryB.PaymentCollection.CashDeposit);
            Assert.Single(primaryB.PaymentCollection.Items);
            Assert.Equal(100, primaryB.PaymentCollection.Items.Single().Amount);

            Assert.Equal(2, await verifyB.CashDenominations.CountAsync(c => c.DsmEntryId == primaryB.DsmEntryId));
            Assert.Single(verifyB.NozzleReadings.Where(n => n.DsmEntryId == primaryB.DsmEntryId));
            Assert.Single(verifyB.NozzleReadings.Where(n => n.DsmEntryId == slaveB.DsmEntryId));
            Assert.Single(verifyB.DebitEntries.Where(d => d.DsmEntryId == primaryB.DsmEntryId));
            Assert.Single(verifyB.Expenses.Where(x => x.DsmEntryId == primaryB.DsmEntryId));
            Assert.Single(verifyB.TestingEntries.Where(t => t.DsmEntryId == primaryB.DsmEntryId));
        }
    }

    // ─── Test 16: Empty local PaymentCollection adopts canonical remote GUID + cleared DynamicItemsJson cleans items ───

    [Fact]
    public async Task Case16_EmptyLocalPaymentCollectionMappedToDifferentGuid_AdoptsCanonicalRemote_AndClearedDynamicItemsRemovesLocalItems()
    {
        var serverUtc = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        var cloud = new BidirectionalCloudServer { ServerUtcNow = serverUtc };
        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("LAPTOP-B");
        var spB = BuildSyncServices(cloud.CreateHandler(), connB, settingsB);

        string shiftGuid = Guid.NewGuid().ToString();
        string dsmGuid = Guid.NewGuid().ToString();
        string localPlaceholderPcGuid = Guid.NewGuid().ToString();
        string canonicalRemotePcGuid = Guid.NewGuid().ToString();

        using (var ctxB = new FuelProDbContext(optB))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "B", CreatedAt = DateTime.Now };
            ctxB.Shifts.Add(s);
            await ctxB.SaveChangesAsync();

            var d = new DsmEntry { ShiftId = s.ShiftId, DsmName = "SURESH", PumpId = 1, GrossSales = 2500m, CreatedAt = DateTime.Now, UpdatedAt = new DateTime(2026, 12, 7, 9, 0, 0) };
            ctxB.DsmEntries.Add(d);
            await ctxB.SaveChangesAsync();

            // Local empty zero placeholder PaymentCollection mapped to another GUID, already synced
            var pc = new PaymentCollection { DsmEntryId = d.DsmEntryId, CashDeposit = 0, PhonePeMorning = 0 };
            ctxB.PaymentCollections.Add(pc);
            await ctxB.SaveChangesAsync();

            ctxB.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "Shifts", LocalId = s.ShiftId, RemoteGuid = shiftGuid, StationId = "DEFOIL" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = d.DsmEntryId, RemoteGuid = dsmGuid, StationId = "DEFOIL" },
                new SyncIdMapping { TableName = "PaymentCollections", LocalId = pc.PaymentId, RemoteGuid = localPlaceholderPcGuid, StationId = "DEFOIL" });
            await ctxB.SaveChangesAsync();
            await ctxB.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        cloud.Table("Shifts")[shiftGuid] = new JObject
        {
            ["SyncGuid"] = shiftGuid, ["station_id"] = "DEFOIL", ["ShiftDate"] = "2026-12-07T00:00:00", ["ShiftType"] = "B",
            ["updated_at"] = serverUtc.AddMinutes(-5).ToString(SyncTimestampHelper.UtcFormat)
        };
        cloud.Table("DsmEntries")[dsmGuid] = new JObject
        {
            ["SyncGuid"] = dsmGuid, ["station_id"] = "DEFOIL", ["ShiftId"] = shiftGuid, ["DsmName"] = "SURESH", ["PumpId"] = 1,
            ["GrossSales"] = 2500m, ["TotalCollection"] = 2250m, ["CreatedAt"] = "2026-12-07T09:00:00",
            ["updated_at"] = serverUtc.AddMinutes(-4).ToString(SyncTimestampHelper.UtcFormat)
        };
        cloud.Table("PaymentCollections")[canonicalRemotePcGuid] = new JObject
        {
            ["SyncGuid"] = canonicalRemotePcGuid,
            ["station_id"] = "DEFOIL",
            ["DsmEntryId"] = dsmGuid,
            ["PhonePeMorning"] = 1200.0,
            ["CashDeposit"] = 800.0,
            ["DynamicItemsJson"] = PaymentCollection.SerializeDynamicItemsJson(new[]
            {
                new PaymentCollectionItem { CollectionTypeCode = "SBI_REDEEM", Tid = "TID2", Amount = 250, TransactionId = "tx-1" }
            }),
            ["updated_at"] = serverUtc.AddMinutes(-2).ToString(SyncTimestampHelper.UtcFormat)
        };

        var engineB = spB.GetRequiredService<SyncEngine>();
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        int pcId;
        using (var check1 = new FuelProDbContext(optB))
        {
            var pcs = await check1.PaymentCollections.Include(p => p.Items).ToListAsync();
            Assert.Single(pcs);
            pcId = pcs[0].PaymentId;
            Assert.Equal(1200.0, pcs[0].PhonePeMorning);
            Assert.Equal(800.0, pcs[0].CashDeposit);
            Assert.Single(pcs[0].Items);
            Assert.Equal(250.0, pcs[0].Items.Single().Amount);

            var adoptedMap = await check1.SyncIdMappings.SingleAsync(m => m.TableName == "PaymentCollections" && m.LocalId == pcId);
            Assert.Equal(canonicalRemotePcGuid, adoptedMap.RemoteGuid);
        }

        // Cycle 2: Remote clears DynamicItemsJson to "" -> local PaymentCollectionItems must be removed!
        cloud.ServerUtcNow = serverUtc.AddMinutes(5);
        cloud.Table("PaymentCollections")[canonicalRemotePcGuid]["DynamicItemsJson"] = "";
        cloud.Table("PaymentCollections")[canonicalRemotePcGuid]["updated_at"] = serverUtc.AddMinutes(3).ToString(SyncTimestampHelper.UtcFormat);

        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        using (var check2 = new FuelProDbContext(optB))
        {
            var pc2 = await check2.PaymentCollections.Include(p => p.Items).SingleAsync(p => p.PaymentId == pcId);
            Assert.Empty(pc2.Items);
            Assert.True(string.IsNullOrEmpty(pc2.DynamicItemsJson));
        }
    }

    // ─── Test 17: Bidirectional edits PC-A <-> PC-B preserve NozzleReading SyncGuids without duplicates ───

    [Fact]
    public async Task Case17_BidirectionalEdits_ComputerBToComputerAAndBack_PreservesNozzleGuidsAndAvoidsDuplicates()
    {
        var serverUtc = DateTime.UtcNow.AddMinutes(-10);
        var cloud = new BidirectionalCloudServer { ServerUtcNow = serverUtc };

        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("ORION-PRIME");
        var spA = BuildSyncServices(cloud.CreateHandler(), connA, settingsA);

        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("LAPTOP-B");
        var spB = BuildSyncServices(cloud.CreateHandler(), connB, settingsB);

        int entryIdA;
        using (var ctxA = new FuelProDbContext(optA))
        {
            var shiftA = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "C", CreatedAt = DateTime.Now };
            ctxA.Shifts.Add(shiftA);
            await ctxA.SaveChangesAsync();

            var entryA = new DsmEntry
            {
                ShiftId = shiftA.ShiftId, DsmName = "RAMESH", PumpId = 2, GrossSales = 4000m, TotalCollection = 4000m,
                CreatedAt = DateTime.Now.AddMinutes(-11), UpdatedAt = DateTime.Now.AddMinutes(-11)
            };
            ctxA.DsmEntries.Add(entryA);
            await ctxA.SaveChangesAsync();
            entryIdA = entryA.DsmEntryId;

            ctxA.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = entryIdA, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 120, SaleLitres = 20, Rate = 100, Amount = 2000 },
                new NozzleReading { DsmEntryId = entryIdA, NozzleNumber = 5, FuelType = "HSD", OpeningReading = 200, ClosingReading = 220, SaleLitres = 20, Rate = 100, Amount = 2000 });
            ctxA.PaymentCollections.Add(new PaymentCollection { DsmEntryId = entryIdA, PhonePeMorning = 500, CashDeposit = 3500 });
            ctxA.CashDenominations.Add(new CashDenomination { DsmEntryId = entryIdA, CashType = "Cash1", Denom500 = 7, TotalAmount = 3500 });
            await ctxA.SaveChangesAsync();
        }

        var engineA = spA.GetRequiredService<SyncEngine>();
        var engineB = spB.GetRequiredService<SyncEngine>();

        // A pushes -> B pulls
        await InvokePerformPushAsync(engineA, settingsA, false);
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        // Capture B's NozzleReading SyncGuids before edit
        Dictionary<int, string> nozzleGuidsBeforeEditB;
        int entryIdB;
        using (var ctxB = new FuelProDbContext(optB))
        {
            var entryB = await ctxB.DsmEntries.SingleAsync();
            entryIdB = entryB.DsmEntryId;
            var readingsB = await ctxB.NozzleReadings.Where(n => n.DsmEntryId == entryIdB).ToListAsync();
            Assert.Equal(2, readingsB.Count);
            nozzleGuidsBeforeEditB = new Dictionary<int, string>();
            foreach (var r in readingsB)
            {
                var map = await ctxB.SyncIdMappings.SingleAsync(m => m.TableName == "NozzleReadings" && m.LocalId == r.NozzleReadingId);
                nozzleGuidsBeforeEditB[r.NozzleNumber] = map.RemoteGuid;
            }

            // PC-B edits Nozzle 2 in-place via NozzleReadingRepository.SaveReadingsAsync (simulating UpdateEntry)
            var repoNozzleB = new NozzleReadingRepository(ctxB);
            var saveRes = await repoNozzleB.SaveReadingsAsync(entryIdB, new List<NozzleReading>
            {
                new() { DsmEntryId = entryIdB, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 125, SaleLitres = 25, Rate = 100, Amount = 2500 },
                new() { DsmEntryId = entryIdB, NozzleNumber = 5, FuelType = "HSD", OpeningReading = 200, ClosingReading = 220, SaleLitres = 20, Rate = 100, Amount = 2000 }
            });
            Assert.True(saveRes.Success);

            var pcB = await ctxB.PaymentCollections.SingleAsync(p => p.DsmEntryId == entryIdB);
            pcB.PhonePeMorning = 1000;
            pcB.CashDeposit = 3500;
            ctxB.CashDenominations.Add(new CashDenomination { DsmEntryId = entryIdB, CashType = "Cash2", Denom500 = 2, TotalAmount = 1000 });
            entryB.GrossSales = 4500m;
            entryB.TotalCollection = 4500m;
            entryB.UpdatedAt = DateTime.Now.AddMinutes(-5);
            await ctxB.SaveChangesAsync();

            // Verify NozzleReading SyncGuids did NOT churn on PC-B after in-place save!
            foreach (var r in await ctxB.NozzleReadings.Where(n => n.DsmEntryId == entryIdB).ToListAsync())
            {
                var mapAfter = await ctxB.SyncIdMappings.SingleAsync(m => m.TableName == "NozzleReadings" && m.LocalId == r.NozzleReadingId);
                Assert.Equal(nozzleGuidsBeforeEditB[r.NozzleNumber], mapAfter.RemoteGuid);
            }
        }

        // B pushes -> A pulls
        cloud.ServerUtcNow = serverUtc.AddMinutes(6); // Now - 4m
        await InvokePerformPushAsync(engineB, settingsB, false);
        Assert.Equal(0, engineB.CurrentStatus.PendingRecords);

        await InvokePerformPullAsync(engineA, settingsA, forcePull: true);

        using (var checkA = new FuelProDbContext(optA))
        {
            var readingsA = await checkA.NozzleReadings.Where(n => n.DsmEntryId == entryIdA).OrderBy(n => n.NozzleNumber).ToListAsync();
            Assert.Equal(2, readingsA.Count); // ZERO duplicate rows
            Assert.Equal(125, readingsA.Single(r => r.NozzleNumber == 2).ClosingReading);
            var pcA = await checkA.PaymentCollections.SingleAsync(p => p.DsmEntryId == entryIdA);
            Assert.Equal(1000, pcA.PhonePeMorning);
            Assert.Equal(2, await checkA.CashDenominations.CountAsync(c => c.DsmEntryId == entryIdA));

            // Now PC-A edits Nozzle 5 & CashDeposit back -> pushes to cloud
            var repoNozzleA = new NozzleReadingRepository(checkA);
            await repoNozzleA.SaveReadingsAsync(entryIdA, new List<NozzleReading>
            {
                new() { DsmEntryId = entryIdA, NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 125, SaleLitres = 25, Rate = 100, Amount = 2500 },
                new() { DsmEntryId = entryIdA, NozzleNumber = 5, FuelType = "HSD", OpeningReading = 200, ClosingReading = 230, SaleLitres = 30, Rate = 100, Amount = 3000 }
            });
            pcA.CashDeposit = 4500;
            var dsmA = await checkA.DsmEntries.FindAsync(entryIdA);
            dsmA!.GrossSales = 5500m;
            dsmA.TotalCollection = 5500m;
            dsmA.UpdatedAt = DateTime.Now;
            await checkA.SaveChangesAsync();
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddSeconds(5);
        await InvokePerformPushAsync(engineA, settingsA, false);
        Assert.Equal(0, engineA.CurrentStatus.PendingRecords);
        Assert.Contains(cloud.Table("NozzleReadings").Values, r => r["ClosingReading"]?.Value<double>() == 230);

        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        using (var finalB = new FuelProDbContext(optB))
        {
            var readingsB = await finalB.NozzleReadings.Where(n => n.DsmEntryId == entryIdB).OrderBy(n => n.NozzleNumber).ToListAsync();
            Assert.Equal(2, readingsB.Count);
            Assert.Equal(125, readingsB.Single(r => r.NozzleNumber == 2).ClosingReading);
            Assert.Equal(230, readingsB.Single(r => r.NozzleNumber == 5).ClosingReading);
            var pcB = await finalB.PaymentCollections.SingleAsync(p => p.DsmEntryId == entryIdB);
            Assert.Equal(1000, pcB.PhonePeMorning);
            Assert.Equal(4500, pcB.CashDeposit);
            var pendingLogsB = await finalB.SyncChangeLogs
                .Where(l => !l.IsSynced && l.TableName != "SyncIdMappings")
                .ToListAsync();
            Assert.True(pendingLogsB.Count == 0,
                $"Expected 0 operational unsynced logs on B, found {pendingLogsB.Count}: " +
                string.Join(", ", pendingLogsB.Select(l => $"{l.TableName}#{l.RecordId}:{l.Operation}")));
            Assert.Equal(0, engineB.CurrentStatus.PendingRecords);
        }
    }

    // ─── Test 18: PostgreSQL 23503 FK 409 response defers cleanly without conflict cooldown or unique-key message ───

    [Fact]
    public async Task Case18_PushForeignKey23503Violation_DefersWithoutConflictCooldownOrBogusUniqueKeyMessage()
    {
        var serverUtc = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        int nozzlePostAttempts = 0;
        var cloud = new BidirectionalCloudServer
        {
            ServerUtcNow = serverUtc,
            PostInterceptor = (table, _) =>
            {
                if (string.Equals(table, "NozzleReadings", StringComparison.OrdinalIgnoreCase))
                {
                    nozzlePostAttempts++;
                    if (nozzlePostAttempts == 1)
                    {
                        return (HttpStatusCode.Conflict,
                            "{\"code\":\"23503\",\"details\":\"Key (DsmEntryId)=(abc) is not present in table \\\"DsmEntries\\\".\",\"hint\":null,\"message\":\"insert or update on table \\\"NozzleReadings\\\" violates foreign key constraint \\\"NozzleReadings_DsmEntryId_fkey\\\"\"}");
                    }
                }
                return null;
            }
        };

        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("ORION-PRIME");
        var sp = BuildSyncServices(cloud.CreateHandler(), conn, settings);

        using (var ctx = new FuelProDbContext(opt))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 7), ShiftType = "A", CreatedAt = DateTime.Now };
            ctx.Shifts.Add(s);
            await ctx.SaveChangesAsync();
            var d = new DsmEntry { ShiftId = s.ShiftId, DsmName = "TEST", PumpId = 1, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
            ctx.DsmEntries.Add(d);
            await ctx.SaveChangesAsync();
            ctx.NozzleReadings.Add(new NozzleReading { DsmEntryId = d.DsmEntryId, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 10, ClosingReading = 20, SaleLitres = 10, Rate = 100, Amount = 1000 });
            await ctx.SaveChangesAsync();
        }

        var engine = sp.GetRequiredService<SyncEngine>();
        // Set a long conflict cooldown — 23503 must NOT trigger it!
        engine.ConfigureConflictRetryForTesting(TimeSpan.FromHours(1), () => serverUtc);

        // Cycle 1: NozzleReadings gets HTTP 409 with code 23503
        await InvokePerformPushAsync(engine, settings, false);
        Assert.Equal(1, nozzlePostAttempts);
        Assert.Equal(1, engine.CurrentStatus.PendingRecords);
        Assert.DoesNotContain("unique key", engine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sync conflict", engine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Cycle 2 immediately afterward (same serverUtc, WITHOUT advancing past 1h cooldown): retries & succeeds!
        await InvokePerformPushAsync(engine, settings, false);
        Assert.Equal(2, nozzlePostAttempts);
        Assert.Equal(0, engine.CurrentStatus.PendingRecords);
        Assert.Equal("Synced", engine.CurrentStatus.StatusMessage);
    }
}
