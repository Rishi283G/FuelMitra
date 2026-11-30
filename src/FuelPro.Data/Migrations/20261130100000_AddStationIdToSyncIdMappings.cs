using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FuelPro.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStationIdToSyncIdMappings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "StationId",
                table: "SyncIdMappings",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SyncIdMappings_TableName_LocalId_StationId",
                table: "SyncIdMappings",
                columns: new[] { "TableName", "LocalId", "StationId" });

            // Safely backfill StationId for legacy Settings mappings only when exactly one
            // synced station has confirmed lineage for that Settings LocalId.
            migrationBuilder.Sql(@"
                UPDATE ""SyncIdMappings""
                SET ""StationId"" = (
                    SELECT l.""StationId""
                    FROM ""SyncChangeLogs"" l
                    WHERE l.""TableName"" = 'Settings'
                      AND l.""RecordId"" = ""SyncIdMappings"".""LocalId""
                      AND l.""IsSynced"" = 1
                      AND l.""StationId"" IS NOT NULL
                      AND TRIM(l.""StationId"") <> ''
                    GROUP BY l.""StationId""
                    ORDER BY MAX(l.""Id"") DESC
                    LIMIT 1
                )
                WHERE ""TableName"" = 'Settings'
                  AND (""StationId"" IS NULL OR TRIM(""StationId"") = '')
                  AND (
                      SELECT COUNT(DISTINCT l2.""StationId"")
                      FROM ""SyncChangeLogs"" l2
                      WHERE l2.""TableName"" = 'Settings'
                        AND l2.""RecordId"" = ""SyncIdMappings"".""LocalId""
                        AND l2.""IsSynced"" = 1
                        AND l2.""StationId"" IS NOT NULL
                        AND TRIM(l2.""StationId"") <> ''
                  ) = 1;
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SyncIdMappings_TableName_LocalId_StationId",
                table: "SyncIdMappings");

            migrationBuilder.DropColumn(
                name: "StationId",
                table: "SyncIdMappings");
        }
    }
}
