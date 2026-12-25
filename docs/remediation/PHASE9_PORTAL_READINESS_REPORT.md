# Phase 9 Report — Client Portal Readiness Assessment

**Target Repository:** `d:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Adjacent Portal Repository Inspected (Read-Only):** `D:\Projects\Pump_Automation\PyroSync_Client_Portal`  
**Date:** 2026-12-24  
**Overall Pilot Verdict:** **`NOT READY`**

---

## 1. Readiness Decision Summary

While Phases 0, 3, 4, 5.4 (Dashboard), 6 (Telemetry Foundation), and 7 (Data Policies & Calibration Parity) are implemented or verified locally, **the PyroSync ecosystem is `NOT READY` for a controlled Client Portal production pilot**.

Per Founder Decision #3, **Group 5 (`ISS-07`, `ISS-08`, `ISS-09`, `ISS-12`, `ISS-13`) remains separated and unimplemented** in `Mitali_Service_Station`. Declaring readiness before Portal identity/membership tables, credential-table isolation, RLS hardening, Edge Function cross-station fixes, Portal backend endpoints, and staging PostgreSQL validation exist would violate fail-closed security criteria.

---

## 2. Gate-by-Gate Readiness Evaluation

| Gate | Requirement Area | Status | Verified State & Explicit Blockers |
|---|---|---|---|
| **1. Security Readiness** | RLS, credential protection, Edge Function auth, secret hygiene | **`BLOCKED`** (`ISS-07`, `ISS-08`, `ISS-13`) | • **Pass:** Zero `service_role` keys in browser assets (`src/dsm-pwa/.env` verified `anon` only; `.env.local` has no Supabase keys; `EdgeFunctionTransport` blocks `service_role`); `UserRole.Unknown` fail-closed (`ISS-01`); `FuelPro.Maintenance` PIN redaction (`ISS-02`).<br>• **Blockers:** `public."Users"` (`PinHash`) & `public."DsmUsers"` keep `USING (true)` policies (`ISS-08`); operational/DSM tables keep broad `anon`/`authenticated` `USING (true)` (`ISS-07`); `dsm-submission-admin` lacks `v_sub."StationId" == device.stationId` check; `dsm-auth-admin` skips ECDSA PoP on unenrolled or NULL-SPKI rows (`ISS-13`); `20261209` migration omits `DROP POLICY` for `20261121` permissive policies on `StationDevices`/`StationPairingCodes` if `20261207` was skipped; historical plaintext PIN remains in tracked root [developer_reset_verification_report.md](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/developer_reset_verification_report.md) and static default in `SeedData.cs:1027`. |
| **2. Identity Readiness** | Approved Architecture (Decisions A–E) | **`NOT STARTED`** *(in `Mitali_Service_Station`)* (`ISS-09`, `ISS-12`) | • **Approved Design Recorded (Adjacent Repo):** [FOUNDER_DECISIONS_APPROVED.md](file:///D:/Projects/Pump_Automation/PyroSync_Client_Portal/FOUNDER_DECISIONS_APPROVED.md) locks station-level `station_subscriptions` + org billing rollup, inclusive `grace_period_ends_at`, Email+Password launch (mobile OTP deferred), last-Owner preservation + replacement-first governance, and separate Portal identities.<br>• **Blockers:** Draft SQL migrations (`001`–`003`) live only in [PyroSync_Client_Portal/docs/draft_migrations](file:///D:/Projects/Pump_Automation/PyroSync_Client_Portal/docs/draft_migrations) and are **not** in `Mitali_Service_Station/supabase/migrations/`; `accept_portal_invitation` & `complete_portal_ownership_transfer` RPCs remain unauthored; `PyroSync_Client_Portal` frontend is still in **Phase 1 Demo Mode**; `supabase/config.toml` missing (`ISS-12` live Auth/SMTP/JWT/redirect settings unverified). |
| **3. Reporting Readiness** | Canonical Desktop parity & missing-data disclosure | **`COMPLETED WITH CONDITIONS`** | • **Pass:** Group 4 `DashboardViewModel`/`DashboardView.xaml` aligned with `ReportService` (`24/24` parity tests + `16/16` integration + `62/62` canonical suite); `TankCalibrationService` verified (`32/32`); `OuterExpenses` strictly local-only; `FuelProfitMargins` & `DsmQrPayments` `LOCAL_RETAINED` limitations clearly defined.<br>• **Blockers:** Portal backend snapshot/query Edge Functions (`portal-snapshot-query`, `portal-snapshot-history`) do not exist yet; Desktop sibling [DsmPerformanceViewModel.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.UI/ViewModels/DsmPerformanceViewModel.cs) & [OwnerCalculationService.cs](file:///D:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Core/Services/OwnerCalculationService.cs) remain un-aligned; 2 pre-existing reporting/inventory diffs (`ReportService.cs` & `AgsInventoryService.cs`) fail baseline tests (`ConnectedPumpsReconciliationTests.Test2`, `AgsInventoryTests`). |
| **4. Operational & Telemetry Readiness** | Sync telemetry, device binding, migration & rollback safety | **`COMPLETED WITH CONDITIONS`** (`ISS-11` staged; `REQUIRES PRODUCTION APPROVAL`) | • **Pass:** [20261224_station_sync_telemetry.sql](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry.sql) + rollback script, hardened `report_sync_telemetry` endpoint, and standalone `SyncTelemetryService` verified (`13/13` tests; `StationDevices.LastSeen` strictly separated from sync status).<br>• **Blockers:** Migration not yet applied (`REQUIRES PRODUCTION APPROVAL`); `station-device-admin` not deployed (`REQUIRES PRODUCTION APPROVAL`); `SyncTelemetryService` not wired into `SyncEngine.RunSyncCycleAsync` (held per Founder Decision #1); `PyroSync_Client_Portal` staging PostgreSQL suite (`PG-00`–`PG-14`) unexecuted; Desktop manual WPF checks (Groups 3 & 4) pending. |

---

## 3. Compliance With Approved Identity & Governance Decisions (A–E)

Verified that **no work in Phases 6–9 contradicts** Founder Decisions A–E ([FOUNDER_DECISIONS_APPROVED.md](file:///D:/Projects/Pump_Automation/PyroSync_Client_Portal/FOUNDER_DECISIONS_APPROVED.md)):
- **Station-level subscriptions & `grace_period_ends_at`:** Preserved untouched as Portal backend/Group 5 scope; Phase 6 telemetry enforces station-level normalization (`UPPER(BTRIM(station_id))`) compatible with future Portal enforcement.
- **Email + Password Launch / Separate Identities:** Preserved; no Desktop `Users` or DSM `DsmUsers` identities were repurposed for Portal accounts.
- **Last-Owner Protection & Replacement-First Transfer:** Preserved untouched for Group 5 `001` + Stage 3A RPCs.
- **Zero Legacy `StationId` Global Rewrites:** Preserved; telemetry binds via canonical normalized `station_id` matching existing `StationDevices`.

---

## 4. Safe Sequence Required Before Controlled Pilot

1. **Pre-Release Desktop Stabilization (Current Repo):**
   - Triage and resolve the 3 pre-existing failing code diffs (`ReportService.cs`, `AgsInventoryService.cs`, `DsmEntryViewModel.cs`) + stale `SyncConflictAndSettingsTests.cs:339`.
   - Complete Founder manual WPF validation for Groups 3 & 4 (`DashboardView` + multi-expense dates).
   - Perform controlled Developer PIN rotation on any affected DBs and remove/redact root `developer_reset_verification_report.md`.
2. **Group 5 — Security & Portal Identity Implementation:**
   - Reconcile & add `001` (Portal identity/memberships/subscriptions + replacement-first transfer RPCs), `002` (reporting snapshots), and portal-facing RLS tightening (`Users`/`StationOperators`/`DsmUsers` blocked from Portal identities) into `supabase/migrations/`.
   - Fix `dsm-submission-admin` cross-station check and `dsm-auth-admin` unenrolled/NULL-SPKI ECDSA PoP gaps (`ISS-13`), verify hosted Auth/SMTP/OTP/redirect config (`ISS-12`), and add Edge Function read tests.
3. **Phase 6 Telemetry Activation (Staging -> Approved Prod):**
   - Apply `20261224_station_sync_telemetry.sql`, deploy `station-device-admin`, and separately approve wiring opt-in `SyncTelemetryService` calls + separate `Sync.LastPushTime` tracking into `SyncEngine` without blocking sync cycles.
4. **Staging Gate (`PG-00`–`PG-14` + Portal E2E):**
   - Switch `PyroSync_Client_Portal` off Demo Mode against staging Supabase, execute `PG-00`–`PG-14` PostgreSQL security & concurrency suite, verify Desktop-to-Portal P&L/DayTotal reconciliation parity (including explicit incomplete-margin and excluded-`OuterExpenses` badges), and obtain explicit Founder go-live sign-off before any production pilot invite.
