# Phase 8 Report — Full Ecosystem Coordinated Regression

**Repository:** `d:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Branch:** `main`  
**Date:** 2026-12-24  
**Status:** **COMPLETED WITH CONDITIONS** *(Targeted Desktop, Sync/Telemetry, Security, Financial/Reporting, and DSM PWA builds/tests executed cleanly with **0 newly introduced failures**; 6 pre-existing `.NET` test failures, pre-existing DSM PWA ESLint errors, unexecuted Deno/PostgreSQL live tests, and manual WPF checks remain documented blockers.)*

---

## 1. Selection & Rationale of Regression Scope

Per §4, suites were selected across all ecosystem layers rather than running uncategorized tests blindly:
- **Group A — Desktop Startup, Migrations, StationId & Security (`7` suites):** Proves fresh seeding, legacy SQLite upgrades, `StationIdNormalizer`, `UserRole.Unknown` fail-closed guards, `FuelPro.Maintenance` non-plaintext resets, and computer-role isolation.
- **Group B — SyncEngine, Phase 6 Telemetry & Phase 7 Data (`8` suites):** Proves non-blocking telemetry, `DsmQrPayments` `LOCAL_RETAINED`, `OuterExpenses` isolation, `TankCalibrationService` strapping/BPCL parity, conflict/retry resilience, and multi-PC sync.
- **Group C — Reporting, Financial & Shift Continuity (`13` suites):** Proves Group 4 Dashboard parity, canonical `ReportService` / `DsmCalculationService` / `OptionB`, P&L calculations, Shift A/B/C continuity, Unified DSM mode, and debtor settlement boundaries.
- **Group D — Baseline Known-Failure & Live-Cloud Verification (`4` suites):** Explicitly re-verifies pre-existing baseline failures (`ConnectedPumpsReconciliationTests`, `DsmEntryPipelineTests`, `AgsInventoryTests`) and live-cloud skip (`DashboardValidationTest`) so zero failures are hidden or misclassified.
- **Group E — DSM PWA (`src/dsm-pwa/`):** Verifies station isolation, submission compatibility, Dexie v5, collection draft store, TypeScript compilation, Vite production bundle, and ESLint status.

---

## 2. Build & Execution Results Summary

### Build Verification
- **Desktop (`dotnet build FuelPro.sln --no-restore --verbosity minimal`):** **PASSED** — `0 Error(s)`, `44` pre-existing compiler/TFM warnings.
- **DSM PWA (`npm run build` / `tsc -b && vite build`):** **PASSED** — `exit 0` (`1842` modules transformed, `1.06s`).
- **DSM PWA (`npm run lint` / `eslint .`):** **PRE-EXISTING FAIL (`exit 1`)** — `342` problems (`330` errors, `12` warnings) in pre-existing PWA source (`src/dsm-pwa/` unmodified in Phases 6–9).

### Test Execution Inventory & Exact Counts

| Group / Layer | Target Suites | Passed | Failed | Skipped | Total | Status |
|---|---|---:|---:|---:|---:|---|
| **Group A (.NET Startup, DB & Security)** | `Group3DatabaseAndStationIdTests`, `AuthAndSeedingTests`, `OpeningBalanceMigrationTests`, `Group2RoleAndCredentialSecurityTests`, `SecurityRemediationTests`, `CredentialIsolationTests`, `WorkstreamCComputerAndSecurityTests` | **84** | **0** | **0** | **84** | **PASSED** |
| **Group B (.NET Sync, Telemetry & Phase 7)** | `Phase6SyncTelemetryTests`, `Phase7TankCalibrationAndMissingDataTests`, `MitaliSyncIsolationTests`, `Stage1ASyncReliabilityTests`, `DesktopSyncReliabilityTests`, `SyncConflictAndSettingsTests`, `SyncReliabilityAndTimestampFixesTests`, `MultiComputerArchitectureTests` | **125** | **1** | **0** | **126** | **1 PRE-EXISTING** |
| **Group C (.NET Reporting, Financial & Continuity)** | `Group4ReportingParityTests`, `FinancialPipelineIntegrationTests`, `ReportServiceTests`, `DsmCalculationServiceTests`, `OptionBFuelAccountingTests`, `Batch2OwnerDashboardAndProfitLossTests`, `Phase217UiConsistencyAndShiftCTests`, `UnifiedDsmEntryModeTests`, `UnifiedDsmReconciliationAndRepaymentTests`, `Dynamic3ShiftContinuityTests`, `MitaliShiftBOpeningRegressionTests`, `DebtorLedgerOperationalDateTests`, `DebtorReconciliationSeparationTests` | **182** | **0** | **0** | **182** | **PASSED** |
| **Group D (.NET Known-Failure & Skipped Baseline)** | `ConnectedPumpsReconciliationTests`, `DsmEntryPipelineTests`, `AgsInventoryTests`, `DashboardValidationTest` | **26** | **5** | **1** | **32** | **5 PRE-EXISTING, 1 SKIP** |
| **Desktop Subtotal (`A + B + C + D`)** | **32 targeted `.NET` test classes** | **417** | **6** | **1** | **424** | **0 New Failures** |
| **Group E (DSM PWA Vitest)** | `11` `.test.ts` files (`npm test`) | **156** | **0** | **0** | **156** | **PASSED** |

---

## 3. Failure Classification (All Failures Strictly Pre-Existing)

| Failed Test | Observed Mismatch | Root Cause & Source | Relation to Phases 6–9 |
|---|---|---|---|
| `SyncConflictAndSettingsTests.SettingsIdentity_DefaultCreation_StationSwitch_SwitchBack_AndRepeatedStartup_PreservesBothStations` | Expected starts with `"pump-"`, actual `"PUMP-2A63A92C3A14"` (`SyncConflictAndSettingsTests.cs:339`) | Group 3 (`ISS-05`) intentionally changed newly generated StationIds in `SyncConfigService.cs` to uppercase `PUMP-<HEX>`; this older test still asserts lowercase `"pump-"`. | **Pre-existing (Group 3 vs legacy test expectation); 0 impact from Phases 6–9.** |
| `ConnectedPumpsReconciliationTests.Test2_Shift45_TotalDsmShort_Equals_1235_44` | Expected `1235.44`, actual `7.19` (`ConnectedPumpsReconciliationTests.cs:261`) | Uncommitted pre-existing edits in `ReportService.cs:2028-2050` keep unmerged `primary.Mismatch` when `addedSeparately` evaluates `true` (`primary.TotalCollection > 0` with empty child payment rows). | **Pre-existing uncommitted diff (`ReportService.cs`); financial risk outside Phases 6–9.** |
| `DsmEntryPipelineTests.Verify_DsmEntry_EditEntry_Reopen_And_Save_Preserves_Reconciliation_And_Otp_Transactions` | Expected `7163`, actual `7100` (`DsmEntryPipelineTests.cs:1132`) | Pre-existing `DsmEntryViewModel.cs:250-253` counts only `500/200/100` notes for `Cash2`, dropping `50/10/Coins` when recalculating on edit. | **Pre-existing (`DsmEntryViewModel.cs`); medium legacy-edit risk.** |
| `AgsInventoryTests` (`Test_ShiftContinuityAndPropagationPipeline`, `Test_DailySummaryChronologicalMapping`, `Test_FuelTankerPurchases_FlowIntoReceipts`) | Shift receipt/stock attribution mismatches (`6000 vs 4000`, `8000 vs 0`, `0 vs 5000`) | Pre-existing uncommitted edits in `AgsInventoryService.cs` (`+73/-12` lines) altered tanker receipt shift binding between Shift B and Shift A. | **Pre-existing uncommitted diff (`AgsInventoryService.cs`); inventory risk before release.** |
| `DSM PWA npm run lint` | `342` ESLint findings (`330` errors, `12` warnings) | Pre-existing lint technical debt in `src/dsm-pwa/`. | **Pre-existing; 0 edits made to DSM PWA.** |

---

## 4. Blocked / Not Executable in Current Environment

1. **Supabase PostgreSQL Live / Staging Runtime Tests:** Not executed (production SQL execution is prohibited without approval; `DashboardValidationTest` skipped cleanly; `PyroSync_Client_Portal` `PG-00`–`PG-14` not executed here).
2. **Edge Function Deno Execution / Typecheck:** `deno` CLI is not installed on PATH in this environment; verified statically against `_shared/security.ts`.
3. **Client Portal Live Backend / Production Auth (`ISS-07`–`ISS-09`, `ISS-12`, `ISS-13`):** Blocked by unresolved Group 5 separation and adjacent portal Demo Mode (`PyroSync_Client_Portal`).
4. **Remaining `.NET` Test Files Outside Targeted 32 Classes & Manual WPF Runtime Launch:** Manual interactive WPF testing (`Rishi`) remains pending.

---

## 5. Compatibility & Release Blockers Identified

- **Preserved Safely:** Legacy `StationId` formats, deterministic UUID v5 `CreateCanonicalShiftGuid`, `DsmQrPayments` `LOCAL_RETAINED`, DSM PWA auth/submission/polling contracts, and legacy `SyncEngine` anonymous REST sync remain 100% compatible.
- **Release Blockers Before Installer / Production Rollout:**
  1. Resolve the 3 pre-existing financial/inventory diffs causing failures (`ReportService.cs`, `AgsInventoryService.cs`, `DsmEntryViewModel.cs`) and update stale test expectation (`SyncConflictAndSettingsTests.cs:339`).
  2. Complete manual Desktop WPF visual/functional acceptance (Groups 3 & 4 + `DashboardView` navigation decision).
  3. Complete Group 5 (`ISS-07`–`ISS-09`, `ISS-12`, `ISS-13`) before opening Portal access.
