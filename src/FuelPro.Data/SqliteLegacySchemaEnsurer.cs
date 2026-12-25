using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;

namespace FuelPro.Data;

/// <summary>
/// Idempotently ensures additive local SQLite schema columns and local-only tables exist when
/// opening pre-existing client/test database files directly without going through App startup.
/// </summary>
internal static class SqliteLegacySchemaEnsurer
{
    private static readonly ConcurrentDictionary<string, DateTime> UpgradedFiles = new(StringComparer.OrdinalIgnoreCase);

    public static void EnsureUpgradedIfExistingFile(DbConnection connection)
    {
        if (connection == null) return;
        var dataSource = connection.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(dataSource))
        {
            return;
        }

        DateTime lastWriteUtc;
        try
        {
            lastWriteUtc = File.GetLastWriteTimeUtc(dataSource);
        }
        catch
        {
            return;
        }

        if (UpgradedFiles.TryGetValue(dataSource, out var checkedAt) && checkedAt == lastWriteUtc)
        {
            return;
        }

        var wasOpen = connection.State == System.Data.ConnectionState.Open;
        if (!wasOpen)
        {
            connection.Open();
        }

        try
        {
            var syncLogsCols = GetTableColumns(connection, "SyncChangeLogs");
            if (syncLogsCols.Count == 0)
            {
                // Fresh DB before EnsureCreated() — EF Core creates the full current schema.
                return;
            }

            if (!syncLogsCols.Contains("SyncGuid"))
                ExecuteNonQuery(connection, "ALTER TABLE SyncChangeLogs ADD COLUMN SyncGuid TEXT NULL;");
            if (!syncLogsCols.Contains("RecordGuid"))
                ExecuteNonQuery(connection, "ALTER TABLE SyncChangeLogs ADD COLUMN RecordGuid TEXT NULL;");
            if (!syncLogsCols.Contains("NeedsReview"))
                ExecuteNonQuery(connection, "ALTER TABLE SyncChangeLogs ADD COLUMN NeedsReview INTEGER NOT NULL DEFAULT 0;");
            if (!syncLogsCols.Contains("ReviewReason"))
                ExecuteNonQuery(connection, "ALTER TABLE SyncChangeLogs ADD COLUMN ReviewReason TEXT NULL;");

            var dsmEntryCols = GetTableColumns(connection, "DsmEntries");
            if (dsmEntryCols.Count > 0)
            {
                if (!dsmEntryCols.Contains("OilSale"))
                    ExecuteNonQuery(connection, "ALTER TABLE DsmEntries ADD COLUMN OilSale TEXT NOT NULL DEFAULT '0';");
                if (!dsmEntryCols.Contains("DefSale"))
                    ExecuteNonQuery(connection, "ALTER TABLE DsmEntries ADD COLUMN DefSale TEXT NOT NULL DEFAULT '0';");
            }

            var dsmUserCols = GetTableColumns(connection, "DsmUsers");
            if (dsmUserCols.Count > 0)
            {
                if (!dsmUserCols.Contains("LocalPasswordHash"))
                    ExecuteNonQuery(connection, "ALTER TABLE DsmUsers ADD COLUMN LocalPasswordHash TEXT NULL;");
                if (!dsmUserCols.Contains("PendingSyncPasswordProtected"))
                    ExecuteNonQuery(connection, "ALTER TABLE DsmUsers ADD COLUMN PendingSyncPasswordProtected TEXT NULL;");
                if (!dsmUserCols.Contains("IsCloudAuthSynced"))
                    ExecuteNonQuery(connection, "ALTER TABLE DsmUsers ADD COLUMN IsCloudAuthSynced INTEGER NOT NULL DEFAULT 1;");
            }

            var paymentCollectionCols = GetTableColumns(connection, "PaymentCollections");
            if (paymentCollectionCols.Count > 0)
            {
                if (!paymentCollectionCols.Contains("CollectionReduction"))
                    ExecuteNonQuery(connection, "ALTER TABLE PaymentCollections ADD COLUMN CollectionReduction REAL NOT NULL DEFAULT 0.0;");
                if (!paymentCollectionCols.Contains("CollectionReductionRemark"))
                    ExecuteNonQuery(connection, "ALTER TABLE PaymentCollections ADD COLUMN CollectionReductionRemark TEXT NULL;");
            }

            ExecuteNonQuery(connection, @"
                CREATE TABLE IF NOT EXISTS SyncTombstones (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    StationId TEXT NOT NULL DEFAULT '',
                    TableName TEXT NOT NULL,
                    RecordGuid TEXT NOT NULL,
                    LocalRecordId INTEGER NOT NULL DEFAULT 0,
                    SourceMachineId TEXT NOT NULL DEFAULT '',
                    DeletedAtUtc TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_SyncTombstones_Station_Table_Guid ON SyncTombstones (StationId, TableName, RecordGuid);
                CREATE INDEX IF NOT EXISTS IX_SyncTombstones_Table_Guid ON SyncTombstones (TableName, RecordGuid);");

            UpgradedFiles[dataSource] = File.GetLastWriteTimeUtc(dataSource);
        }
        catch
        {
            // Never crash DbContext construction on schema probing
        }
        finally
        {
            if (!wasOpen && connection.State == System.Data.ConnectionState.Open)
            {
                connection.Close();
            }
        }
    }

    private static HashSet<string> GetTableColumns(DbConnection conn, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{tableName}');";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader["name"]?.ToString();
            if (!string.IsNullOrWhiteSpace(name))
                cols.Add(name);
        }
        return cols;
    }

    private static void ExecuteNonQuery(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
