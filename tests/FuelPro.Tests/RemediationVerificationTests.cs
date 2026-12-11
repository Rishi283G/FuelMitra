using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using FuelPro.UI;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class RemediationVerificationTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public RemediationVerificationTests()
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

    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> _fn;
        public CapturingHttpHandler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return await _fn(request, body, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode code, string json)
    {
        var resp = new HttpResponseMessage(code)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        resp.Headers.Date = DateTimeOffset.UtcNow;
        return resp;
    }

    private (ServiceProvider Services, SqliteConnection Conn) BuildInMemoryServices(
        HttpMessageHandler handler,
        SyncSettings settings)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        var dir = Path.Combine(Path.GetTempPath(), "PyroSync_RemVer_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IUserRepository, UserRepository>();
        services.AddSingleton<AuthService>();
        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();

        var idDir = Path.Combine(dir, "identity");
        IInstallationIdentityProvider idProvider = new InstallationIdentityProvider(idDir, () => new InstallationEnvironmentSnapshot(
            "TEST-HW-GUID", "testuser", "TEST-PC", idDir, HasPriorLocalHistory: true));
        services.AddSingleton(idProvider);
        services.AddSingleton<IOperatorSessionService, CloudOperatorSessionService>();
        services.AddSingleton<SyncConfigService>(sp => new SyncConfigService(sp, idProvider));
        var httpWrapper = new SupabaseHttpClient(new HttpClient(handler));
        httpWrapper.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
        services.AddSingleton(httpWrapper);
        services.AddSingleton<StationPairingService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<ISyncSaveCoordinator>(sp => sp.GetRequiredService<SyncEngine>());

        var sp = services.BuildServiceProvider();
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Database.EnsureCreated();
        }
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(settings).GetAwaiter().GetResult();
        return (sp, conn);
    }

    private static SyncSettings CreateSettings() => new()
    {
        SyncEnabled = true,
        SupabaseUrl = "https://mock.supabase.co",
        SupabaseApiKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig",
        StationId = "MITALI",
        MachineId = "BOOK-PC",
        ComputerRole = "Primary",
        MultiComputerEnabled = false,
        LastPullTime = DateTime.MinValue,
        LastSyncTime = DateTime.MinValue
    };

    [Fact]
    public async Task OldClientWireCompatibility_PayloadsMatchV1386KeySets_AndNeverLeakLocalColumns()
    {
        var capturedUpserts = new ConcurrentDictionary<string, List<JObject>>(StringComparer.OrdinalIgnoreCase);

        var handler = new CapturingHttpHandler((req, body, _) =>
        {
            var table = (req.RequestUri?.AbsolutePath.TrimStart('/') ?? "").Split('/').LastOrDefault() ?? "";
            if (req.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                var list = capturedUpserts.GetOrAdd(table, _ => new List<JObject>());
                foreach (var obj in JArray.Parse(body).OfType<JObject>())
                    list.Add(obj);
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body));
            }
            if (req.Method == HttpMethod.Delete)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]"));
        });

        var settings = CreateSettings();
        var (sp, conn) = BuildInMemoryServices(handler, settings);
        using (conn)
        using (sp)
        {
            int shiftId, primaryId, slaveId, debitId, delDebitId, cashId, userId, settingId;
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var setting = new Setting { PumpStationName = "MITALI STATION", LastUpdated = DateTime.Now };
                db.Settings.Add(setting);
                var sh = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "A", CreatedAt = DateTime.Now };
                db.Shifts.Add(sh);
                await db.SaveChangesAsync();
                settingId = setting.SettingId;
                shiftId = sh.ShiftId;

                var dsmPrimary = new DsmEntry { ShiftId = shiftId, PumpId = 1, DsmName = "GANESH", GrossSales = 1000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                db.DsmEntries.Add(dsmPrimary);
                await db.SaveChangesAsync();
                primaryId = dsmPrimary.DsmEntryId;

                var dsmSlave = new DsmEntry { ShiftId = shiftId, PumpId = 2, DsmName = "GANESH", ReconciledToPumpId = primaryId, GrossSales = 500m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                db.DsmEntries.Add(dsmSlave);
                await db.SaveChangesAsync();
                slaveId = dsmSlave.DsmEntryId;

                var deb = new DebitEntry { DsmEntryId = primaryId, DebtorName = "SAIRAJ", Amount = 2500, ChequeNo = "101", CreatedAt = DateTime.Now };
                var debToDelete = new DebitEntry { DsmEntryId = primaryId, DebtorName = "DEL_DEBTOR", Amount = 100, CreatedAt = DateTime.Now };
                var cash = new CashDenomination { DsmEntryId = primaryId, CashType = "Cash1", Denom500 = 2, TotalAmount = 1000 };
                var dsmUser = new DsmUser
                {
                    EmployeeCode = "E1",
                    FullName = "GANESH DSM",
                    MobileNumber = "9000000001",
                    Email = "ganesh@pump.in",
                    AuthUserId = Guid.NewGuid().ToString(),
                    IsActive = true,
                    LocalPasswordHash = "$2a$11$secretlocalhashvalue",
                    PendingSyncPasswordProtected = "DPAPI:c2VjcmV0",
                    IsCloudAuthSynced = true
                };
                db.DebitEntries.AddRange(deb, debToDelete);
                db.CashDenominations.Add(cash);
                db.DsmUsers.Add(dsmUser);
                await db.SaveChangesAsync();
                debitId = deb.DebitId;
                delDebitId = debToDelete.DebitId;
                cashId = cash.CashDenomId;
                userId = dsmUser.DsmUserId;

                // Delete debToDelete locally after creating a mapping so SyncChangeLogs DELETE tombstone pushes
                db.SyncIdMappings.Add(new SyncIdMapping { TableName = "DebitEntries", LocalId = delDebitId, RemoteGuid = Guid.NewGuid().ToString(), StationId = "MITALI" });
                await db.SaveChangesAsync();
                db.DebitEntries.Remove(debToDelete);
                await db.SaveChangesAsync();

                // Populate NeedsReview/ReviewReason on pending logs locally (e.g. from earlier cycle) then clear Review flag so logs push cleanly
                var pending = await db.SyncChangeLogs.Where(l => !l.IsSynced).ToListAsync();
                foreach (var l in pending)
                {
                    l.ReviewReason = "previous transient note";
                    l.NeedsReview = false;
                }
                await db.SaveChangesAsync();
            }

            var syncEngine = sp.GetRequiredService<SyncEngine>();
            var pushMethod = typeof(SyncEngine).GetMethod("PerformPushAsync", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(SyncSettings), typeof(bool) }, null)!;
            await (Task)pushMethod.Invoke(syncEngine, new object[] { settings, true })!;

            // Exact v1.3.86 key sets (plus ReconciledToPumpGuid which already exists in v1.3.86):
            var expectedKeysByTable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["DsmEntries"] = new(StringComparer.Ordinal)
                {
                    "DsmEntryId", "ShiftId", "DsmName", "PumpId", "ConnectedPumpId", "ConnectedPumpIdsJson",
                    "ReconciledToPumpId", "ReconciledToPumpGuid", "GrossSales", "TotalInDirect", "TotalCreditors",
                    "TotalCollection", "Mismatch", "IsReconciled", "StartTime", "EndTime", "CreatedAt", "UpdatedAt",
                    "SyncGuid", "station_id", "local_id", "machine_id", "updated_at"
                },
                ["DsmUsers"] = new(StringComparer.Ordinal)
                {
                    "EmployeeCode", "FullName", "MobileNumber", "Email", "AuthUserId", "IsActive", "CreatedAt",
                    "SyncGuid", "station_id", "local_id", "machine_id", "updated_at"
                },
                ["Settings"] = new(StringComparer.Ordinal)
                {
                    "SettingId", "HsdRate", "MsIRate", "MsIIRate", "CngRate", "PumpStationName",
                    "Shift1Manager", "Shift2Manager", "Shift3Manager", "StationSubtitle", "StationAddress",
                    "StationContact", "OilCompany", "CustomLogoPath", "LastUpdated", "FuelRatesJson",
                    "TankDefinitionsJson", "CollectionTypesJson", "AppFeatureSettingsJson",
                    "PumpMappingsJson", "PumpConnectionRulesJson",
                    "SyncGuid", "station_id", "local_id", "machine_id", "updated_at"
                },
                ["DebitEntries"] = new(StringComparer.Ordinal)
                {
                    "DebitId", "DsmEntryId", "DebtorName", "Amount", "ChequeNo", "VehicleNumber", "SlipNumber",
                    "Remarks", "Fuel", "EntryTime", "PaymentMethod", "CardTid", "CardBatch",
                    "Denom500", "Denom200", "Denom100", "Denom50", "Denom20", "Denom10", "Coins", "CreatedAt",
                    "SyncGuid", "station_id", "local_id", "machine_id", "updated_at"
                },
                ["CashDenominations"] = new(StringComparer.Ordinal)
                {
                    "CashDenomId", "DsmEntryId", "CashType", "Denom500", "Denom200", "Denom100", "Denom50",
                    "Denom20", "Denom10", "Coins", "TotalAmount",
                    "SyncGuid", "station_id", "local_id", "machine_id", "updated_at"
                },
                ["SyncChangeLogs"] = new(StringComparer.Ordinal)
                {
                    "SyncGuid", "TableName", "RecordGuid", "Operation", "station_id", "machine_id", "Timestamp"
                }
            };

            var forbiddenLocalOnlyCols = new[]
            {
                "LocalPasswordHash", "PendingSyncPasswordProtected", "IsCloudAuthSynced",
                "NeedsReview", "ReviewReason"
            };

            foreach (var (table, expectedKeys) in expectedKeysByTable)
            {
                Assert.True(capturedUpserts.TryGetValue(table, out var payloads) && payloads.Count > 0,
                    $"Expected captured push payloads for table '{table}'.");

                foreach (var obj in payloads!)
                {
                    var actualKeys = obj.Properties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                    Assert.Equal(expectedKeys, actualKeys);

                    foreach (var forbidden in forbiddenLocalOnlyCols)
                    {
                        Assert.False(actualKeys.Contains(forbidden),
                            $"Local-only column '{forbidden}' must NEVER leave the machine in table '{table}'.");
                    }
                }
            }

            // Also execute the genuine v1.3.86 binaries in an isolated AssemblyLoadContext with the same record types
            // and assert 1:1 key-set parity between real v1.3.86 push payloads and the new build's payloads.
            var v1386Dir = @"C:\Users\jadha\.gemini\antigravity\brain\b36aa42b-ba8f-4696-ad06-583792e8e688\scratch\v1386_rollback";
            Assert.True(Directory.Exists(v1386Dir), $"Missing preserved v1.3.86 binaries at '{v1386Dir}'.");

            var v1386Captured = await CaptureRealV1386PushPayloadsAsync(v1386Dir);
            foreach (var table in expectedKeysByTable.Keys)
            {
                Assert.True(v1386Captured.TryGetValue(table, out var v86Rows) && v86Rows.Count > 0,
                    $"Expected real v1.3.86 binary to emit push payloads for table '{table}'.");
                Assert.True(capturedUpserts.TryGetValue(table, out var newRows) && newRows.Count > 0,
                    $"Expected new build to emit push payloads for table '{table}'.");

                var v86KeySet = v86Rows![0].Properties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var newObj in newRows!)
                {
                    var newKeySet = newObj.Properties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                    Assert.Equal(v86KeySet, newKeySet);
                }
            }
        }
    }

    private sealed class V1386IsolatedLoadContext : AssemblyLoadContext
    {
        private readonly string _v1386Dir;
        public V1386IsolatedLoadContext(string v1386Dir) : base("V1386WireCompat", isCollectible: true)
            => _v1386Dir = v1386Dir;

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name != null &&
                (assemblyName.Name.StartsWith("FuelPro.", StringComparison.OrdinalIgnoreCase) ||
                 assemblyName.Name.StartsWith("Rashtra.", StringComparison.OrdinalIgnoreCase)))
            {
                var candidate = Path.Combine(_v1386Dir, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                    return LoadFromAssemblyPath(candidate);
            }
            return null;
        }
    }

    private static async Task<ConcurrentDictionary<string, List<JObject>>> CaptureRealV1386PushPayloadsAsync(string v1386Dir)
    {
        var captured = new ConcurrentDictionary<string, List<JObject>>(StringComparer.OrdinalIgnoreCase);
        var handler86 = new CapturingHttpHandler((req, body, _) =>
        {
            var table = (req.RequestUri?.AbsolutePath.TrimStart('/') ?? "").Split('/').LastOrDefault() ?? "";
            if (req.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                var list = captured.GetOrAdd(table, _ => new List<JObject>());
                foreach (var obj in JArray.Parse(body).OfType<JObject>())
                    list.Add(obj);
                return Task.FromResult(JsonResp(HttpStatusCode.Created, body));
            }
            if (req.Method == HttpMethod.Delete)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "[]"));
        });

        var alc = new V1386IsolatedLoadContext(v1386Dir);
        try
        {
            var coreAsm = alc.LoadFromAssemblyPath(Path.Combine(v1386Dir, "FuelPro.Core.dll"));
            var dataAsm = alc.LoadFromAssemblyPath(Path.Combine(v1386Dir, "FuelPro.Data.dll"));
            var syncAsm = alc.LoadFromAssemblyPath(Path.Combine(v1386Dir, "FuelPro.Sync.dll"));

            var dbContextType = dataAsm.GetType("FuelPro.Data.FuelProDbContext")!;
            var settingType = coreAsm.GetType("FuelPro.Core.Models.Setting")!;
            var shiftType = coreAsm.GetType("FuelPro.Core.Models.Shift")!;
            var dsmEntryType = coreAsm.GetType("FuelPro.Core.Models.DsmEntry")!;
            var debitType = coreAsm.GetType("FuelPro.Core.Models.DebitEntry")!;
            var cashType = coreAsm.GetType("FuelPro.Core.Models.CashDenomination")!;
            var dsmUserType = coreAsm.GetType("FuelPro.Core.Models.DsmUser")!;
            var mappingType = coreAsm.GetType("FuelPro.Core.Models.SyncIdMapping")!;
            var settingsModelType = coreAsm.GetType("FuelPro.Sync.SyncSettings") ?? syncAsm.GetType("FuelPro.Sync.SyncSettings")!;
            var syncHttpType = syncAsm.GetType("FuelPro.Sync.SupabaseHttpClient")!;
            var syncConfigType = syncAsm.GetType("FuelPro.Sync.SyncConfigService")!;
            var syncEngineType = syncAsm.GetType("FuelPro.Sync.SyncEngine")!;
            var idProviderIface = syncAsm.GetType("FuelPro.Sync.Security.IInstallationIdentityProvider")!;
            var idProviderImpl = syncAsm.GetType("FuelPro.Sync.Security.InstallationIdentityProvider")!;
            var envSnapType = syncAsm.GetType("FuelPro.Sync.Security.InstallationEnvironmentSnapshot")!;

            using var conn = new SqliteConnection("Data Source=:memory:");
            conn.Open();
            var idDir = Path.Combine(Path.GetTempPath(), "PyroSync_V86_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(idDir);
            try
            {
                var services = new ServiceCollection();
                // Register DbContext via generic AddDbContext<TContext>
                var addDbMethod = typeof(EntityFrameworkServiceCollectionExtensions)
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == nameof(EntityFrameworkServiceCollectionExtensions.AddDbContext)
                        && m.IsGenericMethodDefinition
                        && m.GetGenericArguments().Length == 1
                        && m.GetParameters().Length == 4
                        && m.GetParameters()[1].ParameterType == typeof(Action<DbContextOptionsBuilder>))
                    .MakeGenericMethod(dbContextType);
                Action<DbContextOptionsBuilder> optAction = o => o.UseSqlite(conn);
                addDbMethod.Invoke(null, new object?[] { services, optAction, ServiceLifetime.Transient, ServiceLifetime.Transient });

                services.AddTransient(typeof(DbContext), sp => sp.GetRequiredService(dbContextType));
                services.AddTransient(coreAsm.GetType("FuelPro.Core.Repositories.ISettingsRepository")!, dataAsm.GetType("FuelPro.Data.Repositories.SettingsRepository")!);
                services.AddTransient(coreAsm.GetType("FuelPro.Core.Repositories.IUserRepository")!, dataAsm.GetType("FuelPro.Data.Repositories.UserRepository")!);
                services.AddSingleton(coreAsm.GetType("FuelPro.Core.Services.AuthService")!);
                services.AddSingleton(coreAsm.GetType("FuelPro.Core.Services.IFeatureToggleService")!, dataAsm.GetType("FuelPro.Data.Services.FeatureToggleService")!);
                services.AddSingleton(coreAsm.GetType("FuelPro.Core.Services.ICollectionTypeService")!, dataAsm.GetType("FuelPro.Data.Services.CollectionTypeService")!);
                services.AddSingleton(coreAsm.GetType("FuelPro.Core.Services.IStationConfigurationService")!, dataAsm.GetType("FuelPro.Data.Services.StationConfigurationService")!);
                services.AddSingleton(coreAsm.GetType("FuelPro.Core.Services.IShiftCycleService")!, coreAsm.GetType("FuelPro.Core.Services.ShiftCycleService")!);

                var snap = Activator.CreateInstance(envSnapType, "TEST-HW-GUID", "testuser", "TEST-PC", idDir, true)!;
                var funcType = typeof(Func<>).MakeGenericType(envSnapType);
                var snapLambda = System.Linq.Expressions.Expression.Lambda(funcType, System.Linq.Expressions.Expression.Constant(snap)).Compile();
                var idProvider = Activator.CreateInstance(idProviderImpl, idDir, snapLambda)!;
                services.AddSingleton(idProviderIface, idProvider);

                var syncSettings = Activator.CreateInstance(settingsModelType)!;
                settingsModelType.GetProperty("SyncEnabled")!.SetValue(syncSettings, true);
                settingsModelType.GetProperty("SupabaseUrl")!.SetValue(syncSettings, "https://mock.supabase.co");
                settingsModelType.GetProperty("SupabaseApiKey")!.SetValue(syncSettings, "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig");
                settingsModelType.GetProperty("StationId")!.SetValue(syncSettings, "MITALI");
                settingsModelType.GetProperty("MachineId")!.SetValue(syncSettings, "BOOK-PC");
                settingsModelType.GetProperty("ComputerRole")!.SetValue(syncSettings, "Primary");

                var httpWrapper = Activator.CreateInstance(syncHttpType, new HttpClient(handler86))!;
                syncHttpType.GetMethod("Configure")!.Invoke(httpWrapper, new object[]
                {
                    "https://mock.supabase.co",
                    "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig"
                });
                services.AddSingleton(syncHttpType, httpWrapper);
                services.AddSingleton(syncConfigType, sp => Activator.CreateInstance(syncConfigType, sp, idProvider)!);
                services.AddSingleton(syncEngineType, sp => Activator.CreateInstance(syncEngineType, sp, httpWrapper)!);

                using var sp = services.BuildServiceProvider();
                using (var initDb = (DbContext)sp.GetRequiredService(dbContextType))
                {
                    initDb.Database.EnsureCreated();
                }

                var saveCfgTask = (Task)syncConfigType.GetMethod("SaveSettingsAsync")!.Invoke(sp.GetRequiredService(syncConfigType), new[] { syncSettings })!;
                await saveCfgTask;

                using (var db = (DbContext)sp.GetRequiredService(dbContextType))
                {
                    var setting = Activator.CreateInstance(settingType)!;
                    settingType.GetProperty("PumpStationName")!.SetValue(setting, "MITALI STATION");
                    settingType.GetProperty("LastUpdated")!.SetValue(setting, DateTime.Now);
                    db.Add(setting);

                    var shift = Activator.CreateInstance(shiftType)!;
                    shiftType.GetProperty("ShiftDate")!.SetValue(shift, new DateTime(2026, 12, 8));
                    shiftType.GetProperty("ShiftType")!.SetValue(shift, "A");
                    shiftType.GetProperty("CreatedAt")!.SetValue(shift, DateTime.Now);
                    db.Add(shift);
                    await db.SaveChangesAsync();

                    int shiftId = (int)shiftType.GetProperty("ShiftId")!.GetValue(shift)!;

                    var dsmPrimary = Activator.CreateInstance(dsmEntryType)!;
                    dsmEntryType.GetProperty("ShiftId")!.SetValue(dsmPrimary, shiftId);
                    dsmEntryType.GetProperty("PumpId")!.SetValue(dsmPrimary, 1);
                    dsmEntryType.GetProperty("DsmName")!.SetValue(dsmPrimary, "GANESH");
                    dsmEntryType.GetProperty("GrossSales")!.SetValue(dsmPrimary, 1000m);
                    dsmEntryType.GetProperty("CreatedAt")!.SetValue(dsmPrimary, DateTime.Now);
                    dsmEntryType.GetProperty("UpdatedAt")!.SetValue(dsmPrimary, DateTime.Now);
                    db.Add(dsmPrimary);
                    await db.SaveChangesAsync();

                    int primaryId = (int)dsmEntryType.GetProperty("DsmEntryId")!.GetValue(dsmPrimary)!;

                    var dsmSlave = Activator.CreateInstance(dsmEntryType)!;
                    dsmEntryType.GetProperty("ShiftId")!.SetValue(dsmSlave, shiftId);
                    dsmEntryType.GetProperty("PumpId")!.SetValue(dsmSlave, 2);
                    dsmEntryType.GetProperty("DsmName")!.SetValue(dsmSlave, "GANESH");
                    dsmEntryType.GetProperty("ReconciledToPumpId")!.SetValue(dsmSlave, primaryId);
                    dsmEntryType.GetProperty("GrossSales")!.SetValue(dsmSlave, 500m);
                    dsmEntryType.GetProperty("CreatedAt")!.SetValue(dsmSlave, DateTime.Now);
                    dsmEntryType.GetProperty("UpdatedAt")!.SetValue(dsmSlave, DateTime.Now);
                    db.Add(dsmSlave);

                    var deb = Activator.CreateInstance(debitType)!;
                    debitType.GetProperty("DsmEntryId")!.SetValue(deb, primaryId);
                    debitType.GetProperty("DebtorName")!.SetValue(deb, "SAIRAJ");
                    debitType.GetProperty("Amount")!.SetValue(deb, 2500.0);
                    debitType.GetProperty("ChequeNo")!.SetValue(deb, "101");
                    debitType.GetProperty("CreatedAt")!.SetValue(deb, DateTime.Now);

                    var debToDel = Activator.CreateInstance(debitType)!;
                    debitType.GetProperty("DsmEntryId")!.SetValue(debToDel, primaryId);
                    debitType.GetProperty("DebtorName")!.SetValue(debToDel, "DEL_DEBTOR");
                    debitType.GetProperty("Amount")!.SetValue(debToDel, 100.0);
                    debitType.GetProperty("CreatedAt")!.SetValue(debToDel, DateTime.Now);

                    var cash = Activator.CreateInstance(cashType)!;
                    cashType.GetProperty("DsmEntryId")!.SetValue(cash, primaryId);
                    cashType.GetProperty("CashType")!.SetValue(cash, "Cash1");
                    cashType.GetProperty("Denom500")!.SetValue(cash, 2);
                    cashType.GetProperty("TotalAmount")!.SetValue(cash, 1000.0);

                    var dsmUser = Activator.CreateInstance(dsmUserType)!;
                    dsmUserType.GetProperty("EmployeeCode")!.SetValue(dsmUser, "E1");
                    dsmUserType.GetProperty("FullName")!.SetValue(dsmUser, "GANESH DSM");
                    dsmUserType.GetProperty("MobileNumber")!.SetValue(dsmUser, "9000000001");
                    dsmUserType.GetProperty("Email")!.SetValue(dsmUser, "ganesh@pump.in");
                    dsmUserType.GetProperty("AuthUserId")!.SetValue(dsmUser, Guid.NewGuid().ToString());
                    dsmUserType.GetProperty("IsActive")!.SetValue(dsmUser, true);

                    db.Add(deb);
                    db.Add(debToDel);
                    db.Add(cash);
                    db.Add(dsmUser);
                    await db.SaveChangesAsync();

                    int delDebitId = (int)debitType.GetProperty("DebitId")!.GetValue(debToDel)!;
                    var map = Activator.CreateInstance(mappingType)!;
                    mappingType.GetProperty("TableName")!.SetValue(map, "DebitEntries");
                    mappingType.GetProperty("LocalId")!.SetValue(map, delDebitId);
                    mappingType.GetProperty("RemoteGuid")!.SetValue(map, Guid.NewGuid().ToString());
                    mappingType.GetProperty("StationId")!.SetValue(map, "MITALI");
                    db.Add(map);
                    await db.SaveChangesAsync();

                    db.Remove(debToDel);
                    await db.SaveChangesAsync();
                }

                var syncEngine = sp.GetRequiredService(syncEngineType);
                var push2 = syncEngineType.GetMethod("PerformPushAsync", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { settingsModelType, typeof(bool) }, null);
                if (push2 != null)
                {
                    await (Task)push2.Invoke(syncEngine, new object[] { syncSettings, true })!;
                }
                else
                {
                    var push1 = syncEngineType.GetMethod("PerformPushAsync", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { settingsModelType }, null)!;
                    await (Task)push1.Invoke(syncEngine, new object[] { syncSettings })!;
                }
            }
            finally
            {
                try { if (Directory.Exists(idDir)) Directory.Delete(idDir, true); } catch { }
            }
        }
        finally
        {
            alc.Unload();
        }
        return captured;
    }

    [Fact]
    public async Task PreemptedPush_CancelledAfterServerAcceptBeforeLogMarkedSynced_RetriesCleanlyWithNoDuplicatesOrStuckLog()
    {
        var serverDsmRows = new List<JObject>();
        var batch1AcceptedOnServer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch2StartedAndCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int dsmPostCount = 0;

        var handler = new CapturingHttpHandler(async (req, body, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Post && path.EndsWith("/DsmEntries", StringComparison.OrdinalIgnoreCase))
            {
                var callNum = Interlocked.Increment(ref dsmPostCount);
                if (callNum == 1)
                {
                    // Batch 1 (primary): server accepts cleanly!
                    foreach (var row in JArray.Parse(body!).OfType<JObject>())
                        serverDsmRows.Add(row);
                    batch1AcceptedOnServer.TrySetResult(true);
                    return JsonResp(HttpStatusCode.Created, body!);
                }

                if (callNum == 2)
                {
                    // Batch 2 (slave): stall until preempted by local SaveScope BEFORE Batch 1 or Batch 2 logs are marked synced!
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        batch2StartedAndCancelled.TrySetResult(true);
                        throw;
                    }
                }

                // Subsequent retry after preemption: upsert by SyncGuid (idempotent)
                foreach (var row in JArray.Parse(body!).OfType<JObject>())
                {
                    var sg = row["SyncGuid"]!.ToString();
                    serverDsmRows.RemoveAll(r => string.Equals(r["SyncGuid"]?.ToString(), sg, StringComparison.OrdinalIgnoreCase));
                    serverDsmRows.Add(row);
                }
                return JsonResp(HttpStatusCode.Created, body!);
            }

            if (req.Method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
            {
                return JsonResp(HttpStatusCode.Created, body);
            }

            return JsonResp(HttpStatusCode.OK, "[]");
        });

        var settings = CreateSettings();
        var (sp, conn) = BuildInMemoryServices(handler, settings);
        using (conn)
        using (sp)
        {
            using (var db = sp.GetRequiredService<FuelProDbContext>())
            {
                var sh = new Shift { ShiftDate = new DateTime(2026, 12, 8), ShiftType = "A", CreatedAt = DateTime.Now };
                db.Shifts.Add(sh);
                await db.SaveChangesAsync();

                var pri = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 1, DsmName = "PREEMPT_DSM", GrossSales = 1000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                db.DsmEntries.Add(pri);
                await db.SaveChangesAsync();

                var slave = new DsmEntry { ShiftId = sh.ShiftId, PumpId = 2, DsmName = "PREEMPT_DSM", ReconciledToPumpId = pri.DsmEntryId, GrossSales = 500m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                db.DsmEntries.Add(slave);
                await db.SaveChangesAsync();
            }

            var syncEngine = sp.GetRequiredService<SyncEngine>();
            var coordinator = (ISyncSaveCoordinator)syncEngine;

            // Start in-flight push; once Batch 1 (primary) is accepted by server, preempt via local SaveScope before logs are marked synced
            var syncTask = syncEngine.ForceSyncAsync();
            await batch1AcceptedOnServer.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await using (await coordinator.BeginSaveScopeAsync(default, preemptInFlightSyncHttp: true))
            {
                Assert.True(await batch2StartedAndCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            await syncTask;

            // Server already accepted primary (1 row), while local DsmEntries logs are NOT marked synced yet
            Assert.Single(serverDsmRows);
            using (var midDb = sp.GetRequiredService<FuelProDbContext>())
            {
                Assert.Equal(2, await midDb.SyncChangeLogs.CountAsync(l => l.TableName == "DsmEntries" && !l.IsSynced));
            }

            // Re-run sync -> must succeed with NO duplicate server rows and NO stuck pending logs
            await syncEngine.ForceSyncAsync();

            Assert.Equal(2, serverDsmRows.Count);
            Assert.Equal(2, serverDsmRows.Select(r => r["SyncGuid"]!.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            using (var verifyDb = sp.GetRequiredService<FuelProDbContext>())
            {
                Assert.Equal(0, await verifyDb.SyncChangeLogs.CountAsync(l => !l.IsSynced));
                Assert.Equal(2, await verifyDb.SyncIdMappings.CountAsync(m => m.TableName == "DsmEntries"));
            }
        }
    }
}
