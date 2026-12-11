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
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.UI.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class ClientSiteAudit5IssuesAndThreeComputerTests : IDisposable
{
    private readonly List<SqliteConnection> _connections = new();

    public ClientSiteAudit5IssuesAndThreeComputerTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
    }

    public void Dispose()
    {
        FuelProDbContext.BypassTracking = false;
        PumpConfiguration.ResetToDefaults();
        foreach (var conn in _connections)
        {
            try { conn.Dispose(); } catch { }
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

    private static SyncSettings CreateSettings(string machineId, string stationId = "RASHTRA-74A837") => new()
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

    private static IServiceProvider BuildNodeServices(HttpMessageHandler handler, SqliteConnection conn, SyncSettings settings)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IUserRepository, UserRepository>();
        services.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
        services.AddTransient<INozzleReadingRepository, NozzleReadingRepository>();
        services.AddTransient<IPaymentRepository, PaymentRepository>();
        services.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
        services.AddTransient<ITestingEntryRepository, TestingEntryRepository>();
        services.AddTransient<IExpenseRepository, ExpenseRepository>();
        services.AddTransient<ICashDenominationRepository, CashDenominationRepository>();
        services.AddTransient<IShiftRepository, ShiftRepository>();
        services.AddTransient<ICreditorRepository, CreditorRepository>();
        services.AddTransient<ICreditorRepaymentRepository, CreditorRepaymentRepository>();
        services.AddTransient<IDsmProfileRepository, DsmProfileRepository>();
        services.AddTransient<IAgsImportRepository, AgsImportRepository>();
        services.AddTransient<IPumpExpenseRepository, PumpExpenseRepository>();
        services.AddTransient<IDebtorVehicleRepository, DebtorVehicleRepository>();
        services.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
        services.AddScoped<IShiftOtherCashRepository, ShiftOtherCashRepository>();
        services.AddScoped<IShiftFuelRateRepository, ShiftFuelRateRepository>();

        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        services.AddTransient<DsmEntryService>();
        services.AddScoped<AuthService>();
        services.AddSingleton<SyncConfigService>();

        var rawHttp = new HttpClient(handler);
        services.AddSingleton(rawHttp);
        var subClient = new SupabaseHttpClient(rawHttp);
        subClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
        services.AddSingleton(subClient);
        services.AddSingleton<SyncEngine>();
        services.AddTransient(sp => new SupabaseDsmService(sp.GetRequiredService<SyncConfigService>(), rawHttp));
        services.AddSingleton<DsmSubmissionPollingService>();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(settings).GetAwaiter().GetResult();
        return sp;
    }

    private static DsmEntryService CreateDsmEntryService(FuelProDbContext db, IServiceProvider sp)
        => new(
            new DsmEntryRepository(db),
            new NozzleReadingRepository(db),
            new PaymentRepository(db),
            new DebitEntryRepository(db),
            new TestingEntryRepository(db),
            new ExpenseRepository(db),
            new CashDenominationRepository(db),
            new ShiftRepository(db),
            new SettingsRepository(db),
            new DsmCalculationService(),
            new DsmPersonalDebtorRepository(db),
            sp);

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
        private readonly Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> _handler;
        public MockHttpHandler(Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> handler) => _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return await _handler(request, body);
        }
    }

    private sealed class ThreePcCloudServer
    {
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, JObject>> _tables =
            new(StringComparer.OrdinalIgnoreCase);

        public ConcurrentDictionary<string, JObject> Submissions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTime ServerUtcNow { get; set; } = DateTime.UtcNow.AddMinutes(-10);
        public bool SimulateNetworkOutage { get; set; }
        public int SyncChangeLogsMaxPageLimit { get; set; } = 500;
        public Func<HttpRequestMessage, HttpResponseMessage?>? Interceptor { get; set; }

        public ConcurrentDictionary<string, JObject> Table(string tableName) =>
            _tables.GetOrAdd(tableName, _ => new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase));

        public MockHttpHandler CreateHandler() => new(HandleAsync);

        private static HttpResponseMessage JsonResp(HttpStatusCode status, object payload) =>
            new(status) { Content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json") };

        private Task<HttpResponseMessage> HandleAsync(HttpRequestMessage req, string? body)
        {
            if (SimulateNetworkOutage)
            {
                throw new HttpRequestException("Simulated temporary network loss.");
            }

            if (Interceptor != null)
            {
                var intercepted = Interceptor(req);
                if (intercepted != null)
                {
                    return Task.FromResult(intercepted);
                }
            }

            var path = req.RequestUri!.AbsolutePath.Trim('/');
            var query = Uri.UnescapeDataString(req.RequestUri.Query ?? string.Empty);

            // Edge function dsm-submission-admin (claim & complete)
            if (path.EndsWith("functions/v1/dsm-submission-admin", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                var payload = JObject.Parse(body);
                var action = payload["action"]?.ToString();
                var subId = payload["submission_id"]?.ToString() ?? "";
                if (action == "claim" && Submissions.TryGetValue(subId, out var claimSub))
                {
                    claimSub["ProcessingStatus"] = "Claimed";
                    var resp = JsonResp(HttpStatusCode.OK, new { success = true, code = "CLAIMED", claim_token = "tok-" + subId[..8], claim_version = 1 });
                    resp.Headers.Date = ServerUtcNow;
                    return Task.FromResult(resp);
                }
                if (action == "complete" && Submissions.TryGetValue(subId, out var compSub))
                {
                    compSub["Status"] = "Approved";
                    compSub["ProcessingStatus"] = "Completed";
                    var resp = JsonResp(HttpStatusCode.OK, new { success = true, code = "COMPLETED" });
                    resp.Headers.Date = ServerUtcNow;
                    return Task.FromResult(resp);
                }
            }

            var tableName = path.StartsWith("rest/v1/", StringComparison.OrdinalIgnoreCase)
                ? path.Substring("rest/v1/".Length)
                : path;

            if (string.Equals(tableName, "DsmSubmissions", StringComparison.OrdinalIgnoreCase) && req.Method == HttpMethod.Get)
            {
                var list = Submissions.Values.Select(v => (JObject)v.DeepClone()).ToList();
                var stMatch = Regex.Match(query, @"StationId=eq\.([^&]+)");
                if (stMatch.Success)
                {
                    var st = stMatch.Groups[1].Value;
                    list = list.Where(r => string.Equals(r["StationId"]?.ToString(), st, StringComparison.OrdinalIgnoreCase)).ToList();
                }
                if (query.Contains("Status=eq.Pending", StringComparison.OrdinalIgnoreCase) ||
                    query.Contains("or=(Status.eq.Pending", StringComparison.OrdinalIgnoreCase))
                {
                    list = list.Where(r => string.Equals(r["Status"]?.ToString(), "Pending", StringComparison.OrdinalIgnoreCase)).ToList();
                }
                var resp = JsonResp(HttpStatusCode.OK, list);
                resp.Headers.Date = ServerUtcNow;
                return Task.FromResult(resp);
            }

            if (req.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                var incoming = JArray.Parse(body).OfType<JObject>().ToList();
                foreach (var item in incoming)
                {
                    var sg = item["SyncGuid"]!.ToString();
                    var clone = (JObject)item.DeepClone();
                    clone["updated_at"] = ServerUtcNow.ToString(SyncTimestampHelper.UtcFormat);
                    Table(tableName)[sg] = clone;
                }
                var created = JsonResp(HttpStatusCode.Created, Array.Empty<object>());
                created.Headers.Date = ServerUtcNow;
                return Task.FromResult(created);
            }

            if (req.Method == HttpMethod.Delete)
            {
                var sgMatch = Regex.Match(query, @"SyncGuid=eq\.([^&]+)");
                if (sgMatch.Success)
                {
                    Table(tableName).TryRemove(sgMatch.Groups[1].Value, out _);
                }
                var delResp = JsonResp(HttpStatusCode.NoContent, Array.Empty<object>());
                delResp.Headers.Date = ServerUtcNow;
                return Task.FromResult(delResp);
            }

            if (req.Method == HttpMethod.Get)
            {
                var rows = Table(tableName).Values.Select(r => (JObject)r.DeepClone()).ToList();

                var stationMatch = Regex.Match(query, @"station_id=eq\.([^&]+)");
                if (stationMatch.Success)
                {
                    var st = stationMatch.Groups[1].Value;
                    rows = rows.Where(r => string.Equals(r["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase)).ToList();
                }

                var syncGuidMatch = Regex.Match(query, @"SyncGuid=eq\.([^&]+)");
                if (syncGuidMatch.Success)
                {
                    var sg = syncGuidMatch.Groups[1].Value;
                    rows = rows.Where(r => string.Equals(r["SyncGuid"]?.ToString(), sg, StringComparison.OrdinalIgnoreCase)).ToList();
                }

                var syncGuidIn = Regex.Match(query, @"SyncGuid=in\.\(([^)]+)\)");
                if (syncGuidIn.Success)
                {
                    var guids = syncGuidIn.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    rows = rows.Where(r => guids.Contains(r["SyncGuid"]?.ToString() ?? "")).ToList();
                }

                var gtMatch = Regex.Match(query, @"updated_at=gt\.([^&]+)");
                if (gtMatch.Success && TryParseUtc(gtMatch.Groups[1].Value, out var gtUtc))
                {
                    rows = rows.Where(r => TryParseUtc(r["updated_at"]?.ToString(), out var u) && u > gtUtc).ToList();
                }

                var lteMatch = Regex.Match(query, @"updated_at=lte\.([^&]+)");
                if (lteMatch.Success && TryParseUtc(lteMatch.Groups[1].Value, out var lteUtc))
                {
                    rows = rows.Where(r => TryParseUtc(r["updated_at"]?.ToString(), out var u) && u <= lteUtc).ToList();
                }

                if (string.Equals(tableName, "SyncChangeLogs", StringComparison.OrdinalIgnoreCase))
                {
                    var tsGt = Regex.Match(query, @"Timestamp=gt\.([^&]+)");
                    if (tsGt.Success && TryParseUtc(tsGt.Groups[1].Value, out var tGtUtc))
                    {
                        rows = rows.Where(r => TryParseUtc(r["Timestamp"]?.ToString(), out var t) && t > tGtUtc).ToList();
                    }
                    var tsLte = Regex.Match(query, @"Timestamp=lte\.([^&]+)");
                    if (tsLte.Success && TryParseUtc(tsLte.Groups[1].Value, out var tLteUtc))
                    {
                        rows = rows.Where(r => TryParseUtc(r["Timestamp"]?.ToString(), out var t) && t <= tLteUtc).ToList();
                    }
                    rows = rows
                        .OrderBy(r => r["Timestamp"]?.ToString() ?? "", StringComparer.Ordinal)
                        .ThenBy(r => r["SyncGuid"]?.ToString() ?? "", StringComparer.Ordinal)
                        .ToList();
                }
                else
                {
                    rows = rows
                        .OrderBy(r => r["updated_at"]?.ToString() ?? "", StringComparer.Ordinal)
                        .ThenBy(r => r["SyncGuid"]?.ToString() ?? "", StringComparer.Ordinal)
                        .ToList();
                }

                var offsetMatch = Regex.Match(query, @"offset=(\d+)");
                int offset = offsetMatch.Success ? int.Parse(offsetMatch.Groups[1].Value) : 0;
                var limitMatch = Regex.Match(query, @"limit=(\d+)");
                int limit = limitMatch.Success ? int.Parse(limitMatch.Groups[1].Value) : 1000;
                if (string.Equals(tableName, "SyncChangeLogs", StringComparison.OrdinalIgnoreCase))
                {
                    limit = Math.Min(limit, SyncChangeLogsMaxPageLimit);
                }

                rows = rows.Skip(offset).Take(limit).ToList();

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

    private static void ConfigureStationNozzles()
    {
        PumpConfiguration.InitializeFromDb(new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 2, NozzleNumber = 2, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 3, NozzleNumber = 8, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 4, NozzleNumber = 7, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 5, NozzleNumber = 14, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 6, NozzleNumber = 17, FuelType = "MS-I", TankName = "MS-I", IsActive = true }
        });
    }

    [Fact]
    public async Task Test_ThreeComputers_FullLifecycle_CreateEditApproveDeleteRetryOfflineDeferredAndRestart()
    {
        ConfigureStationNozzles();
        var cloud = new ThreePcCloudServer { ServerUtcNow = DateTime.UtcNow.AddMinutes(-10) };

        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("BOOK-PC-A");
        using var spA = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connA, settingsA);

        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("DESKTOP-PC-B");
        using var spB = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connB, settingsB);

        var (connC, optC) = CreateInMemoryDb();
        var settingsC = CreateSettings("LAPTOP-PC-C");
        using var spC = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connC, settingsC);

        // Give each machine DIFFERENT historical SQLite primary keys so IDs never align across PCs.
        async Task SeedDifferentLocalPksAsync(DbContextOptions<FuelProDbContext> opt, int extraCount, string prefix)
        {
            using var db = new FuelProDbContext(opt);
            var oldShift = new Shift { ShiftDate = new DateTime(2026, 12, 1), ShiftType = "A", CreatedAt = DateTime.Now };
            db.Shifts.Add(oldShift);
            await db.SaveChangesAsync();
            for (int i = 0; i < extraCount; i++)
            {
                db.DsmEntries.Add(new DsmEntry { ShiftId = oldShift.ShiftId, DsmName = $"{prefix}_{i}", PumpId = 1, CreatedAt = DateTime.Now });
            }
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        await SeedDifferentLocalPksAsync(optA, 2, "HIST_A");
        await SeedDifferentLocalPksAsync(optB, 9, "HIST_B");
        await SeedDifferentLocalPksAsync(optC, 17, "HIST_C");

        var engineA = spA.GetRequiredService<SyncEngine>();
        var engineB = spB.GetRequiredService<SyncEngine>();
        var engineC = spC.GetRequiredService<SyncEngine>();

        // 1. Computer A creates DSM Entry with 2 legitimate same-amount debits (distinct SlipNumbers 1010, 1011) -> push -> B & C pull
        int entryAId;
        int shiftAId;
        using (var dbA = new FuelProDbContext(optA))
        {
            var svcA = CreateDsmEntryService(dbA, spA);

            var debits = new List<DebitEntry>
            {
                new() { DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, SlipNumber = "1010", ChequeNo = "1010", VehicleNumber = "KP 2881" },
                new() { DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, SlipNumber = "1011", ChequeNo = "1011", VehicleNumber = "RN 0115" }
            };
            var res = await svcA.SaveCompleteEntryWithContextAsync(
                dbA,
                new DateTime(2026, 12, 10),
                "A",
                "KARAN KAMBLE",
                6,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 1000, ClosingReading = 1200, SaleLitres = 200, Rate = 100, Amount = 20000 }
                },
                new PaymentCollection { CashDeposit = 754.76 },
                debits,
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 754.76 } },
                startTime: "08:00 AM",
                endTime: "08:00 PM");
            Assert.True(res.Success);
            entryAId = res.Data!.DsmEntryId;
            shiftAId = res.Data.ShiftId;
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-5);
        await InvokePerformPushAsync(engineA, settingsA);
        Assert.Equal(0, engineA.CurrentStatus.PendingRecords);

        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        string canonicalEntryAGuid;
        using (var dbA = new FuelProDbContext(optA))
            canonicalEntryAGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == entryAId)).RemoteGuid;

        // Verify both B and C received Entry A with BOTH legitimate 9,622.62 slips and identical canonical GUID
        int entryBIdForA;
        using (var dbB = new FuelProDbContext(optB))
        {
            var mapB = await dbB.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == canonicalEntryAGuid);
            entryBIdForA = mapB.LocalId;
            Assert.NotEqual(entryAId, entryBIdForA);
            Assert.Equal(2, await dbB.DebitEntries.CountAsync(d => d.DsmEntryId == entryBIdForA));
        }

        // 2. Computer B creates its own independent entry on Pump 5 (Shift B) -> syncs to A & C
        using (var dbB = new FuelProDbContext(optB))
        {
            var svcB = CreateDsmEntryService(dbB, spB);

            var resB = await svcB.SaveCompleteEntryWithContextAsync(
                dbB,
                new DateTime(2026, 12, 10),
                "B",
                "YASH SHINDE",
                5,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 14, FuelType = "MS-I", OpeningReading = 500, ClosingReading = 550, SaleLitres = 50, Rate = 100, Amount = 5000 }
                },
                new PaymentCollection { CashDeposit = 5000 },
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 5000 } },
                startTime: "08:00 PM",
                endTime: "08:00 AM (Next Day)");
            Assert.True(resB.Success);
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-2);
        await InvokePerformPushAsync(engineB, settingsB);
        await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        // 3. Computer B edits Entry A (closes nozzle at 1210 instead of 1200) -> verify edit reaches A & C without duplicate children
        using (var dbB = new FuelProDbContext(optB))
        {
            var nrB = await dbB.NozzleReadings.SingleAsync(n => n.DsmEntryId == entryBIdForA && n.NozzleNumber == 17);
            nrB.ClosingReading = 1210;
            nrB.SaleLitres = 210;
            nrB.Amount = 21000;
            var dsmB = await dbB.DsmEntries.FindAsync(entryBIdForA);
            dsmB!.GrossSales = 21000m;
            dsmB.Mismatch = dsmB.TotalCollection - 21000m;
            dsmB.UpdatedAt = DateTime.Now.AddMinutes(2);
            await dbB.SaveChangesAsync();
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddSeconds(1);
        await InvokePerformPushAsync(engineB, settingsB);
        Assert.Equal(0, engineB.CurrentStatus.PendingRecords);
        await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        using (var checkA = new FuelProDbContext(optA))
        {
            var nrA = await checkA.NozzleReadings.SingleAsync(n => n.DsmEntryId == entryAId && n.NozzleNumber == 17);
            Assert.Equal(1210, nrA.ClosingReading);
        }

        // 4. Approve submission on Computer B offline, push audit (with DsmEntrySyncGuid), reconnect & auto-heal via PollingService
        var subId = Guid.NewGuid();
        int localSubEntryBId;
        string subEntryGuid;
        using (var dbB = new FuelProDbContext(optB))
        {
            var shiftB = await dbB.Shifts.FirstAsync(s => s.ShiftType == "A");
            var approvedEntry = new DsmEntry
            {
                ShiftId = shiftB.ShiftId,
                DsmName = "NIRJALA GAVADE",
                PumpId = 3,
                GrossSales = 10000m,
                TotalCollection = 10000m,
                Mismatch = 0m,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            };
            dbB.DsmEntries.Add(approvedEntry);
            await dbB.SaveChangesAsync();
            localSubEntryBId = approvedEntry.DsmEntryId;

            dbB.NozzleReadings.Add(new NozzleReading
            {
                DsmEntryId = localSubEntryBId,
                NozzleNumber = 8,
                FuelType = "HSD",
                OpeningReading = 2000,
                ClosingReading = 2100,
                SaleLitres = 100,
                Rate = 100,
                Amount = 10000
            });
            subEntryGuid = DeterministicGuid.CreateDsmEntryGuid(subId, 3);
            dbB.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "DsmEntries",
                LocalId = localSubEntryBId,
                RemoteGuid = subEntryGuid,
                StationId = "RASHTRA-74A837"
            });
            dbB.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = subId,
                ApprovedBy = "Admin",
                ApprovedAt = DateTime.Now.AddMinutes(-5),
                OriginalDataJson = JsonConvert.SerializeObject(new { Readings = new[] { new { NozzleId = 8, OpeningReading = 2000.0, ClosingReading = 2100.0, Rate = 100.0 } } }),
                ApprovedDataJson = JsonConvert.SerializeObject(new { DsmEntryId = localSubEntryBId, DsmEntrySyncGuid = subEntryGuid, ShiftId = shiftB.ShiftId }),
                Remarks = "Approved as-is. | [Awaiting Cloud Reconciliation]"
            });
            await dbB.SaveChangesAsync();

            // Manager edits ClosingReading 2100 -> 2080 AFTER approval
            var nr = await dbB.NozzleReadings.SingleAsync(n => n.DsmEntryId == localSubEntryBId);
            nr.ClosingReading = 2080;
            nr.SaleLitres = 80;
            nr.Amount = 8000;
            approvedEntry.GrossSales = 8000m;
            approvedEntry.Mismatch = 2000m;
            approvedEntry.UpdatedAt = DateTime.Now;
            await dbB.SaveChangesAsync();
        }

        cloud.Submissions[subId.ToString()] = new JObject
        {
            ["Id"] = subId.ToString(),
            ["StationId"] = "RASHTRA-74A837",
            ["PumpId"] = 3,
            ["ShiftDate"] = "2026-12-10",
            ["ShiftType"] = "A",
            ["Status"] = "Pending",
            ["ProcessingStatus"] = "Pending",
            ["SubmittedAt"] = cloud.ServerUtcNow.ToString("o")
        };

        // 5. Simulate temporary network outage then reconnect
        cloud.SimulateNetworkOutage = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => InvokePerformPushAsync(engineB, settingsB));
        cloud.SimulateNetworkOutage = false;

        cloud.ServerUtcNow = DateTime.UtcNow.AddSeconds(5);
        await InvokePerformPushAsync(engineB, settingsB);
        await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        // Background polling auto-heal on B transitions cloud DsmSubmissions.Status -> Approved
        var pollerB = spB.GetRequiredService<DsmSubmissionPollingService>();
        await pollerB.ForceRefreshAsync(bypassThrottle: true);
        for (int waitMs = 0; waitMs < 3000 && !string.Equals(cloud.Submissions[subId.ToString()]["Status"]?.ToString(), "Approved", StringComparison.OrdinalIgnoreCase); waitMs += 50)
        {
            await Task.Delay(50);
        }
        Assert.Equal("Approved", cloud.Submissions[subId.ToString()]["Status"]?.ToString());

        // 6. Simulate a deferred conflict on PC-C (make remote UpdatedAt newer for Pump 5 entry while Crediting/Debiting still syncs)
        using (var dbC = new FuelProDbContext(optC))
        {
            var entryC5 = await dbC.DsmEntries.FirstAsync(e => e.PumpId == 5);
            entryC5.UpdatedAt = DateTime.Now.AddHours(-2);
            dbC.Entry(entryC5).State = EntityState.Modified;
            dbC.Creditors.Add(new Creditor { Name = "NEW DEBTOR PC-C", IsActive = true, CreatedAt = DateTime.Now });
            await dbC.SaveChangesAsync();
        }
        cloud.ServerUtcNow = cloud.ServerUtcNow.AddMinutes(2);
        await InvokePerformPushAsync(engineC, settingsC); // Conflict defers entryC5, while Creditor STILL pushes!
        Assert.Contains(cloud.Table("Creditors").Values, c => c["Name"]?.ToString() == "NEW DEBTOR PC-C");

        // Clear conflicting pending log on C so repeat sync checks stay clean
        using (var dbC = new FuelProDbContext(optC))
            await dbC.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");

        // 7. Repeat sync cycles + client restart simulation (RunIfNeededAsync) across A, B, C
        for (int cycle = 0; cycle < 2; cycle++)
        {
            await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
            await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
            await InvokePerformPullAsync(engineC, settingsC, forcePull: true);
        }

        foreach (var (opt, label) in new[] { (optA, "A"), (optB, "B"), (optC, "C") })
        {
            using var db = new FuelProDbContext(opt);
            var recalc = new RecalculationMigrationService(db, new DsmCalculationService());
            await recalc.RunIfNeededAsync();

            // Verify edited closing reading (2080) & (1210) survived restart cleanly without revert or ConnectedPumpId=2 mutation!
            var mapA = await db.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == canonicalEntryAGuid);
            var localEntryA = await db.DsmEntries.Include(e => e.NozzleReadings).Include(e => e.DebitEntries).SingleAsync(e => e.DsmEntryId == mapA.LocalId);
            Assert.Null(localEntryA.ConnectedPumpId);
            Assert.Equal(1210, localEntryA.NozzleReadings.Single(n => n.NozzleNumber == 17).ClosingReading);
            Assert.Equal(2, localEntryA.DebitEntries.Count);

            var mapSub = await db.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == subEntryGuid);
            var localSub = await db.DsmEntries.Include(e => e.NozzleReadings).SingleAsync(e => e.DsmEntryId == mapSub.LocalId);
            Assert.Null(localSub.ConnectedPumpId);
            Assert.Equal(2080, localSub.NozzleReadings.Single(n => n.NozzleNumber == 8).ClosingReading);

            // Cross-PC approval audit resolves without orphaned warning on A, B, and C!
            var validated = await SyncConfigService.ValidateApprovalAuditsAsync(db);
            Assert.Contains(subId, validated.Keys);
            Assert.Equal(mapSub.LocalId, validated[subId].DsmEntryId);
        }
    }

    [Fact]
    public async Task Test_Issue2_ViewShiftEntries_StaleConnectedPumpId2_WithoutSlave_ShowsSinglePumpOnly()
    {
        ConfigureStationNozzles();
        var (conn, opt) = CreateInMemoryDb();
        using var sp = (ServiceProvider)BuildNodeServices(new ThreePcCloudServer().CreateHandler(), conn, CreateSettings("BOOK"));

        int shiftId;
        using (var db = new FuelProDbContext(opt))
        {
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 9), ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();
            shiftId = shift.ShiftId;

            // 1. Standalone Pump 6 entry with stale ConnectedPumpId = 2 and ConnectedPumpIdsJson = null
            var p6 = new DsmEntry { ShiftId = shiftId, DsmName = "KARAN KAMBLE", PumpId = 6, ConnectedPumpId = 2, GrossSales = 93383.43m, TotalCollection = 93383.43m };
            // 2. True Pump 1 + Pump 2 connected group
            var p1 = new DsmEntry { ShiftId = shiftId, DsmName = "SUVARNA SHELKE", PumpId = 1, ConnectedPumpId = 2, ConnectedPumpIdsJson = "[2]", GrossSales = 50000m, TotalCollection = 50000m };
            db.DsmEntries.AddRange(p6, p1);
            await db.SaveChangesAsync();

            var p2Slave = new DsmEntry { ShiftId = shiftId, DsmName = "SUVARNA SHELKE", PumpId = 2, ReconciledToPumpId = p1.DsmEntryId, GrossSales = 20000m };
            db.DsmEntries.Add(p2Slave);
            await db.SaveChangesAsync();

            db.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = p6.DsmEntryId, NozzleNumber = 17, OpeningReading = 100, ClosingReading = 200, Amount = 93383.43 },
                new NozzleReading { DsmEntryId = p1.DsmEntryId, NozzleNumber = 1, OpeningReading = 100, ClosingReading = 400, Amount = 30000 },
                new NozzleReading { DsmEntryId = p2Slave.DsmEntryId, NozzleNumber = 2, OpeningReading = 100, ClosingReading = 300, Amount = 20000 });
            await db.SaveChangesAsync();
        }

        using var readDb = new FuelProDbContext(opt);
        var dsmSvc = CreateDsmEntryService(readDb, sp);

        var summaries = (await dsmSvc.GetShiftEntrySummariesAsync(shiftId)).Data!;
        var p6Summary = summaries.Single(s => s.PumpId == 6);
        var p1Summary = summaries.Single(s => s.PumpId == 1);

        Assert.Null(p6Summary.ConnectedPumpId);
        Assert.Equal("Pump 6", p6Summary.PumpDisplay);
        Assert.Equal(2, p1Summary.ConnectedPumpId);
        Assert.Equal("Pump 1 + Pump 2", p1Summary.PumpDisplay);
    }

    [Fact]
    public async Task Test_Issue3_DeletedDuplicateDebit_PaginatedTombstonesPreventResurrection_AndExactSlipIsolated()
    {
        ConfigureStationNozzles();
        var cloud = new ThreePcCloudServer
        {
            ServerUtcNow = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
            SyncChangeLogsMaxPageLimit = 2 // Force small page size to exercise SyncChangeLogs pagination!
        };

        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("BOOK-A");
        using var spA = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connA, settingsA);

        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("DESKTOP-B");
        using var spB = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connB, settingsB);

        var engineA = spA.GetRequiredService<SyncEngine>();
        var engineB = spB.GetRequiredService<SyncEngine>();

        int shiftAId, entryAId;
        string debitKeepGuid, debitDeleteGuid;
        using (var dbA = new FuelProDbContext(optA))
        {
            var s = new Shift { ShiftDate = new DateTime(2026, 12, 10), ShiftType = "A" };
            dbA.Shifts.Add(s);
            await dbA.SaveChangesAsync();
            shiftAId = s.ShiftId;

            var e = new DsmEntry { ShiftId = shiftAId, DsmName = "KARAN KAMBLE", PumpId = 6, GrossSales = 19245.24m, TotalCreditors = 19245.24m, TotalCollection = 19245.24m };
            dbA.DsmEntries.Add(e);
            await dbA.SaveChangesAsync();
            entryAId = e.DsmEntryId;

            var d1 = new DebitEntry { DsmEntryId = entryAId, DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, SlipNumber = "592", ChequeNo = "592", VehicleNumber = "RN 7825" };
            var d2 = new DebitEntry { DsmEntryId = entryAId, DebtorName = "SAIRAJ TRANSPORT", Amount = 9622.62, SlipNumber = "593", ChequeNo = "593", VehicleNumber = "RN 0173" };
            dbA.DebitEntries.AddRange(d1, d2);
            await dbA.SaveChangesAsync();
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-5);
        await InvokePerformPushAsync(engineA, settingsA);

        using (var dbA = new FuelProDbContext(optA))
        {
            var d1 = await dbA.DebitEntries.SingleAsync(d => d.SlipNumber == "592");
            var d2 = await dbA.DebitEntries.SingleAsync(d => d.SlipNumber == "593");
            debitDeleteGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DebitEntries" && m.LocalId == d1.DebitId)).RemoteGuid;
            debitKeepGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DebitEntries" && m.LocalId == d2.DebitId)).RemoteGuid;
            var dsmGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == entryAId)).RemoteGuid;

            // Inject a remote duplicate with DIFFERENT SyncGuid for identical Slip 592 + Vehicle RN 7825
            var dupGuid = Guid.NewGuid().ToString();
            cloud.Table("DebitEntries")[dupGuid] = new JObject
            {
                ["SyncGuid"] = dupGuid,
                ["station_id"] = "RASHTRA-74A837",
                ["DsmEntryId"] = dsmGuid,
                ["DebtorName"] = "SAIRAJ TRANSPORT",
                ["Amount"] = 9622.62,
                ["SlipNumber"] = "592",
                ["ChequeNo"] = "592",
                ["VehicleNumber"] = "RN 7825",
                ["updated_at"] = cloud.ServerUtcNow.AddSeconds(5).ToString(SyncTimestampHelper.UtcFormat)
            };
        }

        // B pulls -> receives 2 legitimate debits (592, 593), NOT 3 (the exact-duplicate SyncGuid is isolated!)
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        using (var dbB = new FuelProDbContext(optB))
        {
            Assert.Equal(2, await dbB.DebitEntries.CountAsync());
        }

        // Seed 3 historical SyncChangeLogs deletes + A deletes Slip 592 locally -> test paginated SyncChangeLogs pull (>2 per page)!
        for (int i = 0; i < 3; i++)
        {
            var g = Guid.NewGuid().ToString();
            cloud.Table("SyncChangeLogs")[g] = new JObject
            {
                ["SyncGuid"] = g,
                ["station_id"] = "RASHTRA-74A837",
                ["machine_id"] = "OTHER-PC",
                ["Operation"] = "DELETE",
                ["TableName"] = "Expenses",
                ["RecordGuid"] = Guid.NewGuid().ToString(),
                ["Timestamp"] = cloud.ServerUtcNow.AddSeconds(i + 1).ToString(SyncTimestampHelper.UtcFormat)
            };
        }

        using (var dbA = new FuelProDbContext(optA))
        {
            var d1 = await dbA.DebitEntries.SingleAsync(d => d.SlipNumber == "592");
            dbA.DebitEntries.Remove(d1);
            await dbA.SaveChangesAsync();
            Assert.True(await dbA.SyncTombstones.AnyAsync(t => t.RecordGuid == debitDeleteGuid));
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-5);
        await InvokePerformPushAsync(engineA, settingsA);
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);

        using (var dbB = new FuelProDbContext(optB))
        {
            var rem = await dbB.DebitEntries.ToListAsync();
            Assert.Single(rem);
            Assert.Equal("593", rem[0].SlipNumber);
            Assert.True(await dbB.SyncTombstones.AnyAsync(t => t.RecordGuid == debitDeleteGuid));
        }
    }

    [Fact]
    public async Task Test_Issue4_EditedClosingReadingAfterApproval_PreservedAcrossStartupHeal()
    {
        ConfigureStationNozzles();
        var (_, opt) = CreateInMemoryDb();

        int primaryId, slaveId;
        using (var db = new FuelProDbContext(opt))
        {
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 9), ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var primary = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "NIRJALA GAVADE", PumpId = 3, ConnectedPumpId = 4, GrossSales = 10000m, TotalCollection = 15000m, Mismatch = 5000m, UpdatedAt = DateTime.Now.AddHours(-10) };
            db.DsmEntries.Add(primary);
            await db.SaveChangesAsync();
            primaryId = primary.DsmEntryId;

            var slave = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "NIRJALA GAVADE", PumpId = 4, ReconciledToPumpId = primaryId, GrossSales = 20348.90m, UpdatedAt = DateTime.Now.AddHours(-10) };
            db.DsmEntries.Add(slave);
            await db.SaveChangesAsync();
            slaveId = slave.DsmEntryId;
            db.AppMeta.Add(new AppMeta { Key = "RecalcMigrationV2Done", Value = "true" });

            db.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = primaryId, NozzleNumber = 8, OpeningReading = 1000, ClosingReading = 1100, SaleLitres = 100, Rate = 100, Amount = 10000 },
                new NozzleReading { DsmEntryId = slaveId, NozzleNumber = 7, OpeningReading = 136243.56, ClosingReading = 136450.80, SaleLitres = 207.24, Rate = 98.19, Amount = 20348.90 });

            // Approval audit captured original 136550.80 10 hours ago; manager later edited slave ClosingReading to 136450.80
            db.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = Guid.NewGuid(),
                ApprovedBy = "Admin",
                ApprovedAt = DateTime.Now.AddHours(-10),
                ApprovedDataJson = JsonConvert.SerializeObject(new { DsmEntryId = primaryId }),
                OriginalDataJson = JsonConvert.SerializeObject(new
                {
                    Readings = new[]
                    {
                        new { NozzleId = 8, OpeningReading = 1000.0, ClosingReading = 1100.0, Rate = 100.0 },
                        new { NozzleId = 7, OpeningReading = 136243.56, ClosingReading = 136550.80, Rate = 98.19 }
                    }
                })
            });

            slave.UpdatedAt = DateTime.Now; // Post-approval edit timestamp
            primary.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        for (int i = 0; i < 3; i++)
        {
            using var runDb = new FuelProDbContext(opt);
            var recalc = new RecalculationMigrationService(runDb, new DsmCalculationService());
            await recalc.RunIfNeededAsync();
        }

        using (var verifyDb = new FuelProDbContext(opt))
        {
            var nr = await verifyDb.NozzleReadings.SingleAsync(n => n.DsmEntryId == slaveId && n.NozzleNumber == 7);
            Assert.Equal(136450.80, nr.ClosingReading, 2);
            Assert.Equal(0, await verifyDb.SyncChangeLogs.CountAsync(l => !l.IsSynced));
        }
    }

    [Fact]
    public void Test_Issue5_ShiftDisplayTimings_ShiftAAndShiftB_FormatCorrectAmPmForPrint()
    {
        var a = ShiftCycleService.ResolveShiftDisplayTimings("A");
        Assert.Equal("08:00 AM", a.StartTime);
        Assert.Equal("08:00 PM", a.EndTime);

        var b = ShiftCycleService.ResolveShiftDisplayTimings("B");
        Assert.Equal("08:00 PM", b.StartTime);
        Assert.Equal("08:00 AM (Next Day)", b.EndTime);

        // Historical Shift B entry saved with legacy hardcoded 08:00 AM / 08:00 PM heals on read/print
        var legacyB = ShiftCycleService.ResolveShiftDisplayTimings("B", "08:00 AM", "08:00 PM");
        Assert.Equal("08:00 PM", legacyB.StartTime);
        Assert.Equal("08:00 AM (Next Day)", legacyB.EndTime);
    }

    [Fact]
    public async Task Test_PrePkgA_StationScopedDeletePush_PreservesOtherStationMappingsAndLegacyNullMappings()
    {
        var cloud = new ThreePcCloudServer { ServerUtcNow = DateTime.UtcNow };
        var (conn, opt) = CreateInMemoryDb();
        var settings = CreateSettings("BOOK-PC-A");
        settings.StationId = "STATION-A";
        using var sp = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), conn, settings);
        var engine = sp.GetRequiredService<SyncEngine>();

        const int overlappingLocalId = 10;
        var guidA = Guid.NewGuid().ToString();
        var guidB = Guid.NewGuid().ToString();
        var legacyGuidB = Guid.NewGuid().ToString();

        using (var db = new FuelProDbContext(opt))
        {
            db.Creditors.Add(new Creditor { CreditorId = overlappingLocalId, Name = "DEBTOR-A", IsActive = true });
            await db.SaveChangesAsync();

            // Two stations sharing the same LocalId=10 plus a legacy NULL StationId mapping proven owned by STATION-B via SyncChangeLog
            db.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "Creditors", LocalId = overlappingLocalId, RemoteGuid = guidA, StationId = "STATION-A" },
                new SyncIdMapping { TableName = "Creditors", LocalId = overlappingLocalId, RemoteGuid = guidB, StationId = "STATION-B" },
                new SyncIdMapping { TableName = "Creditors", LocalId = overlappingLocalId, RemoteGuid = legacyGuidB, StationId = null });

            db.SyncChangeLogs.Add(new SyncChangeLog
            {
                TableName = "Creditors",
                RecordId = overlappingLocalId,
                RecordGuid = legacyGuidB,
                Operation = "INSERT",
                IsSynced = true,
                StationId = "STATION-B",
                MachineId = "PC-B",
                SyncGuid = Guid.NewGuid().ToString(),
                CreatedAt = DateTime.Now.AddDays(-1)
            });

            await db.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1 WHERE Operation != 'INSERT' OR RecordGuid != {0}", legacyGuidB);
            await db.SaveChangesAsync();

            cloud.Table("Creditors")[guidA] = new JObject { ["SyncGuid"] = guidA, ["station_id"] = "STATION-A", ["Name"] = "DEBTOR-A" };
            cloud.Table("Creditors")[guidB] = new JObject { ["SyncGuid"] = guidB, ["station_id"] = "STATION-B", ["Name"] = "DEBTOR-B" };

            // First simulate failed remote DELETE (HTTP 500) with local row already deleted -> mapping MUST NOT be deleted
            var cred = await db.Creditors.FindAsync(overlappingLocalId);
            db.Creditors.Remove(cred!);
            await db.SaveChangesAsync();
        }

        cloud.Interceptor = req =>
        {
            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath.Contains("Creditors", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{\"message\":\"temporary error\"}", Encoding.UTF8, "application/json")
                };
            }
            return null;
        };

        await InvokePerformPushAsync(engine, settings);
        using (var db = new FuelProDbContext(opt))
        {
            // Local row absent + remote delete failed -> ALL 3 mappings still intact
            Assert.True(await db.SyncIdMappings.AnyAsync(m => m.RemoteGuid == guidA));
            Assert.True(await db.SyncIdMappings.AnyAsync(m => m.RemoteGuid == guidB));
            Assert.True(await db.SyncIdMappings.AnyAsync(m => m.RemoteGuid == legacyGuidB));
        }

        // Now allow remote DELETE to succeed -> STATION-A's mapping is removed while STATION-B & legacy-B remain untouched
        cloud.Interceptor = null;
        await InvokePerformPushAsync(engine, settings);

        Assert.False(cloud.Table("Creditors").ContainsKey(guidA));
        Assert.True(cloud.Table("Creditors").ContainsKey(guidB));

        using (var db = new FuelProDbContext(opt))
        {
            Assert.False(await db.SyncIdMappings.AnyAsync(m => m.RemoteGuid == guidA));
            Assert.True(await db.SyncIdMappings.AnyAsync(m => m.RemoteGuid == guidB && m.StationId == "STATION-B"));
            Assert.True(await db.SyncIdMappings.AnyAsync(m => m.RemoteGuid == legacyGuidB && m.StationId == null));
        }
    }

    [Fact]
    public async Task Test_PrePkgB_DebitDuplicateIsolation_DoesNotRaiseFalseConflictOrBlockWatermark_WhilePreservingAmbiguousAndRealConflicts()
    {
        ConfigureStationNozzles();
        var cloud = new ThreePcCloudServer { ServerUtcNow = DateTime.UtcNow };
        var (conn, opt) = CreateInMemoryDb();
        var initialCursor = DateTime.UtcNow.AddHours(-2);
        var settings = CreateSettings("BOOK-PC-B");
        settings.LastPullTime = initialCursor;
        using var sp = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), conn, settings);
        var engine = sp.GetRequiredService<SyncEngine>();
        var cfg = sp.GetRequiredService<SyncConfigService>();

        var shiftGuid = DeterministicGuid.CreateCanonicalShiftGuid("RASHTRA-74A837", new DateTime(2026, 12, 10), "A");
        var dsmGuid = Guid.NewGuid().ToString();
        var canonDebitGuid = Guid.NewGuid().ToString();
        var exactDupGuid = Guid.NewGuid().ToString();
        var emptySlipAmb1 = Guid.NewGuid().ToString();
        var emptySlipAmb2 = Guid.NewGuid().ToString();
        int debitId;

        using (var db = new FuelProDbContext(opt))
        {
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 10), ShiftType = "A", CreatedAt = DateTime.Now.AddMinutes(-10) };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var dsm = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "KARAN", PumpId = 6, GrossSales = 9622.62m, TotalCollection = 9622.62m, CreatedAt = DateTime.Now.AddMinutes(-10), UpdatedAt = DateTime.Now.AddMinutes(-10) };
            db.DsmEntries.Add(dsm);
            await db.SaveChangesAsync();

            var canonDebit = new DebitEntry
            {
                DsmEntryId = dsm.DsmEntryId,
                DebtorName = "SAIRAJ TRANSPORT",
                Amount = 9622.62,
                SlipNumber = "592",
                ChequeNo = "592",
                VehicleNumber = "RN 7825",
                CreatedAt = DateTime.Now.AddMinutes(-10)
            };
            var ambEmpty1 = new DebitEntry
            {
                DsmEntryId = dsm.DsmEntryId,
                DebtorName = "SAIRAJ TRANSPORT",
                Amount = 5891.40,
                SlipNumber = null,
                ChequeNo = null,
                VehicleNumber = "5158",
                CreatedAt = DateTime.Now.AddMinutes(-10)
            };
            db.DebitEntries.AddRange(canonDebit, ambEmpty1);
            await db.SaveChangesAsync();
            debitId = canonDebit.DebitId;

            db.SyncIdMappings.AddRange(
                new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = shiftGuid, StationId = "RASHTRA-74A837" },
                new SyncIdMapping { TableName = "DsmEntries", LocalId = dsm.DsmEntryId, RemoteGuid = dsmGuid, StationId = "RASHTRA-74A837" },
                new SyncIdMapping { TableName = "DebitEntries", LocalId = canonDebit.DebitId, RemoteGuid = canonDebitGuid, StationId = "RASHTRA-74A837" },
                new SyncIdMapping { TableName = "DebitEntries", LocalId = ambEmpty1.DebitId, RemoteGuid = emptySlipAmb1, StationId = "RASHTRA-74A837" });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");

            // Cloud holds canonical debit, exact alternate-GUID duplicate, and an ambiguous empty-slip distinct entry
            cloud.Table("Shifts")[shiftGuid] = new JObject { ["SyncGuid"] = shiftGuid, ["station_id"] = "RASHTRA-74A837", ["ShiftDate"] = "2026-12-10", ["ShiftType"] = "A", ["updated_at"] = cloud.ServerUtcNow.AddMinutes(-5).ToString(SyncTimestampHelper.UtcFormat) };
            cloud.Table("DsmEntries")[dsmGuid] = new JObject { ["SyncGuid"] = dsmGuid, ["station_id"] = "RASHTRA-74A837", ["ShiftId"] = shiftGuid, ["DsmName"] = "KARAN", ["PumpId"] = 6, ["GrossSales"] = 9622.62, ["TotalCollection"] = 9622.62, ["updated_at"] = cloud.ServerUtcNow.AddMinutes(-5).ToString(SyncTimestampHelper.UtcFormat) };
            cloud.Table("DebitEntries")[canonDebitGuid] = new JObject { ["SyncGuid"] = canonDebitGuid, ["station_id"] = "RASHTRA-74A837", ["DsmEntryId"] = dsmGuid, ["DebtorName"] = "SAIRAJ TRANSPORT", ["Amount"] = 9622.62, ["SlipNumber"] = "592", ["ChequeNo"] = "592", ["VehicleNumber"] = "RN 7825", ["updated_at"] = cloud.ServerUtcNow.AddMinutes(-5).ToString(SyncTimestampHelper.UtcFormat) };
            cloud.Table("DebitEntries")[exactDupGuid] = new JObject { ["SyncGuid"] = exactDupGuid, ["station_id"] = "RASHTRA-74A837", ["DsmEntryId"] = dsmGuid, ["DebtorName"] = "SAIRAJ TRANSPORT", ["Amount"] = 9622.62, ["SlipNumber"] = "592", ["ChequeNo"] = "592", ["VehicleNumber"] = "RN 7825", ["updated_at"] = cloud.ServerUtcNow.AddSeconds(-30).ToString(SyncTimestampHelper.UtcFormat) };
            cloud.Table("DebitEntries")[emptySlipAmb2] = new JObject { ["SyncGuid"] = emptySlipAmb2, ["station_id"] = "RASHTRA-74A837", ["DsmEntryId"] = dsmGuid, ["DebtorName"] = "SAIRAJ TRANSPORT", ["Amount"] = 5891.40, ["SlipNumber"] = "", ["ChequeNo"] = "", ["VehicleNumber"] = "5158", ["updated_at"] = cloud.ServerUtcNow.AddSeconds(-30).ToString(SyncTimestampHelper.UtcFormat) };
        }

        // 1. forcePull: true -> exact duplicate isolated (NOT ConflictCount), ambiguous empty-slip preserved as distinct row, global LastPullTime advances, Pending == 0, Connected/Synced!
        await InvokePerformPullAsync(engine, settings, forcePull: true);
        var afterFirst = await cfg.GetSettingsAsync();
        Assert.Equal(0, engine.CurrentStatus.PendingRecords);
        Assert.DoesNotContain("Sync conflict", engine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(afterFirst.LastPullTime.ToUniversalTime() > initialCursor);

        using (var db = new FuelProDbContext(opt))
        {
            Assert.Equal(1, await db.DebitEntries.CountAsync(d => d.SlipNumber == "592"));
            Assert.Equal(2, await db.DebitEntries.CountAsync(d => d.Amount == 5891.40));
            Assert.False(await db.SyncIdMappings.AnyAsync(m => m.RemoteGuid == exactDupGuid));
            Assert.True(await db.SyncIdMappings.AnyAsync(m => m.LocalId == debitId && m.RemoteGuid == canonDebitGuid));
        }

        // 2. Repeat pull recreates zero duplicates and keeps Pending == 0
        cloud.ServerUtcNow = DateTime.UtcNow.AddSeconds(5);
        await InvokePerformPullAsync(engine, afterFirst, forcePull: true);
        using (var db = new FuelProDbContext(opt))
        {
            Assert.Equal(1, await db.DebitEntries.CountAsync(d => d.SlipNumber == "592"));
            Assert.Equal(2, await db.DebitEntries.CountAsync(d => d.Amount == 5891.40));
        }

        // 3. Genuine conflict: pending local edit on Slip 592 + conflicting alternate GUID -> MUST report Sync conflict & preserve LastPullTime on forcePull
        using (var db = new FuelProDbContext(opt))
        {
            var localDebit = await db.DebitEntries.FindAsync(debitId);
            localDebit!.Remarks = "Pending local edit";
            await db.SaveChangesAsync();
        }
        var watermarkBeforeConflict = (await cfg.GetSettingsAsync()).LastPullTime.ToUniversalTime();
        cloud.ServerUtcNow = DateTime.UtcNow.AddSeconds(10);
        await InvokePerformPullAsync(engine, await cfg.GetSettingsAsync(), forcePull: true);
        var afterConflict = await cfg.GetSettingsAsync();

        Assert.Contains("Sync conflict", engine.CurrentStatus.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(engine.CurrentStatus.PendingRecords >= 1);
        Assert.Equal(watermarkBeforeConflict, afterConflict.LastPullTime.ToUniversalTime());
    }

    [Fact]
    public async Task Test_PrePkgC_ThreeComputers_ConnectedPump_Deletion_CrossStationIsolation_OfflineReconnectAndRestart()
    {
        ConfigureStationNozzles();
        var cloud = new ThreePcCloudServer { ServerUtcNow = DateTime.UtcNow.AddMinutes(-10) };

        var (connA, optA) = CreateInMemoryDb();
        var settingsA = CreateSettings("BOOK-PC-A");
        using var spA = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connA, settingsA);

        var (connB, optB) = CreateInMemoryDb();
        var settingsB = CreateSettings("DESKTOP-PC-B");
        using var spB = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connB, settingsB);

        var (connC, optC) = CreateInMemoryDb();
        var settingsC = CreateSettings("LAPTOP-PC-C");
        using var spC = (ServiceProvider)BuildNodeServices(cloud.CreateHandler(), connC, settingsC);

        async Task SeedPkOffsetsAsync(DbContextOptions<FuelProDbContext> opt, int extra, string tag)
        {
            using var db = new FuelProDbContext(opt);
            var oldShift = new Shift { ShiftDate = new DateTime(2026, 12, 2), ShiftType = "A", CreatedAt = DateTime.Now };
            db.Shifts.Add(oldShift);
            await db.SaveChangesAsync();
            for (int i = 0; i < extra; i++)
                db.DsmEntries.Add(new DsmEntry { ShiftId = oldShift.ShiftId, DsmName = $"{tag}_{i}", PumpId = 3, CreatedAt = DateTime.Now });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE SyncChangeLogs SET IsSynced = 1");
        }

        await SeedPkOffsetsAsync(optA, 3, "HIST_A");
        await SeedPkOffsetsAsync(optB, 11, "HIST_B");
        await SeedPkOffsetsAsync(optC, 19, "HIST_C");

        var engineA = spA.GetRequiredService<SyncEngine>();
        var engineB = spB.GetRequiredService<SyncEngine>();
        var engineC = spC.GetRequiredService<SyncEngine>();

        // 1. Computer A creates DSM entry (Pump 6, Debit 1010 + CashDeposit) -> push -> B and C receive it
        int entryAId;
        int shiftAId;
        using (var dbA = new FuelProDbContext(optA))
        {
            var svcA = CreateDsmEntryService(dbA, spA);
            var resA = await svcA.SaveCompleteEntryWithContextAsync(
                dbA,
                new DateTime(2026, 12, 10),
                "A",
                "KARAN KAMBLE",
                6,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 17, FuelType = "MS-I", OpeningReading = 1000, ClosingReading = 1200, SaleLitres = 200, Rate = 100, Amount = 20000 }
                },
                new PaymentCollection { CashDeposit = 15000 },
                new List<DebitEntry>
                {
                    new() { DebtorName = "SAIRAJ TRANSPORT", Amount = 5000, SlipNumber = "1010", ChequeNo = "1010", VehicleNumber = "KP 2881" }
                },
                new List<TestingEntry>(),
                new List<Expense> { new() { Description = "TEA", Amount = 0 } },
                new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 15000 } },
                startTime: "08:00 AM",
                endTime: "08:00 PM");
            Assert.True(resA.Success);
            entryAId = resA.Data!.DsmEntryId;
            shiftAId = resA.Data.ShiftId;
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-5);
        await InvokePerformPushAsync(engineA, settingsA);
        await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        string entryAGuid;
        string debitGuid;
        int debitAId;
        int entryBIdForA;
        using (var dbA = new FuelProDbContext(optA))
        {
            entryAGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == entryAId)).RemoteGuid;
            var d = await dbA.DebitEntries.SingleAsync(x => x.DsmEntryId == entryAId);
            debitAId = d.DebitId;
            debitGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DebitEntries" && m.LocalId == debitAId)).RemoteGuid;

            // Add an unrelated station's overlapping LocalId mapping on A (must never be disturbed by A's delete!)
            dbA.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "DebitEntries",
                LocalId = debitAId,
                RemoteGuid = Guid.NewGuid().ToString(),
                StationId = "OTHER-STATION-999"
            });
            await dbA.SaveChangesAsync();
        }
        using (var dbB = new FuelProDbContext(optB))
        {
            entryBIdForA = (await dbB.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == entryAGuid)).LocalId;
        }

        // 2. Computer B edits Entry A (closing 1200 -> 1210, GrossSales = 21000) AND creates valid connected Pump 1 + Pump 2 entry on B
        using (var dbB = new FuelProDbContext(optB))
        {
            var nrB = await dbB.NozzleReadings.SingleAsync(n => n.DsmEntryId == entryBIdForA && n.NozzleNumber == 17);
            nrB.ClosingReading = 1210;
            nrB.SaleLitres = 210;
            nrB.Amount = 21000;
            var dsmB = await dbB.DsmEntries.FindAsync(entryBIdForA);
            dsmB!.GrossSales = 21000m;
            dsmB.Mismatch = 20000m - 21000m;
            dsmB.UpdatedAt = DateTime.Now;
            await dbB.SaveChangesAsync();

            var svcB = CreateDsmEntryService(dbB, spB);
            var connRes = await svcB.SaveCompleteEntryWithContextAsync(
                dbB,
                new DateTime(2026, 12, 10),
                "B",
                "SUVARNA SHELKE",
                1,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 400, SaleLitres = 300, Rate = 100, Amount = 30000 },
                    new() { NozzleNumber = 2, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 300, SaleLitres = 200, Rate = 100, Amount = 20000 }
                },
                new PaymentCollection { CashDeposit = 50000 },
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination> { new() { CashType = "Cash1", TotalAmount = 50000 } },
                connectedPumpId: 2,
                connectedPumpIds: new List<int> { 2 },
                startTime: "08:00 PM",
                endTime: "08:00 AM (Next Day)");
            Assert.True(connRes.Success);
        }

        cloud.ServerUtcNow = DateTime.UtcNow.AddSeconds(1);
        await InvokePerformPushAsync(engineB, settingsB);
        await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
        await InvokePerformPullAsync(engineC, settingsC, forcePull: true);

        // 3 & 6 & 7. Computer A deletes the DebitEntry while OFFLINE, unrelated station mapping stays intact, reconnect -> push -> B & C receive delete!
        using (var dbA = new FuelProDbContext(optA))
        {
            var debA = await dbA.DebitEntries.FindAsync(debitAId);
            var dsmA = await dbA.DsmEntries.FindAsync(entryAId);
            dsmA!.TotalCreditors = 0m;
            dsmA.TotalCollection = 15000m;
            dsmA.Mismatch = 15000m - 21000m;
            dsmA.UpdatedAt = DateTime.Now;
            dbA.DebitEntries.Remove(debA!);
            await dbA.SaveChangesAsync();
        }

        cloud.SimulateNetworkOutage = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => InvokePerformPushAsync(engineA, settingsA));
        cloud.SimulateNetworkOutage = false;

        cloud.ServerUtcNow = DateTime.UtcNow.AddSeconds(5);
        await InvokePerformPushAsync(engineA, settingsA);

        using (var dbA = new FuelProDbContext(optA))
        {
            // Deleting RASHTRA-74A837's mapping must leave OTHER-STATION-999 mapping intact!
            Assert.False(await dbA.SyncIdMappings.AnyAsync(m => m.RemoteGuid == debitGuid));
            Assert.True(await dbA.SyncIdMappings.AnyAsync(m => m.TableName == "DebitEntries" && m.LocalId == debitAId && m.StationId == "OTHER-STATION-999"));
        }

        // 4. B and C pull, plus repeated pull cycles never resurrect the deleted debit
        for (int cycle = 0; cycle < 2; cycle++)
        {
            await InvokePerformPullAsync(engineB, settingsB, forcePull: true);
            await InvokePerformPullAsync(engineC, settingsC, forcePull: true);
            await InvokePerformPullAsync(engineA, settingsA, forcePull: true);
        }

        // 5 & 8. Restart all three clients and assert identical financial values, connected-pump aggregation, SyncGuids, and mapping ownership!
        string expectedConnPrimaryGuid;
        using (var dbB = new FuelProDbContext(optB))
        {
            var connPrimaryB = await dbB.DsmEntries.SingleAsync(e => e.PumpId == 1 && !e.ReconciledToPumpId.HasValue);
            expectedConnPrimaryGuid = (await dbB.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == connPrimaryB.DsmEntryId)).RemoteGuid;
        }

        foreach (var (opt, pcLabel) in new[] { (optA, "PC-A"), (optB, "PC-B"), (optC, "PC-C") })
        {
            using var db = new FuelProDbContext(opt);
            var recalc = new RecalculationMigrationService(db, new DsmCalculationService());
            await recalc.RunIfNeededAsync();

            var mapA = await db.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == entryAGuid);
            var eA = await db.DsmEntries.Include(e => e.NozzleReadings).Include(e => e.DebitEntries).SingleAsync(e => e.DsmEntryId == mapA.LocalId);
            Assert.Equal(1210, eA.NozzleReadings.Single(n => n.NozzleNumber == 17).ClosingReading);
            Assert.Equal(21000m, eA.GrossSales);
            Assert.Empty(eA.DebitEntries); // Deleted debit did NOT resurrect!
            Assert.Equal("RASHTRA-74A837", mapA.StationId);

            // Connected Pump 1 + Pump 2 canonical GUID, link, and aggregated View Shift Summary match identically across A, B, and C
            var mapConnP1 = await db.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == expectedConnPrimaryGuid);
            var p1 = await db.DsmEntries.Include(e => e.Shift).SingleAsync(e => e.DsmEntryId == mapConnP1.LocalId);
            var p2 = await db.DsmEntries.SingleAsync(e => e.ReconciledToPumpId == p1.DsmEntryId && e.PumpId == 2);
            Assert.Equal(2, p1.ConnectedPumpId);
            Assert.Equal(p1.DsmEntryId, p2.ReconciledToPumpId);

            var spNode = pcLabel == "PC-A" ? spA : (pcLabel == "PC-B" ? spB : spC);
            var summarySvc = CreateDsmEntryService(db, spNode);
            var shiftB = await db.Shifts.SingleAsync(s => s.ShiftDate == new DateTime(2026, 12, 10) && s.ShiftType == "B");
            var summariesB = (await summarySvc.GetShiftEntrySummariesAsync(shiftB.ShiftId)).Data!;
            var connSummary = summariesB.Single(s => s.PumpId == 1);
            Assert.Equal("Pump 1 + Pump 2", connSummary.PumpDisplay);
            Assert.Equal(50000.0, connSummary.GrossSales, 2);
            Assert.Equal(50000.0, connSummary.TotalPaymentIn, 2);
            Assert.Equal(0.0, connSummary.Difference, 2);
        }
    }

    [Fact]
    public void Test_PrePkgD_ShiftDisplayTimings_ShiftCConfiguredAndFallback_DoesNotAssumeShiftB()
    {
        // 1. Unconfigured fallback for Shift C uses 3-shift night hours (10:00 PM - 06:00 AM Next Day), NOT Shift B's 08:00 PM - 08:00 AM
        var unconfiguredC = ShiftCycleService.ResolveShiftDisplayTimings("C");
        Assert.Equal("10:00 PM", unconfiguredC.StartTime);
        Assert.Equal("06:00 AM (Next Day)", unconfiguredC.EndTime);

        // Legacy Shift A hardcoded values stored erroneously on Shift C heal to Shift C's fallback (not Shift B's)
        var legacyC = ShiftCycleService.ResolveShiftDisplayTimings("C", "08:00 AM", "08:00 PM");
        Assert.Equal("10:00 PM", legacyC.StartTime);
        Assert.Equal("06:00 AM (Next Day)", legacyC.EndTime);

        // 2. Explicit configured timings override fallback for A, B, and C
        var configured = new Dictionary<string, (string StartTime, string EndTime)>
        {
            ["A"] = ("06:00 AM", "02:00 PM"),
            ["B"] = ("02:00 PM", "10:00 PM"),
            ["C"] = ("10:00 PM", "06:00 AM (Next Day)")
        };
        Assert.Equal(("06:00 AM", "02:00 PM"), ShiftCycleService.ResolveShiftDisplayTimings("A", null, null, null, configured));
        Assert.Equal(("02:00 PM", "10:00 PM"), ShiftCycleService.ResolveShiftDisplayTimings("B", "08:00 AM", "08:00 PM", null, configured));
        Assert.Equal(("10:00 PM", "06:00 AM (Next Day)"), ShiftCycleService.ResolveShiftDisplayTimings("C", null, null, null, configured));

        // 3. Valid custom stored timings on an entry are preserved
        Assert.Equal(("09:00 PM", "05:00 AM (Next Day)"), ShiftCycleService.ResolveShiftDisplayTimings("C", "09:00 PM", "05:00 AM (Next Day)"));

        // 4. Configured ShiftTiming_C via IFeatureToggleService (AppFeatureSettings)
        var (connCfg, optCfg) = CreateInMemoryDb();
        using (var dbCfg = new FuelProDbContext(optCfg))
        {
            dbCfg.AppFeatureSettings.Add(new AppFeatureSetting
            {
                FeatureKey = "ShiftTiming_C",
                DisplayName = "11:00 PM - 07:00 AM (Next Day)",
                Category = "Station",
                TargetRole = "Global",
                IsEnabled = true,
                DisplayOrder = 10
            });
            dbCfg.SaveChanges();
        }
        using var spCfg = (ServiceProvider)BuildNodeServices(new ThreePcCloudServer().CreateHandler(), connCfg, CreateSettings("CFG-PC"));
        var toggles = spCfg.GetRequiredService<IFeatureToggleService>();
        Assert.Equal(("11:00 PM", "07:00 AM (Next Day)"), ShiftCycleService.ResolveShiftDisplayTimings("C", null, null, toggles));

        // 5. Shift-cycle progression remains completely unchanged
        var cycle = new ShiftCycleService();
        Assert.Equal((new DateTime(2026, 12, 9), "C"), cycle.GetPreviousShift(new DateTime(2026, 12, 10), "A"));
        Assert.Equal((new DateTime(2026, 12, 10), "A"), cycle.GetPreviousShift(new DateTime(2026, 12, 10), "B"));
        Assert.Equal((new DateTime(2026, 12, 10), "B"), cycle.GetPreviousShift(new DateTime(2026, 12, 10), "C"));
    }
}
