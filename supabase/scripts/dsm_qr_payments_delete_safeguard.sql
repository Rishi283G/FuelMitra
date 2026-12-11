-- ==============================================================================
-- PyroSync Production Safeguard: DsmQrPayments Mass DELETE Prevention
-- Target Database: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Target Table: public."DsmQrPayments"
-- Date: 2026-11-11
-- File: supabase/scripts/dsm_qr_payments_delete_safeguard.sql
--
-- PURPOSE:
-- Standalone, immediate database-side safeguard to protect public."DsmQrPayments"
-- against accidental mass deletion caused by ~540,647 records sharing a SyncGuid.
--
-- SAFEGUARD SCOPE & BEHAVIORAL BOUNDARIES:
-- 1. PREVENTS: Deletion of any row whose SyncGuid is shared with another row in
--    public."DsmQrPayments" (including the ~540,647 Kandhare duplicate records).
-- 2. PERMITS: Deletion of any row with a unique SyncGuid, including multi-row
--    DELETE statements provided each deleted row has an individually unique SyncGuid.
-- 3. DOES NOT PREVENT TRUNCATE: TRUNCATE operations are outside this row-level
--    trigger's protection. In PostgreSQL, TRUNCATE does not fire row-level triggers
--    and is governed separately by PostgreSQL role permissions.
-- 4. CASCADE COMPATIBILITY: Permitted for parent DsmSubmissions rows whose child
--    QR payment rows have unique SyncGuids. Intercepts and blocks cascading deletes
--    if any child row shares the un-remediated Kandhare SyncGuid.
-- 5. ADMINISTRATIVE CONTROL: No application-level or session-variable bypass is
--    provided. However, a sufficiently privileged database administrator (e.g.
--    superuser or table owner) can still disable or remove the trigger via standard
--    DDL commands (ALTER TABLE ... DISABLE TRIGGER / DROP TRIGGER).
-- 6. SYSTEM IMPACT:
--    - Modifies NO table data, columns, existing constraints, or row identities.
--    - Creates one database function (public.trg_fn_dsmqrpayments_prevent_mass_delete)
--      and one row-level trigger (trg_dsmqrpayments_prevent_mass_delete).
--
-- GUARANTEES & ATTRIBUTES:
-- - SECURITY DEFINER with SET search_path = '' (immune to search_path hijacking).
-- - Fully schema-qualified references (public."DsmQrPayments").
-- - Zero application/session bypass mechanisms (unconditional enforcement).
-- - Privilege minimization: EXECUTE revoked from PUBLIC, anon, authenticated, service_role.
-- - Strict preflight validation: requires a live, valid, ready, non-partial B-tree
--   index with "SyncGuid" as its first key column (e.g. idx_dsmqrpayments_syncguid).
-- ==============================================================================


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 1: PREFLIGHT VERIFICATION
-- ──────────────────────────────────────────────────────────────────────────────

DO $$
DECLARE
    v_matched_index_name TEXT := NULL;
BEGIN
    -- 1. Verify base table exists in public schema
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_tables 
        WHERE schemaname = 'public' AND tablename = 'DsmQrPayments'
    ) THEN
        RAISE EXCEPTION 'PREFLIGHT FAILED: Table public."DsmQrPayments" does not exist.';
    END IF;

    -- 2. Verify SyncGuid column exists
    IF NOT EXISTS (
        SELECT 1 FROM information_schema.columns 
        WHERE table_schema = 'public' 
          AND table_name = 'DsmQrPayments' 
          AND column_name = 'SyncGuid'
    ) THEN
        RAISE EXCEPTION 'PREFLIGHT FAILED: Column "SyncGuid" does not exist on public."DsmQrPayments".';
    END IF;

    -- 3. Verify a valid, ready, live, non-partial B-tree index exists with "SyncGuid" as FIRST key column
    -- Rejects:
    --   - Composite indexes where SyncGuid appears only in secondary positions
    --   - Partial indexes (indpred IS NOT NULL)
    --   - Indexes currently being dropped or dead (indislive = FALSE)
    --   - Indexes not valid or not ready (indisvalid = FALSE or indisready = FALSE)
    SELECT idx_rel.relname INTO v_matched_index_name
    FROM pg_catalog.pg_index ind
    JOIN pg_catalog.pg_class tbl_rel ON tbl_rel.oid = ind.indrelid
    JOIN pg_catalog.pg_namespace nsp ON nsp.oid = tbl_rel.relnamespace
    JOIN pg_catalog.pg_class idx_rel ON idx_rel.oid = ind.indexrelid
    JOIN pg_catalog.pg_am am ON am.oid = idx_rel.relam
    JOIN pg_catalog.pg_attribute att ON att.attrelid = ind.indrelid AND att.attnum = ind.indkey[0]
    WHERE nsp.nspname = 'public'
      AND tbl_rel.relname = 'DsmQrPayments'
      AND am.amname = 'btree'
      AND ind.indisvalid = TRUE
      AND ind.indisready = TRUE
      AND ind.indislive = TRUE
      AND ind.indpred IS NULL
      AND ind.indnkeyatts > 0
      AND att.attname = 'SyncGuid'
    LIMIT 1;

    IF v_matched_index_name IS NULL THEN
        RAISE EXCEPTION 'PREFLIGHT FAILED: No valid, ready, live, non-partial B-tree index with "SyncGuid" as its first key column exists on public."DsmQrPayments". Composite indexes with SyncGuid in secondary positions, partial indexes, and indexes being dropped are rejected. Expected index (e.g. idx_dsmqrpayments_syncguid) is missing or ineligible. Installation halted.';
    ELSE
        RAISE NOTICE 'PREFLIGHT PASSED: Valid, ready, live B-tree index "%" found with "SyncGuid" as first key column.', v_matched_index_name;
    END IF;
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 2: TRIGGER FUNCTION & TRIGGER DEFINITION
-- ──────────────────────────────────────────────────────────────────────────────

CREATE OR REPLACE FUNCTION public.trg_fn_dsmqrpayments_prevent_mass_delete()
RETURNS TRIGGER 
LANGUAGE plpgsql 
SECURITY DEFINER
SET search_path = ''
AS $$
BEGIN
    -- 1. Guard against shared NULL SyncGuid
    IF OLD."SyncGuid" IS NULL THEN
        IF EXISTS (
            SELECT 1 
            FROM public."DsmQrPayments" 
            WHERE "SyncGuid" IS NULL 
              AND "Id" <> OLD."Id"
            LIMIT 1
        ) THEN
            RAISE EXCEPTION 'SAFETY VIOLATION: DELETE on DsmQrPayments (Id=%) rejected. SyncGuid is NULL and shared by multiple records. Deletion denied to protect data integrity.', OLD."Id"
                USING ERRCODE = 'check_violation';
        END IF;
    ELSE
        -- 2. Guard against shared non-null SyncGuid using index seek
        -- Aborts immediately on the first candidate row via an indexed existence check
        IF EXISTS (
            SELECT 1 
            FROM public."DsmQrPayments" 
            WHERE "SyncGuid" = OLD."SyncGuid" 
              AND "Id" <> OLD."Id"
            LIMIT 1
        ) THEN
            RAISE EXCEPTION 'SAFETY VIOLATION: DELETE on DsmQrPayments (Id=%) rejected. SyncGuid % is shared by multiple records. Deletion denied to prevent mass data loss.', OLD."Id", OLD."SyncGuid"
                USING ERRCODE = 'check_violation';
        END IF;
    END IF;

    -- 3. Legitimate point-deletion: SyncGuid belongs exclusively to this row
    RETURN OLD;
END;
$$;

-- Attach BEFORE DELETE Trigger
DROP TRIGGER IF EXISTS trg_dsmqrpayments_prevent_mass_delete ON public."DsmQrPayments";

CREATE TRIGGER trg_dsmqrpayments_prevent_mass_delete
BEFORE DELETE ON public."DsmQrPayments"
FOR EACH ROW
EXECUTE FUNCTION public.trg_fn_dsmqrpayments_prevent_mass_delete();

-- Revoke direct execution permissions from API roles and public
REVOKE EXECUTE ON FUNCTION public.trg_fn_dsmqrpayments_prevent_mass_delete()
FROM PUBLIC, anon, authenticated, service_role;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 3: POST-INSTALLATION VERIFICATION
-- ──────────────────────────────────────────────────────────────────────────────

DO $$
DECLARE
    v_trg_oid OID;
    v_fn_secdef BOOLEAN;
    v_fn_config TEXT[];
    v_role TEXT;
BEGIN
    -- 1. Verify trigger registration on public."DsmQrPayments"
    SELECT oid INTO v_trg_oid
    FROM pg_catalog.pg_trigger 
    WHERE tgname = 'trg_dsmqrpayments_prevent_mass_delete' 
      AND tgrelid = 'public."DsmQrPayments"'::regclass;

    IF v_trg_oid IS NULL THEN
        RAISE EXCEPTION 'INSTALLATION FAILED: Trigger trg_dsmqrpayments_prevent_mass_delete is not registered.';
    END IF;

    -- 2. Verify function attributes: SECURITY DEFINER and SET search_path = ''
    SELECT prosecdef, proconfig INTO v_fn_secdef, v_fn_config
    FROM pg_catalog.pg_proc 
    WHERE proname = 'trg_fn_dsmqrpayments_prevent_mass_delete' 
      AND pronamespace = 'public'::regnamespace;

    IF NOT v_fn_secdef THEN
        RAISE EXCEPTION 'INSTALLATION FAILED: Function is not SECURITY DEFINER.';
    END IF;

    -- PostgreSQL stores SET search_path = '' as 'search_path=""' in pg_proc.proconfig
    IF v_fn_config IS NULL OR NOT ('search_path=""' = ANY(v_fn_config)) THEN
        RAISE EXCEPTION 'INSTALLATION FAILED: Function does not enforce search_path = ''''. Expected proconfig entry ''search_path=""'', found: %', v_fn_config;
    END IF;

    -- 3. Verify EXECUTE privilege is revoked from PUBLIC, anon, authenticated, service_role
    IF has_function_privilege('public', 'public.trg_fn_dsmqrpayments_prevent_mass_delete()', 'EXECUTE') THEN
        RAISE EXCEPTION 'INSTALLATION FAILED: PUBLIC still has EXECUTE privilege on trigger function.';
    END IF;

    FOREACH v_role IN ARRAY ARRAY['anon', 'authenticated', 'service_role'] LOOP
        IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = v_role) THEN
            IF has_function_privilege(v_role, 'public.trg_fn_dsmqrpayments_prevent_mass_delete()', 'EXECUTE') THEN
                RAISE EXCEPTION 'INSTALLATION FAILED: Role % still has EXECUTE privilege on trigger function.', v_role;
            END IF;
        END IF;
    END LOOP;

    RAISE NOTICE 'INSTALLATION VERIFIED: Safeguard trigger is ACTIVE with SECURITY DEFINER, search_path = '''', and EXECUTE privileges revoked from API roles.';
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 4: MANUAL NON-PRODUCTION TEST EXAMPLES (REFERENCE SPECIFICATION ONLY)
-- 
-- WARNING:
-- The scenarios below are unexecuted reference templates intended for manual
-- evaluation on a non-production, disposable development database.
-- They are NOT executed automatically by this installation script.
-- ──────────────────────────────────────────────────────────────────────────────

/*
-- Scenario 1: DELETE one unique SyncGuid
-- Expected Result: SUCCESS (1 row deleted within transaction, then rolled back).
BEGIN;
    INSERT INTO public."DsmQrPayments" ("StationId", "DsmName", "TargetDsmName", "Amount", "Date", "SyncGuid")
    VALUES ('PROBE_TEST', 'TEST_DSM', 'TEST_TARGET', 10.0, CURRENT_DATE, '00000000-0000-0000-0000-000000000001'::uuid);
    
    DELETE FROM public."DsmQrPayments" WHERE "SyncGuid" = '00000000-0000-0000-0000-000000000001'::uuid;
    -- Expected: DELETE 1
ROLLBACK;


-- Scenario 2: DELETE the shared Kandhare SyncGuid
-- Expected Result: ABORTED with check_violation (0 rows deleted).
BEGIN;
    -- Query attempts to delete using the shared Kandhare GUID:
    -- DELETE FROM public."DsmQrPayments" WHERE "SyncGuid" = '<shared_kandhare_guid>'::uuid;
    -- Expected error:
    -- ERROR: 23514: SAFETY VIOLATION: DELETE on DsmQrPayments (Id=...) rejected. SyncGuid ... is shared by multiple records.
ROLLBACK;


-- Scenario 3: DELETE a DsmSubmissions parent with associated QR payment records
-- Expected Result:
--   - If child QR records have individually unique SyncGuids: SUCCESS (parent & child deleted).
--   - If child QR records share the duplicate Kandhare SyncGuid: ABORTED with check_violation (safeguarding un-remediated records).
BEGIN;
    INSERT INTO public."DsmSubmissions" ("Id", "StationId", "ShiftDate", "ShiftType", "Status")
    VALUES ('00000000-0000-0000-0000-000000000002'::uuid, 'PROBE_TEST', CURRENT_DATE, 'Day', 'Pending');

    INSERT INTO public."DsmQrPayments" ("SubmissionId", "StationId", "DsmName", "TargetDsmName", "Amount", "Date", "SyncGuid")
    VALUES ('00000000-0000-0000-0000-000000000002'::uuid, 'PROBE_TEST', 'TEST_DSM', 'TEST_TARGET', 25.0, CURRENT_DATE, '00000000-0000-0000-0000-000000000003'::uuid);

    DELETE FROM public."DsmSubmissions" WHERE "Id" = '00000000-0000-0000-0000-000000000002'::uuid;
    -- Expected: DELETE 1 (cascading delete removes parent and child cleanly)
ROLLBACK;


-- Scenario 4: DELETE multiple rows with individually unique SyncGuids
-- Expected Result: SUCCESS (all matching distinct rows deleted; trigger checks each row independently).
BEGIN;
    INSERT INTO public."DsmQrPayments" ("StationId", "DsmName", "TargetDsmName", "Amount", "Date", "SyncGuid")
    VALUES 
        ('BATCH_TEST', 'DSM1', 'TARGET1', 50.0, CURRENT_DATE, '00000000-0000-0000-0000-000000000011'::uuid),
        ('BATCH_TEST', 'DSM2', 'TARGET2', 75.0, CURRENT_DATE, '00000000-0000-0000-0000-000000000012'::uuid);

    DELETE FROM public."DsmQrPayments" WHERE "StationId" = 'BATCH_TEST';
    -- Expected: DELETE 2 (both rows deleted because each has an individually unique SyncGuid)
ROLLBACK;
*/


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 5: ROLLBACK PROCEDURE (Uninstall Safeguard)
-- ──────────────────────────────────────────────────────────────────────────────

/*
-- To completely uninstall this safeguard, execute:
DROP TRIGGER IF EXISTS trg_dsmqrpayments_prevent_mass_delete ON public."DsmQrPayments";
DROP FUNCTION IF EXISTS public.trg_fn_dsmqrpayments_prevent_mass_delete();
*/
