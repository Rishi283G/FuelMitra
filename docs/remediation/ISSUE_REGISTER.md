# PyroSync — Remediation Issue Register

**Baseline Date:** 2026-12-21  
**Scope:** Phases 0–8 across Desktop (`FuelPro.*`), DSM PWA (`src/dsm-pwa`), Edge Functions (`supabase/functions/`), and PostgreSQL/Supabase migrations.

---

## 1. Active / Open Issues (Require Remediation or Staged Design)

| ID | Phase | Area | Issue Summary | Classification | Severity | Planned Group | Prod Approval Required |
|---|---|---|---|---|---|---|---|
| `ISS-01` | 1.3 | C# Auth (`Enums.cs`) | `UserRoleExtensions.ParseRole` falls back to `UserRole.Developer` on null, empty, or unknown role strings. | VERIFIED | Critical | Group 2 | No |
| `ISS-02` | 8 | `FuelPro.Maintenance` | `reset-dev` persists plaintext active PIN into `developer_reset_verification_report.md` and writes `dev_credential.txt` unconditionally. | VERIFIED | High | Group 2 | Rotation check only |
| `ISS-03` | 3 | EF Core / SQLite Schema | Schema drift across `SyncTombstones`, `SyncChangeLogs`, `DsmUsers`, `Settings`, `PaymentCollections`, `PaymentCollectionItems`, `CollectionTypes`, `AgsTankStocks` between `FuelProDbContext`/`SeedData`/`SqliteLegacySchemaEnsurer` and `FuelProDbContextModelSnapshot.cs`/migrations. | VERIFIED | High | Group 3 | No |
| `ISS-04` | 3 | `PumpExpenses` Index | `FuelProDbContext` & `20260626182136` migration declare `IX_PumpExpenses_ExpenseDate` UNIQUE, while `SeedData.cs` drops and recreates it NON-UNIQUE. | VERIFIED | Medium | Group 3 | No |
| `ISS-05` | 4 | Station ID Consistency | Mixed `"station_id"` vs `"StationId"` columns in PostgreSQL; lowercase `"pump-..."` auto-generation in `SyncConfigService.cs` vs `UPPER(TRIM)` in security tables; exact-case `StationId=eq.` queries in `SupabaseDsmService`. | VERIFIED | Medium | Group 3 | If DB backfill needed |
| `ISS-06` | 5.4 | Reporting Parity (`DashboardViewModel`) | `DashboardViewModel` skips Shift `C`, skips `MergeConnectedPumpEntries`, omits `CollectionReduction`, `SettledDebtorRepayments`, `OilSale`/`DefSale`, and includes testing in `TodayTotalSale`. | VERIFIED | High | Group 4 | No |
| `ISS-07` | 1.1 | Operational Table RLS | Operational & DSM tables use `USING (true) WITH CHECK (true)` for `public`/`anon`/`authenticated` (required by legacy `anon`-key Desktop sync). | VERIFIED | High | Group 5 (Design + Staged Plan) | **Yes** |
| `ISS-08` | 1.2 | Credential Table RLS (`Users`, `DsmUsers`) | `public."Users"` (with `PinHash`) and `public."DsmUsers"` allow `USING (true)` reads/writes; `"Users"` remains in `SyncEngine.SyncedTables`. | VERIFIED | Critical | Group 5 (Design + Staged Plan) | **Yes** |
| `ISS-09` | 2 | Portal Identity Foundation | Missing `portal_clients`, `portal_users`, `portal_station_memberships`, `portal_invitations`, `station_subscriptions` tables and portal RLS. | VERIFIED | High | Group 5 (Additive Migration) | **Yes** (to apply) |
| `ISS-10` | 6.1–6.3 | Missing / Unsynchronized Data | `FuelProfitMargins` is not synced to Supabase; `OuterExpenses` is local-only; `DsmQrPayments` is `LOCAL_RETAINED` locally while Kandhare cloud duplicates block `uq_dsm_qr_payments_syncguid`; `TankCalibrationService` exists only in C#. | VERIFIED | Medium–High | Group 5 (Design) | **Yes** |
| `ISS-11` | 7 | Cloud Sync Telemetry | `StationDevices.LastSeen` only tracks heartbeat, not `LastSyncTime`, `LastPullTime`, `PendingRecords`, `NeedsReview`, or `DesktopVersion`. | VERIFIED | Medium | Group 5 (Schema/Contract Only) | **Yes** (to apply) |
| `ISS-12` | 8 | Supabase Remote Auth Config | No `supabase/config.toml` in repo; email/phone OTP, SMS, SMTP, OTP expiry, rate limits, JWT expiry, and redirect URLs cannot be verified locally. | UNKNOWN | Medium | Group 5 (Verification Checklist) | **Yes** |
| `ISS-13` | 1.4 | `dsm-auth-admin` Unenrolled Path | `dsm-auth-admin/index.ts` permits unenrolled single-PC stations (no `StationDevices` row) to authenticate via PIN without ECDSA device PoP. | VERIFIED | Medium | Group 5 (Document Compatibility) | **Yes** |

---

## 2. Issues Already Fixed (Committed or Pre-Existing Uncommitted Work)

| Ref | Area | What Was Already Fixed | Evidence |
|---|---|---|---|
| `FIX-01` | Station Device & Operator Auth RLS | `StationDevices`, `StationPairingCodes`, `StationPairingAttempts`, `SecurityRequestNonces`, `StationOperators`, `StationOperatorSessions`, `StationAuthRateLimits`, `StationOperatorAuthAudits` locked to `service_role`; ECDSA P-256 PoP + atomic nonces + scrypt PHC + rate limiting implemented. | `supabase/migrations/20261209_station_security_additive_compatible.sql`, `supabase/functions/_shared/security.ts` |
| `FIX-02` | Desktop `service_role` Removal | `SyncConfigService` clears and ignores `Sync.SupabaseServiceRoleKey`; `PairingBootstrapCrypto.IsPrivilegedServiceRoleKey` blocks service-role keys in pairing. | `src/FuelPro.Sync/SyncConfigService.cs`, `src/FuelPro.Sync/StationPairingService.cs` |
| `FIX-03` | DSM PWA Key Hygiene & Isolation | `src/dsm-pwa` uses only `VITE_SUPABASE_ANON_KEY`, Dexie v5 `stationId` scoping, `resetStationData`, and `fetchProfileOutcome` station pooling. | `src/dsm-pwa/src/lib/supabase.ts`, `db.ts`, `stationReset.ts`, `AuthContext.tsx` |
| `FIX-04` | License-Only Auto-Registration Containment | Uncommitted change disables `auto_register_licensed_device` (`403 AUTO_REGISTRATION_DISABLED`) and `register_licensed_station_device` fail-closed. | `supabase/functions/station-device-admin/index.ts`, `supabase/migrations/20261219_licensed_device_autoreg_and_owner_dsm.sql` |
| `FIX-05` | `DsmQrPayments` Local Retention (Mitali) | `DsmQrPayments` excluded from `SyncedTables` and `PullTableOrder`; pending logs marked `LOCAL_RETAINED` with `SyncedAt = NULL`. | `src/FuelPro.Sync/SyncEngine.cs` (lines 4113–4121), `tests/FuelPro.Tests/MitaliSyncIsolationTests.cs` |
| `FIX-06` | Reporting Safeguards (Shift/Day/MDES) | `ReportReconciliationHelper`, `DebtorRepaymentAccountingHelper`, `SettlementWindowResolver`, `DayTotalMdesReportBuilder`, and `ReconciledToPumpGuid` backfill/guard implemented across core services & print templates. | `src/FuelPro.Core/Services/ReportReconciliationHelper.cs`, `DebtorRepaymentAccountingHelper.cs`, `SettlementWindowResolver.cs`, `ReportService.cs` |
| `FIX-07` | Test Credential File Isolation | `LocalCredentialFileService` isolates to a temp directory when `FUELPRO_ENV=TEST`. | `src/FuelPro.Core/Services/LocalCredentialFileService.cs` (lines 12–16) |
| `FIX-08` | Tank Calibration Accuracy | `TankCalibrationService` implements exact 10.5 KL 198-point table + BPCL 15 KL / 20 KL horizontal cylinder + anchor points (uncommitted). | `src/FuelPro.Core/Services/TankCalibrationService.cs` |
| `FIX-09` | Owner DSM Approval & Oil/DEF Sale | Uncommitted changes allow `Owner` actor in `dsm-submission-admin`, add `OilSale`/`DefSale` columns, and add `UnifiedDsmEntryEnabled` / `Reconciliation_IncludeDebtorRepayment` toggles. | `supabase/functions/dsm-submission-admin/index.ts`, `src/FuelPro.Core/Models/DsmEntry.cs`, `AppFeatureSetting.cs` |
