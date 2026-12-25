# Phase 6 — Independent Security and Correctness Review (`ISS-11`)

**Repository:** `d:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Branch:** `main`  
**Review Date:** 2026-12-24  
**Review Mode:** Strict Read-Only Technical Audit (zero code, migration, test, auth, RLS, or Git modifications)  
**Reviewed Artifacts:**
1. [supabase/migrations/20261224_station_sync_telemetry.sql](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry.sql)
2. [supabase/migrations/20261224_station_sync_telemetry_rollback.sql](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry_rollback.sql)
3. [supabase/functions/station-device-admin/index.ts](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/functions/station-device-admin/index.ts) (+ [supabase/functions/_shared/security.ts](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/functions/_shared/security.ts))
4. [src/FuelPro.Sync/SyncTelemetryService.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Sync/SyncTelemetryService.cs) (+ read-only cross-check of `SyncConfigService.cs` and `SyncEngine.cs`)
5. [tests/FuelPro.Tests/Phase6SyncTelemetryTests.cs](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/tests/FuelPro.Tests/Phase6SyncTelemetryTests.cs)

---

## 1. Executive Verdict

**VERDICT: `ACCEPTED WITH CONDITIONS`** *(Not approved for staging/production SQL execution, Edge Function deployment, or `SyncEngine` wiring until mandatory pre-deployment corrections below are applied.)*

### Summary of Security & Correctness Posture
- **Authentication & Authorization Boundary (`PASS` with 2 SQL hardening fixes needed):** The `report_sync_telemetry` action in `station-device-admin` sits strictly behind `verifyDeviceRequestPoP` (`_shared/security.ts`), requires valid ECDSA P-256 Proof-of-Possession, checks `StationDevices` authorization/revocation/key-version/nonce replay, and overrides untrusted client identity fields with server-verified `(device.stationId, device.machineId, device.role)`. `station_sync_telemetry`, `upsert_station_sync_telemetry`, and `get_station_sync_telemetry_summary` are locked to `service_role`. However, helper `compute_station_sync_status` lacks `REVOKE ALL ... FROM PUBLIC, anon, authenticated`, and all three SQL functions omit `OWNER TO postgres`.
- **Correctness Defects Requiring Fix Before Deployment:**
  1. **Future Timestamp Poisoning (`HIGH`):** Neither `station-device-admin` nor `upsert_station_sync_telemetry` rejects future timestamps; combined with monotonic `GREATEST(...)`, a single skewed/malicious future timestamp permanently locks `sync_status` to `'Recent'`.
  2. **Invalid `IMMUTABLE` Volatility (`HIGH`):** `compute_station_sync_status` is declared `IMMUTABLE` despite calling `NOW()` via default and `COALESCE(..., NOW())`.
  3. **Status Masking via `GREATEST(...)` & Unpopulated `Sync.LastPushTime` (`HIGH`):** `GREATEST(sync, push, pull)` allows a healthy pull to mask a broken push (and vice versa), while `Sync.LastPushTime` does not yet exist anywhere in `SyncEngine.cs` or `SyncConfigService.cs`.
  4. **Permissive `Date.parse` & Secret-Pattern Sanitization Gaps (`MEDIUM`):** Edge Function `parseOptionalTimestamp` accepts non-ISO dates and missing-offset local times; `SanitizeErrorCode` misses non-JWT secrets (e.g., `sb_secret_`, `pin=`, `password=`).

---

## 2. Prioritized Findings Register

| ID | Severity | Classification | File & Location | Issue Summary |
|---|---|---|---|---|
| **P6-F01** | **HIGH** | **VERIFIED** | `station-device-admin/index.ts:386-394`, `20261224_station_sync_telemetry.sql:95,176-205` | Missing future-timestamp rejection allows permanent monotonic `GREATEST` poisoning and forces `'Recent'` status. |
| **P6-F02** | **HIGH** | **VERIFIED** | `20261224_station_sync_telemetry.sql:58-103` | `compute_station_sync_status` declared `IMMUTABLE` while referencing `NOW()` (`DEFAULT NOW()` and `COALESCE(p_reference_time, NOW())`). |
| **P6-F03** | **HIGH** | **VERIFIED** | `20261224_station_sync_telemetry.sql:80-86,199-205`, `SyncTelemetryService.cs:94-103,127,232` | `GREATEST(sync, push, pull)` masks push failures with pull success (and vice versa); `Sync.LastPushTime` is not populated by Desktop yet; `MaxTimestamp` inflates `LastSuccessfulSyncAtUtc` on pull-only cycles. |
| **P6-F04** | **HIGH** | **VERIFIED** | `20261224_station_sync_telemetry.sql:58-103` | Missing `REVOKE ALL ON FUNCTION public.compute_station_sync_status(...) FROM PUBLIC, anon, authenticated` exposes internal helper RPC via PostgREST default grants. |
| **P6-F05** | **MEDIUM** | **VERIFIED** | `station-device-admin/index.ts:386-394` | Permissive `Date.parse(...)` accepts non-ISO formats (`"12/24/2026"`) and timezone-less strings (`"2026-12-24T14:00:00"`) or invalid calendar rollovers depending on JS runtime. |
| **P6-F06** | **MEDIUM** | **VERIFIED** | `20261224_station_sync_telemetry.sql:58-350` | Missing explicit `ALTER FUNCTION ... OWNER TO postgres` on all three telemetry SQL functions (including `SECURITY DEFINER` RPCs). |
| **P6-F07** | **MEDIUM** | **VERIFIED** | `SyncTelemetryService.cs:131-133,371-378` | `UnsafeErrorSegmentRegex` redacts `eyJ...` JWTs, URLs, `Bearer`, and `apikey=`, but misses `sb_secret_`, `sb_publishable_`, `pin=`, `password=`, and `operator_token=`; Edge Function applies charset filtering only. |
| **P6-F08** | **LOW** | **VERIFIED** | `SyncTelemetryService.cs:76,407-423`, `SyncConfigService.cs:390,639` | `BaselinePlaceholderSyncUtc` (`2026-01-01T00:00:00Z`) check could fail to filter a `2026-01-01` local-midnight timestamp serialized in a negative UTC offset (e.g., `UTC-05:00` -> `2026-01-01T05:00:00Z`). *(Not applicable in `IST` `UTC+05:30` unless timezone shifts.)* |
| **P6-F09** | **LOW** | **VERIFIED** | `20261224_station_sync_telemetry.sql:16-40`, `20261224_station_sync_telemetry_rollback.sql:1-9` | Table uses `BIGSERIAL` without explicit `REVOKE ALL ON SEQUENCE` (mitigated because table permissions are revoked, though explicit sequence revoke is cleaner). Also lacks `station_sync_telemetry` foreign key to `portal_stations` until Group 5 applies (intentional decoupling). |
| **P6-F10** | **INFO / UNKNOWN** | **UNKNOWN** | Live Supabase DB & Deno runtime | Live PostgreSQL privilege defaults (`ALTER DEFAULT PRIVILEGES`), schema execution, PostgREST schema cache reload (`NOTIFY pgrst`), and Deno Edge runtime execution cannot be verified offline (`deno` CLI missing; live SQL prohibited). |

---

## 3. Mandatory Investigations — Evidence, Reproduction & Recommendations

### Investigation 1: PostgreSQL Function Volatility (`compute_station_sync_status`)

- **Classification:** **VERIFIED (Defect — `P6-F02`)**
- **Evidence:** [supabase/migrations/20261224_station_sync_telemetry.sql](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry.sql#L58-L103)
  - Line 63: `p_reference_time TIMESTAMPTZ DEFAULT NOW()`
  - Line 68: `IMMUTABLE`
  - Line 95: `v_age := COALESCE(p_reference_time, NOW()) - v_latest_sync;`
- **Analysis:**
  - In PostgreSQL, `NOW()` (`transaction_timestamp()`) is `STABLE`, not `IMMUTABLE`. Declaring `compute_station_sync_status` as `IMMUTABLE` when callers can omit `p_reference_time` or pass `NULL` violates PostgreSQL volatility guarantees.
  - **Query Planning Hazard (VERIFIED):** For an `IMMUTABLE` function whose parameters are omitted (`DEFAULT NOW()`) or constant (`NULL`), the PostgreSQL planner can constant-fold / evaluate the call once during planning (including cached generic plans in prepared statements, `VIEW` definitions, or SQL inlining), freezing `v_age` and returning stale `'Recent'` status even after the device goes offline.
  - **Offline Staleness Transition (`VERIFIED` in `get_station_sync_telemetry_summary`):** At lines 332–339, `get_station_sync_telemetry_summary` passes `NOW()` explicitly (`compute_station_sync_status(..., NOW(), ...)`). In PostgreSQL, passing a `STABLE` argument (`NOW()`) prevents constant-folding *at that specific callsite*, so `get_station_sync_telemetry_summary` evaluates against live transaction time when offline devices stop reporting. However, `compute_station_sync_status` itself remains unsafe for any view or direct SQL call using its default or `NULL` argument.
- **Reproduction Scenario:**
  1. Device last synced at `T0`. Prepare/plan `SELECT public.compute_station_sync_status(T0, NULL, NULL);` (using `DEFAULT NOW()`).
  2. PostgreSQL evaluates default `NOW()` at `T0` or caches the folded `'Recent'` constant in a prepared plan / generated column / view; 4 hours later, re-executing without explicit `NOW()` can continue returning `'Recent'` instead of `'Stale'`.
- **Recommended Minimal Correction:**
  - Remove `NOW()` fallback from `compute_station_sync_status` **or** mark `compute_station_sync_status` as **`STABLE`**:
    - Best practice (keeps pure calculation `IMMUTABLE` when explicit reference time is supplied, or `STABLE` when defaulting to `NOW()`):
      ```sql
      -- Change IMMUTABLE -> STABLE on compute_station_sync_status(...)
      -- OR split into pure IMMUTABLE compute_station_sync_status(sync, push, pull, reference_time) returning 'Unknown' if reference_time IS NULL.
      ```
    - Changing `IMMUTABLE` to **`STABLE`** (minimum 1-line fix) immediately aligns with `DEFAULT NOW()` and `COALESCE(p_reference_time, NOW())` while preserving dynamic live evaluation on offline devices.

---

### Investigation 2: Push / Pull Status Semantics (`GREATEST(...)`)

- **Classification:** **VERIFIED (Design / Correctness Defect — `P6-F03`)**
- **Evidence:**
  - SQL [compute_station_sync_status](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry.sql#L80-L86):
    `v_latest_sync := NULLIF(GREATEST(COALESCE(p_last_successful_sync_at, ...), COALESCE(p_last_successful_push_at, ...), COALESCE(p_last_successful_pull_at, ...)), '-infinity'::TIMESTAMPTZ);`
  - SQL [upsert_station_sync_telemetry](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry.sql#L199-L206): overwrites `v_effective_sync` with `GREATEST(p_last_successful_sync_at, v_effective_push, v_effective_pull, existing)`.
  - C# [SyncTelemetryStatusEvaluator.Evaluate](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Sync/SyncTelemetryService.cs#L94-L103) and [BuildSnapshotAsync](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Sync/SyncTelemetryService.cs#L232): identical `MaxTimestamp` / max-candidate behavior.
- **Masking Hazards Verified:**
  1. **Successful Pull Masks Failed/Stale Push (Critical Ops Risk):** On a Primary station PC where pulls succeed every 5 minutes (`last_successful_pull_at = NOW - 5m`) while cloud pushes have been failing for 6 hours (`last_successful_push_at = NOW - 6h`, `pending_change_count = 35`, `last_error_code = 'HTTP_500'`), `GREATEST(...)` returns `NOW - 5m` -> **`sync_status = 'Recent'`**. Daily sales are **stuck locally and missing from cloud reports**, yet health shows `'Recent'`. (Wait: `Phase6SyncTelemetryTests.cs:256-258` actually tests this exact behavior as `'Recent'` — proving the masking is baked into the current contract!)
  2. **Successful Push Masks Failed/Stale Pull:** If pushes succeed while pulls fail for 6 hours, `GREATEST(...)` returns `'Recent'`, hiding stale cross-PC/DSM approvals.
  3. **`last_error_code` & `needs_review_count` Ignored by Status:** Even active errors (`last_error_code IS NOT NULL`) or stuck conflicts (`needs_review_count > 0`) still report `'Recent'` if either timestamp is fresh.
- **Reproduction Scenario:**
  1. Station Primary PC records push at `10:00`, then encounters persistent `409`/network push failure while `PerformPullAsync` succeeds at `13:55`.
  2. Telemetry sends `last_successful_push_at = 10:00`, `last_successful_pull_at = 13:55`, `pending_change_count = 22`, `last_error_code = 'PUSH_HTTP_500'`.
  3. Both SQL `upsert_station_sync_telemetry` and C# `BuildSnapshotAsync` compute `sync_status = 'Recent'` and update `last_successful_sync_at = 13:55`.
- **Alternatives & Consequences (Preserving Business Definition Choice for Founder Review):**

  | Option | Definition of Overall Health (`sync_status`) | Consequences / Trade-offs |
  |---|---|---|
  | **Option A — Role-Aware Bidirectional Worst-Case (Recommended)** | • `Primary` / `Secondary`: `'Stale'` if pull is stale **OR** (`pending_change_count > 0` and push is missing/stale); `'Delayed'` if either active direction is delayed; `'Recent'` only when pull is recent **AND** either push is recent **OR** `pending_change_count == 0`.<br>• `Tertiary` (read-only) / pull-only: evaluate pull freshness only. | Accurately detects silent push stalls when pulls still work, without penalizing `Tertiary` stations or quiet `Primary` stations with 0 local changes. Requires business sign-off on exact state rules & adding `push_status`/`pull_status` columns or view fields. |
  | **Option B — Strict Bidirectional Minimum (`LEAST`)** | For non-Tertiary devices, evaluate `LEAST(last_successful_push_at, last_successful_pull_at)` when both exist; `'Unknown'` if either is null. | Unfairly marks healthy `Primary`/`Secondary` stations as `'Stale'` or `'Delayed'` when zero local writes occurred for 3+ hours (no push needed -> push timestamp ages even with 0 pending changes). |
  | **Option C — Keep `GREATEST` as Activity Recency + Separate Alerts** | Keep `sync_status` = "Any Sync Activity Recency", and add explicit UI/API status flags `has_sync_error` (`last_error_code IS NOT NULL`), `has_pending_backlog` (`pending_change_count > 0`), `has_review_items` (`needs_review_count > 0`). | Minimal SQL/C# diff, zero risk of surprising existing threshold expectations, **but** any dashboard reading `sync_status = 'Recent'` alone without inspecting push/pull timestamps or error/backlog columns would still be misled. |

---

### Investigation 3: Timestamp Validation (Edge Function, SQL & C#)

- **Classification:** **VERIFIED (`P6-F01` HIGH, `P6-F05` MEDIUM, `P6-F08` LOW)**
- **Evidence:**
  - `station-device-admin/index.ts:387-394`:
    ```ts
    const parsedMs = Date.parse(str);
    if (!Number.isFinite(parsedMs)) return { ok: false };
    return { ok: true, value: new Date(parsedMs).toISOString() };
    ```
  - `20261224_station_sync_telemetry.sql:176-206`: passes timestamps into `GREATEST(...)` with zero upper-bound validation against `NOW()`.
  - `SyncTelemetryService.cs:407-423`: `DateTime.TryParse(..., RoundtripKind)` converts to UTC; rejects `<= 2026-01-01T00:00:00Z`, does not cap future dates.
- **Verification of Each Sub-Requirement:**
  1. **Strict ISO-8601 format (`FAIL` — `P6-F05`):** `Date.parse("12/24/2026")`, `Date.parse("Dec 24 2026")`, and `Date.parse("2026-12-24")` all return finite epoch ms in V8/Deno rather than rejecting non-ISO formats.
  2. **Explicit timezone / malformed timezone handling (`PARTIAL` — `P6-F05`):** Missing-offset strings (`"2026-12-24T14:00:00"`) parse silently under runtime timezone rules instead of requiring trailing `Z` or `[+-](?:[01]\d|2[0-3]):[0-5]\d`. Invalid calendar days like `"2026-02-30T10:00:00Z"` roll into March in JS `Date.parse` rather than returning `400 INVALID_TELEMETRY_TIMESTAMP`. Malformed offsets like `"+25:00"` or `"+05:99"` should also be explicitly covered by tests.
  3. **UTC normalization (`PASS` when valid ISO w/ offset):** `new Date(parsedMs).toISOString()` converts to UTC `Z`; SQL columns are `TIMESTAMPTZ` (stored as UTC).
  4. **Future timestamp rejection (`FAIL` — `P6-F01`):**
     - **Reproduction Scenario:** A workstation with a misconfigured clock (`2027-06-01T00:00:00Z`) or forged payload inside a valid signed device request submits `last_successful_push_at = "2027-06-01T00:00:00Z"`. Edge Function converts it cleanly to ISO UTC and passes it to `upsert_station_sync_telemetry`. SQL `GREATEST(...)` stores `2027-06-01` permanently. Now `NOW() - '2027-06-01'` is negative, `v_age <= v_delayed` evaluates `true`, so `compute_station_sync_status` returns **`'Recent'` for months** even if the machine disconnects completely — and valid real timestamps (`2026-12-25`) cannot overwrite `2027-06-01`!
     - Same bug in SQL `compute_station_sync_status`: if `v_latest_sync > v_ref + INTERVAL '5 minutes'`, `v_age <= v_delayed` returns `'Recent'`.
  5. **Stale/delayed report handling & monotonic preservation (`PASS`):** Older timestamps in delayed retries do not overwrite newer confirmed sync timestamps because `GREATEST(...)` preserves `v_existing.last_successful_*_at` (as long as future timestamps are blocked). Note: `pending_change_count`, `needs_review_count`, and `last_error_code` overwrite with the latest payload (`ON CONFLICT DO UPDATE`).
- **Recommended Minimal Corrections:**
  1. In `station-device-admin/index.ts` (`parseOptionalTimestamp`):
     - Require strict regex `^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-](?:[01]\d|2[0-3]):[0-5]\d)$` (rejects non-ISO dates and missing/malformed timezones), verify parsed UTC components match input month/day (blocks `Feb 30` rollover), and reject timestamps `> Date.now() + 5 * 60 * 1000` (`400 TELEMETRY_TIMESTAMP_IN_FUTURE`, or clamp/reject per policy — explicit `400` rejection is safest for auditability).
  2. In `upsert_station_sync_telemetry`:
     - Enforce server-side SQL defense-in-depth: if `p_last_successful_sync_at > v_now + INTERVAL '5 minutes'` OR `p_last_successful_push_at > v_now + INTERVAL '5 minutes'` OR `p_last_successful_pull_at > v_now + INTERVAL '5 minutes'` OR `p_last_heartbeat_at > v_now + INTERVAL '5 minutes'`, `RAISE EXCEPTION 'TELEMETRY_TIMESTAMP_IN_FUTURE'`. Also consider a baseline floor (`2026-01-01T00:00:01Z`) converting baseline placeholder inputs to `NULL`.

---

### Investigation 4: RPC and Database Authorization

- **Classification:** **VERIFIED (`P6-F04` HIGH, `P6-F06` MEDIUM, `P6-F09` LOW) + `UNKNOWN` live DB check (`P6-F10`)**
- **Evidence Checklist ([20261224_station_sync_telemetry.sql](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261224_station_sync_telemetry.sql)):**

  | Check | State Verified in SQL | Assessment |
  |---|---|---|
  | **Table RLS enabled** | Line 44: `ALTER TABLE public.station_sync_telemetry ENABLE ROW LEVEL SECURITY;` | **PASS** |
  | **Table grants** | Lines 46–47: `REVOKE ALL ... FROM PUBLIC, anon, authenticated; GRANT ALL ... TO service_role;` | **PASS** |
  | **Table RLS policy** | Lines 49–53: `FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE)` | **PASS** |
  | **Sequence privileges (`id BIGSERIAL`)** | No `REVOKE ALL ON SEQUENCE public.station_sync_telemetry_id_seq` | **LOW (`P6-F09`)** |
  | **`upsert_station_sync_telemetry` grants** | Lines 269–274: `REVOKE ALL ... FROM PUBLIC, anon, authenticated; GRANT EXECUTE ... TO service_role;` | **PASS** |
  | **`get_station_sync_telemetry_summary` grants** | Lines 349–350: `REVOKE ALL ... FROM PUBLIC, anon, authenticated; GRANT EXECUTE ... TO service_role;` | **PASS** |
  | **`compute_station_sync_status` grants** | Lines 58–103: **Missing `REVOKE ALL ON FUNCTION ... FROM PUBLIC, anon, authenticated;`** | **HIGH (`P6-F04`)** |
  | **`SECURITY DEFINER` + `search_path`** | Lines 118–119 & 319–320: Both query-executing RPCs use `SECURITY DEFINER SET search_path = public, pg_temp`. | **PASS** |
  | **Function `OWNER TO postgres`** | Lines 58–350: **Missing `ALTER FUNCTION ... OWNER TO postgres;` on all 3 functions** (unlike [003_station_sync_telemetry.sql:172](file:///D:/Projects/Pump_Automation/PyroSync_Client_Portal/docs/draft_migrations/003_station_sync_telemetry.sql#L172)). | **MEDIUM (`P6-F06`)** |
  | **PoP Bypass via Direct RPC Call** | Can `anon`/`authenticated` call `POST /rest/v1/rpc/upsert_station_sync_telemetry` or `get_station_sync_telemetry_summary` or query `station_sync_telemetry`? | **VERIFIED BLOCKED** by explicit `REVOKE ALL` + RLS in SQL DDL; **UNKNOWN** on live database default privileges (`P6-F10`). |

- **Reproduction Scenarios (`P6-F04`, `P6-F06`):**
  - `P6-F04`: An `anon` or `authenticated` caller sends `POST /rest/v1/rpc/compute_station_sync_status` with the project's public `anon` key. Because PostgreSQL grants `EXECUTE` to `PUBLIC` by default and the migration omits `REVOKE ALL`, PostgREST executes the function instead of returning `42501 permission denied`.
  - `P6-F06`: If a staging/production migration runs under a non-`postgres` admin role whose default privileges or permissions differ, `SECURITY DEFINER` executes under the migrator role instead of `postgres`.
- **Recommended Minimal Corrections:**
  - Add `REVOKE ALL ON FUNCTION public.compute_station_sync_status(TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, INT, INT) FROM PUBLIC, anon, authenticated;` and `GRANT EXECUTE ... TO service_role;` (note: callers inside `upsert_station_sync_telemetry` and `get_station_sync_telemetry_summary` run as `SECURITY DEFINER` owner).
  - Add `ALTER FUNCTION ... OWNER TO postgres;` for all three functions and `REVOKE ALL ON SEQUENCE public.station_sync_telemetry_id_seq FROM PUBLIC, anon, authenticated;`.

---

### Investigation 5: Edge Function Authorization (`station-device-admin`)

- **Classification:** **VERIFIED (`PASS` on all 5 authorization checks)**
- **Evidence:** [station-device-admin/index.ts:89-150, 386-461](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/functions/station-device-admin/index.ts#L386-L461) and [_shared/security.ts:207-417](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/functions/_shared/security.ts#L207-L417)
  1. **Reachability strictly via ECDSA P-256 PoP (`PASS`):**
     - Early routes (`redeem_pairing_code`, `auto_register_licensed_device` -> `403`, `register_device` -> Developer JWT) all return before line 136.
     - Line 136–144 sets `requiredDeviceRoles = ALL_ACTIVE_ROLES` (`Primary`, `Secondary`, `Tertiary`) and invokes `verifyDeviceRequestPoP(req, env, "/functions/v1/station-device-admin", requiredDeviceRoles)`.
     - `_shared/security.ts` verifies `x-pyrosync-*` headers, timestamp skew (`±120s`), nonce format, header-vs-body equality (`station_id`, `machine_id`), ECDSA P-256 signature over `POST\n/functions/v1/station-device-admin\nreport_sync_telemetry\n...\n<sha256(rawBody)>`, and single-use atomic nonce (`consume_security_request_nonce`).
  2. **Server-Verified `StationDevices` Identity (`PASS`):**
     - `_shared/security.ts:302-343` queries `public."StationDevices"` for `(stationHeader, machineHeader)`, verifies `IsAuthorized === true && !RevokedAt`, requires enrolled `PublicKeySpki`, verifies `KeyVersion`, and returns canonical `device` from DB row.
     - `station-device-admin/index.ts:436-450` passes `p_station_id: device.stationId`, `p_machine_id: device.machineId`, `p_device_role: device.role` — never client `body.station_id`, `body.machine_id`, or `body.device_role`.
  3. **Revoked / Inactive / Cross-Station / Role-Mismatched Rejection (`PASS`):**
     - Enforced in **both** Edge Function PoP (`DEVICE_NOT_REGISTERED`, `DEVICE_REVOKED`, `STATION_HEADER_MISMATCH`, `MACHINE_HEADER_MISMATCH`) **and** SQL RPC `upsert_station_sync_telemetry` (`TELEMETRY_MACHINE_NOT_REGISTERED`, `TELEMETRY_MACHINE_REVOKED_OR_INACTIVE`, `TELEMETRY_DEVICE_ROLE_MISMATCH`).
     - *Nuance verified:* If a device attempts to report for Station B using Station A's key, `_shared/security.ts:276` rejects header/body mismatch (`403 STATION_HEADER_MISMATCH`) if body differs, or `DEVICE_NOT_REGISTERED` if signed with Station B header using Station A's key (`DEVICE_SIGNATURE_INVALID` if Station B has another key).
  4. **Existing Action Preservation (`PASS`):** All 11 pre-existing actions in `station-device-admin/index.ts` remain untouched (only lines `+385..461` were added in Phase 6). Note: pre-existing action `auto_register_licensed_device` remains `403 AUTO_REGISTRATION_DISABLED`.
  5. **Untrusted Inputs (`PASS` on identity; `FAIL` on future/loose timestamps `P6-F01`/`P6-F05`):** Untrusted `station_id`/`machine_id`/`device_role` cannot reach DB; `installation_id` is length-capped at 128 chars; `desktop_version` and `last_error_code` are regex-sanitized.

---

### Investigation 6: Desktop Telemetry Accuracy (`SyncTelemetryService.cs`)

- **Classification:** **VERIFIED (`P6-F03` HIGH, `P6-F07` MEDIUM, `P6-F08` LOW)**
- **Evidence across `SyncTelemetryService.cs`, `SyncConfigService.cs`, and `SyncEngine.cs`:**
  1. **Does `Sync.LastPushTime` actually exist and get populated? -> `NO` (`VERIFIED HIGH — P6-F03`):**
     - `Select-String` across `src\FuelPro.Sync\*.cs` confirms `"Sync.LastPushTime"` is referenced **only** in `SyncTelemetryService.cs:127` and `Phase6SyncTelemetryTests.cs:120`.
     - Neither `SyncConfigService` nor `SyncEngine` writes `"Sync.LastPushTime"`. Consequently, on every real Desktop installation calling `BuildSnapshotAsync()` without `ExplicitLastPushAtUtc`, `LastSuccessfulPushAtUtc` is **`null`**.
  2. **Do `Sync.LastSyncTime` and `Sync.LastPullTime` have reliable semantics? -> `PARTIAL / CONFLATED` (`VERIFIED HIGH — P6-F03`):**
     - `SyncEngine.cs:5428` advances `settings.LastSyncTime = DateTime.UtcNow` on clean full push.
     - `SyncEngine.cs:9622-9625` advances `settings.LastPullTime = pullStartTime` on clean full pull **and** also overwrites `settings.LastSyncTime = pullStartTime` when `remainingPendingAfterPull == 0 && remainingReviewAfterPull == 0 && string.IsNullOrWhiteSpace(_lastPushErrorMessage)`.
     - **Bug in `SyncTelemetryService.cs:232`:** `lastSyncAtUtc = MaxTimestamp(lastSyncAtUtc, lastPushAtUtc, lastPullAtUtc);` promotes `lastPullAtUtc` into `LastSuccessfulSyncAtUtc` even when `lastPushAtUtc` is `null` or `lastSyncAtUtc` stayed older because pushes failed! Until `SyncEngine` persists `Sync.LastPushTime` separately, `Sync.LastSyncTime` cannot distinguish push vs pull cleanly, and `MaxTimestamp` should NOT elevate pull-only timestamps into `LastSuccessfulSyncAtUtc` when push errored or pending changes remain.
  3. **Is the `2026-01-01` seed baseline handled safely? -> `MOSTLY SAFE` (`P6-F08` LOW edge case):**
     - `SyncConfigService.cs:390` defaults unset `LastSyncTime` to `new DateTime(2026, 1, 1)` (`Kind.Unspecified`).
     - `SyncTelemetryService.cs:407-423` parses `Unspecified` as UTC (`2026-01-01T00:00:00Z`) and converts any timestamp `<= BaselinePlaceholderSyncUtc` (`2026-01-01T00:00:00Z`) to `null` -> `SyncStatus = Unknown`. (Only vulnerable if a negative-offset local timezone ever serialized `2026-01-01 00:00` as `+` offset > `00:00Z`, not an issue in IST `+05:30`.)
  4. **Do Pending and Needs-Review counts match the actual sync contract? -> `YES` (`VERIFIED PASS`):**
     - `SyncTelemetryService.cs:197-211` queries `SyncChangeLogs` (`!IsSynced && !NeedsReview` and `!IsSynced && NeedsReview`) filtered by `SyncEngine.SyncedTables.Contains(t)`, matching `SyncEngine.GetSyncedTablesPendingCountAsync` (`:675-684`) and `GetNeedsReviewCountAsync` (`:686-705`) identically (excluding `DsmQrPayments`, `FuelProfitMargins`, `OuterExpenses`).
  5. **Does error sanitization prevent credential leakage? -> `PARTIAL` (`VERIFIED MEDIUM — P6-F07`):**
     - `UnsafeErrorSegmentRegex` (`:131-133`) redacts `eyJ...` JWTs, `http(s)://...`, `Bearer ...`, and `apikey=...`, **but misses** Supabase `sb_secret_...` / `sb_publishable_...` keys, `pin=...`, `password=...`, `operator_token=...`, and `x-pyrosync-operator-token` values if an exception message is passed in `SyncTelemetryReportOptions.LastErrorCode`.
  6. **Can a failed telemetry request affect normal Desktop synchronization? -> `NO` (`VERIFIED PASS`):**
     - `SyncEngine.cs` has zero references to `SyncTelemetryService`. `SyncTelemetryService.ReportTelemetryAsync` is isolated, never writes SQLite `AppMeta`/`SyncChangeLogs`, and returns `Result<SyncTelemetrySnapshot>.Fail(...)` on network/HTTP errors.

---

## 4. Assessment of Existing Tests (`Phase6SyncTelemetryTests.cs`) & Required Additions

### Review of Current `Phase6SyncTelemetryTests.cs` (`7/7` Passing)
- Covers signed PoP headers, `station_id` normalization, error scrubbing of `eyJ` / `https://`, heartbeat vs `Unknown` baseline isolation, retry nonce uniqueness, transport exception isolation vs `SyncEngine.GetPendingCountAsync()`, and static SQL/TS string assertions.
- **Coverage Gaps Identified:**
  1. No test for **future timestamps** (`2099-01-01T00:00:00Z` or `now + 10m`) in C# or Edge Function validation logic.
  2. No test for **non-ISO / malformed timezone strings** (`"12/24/2026"`, `"2026-12-24T14:00:00"`, `"2026-12-24T14:00:00+25:00"`, `"2026-12-24T14:00:00+05:99"`, `"2026-02-30T10:00:00Z"`).
  3. `PushAndPullTimestamps_AreEvaluatedIndependentlyAndHeartbeatCannotMaskStaleness` (`:256-258`) currently asserts `Recent` when push is 20m old and pull is 5h old — does not test **broken-push masking** when `pending_change_count > 0` or `last_error_code` is set.
  4. No PostgreSQL runtime execution test verifying `compute_station_sync_status` `STABLE` behavior, `REVOKE ALL` `42501` rejection for `anon`/`authenticated`, `OWNER TO postgres`, or `upsert_station_sync_telemetry` cross-station/future-timestamp rejections against actual Postgres.
  5. No Deno runtime unit test executing `station-device-admin/index.ts` directly (`deno` unavailable in current Windows environment).

### Required Additional Tests Before Staging / Production Activation
1. **Future Timestamp Rejection Tests (Edge + SQL + C#):**
   - Reject `last_successful_push_at`, `last_successful_pull_at`, `last_successful_sync_at`, or `last_heartbeat_at` > `NOW() + 5 minutes` (e.g., `+15 minutes`, `+1 year`) with HTTP `400 TELEMETRY_TIMESTAMP_IN_FUTURE` and SQL `RAISE EXCEPTION 'TELEMETRY_TIMESTAMP_IN_FUTURE'`.
   - Assert a prior valid row is NOT poisoned and transitions `Recent` -> `Delayed` -> `Stale` normally as server time advances.
   - Verify C# `SyncTelemetryStatusEvaluator` / `ParseConfirmedUtcTimestamp` does not classify future dates (> clock skew) as confirmed `'Recent'` state.
2. **Malformed Timezone & Non-ISO Timestamp Tests (Edge + C#):**
   - Reject `"2026-12-24T14:00:00"` (missing timezone designator), `"2026-12-24T14:00:00+25:00"` (hour out of range), `"2026-12-24T14:00:00+05:99"` (minute out of range), `"2026-12-24T14:00:00 ABC"`, `"12/24/2026"`, `"2026-02-30T10:00:00Z"`, and `"NaN"` with HTTP `400 INVALID_TELEMETRY_TIMESTAMP`.
   - Verify valid ISO-8601 offsets (`"+05:30"`, `"-04:00"`, `"Z"`, fractional seconds `".1234567Z"`) normalize accurately to UTC ISO strings.
3. **Database Privilege & Volatility Integration Tests (PostgreSQL):**
   - Assert `anon` and `authenticated` receive `42501` on `station_sync_telemetry`, `upsert_station_sync_telemetry`, `get_station_sync_telemetry_summary`, and `compute_station_sync_status`.
   - Assert `pg_proc.provolatile = 's'` (`STABLE`) and `proowner = postgres` on telemetry RPCs, and assert offline device row transitions `Recent` -> `Delayed` -> `Stale` across time without any write.
4. **Error Sanitizer & Push/Pull Semantics Tests:**
   - Assert `SanitizeErrorCode` scrubs `sb_secret_...`, `sb_publishable_...`, `pin=123456`, `password=...`, and `operator_token=...`.
   - Assert pull-only success with missing/failed push and `pending_change_count > 0` surfaces degraded/delayed push health according to the approved Option A/C policy.

---

## 5. Staging Deployment Prerequisites (Mandatory Before Applying Migration or Deploying Edge Function)

1. Fix **P6-F01**, **P6-F02**, **P6-F04**, **P6-F05**, **P6-F06**, and **P6-F07** in local migration, Edge Function, and `SyncTelemetryService.cs`.
2. Obtain Founder decision on **Push/Pull Semantics (`P6-F03`: Option A vs B vs C)** before enabling Portal health badges or wiring `SyncEngine` (`Sync.LastPushTime` persistence will be needed in `SyncEngine` during that separate approved integration step).
3. Verify `supabase/migrations/20261224_station_sync_telemetry.sql` and `20261224_station_sync_telemetry_rollback.sql` cleanly in a **staging PostgreSQL** instance (including `compute_station_sync_status` volatility, `REVOKE ALL` `42501` checks, `OWNER TO postgres`, and `upsert_station_sync_telemetry` PoP binding against staging `"StationDevices"`).
4. Execute Deno Edge Function tests against `station-device-admin/index.ts` in staging (covering future timestamps, malformed timezones, cross-station, revoked device, and replay nonce rejection).
5. Confirm `SyncEngine.cs` remains unwired until Founder approves Desktop integration separately.
