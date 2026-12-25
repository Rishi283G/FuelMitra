using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class Group3DatabaseAndStationIdTests : IDisposable
{
    private readonly string _tempRootDir;

    public Group3DatabaseAndStationIdTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _tempRootDir = Path.Combine(Path.GetTempPath(), "PyroGroup3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRootDir);
    }

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
        }
        catch { }

        try
        {
            if (Directory.Exists(_tempRootDir))
            {
                Directory.Delete(_tempRootDir, recursive: true);
            }
        }
        catch { }
    }

    private string CreateTempDbPath(string? folderName = null)
    {
        var dir = Path.Combine(_tempRootDir, folderName ?? Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "fuelPro.db");
    }

    private string CopyDisposableLegacyCloneToTemp()
    {
        var sourcePath = ResolveDisposableClonePath();
        var destPath = CreateTempDbPath("LegacyClone_" + Guid.NewGuid().ToString("N"));
        File.Copy(sourcePath, destPath, overwrite: true);
        return destPath;
    }

    private static string ResolveRepoRoot()
    {
        var candidates = new[]
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        };

        foreach (var start in candidates)
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "FuelPro.sln")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing FuelPro.sln.");
    }

    private static string ResolveDisposableClonePath()
    {
        var repoRoot = ResolveRepoRoot();
        var clonePath = Path.Combine(repoRoot, "forensic_investigation", "DISPOSABLE_WORKING_CLONE", "fuelPro.db");
        if (!File.Exists(clonePath))
        {
            throw new FileNotFoundException($"Disposable legacy database clone not found at: {clonePath}", clonePath);
        }
        return clonePath;
    }

    private static DbContextOptions<FuelProDbContext> CreateSqliteOptions(string dbPath) =>
        new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

    private ICredentialFileService CreateIsolatedCredentialService()
    {
        var credDir = Path.Combine(_tempRootDir, "Creds_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(credDir);
        return new LocalCredentialFileService(credDir);
    }

    private static async Task ExecuteRawSqlAsync(string dbPath, string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<bool> TableExistsAsync(string dbPath, string tableName)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name = @name;";
        cmd.Parameters.AddWithValue("@name", tableName);
        return (await cmd.ExecuteScalarAsync()) != null;
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(string dbPath, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{tableName}');";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var name = reader["name"]?.ToString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                cols.Add(name);
            }
        }
        return cols;
    }

    private static async Task<List<(string Name, int Unique)>> GetIndexesAsync(string dbPath, string tableName)
    {
        var result = new List<(string Name, int Unique)>();
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA index_list('{tableName}');";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var name = reader["name"]?.ToString() ?? string.Empty;
            var unique = Convert.ToInt32(reader["unique"]);
            result.Add((name, unique));
        }
        return result;
    }

    private static async Task<List<string>> GetMigrationsHistoryAsync(string dbPath)
    {
        var migrations = new List<string>();
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT ""MigrationId"" FROM ""__EFMigrationsHistory"" ORDER BY ""MigrationId"";";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            migrations.Add(reader.GetString(0));
        }
        return migrations;
    }

    private static async Task AssertAllReconciledSchemaPresentAsync(string dbPath)
    {
        Assert.True(await TableExistsAsync(dbPath, "SyncTombstones"));
        var tombstoneCols = await GetColumnNamesAsync(dbPath, "SyncTombstones");
        foreach (var col in new[] { "Id", "StationId", "TableName", "RecordGuid", "LocalRecordId", "SourceMachineId", "DeletedAtUtc" })
        {
            Assert.Contains(col, tombstoneCols);
        }

        var syncChangeLogCols = await GetColumnNamesAsync(dbPath, "SyncChangeLogs");
        Assert.Contains("NeedsReview", syncChangeLogCols);
        Assert.Contains("ReviewReason", syncChangeLogCols);

        var dsmUserCols = await GetColumnNamesAsync(dbPath, "DsmUsers");
        Assert.Contains("LocalPasswordHash", dsmUserCols);
        Assert.Contains("PendingSyncPasswordProtected", dsmUserCols);
        Assert.Contains("IsCloudAuthSynced", dsmUserCols);

        var settingsCols = await GetColumnNamesAsync(dbPath, "Settings");
        foreach (var col in new[] { "StationSubtitle", "StationAddress", "StationContact", "OilCompany", "CustomLogoPath" })
        {
            Assert.Contains(col, settingsCols);
        }

        var paymentCols = await GetColumnNamesAsync(dbPath, "PaymentCollections");
        Assert.Contains("CollectionReduction", paymentCols);
        Assert.Contains("CollectionReductionRemark", paymentCols);

        var itemCols = await GetColumnNamesAsync(dbPath, "PaymentCollectionItems");
        Assert.Contains("Otp", itemCols);
        Assert.Contains("TransactionId", itemCols);

        var collectionTypeCols = await GetColumnNamesAsync(dbPath, "CollectionTypes");
        foreach (var col in new[] { "EnableMorning", "EnableDay", "EnableNight", "HasOtp" })
        {
            Assert.Contains(col, collectionTypeCols);
        }

        var agsTankStockCols = await GetColumnNamesAsync(dbPath, "AgsTankStocks");
        Assert.Contains("HasPhysicalDip", agsTankStockCols);
        Assert.Contains("DipSource", agsTankStockCols);

        var pumpExpenseIndexes = await GetIndexesAsync(dbPath, "PumpExpenses");
        var expenseDateIdx = Assert.Single(pumpExpenseIndexes, i =>
            string.Equals(i.Name, "IX_PumpExpenses_ExpenseDate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, expenseDateIdx.Unique);
    }

    // ─── Scenario 1 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task FreshEnsureCreated_ContainsAllReconciledSchemaFieldsAndNonUniquePumpExpenseIndex()
    {
        var dbPath = CreateTempDbPath();

        await using (var context = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await context.Database.EnsureCreatedAsync();
        }

        await AssertAllReconciledSchemaPresentAsync(dbPath);
    }

    // ─── Scenario 2 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyCloneCopy_UpgradesCleanlyViaSeedDataAndRecordsMigrations()
    {
        var dbPath = CopyDisposableLegacyCloneToTemp();

        await using (var context = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await SeedData.InitializeAsync(context, CreateIsolatedCredentialService());
            var pending = (await context.Database.GetPendingMigrationsAsync()).ToList();
            Assert.Empty(pending);
        }

        var history = await GetMigrationsHistoryAsync(dbPath);
        Assert.Contains("20261220120000_AddOilDefSaleToDsmEntry", history);
        Assert.Contains("20261221000000_ReconcileRuntimeSchemaAndIndexes", history);

        await AssertAllReconciledSchemaPresentAsync(dbPath);
    }

    // ─── Scenario 3 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Migration_HandlesColumnsAlreadyCreatedByRuntimeSchemaGuardsWithoutDuplicateErrors()
    {
        // Part A: Fresh DB migrated to AddOilDefSaleToDsmEntry, then opened (triggering SqliteLegacySchemaEnsurer)
        // plus manual pre-applied ALTER TABLE columns, then direct MigrateAsync() to ReconcileRuntimeSchemaAndIndexes.
        var dbPathDirect = CreateTempDbPath("Scenario3_Direct");
        await using (var setupContext = new FuelProDbContext(CreateSqliteOptions(dbPathDirect)))
        {
            var migrator = setupContext.Database.GetService<IMigrator>();
            await migrator.MigrateAsync("20261220120000_AddOilDefSaleToDsmEntry");
        }

        // Pre-apply additional columns covered by ReconcileRuntimeSchemaAndIndexes
        await ExecuteRawSqlAsync(dbPathDirect, @"
            ALTER TABLE Settings ADD COLUMN StationSubtitle TEXT NULL;
            ALTER TABLE PaymentCollectionItems ADD COLUMN Otp TEXT NULL;
            ALTER TABLE CollectionTypes ADD COLUMN EnableMorning INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE AgsTankStocks ADD COLUMN HasPhysicalDip INTEGER NOT NULL DEFAULT 0;");

        // Opening FuelProDbContext triggers SqliteLegacySchemaEnsurer on existing file,
        // creating SyncTombstones, SyncChangeLogs.NeedsReview/ReviewReason, DsmUsers.LocalPasswordHash/...,
        // and PaymentCollections.CollectionReduction/... before MigrateAsync runs.
        await using (var migrateContext = new FuelProDbContext(CreateSqliteOptions(dbPathDirect)))
        {
            await migrateContext.Database.MigrateAsync();
            Assert.Empty(await migrateContext.Database.GetPendingMigrationsAsync());
        }

        var directHistory = await GetMigrationsHistoryAsync(dbPathDirect);
        Assert.Contains("20261221000000_ReconcileRuntimeSchemaAndIndexes", directHistory);
        await AssertAllReconciledSchemaPresentAsync(dbPathDirect);

        // Part B: Temp legacy clone opened (triggers SqliteLegacySchemaEnsurer) + pre-applied ALTER TABLE,
        // baselined and migrated via MigrateAsync without duplicate-column errors.
        var cloneCopyPath = CopyDisposableLegacyCloneToTemp();
        await ExecuteRawSqlAsync(cloneCopyPath, @"
            ALTER TABLE Settings ADD COLUMN StationSubtitle TEXT NULL;
            ALTER TABLE PaymentCollectionItems ADD COLUMN TransactionId TEXT NULL;");

        await using (var cloneContext = new FuelProDbContext(CreateSqliteOptions(cloneCopyPath)))
        {
            await SeedData.BaselineLegacyMigrationsIfRequiredAsync(cloneContext);
            await cloneContext.Database.MigrateAsync();
            Assert.Empty(await cloneContext.Database.GetPendingMigrationsAsync());
        }

        var cloneHistory = await GetMigrationsHistoryAsync(cloneCopyPath);
        Assert.Contains("20261220120000_AddOilDefSaleToDsmEntry", cloneHistory);
        Assert.Contains("20261221000000_ReconcileRuntimeSchemaAndIndexes", cloneHistory);
        await AssertAllReconciledSchemaPresentAsync(cloneCopyPath);
    }

    // ─── Scenario 4 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task PartiallyReconciledSchema_IsNotFalselySkippedBySeedDataAndCompletesMigration()
    {
        var dbPath = CopyDisposableLegacyCloneToTemp();

        var preMigrationHistory = await GetMigrationsHistoryAsync(dbPath);
        Assert.Equal("20260924080539_AddOpeningBalancesTable", preMigrationHistory.Last());

        // Materialize ONLY SOME of the reconciled schema targets, leaving the rest missing
        await ExecuteRawSqlAsync(dbPath, @"
            CREATE TABLE IF NOT EXISTS ""SyncTombstones"" (
                ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_SyncTombstones"" PRIMARY KEY AUTOINCREMENT,
                ""StationId"" TEXT NOT NULL DEFAULT '',
                ""TableName"" TEXT NOT NULL,
                ""RecordGuid"" TEXT NOT NULL,
                ""LocalRecordId"" INTEGER NOT NULL DEFAULT 0,
                ""SourceMachineId"" TEXT NOT NULL DEFAULT '',
                ""DeletedAtUtc"" TEXT NOT NULL
            );
            ALTER TABLE ""SyncChangeLogs"" ADD COLUMN ""NeedsReview"" INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE ""Settings"" ADD COLUMN ""StationSubtitle"" TEXT NULL;
            ALTER TABLE ""CollectionTypes"" ADD COLUMN ""EnableMorning"" INTEGER NOT NULL DEFAULT 1;
            DROP INDEX IF EXISTS ""IX_PumpExpenses_ExpenseDate"";
            CREATE UNIQUE INDEX ""IX_PumpExpenses_ExpenseDate"" ON ""PumpExpenses"" (""ExpenseDate"");");

        await using (var probeContext = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            // BaselineLegacyMigrationsIfRequiredAsync uses IsMigrationSchemaPresent:
            // it must NOT falsely record 20261221000000_ReconcileRuntimeSchemaAndIndexes when only partially reconciled.
            await SeedData.BaselineLegacyMigrationsIfRequiredAsync(probeContext);
            var afterBaseline = await GetMigrationsHistoryAsync(dbPath);
            Assert.DoesNotContain("20261221000000_ReconcileRuntimeSchemaAndIndexes", afterBaseline);

            await SeedData.InitializeAsync(probeContext, CreateIsolatedCredentialService());
            Assert.Empty(await probeContext.Database.GetPendingMigrationsAsync());
        }

        var finalHistory = await GetMigrationsHistoryAsync(dbPath);
        Assert.Contains("20261221000000_ReconcileRuntimeSchemaAndIndexes", finalHistory);
        await AssertAllReconciledSchemaPresentAsync(dbPath);
    }

    // ─── Scenario 5 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task RepeatedMigrationAndSeedDataReconciliation_IsIdempotentWithoutDuplicateObjectErrors()
    {
        var dbPath = CopyDisposableLegacyCloneToTemp();
        var credService = CreateIsolatedCredentialService();

        await using (var ctx1 = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await SeedData.InitializeAsync(ctx1, credService);
            await ctx1.Database.MigrateAsync();
        }

        // Bump file write timestamp so SqliteLegacySchemaEnsurer re-evaluates on next open
        File.SetLastWriteTimeUtc(dbPath, DateTime.UtcNow.AddSeconds(2));

        await using (var ctx2 = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await SeedData.InitializeAsync(ctx2, credService);
            await ctx2.Database.MigrateAsync();
            Assert.Empty(await ctx2.Database.GetPendingMigrationsAsync());
        }

        var history = await GetMigrationsHistoryAsync(dbPath);
        Assert.Single(history, m => m == "20261221000000_ReconcileRuntimeSchemaAndIndexes");
        await AssertAllReconciledSchemaPresentAsync(dbPath);
    }

    // ─── Scenario 6 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyUpgrade_PreservesExistingPaymentCollectionValuesAndDefaultsCollectionReductionToZero()
    {
        var dbPath = CopyDisposableLegacyCloneToTemp();

        // Insert a deterministic legacy PaymentCollection row with explicit values alongside the clone's existing rows
        await ExecuteRawSqlAsync(dbPath, @"
            INSERT INTO ""Shifts"" (""ShiftDate"", ""ShiftType"", ""IsLocked"", ""CreatedAt"", ""CardSettlementPosTotal"")
            VALUES ('2026-12-19', 'A', 0, '2026-12-19T06:00:00', 0.0);

            INSERT INTO ""DsmEntries"" (""ShiftId"", ""DsmName"", ""PumpId"", ""CreatedAt"", ""UpdatedAt"", ""GrossSales"", ""Mismatch"", ""TotalCollection"", ""TotalCreditors"", ""TotalInDirect"", ""IsReconciled"")
            VALUES (last_insert_rowid(), 'TestDSM_Scenario6', 1, '2026-12-19T06:00:00', '2026-12-19T06:00:00', '5000.0', '0.0', '5000.0', '0.0', '0.0', 0);

            INSERT INTO ""PaymentCollections"" (""DsmEntryId"", ""CashDeposit"", ""Others"", ""PhonePeMorning"", ""PhonePeNight"", ""PhonePeCardMorning"", ""PhonePeCardNight"", ""CreditCardMorning"", ""CreditCardDay"", ""CreditCardNight"", ""PetroCardMorning"", ""PetroCardDay"", ""PetroCardNight"", ""PhonePeDay"", ""PhonePeCardDay"")
            VALUES (last_insert_rowid(), 1250.5, 340.25, 890.75, 110.0, 200.0, 50.0, 400.0, 150.0, 75.0, 300.0, 120.0, 80.0, 220.0, 95.0);");

        var beforeRows = new List<(int PaymentId, int DsmEntryId, double CashDeposit, double Others, double PhonePeMorning, double PhonePeNight, double CreditCardMorning, double PetroCardMorning)>();
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT PaymentId, DsmEntryId, CashDeposit, Others, PhonePeMorning, PhonePeNight, CreditCardMorning, PetroCardMorning FROM PaymentCollections ORDER BY PaymentId;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                beforeRows.Add((
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetDouble(2),
                    reader.GetDouble(3),
                    reader.GetDouble(4),
                    reader.GetDouble(5),
                    reader.GetDouble(6),
                    reader.GetDouble(7)));
            }
        }

        Assert.True(beforeRows.Count > 1);

        await using (var context = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await SeedData.InitializeAsync(context, CreateIsolatedCredentialService());

            var afterRows = await context.PaymentCollections
                .AsNoTracking()
                .OrderBy(p => p.PaymentId)
                .ToListAsync();

            Assert.Equal(beforeRows.Count, afterRows.Count);
            for (int i = 0; i < beforeRows.Count; i++)
            {
                var before = beforeRows[i];
                var after = afterRows[i];
                Assert.Equal(before.PaymentId, after.PaymentId);
                Assert.Equal(before.DsmEntryId, after.DsmEntryId);
                Assert.Equal(before.CashDeposit, after.CashDeposit, precision: 4);
                Assert.Equal(before.Others, after.Others, precision: 4);
                Assert.Equal(before.PhonePeMorning, after.PhonePeMorning, precision: 4);
                Assert.Equal(before.PhonePeNight, after.PhonePeNight, precision: 4);
                Assert.Equal(before.CreditCardMorning, after.CreditCardMorning, precision: 4);
                Assert.Equal(before.PetroCardMorning, after.PetroCardMorning, precision: 4);
                Assert.Equal(0.0, after.CollectionReduction, precision: 4);
                Assert.Null(after.CollectionReductionRemark);
            }
        }
    }

    // ─── Scenario 7 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyUpgrade_PreservesExistingRecordsAcrossAllReconciledTables()
    {
        var dbPath = CopyDisposableLegacyCloneToTemp();

        // Seed representative rows in the tables that happen to have 0 rows in the legacy clone
        await ExecuteRawSqlAsync(dbPath, @"
            INSERT INTO ""DsmUsers"" (""EmployeeCode"", ""FullName"", ""MobileNumber"", ""AuthUserId"", ""IsActive"", ""CreatedAt"", ""Email"")
            VALUES ('EMP-901', 'Ramesh Test', '9998887776', 'auth-uuid-901', 1, '2026-09-01T10:00:00', 'ramesh@test.local');

            INSERT INTO ""AgsShiftImports"" (""ImportDate"", ""ShiftType"", ""ImportedAt"", ""PdfFileName"", ""ImportedBy"", ""IsActive"", ""TotalHsdLitres"", ""TotalMsILitres"", ""TotalMsIILitres"", ""HsdOpeningStock"", ""HsdClosingStock"", ""MsIOpeningStock"", ""MsIClosingStock"", ""MsIIOpeningStock"", ""MsIIClosingStock"")
            VALUES ('2026-09-01', 'A', '2026-09-01T14:00:00', 'ags_sep01.pdf', 'Manager', 1, 1000.0, 500.0, 250.0, 10000.0, 9000.0, 8000.0, 7500.0, 6000.0, 5750.0);

            INSERT INTO ""AgsTankStocks"" (""AgsShiftImportId"", ""TankNumber"", ""FuelType"", ""OpeningDipMM"", ""ClosingDipMM"", ""OpeningStockLitres"", ""ClosingStockLitres"", ""FuelDispensedLitres"", ""ReceiptLitres"")
            VALUES (last_insert_rowid(), 1, 'HSD', 1200.0, 1100.0, 10000.0, 9000.0, 1000.0, 0.0);

            INSERT INTO ""PumpExpenses"" (""ExpenseDate"", ""Rent"", ""Salary"", ""TripSheetLoss"", ""DsmShort"", ""BankingExpenses"", ""BpclPortalExpenses"", ""FuelAndTravel"", ""OilPurchase"", ""RepairsAndMaintenance"", ""ElectricityExpenses"", ""OfficeExpenses"", ""PrintingExpense"", ""OtherDescription"", ""OtherAmount"", ""Remarks"", ""CreatedAt"")
            VALUES ('2026-09-01', 1500.0, 2500.0, 0.0, 0.0, 100.0, 0.0, 200.0, 0.0, 350.0, 450.0, 120.0, 80.0, 'Filter service', 600.0, 'Pre-upgrade expense', '2026-09-01T18:00:00');");

        int syncLogCountBefore;
        int firstSyncLogId;
        string firstSyncLogTable;
        int settingsCountBefore;
        string stationNameBefore;
        double hsdRateBefore;
        int paymentCountBefore;
        int paymentItemCountBefore;
        double firstPaymentItemAmount;
        int collectionTypeCountBefore;
        List<string> collectionTypeCodesBefore = new();

        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();

            async Task<int> ScalarIntAsync(string sql)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt32(await cmd.ExecuteScalarAsync());
            }

            syncLogCountBefore = await ScalarIntAsync("SELECT COUNT(*) FROM SyncChangeLogs;");
            settingsCountBefore = await ScalarIntAsync("SELECT COUNT(*) FROM Settings;");
            paymentCountBefore = await ScalarIntAsync("SELECT COUNT(*) FROM PaymentCollections;");
            paymentItemCountBefore = await ScalarIntAsync("SELECT COUNT(*) FROM PaymentCollectionItems;");
            collectionTypeCountBefore = await ScalarIntAsync("SELECT COUNT(*) FROM CollectionTypes;");

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, TableName FROM SyncChangeLogs ORDER BY Id LIMIT 1;";
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                firstSyncLogId = r.GetInt32(0);
                firstSyncLogTable = r.GetString(1);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT PumpStationName, HsdRate FROM Settings ORDER BY SettingId LIMIT 1;";
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                stationNameBefore = r.GetString(0);
                hsdRateBefore = r.GetDouble(1);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Amount FROM PaymentCollectionItems ORDER BY Id LIMIT 1;";
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                firstPaymentItemAmount = r.GetDouble(0);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Code FROM CollectionTypes ORDER BY CollectionTypeId;";
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    collectionTypeCodesBefore.Add(r.GetString(0));
                }
            }
        }

        await using (var context = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await SeedData.InitializeAsync(context, CreateIsolatedCredentialService());

            Assert.True(await context.SyncChangeLogs.CountAsync() >= syncLogCountBefore);
            var preservedLog = await context.SyncChangeLogs.AsNoTracking().FirstOrDefaultAsync(l => l.Id == firstSyncLogId);
            Assert.NotNull(preservedLog);
            Assert.Equal(firstSyncLogTable, preservedLog!.TableName);

            var dsmUser = await context.DsmUsers.AsNoTracking().SingleOrDefaultAsync(u => u.EmployeeCode == "EMP-901");
            Assert.NotNull(dsmUser);
            Assert.Equal("Ramesh Test", dsmUser!.FullName);
            Assert.Equal("9998887776", dsmUser.MobileNumber);
            Assert.True(dsmUser.IsCloudAuthSynced);

            Assert.Equal(settingsCountBefore, await context.Settings.CountAsync());
            var setting = await context.Settings.AsNoTracking().OrderBy(s => s.SettingId).FirstAsync();
            Assert.Equal(stationNameBefore, setting.PumpStationName);
            Assert.Equal(hsdRateBefore, setting.HsdRate, precision: 4);

            Assert.Equal(paymentCountBefore, await context.PaymentCollections.CountAsync());

            Assert.Equal(paymentItemCountBefore, await context.PaymentCollectionItems.CountAsync());
            var firstItem = await context.PaymentCollectionItems.AsNoTracking().OrderBy(i => i.Id).FirstAsync();
            Assert.Equal(firstPaymentItemAmount, firstItem.Amount, precision: 4);

            Assert.True(await context.CollectionTypes.CountAsync() >= collectionTypeCountBefore);
            var codesAfter = await context.CollectionTypes.AsNoTracking().Select(c => c.Code).ToListAsync();
            foreach (var code in collectionTypeCodesBefore)
            {
                Assert.Contains(code, codesAfter);
            }

            var tankStock = await context.AgsTankStocks.AsNoTracking().SingleOrDefaultAsync(t => t.FuelType == "HSD" && t.TankNumber == 1);
            Assert.NotNull(tankStock);
            Assert.Equal(10000.0, tankStock!.OpeningStockLitres, precision: 4);
            Assert.Equal(9000.0, tankStock.ClosingStockLitres, precision: 4);
            Assert.False(tankStock.HasPhysicalDip);

            var pumpExpense = await context.PumpExpenses.AsNoTracking().SingleOrDefaultAsync(p => p.Remarks == "Pre-upgrade expense");
            Assert.NotNull(pumpExpense);
            Assert.Equal(1500.0, pumpExpense!.Rent, precision: 4);
            Assert.Equal(2500.0, pumpExpense.Salary, precision: 4);
            Assert.Equal(600.0, pumpExpense.OtherAmount, precision: 4);
            Assert.Equal("Filter service", pumpExpense.OtherDescription);
        }
    }

    // ─── Scenario 8 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyUpgrade_DropsUniquePumpExpensesIndexAndCreatesNonUniqueIndex()
    {
        var dbPath = CopyDisposableLegacyCloneToTemp();

        // Simulate legacy database that still has a UNIQUE IX_PumpExpenses_ExpenseDate index
        await ExecuteRawSqlAsync(dbPath, @"
            DROP INDEX IF EXISTS ""IX_PumpExpenses_ExpenseDate"";
            CREATE UNIQUE INDEX ""IX_PumpExpenses_ExpenseDate"" ON ""PumpExpenses"" (""ExpenseDate"");");

        var indexesBefore = await GetIndexesAsync(dbPath, "PumpExpenses");
        var uniqueBefore = Assert.Single(indexesBefore, i =>
            string.Equals(i.Name, "IX_PumpExpenses_ExpenseDate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, uniqueBefore.Unique);

        await using (var context = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await SeedData.InitializeAsync(context, CreateIsolatedCredentialService());
        }

        var indexesAfter = await GetIndexesAsync(dbPath, "PumpExpenses");
        var nonUniqueAfter = Assert.Single(indexesAfter, i =>
            string.Equals(i.Name, "IX_PumpExpenses_ExpenseDate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, nonUniqueAfter.Unique);
    }

    // ─── Scenario 9 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task PumpExpenseRepository_AllowsMultiplePumpExpensesOnSameExpenseDate()
    {
        var dbPath = CreateTempDbPath();
        var targetDate = new DateTime(2026, 12, 20);

        await using var context = new FuelProDbContext(CreateSqliteOptions(dbPath));
        await context.Database.EnsureCreatedAsync();

        var repository = new PumpExpenseRepository(context);

        var first = await repository.AddOrUpdateAsync(new PumpExpense
        {
            ExpenseDate = targetDate,
            Rent = 5000.0,
            OtherDescription = "Morning maintenance",
            OtherAmount = 250.0,
            Remarks = "First entry"
        });
        var second = await repository.AddOrUpdateAsync(new PumpExpense
        {
            ExpenseDate = targetDate,
            ElectricityExpenses = 1800.0,
            OtherDescription = "Evening generator fuel",
            OtherAmount = 420.0,
            Remarks = "Second entry"
        });

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.NotNull(first.Data);
        Assert.NotNull(second.Data);
        Assert.NotEqual(first.Data!.Id, second.Data!.Id);

        var rangeResult = await repository.GetByDateRangeAsync(targetDate, targetDate);
        Assert.True(rangeResult.Success, rangeResult.Error);
        Assert.Equal(2, rangeResult.Data!.Count);
        Assert.Contains(rangeResult.Data, e => e.Remarks == "First entry" && Math.Abs(e.Rent - 5000.0) < 0.001);
        Assert.Contains(rangeResult.Data, e => e.Remarks == "Second entry" && Math.Abs(e.ElectricityExpenses - 1800.0) < 0.001);
    }

    // ─── Scenario 10 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyUpgrade_PreservesExistingPumpExpenseRowsAfterIndexRecreation()
    {
        var dbPath = CopyDisposableLegacyCloneToTemp();

        await ExecuteRawSqlAsync(dbPath, @"
            DROP INDEX IF EXISTS ""IX_PumpExpenses_ExpenseDate"";
            CREATE UNIQUE INDEX ""IX_PumpExpenses_ExpenseDate"" ON ""PumpExpenses"" (""ExpenseDate"");

            INSERT INTO ""PumpExpenses"" (""ExpenseDate"", ""Rent"", ""Salary"", ""TripSheetLoss"", ""DsmShort"", ""BankingExpenses"", ""BpclPortalExpenses"", ""FuelAndTravel"", ""OilPurchase"", ""RepairsAndMaintenance"", ""ElectricityExpenses"", ""OfficeExpenses"", ""PrintingExpense"", ""OtherDescription"", ""OtherAmount"", ""Remarks"", ""CreatedAt"")
            VALUES ('2026-10-15', 12000.0, 45000.0, 125.5, 300.0, 50.0, 25.0, 750.0, 1200.0, 950.0, 3400.0, 410.0, 180.0, 'Pump nozzle hose replacement', 1650.75, 'October mid-month audit', '2026-10-15T19:30:00');");

        await using (var context = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await SeedData.InitializeAsync(context, CreateIsolatedCredentialService());

            var expense = await context.PumpExpenses.AsNoTracking().SingleAsync();
            Assert.Equal(new DateTime(2026, 10, 15), expense.ExpenseDate.Date);
            Assert.Equal(12000.0, expense.Rent, precision: 4);
            Assert.Equal(45000.0, expense.Salary, precision: 4);
            Assert.Equal(125.5, expense.TripSheetLoss, precision: 4);
            Assert.Equal(300.0, expense.DsmShort, precision: 4);
            Assert.Equal(1650.75, expense.OtherAmount, precision: 4);
            Assert.Equal("Pump nozzle hose replacement", expense.OtherDescription);
            Assert.Equal("October mid-month audit", expense.Remarks);
        }

        var indexes = await GetIndexesAsync(dbPath, "PumpExpenses");
        var idx = Assert.Single(indexes, i => string.Equals(i.Name, "IX_PumpExpenses_ExpenseDate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, idx.Unique);
    }

    // ─── Scenario 11 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   \t\r\n  ", "")]
    [InlineData("pump-ab12", "PUMP-AB12")]
    [InlineData("  PuMp-Ab12  ", "PUMP-AB12")]
    [InlineData("PUMP-AB12", "PUMP-AB12")]
    public void StationIdNormalizer_Normalize_HandlesNullEmptyWhitespaceAndMixedCase(string? input, string expected)
    {
        Assert.Equal(expected, StationIdNormalizer.Normalize(input));
    }

    // ─── Scenario 12 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, "", true)]
    [InlineData(null, "   ", true)]
    [InlineData("", "  \t ", true)]
    [InlineData("pump-abc", "PUMP-ABC", true)]
    [InlineData("  Pump-Abc ", "pump-abc", true)]
    [InlineData("PUMP-ABC", "PUMP-ABC", true)]
    [InlineData("pump-abc", "pump-abd", false)]
    [InlineData(null, "pump-abc", false)]
    public void StationIdNormalizer_AreEquivalent_HandlesCaseWhitespaceAndNullEmptyEquivalence(
        string? first,
        string? second,
        bool expected)
    {
        Assert.Equal(expected, StationIdNormalizer.AreEquivalent(first, second));
    }

    // ─── Scenario 13 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task SyncConfigService_GetSettingsAsync_GeneratesUppercaseStationIdWhenUnconfigured()
    {
        var dbPath = CreateTempDbPath();
        var identityDir = Path.Combine(_tempRootDir, "Identity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(identityDir);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath}"), ServiceLifetime.Transient);
        using var sp = services.BuildServiceProvider();

        await using (var initCtx = sp.GetRequiredService<FuelProDbContext>())
        {
            await initCtx.Database.EnsureCreatedAsync();
        }

        var identityProvider = new InstallationIdentityProvider(identityDir, () => new InstallationEnvironmentSnapshot(
            "TEST-MACHINE-01",
            "test-user",
            "TEST-HOST",
            identityDir,
            HasPriorLocalHistory: true));
        var syncConfig = new SyncConfigService(sp, identityProvider);

        var settings = await syncConfig.GetSettingsAsync();

        Assert.Matches(@"^PUMP-[0-9A-F]{12}$", settings.StationId);
        Assert.Equal(settings.StationId, settings.StationId.ToUpperInvariant());

        await using var verifyCtx = sp.GetRequiredService<FuelProDbContext>();
        var storedMeta = await verifyCtx.AppMeta.AsNoTracking().SingleAsync(m => m.Key == "Sync.StationId");
        Assert.Equal(settings.StationId, storedMeta.Value);
    }

    // ─── Scenario 14 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task SyncConfigService_GetSettingsAsync_PreservesExistingMixedOrLowercaseStationId()
    {
        const string legacyMixedStationId = "pump-LegacyMix99";
        var dbPath = CreateTempDbPath();
        var identityDir = Path.Combine(_tempRootDir, "Identity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(identityDir);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseSqlite($"Data Source={dbPath}"), ServiceLifetime.Transient);
        using var sp = services.BuildServiceProvider();

        await using (var initCtx = sp.GetRequiredService<FuelProDbContext>())
        {
            await initCtx.Database.EnsureCreatedAsync();
            initCtx.AppMeta.Add(new AppMeta { Key = "Sync.StationId", Value = legacyMixedStationId });
            await initCtx.SaveChangesAsync();
        }

        var identityProvider = new InstallationIdentityProvider(identityDir, () => new InstallationEnvironmentSnapshot(
            "TEST-MACHINE-02",
            "test-user",
            "TEST-HOST",
            identityDir,
            HasPriorLocalHistory: true));
        var syncConfig = new SyncConfigService(sp, identityProvider);

        var settings = await syncConfig.GetSettingsAsync();

        Assert.Equal(legacyMixedStationId, settings.StationId);

        await using var verifyCtx = sp.GetRequiredService<FuelProDbContext>();
        var storedMeta = await verifyCtx.AppMeta.AsNoTracking().SingleAsync(m => m.Key == "Sync.StationId");
        Assert.Equal(legacyMixedStationId, storedMeta.Value);
    }

    // ─── Scenario 15 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task MixedCaseStationId_SyncIdMappingsAndSyncChangeLogsRemainCompatible()
    {
        var dbPath = CreateTempDbPath();

        await using (var context = new FuelProDbContext(CreateSqliteOptions(dbPath)))
        {
            await context.Database.EnsureCreatedAsync();

            var mixedGuid = Guid.NewGuid().ToString();
            var upperGuid = Guid.NewGuid().ToString();

            context.SyncIdMappings.AddRange(
                new SyncIdMapping
                {
                    TableName = "Settings",
                    LocalId = 1,
                    RemoteGuid = mixedGuid,
                    StationId = "Pump-Mix01"
                },
                new SyncIdMapping
                {
                    TableName = "Settings",
                    LocalId = 2,
                    RemoteGuid = upperGuid,
                    StationId = "PUMP-OTHER02"
                });

            context.SyncChangeLogs.AddRange(
                new SyncChangeLog
                {
                    TableName = "Settings",
                    RecordId = 1,
                    Operation = "INSERT",
                    StationId = "pump-mix01",
                    MachineId = "M-1",
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = mixedGuid,
                    IsSynced = true
                },
                new SyncChangeLog
                {
                    TableName = "Shifts",
                    RecordId = 10,
                    Operation = "INSERT",
                    StationId = "Pump-Mix01",
                    MachineId = "M-1",
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = Guid.NewGuid().ToString(),
                    IsSynced = false
                });

            await context.SaveChangesAsync();

            var allMappings = await context.SyncIdMappings.AsNoTracking().ToListAsync();
            var allLogs = await context.SyncChangeLogs.AsNoTracking().ToListAsync();

            // Verify case-insensitive station-scoped mapping resolution
            var resolvedFromUpper = SyncEngine.SelectStationScopedMapping(
                allMappings, "Settings", 1, "PUMP-MIX01", allLogs);
            Assert.NotNull(resolvedFromUpper);
            Assert.Equal(mixedGuid, resolvedFromUpper!.RemoteGuid);

            // Verify preservation helper honors existing mixed-case mapping without creating duplicates
            var preserved = await SyncMappingPreservationHelper.RegisterOrPreserveDeterministicMappingAsync(
                context, "Settings", 1, Guid.NewGuid().ToString(), "PUMP-MIX01");
            Assert.Equal(mixedGuid, preserved);
            await context.SaveChangesAsync();
            Assert.Equal(2, await context.SyncIdMappings.CountAsync());

            // Verify SyncChangeLogs persisted mixed-case StationIds and remain queryable via StationIdNormalizer
            var matchingLogs = allLogs
                .Where(l => StationIdNormalizer.AreEquivalent(l.StationId, "PUMP-MIX01"))
                .ToList();
            Assert.Equal(2, matchingLogs.Count);

            // Verify deletion cleanup selector matches case-insensitively without touching other stations
            var removable = SyncEngine.SelectStationOwnedMappingsForRemoval(
                allMappings, "Settings", 1, mixedGuid, "PUMP-MIX01", allLogs);
            Assert.Single(removable);
            Assert.Equal(mixedGuid, removable[0].RemoteGuid);
        }
    }

    // ─── Scenario 16 ──────────────────────────────────────────────────────────────

    [Fact]
    public void DeterministicGuid_CreateCanonicalShiftGuid_MatchesHistoricalUuidV5Output()
    {
        var shiftGuid1 = DeterministicGuid.CreateCanonicalShiftGuid("pump-abc", new DateTime(2026, 12, 20), "A");
        var shiftGuid2 = DeterministicGuid.CreateCanonicalShiftGuid("mitali-01", new DateTime(2026, 9, 1), "B");

        Assert.Equal("8d514a1d-9304-5199-8466-b6cce389e513", shiftGuid1);
        Assert.Equal("a84bec98-6c09-5bac-8c21-38ef90df027c", shiftGuid2);
    }

    // ─── Scenario 17 ──────────────────────────────────────────────────────────────

    [Fact]
    public void DeterministicGuid_CreateCanonicalShiftGuid_ProducesIdenticalGuidForEquivalentStationIdCasing()
    {
        var shiftDate = new DateTime(2026, 12, 20);

        var lower = DeterministicGuid.CreateCanonicalShiftGuid("pump-abc", shiftDate, "A");
        var upper = DeterministicGuid.CreateCanonicalShiftGuid("PUMP-ABC", shiftDate, "A");
        var mixed = DeterministicGuid.CreateCanonicalShiftGuid("Pump-Abc", shiftDate, "A");
        var paddedAlias = DeterministicGuid.CreateCanonicalShiftGuid("  Pump-Abc  ", shiftDate, "Shift A");

        Assert.Equal(lower, upper);
        Assert.Equal(lower, mixed);
        Assert.Equal(lower, paddedAlias);
        Assert.Equal("8d514a1d-9304-5199-8466-b6cce389e513", lower);
    }
}
