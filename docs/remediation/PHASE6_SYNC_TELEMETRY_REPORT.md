# Phase 6 Report — Cloud Sync Telemetry (`ISS-11`)

**Repository:** `d:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Branch:** `main`  
**Date:** 2026-12-24  
**Status:** **COMPLETED WITH CONDITIONS** *(Additive SQL migration, Edge Function endpoint, standalone `SyncTelemetryService`, and unit/integration tests implemented & verified; Desktop `SyncEngine.RunSyncCycleAsync` integration intentionally withheld pending Founder approval per Constraint #1, and Supabase migration/Edge Function deployment remain gated behind production approval.)*

---

## 1. Objective & Core Invariant

Introduce trustworthy, server-verified synchronization health telemetry that separates **network connectivity heartbeats** (`StationDevices.LastSeen`) from **confirmed data synchronization status** (`Recent`, `Delayed`, `Stale`, `Unknown`).

> **Core Invariant:** `StationDevices.LastSeen` proves only HTTP device reachability. It **never** determines `sync_status` or proves that sales, shift, or inventory records synchronized cleanly.

---

## 2. Investigation Findings Summary

1. **Local SQLite State (`AppMeta` & `SyncChangeLogs`):**
   - `Sync.LastSyncTime` and `Sync.LastPullTime` (plus per-table `Sync.LastPullTime.<Table>`) are persisted locally via `SyncConfigService.cs`, defaulting to `2026-01-01` when never synced.
   - `SyncEngine.GetSyncedTablesPendingCountAsync` and `GetNeedsReviewCountAsync` count `!IsSynced && !NeedsReview` and `!IsSynced && NeedsReview` filtered by `SyncEngine.SyncedTables`.
   - `SeedData.cs:1165` resolves `FuelPro.Data` assembly version (`1.0.0.0`) rather than `FuelPro.UI` (`1.3.100`).
2. **Existing Cloud State (`StationDevices`):**
   - `check_and_heartbeat_station_device` (`20261209_station_security_additive_compatible.sql:1033-1086`) updates only `"LastSeen"` and `"updated_at"`.
   - No `station_sync_telemetry` table, RPC, or telemetry Edge Function endpoint existed in `Mitali_Service_Station` (an unapplied draft `003_station_sync_telemetry.sql` referencing unapplied `portal_stations` existed only in adjacent `PyroSync_Client_Portal`).

---

## 3. Implemented Deliverables

### A. Additive Supabase Migration & Rollback
- **[supabase/migrations/20261224_station_sync_telemetry.sql](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry.sql)**
  - Creates `public.station_sync_telemetry` keyed cleanly by `UNIQUE (station_id, machine_id)` with canonical normalized `station_id` (`station_id = UPPER(BTRIM(station_id))`), `installation_id`, `device_role` (`Primary`/`Secondary`/`Tertiary`), `last_heartbeat_at`, `last_successful_sync_at`, `last_successful_push_at`, `last_successful_pull_at`, `pending_change_count`, `needs_review_count`, `desktop_version`, `sync_status` (`Recent`/`Delayed`/`Stale`/`Unknown`), `last_error_code`, `last_error_at`, `telemetry_reported_at`, and `updated_at`.
  - Deliberately avoids hard FK dependency on Group 5's unapplied `portal_stations` table so Phase 6 stays decoupled from Group 5.
  - Locks RLS to `service_role` only (`REVOKE ALL ... FROM PUBLIC, anon, authenticated`).
  - Adds `public.compute_station_sync_status(...)` (`IMMUTABLE`), evaluating strictly `GREATEST(last_successful_sync_at, last_successful_push_at, last_successful_pull_at)` against `NOW()` (default thresholds: `<= 30m` `Recent`, `<= 180m` `Delayed`, `> 180m` `Stale`, `NULL` `Unknown`) — **explicitly ignoring `last_heartbeat_at`**.
  - Adds `public.upsert_station_sync_telemetry(...)` (`SECURITY DEFINER`, `SET search_path = public, pg_temp`):
    - Verifies `public."StationDevices"` (`station_id`, `"MachineId"`, `"IsAuthorized"`, `"RevokedAt"`, `"Role"`), rejecting unregistered/cross-station machines (`TELEMETRY_MACHINE_NOT_REGISTERED`), revoked machines (`TELEMETRY_MACHINE_REVOKED_OR_INACTIVE`), and role mismatches (`TELEMETRY_DEVICE_ROLE_MISMATCH`).
    - Serializes retries via `pg_advisory_xact_lock` and applies monotonic `GREATEST` / `COALESCE` so failed sync telemetry reports (`NULL` timestamps + `last_error_code`) **never erase or regress** prior confirmed sync timestamps.
  - Adds `public.get_station_sync_telemetry_summary(...)` (`SECURITY DEFINER`, `service_role` only) so readers always evaluate staleness against current server `NOW()` for offline devices.
- **[supabase/migrations/20261224_station_sync_telemetry_rollback.sql](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry_rollback.sql)**
  - Clean reversible drop script (no existing operational tables modified).

### B. Secure Edge Function Endpoint
- **[supabase/functions/station-device-admin/index.ts](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/functions/station-device-admin/index.ts)**
  - Added action `"report_sync_telemetry"` under `verifyDeviceRequestPoP(req, env, "/functions/v1/station-device-admin", ALL_ACTIVE_ROLES)`.
  - Enforces raw-body SHA-256 + ECDSA P-256 Proof-of-Possession, timestamp skew (`±120s`), and replay-proof nonce consumption.
  - Ignores untrusted client-supplied station/machine/role values in favor of server-verified `device.stationId`, `device.machineId`, and `device.role`.
  - Validates ISO-8601 timestamps (`400 INVALID_TELEMETRY_TIMESTAMP`), non-negative integer counts (`400 INVALID_TELEMETRY_COUNT`), and strips unsafe characters from `desktop_version` and `last_error_code`.

### C. Standalone Opt-In C# Contract (`SyncTelemetryService`)
- **[src/FuelPro.Sync/SyncTelemetryService.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Sync/SyncTelemetryService.cs)**
  - Defines `SyncTelemetryStatus` (`Unknown`, `Recent`, `Delayed`, `Stale`), `SyncTelemetrySnapshot`, `SyncTelemetryReportOptions`, `ISyncTelemetryService`, `SyncTelemetryStatusEvaluator`, and `SyncTelemetryService`.
  - Reads local `AppMeta` (`Sync.LastSyncTime`, optional `Sync.LastPushTime`, `Sync.LastPullTime`) and `SyncChangeLogs` read-only, treats `2026-01-01` seed baseline as unconfirmed (`null`), sanitizes error strings (`SanitizeErrorCode` redacts JWTs/URLs/headers), resolves Desktop version cleanly without using `1.0.0.0`, and dispatches ECDSA-signed requests via `EdgeFunctionTransport.PostSignedAsync`.
  - Fail-safe & non-blocking: exceptions or HTTP rejections return `Result<SyncTelemetrySnapshot>.Fail(...)` without mutating `Sync.LastSyncTime`, `SyncChangeLogs`, or throwing.
  - **Wiring Hold Preserved:** `SyncEngine.cs` and `SyncEngine.RunSyncCycleAsync` were **not** modified; telemetry remains opt-in and isolated.

---

## 4. Acceptance Test Results (`Phase6SyncTelemetryTests` & Isolation)

Command: `dotnet test tests/FuelPro.Tests/FuelPro.Tests.csproj --no-build --filter "FullyQualifiedName~Phase6SyncTelemetryTests|FullyQualifiedName~MitaliSyncIsolationTests" --verbosity normal`
- **Passed:** `13`, **Failed:** `0`, **Skipped:** `0`, **Total:** `13` (`7/7` new Phase 6 tests + `6/6` `MitaliSyncIsolationTests`):
  1. `ValidAuthorizedDevice_ReportsSignedTelemetry_WithCanonicalStationAndCounts` — verified signed PoP headers, `STATION_ID` uppercase canonicalization, separate push/pull timestamps, `SyncedTables`-filtered pending/needs-review counts, and `Recent` status.
  2. `UnauthorizedOrCrossStationRejection_FailsSafelyWithoutMutatingLocalSyncState` — verified `403 TELEMETRY_MACHINE_NOT_REGISTERED` fails cleanly and leaves SQLite `AppMeta` intact.
  3. `FailedSyncTelemetryReport_DoesNotSynthesizeOrAdvanceSuccessfulTimestamps` — verified `2026-01-01` baseline + heartbeat + secret-bearing error yields `Unknown` sync status, `null` sync timestamps, and redacted `LastErrorCode`.
  4. `PushAndPullTimestamps_AreEvaluatedIndependentlyAndHeartbeatCannotMaskStaleness` — verified `Unknown`, `Recent`, `Delayed`, and `Stale` thresholds independently of heartbeat.
  5. `RepeatedRetryTelemetry_UsesUniqueNoncesAndProducesDeterministicPayload` — verified HTTP 503 failure followed by retry emits fresh nonces with identical payload.
  6. `TelemetryTransportException_DoesNotThrowOrBreakExistingSyncEngineBehavior` — verified simulated network `HttpRequestException` returns clean `Fail` and leaves `SyncEngine.GetPendingCountAsync()` unaffected.
  7. `Phase6MigrationAndEdgeFunction_EnforceServerSideDeviceAuthorizationAndNonHeartbeatStatus` — verified SQL RLS/RPC guards and Edge Function server-derived `device.stationId`/`device.machineId`/`device.role`.

---

## 5. Production Gate & Remaining Work

- **Not Executed Live (Production Approval Required):**
  - Applying `20261224_station_sync_telemetry.sql` to live/staging Supabase PostgreSQL.
  - Deploying updated `station-device-admin` Edge Function.
  - Wiring `SyncTelemetryService` into `SyncEngine.RunSyncCycleAsync` and separating persistent `Sync.LastPushTime` writes inside `SyncEngine` (held pending separate Founder approval).
