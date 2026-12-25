using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Storage;

namespace FuelPro.Data;

#pragma warning disable EF1001
/// <summary>
/// Wraps EF Core's <see cref="MigrationCommandExecutor"/> to evaluate explicit SQLite existence guards
/// emitted by guarded reconciliation migrations before executing DDL statements.
/// </summary>
internal sealed class GuardedSqliteMigrationCommandExecutor : MigrationCommandExecutor
{
    private const string ColumnMissingPrefix = "-- FUELPRO_IF_COLUMN_MISSING:";
    private const string IndexUniquePrefix = "-- FUELPRO_IF_INDEX_UNIQUE:";

    public GuardedSqliteMigrationCommandExecutor()
        : base()
    {
    }

    public override void ExecuteNonQuery(
        IEnumerable<MigrationCommand> migrationCommands,
        IRelationalConnection connection)
    {
        var commands = migrationCommands.ToList();
        if (!commands.Any(RequiresGuardEvaluation))
        {
            base.ExecuteNonQuery(commands, connection);
            return;
        }

        var filtered = FilterCommands(commands, connection);
        if (filtered.Count > 0)
        {
            base.ExecuteNonQuery(filtered, connection);
        }
    }

    public override async Task ExecuteNonQueryAsync(
        IEnumerable<MigrationCommand> migrationCommands,
        IRelationalConnection connection,
        CancellationToken cancellationToken = default)
    {
        var commands = migrationCommands.ToList();
        if (!commands.Any(RequiresGuardEvaluation))
        {
            await base.ExecuteNonQueryAsync(commands, connection, cancellationToken).ConfigureAwait(false);
            return;
        }

        var filtered = await FilterCommandsAsync(commands, connection, cancellationToken).ConfigureAwait(false);
        if (filtered.Count > 0)
        {
            await base.ExecuteNonQueryAsync(filtered, connection, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool RequiresGuardEvaluation(MigrationCommand command)
    {
        var text = command.CommandText;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.TrimStart();
        return trimmed.StartsWith(ColumnMissingPrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(IndexUniquePrefix, StringComparison.Ordinal);
    }

    private static List<MigrationCommand> FilterCommands(
        IReadOnlyList<MigrationCommand> commands,
        IRelationalConnection connection)
    {
        var openedHere = connection.DbConnection.State != ConnectionState.Open;
        if (openedHere)
        {
            connection.Open();
        }

        try
        {
            var result = new List<MigrationCommand>(commands.Count);
            foreach (var command in commands)
            {
                if (ShouldExecute(command, connection.DbConnection, connection.CurrentTransaction?.GetDbTransaction()))
                {
                    result.Add(command);
                }
            }
            return result;
        }
        finally
        {
            if (openedHere)
            {
                connection.Close();
            }
        }
    }

    private static async Task<List<MigrationCommand>> FilterCommandsAsync(
        IReadOnlyList<MigrationCommand> commands,
        IRelationalConnection connection,
        CancellationToken cancellationToken)
    {
        var openedHere = connection.DbConnection.State != ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var result = new List<MigrationCommand>(commands.Count);
            foreach (var command in commands)
            {
                if (ShouldExecute(command, connection.DbConnection, connection.CurrentTransaction?.GetDbTransaction()))
                {
                    result.Add(command);
                }
            }
            return result;
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool ShouldExecute(MigrationCommand command, DbConnection dbConnection, DbTransaction? transaction)
    {
        var firstLineEnd = command.CommandText.IndexOf('\n');
        var header = (firstLineEnd >= 0 ? command.CommandText[..firstLineEnd] : command.CommandText).Trim();

        if (header.StartsWith(ColumnMissingPrefix, StringComparison.Ordinal))
        {
            var spec = header[ColumnMissingPrefix.Length..].Split(':', StringSplitOptions.TrimEntries);
            if (spec.Length == 2)
            {
                return TableExists(dbConnection, transaction, spec[0])
                    && !ColumnExists(dbConnection, transaction, spec[0], spec[1]);
            }
        }
        else if (header.StartsWith(IndexUniquePrefix, StringComparison.Ordinal))
        {
            var spec = header[IndexUniquePrefix.Length..].Split(':', StringSplitOptions.TrimEntries);
            if (spec.Length == 2)
            {
                return IsIndexUnique(dbConnection, transaction, spec[0], spec[1]);
            }
        }

        return true;
    }

    private static bool TableExists(DbConnection connection, DbTransaction? transaction, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name = @name;";
        var p = cmd.CreateParameter();
        p.ParameterName = "@name";
        p.Value = tableName;
        cmd.Parameters.Add(p);
        return cmd.ExecuteScalar() != null;
    }

    private static bool ColumnExists(DbConnection connection, DbTransaction? transaction, string tableName, string columnName)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader["name"]?.ToString(), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsIndexUnique(DbConnection connection, DbTransaction? transaction, string tableName, string indexName)
    {
        if (!TableExists(connection, transaction, tableName)) return false;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"PRAGMA index_list(\"{tableName}\");";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader["name"]?.ToString(), indexName, StringComparison.OrdinalIgnoreCase))
            {
                return Convert.ToInt32(reader["unique"]) != 0;
            }
        }
        return false;
    }
}
#pragma warning restore EF1001
