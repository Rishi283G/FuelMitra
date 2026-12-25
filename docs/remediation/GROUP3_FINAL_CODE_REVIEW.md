# Group 3 — Final Independent Code Review (Read-Only)

**Repository:** `D:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Review Scope:** Group 3 Implementation (`Database Schema Reconciliation`, `PumpExpenses` Non-Unique Index, `StationIdNormalizer`, `SyncConfigService` Generation Normalization, and `Group3DatabaseAndStationIdTests`)  
**Review Mode:** Read-only inspection (no code modified, no Group 4 work started, no production/client DBs touched)  
**Date:** 2026-12-21  

---

## Recommendation: **A. ACCEPT GROUP 3**

All required Group 3 objectives, safety boundaries, schema guards, `PumpExpenses` index relaxation, `StationId` generation normalization, deterministic `Shift` GUID preservation, and 17 test scenarios (29 test cases) are accurately implemented and verified. Zero `CRITICAL` or `HIGH` defects were found. Four minor items (`1 MEDIUM` pre-existing operational behavior retained from before Group 3, and `3 LOW` hardening/documentation observations) are recorded below for awareness and optional future cleanup.

---

## 1. Detailed Findings Register

### [MEDIUM-01] `SyncConfigService.SaveSettingsAsync` normalizes persisted `StationId` to uppercase on ordinary settings saves *(Pre-existing behavior retained, not introduced by Group 3)*

- **Files & Lines:**
  - `src/FuelPro.Sync/SyncConfigService.cs:618-629` (`SaveSettingsAsync`)
  - `src/FuelPro.Sync/SyncConfigService.cs:545` (`ApplyAdminSyncSettings`)
  - `src/FuelPro.Sync/SyncConfigService.cs:572` (`ApplyDeveloperCloudSettings`)
  - Contrast with `src/FuelPro.Sync/SyncConfigService.cs:268, 306` (`GetSettingsAsync`) and `src/FuelPro.Sync/SyncConfigService.cs:503` (`CompleteAutoRegistrationAsync`)
- **Evidence:**
  - During ordinary loading (`GetSettingsAsync`), existing configured `Sync.StationId` values in `AppMeta` are preserved verbatim (line 268), and only missing/empty values trigger auto-generation with `StationIdNormalizer.Normalize("pump-" + ...)` (line 306).
  - During `CompleteAutoRegistrationAsync` (line 503), `StationIdNormalizer.Normalize(...)` is applied only to a local variable passed to `ProtectStationPortableSecret` (and `WindowsDpapiProtection.DeriveStationPortableKey` at `WindowsDpapiProtection.cs:159` already performs `.Trim().ToUpperInvariant()`), so `AppMeta["Sync.StationId"]` is not rewritten.
  - However, in `SaveSettingsAsync` (line 618), `settings.StationId` is overwritten with `StationIdNormalizer.Normalize(settings.StationId)` and saved back to `AppMeta["Sync.StationId"]` (line 629). `ApplyAdminSyncSettings` (line 545) and `ApplyDeveloperCloudSettings` (line 572) likewise normalize `StationId` to uppercase.
  - Inspection of the pre-Group-3 baseline confirms all three methods previously called `(stationId ?? string.Empty).Trim().ToUpperInvariant()`, so Group 3 preserved pre-existing behavior rather than introducing a new mutation.
- **Impact:**
  - If an existing legacy station genuinely uses mixed-case `station_id` values in remote PostgreSQL operational tables (where PostgREST `station_id=eq.` filters are case-sensitive), opening Sync Settings in the UI and saving an unrelated flag (e.g., `SyncEnabled`) will convert `AppMeta["Sync.StationId"]` to uppercase, potentially causing empty PostgREST pulls/pushes for that legacy client. Note that `Group3DatabaseAndStationIdTests` Scenario 14 validates `GetSettingsAsync()` preservation, not `SaveSettingsAsync()`.
- **Recommended Action:**
  - Accept Group 3 as-is (no regression introduced), and optionally confirm during future Portal/Sync Phases 4–5 whether any live client station still stores mixed-case operational `station_id` rows in Supabase before touching `SaveSettingsAsync`.

---

### [LOW-01] `GuardedSqliteMigrationCommandExecutor.ShouldExecute` parses only line 0 without leading-whitespace trimming or per-statement splitting

- **Files & Lines:**
  - `src/FuelPro.Data/GuardedSqliteMigrationCommandExecutor.cs:62-69` (`RequiresGuardEvaluation`)
  - `src/FuelPro.Data/GuardedSqliteMigrationCommandExecutor.cs:135-160` (`ShouldExecute`)
- **Evidence:**
  - `RequiresGuardEvaluation` checks `command.CommandText.TrimStart().StartsWith(...)` (line 66), whereas `ShouldExecute` slices to `command.CommandText.IndexOf('\n')` (line 137) without first calling `TrimStart()`. If a future migration string began with a leading newline (`@"\n-- FUELPRO_IF_COLUMN_MISSING:..."`), `RequiresGuardEvaluation` would return `true`, `ShouldExecute` would extract `""` as `header`, and the guard would silently fall through to `return true`.
  - Additionally, `ShouldExecute` evaluates only one guard header per `MigrationCommand`; a single `migrationBuilder.Sql(...)` batch containing multiple guarded `ALTER TABLE` statements would evaluate only the first line.
  - In `src/FuelPro.Data/Migrations/20261221000000_ReconcileRuntimeSchemaAndIndexes.cs:35-94`, every guarded statement starts at index 0 with exactly one statement per `migrationBuilder.Sql(...)` call, so all Group 3 guards evaluate accurately.
- **Impact:** Zero impact on `20261221000000_ReconcileRuntimeSchemaAndIndexes` or any historical migration (`202604*`–`20261220*`). Latent hazard only if a future developer writes a guarded `migrationBuilder.Sql(...)` with leading blank lines or batched statements.
- **Recommended Action:** In a future maintenance pass, normalize with `command.CommandText.TrimStart()` inside `ShouldExecute` and throw/reject unrecognized or multi-statement guarded batches.

---

### [LOW-02] `GuardedSqliteMigrationCommandExecutor` interpolates `tableName` into `PRAGMA` calls and relies on internal `MigrationCommandExecutor`

- **Files & Lines:**
  - `src/FuelPro.Data/GuardedSqliteMigrationCommandExecutor.cs:13-25` (`#pragma warning disable EF1001`, subclassing `MigrationCommandExecutor`)
  - `src/FuelPro.Data/GuardedSqliteMigrationCommandExecutor.cs:176, 192` (`PRAGMA table_info("{tableName}")` / `PRAGMA index_list("{tableName}")`)
  - `src/FuelPro.Data/Migrations/20261221000000_ReconcileRuntimeSchemaAndIndexes.cs:19-94` (offline SQL script compatibility)
- **Evidence:**
  - `TableExists` uses parameterized `@name` against `sqlite_master` (`GuardedSqliteMigrationCommandExecutor.cs:166-171`), while `ColumnExists` and `IsIndexUnique` interpolate `tableName` directly into `PRAGMA` strings. All `tableName` arguments come from compile-time constants in `ReconcileRuntimeSchemaAndIndexes.cs`, so there is no untrusted input vector.
  - `GuardedSqliteMigrationCommandExecutor` subclasses EF Core's internal `Microsoft.EntityFrameworkCore.Migrations.Internal.MigrationCommandExecutor` (`#pragma warning disable EF1001`), coupling it to EF Core 8's internal constructor/virtual methods on future EF Core major upgrades.
  - Offline SQL scripts emitted via `dotnet ef migrations script` bypass `IMigrationCommandExecutor` and would run the `ALTER TABLE` statements unguarded if executed raw via `sqlite3`.
- **Impact:** Low/negligible under current `.NET 8` / EF Core `8.0.11` runtime (`MigrateAsync()` and `SeedData.InitializeAsync()`).
- **Recommended Action:** Document EF Core 8 dependency and consider `SELECT 1 FROM pragma_table_info(@t) WHERE lower(name) = lower(@c)` in future refactors; avoid running raw `dotnet ef migrations script` output against unguarded existing SQLite DBs.

---

### [LOW-03] Redundant `SyncTombstones` index names between runtime schema guards and EF migration

- **Files & Lines:**
  - `src/FuelPro.Data/SqliteLegacySchemaEnsurer.cs:101-102` (`IX_SyncTombstones_Station_Table_Guid`, `IX_SyncTombstones_Table_Guid`)
  - `src/FuelPro.UI/App.xaml.cs:665-666` (`IX_SyncTombstones_Station_Table_Guid`, `IX_SyncTombstones_Table_Guid`)
  - `src/FuelPro.Data/Migrations/20261221000000_ReconcileRuntimeSchemaAndIndexes.cs:27-32` (`IX_SyncTombstones_StationId_TableName_RecordGuid`, `IX_SyncTombstones_TableName_RecordGuid`)
  - `src/FuelPro.Data/Migrations/FuelProDbContextModelSnapshot.cs:2627-2630`
- **Evidence:**
  - Legacy DBs initialized/repaired by `SqliteLegacySchemaEnsurer` or `App.xaml.cs` carry `IX_SyncTombstones_Station_Table_Guid` and `IX_SyncTombstones_Table_Guid`, whereas `ReconcileRuntimeSchemaAndIndexes` adds EF Core's canonical `IX_SyncTombstones_StationId_TableName_RecordGuid` (unique) and `IX_SyncTombstones_TableName_RecordGuid`.
- **Impact:** Because the legacy unique index already prevents duplicate `(StationId, TableName, RecordGuid)` rows, creating the EF-named indexes succeeds cleanly and preserves all records; legacy upgraded DBs simply retain two equivalent index pairs on `SyncTombstones` (a small local tombstone log). `SeedData.IsReconcileRuntimeSchemaAndIndexesPresent` (`SeedData.cs:1291-1324`) checks table/column presence on `SyncTombstones` rather than exact index name, so partial/legacy detection remains accurate.
- **Recommended Action:** No immediate change required; optionally drop the legacy index names or standardize in a future cleanup if desired.

---

## 2. Verification Checklist by Review Area

### Area 1 — `GuardedSqliteMigrationCommandExecutor` & `FuelProDbContext` Integration
- **SQLite Provider Scoping:** `FuelProDbContext.OnConfiguring` (`src/FuelPro.Data/FuelProDbContext.cs:866-873`) registers `GuardedSqliteMigrationCommandExecutor` **only** when `optionsBuilder.Options.Extensions` contains an extension whose type name contains `"Sqlite"`. In-memory (`UseInMemoryDatabase`) and non-SQLite providers remain completely unaffected.
- **Transaction & Connection Lifecycle:** In `FilterCommands` / `FilterCommandsAsync` (`GuardedSqliteMigrationCommandExecutor.cs:71-133`), `connection.Open()` / `Close()` is ref-counted only when closed, and `connection.CurrentTransaction?.GetDbTransaction()` is propagated onto all `PRAGMA` and `sqlite_master` probe commands. In `MigrateAsync()`, `filtered` retains `__EFMigrationsHistory` inserts plus non-skipped DDL statements and passes them cleanly to `base.ExecuteNonQuery` / `base.ExecuteNonQueryAsync`.
- **Isolation from Historical Migrations:** `RequiresGuardEvaluation` (`:62-69`) inspects only the exact `-- FUELPRO_IF_COLUMN_MISSING:` and `-- FUELPRO_IF_INDEX_UNIQUE:` markers. Zero historical migrations contain these markers, so all earlier migrations pass directly to EF Core's base executor unmodified.

### Area 2 — `StationId` Preservation (`SyncConfigService`)
| Entry / Config Path | Code Location | Behavior on Existing Configured `StationId` | Behavior on Missing / New `StationId` |
|---|---|---|---|
| Ordinary Load (`GetSettingsAsync`) | `SyncConfigService.cs:240, 268, 303-311` | **Preserved verbatim** (including mixed/lowercase legacy strings) | Generates uppercase `PUMP-<12 HEX>` via `StationIdNormalizer.Normalize(...)` |
| Ordinary Save (`SaveSettingsAsync`) | `SyncConfigService.cs:618, 629` | Normalizes via `StationIdNormalizer.Normalize(...)` *(pre-existing behavior)* | Normalizes via `StationIdNormalizer.Normalize(...)` |
| Auto-Registration (`CompleteAutoRegistrationAsync`) | `SyncConfigService.cs:503-513` | Normalizes local copy only for portable AES-GCM key derivation; DB `Sync.StationId` unchanged | Guarded by `!string.IsNullOrWhiteSpace(stationId)` |
| Admin Config (`ApplyAdminSyncSettings`) | `SyncConfigService.cs:545` | Normalizes explicitly supplied input via `StationIdNormalizer.Normalize(...)` *(pre-existing behavior)* | Same |
| Developer Config (`ApplyDeveloperCloudSettings`) | `SyncConfigService.cs:572` | Normalizes explicitly supplied input via `StationIdNormalizer.Normalize(...)` *(pre-existing behavior)* | Same |

### Area 3 — Migration, Designer, Snapshot & `SeedData` Correctness
- **Entity Parity Verified Against C# Models (`FuelPro.Core.Models`):**
  - `SyncTombstone.cs` (`Id`, `StationId` max 100 default `""`, `TableName` req max 100, `RecordGuid` req max 100, `LocalRecordId`, `SourceMachineId` max 100 default `""`, `DeletedAtUtc`) matches migration SQL (`ReconcileRuntimeSchemaAndIndexes.cs:19-33`) and `FuelProDbContextModelSnapshot.cs:2593-2633`.
  - `SyncChangeLog.cs`: `NeedsReview` (`INTEGER NOT NULL DEFAULT 0`), `ReviewReason` (`TEXT NULL`, max 500) match.
  - `DsmUser.cs` + `FuelProDbContext.cs:373`: `LocalPasswordHash` (`TEXT NULL`, max 255), `PendingSyncPasswordProtected` (`TEXT NULL`), `IsCloudAuthSynced` (`INTEGER NOT NULL DEFAULT 1` / `.HasDefaultValue(true)`) match.
  - `Setting.cs`: `StationSubtitle`, `StationAddress`, `StationContact`, `OilCompany`, `CustomLogoPath` (`TEXT NULL`) match.
  - `PaymentCollection.cs`: `CollectionReduction` (`REAL NOT NULL DEFAULT 0.0`), `CollectionReductionRemark` (`TEXT NULL`, max 255) match; legacy schema guards also added in both `SqliteLegacySchemaEnsurer.cs:82-90` and `SeedData.cs:64-91`.
  - `PaymentCollectionItem.cs`: `Otp` (`TEXT NULL`, max 50), `TransactionId` (`TEXT NULL`, max 50) match.
  - `CollectionTypeMaster.cs`: `EnableMorning`, `EnableDay`, `EnableNight` (`INTEGER NOT NULL DEFAULT 1`), `HasOtp` (`INTEGER NULL`) match.
  - `AgsTankStock.cs`: `HasPhysicalDip` (`INTEGER NOT NULL DEFAULT 0`), `DipSource` (`TEXT NULL`, max 20) match.
  - `PumpExpense.cs` + `FuelProDbContext.cs:270-274`: `IX_PumpExpenses_ExpenseDate` non-unique (`HasIndex(e => e.ExpenseDate)`). `Down()` intentionally leaves index non-unique and documents irreversible relaxation (`ReconcileRuntimeSchemaAndIndexes.cs:96-105`).
- **`SeedData.IsMigrationSchemaPresent` Guard (`SeedData.cs:1286-1341`):**
  - `_ReconcileRuntimeSchemaAndIndexes` checks `TableExists("SyncTombstones")`, all 7 columns of `SyncTombstones`, all 19 additional columns across the 7 remaining tables, **and** `HasNonUniqueIndex(connection, "PumpExpenses", "IX_PumpExpenses_ExpenseDate")`. A partially reconciled database returns `false`, ensuring `MigrateAsync()` executes `ReconcileRuntimeSchemaAndIndexes`.
- **Snapshot Sync:** `ReconcileRuntimeSchemaAndIndexes.Designer.cs` and `FuelProDbContextModelSnapshot.cs` are synchronized (`dotnet ef migrations has-pending-model-changes` returned 0 pending changes in Group 3 verification).

### Area 4 — Regression Tests (`tests/FuelPro.Tests/Group3DatabaseAndStationIdTests.cs`)
- Verified all 17 scenarios (29 test cases) exist and test real SQLite behavior in isolated `Path.GetTempPath()/PyroGroup3_*` directories cleaned up in `Dispose()` after `SqliteConnection.ClearAllPools()`:
  - **Fresh `EnsureCreated()` & Legacy Clone Upgrade:** Scenarios 1–2 verify all reconciled columns/tables and non-unique `PumpExpenses` index; Scenario 2 copies `forensic_investigation/DISPOSABLE_WORKING_CLONE/fuelPro.db` via `File.Copy` without modifying the source clone.
  - **Pre-existing Runtime Columns, Partial Reconciliation & Idempotency:** Scenarios 3–5 verify direct `MigrateAsync()` after `SqliteLegacySchemaEnsurer` + `ALTER TABLE`, partial schema not skipped by `BaselineLegacyMigrationsIfRequiredAsync`, and repeated `SeedData.InitializeAsync` + `MigrateAsync` runs.
  - **Row Preservation & `PumpExpenses` Behavior:** Scenarios 6–10 assert pre-existing and seeded rows across all reconciled tables remain unchanged, `PaymentCollections.CollectionReduction` defaults to `0.0`, unique `IX_PumpExpenses_ExpenseDate` is converted to non-unique without losing rows, and `PumpExpenseRepository.AddOrUpdateAsync` stores multiple expenses on the same `ExpenseDate`.
  - **`StationId` Normalization & Compatibility:** Scenarios 11–15 verify `StationIdNormalizer.Normalize`, `AreEquivalent`, uppercase auto-generation in `GetSettingsAsync`, preservation of `"pump-LegacyMix99"` on load, and mixed-case `SyncIdMappings` / `SyncChangeLogs` compatibility with `SyncEngine` & `SyncMappingPreservationHelper`.
  - **Deterministic Shift GUID Regression:** Scenarios 16–17 verify historical UUID v5 outputs (`"8d514a1d-9304-5199-8466-b6cce389e513"`, `"a84bec98-6c09-5bac-8c21-38ef90df027c"`) remain unchanged across equivalent casing and `"Shift A"` alias.

### Area 5 — Git Status & Working Tree Preservation
- **Git Status & Diff Verified:**
  - Zero historical EF Core migrations (`202604*` through `20261220*`) modified (`git diff` empty).
  - Pre-existing modified tracked files (baseline 56 + approved Group 2 files) preserved intact; pre-existing `OilSale`/`DefSale` additions in `SeedData.cs`, `SqliteLegacySchemaEnsurer.cs`, and `FuelProDbContextModelSnapshot.cs` remained intact alongside Group 3 changes.
  - `src/dsm-pwa` has zero modifications.
  - `supabase/` shows only the pre-existing baseline changes (`dsm-submission-admin/index.ts`, `station-device-admin/index.ts`, `20261219_licensed_device_autoreg_and_owner_dsm.sql`, `20261220_dsmentries_oil_def_sale.sql`).
  - Only Group 3's authorized files (`StationIdNormalizer.cs`, `GuardedSqliteMigrationCommandExecutor.cs`, `20261221000000_ReconcileRuntimeSchemaAndIndexes.cs`, `.Designer.cs`, `FuelProDbContext.cs`, `SqliteLegacySchemaEnsurer.cs`, `SeedData.cs`, `FuelProDbContextModelSnapshot.cs`, `SyncConfigService.cs`, `Group3DatabaseAndStationIdTests.cs`, `DATABASE_REMEDIATION.md`) were added/modified for Group 3.

---

## Final Conclusion

**Recommendation: A. ACCEPT GROUP 3**

No blocking defects remain in the Group 3 implementation. Proceed with your manual WPF Desktop validation on a disposable database copy and, when ready, authorize **Group 4**.
