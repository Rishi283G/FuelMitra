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
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.AppMigration;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class MultiPcSyncAndPrintRedesignTests : IDisposable
{
    private readonly List<SqliteConnection> _connections = new();

    public MultiPcSyncAndPrintRedesignTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
    }

    public void Dispose()
    {
        FuelProDbContext.BypassTracking = false;
        PumpConfiguration.ResetToDefaults();
        foreach (var c in _connections)
        {
            try { c.Dispose(); } catch { }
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
        services.AddTransient<DuplicateResolutionService>();
        services.AddTransient<DsmHistoricalIntegrityService>();
        services.AddTransient<RecalculationMigrationService>();
        services.AddScoped<AuthService>();
        services.AddSingleton<SyncConfigService>();

        var rawHttp = new HttpClient(handler);
        services.AddSingleton(rawHttp);
        var subClient = new SupabaseHttpClient(rawHttp);
        subClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
        services.AddSingleton(subClient);
        services.AddSingleton<SyncEngine>();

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

    private static Task InvokePerformPushAsync(SyncEngine engine, SyncSettings settings)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(SyncSettings), typeof(bool) }, null)!;
        return (Task)method.Invoke(engine, new object[] { settings, false })!;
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

    private sealed class MockCloudHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> _handler;
        public MockCloudHandler(Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> handler) => _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return await _handler(request, body);
        }
    }

    private sealed class InMemoryCloudServer
    {
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, JObject>> _tables =
            new(StringComparer.OrdinalIgnoreCase);

        public DateTime ServerUtcNow { get; set; } = DateTime.UtcNow.AddMinutes(-20);

        public ConcurrentDictionary<string, JObject> Table(string tableName) =>
            _tables.GetOrAdd(tableName, _ => new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase));

        public MockCloudHandler CreateHandler() => new(HandleAsync);

        private static HttpResponseMessage JsonResp(HttpStatusCode status, object payload, DateTime serverUtc)
        {
            var resp = new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
            };
            resp.Headers.Date = serverUtc;
            return resp;
        }

        private static bool TryParseUtc(string? raw, out DateTime utc)
        {
            utc = default;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            {
                utc = dto.UtcDateTime;
                return true;
            }
            return false;
        }

        private Task<HttpResponseMessage> HandleAsync(HttpRequestMessage req, string? body)
        {
            var path = req.RequestUri!.AbsolutePath.Trim('/');
            var query = Uri.UnescapeDataString(req.RequestUri.Query ?? string.Empty);
            var tableName = path.StartsWith("rest/v1/", StringComparison.OrdinalIgnoreCase)
                ? path.Substring("rest/v1/".Length)
                : path;

            if (req.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                var incoming = JArray.Parse(body).OfType<JObject>().ToList();
                foreach (var item in incoming)
                {
                    var sg = item["SyncGuid"]!.ToString();
                    var clone = (JObject)item.DeepClone();
                    clone["updated_at"] = ServerUtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                    Table(tableName)[sg] = clone;
                }
                return Task.FromResult(JsonResp(HttpStatusCode.Created, Array.Empty<object>(), ServerUtcNow));
            }

            if (req.Method == HttpMethod.Delete)
            {
                var sgMatch = Regex.Match(query, @"SyncGuid=eq\.([^&]+)");
                if (sgMatch.Success)
                {
                    Table(tableName).TryRemove(sgMatch.Groups[1].Value, out _);
                }
                return Task.FromResult(JsonResp(HttpStatusCode.NoContent, Array.Empty<object>(), ServerUtcNow));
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

                return Task.FromResult(JsonResp(HttpStatusCode.OK, rows, ServerUtcNow));
            }

            return Task.FromResult(JsonResp(HttpStatusCode.OK, Array.Empty<object>(), ServerUtcNow));
        }
    }

    [Fact]
    public async Task ThreePc_DuplicateDebitDelete_WithOfflineDelay_RecomputesParentAndSyncsToPcB()
    {
        var cloud = new InMemoryCloudServer { ServerUtcNow = DateTime.UtcNow.AddMinutes(-30) };
        var (_, optA) = CreateInMemoryDb();
        var (connA, _) = ( _connections[^1], optA );
        var (connB, optB) = CreateInMemoryDb();

        var spA = BuildNodeServices(cloud.CreateHandler(), connA, CreateSettings("PC-A"));
        var spB = BuildNodeServices(cloud.CreateHandler(), connB, CreateSettings("PC-B"));
        var syncA = spA.GetRequiredService<SyncEngine>();
        var syncB = spB.GetRequiredService<SyncEngine>();
        var setA = await spA.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        var setB = await spB.GetRequiredService<SyncConfigService>().GetSettingsAsync();

        int duplicateDebitId;
        int parentEntryIdA;
        using (var dbA = new FuelProDbContext(optA))
        {
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 4), ShiftType = "A" };
            dbA.Shifts.Add(shift);
            await dbA.SaveChangesAsync();

            var entry = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 1,
                DsmName = "DSM ONE",
                GrossSales = 10000m,
                TotalCreditors = 11782.80m,
                TotalCollection = 11782.80m,
                Mismatch = 1782.80m
            };
            dbA.DsmEntries.Add(entry);
            await dbA.SaveChangesAsync();
            parentEntryIdA = entry.DsmEntryId;

            var d1 = new DebitEntry { DsmEntryId = entry.DsmEntryId, DebtorName = "SAIRAJ TRANSPORT", SlipNumber = "1010", VehicleNumber = "MH12AA5158", Amount = 5891.40, CreatedAt = DateTime.Now.AddMinutes(-30) };
            var d2 = new DebitEntry { DsmEntryId = entry.DsmEntryId, DebtorName = "SAIRAJ TRANSPORT", SlipNumber = "1010", VehicleNumber = "MH12AA5158", Amount = 5891.40, CreatedAt = DateTime.Now.AddMinutes(-30) };
            dbA.DebitEntries.AddRange(d1, d2);
            await dbA.SaveChangesAsync();
            duplicateDebitId = d2.DebitId;
        }

        // Sync initial state PC-A -> Cloud -> PC-B
        await InvokePerformPushAsync(syncA, setA);
        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-15);
        await InvokePerformPullAsync(syncB, setB);

        // Advance time so PC-B's SyncChangeLogs cursor is ahead of an old offline delete if CreatedAt wasn't pushed as push-time UTC
        using (var dbBCheck = new FuelProDbContext(optB))
        {
            Assert.Equal(2, await dbBCheck.DebitEntries.CountAsync());
        }

        // Delete duplicate on PC-A using DuplicateResolutionService and backdate DELETE log to simulate offline deletion 20 min before reconnect
        var dupSvcA = spA.GetRequiredService<DuplicateResolutionService>();
        var delRes = await dupSvcA.DeleteDuplicateDebitEntriesAsync(new List<int> { duplicateDebitId });
        Assert.True(delRes.Success, delRes.Error);

        using (var dbA = new FuelProDbContext(optA))
        {
            var p = await dbA.DsmEntries.SingleAsync(e => e.DsmEntryId == parentEntryIdA);
            Assert.Equal(5891.40m, p.TotalCreditors);
            Assert.Equal(5891.40m, p.TotalCollection);
            Assert.Equal(-4108.60m, p.Mismatch);

            // Simulate the delete happening 25 min offline before coming back online
            var delLog = await dbA.SyncChangeLogs.SingleAsync(l => l.TableName == "DebitEntries" && l.Operation == "DELETE" && !l.IsSynced);
            delLog.CreatedAt = DateTime.Now.AddMinutes(-25);
            await dbA.SaveChangesAsync();
        }

        // Advance cloud clock past PC-B's previous cursor and push from PC-A, then incremental pull on PC-B
        cloud.ServerUtcNow = DateTime.UtcNow;
        await InvokePerformPushAsync(syncA, setA);
        await InvokePerformPullAsync(syncB, setB);

        using (var dbB = new FuelProDbContext(optB))
        {
            var debitsB = await dbB.DebitEntries.ToListAsync();
            Assert.Single(debitsB);
            Assert.Equal(5891.40, debitsB[0].Amount, 2);

            var pB = await dbB.DsmEntries.SingleAsync();
            Assert.Equal(5891.40m, pB.TotalCreditors);
            Assert.Equal(5891.40m, pB.TotalCollection);
            Assert.Equal(-4108.60m, pB.Mismatch);
        }
    }

    [Fact]
    public async Task ThreePc_HistoricalIntegrity_DetachPump2OnPcA_SyncsToPcB_AndHealerDoesNotResurrect()
    {
        var cloud = new InMemoryCloudServer { ServerUtcNow = DateTime.UtcNow.AddMinutes(-20) };
        var (connA, optA) = CreateInMemoryDb();
        var (connB, optB) = CreateInMemoryDb();

        var spA = BuildNodeServices(cloud.CreateHandler(), connA, CreateSettings("PC-A"));
        var spB = BuildNodeServices(cloud.CreateHandler(), connB, CreateSettings("PC-B"));
        var syncA = spA.GetRequiredService<SyncEngine>();
        var syncB = spB.GetRequiredService<SyncEngine>();
        var setA = await spA.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        var setB = await spB.GetRequiredService<SyncConfigService>().GetSettingsAsync();

        var subGuid = Guid.NewGuid();
        var approvedAt = DateTime.Now.AddHours(-2);
        string entryGuid;
        int primaryIdA;

        using (var dbBSetup = new FuelProDbContext(optB))
        {
            dbBSetup.PumpMappings.AddRange(
                new PumpMapping { PumpId = 2, NozzleNumber = 5, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
                new PumpMapping { PumpId = 4, NozzleNumber = 7, FuelType = "HSD", TankName = "HSD", IsActive = true });
            await dbBSetup.SaveChangesAsync();
        }

        using (var dbA = new FuelProDbContext(optA))
        {
            dbA.PumpMappings.AddRange(
                new PumpMapping { PumpId = 2, NozzleNumber = 5, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
                new PumpMapping { PumpId = 4, NozzleNumber = 7, FuelType = "HSD", TankName = "HSD", IsActive = true });
            var shift = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "A" };
            dbA.Shifts.Add(shift);
            await dbA.SaveChangesAsync();

            var primary = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 4,
                ConnectedPumpId = 2,
                ConnectedPumpIdsJson = "[2]",
                DsmName = "AKSHAY BHISHE",
                GrossSales = 15000m,
                TotalCollection = 10000m,
                Mismatch = -5000m,
                CreatedAt = approvedAt,
                UpdatedAt = approvedAt
            };
            dbA.DsmEntries.Add(primary);
            await dbA.SaveChangesAsync();
            primaryIdA = primary.DsmEntryId;

            var slave = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 2,
                ReconciledToPumpId = primary.DsmEntryId,
                DsmName = "AKSHAY BHISHE",
                GrossSales = 5000m,
                CreatedAt = approvedAt,
                UpdatedAt = approvedAt
            };
            dbA.DsmEntries.Add(slave);
            await dbA.SaveChangesAsync();

            var realPump2 = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 2,
                DsmName = "SUVARNA SHELKE",
                GrossSales = 5000m,
                TotalCollection = 5000m,
                CreatedAt = approvedAt,
                UpdatedAt = approvedAt
            };
            dbA.DsmEntries.Add(realPump2);
            await dbA.SaveChangesAsync();

            // Primary has its own Pump 4 nozzle (10000); Pump 2 (Nozzle 5) is erroneously attached via ConnectedPumpId + bogus slave (GrossSales 15000)
            dbA.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = primary.DsmEntryId, NozzleNumber = 7, FuelType = "HSD", OpeningReading = 100, ClosingReading = 200, SaleLitres = 100, Rate = 100, Amount = 10000 },
                new NozzleReading { DsmEntryId = slave.DsmEntryId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 50, ClosingReading = 100, SaleLitres = 50, Rate = 100, Amount = 5000 },
                new NozzleReading { DsmEntryId = realPump2.DsmEntryId, NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 50, ClosingReading = 100, SaleLitres = 50, Rate = 100, Amount = 5000 }
            );
            await dbA.SaveChangesAsync();
        }

        await InvokePerformPushAsync(syncA, setA);
        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-10);
        await InvokePerformPullAsync(syncB, setB);

        using (var dbA = new FuelProDbContext(optA))
        {
            entryGuid = (await dbA.SyncIdMappings.SingleAsync(m => m.TableName == "DsmEntries" && m.LocalId == primaryIdA)).RemoteGuid;
        }

        // Seed stale DsmApprovalAudit on PC-B alleging Pump 2 (Nozzle 5) was part of original approval
        var auditJson = JsonConvert.SerializeObject(new
        {
            dsmEntrySyncGuid = entryGuid,
            readings = new[]
            {
                new { nozzleId = 7, opening = 100.0, closing = 200.0, rate = 100.0 },
                new { nozzleId = 5, opening = 50.0, closing = 100.0, rate = 100.0 }
            }
        });
        using (var dbB = new FuelProDbContext(optB))
        {
            dbB.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = subGuid,
                OriginalDataJson = auditJson,
                ApprovedDataJson = auditJson,
                ApprovedAt = approvedAt,
                Remarks = "Stale audit with Pump 2"
            });
            await dbB.SaveChangesAsync();
        }

        // Repair on PC-A via DsmHistoricalIntegrityService (DetachConnectedPumpAndRecalculate)
        var integrityA = spA.GetRequiredService<DsmHistoricalIntegrityService>();
        var scanRes = await integrityA.ScanHistoricalEntriesAsync();
        Assert.True(scanRes.Success, scanRes.Error);
        var scanA = scanRes.Data!;
        var targetFinding = scanA.Findings.FirstOrDefault(f => f.DsmEntryId == primaryIdA);
        Assert.NotNull(targetFinding);

        var execRes = await integrityA.ApplyRepairsAsync(new List<HistoricalIntegrityFinding> { targetFinding! }, dryRun: false);
        Assert.True(execRes.Success, execRes.Error);
        Assert.Equal(1, execRes.Data!.AppliedCount);

        // Verify SyncChangeLogs queued by HistoricalIntegrityService use local time semantics + DsmEntry UPDATE and slave DELETE were queued
        using (var dbA = new FuelProDbContext(optA))
        {
            var pending = await dbA.SyncChangeLogs.Where(l => !l.IsSynced).ToListAsync();
            Assert.Contains(pending, l => l.TableName == "DsmEntries" && l.Operation == "UPDATE");
            Assert.Contains(pending, l => l.TableName == "DsmEntries" && l.Operation == "DELETE");
            Assert.Contains(pending, l => l.TableName == "NozzleReadings" && l.Operation == "DELETE");
        }

        // Sync PC-A -> Cloud -> PC-B
        cloud.ServerUtcNow = DateTime.UtcNow;
        await InvokePerformPushAsync(syncA, setA);
        await InvokePerformPullAsync(syncB, setB);

        // Run startup healer on PC-B (RecalculationMigrationService) and assert it NEVER resurrects slave or Pump 2!
        var healerB = spB.GetRequiredService<RecalculationMigrationService>();
        await InvokeHealCorruptedNozzleReadingsAsync(healerB);

        using (var dbB = new FuelProDbContext(optB))
        {
            var entriesB = await dbB.DsmEntries.Include(e => e.NozzleReadings).ToListAsync();
            Assert.Equal(2, entriesB.Count); // Akshay's repaired primary + Suvarna's valid Pump 2 (bogus slave deleted & NOT resurrected)
            var akshayB = entriesB.Single(e => e.PumpId == 4);
            Assert.Null(akshayB.ConnectedPumpId);
            Assert.Equal(10000m, akshayB.GrossSales);
            Assert.Single(akshayB.NozzleReadings);
            Assert.Equal(7, akshayB.NozzleReadings.First().NozzleNumber);
        }
    }

    [Fact]
    public async Task ThreePc_AdminOlderEntryEdit_ZeroedPaymentAndOrphanSlave_ConvergesOnPcB()
    {
        var cloud = new InMemoryCloudServer { ServerUtcNow = DateTime.UtcNow.AddMinutes(-20) };
        var (connA, optA) = CreateInMemoryDb();
        var (connB, optB) = CreateInMemoryDb();

        var spA = BuildNodeServices(cloud.CreateHandler(), connA, CreateSettings("PC-A"));
        var spB = BuildNodeServices(cloud.CreateHandler(), connB, CreateSettings("PC-B"));
        var syncA = spA.GetRequiredService<SyncEngine>();
        var syncB = spB.GetRequiredService<SyncEngine>();
        var setA = await spA.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        var setB = await spB.GetRequiredService<SyncConfigService>().GetSettingsAsync();

        int shiftIdA;
        using (var dbA = new FuelProDbContext(optA))
        {
            var svcA = CreateDsmEntryService(dbA, spA);
            var res = await svcA.SaveCompleteEntryAsync(
                date: new DateTime(2026, 12, 1),
                shiftType: "A",
                dsmName: "ADMIN EDIT TEST",
                pumpId: 1,
                nozzleReadings: new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 100, ClosingReading = 120, SaleLitres = 20, Rate = 100, Amount = 2000 },
                    new() { NozzleNumber = 2, FuelType = "MS", OpeningReading = 50, ClosingReading = 60, SaleLitres = 10, Rate = 100, Amount = 1000 }
                },
                payment: new PaymentCollection { PhonePeMorning = 500, CashDeposit = 2500 },
                debits: new List<DebitEntry>(),
                testingEntries: new List<TestingEntry>(),
                expenses: new List<Expense>(),
                cashDenominations: new List<CashDenomination>
                {
                    new() { CashType = "Cash1", Denom500 = 5, TotalAmount = 2500 },
                    new() { CashType = "Cash2", TotalAmount = 0 }
                },
                connectedPumpId: 2);
            Assert.True(res.Success, res.Error);
            shiftIdA = res.Data!.ShiftId;
        }

        await InvokePerformPushAsync(syncA, setA);
        cloud.ServerUtcNow = DateTime.UtcNow.AddMinutes(-10);
        await InvokePerformPullAsync(syncB, setB);

        // Verify PC-B initially received PhonePe=500, CashDeposit=2500, and slave entry on Pump 2
        using (var dbB = new FuelProDbContext(optB))
        {
            Assert.Equal(2, await dbB.DsmEntries.CountAsync());
            var pcB = await dbB.PaymentCollections.SingleAsync(p => p.CashDeposit > 0);
            Assert.Equal(500, pcB.PhonePeMorning + pcB.PhonePeDay);
        }

        // Now Admin on PC-A edits the entry: detaches connected pump 2 and zeroes PhonePe + CashDeposit completely
        using (var dbA = new FuelProDbContext(optA))
        {
            var svcA = CreateDsmEntryService(dbA, spA);
            var existingId = await dbA.DsmEntries.Where(e => e.ShiftId == shiftIdA && e.PumpId == 1).Select(e => e.DsmEntryId).SingleAsync();
            var editRes = await svcA.SaveCompleteEntryAsync(
                date: new DateTime(2026, 12, 1),
                shiftType: "A",
                dsmName: "ADMIN EDIT TEST",
                pumpId: 1,
                nozzleReadings: new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 100, ClosingReading = 130, SaleLitres = 30, Rate = 100, Amount = 3000 }
                },
                payment: new PaymentCollection { PhonePeDay = 0, CashDeposit = 0 },
                debits: new List<DebitEntry>(),
                testingEntries: new List<TestingEntry>(),
                expenses: new List<Expense>(),
                cashDenominations: new List<CashDenomination>
                {
                    new() { CashType = "Cash1", TotalAmount = 0 },
                    new() { CashType = "Cash2", TotalAmount = 0 }
                },
                connectedPumpId: null,
                existingEntryId: existingId);
            Assert.True(editRes.Success, editRes.Error);
        }

        cloud.ServerUtcNow = DateTime.UtcNow;
        await InvokePerformPushAsync(syncA, setA);
        await InvokePerformPullAsync(syncB, setB);

        using (var dbB = new FuelProDbContext(optB))
        {
            // Orphaned slave + its children deleted, primary reading updated to 130, PaymentCollection zeroed
            var entriesB = await dbB.DsmEntries.Include(e => e.NozzleReadings).Include(e => e.PaymentCollection).ToListAsync();
            Assert.Single(entriesB);
            Assert.Null(entriesB[0].ConnectedPumpId);
            Assert.Equal(3000m, entriesB[0].GrossSales);
            Assert.Single(entriesB[0].NozzleReadings);
            Assert.Equal(130, entriesB[0].NozzleReadings.First().ClosingReading);
            Assert.Equal(0, entriesB[0].PaymentCollection!.PhonePeMorning);
            Assert.Equal(0, entriesB[0].PaymentCollection!.PhonePeDay);
            Assert.Equal(0, entriesB[0].PaymentCollection!.CashDeposit);
        }
    }

    [Fact]
    public void DsmSheetPrintTemplate_Redesign_MatchesSpaceEfficientAsymmetricLayout()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", ".."));
        var html = File.ReadAllText(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "DsmSheetPrintTemplate.html"));

        // Unified Section 2 + 2B preserved strings & omitted per-nozzle sale quantity
        Assert.Contains("Section 2B — Cumulative Fuel Sales (Assigned Pumps)", html);
        Assert.Contains("unified-sales-grid", html);
        Assert.Contains(">Noz</th>", html);
        Assert.Contains(">Opening</th>", html);
        Assert.Contains(">Closing</th>", html);
        Assert.DoesNotContain(">Sale Qty</th>", html);

        // Left half: Section 2 Nozzle Readings -> Section 3 Cash & Payments -> Section 4 Reconciliation; Right half: Section 2B -> Testing -> Debtors -> Expenses
        int leftIdx = html.IndexOf("class=\"left-col\"", StringComparison.Ordinal);
        int rightIdx = html.IndexOf("class=\"right-col\"", StringComparison.Ordinal);
        Assert.True(leftIdx > 0 && rightIdx > leftIdx);
        var leftHtml = html.Substring(leftIdx, rightIdx - leftIdx);
        var rightHtml = html.Substring(rightIdx);

        Assert.Contains("id=\"nozzleTable\"", leftHtml);
        Assert.Contains("id=\"cash1Table\"", leftHtml);
        Assert.Contains("id=\"cash2Table\"", leftHtml);
        Assert.Contains("id=\"cash3Table\"", leftHtml);
        Assert.Contains("id=\"paymentBlock\"", leftHtml);
        Assert.Contains("id=\"reconTable\"", leftHtml);
        Assert.Contains("payment-summary-pair", html);

        int cumIdx = rightHtml.IndexOf("id=\"cumulativeSection\"", StringComparison.Ordinal);
        int testIdx = rightHtml.IndexOf("id=\"testingSection\"", StringComparison.Ordinal);
        int debIdx = rightHtml.IndexOf("id=\"creditorSection\"", StringComparison.Ordinal);
        int expIdx = rightHtml.IndexOf("id=\"expenseSection\"", StringComparison.Ordinal);
        Assert.True(cumIdx >= 0 && testIdx > cumIdx && debIdx > testIdx && expIdx > debIdx);
        Assert.Contains("crTable.style.display = 'none'", html);
        Assert.Contains("mismatch-value", html);
        Assert.Contains("⚠️ Mismatch (Collection − Sales)", html);
    }

    [Fact]
    public void ShiftCycleService_ResolveShiftDisplayTimings_CalculatesAmPmCorrectlyForMorningAndDayShifts()
    {
        Assert.Equal(("08:00 AM", "08:00 PM"), ShiftCycleService.ResolveShiftDisplayTimings("A", "08:00", "08:00"));
        Assert.Equal(("06:00 AM", "02:00 PM"), ShiftCycleService.ResolveShiftDisplayTimings("A", "06:00", "14:00"));
        Assert.Equal(("08:00 PM", "08:00 AM (Next Day)"), ShiftCycleService.ResolveShiftDisplayTimings("B", "08:00", "08:00"));
        Assert.Equal(("10:00 PM", "06:00 AM (Next Day)"), ShiftCycleService.ResolveShiftDisplayTimings("C", "10:00", "06:00"));
        Assert.Equal(("08:00 AM", "08:00 PM"), ShiftCycleService.ResolveShiftDisplayTimings("A", "8:00 am", "8:00 pm"));
    }

    [Fact]
    public void DayTotalMdesReportBuilder_DynamicPumpMappingAndStockMath_AccurateAndResponsiveToRemapping()
    {
        var date = new DateTime(2026, 12, 8);
        var shiftA = new Shift { ShiftId = 1, ShiftDate = date, ShiftType = "A" };
        var shiftB = new Shift { ShiftId = 2, ShiftDate = date, ShiftType = "B" };

        // Custom dynamic Dev PumpMapping: swap Nozzle 2 onto Pump 3 (MPD 2) to verify dynamic layout sequencing
        var customMappings = new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "HSD", TankName = "HSD", IsActive = true },
            new() { PumpId = 2, NozzleNumber = 3, FuelType = "MS-I", TankName = "MS-I", IsActive = true },
            new() { PumpId = 3, NozzleNumber = 2, FuelType = "SPEED", TankName = "MS-II", IsActive = true },
            new() { PumpId = 7, NozzleNumber = 19, FuelType = "MS-I", TankName = "MS-I", IsActive = true } // No night shift
        };

        var dayEntry = new DsmEntry
        {
            DsmEntryId = 10,
            ShiftId = 1,
            Shift = shiftA,
            PumpId = 1,
            DsmName = "DSM DAY",
            GrossSales = 29500m,
            TotalCollection = 29500m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleReadingId = 1, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 1000, ClosingReading = 1120, SaleLitres = 120, Rate = 100, Amount = 12000 },
                new() { NozzleReadingId = 2, NozzleNumber = 3, FuelType = "MS-I", OpeningReading = 500, ClosingReading = 600, SaleLitres = 100, Rate = 110, Amount = 11000 },
                new() { NozzleReadingId = 3, NozzleNumber = 2, FuelType = "SPEED", OpeningReading = 200, ClosingReading = 250, SaleLitres = 50, Rate = 120, Amount = 6000 },
                new() { NozzleReadingId = 4, NozzleNumber = 19, FuelType = "MS-I", OpeningReading = 300, ClosingReading = 310, SaleLitres = 10, Rate = 110, Amount = 1100 }
            },
            TestingEntries = new List<TestingEntry>
            {
                new() { TestingId = 1, FuelType = "HSD", Litres = 20, Rate = 100, Amount = 2000 }
            },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash1", TotalAmount = 10000 },
                new() { CashType = "Cash2", TotalAmount = 5000 }
            },
            PaymentCollection = new PaymentCollection { PhonePeDay = 8000, CreditCardDay = 3500 },
            DebitEntries = new List<DebitEntry>
            {
                new() { DebtorName = "SAIRAJ", VehicleNumber = "MH12AA1111", SlipNumber = "101", Amount = 2000 }
            },
            Expenses = new List<Expense>
            {
                new() { Description = "Tea", Amount = 1000 }
            }
        };

        var nightEntry = new DsmEntry
        {
            DsmEntryId = 11,
            ShiftId = 2,
            Shift = shiftB,
            PumpId = 1,
            DsmName = "DSM NIGHT",
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleReadingId = 5, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 1120, ClosingReading = 1220, SaleLitres = 100, Rate = 100, Amount = 10000 },
                new() { NozzleReadingId = 6, NozzleNumber = 2, FuelType = "SPEED", OpeningReading = 250, ClosingReading = 280, SaleLitres = 30, Rate = 120, Amount = 3600 }
            },
            CashDenominations = new List<CashDenomination> { new() { CashType = "Cash2", TotalAmount = 13600 } },
            PaymentCollection = new PaymentCollection()
        };

        var dayImport = new AgsShiftImport
        {
            ImportDate = date,
            ShiftType = "A",
            TankStocks = new List<AgsTankStock>
            {
                new() { TankNumber = 1, FuelType = "HSD", OpeningDipMM = 100, OpeningStockLitres = 5000, ClosingDipMM = 90, ClosingStockLitres = 4910, HasPhysicalDip = true }
            }
        };

        var tankers = new List<FuelTanker>
        {
            new() { TankerDate = date, FuelType = "HSD", Quantity = 1000 }
        };

        var dayReport = new DayReportDto
        {
            DateString = "08 Dec 2026",
            StationName = "TEST STATION",
            ActualCollection = 43100,
            ExpectedCollection = 41700,
            Difference = 1400,
            Cash1 = new CashAggregateDto { GrandTotal = 10000 },
            Cash2 = new CashAggregateDto { GrandTotal = 18600 },
            Cash3 = new CashAggregateDto { GrandTotal = 0 },
            CreditorRows = new List<DebitRegisterRowDto>
            {
                new() { DsmName = "DSM DAY", DebtorName = "SAIRAJ", ChequeNo = "101", Amount = 2000 }
            }
        };

        var mdes = DayTotalMdesReportBuilder.Build(
            dayReport,
            date,
            date,
            new[] { dayEntry, nightEntry },
            customMappings,
            Array.Empty<TankDefinition>(),
            new[] { dayImport },
            tankers,
            Array.Empty<Expense>(),
            Array.Empty<CreditorRepayment>(),
            new Setting { PumpStationName = "TEST STATION", HsdRate = 100, MsIRate = 110, MsIIRate = 120 });

        // Dynamic remapping check: Nozzle 2 must appear under MPD 2 (Pump 3 & 7), NOT MPD 1 (Pump 1 & 2)
        var noz1 = mdes.NozzleRows.Single(n => n.NozzleNumber == 1);
        var noz2 = mdes.NozzleRows.Single(n => n.NozzleNumber == 2);
        var noz19 = mdes.NozzleRows.Single(n => n.NozzleNumber == 19);
        Assert.Equal("MPD 1 (Pump 1 & 2)", noz1.MpdLabel);
        Assert.Equal("MPD 2 (Pump 3 & 7)", noz2.MpdLabel);
        Assert.Equal(100, noz1.DaySale, 2); // 120 - 20 testing
        Assert.Equal(100, noz1.NightSale, 2);
        Assert.Equal(200, noz1.TotalSaleAccToMeter, 2);
        Assert.Equal(310, noz19.NightOpening, 2); // Unrun night nozzle keeps dayClosing
        Assert.Equal(310, noz19.NightClosing, 2);
        Assert.Equal(0, noz19.NightSale, 2);

        // HSD stock equation: Morning 5000 + Receipt 1000 - DaySale 100 = NightMeter 5900; NightSale 100 -> NextMorning 5800
        var hsdStock = mdes.ProductStockRows.Single(p => p.Product == "HSD");
        Assert.Equal(5000, hsdStock.MorningMeterStock, 2);
        Assert.Equal(1000, hsdStock.TodayReceipt, 2);
        Assert.Equal(100, hsdStock.DaySaleMeter, 2);
        Assert.Equal(5900, hsdStock.NightMeterStock, 2);
        Assert.Equal(100, hsdStock.NightSaleMeter, 2);
        Assert.Equal(5800, hsdStock.NextMorningMeterStock, 2);
        Assert.Equal(200, hsdStock.TotalSaleMeter, 2);

        // UI & Template checks
        var repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", ".."));
        var dayTotalXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "FuelPro.UI", "Views", "DayTotalView.xaml"));
        var mdesTemplate = File.ReadAllText(Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "DayTotalMdesPrintTemplate.html"));
        Assert.Contains("Content=\"Print\"", dayTotalXaml);
        Assert.Contains("Content=\"Print MDES\"", dayTotalXaml);
        Assert.Contains("MANAGERS DAILY DATA ENTRY SHEET (MDES)", mdesTemplate);
        Assert.Contains("@page { size: A4 landscape; margin: 0; }", mdesTemplate);
    }
}
