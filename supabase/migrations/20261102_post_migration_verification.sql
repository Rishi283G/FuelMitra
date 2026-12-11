-- ==============================================================================
-- Supabase Coordinated Migration: Post-Migration Verification Queries
-- Target: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Client: PyroSync Automation (Mitali Service Station / Shree Mahakaleshwar Petroleum)
-- Date: 2026-11-02
-- File: supabase/migrations/20261102_post_migration_verification.sql
--
-- Instructions: Run this script in the Supabase SQL Editor AFTER running the migration.
-- Every check validates an essential constraint, index, column, or security property.
-- ==============================================================================

-- ──────────────────────────────────────────────────────────────────────────────
-- 1. Verify DsmQrPayments: Exact Single-Column UNIQUE Constraint on SyncGuid
-- (Satisfies PostgREST on_conflict=SyncGuid)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    con.conname AS constraint_name,
    con.contype AS constraint_type,
    att.attname AS column_name,
    cardinality(con.conkey) AS column_count,
    pg_get_constraintdef(con.oid) AS constraint_definition
FROM pg_constraint con
JOIN pg_class rel ON rel.oid = con.conrelid
JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
WHERE rel.relname = 'DsmQrPayments'
  AND cardinality(con.conkey) = 1
  AND att.attname = 'SyncGuid'
  AND con.contype IN ('p', 'u');


-- ──────────────────────────────────────────────────────────────────────────────
-- 2. Verify DsmQrPayments: Foreign Keys & Delete Actions (ON DELETE SET NULL)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    con.conname AS constraint_name,
    att.attname AS child_column,
    confrel.relname AS parent_table,
    confatt.attname AS parent_column,
    CASE con.confdeltype 
        WHEN 'a' THEN 'NO ACTION'
        WHEN 'r' THEN 'RESTRICT'
        WHEN 'c' THEN 'CASCADE'
        WHEN 'n' THEN 'SET NULL (VERIFIED)'
        WHEN 'd' THEN 'SET DEFAULT'
        ELSE con.confdeltype::text
    END AS delete_action
FROM pg_constraint con
JOIN pg_class rel ON rel.oid = con.conrelid
JOIN pg_class confrel ON confrel.oid = con.confrelid
JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
JOIN pg_attribute confatt ON confatt.attrelid = confrel.oid AND confatt.attnum = con.confkey[1]
WHERE rel.relname = 'DsmQrPayments' AND con.contype = 'f'
ORDER BY att.attname;


-- ──────────────────────────────────────────────────────────────────────────────
-- 3. Verify DsmQrPayments: All Columns, Types, Nullability & Defaults
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    column_name, 
    data_type, 
    is_nullable, 
    column_default
FROM information_schema.columns
WHERE table_schema = 'public' AND table_name = 'DsmQrPayments'
ORDER BY ordinal_position;


-- ──────────────────────────────────────────────────────────────────────────────
-- 4. Verify DsmPersonalDebtors: EntryType Column, Index & Non-Null Distribution
-- ──────────────────────────────────────────────────────────────────────────────
-- 4A: Column definition
SELECT 
    column_name, 
    data_type, 
    is_nullable, 
    column_default
FROM information_schema.columns
WHERE table_schema = 'public' 
  AND table_name = 'DsmPersonalDebtors' 
  AND column_name = 'EntryType';

-- 4B: Dedicated index
SELECT 
    indexname, 
    indexdef
FROM pg_indexes
WHERE schemaname = 'public' 
  AND tablename = 'DsmPersonalDebtors' 
  AND indexname = 'idx_dsm_personal_debtors_entry_type';

-- 4C: Value distribution (Must have 0 NULL rows)
SELECT 
    "EntryType", 
    COUNT(*) AS row_count
FROM public."DsmPersonalDebtors"
GROUP BY "EntryType";


-- ──────────────────────────────────────────────────────────────────────────────
-- 5. Verify OpeningBalances: Schema, Primary Key, Partial Unique Index & FK
-- ──────────────────────────────────────────────────────────────────────────────
-- 5A: All columns
SELECT 
    column_name, 
    data_type, 
    is_nullable, 
    column_default
FROM information_schema.columns
WHERE table_schema = 'public' AND table_name = 'OpeningBalances'
ORDER BY ordinal_position;

-- 5B: Constraints
SELECT 
    con.conname AS constraint_name,
    con.contype AS constraint_type,
    pg_get_constraintdef(con.oid) AS constraint_definition
FROM pg_constraint con
JOIN pg_class rel ON rel.oid = con.conrelid
WHERE rel.relname = 'OpeningBalances';

-- 5C: Active partial unique index
SELECT 
    indexname, 
    indexdef
FROM pg_indexes
WHERE schemaname = 'public' 
  AND tablename = 'OpeningBalances' 
  AND indexname = 'idx_opening_balances_active_unique';


-- ──────────────────────────────────────────────────────────────────────────────
-- 6. Verify Database Triggers Attached to Target Tables
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    event_object_table AS table_name,
    trigger_name,
    event_manipulation AS event,
    action_timing AS timing,
    action_statement
FROM information_schema.triggers
WHERE trigger_schema = 'public' 
  AND event_object_table IN ('DsmQrPayments', 'OpeningBalances')
ORDER BY event_object_table, trigger_name;


-- ──────────────────────────────────────────────────────────────────────────────
-- 7. Verify Row Level Security (RLS) & Policies
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    schemaname, 
    tablename, 
    rowsecurity AS rls_enabled
FROM pg_tables
WHERE schemaname = 'public' 
  AND tablename IN ('DsmQrPayments', 'OpeningBalances', 'DsmPersonalDebtors');

SELECT 
    tablename, 
    policyname, 
    roles, 
    cmd, 
    qual, 
    with_check
FROM pg_policies
WHERE schemaname = 'public' 
  AND tablename IN ('DsmQrPayments', 'OpeningBalances', 'DsmPersonalDebtors');


-- ──────────────────────────────────────────────────────────────────────────────
-- 8. Verify Table Grants (CRUD Least-Privilege Verification)
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    table_name, 
    grantee, 
    privilege_type
FROM information_schema.role_table_grants
WHERE table_schema = 'public' 
  AND table_name IN ('DsmQrPayments', 'OpeningBalances')
ORDER BY table_name, grantee, privilege_type;

