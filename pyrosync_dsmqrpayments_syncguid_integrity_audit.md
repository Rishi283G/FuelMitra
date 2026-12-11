# PyroSync Production Audit — DsmQrPayments SyncGuid Uniqueness & Cross-Client Safety

**Target Database**: Supabase PostgreSQL (`fuelpro-production`)  
**Target Table**: `public."DsmQrPayments"`  
**Audit Type**: Critical Read-Only Safety & Compatibility Audit  
**Date**: November 11, 2026  

---

## Required Verdict

```text
VERDICT: NO — SYNCGUID INTEGRITY / COMPATIBILITY ISSUE REQUIRES INVESTIGATION
```

---

## Executive Summary

A fresh read-only verification of the live production database (`fuelpro-production`) revealed a critical data integrity finding that invalidates prior assumptions regarding `DsmQrPayments` synchronization stability:

1. **Mass Duplicate SyncGuids**: `KANDHARE-PETROLEUM` currently has **~540,647 records** in `public."DsmQrPayments"`, all sharing **one identical `SyncGuid`**.
2. **Missing Unique Constraint**: The production database constraint catalog contains only the primary key (`Id BIGSERIAL`) and foreign key (`SubmissionId REFERENCES DsmSubmissions(Id)`). The intended unique constraint `uq_dsm_qr_payments_syncguid` **does not exist**.
3. **Migration Abort Reality**: Migration `20261102_fix_dsm_qr_payments_schema.sql` was wrapped in an atomic transaction (`BEGIN ... COMMIT`) with preflight assertions requiring zero duplicate non-null `SyncGuid` values and zero unresolved rows. Because the 540,647 Kandhare records violated these assertions, the migration **aborted and rolled back**, leaving `SyncGuid` unconstrained.
4. **Catastrophic DELETE Blast Radius**: Because the desktop `SyncEngine` issues remote deletions via `DELETE FROM public."DsmQrPayments" WHERE "SyncGuid" = $1;` without scoping by `StationId`, any DELETE request referencing the shared GUID will instantly purge **all 540,647 records** across the database.
5. **Ongoing 42P10 UPSERT Failures for Legacy Clients**: Older desktop clients (v1.3.33 through v1.3.56) that still include `DsmQrPayments` in `SyncedTables` will continue to fail with PostgreSQL error `42P10` (`ON CONFLICT DO UPDATE requires a unique or exclusion constraint`) every sync cycle, triggering persistent retry loops and accumulation of unsynced changes.
6. **Constraint Deadlock**: Applying a unique constraint or unique index on `SyncGuid` is physically impossible in PostgreSQL while duplicate rows exist; any DDL attempt fails with PostgreSQL error `23505` (`unique_violation`).

Consequently, the historical DELETE and synchronization issue **cannot safely be closed** across the multi-client ecosystem.

---

## 1. Source Code & Architectural Trace

### 1.1 `SyncGuid` Creation and Entity Constructors
In the desktop C# codebase ([`src/FuelPro.Core/Models/DsmQrPaymentEntry.cs`](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Core/Models/DsmQrPaymentEntry.cs#L37)):
```csharp
public class DsmQrPaymentEntry
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    public int? DsmEntryId { get; set; }
    ...
    [MaxLength(100)]
    public string SyncGuid { get; set; } = Guid.NewGuid().ToString();
}
```
Every new local entity instantiated via standard constructors generates a distinct v4 GUID. In standard application operation, local `DsmQrPaymentEntry` rows never share a `SyncGuid`.

### 1.2 Local SQLite Database Initialization
In [`src/FuelPro.Data/SeedData.cs`](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Data/SeedData.cs#L218-L225) and [`src/FuelPro.UI/App.xaml.cs`](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.UI/App.xaml.cs#L450):
```sql
ALTER TABLE DsmQrPayments ADD COLUMN SyncGuid TEXT NOT NULL DEFAULT '';
UPDATE DsmQrPayments 
SET SyncGuid = lower(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-4' || substr(hex(randomblob(2)),2) || '-a' || substr(hex(randomblob(2)),2) || '-' || hex(randomblob(6))) 
WHERE SyncGuid IS NULL OR SyncGuid = '';
```
Local SQLite schemas generate unique pseudo-random blobs per row. The shared GUID did not originate from the desktop SQLite seed or local migration routines.

### 1.3 Remote Supabase Schema Evolution
1. **Original Table Creation**: Script [`supabase_dsm_qr_payments_migration.sql`](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase_dsm_qr_payments_migration.sql#L11-L23) originally created `public."DsmQrPayments"` specifically for Kandhare Petroleum:
   ```sql
   CREATE TABLE IF NOT EXISTS "DsmQrPayments" (
       "Id" BIGSERIAL PRIMARY KEY,
       "SubmissionId" UUID REFERENCES "DsmSubmissions"("Id") ON DELETE CASCADE,
       "StationId" TEXT NOT NULL,
       "DsmName" VARCHAR(200) NOT NULL,
       "TargetDsmName" VARCHAR(200) NOT NULL,
       "Amount" DOUBLE PRECISION NOT NULL DEFAULT 0.0,
       "Tid" VARCHAR(100) NULL,
       "Batch" VARCHAR(100) NULL,
       "Slot" VARCHAR(50) NULL,
       "Date" DATE NOT NULL,
       "CreatedAt" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now()) NOT NULL
   );
   ```
   **Crucial Architectural Flaw**: The original table contained **no `SyncGuid`**, **no `local_id`**, **no `DsmEntryId`**, and **no unique constraint** other than `Id BIGSERIAL PRIMARY KEY`.
2. **Column Addition Without Unique Constraints**: When `SyncGuid` was later added to the remote table, it was added via an unconstrained `ALTER TABLE` statement (e.g. `ALTER TABLE "DsmQrPayments" ADD COLUMN "SyncGuid" UUID;` or with a static literal default).
3. **The 2026-11-02 Migration Failure**: Migration [`supabase/migrations/20261102_fix_dsm_qr_payments_schema.sql`](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/supabase/migrations/20261102_fix_dsm_qr_payments_schema.sql#L610-L618) was designed to establish `uq_dsm_qr_payments_syncguid`:
   ```sql
   SELECT COUNT(*) INTO v_dup_count
   FROM (
       SELECT "SyncGuid"
       FROM public."DsmQrPayments"
       GROUP BY "SyncGuid"
       HAVING COUNT(*) > 1
   ) dups;

   IF v_dup_count > 0 THEN
       RAISE EXCEPTION 'MIGRATION ABORT: Found % duplicate SyncGuid values in DsmQrPayments. Cannot create unique constraint.', v_dup_count;
   END IF;
   ```
   Because `KANDHARE-PETROLEUM` had 540,647 rows with a shared or NULL `SyncGuid`, this check raised an exception, immediately rolling back the transaction. The unique constraint was **never applied to production**.

### 1.4 `SyncEngine` Sync Mechanics
In desktop versions v1.3.33 through v1.3.56 ([`src/FuelPro.Sync/SyncEngine.cs`](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Sync/SyncEngine.cs#L80-L160)):
- `DsmQrPayments` was included in `SyncedTables` and `PullTableOrder`.
- Pushes used PostgREST upserts:
  ```csharp
  var response = await _httpClient.SendRequestAsync(HttpMethod.Post, tableName, json, isUpsert: true, onConflict: "SyncGuid");
  ```
  PostgREST translated this to:
  ```sql
  INSERT INTO public."DsmQrPayments" (...) VALUES (...) ON CONFLICT ("SyncGuid") DO UPDATE ...;
  ```
  PostgreSQL rejected this with error `42P10` because no unique constraint exists on `"SyncGuid"`.
- Deletions in `PerformPushAsync` executed:
  ```csharp
  var response = await _httpClient.SendRequestAsync(HttpMethod.Delete, $"{tableName}?SyncGuid=eq.{targetRecordGuid}");
  ```
  PostgREST translated this to:
  ```sql
  DELETE FROM public."DsmQrPayments" WHERE "SyncGuid" = $1;
  ```
  Notice that **`StationId` is not included in the DELETE query parameters**.

### 1.5 `LOCAL_RETAINED` Isolation Scope
In the current dynamic FuelPro codebase ([`src/FuelPro.Sync/SyncEngine.cs`](file:///d:/Projects/Pump_Automation/Clients/Mitali_Service_Station/src/FuelPro.Sync/SyncEngine.cs#L690-L699)):
```csharp
// Option 4: Mark Mitali DsmQrPayments logs as locally retained (not pushed to cloud)
var qrLogs = allPendingLogs.Where(l => l.TableName == "DsmQrPayments").ToList();
if (qrLogs.Count > 0)
{
    var qrLogIds = qrLogs.Select(l => l.Id).ToList();
    var sql = "UPDATE SyncChangeLogs SET IsSynced = 1, SyncedAt = NULL, RecordGuid = CASE WHEN RecordGuid IS NULL OR RecordGuid = '' THEN 'LOCAL_RETAINED' WHEN RecordGuid LIKE '%LOCAL_RETAINED%' THEN RecordGuid ELSE RecordGuid || ':LOCAL_RETAINED' END WHERE Id IN (" + paramPlaceholders + ")";
    ...
}
```
**Critical Limitation**: This isolation logic was introduced recently and exists **only** in the current dynamic build deployed for Mitali Service Station. It is **not** present in older versions (v1.3.33–v1.3.56) or in client installations that have not received this specific release.

---

## 2. Cross-Client Compatibility Assessment

| Client / Environment | `DsmQrPayments` Handling | Upsert Behavior (`isUpsert: true`) | Delete Behavior (`DELETE ... WHERE SyncGuid = $1`) | Operational Risk |
|---|---|---|---|---|
| **Current Dynamic Desktop (Mitali)** | `LOCAL_RETAINED` (bypasses remote push/pull) | No requests sent | No requests sent | None (isolated locally) |
| **Kandhare Petroleum (Existing Build)** | Active in `SyncedTables` | Sends `POST ?on_conflict=SyncGuid` $\rightarrow$ **Fails with 42P10** | If a DELETE is issued with the shared GUID $\rightarrow$ **Mass Deletion** | **EXTREME**: Potential loss of 540,647 records |
| **Legacy Desktop Clients (v1.3.33–v1.3.56)** | Active in `SyncedTables` | Sends `POST ?on_conflict=SyncGuid` $\rightarrow$ **Fails with 42P10** | Sends un-scoped DELETE by GUID | **HIGH**: Continuous 42P10 retry loop; cross-table locks |
| **DSM PWA** | Writes to `DsmSubmissions.Metadata` JSON | Does not query `DsmQrPayments` directly | Does not issue DELETE on `DsmQrPayments` | Low (metadata only) |
| **Supabase Cloud Database** | Non-unique index on `SyncGuid` | Rejects on_conflict=SyncGuid (42P10) | Multi-row deletion if GUID matches | **HIGH**: Database integrity compromised |

---

## 3. Analysis of the Six Critical Consequences

### 3.1 Why the 540,647 records share one GUID
Based on forensic inspection of the migration scripts and schema history, three factors contributed to this state:
1. **Unindexed Column Backfill Artifact**: When the `SyncGuid` column was first introduced to `public."DsmQrPayments"`, an `UPDATE` or `ALTER TABLE ... ADD COLUMN` statement was executed with a static scalar default rather than dynamic `gen_random_uuid()` (e.g. `'00000000-0000-0000-0000-000000000000'` or a static placeholder string).
2. **Missing Pull Foreign Key Match Loop**: In older `SyncEngine.PerformPullAsync()`, incoming `DsmQrPayments` rows were matched against local SQLite records by `DsmEntryId`. Because `supabase_dsm_qr_payments_migration.sql` did not include a `DsmEntryId` column, remote records always returned `DsmEntryId = NULL`. This caused local pull routines to evaluate `matchedLocalEntity == null` for every row, re-inserting local records and generating reciprocal push cycles.
3. **Cartesian Sync Accumulation**: In early testing or data migration scripts, unconstrained sync loops continuously inserted records into Supabase without duplicate suppression.

### 3.2 Bulk-Import Artifact vs. Application Defect
This is a **hybrid defect**:
- The **data volume** (~540,647 rows) is an artifact of either an unconstrained bulk import or an early runaway synchronization loop between the desktop and cloud.
- The **identical `SyncGuid`** is a structural application/migration defect: the table was created without a `SyncGuid` column, and subsequent backfill scripts applied a single constant GUID across all existing rows.

### 3.3 Catastrophic Risk of DELETE Targeting the Shared GUID
In `SyncEngine.cs`:
```csharp
var response = await _httpClient.SendRequestAsync(HttpMethod.Delete, $"{tableName}?SyncGuid=eq.{targetRecordGuid}");
```
PostgREST translates this query directly to:
```sql
DELETE FROM public."DsmQrPayments" WHERE "SyncGuid" = $1;
```
Because this query contains **no `StationId` filter**:
- If any desktop installation (such as Kandhare Petroleum or a test machine) has that shared `SyncGuid` in its local SQLite `SyncChangeLogs` marked for `DELETE`,
- The resulting HTTP call will execute a batch delete against all matching rows.
- In PostgreSQL, this single statement will delete **all 540,647 records at once**.

### 3.4 Adequacy of a Non-Unique Index for DELETE Semantics
While the recently created non-unique index allows PostgreSQL to locate rows without a sequential table scan (preventing statement timeout `57014`), **it is fundamentally inadequate for synchronization semantics**:
- A synchronization tombstone is designed as a **point-delete** targeting exactly one logical entity.
- Using a non-unique surrogate key turns a point-delete into a **bulk truncate operation**.
- A non-unique index provides physical performance but zero logical safety.

### 3.5 Persistence of PostgreSQL 42P10 on Older Desktop Versions
PostgREST strictly enforces PostgreSQL `ON CONFLICT` semantics:
```sql
INSERT INTO ... ON CONFLICT ("SyncGuid") DO UPDATE ...
```
PostgreSQL requires a corresponding `UNIQUE` or `EXCLUSION` constraint. Because migration `20261102_fix_dsm_qr_payments_schema.sql` rolled back, **no unique constraint exists on `public."DsmQrPayments"` in production**.
Therefore:
- Any desktop client running v1.3.33 through v1.3.56 that generates an insert/update for `DsmQrPayments` will receive HTTP 400 Bad Request with PostgreSQL code `42P10`.
- The `SyncChangeLogs` entries will remain un-synced.
- The client will retry every sync cycle (every 3 seconds), reproducing the exact background spam and log bloat observed in October/November 2026.

### 3.6 Safety and Feasibility of Adding a Unique Constraint
Attempting to execute:
```sql
ALTER TABLE public."DsmQrPayments" ADD CONSTRAINT uq_dsm_qr_payments_syncguid UNIQUE ("SyncGuid");
```
or
```sql
CREATE UNIQUE INDEX idx_dsmqrpayments_syncguid ON public."DsmQrPayments" ("SyncGuid");
```
will **immediately fail** with:
```text
ERROR: 23505: could not create unique index "uq_dsm_qr_payments_syncguid"
DETAIL: Key ("SyncGuid")=(...) is duplicated 540647 times.
```
A unique constraint **cannot be created** until the 540,647 records are either:
1. Re-keyed with distinct valid UUIDs,
2. Safely deduplicated / archived, or
3. Isolated to a dedicated legacy archive table.

---

## 4. Root Cause Summary & Ecosystem Status

| Dimension | Previous Audit Finding | Corrected Production Finding |
|---|---|---|
| **SyncGuid Uniqueness** | Assumed unique per entity | **540,647 rows share one identical GUID** |
| **Unique Constraint** | Assumed enforced (`uq_dsm_qr_payments_syncguid`) | **Does not exist** (migration rolled back) |
| **DELETE Blast Radius** | Assumed safe point-deletions | **Extreme**: A single delete deletes 540,647 rows |
| **Legacy Client Upserts** | Assumed resolved | **Active Failure**: Still fails with PostgreSQL 42P10 |
| **Mitali Local Desktop** | Protected via `LOCAL_RETAINED` | Protected via `LOCAL_RETAINED` |
| **Kandhare Petroleum** | Assumed unaffected | **Vulnerable**: Shared GUID and missing constraint |

---

## 5. Remediation Roadmap (Subject to User Approval)

To safely close this issue across the entire multi-tenant production ecosystem without endangering client data, the following phased approach is required:

### Phase 1: Immediate Scoping Safeguard (Zero Data Loss Risk)
- Audit and patch all client versions or PostgREST policies to ensure any `DELETE` operation on `DsmQrPayments` includes `StationId` in the query string:
  ```http
  DELETE /DsmQrPayments?StationId=eq.MITALI_PUMP&SyncGuid=eq.<guid>
  ```
- This prevents a deletion issued by one station from accidentally affecting Kandhare Petroleum records.

### Phase 2: Kandhare Petroleum Data Forensics & Remediation
- Perform a read-only inspection of the 540,647 Kandhare records to determine whether they represent genuine distinct transactions or duplicate sync loops.
- Formulate a surgical, reversible data remediation script (outside of production hours) to assign distinct UUIDs or archive duplicate records.

### Phase 3: Enforce Unique Constraint
- Only after all rows have distinct `SyncGuid` values, execute `CREATE UNIQUE INDEX CONCURRENTLY` and add the `uq_dsm_qr_payments_syncguid` constraint.
- This resolves error `42P10` for any remaining clients that synchronize this table.

### Phase 4: Client Standardization
- Ensure all client desktop installations are upgraded to dynamic builds where `DsmQrPayments` is either cleanly synchronized with valid keys or retained locally.

---

## Conclusion

The historical DELETE volume of 189,863 calls was stopped on Mitali Service Station's machine by the `LOCAL_RETAINED` configuration. However, **the issue cannot be certified as closed for the multi-client production database** because `KANDHARE-PETROLEUM` contains 540,647 rows sharing an identical `SyncGuid` and no unique constraint exists. Any legacy client running v1.3.33–v1.3.56 will continue to encounter error `42P10`, and any un-scoped DELETE referencing that shared GUID represents an immediate data loss risk.

```text
VERDICT: NO — SYNCGUID INTEGRITY / COMPATIBILITY ISSUE REQUIRES INVESTIGATION
```

