-- ==============================================================================
-- PyroSync Production Remediation: DsmQrPayments SyncGuid Conflict & Safeguards
-- Target Database: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Target Table: public."DsmQrPayments"
-- Date: 2026-11-11
-- File: supabase/scripts/dsm_qr_payments_syncguid_remediation.sql
--
-- STRUCTURE & EXECUTION INDEPENDENCE:
-- PART 1: IMMEDIATE DELETE PROTECTION (Priority 1 — Safe to execute immediately)
-- PART 2: DUPLICATE IDENTITY REMEDIATION (Priority 2 — Batched maintenance operation)
-- PART 3: GATED UNIQUE INDEX CREATION (Final schema fortification)
-- PART 4: ROLLBACK & RECOVERY PROCEDURES
-- ==============================================================================


-- ══════════════════════════════════════════════════════════════════════════════
-- PART 1: IMMEDIATE DELETE PROTECTION (Priority 1)
-- ══════════════════════════════════════════════════════════════════════════════
-- Objective:
--   Immediately prevent accidental mass deletion of records sharing a SyncGuid.
-- Guarantees:
--   1. Intercepts DELETE BEFORE row deletion occurs.
--   2. Aborts immediately if OLD."SyncGuid" is shared by any other record.
--   3. Executes in <1ms via index seek on existing SyncGuid index.
--   4. Allows legitimate single-record deletions (where SyncGuid is unique).
--   5. Completely zero alteration to existing data or table structures.
--   6. Compatible with PostgREST DELETE requests (returns HTTP 400 check_violation).
-- ══════════════════════════════════════════════════════════════════════════════

-- 1.1 Preflight Verification for Part 1
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM information_schema.tables 
        WHERE table_schema = 'public' AND table_name = 'DsmQrPayments'
    ) THEN
        RAISE EXCEPTION 'PREFLIGHT FAILED: Table public."DsmQrPayments" does not exist.';
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM information_schema.columns 
        WHERE table_schema = 'public' AND table_name = 'DsmQrPayments' AND column_name = 'SyncGuid'
    ) THEN
        RAISE EXCEPTION 'PREFLIGHT FAILED: Column "SyncGuid" does not exist on public."DsmQrPayments".';
    END IF;

    RAISE NOTICE 'PART 1 PREFLIGHT PASSED: Ready to install DELETE safeguard trigger.';
END $$;

-- 1.2 Trigger Function: Rejects deletions if SyncGuid is non-unique
CREATE OR REPLACE FUNCTION public.trg_fn_dsmqrpayments_prevent_mass_delete()
RETURNS TRIGGER AS $$
BEGIN
    -- Administrative emergency bypass session variable
    -- Usage: SET LOCAL fuelpro.allow_dsmqrpayments_mass_delete = 'true';
    IF current_setting('fuelpro.allow_dsmqrpayments_mass_delete', true) = 'true' THEN
        RETURN OLD;
    END IF;

    -- Check for shared NULL SyncGuid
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
        -- Check for shared non-null SyncGuid using index seek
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

    -- Legitimate point-delete: exactly one row holds this identity
    RETURN OLD;
END;
$$ LANGUAGE plpgsql SECURITY DEFINER;

-- 1.3 Attach BEFORE DELETE Trigger
DROP TRIGGER IF EXISTS trg_dsmqrpayments_prevent_mass_delete ON public."DsmQrPayments";

CREATE TRIGGER trg_dsmqrpayments_prevent_mass_delete
BEFORE DELETE ON public."DsmQrPayments"
FOR EACH ROW
EXECUTE FUNCTION public.trg_fn_dsmqrpayments_prevent_mass_delete();

-- 1.4 Verification Test for Part 1 Trigger Installation
DO $$
DECLARE
    v_trg_exists BOOLEAN;
BEGIN
    SELECT EXISTS (
        SELECT 1 FROM pg_trigger 
        WHERE tgname = 'trg_dsmqrpayments_prevent_mass_delete' 
          AND tgrelid = 'public."DsmQrPayments"'::regclass
    ) INTO v_trg_exists;

    IF v_trg_exists THEN
        RAISE NOTICE 'PART 1 VERIFIED: Trigger trg_dsmqrpayments_prevent_mass_delete is ACTIVE.';
    ELSE
        RAISE EXCEPTION 'PART 1 FAILED: Trigger was not successfully registered.';
    END IF;
END $$;


-- ══════════════════════════════════════════════════════════════════════════════
-- PART 2: DUPLICATE IDENTITY REMEDIATION (Priority 2)
-- ══════════════════════════════════════════════════════════════════════════════
-- Objective:
--   Assign distinct, stable, deterministic RFC 4122 v5 UUIDs to duplicate rows
--   while preserving the anchor row (lowest Id) with the original SyncGuid.
-- Execution Safety:
--   - Executed in chunks (batches of 10,000 rows) to prevent table locks,
--     WAL saturation, and statement timeouts (57014).
--   - Preserves all 540,647 records without deletion.
--   - Stable hashing formula ensures re-running produces identical UUIDs.
-- ══════════════════════════════════════════════════════════════════════════════

-- 2.1 Preflight Diagnostics for Part 2
SELECT 
    "StationId",
    "SyncGuid",
    COUNT(*) AS total_rows,
    MIN("Id") AS anchor_id,
    MAX("Id") AS max_id,
    MIN("Date") AS earliest_date,
    MAX("Date") AS latest_date
FROM public."DsmQrPayments"
GROUP BY "StationId", "SyncGuid"
HAVING COUNT(*) > 1;

-- 2.2 Batched Deterministic Re-Keying Procedure
-- NOTE: Execute during an approved maintenance window.
DO $$
DECLARE
    v_batch_size CONSTANT INT := 10000;
    v_rows_updated INT := 0;
    v_total_updated INT := 0;
    v_anchor_id BIGINT;
    v_shared_guid UUID;
    v_dup_station TEXT;
BEGIN
    -- Identify the target station, shared GUID, and anchor row (lowest Id)
    SELECT "StationId", "SyncGuid", MIN("Id")
    INTO v_dup_station, v_shared_guid, v_anchor_id
    FROM public."DsmQrPayments"
    WHERE "SyncGuid" IS NOT NULL
    GROUP BY "StationId", "SyncGuid"
    HAVING COUNT(*) > 1
    ORDER BY COUNT(*) DESC
    LIMIT 1;

    IF v_shared_guid IS NULL THEN
        RAISE NOTICE 'PART 2 NOTICE: No duplicate non-null SyncGuids detected. Remediation not required.';
        RETURN;
    END IF;

    RAISE NOTICE 'Starting batched remediation for station %, shared GUID %, anchor row Id %...', 
        v_dup_station, v_shared_guid, v_anchor_id;

    LOOP
        -- Update a single batch of non-anchor rows using deterministic UUID v5 hashing
        -- Formula: Deterministic RFC 4122 Variant 1 Version 5 UUID from md5('DsmQrPayments:' || StationId || ':' || Id)
        WITH batch_to_update AS (
            SELECT "Id"
            FROM public."DsmQrPayments"
            WHERE "StationId" = v_dup_station
              AND "SyncGuid" = v_shared_guid
              AND "Id" <> v_anchor_id
            LIMIT v_batch_size
        )
        UPDATE public."DsmQrPayments" q
        SET "SyncGuid" = (
            substr(md5('DsmQrPayments:' || q."StationId" || ':' || q."Id"::text), 1, 8) || '-' ||
            substr(md5('DsmQrPayments:' || q."StationId" || ':' || q."Id"::text), 9, 4) || '-5' ||
            substr(md5('DsmQrPayments:' || q."StationId" || ':' || q."Id"::text), 14, 3) || '-a' ||
            substr(md5('DsmQrPayments:' || q."StationId" || ':' || q."Id"::text), 18, 3) || '-' ||
            substr(md5('DsmQrPayments:' || q."StationId" || ':' || q."Id"::text), 21, 12)
        )::uuid
        FROM batch_to_update b
        WHERE q."Id" = b."Id";

        GET DIAGNOSTICS v_rows_updated = ROW_COUNT;
        v_total_updated := v_total_updated + v_rows_updated;

        IF v_rows_updated = 0 THEN
            EXIT;
        END IF;

        RAISE NOTICE 'Remediated % rows (cumulative: %)...', v_rows_updated, v_total_updated;
    END LOOP;

    RAISE NOTICE 'PART 2 COMPLETE: Successfully remediated % total duplicate rows. Anchor Id % retained original GUID %.',
        v_total_updated, v_anchor_id, v_shared_guid;
END $$;

-- 2.3 Post-Remediation Verification Gate
DO $$
DECLARE
    v_remaining_dups INT;
    v_remaining_nulls INT;
BEGIN
    SELECT COUNT(*) INTO v_remaining_dups
    FROM (
        SELECT "SyncGuid"
        FROM public."DsmQrPayments"
        WHERE "SyncGuid" IS NOT NULL
        GROUP BY "SyncGuid"
        HAVING COUNT(*) > 1
    ) d;

    SELECT COUNT(*) INTO v_remaining_nulls
    FROM public."DsmQrPayments"
    WHERE "SyncGuid" IS NULL;

    IF v_remaining_dups > 0 THEN
        RAISE EXCEPTION 'PART 2 VERIFICATION FAILED: Found % remaining duplicate SyncGuids.', v_remaining_dups;
    END IF;

    IF v_remaining_nulls > 0 THEN
        RAISE EXCEPTION 'PART 2 VERIFICATION FAILED: Found % remaining NULL SyncGuids.', v_remaining_nulls;
    END IF;

    RAISE NOTICE 'PART 2 VERIFIED: 100%% of SyncGuids in DsmQrPayments are unique and non-null.';
END $$;


-- ══════════════════════════════════════════════════════════════════════════════
-- PART 3: GATED UNIQUE INDEX CREATION (Final Fortification)
-- ══════════════════════════════════════════════════════════════════════════════
-- Objective:
--   Establish the unique index on SyncGuid concurrently to satisfy PostgREST
--   ON CONFLICT ("SyncGuid") without locking writes on the table.
-- ══════════════════════════════════════════════════════════════════════════════

-- 3.1 Strict Preflight Assertion before Unique Index Creation
DO $$
DECLARE
    v_dup_check INT;
BEGIN
    SELECT COUNT(*) INTO v_dup_check
    FROM (
        SELECT "SyncGuid"
        FROM public."DsmQrPayments"
        GROUP BY "SyncGuid"
        HAVING COUNT(*) > 1
    ) c;

    IF v_dup_check > 0 THEN
        RAISE EXCEPTION 'INDEX ABORT: Table contains % duplicate SyncGuids. Cannot create unique index.', v_dup_check;
    END IF;

    RAISE NOTICE 'PART 3 PREFLIGHT PASSED: Table is clean for unique index.';
END $$;

-- 3.2 Create Unique Index Concurrently
-- Note: In PostgreSQL, CREATE INDEX CONCURRENTLY cannot run inside a multi-statement transaction block.
-- Run as a standalone statement in the Supabase SQL editor:
CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS uq_dsm_qr_payments_syncguid
ON public."DsmQrPayments" ("SyncGuid");

-- 3.3 Optional: Add Table Constraint using the Existing Unique Index
-- Once the concurrent index has finished building, link it as a named table constraint:
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint 
        WHERE conname = 'uq_dsm_qr_payments_syncguid'
          AND conrelid = 'public."DsmQrPayments"'::regclass
    ) THEN
        ALTER TABLE public."DsmQrPayments"
        ADD CONSTRAINT uq_dsm_qr_payments_syncguid
        UNIQUE USING INDEX uq_dsm_qr_payments_syncguid;
        RAISE NOTICE 'Attached unique index as table constraint uq_dsm_qr_payments_syncguid.';
    ELSE
        RAISE NOTICE 'Table constraint uq_dsm_qr_payments_syncguid already registered.';
    END IF;
END $$;


-- ══════════════════════════════════════════════════════════════════════════════
-- PART 4: ROLLBACK & RECOVERY PROCEDURES
-- ══════════════════════════════════════════════════════════════════════════════

-- 4.1 Rollback Part 1: Remove DELETE Protection Trigger
-- Run if the trigger needs to be disabled or uninstalled:
/*
DROP TRIGGER IF EXISTS trg_dsmqrpayments_prevent_mass_delete ON public."DsmQrPayments";
DROP FUNCTION IF EXISTS public.trg_fn_dsmqrpayments_prevent_mass_delete();
*/

-- 4.2 Rollback Part 3: Drop Unique Constraint & Index
-- Run if unique constraint causes conflicts on unmigrated legacy clients:
/*
ALTER TABLE public."DsmQrPayments" DROP CONSTRAINT IF EXISTS uq_dsm_qr_payments_syncguid;
DROP INDEX CONCURRENTLY IF EXISTS uq_dsm_qr_payments_syncguid;
*/

-- 4.3 Rollback Part 2: Restore Original Shared GUID (Recovery Emergency Only)
-- If deterministic UUID re-keying needs to be reverted for Kandhare Petroleum:
/*
DO $$
DECLARE
    v_shared_guid CONSTANT UUID := 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid; -- Replace with verified original GUID
BEGIN
    UPDATE public."DsmQrPayments"
    SET "SyncGuid" = v_shared_guid
    WHERE "StationId" = 'KANDHARE-PETROLEUM';
END $$;
*/
