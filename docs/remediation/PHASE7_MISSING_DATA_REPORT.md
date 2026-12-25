# Phase 7 Report — Missing & Unsynchronized Data (`ISS-10`) & Credential Exposure Audit

**Repository:** `d:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Branch:** `main`  
**Date:** 2026-12-24  
**Status:** **COMPLETED** *(Founder-approved non-sync/authoritative policies documented and enforced; zero unapproved synchronization paths enabled; `TankCalibrationService` + missing-data isolation tests added and verified `32/32` passing.)*

---

## 1. Summary of Decisions & Ownership Matrix

| Data Category | Local Storage & Usage | Approved Cloud/Sync Strategy | Reporting & Portal Limitation | Status |
|---|---|---|---|---|
| **A. `FuelProfitMargins`** | SQLite `FuelProfitMargins` ([FuelProfitMargin.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Core/Models/FuelProfitMargin.cs)); edited in `ProfitLossViewModel`; consumed by `FinancialCalculationService.GetMargin` (fallbacks: HSD=3.0, MS-I=4.0, MS-II=4.0, CNG=2.5). No `SyncGuid`, no `UpdatedAt`, no repository. | **Keep local-only** until station vs. organization ownership and natural-key (`EffectiveDate + FuelType`) cloud schema are approved. | **Incomplete in Portal:** Margin-dependent Portal P&L figures must be explicitly badged as incomplete / unavailable (never synthesized from defaults as authoritative). | **COMPLETED (Local-Only Approved)** |
| **B. `OuterExpenses`** | SQLite `OuterExpenses` ([OuterExpense.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Core/Models/OuterExpense.cs)); edited in `OuterExpensesViewModel` / `OwnerMainWindow`. Excluded from `FuelProDbContext.CaptureChanges` (`:469`) and `SyncEngine.SyncedTables`. | **Strictly local-only on Owner PC.** Never expose to Managers or Portal users. | **Explicit Distinction:** Portal Net Profit represents station-level profit excluding private Owner-local `OuterExpenses`, and must label that exclusion clearly. | **COMPLETED (Isolation Verified)** |
| **C. `DsmQrPayments`** | SQLite `DsmQrPayments` ([DsmQrPaymentEntry.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Core/Models/DsmQrPaymentEntry.cs)); unique local index on `SyncGuid`. Consumed by `DsmEntryCalculationBuilder` & `ReportService` (`DsmQrPaymentPrintDto`). | **Preserve `LOCAL_RETAINED`.** No sync re-enablement or historical Supabase duplicate cleanup without a separate approved production plan. | **Cross-PC & Portal Gap:** Cloud & secondary PCs receive aggregate payment totals on `DsmEntries`/`PaymentCollections`, while `DsmQrPayments` row-level attribution remains local unless later remediated. | **COMPLETED (`LOCAL_RETAINED` Preserved)** |
| **D. Tank Calibration** | Desktop [TankCalibrationService.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Core/Services/TankCalibrationService.cs) (`10.5 KL` 198-pt strapping table, `15.0 KL` BPCL DRG 381, `20.0 KL` BPCL DRG 382). Consumed by `AgsInventoryService`, `DayTotalViewModel`, `FinalCalculationViewModel`; calibrated `ClosingStockLitres`/`ManualStock` & `DipMm` sync in `AgsTankStocks` & `TankDailyStocks`. | **Keep Desktop calculations authoritative.** Do not add TypeScript/SQL calibration duplicates yet. | **Exact Synced Output Only:** Portal displays desktop-computed calibrated closing volumes (`ClosingStockLitres` / `ManualStock`); multi-tank stations sharing a `FuelType` remain limited by `TankDailyStock.FuelType` keying. | **COMPLETED (Parity Tests Passing)** |

---

## 2. Detailed Category Verification

### A. `FuelProfitMargins`
- **Schema & Code Path:** Defined in [FuelProDbContext.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Data/FuelProDbContext.cs#L54), created in migration `20260619105954_AddDsmPhase1Tables.cs:107-121`, seeded in [App.xaml.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.UI/App.xaml.cs#L881-L910), updated via [ProfitLossViewModel.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.UI/ViewModels/ProfitLossViewModel.cs#L682-L739).
- **Sync Behavior:** Not in `SyncEngine.SyncedTables` or `PullTableOrder`; local edits emit `SyncChangeLogs` rows that `SyncEngine` (`:4124-4131`) marks synced (`otherIgnoredLogs`) without uploading.
- **Implication:** Cloud P&L endpoints must not infer desktop fuel margins until ownership (station-level vs org-level) and an additive cloud migration (`SyncGuid`, `station_id`, `(station_id, EffectiveDate, FuelType)`) are separately approved.

### B. `OuterExpenses`
- **Privacy Boundary:** [OuterExpensesView.xaml](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.UI/Views/OuterExpensesView.xaml#L19) states *"Local-only owner expenses. Excluded from synchronization and manager screens."*
- **DbContext Enforcement:** `FuelProDbContext.CaptureChanges` ([FuelProDbContext.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Data/FuelProDbContext.cs#L469)) explicitly skips `OuterExpense` on insert, update, and delete, emitting zero `SyncChangeLog` and zero `SyncTombstone` rows. Verified in `Phase7TankCalibrationAndMissingDataTests.OuterExpenses_RemainStrictlyLocalOnly_NeverEmitSyncChangeLogsOrTombstones`.

### C. `DsmQrPayments` (`LOCAL_RETAINED`)
- **Historical Root Cause:** Production Supabase `DsmQrPayments` accumulated ~540,647 Kandhare rows sharing a single `SyncGuid` (`supabase/scripts/dsm_qr_payments_syncguid_remediation.sql`), blocking unique `SyncGuid` enforcement (`42P10`) and causing prior delete-path risk (mitigated by `trg_dsmqrpayments_prevent_mass_delete`).
- **Current Safeguard:** Excluded from `SyncedTables` and `PullTableOrder`; `SyncEngine` marks logs `IsSynced = 1, SyncedAt = NULL, RecordGuid = 'LOCAL_RETAINED'`. Preserved cleanly in both `MitaliSyncIsolationTests` (`6/6`) and `Phase7TankCalibrationAndMissingDataTests`.
- **Unresolved Pre-existing Test Note:** Legacy test `ClientSiteBugFixesTests.SyncEngine_GetPendingCountAsync_ReturnsActualUnsyncedLogs_WhenSyncDisabled` (`:2666-2708`) inserts 10 `DsmQrPayments` change logs and asserts `GetPendingCountAsync() == 10`, whereas current `SyncEngine.GetSyncedTablesPendingCountAsync` filters by `SyncedTables.Contains` and returns `0` (`MitaliSyncIsolationTests` intentionally excludes `DsmQrPayments`). Preserved untouched per Group/Phase boundaries.

### D. Tank Calibration (`TankCalibrationService` & `AgsInventoryService`)
- **Verified Rules ([TankCalibrationService.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Core/Services/TankCalibrationService.cs)):**
  - `10.5 KL` (`±0.05 KL`): 198-point strapping chart (`0..1980 mm`, piecewise linear interpolation).
  - `15.0 KL` (`±0.05 KL`): BPCL RE. DRG. `381` (`L = 4968 mm`, `R = 1000 mm`, exact `5 mm` anchors `0..100 mm`, circular-segment formula `100..2000 mm`).
  - `20.0 KL` (`±0.05 KL`): BPCL RE. DRG. `382` (`L = 6718 mm`, `R = 1000 mm`, exact `5 mm` anchors `0..100 mm`, circular-segment formula `100..2000 mm`).
  - Unsupported capacities and out-of-range dips (`< 0`, `> 1980/2000`, `NaN`, `Infinity`) return `false` without linear approximations.
- **Secondary Finding (Outside Calibration Math):** Pre-existing uncommitted modifications in `AgsInventoryService.cs` (`+73/-12` lines) currently cause all 3 tests in `AgsInventoryTests` (`Test_ShiftContinuityAndPropagationPipeline`, `Test_DailySummaryChronologicalMapping`, `Test_FuelTankerPurchases_FlowIntoReceipts`) to fail due to tanker-receipt shift attribution changes. `AgsInventoryService.cs` was not modified in Phase 7; this is classified separately as a pre-existing baseline failure in Phase 8.

---

## 3. Verification Results (`Phase7TankCalibrationAndMissingDataTests`)

Command: `dotnet test tests/FuelPro.Tests/FuelPro.Tests.csproj --no-build --filter "FullyQualifiedName~Phase7TankCalibrationAndMissingDataTests" --verbosity minimal`
- **Passed:** `32`, **Failed:** `0`, **Skipped:** `0`, **Total:** `32`.
  - Covers `IsSupportedCapacity`, `10.5 KL` chart & interpolation, `15.0 KL` DRG 381 anchors & half/full-cylinder checks, `20.0 KL` DRG 382 anchors & half/full-cylinder checks, boundary rejections & nonlinearity vs linear capacity ratio, `OuterExpenses` zero `SyncChangeLog`/`SyncTombstone` isolation, and `SyncedTables` exclusions (`FuelProfitMargins`, `OuterExpenses`, `DsmQrPayments`).

---

## 4. Historical Developer Credential Exposure Audit (No Secret Reproduction)

Per Requirement #4, an audit was conducted without inspecting live client databases or reproducing plaintext credentials:

1. **Root Artifact (`developer_reset_verification_report.md`):**
   - Exists in the repository root, dated `2026-07-11` (`Machine Name: ORION-PRIME`), recording an auto-generated plaintext Developer PIN from a local credential reset against `C:\Users\jadha\AppData\Local\FuelPro\fuelPro.db` and `dev_credential.txt`.
   - Because `developer_reset_verification_report.md` is tracked in Git history, that historical PIN value is exposed in the working tree and Git commit history.
2. **Current Code Fixes vs. Residual Seeded Default:**
   - Group 2 (`ISS-02`) updated [src/FuelPro.Maintenance/Program.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Maintenance/Program.cs) so new runs write a **redacted** verification report and remove `dev_credential.txt`.
   - However, [src/FuelPro.Data/SeedData.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Data/SeedData.cs#L1024-L1049) still seeds a hardcoded default Developer PIN on brand-new databases and writes it via `LocalCredentialFileService.WriteCredentialAsync` when no Developer account exists yet.
3. **Validity Determination & Controlled Rotation Recommendation:**
   - Whether the `2026-07-11` PIN remains active on `ORION-PRIME` or any client SQLite database **cannot be confirmed** without connecting to those live databases (prohibited by safety rules).
   - **Recommended Controlled Actions (Requires Explicit Approval):**
     1. Run the hardened `FuelPro.Maintenance` reset utility interactively on any developer/staging/live machine that may still carry either the `2026-07-11` reset PIN or the `SeedData.cs` default PIN, delivering the rotated one-time PIN securely out-of-band without persisting `dev_credential.txt`.
     2. Delete or redact `developer_reset_verification_report.md` in the workspace (and scrub Git history separately if repository history will ever be shared).
     3. Replace `SeedData.cs:1027` static PIN seeding with secure first-boot provisioning or `FuelPro.Maintenance` initialization in a future security PR.
