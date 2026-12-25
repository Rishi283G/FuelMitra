# PyroSync — Ecosystem Compatibility Matrix

This matrix documents every consumer across the PyroSync ecosystem, its current authentication & data-access contract, and backward-compatibility constraints that must be respected before applying security or schema changes.

---

## 1. Consumer Access & Dependency Matrix

| Consumer | Auth Mechanism | Supabase Tables / Endpoints Accessed | Station Scope Mechanism | Breaking-Change Boundary |
|---|---|---|---|---|
| **Desktop Legacy (`v1.3.33–v1.3.95`)** | `anon` key (`SupabaseHttpClient`) + local BCrypt `Users` | Direct PostgREST CRUD on all `SyncedTables` (including `Users`, `Shifts`, `DsmEntries`, `DsmQrPayments` on older builds); legacy `DsmSubmissions` polling | `"station_id"` (case-varies on older stations) or `"StationId"` | Removing `anon` RLS access on operational tables or dropping `anon` read on `Settings` / `Shifts` / `DsmEntries` breaks live stations immediately. |
| **Desktop Current (`v1.3.96–v1.3.100`)** | `anon` key for operational REST sync + ECDSA P-256 PoP + `StationOperatorSessions` or Developer Supabase JWT for Edge Functions | Operational sync via PostgREST (`SyncedTables`, excluding `Users` on historical scan, `DsmQrPayments` marked `LOCAL_RETAINED`); `station-device-admin`, `dsm-submission-admin`, `dsm-auth-admin` | `UPPER(TRIM(station_id))` in Edge Functions & `SyncConfigService.SaveSettingsAsync`; exact `StationId=eq.` on `DsmSubmissions` | Requires operational tables accessible to `anon` until operational sync moves behind a device-signed/authenticated API; `DsmEntries` requires `ReconciledToPumpGuid` (or migration `20261208`). |
| **Desktop Unenrolled Single-PC** | `anon` key + operator PIN (`StationOperators` or `Users` fallback) / Developer JWT | `dsm-auth-admin` without `StationDevices` row; PostgREST operational sync | `station_id` from `AppMeta` | Removing `dsm-auth-admin` unenrolled fallback or blocking `service_role` read of `Users` breaks DSM provisioning on single-PC stations without `StationOperators`. |
| **DSM PWA (`src/dsm-pwa`)** | Supabase Auth (`authenticated` JWT via scoped email `station.user@domain` / `@fuelpro.local`) | Reads `DsmUsers`, `DsmPumpAssignments`, `Settings`, `ProductMasters`, `OilDefDailyLogs`, `DsmSubmissions`; writes `DsmDevices`, `DsmSubmissions`, `DsmSubmissionReadings`, `DsmSubmissionCollections`, `DsmNotifications` | `station_id` (`DsmUsers`, `Settings`, `ProductMasters`) and `StationId` (`DsmSubmissions`, `DsmNotifications`); client-side `stationConfig.ts` falls back across `station_id`/`StationId` + `ilike` | Any RLS change on `DsmUsers`, `DsmPumpAssignments`, `Settings`, `ProductMasters`, `OilDefDailyLogs`, `DsmSubmissions`, `DsmSubmissionReadings`, `DsmSubmissionCollections`, `DsmDevices`, `DsmNotifications` must preserve `authenticated` DSM user access. |
| **Supabase Edge Functions** | `apikey` (`anon` fallback) + `service_role` internally + ECDSA P-256 + Developer JWT / `StationOperatorSessions` | `StationDevices`, `StationPairingCodes`, `StationPairingAttempts`, `SecurityRequestNonces`, `StationOperators`, `StationOperatorSessions`, `StationAuthRateLimits`, `StationOperatorAuthAudits`, `DsmSubmissions`, `Users`, GoTrue Admin API | Canonical `UPPER(TRIM(station_id))` via `normalizeStationId()` | Must remain `service_role` capable; `AUTO_REGISTRATION_DISABLED` containment must stay active until signed license proofs exist. |
| **Internal Admin (Developer)** | Supabase Auth JWT with `app_metadata.role === "DEVELOPER"` + local `FuelPro.Maintenance` | `station-device-admin`, `dsm-auth-admin`, `dsm-submission-admin`, Desktop Developer Control Center | Multi-station / explicit `station_id` | Must never be merged into `portal_users` (`Owner`/`Manager`) or bypassed by unknown role fallback. |
| **Future Client Portal** | Supabase Auth JWT (`authenticated` user mapped in `portal_users` + `portal_station_memberships`) | Additive `portal_*`, `station_subscriptions`, `StationSyncTelemetry`, and portal-scoped read views/RPCs over operational tables | Explicit active membership in `portal_station_memberships` (`UPPER(BTRIM(station_id))`) | Must have **zero** access to `Users`, `StationOperators`, `StationOperatorSessions`, `SecurityRequestNonces`, `StationPairingCodes`; must fail closed on unknown roles or revoked memberships. |

---

## 2. Schema & Identifier Compatibility Rules

1. **Dual Station Column Names in Supabase:**
   - Do **not** rename `"station_id"` or `"StationId"` in existing production tables (`DsmSubmissions`, `DsmNotifications`, `PumpNozzleConfig` use `"StationId"`; operational synced tables + security tables use `"station_id"`).
   - All **new** tables (`portal_*`, `station_subscriptions`, `StationSyncTelemetry`) MUST use canonical `"station_id"` normalized with `UPPER(BTRIM(station_id))`.
2. **SQLite Local Upgrade Compatibility:**
   - Deployed client SQLite files may have columns/tables added by `SeedData.cs` or `SqliteLegacySchemaEnsurer.cs` without matching `__EFMigrationsHistory` entries.
   - All new EF migrations targeting existing tables must be **additive** and **idempotent** (guarded against pre-existing columns/tables/indexes).
3. **`DsmQrPayments` Compatibility:**
   - Legacy clients (`v1.3.33–v1.3.56`) and Kandhare still push `DsmQrPayments` while Mitali (`v1.3.57+`) retains logs locally (`LOCAL_RETAINED`).
   - Do **not** enable cloud sync or create `uq_dsm_qr_payments_syncguid` on production until Kandhare's ~540,647 duplicate `SyncGuid` rows are re-keyed and the `BEFORE DELETE` safeguard trigger is active.
4. **Desktop vs Portal Identity Isolation:**
   - `portal_users` (Supabase Auth `auth.users`) is strictly separate from `Users` (Desktop local PIN), `StationOperators` (Workstation PIN), and `DsmUsers` (DSM mobile PWA).
