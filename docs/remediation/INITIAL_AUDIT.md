# PyroSync — Initial Remediation Audit (Phase 0 Baseline)

**Audit Timestamp:** 2026-12-21T02:02:44+05:30  
**Repository Directory:** `d:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Git Branch:** `main` (`main...origin/main`)  
**Recent Commits:**
- `4236558` — `dsm loss ledger fix`
- `986f340` — `Release: PyroSync v1.3.97 (DSM Loss Ledger repair, startup/dev shortage reconciler, Owner parity)`
- `6bad635` — `Release: PyroSync v1.3.96 (Historical integrity repair, connected-pump detach, multi-PC sync & security hardening)`

---

## 1. Repository Architecture Inventory

| Component | Location | Stack / Notes |
|---|---|---|
| Solution | `FuelPro.sln` | 8 projects total |
| Core Business & Reporting | `src/FuelPro.Core` | .NET 8 models, DTOs, `ReportService`, `ReportReconciliationHelper`, `DsmCalculationService`, `AgsInventoryService`, `SettlementWindowResolver`, `DayTotalMdesReportBuilder`, `TankCalibrationService` |
| Data & EF Core | `src/FuelPro.Data` | SQLite + EF Core 8 (`FuelProDbContext`, 19 migrations, `SqliteLegacySchemaEnsurer`, `SeedData`, `FinancialCalculationService`) |
| Cloud Sync & Device Security | `src/FuelPro.Sync` | `SyncEngine`, `SyncConfigService`, `StationPairingService`, `SupabaseHttpClient`, `CloudOperatorSessionService`, `EdgeFunctionTransport`, `WindowsDpapiProtection`, `DeviceRequestSigner` |
| Desktop WPF Application | `src/FuelPro.UI` | WPF (`net8.0-windows`), ViewModels, XAML Views, HTML print templates; `FuelPro.UI.csproj` uncommitted version `1.3.100` (committed baseline `1.3.97`; `AGENTS.md` lists `1.3.61`) |
| Maintenance CLI | `src/FuelPro.Maintenance` | `Program.cs` (`reset-dev`, `analyze-nozzles`, `restore-nozzles`) |
| Licensing | `src/Rashtra.Licensing`, `src/Rashtra.LicenseGenerator` | Hardware/device license verification & generator |
| DSM Mobile PWA | `src/dsm-pwa` | React 19 + TypeScript + Vite 8 + Dexie v5 + Supabase JS v2 + Vitest 3 (11 test files) |
| Supabase Migrations & Scripts | `supabase/migrations/`, `supabase/scripts/`, root `supabase_*.sql`, `docs/remote-migrations/` | PostgreSQL DDL, RLS, RPCs, safeguard scripts |
| Supabase Edge Functions | `supabase/functions/` | `_shared/security.ts`, `dsm-auth-admin`, `dsm-submission-admin`, `station-device-admin` |
| Automated Test Suite | `tests/FuelPro.Tests/` | Sole .NET test project (`net8.0-windows`, `UseWpf=true`, xUnit `2.5.3`, 116 `.cs` files) |

---

## 2. Baseline Git Working Tree (Preserved Pre-Existing Work)

At remediation start, the working tree contained **56 modified tracked files** and **7 untracked files** (`git status --porcelain`). None of these files belong to this remediation effort and all must remain preserved.

### 2.1 Modified Tracked Files (56)
- `installer.iss` (version `1.3.97` → `1.3.100`)
- `src/FuelPro.Core/DTOs/DsmCalculationResult.cs`
- `src/FuelPro.Core/DTOs/DsmEntryDto.cs`
- `src/FuelPro.Core/DTOs/NozzleGridDtos.cs`
- `src/FuelPro.Core/DTOs/ShiftReportDto.cs`
- `src/FuelPro.Core/Models/AppFeatureSetting.cs` (adds `UnifiedDsmEntryEnabled`, `Reconciliation_IncludeDebtorRepayment`; canonical count 46 → 48)
- `src/FuelPro.Core/Models/DsmEntry.cs` (adds `OilSale`, `DefSale`, `[NotMapped] IsRepaymentAddedSeparately`)
- `src/FuelPro.Core/Services/AgsDailyAggregationService.cs`
- `src/FuelPro.Core/Services/AgsInventoryService.cs`
- `src/FuelPro.Core/Services/DayTotalMdesReportBuilder.cs`
- `src/FuelPro.Core/Services/DsmCalculationService.cs`
- `src/FuelPro.Core/Services/DsmEntryCalculationBuilder.cs`
- `src/FuelPro.Core/Services/DsmEntryService.cs`
- `src/FuelPro.Core/Services/DuplicateDataInspectionService.cs`
- `src/FuelPro.Core/Services/DuplicateResolutionService.cs`
- `src/FuelPro.Core/Services/IAgsInventoryService.cs`
- `src/FuelPro.Core/Services/IDuplicateDataInspectionService.cs`
- `src/FuelPro.Core/Services/ReportReconciliationHelper.cs`
- `src/FuelPro.Core/Services/ReportService.cs`
- `src/FuelPro.Data/Migrations/FuelProDbContextModelSnapshot.cs` (`OilSale`, `DefSale`)
- `src/FuelPro.Data/Repositories/RepositoryImplementations.cs`
- `src/FuelPro.Data/SeedData.cs`
- `src/FuelPro.Data/Services/FeatureToggleService.cs`
- `src/FuelPro.Data/SqliteLegacySchemaEnsurer.cs`
- `src/FuelPro.Sync/Security/CloudOperatorSessionService.cs`
- `src/FuelPro.Sync/Security/EdgeFunctionTransport.cs`
- `src/FuelPro.Sync/Security/WindowsDpapiProtection.cs`
- `src/FuelPro.Sync/StationPairingService.cs`
- `src/FuelPro.Sync/SyncConfigService.cs`
- `src/FuelPro.Sync/SyncEngine.cs` (adds `DsmApprovalAudits` to `SyncedTables`/`PullTableOrder`, `OwnerDebtorPushTables`, `SendUpsertBatchWithMissingColumnRetryAsync`, `TryAutoRegisterWithLicenseAsync` hook)
- `src/FuelPro.Sync/SyncMappingPreservationHelper.cs`
- `src/FuelPro.UI/App.xaml.cs`
- `src/FuelPro.UI/Converters/ValueConverters.cs`
- `src/FuelPro.UI/FuelPro.UI.csproj`
- `src/FuelPro.UI/Printing/DayTotalMdesPrintTemplate.html`
- `src/FuelPro.UI/Printing/DayTotalPrintTemplate.html`
- `src/FuelPro.UI/Printing/DsmSheetPrintTemplate.html`
- `src/FuelPro.UI/Printing/FinalCalculationPrintTemplate.html`
- `src/FuelPro.UI/Printing/PrintService.cs`
- `src/FuelPro.UI/ViewModels/DayTotalViewModel.cs`
- `src/FuelPro.UI/ViewModels/DeveloperMainWindowViewModel.cs`
- `src/FuelPro.UI/ViewModels/DsmApprovalQueueViewModel.cs`
- `src/FuelPro.UI/ViewModels/DsmEntryViewModel.cs`
- `src/FuelPro.UI/ViewModels/FinalCalculationViewModel.cs`
- `src/FuelPro.UI/ViewModels/FuelTankerEntryViewModel.cs`
- `src/FuelPro.UI/ViewModels/MainWindowViewModel.cs`
- `src/FuelPro.UI/Views/DayTotalView.xaml`
- `src/FuelPro.UI/Views/DeveloperMainWindow.xaml`
- `src/FuelPro.UI/Views/DsmApprovalQueueView.xaml`
- `src/FuelPro.UI/Views/DsmEntryView.xaml`
- `src/FuelPro.UI/Views/DsmEntryView.xaml.cs`
- `src/FuelPro.UI/Views/FinalCalculationView.xaml`
- `supabase/functions/dsm-submission-admin/index.ts` (adds `Owner` actor)
- `supabase/functions/station-device-admin/index.ts` (`AUTO_REGISTRATION_DISABLED` containment)
- `tests/FuelPro.Tests/ReleaseBinaryVerificationTests.cs`
- `tests/FuelPro.Tests/ReleasePackageSmokeTests.cs`

### 2.2 Untracked Pre-Existing Files (7)
- `src/FuelPro.Core/Services/TankCalibrationService.cs`
- `src/FuelPro.Data/Migrations/20261220120000_AddOilDefSaleToDsmEntry.cs`
- `supabase/migrations/20261219_licensed_device_autoreg_and_owner_dsm.sql`
- `supabase/migrations/20261220_dsmentries_oil_def_sale.sql`
- `tests/FuelPro.Tests/ProductionSevenIssuesRegressionTests.cs`
- `tests/FuelPro.Tests/UnifiedDsmEntryModeTests.cs`
- `tests/FuelPro.Tests/UnifiedDsmReconciliationAndRepaymentTests.cs`

### 2.3 Baseline Verification Runs (Pre-Edit)
- `dotnet build FuelPro.sln --no-restore`: **Passed** (`0 Error(s)`, `3 Warning(s)` from `System.Security.Cryptography.ProtectedData 11.0.0` TFM warning).
- `src/dsm-pwa` `npm test` (`vitest run`): **Passed** (`11` test files, `156` tests passed).
- `src/dsm-pwa` `npm run build` (`tsc -b && vite build`): **Passed** (`PWA_BUILD_EXIT=0`, `1842` modules transformed).

---

## 3. Existing Inspection & Incident Reports Reviewed

1. `dashboard_validation_report.md`: Cross-screen parity validation on test date `2040-10-22`; flagged `Total Collection` difference (`1451.75` vs `900.00` on Collection Summary) due to semantic difference (Day/Owner Reconciliation includes cash, digital, debit, testing, expenses; Collection Summary excludes testing and expenses).
2. `developer_reset_verification_report.md`: Persisted audit log containing plaintext active Developer PIN (`223976`) generated by `FuelPro.Maintenance`.
3. `dev_login_diagnostic_report.md`: Documented historical test pollution where `SeedData` overwrote `%LOCALAPPDATA%\FuelPro\dev_credential.txt` during InMemory tests (subsequently mitigated via `FUELPRO_ENV=TEST` in `LocalCredentialFileService.cs`).
4. `sync_verification_report.md`: E2E GUID sync verification (`17 Jun 2026`, `RASHTRA-7598DA`).
5. `pyrosync_dsmqrpayments_delete_path_safety_audit.md` & `pyrosync_dsmqrpayments_syncguid_integrity_audit.md`: Confirmed `DsmQrPayments` production incident — `KANDHARE-PETROLEUM` has ~540,647 cloud rows sharing one `SyncGuid`, `uq_dsm_qr_payments_syncguid` failed/rolled back, and `SyncEngine` isolates `DsmQrPayments` locally via `LOCAL_RETAINED` while legacy clients continue hitting `42P10`.
6. `PILOT.md`: Pilot rollout notes for `v1.3.87` (`SyncTombstones`, `SyncChangeLogs.NeedsReview`/`ReviewReason`, `DsmUsers` offline columns).

---

## 4. Detailed Findings by Remediation Phase

### F-01: Permissive `USING (true)` / `WITH CHECK (true)` RLS on Operational Tables
- **Classification:** `VERIFIED`
- **Severity:** High
- **Evidence & Affected Files:**
  - `supabase_schema.sql` (lines 511–589)
  - `supabase_full_sync_migration.sql` (lines 136–170)
  - `supabase_dsm_setup.sql` (lines 82–147)
  - `supabase_dsm_phase1.sql` (lines 172–209)
  - `supabase_schema_update.sql` (lines 376–485)
  - `supabase_update_oil_def.sql` (lines 93–102)
  - `supabase_update_settings_managers.sql` (lines 38–99)
  - `supabase_dsm_qr_payments_migration.sql` (lines 31–43)
  - `supabase/migrations/20261209_station_security_additive_compatible.sql` (confirms operational tables intentionally left open for legacy Desktop sync)
- **Existing Behavior:** All core operational tables (`Shifts`, `DsmEntries`, `NozzleReadings`, `PaymentCollections`, `DebitEntries`, `TestingEntries`, `Expenses`, `CashDenominations`, `Settings`, `Creditors`, `CreditorRepayments`, etc.) have `FOR ALL USING (true) WITH CHECK (true)` granted to `public`/`anon`/`authenticated`. Meanwhile, newer security tables (`StationDevices`, `StationPairingCodes`, `StationPairingAttempts`, `SecurityRequestNonces`, `StationOperators`, `StationOperatorSessions`, `StationAuthRateLimits`, `StationOperatorAuthAudits`) are locked down to `service_role` only.
- **Recommended Correction:** Do **not** blindly drop existing policies on operational tables because legacy Desktop `SyncEngine` uses `anon` REST calls (`SupabaseHttpClient`). Design separate portal-scoped views/RPCs and portal RLS (`auth.uid()` + `portal_station_memberships`), plus plan staged migration of Desktop operational sync behind authenticated/device-signed gateways before tightening `anon` operational table policies.
- **Backward Compatibility Risk:** **CRITICAL** if existing operational RLS policies are removed prematurely — will immediately break all deployed Desktop clients and DSM PWA workflows.
- **Required Tests:** Authorization integration tests verifying portal JWTs can only read/write assigned stations, while legacy Desktop `anon` regression remains untouched until cutover.
- **Production Access / Approval Required:** **Yes** (explicit production compatibility sign-off before any live RLS cutover).

---

### F-02: Credential & Authentication-Sensitive Table Exposure (`Users`, `DsmUsers`, `StationOperators`)
- **Classification:** `VERIFIED`
- **Severity:** Critical
- **Evidence & Affected Files:**
  - `supabase_schema.sql` (lines 18–33, 542–543) — `public."Users"` (contains `PinHash`, `Username`, `Role`) has `FOR SELECT USING (true)` and `FOR ALL USING (true) WITH CHECK (true)`.
  - `supabase_dsm_phase1.sql` (lines 7–21, 184) — `public."DsmUsers"` has `FOR ALL USING (true) WITH CHECK (true)`.
  - `src/FuelPro.Sync/SyncEngine.cs` (lines 318, 5466, 11384) — `"Users"` remains in `SyncedTables` and is pushed via `PerformPushCoreAsync`.
  - `supabase/functions/dsm-auth-admin/index.ts` (lines 354–386) — reads `public."Users"` via `service_role` as fallback when `StationOperators` has no row.
  - `supabase/migrations/20261209_station_security_additive_compatible.sql` (lines 136–157, 223–246) — `StationOperators` is already locked to `service_role`.
- **Existing Behavior:** Any caller with the public `anon` key (including any browser bundle) can query `public."Users"` (exposing BCrypt `PinHash` values) and `public."DsmUsers"` across all stations. Note: `dsm-pwa` `AuthContext.tsx` (lines 58–70) currently queries `DsmUsers` directly using the authenticated DSM user's Supabase JWT.
- **Recommended Correction:**
  1. Ensure portal users (`Owner`/`Manager` via Supabase Auth) have **zero** access to `public."Users"` and `public."StationOperators"` (and restrict `public."Users"` from `authenticated` portal role immediately once portal role claims exist; keep `service_role` access for `dsm-auth-admin`).
  2. Restrict `DsmUsers` reads for `authenticated` to `AuthUserId = auth.uid()` (once verified compatible with all `dsm-pwa` flows) and block `Users` from portal roles.
  3. Keep `StationOperators` strictly `service_role`-only.
- **Backward Compatibility Risk:** High for `Users` if `anon` read/write is dropped before migrating Desktop sync away from direct `Users` table REST sync; Low for blocking `portal` authenticated roles from `Users` and `StationOperators`.
- **Required Tests:** RLS policy tests verifying portal `authenticated` user cannot `SELECT` from `Users`, `StationOperators`, or unrelated `DsmUsers`; `dsm-auth-admin` fallback and `dsm-pwa` `fetchProfileOutcome` continue working.
- **Production Access / Approval Required:** **Yes** (RLS policy changes require production approval).

---

### F-03: Unsafe Privileged Role Fallback in `UserRoleExtensions.ParseRole`
- **Classification:** `VERIFIED`
- **Severity:** Critical
- **Evidence & Affected Files:**
  - `src/FuelPro.Core/Common/Enums.cs` (lines 45–56)
  - Callers audited:
    - `src/FuelPro.Core/Models/User.cs` (lines 34–43: `ParsedRole`, `IsManager`, `IsOwner`, `IsDeveloper`)
    - `src/FuelPro.Core/Services/AuthService.cs` (lines 21–37)
    - `src/FuelPro.UI/ViewModels/LoginViewModel.cs` (lines 47–50)
    - `src/FuelPro.UI/Views/LoginView.xaml.cs` (lines 32–37: `CreateWindowForRole`, switch default `_ => new MainWindow()`)
    - `src/FuelPro.Sync/ComputerCapabilityService.cs` (lines 132, 141)
    - `src/FuelPro.Sync/DsmAuthAdminService.cs` (lines 290, 337, 368, 380, 398, 498)
    - `src/FuelPro.UI/ViewModels/DsmManagementViewModel.cs` (lines 1234–1235)
    - `src/FuelPro.UI/ViewModels/OpeningBalanceManagementViewModel.cs` (line 78)
- **Existing Behavior:** `ParseRole(string role)` maps `Admin`/`Manager`/`Operator` → `UserRole.Manager`, `Owner` → `UserRole.Owner`, and **returns `UserRole.Developer` for every other string** (including `null`, `""`, whitespace, `"Guest"`, `"PortalOwner"`, typos).
- **Recommended Correction:**
  - Add `UserRole.Unknown = 0` to `UserRole` enum.
  - Implement `TryParseRole(string? role, out UserRole parsedRole)` matching only explicit `"Admin"`, `"Manager"`, `"Operator"`, `"Owner"`, and `"Developer"` (case-insensitive, trimmed).
  - Update `ParseRole(string? role)` to return `UserRole.Unknown` for null, empty, whitespace, or unrecognized roles so callers fail closed (never granting Developer, Manager, or Owner privileges).
  - Audit `LoginView.CreateWindowForRole` (line 36) so `UserRole.Unknown` does not silently open `MainWindow` (Manager workspace).
- **Backward Compatibility Risk:** Low for valid accounts (`Admin`, `Manager`, `Operator`, `Owner`, `Developer` preserve exact mapping). Protects against privilege escalation from malformed DB rows.
- **Required Tests:** Focused unit tests covering valid roles (case variations, whitespace), `null`, `""`, whitespace, and unknown/malformed roles, plus `User`, `AuthService`, and `LoginView.CreateWindowForRole` fail-closed behavior.
- **Production Access / Approval Required:** No (safe local code change).

---

### F-04: Service-Role Key & Edge Function Security
- **Classification:** `PARTIALLY FIXED` / `VERIFIED`
- **Severity:** Medium (residual hardening items)
- **Evidence & Affected Files:**
  - `src/dsm-pwa/src/lib/supabase.ts`, `src/dsm-pwa/.env.example`, `.gitignore` — no `service_role` key in PWA bundle or tracked files.
  - `src/FuelPro.Sync/SyncConfigService.cs` (lines 261–266, 578, 616) — strips/prohibits `SupabaseServiceRoleKey`.
  - `supabase/functions/_shared/security.ts` (lines 110–400) — rejects client-supplied `service_role` keys (`FORBIDDEN_KEY`), verifies raw body SHA-256 + ECDSA P-256 signature + ±120s timestamp + atomic nonce before DB write, validates `station_id` header vs body.
  - `supabase/functions/station-device-admin/index.ts` (lines 88–100) — pre-existing uncommitted containment disables `auto_register_licensed_device` (`403 AUTO_REGISTRATION_DISABLED`).
  - `supabase/functions/dsm-auth-admin/index.ts` (lines 130–152) — unenrolled workstations (no `StationDevices` row) bypass ECDSA PoP and rely on `authenticateDsmAdminActor` (Developer JWT or rate-limited PIN against `StationOperators`/`Users`).
- **Recommended Correction:** Maintain current `service_role` isolation and `AUTO_REGISTRATION_DISABLED` containment. Do not alter existing Edge Function contracts in this phase; ensure any future Portal Edge Functions enforce JWT validation + `portal_station_memberships` authorization server-side.
- **Backward Compatibility Risk:** Low if unchanged; High if `dsm-auth-admin` unenrolled fallback is removed before all single-PC stations enroll keys.
- **Required Tests:** Existing `SecurityRemediationTests` and `WorkstreamCComputerAndSecurityTests`.
- **Production Access / Approval Required:** No (unless rotating secrets or redeploying Edge Functions, which requires approval).

---

### F-05: Missing Portal Identity Foundation (Phase 2)
- **Classification:** `VERIFIED`
- **Severity:** High (prerequisite for Client Portal)
- **Evidence & Affected Files:** `supabase/migrations/` contains no `portal_clients`, `portal_users`, `portal_station_memberships`, `portal_invitations`, or `station_subscriptions` tables.
- **Existing Behavior:** Only Desktop (`Users`, `StationOperators`), Device (`StationDevices`), and DSM mobile (`DsmUsers`) identities exist.
- **Recommended Correction:** Author an additive SQL migration creating `portal_clients`, `portal_users` (linked to `auth.users(id)`), `portal_station_memberships` (explicit `Owner`/`Manager` roles, active/revoked status, fail-closed checks), `portal_invitations` (token hash, expiry, revocation, single-use), and `station_subscriptions` keyed to canonical `UPPER(BTRIM(station_id))` — completely decoupled from `Users`, `StationOperators`, and `DsmUsers`.
- **Backward Compatibility Risk:** None (100% additive new tables; zero changes to Desktop or DSM authentication).
- **Required Tests:** SQL structure & authorization verification tests (role constraint checks, revocation immediacy, invitation expiry/revocation, cross-station denial).
- **Production Access / Approval Required:** **Yes** (before applying migration to production Supabase).

---

### F-06: EF Core Model, Snapshot, Migrations, & Runtime Repair Drift (Phase 3)
- **Classification:** `VERIFIED`
- **Severity:** High
- **Evidence & Affected Files:**
  - `src/FuelPro.Data/FuelProDbContext.cs`
  - `src/FuelPro.Data/Migrations/FuelProDbContextModelSnapshot.cs`
  - `src/FuelPro.Data/SqliteLegacySchemaEnsurer.cs`
  - `src/FuelPro.Data/SeedData.cs`
  - `src/FuelPro.Data/Migrations/20260626182136_AddP3ShinNvlAndCardSettlement.cs` (line 356)
- **Existing Behavior (9 Investigation Targets):**
  1. **`SyncTombstones`:** In `FuelProDbContext` (`DbSet<SyncTombstone>` + `OnModelCreating` lines 480–484) and created via raw SQL in `SqliteLegacySchemaEnsurer` (lines 83–95) and `SeedData` (lines 525–539), but **absent from `FuelProDbContextModelSnapshot.cs` and all EF migrations**.
  2. **`SyncChangeLogs`:** `NeedsReview` and `ReviewReason` are in `SyncChangeLog` model + runtime SQL (`SqliteLegacySchemaEnsurer` lines 60–63, `SeedData` lines 206–207), **absent from `ModelSnapshot` (lines 2439–2485) and EF migrations**.
  3. **`DsmUsers`:** `LocalPasswordHash`, `PendingSyncPasswordProtected`, `IsCloudAuthSynced` are in `DsmUser` model + `FuelProDbContext` (line 395) + runtime SQL (`SqliteLegacySchemaEnsurer` lines 74–80, `SeedData` lines 555–560), **absent from `ModelSnapshot` (lines 1314–1360) and EF migrations**.
  4. **`Settings`:** `StationSubtitle`, `StationAddress`, `StationContact`, `OilCompany`, `CustomLogoPath` exist in `Setting.cs` (lines 30–43) + `SeedData` (lines 52–56) + Supabase `20261219` migration, **absent from `ModelSnapshot` (lines 2178–2247) and EF migrations** (while `Shift1Manager..3`, `FuelRatesJson`, `TankDefinitionsJson`, `CollectionTypesJson`, `AppFeatureSettingsJson`, `PumpMappingsJson`, `PumpConnectionRulesJson` are in `ModelSnapshot` but originally added via `SeedData` raw SQL / later designer snapshots).
  5. **`PaymentCollections`:** `CollectionReduction` and `CollectionReductionRemark` exist in `PaymentCollection.cs` (lines 49–55), **absent from `ModelSnapshot` (lines 1795–1944) and EF migrations**.
  6. **`PaymentCollectionItems`:** `Otp` and `TransactionId` exist in `PaymentCollectionItem.cs` (lines 41–48) + `SeedData` (lines 60–61), **absent from `ModelSnapshot` (lines 1945–1980) and EF migrations**.
  7. **`CollectionTypes`:** `EnableMorning`, `EnableDay`, `EnableNight`, `HasOtp` exist in `CollectionTypeMaster.cs` (lines 67–133) + `SeedData` (lines 62–65), **absent from `ModelSnapshot` (lines 403–442) and EF migrations**.
  8. **`AgsTankStocks`:** `HasPhysicalDip` and `DipSource` exist in `AgsTankStock.cs` (lines 34–38) + `SeedData` (lines 66–67), **absent from `ModelSnapshot` (lines 204–243) and EF migrations**.
  9. **`PumpExpenses` Indexes:** `FuelProDbContext` (line 284), `20260626182136_AddP3ShinNvlAndCardSettlement` (lines 356–361), and `ModelSnapshot` (line 2107) declare `IX_PumpExpenses_ExpenseDate` as **UNIQUE**, whereas `SeedData.cs` (lines 444–447) explicitly runs `DROP INDEX IF EXISTS IX_PumpExpenses_ExpenseDate; CREATE INDEX IF NOT EXISTS IX_PumpExpenses_ExpenseDate ON PumpExpenses (ExpenseDate);` (**NON-UNIQUE**). Also note: `EF Core` `EnsureCreated()` creates `UNIQUE` index while `SeedData.InitializeAsync()` drops it to non-unique; an existing DB created by `EnsureCreated()` without `SeedData` has unique constraint, while `SeedData`-initialized DBs allow multiple rows per date!
- **Recommended Correction:** Do not rewrite historical migrations. Add an idempotent, guarded additive EF migration (checking `PRAGMA table_info` / `sqlite_master` like `20260619105954` / `20260626182136`) bringing `ModelSnapshot` into parity with `FuelProDbContext` and all models, after verifying `PumpExpenses` index intent in `PumpExpensesViewModel` / `SyncEngine` before aligning index uniqueness. Keep `SqliteLegacySchemaEnsurer` intact for legacy upgrade safety.
- **Backward Compatibility Risk:** Medium — if an additive EF migration runs `AddColumn` unconditionally on a DB where `SeedData`/`SqliteLegacySchemaEnsurer` already added the column via `ALTER TABLE`, `MigrateAsync()` will fail with `duplicate column name`. All `Up()` steps MUST guard against pre-existing columns/tables.
- **Required Tests:** Fresh-DB `MigrateAsync()`, `EnsureCreated()`, and legacy pre-populated SQLite file upgrade tests.
- **Production Access / Approval Required:** No (local SQLite migration; production Desktop DBs upgrade automatically via guarded migration).

---

### F-07: Station Identifier Naming, Casing, and Whitespace Inconsistencies (Phase 4)
- **Classification:** `VERIFIED`
- **Severity:** Medium
- **Evidence & Affected Files:**
  - PostgreSQL synced tables (`supabase_schema.sql`, `StationDevices`, `StationOperators`): use `"station_id"`, with `UPPER(BTRIM(station_id))` enforced via trigger/constraint in `20261209` on security tables only.
  - PostgreSQL DSM/PWA tables (`supabase_dsm_phase1.sql`, `supabase_dsm_setup.sql`): `DsmSubmissions`, `DsmNotifications`, `PumpNozzleConfig` use `"StationId"` (mixed/original casing); `DsmQrPayments` and `OpeningBalances` (`20261102_coordinated_schema_sync_migration.sql` lines 530–562) have both `"station_id"` and `"StationId"` kept identical by trigger (exact `TRIM`, not `UPPER`).
  - `src/FuelPro.Sync/SyncConfigService.cs` (line 305 vs 502/598): auto-generates lowercase `"pump-" + guid`, later normalizes to `.Trim().ToUpperInvariant()` on save.
  - `src/dsm-pwa/src/lib/stationConfig.ts` (lines 311–347): issues up to 4 sequential queries (`station_id` eq, `StationId` eq, `station_id` ilike, `StationId` ilike) to survive casing/column-name drift.
  - `src/FuelPro.Sync/SyncEngine.cs` & `SupabaseDsmService.cs` (lines 83, 124, 152): query `DsmSubmissions?StationId=eq.{settings.StationId}` (exact case!).
- **Recommended Correction:** Define a canonical station identity contract (`UPPER(TRIM(station_id))` for new portal/telemetry tables and canonical helper in C#), preserve existing operational column names (`station_id` vs `StationId`) to avoid breaking legacy clients, normalize auto-generated IDs to uppercase on creation, and ensure case-insensitive/trimmed matching where legacy rows may differ in case.
- **Backward Compatibility Risk:** High if columns are renamed or existing `StationId` values in live rows are mutated without coordinated migration. Low if normalization helper + additive portal constraints are used.
- **Required Tests:** Normalization & mapping tests covering lowercase/mixed-case/whitespace station IDs across `SyncConfigService`, `SyncIdMapping`, and portal schema helpers.
- **Production Access / Approval Required:** **Yes** (if backfilling casing on existing operational Supabase tables).

---

### F-08: Reporting & Accounting Parity — `DashboardViewModel` Drift (Phase 5)
- **Classification:** `VERIFIED`
- **Severity:** High
- **Evidence & Affected Files:**
  - Canonical services: `src/FuelPro.Core/Services/ReportService.cs`, `ReportReconciliationHelper.cs`, `DsmCalculationService.cs`, `DebtorRepaymentAccountingHelper.cs`, `SettlementWindowResolver.cs`, `DayTotalMdesReportBuilder.cs`.
  - Authoritative ViewModels: `DayTotalViewModel.cs`, `FinalCalculationViewModel.cs`, `OwnerDashboardViewModel.cs` (all delegate to `ReportService.CalculateDayReport` / `CalculateShiftReport` + `ReportReconciliationHelper`).
  - Divergent ViewModel: `src/FuelPro.UI/ViewModels/DashboardViewModel.cs` (lines 296–455).
- **Existing Behavior:**
  - `ReportService` + `ReportReconciliationHelper` handle `MergeConnectedPumpEntries`, Shift A/B/C, net fuel sales (`DsrTotalFuelAmount` excluding testing), `CollectionReduction`, `DynamicItemsTotal`, `PineLabsCard` deduplication, `SettledDebtorRepayments` / `Reconciliation_IncludeDebtorRepayment`, and Unified DSM `OilSale`/`DefSale`.
  - `DashboardViewModel.cs`:
    1. Sets `NightShift = null` (line 298) and skips Shift C (`if (!isTodayA && !isTodayB) continue;` line 337).
    2. Iterates raw unmerged `entries` without `MergeConnectedPumpEntries`.
    3. Builds `DsmEntryDto` (lines 376–397) omitting `CollectionReduction`, `SettledDebtorRepayments`, `IncludeSettledDebtorRepaymentsInCollection`, `OilSale`, `DefSale`, and `DynamicItemsTotal` shift-slot details.
    4. Sums `calc.GrossSales` (including testing) into `TodayTotalSale` (line 401), diverging from `OwnerDashboardViewModel` (`dayReport.TotalFuelAmount + dayReport.OtherCashTotal + dayReport.OilDefSalesTotal` or `DsrTotalFuelAmount`).
  - Meanwhile, `CollectionSummaryViewModel` vs `OwnerDashboardViewModel` `Total Collection` discrepancy in `dashboard_validation_report.md` is an intentional display scope difference (Collection Summary = cash + digital + credit; Day/Owner Reconciliation = `ActualCollection` including expenses/reductions/oil-def rules) that should be clearly documented.
- **Recommended Correction:** Refactor `DashboardViewModel` KPI computation to reuse canonical `ReportService` / `DsmCalculationService` rules (preserving Shift A/B/C, testing entries, collection reductions, settled debtor repayments, `OilSale`/`DefSale`, connected-pump reconciliation, and Unified DSM Entry Mode) and add focused parity comparison tests.
- **Backward Compatibility Risk:** Low–Medium (aligns Manager Dashboard KPIs with canonical Shift Total / Day Total / Owner Dashboard numbers; must verify existing `DashboardViewModel` bindings and `MorningShift`/`AfternoonShift`/`NightShift` UI cards).
- **Required Tests:** Parity unit tests comparing `DashboardViewModel` outputs against `ReportService.CalculateDayReport` across legacy, connected-pump, Shift A/B/C, Collection Reduction, Debtor Repayment, and Unified DSM scenarios.
- **Production Access / Approval Required:** No (local code + tests; manual WPF UI verification required by developer).

---

### F-09: Missing / Unsynchronized Cloud Data for Portal Reporting (Phase 6)
- **Classification:** `VERIFIED`
- **Severity:** Medium–High
- **Evidence & Affected Files:**
  - `FuelProfitMargins`: `src/FuelPro.Data/Services/FinancialCalculationService.cs` (lines 52–82); absent from `SyncEngine.SyncedTables` (lines 316–367), `PullTableOrder`, and `supabase_schema.sql`. Marked synced locally by `otherIgnoredLogs` in `SyncEngine.cs` (lines 4124–4131).
  - `OuterExpenses`: Explicitly skipped in `FuelProDbContext.CaptureChanges()` (line 548); absent from `SyncedTables`, `PullTableOrder`, and Supabase. Intentionally private/local Owner expense ledger.
  - `DsmQrPayments`: Excluded from `SyncedTables` and `PullTableOrder`; handled as `LOCAL_RETAINED` in `SyncEngine.cs` (lines 4113–4121). Cloud table has ~540,647 Kandhare rows sharing one `SyncGuid` without a unique index (`pyrosync_dsmqrpayments_syncguid_integrity_audit.md`). `dsm-pwa` does not query `DsmQrPayments`.
  - `TankCalibrationService.cs` (lines 1–165): Verified 10.5 KL table + BPCL 15 KL / 20 KL horizontal cylinder formulas exist in C# only; `AgsTankStocks` and `TankDailyStocks` sync raw `DipMm` and `ClosingStockLitres`/`ManualStock`, while calibration curves themselves are not in Supabase.
- **Recommended Correction:**
  - Document which P&L metrics can be computed in cloud vs require `FuelProfitMargins` sync (additive migration + sync opt-in if approved; keep `OuterExpenses` local-only unless Owner explicitly opts into encrypted/portal-private sync).
  - Keep `DsmQrPayments` `LOCAL_RETAINED` on Mitali/Desktop until Kandhare cloud duplicate `SyncGuid` remediation (`supabase/scripts/dsm_qr_payments_syncguid_remediation.sql`) + `dsm_qr_payments_delete_safeguard.sql` are executed on production.
  - Preserve exact C# `TankCalibrationService` formulas and expose calibrated volumes via synced `AgsTankStocks`/`TankDailyStocks` fields (or shared reference calibration table/pure TS port matching exact C# anchor + segment equations).
- **Backward Compatibility Risk:** Low for documentation/design; Critical if `DsmQrPayments` sync is re-enabled before cloud `SyncGuid` uniqueness is restored.
- **Required Tests:** `MitaliSyncIsolationTests` (currently 6 tests for `LOCAL_RETAINED`), plus calibration parity tests if ported.
- **Production Access / Approval Required:** **Yes** (for any `DsmQrPayments` cloud remediation or enabling new synced tables).

---

### F-10: Lack of Cloud Sync Telemetry Contract (Phase 7)
- **Classification:** `VERIFIED`
- **Severity:** Medium
- **Evidence & Affected Files:**
  - `supabase/migrations/20261209_station_security_additive_compatible.sql` (lines 1060–1101) — `check_and_heartbeat_station_device` only updates `StationDevices."LastSeen"`.
  - `src/FuelPro.Sync/SyncConfigService.cs` (lines 270–272) & `SyncEngine.cs` (lines 5428, 9622–9625) — `Sync.LastSyncTime` and `Sync.LastPullTime` live only in local SQLite `AppMeta`; `PendingRecords` and `NeedsReview` live only in local SQLite `SyncChangeLogs`.
- **Existing Behavior:** Cloud/Portal cannot distinguish an online idle/revoked PC whose heartbeat succeeded from a PC that successfully completed push/pull sync, nor see pending queue depth or `NeedsReview` conflicts.
- **Recommended Correction:** Design and add an additive `StationSyncTelemetry` table + `service_role` upsert RPC (`upsert_station_sync_telemetry`) + portal read contract (`station_id`, `machine_id`, `last_successful_sync_at`, `last_successful_pull_at`, `pending_changes`, `needs_review_count`, `desktop_version`, `status`, `updated_at`) without wiring Desktop `SyncEngine` yet (per Group 3/Phase 7 review restriction).
- **Backward Compatibility Risk:** None (100% additive cloud table/RPC).
- **Required Tests:** SQL constraint/upsert/station-normalization verification & telemetry contract tests.
- **Production Access / Approval Required:** **Yes** (to apply migration or deploy telemetry Edge Function changes).

---

### F-11: Plaintext Developer PIN Persistence in `FuelPro.Maintenance` & Remote Supabase Auth Config (Phase 8)
- **Classification:** `VERIFIED` (`FuelPro.Maintenance`) / `UNKNOWN` (Remote Supabase Auth/OTP/SMTP config)
- **Severity:** High
- **Evidence & Affected Files:**
  - `src/FuelPro.Maintenance/Program.cs` (lines 118–195)
  - `src/FuelPro.Core/Services/LocalCredentialFileService.cs` (lines 29–42)
  - `developer_reset_verification_report.md` (lines 16–27) — contains historical plaintext PIN `223976`.
  - `supabase/config.toml` — **absent from repository** (cannot inspect remote Supabase Auth OTP expiry, rate limits, SMTP, SMS provider, JWT settings, or redirect URLs locally).
- **Existing Behavior:**
  - `FuelPro.Maintenance` (`reset-dev`) prints the plaintext PIN to console, writes `dev_credential.txt` via `LocalCredentialFileService`, and writes `Active PIN: \`{targetPin}\`` into `developer_reset_verification_report.md` in the workspace root!
  - Remote Supabase Auth (Email, Phone OTP, SMS, SMTP, OTP expiry, JWT, Redirect URLs) is configured only in the hosted Supabase project dashboard (`UNKNOWN` offline).
- **Recommended Correction:**
  - Update `FuelPro.Maintenance/Program.cs` so `developer_reset_verification_report.md` and persistent logs **never** store plaintext PINs (record masked/redacted indicator and verification status only), avoid unnecessary persistent credential file writes (or keep strictly controlled one-time delivery with explicit opt-in / masked output while preserving the recovery flow), and add focused unit tests.
  - Note: Existing historical `developer_reset_verification_report.md` in repo root should be flagged for cleanup/rotation review.
  - Document live Supabase Auth verification checklist as `UNKNOWN` pending dashboard/CLI inspection.
- **Backward Compatibility Risk:** Low — preserves Developer PIN recovery and `AuthService` verification while removing plaintext persistence in reports/logs.
- **Required Tests:** Unit tests verifying reset report generation and logs contain no plaintext PIN while database hash update and `AuthService.LoginAsync` verification succeed.
- **Production Access / Approval Required:** **Yes** (to inspect/configure live Supabase Auth OTP/SMTP/JWT/Redirect URLs and decide on rotating any previously written Developer PIN).
