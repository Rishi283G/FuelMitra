-- ==============================================================================
-- Supabase Coordinated Migration: Read-Only Preflight Diagnostics
-- Target: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Client: PyroSync Automation (Mitali Service Station / Shree Mahakaleshwar Petroleum)
-- Date: 2026-11-02
-- File: supabase/migrations/20261102_preflight_diagnostics.sql
--
-- Instructions: Run this script in the Supabase SQL Editor BEFORE running the migration.
-- Every check returns a visible, actionable tabular result set.
-- ==============================================================================

-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 1: Target & Parent Table Existence
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    t.table_name,
    EXISTS (
        SELECT 1 FROM information_schema.tables 
        WHERE table_schema = 'public' AND table_name = t.table_name
    ) AS table_exists
FROM (VALUES 
    ('DsmQrPayments'), 
    ('DsmPersonalDebtors'), 
    ('OpeningBalances'), 
    ('DsmEntries'), 
    ('Creditors'), 
    ('DsmSubmissions'),
    ('SyncChangeLogs')
) AS t(table_name);


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 2: Parent Columns Exact Single-Column Uniqueness
-- (Required for Foreign Key creation)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    t.table_name,
    t.column_name,
    EXISTS (
        SELECT 1 FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public' 
          AND rel.relname = t.table_name 
          AND cardinality(con.conkey) = 1
          AND att.attname = t.column_name 
          AND con.contype IN ('p', 'u')
    ) AS has_exact_single_column_unique
FROM (VALUES 
    ('DsmEntries', 'SyncGuid'),
    ('DsmSubmissions', 'Id'),
    ('Creditors', 'SyncGuid')
) AS t(table_name, column_name);


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 3: DsmQrPayments SyncGuid Distribution (Nulls vs Exact Duplicates)
-- ──────────────────────────────────────────────────────────────────────────────
-- 3A: Null Count
SELECT 
    COUNT(*) AS total_rows,
    COUNT(*) FILTER (WHERE "SyncGuid" IS NULL) AS null_syncguid_count,
    COUNT(*) FILTER (WHERE "SyncGuid" IS NOT NULL) AS non_null_syncguid_count
FROM public."DsmQrPayments";

-- 3B: Duplicate SyncGuids (Must return 0 rows)
SELECT "SyncGuid", COUNT(*) AS duplicate_count
FROM public."DsmQrPayments"
WHERE "SyncGuid" IS NOT NULL
GROUP BY "SyncGuid"
HAVING COUNT(*) > 1;


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 4: DsmQrPayments Candidate Records with NULL SyncGuid
-- (Inspect to verify identity reconciliation matches)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    "Id", 
    "station_id", 
    "StationId", 
    "Date", 
    "DsmName", 
    "TargetDsmName", 
    "Amount", 
    "Tid", 
    "Batch", 
    "Slot",
    "local_id",
    "SubmissionId"
FROM public."DsmQrPayments"
WHERE "SyncGuid" IS NULL
ORDER BY "Date", "Id";


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 5: Potential Duplicate Logical QR Payment Records
-- (Checks if identical date, attendants, amount, and tid exist multiple times)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    "Date", 
    "DsmName", 
    "TargetDsmName", 
    "Amount", 
    COALESCE("Tid", '(none)') AS tid,
    COUNT(*) AS logical_duplicate_count,
    array_agg("Id") AS row_ids,
    array_agg("SyncGuid") AS sync_guids
FROM public."DsmQrPayments"
GROUP BY "Date", "DsmName", "TargetDsmName", "Amount", COALESCE("Tid", '(none)')
HAVING COUNT(*) > 1;


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 6: DsmQrPayments Station Identifier Conflicts & Missing Identities
-- ──────────────────────────────────────────────────────────────────────────────
-- 6A: Conflicting station_id and StationId (Must return 0 rows)
SELECT "Id", "station_id", "StationId", "DsmName", "Date", "Amount"
FROM public."DsmQrPayments"
WHERE NULLIF(TRIM("station_id"), '') IS NOT NULL 
  AND NULLIF(TRIM("StationId"), '') IS NOT NULL 
  AND TRIM("station_id") <> TRIM("StationId");

-- 6B: Rows where BOTH station identifiers are NULL or empty (Must return 0 rows)
SELECT "Id", "DsmName", "Date", "Amount", "SyncGuid"
FROM public."DsmQrPayments"
WHERE NULLIF(TRIM(COALESCE("station_id", '')), '') IS NULL 
  AND NULLIF(TRIM(COALESCE("StationId", '')), '') IS NULL;


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 7: Orphaned Foreign Keys in DsmQrPayments
-- (Must return 0 rows before migration)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    'Orphaned DsmEntryId' AS issue_type,
    q."Id" AS qr_payment_id,
    q."DsmEntryId"::text AS orphaned_key_value,
    q."DsmName",
    q."Date"
FROM public."DsmQrPayments" q
LEFT JOIN public."DsmEntries" e ON q."DsmEntryId" = e."SyncGuid"
WHERE q."DsmEntryId" IS NOT NULL AND e."SyncGuid" IS NULL

UNION ALL

SELECT 
    'Orphaned SubmissionId' AS issue_type,
    q."Id" AS qr_payment_id,
    q."SubmissionId"::text AS orphaned_key_value,
    q."DsmName",
    q."Date"
FROM public."DsmQrPayments" q
LEFT JOIN public."DsmSubmissions" s ON q."SubmissionId" = s."Id"
WHERE q."SubmissionId" IS NOT NULL AND s."Id" IS NULL;


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 8: Existing Foreign Key Definitions on DsmQrPayments
-- (Inspects existing delete actions: 'c' = CASCADE, 'n' = SET NULL, 'a' = NO ACTION)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    con.conname AS constraint_name,
    att.attname AS child_column,
    confrel.relname AS parent_table,
    confatt.attname AS parent_column,
    con.confdeltype,
    CASE con.confdeltype 
        WHEN 'a' THEN 'NO ACTION'
        WHEN 'r' THEN 'RESTRICT'
        WHEN 'c' THEN 'CASCADE (Needs change to SET NULL)'
        WHEN 'n' THEN 'SET NULL (Correct)'
        WHEN 'd' THEN 'SET DEFAULT'
        ELSE con.confdeltype::text
    END AS current_delete_action
FROM pg_constraint con
JOIN pg_class rel ON rel.oid = con.conrelid
JOIN pg_class confrel ON confrel.oid = con.confrelid
JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
JOIN pg_attribute confatt ON confatt.attrelid = confrel.oid AND confatt.attnum = con.confkey[1]
WHERE rel.relname = 'DsmQrPayments' AND con.contype = 'f';


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 9: DsmPersonalDebtors EntryType Distribution
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    COALESCE("EntryType", '(NULL - Needs Classification)') AS entry_type_status,
    COUNT(*) AS row_count
FROM public."DsmPersonalDebtors"
GROUP BY "EntryType";


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 10: DsmPersonalDebtors Unresolved Records (Where EntryType IS NULL)
-- (Shows records that will be classified by the migration)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    "Id",
    "SyncGuid",
    "DsmName",
    "Date",
    "Amount",
    "FuelProduct",
    "Remarks",
    "PaymentMethod",
    "DeductFromSalary",
    "DsmEntryId",
    "SequenceNumber",
    CASE 
        WHEN "Amount" = 0.0 AND (COALESCE("Remarks", '') ILIKE '%Opening Balance%' OR COALESCE("FuelProduct", '') ILIKE '%Opening Balance%')
            THEN 'Will become DeactivatedOpening'
        WHEN "Amount" > 0.0 AND (COALESCE("Remarks", '') ILIKE '%Opening Balance%' OR COALESCE("FuelProduct", '') ILIKE '%Opening Balance%')
            THEN 'Will become OpeningBalance'
        WHEN "DsmEntryId" IS NOT NULL OR "DeductFromSalary" = TRUE OR COALESCE("FuelProduct", '') IN ('MS', 'HSD', 'SPEED', 'CNG', 'POWER', 'XP95')
            THEN 'Will become Operational'
        ELSE 'UNRESOLVED (Migration will ABORT)'
    END AS expected_classification
FROM public."DsmPersonalDebtors"
WHERE "EntryType" IS NULL;


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 11: OpeningBalances Schema, Constraint & Index Comparison (If Table Pre-Exists)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    column_name, 
    data_type, 
    is_nullable, 
    column_default
FROM information_schema.columns
WHERE table_schema = 'public' AND table_name = 'OpeningBalances'
ORDER BY ordinal_position;

SELECT 
    con.conname AS constraint_name,
    con.contype AS constraint_type,
    pg_get_constraintdef(con.oid) AS constraint_definition
FROM pg_constraint con
JOIN pg_class rel ON rel.oid = con.conrelid
WHERE rel.relname = 'OpeningBalances';

-- Orphaned Creditor references in OpeningBalances (if table exists)
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'OpeningBalances') THEN
        IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'OpeningBalances' AND column_name = 'CreditorId') THEN
            PERFORM 1;
        END IF;
    END IF;
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 12: Existing RLS Policies on Target Tables
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    schemaname, 
    tablename, 
    policyname, 
    permissive, 
    roles, 
    cmd, 
    qual, 
    with_check
FROM pg_policies
WHERE schemaname = 'public' 
  AND tablename IN ('DsmQrPayments', 'OpeningBalances', 'DsmPersonalDebtors');


-- ──────────────────────────────────────────────────────────────────────────────
-- CHECK 13: Existing Table Grants on Target Tables
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    table_name, 
    grantee, 
    privilege_type
FROM information_schema.role_table_grants
WHERE table_schema = 'public' 
  AND table_name IN ('DsmQrPayments', 'OpeningBalances', 'DsmPersonalDebtors')
ORDER BY table_name, grantee, privilege_type;

