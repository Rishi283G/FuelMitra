# PyroSync — Database Consistency & Station Identity Audit (Phases 3 & 4)

**Status:** Group 3 Implemented & Automatically Verified (Awaiting Review & Manual Client Verification Before Group 4)  
**Date:** 2026-12-21  
**Scope:**
- **Phase 3:** SQLite schema, EF Core models (`FuelPro.Core.Models`), `FuelProDbContext`, `FuelProDbContextModelSnapshot.cs`, historical EF migrations (`src/FuelPro.Data/Migrations/`), runtime schema repair (`SeedData.cs`, `SqliteLegacySchemaEnsurer.cs`, `App.xaml.cs`), and read-only inspection of `forensic_investigation/DISPOSABLE_WORKING_CLONE/fuelPro.db` + `forensic_investigation/PRODUCTION_DB_COPY_READONLY_SOURCE/fuelPro.db`.
- **Phase 4:** Station identifier (`StationId` vs `station_id`) naming, casing, whitespace, and normalization audit across Desktop, Sync, DSM PWA, Edge Functions, and PostgreSQL schemas.

---

## PART A — PHASE 3: SQLITE & EF CORE SCHEMA CONSISTENCY

### 1. Executive Summary of Findings

1. **Confirmed EF Core Model vs. Snapshot/Migration Drift (8 entities/tables):**  
   `FuelProDbContext` and `FuelPro.Core.Models` contain columns and tables that were materialized at runtime via `SeedData.cs`, `App.xaml.cs` (`EnsureLegacyDatabaseCompatibility`), and `SqliteLegacySchemaEnsurer.cs`, but were never captured in EF Core migrations or `FuelProDbContextModelSnapshot.cs`.
2. **Confirmed `PumpExpenses` Index Contradiction (`VERIFIED`):**  
   `FuelProDbContext.OnModelCreating` (line 284), `20260626182136_AddP3ShinNvlAndCardSettlement` (line 361), and `FuelProDbContextModelSnapshot` (line 2107) declare `IX_PumpExpenses_ExpenseDate` as **`UNIQUE`**, whereas `PumpExpenseRepository.AddOrUpdateAsync` (`RepositoryImplementations.cs` lines 2059–2063) explicitly allows multiple expense rows per date (`// Always create a new separate entry when Id is 0`), `SeedData.cs` (lines 520–523) drops and recreates `IX_PumpExpenses_ExpenseDate` as **non-unique**, Supabase `PumpExpenses` has no unique date constraint, and both the disposable and production SQLite DB copies (`forensic_investigation/.../fuelPro.db`) confirm `IX_PumpExpenses_ExpenseDate` is **non-unique (`unique=0`)**.
3. **Confirmed Historical Migration Replay Hazard on Fresh `MigrateAsync()` (`VERIFIED`):**  
   `20260421082012_InitialCreate` (lines 23–25) creates `Settings` with `Shift1Manager`, `Shift2Manager`, `Shift3Manager`, and `20260924080539_AddOpeningBalancesTable` (lines 45–65) calls unguarded `migrationBuilder.AddColumn("Shift1Manager", "Settings")` (and `Shift2Manager`, `Shift3Manager`). On a fresh SQLite DB using `Database.MigrateAsync()` without prior baselining, `20260924080539` collides with `InitialCreate` (`duplicate column name: Shift1Manager`). Older client DBs bypass this via `SeedData.BaselineLegacyMigrationsIfRequiredAsync`, and `EnsureCreated()` creates from the current model directly.
4. **Confirmed Unapplied / Older Client DB Gaps (Observed in Read-Only Clone):**  
   `forensic_investigation/DISPOSABLE_WORKING_CLONE/fuelPro.db` (baselined through `20260924080539_AddOpeningBalancesTable`) lacks `SyncTombstones`, `SyncChangeLogs.NeedsReview`/`ReviewReason`, `DsmUsers` offline columns, `Settings` branding columns, `PaymentCollections.CollectionReduction`/`CollectionReductionRemark`, `PaymentCollectionItems.Otp`/`TransactionId`, `CollectionTypes.EnableMorning`/`EnableDay`/`EnableNight`/`HasOtp`, and `AgsTankStocks.HasPhysicalDip`/`DipSource`.

---

### 2. Entity-to-Database Comparison Matrix (9 Investigation Targets)

| # | Target Table | C# Model / `FuelProDbContext` | `ModelSnapshot.cs` & EF Migrations | Runtime Repair (`SeedData` / `App.xaml.cs` / `SqliteLegacySchemaEnsurer`) | Disposable Clone (`fuelPro.db`) | Classification & Impact |
|---|---|---|---|---|---|---|
| 1 | **`SyncTombstones`** | `DbSet<SyncTombstone>` + `OnModelCreating` lines 480–484 (`IX_SyncTombstones_Station_Table_Guid` unique, `IX_SyncTombstones_Table_Guid`) | **Missing** from `ModelSnapshot` and all EF migrations | Created in `SqliteLegacySchemaEnsurer` (83–95), `SeedData` (525–539), `App.xaml.cs` (652–669) | **Missing** (`COLS: []`) | **Confirmed Discrepancy (High):** `EnsureCreated()` creates it, but `MigrateAsync()` does not; `SqliteLegacySchemaEnsurer` creates it only on existing disk files. |
| 2 | **`SyncChangeLogs`** | `SyncChangeLog.cs`: includes `NeedsReview` (`bool`), `ReviewReason` (`string?`) | **Missing** `NeedsReview` and `ReviewReason` in `ModelSnapshot` (2439–2485) and migrations | Added in `SqliteLegacySchemaEnsurer` (60–63), `SeedData` (206–207), `App.xaml.cs` (852, 864) | **Missing** `NeedsReview`, `ReviewReason` | **Confirmed Discrepancy (High):** EF queries (`!l.NeedsReview` in `SyncEngine.cs`) fail with `no such column: NeedsReview` if opened before `SqliteLegacySchemaEnsurer` / `SeedData` runs (e.g. fresh `MigrateAsync()` DB). |
| 3 | **`DsmUsers`** | `DsmUser.cs` + `FuelProDbContext` (395): `LocalPasswordHash`, `PendingSyncPasswordProtected`, `IsCloudAuthSynced` (default `true`) | **Missing** all 3 columns in `ModelSnapshot` (1314–1360) and migrations | Added in `SqliteLegacySchemaEnsurer` (74–80), `SeedData` (555–560), `App.xaml.cs` (866) | **Missing** all 3 columns | **Confirmed Discrepancy (High):** Offline DSM provisioning queries (`!u.IsCloudAuthSynced` in `SyncEngine.cs`) fail if opened on a migrated DB without runtime `ALTER TABLE`. |
| 4 | **`Settings`** | `Setting.cs`: includes `StationSubtitle`, `StationAddress`, `StationContact`, `OilCompany`, `CustomLogoPath`, plus `FuelRatesJson`, `TankDefinitionsJson`, `CollectionTypesJson`, `AppFeatureSettingsJson`, `PumpMappingsJson`, `PumpConnectionRulesJson`, `Shift1..3Manager` | **Missing** `StationSubtitle`, `StationAddress`, `StationContact`, `OilCompany`, `CustomLogoPath` in `ModelSnapshot` (2178–2247) and migrations. Note: `20260924080539` re-adds `Shift1..3Manager` already in `InitialCreate`. | All 5 branding columns + JSON columns ensured in `SeedData` (40–56) and `App.xaml.cs` (595–615) | **Missing** `StationSubtitle`, `StationAddress`, `StationContact`, `OilCompany`, `CustomLogoPath` | **Confirmed Discrepancy (Medium–High):** EF queries on `Settings` (`SeedData`, `SyncEngine`, `PrintService`) select all mapped properties; missing columns cause `no such column` on `MigrateAsync()` DBs if runtime repair hasn't run. |
| 5 | **`PaymentCollections`** | `PaymentCollection.cs`: includes `CollectionReduction`, `CollectionReductionRemark`, `DynamicItemsJson`, `CashDeposit`, shift-slot fields | **Missing** `CollectionReduction`, `CollectionReductionRemark` in `ModelSnapshot` (1795–1944) and migrations | Added in `App.xaml.cs` (829–830) — **NOT in `SeedData.cs` or `SqliteLegacySchemaEnsurer.cs`!** | **Missing** `CollectionReduction`, `CollectionReductionRemark` | **Confirmed Discrepancy (High):** Only `App.xaml.cs` adds `CollectionReduction` & `CollectionReductionRemark`! Any non-WPF host (`FuelPro.Maintenance`, tests, or `SeedData` alone on SQLite) lacks these columns. |
| 6 | **`PaymentCollectionItems`** | `PaymentCollectionItem.cs`: includes `Otp`, `TransactionId` | **Missing** `Otp`, `TransactionId` in `ModelSnapshot` (1945–1980) and migrations | Added in `SeedData` (60–61), `App.xaml.cs` (567–570) | **Missing** `Otp`, `TransactionId` | **Confirmed Discrepancy (High):** `DsmEntryService` & `SyncEngine` query `PaymentCollectionItems`; missing columns fail under `MigrateAsync()` if `SeedData`/`App.xaml.cs` haven't altered the table. |
| 7 | **`CollectionTypes`** | `CollectionTypeMaster.cs`: includes `EnableMorning`, `EnableDay`, `EnableNight`, `HasOtp` | **Missing** all 4 columns in `ModelSnapshot` (403–442) and migrations | `EnableMorning/Day/Night` in `SeedData` (62–64) & `App.xaml.cs` (560–564); `HasOtp` in `SeedData` (65) & `App.xaml.cs` (831) | **Missing** all 4 columns | **Confirmed Discrepancy (High):** `CollectionTypeService` & `SeedData` read these columns; absent in `MigrateAsync()` without runtime `ALTER TABLE`. |
| 8 | **`AgsTankStocks`** | `AgsTankStock.cs`: includes `HasPhysicalDip`, `DipSource` | **Missing** both columns in `ModelSnapshot` (204–243) and migrations | Added in `SeedData` (66–67), `App.xaml.cs` (585–588) | **Missing** both columns | **Confirmed Discrepancy (Medium):** `AgsInventoryService` reads `HasPhysicalDip`/`DipSource`; absent in `MigrateAsync()` without runtime repair. |
| 9 | **`PumpExpenses` indexes** | `FuelProDbContext` (284): `entity.HasIndex(e => e.ExpenseDate).IsUnique();` | `20260626182136` (361) & `ModelSnapshot` (2107): `IX_PumpExpenses_ExpenseDate` **`unique: true`** | `SeedData.cs` (520–523): `DROP INDEX IF EXISTS IX_PumpExpenses_ExpenseDate; CREATE INDEX IF NOT EXISTS IX_PumpExpenses_ExpenseDate ON PumpExpenses (ExpenseDate);` (**non-unique**) | **Non-unique** (`unique=0`) in both clone & prod DB copy | **Confirmed Contradiction (High):** `PumpExpenseRepository` & `SeedData` allow multiple `PumpExpenses` per date, while `FuelProDbContext` & `ModelSnapshot` specify `.IsUnique()`. |

#### Additional Minor Observation Outside the 9 Targets (Confirmed, Low Risk)
- `App.xaml.cs` (`EnsureLegacyDatabaseCompatibility`) and `SeedData.cs` also add `DsmEntries.ReconciledToPumpGuid`? Wait — check verified state: `DsmEntry.cs` has `ReconciledToPumpGuid`? *(Verified in `FuelProDbContextModelSnapshot.cs` lines 804–875: `ReconciledToPumpGuid` is NOT in `ModelSnapshot` if `[NotMapped]` or not a DB column — in `FuelPro.Sync/SyncEngine.cs` it is mapped via `SyncIdMappings` at sync time; `DsmEntries.OilSale` & `DefSale` ARE in the untracked `20261220120000_AddOilDefSaleToDsmEntry.cs` migration and `ModelSnapshot.cs`.)*

---

### 3. Deep Investigation: `PumpExpenses` Index Discrepancy
- **Observed Code Evidence:**
  - `src/FuelPro.Data/Repositories/RepositoryImplementations.cs` (lines 2059–2063):
    ```csharp
    // Always create a new separate entry when Id is 0
    expense.ExpenseDate = expense.ExpenseDate.Date;
    expense.CreatedAt = DateTime.Now;
    _context.PumpExpenses.Add(expense);
    ```
  - `src/FuelPro.Data/SeedData.cs` (lines 520–523): explicitly drops `IX_PumpExpenses_ExpenseDate` and recreates it **non-unique**.
  - `forensic_investigation/PRODUCTION_DB_COPY_READONLY_SOURCE/fuelPro.db` and `DISPOSABLE_WORKING_CLONE/fuelPro.db`: both show `PRAGMA index_list("PumpExpenses")` → `IX_PumpExpenses_ExpenseDate` with `unique = 0`.
  - `supabase_schema_update.sql` (lines 239–261): Supabase `"PumpExpenses"` has `PRIMARY KEY ("Id")` (and `UNIQUE ("SyncGuid")` via `supabase_fix_pump_expenses_id.sql`), with **no unique index on `ExpenseDate`**.
- **Conclusion:** Non-uniqueness of `IX_PumpExpenses_ExpenseDate` is **intentional production behavior**. Keeping `.IsUnique()` in `FuelProDbContext.OnModelCreating` is a residual bug that causes `EnsureCreated()` databases (e.g., unit tests or maintenance tools) to fail when saving or syncing multiple `PumpExpenses` on the same day. Re-enforcing `.IsUnique()` would break existing clients that have multiple expense entries on the same date.
- **Recommended Correction:** Remove `.IsUnique()` from `FuelProDbContext.OnModelCreating` (line 284) and align the additive migration + `ModelSnapshot` to a non-unique index on `PumpExpenses (ExpenseDate)`.

---

### 4. Proposed Additive Migration Strategy & Compatibility Plan

#### Guiding Constraints
1. **Do NOT rewrite or edit historical migrations** (`20260421082012` through `20261220120000`).
2. **Preserve all existing records, PKs, and FKs** (zero `DropTable`, zero `DropColumn`, zero destructive index uniqueness tightening).
3. **Preserve `SqliteLegacySchemaEnsurer.cs`, `SeedData.cs`, and `App.xaml.cs` compatibility guards** because older clients or copied DBs may still open files that bypass EF migration history.

#### Proposed Implementation (When Authorized)
1. **Align `FuelProDbContext.OnModelCreating`:**
   - Change `PumpExpense` index at line 284 from `.IsUnique()` to non-unique (`entity.HasIndex(e => e.ExpenseDate);`).
2. **Align `SqliteLegacySchemaEnsurer.cs` and `SeedData.cs`:**
   - Add missing `PaymentCollections.CollectionReduction` (`REAL NOT NULL DEFAULT 0.0`) and `PaymentCollections.CollectionReductionRemark` (`TEXT NULL`) guards to `SqliteLegacySchemaEnsurer.cs` and `SeedData.cs` (currently only in `App.xaml.cs`, which leaves `FuelPro.Maintenance` and non-UI test hosts unprotected on legacy DBs).
3. **Create a Single Idempotent, Guarded Additive EF Migration** (e.g., `20261221000000_ReconcileRuntimeSchemaAndIndexes`):
   - Generated against `FuelProDbContext` so `FuelProDbContextModelSnapshot.cs` accurately reflects all 9 targets (`SyncTombstones`, `SyncChangeLogs.NeedsReview/ReviewReason`, `DsmUsers` offline columns, `Settings` branding columns, `PaymentCollections.CollectionReduction/Remark`, `PaymentCollectionItems.Otp/TransactionId`, `CollectionTypes.EnableMorning/Day/Night/HasOtp`, `AgsTankStocks.HasPhysicalDip/DipSource`, and non-unique `IX_PumpExpenses_ExpenseDate`).
   - **Critical Guard:** Wrap every `CreateTable`, `AddColumn`, and `CreateIndex` in `Up()` using runtime `TableExists` / `ColumnExists` / `IndexExists` checks against SQLite `PRAGMA table_info` / `sqlite_master` (matching the pattern in `20260619105954_AddDsmPhase1Tables` and `20260626182136_AddP3ShinNvlAndCardSettlement`). That guarantees `MigrateAsync()` **never fails** with `duplicate column name` or `table already exists` when upgrading DBs already patched by `SeedData`, `App.xaml.cs`, or `SqliteLegacySchemaEnsurer`.
   - For `PumpExpenses`: in `Up()`, if `IX_PumpExpenses_ExpenseDate` exists and is unique, drop it and recreate as non-unique (`CREATE INDEX IF NOT EXISTS IX_PumpExpenses_ExpenseDate ON PumpExpenses (ExpenseDate);`).
   - Update `SeedData.IsMigrationSchemaPresent` so `BaselineLegacyMigrationsIfRequiredAsync` knows when to treat the new migration as applied vs pending (return `true` only if all target columns/tables and non-unique `IX_PumpExpenses_ExpenseDate` are already present).
4. **Rollback Plan:**
   - `Down()` restores index definition and leaves existing user data intact (or drops only newly added objects on clean dev rollbacks; production SQLite rollback uses the pre-startup `fuelPro.db.bak` backup already created in `App.xaml.cs`).
5. **Compatibility Risk Assessment:**
   - **Existing Client Upgrade (`v1.3.x` → `v1.3.100+`):** Safe — guarded DDL skips already-present columns/tables and safely relaxes `PumpExpenses` index if still unique.
   - **Fresh Install (`EnsureCreated()`):** Safe — gets full current schema + non-unique `PumpExpenses` index immediately.
   - **Fresh Install (`MigrateAsync()` from migration 0):** Note pre-existing `20260924080539_AddOpeningBalancesTable` collision on `Settings.Shift1Manager..3` (because `20260421082012_InitialCreate` already created them). We will **not** rewrite historical migrations unless explicitly approved; tests must cover both `EnsureCreated()` and upgrading from real/legacy SQLite snapshots (like `DISPOSABLE_WORKING_CLONE/fuelPro.db`).

---

## PART B — PHASE 4: STATION IDENTIFIER (`StationId` vs `station_id`) AUDIT

### 1. Inventory of Current Identifier Variations

| Surface | Column / Key Name | Observed Value Format / Normalization | Risk / Inconsistency |
|---|---|---|---|
| **Local SQLite `AppMeta`** (`SyncConfigService.cs`) | `Sync.StationId` | Auto-generated default at line 305: `"pump-" + Guid.NewGuid().ToString("n")[..12]` (**lowercase**); normalized to `Trim().ToUpperInvariant()` in `SaveSettingsAsync` (line 617) and `CompleteAutoRegistrationAsync` (line 502) | **Confirmed:** Initial auto-generated ID is lowercase (`pump-...`) until `SaveSettingsAsync` runs, whereas `FuelProDbContext.PopulateStationAndMachine` reads `Sync.StationId` raw (`_cachedStationId`). |
| **Local SQLite `SyncChangeLogs` / `SyncIdMappings` / `SyncTombstones`** | `StationId` | `FuelProDbContext` caches raw `AppMeta` value (`Sync.StationId`); `SyncEngine` compares via `Trim()` + `OrdinalIgnoreCase` (`SelectStationScopedMapping`) | **Medium:** Mixed casing (`pump-abc` vs `PUMP-ABC`) in `SyncChangeLogs.StationId` or `SyncIdMappings.StationId` works in C# case-insensitive comparisons, but SQL queries (`SyncChangeLogs.StationId == ...` or `WHERE StationId = {0}`) can miss rows if casing differs. |
| **Desktop PostgREST Queries (`SyncEngine.cs`)** | `station_id` (most tables) / `StationId` (`DsmSubmissions`, `Settings` fallback) | `SyncEngine` filters operational tables with `station_id=eq.{Uri.EscapeDataString(activeStation)}` (case-sensitive in PostgreSQL!) and `Settings` with fallback `station_id=eq.` → `StationId=eq.` (lines 9800–10125) | **Confirmed High Risk:** PostgreSQL `eq.` is **case-sensitive**. If `AppMeta` holds `mitali-service-station` or ` Mitali ` while cloud rows have `MITALI-SERVICE-STATION`, PostgREST `station_id=eq.` returns 0 rows! |
| **Desktop DSM Polling (`DsmSubmissionPollingService.cs`, `SupabaseDsmService.cs`)** | `StationId` on `DsmSubmissions` | Queries `DsmSubmissions?StationId=eq.{settings.StationId}` (exact case, no `ilike` fallback, no `.ToUpperInvariant()` if `settings.StationId` wasn't saved via `SaveSettingsAsync`) | **Confirmed:** If `DsmSubmissions` was written by `dsm-pwa` using `DsmUsers.station_id` in mixed/lowercase while Desktop normalized to UPPERCASE (or vice versa), exact `StationId=eq.` misses submissions! |
| **DSM PWA (`src/dsm-pwa`)** | `DsmUsers.station_id`, `DsmSubmissions.StationId`, `Settings.station_id`/`StationId` | `stationConfig.ts` (lines 311–347) retries 4 ways (`station_id` eq → `StationId` eq → `station_id` ilike → `StationId` ilike); `useSubmissionService.ts` writes `DsmUsers.station_id.trim()` into `DsmSubmissions.StationId`; `AuthContext.tsx` & `dateUtils.ts` compare `.trim().toLowerCase()`; `getScopedAuthEmail` lowercases `stationId.trim().replace(/\s+/g, '_')` | **Confirmed:** `dsm-pwa` handles `Settings` resiliently, but writes `DsmUsers.station_id` verbatim into `DsmSubmissions.StationId`. |
| **PostgreSQL Operational Tables (`supabase_schema.sql`, `supabase_dsm_phase1.sql`, etc.)** | `"station_id"` | `TEXT NOT NULL`, **no** `UPPER(BTRIM(...))` trigger/check constraint | Existing stations may have mixed-case `"station_id"` values (`Mitali-Service-Station`, `RASHTRA-7598DA`, `KANDHARE-PETROLEUM`). |
| **PostgreSQL `DsmSubmissions`, `DsmNotifications`, `PumpNozzleConfig`** | `"StationId"` | `TEXT NOT NULL`, **no** uppercase trigger | Legacy column name `"StationId"` must **not** be renamed while live `dsm-pwa` and Desktop clients query it. |
| **PostgreSQL `DsmQrPayments`, `OpeningBalances`** (`20261102_coordinated_schema_sync_migration.sql`) | Both `"station_id"` and `"StationId"` | Dual-column sync trigger enforces `TRIM("station_id") == TRIM("StationId")` (preserves case, trims whitespace) | Must preserve trigger compatibility. |
| **PostgreSQL Security Tables & Edge Functions** (`20261209`, `_shared/security.ts`) | `station_id` | Enforces `UPPER(BTRIM(station_id))` via triggers + `CHECK` constraints + `normalizeStationId()` | Already canonicalized (`UPPER(BTRIM)`). |
| **`DeterministicGuid.CreateCanonicalShiftGuid`** (`DeterministicGuid.cs` line 85) | Input `stationId` | Normalizes to `.Trim().ToLowerInvariant()` before hashing `"shift:{cleanStation}:{date}:{shift}"` | **CRITICAL:** Changing casing inside `CreateCanonicalShiftGuid` would break existing Shift UUID determinism! Keep `.ToLowerInvariant()` inside `DeterministicGuid` intact. |

---

### 2. Proposed Canonical Station Identity Contract & Normalization Rules

1. **Canonical Normalization Function (Proposed C# Helper, e.g. `StationIdNormalizer` in `FuelPro.Core`):**
   - `Normalize(string? stationId)` → `(stationId ?? string.Empty).Trim().ToUpperInvariant()` for canonical storage, security/Edge Function headers, and new portal/telemetry keys.
   - `AreEquivalent(string? a, string? b)` → `string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)`.
   - `FormatAuthEmailPrefix(string? stationId)` → preserves `(stationId ?? string.Empty).Trim().ToLowerInvariant().Replace(' ', '_')` (100% compatible with `dsm-pwa` `getScopedAuthEmail` and `dsm-auth-admin` `resolveScopedAuthEmail`).
2. **Column Naming Preservation Rule:**
   - **Never rename** `"StationId"` or `"station_id"` in existing PostgreSQL tables or existing SQLite tables.
   - **All new cloud tables** (`portal_clients`, `portal_station_memberships`, `portal_invitations`, `station_subscriptions`, `StationSyncTelemetry`) MUST use `"station_id"` with `UPPER(BTRIM(station_id))` trigger + `CHECK` constraint.
3. **Existing Station Data Preservation Rule:**
   - Do **not** generate new station IDs for existing stations.
   - Do **not** mutate `DeterministicGuid.CreateCanonicalShiftGuid` (must remain `.Trim().ToLowerInvariant()` so historical Shift GUIDs remain 100% stable).
   - Fix `SyncConfigService.GetSettingsAsync` line 305 to generate `"PUMP-" + Guid.NewGuid().ToString("n").Substring(0, 12).ToUpperInvariant()` for brand-new unconfigured stations, and trim/normalize `Sync.StationId` consistently in `FuelProDbContext` without invalidating existing mixed-case cloud queries where legacy rows have mixed case (retain case-preserving fallback or `ilike` where querying legacy `DsmSubmissions` / operational tables if needed).

---

### 3. Required Tests for Group 3 Implementation Stage

1. **Schema Consistency & Migration Tests (`FuelPro.Tests`):**
   - Fresh SQLite DB via `EnsureCreated()`: verify all 9 targets exist with expected columns and `IX_PumpExpenses_ExpenseDate` is **non-unique** (inserting 2 `PumpExpense` rows on the same date succeeds).
   - Upgrade test using a copy of `forensic_investigation/DISPOSABLE_WORKING_CLONE/fuelPro.db` (copied to temp directory, never mutating the repo file): verify `SqliteLegacySchemaEnsurer` + `BaselineLegacyMigrationsIfRequiredAsync` + `MigrateAsync()` + `SeedData.InitializeAsync` cleanly upgrades all 9 targets without duplicate-column or index errors and preserves all existing rows.
   - Idempotent migration test: running the new additive migration on a DB where `SeedData` / `App.xaml.cs` / `SqliteLegacySchemaEnsurer` already pre-created columns/tables succeeds without error.
2. **StationId Normalization Tests (`FuelPro.Tests`):**
   - `StationIdNormalizer`: handles `null`, `""`, whitespace, mixed-case, trailing/leading spaces, equivalence checks.
   - `DeterministicGuid.CreateCanonicalShiftGuid`: regression test verifying `"Mitali-1"`, `" mitali-1 "`, and `"MITALI-1"` produce the exact same historical Shift GUID.
   - `SyncConfigService`: fresh auto-generated `StationId` is uppercase, trimmed, and preserves existing configured `StationId` across reload/save.
   - `SyncIdMapping` / `SyncChangeLog` station-scoped lookup with mixed-case/whitespace station IDs.

---

### 4. Exact Files Proposed for Modification in Group 3 Implementation Stage

*(Pending your approval — none of these are edited yet.)*

1. `src/FuelPro.Core/Common/StationIdNormalizer.cs` *(new small helper, or inside `Enums.cs`/core helpers)*
2. `src/FuelPro.Data/FuelProDbContext.cs` *(remove `.IsUnique()` on `PumpExpense.ExpenseDate` at line 284; trim `Sync.StationId` normalization consistently)*
3. `src/FuelPro.Data/SqliteLegacySchemaEnsurer.cs` *(add idempotent `PaymentCollections.CollectionReduction` / `CollectionReductionRemark` column guards; note: file is in pre-existing uncommitted list, additive only)*
4. `src/FuelPro.Data/SeedData.cs` *(add `PaymentCollections.CollectionReduction` / `CollectionReductionRemark` guards + `IsMigrationSchemaPresent` entry for new migration; note: file is in pre-existing uncommitted list, additive only)*
5. `src/FuelPro.Data/Migrations/<timestamp>_ReconcileRuntimeSchemaAndIndexes.cs` + `.Designer.cs` + `FuelProDbContextModelSnapshot.cs` *(new guarded additive EF migration reconciling all 9 Phase 3 targets)*
6. `src/FuelPro.Sync/SyncConfigService.cs` *(uppercase auto-generated new `StationId`, use `StationIdNormalizer`; note: file is in pre-existing uncommitted list, minimal targeted edit)*
7. `tests/FuelPro.Tests/Group3DatabaseAndStationIdTests.cs` *(new focused unit & disposable-clone upgrade tests)*

---

## PART C — GROUP 3 IMPLEMENTATION RECORD (2026-12-21)

### 1. Implemented Changes

1. **`StationIdNormalizer` (`src/FuelPro.Core/Common/StationIdNormalizer.cs`):**
   - Added `Normalize(string? stationId)` (`null`/empty/whitespace → `""`, otherwise `.Trim().ToUpperInvariant()`).
   - Added `AreEquivalent(string? first, string? second)` (compares trimmed values using `StringComparison.OrdinalIgnoreCase`).
2. **`PumpExpenses.ExpenseDate` Index Relaxation (`src/FuelPro.Data/FuelProDbContext.cs`):**
   - Removed `.IsUnique()` from `modelBuilder.Entity<PumpExpense>(entity => entity.HasIndex(e => e.ExpenseDate);)`.
   - Preserved the non-unique index definition and aligned `FuelProDbContextModelSnapshot.cs` + `20261221000000_ReconcileRuntimeSchemaAndIndexes`.
   - **Rollback / `Down()` Behavior:** Intentionally irreversible schema relaxation. `Down()` does **not** restore uniqueness on `PumpExpenses.ExpenseDate` because existing client databases can legitimately contain multiple expense records on the same date, and restoring uniqueness would either fail or risk deleting/consolidating client accounting records.
3. **`PaymentCollections` Legacy Schema Guards (`src/FuelPro.Data/SqliteLegacySchemaEnsurer.cs`, `src/FuelPro.Data/SeedData.cs`):**
   - Added guarded `PRAGMA table_info` / `ColumnExists` checks before adding `PaymentCollections.CollectionReduction` (`REAL NOT NULL DEFAULT 0.0`) and `PaymentCollections.CollectionReductionRemark` (`TEXT NULL`).
   - Preserved all existing pre-existing uncommitted modifications (`OilSale`/`DefSale`, `AppFeatureSettings` backfill, etc.).
   - Updated `SeedData.IsMigrationSchemaPresent` with `IsReconcileRuntimeSchemaAndIndexesPresent(connection)` requiring all 8 tables/columns **plus** a non-unique `IX_PumpExpenses_ExpenseDate` index so partially reconciled databases are never falsely treated as migrated.
4. **Guarded Additive EF Core Migration (`20261221000000_ReconcileRuntimeSchemaAndIndexes`):**
   - Created `src/FuelPro.Data/Migrations/20261221000000_ReconcileRuntimeSchemaAndIndexes.cs`, `.Designer.cs`, and updated `src/FuelPro.Data/Migrations/FuelProDbContextModelSnapshot.cs`.
   - Created `src/FuelPro.Data/GuardedSqliteMigrationCommandExecutor.cs` and wired `ReplaceService<IMigrationCommandExecutor, GuardedSqliteMigrationCommandExecutor>()` in `FuelProDbContext.OnConfiguring` for SQLite so guarded `-- FUELPRO_IF_COLUMN_MISSING:<table>:<column>` and `-- FUELPRO_IF_INDEX_UNIQUE:<table>:<index>` statements check live SQLite metadata (`sqlite_master`, `PRAGMA table_info`, `PRAGMA index_list`) inside the migration transaction before executing DDL.
   - Reconciled all 9 targets without rewriting any historical migrations:
     - `SyncTombstones` (`CREATE TABLE IF NOT EXISTS` + `CREATE UNIQUE INDEX IF NOT EXISTS IX_SyncTombstones_StationId_TableName_RecordGuid` + `CREATE INDEX IF NOT EXISTS IX_SyncTombstones_TableName_RecordGuid`)
     - `SyncChangeLogs` (`NeedsReview` `INTEGER NOT NULL DEFAULT 0`, `ReviewReason` `TEXT NULL`)
     - `DsmUsers` (`LocalPasswordHash` `TEXT NULL`, `PendingSyncPasswordProtected` `TEXT NULL`, `IsCloudAuthSynced` `INTEGER NOT NULL DEFAULT 1`)
     - `Settings` (`StationSubtitle`, `StationAddress`, `StationContact`, `OilCompany`, `CustomLogoPath` — all `TEXT NULL`)
     - `PaymentCollections` (`CollectionReduction` `REAL NOT NULL DEFAULT 0.0`, `CollectionReductionRemark` `TEXT NULL`)
     - `PaymentCollectionItems` (`Otp` `TEXT NULL`, `TransactionId` `TEXT NULL`)
     - `CollectionTypes` (`EnableMorning`, `EnableDay`, `EnableNight` `INTEGER NOT NULL DEFAULT 1`; `HasOtp` `INTEGER NULL`)
     - `AgsTankStocks` (`HasPhysicalDip` `INTEGER NOT NULL DEFAULT 0`, `DipSource` `TEXT NULL`)
     - `PumpExpenses` (drops `IX_PumpExpenses_ExpenseDate` only when `unique != 0`, then ensures non-unique index via `CREATE INDEX IF NOT EXISTS`)
5. **StationId Generation Normalization (`src/FuelPro.Sync/SyncConfigService.cs`):**
   - Normalized newly auto-generated `StationId` values in `GetSettingsAsync()` (`StationIdNormalizer.Normalize("pump-" + Guid.NewGuid().ToString("n").Substring(0, 12))`) and consolidated explicit save/config normalization paths (`CompleteAutoRegistrationAsync`, `ApplyAdminSyncSettings`, `ApplyDeveloperCloudSettings`, `SaveSettingsAsync`) onto `StationIdNormalizer.Normalize(...)`.
   - Preserved existing stored `Sync.StationId` values verbatim when loading configured stations in `GetSettingsAsync()`.
6. **`DeterministicGuid.CreateCanonicalShiftGuid` Preservation (`src/FuelPro.Sync/DeterministicGuid.cs`):**
   - Kept existing `.Trim().ToLowerInvariant()` hashing behavior untouched; added explicit regression tests.

### 2. Files Created & Modified (Group 3 Only)

- **Created:**
  - `src/FuelPro.Core/Common/StationIdNormalizer.cs`
  - `src/FuelPro.Data/GuardedSqliteMigrationCommandExecutor.cs`
  - `src/FuelPro.Data/Migrations/20261221000000_ReconcileRuntimeSchemaAndIndexes.cs`
  - `src/FuelPro.Data/Migrations/20261221000000_ReconcileRuntimeSchemaAndIndexes.Designer.cs`
  - `tests/FuelPro.Tests/Group3DatabaseAndStationIdTests.cs`
- **Modified:**
  - `src/FuelPro.Data/FuelProDbContext.cs`
  - `src/FuelPro.Data/SqliteLegacySchemaEnsurer.cs`
  - `src/FuelPro.Data/SeedData.cs`
  - `src/FuelPro.Data/Migrations/FuelProDbContextModelSnapshot.cs`
  - `src/FuelPro.Sync/SyncConfigService.cs`
  - `docs/remediation/DATABASE_REMEDIATION.md`

### 3. Build, EF Model Check & Automated Test Results

- **`dotnet build FuelPro.sln --no-restore`:** Succeeded (`0 Error(s)`, `3 Warning(s)` — all 3 warnings are pre-existing `System.Security.Cryptography.ProtectedData 11.0.0` TFM compatibility notices on `Sync`, `UI`, and `Tests`).
- **`dotnet ef migrations has-pending-model-changes --project src/FuelPro.Data --startup-project src/FuelPro.Data --no-build`:** Exited with code `0` (`No changes have been made to the model since the last migration.`).
- **`dotnet test tests/FuelPro.Tests/FuelPro.Tests.csproj --no-build --filter "FullyQualifiedName~Group3DatabaseAndStationIdTests" --verbosity normal`:**
  - `29 passed, 0 failed, 0 skipped` (covering all 17 required scenarios including parameterized cases across `EnsureCreated()`, disposable `DISPOSABLE_WORKING_CLONE/fuelPro.db` temp copy upgrades, pre-reconciled & partial-schema upgrades, idempotency, row preservation, non-unique `PumpExpenses` multi-entry persistence, `StationIdNormalizer`, `SyncConfigService`, mixed-case `SyncIdMapping`/`SyncChangeLog` compatibility, and `DeterministicGuid.CreateCanonicalShiftGuid` determinism).
- **Combined Group 3 + Existing DB/Sync Regression Suite (`Group3DatabaseAndStationIdTests`, `DesktopSyncReliabilityTests`, `MultiComputerArchitectureTests`, `MitaliSyncIsolationTests`, `P0dUtcTimestampIntegrityTests`, `WorkstreamCComputerAndSecurityTests`, `SyncValidationTest`):**
  - `97 passed, 0 failed, 1 skipped, 98 total` (the 1 skipped test is pre-existing `SyncValidationTest.Run_EndToEndSyncValidation`, annotated `[Fact(Skip = "Live Supabase network sync test")]`).

### 4. Historical Migration Replay Hazard & Remaining Verification

- **Historical Replay Hazard (Unchanged by Design):** As noted in Part A, `20260421082012_InitialCreate` and `20260924080539_AddOpeningBalancesTable` collide on `Settings.Shift1Manager..3` if `Database.MigrateAsync()` is replayed from migration zero on a brand-new empty DB without `SeedData.BaselineLegacyMigrationsIfRequiredAsync` or `EnsureCreated()`. Neither historical migration was modified; supported legacy upgrades (`SeedData.InitializeAsync` and baselined upgrades from client snapshots) are covered and verified.
- **Git & Environment Safety:** All pre-existing modified tracked files (`56` baseline + Group 2 files), `7` pre-existing untracked files, all historical migrations, Supabase schemas, Edge Functions, `SyncEngine` protocols, and `src/dsm-pwa` were preserved untouched. No production databases or installers were modified.
- **Manual Verification Still Required:** Launch the PyroSync WPF Desktop app against a disposable copy of a real client DB (startup upgrade smoke test), record multiple `PumpExpense` entries on the same `ExpenseDate` in UI, and verify new station auto-generation formatting if tested in dev sandbox.
