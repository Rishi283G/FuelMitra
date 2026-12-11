using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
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
public class WorkstreamACashAndTidRegressionTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public WorkstreamACashAndTidRegressionTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        PumpConfiguration.ResetToDefaults();
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    private sealed class MockSupabaseDsmService : SupabaseDsmService
    {
        public readonly Dictionary<Guid, List<dynamic>> ReadingsBySub = new();
        public readonly Dictionary<Guid, dynamic> CollectionsBySub = new();
        public List<dynamic> Submissions = new();

        public MockSupabaseDsmService(SyncConfigService config)
            : base(config)
        {
        }

        public override Task<Result<List<dynamic>>> FetchPendingSubmissionsAsync()
            => Task.FromResult(Result<List<dynamic>>.Ok(Submissions.ToList()));

        public override Task<Result<List<dynamic>>> FetchApprovedSubmissionsAsync()
            => Task.FromResult(Result<List<dynamic>>.Ok(new List<dynamic>()));

        public override Task<Result<List<dynamic>>> FetchSubmissionReadingsAsync(Guid submissionId)
            => Task.FromResult(ReadingsBySub.TryGetValue(submissionId, out var rows)
                ? Result<List<dynamic>>.Ok(rows)
                : Result<List<dynamic>>.Ok(new List<dynamic>()));

        public override Task<Result<dynamic>> FetchSubmissionCollectionAsync(Guid submissionId)
            => Task.FromResult(CollectionsBySub.TryGetValue(submissionId, out var coll)
                ? Result<dynamic>.Ok(coll)
                : Result<dynamic>.Fail("Not found"));

        public override Task<Result<DsmClaimResult>> ClaimSubmissionWithFencingAsync(Guid submissionId, string machineId, string approvedBy, string lockId)
            => Task.FromResult(Result<DsmClaimResult>.Ok(new DsmClaimResult
            {
                Success = true,
                Code = "CLAIMED",
                ClaimToken = Guid.NewGuid().ToString("N"),
                ClaimVersion = 1
            }));

        public override Task<Result> ClaimSubmissionAsync(Guid submissionId, string machineId, string approvedBy, string lockId)
            => Task.FromResult(Result.Ok());

        public override Task<Result> RenewLeaseAsync(Guid submissionId, string machineId, string claimToken, int? claimVersion = null)
            => Task.FromResult(Result.Ok());

        public override Task<Result> CompleteSubmissionApprovalAsync(Guid submissionId, string machineId, string lockId, string? claimToken = null, int? claimVersion = null)
            => Task.FromResult(Result.Ok());

        public override Task<Result> ApproveSubmissionAsync(Guid submissionId, string approvedBy, string lockId)
            => Task.FromResult(Result.Ok());
    }

    private sealed class TimeoutSyncCoordinator : ISyncSaveCoordinator
    {
        public bool IsSaveInProgress => false;
        public Task<IAsyncDisposable> BeginSaveScopeAsync(CancellationToken cancellationToken = default)
            => throw new TimeoutException("Timed out after 15s waiting for active synchronization to complete before saving.");
    }

    private sealed class FakeSupabaseServer
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public Func<HttpRequestMessage, string?, HttpResponseMessage?>? CustomInterceptor { get; set; }

        public HttpMessageHandler CreateHandler() => new Handler(this);

        public void SeedRow(string tableName, JObject row)
        {
            lock (_gate)
            {
                var rows = _tables.GetOrAdd(tableName, _ => new List<JObject>());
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
            var intercepted = CustomInterceptor?.Invoke(request, body);
            if (intercepted != null) return intercepted;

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

                        if (string.Equals(tableName, "CashDenominations", StringComparison.OrdinalIgnoreCase))
                        {
                            var dsmId = item["DsmEntryId"]?.ToString();
                            var cashType = item["CashType"]?.ToString();
                            var conflict = rows.FirstOrDefault(r =>
                                string.Equals(r["DsmEntryId"]?.ToString(), dsmId, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(r["CashType"]?.ToString(), cashType, StringComparison.OrdinalIgnoreCase));
                            if (conflict != null)
                            {
                                return new HttpResponseMessage(HttpStatusCode.Conflict)
                                {
                                    Content = new StringContent("{\"code\":\"23505\",\"message\":\"duplicate key value violates unique constraint \\\"idx_cash_denoms_dsm_type\\\"\"}")
                                };
                            }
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

            if (request.Method == HttpMethod.Delete)
            {
                var queryParams = ParseQueryParameters(query);
                var sgFilter = queryParams.FirstOrDefault(p => string.Equals(p.Key, "SyncGuid", StringComparison.OrdinalIgnoreCase)).Value;
                if (!string.IsNullOrWhiteSpace(sgFilter) && sgFilter.StartsWith("eq."))
                {
                    var targetGuid = Uri.UnescapeDataString(sgFilter.Substring(3));
                    lock (_gate)
                    {
                        if (_tables.TryGetValue(tableName, out var rows))
                        {
                            rows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), targetGuid, StringComparison.OrdinalIgnoreCase));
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

                foreach (var (key, val) in ParseQueryParameters(query))
                {
                    if (val.StartsWith("eq."))
                    {
                        var expected = Uri.UnescapeDataString(val.Substring(3));
                        snapshot = snapshot.Where(r => string.Equals(r[key]?.ToString(), expected, StringComparison.OrdinalIgnoreCase)).ToList();
                    }
                    else if (val.StartsWith("in.(") && val.EndsWith(")"))
                    {
                        var rawItems = val.Substring(4, val.Length - 5)
                            .Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => Uri.UnescapeDataString(s).Trim().Trim('"'))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        snapshot = snapshot.Where(r => r[key] != null && rawItems.Contains(r[key]!.ToString())).ToList();
                    }
                    else if (string.Equals(key, "updated_at", StringComparison.OrdinalIgnoreCase) && val.StartsWith("gt."))
                    {
                        var gtDt = ParseUtc(Uri.UnescapeDataString(val.Substring(3)));
                        snapshot = snapshot.Where(r => ParseUtc(r["updated_at"]?.ToString()) > gtDt).ToList();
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
                if (idx <= 0) continue;
                result.Add((part.Substring(0, idx), part.Substring(idx + 1)));
            }
            return result;
        }

        private static DateTime ParseUtc(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return DateTime.MinValue;
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                ? dt.ToUniversalTime()
                : DateTime.MinValue;
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly FakeSupabaseServer _server;
            public Handler(FakeSupabaseServer server) => _server = server;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                return _server.Handle(request, body);
            }
        }
    }

    private sealed class TestNode : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Services { get; }
        public SyncEngine SyncEngine => Services.GetRequiredService<SyncEngine>();
        public MockSupabaseDsmService MockSupabase => (MockSupabaseDsmService)Services.GetRequiredService<SupabaseDsmService>();

        public TestNode(
            string machineId,
            string stationId,
            FakeSupabaseServer server,
            List<string> tempDirs,
            ISyncSaveCoordinator? overrideCoordinator = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"FuelPro_WA_{machineId}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            tempDirs.Add(dir);
            DbPath = Path.Combine(dir, "fuelPro.db");

            var services = new ServiceCollection();
            services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite($"Data Source={DbPath};Pooling=False"), ServiceLifetime.Transient);
            services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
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
            services.AddTransient<IFinancialCalculationService, WorkstreamAMockFinancialCalculationService>();
            services.AddTransient<PrintService>();
            services.AddTransient<ExcelExportService>();
            services.AddTransient<IAuditLogService, AuditLogService>();
            services.AddTransient<IDayLockService, DayLockService>();
            services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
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
            services.AddSingleton<ISyncSaveCoordinator>(_ => overrideCoordinator ?? Services!.GetRequiredService<SyncEngine>());
            services.AddSingleton<DsmSubmissionPollingService>();
            services.AddTransient<DsmAuthAdminService>();
            services.AddSingleton<MockSupabaseDsmService>();
            services.AddSingleton<SupabaseDsmService>(sp => sp.GetRequiredService<MockSupabaseDsmService>());
            services.AddSingleton<DraftService>();

            services.AddTransient<DsmEntryViewModel>();
            services.AddTransient<DsmApprovalQueueViewModel>();
            services.AddTransient<FinalCalculationViewModel>();

            Services = services.BuildServiceProvider();

            using var ctx = Services.GetRequiredService<FuelProDbContext>();
            ctx.Database.EnsureCreated();

            var today = DateTime.Today;
            var now = today.AddHours(6);
            FuelProDbContext.BypassTracking = true;
            try
            {
                var tanks = new List<TankDefinition>
                {
                    new() { TankName = "MS - 20KL", FuelType = "MS-I", Rate = 100.00, CapacityKL = 20, IsActive = true, CreatedAt = now },
                    new() { TankName = "HSD - 20KL", FuelType = "HSD", Rate = 90.00, CapacityKL = 20, IsActive = true, CreatedAt = now }
                };
                PumpConfiguration.InitializeTanksFromDb(tanks);
                ctx.TankDefinitions.AddRange(tanks);

                var mappings = new List<PumpMapping>
                {
                    new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now }
                };
                PumpConfiguration.InitializeFromDb(mappings);
                ctx.PumpMappings.AddRange(mappings);

                ctx.Shifts.Add(new Shift { ShiftDate = today, ShiftType = "A", CreatedAt = now });
                ctx.Settings.Add(new Setting
                {
                    PumpStationName = "Mitali Service Station",
                    StationDisplayName = "Mitali Service Station",
                    HsdRate = 90.00,
                    MsIRate = 100.00,
                    MsIIRate = 100.00,
                    CngRate = 85.00,
                    FuelRatesJson = JsonConvert.SerializeObject(new Dictionary<string, double> { ["MS-I"] = 100.00, ["HSD"] = 90.00 }),
                    LastUpdated = DateTime.Now.AddMinutes(-30)
                });

                ctx.CollectionTypes.AddRange(
                    new CollectionTypeMaster { Code = "PHONEPE", DisplayName = "PhonePe", Category = "Online", HasTidBatch = true, HasOtp = true, DisplayOrder = 1, IsActive = true, IsSystem = true, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
                    new CollectionTypeMaster { Code = "CREDIT_CARD", DisplayName = "Credit / Debit Card", Category = "Card", HasTidBatch = true, HasOtp = true, DisplayOrder = 2, IsActive = true, IsSystem = true, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
                    new CollectionTypeMaster { Code = "PETROCARD", DisplayName = "PetroCard", Category = "Card", HasTidBatch = true, HasOtp = true, DisplayOrder = 3, IsActive = true, IsSystem = true, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now },
                    new CollectionTypeMaster { Code = "MOBIKWIK", DisplayName = "MobiKwik", Category = "Online", HasTidBatch = true, HasOtp = false, DisplayOrder = 4, IsActive = true, IsSystem = false, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now }
                );
                FuelProDbContext.BypassTracking = true;
                try
                {
                    ctx.SaveChanges();
                }
                finally
                {
                    FuelProDbContext.BypassTracking = false;
                }
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            Services.GetRequiredService<SyncConfigService>().SaveSettingsAsync(new SyncSettings
            {
                SyncEnabled = true,
                SupabaseUrl = "https://mock.supabase.co",
                SupabaseApiKey = "mock-key",
                StationId = stationId,
                MachineId = machineId
            }).GetAwaiter().GetResult();

            FuelProDbContext.BypassTracking = true;
            try
            {
                Services.GetRequiredService<IFeatureToggleService>().GetAllFeaturesAsync().GetAwaiter().GetResult();
                using var resetCtx = Services.GetRequiredService<FuelProDbContext>();
                var s = resetCtx.Settings.FirstOrDefault();
                if (s != null)
                {
                    s.LastUpdated = DateTime.Now.AddMinutes(-30);
                    resetCtx.SaveChanges();
                }
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        public void ActivateAsCurrentApp()
        {
            typeof(App).GetProperty("Services")?.SetValue(null, Services);
            typeof(App).GetProperty("DbPath")?.SetValue(null, DbPath);
        }

        public void Dispose() => Services.Dispose();
    }

    private sealed class WorkstreamAMockFinancialCalculationService : IFinancialCalculationService
    {
        public Task<FinancialCalculationResult> CalculateFinancialsAsync(DateTime startDate, DateTime endDate) => Task.FromResult(new FinancialCalculationResult());
        public Task<List<DsmSalaryRowDto>> CalculateDsmSalariesAsync(int year, int month) => Task.FromResult(new List<DsmSalaryRowDto>());
        public Task<OilDefStockReportDto> GenerateStockReportAsync(int year, int month) => Task.FromResult(new OilDefStockReportDto());
        public Task SaveDsmSalaryAdjustmentsAsync(int year, int month, List<DsmSalaryRowDto> rows) => Task.CompletedTask;
        public Task DeleteDsmSalaryAdjustmentAsync(int year, int month, string dsmName) => Task.CompletedTask;
    }

    [Fact]
    public async Task Issue2_EditCashDenominations_ReducingCash3By100_UpdatesInPlaceWithoutDuplicateError()
    {
        var server = new FakeSupabaseServer();
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        using var vm = node.Services.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = DateTime.Today;
        vm.SelectedShift = "A";
        vm.DsmName = "DSM CASH3 EDIT";
        await vm.LoadDynamicCollectionTypesAsync();
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        vm.NozzleReadings.Clear();
        vm.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 135, Rate = 100, OnRowChanged = vm.RecalculateAll });

        vm.Cash1.Denom500 = 2; // 1000
        vm.Cash2.Denom200 = 9; // 1800
        vm.Cash3.Denom500 = 1; // 500
        vm.Cash3.Denom100 = 2; // 200 => Cash3 = 700, Total = 3500
        vm.RecalculateAll();

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);
        Assert.False(vm.IsSaveOutcomeUncertain);
        Assert.NotNull(vm.EditingEntryId);

        int entryId = vm.EditingEntryId!.Value;
        Dictionary<string, int> originalIds;
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            originalIds = await db.CashDenominations
                .Where(c => c.DsmEntryId == entryId)
                .ToDictionaryAsync(c => c.CashType, c => c.CashDenomId);
        }
        Assert.Equal(3, originalIds.Count);

        // Reopen and reduce Cash 3 by Rs 100 (Denom100: 2 -> 1)
        var repo = node.Services.GetRequiredService<IDsmEntryRepository>();
        var loaded = (await repo.GetFullEntryAsync(entryId)).Data!;
        using var editVm = node.Services.GetRequiredService<DsmEntryViewModel>();
        await editVm.HydrateFromEntryAsync(loaded);

        Assert.Equal(2, editVm.Cash3.Denom100);
        Assert.Equal(700.0, editVm.Cash3.TotalAmount, 2);

        editVm.Cash3.Denom100 = 1; // 700 -> 600 (-100)
        Assert.Equal(600.0, editVm.Cash3.TotalAmount, 2);
        Assert.True(editVm.IsDirty);
        Assert.True(editVm.CanSaveCurrentEntry);

        await editVm.SaveEntryCommand.ExecuteAsync(null);

        Assert.True(editVm.IsSaved, editVm.StatusMessage);
        Assert.False(editVm.IsSaveOutcomeUncertain, editVm.StatusMessage);
        Assert.False(editVm.IsDirty);
        Assert.Contains("saved successfully", editVm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3400.0, editVm.FinalAdjusted, 2);
        Assert.Equal(-100.0, editVm.Difference, 2);

        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var updated = await db.CashDenominations.Where(c => c.DsmEntryId == entryId).ToListAsync();
            Assert.Equal(3, updated.Count);
            var cash3 = updated.Single(c => c.CashType == "Cash3");
            Assert.Equal(originalIds["Cash3"], cash3.CashDenomId);
            Assert.Equal(1, cash3.Denom500);
            Assert.Equal(1, cash3.Denom100);
            Assert.Equal(600.0, cash3.TotalAmount, 2);
        }
    }

    [Fact]
    public async Task Issue2_PreSaveSyncWaitTimeout_DoesNotLockSaveAsDuplicate()
    {
        var server = new FakeSupabaseServer();
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs, overrideCoordinator: new TimeoutSyncCoordinator());
        node.ActivateAsCurrentApp();

        using var vm = node.Services.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = DateTime.Today;
        vm.SelectedShift = "A";
        vm.DsmName = "TIMEOUT DSM";
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        vm.NozzleReadings.Clear();
        vm.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 110, Rate = 100, OnRowChanged = vm.RecalculateAll });
        vm.Cash3.Denom500 = 2;
        vm.RecalculateAll();

        await vm.SaveEntryCommand.ExecuteAsync(null);

        Assert.False(vm.IsSaveOutcomeUncertain);
        Assert.True(vm.CanSaveCurrentEntry);
        Assert.Contains("busy", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Issue1_TwoDesktops_CreateAndEditCash123Denominations_SyncsAllCountsAndShiftTotalRows()
    {
        var server = new FakeSupabaseServer();
        using var pcA = new TestNode("PC-A", "MITALI-SYNC", server, _tempDirs);
        using var pcB = new TestNode("PC-B", "MITALI-SYNC", server, _tempDirs);

        pcA.ActivateAsCurrentApp();
        using var vmA = new DsmEntryViewModel(pcA.Services);
        vmA.SelectedDate = DateTime.Today;
        vmA.SelectedShift = "A";
        vmA.DsmName = "SYNC CASH DSM";
        await vmA.LoadDynamicCollectionTypesAsync();
        vmA.SelectedPump = vmA.PumpOptions.First(p => p.PumpId == 1);
        vmA.NozzleReadings.Clear();
        vmA.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 150, Rate = 100, OnRowChanged = vmA.RecalculateAll });

        vmA.Cash1.Denom500 = 4; // 2000
        vmA.Cash2.Denom200 = 10; // 2000
        vmA.Cash3.Denom500 = 1;
        vmA.Cash3.Denom100 = 4;
        vmA.Cash3.Denom50 = 1;
        vmA.Cash3.Denom20 = 2;
        vmA.Cash3.Denom10 = 1;
        vmA.Cash3.Coins = 5; // 500+400+50+40+10+5 = 1005
        vmA.RecalculateAll();

        await vmA.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vmA.IsSaved, vmA.StatusMessage);

        await pcA.SyncEngine.ForceSyncAsync();
        await pcB.SyncEngine.ForceSyncAsync();

        pcB.ActivateAsCurrentApp();
        DsmEntry syncedEntryB;
        using (var dbB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            syncedEntryB = await dbB.DsmEntries
                .Include(e => e.Shift)
                .Include(e => e.CashDenominations)
                .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
                .Include(e => e.NozzleReadings)
                .SingleAsync(e => e.DsmName == "SYNC CASH DSM");
        }

        Assert.Equal(3, syncedEntryB.CashDenominations.Count);
        var cash1B = syncedEntryB.CashDenominations.Single(c => c.CashType == "Cash1");
        var cash2B = syncedEntryB.CashDenominations.Single(c => c.CashType == "Cash2");
        var cash3B = syncedEntryB.CashDenominations.Single(c => c.CashType == "Cash3");
        Assert.Equal(4, cash1B.Denom500);
        Assert.Equal(10, cash2B.Denom200);
        Assert.Equal(1, cash3B.Denom500);
        Assert.Equal(4, cash3B.Denom100);
        Assert.Equal(1, cash3B.Denom50);
        Assert.Equal(2, cash3B.Denom20);
        Assert.Equal(1, cash3B.Denom10);
        Assert.Equal(5, cash3B.Coins);
        Assert.Equal(1005.0, cash3B.TotalAmount, 2);

        using var vmB = new DsmEntryViewModel(pcB.Services);
        await vmB.HydrateFromEntryAsync(syncedEntryB);
        Assert.Equal(4, vmB.Cash1.Denom500);
        Assert.Equal(10, vmB.Cash2.Denom200);
        Assert.Equal(4, vmB.Cash3.Denom100);
        Assert.Equal(5, vmB.Cash3.Coins);

        using var shiftVmB = pcB.Services.GetRequiredService<FinalCalculationViewModel>();
        shiftVmB.SelectedDate = DateTime.Today;
        shiftVmB.SelectedShift = "A";
        await shiftVmB.LoadShiftDataCommand.ExecuteAsync(null);
        Assert.Equal(4, shiftVmB.Cash1Rows.Single(r => r.Denomination == "₹500").TotalCount);
        Assert.Equal(10, shiftVmB.Cash2Rows.Single(r => r.Denomination == "₹200").TotalCount);
        Assert.Equal(1005.0, shiftVmB.Cash3Total, 2);
        Assert.Equal(4, shiftVmB.Cash3Rows.Single(r => r.Denomination == "₹100").TotalCount);
        Assert.Equal(5, shiftVmB.Cash3Rows.Single(r => r.Denomination == "Coin").TotalCount);

        // Simulate PC-B holding a superseded SyncIdMapping GUID for Cash3 before PC-A edits Cash3 (-100) and pushes
        using (var dbB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            var staleMap = await dbB.SyncIdMappings.FirstAsync(m => m.TableName == "CashDenominations" && m.LocalId == cash3B.CashDenomId);
            staleMap.RemoteGuid = Guid.NewGuid().ToString();
            await dbB.SaveChangesAsync();
        }

        // Now force a new remote Cash3 GUID on server (simulating superseded row from edit)
        pcA.ActivateAsCurrentApp();
        vmA.Cash3.Denom100 = 3; // 1005 -> 905 (-100)
        vmA.RecalculateAll();
        await vmA.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vmA.IsSaved, vmA.StatusMessage);

        await pcA.SyncEngine.ForceSyncAsync();
        await pcB.SyncEngine.ForceSyncAsync();

        using (var dbB = pcB.Services.GetRequiredService<FuelProDbContext>())
        {
            var updatedCash3B = await dbB.CashDenominations.SingleAsync(c => c.DsmEntryId == syncedEntryB.DsmEntryId && c.CashType == "Cash3");
            Assert.Equal(3, updatedCash3B.Denom100);
            Assert.Equal(905.0, updatedCash3B.TotalAmount, 2);
        }
    }

    [Fact]
    public async Task Issue1_SyncEngine_CashDenomination409Conflict_ReconcilesOntoCanonicalRemoteGuid()
    {
        var server = new FakeSupabaseServer();
        var remoteShiftGuid = Guid.NewGuid().ToString();
        var remoteEntryGuid = Guid.NewGuid().ToString();
        var canonicalCashGuid = Guid.NewGuid().ToString();

        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        int entryId;
        int cashId;
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = await db.Shifts.FirstAsync();
                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "CONFLICT DSM", PumpId = 1, GrossSales = 5000m, TotalCollection = 1000m };
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();
                entryId = entry.DsmEntryId;

                var cash = new CashDenomination { DsmEntryId = entryId, CashType = "Cash3", Denom500 = 1, Denom100 = 2, TotalAmount = 700 };
                db.CashDenominations.Add(cash);
                await db.SaveChangesAsync();
                cashId = cash.CashDenomId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = remoteShiftGuid, StationId = "STATION-01" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = remoteEntryGuid, StationId = "STATION-01" }
                );
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }

            // Queue a local Cash3 insert/update whose local mapping uses a DIFFERENT SyncGuid than Supabase's existing (DsmEntryId, Cash3) row
            db.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "CashDenominations",
                LocalId = cashId,
                RemoteGuid = Guid.NewGuid().ToString(),
                StationId = "STATION-01"
            });
            db.SyncChangeLogs.Add(new SyncChangeLog
            {
                TableName = "CashDenominations",
                RecordId = cashId,
                Operation = "INSERT",
                IsSynced = false,
                SyncGuid = Guid.NewGuid().ToString(),
                StationId = "STATION-01",
                MachineId = "PC-01",
                CreatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
        }

        // Seed remote Supabase with existing equivalent Cash3 under canonicalCashGuid and an older timestamp
        server.SeedRow("Shifts", JObject.FromObject(new { SyncGuid = remoteShiftGuid, station_id = "STATION-01", ShiftDate = DateTime.Today.ToString("yyyy-MM-ddTHH:mm:ss"), ShiftType = "A", updated_at = DateTime.UtcNow.AddMinutes(-10).ToString("o") }));
        server.SeedRow("DsmEntries", JObject.FromObject(new { SyncGuid = remoteEntryGuid, station_id = "STATION-01", ShiftId = remoteShiftGuid, DsmName = "CONFLICT DSM", PumpId = 1, updated_at = DateTime.UtcNow.AddMinutes(-10).ToString("o") }));
        server.SeedRow("CashDenominations", JObject.FromObject(new
        {
            SyncGuid = canonicalCashGuid,
            station_id = "STATION-01",
            DsmEntryId = remoteEntryGuid,
            CashType = "Cash3",
            Denom500 = 1,
            Denom100 = 2,
            TotalAmount = 700.0,
            updated_at = DateTime.UtcNow.AddMinutes(-10).ToString("o")
        }));

        await node.SyncEngine.ForceSyncAsync();

        var remoteCashRows = server.GetRows("CashDenominations");
        Assert.Single(remoteCashRows);
        Assert.Equal(canonicalCashGuid, remoteCashRows[0]["SyncGuid"]?.ToString());
        Assert.Equal(2, (int)remoteCashRows[0]["Denom100"]!);
        Assert.Equal(700.0, (double)remoteCashRows[0]["TotalAmount"]!, 2);

        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var mapping = await db.SyncIdMappings.SingleAsync(m => m.TableName == "CashDenominations" && m.LocalId == cashId);
            Assert.Equal(canonicalCashGuid, mapping.RemoteGuid);
            Assert.False(await db.SyncChangeLogs.AnyAsync(l => l.TableName == "CashDenominations" && !l.IsSynced));
        }
    }

    [Fact]
    public async Task Issue1_SyncEngine_CashDenomination409Conflict_DivergentValuesPreserveLocalAndRemoteWithoutOverwrite()
    {
        var server = new FakeSupabaseServer();
        var remoteShiftGuid = Guid.NewGuid().ToString();
        var remoteEntryGuid = Guid.NewGuid().ToString();
        var canonicalCashGuid = Guid.NewGuid().ToString();

        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        int cashId;
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                var shift = await db.Shifts.FirstAsync();
                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "DIVERGENT DSM", PumpId = 1, GrossSales = 5000m, TotalCollection = 1000m };
                db.DsmEntries.Add(entry);
                await db.SaveChangesAsync();

                var cash = new CashDenomination { DsmEntryId = entry.DsmEntryId, CashType = "Cash3", Denom500 = 1, Denom100 = 2, TotalAmount = 700 };
                db.CashDenominations.Add(cash);
                await db.SaveChangesAsync();
                cashId = cash.CashDenomId;

                db.SyncIdMappings.AddRange(
                    new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = remoteShiftGuid, StationId = "STATION-01" },
                    new SyncIdMapping { TableName = "DsmEntries", LocalId = entry.DsmEntryId, RemoteGuid = remoteEntryGuid, StationId = "STATION-01" },
                    new SyncIdMapping { TableName = "CashDenominations", LocalId = cashId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "STATION-01" }
                );
                db.SyncChangeLogs.Add(new SyncChangeLog
                {
                    TableName = "CashDenominations",
                    RecordId = cashId,
                    Operation = "INSERT",
                    IsSynced = false,
                    SyncGuid = Guid.NewGuid().ToString(),
                    StationId = "STATION-01",
                    MachineId = "PC-01",
                    CreatedAt = DateTime.Now
                });
                await db.SaveChangesAsync();
            }
            finally { FuelProDbContext.BypassTracking = false; }
        }

        server.SeedRow("Shifts", JObject.FromObject(new { SyncGuid = remoteShiftGuid, station_id = "STATION-01", ShiftDate = DateTime.Today.ToString("yyyy-MM-ddTHH:mm:ss"), ShiftType = "A", updated_at = DateTime.UtcNow.AddMinutes(-10).ToString("o") }));
        server.SeedRow("DsmEntries", JObject.FromObject(new { SyncGuid = remoteEntryGuid, station_id = "STATION-01", ShiftId = remoteShiftGuid, DsmName = "DIVERGENT DSM", PumpId = 1, updated_at = DateTime.UtcNow.AddMinutes(-10).ToString("o") }));
        server.SeedRow("CashDenominations", JObject.FromObject(new
        {
            SyncGuid = canonicalCashGuid,
            station_id = "STATION-01",
            DsmEntryId = remoteEntryGuid,
            CashType = "Cash3",
            Denom500 = 1,
            Denom100 = 3,
            TotalAmount = 800.0,
            updated_at = DateTime.UtcNow.AddMinutes(-10).ToString("o")
        }));

        await node.SyncEngine.ForceSyncAsync();

        // Remote row must NOT be overwritten or duplicated
        var remoteCashRows = server.GetRows("CashDenominations");
        Assert.Single(remoteCashRows);
        Assert.Equal(canonicalCashGuid, remoteCashRows[0]["SyncGuid"]?.ToString());
        Assert.Equal(3, (int)remoteCashRows[0]["Denom100"]!);
        Assert.Equal(800.0, (double)remoteCashRows[0]["TotalAmount"]!, 2);

        // Local record and pending log must be preserved for safe recovery
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var localCash = await db.CashDenominations.SingleAsync(c => c.CashDenomId == cashId);
            Assert.Equal(700.0, localCash.TotalAmount, 2);
            Assert.True(await db.SyncChangeLogs.AnyAsync(l => l.TableName == "CashDenominations" && l.RecordId == cashId && !l.IsSynced));
        }
    }

    [Fact]
    public async Task Issue1_ApprovalQueue_ApprovedEntryInspection_HydratesCash3Denominations()
    {
        var server = new FakeSupabaseServer();
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        int entryId;
        var subId = Guid.NewGuid();
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var shift = await db.Shifts.FirstAsync();
            var entry = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                DsmName = "APPROVED CASH3",
                PumpId = 1,
                GrossSales = 2000m,
                TotalInDirect = 2000m,
                TotalCollection = 2000m,
                PaymentCollection = new PaymentCollection { CashDeposit = 1000 },
                CashDenominations = new List<CashDenomination>
                {
                    new() { CashType = "Cash1", Denom500 = 2, TotalAmount = 1000 },
                    new() { CashType = "Cash2", Denom500 = 1, TotalAmount = 500 },
                    new() { CashType = "Cash3", Denom200 = 2, Denom50 = 2, TotalAmount = 500 }
                }
            };
            db.DsmEntries.Add(entry);
            await db.SaveChangesAsync();
            entryId = entry.DsmEntryId;
        }

        using var queueVm = node.Services.GetRequiredService<DsmApprovalQueueViewModel>();
        await queueVm.LoadApprovedSubmissionDetailsAsync(new DsmApprovedSubmissionDto
        {
            SubmissionId = subId,
            DsmEntryId = entryId,
            DsmName = "APPROVED CASH3",
            PumpId = 1,
            ShiftDate = DateTime.Today,
            ShiftType = "A",
            GrossSales = 2000.0,
            TotalCollection = 2000.0
        });

        Assert.Equal(2, queueVm.Cash1.Denom500);
        Assert.Equal(1, queueVm.Cash2.Denom500);
        Assert.Equal(2, queueVm.Cash3.Denom200);
        Assert.Equal(2, queueVm.Cash3.Denom50);
        Assert.Equal(500.0, queueVm.Cash3.TotalAmount, 2);
        Assert.True(queueVm.IsCash3Enabled);
    }

    [Fact]
    public async Task Issue1_SyncEngine_PullSettingsFeatureToggle_RefreshesCacheAndNotifies()
    {
        var server = new FakeSupabaseServer();
        using var node = new TestNode("PC-B", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        var featureSvc = node.Services.GetRequiredService<IFeatureToggleService>();
        Assert.False(featureSvc.IsFeatureEnabled("Operations_Cash1Denominations", false));

        bool eventFired = false;
        featureSvc.FeatureConfigurationChanged += () => eventFired = true;

        var remoteSettingsGuid = Guid.NewGuid().ToString();
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var localSettingId = await db.Settings.Select(s => s.SettingId).FirstAsync();
            db.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "Settings",
                LocalId = localSettingId,
                RemoteGuid = remoteSettingsGuid,
                StationId = "STATION-01"
            });
            await db.SaveChangesAsync();
        }

        var toggledFeatures = new List<AppFeatureSetting>
        {
            new() { FeatureKey = "Operations_Cash1Denominations", TargetRole = "Global", DisplayName = "Cash 1 Denominations", Category = "Operations", DisplayOrder = 1, IsEnabled = true }
        };
        server.SeedRow("Settings", JObject.FromObject(new
        {
            SyncGuid = remoteSettingsGuid,
            station_id = "STATION-01",
            HsdRate = 90.0,
            MsIRate = 100.0,
            MsIIRate = 100.0,
            PumpStationName = "Mitali Service Station",
            LastUpdated = DateTime.UtcNow.ToString("o"),
            updated_at = DateTime.UtcNow.ToString("o"),
            AppFeatureSettingsJson = JsonConvert.SerializeObject(toggledFeatures)
        }));

        await node.SyncEngine.ForceSyncAsync();

        Assert.True(eventFired);
        Assert.True(featureSvc.IsFeatureEnabled("Operations_Cash1Denominations", false));
    }

    [Fact]
    public async Task Issue3_DsmEntry_SwitchItemizedTidFromPhonePeToMobiKwik_ClearsScalarAndPreventsDoubleCount()
    {
        var server = new FakeSupabaseServer();
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        // 1. Create and save DSM entry with itemized PHONEPE TID = 5000
        using var vm = node.Services.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = DateTime.Today;
        vm.SelectedShift = "A";
        vm.DsmName = "TID SWITCH DSM";
        await vm.LoadDynamicCollectionTypesAsync();
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        vm.NozzleReadings.Clear();
        vm.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 150, Rate = 100, OnRowChanged = vm.RecalculateAll }); // Gross = 5000

        vm.TidTransactions.Add(new DsmTidTransactionRow
        {
            TransactionId = Guid.NewGuid().ToString("D"),
            CollectionTypeCode = "PHONEPE",
            Slot = "Morning",
            Tid = "TID-PH-1",
            Batch = "B1",
            Amount = 5000,
            OnRowChanged = vm.OnTidTransactionsChanged
        });
        vm.OnTidTransactionsChanged();

        Assert.Equal(5000.0, vm.PhonePeMorning ?? 0, 2);
        Assert.Equal(5000.0, vm.FinalAdjusted, 2);
        Assert.Equal(0.0, vm.Difference, 2);

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);
        int entryId = vm.EditingEntryId!.Value;

        // 2. Reopen entry in fresh ViewModel and switch TID payment method PHONEPE -> MOBIKWIK
        var repo = node.Services.GetRequiredService<IDsmEntryRepository>();
        var loaded = (await repo.GetFullEntryAsync(entryId)).Data!;
        using var editVm = node.Services.GetRequiredService<DsmEntryViewModel>();
        await editVm.HydrateFromEntryAsync(loaded);

        Assert.Single(editVm.TidTransactions);
        Assert.Equal("PHONEPE", editVm.TidTransactions[0].CollectionTypeCode);
        Assert.Equal(5000.0, editVm.PhonePeMorning ?? 0, 2);

        editVm.TidTransactions[0].CollectionTypeCode = "MOBIKWIK";

        Assert.Null(editVm.PhonePeMorning);
        Assert.Null(editVm.PhonePeNight);
        Assert.Equal(5000.0, editVm.TotalPaymentIn, 2);
        Assert.Equal(5000.0, editVm.FinalAdjusted, 2);
        Assert.Equal(0.0, editVm.Difference, 2);

        await editVm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(editVm.IsSaved, editVm.StatusMessage);

        using var db = node.Services.GetRequiredService<FuelProDbContext>();
        var savedEntry = await db.DsmEntries
            .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
            .SingleAsync(e => e.DsmEntryId == entryId);
        Assert.Equal(0.0, savedEntry.PaymentCollection!.PhonePeMorning, 2);
        Assert.Equal(0.0, savedEntry.PaymentCollection.PhonePeNight, 2);
        Assert.Equal(5000m, savedEntry.TotalCollection);
        Assert.Equal(0m, savedEntry.Mismatch);
        var items = savedEntry.PaymentCollection.GetAllItems().ToList();
        Assert.Single(items);
        Assert.Equal("MOBIKWIK", items[0].CollectionTypeCode);
        Assert.Equal(5000.0, items[0].Amount, 2);
    }

    [Fact]
    public async Task Issue3_DsmEntry_PetroCardAndCreditCardTidSwitch_AndManualPhonePePreservation()
    {
        var server = new FakeSupabaseServer();
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        using var vm = node.Services.GetRequiredService<DsmEntryViewModel>();
        vm.SelectedDate = DateTime.Today;
        vm.SelectedShift = "A";
        vm.DsmName = "MIXED TID DSM";
        await vm.LoadDynamicCollectionTypesAsync();
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        vm.NozzleReadings.Clear();
        vm.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 155, Rate = 100, OnRowChanged = vm.RecalculateAll }); // Gross = 5500

        // Manual scalar PhonePe = 500 + itemized PETROCARD TID = 5000
        vm.PhonePeMorning = 500;
        vm.TidTransactions.Add(new DsmTidTransactionRow
        {
            TransactionId = Guid.NewGuid().ToString("D"),
            CollectionTypeCode = "PETROCARD",
            Slot = "Morning",
            Tid = "TID-PC-1",
            Batch = "B1",
            Amount = 5000,
            OnRowChanged = vm.OnTidTransactionsChanged
        });
        vm.OnTidTransactionsChanged();
        Assert.Equal(5500.0, vm.FinalAdjusted, 2);
        Assert.Equal(0.0, vm.Difference, 2);

        // Switch PETROCARD -> CREDIT_CARD -> MOBIKWIK: manual PhonePe (500) must remain untouched, scalars for PetroCard/CreditCard must clear!
        vm.TidTransactions[0].CollectionTypeCode = "CREDIT_CARD";
        Assert.Null(vm.PetroCardMorning);
        Assert.Equal(5000.0, vm.CreditCardMorning ?? 0, 2);
        Assert.Equal(500.0, vm.PhonePeMorning ?? 0, 2);
        Assert.Equal(5500.0, vm.FinalAdjusted, 2);
        Assert.Equal(0.0, vm.Difference, 2);

        vm.TidTransactions[0].CollectionTypeCode = "MOBIKWIK";
        Assert.Null(vm.CreditCardMorning);
        Assert.Equal(500.0, vm.PhonePeMorning ?? 0, 2);
        Assert.Equal(5500.0, vm.FinalAdjusted, 2);
        Assert.Equal(0.0, vm.Difference, 2);

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);

        using var db = node.Services.GetRequiredService<FuelProDbContext>();
        var saved = await db.DsmEntries
            .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
            .SingleAsync(e => e.DsmEntryId == vm.EditingEntryId!.Value);
        Assert.Equal(500.0, saved.PaymentCollection!.PhonePeMorning, 2);
        Assert.Equal(0.0, saved.PaymentCollection.PetroCardMorning, 2);
        Assert.Equal(0.0, saved.PaymentCollection.CreditCardMorning, 2);
        Assert.Equal(5500m, saved.TotalCollection);
        Assert.Equal(0m, saved.Mismatch);
    }

    [Fact]
    public async Task Issue3_ApprovalQueue_SwitchManualTidFromPhonePeToMobiKwik_ClearsUpiScalarAndPreventsDoubleCount()
    {
        var server = new FakeSupabaseServer();
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        var subId = Guid.NewGuid();
        node.MockSupabase.ReadingsBySub[subId] = new List<dynamic>
        {
            CreateReading(50) // 50L * 100 = 5000
        };
        node.MockSupabase.CollectionsBySub[subId] = CreateCollection(upi: 5000);
        var metadataJson = JsonConvert.SerializeObject(new
        {
            formatVersion = 3,
            manualTidTransactions = new[]
            {
                new { transactionId = Guid.NewGuid().ToString("D"), mode = "PHONEPE", amount = 5000.0, tid = "T1", batch = "B1", slot = "Morning" }
            }
        });

        using var queueVm = node.Services.GetRequiredService<DsmApprovalQueueViewModel>();
        queueVm.SelectedSubmission = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = "APPROVAL SWITCH DSM",
            PumpId = 1,
            ShiftDate = DateTime.Today,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow,
            MetadataJson = metadataJson
        };
        if (queueVm.ActiveDetailsLoadTask != null)
        {
            await queueVm.ActiveDetailsLoadTask;
        }

        Assert.Single(queueVm.ManualTidTransactions);
        Assert.Equal(5000.0, queueVm.UpiAmount, 2);

        // Manager switches mode from PhonePe -> MOBIKWIK
        queueVm.ManualTidTransactions[0].Mode = "MOBIKWIK";

        Assert.Equal(0.0, queueVm.UpiAmount, 2);
        Assert.Equal(5000.0, queueVm.TotalCollections, 2);
        Assert.Equal(0.0, queueVm.ShortAmount, 2);
        Assert.Equal(0.0, queueVm.ExcessAmount, 2);

        await queueVm.ApproveCommand.ExecuteAsync(null);

        using var db = node.Services.GetRequiredService<FuelProDbContext>();
        var saved = await db.DsmEntries
            .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
            .SingleAsync(e => e.DsmName == "APPROVAL SWITCH DSM");
        Assert.Equal(0.0, saved.PaymentCollection!.PhonePeMorning, 2);
        Assert.Equal(5000m, saved.TotalCollection);
        Assert.Equal(0m, saved.Mismatch);
    }

    private static dynamic CreateReading(double litres)
    {
        dynamic r = new ExpandoObject();
        r.NozzleId = 1;
        r.OpeningReading = 100.0;
        r.ClosingReading = 100.0 + litres;
        r.Rate = 100.0;
        r.PumpId = 1;
        r.FuelType = "MS-I";
        return r;
    }

    private static ExpandoObject CreateCollection(double upi = 0)
    {
        dynamic c = new ExpandoObject();
        c.Cash = 0.0;
        c.UPI = upi;
        c.Card = 0.0;
        c.PetroCard = 0.0;
        c.CashDeposit = 0.0;
        c.Others = 0.0;
        c.Credit = 0.0;
        c.Expense = 0.0;
        c.ExpenseNotes = "";
        c.Short = 0.0;
        c.Excess = 0.0;
        return (ExpandoObject)c;
    }
}
