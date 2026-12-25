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
using FuelPro.Sync.Security;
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
public class WorkstreamCComputerAndSecurityTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public WorkstreamCComputerAndSecurityTests()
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

        public MockSupabaseDsmService(SyncConfigService config, HttpClient client)
            : base(config, client)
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
    }

    private sealed class MockFinancialCalculationService : IFinancialCalculationService
    {
        public Task<FinancialCalculationResult> CalculateFinancialsAsync(DateTime startDate, DateTime endDate) => Task.FromResult(new FinancialCalculationResult());
        public Task<List<DsmSalaryRowDto>> CalculateDsmSalariesAsync(int year, int month) => Task.FromResult(new List<DsmSalaryRowDto>());
        public Task<OilDefStockReportDto> GenerateStockReportAsync(int year, int month) => Task.FromResult(new OilDefStockReportDto());
        public Task SaveDsmSalaryAdjustmentsAsync(int year, int month, List<DsmSalaryRowDto> rows) => Task.CompletedTask;
        public Task DeleteDsmSalaryAdjustmentAsync(int year, int month, string dsmName) => Task.CompletedTask;
    }

    private sealed class FakeCloudDirectoryServer
    {
        private readonly ConcurrentDictionary<string, List<JObject>> _tables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();
        public bool SimulateMissingRoleRpcs { get; set; }
        public int PushRequestCount { get; private set; }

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
            var path = request.RequestUri!.AbsolutePath.Trim('/');
            var query = request.RequestUri.Query;
            var tableName = path.StartsWith("rest/v1/", StringComparison.OrdinalIgnoreCase)
                ? path.Substring("rest/v1/".Length)
                : path;

            if (tableName.Equals("rpc/update_station_device_role", StringComparison.OrdinalIgnoreCase))
            {
                if (SimulateMissingRoleRpcs)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{\"code\":\"PGRST202\",\"message\":\"Could not find the function\"}")
                    };
                }

                var req = JObject.Parse(body!);
                var st = req["p_station_id"]?.ToString() ?? "";
                var targetId = req["p_target_machine_id"]?.ToString() ?? "";
                var newRole = req["p_new_role"]?.ToString() ?? "";
                lock (_gate)
                {
                    var devices = _tables.GetOrAdd("StationDevices", _ => new List<JObject>());
                    var target = devices.FirstOrDefault(d =>
                        string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(d["MachineId"]?.ToString(), targetId, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                        return JsonOk(new { success = false, error = "Target computer not found." });

                    if (string.Equals(target["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase) && newRole != "Primary")
                        return JsonOk(new { success = false, error = "Cannot demote the active Primary computer directly. Promote another authorized computer to Primary instead." });

                    if (newRole == "Primary")
                    {
                        if (!(target["IsAuthorized"]?.Value<bool>() ?? true))
                            return JsonOk(new { success = false, error = "Cannot promote a revoked computer to Primary." });

                        foreach (var other in devices.Where(d =>
                                     string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                                     !string.Equals(d["MachineId"]?.ToString(), targetId, StringComparison.OrdinalIgnoreCase) &&
                                     string.Equals(d["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase)))
                        {
                            other["Role"] = "Secondary";
                        }
                    }

                    target["Role"] = newRole;
                    return JsonOk(new { success = true, machine_id = targetId, role = newRole });
                }
            }

            if (tableName.Equals("rpc/set_station_device_authorization", StringComparison.OrdinalIgnoreCase))
            {
                if (SimulateMissingRoleRpcs)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{\"code\":\"PGRST202\",\"message\":\"Could not find the function\"}")
                    };
                }

                var req = JObject.Parse(body!);
                var st = req["p_station_id"]?.ToString() ?? "";
                var actorId = req["p_actor_machine_id"]?.ToString() ?? "";
                var targetId = req["p_target_machine_id"]?.ToString() ?? "";
                var isAuth = req["p_is_authorized"]?.Value<bool>() ?? true;
                var reason = req["p_reason"]?.ToString();

                lock (_gate)
                {
                    var devices = _tables.GetOrAdd("StationDevices", _ => new List<JObject>());
                    var target = devices.FirstOrDefault(d =>
                        string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(d["MachineId"]?.ToString(), targetId, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                        return JsonOk(new { success = false, error = "Target computer not found." });

                    if (!isAuth && string.Equals(target["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase))
                        return JsonOk(new { success = false, error = "Cannot revoke the station Primary computer." });

                    if (!isAuth && string.Equals(actorId, targetId, StringComparison.OrdinalIgnoreCase))
                        return JsonOk(new { success = false, error = "Cannot revoke authorization for the current computer." });

                    target["IsAuthorized"] = isAuth;
                    target["RevocationReason"] = isAuth ? null : reason;
                    target["RevokedAt"] = isAuth ? null : DateTime.UtcNow.ToString("o");
                    return JsonOk(new { success = true, machine_id = targetId, is_authorized = isAuth });
                }
            }

            if (path.Equals("functions/v1/station-device-admin", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
            {
                var req = JObject.Parse(body);
                var action = req["action"]?.ToString() ?? "";
                var st = (req["station_id"]?.ToString() ?? "").Trim().ToUpperInvariant();
                var actorId = req["machine_id"]?.ToString() ?? "";

                if (action == "check_and_heartbeat")
                {
                    lock (_gate)
                    {
                        var devices = _tables.GetOrAdd("StationDevices", _ => new List<JObject>());
                        var dev = devices.FirstOrDefault(d =>
                            string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(d["MachineId"]?.ToString(), actorId, StringComparison.OrdinalIgnoreCase));
                        if (dev == null)
                            return JsonOk(new { success = true, registered = false, is_authorized = false, code = "DEVICE_NOT_REGISTERED" });
                        return JsonOk(new
                        {
                            success = true,
                            registered = true,
                            is_authorized = dev["IsAuthorized"]?.Value<bool>() ?? true,
                            role = dev["Role"]?.ToString() ?? "Secondary",
                            revocation_reason = dev["RevocationReason"]?.ToString()
                        });
                    }
                }

                if (action == "register_device")
                {
                    var reqRole = req["requested_role"]?.ToString() ?? "Secondary";
                    lock (_gate)
                    {
                        var devices = _tables.GetOrAdd("StationDevices", _ => new List<JObject>());
                        var existing = devices.FirstOrDefault(d =>
                            string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(d["MachineId"]?.ToString(), actorId, StringComparison.OrdinalIgnoreCase));
                        if (existing != null)
                        {
                            var role = existing["Role"]?.ToString() ?? reqRole;
                            return JsonOk(new { success = true, role, is_authorized = existing["IsAuthorized"]?.Value<bool>() ?? true });
                        }
                        bool hasPrim = devices.Any(d =>
                            string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(d["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase) &&
                            (d["IsAuthorized"]?.Value<bool>() ?? true));
                        var effRole = (string.Equals(reqRole, "Primary", StringComparison.OrdinalIgnoreCase) && hasPrim) ? "Secondary" : reqRole;
                        devices.Add(JObject.FromObject(new { station_id = st, MachineId = actorId, MachineName = req["machine_name"]?.ToString() ?? actorId, Role = effRole, IsAuthorized = true }));
                        return JsonOk(new { success = true, role = effRole, is_authorized = true });
                    }
                }

                if (action == "list_devices")
                {
                    lock (_gate)
                    {
                        var devices = _tables.GetOrAdd("StationDevices", _ => new List<JObject>())
                            .Where(d => string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase))
                            .Select(d => (JObject)d.DeepClone())
                            .ToList();
                        return JsonOk(new { success = true, devices });
                    }
                }

                if (action == "update_role")
                {
                    var targetId = req["target_machine_id"]?.ToString() ?? "";
                    var newRole = req["new_role"]?.ToString() ?? "";
                    lock (_gate)
                    {
                        var devices = _tables.GetOrAdd("StationDevices", _ => new List<JObject>());
                        var target = devices.FirstOrDefault(d =>
                            string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(d["MachineId"]?.ToString(), targetId, StringComparison.OrdinalIgnoreCase));
                        if (target == null)
                            return JsonOk(new { success = false, error = "Target computer not found." });
                        if (string.Equals(target["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase) && newRole != "Primary")
                            return JsonOk(new { success = false, error = "Cannot demote the active Primary computer directly. Promote another authorized computer to Primary instead." });
                        if (newRole == "Primary")
                        {
                            if (!(target["IsAuthorized"]?.Value<bool>() ?? true))
                                return JsonOk(new { success = false, error = "Cannot promote a revoked computer to Primary." });
                            foreach (var other in devices.Where(d =>
                                string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(d["MachineId"]?.ToString(), targetId, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(d["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase)))
                            {
                                other["Role"] = "Secondary";
                            }
                        }
                        target["Role"] = newRole;
                        return JsonOk(new { success = true, machine_id = targetId, role = newRole });
                    }
                }

                if (action == "set_authorization")
                {
                    var targetId = req["target_machine_id"]?.ToString() ?? "";
                    var isAuth = req["is_authorized"]?.Value<bool>() ?? true;
                    var reason = req["reason"]?.ToString();
                    lock (_gate)
                    {
                        var devices = _tables.GetOrAdd("StationDevices", _ => new List<JObject>());
                        var target = devices.FirstOrDefault(d =>
                            string.Equals(d["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(d["MachineId"]?.ToString(), targetId, StringComparison.OrdinalIgnoreCase));
                        if (target == null)
                            return JsonOk(new { success = false, error = "Target computer not found." });
                        if (!isAuth && string.Equals(target["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase))
                            return JsonOk(new { success = false, error = "Cannot revoke the station Primary computer." });
                        if (!isAuth && string.Equals(actorId, targetId, StringComparison.OrdinalIgnoreCase))
                            return JsonOk(new { success = false, error = "Cannot revoke authorization for the current computer." });
                        target["IsAuthorized"] = isAuth;
                        target["RevocationReason"] = isAuth ? null : reason;
                        target["RevokedAt"] = isAuth ? null : DateTime.UtcNow.ToString("o");
                        return JsonOk(new { success = true, machine_id = targetId, is_authorized = isAuth });
                    }
                }
            }

            if (request.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                if (!tableName.Equals("StationDevices", StringComparison.OrdinalIgnoreCase) &&
                    !tableName.StartsWith("rpc/", StringComparison.OrdinalIgnoreCase) &&
                    !tableName.StartsWith("functions/v1/", StringComparison.OrdinalIgnoreCase))
                {
                    PushRequestCount++;
                }

                using var sr = new StringReader(body);
                using var jtr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
                var token = JToken.ReadFrom(jtr);
                var incoming = token is JArray arr ? arr.OfType<JObject>().ToList()
                    : token is JObject single ? new List<JObject> { single }
                    : new List<JObject>();

                lock (_gate)
                {
                    var rows = _tables.GetOrAdd(tableName, _ => new List<JObject>());
                    foreach (var item in incoming)
                    {
                        if (string.Equals(tableName, "StationDevices", StringComparison.OrdinalIgnoreCase))
                        {
                            var st = item["station_id"]?.ToString() ?? "";
                            var mid = item["MachineId"]?.ToString() ?? "";
                            var existing = rows.FirstOrDefault(r =>
                                string.Equals(r["station_id"]?.ToString(), st, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(r["MachineId"]?.ToString(), mid, StringComparison.OrdinalIgnoreCase));
                            if (existing != null)
                            {
                                foreach (var prop in item.Properties())
                                {
                                    existing[prop.Name] = prop.Value.DeepClone();
                                }
                            }
                            else
                            {
                                rows.Add((JObject)item.DeepClone());
                            }
                        }
                        else
                        {
                            var sg = item["SyncGuid"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(sg))
                            {
                                rows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), sg, StringComparison.OrdinalIgnoreCase));
                            }
                            if (item["updated_at"] == null)
                            {
                                item["updated_at"] = DateTime.UtcNow.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                            }
                            rows.Add((JObject)item.DeepClone());
                        }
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

        private static HttpResponseMessage JsonOk(object payload) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
            };

        private sealed class Handler : HttpMessageHandler
        {
            private readonly FakeCloudDirectoryServer _server;
            public Handler(FakeCloudDirectoryServer server) => _server = server;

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
        public IComputerCapabilityService Capability => Services.GetRequiredService<IComputerCapabilityService>();

        public TestNode(
            string machineId,
            string stationId,
            string computerRole,
            FakeCloudDirectoryServer server,
            List<string> tempDirs,
            IInstallationIdentityProvider? customIdentityProvider = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"FuelPro_WC_{machineId}_{Guid.NewGuid():N}");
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
            services.AddTransient<IOpeningBalanceRepository, OpeningBalanceRepository>();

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
            services.AddTransient<IOilDefManagementService, OilDefManagementService>();
            services.AddTransient<PrintService>();
            services.AddTransient<ExcelExportService>();
            services.AddTransient<IAuditLogService, AuditLogService>();
            services.AddTransient<IDayLockService, DayLockService>();
            services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
            services.AddTransient<ICollectionTypeService, CollectionTypeService>();
            services.AddTransient<IStationConfigurationService, StationConfigurationService>();
            services.AddTransient<IShiftCycleService, ShiftCycleService>();
            services.AddSingleton(_ => new Rashtra.Licensing.LicenseManager("PSC", "PyroSyncMax"));
            services.AddTransient<IDuplicateDataInspectionService, DuplicateDataInspectionService>();
            services.AddTransient<DuplicateResolutionService>();

            if (customIdentityProvider != null)
            {
                services.AddSingleton(customIdentityProvider);
            }

            var httpClient = new HttpClient(server.CreateHandler());
            var supabaseClient = new SupabaseHttpClient(httpClient);
            supabaseClient.Configure("https://mock.supabase.co", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.testanonkey123456");
            services.AddSingleton(supabaseClient);
            services.AddSingleton<SyncConfigService>();
            services.AddSingleton<IComputerCapabilityService, ComputerCapabilityService>();
            services.AddSingleton<StationPairingService>();
            services.AddSingleton<SyncEngine>();
            services.AddSingleton<ISyncSaveCoordinator>(_ => Services!.GetRequiredService<SyncEngine>());
            services.AddSingleton<DsmSubmissionPollingService>();
            services.AddTransient<DsmAuthAdminService>();
            services.AddSingleton(sp => new MockSupabaseDsmService(sp.GetRequiredService<SyncConfigService>(), new HttpClient(server.CreateHandler())));
            services.AddSingleton<SupabaseDsmService>(sp => sp.GetRequiredService<MockSupabaseDsmService>());
            services.AddSingleton<DraftService>();

            services.AddTransient<DsmEntryViewModel>();
            services.AddTransient<DsmApprovalQueueViewModel>();
            services.AddTransient<FinalCalculationViewModel>();
            services.AddTransient<DsmManagementViewModel>();
            services.AddTransient<OpeningBalanceManagementViewModel>();
            services.AddTransient<SettingsViewModel>();
            services.AddTransient<DeveloperMainWindowViewModel>();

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
                    new() { TankName = "MS - 20KL", FuelType = "MS-I", Rate = 100.00, CapacityKL = 20, IsActive = true, CreatedAt = now }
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
                    FuelRatesJson = JsonConvert.SerializeObject(new Dictionary<string, double> { ["MS-I"] = 100.00 }),
                    LastUpdated = DateTime.Now.AddMinutes(-30)
                });
                ctx.ProductMasters.Add(new ProductMaster { ProductName = "2T Oil 1L", Category = "Oil", Unit = "L", DefaultSaleRate = 250, IsActive = true });
                ctx.SaveChanges();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            Services.GetRequiredService<SyncConfigService>().SaveSettingsAsync(new SyncSettings
            {
                SyncEnabled = true,
                MultiComputerEnabled = true,
                SupabaseUrl = "https://mock.supabase.co",
                SupabaseApiKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.testanonkey123456",
                StationId = stationId,
                MachineId = machineId,
                ComputerRole = computerRole
            }).GetAwaiter().GetResult();

            Capability.RefreshAsync().GetAwaiter().GetResult();
        }

        public void ActivateAsCurrentApp()
        {
            typeof(App).GetProperty("Services")?.SetValue(null, Services);
            typeof(App).GetProperty("DbPath")?.SetValue(null, DbPath);
        }

        public void Dispose() => Services.Dispose();
    }

    [Fact]
    public async Task Issue6_ComputerCapabilityService_EnforcesPrimarySecondaryTertiaryAndOwnerMatrix()
    {
        var server = new FakeCloudDirectoryServer();
        using var node = new TestNode("PC-1", "STATION-01", "Primary", server, _tempDirs);
        node.ActivateAsCurrentApp();

        // 1. Primary + Manager: Full capabilities
        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);
        Assert.True(node.Capability.IsPrimaryComputer);
        Assert.False(node.Capability.IsReadOnlyWorkstation);
        Assert.True(node.Capability.CanModifyOperationalData);
        Assert.True(node.Capability.CanApproveDsmSubmissions);
        Assert.True(node.Capability.CanManageDsmAccounts);
        Assert.True(node.Capability.CanPushCloudSync);
        Assert.True(node.Capability.CanManagePairing);

        // 2. Primary + Owner: Owner read-only on ops/sync/pairing; DSM accounts remain accessible
        Assert.True((await node.Auth.LoginAsync("Owner", "5678")).Success);
        Assert.False(node.Capability.CanModifyOperationalData);
        Assert.False(node.Capability.CanApproveDsmSubmissions);
        Assert.False(node.Capability.CanPushCloudSync);
        Assert.False(node.Capability.CanManagePairing);
        Assert.True(node.Capability.CanManageDsmAccounts);

        // 3. Secondary + Manager: Operational/Approval/DSM accounts & push enabled; Pairing restricted to Primary
        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);
        await node.Services.GetRequiredService<SyncConfigService>().SetDeviceAuthorizationAndRoleAsync(true, null, "Secondary");
        Assert.True(node.Capability.IsSecondaryComputer);
        Assert.False(node.Capability.IsReadOnlyWorkstation);
        Assert.True(node.Capability.CanModifyOperationalData);
        Assert.True(node.Capability.CanApproveDsmSubmissions);
        Assert.True(node.Capability.CanManageDsmAccounts);
        Assert.True(node.Capability.CanPushCloudSync);
        Assert.False(node.Capability.CanManagePairing);

        // 4. Tertiary + Manager & Tertiary + Developer: Strict Read-Only across ALL operational & sync push actions
        await node.Services.GetRequiredService<SyncConfigService>().SetDeviceAuthorizationAndRoleAsync(true, null, "Tertiary");
        Assert.True(node.Capability.IsTertiaryComputer);
        Assert.True(node.Capability.IsReadOnlyWorkstation);
        Assert.False(node.Capability.CanModifyOperationalData);
        Assert.False(node.Capability.CanApproveDsmSubmissions);
        Assert.False(node.Capability.CanManageDsmAccounts);
        Assert.False(node.Capability.CanPushCloudSync);
        Assert.False(node.Capability.CanManagePairing);

        Assert.True((await node.Auth.LoginAsync("Developer", "9999")).Success);
        Assert.False(node.Capability.CanModifyOperationalData);
        Assert.False(node.Capability.CanManageDsmAccounts);
        Assert.False(node.Capability.CanPushCloudSync);

        // 5. Revoked device overrides any role and blocks everything
        await node.Services.GetRequiredService<SyncConfigService>().SetDeviceAuthorizationAndRoleAsync(false, "Stolen PC", "Primary");
        Assert.False(node.Capability.IsAuthorizedDevice);
        Assert.True(node.Capability.IsReadOnlyWorkstation);
        Assert.False(node.Capability.CanModifyOperationalData);
        Assert.False(node.Capability.CanManageDsmAccounts);
        Assert.False(node.Capability.CanPushCloudSync);
    }

    [Fact]
    public async Task Issue6_TertiaryWorkstation_BlocksWritesInEntry_Approval_DsmManagement_OilDef_AndSyncPush()
    {
        var server = new FakeCloudDirectoryServer();
        server.SeedRow("StationDevices", JObject.FromObject(new
        {
            station_id = "STATION-01",
            MachineId = "PC-TERT",
            MachineName = "Office View PC",
            Role = "Tertiary",
            IsAuthorized = true
        }));

        using var node = new TestNode("PC-TERT", "STATION-01", "Tertiary", server, _tempDirs);
        node.ActivateAsCurrentApp();
        Assert.True((await node.Auth.LoginAsync("Admin", "1234")).Success);

        // 1. DsmEntryViewModel & DsmEntryService block save
        using var entryVm = node.Services.GetRequiredService<DsmEntryViewModel>();
        Assert.True(entryVm.IsWorkstationReadOnly);
        entryVm.SelectedDate = DateTime.Today;
        entryVm.SelectedShift = "A";
        entryVm.DsmName = "TERTIARY TEST";
        await entryVm.LoadDynamicCollectionTypesAsync();
        entryVm.NozzleReadings.Clear();
        entryVm.NozzleReadings.Add(new NozzleReadingRow { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 120, Rate = 100, OnRowChanged = entryVm.RecalculateAll });
        entryVm.Cash1.Denom500 = 4;
        entryVm.RecalculateAll();

        Assert.False(entryVm.SaveEntryCommand.CanExecute(null));
        var directServiceResult = await node.Services.GetRequiredService<DsmEntryService>().SaveCompleteEntryAsync(
            DateTime.Today, "A", "TERTIARY TEST", 1,
            new List<NozzleReading> { new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 120, Rate = 100, Amount = 2000 } },
            new PaymentCollection { CashDeposit = 2000 }, new List<DebitEntry>(), new List<TestingEntry>(), new List<Expense>(), new List<CashDenomination>());
        Assert.False(directServiceResult.Success);
        Assert.Contains("Tertiary", directServiceResult.Error, StringComparison.OrdinalIgnoreCase);

        // 2. DsmApprovalQueue & SupabaseDsmService block claim / reject
        var subId = Guid.NewGuid();
        using var queueVm = node.Services.GetRequiredService<DsmApprovalQueueViewModel>();
        Assert.True(queueVm.IsWorkstationReadOnly);
        var claimRes = await node.Services.GetRequiredService<SupabaseDsmService>()
            .ClaimSubmissionWithFencingAsync(subId, "PC-TERT", "Admin", "lock1");
        Assert.False(claimRes.Success);
        Assert.Contains("Tertiary", claimRes.Error, StringComparison.OrdinalIgnoreCase);

        var rejectRes = await node.Services.GetRequiredService<SupabaseDsmService>()
            .RejectSubmissionAsync(subId, "Test");
        Assert.False(rejectRes.Success);
        Assert.Contains("Tertiary", rejectRes.Error, StringComparison.OrdinalIgnoreCase);

        // 3. DsmManagementViewModel & DsmAuthAdminService block account edits/creations/passwords
        using var dsmMgmtVm = node.Services.GetRequiredService<DsmManagementViewModel>();
        dsmMgmtVm.NewEmployeeCode = "E99";
        dsmMgmtVm.NewFullName = "NEW DSM";
        dsmMgmtVm.NewEmail = "new@pump.in";
        dsmMgmtVm.NewMobileNumber = "9999999999";
        dsmMgmtVm.NewPassword = "password123";
        await dsmMgmtVm.CreateAccountCommand.ExecuteAsync(null);
        Assert.Contains("Tertiary", dsmMgmtVm.AccountStatusMessage, StringComparison.OrdinalIgnoreCase);

        var authAdminRes = await node.Services.GetRequiredService<DsmAuthAdminService>()
            .UpdateDsmAuthUserPasswordAsync("11111111-1111-1111-1111-111111111111", "password123");
        Assert.False(authAdminRes.Success);
        Assert.Contains("Tertiary", authAdminRes.Error, StringComparison.OrdinalIgnoreCase);

        // 4. Oil & DEF service rejects Tertiary writes
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var prod = await db.ProductMasters.FirstAsync();
            var oilSvc = node.Services.GetRequiredService<IOilDefManagementService>();
            Assert.False(oilSvc.CanManageOilDef);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => oilSvc.SaveSaleAsync(db, DateTime.Today, prod, 1, 250, null));
        }

        // 5. SyncEngine pulls remote updates WITHOUT pushing pending local changes
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            db.SyncChangeLogs.Add(new SyncChangeLog { TableName = "DsmEntries", RecordId = 99, Operation = "INSERT", IsSynced = false });
            await db.SaveChangesAsync();
        }
        await node.SyncEngine.ForceSyncAsync();
        Assert.Equal(0, server.PushRequestCount);
    }

    [Fact]
    public async Task Issue6_StationPairingService_EnforcesSinglePrimaryPerStation_AndRoleManagementInDeveloperVm()
    {
        var server = new FakeCloudDirectoryServer();
        server.SeedRow("StationDevices", JObject.FromObject(new { station_id = "STATION-01", MachineId = "PC-PRIM", MachineName = "Counter PC", Role = "Primary", IsAuthorized = true }));
        server.SeedRow("StationDevices", JObject.FromObject(new { station_id = "STATION-01", MachineId = "PC-SEC", MachineName = "Back Office PC", Role = "Secondary", IsAuthorized = true }));
        server.SeedRow("StationDevices", JObject.FromObject(new { station_id = "STATION-01", MachineId = "PC-TERT", MachineName = "Owner Desk PC", Role = "Tertiary", IsAuthorized = true }));

        using var node = new TestNode("PC-PRIM", "STATION-01", "Primary", server, _tempDirs);
        node.ActivateAsCurrentApp();
        Assert.True((await node.Auth.LoginAsync("Developer", "9999")).Success);

        var pairing = node.Services.GetRequiredService<StationPairingService>();

        // 1. Direct demotion of sole Primary must fail
        var demoteRes = await pairing.UpdateDeviceRoleAsync("STATION-01", "PC-PRIM", "Secondary");
        Assert.False(demoteRes.Success);

        // 2. Revoking Primary must fail
        var revokePrimRes = await pairing.SetDeviceAuthorizationAsync("STATION-01", "PC-PRIM", false, "Test");
        Assert.False(revokePrimRes.Success);

        // 3. Promoting PC-SEC to Primary succeeds and atomically demotes PC-PRIM -> Secondary (at most 1 Primary!)
        var promoteRes = await pairing.UpdateDeviceRoleAsync("STATION-01", "PC-SEC", "Primary");
        Assert.True(promoteRes.Success, promoteRes.Error);

        var allDevices = server.GetRows("StationDevices");
        Assert.Single(allDevices, d => string.Equals(d["Role"]?.ToString(), "Primary", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("PC-SEC", allDevices.Single(d => d["Role"]?.ToString() == "Primary")["MachineId"]?.ToString());
        Assert.Equal("Secondary", allDevices.Single(d => d["MachineId"]?.ToString() == "PC-PRIM")["Role"]?.ToString());

        // Syncing PC-PRIM reflects demoted Secondary role locally in IComputerCapabilityService!
        await node.Capability.RefreshAsync();
        Assert.True(node.Capability.IsSecondaryComputer);

        // 4. DeveloperMainWindowViewModel manages roles, revocation, and re-authorization cleanly
        var devVm = new DeveloperMainWindowViewModel();
        await devVm.LoadStationDevicesCommand.ExecuteAsync(null);
        Assert.Equal(3, devVm.RegisteredDeviceCount);

        devVm.SelectedStationDevice = devVm.StationDevices.Single(d => d.MachineId == "PC-TERT");
        devVm.SelectedDeviceRoleOption = "Secondary";
        await devVm.AssignSelectedDeviceRoleCommand.ExecuteAsync(null);
        Assert.Equal("Secondary", server.GetRows("StationDevices").Single(d => d["MachineId"]?.ToString() == "PC-TERT")["Role"]?.ToString());

        await devVm.RevokeSelectedDeviceCommand.ExecuteAsync(null);
        Assert.False(server.GetRows("StationDevices").Single(d => d["MachineId"]?.ToString() == "PC-TERT")["IsAuthorized"]!.Value<bool>());

        await devVm.ReauthorizeSelectedDeviceCommand.ExecuteAsync(null);
        Assert.True(server.GetRows("StationDevices").Single(d => d["MachineId"]?.ToString() == "PC-TERT")["IsAuthorized"]!.Value<bool>());

        // 5. Assigning role with NO workstation selected in the grid applies directly to the current workstation (never says "Select a workstation first")
        devVm.SelectedStationDevice = null;
        devVm.SelectedDeviceRoleOption = "Primary";
        await devVm.AssignSelectedDeviceRoleCommand.ExecuteAsync(null);
        Assert.DoesNotContain("Select a workstation", devVm.DeviceManagementStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Primary", server.GetRows("StationDevices").Single(d => d["MachineId"]?.ToString() == "PC-PRIM")["Role"]?.ToString());
    }

    [Fact]
    public async Task Issue6_ClonedDatabase_ResetsPrimaryRoleToSecondary_AndBlocksWritesUntilReregistered()
    {
        var server = new FakeCloudDirectoryServer();
        var identityDirA = Path.Combine(Path.GetTempPath(), $"FuelPro_IdA_{Guid.NewGuid():N}");
        var identityDirB = Path.Combine(Path.GetTempPath(), $"FuelPro_IdB_{Guid.NewGuid():N}");
        _tempDirs.Add(identityDirA);
        _tempDirs.Add(identityDirB);

        var envA = new InstallationEnvironmentSnapshot("MACHINE-GUID-AAA", "UserA", "PC-A", identityDirA, HasPriorLocalHistory: true);
        var providerA = new InstallationIdentityProvider(identityDirA, () => envA);

        using var nodeA = new TestNode("PC-ORIG", "STATION-01", "Primary", server, _tempDirs, providerA);
        var originalSettings = await nodeA.Services.GetRequiredService<SyncConfigService>().GetSettingsAsync();
        Assert.Equal("Primary", originalSettings.ComputerRole);

        // Copy nodeA's SQLite DB onto a second machine without installation identity file
        var clonedDir = Path.Combine(Path.GetTempPath(), $"FuelPro_Cloned_{Guid.NewGuid():N}");
        Directory.CreateDirectory(clonedDir);
        _tempDirs.Add(clonedDir);
        var clonedDbPath = Path.Combine(clonedDir, "fuelPro.db");
        File.Copy(nodeA.DbPath, clonedDbPath, true);

        var envB = new InstallationEnvironmentSnapshot("MACHINE-GUID-BBB", "UserB", "PC-CLONE", identityDirB, HasPriorLocalHistory: true);
        var providerB = new InstallationIdentityProvider(identityDirB, () => envB);

        var servicesB = new ServiceCollection();
        servicesB.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite($"Data Source={clonedDbPath};Pooling=False"), ServiceLifetime.Transient);
        servicesB.AddSingleton<IInstallationIdentityProvider>(providerB);
        servicesB.AddSingleton<AuthService>();
        servicesB.AddTransient<IUserRepository, UserRepository>();
        servicesB.AddSingleton<SyncConfigService>();
        servicesB.AddSingleton<IComputerCapabilityService, ComputerCapabilityService>();
        using var spB = servicesB.BuildServiceProvider();

        var clonedCfg = spB.GetRequiredService<SyncConfigService>();
        var clonedSettings = await clonedCfg.GetSettingsAsync();
        var capB = spB.GetRequiredService<IComputerCapabilityService>();

        Assert.True(clonedSettings.RequiresReRegistration);
        Assert.False(clonedSettings.SyncEnabled);
        Assert.Equal("Secondary", clonedSettings.ComputerRole);
        Assert.NotEqual("Primary", capB.CurrentComputerRoleDisplay);
        Assert.False(capB.IsAuthorizedDevice);
        Assert.True(capB.IsReadOnlyWorkstation);
        Assert.False(capB.CanModifyOperationalData);
    }

    [Fact]
    public async Task Issue7_SettingsAndDeveloperVms_NeverExposeSecrets_AndClearLegacyServiceRoleKey()
    {
        var server = new FakeCloudDirectoryServer();
        using var node = new TestNode("PC-PRIM", "STATION-01", "Primary", server, _tempDirs);
        node.ActivateAsCurrentApp();
        Assert.True((await node.Auth.LoginAsync("Developer", "9999")).Success);

        // Seed a legacy encrypted SupabaseServiceRoleKey into SQLite AppMeta directly to verify cleanup
        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var existingMeta = await db.AppMeta.FirstOrDefaultAsync(m => m.Key == "Sync.SupabaseServiceRoleKey");
            var encryptedLegacy = WindowsDpapiProtection.Protect("legacy-service-role-secret");
            if (existingMeta != null)
            {
                existingMeta.Value = encryptedLegacy;
            }
            else
            {
                db.AppMeta.Add(new AppMeta
                {
                    Key = "Sync.SupabaseServiceRoleKey",
                    Value = encryptedLegacy
                });
            }
            await db.SaveChangesAsync();
        }

        // Loading settings immediately strips & wipes legacy Sync.SupabaseServiceRoleKey
        var cfg = node.Services.GetRequiredService<SyncConfigService>();
        var settings = await cfg.GetSettingsAsync();
        Assert.Equal(string.Empty, settings.SupabaseServiceRoleKey);

        using (var db = node.Services.GetRequiredService<FuelProDbContext>())
        {
            var meta = await db.AppMeta.SingleAsync(m => m.Key == "Sync.SupabaseServiceRoleKey");
            Assert.Equal(string.Empty, meta.Value);
        }

        // SettingsViewModel has ZERO public properties exposing SupabaseUrl, SupabaseApiKey, or SupabaseServiceRoleKey
        Assert.Null(typeof(SettingsViewModel).GetProperty("SupabaseUrl"));
        Assert.Null(typeof(SettingsViewModel).GetProperty("SupabaseApiKey"));
        Assert.Null(typeof(SettingsViewModel).GetProperty("SupabaseServiceRoleKey"));
        Assert.Null(typeof(DeveloperMainWindowViewModel).GetProperty("SupabaseServiceRoleKey"));

        var settingsVm = new SettingsViewModel(node.Services);
        await settingsVm.LoadAsync();
        Assert.Equal("STATION-01", settingsVm.SyncStationId);
        Assert.Equal("Primary", settingsVm.ComputerRoleDisplay);
        Assert.True(settingsVm.IsCloudCredentialConfigured);

        // DeveloperMainWindowViewModel exposes masked endpoint & masked key cleanly
        var devVm = new DeveloperMainWindowViewModel();
        await Task.Delay(50);
        Assert.Contains("...", devVm.MaskedSupabaseUrl);
        Assert.Contains("Configured", devVm.MaskedSupabaseApiKey);
        Assert.DoesNotContain("testanonkey123456", devVm.MaskedSupabaseApiKey);
    }

    [Fact]
    public void Issue7_SeedDataAndMaintenanceContainNoEmbeddedJwtSecrets()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var seedDataPath = Path.Combine(repoRoot, "src", "FuelPro.Data", "SeedData.cs");
        var maintPath = Path.Combine(repoRoot, "src", "FuelPro.Maintenance", "Program.cs");

        Assert.True(File.Exists(seedDataPath), seedDataPath);
        Assert.True(File.Exists(maintPath), maintPath);

        var seedText = File.ReadAllText(seedDataPath);
        var maintText = File.ReadAllText(maintPath);

        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9", seedText, StringComparison.Ordinal);
        Assert.DoesNotContain("rvcibryprvjbzrtwqktk.supabase.co", seedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9", maintText, StringComparison.Ordinal);
    }
}
