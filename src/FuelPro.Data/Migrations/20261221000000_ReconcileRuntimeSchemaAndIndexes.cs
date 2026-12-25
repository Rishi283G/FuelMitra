using FuelPro.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FuelPro.Data.Migrations
{
    /// <summary>
    /// Guarded additive migration reconciling runtime schema additions and PumpExpenses non-unique indexing
    /// across fresh, partially reconciled, and legacy SQLite databases without modifying historical migrations.
    /// </summary>
    public partial class ReconcileRuntimeSchemaAndIndexes : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 1. SyncTombstones (guard table & indexes natively with IF NOT EXISTS)
            migrationBuilder.Sql(@"
CREATE TABLE IF NOT EXISTS ""SyncTombstones"" (
    ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_SyncTombstones"" PRIMARY KEY AUTOINCREMENT,
    ""StationId"" TEXT NOT NULL DEFAULT '',
    ""TableName"" TEXT NOT NULL,
    ""RecordGuid"" TEXT NOT NULL,
    ""LocalRecordId"" INTEGER NOT NULL DEFAULT 0,
    ""SourceMachineId"" TEXT NOT NULL DEFAULT '',
    ""DeletedAtUtc"" TEXT NOT NULL
);");
            migrationBuilder.Sql(@"
CREATE UNIQUE INDEX IF NOT EXISTS ""IX_SyncTombstones_StationId_TableName_RecordGuid""
    ON ""SyncTombstones"" (""StationId"", ""TableName"", ""RecordGuid"");");
            migrationBuilder.Sql(@"
CREATE INDEX IF NOT EXISTS ""IX_SyncTombstones_TableName_RecordGuid""
    ON ""SyncTombstones"" (""TableName"", ""RecordGuid"");");

            // 2. SyncChangeLogs
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:SyncChangeLogs:NeedsReview
ALTER TABLE ""SyncChangeLogs"" ADD COLUMN ""NeedsReview"" INTEGER NOT NULL DEFAULT 0;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:SyncChangeLogs:ReviewReason
ALTER TABLE ""SyncChangeLogs"" ADD COLUMN ""ReviewReason"" TEXT NULL;");

            // 3. DsmUsers
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:DsmUsers:LocalPasswordHash
ALTER TABLE ""DsmUsers"" ADD COLUMN ""LocalPasswordHash"" TEXT NULL;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:DsmUsers:PendingSyncPasswordProtected
ALTER TABLE ""DsmUsers"" ADD COLUMN ""PendingSyncPasswordProtected"" TEXT NULL;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:DsmUsers:IsCloudAuthSynced
ALTER TABLE ""DsmUsers"" ADD COLUMN ""IsCloudAuthSynced"" INTEGER NOT NULL DEFAULT 1;");

            // 4. Settings
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:Settings:StationSubtitle
ALTER TABLE ""Settings"" ADD COLUMN ""StationSubtitle"" TEXT NULL;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:Settings:StationAddress
ALTER TABLE ""Settings"" ADD COLUMN ""StationAddress"" TEXT NULL;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:Settings:StationContact
ALTER TABLE ""Settings"" ADD COLUMN ""StationContact"" TEXT NULL;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:Settings:OilCompany
ALTER TABLE ""Settings"" ADD COLUMN ""OilCompany"" TEXT NULL;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:Settings:CustomLogoPath
ALTER TABLE ""Settings"" ADD COLUMN ""CustomLogoPath"" TEXT NULL;");

            // 5. PaymentCollections
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:PaymentCollections:CollectionReduction
ALTER TABLE ""PaymentCollections"" ADD COLUMN ""CollectionReduction"" REAL NOT NULL DEFAULT 0.0;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:PaymentCollections:CollectionReductionRemark
ALTER TABLE ""PaymentCollections"" ADD COLUMN ""CollectionReductionRemark"" TEXT NULL;");

            // 6. PaymentCollectionItems
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:PaymentCollectionItems:Otp
ALTER TABLE ""PaymentCollectionItems"" ADD COLUMN ""Otp"" TEXT NULL;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:PaymentCollectionItems:TransactionId
ALTER TABLE ""PaymentCollectionItems"" ADD COLUMN ""TransactionId"" TEXT NULL;");

            // 7. CollectionTypes
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:CollectionTypes:EnableMorning
ALTER TABLE ""CollectionTypes"" ADD COLUMN ""EnableMorning"" INTEGER NOT NULL DEFAULT 1;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:CollectionTypes:EnableDay
ALTER TABLE ""CollectionTypes"" ADD COLUMN ""EnableDay"" INTEGER NOT NULL DEFAULT 1;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:CollectionTypes:EnableNight
ALTER TABLE ""CollectionTypes"" ADD COLUMN ""EnableNight"" INTEGER NOT NULL DEFAULT 1;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:CollectionTypes:HasOtp
ALTER TABLE ""CollectionTypes"" ADD COLUMN ""HasOtp"" INTEGER NULL;");

            // 8. AgsTankStocks
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:AgsTankStocks:HasPhysicalDip
ALTER TABLE ""AgsTankStocks"" ADD COLUMN ""HasPhysicalDip"" INTEGER NOT NULL DEFAULT 0;");
            migrationBuilder.Sql(@"-- FUELPRO_IF_COLUMN_MISSING:AgsTankStocks:DipSource
ALTER TABLE ""AgsTankStocks"" ADD COLUMN ""DipSource"" TEXT NULL;");

            // 9. PumpExpenses non-unique ExpenseDate index
            migrationBuilder.Sql(@"-- FUELPRO_IF_INDEX_UNIQUE:PumpExpenses:IX_PumpExpenses_ExpenseDate
DROP INDEX IF EXISTS ""IX_PumpExpenses_ExpenseDate"";");
            migrationBuilder.Sql(@"
CREATE INDEX IF NOT EXISTS ""IX_PumpExpenses_ExpenseDate"" ON ""PumpExpenses"" (""ExpenseDate"");");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Intentional, irreversible schema relaxation:
            // Do NOT restore a UNIQUE index on PumpExpenses.ExpenseDate because existing client databases
            // may legitimately contain multiple expense entries for the same ExpenseDate, and restoring
            // uniqueness would fail or risk deleting/consolidating production accounting records.
            //
            // Similarly, additive runtime columns/tables reconciled by Up() are retained on rollback to
            // preserve existing client data across older installations.
        }
    }
}
