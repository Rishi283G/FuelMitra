-- ==============================================================================
-- Supabase DsmQrPayments Recovery: Post-Migration Verification Queries
-- Target: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Client: PyroSync Automation (Mitali Service Station / Shree Mahakaleshwar Petroleum)
-- Date: 2026-11-02
-- File: supabase/migrations/20261102_qr_post_migration_verification.sql
--
-- Instructions: Run this script in the Supabase SQL Editor AFTER running the migration.
-- Every check produces an explicit PASS/FAIL row distinguishing valid states
-- from missing objects, empty tables, or incomplete mappings.
-- ==============================================================================

-- ──────────────────────────────────────────────────────────────────────────────
-- 1. Exact Named Single-Column UNIQUE Constraint on SyncGuid
-- (Required by PostgREST on_conflict=SyncGuid; MUST evaluate to PASS)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'SyncGuid Single-Column UNIQUE Constraint' AS check_name,
    CASE 
        WHEN EXISTS (
            SELECT 1 FROM pg_constraint con
            JOIN pg_class rel ON rel.oid = con.conrelid
            JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
            JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
            WHERE nsp.nspname = 'public'
              AND rel.relname = 'DsmQrPayments'
              AND con.conname = 'uq_dsm_qr_payments_syncguid'
              AND cardinality(con.conkey) = 1
              AND att.attname = 'SyncGuid'
              AND con.contype = 'u'
        ) THEN 'PASS'
        ELSE 'FAIL: Constraint uq_dsm_qr_payments_syncguid missing or composite'
    END AS status,
    COALESCE((
        SELECT pg_get_constraintdef(con.oid) 
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        WHERE nsp.nspname = 'public' 
          AND rel.relname = 'DsmQrPayments' 
          AND con.conname = 'uq_dsm_qr_payments_syncguid'
    ), 'NOT FOUND') AS details;


-- ──────────────────────────────────────────────────────────────────────────────
-- 2. SyncGuid Column Specification (UUID, NOT NULL, DEFAULT gen_random_uuid())
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'SyncGuid Column Specification' AS check_name,
    CASE 
        WHEN udt_name = 'uuid' 
         AND is_nullable = 'NO' 
         AND column_default LIKE '%gen_random_uuid%' THEN 'PASS'
        ELSE 'FAIL: SyncGuid is not UUID, NOT NULL, or lacks gen_random_uuid() default'
    END AS status,
    format('type=%s, nullable=%s, default=%s', udt_name, is_nullable, column_default) AS details
FROM information_schema.columns
WHERE table_schema = 'public' 
  AND table_name = 'DsmQrPayments' 
  AND column_name = 'SyncGuid';


-- ──────────────────────────────────────────────────────────────────────────────
-- 3. Required Columns and Compatible Types Verification
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    req.col_name AS column_name,
    CASE 
        WHEN c.column_name IS NULL THEN 'FAIL: Column missing from DsmQrPayments'
        WHEN req.col_name = 'Id' AND c.data_type NOT IN ('bigint', 'integer', 'smallint') THEN 'FAIL: Expected integer PK type'
        WHEN req.col_name IN ('SyncGuid', 'DsmEntryId', 'SubmissionId') AND c.udt_name <> 'uuid' THEN 'FAIL: Expected UUID type'
        WHEN req.col_name = 'Amount' AND c.data_type NOT IN ('double precision', 'numeric', 'real') THEN 'FAIL: Expected numeric type'
        WHEN req.col_name = 'Date' AND c.data_type NOT IN ('date', 'timestamp without time zone', 'timestamp with time zone') THEN 'FAIL: Expected date type'
        WHEN req.col_name = 'local_id' AND c.data_type NOT IN ('integer', 'bigint', 'smallint') THEN 'FAIL: Expected integer type'
        WHEN req.col_name IN ('station_id', 'StationId', 'machine_id') AND c.data_type NOT IN ('text', 'character varying', 'character') THEN 'FAIL: Expected text type'
        WHEN req.col_name IN ('DsmName', 'TargetDsmName', 'Slot', 'Tid', 'Batch') AND c.data_type NOT IN ('character varying', 'text', 'character') THEN 'FAIL: Expected string type'
        WHEN req.col_name = 'updated_at' AND c.data_type NOT IN ('timestamp with time zone', 'timestamp without time zone') THEN 'FAIL: Expected timestamp type'
        ELSE 'PASS'
    END AS status,
    COALESCE(format('type=%s (udt=%s), nullable=%s', c.data_type, c.udt_name, c.is_nullable), 'NOT FOUND') AS details
FROM (VALUES 
    ('Id'),
    ('SyncGuid'),
    ('DsmEntryId'),
    ('SubmissionId'),
    ('local_id'),
    ('station_id'),
    ('StationId'),
    ('machine_id'),
    ('DsmName'),
    ('TargetDsmName'),
    ('Slot'),
    ('Tid'),
    ('Batch'),
    ('Amount'),
    ('Date'),
    ('updated_at')
) AS req(col_name)
LEFT JOIN information_schema.columns c 
       ON c.table_schema = 'public' 
      AND c.table_name = 'DsmQrPayments' 
      AND c.column_name = req.col_name
ORDER BY req.col_name;


-- ──────────────────────────────────────────────────────────────────────────────
-- 4. Complete Foreign Key Verification: DsmEntryId
--    (Child: public.DsmQrPayments(DsmEntryId) -> Parent: public.DsmEntries(SyncGuid) ON DELETE SET NULL)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'DsmEntryId FK Definition' AS check_name,
    CASE 
        WHEN EXISTS (
            SELECT 1 
            FROM pg_constraint con
            JOIN pg_class rel ON rel.oid = con.conrelid
            JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
            JOIN pg_class confrel ON confrel.oid = con.confrelid
            JOIN pg_namespace confnsp ON confnsp.oid = confrel.relnamespace
            JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
            JOIN pg_attribute confatt ON confatt.attrelid = confrel.oid AND confatt.attnum = con.confkey[1]
            WHERE nsp.nspname = 'public'
              AND rel.relname = 'DsmQrPayments'
              AND cardinality(con.conkey) = 1
              AND att.attname = 'DsmEntryId'
              AND confnsp.nspname = 'public'
              AND confrel.relname = 'DsmEntries'
              AND cardinality(con.confkey) = 1
              AND confatt.attname = 'SyncGuid'
              AND con.confdeltype = 'n'
              AND con.contype = 'f'
        ) THEN 'PASS'
        ELSE 'FAIL: FK from public.DsmQrPayments(DsmEntryId) to public.DsmEntries(SyncGuid) ON DELETE SET NULL missing or invalid'
    END AS status,
    COALESCE((
        SELECT format('%s: %s -> %s.%s(%s) confdeltype=%s', 
                      con.conname, att.attname, confnsp.nspname, confrel.relname, confatt.attname, con.confdeltype)
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_class confrel ON confrel.oid = con.confrelid
        JOIN pg_namespace confnsp ON confnsp.oid = confrel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        JOIN pg_attribute confatt ON confatt.attrelid = confrel.oid AND confatt.attnum = con.confkey[1]
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'DsmQrPayments'
          AND cardinality(con.conkey) = 1
          AND att.attname = 'DsmEntryId'
          AND con.contype = 'f'
        LIMIT 1
    ), 'NOT FOUND') AS details;


-- ──────────────────────────────────────────────────────────────────────────────
-- 5. Complete Foreign Key Verification: SubmissionId
--    (Child: public.DsmQrPayments(SubmissionId) -> Parent: public.DsmSubmissions(Id) ON DELETE SET NULL)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'SubmissionId FK Definition' AS check_name,
    CASE 
        WHEN EXISTS (
            SELECT 1 
            FROM pg_constraint con
            JOIN pg_class rel ON rel.oid = con.conrelid
            JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
            JOIN pg_class confrel ON confrel.oid = con.confrelid
            JOIN pg_namespace confnsp ON confnsp.oid = confrel.relnamespace
            JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
            JOIN pg_attribute confatt ON confatt.attrelid = confrel.oid AND confatt.attnum = con.confkey[1]
            WHERE nsp.nspname = 'public'
              AND rel.relname = 'DsmQrPayments'
              AND cardinality(con.conkey) = 1
              AND att.attname = 'SubmissionId'
              AND confnsp.nspname = 'public'
              AND confrel.relname = 'DsmSubmissions'
              AND cardinality(con.confkey) = 1
              AND confatt.attname = 'Id'
              AND con.confdeltype = 'n'
              AND con.contype = 'f'
        ) THEN 'PASS'
        ELSE 'FAIL: FK from public.DsmQrPayments(SubmissionId) to public.DsmSubmissions(Id) ON DELETE SET NULL missing or invalid'
    END AS status,
    COALESCE((
        SELECT format('%s: %s -> %s.%s(%s) confdeltype=%s', 
                      con.conname, att.attname, confnsp.nspname, confrel.relname, confatt.attname, con.confdeltype)
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_class confrel ON confrel.oid = con.confrelid
        JOIN pg_namespace confnsp ON confnsp.oid = confrel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        JOIN pg_attribute confatt ON confatt.attrelid = confrel.oid AND confatt.attnum = con.confkey[1]
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'DsmQrPayments'
          AND cardinality(con.conkey) = 1
          AND att.attname = 'SubmissionId'
          AND con.contype = 'f'
        LIMIT 1
    ), 'NOT FOUND') AS details;


-- ──────────────────────────────────────────────────────────────────────────────
-- 6. Post-Migration Data Integrity: Zero NULL SyncGuids
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'Zero NULL SyncGuids' AS check_name,
    CASE 
        WHEN COUNT(*) FILTER (WHERE "SyncGuid" IS NULL) = 0 THEN 'PASS'
        ELSE 'FAIL: Rows with NULL SyncGuid remain post-migration'
    END AS status,
    format('total_rows=%s, null_syncguid_count=%s', 
           COUNT(*), 
           COUNT(*) FILTER (WHERE "SyncGuid" IS NULL)) AS details
FROM public."DsmQrPayments";


-- ──────────────────────────────────────────────────────────────────────────────
-- 7. Station Identity Consistency Post-Migration
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'Station Identifier Consistency' AS check_name,
    CASE 
        WHEN COUNT(*) FILTER (WHERE NULLIF(TRIM("station_id"), '') <> NULLIF(TRIM("StationId"), '')) = 0 
         AND COUNT(*) FILTER (WHERE NULLIF(TRIM(COALESCE("station_id", '')), '') IS NULL) = 0 THEN 'PASS'
        ELSE 'FAIL: Inconsistent or empty station identifiers found'
    END AS status,
    format('conflicts=%s, missing_identities=%s', 
           COUNT(*) FILTER (WHERE NULLIF(TRIM("station_id"), '') <> NULLIF(TRIM("StationId"), '')),
           COUNT(*) FILTER (WHERE NULLIF(TRIM(COALESCE("station_id", '')), '') IS NULL)) AS details
FROM public."DsmQrPayments";


-- ──────────────────────────────────────────────────────────────────────────────
-- 8. Deterministic Payment Reconciliation Status: NO FALSE PASS
--    - Empty table is reported as ACTION REQUIRED (not PASS).
--    - Verifies exactly one row exists for each target SyncGuid.
--    - Verifies local_id, DsmEntryId, Amount, Date, DsmName, TargetDsmName, Slot, and Tid.
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'Record 1 Reconciliation' AS check_name,
    CASE 
        WHEN (SELECT COUNT(*) FROM public."DsmQrPayments") = 0 
            THEN 'ACTION REQUIRED: Table DsmQrPayments is empty. Pending records have not been synced yet.'
        WHEN (SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid) = 0
            THEN 'FAIL: Record 1 (SyncGuid d1cb98da-...) not found in DsmQrPayments'
        WHEN (SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid) > 1
            THEN 'FAIL: Duplicate rows found for Record 1 SyncGuid d1cb98da-...'
        WHEN EXISTS (
            SELECT 1 FROM public."DsmQrPayments" 
            WHERE "SyncGuid" = 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid 
              AND "local_id" = 1
              AND "DsmEntryId" = 'b583e4e4-b38b-4b4a-b08c-38a25d770650'::uuid
              AND ABS("Amount" - 4540.0) < 0.001
              AND "Date" = '2026-10-24'
              AND TRIM("DsmName") = 'KARTIK BHOJALE'
              AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
              AND ("Slot" IS NULL OR TRIM("Slot") = 'Day')
              AND ("Tid" IS NULL OR TRIM("Tid") = '')
        ) THEN 'PASS'
        ELSE 'FAIL: Record 1 exists but attributes do not match (expected local_id=1, DsmEntryId=b583e4e4..., Amount=4540.0, Date=2026-10-24, DsmName/TargetDsmName=KARTIK BHOJALE, Slot=Day, Tid=NULL)'
    END AS status,
    COALESCE((
        SELECT format('Id=%s, Date=%s, Amount=%s, local_id=%s, DsmEntryId=%s, Slot=%s, Tid=%s, DsmName=%s',
                      "Id", "Date", "Amount", "local_id", "DsmEntryId", "Slot", "Tid", "DsmName")
        FROM public."DsmQrPayments"
        WHERE "SyncGuid" = 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid
        LIMIT 1
    ), 'NOT FOUND') AS details

UNION ALL

SELECT 
    'Record 5 Reconciliation' AS check_name,
    CASE 
        WHEN (SELECT COUNT(*) FROM public."DsmQrPayments") = 0 
            THEN 'ACTION REQUIRED: Table DsmQrPayments is empty. Pending records have not been synced yet.'
        WHEN (SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid) = 0
            THEN 'FAIL: Record 5 (SyncGuid 79521bc9-...) not found in DsmQrPayments'
        WHEN (SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid) > 1
            THEN 'FAIL: Duplicate rows found for Record 5 SyncGuid 79521bc9-...'
        WHEN EXISTS (
            SELECT 1 FROM public."DsmQrPayments" 
            WHERE "SyncGuid" = '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid 
              AND "local_id" = 5
              AND "DsmEntryId" = '5b0e8b07-51ce-4639-accc-1a5cbb0d4921'::uuid
              AND ABS("Amount" - 13055.39) < 0.001
              AND "Date" = '2026-10-27'
              AND TRIM("DsmName") = 'KARTIK BHOJALE'
              AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
              AND ("Slot" IS NULL OR TRIM("Slot") = 'Day')
              AND ("Tid" IS NULL OR TRIM("Tid") = '')
        ) THEN 'PASS'
        ELSE 'FAIL: Record 5 exists but attributes do not match (expected local_id=5, DsmEntryId=5b0e8b07..., Amount=13055.39, Date=2026-10-27, DsmName/TargetDsmName=KARTIK BHOJALE, Slot=Day, Tid=NULL)'
    END AS status,
    COALESCE((
        SELECT format('Id=%s, Date=%s, Amount=%s, local_id=%s, DsmEntryId=%s, Slot=%s, Tid=%s, DsmName=%s',
                      "Id", "Date", "Amount", "local_id", "DsmEntryId", "Slot", "Tid", "DsmName")
        FROM public."DsmQrPayments"
        WHERE "SyncGuid" = '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid
        LIMIT 1
    ), 'NOT FOUND') AS details;


-- ──────────────────────────────────────────────────────────────────────────────
-- 9. Station Identity Immutability Trigger Attachment
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'Station Identity Immutability Trigger' AS check_name,
    CASE 
        WHEN COUNT(*) = 2 -- INSERT and UPDATE events
         AND bool_and(action_timing = 'BEFORE')
         AND bool_and(action_statement LIKE '%fn_sync_dsm_qr_payments_station_and_modtime%') THEN 'PASS'
        ELSE 'FAIL: Trigger trg_dsm_qr_payments_station_modtime missing or incorrectly configured'
    END AS status,
    format('events_count=%s (expected 2 for INSERT/UPDATE), timing=%s', 
           COUNT(*), 
           string_agg(action_timing, ',')) AS details
FROM information_schema.triggers
WHERE trigger_schema = 'public' 
  AND event_object_table = 'DsmQrPayments'
  AND trigger_name = 'trg_dsm_qr_payments_station_modtime';


-- ──────────────────────────────────────────────────────────────────────────────
-- 10. Row Level Security Enabled Verification
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'Row Level Security Enabled' AS check_name,
    CASE 
        WHEN rowsecurity THEN 'PASS'
        ELSE 'FAIL: Row Level Security is NOT enabled on DsmQrPayments'
    END AS status,
    format('tablename=%s, rowsecurity=%s', tablename, rowsecurity) AS details
FROM pg_tables
WHERE schemaname = 'public' 
  AND tablename = 'DsmQrPayments';


-- ──────────────────────────────────────────────────────────────────────────────
-- 11. Disclose Actual RLS Policies
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    policyname, 
    roles, 
    cmd, 
    qual, 
    with_check
FROM pg_policies
WHERE schemaname = 'public' 
  AND tablename = 'DsmQrPayments';


-- ──────────────────────────────────────────────────────────────────────────────
-- 12. Least-Privilege Grants & Absence of TRUNCATE
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'Absence of TRUNCATE Privilege' AS check_name,
    CASE 
        WHEN NOT EXISTS (
            SELECT 1 FROM information_schema.role_table_grants
            WHERE table_schema = 'public' 
              AND table_name = 'DsmQrPayments'
              AND grantee IN ('anon', 'authenticated')
              AND privilege_type = 'TRUNCATE'
        ) THEN 'PASS'
        ELSE 'FAIL: Dangerous TRUNCATE privilege granted to anon or authenticated'
    END AS status,
    'TRUNCATE privilege absent for anon and authenticated roles' AS details

UNION ALL

SELECT 
    'CRUD Privileges for Client Roles' AS check_name,
    CASE 
        WHEN (
            SELECT COUNT(DISTINCT privilege_type)
            FROM information_schema.role_table_grants
            WHERE table_schema = 'public' 
              AND table_name = 'DsmQrPayments'
              AND grantee = 'anon'
              AND privilege_type IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE')
        ) = 4 THEN 'PASS'
        ELSE 'FAIL: Missing required CRUD privilege for anon'
    END AS status,
    'SELECT, INSERT, UPDATE, DELETE verified for anon role' AS details;
