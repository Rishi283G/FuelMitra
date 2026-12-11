using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.UI;
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class DebtorLedgerSyncIntegrityTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public DebtorLedgerSyncIntegrityTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class FakeSupabaseServer
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public HttpMessageHandler CreateHandler() => new Handler(this);

        public void SeedRow(string tableName, JObject row)
        {
            lock (_gate)
            {
                var rows = _tables.GetOrAdd(tableName, _ => new List<JObject>());
                var syncGuid = row["SyncGuid"]?.ToString();
                if (!string.IsNullOrWhiteSpace(syncGuid))
                {
                    rows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), syncGuid, StringComparison.OrdinalIgnoreCase));
                }
                if (row["updated_at"] == null || string.IsNullOrWhiteSpace(row["updated_at"]?.ToString()))
                {
                    row["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                }
                rows.Add((JObject)row.DeepClone());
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
            var path = request.RequestUri!.AbsolutePath.Trim('/');
            var tableName = path.StartsWith("rest/v1/", StringComparison.OrdinalIgnoreCase)
                ? path.Substring("rest/v1/".Length)
                : path;
            var query = request.RequestUri.Query;

            if (request.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                using var sr = new StringReader(body);
                using var jtr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
                var token = JToken.ReadFrom(jtr);
                var incoming = token is JArray arr
                    ? arr.OfType<JObject>().ToList()
                    : token is JObject single
                        ? new List<JObject> { single }
                        : new List<JObject>();

                lock (_gate)
                {
                    var rows = _tables.GetOrAdd(tableName, _ => new List<JObject>());
                    foreach (var item in incoming)
                    {
                        var syncGuid = item["SyncGuid"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(syncGuid))
                        {
                            rows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), syncGuid, StringComparison.OrdinalIgnoreCase));
                        }
                        if (item["updated_at"] == null || string.IsNullOrWhiteSpace(item["updated_at"]?.ToString()))
                        {
                            item["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                        }
                        rows.Add((JObject)item.DeepClone());
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Patch && !string.IsNullOrWhiteSpace(body))
            {
                var queryParams = ParseQueryParameters(query);
                using var sr = new StringReader(body);
                using var jtr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
                var patchObj = JToken.ReadFrom(jtr) as JObject;

                lock (_gate)
                {
                    if (_tables.TryGetValue(tableName, out var rows) && patchObj != null)
                    {
                        var targetGuidParam = queryParams.FirstOrDefault(p => string.Equals(p.Key, "SyncGuid", StringComparison.OrdinalIgnoreCase)).Value;
                        var expectedGuid = targetGuidParam != null && targetGuidParam.StartsWith("eq.", StringComparison.OrdinalIgnoreCase)
                            ? Uri.UnescapeDataString(targetGuidParam.Substring(3))
                            : null;

                        foreach (var row in rows)
                        {
                            if (expectedGuid == null || string.Equals(row["SyncGuid"]?.ToString(), expectedGuid, StringComparison.OrdinalIgnoreCase))
                            {
                                foreach (var prop in patchObj.Properties())
                                {
                                    row[prop.Name] = prop.Value.DeepClone();
                                }
                            }
                        }
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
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
            private readonly FakeSupabaseServer _server;
            public Handler(FakeSupabaseServer server) => _server = server;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                return _server.Handle(request, body);
            }
        }
    }

    private sealed class DesktopNode : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Services { get; }
        public SyncEngine SyncEngine => Services.GetRequiredService<SyncEngine>();

        public DesktopNode(string machineId, string stationId, FakeSupabaseServer server, List<string> tempDirs)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"FuelPro_DebtorNode_{machineId}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            tempDirs.Add(dir);
            DbPath = Path.Combine(dir, "fuelPro_node.db");

            var services = new ServiceCollection();
            services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite($"Data Source={DbPath};Pooling=False"), ServiceLifetime.Transient);
            services.AddSingleton<ICredentialFileService>(new LocalCredentialFileService(Path.Combine(dir, "credentials")));

            services.AddTransient<ISettingsRepository, SettingsRepository>();
            services.AddTransient<IUserRepository, UserRepository>();
            services.AddTransient<IShiftRepository, ShiftRepository>();
            services.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
            services.AddTransient<INozzleReadingRepository, NozzleReadingRepository>();
            services.AddTransient<IPaymentRepository, PaymentRepository>();
            services.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
            services.AddTransient<ITestingEntryRepository, TestingEntryRepository>();
            services.AddTransient<IExpenseRepository, ExpenseRepository>();
            services.AddTransient<ICashDenominationRepository, CashDenominationRepository>();
            services.AddTransient<IDsmProfileRepository, DsmProfileRepository>();
            services.AddTransient<ICreditorRepaymentRepository, CreditorRepaymentRepository>();
            services.AddTransient<IAgsImportRepository, AgsImportRepository>();
            services.AddTransient<ICreditorRepository, CreditorRepository>();
            services.AddTransient<IPumpExpenseRepository, PumpExpenseRepository>();
            services.AddTransient<IDebtorVehicleRepository, DebtorVehicleRepository>();
            services.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
            services.AddTransient<IFuelTankerRepository, FuelTankerRepository>();
            services.AddTransient<ITankDailyStockRepository, TankDailyStockRepository>();
            services.AddTransient<IOpeningBalanceRepository, OpeningBalanceRepository>();
            services.AddScoped<IShiftOtherCashRepository, ShiftOtherCashRepository>();
            services.AddScoped<IShiftFuelRateRepository, ShiftFuelRateRepository>();

            services.AddSingleton<AuthService>();
            services.AddTransient<DsmEntryService>();
            services.AddTransient<ShiftCalculationService>();
            services.AddSingleton<IDsmCalculationService, DsmCalculationService>();
            services.AddSingleton<IOwnerCalculationService, OwnerCalculationService>();
            services.AddSingleton<ITidCalculationService, TidCalculationService>();
            services.AddScoped<IShiftAggregationService, ShiftAggregationService>();
            services.AddScoped<IReportService, ReportService>();
            services.AddTransient<IAgsInventoryService, AgsInventoryService>();
            services.AddTransient<IFinancialCalculationService, MockFinancialCalculationService>();
            services.AddTransient<PrintService>();
            services.AddTransient<ExcelExportService>();
            services.AddTransient<IAuditLogService, AuditLogService>();
            services.AddTransient<IDayLockService, DayLockService>();
            services.AddTransient<IFeatureToggleService, FeatureToggleService>();
            services.AddTransient<ICollectionTypeService, CollectionTypeService>();
            services.AddTransient<IStationConfigurationService, StationConfigurationService>();
            services.AddTransient<IShiftCycleService, ShiftCycleService>();

            var httpClient = new HttpClient(server.CreateHandler());
            var supabaseClient = new SupabaseHttpClient(httpClient);
            supabaseClient.Configure("https://mock.supabase.co", "mock-key");
            services.AddSingleton(supabaseClient);
            services.AddSingleton<SyncConfigService>();
            services.AddSingleton<StationPairingService>();
            services.AddSingleton<SyncEngine>();
            services.AddTransient<DebtorManagementViewModel>();

            Services = services.BuildServiceProvider();

            using var ctx = Services.GetRequiredService<FuelProDbContext>();
            ctx.Database.EnsureCreated();
            ctx.Shifts.Add(new Shift { ShiftDate = DateTime.Today, ShiftType = "A" });
            ctx.Settings.Add(new Setting
            {
                SettingId = 1,
                PumpStationName = "Mitali Service Station",
                HsdRate = 90.00,
                MsIRate = 100.00,
                MsIIRate = 105.00,
                CngRate = 85.00
            });
            ctx.SaveChanges();

            Services.GetRequiredService<SyncConfigService>().SaveSettingsAsync(new SyncSettings
            {
                SyncEnabled = true,
                SupabaseUrl = "https://mock.supabase.co",
                SupabaseApiKey = "mock-key",
                StationId = stationId,
                MachineId = machineId
            }).GetAwaiter().GetResult();
        }

        public void ActivateAsCurrentApp()
        {
            typeof(App).GetProperty("Services")?.SetValue(null, Services);
            typeof(App).GetProperty("DbPath")?.SetValue(null, DbPath);
        }

        public void Dispose() => Services.Dispose();
    }

    private sealed class MockFinancialCalculationService : IFinancialCalculationService
    {
        public Task<FinancialCalculationResult> CalculateFinancialsAsync(DateTime startDate, DateTime endDate) => Task.FromResult(new FinancialCalculationResult());
        public Task<List<DsmSalaryRowDto>> CalculateDsmSalariesAsync(int year, int month) => Task.FromResult(new List<DsmSalaryRowDto>());
        public Task<OilDefStockReportDto> GenerateStockReportAsync(int year, int month) => Task.FromResult(new OilDefStockReportDto());
        public Task SaveDsmSalaryAdjustmentsAsync(int year, int month, List<DsmSalaryRowDto> rows) => Task.CompletedTask;
        public Task DeleteDsmSalaryAdjustmentAsync(int year, int month, string dsmName) => Task.CompletedTask;
    }

    private static async Task ForceSyncAsync(SyncEngine engine)
    {
        await engine.ForceSyncAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
    }

    private static void AddDebitOnNode(DesktopNode node, string debtorName, double amount, string remarks = "Fuel Debit", string? dsmName = null)
    {
        using var ctx = node.Services.GetRequiredService<FuelProDbContext>();
        var shift = ctx.Shifts.First();
        var dsm = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            PumpId = 1,
            DsmName = dsmName ?? $"DSM-{Guid.NewGuid().ToString("N").Substring(0, 6)}",
            GrossSales = (decimal)amount,
            TotalCollection = (decimal)amount
        };
        ctx.DsmEntries.Add(dsm);
        ctx.SaveChanges();

        ctx.DebitEntries.Add(new DebitEntry
        {
            DsmEntryId = dsm.DsmEntryId,
            DebtorName = debtorName,
            Amount = amount,
            Remarks = remarks,
            CreatedAt = DateTime.Now
        });
        ctx.SaveChanges();
    }

    private static void AddRepaymentOnNode(DesktopNode node, string creditorName, double amount, DateTime repaymentDate, string shiftNumber = "Shift A")
    {
        using var ctx = node.Services.GetRequiredService<FuelProDbContext>();
        ctx.CreditorRepayments.Add(new CreditorRepayment
        {
            CreditorName = creditorName,
            Amount = amount,
            RepaymentDate = repaymentDate,
            PaymentMode = "Cash",
            ShiftNumber = shiftNumber,
            CreatedAt = DateTime.Now
        });
        ctx.SaveChanges();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoComputer_DebitOnA_RepaymentOnB_GridAndLedgerAgreeOnBothPCs(bool preSyncedCreditors)
    {
        var server = new FakeSupabaseServer();
        const string stationId = "MITALI-DEBTOR-TWO-PC";

        using var pcA = new DesktopNode("PC-A", stationId, server, _tempDirs);
        using var pcB = new DesktopNode("PC-B", stationId, server, _tempDirs);

        if (preSyncedCreditors)
        {
            using (var ctxA = pcA.Services.GetRequiredService<FuelProDbContext>())
            {
                ctxA.Creditors.Add(new Creditor { Name = "Rahul", IsActive = true, CreatedAt = DateTime.Now });
                ctxA.SaveChanges();
            }
            await ForceSyncAsync(pcA.SyncEngine);
            await ForceSyncAsync(pcB.SyncEngine);
        }

        // Open ledger on PC-A before syncing B's repayment to verify live DebtorChanged reload preserves selection & dates
        pcA.ActivateAsCurrentApp();
        using var vmA = new DebtorManagementViewModel();
        await vmA.LoadDataAsync();
        vmA.LedgerStartDate = DateTime.Today.AddDays(-7);
        vmA.LedgerEndDate = DateTime.Today;
        vmA.LedgerDebtorName = "Rahul";
        await vmA.LoadLedgerAsync();

        // Debit 1000 on PC-A, Repayment 400 on PC-B -> expected balance = 600 on both computers
        AddDebitOnNode(pcA, "Rahul", 1000.0);
        AddRepaymentOnNode(pcB, "Rahul", 400.0, DateTime.Today);

        // Two-way sync: A pushes, B pulls+pushes, A pulls while ledger is open on A
        pcA.ActivateAsCurrentApp();
        await ForceSyncAsync(pcA.SyncEngine);

        pcB.ActivateAsCurrentApp();
        await ForceSyncAsync(pcB.SyncEngine);

        pcA.ActivateAsCurrentApp();
        await ForceSyncAsync(pcA.SyncEngine);
        await WaitUntilAsync(() =>
            vmA.Debtors.Any(d => d.Name.Equals("Rahul", StringComparison.OrdinalIgnoreCase) && Math.Abs(d.OutstandingBalance - 600.0) < 0.01) &&
            Math.Abs(vmA.LedgerOutstandingBalance - 600.0) < 0.01 &&
            vmA.LedgerTransactions.Count >= 2);

        // PC-A live ViewModel must have auto-reloaded BOTH grid and open ledger via DebtorChanged, preserving debtor & dates
        Assert.Equal("Rahul", vmA.LedgerDebtorName);
        Assert.Equal(DateTime.Today.AddDays(-7), vmA.LedgerStartDate);
        Assert.Equal(DateTime.Today, vmA.LedgerEndDate);
        var gridRowA = vmA.Debtors.Single(d => d.Name.Equals("Rahul", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(600.0, gridRowA.OutstandingBalance, 2);
        Assert.Equal(gridRowA.OutstandingBalance, vmA.LedgerOutstandingBalance, 2);
        Assert.Equal(gridRowA.OutstandingBalance, vmA.SelectedLedgerDebtorAllTimeOutstanding, 2);
        Assert.Equal(gridRowA.OutstandingBalance, vmA.LedgerTransactions.Last().RunningBalance, 2);

        // Dispose A's VM so B's VM runs cleanly against App.Services = PC-B
        vmA.Dispose();

        pcB.ActivateAsCurrentApp();
        using var vmB = new DebtorManagementViewModel();
        await vmB.LoadDataAsync();
        vmB.LedgerStartDate = DateTime.Today.AddDays(-7);
        vmB.LedgerEndDate = DateTime.Today;
        vmB.LedgerDebtorName = "Rahul";
        await vmB.LoadLedgerAsync();

        var gridRowB = vmB.Debtors.Single(d => d.Name.Equals("Rahul", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(600.0, gridRowB.OutstandingBalance, 2);
        Assert.Equal(gridRowB.OutstandingBalance, vmB.LedgerOutstandingBalance, 2);
        Assert.Equal(gridRowB.OutstandingBalance, vmB.SelectedLedgerDebtorAllTimeOutstanding, 2);
        Assert.Equal(gridRowB.OutstandingBalance, vmB.LedgerTransactions.Last().RunningBalance, 2);
    }

    [Fact]
    public async Task NameKeyedOpeningBalance500_AndCrossPcNumericEntityIdentifier_AgreeWithoutWrongDebtorAttachment()
    {
        var server = new FakeSupabaseServer();
        const string stationId = "MITALI-OPENING-BAL-SYNC";

        using var pcA = new DesktopNode("PC-A", stationId, server, _tempDirs);
        using var pcB = new DesktopNode("PC-B", stationId, server, _tempDirs);

        // PC-A creates creditors in order [Vikram (1), Rahul (2)], [Suresh (3)]
        int rahulIdOnA;
        using (var ctxA = pcA.Services.GetRequiredService<FuelProDbContext>())
        {
            var vikramA = new Creditor { Name = "Vikram", IsActive = true, CreatedAt = DateTime.Now };
            var rahulA = new Creditor { Name = "Rahul", IsActive = true, CreatedAt = DateTime.Now };
            var sureshA = new Creditor { Name = "Suresh", IsActive = true, CreatedAt = DateTime.Now };
            ctxA.Creditors.AddRange(vikramA, rahulA, sureshA);
            ctxA.SaveChanges();
            rahulIdOnA = rahulA.CreditorId;

            // Rahul has a machine-local integer EntityIdentifier ("2" on PC-A)
            ctxA.OpeningBalances.Add(new OpeningBalance
            {
                EntityType = "Debtor",
                EntityIdentifier = rahulIdOnA.ToString(CultureInfo.InvariantCulture),
                CreditorId = rahulIdOnA,
                Amount = 500.0,
                OpeningDate = DateTime.Today.AddDays(-30),
                IsActive = true,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            // Suresh has a name-keyed OpeningBalance (CreditorId = null, EntityIdentifier = "Suresh", Amount = 500)
            ctxA.OpeningBalances.Add(new OpeningBalance
            {
                EntityType = "Debtor",
                EntityIdentifier = "Suresh",
                CreditorId = null,
                Amount = 500.0,
                OpeningDate = DateTime.Today.AddDays(-30),
                IsActive = true,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            ctxA.SaveChanges();
        }

        // PC-B ALREADY has Rahul (CreditorId=1) and Vikram (CreditorId=2 — DIFFERENT debtor!) locally
        using (var ctxB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            ctxB.Creditors.Add(new Creditor { Name = "Rahul", IsActive = true, CreatedAt = DateTime.Now });
            ctxB.Creditors.Add(new Creditor { Name = "Vikram", IsActive = true, CreatedAt = DateTime.Now });
            ctxB.SaveChanges();
        }

        AddDebitOnNode(pcA, "Rahul", 600.0);
        AddDebitOnNode(pcA, "Suresh", 600.0);

        await ForceSyncAsync(pcA.SyncEngine);
        await ForceSyncAsync(pcB.SyncEngine);

        // Verify EntityIdentifier on PC-B was re-translated from "2" to PC-B's Rahul CreditorId ("1")
        using (var verifyB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            var rahulB = verifyB.Creditors.Single(c => c.Name == "Rahul");
            var vikramB = verifyB.Creditors.Single(c => c.Name == "Vikram");
            Assert.NotEqual(rahulIdOnA, rahulB.CreditorId);

            var rahulObB = verifyB.OpeningBalances.Single(o => o.EntityType == "Debtor" && o.CreditorId == rahulB.CreditorId);
            Assert.Equal(500.0, rahulObB.Amount, 2);
            Assert.Equal(rahulB.CreditorId.ToString(CultureInfo.InvariantCulture), rahulObB.EntityIdentifier);
            Assert.False(verifyB.OpeningBalances.Any(o => o.CreditorId == vikramB.CreditorId));
        }

        // Verify ViewModel grid == ledger on both PC-A and PC-B for Rahul, Suresh (name-keyed 500), and Vikram (0, NOT 500!)
        foreach (var node in new[] { pcA, pcB })
        {
            node.ActivateAsCurrentApp();
            using var vm = new DebtorManagementViewModel();
            await vm.LoadDataAsync();

            var rahulRow = vm.Debtors.Single(d => d.Name == "Rahul");
            var sureshRow = vm.Debtors.Single(d => d.Name == "Suresh");
            var vikramRow = vm.Debtors.Single(d => d.Name == "Vikram");

            Assert.Equal(1100.0, rahulRow.OutstandingBalance, 2);
            Assert.Equal(1100.0, sureshRow.OutstandingBalance, 2);
            Assert.Equal(0.0, vikramRow.OutstandingBalance, 2);

            foreach (var name in new[] { "Rahul", "Suresh", "Vikram" })
            {
                vm.LedgerDebtorName = name;
                await vm.LoadLedgerAsync();
                var gridRow = vm.Debtors.Single(d => d.Name == name);
                Assert.Equal(gridRow.OutstandingBalance, vm.LedgerOutstandingBalance, 2);
                Assert.Equal(gridRow.OutstandingBalance, vm.SelectedLedgerDebtorAllTimeOutstanding, 2);
                Assert.Equal(gridRow.OutstandingBalance, vm.LedgerTransactions.Last().RunningBalance, 2);
            }
        }
    }

    [Fact]
    public async Task UnsyncedSameNameCreditorCollision_AdoptsCanonicalGuidWithoutException_AndBidirectionalEditsKeepOneCreditorAndSameBalances()
    {
        var server = new FakeSupabaseServer();
        const string stationId = "MITALI-CREDITOR-COLLISION";

        using var pcA = new DesktopNode("PC-A", stationId, server, _tempDirs);
        using var pcB = new DesktopNode("PC-B", stationId, server, _tempDirs);

        // PC-A creates "Rahul Sharma" + debit 1000, pushes first -> remote has Rahul's GuidA
        using (var ctxA = pcA.Services.GetRequiredService<FuelProDbContext>())
        {
            ctxA.Creditors.Add(new Creditor { Name = "Rahul Sharma", Phone = "9999900001", IsActive = true, CreatedAt = DateTime.Now });
            ctxA.SaveChanges();
        }
        AddDebitOnNode(pcA, "Rahul Sharma", 1000.0);
        await ForceSyncAsync(pcA.SyncEngine);

        string remoteGuidA = server.GetRows("Creditors").Single()["SyncGuid"]!.ToString();

        // Meanwhile offline on PC-B: same debtor created with extra spaces/casing AND ALREADY mapped to a different local SyncGuid (GuidB) + pending edit & repayment
        string localGuidB = Guid.NewGuid().ToString();
        using (var ctxB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            var localCreditorB = new Creditor { Name = " rahul sharma ", Phone = "8888800002", IsActive = true, CreatedAt = DateTime.Now };
            ctxB.Creditors.Add(localCreditorB);
            ctxB.SaveChanges();

            // Simulate previously assigned different SyncGuid mapping for the same Creditor name
            ctxB.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "Creditors",
                LocalId = localCreditorB.CreditorId,
                RemoteGuid = localGuidB,
                StationId = stationId
            });
            ctxB.SaveChanges();
        }
        AddRepaymentOnNode(pcB, "Rahul Sharma", 350.0, DateTime.Today);

        // Sync PC-B: must NOT throw UNIQUE constraint failed: Creditors.Name and must pull DebitEntries & CreditorRepayments cleanly
        await ForceSyncAsync(pcB.SyncEngine);
        await ForceSyncAsync(pcA.SyncEngine);

        using (var verifyB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            var creditors = verifyB.Creditors.ToList();
            Assert.Single(creditors);
            var mapping = verifyB.SyncIdMappings.Single(m => m.TableName == "Creditors" && m.LocalId == creditors[0].CreditorId);
            Assert.Equal(remoteGuidA, mapping.RemoteGuid, ignoreCase: true);
            Assert.Single(verifyB.DebitEntries);
            Assert.Single(verifyB.CreditorRepayments);
        }

        // Bidirectional edits afterwards (A adds repayment 150, B adds debit 500) -> expected 1000 - 350 - 150 + 500 = 1000
        AddRepaymentOnNode(pcA, "Rahul Sharma", 150.0, DateTime.Today);
        AddDebitOnNode(pcB, "Rahul Sharma", 500.0);

        await ForceSyncAsync(pcA.SyncEngine);
        await ForceSyncAsync(pcB.SyncEngine);
        await ForceSyncAsync(pcA.SyncEngine);

        foreach (var node in new[] { pcA, pcB })
        {
            using (var ctx = node.Services.GetRequiredService<FuelProDbContext>())
            {
                Assert.Single(ctx.Creditors);
                Assert.Equal(2, ctx.DebitEntries.Count());
                Assert.Equal(2, ctx.CreditorRepayments.Count());
            }

            node.ActivateAsCurrentApp();
            using var vm = new DebtorManagementViewModel();
            await vm.LoadDataAsync();
            vm.LedgerDebtorName = "Rahul Sharma";
            await vm.LoadLedgerAsync();

            var row = vm.Debtors.Single(d => d.Name.Equals("Rahul Sharma", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1000.0, row.OutstandingBalance, 2);
            Assert.Equal(1000.0, vm.LedgerOutstandingBalance, 2);
            Assert.Equal(1000.0, vm.SelectedLedgerDebtorAllTimeOutstanding, 2);
            Assert.Equal(1000.0, vm.LedgerTransactions.Last().RunningBalance, 2);
        }
    }

    [Fact]
    public async Task FailedBatchSave_DetachesTrackedEntity_SoSubsequentCreditorRepaymentsAndDebitEntriesStillPull()
    {
        var server = new FakeSupabaseServer();
        const string stationId = "MITALI-SAVE-DETACH";

        using var node = new DesktopNode("PC-B", stationId, server, _tempDirs);

        // Seed a corrupt remote DsmEntry parent on server? No: simulate an earlier table failing SaveChanges (NULL required Creditor Name)
        // followed by valid DebitEntries and CreditorRepayments in the same pull cycle.
        var badCreditorGuid = Guid.NewGuid().ToString();
        server.SeedRow("Creditors", new JObject
        {
            ["SyncGuid"] = badCreditorGuid,
            ["station_id"] = stationId,
            ["Name"] = null, // Triggers SQLite NOT NULL constraint failure in Creditors SaveChangesAsync
            ["IsActive"] = true,
            ["CreatedAt"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture)
        });

        var repGuid = Guid.NewGuid().ToString();
        server.SeedRow("CreditorRepayments", new JObject
        {
            ["SyncGuid"] = repGuid,
            ["station_id"] = stationId,
            ["CreditorName"] = "Clean Debtor",
            ["Amount"] = 250.0,
            ["RepaymentDate"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["PaymentMode"] = "Cash",
            ["ShiftType"] = "Shift A",
            ["CreatedAt"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture)
        });

        SyncStatusInfo? finalStatus = null;
        node.SyncEngine.SyncStatusChanged += st => finalStatus = st;
        await node.SyncEngine.ForceSyncAsync();

        // Overall pull was incomplete due to the invalid Creditors row, EXCEPT ChangeTracker was detached
        // so CreditorRepayments still pulled and persisted cleanly without poisoning the DbContext!
        using var verifyCtx = node.Services.GetRequiredService<FuelProDbContext>();
        Assert.Empty(verifyCtx.Creditors);
        var rep = verifyCtx.CreditorRepayments.SingleOrDefault(r => r.CreditorName == "Clean Debtor");
        Assert.NotNull(rep);
        Assert.Equal(250.0, rep!.Amount, 2);

        var syncCfg = await node.Services.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        Assert.False(syncCfg.TableLastPullTimes.ContainsKey("Creditors"));
        Assert.True(syncCfg.TableLastPullTimes.ContainsKey("CreditorRepayments"));
        Assert.NotNull(finalStatus);
    }

    [Fact]
    public async Task BothLocalAndRemotePendingCreditorEdits_KeepBothChildRowSetsPointingAtOneCreditor_WithNoDeletes()
    {
        var server = new FakeSupabaseServer();
        const string stationId = "MITALI-BOTH-PENDING";

        using var pcA = new DesktopNode("PC-A", stationId, server, _tempDirs);
        using var pcB = new DesktopNode("PC-B", stationId, server, _tempDirs);

        // PC-A creates Creditor ("Amit Patel") + OpeningBalance (200) + Debit (800) and pushes ONLY to server (not pulled on B yet)
        using (var ctxA = pcA.Services.GetRequiredService<FuelProDbContext>())
        {
            var cA = new Creditor { Name = "Amit Patel", Phone = "7777700001", IsActive = true, CreatedAt = DateTime.Now };
            ctxA.Creditors.Add(cA);
            ctxA.SaveChanges();
            ctxA.OpeningBalances.Add(new OpeningBalance
            {
                EntityType = "Debtor",
                EntityIdentifier = cA.CreditorId.ToString(CultureInfo.InvariantCulture),
                CreditorId = cA.CreditorId,
                Amount = 200.0,
                OpeningDate = DateTime.Today.AddDays(-30),
                IsActive = true,
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            ctxA.SaveChanges();
        }
        AddDebitOnNode(pcA, "Amit Patel", 800.0);
        await ForceSyncAsync(pcA.SyncEngine);

        // PC-B offline creates same-name Creditor ("Amit Patel") with a pending local edit + repayment (300) + debit (150)
        using (var ctxB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            var cB = new Creditor { Name = "Amit Patel", Phone = "6666600002", IsActive = true, CreatedAt = DateTime.Now };
            ctxB.Creditors.Add(cB);
            ctxB.SaveChanges();

            // Local pending SyncChangeLog edit + stale GUID mapping simulating un-synced/pending collision
            var localGuidB = Guid.NewGuid().ToString();
            ctxB.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "Creditors",
                LocalId = cB.CreditorId,
                RemoteGuid = localGuidB,
                StationId = stationId
            });
            ctxB.SyncChangeLogs.Add(new SyncChangeLog
            {
                TableName = "Creditors",
                RecordId = cB.CreditorId,
                Operation = "UPDATE",
                RecordGuid = localGuidB,
                StationId = stationId,
                CreatedAt = DateTime.Now,
                IsSynced = false
            });
            ctxB.SaveChanges();
        }
        AddDebitOnNode(pcB, "Amit Patel", 150.0, remarks: "PC-B Debit");
        AddRepaymentOnNode(pcB, "Amit Patel", 300.0, DateTime.Today);

        // Two-way sync A <-> B
        await ForceSyncAsync(pcB.SyncEngine);
        await ForceSyncAsync(pcA.SyncEngine);
        await ForceSyncAsync(pcB.SyncEngine);

        // Both computers must keep 1 Creditor ("Amit Patel"), all child rows preserved (200 opening + 800 + 150 - 300 = 850)
        foreach (var node in new[] { pcA, pcB })
        {
            using (var ctx = node.Services.GetRequiredService<FuelProDbContext>())
            {
                Assert.Single(ctx.Creditors);
                Assert.Equal(2, ctx.DebitEntries.Count());
                Assert.Single(ctx.CreditorRepayments);
                Assert.Single(ctx.OpeningBalances.Where(o => o.IsActive && o.EntityType == "Debtor"));
            }

            node.ActivateAsCurrentApp();
            using var vm = new DebtorManagementViewModel();
            await vm.LoadDataAsync();
            vm.LedgerDebtorName = "Amit Patel";
            await vm.LoadLedgerAsync();

            var row = vm.Debtors.Single(d => d.Name == "Amit Patel");
            Assert.Equal(850.0, row.OutstandingBalance, 2);
            Assert.Equal(850.0, vm.LedgerOutstandingBalance, 2);
            Assert.Equal(850.0, vm.LedgerTransactions.Last().RunningBalance, 2);
        }
    }
}
