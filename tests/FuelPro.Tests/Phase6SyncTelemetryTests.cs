using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Models;
using FuelPro.Data;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FuelPro.Tests;

public class Phase6SyncTelemetryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _identityDir;
    private readonly string? _prevEnv;
    private readonly List<ServiceProvider> _providers = new();

    public Phase6SyncTelemetryTests()
    {
        _prevEnv = Environment.GetEnvironmentVariable("FUELPRO_ENV");
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");

        _tempDir = Path.Combine(Path.GetTempPath(), "PyroSync_Phase6_" + Guid.NewGuid().ToString("N"));
        _identityDir = Path.Combine(_tempDir, "id");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_identityDir);
        _dbPath = Path.Combine(_tempDir, "fuelPro.db");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", _prevEnv);
        foreach (var sp in _providers)
        {
            try { sp.Dispose(); } catch { }
        }
        try { SqliteConnection.ClearAllPools(); } catch { }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;
        public List<(HttpRequestMessage Request, string Body)> Captured { get; } = new();

        public StubHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            Captured.Add((request, body));
            return _responder(request, body);
        }
    }

    private (ServiceProvider sp, SyncConfigService cfg) CreateTestServices(
        string stationId = "mitali_01",
        string computerRole = "Primary",
        bool configureCloud = true)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={_dbPath}"), ServiceLifetime.Transient);

        var sp = services.BuildServiceProvider();
        _providers.Add(sp);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.Database.EnsureCreated();
            var idProvider = new InstallationIdentityProvider(
                _identityDir,
                () => new InstallationEnvironmentSnapshot("TEST-GUID-P6", "tester", "PUMP-PC1", _identityDir, HasPriorLocalHistory: true));
            var resolved = idProvider.ResolveOrBindIdentity(null, null, null, false, true);

            db.AppMeta.AddRange(
                new AppMeta { Key = "Sync.StationId", Value = stationId },
                new AppMeta { Key = "Sync.MachineId", Value = resolved.EffectiveMachineId },
                new AppMeta { Key = "Sync.InstallationId", Value = resolved.InstallationId },
                new AppMeta { Key = "Sync.BindingDigest", Value = resolved.BindingDigest },
                new AppMeta { Key = "Sync.ComputerRole", Value = computerRole },
                new AppMeta { Key = "Sync.Enabled", Value = "true" }
            );
            if (configureCloud)
            {
                db.AppMeta.AddRange(
                    new AppMeta { Key = "Sync.SupabaseUrl", Value = "https://example.supabase.co" },
                    new AppMeta { Key = "Sync.SupabaseApiKey", Value = "anon-public-jwt-placeholder" }
                );
            }
            db.SaveChanges();

            var cfg = new SyncConfigService(sp, idProvider);
            return (sp, cfg);
        }
    }

    [Fact]
    public async Task ValidAuthorizedDevice_ReportsSignedTelemetry_WithCanonicalStationAndCounts()
    {
        var (sp, cfg) = CreateTestServices(stationId: " mitali_01 ", computerRole: "Primary");
        var now = new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.AppMeta.AddRange(
                new AppMeta { Key = SyncTelemetryService.LastPushMetaKey, Value = now.AddMinutes(-5).ToString("O") },
                new AppMeta { Key = SyncTelemetryService.LastPullMetaKey, Value = now.AddMinutes(-12).ToString("O") },
                new AppMeta { Key = SyncTelemetryService.LastSyncMetaKey, Value = now.AddMinutes(-5).ToString("O") }
            );
            db.SyncChangeLogs.AddRange(
                new SyncChangeLog { TableName = "DsmEntries", RecordId = 1, Operation = "INSERT", IsSynced = false, NeedsReview = false },
                new SyncChangeLog { TableName = "DebitEntries", RecordId = 2, Operation = "UPDATE", IsSynced = false, NeedsReview = true },
                // Excluded LOCAL_RETAINED / unsynced-table items must not inflate pending count
                new SyncChangeLog { TableName = "DsmQrPayments", RecordId = 3, Operation = "INSERT", IsSynced = false, NeedsReview = false }
            );
            await db.SaveChangesAsync();
        }

        var handler = new StubHttpMessageHandler((_, body) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json")
            });
        using var http = new HttpClient(handler);
        var telemetry = new SyncTelemetryService(cfg, sp, fallbackHttpClient: http, utcClock: () => now);

        var res = await telemetry.ReportTelemetryAsync(new SyncTelemetryReportOptions(
            ExplicitLastHeartbeatAtUtc: now.AddSeconds(-15),
            DesktopVersionOverride: "1.3.100"));

        Assert.True(res.Success, res.Error);
        Assert.Single(handler.Captured);

        var (req, rawBody) = handler.Captured[0];
        Assert.Equal("/functions/v1/station-device-admin", req.RequestUri!.AbsolutePath);
        Assert.Equal("MITALI_01", req.Headers.GetValues("X-PyroSync-Station-Id").Single());
        Assert.True(req.Headers.Contains("X-PyroSync-Signature"));
        Assert.True(req.Headers.Contains("X-PyroSync-Nonce"));

        var json = JObject.Parse(rawBody);
        Assert.Equal("report_sync_telemetry", json["action"]!.ToString());
        Assert.Equal("MITALI_01", json["station_id"]!.ToString());
        Assert.Equal("Primary", json["device_role"]!.ToString());
        Assert.Equal(1, json["pending_change_count"]!.Value<int>());
        Assert.Equal(1, json["needs_review_count"]!.Value<int>());
        Assert.Equal("1.3.100", json["desktop_version"]!.ToString());
        Assert.Equal("Recent", json["sync_status"]!.ToString());
        Assert.NotEqual(json["last_successful_push_at"]!.ToString(), json["last_successful_pull_at"]!.ToString());
    }

    [Fact]
    public async Task UnauthorizedOrCrossStationRejection_FailsSafelyWithoutMutatingLocalSyncState()
    {
        var (sp, cfg) = CreateTestServices(stationId: "STATION_A");
        var now = new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);
        var initialSync = now.AddMinutes(-10);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.AppMeta.Add(new AppMeta { Key = SyncTelemetryService.LastSyncMetaKey, Value = initialSync.ToString("O") });
            await db.SaveChangesAsync();
        }

        var handler = new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"success\":false,\"code\":\"TELEMETRY_MACHINE_NOT_REGISTERED\",\"error\":\"Cross-station denied\"}", Encoding.UTF8, "application/json")
            });
        using var http = new HttpClient(handler);
        var telemetry = new SyncTelemetryService(cfg, sp, fallbackHttpClient: http, utcClock: () => now);

        var res = await telemetry.ReportTelemetryAsync();

        Assert.False(res.Success);
        Assert.Contains("TELEMETRY_MACHINE_NOT_REGISTERED", res.Error);

        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            var meta = await db.AppMeta.SingleAsync(m => m.Key == SyncTelemetryService.LastSyncMetaKey);
            Assert.Equal(initialSync.ToString("O"), meta.Value);
        }
    }

    [Fact]
    public async Task FailedSyncTelemetryReport_DoesNotSynthesizeOrAdvanceSuccessfulTimestamps()
    {
        var (sp, cfg) = CreateTestServices(stationId: "STATION_B");
        var now = new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);

        // Only baseline placeholder 2026-01-01 exists (never synced)
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.AppMeta.Add(new AppMeta { Key = SyncTelemetryService.LastSyncMetaKey, Value = "2026-01-01T00:00:00Z" });
            await db.SaveChangesAsync();
        }

        var telemetry = new SyncTelemetryService(cfg, sp, utcClock: () => now);
        var snap = await telemetry.BuildSnapshotAsync(new SyncTelemetryReportOptions(
            ExplicitLastHeartbeatAtUtc: now,
            LastErrorCode: "HTTP_503 Bearer eyJhbGciOiJIUzI1NiJ9.abc.def https://secret.url/key"));

        Assert.True(snap.Success);
        // Heartbeat is present, yet confirmed sync timestamps remain null and SyncStatus MUST be Unknown
        Assert.NotNull(snap.Data!.LastHeartbeatAtUtc);
        Assert.Null(snap.Data.LastSuccessfulSyncAtUtc);
        Assert.Null(snap.Data.LastSuccessfulPushAtUtc);
        Assert.Null(snap.Data.LastSuccessfulPullAtUtc);
        Assert.Equal(SyncTelemetryStatus.Unknown, snap.Data.SyncStatus);
        Assert.NotNull(snap.Data.LastErrorCode);
        Assert.DoesNotContain("eyJ", snap.Data.LastErrorCode);
        Assert.DoesNotContain("https://", snap.Data.LastErrorCode);
    }

    [Fact]
    public void PushAndPullTimestamps_AreEvaluatedIndependentlyAndHeartbeatCannotMaskStaleness()
    {
        var now = new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);

        // 1. Unknown when only placeholder or nulls exist
        Assert.Equal(
            SyncTelemetryStatus.Unknown,
            SyncTelemetryStatusEvaluator.Evaluate(null, null, null, now));
        Assert.Equal(
            SyncTelemetryStatus.Unknown,
            SyncTelemetryStatusEvaluator.Evaluate(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, null, now));

        // 2. Recent within delayed threshold (<= 30m)
        Assert.Equal(
            SyncTelemetryStatus.Recent,
            SyncTelemetryStatusEvaluator.Evaluate(null, now.AddMinutes(-20), now.AddHours(-5), now));

        // 3. Delayed between 30m and 180m
        Assert.Equal(
            SyncTelemetryStatus.Delayed,
            SyncTelemetryStatusEvaluator.Evaluate(now.AddMinutes(-45), null, now.AddMinutes(-90), now));

        // 4. Stale past 180m
        Assert.Equal(
            SyncTelemetryStatus.Stale,
            SyncTelemetryStatusEvaluator.Evaluate(now.AddHours(-4), now.AddHours(-4), now.AddHours(-6), now));
    }

    [Fact]
    public async Task RepeatedRetryTelemetry_UsesUniqueNoncesAndProducesDeterministicPayload()
    {
        var (sp, cfg) = CreateTestServices(stationId: "STATION_RETRY");
        var now = new DateTimeOffset(2026, 12, 24, 14, 30, 0, TimeSpan.Zero);
        using (var db = sp.GetRequiredService<FuelProDbContext>())
        {
            db.AppMeta.Add(new AppMeta { Key = SyncTelemetryService.LastPushMetaKey, Value = now.AddMinutes(-3).ToString("O") });
            await db.SaveChangesAsync();
        }

        int attempt = 0;
        var nonces = new HashSet<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            attempt++;
            nonces.Add(req.Headers.GetValues("X-PyroSync-Nonce").Single());
            return attempt == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json") };
        });

        using var http = new HttpClient(handler);
        var telemetry = new SyncTelemetryService(cfg, sp, fallbackHttpClient: http, utcClock: () => now);

        var first = await telemetry.ReportTelemetryAsync();
        var second = await telemetry.ReportTelemetryAsync();

        Assert.False(first.Success);
        Assert.True(second.Success);
        Assert.Equal(2, handler.Captured.Count);
        Assert.Equal(2, nonces.Count); // Replay-safe fresh nonces on retry
        Assert.Equal(handler.Captured[0].Body, handler.Captured[1].Body);
    }

    [Fact]
    public async Task TelemetryTransportException_DoesNotThrowOrBreakExistingSyncEngineBehavior()
    {
        var (sp, cfg) = CreateTestServices(stationId: "STATION_OFFLINE");
        var handler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("Simulated network timeout"));
        using var http = new HttpClient(handler);
        var telemetry = new SyncTelemetryService(cfg, sp, fallbackHttpClient: http);

        // 1. Telemetry reports failure cleanly without throwing
        var res = await telemetry.ReportTelemetryAsync();
        Assert.False(res.Success);
        Assert.Contains("TELEMETRY_TRANSPORT_FAILED", res.Error);

        // 2. Existing SyncEngine pending count & behavior remain completely unaffected
        using var engineSp = new ServiceCollection()
            .AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={_dbPath}"))
            .AddLogging()
            .AddSingleton(cfg)
            .BuildServiceProvider();
        var syncEngine = new SyncEngine(engineSp);
        int pending = await syncEngine.GetPendingCountAsync();
        Assert.Equal(0, pending);
    }

    [Fact]
    public void Phase6MigrationAndEdgeFunction_EnforceServerSideDeviceAuthorizationAndNonHeartbeatStatus()
    {
        var root = FindRepoRoot();
        var migrationSql = File.ReadAllText(Path.Combine(root, "supabase", "migrations", "20261224_station_sync_telemetry.sql"));
        var edgeTs = File.ReadAllText(Path.Combine(root, "supabase", "functions", "station-device-admin", "index.ts"));

        Assert.Contains("CREATE TABLE IF NOT EXISTS public.station_sync_telemetry", migrationSql);
        Assert.Contains("REVOKE ALL ON TABLE public.station_sync_telemetry FROM PUBLIC, anon, authenticated", migrationSql);
        Assert.Contains("TELEMETRY_MACHINE_NOT_REGISTERED", migrationSql);
        Assert.Contains("TELEMETRY_MACHINE_REVOKED_OR_INACTIVE", migrationSql);
        Assert.Contains("TELEMETRY_DEVICE_ROLE_MISMATCH", migrationSql);
        Assert.Contains("public.compute_station_sync_status", migrationSql);

        Assert.Contains("action === \"report_sync_telemetry\"", edgeTs);
        Assert.Contains("p_station_id: device.stationId", edgeTs);
        Assert.Contains("p_machine_id: device.machineId", edgeTs);
        Assert.Contains("p_device_role: device.role", edgeTs);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "FuelPro.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate FuelPro.sln root.");
    }
}
