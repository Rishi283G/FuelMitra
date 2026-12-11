using System;
using System.Collections.Generic;
using System.Data.Common;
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
using FuelPro.Sync;
using FuelPro.Sync.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Xunit;

namespace FuelPro.Tests;

public class PreventiveSyncAndSaveHardeningTests : IDisposable
{
    private readonly List<string> _tempPaths = new();
    private readonly List<SqliteConnection> _openConnections = new();

    public PreventiveSyncAndSaveHardeningTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
    }

    public void Dispose()
    {
        foreach (var conn in _openConnections)
        {
            try { conn.Dispose(); } catch { }
        }

        foreach (var path in _tempPaths)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyroSyncHardeningTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempPaths.Add(dir);
        return dir;
    }

    private string CreateTempDbPath()
    {
        var dir = CreateTempDir();
        return Path.Combine(dir, "fuelPro.db");
    }

    private static FuelProDbContext CreateFileContext(string dbPath, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=5;Pooling=False");
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new FuelProDbContext(builder.Options);
    }

    private (ServiceProvider Provider, SqliteConnection Connection) BuildSqliteMemoryServices(
        HttpMessageHandler handler,
        IInstallationIdentityProvider? identityProvider = null,
        SyncSettings? initialSettings = null)
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        _openConnections.Add(conn);

        using (var initCtx = new FuelProDbContext(new DbContextOptionsBuilder<FuelProDbContext>().UseSqlite(conn).Options))
        {
            initCtx.Database.EnsureCreated();
        }

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt => opt.UseSqlite(conn), ServiceLifetime.Transient);
        services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());

        if (identityProvider != null)
            services.AddSingleton(identityProvider);

        services.AddSingleton<SyncConfigService>();

        var supabase = new SupabaseHttpClient(new HttpClient(handler));
        var cfg = initialSettings ?? new SyncSettings
        {
            SyncEnabled = true,
            SupabaseUrl = "https://mock.supabase.co",
            SupabaseApiKey = "mock-api-key",
            StationId = "STATION-01",
            MachineId = "LOCAL-MACHINE"
        };
        supabase.Configure(cfg.SupabaseUrl, cfg.SupabaseApiKey);
        services.AddSingleton(supabase);
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<ISyncSaveCoordinator>(sp => sp.GetRequiredService<SyncEngine>());

        // DsmEntryService + Repositories + Core AuthService for SyncEngine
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

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<SyncConfigService>().SaveSettingsAsync(cfg).GetAwaiter().GetResult();
        return (sp, conn);
    }

    private sealed class DelegatingStubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public DelegatingStubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_handler(request));
        }
    }

    private static HttpResponseMessage JsonOk(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(payload is string s ? s : JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        };

    private static async Task InvokePullAsync(SyncEngine engine, SyncSettings settings, bool forcePull)
    {
        var method = typeof(SyncEngine).GetMethod("PerformPullAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        await (Task)method!.Invoke(engine, new object[] { settings, forcePull })!;
    }

    private static async Task InvokePushAsync(SyncEngine engine, SyncSettings settings)
    {
        var method = typeof(SyncEngine).GetMethod(
            "PerformPushAsync",
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: new[] { typeof(SyncSettings) },
            modifiers: null);
        Assert.NotNull(method);
        await (Task)method!.Invoke(engine, new object[] { settings })!;
    }

    private sealed class FaultingPaymentSaveInterceptor : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            if (eventData.Context != null && eventData.Context.ChangeTracker.Entries<PaymentCollection>().Any(e => e.State == EntityState.Added || e.State == EntityState.Modified))
            {
                throw new InvalidOperationException("Simulated child payment persistence failure.");
            }
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context != null && eventData.Context.ChangeTracker.Entries<PaymentCollection>().Any(e => e.State == EntityState.Added || e.State == EntityState.Modified))
            {
                throw new InvalidOperationException("Simulated child payment persistence failure.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 1: Same-PC Multi-Profile & Copied DB Isolation (§2)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test1_InstallationIdentity_IsolatesCopiedDbAcrossWindowsProfilesOnSameMachine_AndPreservesOnSameProfileUpgrade()
    {
        var dbPathA = CreateTempDbPath();
        var appDataA = CreateTempDir();
        var dbPathB = CreateTempDbPath();
        var appDataB = CreateTempDir();

        // Both profiles share identical physical MachineGuid and MachineName, differing only by UserSid + AppData path
        var envA = new InstallationEnvironmentSnapshot("SAME-PHYSICAL-MACHINE-GUID", "S-1-5-21-1001", "BOOK-TEST", appDataA, HasPriorLocalHistory: true);
        var envB = new InstallationEnvironmentSnapshot("SAME-PHYSICAL-MACHINE-GUID", "S-1-5-21-1002", "BOOK-TEST", appDataB, HasPriorLocalHistory: false);

        var providerA = new InstallationIdentityProvider(appDataA, () => envA);
        var providerB = new InstallationIdentityProvider(appDataB, () => envB);

        using (var initCtx = CreateFileContext(dbPathA))
        {
            await initCtx.Database.EnsureCreatedAsync();
            var shift = new Shift { ShiftDate = DateTime.Today, ShiftType = "A", CreatedAt = DateTime.Now };
            initCtx.Shifts.Add(shift);
            await initCtx.SaveChangesAsync();

            initCtx.DsmEntries.Add(new DsmEntry { ShiftId = shift.ShiftId, DsmName = "Satish", PumpId = 1, GrossSales = 5000m, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now });
            initCtx.SyncIdMappings.Add(new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = "shift-guid-1" });
            await initCtx.SaveChangesAsync();
        }

        ServiceProvider BuildFileSp(string dbPath, IInstallationIdentityProvider prov)
        {
            var sc = new ServiceCollection();
            sc.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"), ServiceLifetime.Transient);
            sc.AddSingleton(prov);
            sc.AddSingleton<SyncConfigService>();
            return sc.BuildServiceProvider();
        }

        // Profile A configures paired sync settings
        using (var spA = BuildFileSp(dbPathA, providerA))
        {
            var cfgSvcA = spA.GetRequiredService<SyncConfigService>();
            await cfgSvcA.SaveSettingsAsync(new SyncSettings
            {
                StationId = "STATION-A",
                MachineId = "PAIRED-PC-ORIGINAL",
                SupabaseUrl = "https://mock.supabase.co",
                SupabaseApiKey = "secret-key",
                SyncEnabled = true,
                LastSyncTime = DateTime.UtcNow,
                LastPullTime = DateTime.UtcNow
            });

            // Legitimate restart on Profile A preserves MachineId
            var restartedA = await cfgSvcA.GetSettingsAsync();
            Assert.Equal("PAIRED-PC-ORIGINAL", restartedA.MachineId);
            Assert.False(restartedA.RequiresReRegistration);
            Assert.True(restartedA.SyncEnabled);
        }

        // Flush WAL / connection pools cleanly before simulating OS file copy to Profile B
        SqliteConnection.ClearAllPools();
        File.Copy(dbPathA, dbPathB, overwrite: true);
        var identityAFile = Path.Combine(appDataA, "installation-identity.dat");
        File.Copy(identityAFile, Path.Combine(appDataB, "installation-identity.dat"), overwrite: true);

        using (var spB = BuildFileSp(dbPathB, providerB))
        {
            var cfgSvcB = spB.GetRequiredService<SyncConfigService>();
            var settingsB = await cfgSvcB.GetSettingsAsync();

            Assert.NotEqual("PAIRED-PC-ORIGINAL", settingsB.MachineId);
            Assert.StartsWith("BOOK-TEST-", settingsB.MachineId);
            Assert.True(settingsB.RequiresReRegistration);
            Assert.False(settingsB.SyncEnabled);
            Assert.Equal("STATION-A", settingsB.StationId);
            Assert.Equal("https://mock.supabase.co", settingsB.SupabaseUrl);
            Assert.Equal(new DateTime(2026, 1, 1), settingsB.LastPullTime);

            // Business data & SyncIdMappings must remain completely preserved
            using var verifyCtx = spB.GetRequiredService<FuelProDbContext>();
            Assert.Equal(1, await verifyCtx.DsmEntries.CountAsync());
            Assert.Equal("shift-guid-1", (await verifyCtx.SyncIdMappings.SingleAsync()).RemoteGuid);
        }

        // Safeguard 1 check: pre-hardening DB where DPAPI fails on another profile must preserve StationId/URL/mappings safely
        var preHardeningDb = CreateTempDbPath();
        var preHardeningAppData = CreateTempDir();
        using (var preCtx = CreateFileContext(preHardeningDb))
        {
            await preCtx.Database.EnsureCreatedAsync();
            preCtx.AppMeta.AddRange(
                new AppMeta { Key = "Sync.StationId", Value = "STATION-LEGACY" },
                new AppMeta { Key = "Sync.SupabaseUrl", Value = "https://legacy.supabase.co" },
                new AppMeta { Key = "Sync.SupabaseApiKey", Value = "dpapi:INVALID_CORRUPT_CIPHER_FROM_OTHER_PROFILE" },
                new AppMeta { Key = "Sync.MachineId", Value = "OLD-OFFICE-PC" },
                new AppMeta { Key = "Sync.IsEnabled", Value = "true" });
            preCtx.SyncIdMappings.Add(new SyncIdMapping { TableName = "DsmEntries", LocalId = 42, RemoteGuid = "entry-guid-42" });
            await preCtx.SaveChangesAsync();
        }

        var envLegacyOther = new InstallationEnvironmentSnapshot("SAME-PHYSICAL-MACHINE-GUID", "S-1-5-21-9999", "BOOK-TEST", preHardeningAppData, HasPriorLocalHistory: false);
        var provLegacyOther = new InstallationIdentityProvider(preHardeningAppData, () => envLegacyOther);
        using (var spLegacy = BuildFileSp(preHardeningDb, provLegacyOther))
        {
            var cfgLegacy = spLegacy.GetRequiredService<SyncConfigService>();
            var resolved = await cfgLegacy.GetSettingsAsync();

            Assert.NotEqual("OLD-OFFICE-PC", resolved.MachineId);
            Assert.True(resolved.RequiresReRegistration);
            Assert.False(resolved.SyncEnabled);
            Assert.Equal("STATION-LEGACY", resolved.StationId);
            Assert.Equal("https://legacy.supabase.co", resolved.SupabaseUrl);

            using var verifyCtx = spLegacy.GetRequiredService<FuelProDbContext>();
            Assert.Equal("entry-guid-42", (await verifyCtx.SyncIdMappings.SingleAsync()).RemoteGuid);
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 2: Pull Applies Newer Remote Update Even With Matching machine_id (§3)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test2_PerformPull_AppliesNewerRemoteUpdate_EvenWhenMachineIdMatchesLocal()
    {
        var remoteEntryGuid = Guid.NewGuid().ToString();
        var remoteShiftGuid = Guid.NewGuid().ToString();

        var handler = new DelegatingStubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Shifts"))
            {
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = remoteShiftGuid,
                        ShiftDate = "2026-11-28T00:00:00",
                        ShiftType = "A",
                        IsLocked = false,
                        CreatedAt = "2026-11-28T06:00:00Z",
                        machine_id = "LOCAL-MACHINE",
                        updated_at = "2026-11-28T10:00:00Z"
                    }
                });
            }
            if (path.EndsWith("/DsmEntries"))
            {
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = remoteEntryGuid,
                        ShiftId = remoteShiftGuid,
                        DsmName = "Satish Wagh",
                        PumpId = 1,
                        GrossSales = 25000m,
                        TotalInDirect = 25000m,
                        TotalCreditors = 0m,
                        TotalCollection = 25000m,
                        Mismatch = 0m,
                        CreatedAt = "2026-11-28T06:00:00Z",
                        UpdatedAt = "2026-11-28T12:30:00Z",
                        machine_id = "LOCAL-MACHINE",
                        updated_at = "2026-11-28T12:30:00Z"
                    }
                });
            }
            return JsonOk("[]");
        });

        var (sp, _) = BuildSqliteMemoryServices(handler);
        using (sp)
        {
            using (var seed = sp.GetRequiredService<FuelProDbContext>())
            {
                FuelProDbContext.BypassTracking = true;
                try
                {
                    var s = new Shift { ShiftDate = new DateTime(2026, 11, 28), ShiftType = "A", CreatedAt = new DateTime(2026, 11, 28, 6, 0, 0) };
                    seed.Shifts.Add(s);
                    await seed.SaveChangesAsync();

                    var e = new DsmEntry
                    {
                        ShiftId = s.ShiftId,
                        DsmName = "Satish Wagh",
                        PumpId = 1,
                        GrossSales = 25000m,
                        TotalCollection = 10000m,
                        CreatedAt = new DateTime(2026, 11, 28, 6, 0, 0),
                        UpdatedAt = new DateTime(2026, 11, 28, 10, 0, 0)
                    };
                    seed.DsmEntries.Add(e);
                    await seed.SaveChangesAsync();

                    seed.SyncIdMappings.AddRange(
                        new SyncIdMapping { TableName = "Shifts", LocalId = s.ShiftId, RemoteGuid = remoteShiftGuid },
                        new SyncIdMapping { TableName = "DsmEntries", LocalId = e.DsmEntryId, RemoteGuid = remoteEntryGuid });
                    await seed.SaveChangesAsync();
                }
                finally { FuelProDbContext.BypassTracking = false; }
            }

            var syncEngine = sp.GetRequiredService<SyncEngine>();
            var settings = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();
            await InvokePullAsync(syncEngine, settings, forcePull: false);

            using var verify = sp.GetRequiredService<FuelProDbContext>();
            var updated = await verify.DsmEntries.SingleAsync();
            Assert.Equal(25000m, updated.TotalCollection);
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 3: ForcePull Protects Pending Local Edits (Timestamped & Non-Timestamped) (§3)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test3_ForcePull_PreservesPendingLocalChanges_AndRetainsSyncChangeLogsForRecovery()
    {
        var shiftGuid = Guid.NewGuid().ToString();
        var entryGuid = Guid.NewGuid().ToString();
        var paymentGuid = Guid.NewGuid().ToString();

        var handler = new DelegatingStubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/DsmEntries"))
            {
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = entryGuid,
                        ShiftId = shiftGuid,
                        DsmName = "Satish Wagh",
                        PumpId = 1,
                        GrossSales = 50000m,
                        TotalCollection = 1234m, // remote attempts overwrite
                        CreatedAt = "2026-11-28T06:00:00Z",
                        UpdatedAt = "2026-11-29T12:00:00Z",
                        machine_id = "OTHER-PC",
                        updated_at = "2026-11-29T12:00:00Z"
                    }
                });
            }
            if (path.EndsWith("/PaymentCollections"))
            {
                return JsonOk(new[]
                {
                    new
                    {
                        SyncGuid = paymentGuid,
                        DsmEntryId = entryGuid,
                        CashDeposit = 100.0,
                        PhonePeMorning = 50.0,
                        machine_id = "OTHER-PC",
                        updated_at = "2026-11-29T12:00:00Z"
                    }
                });
            }
            return JsonOk("[]");
        });

        var (sp, _) = BuildSqliteMemoryServices(handler);
        using (sp)
        {
            int entryId;
            int paymentId;
            using (var seed = sp.GetRequiredService<FuelProDbContext>())
            {
                FuelProDbContext.BypassTracking = true;
                try
                {
                    var shift = new Shift { ShiftDate = new DateTime(2026, 11, 28), ShiftType = "A", CreatedAt = DateTime.Now };
                    seed.Shifts.Add(shift);
                    await seed.SaveChangesAsync();

                    var entry = new DsmEntry
                    {
                        ShiftId = shift.ShiftId,
                        DsmName = "Satish Wagh",
                        PumpId = 1,
                        GrossSales = 50000m,
                        TotalCollection = 49500m,
                        CreatedAt = DateTime.Now.AddDays(-1),
                        UpdatedAt = DateTime.Now
                    };
                    seed.DsmEntries.Add(entry);
                    await seed.SaveChangesAsync();
                    entryId = entry.DsmEntryId;

                    var pc = new PaymentCollection
                    {
                        DsmEntryId = entryId,
                        CashDeposit = 40000,
                        PhonePeMorning = 9500
                    };
                    seed.PaymentCollections.Add(pc);
                    await seed.SaveChangesAsync();
                    paymentId = pc.PaymentId;

                    seed.SyncIdMappings.AddRange(
                        new SyncIdMapping { TableName = "Shifts", LocalId = shift.ShiftId, RemoteGuid = shiftGuid },
                        new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = entryGuid },
                        new SyncIdMapping { TableName = "PaymentCollections", LocalId = paymentId, RemoteGuid = paymentGuid });

                    // Pending unsynced local modifications on both timestamped (DsmEntries) and non-timestamped (PaymentCollections) tables
                    seed.SyncChangeLogs.AddRange(
                        new SyncChangeLog { TableName = "DsmEntries", RecordId = entryId, Operation = "UPDATE", IsSynced = false, CreatedAt = DateTime.Now, StationId = "STATION-01", MachineId = "LOCAL-MACHINE", SyncGuid = Guid.NewGuid().ToString() },
                        new SyncChangeLog { TableName = "PaymentCollections", RecordId = paymentId, Operation = "UPDATE", IsSynced = false, CreatedAt = DateTime.Now, StationId = "STATION-01", MachineId = "LOCAL-MACHINE", SyncGuid = Guid.NewGuid().ToString() });
                    await seed.SaveChangesAsync();
                }
                finally { FuelProDbContext.BypassTracking = false; }
            }

            var syncEngine = sp.GetRequiredService<SyncEngine>();
            var cfgSvc = sp.GetRequiredService<SyncConfigService>();
            var settings = await cfgSvc.GetSettingsAsync();
            var originalPullCursor = settings.LastPullTime;

            // Even under forcePull == true, pending local changes MUST NOT be overwritten
            await InvokePullAsync(syncEngine, settings, forcePull: true);

            using var verify = sp.GetRequiredService<FuelProDbContext>();
            var localEntry = await verify.DsmEntries.FindAsync(entryId);
            var localPayment = await verify.PaymentCollections.FindAsync(paymentId);

            Assert.Equal(49500m, localEntry!.TotalCollection);
            Assert.Equal(40000, localPayment!.CashDeposit);
            Assert.Equal(9500, localPayment.PhonePeMorning);

            // Original pending logs must remain recoverable (IsSynced == false)
            Assert.Equal(2, await verify.SyncChangeLogs.CountAsync(l => !l.IsSynced));
            var afterSettings = await cfgSvc.GetSettingsAsync();
            Assert.Equal(originalPullCursor, afterSettings.LastPullTime);
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 4: Push missingParents & Stale Queued Update Protection (§3)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test4_PerformPush_DoesNotOverwriteExistingRemoteMissingParent_AndDefersStaleLocalUpdate()
    {
        var shiftGuid = Guid.NewGuid().ToString();
        var parentEntryGuid = Guid.NewGuid().ToString();
        bool pushedParentDsmEntry = false;
        bool pushedChildNozzle = false;

        var handler = new DelegatingStubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (req.Method == HttpMethod.Get)
            {
                if (path.EndsWith("/DsmEntries") && query.Contains(parentEntryGuid))
                {
                    // Parent ALREADY exists on Supabase with newer timestamp from another PC
                    return JsonOk(new[]
                    {
                        new { SyncGuid = parentEntryGuid, updated_at = "2026-11-29T18:00:00Z", machine_id = "OTHER-PC" }
                    });
                }
                if (path.EndsWith("/Shifts") && query.Contains(shiftGuid))
                {
                    return JsonOk(new[]
                    {
                        new { SyncGuid = shiftGuid, updated_at = "2026-11-29T18:00:00Z", machine_id = "OTHER-PC" }
                    });
                }
                return JsonOk("[]");
            }

            if (req.Method == HttpMethod.Post)
            {
                if (path.EndsWith("/DsmEntries")) pushedParentDsmEntry = true;
                if (path.EndsWith("/NozzleReadings")) pushedChildNozzle = true;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            return JsonOk("[]");
        });

        var (sp, _) = BuildSqliteMemoryServices(handler);
        using (sp)
        {
            int entryId;
            int nozzleId;
            using (var seed = sp.GetRequiredService<FuelProDbContext>())
            {
                FuelProDbContext.BypassTracking = true;
                try
                {
                    var s = new Shift { ShiftDate = new DateTime(2026, 11, 28), ShiftType = "A", CreatedAt = DateTime.Now };
                    seed.Shifts.Add(s);
                    await seed.SaveChangesAsync();

                    var e = new DsmEntry
                    {
                        ShiftId = s.ShiftId,
                        DsmName = "Satish Wagh",
                        PumpId = 1,
                        GrossSales = 10000m,
                        UpdatedAt = new DateTime(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc).ToLocalTime()
                    };
                    seed.DsmEntries.Add(e);
                    await seed.SaveChangesAsync();
                    entryId = e.DsmEntryId;

                    var nr = new NozzleReading
                    {
                        DsmEntryId = entryId,
                        NozzleNumber = 1,
                        FuelType = "MS",
                        OpeningReading = 100,
                        ClosingReading = 200,
                        SaleLitres = 100,
                        Rate = 100,
                        Amount = 10000
                    };
                    seed.NozzleReadings.Add(nr);
                    await seed.SaveChangesAsync();
                    nozzleId = nr.NozzleReadingId;

                    seed.SyncIdMappings.AddRange(
                        new SyncIdMapping { TableName = "Shifts", LocalId = s.ShiftId, RemoteGuid = shiftGuid },
                        new SyncIdMapping { TableName = "DsmEntries", LocalId = entryId, RemoteGuid = parentEntryGuid });

                    // Child pending log triggers missingParents check on un-queued DsmEntry parent
                    seed.SyncChangeLogs.Add(new SyncChangeLog
                    {
                        TableName = "NozzleReadings",
                        RecordId = nozzleId,
                        Operation = "INSERT",
                        IsSynced = false,
                        CreatedAt = DateTime.Now,
                        StationId = "STATION-01",
                        MachineId = "LOCAL-MACHINE",
                        SyncGuid = Guid.NewGuid().ToString()
                    });
                    await seed.SaveChangesAsync();
                }
                finally { FuelProDbContext.BypassTracking = false; }
            }

            var syncEngine = sp.GetRequiredService<SyncEngine>();
            var settings = await sp.GetRequiredService<SyncConfigService>().GetSettingsAsync();
            await InvokePushAsync(syncEngine, settings);

            Assert.False(pushedParentDsmEntry, "Existing remote parent must NOT be force-pushed over Supabase");
            Assert.True(pushedChildNozzle, "Child record should still push once parent existence is confirmed");

            // Now queue a stale UPDATE on the mapped DsmEntry whose UpdatedAt is older than remote 18:00:00Z
            using (var staleCtx = sp.GetRequiredService<FuelProDbContext>())
            {
                FuelProDbContext.BypassTracking = true;
                try
                {
                    staleCtx.SyncChangeLogs.Add(new SyncChangeLog
                    {
                        TableName = "DsmEntries",
                        RecordId = entryId,
                        Operation = "UPDATE",
                        IsSynced = false,
                        CreatedAt = new DateTime(2026, 11, 29, 8, 0, 0),
                        StationId = "STATION-01",
                        MachineId = "LOCAL-MACHINE",
                        SyncGuid = Guid.NewGuid().ToString()
                    });
                    await staleCtx.SaveChangesAsync();
                }
                finally { FuelProDbContext.BypassTracking = false; }
            }

            pushedParentDsmEntry = false;
            await InvokePushAsync(syncEngine, settings);

            Assert.False(pushedParentDsmEntry, "Stale local UPDATE must NOT overwrite newer remote record");
            using var verify = sp.GetRequiredService<FuelProDbContext>();
            Assert.Equal(1, await verify.SyncChangeLogs.CountAsync(l => l.TableName == "DsmEntries" && l.RecordId == entryId && !l.IsSynced));
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 5: Atomic DsmEntryService.SaveCompleteEntryAsync Rollback (§4)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test5_SaveCompleteEntryAsync_RollsBackAtomicallyOnMidSaveFailure()
    {
        var dbPath = CreateTempDbPath();
        using (var init = CreateFileContext(dbPath))
        {
            await init.Database.EnsureCreatedAsync();
        }

        var faultInterceptor = new FaultingPaymentSaveInterceptor();
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opt =>
            opt.UseSqlite($"Data Source={dbPath}").AddInterceptors(faultInterceptor),
            ServiceLifetime.Transient);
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

        using var sp = services.BuildServiceProvider();
        var dsmService = sp.GetRequiredService<DsmEntryService>();

        bool eventFired = false;
        void OnChanged() => eventFired = true;
        DsmEntryService.DsmEntryChanged += OnChanged;
        try
        {
            var result = await dsmService.SaveCompleteEntryAsync(
                new DateTime(2026, 11, 29),
                "A",
                "Satish Wagh",
                1,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 100, ClosingReading = 150, Rate = 90 }
                },
                new PaymentCollection { CashDeposit = 4500 },
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination>());

            Assert.False(result.Success);
            Assert.False(eventFired, "DsmEntryChanged must NOT fire when transaction rolls back");

            using var verify = CreateFileContext(dbPath);
            Assert.Equal(0, await verify.DsmEntries.CountAsync());
            Assert.Equal(0, await verify.NozzleReadings.CountAsync());
            Assert.Equal(0, await verify.PaymentCollections.CountAsync());
        }
        finally
        {
            DsmEntryService.DsmEntryChanged -= OnChanged;
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 6: Sync/Save Coordinator Re-Entrancy, Deferral & Cleanup (§5)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test6_SyncSaveCoordinator_SupportsNestedScopes_DefersSync_AndReleasesOnErrorOrCancel()
    {
        int httpCalls = 0;
        var handler = new DelegatingStubHandler(_ =>
        {
            Interlocked.Increment(ref httpCalls);
            return JsonOk("[]");
        });

        var (sp, _) = BuildSqliteMemoryServices(handler);
        using (sp)
        {
            var syncEngine = sp.GetRequiredService<SyncEngine>();
            ISyncSaveCoordinator coordinator = sp.GetRequiredService<ISyncSaveCoordinator>();

            // Enable timer handler without spinning a real 3s wall-clock timer
            var isStoppedField = typeof(SyncEngine).GetField("_isStopped", BindingFlags.NonPublic | BindingFlags.Instance)!;
            isStoppedField.SetValue(syncEngine, false);

            // Nested re-entrant scopes in same async flow must not deadlock
            await using (var outer = await coordinator.BeginSaveScopeAsync())
            {
                Assert.True(coordinator.IsSaveInProgress);

                await using (var inner = await coordinator.BeginSaveScopeAsync())
                {
                    Assert.True(coordinator.IsSaveInProgress);

                    // Timer sync tick during active save must defer without making HTTP calls
                    var onTimer = typeof(SyncEngine).GetMethod("OnTimerTickAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    await (Task)onTimer.Invoke(syncEngine, null)!;
                    Assert.Equal(0, Volatile.Read(ref httpCalls));
                }

                // Still inside outer scope
                Assert.True(coordinator.IsSaveInProgress);
            }

            Assert.False(coordinator.IsSaveInProgress);

            // Cancelled WaitAsync before acquiring scope must never leak active save state
            var syncLockField = typeof(SyncEngine).GetField("_syncLock", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var sem = (SemaphoreSlim)syncLockField.GetValue(syncEngine)!;
            await sem.WaitAsync();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.BeginSaveScopeAsync(cts.Token));
                Assert.False(coordinator.IsSaveInProgress, "Cancelled entry must release save count immediately");
            }
            finally
            {
                sem.Release();
            }

            // Exception inside save block must still unwind scope cleanly
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var scope = await coordinator.BeginSaveScopeAsync();
                Assert.True(coordinator.IsSaveInProgress);
                throw new InvalidOperationException("Boom");
            });

            Assert.False(coordinator.IsSaveInProgress);

            // Once save scope completes, timer sync executes normally
            var timerMethod = typeof(SyncEngine).GetMethod("OnTimerTickAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)timerMethod.Invoke(syncEngine, null)!;
            Assert.True(Volatile.Read(ref httpCalls) > 0);
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 7: Non-Destructive PaymentCollectionItems Sync & Stale Context Safety (§6)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test7_PaymentCollectionItems_ReconcilesNonDestructively_AndHandlesConcurrentSyncWithoutConcurrencyError()
    {
        var handler = new DelegatingStubHandler(_ => JsonOk("[]"));
        var (sp, _) = BuildSqliteMemoryServices(handler);
        using (sp)
        {
            int dsmEntryId;
            int paymentId;
            var txKeep = Guid.NewGuid().ToString("D");
            var txUpdate = Guid.NewGuid().ToString("D");
            var txDelete = Guid.NewGuid().ToString("D");
            var txNew = Guid.NewGuid().ToString("D");

            // Seed parent & initial items via PaymentRepository #1 (simulating long-lived ViewModel repository tracking entities)
            var longLivedRepo = sp.GetRequiredService<IPaymentRepository>();
            using (var seed = sp.GetRequiredService<FuelProDbContext>())
            {
                var shift = new Shift { ShiftDate = DateTime.Today, ShiftType = "B", CreatedAt = DateTime.Now };
                seed.Shifts.Add(shift);
                await seed.SaveChangesAsync();

                var entry = new DsmEntry { ShiftId = shift.ShiftId, DsmName = "Ravi", PumpId = 1, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
                seed.DsmEntries.Add(entry);
                await seed.SaveChangesAsync();
                dsmEntryId = entry.DsmEntryId;
            }

            var initialPayment = new PaymentCollection
            {
                DsmEntryId = dsmEntryId,
                Items = new List<PaymentCollectionItem>
                {
                    new() { TransactionId = txKeep, CollectionTypeCode = "PHONEPE", Amount = 500, Tid = "T1", Slot = "Morning" },
                    new() { TransactionId = txUpdate, CollectionTypeCode = "PETROCARD", Amount = 800, Tid = "T2", Slot = "Day" },
                    new() { TransactionId = txDelete, CollectionTypeCode = "CREDITCARD", Amount = 300, Tid = "T3", Slot = "Day" }
                }
            };
            Assert.True((await longLivedRepo.SavePaymentAsync(initialPayment)).Success);

            int keepIdBefore;
            int updateIdBefore;
            using (var snap = sp.GetRequiredService<FuelProDbContext>())
            {
                var rows = await snap.PaymentCollectionItems.AsNoTracking().OrderBy(i => i.Id).ToListAsync();
                Assert.Equal(3, rows.Count);
                paymentId = rows[0].PaymentId;
                keepIdBefore = rows.Single(r => r.TransactionId == txKeep).Id;
                updateIdBefore = rows.Single(r => r.TransactionId == txUpdate).Id;
            }

            // Simulate SyncEngine pulling identical JSON twice -> PK IDs must NOT churn!
            var syncJsonMethod = typeof(SyncEngine).GetMethod("SyncPaymentCollectionItemsFromJsonAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            using (var syncCtx1 = sp.GetRequiredService<FuelProDbContext>())
            {
                var pc1 = await syncCtx1.PaymentCollections.FirstAsync(p => p.PaymentId == paymentId);
                await (Task)syncJsonMethod.Invoke(null, new object[] { syncCtx1, pc1 })!;
                await syncCtx1.SaveChangesAsync();
            }

            using (var checkCtx = sp.GetRequiredService<FuelProDbContext>())
            {
                var rowsAfterIdenticalSync = await checkCtx.PaymentCollectionItems.AsNoTracking().ToListAsync();
                Assert.Equal(keepIdBefore, rowsAfterIdenticalSync.Single(r => r.TransactionId == txKeep).Id);
                Assert.Equal(updateIdBefore, rowsAfterIdenticalSync.Single(r => r.TransactionId == txUpdate).Id);
            }

            // Now simulate SyncEngine applying remote edit (update txUpdate amount, add txNew, remove txDelete) behind longLivedRepo's back
            using (var syncCtx2 = sp.GetRequiredService<FuelProDbContext>())
            {
                var pc2 = await syncCtx2.PaymentCollections.FirstAsync(p => p.PaymentId == paymentId);
                pc2.DynamicItemsJson = JsonConvert.SerializeObject(new[]
                {
                    new { TransactionId = txKeep, CollectionTypeCode = "PHONEPE", Amount = 500.0, Tid = "T1", Batch = (string?)null, Slot = "Morning", Otp = (string?)null, IsSyntheticSummary = false },
                    new { TransactionId = txUpdate, CollectionTypeCode = "PETROCARD", Amount = 950.0, Tid = "T2", Batch = (string?)null, Slot = "Day", Otp = (string?)null, IsSyntheticSummary = true },
                    new { TransactionId = txNew, CollectionTypeCode = "PHONEPE", Amount = 250.0, Tid = "T4", Batch = (string?)null, Slot = "Night", Otp = (string?)null, IsSyntheticSummary = false }
                });
                await (Task)syncJsonMethod.Invoke(null, new object[] { syncCtx2, pc2 })!;
                await syncCtx2.SaveChangesAsync();
            }

            using (var checkDiffCtx = sp.GetRequiredService<FuelProDbContext>())
            {
                var diffRows = await checkDiffCtx.PaymentCollectionItems.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
                Assert.Equal(3, diffRows.Count);
                Assert.Equal(keepIdBefore, diffRows.Single(r => r.TransactionId == txKeep).Id);
                var updatedRow = diffRows.Single(r => r.TransactionId == txUpdate);
                Assert.Equal(updateIdBefore, updatedRow.Id);
                Assert.Equal(950.0, updatedRow.Amount);
                Assert.Contains(diffRows, r => r.TransactionId == txNew && r.Amount == 250.0);
                Assert.DoesNotContain(diffRows, r => r.TransactionId == txDelete);

                // IsSyntheticSummary is [NotMapped] on PaymentCollectionItems and lives inside DynamicItemsJson
                var reloadedPc2 = await checkDiffCtx.PaymentCollections.AsNoTracking().SingleAsync(p => p.PaymentId == paymentId);
                var jsonItems = JsonConvert.DeserializeObject<List<PaymentCollectionItem>>(reloadedPc2.DynamicItemsJson!);
                Assert.True(jsonItems!.Single(i => i.TransactionId == txUpdate).IsSyntheticSummary);
            }

            // Finally, longLivedRepo saves another edit WITHOUT throwing DbUpdateConcurrencyException
            var followUpSave = new PaymentCollection
            {
                DsmEntryId = dsmEntryId,
                Items = new List<PaymentCollectionItem>
                {
                    new() { TransactionId = txKeep, CollectionTypeCode = "PHONEPE", Amount = 500, Tid = "T1", Slot = "Morning" },
                    new() { TransactionId = txUpdate, CollectionTypeCode = "PETROCARD", Amount = 1100, Tid = "T2", Slot = "Day", IsSyntheticSummary = true }
                }
            };
            var repoResult = await longLivedRepo.SavePaymentAsync(followUpSave);
            Assert.True(repoResult.Success, repoResult.Error);
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Test 8: TransactionId/IsSyntheticSummary & Historical Metadata Preservation (§7 & §8)
    // ────────────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Test8_PreservesTransactionIdIsSyntheticSummary_AndOriginalCreatedAtAndIsReconciledOnEdit()
    {
        var handler = new DelegatingStubHandler(_ => JsonOk("[]"));
        var (sp, _) = BuildSqliteMemoryServices(handler);
        using (sp)
        {
            var originalCreatedAt = new DateTime(2026, 10, 15, 9, 30, 0);
            int entryId;
            var txGuid = Guid.NewGuid().ToString("D");

            using (var seed = sp.GetRequiredService<FuelProDbContext>())
            {
                var s = new Shift { ShiftDate = new DateTime(2026, 10, 15), ShiftType = "A", CreatedAt = originalCreatedAt };
                seed.Shifts.Add(s);
                await seed.SaveChangesAsync();

                var e = new DsmEntry
                {
                    ShiftId = s.ShiftId,
                    DsmName = "Original DSM",
                    PumpId = 1,
                    IsReconciled = true,
                    CreatedAt = originalCreatedAt,
                    UpdatedAt = originalCreatedAt
                };
                seed.DsmEntries.Add(e);
                await seed.SaveChangesAsync();
                entryId = e.DsmEntryId;
            }

            // 1. Repository edit preserves CreatedAt & IsReconciled
            var repo = sp.GetRequiredService<IDsmEntryRepository>();
            var repoUpdate = new DsmEntry
            {
                DsmEntryId = entryId,
                ShiftId = 1,
                DsmName = "Updated DSM",
                PumpId = 1
                // CreatedAt defaults to DateTime.Now and IsReconciled defaults to false on new DsmEntry
            };
            var repoRes = await repo.SaveEntryAsync(repoUpdate);
            Assert.True(repoRes.Success);
            Assert.Equal(originalCreatedAt, repoRes.Data!.CreatedAt);
            Assert.True(repoRes.Data.IsReconciled);

            // 2. Service atomic edit preserves CreatedAt & IsReconciled, AND preserves TransactionId + IsSyntheticSummary + legacy null TransactionId in DynamicItemsJson
            var dsmService = sp.GetRequiredService<DsmEntryService>();
            var payment = new PaymentCollection
            {
                CashDeposit = 1000,
                Items = new List<PaymentCollectionItem>
                {
                    new() { TransactionId = txGuid, CollectionTypeCode = "PHONEPE", Amount = 600, Tid = "TID1", Batch = "B1", Slot = "Morning", IsSyntheticSummary = true },
                    new() { TransactionId = null, CollectionTypeCode = "PETROCARD", Amount = 400, Tid = "TID2", Batch = "B2", Slot = "Morning", IsSyntheticSummary = false }
                }
            };

            var svcRes = await dsmService.SaveCompleteEntryAsync(
                new DateTime(2026, 10, 15),
                "A",
                "Service Edited DSM",
                1,
                new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "HSD", OpeningReading = 100, ClosingReading = 120, Rate = 100 }
                },
                payment,
                new List<DebitEntry>(),
                new List<TestingEntry>(),
                new List<Expense>(),
                new List<CashDenomination>(),
                existingEntryId: entryId);

            Assert.True(svcRes.Success, svcRes.Error);

            using var verify = sp.GetRequiredService<FuelProDbContext>();
            var finalEntry = await verify.DsmEntries.Include(e => e.PaymentCollection).ThenInclude(p => p!.Items).SingleAsync(e => e.DsmEntryId == entryId);
            Assert.Equal(originalCreatedAt, finalEntry.CreatedAt);
            Assert.True(finalEntry.IsReconciled);
            Assert.True(finalEntry.UpdatedAt > originalCreatedAt);

            Assert.NotNull(finalEntry.PaymentCollection?.DynamicItemsJson);
            var roundTripped = JsonConvert.DeserializeObject<List<PaymentCollectionItem>>(finalEntry.PaymentCollection!.DynamicItemsJson!);
            Assert.NotNull(roundTripped);
            Assert.Equal(2, roundTripped!.Count);
            Assert.Contains(roundTripped, i => i.TransactionId == txGuid && i.IsSyntheticSummary && i.Amount == 600);
            Assert.Contains(roundTripped, i => i.TransactionId == null && !i.IsSyntheticSummary && i.Amount == 400);
        }
    }
}
