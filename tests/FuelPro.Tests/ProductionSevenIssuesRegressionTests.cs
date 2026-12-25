using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using FuelPro.UI;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class ProductionSevenIssuesRegressionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _dbFiles = new();

    public ProductionSevenIssuesRegressionTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _tempDir = Path.Combine(Path.GetTempPath(), $"fuelpro_7issues_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    private string CreateSqliteDb(string name)
    {
        var path = Path.Combine(_tempDir, $"{name}.db");
        _dbFiles.Add(path);
        var opts = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False")
            .Options;
        using var db = new FuelProDbContext(opts);
        db.Database.EnsureCreated();
        return path;
    }

    private sealed class DelegatingStubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = new();

        public DelegatingStubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            Requests.Add((request.Method, request.RequestUri?.PathAndQuery ?? string.Empty, body));
            return _handler(request);
        }
    }

    private sealed class StaticLicenseProofProvider : IStationLicenseProofProvider
    {
        private readonly StationLicenseProof? _proof;
        public StaticLicenseProofProvider(StationLicenseProof? proof) => _proof = proof;
        public StationLicenseProof? GetValidLicenseProof() => _proof;
    }

    // ── ISSUE 1: Portable Station Secret + Copied DB Auto-Registration + Owner Debtor Sync ──

    [Fact]
    public void Issue1_PortableStationSecret_RoundTripsAcrossStation_AndRejectsServiceRole()
    {
        const string anonKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig";
        var cipher = WindowsDpapiProtection.ProtectStationPortableSecret("STATION-A", anonKey);
        Assert.StartsWith("stport:", cipher);

        Assert.Equal(anonKey, WindowsDpapiProtection.UnprotectStationPortableSecret("STATION-A", cipher));
        Assert.Equal(string.Empty, WindowsDpapiProtection.UnprotectStationPortableSecret("STATION-B", cipher));

        const string serviceRoleKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoic2VydmljZV9yb2xlIn0.sig";
        Assert.Throws<InvalidOperationException>(() => WindowsDpapiProtection.ProtectStationPortableSecret("STATION-A", serviceRoleKey));
    }

    [Fact]
    public async Task Issue1_CopiedDatabase_AutoRegistersWithValidLicenseProof_WithoutDeveloperPrompt()
    {
        var dbPath = CreateSqliteDb("copied_pc2");
        var opts = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False")
            .Options;

        const string stationId = "MITALI-PORTABLE";
        const string anonKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig";
        var portableBundle = WindowsDpapiProtection.ProtectStationPortableSecret(stationId, anonKey);

        using (var db = new FuelProDbContext(opts))
        {
            db.AppMeta.AddRange(
                new AppMeta { Key = "Sync.IsEnabled", Value = "true" },
                new AppMeta { Key = "Sync.MultiComputerEnabled", Value = "true" },
                new AppMeta { Key = "Sync.StationId", Value = stationId },
                new AppMeta { Key = "Sync.MachineId", Value = "PC-ORIGINAL-1" },
                new AppMeta { Key = "Sync.InstallationId", Value = "install-orig-pc1" },
                new AppMeta { Key = "Sync.InstallationBinding", Value = "orig-binding-digest" },
                new AppMeta { Key = "Sync.RegisteredMachineName", Value = "DESKTOP-ORIG-PC1" },
                new AppMeta { Key = "Sync.ComputerRole", Value = "Primary" },
                new AppMeta { Key = "Sync.SupabaseUrl", Value = "https://mock.supabase.co" },
                new AppMeta { Key = "Sync.SupabaseApiKey", Value = "dpapi:UNDECRYPTABLE_ON_ANOTHER_PC" },
                new AppMeta { Key = "Sync.SupabaseClientKeyBundle", Value = portableBundle }
            );
            await db.SaveChangesAsync();
        }

        var idDir = Path.Combine(_tempDir, "pc2_identity");
        Directory.CreateDirectory(idDir);
        var idProvider = new InstallationIdentityProvider(idDir);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        services.AddSingleton<IInstallationIdentityProvider>(idProvider);
        services.AddSingleton<SyncConfigService>();
        using var sp = services.BuildServiceProvider();

        var configSvc = sp.GetRequiredService<SyncConfigService>();
        var loaded = await configSvc.GetSettingsAsync();
        Assert.True(loaded.RequiresReRegistration);
        Assert.False(loaded.SyncEnabled);
        Assert.True(loaded.WasSyncEnabledInDb);
        Assert.Equal(anonKey, loaded.PortableRecoveredApiKey);

        var handler = new DelegatingStubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("station-device-admin"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        success = true,
                        code = "REGISTERED",
                        machine_id = loaded.MachineId,
                        role = "Secondary",
                        is_authorized = true
                    }), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        });

        var supabaseHttp = new SupabaseHttpClient(new HttpClient(handler));
        var licenseProvider = new StaticLicenseProofProvider(new StationLicenseProof("Mitali Service Station", "DEV-001", "PYRO-LIC-1234-5678", "PYROSYNC"));
        var pairingSvc = new StationPairingService(configSvc, supabaseHttp, null, licenseProvider);

        var autoRegResult = await pairingSvc.TryAutoRegisterWithLicenseAsync();
        Assert.True(autoRegResult.Success, autoRegResult.Error);
        Assert.Contains(handler.Requests, r => r.Path.Contains("station-device-admin") && r.Body.Contains("auto_register_licensed_device"));

        var reloaded = await configSvc.GetSettingsAsync();
        Assert.False(reloaded.RequiresReRegistration);
        Assert.True(reloaded.SyncEnabled);
        Assert.Equal("Secondary", reloaded.ComputerRole);
        Assert.Equal(anonKey, reloaded.SupabaseApiKey);
    }

    [Fact]
    public async Task Issue1_SecurityContainment_ServerAutoRegisterDisabled_AndClientFailsClosedSafely()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", ".."));
        var edgeFn = File.ReadAllText(Path.Combine(repoRoot, "supabase", "functions", "station-device-admin", "index.ts"));
        var migrationSql = File.ReadAllText(Path.Combine(repoRoot, "supabase", "migrations", "20261219_licensed_device_autoreg_and_owner_dsm.sql"));

        Assert.Contains("AUTO_REGISTRATION_DISABLED", edgeFn);
        Assert.Contains("AUTO_REGISTRATION_DISABLED", migrationSql);
        Assert.DoesNotContain("INSERT INTO public.\"StationDevices\"", migrationSql);

        // Verify copied DB stays safely paused (RequiresReRegistration=true, SyncEnabled=false) when server returns 403 AUTO_REGISTRATION_DISABLED
        var dbPath = CreateSqliteDb("contained_pc2");
        var opts = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False")
            .Options;

        const string stationId = "MITALI-CONTAINED";
        const string anonKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig";
        var portableBundle = WindowsDpapiProtection.ProtectStationPortableSecret(stationId, anonKey);

        using (var db = new FuelProDbContext(opts))
        {
            db.AppMeta.AddRange(
                new AppMeta { Key = "Sync.IsEnabled", Value = "true" },
                new AppMeta { Key = "Sync.StationId", Value = stationId },
                new AppMeta { Key = "Sync.MachineId", Value = "PC-ORIGINAL-1" },
                new AppMeta { Key = "Sync.InstallationId", Value = "install-orig-pc1" },
                new AppMeta { Key = "Sync.InstallationBinding", Value = "orig-binding-digest" },
                new AppMeta { Key = "Sync.SupabaseUrl", Value = "https://mock.supabase.co" },
                new AppMeta { Key = "Sync.SupabaseApiKey", Value = "dpapi:UNDECRYPTABLE_ON_ANOTHER_PC" },
                new AppMeta { Key = "Sync.SupabaseClientKeyBundle", Value = portableBundle }
            );
            await db.SaveChangesAsync();
        }

        var idDir = Path.Combine(_tempDir, "contained_identity");
        Directory.CreateDirectory(idDir);
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        services.AddSingleton<IInstallationIdentityProvider>(new InstallationIdentityProvider(idDir));
        services.AddSingleton<SyncConfigService>();
        using var sp = services.BuildServiceProvider();

        var configSvc = sp.GetRequiredService<SyncConfigService>();
        var handler = new DelegatingStubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"success\":false,\"code\":\"AUTO_REGISTRATION_DISABLED\",\"error\":\"Disabled\"}")
        });
        var pairingSvc = new StationPairingService(
            configSvc,
            new SupabaseHttpClient(new HttpClient(handler)),
            null,
            new StaticLicenseProofProvider(new StationLicenseProof("Mitali", "DEV-001", "PYRO-LIC-1234-5678", "PYROSYNC")));

        var res = await pairingSvc.TryAutoRegisterWithLicenseAsync();
        Assert.False(res.Success);

        var reloaded = await configSvc.GetSettingsAsync();
        Assert.True(reloaded.RequiresReRegistration);
        Assert.False(reloaded.SyncEnabled);
    }

    // ── ISSUE 2: DSM Approval Token Auto-Refresh & Owner Actor Support ──

    [Fact]
    public async Task Issue2_EdgeFunctionTransport_AutoRefreshesExpiredOperatorToken_AndRetriesOnce()
    {
        var dbPath = CreateSqliteDb("op_refresh");
        var opIdDir = Path.Combine(_tempDir, "op_identity");
        Directory.CreateDirectory(opIdDir);
        var idProvider = new InstallationIdentityProvider(opIdDir);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        services.AddSingleton<IInstallationIdentityProvider>(idProvider);
        services.AddSingleton<SyncConfigService>();
        using var sp = services.BuildServiceProvider();

        var configSvc = sp.GetRequiredService<SyncConfigService>();

        int authCallCount = 0;
        int approveAttempt = 0;
        var handler = new DelegatingStubHandler(req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? string.Empty;
            var body = req.Content != null ? req.Content.ReadAsStringAsync().GetAwaiter().GetResult() : string.Empty;
            if (path.Contains("station-device-admin") && body.Contains("verify_operator"))
            {
                authCallCount++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        success = true,
                        operator_token = $"fresh-token-{authCallCount}",
                        username = "owner1",
                        resolved_role = "Owner",
                        expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToString("o")
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path.Contains("dsm-submission-admin"))
            {
                approveAttempt++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new { success = true }), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        var opSvc = new CloudOperatorSessionService(idProvider, null, httpClient);
        opSvc.SetDesktopOperatorCredential("owner1", "1234", "Owner");
        opSvc.SetOperatorSession(new OperatorCloudSession(
            "expired-token", "owner1", "Owner", "MITALI-1", "PC-1", DateTimeOffset.UtcNow.AddMinutes(-5)));

        var resp = await EdgeFunctionTransport.PostSignedAsync(
            null,
            httpClient,
            idProvider,
            opSvc,
            "https://mock.supabase.co",
            "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig",
            "dsm-submission-admin",
            "approve_submission",
            "MITALI-1",
            "PC-1",
            "{\"action\":\"approve_submission\"}",
            preferDeveloperJwt: false);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(1, authCallCount);
        Assert.Equal(1, approveAttempt);
        Assert.Equal("fresh-token-1", opSvc.CurrentOperatorSession?.OperatorToken);
    }

    [Fact]
    public void Issue2_DsmSubmissionAdminEdgeFunction_AllowsOwnerActor()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", ".."));
        var fnPath = Path.Combine(repoRoot, "supabase", "functions", "dsm-submission-admin", "index.ts");
        var source = File.ReadAllText(fnPath);
        Assert.Contains("\"Owner\"", source);
    }

    // ── ISSUE 3: DSM Edit Page Preserved During Background Pull ──

    [Fact]
    public async Task Issue3_DsmEditSession_SurvivesOperationalDataPulled_AndCollectionTypesChanged()
    {
        var dbPath = CreateSqliteDb("dsm_edit_stable");
        var opts = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False")
            .Options;

        int existingEntryId;
        var today = DateTime.Today;
        var mappings = new List<PumpMapping>
        {
            new() { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = DateTime.Now }
        };
        var tanks = new List<TankDefinition>
        {
            new() { TankName = "MS - 20KL", FuelType = "MS-I", Rate = 100.0, CapacityKL = 20.0, IsActive = true, CreatedAt = DateTime.Now }
        };
        FuelPro.Core.Common.PumpConfiguration.InitializeTanksFromDb(tanks);
        FuelPro.Core.Common.PumpConfiguration.InitializeFromDb(mappings);

        using (var db = new FuelProDbContext(opts))
        {
            db.TankDefinitions.AddRange(tanks);
            db.PumpMappings.AddRange(mappings);
            db.Settings.Add(new Setting { SettingId = 1, PumpStationName = "Mitali Service Station", MsIRate = 100.0 });
            var shift = new Shift { ShiftDate = today, ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var entry = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 1,
                DsmName = "Ramesh Edit",
                CreatedAt = DateTime.Now,
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 150, Rate = 100 }
                }
            };
            db.DsmEntries.Add(entry);
            await db.SaveChangesAsync();
            existingEntryId = entry.DsmEntryId;
        }

        var handler = new DelegatingStubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        services.AddTransient<DbContext>(p => p.GetRequiredService<FuelProDbContext>());
        services.AddSingleton<ICredentialFileService>(new LocalCredentialFileService(Path.Combine(_tempDir, "creds")));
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
        services.AddTransient<IAuditLogService, AuditLogService>();
        services.AddTransient<IDayLockService, DayLockService>();
        services.AddTransient<IFeatureToggleService, FeatureToggleService>();
        services.AddTransient<ICollectionTypeService, CollectionTypeService>();
        services.AddTransient<IStationConfigurationService, StationConfigurationService>();
        services.AddTransient<IShiftCycleService, ShiftCycleService>();
        services.AddSingleton<DraftService>();
        services.AddSingleton<SyncConfigService>();
        services.AddSingleton(new SupabaseHttpClient(new HttpClient(handler)));
        services.AddSingleton<StationPairingService>();
        services.AddSingleton<SyncEngine>();
        using var sp = services.BuildServiceProvider();
        try
        {

        using var dbLoad = new FuelProDbContext(opts);
        var loadedEntry = await dbLoad.DsmEntries
            .Include(e => e.Shift)
            .Include(e => e.NozzleReadings)
            .FirstAsync(e => e.DsmEntryId == existingEntryId);

        using var vm = new DsmEntryViewModel(sp);
        await vm.HydrateFromEntryAsync(loadedEntry);
        Assert.True(vm.IsExplicitEditSession);
        Assert.Equal(existingEntryId, vm.EditingEntryId);

        vm.DsmName = "Ramesh Edited In Progress";
        var targetNozzle = vm.NozzleReadings.FirstOrDefault(n => n.NozzleNumber == 1) ?? vm.NozzleReadings.First();
        targetNozzle.ClosingReading = 185;
        vm.MarkPendingUiInput();

        var syncEngine = sp.GetRequiredService<SyncEngine>();
        var eventDelegate = (MulticastDelegate?)typeof(SyncEngine)
            .GetField("OperationalDataPulled", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(syncEngine);
        if (eventDelegate != null)
        {
            foreach (var d in eventDelegate.GetInvocationList())
                ((Action)d)();
        }

        sp.GetRequiredService<ICollectionTypeService>().NotifyCollectionTypesChanged();
        await Task.Delay(120);

        Assert.True(vm.IsExplicitEditSession);
        Assert.Equal(existingEntryId, vm.EditingEntryId);
        Assert.Equal("Ramesh Edited In Progress", vm.DsmName);
        Assert.Equal(185, vm.NozzleReadings.First(n => n.NozzleNumber == targetNozzle.NozzleNumber).ClosingReading);
        }
        finally
        {
            FuelPro.Core.Common.PumpConfiguration.ResetToDefaults();
        }
    }

    // ── ISSUE 4: Completeness-Based Duplicate Detection & Safety Guard ──

    [Fact]
    public async Task Issue4_DuplicateInspection_PreservesNewerPopulatedRecord_OverOlderZeroCollectionRecord()
    {
        var dbPath = CreateSqliteDb("dup_completeness");
        var opts = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False")
            .Options;

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
        services.AddTransient<DbContext>(p => p.GetRequiredService<FuelProDbContext>());
        services.AddScoped<IDuplicateDataInspectionService, DuplicateDataInspectionService>();
        services.AddScoped<DuplicateResolutionService>();
        using var sp = services.BuildServiceProvider();

        int olderEmptyId, newerPopulatedId;
        using (var db = new FuelProDbContext(opts))
        {
            var shift = new Shift { ShiftDate = DateTime.Today, ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var olderEmpty = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 1,
                DsmName = "Suresh",
                GrossSales = 10000,
                CreatedAt = DateTime.Now.AddMinutes(-30),
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 200, Rate = 100 }
                },
                PaymentCollection = new PaymentCollection()
            };
            var newerPopulated = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 1,
                DsmName = "Suresh",
                GrossSales = 10000,
                TotalCollection = 10000,
                CreatedAt = DateTime.Now.AddMinutes(-5),
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 200, Rate = 100 }
                },
                PaymentCollection = new PaymentCollection
                {
                    PhonePeMorning = 10000,
                    Items = new List<PaymentCollectionItem>
                    {
                        new() { CollectionTypeCode = "PHONEPE", Amount = 10000 }
                    }
                }
            };
            db.DsmEntries.AddRange(olderEmpty, newerPopulated);
            await db.SaveChangesAsync();
            olderEmptyId = olderEmpty.DsmEntryId;
            newerPopulatedId = newerPopulated.DsmEntryId;
        }

        var inspectionSvc = sp.GetRequiredService<IDuplicateDataInspectionService>();
        var groups = await inspectionSvc.FindDuplicateDsmEntriesAsync();
        var group = Assert.Single(groups);

        Assert.Equal(newerPopulatedId, group.OriginalRecord.DsmEntryId);
        Assert.Single(group.DuplicateRecords);
        Assert.Equal(olderEmptyId, group.DuplicateRecords[0].DsmEntryId);
        Assert.True(group.OriginalHasNonEmptyPayment);
        Assert.False(group.DuplicateHasNonEmptyPayment);

        var resSvc = sp.GetRequiredService<DuplicateResolutionService>();
        var blockedRes = await resSvc.DeleteDuplicateDsmEntryAsync(newerPopulatedId, olderEmptyId);
        Assert.False(blockedRes.Success);

        var validRes = await resSvc.DeleteDuplicateDsmEntryAsync(olderEmptyId, newerPopulatedId);
        Assert.True(validRes.Success, validRes.Error);
    }

    // ── ISSUE 5: Tank Calibration + Day Total Preservation + Roman Shift Normalization ──

    [Fact]
    public void Issue5_TankCalibration_SupportsVerified10_5_15_20KL_AndRejectsUnsupportedCapacities()
    {
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(10.5, 10, out var v10));
        Assert.Equal(6.0, v10, 2);
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(10.5, 500, out var v500));
        Assert.Equal(2071.0, v500, 2);
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(10.5, 15, out var v15Interp));
        Assert.Equal(12.0, v15Interp, 2);
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(10.5, 1980, out var v1980));
        Assert.Equal(10499.0, v1980, 2);

        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(15.0, 5, out var v15_5));
        Assert.Equal(3.30, v15_5, 2);
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(15.0, 430, out var v15_430));
        Assert.InRange(v15_430, 2463.5, 2464.3);

        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(20.0, 100, out var v20_100));
        Assert.Equal(394.52, v20_100, 2);
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(20.0, 800, out var v20_800));
        Assert.InRange(v20_800, 7883.0, 7884.0);

        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(12.0, 500, out _));
    }

    [Fact]
    public async Task Issue5_SaveClosingDipFromDayTotal_DoesNotOverwriteShiftCOpeningOrDispensed()
    {
        var dbPath = CreateSqliteDb("daytotal_preserve_shiftc");
        var opts = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False")
            .Options;

        var date = new DateTime(2026, 12, 10);
        using (var db = new FuelProDbContext(opts))
        {
            db.TankDefinitions.Add(new TankDefinition { TankName = "HSD - 20KL", FuelType = "HSD", CapacityKL = 20.0, IsActive = true });
            db.PumpMappings.Add(new PumpMapping { PumpId = 1, NozzleNumber = 3, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true });
            db.AgsShiftImports.AddRange(
                new AgsShiftImport
                {
                    ImportDate = date, ShiftType = "I", IsActive = true, ImportedAt = DateTime.Now,
                    TankStocks = new List<AgsTankStock> { new() { FuelType = "HSD", TankNumber = 1, OpeningStockLitres = 10000, FuelDispensedLitres = 1000, ClosingStockLitres = 9000 } }
                },
                new AgsShiftImport
                {
                    ImportDate = date, ShiftType = "II", IsActive = true, ImportedAt = DateTime.Now,
                    TankStocks = new List<AgsTankStock> { new() { FuelType = "HSD", TankNumber = 1, OpeningStockLitres = 9000, FuelDispensedLitres = 500, ClosingStockLitres = 8500 } }
                },
                new AgsShiftImport
                {
                    ImportDate = date, ShiftType = "III", IsActive = true, ImportedAt = DateTime.Now,
                    TankStocks = new List<AgsTankStock> { new() { FuelType = "HSD", TankNumber = 1, OpeningStockLitres = 8500, FuelDispensedLitres = 400, ClosingStockLitres = 8100 } }
                });
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"));
        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddSingleton<IStationConfigurationService, StationConfigurationService>();
        services.AddSingleton<IAgsDailyAggregationService, AgsDailyAggregationService>();
        services.AddScoped<IAgsImportRepository, AgsImportRepository>();
        services.AddScoped<IDsmEntryRepository, DsmEntryRepository>();
        services.AddScoped<IShiftRepository, ShiftRepository>();
        services.AddScoped<IFuelTankerRepository, FuelTankerRepository>();
        services.AddScoped<IAgsInventoryService, AgsInventoryService>();
        using var sp = services.BuildServiceProvider();

        var invSvc = sp.GetRequiredService<IAgsInventoryService>();
        var dayGroups = new List<NozzleGroupDto>
        {
            new()
            {
                GroupName = "HSD (HSD - 20KL)",
                FuelType = "HSD",
                TankCapacityKL = 20.0,
                OpeningStock = 10000,   // Day opening (NOT Shift C opening 8500)
                FuelDispensed = 1900,   // Full day dispensed
                Dip = 800,
                ManualStock = 7883.43,
                HasPhysicalDip = true,
                HasManualDipEntry = true,
                HasManualStockEntry = true,
                DipSource = "Manual"
            }
        };

        var saveRes = await invSvc.SaveClosingDipMeasurementsAsync(date, "C", dayGroups);
        Assert.True(saveRes.Success, saveRes.Error);

        using (var db = new FuelProDbContext(opts))
        {
            var shiftC = await db.AgsShiftImports.Include(s => s.TankStocks)
                .FirstAsync(s => s.ImportDate == date && s.ShiftType == "III");
            var hsdC = shiftC.TankStocks.Single(t => t.FuelType == "HSD");
            Assert.Equal(8500.0, hsdC.OpeningStockLitres, 2);
            Assert.Equal(800.0, hsdC.ClosingDipMM, 2);
            Assert.Equal(7883.43, hsdC.ClosingStockLitres, 2);
        }

        // Verify Roman numeral shifts ("I", "II", "III") normalize correctly in MDES builder
        var mdes = DayTotalMdesReportBuilder.Build(
            new DayReportDto { DateString = "10 Dec 2026" },
            date, date,
            Array.Empty<DsmEntry>(),
            new[] { new PumpMapping { PumpId = 1, NozzleNumber = 3, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true } },
            new[] { new TankDefinition { TankName = "HSD - 20KL", FuelType = "HSD", CapacityKL = 20.0, IsActive = true } },
            new[]
            {
                new AgsShiftImport
                {
                    ImportDate = date, ShiftType = "I", IsActive = true, ImportedAt = DateTime.Now,
                    TankStocks = new List<AgsTankStock> { new() { FuelType = "HSD", OpeningStockLitres = 10000, OpeningDipMM = 900, ClosingDipMM = 850, ClosingStockLitres = 9000, HasPhysicalDip = true } }
                }
            },
            Array.Empty<FuelTanker>(),
            Array.Empty<Expense>(),
            Array.Empty<CreditorRepayment>(),
            new Setting { HsdRate = 90 });

        var hsdRow = mdes.ProductStockRows.Single(r => r.Product == "HSD");
        Assert.Equal(10000.0, hsdRow.MorningMeterStock, 2);
        Assert.Equal(900.0, hsdRow.MorningDipMm);
        Assert.Equal(850.0, hsdRow.NightDipMm);
    }

    // ── ISSUE 6: Manager Names Push/Pull Snapshot Sync & Persistence ──

    [Fact]
    public async Task Issue6_ManagerNames_IncludedInStationSnapshotPushAndPull()
    {
        var dbPath1 = CreateSqliteDb("mgr_pc1");
        var dbPath2 = CreateSqliteDb("mgr_pc2");
        var opts1 = new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite($"Data Source={dbPath1};Pooling=False").Options;
        var opts2 = new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite($"Data Source={dbPath2};Pooling=False").Options;

        Dictionary<string, object?>? remoteSettings = null;
        var handler = new DelegatingStubHandler(req =>
        {
            var pq = req.RequestUri?.PathAndQuery ?? string.Empty;
            if (pq.StartsWith("/rest/v1/Settings", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Method == HttpMethod.Get)
                {
                    var list = remoteSettings != null ? new[] { remoteSettings } : Array.Empty<Dictionary<string, object?>>();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonConvert.SerializeObject(list), Encoding.UTF8, "application/json")
                    };
                }
                if (req.Method == HttpMethod.Post || req.Method == HttpMethod.Patch)
                {
                    var body = req.Content!.ReadAsStringAsync().Result;
                    remoteSettings = JsonConvert.DeserializeObject<Dictionary<string, object?>>(body);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonConvert.SerializeObject(new[] { remoteSettings }), Encoding.UTF8, "application/json")
                    };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        });

        SyncEngine BuildNode(string dbPath, string machineId)
        {
            var opts = new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite($"Data Source={dbPath};Pooling=False").Options;
            var sc = new ServiceCollection();
            sc.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
            sc.AddSingleton<SyncConfigService>();
            var http = new SupabaseHttpClient(new HttpClient(handler));
            http.Configure("https://mock.supabase.co", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig");
            sc.AddSingleton(http);
            sc.AddSingleton<StationPairingService>();
            sc.AddSingleton<SyncEngine>();
            var sp = sc.BuildServiceProvider();
            var cfg = sp.GetRequiredService<SyncConfigService>();
            cfg.SaveSettingsAsync(new SyncSettings
            {
                SyncEnabled = true,
                MultiComputerEnabled = true,
                StationId = "MITALI-MGR",
                MachineId = machineId,
                ComputerRole = machineId == "PC-1" ? "Primary" : "Secondary",
                SupabaseUrl = "https://mock.supabase.co",
                SupabaseApiKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig"
            }).GetAwaiter().GetResult();
            return sp.GetRequiredService<SyncEngine>();
        }

        using (var db1 = new FuelProDbContext(opts1))
        {
            db1.Settings.Add(new Setting
            {
                PumpStationName = "Mitali Station",
                Shift1Manager = "Anil Deshmukh",
                Shift2Manager = "Vikram Patil",
                Shift3Manager = "Rohan Joshi",
                LastUpdated = DateTime.Now
            });
            await db1.SaveChangesAsync();
        }
        using (var db2 = new FuelProDbContext(opts2))
        {
            db2.Settings.Add(new Setting
            {
                PumpStationName = "Mitali Station",
                Shift1Manager = "Old Manager",
                LastUpdated = DateTime.Now.AddHours(-2)
            });
            await db2.SaveChangesAsync();
        }

        var engine1 = BuildNode(dbPath1, "PC-1");
        var pushRes = await engine1.PushStationSnapshotToCloudAsync();
        Assert.True(pushRes.Success, pushRes.Message);
        Assert.NotNull(remoteSettings);
        Assert.Equal("Anil Deshmukh", remoteSettings!["Shift1Manager"]?.ToString());
        Assert.Equal("Vikram Patil", remoteSettings!["Shift2Manager"]?.ToString());
        Assert.Equal("Rohan Joshi", remoteSettings!["Shift3Manager"]?.ToString());

        var engine2 = BuildNode(dbPath2, "PC-2");
        var pullRes = await engine2.PullStationSnapshotFromCloudAsync();
        Assert.True(pullRes.Success, pullRes.Message);

        using (var db2Fresh = new FuelProDbContext(opts2))
        {
            var s2 = await db2Fresh.Settings.FirstAsync();
            Assert.Equal("Anil Deshmukh", s2.Shift1Manager);
            Assert.Equal("Vikram Patil", s2.Shift2Manager);
            Assert.Equal("Rohan Joshi", s2.Shift3Manager);
        }
    }

    // ── ISSUE 7: DSM Sheet Print Horizontal Payment Table ──

    [Fact]
    public void Issue7_DsmSheetPrintTemplate_UsesCompactHorizontalPaymentTable_WithoutDuplicateScriptVars()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", ".."));
        var tplPath = Path.Combine(repoRoot, "src", "FuelPro.UI", "Printing", "DsmSheetPrintTemplate.html");
        var html = File.ReadAllText(tplPath);

        Assert.Contains(".payment-table", html);
        Assert.Contains("overflow-wrap: anywhere", html);
        Assert.Contains("max-width: 170mm", html);
        Assert.Contains("<table class=\"payment-table\">", html);
        Assert.Contains("<th>Method</th>", html);
        Assert.Contains("<th>TID</th>", html);
        Assert.Contains("<th>Slip / Batch</th>", html);
        Assert.DoesNotContain("flex-direction: column; align-items: stretch;", html);

        // Guard against duplicate 'let payHtml' declaration that would break WebView2 rendering
        int firstDecl = html.IndexOf("let payHtml", StringComparison.Ordinal);
        int secondDecl = firstDecl >= 0 ? html.IndexOf("let payHtml", firstDecl + 11, StringComparison.Ordinal) : -1;
        Assert.True(firstDecl >= 0 && secondDecl < 0, "Template must declare 'let payHtml' exactly once.");
    }
}
