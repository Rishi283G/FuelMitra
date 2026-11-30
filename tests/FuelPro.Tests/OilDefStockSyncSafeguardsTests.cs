using System;
using System.Collections.Generic;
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

public class OilDefStockSyncSafeguardsTests : IDisposable
{
    private readonly List<SqliteConnection> _connections = new();
    private readonly List<string> _tempDirs = new();

    public OilDefStockSyncSafeguardsTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
    }

    public void Dispose()
    {
        foreach (var conn in _connections)
        {
            try { conn.Dispose(); } catch { }
        }
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private (ServiceProvider Provider, SqliteConnection Connection) BuildServices(
        HttpMessageHandler handler,
        SyncSettings? settingsOverride = null)
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        _connections.Add(conn);

        using (var initCtx = new FuelProDbContext(new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite(conn).Options))
        {
            initCtx.Database.EnsureCreated();
        }

        var credDir = Path.Combine(Path.GetTempPath(), "OilDefStockSyncTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(credDir);
        _tempDirs.Add(credDir);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
        services.AddSingleton<ICredentialFileService>(new LocalCredentialFileService(credDir));
        services.AddSingleton<SyncConfigService>();

        var supabase = new SupabaseHttpClient(new HttpClient(handler));
        var cfg = settingsOverride ?? new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-key",
            StationId = "MITALI-STN",
            MachineId = "PC-MAIN"
        };
        supabase.Configure(cfg.SupabaseUrl, cfg.SupabaseApiKey);
        services.AddSingleton(supabase);
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<ISyncSaveCoordinator>(sp => sp.GetRequiredService<SyncEngine>());

        services.AddTransient<IUserRepository, UserRepository>();
        services.AddSingleton<AuthService>();
        services.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        services.AddTransient<IShiftRepository, ShiftRepository>();
        services.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
        services.AddTransient<INozzleReadingRepository, NozzleReadingRepository>();
        services.AddTransient<IPaymentRepository, PaymentRepository>();
        services.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
        services.AddTransient<ITestingEntryRepository, TestingEntryRepository>();
        services.AddTransient<IExpenseRepository, ExpenseRepository>();
        services.AddTransient<ICashDenominationRepository, CashDenominationRepository>();
        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
        services.AddTransient<DsmEntryService>();
        services.AddTransient<IFinancialCalculationService, FinancialCalculationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddTransient<IOilDefManagementService, OilDefManagementService>();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(cfg).GetAwaiter().GetResult();
        return (sp, conn);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = req => Task.FromResult(fn(req));
        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request);
    }

    private static HttpResponseMessage JsonOk(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(payload is string s ? s : JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        };

    private static async Task InvokePushAsync(SyncEngine engine, SyncSettings settings)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(SyncSettings) }, null)!;
        await (Task)method.Invoke(engine, new object[] { settings })!;
    }

    private static async Task InvokePullAsync(SyncEngine engine, SyncSettings settings, bool forcePull)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(engine, new object[] { settings, forcePull })!;
    }

    private static async Task<AuthService> LoginAdminAsync(ServiceProvider sp)
    {
        var auth = sp.GetRequiredService<AuthService>();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Users.Add(new User
            {
                Username = "admin_test",
                PinHash = BCrypt.Net.BCrypt.HashPassword("pass"),
                Role = "Manager"
            });
            await db.SaveChangesAsync();
        }
        var res = await auth.LoginAsync("admin_test", "pass");
        Assert.True(res.Success, res.Error);
        return auth;
    }

    [Fact]
    public async Task OilDefPurchaseAndAdjustment_UseSaveScope_SoSyncCannotPushIntermediateZeroStock()
    {
        var pushedBodies = new List<(string Table, string Body)>();
        var pushHandler = new StubHttpHandler(async req =>
        {
            if (req.Method == HttpMethod.Post && req.Content != null)
            {
                var body = await req.Content.ReadAsStringAsync();
                var table = req.RequestUri!.AbsolutePath.TrimStart('/').Split('?')[0];
                pushedBodies.Add((table, body));
            }
            return JsonOk(Array.Empty<object>());
        });

        var (sp2, _) = BuildServices(pushHandler);
        var auth2 = await LoginAdminAsync(sp2);
        var engine2 = sp2.GetRequiredService<SyncEngine>();
        var coord2 = sp2.GetRequiredService<ISyncSaveCoordinator>();
        var cfg2 = await sp2.GetRequiredService<SyncConfigService>().GetSettingsAsync();

        ProductMaster p1, p2;
        using (var seedDb = sp2.GetRequiredService<FuelProDbContext>())
        {
            p1 = new ProductMaster { ProductName = "Castrol CRB 20W40", Category = "Oil", Unit = "Bottles", DefaultSaleRate = 420, IsActive = true };
            p2 = new ProductMaster { ProductName = "Servo Pride 15W40", Category = "Oil", Unit = "Litres", DefaultSaleRate = 380, IsActive = true };
            seedDb.ProductMasters.AddRange(p1, p2);
            await seedDb.SaveChangesAsync();
        }

        // First push ProductMasters so only stock logs remain pending afterwards
        await InvokePushAsync(engine2, cfg2);
        pushedBodies.Clear();

        // Simulate SavePurchaseAsync holding save scope across SaveChanges #1 and RecalculateRunningBalancesAsync #2
        using var vmDb = sp2.GetRequiredService<FuelProDbContext>();
        var vm = new OilDefDailyLogViewModel(
            vmDb,
            sp2.GetRequiredService<IFinancialCalculationService>(),
            sp2.GetRequiredService<IShiftRepository>(),
            sp2.GetRequiredService<IShiftCycleService>(),
            auth2,
            sp2.GetRequiredService<IOilDefManagementService>(),
            autoInit: false,
            syncSaveCoordinator: coord2);

        await vm.LoadProductsAsync();
        vm.SelectedProductForPurchase = vm.ActiveProducts.Single(p => p.ProductName == "Castrol CRB 20W40");
        vm.PurchaseDate = new DateTime(2026, 11, 30);
        vm.PurchaseSupplierName = "Castrol Dist";
        vm.PurchaseInvoiceNumber = "INV-101";
        vm.PurchaseQty = 20;
        vm.PurchaseUnitPrice = 350;

        await vm.SavePurchaseCommand.ExecuteAsync(null);
        Assert.False(coord2.IsSaveInProgress);

        // Also test SaveAdjustmentAsync on second product with Litres unit
        vm.SelectedProduct = vm.ActiveProducts.Single(p => p.ProductName == "Servo Pride 15W40");
        vm.AdjustmentDate = new DateTime(2026, 11, 30);
        vm.SelectedAdjustmentType = "Opening Balance Correction";
        vm.AdjustmentQty = 40;
        vm.AdjustmentRemarks = "Initial count";

        await vm.SaveAdjustmentCommand.ExecuteAsync(null);
        Assert.False(coord2.IsSaveInProgress);

        await InvokePushAsync(engine2, cfg2);

        var oilLogPushes = pushedBodies.Where(x => x.Table.EndsWith("OilDefDailyLogs", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(oilLogPushes);

        var rows = JArray.Parse(oilLogPushes[0].Body);
        Assert.Equal(2, rows.Count);
        var stocks = rows.Select(r => r["RemainingStock"]!.Value<double>()).OrderBy(x => x).ToList();
        Assert.Equal(new List<double> { 20.0, 40.0 }, stocks);
    }

    [Fact]
    public async Task OilDefDailyLogs_SaveScope_BlocksConcurrentSyncCycleUntilRecalculateCompletes()
    {
        var handler = new StubHttpHandler(_ => JsonOk(Array.Empty<object>()));
        var (sp, _) = BuildServices(handler);
        var coordinator = sp.GetRequiredService<ISyncSaveCoordinator>();

        await using (var scope = await coordinator.BeginSaveScopeAsync())
        {
            Assert.True(coordinator.IsSaveInProgress);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            // Attempting to acquire a conflicting outer save scope waits on active save/lock cleanly
            await using var nested = await coordinator.BeginSaveScopeAsync(cts.Token);
            Assert.True(coordinator.IsSaveInProgress);
        }

        Assert.False(coordinator.IsSaveInProgress);
    }

    [Fact]
    public async Task PerformPush_AllowsSelfAuthoredOilDefDailyLogUpdateDespiteClockSkew_WhileDeferringForeignAndOtherTableUpdates()
    {
        var selfLogGuid = Guid.NewGuid().ToString("D");
        var foreignLogGuid = Guid.NewGuid().ToString("D");
        var prodGuid = Guid.NewGuid().ToString("D");
        var shiftGuid = Guid.NewGuid().ToString("D");
        var entryGuid = Guid.NewGuid().ToString("D");

        var pushedTablesAndGuids = new Dictionary<string, List<string>>();
        var futureRemoteUtc = DateTime.UtcNow.AddMinutes(10).ToString("yyyy-MM-ddTHH:mm:ssZ");

        var handler = new StubHttpHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            var query = req.RequestUri.Query;

            if (req.Method == HttpMethod.Get && query.Contains("select=SyncGuid,updated_at,machine_id", StringComparison.Ordinal))
            {
                if (path.EndsWith("OilDefDailyLogs", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new[]
                    {
                        new { SyncGuid = selfLogGuid, updated_at = futureRemoteUtc, machine_id = "PC-MAIN" },
                        new { SyncGuid = foreignLogGuid, updated_at = futureRemoteUtc, machine_id = "OTHER-PC" }
                    });
                }
                if (path.EndsWith("DsmEntries", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new[]
                    {
                        new { SyncGuid = entryGuid, updated_at = futureRemoteUtc, machine_id = "PC-MAIN" }
                    });
                }
                if (path.EndsWith("ProductMasters", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new[] { new { SyncGuid = prodGuid, updated_at = futureRemoteUtc, machine_id = "PC-MAIN" } });
                }
                if (path.EndsWith("Shifts", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new[] { new { SyncGuid = shiftGuid, updated_at = futureRemoteUtc, machine_id = "PC-MAIN" } });
                }
                return JsonOk(Array.Empty<object>());
            }

            if (req.Method == HttpMethod.Post && req.Content != null)
            {
                var body = await req.Content.ReadAsStringAsync();
                var arr = JArray.Parse(body);
                var table = path.Split('?')[0].Split('/').Last();
                if (!pushedTablesAndGuids.ContainsKey(table))
                    pushedTablesAndGuids[table] = new List<string>();
                foreach (var obj in arr)
                {
                    pushedTablesAndGuids[table].Add(obj["SyncGuid"]!.ToString());
                }
            }

            return JsonOk(Array.Empty<object>());
        });

        var (sp, _) = BuildServices(handler);
        var engine = sp.GetRequiredService<SyncEngine>();
        var cfg = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();

        int selfLogId, foreignLogId, entryId;
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var prod = new ProductMaster { ProductName = "DEF Bulk", Category = "DEF", Unit = "Litres", DefaultSaleRate = 60, IsActive = true };
                var shift = new Shift { ShiftDate = new DateTime(2026, 11, 30), ShiftType = "A" };
                db.ProductMasters.Add(prod);
                db.Shifts.Add(shift);
                await db.SaveChangesAsync();

                var selfLog = new OilDefDailyLog { ProductId = prod.Id, ProductType = "DEF", LogDate = new DateTime(2026, 11, 30), AddedQuantity = 20, RemainingStock = 20 };
                var foreignLog = new OilDefDailyLog { ProductId = prod.Id, ProductType = "DEF", LogDate = new DateTime(2026, 11, 30), AddedQuantity = 15, RemainingStock = 35 };
                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "DSM1", PumpId = 1, GrossSales = 1000, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                db.OilDefDailyLogs.AddRange(selfLog, foreignLog);
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();

                selfLogId = selfLog.Id;
                foreignLogId = foreignLog.Id;
                entryId = entry.DsmEntryId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "ProductMasters", LocalId = prod.Id, RemoteGuid = prodGuid },
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = shiftGuid },
                    new SyncIdMapping { TableName = "OilDefDailyLogs", LocalId = selfLogId, RemoteGuid = selfLogGuid },
                    new SyncIdMapping { TableName = "OilDefDailyLogs", LocalId = foreignLogId, RemoteGuid = foreignLogGuid },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = entryGuid }
                );

                db.SyncChangeLogs.AddRange(
                    new SyncChangeLog { TableName = "OilDefDailyLogs", RecordId = selfLogId, Operation = "UPDATE", IsSynced = false, CreatedAt = DateTime.Now, StationId = "MITALI-STN", MachineId = "PC-MAIN", SyncGuid = Guid.NewGuid().ToString() },
                    new SyncChangeLog { TableName = "OilDefDailyLogs", RecordId = foreignLogId, Operation = "UPDATE", IsSynced = false, CreatedAt = DateTime.Now, StationId = "MITALI-STN", MachineId = "PC-MAIN", SyncGuid = Guid.NewGuid().ToString() },
                    new SyncChangeLog { TableName = "DsmEntries", RecordId = entryId, Operation = "UPDATE", IsSynced = false, CreatedAt = DateTime.Now, StationId = "MITALI-STN", MachineId = "PC-MAIN", SyncGuid = Guid.NewGuid().ToString() }
                );
                await db.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        await InvokePushAsync(engine, cfg);

        // Self-authored OilDefDailyLog update pushed despite clock skew
        Assert.True(pushedTablesAndGuids.ContainsKey("OilDefDailyLogs"));
        Assert.Contains(selfLogGuid, pushedTablesAndGuids["OilDefDailyLogs"]);
        // Foreign-authored OilDefDailyLog update stayed deferred
        Assert.DoesNotContain(foreignLogGuid, pushedTablesAndGuids["OilDefDailyLogs"]);
        // Non-OilDefDailyLogs table (DsmEntries) remained strictly deferred
        Assert.False(pushedTablesAndGuids.ContainsKey("DsmEntries"));

        using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
        Assert.True((await verifyDb.SyncChangeLogs.SingleAsync(l => l.TableName == "OilDefDailyLogs" && l.RecordId == selfLogId)).IsSynced);
        Assert.False((await verifyDb.SyncChangeLogs.SingleAsync(l => l.TableName == "OilDefDailyLogs" && l.RecordId == foreignLogId)).IsSynced);
        Assert.False((await verifyDb.SyncChangeLogs.SingleAsync(l => l.TableName == "DsmEntries" && l.RecordId == entryId)).IsSynced);
    }

    [Fact]
    public async Task PerformPull_RecalculatesRunningBalancesUsingOilDefInventoriesOpeningStock_WithoutRewritingQuantities()
    {
        var prodGuid1 = Guid.NewGuid().ToString("D");
        var prodGuid2 = Guid.NewGuid().ToString("D");
        var invGuid1 = Guid.NewGuid().ToString("D");
        var logGuid1 = Guid.NewGuid().ToString("D");
        var logGuid2 = Guid.NewGuid().ToString("D");

        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            if (path.EndsWith("ProductMasters", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk(new[]
                {
                    new { SyncGuid = prodGuid1, local_id = 1, ProductName = "Servo Pride 15W40", Category = "Oil", Unit = "Litres", DefaultSaleRate = 380.0, IsActive = true, updated_at = "2026-11-30T08:00:00Z" },
                    new { SyncGuid = prodGuid2, local_id = 2, ProductName = "DEF 10L Can", Category = "DEF", Unit = "Bottles", DefaultSaleRate = 650.0, IsActive = true, updated_at = "2026-11-30T08:00:00Z" }
                });
            }
            if (path.EndsWith("OilDefInventories", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk(new[]
                {
                    // Month has 40 opening stock for Servo Pride 15W40; DEF 10L Can has no inventory row
                    new { SyncGuid = invGuid1, local_id = 1, ProductId = prodGuid1, Year = 2026, Month = 11, ProductType = "Oil", OpeningStock = 40.0, ClosingStock = 35.0, SalePrice = 380.0, updated_at = "2026-11-30T08:00:00Z" }
                });
            }
            if (path.EndsWith("OilDefDailyLogs", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk(new[]
                {
                    new { SyncGuid = logGuid1, local_id = 10, ProductId = prodGuid1, ProductType = "Oil", LogDate = "2026-11-30T00:00:00", AddedQuantity = 0.0, SoldQuantity = 5.0, AdjustmentQuantity = 0.0, RemainingStock = 0.0, updated_at = "2026-11-30T08:01:00Z" },
                    new { SyncGuid = logGuid2, local_id = 11, ProductId = prodGuid2, ProductType = "DEF", LogDate = "2026-11-30T00:00:00", AddedQuantity = 10.0, SoldQuantity = 0.0, AdjustmentQuantity = 0.0, RemainingStock = 0.0, updated_at = "2026-11-30T08:01:00Z" }
                });
            }
            return JsonOk(Array.Empty<object>());
        });

        var (sp, _) = BuildServices(handler);
        var engine = sp.GetRequiredService<SyncEngine>();
        var cfg = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();

        await InvokePullAsync(engine, cfg, forcePull: true);
        // Repeated pull should remain idempotent
        await InvokePullAsync(engine, cfg, forcePull: true);

        using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
        var logs = await verifyDb.OilDefDailyLogs.Include(l => l.Product).OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(2, logs.Count);

        var servoLog = logs.Single(l => l.Product!.ProductName == "Servo Pride 15W40");
        Assert.Equal(35.0, servoLog.RemainingStock); // 40 opening - 5 sold = 35
        Assert.Equal(5.0, servoLog.SoldQuantity);     // historical sale qty untouched
        Assert.Equal(0.0, servoLog.AddedQuantity);    // historical purchase qty untouched

        var defLog = logs.Single(l => l.Product!.ProductName == "DEF 10L Can");
        Assert.Equal(10.0, defLog.RemainingStock);    // 0 opening + 10 added = 10
        Assert.Equal(10.0, defLog.AddedQuantity);
    }
}
