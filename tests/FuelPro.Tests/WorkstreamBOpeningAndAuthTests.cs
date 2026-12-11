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
public class WorkstreamBOpeningAndAuthTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public WorkstreamBOpeningAndAuthTests()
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

        public MockSupabaseDsmService(SyncConfigService config) : base(config) { }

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

    private sealed class MockFinancialCalculationService : IFinancialCalculationService
    {
        public Task<FinancialCalculationResult> CalculateFinancialsAsync(DateTime startDate, DateTime endDate) => Task.FromResult(new FinancialCalculationResult());
        public Task<List<DsmSalaryRowDto>> CalculateDsmSalariesAsync(int year, int month) => Task.FromResult(new List<DsmSalaryRowDto>());
        public Task<OilDefStockReportDto> GenerateStockReportAsync(int year, int month) => Task.FromResult(new OilDefStockReportDto());
        public Task SaveDsmSalaryAdjustmentsAsync(int year, int month, List<DsmSalaryRowDto> rows) => Task.CompletedTask;
        public Task DeleteDsmSalaryAdjustmentAsync(int year, int month, string dsmName) => Task.CompletedTask;
    }

    private sealed class FakeSupabaseServer
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public Func<HttpRequestMessage, string?, HttpResponseMessage?>? CustomInterceptor { get; set; }

        public HttpMessageHandler CreateHandler() => new Handler(this);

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

            if (request.Method == HttpMethod.Get)
            {
                List<JObject> snapshot;
                lock (_gate)
                {
                    snapshot = _tables.TryGetValue(tableName, out var rows)
                        ? rows.Select(r => (JObject)r.DeepClone()).ToList()
                        : new List<JObject>();
                }

                if (!string.IsNullOrWhiteSpace(query))
                {
                    foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var idx = part.IndexOf('=');
                        if (idx <= 0) continue;
                        var key = part.Substring(0, idx);
                        var val = part.Substring(idx + 1);
                        if (val.StartsWith("eq."))
                        {
                            var expected = Uri.UnescapeDataString(val.Substring(3));
                            snapshot = snapshot.Where(r => string.Equals(r[key]?.ToString(), expected, StringComparison.OrdinalIgnoreCase)).ToList();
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
                }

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
        public AuthService Auth => Services.GetRequiredService<AuthService>();
        public FuelPro.Sync.Security.IOperatorSessionService Sessions => Services.GetRequiredService<FuelPro.Sync.Security.IOperatorSessionService>();
        public MockSupabaseDsmService MockSupabase => (MockSupabaseDsmService)Services.GetRequiredService<SupabaseDsmService>();

        public TestNode(string machineId, string stationId, FakeSupabaseServer server, List<string> tempDirs)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"FuelPro_WB_{machineId}_{Guid.NewGuid():N}");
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
            services.AddTransient<IFinancialCalculationService, MockFinancialCalculationService>();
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
            services.AddSingleton<FuelPro.Sync.Security.IInstallationIdentityProvider>(_ =>
                new FuelPro.Sync.Security.InstallationIdentityProvider(dir, () => new FuelPro.Sync.Security.InstallationEnvironmentSnapshot(
                    "TEST-MACHINE-GUID", Environment.UserName, machineId, dir, true)));
            services.AddSingleton<FuelPro.Sync.Security.IOperatorSessionService>(sp =>
                new FuelPro.Sync.Security.CloudOperatorSessionService(
                    sp.GetRequiredService<FuelPro.Sync.Security.IInstallationIdentityProvider>(),
                    supabaseClient));
            services.AddSingleton<SyncConfigService>(sp =>
            {
                var cfg = new SyncConfigService(sp, sp.GetRequiredService<FuelPro.Sync.Security.IInstallationIdentityProvider>());
                cfg.OperatorSessionService = sp.GetRequiredService<FuelPro.Sync.Security.IOperatorSessionService>();
                return cfg;
            });
            services.AddSingleton<StationPairingService>();
            services.AddSingleton<SyncEngine>();
            services.AddSingleton<ISyncSaveCoordinator>(_ => Services!.GetRequiredService<SyncEngine>());
            services.AddSingleton<DsmSubmissionPollingService>();
            services.AddTransient<DsmAuthAdminService>();
            services.AddSingleton<MockSupabaseDsmService>();
            services.AddSingleton<SupabaseDsmService>(sp => sp.GetRequiredService<MockSupabaseDsmService>());
            services.AddSingleton<DraftService>();

            services.AddTransient<DsmEntryViewModel>();
            services.AddTransient<DsmApprovalQueueViewModel>();
            services.AddTransient<FinalCalculationViewModel>();
            services.AddTransient<DsmManagementViewModel>();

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

                ctx.Users.AddRange(
                    new User { Username = "Admin", Role = "Manager", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), IsActive = true, CreatedAt = now },
                    new User { Username = "Owner", Role = "Owner", PinHash = BCrypt.Net.BCrypt.HashPassword("5678"), IsActive = true, CreatedAt = now },
                    new User { Username = "Developer", Role = "Developer", PinHash = BCrypt.Net.BCrypt.HashPassword("9999"), IsActive = true, CreatedAt = now }
                );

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
                    new CollectionTypeMaster { Code = "CREDIT_CARD", DisplayName = "Credit / Debit Card", Category = "Card", HasTidBatch = true, HasOtp = true, DisplayOrder = 2, IsActive = true, IsSystem = true, EnableMorning = true, EnableDay = true, EnableNight = true, CreatedAt = now }
                );
                ctx.SaveChanges();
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

    [Fact]
    public async Task Issue4_CanonicalDefaults_ContainsAllowManagerEditOpeningReadings_DisabledByDefault_AndSeedBackfills()
    {
        var canonical = AppFeatureSetting.GetCanonicalDefaults()
            .FirstOrDefault(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings");

        Assert.NotNull(canonical);
        Assert.Equal("Manager", canonical!.TargetRole);
        Assert.False(canonical.IsEnabled);

        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, body) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
                {
                    var reqObj = JObject.Parse(body!);
                    if (reqObj["action"]?.ToString() == "verify_operator")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonConvert.SerializeObject(new
                            {
                                success = true,
                                operator_token = "verified-op-tok",
                                resolved_role = "Manager",
                                username = "Admin",
                                expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O")
                            }), Encoding.UTF8, "application/json")
                        };
                    }
                }
                return null;
            }
        };
        using var node = new TestNode("PC-SEED", "STATION-01", server, _tempDirs);
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var settingRow = await db.AppFeatureSettings
                .FirstOrDefaultAsync(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings");
            Assert.NotNull(settingRow);
            db.AppFeatureSettings.Remove(settingRow!);
            await db.SaveChangesAsync();

            await SeedData.InitializeAsync(db);

            var reseeded = await db.AppFeatureSettings
                .FirstOrDefaultAsync(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings");
            Assert.NotNull(reseeded);
            Assert.False(reseeded!.IsEnabled);

            reseeded.IsEnabled = true;
            await db.SaveChangesAsync();

            await SeedData.InitializeAsync(db);
            var preserved = await db.AppFeatureSettings
                .FirstAsync(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings");
            Assert.True(preserved.IsEnabled);
        }
    }

    [Fact]
    public async Task Issue4_ManagerDisabled_BlocksOpeningEditInVmAndService_PreservesContinuityAndExistingOverride()
    {
        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, body) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
                {
                    var reqObj = JObject.Parse(body!);
                    if (reqObj["action"]?.ToString() == "verify_operator")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonConvert.SerializeObject(new
                            {
                                success = true,
                                operator_token = "verified-op-tok",
                                resolved_role = "Manager",
                                username = "Admin",
                                expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O")
                            }), Encoding.UTF8, "application/json")
                        };
                    }
                }
                return null;
            }
        };
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        // Seed completed Shift A so Shift B continuity expects OpeningReading = 250.00
        var dsmService = node.Services.GetRequiredService<DsmEntryService>();
        var shiftASave = await dsmService.SaveCompleteEntryAsync(
            DateTime.Today,
            "A",
            "DSM SHIFT A",
            1,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 200.0, ClosingReading = 250.0, Rate = 100.0, Amount = 5000.0 }
            },
            new PaymentCollection { CashDeposit = 5000.0 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination>());
        Assert.True(shiftASave.Success, shiftASave.Error);

        var login = await node.Auth.LoginAsync("Admin", "1234");
        Assert.True(login.Success, login.Error);

        using var vm = node.Services.GetRequiredService<DsmEntryViewModel>();
        Assert.False(vm.CanEditOpeningReadings);
        Assert.True(vm.IsOpeningReadingReadOnly);

        vm.SelectedDate = DateTime.Today;
        vm.SelectedShift = "B";
        vm.DsmName = "DSM SHIFT B";
        await vm.LoadDynamicCollectionTypesAsync();
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);
        await Task.Delay(50);

        Assert.Single(vm.NozzleReadings);
        Assert.Equal(250.0, vm.NozzleReadings[0].OpeningReading ?? 0, 2);

        // Unauthorized tampering of OpeningReading in Manager ViewModel must be rejected before save
        vm.NozzleReadings[0].OpeningReading = 240.0;
        vm.NozzleReadings[0].ClosingReading = 300.0;
        vm.Cash1.Denom500 = 12; // 6000
        vm.RecalculateAll();

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.False(vm.IsSaved);
        Assert.Contains("cannot be manually edited", vm.ValidationSummary, StringComparison.OrdinalIgnoreCase);

        // Service boundary must also reject direct bypass by a Manager
        var serviceBypass = await dsmService.SaveCompleteEntryAsync(
            DateTime.Today,
            "B",
            "DSM SHIFT B",
            1,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 240.0, ClosingReading = 300.0, Rate = 100.0, Amount = 6000.0 }
            },
            new PaymentCollection { CashDeposit = 6000.0 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination>());
        Assert.False(serviceBypass.Success);
        Assert.Contains("permission", serviceBypass.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // Saving with the continuity opening (250.0) succeeds
        vm.NozzleReadings[0].OpeningReading = 250.0;
        vm.NozzleReadings[0].ClosingReading = 300.0;
        vm.Cash1.Denom500 = 10; // 5000
        vm.RecalculateAll();

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);

        // Also test existing-entry edge case: entry saved earlier with custom opening (e.g. Owner/enabled)
        // remains editable for Cash 3 by Manager as long as OpeningReading stays untouched.
        int entryBId = vm.EditingEntryId!.Value;
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var nr = await db.NozzleReadings.FirstAsync(r => r.DsmEntryId == entryBId);
            nr.OpeningReading = 245.0; // Pretend saved previously under Owner/enabled setting
            nr.SaleLitres = 55.0;
            nr.Amount = 5500.0;
            var entry = await db.DsmEntries.FirstAsync(e => e.DsmEntryId == entryBId);
            entry.GrossSales = 5500m;
            await db.SaveChangesAsync();
        }

        var repo = node.Services.GetRequiredService<IDsmEntryRepository>();
        var loaded = (await repo.GetFullEntryAsync(entryBId)).Data!;
        using var editVm = node.Services.GetRequiredService<DsmEntryViewModel>();
        await editVm.HydrateFromEntryAsync(loaded);
        Assert.True(editVm.IsOpeningReadingReadOnly);
        Assert.Equal(245.0, editVm.NozzleReadings[0].OpeningReading ?? 0, 2);

        editVm.Cash3.Denom100 = 5; // 500 Cash 3 edit without touching OpeningReading
        editVm.Cash1.Denom500 = 10; // Total 5500
        editVm.RecalculateAll();

        await editVm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(editVm.IsSaved, editVm.StatusMessage);
    }

    [Fact]
    public async Task Issue4_ManagerEnabled_OwnerAndDeveloper_CanEditOpeningReading()
    {
        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, body) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
                {
                    var reqObj = JObject.Parse(body!);
                    if (reqObj["action"]?.ToString() == "verify_operator")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonConvert.SerializeObject(new
                            {
                                success = true,
                                operator_token = "verified-op-tok",
                                resolved_role = "Manager",
                                username = "Admin",
                                expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O")
                            }), Encoding.UTF8, "application/json")
                        };
                    }
                }
                return null;
            }
        };
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        // Seed Shift A closing = 250
        var dsmService = node.Services.GetRequiredService<DsmEntryService>();
        await dsmService.SaveCompleteEntryAsync(
            DateTime.Today,
            "A",
            "DSM SHIFT A",
            1,
            new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 200.0, ClosingReading = 250.0, Rate = 100.0, Amount = 5000.0 }
            },
            new PaymentCollection { CashDeposit = 5000.0 },
            new List<DebitEntry>(),
            new List<TestingEntry>(),
            new List<Expense>(),
            new List<CashDenomination>());

        // Owner can override opening even while toggle is FALSE
        Assert.True((await node.Auth.LoginAsync("Owner", "5678")).Success);
        using (var ownerVm = node.Services.GetRequiredService<DsmEntryViewModel>())
        {
            Assert.True(ownerVm.CanEditOpeningReadings);
            Assert.False(ownerVm.IsOpeningReadingReadOnly);
            ownerVm.SelectedDate = DateTime.Today;
            ownerVm.SelectedShift = "B";
            ownerVm.DsmName = "DSM OWNER OVERRIDE";
            await ownerVm.LoadDynamicCollectionTypesAsync();
            ownerVm.NozzleReadings.Clear();
            ownerVm.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 248.0, ClosingReading = 298.0, Rate = 100.0, OnRowChanged = ownerVm.RecalculateAll });
            ownerVm.Cash1.Denom500 = 10;
            ownerVm.RecalculateAll();
            await ownerVm.SaveEntryCommand.ExecuteAsync(null);
            Assert.True(ownerVm.IsSaved, ownerVm.StatusMessage);
        }

        // Manager logged in while toggle OFF -> read-only; then toggle turned ON -> Manager can edit dynamically
        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);
        using var mgrVm = node.Services.GetRequiredService<DsmEntryViewModel>();
        Assert.True(mgrVm.IsOpeningReadingReadOnly);

        var featureSvc = node.Services.GetRequiredService<IFeatureToggleService>();
        var features = await featureSvc.GetAllFeaturesAsync();
        features.First(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings").IsEnabled = true;
        await featureSvc.SaveFeaturesAsync(features);

        Assert.True(mgrVm.CanEditOpeningReadings);
        Assert.False(mgrVm.IsOpeningReadingReadOnly);

        mgrVm.SelectedDate = DateTime.Today;
        mgrVm.SelectedShift = "C";
        mgrVm.DsmName = "DSM MANAGER ENABLED";
        await mgrVm.LoadDynamicCollectionTypesAsync();
        mgrVm.NozzleReadings.Clear();
        mgrVm.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 300.0, ClosingReading = 340.0, Rate = 100.0, OnRowChanged = mgrVm.RecalculateAll });
        mgrVm.Cash1.Denom500 = 8;
        mgrVm.RecalculateAll();
        await mgrVm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(mgrVm.IsSaved, mgrVm.StatusMessage);
    }

    [Fact]
    public async Task Issue4_FeatureToggleSyncsAcrossComputers_AndRefreshesActiveManagerViewModel()
    {
        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, body) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
                {
                    var reqObj = JObject.Parse(body!);
                    if (reqObj["action"]?.ToString() == "verify_operator")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonConvert.SerializeObject(new
                            {
                                success = true,
                                operator_token = "verified-op-tok",
                                resolved_role = "Manager",
                                username = "Admin",
                                expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O")
                            }), Encoding.UTF8, "application/json")
                        };
                    }
                }
                return null;
            }
        };
        using var nodeA = new TestNode("PC-A", "STATION-01", server, _tempDirs);
        using var nodeB = new TestNode("PC-B", "STATION-01", server, _tempDirs);

        var sharedSettingsGuid = Guid.NewGuid().ToString();
        foreach (var node in new[] { nodeA, nodeB })
        {
            using var db = node.Services.GetRequiredService<FuelProDbContext>();
            var sid = await db.Settings.Select(s => s.SettingId).FirstAsync();
            db.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "Settings",
                LocalId = sid,
                RemoteGuid = sharedSettingsGuid,
                StationId = "STATION-01"
            });
            await db.SaveChangesAsync();
        }

        Assert.True((await nodeB.Auth.LoginAsync("Admin", "1234")).Success);
        using var vmB = nodeB.Services.GetRequiredService<DsmEntryViewModel>();
        using var queueVmB = nodeB.Services.GetRequiredService<DsmApprovalQueueViewModel>();
        Assert.True(vmB.IsOpeningReadingReadOnly);
        Assert.True(queueVmB.IsOpeningReadingReadOnly);

        // Developer enables toggle on PC-A and syncs up
        Assert.True((await nodeA.Auth.LoginAsync("Developer", "9999")).Success);
        var featA = nodeA.Services.GetRequiredService<IFeatureToggleService>();
        var allA = await featA.GetAllFeaturesAsync();
        allA.First(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings").IsEnabled = true;
        await featA.SaveFeaturesAsync(allA);
        await nodeA.SyncEngine.ForceSyncAsync();

        // PC-B pulls settings and raises FeatureConfigurationChanged -> live UI updates immediately
        await nodeB.SyncEngine.ForceSyncAsync();
        Assert.True(nodeB.Services.GetRequiredService<IFeatureToggleService>().IsFeatureEnabled("Operations_AllowManagerEditOpeningReadings", false));
        Assert.False(vmB.IsOpeningReadingReadOnly);
        Assert.False(queueVmB.IsOpeningReadingReadOnly);

        // Disable back on PC-A -> sync -> PC-B locks again
        allA.First(f => f.FeatureKey == "Operations_AllowManagerEditOpeningReadings").IsEnabled = false;
        await featA.SaveFeaturesAsync(allA);
        await nodeA.SyncEngine.ForceSyncAsync();

        await nodeB.SyncEngine.ForceSyncAsync();
        Assert.False(nodeB.Services.GetRequiredService<IFeatureToggleService>().IsFeatureEnabled("Operations_AllowManagerEditOpeningReadings", true));
        Assert.True(vmB.IsOpeningReadingReadOnly);
        Assert.True(queueVmB.IsOpeningReadingReadOnly);
    }

    [Fact]
    public async Task Issue4_DsmApprovalQueue_ManagerCannotModifySubmittedOpeningWhenDisabled_CanApproveUntouched()
    {
        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, body) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
                {
                    var reqObj = JObject.Parse(body!);
                    if (reqObj["action"]?.ToString() == "verify_operator")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonConvert.SerializeObject(new
                            {
                                success = true,
                                operator_token = "verified-op-tok",
                                resolved_role = "Manager",
                                username = "Admin",
                                expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O")
                            }), Encoding.UTF8, "application/json")
                        };
                    }
                }
                return null;
            }
        };
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();

        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);

        var subId = Guid.NewGuid();
        dynamic reading = new ExpandoObject();
        reading.NozzleId = 1;
        reading.OpeningReading = 100.0;
        reading.ClosingReading = 150.0;
        reading.Rate = 100.0;
        reading.PumpId = 1;
        reading.FuelType = "MS-I";
        node.MockSupabase.ReadingsBySub[subId] = new List<dynamic> { reading };

        dynamic coll = new ExpandoObject();
        coll.Cash = 0.0;
        coll.UPI = 0.0;
        coll.Card = 0.0;
        coll.PetroCard = 0.0;
        coll.CashDeposit = 5000.0;
        coll.Others = 0.0;
        coll.Credit = 0.0;
        coll.Expense = 0.0;
        coll.ExpenseNotes = "";
        coll.Short = 0.0;
        coll.Excess = 0.0;
        node.MockSupabase.CollectionsBySub[subId] = (ExpandoObject)coll;

        using var queueVm = node.Services.GetRequiredService<DsmApprovalQueueViewModel>();
        Assert.True(queueVm.IsOpeningReadingReadOnly);

        queueVm.SelectedSubmission = new DsmPendingSubmission
        {
            Id = subId,
            DsmName = "MOBILE DSM",
            PumpId = 1,
            ShiftDate = DateTime.Today,
            ShiftType = "A",
            SubmittedAt = DateTime.UtcNow
        };
        if (queueVm.ActiveDetailsLoadTask != null)
        {
            await queueVm.ActiveDetailsLoadTask;
        }

        Assert.Single(queueVm.NozzleReadings);
        Assert.Equal(100.0, queueVm.NozzleReadings[0].OpeningReading, 2);
        Assert.Equal(100.0, queueVm.NozzleReadings[0].SubmittedOpeningReading, 2);

        // Manager tries to tamper with mobile-submitted opening reading -> blocked
        queueVm.NozzleReadings[0].OpeningReading = 90.0;
        await queueVm.ApproveCommand.ExecuteAsync(null);
        Assert.Contains("permission", queueVm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            Assert.Empty(await db.DsmEntries.ToListAsync());
        }

        // Restoring original mobile-submitted opening allows approval cleanly
        queueVm.NozzleReadings[0].OpeningReading = 100.0;
        await queueVm.ApproveCommand.ExecuteAsync(null);
        Assert.DoesNotContain("permission", queueVm.StatusMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var entry = await db.DsmEntries.Include(e => e.NozzleReadings).SingleAsync();
            Assert.Equal(100.0, entry.NozzleReadings.Single().OpeningReading, 2);
        }
    }

    [Fact]
    public async Task Issue5_DsmAuthAdminService_CallsEdgeFunction_WithoutServiceRoleKey_AndPreservesPasswordWhitespace()
    {
        var capturedBodies = new List<JObject>();
        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, body) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase))
                {
                    var reqObj = JObject.Parse(body!);
                    if (reqObj["action"]?.ToString() == "verify_operator")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonConvert.SerializeObject(new
                            {
                                success = true,
                                operator_token = "verified-op-tok",
                                resolved_role = "Manager",
                                username = "Admin",
                                expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToString("O")
                            }), Encoding.UTF8, "application/json")
                        };
                    }
                }
                if (!req.RequestUri!.AbsolutePath.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
                    return null;

                Assert.Equal(HttpMethod.Post, req.Method);
                Assert.True(req.Headers.Contains("apikey"));
                Assert.NotNull(req.Headers.Authorization);
                Assert.DoesNotContain("service_role", req.Headers.Authorization!.Parameter ?? "", StringComparison.OrdinalIgnoreCase);

                var parsed = JObject.Parse(body!);
                capturedBodies.Add(parsed);
                var action = parsed["action"]?.ToString();

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonConvert.SerializeObject(new
                        {
                            success = true,
                            authUserId = action == "create" ? "11111111-1111-1111-1111-111111111111" : parsed["auth_user_id"]?.ToString()
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }
        };

        using var node = new TestNode("PC-SEC-02", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();
        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);
        node.Sessions.SetOperatorSession(new FuelPro.Sync.Security.OperatorCloudSession(
            "op-tok-sec02", "Admin", "Manager", "STATION-01", "PC-SEC-02", DateTimeOffset.UtcNow.AddMinutes(30)));

        // Explicitly confirm NO service_role key exists on this Secondary workstation
        var cfg = node.Services.GetRequiredService<SyncConfigService>();
        var settings = await cfg.GetSettingsAsync();
        Assert.True(string.IsNullOrEmpty(settings.SupabaseServiceRoleKey));

        var adminSvc = node.Services.GetRequiredService<DsmAuthAdminService>();
        var rawCreatePw = "  Spaced#Pass 1  ";
        var createRes = await adminSvc.CreateDsmAuthUserAsync("dsm@pump.in", "9876543210", rawCreatePw, "Test DSM", "E01");
        Assert.True(createRes.Success, createRes.Error);
        Assert.Equal("11111111-1111-1111-1111-111111111111", createRes.Data);
        Assert.Equal("create", capturedBodies[0]["action"]?.ToString());
        Assert.Equal("PC-SEC-02", capturedBodies[0]["machine_id"]?.ToString());
        Assert.Equal("STATION-01", capturedBodies[0]["station_id"]?.ToString());
        Assert.False(capturedBodies[0].ContainsKey("actor_role"));
        Assert.Equal(rawCreatePw, capturedBodies[0]["password"]?.ToString());

        var rawUpdatedPw = " New$Pass 99 ";
        var pwRes = await adminSvc.UpdateDsmAuthUserPasswordAsync(createRes.Data, rawUpdatedPw);
        Assert.True(pwRes.Success, pwRes.Error);
        Assert.Equal("update_password", capturedBodies[1]["action"]?.ToString());
        Assert.Equal(rawUpdatedPw, capturedBodies[1]["new_password"]?.ToString());

        var toggleRes = await adminSvc.ToggleDsmAuthUserActiveAsync(createRes.Data, false);
        Assert.True(toggleRes.Success, toggleRes.Error);
        Assert.Equal("toggle_active", capturedBodies[2]["action"]?.ToString());
        Assert.False(capturedBodies[2]["is_active"]!.Value<bool>());

        var delRes = await adminSvc.DeleteDsmAuthUserAsync(createRes.Data);
        Assert.True(delRes.Success, delRes.Error);
        Assert.Equal("delete", capturedBodies[3]["action"]?.ToString());
    }

    [Fact]
    public async Task Issue5_DsmAuthAdminService_HandlesServerErrorsAndUnauthorizedCleanly()
    {
        HttpStatusCode nextStatus = HttpStatusCode.Forbidden;
        string nextBody = "{\"success\":false,\"code\":\"TERTIARY_READ_ONLY\",\"error\":\"Tertiary workstations have read-only access.\"}";

        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, _) =>
            {
                if (!req.RequestUri!.AbsolutePath.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
                    return null;
                return new HttpResponseMessage(nextStatus)
                {
                    Content = new StringContent(nextBody, Encoding.UTF8, "application/json")
                };
            }
        };

        using var node = new TestNode("PC-TERT", "STATION-01", server, _tempDirs);
        var adminSvc = node.Services.GetRequiredService<DsmAuthAdminService>();

        // Unauthenticated caller must fail cleanly before HTTP call
        var unauthRes = await adminSvc.UpdateDsmAuthUserPasswordAsync("11111111-1111-1111-1111-111111111111", "secret123");
        Assert.False(unauthRes.Success);
        Assert.Contains("Authentication is required", unauthRes.Error, StringComparison.OrdinalIgnoreCase);

        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);
        node.Sessions.SetOperatorSession(new FuelPro.Sync.Security.OperatorCloudSession(
            "op-tok-tert", "Admin", "Manager", "STATION-01", "PC-TERT", DateTimeOffset.UtcNow.AddMinutes(30)));

        var forbiddenRes = await adminSvc.UpdateDsmAuthUserPasswordAsync("11111111-1111-1111-1111-111111111111", "secret123");
        Assert.False(forbiddenRes.Success);
        Assert.Contains("read-only", forbiddenRes.Error, StringComparison.OrdinalIgnoreCase);

        nextStatus = HttpStatusCode.NotFound;
        nextBody = "{\"message\":\"Function not found\"}";
        var notFoundRes = await adminSvc.UpdateDsmAuthUserPasswordAsync("11111111-1111-1111-1111-111111111111", "secret123");
        Assert.False(notFoundRes.Success);
        Assert.Contains("not deployed", notFoundRes.Error, StringComparison.OrdinalIgnoreCase);

        nextStatus = HttpStatusCode.Unauthorized;
        nextBody = "{\"success\":false,\"code\":\"UNAUTHORIZED\",\"error\":\"Missing authentication credentials.\"}";
        var httpUnauthRes = await adminSvc.UpdateDsmAuthUserPasswordAsync("11111111-1111-1111-1111-111111111111", "secret123");
        Assert.False(httpUnauthRes.Success);
        Assert.Contains("credentials", httpUnauthRes.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Issue5_DsmManagementViewModel_SaveUserEdit_UpdatesLocallyAtomically_AndPreservesExactUntrimmedPassword()
    {
        int edgeCalls = 0;
        var capturedEdgePayloads = new List<JObject>();
        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, body) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref edgeCalls);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        capturedEdgePayloads.Add(JObject.Parse(body));
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json")
                    };
                }
                return null;
            }
        };

        using var node = new TestNode("PC-SEC", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();
        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);

        var authId = Guid.NewGuid().ToString();
        int userId;
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var dsm = new DsmUser
            {
                EmployeeCode = "E100",
                FullName = "ORIGINAL DSM",
                MobileNumber = "9998887776",
                Email = "orig@pump.local",
                AuthUserId = authId,
                IsActive = true
            };
            db.DsmUsers.Add(dsm);
            db.DsmProfiles.Add(new DsmProfile { DsmName = "ORIGINAL DSM", MobileNumber = "9998887776" });
            await db.SaveChangesAsync();
            userId = dsm.DsmUserId;
        }

        using var vm = node.Services.GetRequiredService<DsmManagementViewModel>();
        await vm.LoadDataAsync();
        var target = vm.DsmUsers.Single(u => u.DsmUserId == userId);

        vm.StartEditUserCommand.Execute(target);
        vm.EditingEmployeeCode = "E101";
        vm.EditingFullName = "UPDATED DSM";
        vm.EditingEmail = "updated@pump.local";
        vm.AdminUnlockPin = "1234";
        await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
        Assert.True(vm.IsPasswordEditUnlocked);
        vm.EditingNewPassword = "  Secret 99 ";

        await vm.SaveUserEditCommand.ExecuteAsync(null);

        Assert.Contains("updated", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, edgeCalls);
        Assert.Equal("update_profile", capturedEdgePayloads[0]["action"]?.ToString());
        Assert.Equal("  Secret 99 ", capturedEdgePayloads[0]["new_password"]?.ToString());

        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var updated = await db.DsmUsers.SingleAsync(u => u.DsmUserId == userId);
            Assert.Equal("E101", updated.EmployeeCode);
            Assert.Equal("UPDATED DSM", updated.FullName);
            Assert.Equal("updated@pump.local", updated.Email);
            Assert.True(BCrypt.Net.BCrypt.Verify("  Secret 99 ", updated.LocalPasswordHash));
            Assert.True(await db.DsmProfiles.AnyAsync(p => p.DsmName == "UPDATED DSM"));
        }
    }

    [Fact]
    public async Task Issue5_DsmManagementViewModel_MissingAuthUserId_AllowsPasswordChangeLocallyWithoutCloudAuth()
    {
        int edgeCalls = 0;
        var provisionedAuthId = Guid.NewGuid().ToString();
        var server = new FakeSupabaseServer
        {
            CustomInterceptor = (req, _) =>
            {
                if (req.RequestUri!.AbsolutePath.Contains("/functions/v1/dsm-auth-admin", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref edgeCalls);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonConvert.SerializeObject(new { success = true, authUserId = provisionedAuthId }), Encoding.UTF8, "application/json")
                    };
                }
                return null;
            }
        };
        using var node = new TestNode("PC-01", "STATION-01", server, _tempDirs);
        node.ActivateAsCurrentApp();
        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);

        int userId;
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var dsm = new DsmUser
            {
                EmployeeCode = "E200",
                FullName = "UNLINKED DSM",
                MobileNumber = "9000000001",
                Email = "unlinked@pump.local",
                AuthUserId = string.Empty,
                IsActive = true
            };
            db.DsmUsers.Add(dsm);
            await db.SaveChangesAsync();
            userId = dsm.DsmUserId;
        }

        using var vm = node.Services.GetRequiredService<DsmManagementViewModel>();
        await vm.LoadDataAsync();
        vm.StartEditUserCommand.Execute(vm.DsmUsers.Single(u => u.DsmUserId == userId));
        vm.EditingFullName = "UPDATED LOCAL DSM";
        vm.AdminUnlockPin = "1234";
        await vm.UnlockPasswordEditCommand.ExecuteAsync(null);
        vm.EditingNewPassword = "newpassword123";

        await vm.SaveUserEditCommand.ExecuteAsync(null);
        Assert.Contains("updated", vm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, edgeCalls);

        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var row = await db.DsmUsers.SingleAsync(u => u.DsmUserId == userId);
            Assert.Equal("UPDATED LOCAL DSM", row.FullName);
            Assert.Equal(provisionedAuthId, row.AuthUserId);
            Assert.True(BCrypt.Net.BCrypt.Verify("newpassword123", row.LocalPasswordHash));
            Assert.True(row.IsCloudAuthSynced);
        }
    }
}
