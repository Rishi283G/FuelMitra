-- ==============================================================================
-- Supabase Minimal Production Migration: DsmQrPayments Pending Sync Recovery
-- Target: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Client: PyroSync Automation (Mitali Service Station / Shree Mahakaleshwar Petroleum)
-- Date: 2026-11-02
-- File: supabase/migrations/20261102_fix_dsm_qr_payments_schema.sql
--
-- Objective:
-- Minimal, surgical recovery of DsmQrPayments table to resolve pending sync failure
-- (PostgreSQL error 42P10 on ON CONFLICT (SyncGuid), missing DsmEntryId, local_id,
-- and station_id casing) while isolating from other schema topics.
--
-- Integrity & Production Safety Guarantees:
-- 1. 100% Transactional (BEGIN ... COMMIT). Aborts on any orphan, conflict, or ambiguity.
-- 2. Explicit base column validation: verifies Id, Amount, Date, DsmName, TargetDsmName,
--    Slot, and Tid exist with compatible types before reconciliation.
-- 3. Guarantees Slot and Tid columns exist with compatible text types without overwriting existing data.
-- 4. Exact single-column named UNIQUE constraint uq_dsm_qr_payments_syncguid matching on_conflict=SyncGuid.
--    If an equivalent constraint exists under another name, safely renames it to avoid duplicate indexes.
-- 5. Strict, unambiguous candidate identification for active local records using full
--    financial and attendant signatures (Amount, Date, DsmName, TargetDsmName, Slot, Tid);
--    zero local_id-only shortcuts; zero random GUID backfill.
-- 6. Bidirectional GUID collision checks: aborts if target GUID belongs to another row,
--    or candidate row already has a different non-null GUID.
-- 7. Existing target GUID reconciliation safely completes missing local_id and DsmEntryId
--    while aborting on any conflicting existing non-null values.
-- 8. Missing station identity detection: aborts if existing rows lack an established identity.
-- 9. Both station_id and StationId guaranteed to exist with compatible text types before harmonization.
-- 10. Existing column data types verified via information_schema before any DDL.
-- 11. Complete FK verification (child schema, child table, child col, parent schema, parent table,
--     parent col, cardinality 1, ON DELETE SET NULL). Only drops demonstrably incorrect FKs on
--     the specific child column; preserves unrelated constraints.
-- 12. Zero silent orphan nullification; aborts if unresolved orphans exist.
-- 13. Whitespace-normalized station identity immutability trigger.
-- 14. Honest security disclosure: anon-key access with permissive policy does NOT provide
--     cryptographic station-level isolation; triggers prevent station reassignment on existing
--     rows, but cannot prevent cross-station reads or arbitrary writes under the anon key.
-- 15. Least-privilege grants (CRUD only; no DDL / TRUNCATE privileges).
-- ==============================================================================

BEGIN;

-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 1: PARENT TABLE INTEGRITY & EXACT SINGLE-COLUMN UNIQUENESS GATES
-- ──────────────────────────────────────────────────────────────────────────────

DO $$
DECLARE
    v_dsmentries_unique BOOLEAN := FALSE;
    v_submissions_unique BOOLEAN := FALSE;
BEGIN
    -- Gate 1.1: Verify public.DsmEntries.SyncGuid has single-column PRIMARY KEY or UNIQUE constraint
    SELECT EXISTS (
        SELECT 1 FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'DsmEntries'
          AND cardinality(con.conkey) = 1
          AND att.attname = 'SyncGuid'
          AND con.contype IN ('p', 'u')
    ) INTO v_dsmentries_unique;

    IF NOT v_dsmentries_unique THEN
        RAISE EXCEPTION 'MIGRATION ABORT: public.DsmEntries.SyncGuid does not have an exact single-column PRIMARY KEY or UNIQUE constraint. Cannot safely create FK.';
    END IF;

    -- Gate 1.2: Verify public.DsmSubmissions.Id has single-column PRIMARY KEY or UNIQUE constraint
    SELECT EXISTS (
        SELECT 1 FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'DsmSubmissions'
          AND cardinality(con.conkey) = 1
          AND att.attname = 'Id'
          AND con.contype IN ('p', 'u')
    ) INTO v_submissions_unique;

    IF NOT v_submissions_unique THEN
        RAISE EXCEPTION 'MIGRATION ABORT: public.DsmSubmissions.Id does not have an exact single-column PRIMARY KEY or UNIQUE constraint. Cannot safely create FK.';
    END IF;

    RAISE NOTICE 'Parent key uniqueness gates passed: DsmEntries.SyncGuid and DsmSubmissions.Id are uniquely constrained.';
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 2: EXISTING COLUMN COMPATIBILITY GATES
-- ──────────────────────────────────────────────────────────────────────────────

DO $$
DECLARE
    r RECORD;
    v_incompatible_msg TEXT := '';
BEGIN
    IF EXISTS (
        SELECT 1 FROM information_schema.tables 
        WHERE table_schema = 'public' AND table_name = 'DsmQrPayments'
    ) THEN
        FOR r IN
            SELECT column_name, data_type, udt_name
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'DsmQrPayments'
        LOOP
            IF r.column_name = 'Id' AND r.data_type NOT IN ('bigint', 'integer', 'smallint') THEN
                v_incompatible_msg := v_incompatible_msg || format('Column Id has incompatible type %s; ', r.data_type);
            ELSIF r.column_name = 'Amount' AND r.data_type NOT IN ('double precision', 'numeric', 'real') THEN
                v_incompatible_msg := v_incompatible_msg || format('Column Amount has incompatible type %s; ', r.data_type);
            ELSIF r.column_name = 'Date' AND r.data_type NOT IN ('date', 'timestamp without time zone', 'timestamp with time zone') THEN
                v_incompatible_msg := v_incompatible_msg || format('Column Date has incompatible type %s; ', r.data_type);
            ELSIF r.column_name IN ('DsmName', 'TargetDsmName', 'Slot', 'Tid', 'Batch') AND r.data_type NOT IN ('character varying', 'text', 'character') THEN
                v_incompatible_msg := v_incompatible_msg || format('Column %s has incompatible type %s; ', r.column_name, r.data_type);
            ELSIF r.column_name IN ('SyncGuid', 'DsmEntryId', 'SubmissionId') AND r.udt_name <> 'uuid' THEN
                v_incompatible_msg := v_incompatible_msg || format('Column %s has incompatible type %s (expected uuid); ', r.column_name, r.udt_name);
            ELSIF r.column_name = 'local_id' AND r.data_type NOT IN ('integer', 'bigint', 'smallint') THEN
                v_incompatible_msg := v_incompatible_msg || format('Column local_id has incompatible type %s; ', r.data_type);
            ELSIF r.column_name IN ('station_id', 'StationId', 'machine_id') AND r.data_type NOT IN ('text', 'character varying', 'character') THEN
                v_incompatible_msg := v_incompatible_msg || format('Column %s has incompatible type %s; ', r.column_name, r.data_type);
            END IF;
        END LOOP;

        IF v_incompatible_msg <> '' THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Incompatible column types detected in DsmQrPayments: %', v_incompatible_msg;
        END IF;
        RAISE NOTICE 'Column compatibility gate passed: all existing columns match expected types.';
    END IF;
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 3: DsmQrPayments BASE TABLE & COLUMN DEFINITIONS
-- ──────────────────────────────────────────────────────────────────────────────

-- 3.1 Ensure base table exists
CREATE TABLE IF NOT EXISTS public."DsmQrPayments" (
    "Id" BIGSERIAL PRIMARY KEY,
    "StationId" TEXT NULL,
    "DsmName" VARCHAR(200) NOT NULL,
    "TargetDsmName" VARCHAR(200) NOT NULL,
    "Amount" DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    "Tid" VARCHAR(100) NULL,
    "Batch" VARCHAR(100) NULL,
    "Slot" VARCHAR(50) NULL,
    "Date" DATE NOT NULL,
    "CreatedAt" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now()) NOT NULL
);

-- 3.2 Ensure all required target, candidate, and identity columns exist with compatible types
-- If the table existed previously without Slot, Tid, Batch, StationId, etc., add them safely without overwriting existing data:
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "Slot" VARCHAR(50) NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "Tid" VARCHAR(100) NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "Batch" VARCHAR(100) NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "SyncGuid" UUID NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "DsmEntryId" UUID NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "SubmissionId" UUID NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "local_id" INTEGER NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "station_id" TEXT NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "StationId" TEXT NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "machine_id" TEXT NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "updated_at" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now()) NOT NULL;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 4: STATION IDENTIFIER VALIDATION & HARMONIZATION
-- ──────────────────────────────────────────────────────────────────────────────

-- 4.1 Check for Missing Station Identity: Abort if both identifiers are NULL or empty
DO $$
DECLARE
    v_missing_station INT := 0;
BEGIN
    SELECT COUNT(*) INTO v_missing_station
    FROM public."DsmQrPayments"
    WHERE NULLIF(TRIM(COALESCE("station_id", '')), '') IS NULL 
      AND NULLIF(TRIM(COALESCE("StationId", '')), '') IS NULL;

    IF v_missing_station > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % rows in DsmQrPayments where both station_id and StationId are NULL or empty. Cannot invent missing station identity.', v_missing_station;
    END IF;
END $$;

-- 4.2 Whitespace-Normalized Pre-Backfill Conflict Validation
DO $$
DECLARE
    v_conflicts INT := 0;
BEGIN
    SELECT COUNT(*) INTO v_conflicts
    FROM public."DsmQrPayments"
    WHERE NULLIF(TRIM("station_id"), '') IS NOT NULL 
      AND NULLIF(TRIM("StationId"), '') IS NOT NULL 
      AND TRIM("station_id") <> TRIM("StationId");

    IF v_conflicts > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % rows in DsmQrPayments with conflicting station_id and StationId values.', v_conflicts;
    END IF;
END $$;

-- 4.3 Harmonize dual station identifiers
UPDATE public."DsmQrPayments"
SET "station_id" = TRIM("StationId")
WHERE NULLIF(TRIM("station_id"), '') IS NULL AND NULLIF(TRIM("StationId"), '') IS NOT NULL;

UPDATE public."DsmQrPayments"
SET "StationId" = TRIM("station_id")
WHERE NULLIF(TRIM("StationId"), '') IS NULL AND NULLIF(TRIM("station_id"), '') IS NOT NULL;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 5: STRICT UNAMBIGUOUS IDENTITY RECONCILIATION & COLLISION GATES
-- ──────────────────────────────────────────────────────────────────────────────

-- 5.0 Explicit Base Columns Validation Gate
-- Abort with an actionable error if any required base payment column is missing or incompatible.
DO $$
DECLARE
    v_has_id BOOLEAN := FALSE;
    v_has_amount BOOLEAN := FALSE;
    v_has_date BOOLEAN := FALSE;
    v_has_dsmname BOOLEAN := FALSE;
    v_has_targetdsmname BOOLEAN := FALSE;
    v_has_slot BOOLEAN := FALSE;
    v_has_tid BOOLEAN := FALSE;
    
    r RECORD;
    v_missing_cols TEXT := '';
BEGIN
    FOR r IN
        SELECT column_name, data_type
        FROM information_schema.columns
        WHERE table_schema = 'public' AND table_name = 'DsmQrPayments'
    LOOP
        IF r.column_name = 'Id' AND r.data_type IN ('bigint', 'integer', 'smallint') THEN v_has_id := TRUE;
        ELSIF r.column_name = 'Amount' AND r.data_type IN ('double precision', 'numeric', 'real') THEN v_has_amount := TRUE;
        ELSIF r.column_name = 'Date' AND r.data_type IN ('date', 'timestamp without time zone', 'timestamp with time zone') THEN v_has_date := TRUE;
        ELSIF r.column_name = 'DsmName' AND r.data_type IN ('character varying', 'text', 'character') THEN v_has_dsmname := TRUE;
        ELSIF r.column_name = 'TargetDsmName' AND r.data_type IN ('character varying', 'text', 'character') THEN v_has_targetdsmname := TRUE;
        ELSIF r.column_name = 'Slot' AND r.data_type IN ('character varying', 'text', 'character') THEN v_has_slot := TRUE;
        ELSIF r.column_name = 'Tid' AND r.data_type IN ('character varying', 'text', 'character') THEN v_has_tid := TRUE;
        END IF;
    END LOOP;

    IF NOT v_has_id THEN v_missing_cols := v_missing_cols || 'Id, '; END IF;
    IF NOT v_has_amount THEN v_missing_cols := v_missing_cols || 'Amount, '; END IF;
    IF NOT v_has_date THEN v_missing_cols := v_missing_cols || 'Date, '; END IF;
    IF NOT v_has_dsmname THEN v_missing_cols := v_missing_cols || 'DsmName, '; END IF;
    IF NOT v_has_targetdsmname THEN v_missing_cols := v_missing_cols || 'TargetDsmName, '; END IF;
    IF NOT v_has_slot THEN v_missing_cols := v_missing_cols || 'Slot, '; END IF;
    IF NOT v_has_tid THEN v_missing_cols := v_missing_cols || 'Tid, '; END IF;

    IF v_missing_cols <> '' THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Required base payment columns missing or incompatible in DsmQrPayments: %. Cannot safely perform identity reconciliation.', rtrim(v_missing_cols, ', ');
    END IF;

    RAISE NOTICE 'Base payment column gate passed: Id, Amount, Date, DsmName, TargetDsmName, Slot, and Tid verified.';
END $$;

-- 5.1 Reconcile Historical Records & Detect Collisions
DO $$
DECLARE
    v_total_rows INT := 0;
    
    -- Target GUIDs and parent entry GUIDs from client SyncIdMappings
    v_target_guid_1 CONSTANT UUID := 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid;
    v_parent_guid_1 CONSTANT UUID := 'b583e4e4-b38b-4b4a-b08c-38a25d770650'::uuid;
    
    v_target_guid_5 CONSTANT UUID := '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid;
    v_parent_guid_5 CONSTANT UUID := '5b0e8b07-51ce-4639-accc-1a5cbb0d4921'::uuid;
    
    v_conflict_local_id_1 INT := 0;
    v_conflict_entry_1    INT := 0;
    v_collision_count_1   INT := 0;
    v_match_count_1       INT := 0;
    v_cand_id_1           BIGINT;
    v_cand_guid_1         UUID;
    
    v_conflict_local_id_5 INT := 0;
    v_conflict_entry_5    INT := 0;
    v_collision_count_5   INT := 0;
    v_match_count_5       INT := 0;
    v_cand_id_5           BIGINT;
    v_cand_guid_5         UUID;
    
    v_remaining_nulls     INT := 0;
BEGIN
    SELECT COUNT(*) INTO v_total_rows FROM public."DsmQrPayments";

    IF v_total_rows = 0 THEN
        RAISE NOTICE 'DsmQrPayments is empty. Zero identity reconciliation needed for existing rows.';
    ELSE
        -- ======================================================================
        -- RECONCILIATION & COLLISION CHECK: RECORD 1
        -- Target GUID: d1cb98da-ed40-4f54-aacc-98a7cb2bc4f1
        -- Logical Specification (from client forensic record):
        --   Amount: 4540.0, Date: 2026-10-24, DsmName: 'KARTIK BHOJALE',
        --   TargetDsmName: 'KARTIK BHOJALE', Slot: 'Day', Tid: NULL, Parent: b583e4e4-...
        -- ======================================================================

        -- 1. Disagreement Check: Any row where local_id = 1 has differing logical fields
        SELECT COUNT(*) INTO v_conflict_local_id_1
        FROM public."DsmQrPayments"
        WHERE "local_id" = 1
          AND NOT (
              ABS("Amount" - 4540.0) < 0.001 
              AND "Date" = '2026-10-24' 
              AND TRIM("DsmName") = 'KARTIK BHOJALE'
              AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          );

        IF v_conflict_local_id_1 > 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Found row with local_id=1 that disagrees with logical payment fields for Record 1.';
        END IF;

        -- 2. Disagreement Check: Candidate row has a conflicting, non-matching parent DsmEntryId
        SELECT COUNT(*) INTO v_conflict_entry_1
        FROM public."DsmQrPayments"
        WHERE ABS("Amount" - 4540.0) < 0.001 
          AND "Date" = '2026-10-24' 
          AND TRIM("DsmName") = 'KARTIK BHOJALE'
          AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          AND "DsmEntryId" IS NOT NULL
          AND "DsmEntryId" <> v_parent_guid_1;

        IF v_conflict_entry_1 > 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Found candidate for Record 1 with conflicting parent DsmEntryId.';
        END IF;

        -- 3. Target GUID Collision Check: Does target GUID exist on an unrelated row?
        SELECT COUNT(*) INTO v_collision_count_1
        FROM public."DsmQrPayments"
        WHERE "SyncGuid" = v_target_guid_1
          AND NOT (
              ABS("Amount" - 4540.0) < 0.001 
              AND "Date" = '2026-10-24' 
              AND TRIM("DsmName") = 'KARTIK BHOJALE'
              AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          );

        IF v_collision_count_1 > 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Target GUID % belongs to another logical payment in DsmQrPayments.', v_target_guid_1;
        END IF;

        -- 4. Candidate Identification: Strict match on ALL identifying payment fields
        --    (local_id alone is NOT allowed; physical payment attributes must match; Tid is verified NULL)
        SELECT COUNT(*) INTO v_match_count_1
        FROM public."DsmQrPayments"
        WHERE ABS("Amount" - 4540.0) < 0.001 
          AND "Date" = '2026-10-24' 
          AND TRIM("DsmName") = 'KARTIK BHOJALE'
          AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          AND ("Slot" IS NULL OR TRIM("Slot") = 'Day')
          AND ("Tid" IS NULL OR TRIM("Tid") = '')
          AND ("local_id" IS NULL OR "local_id" = 1)
          AND ("DsmEntryId" IS NULL OR "DsmEntryId" = v_parent_guid_1);

        IF v_match_count_1 > 1 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Found % ambiguous candidate rows for Record 1 (Amount=4540.0, Date=2026-10-24, DsmName=KARTIK BHOJALE). Resolve duplicates before migrating.', v_match_count_1;
        ELSIF v_match_count_1 = 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Expected candidate row for Record 1 (Amount=4540.0, Date=2026-10-24, DsmName=KARTIK BHOJALE) not found in populated DsmQrPayments table.';
        END IF;

        -- 5. Retrieve candidate row details and check existing GUID
        SELECT "Id", "SyncGuid" INTO v_cand_id_1, v_cand_guid_1
        FROM public."DsmQrPayments"
        WHERE ABS("Amount" - 4540.0) < 0.001 
          AND "Date" = '2026-10-24' 
          AND TRIM("DsmName") = 'KARTIK BHOJALE'
          AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          AND ("Slot" IS NULL OR TRIM("Slot") = 'Day')
          AND ("Tid" IS NULL OR TRIM("Tid") = '')
          AND ("local_id" IS NULL OR "local_id" = 1)
          AND ("DsmEntryId" IS NULL OR "DsmEntryId" = v_parent_guid_1)
        LIMIT 1;

        IF v_cand_guid_1 IS NOT NULL THEN
            IF v_cand_guid_1 <> v_target_guid_1 THEN
                RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 1 (Id=%) already has a different non-null SyncGuid (%). Preserving existing GUID and aborting.', v_cand_id_1, v_cand_guid_1;
            ELSE
                -- Candidate row already has SyncGuid = target GUID.
                -- Validate that existing non-null local_id does not conflict
                IF EXISTS (
                    SELECT 1 FROM public."DsmQrPayments"
                    WHERE "Id" = v_cand_id_1 AND "local_id" IS NOT NULL AND "local_id" <> 1
                ) THEN
                    RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 1 (Id=%) already has target SyncGuid but conflicting non-null local_id.', v_cand_id_1;
                END IF;

                -- Validate that existing non-null DsmEntryId does not conflict
                IF EXISTS (
                    SELECT 1 FROM public."DsmQrPayments"
                    WHERE "Id" = v_cand_id_1 AND "DsmEntryId" IS NOT NULL AND "DsmEntryId" <> v_parent_guid_1
                ) THEN
                    RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 1 (Id=%) already has target SyncGuid but conflicting non-null DsmEntryId.', v_cand_id_1;
                END IF;

                -- Safely complete missing local_id or DsmEntryId without overwriting valid data
                UPDATE public."DsmQrPayments"
                SET "local_id" = COALESCE("local_id", 1),
                    "DsmEntryId" = COALESCE("DsmEntryId", v_parent_guid_1)
                WHERE "Id" = v_cand_id_1
                  AND ("local_id" IS NULL OR "DsmEntryId" IS NULL);

                RAISE NOTICE 'Record 1 candidate (Id=%) already has target SyncGuid %. Validated and safely completed missing local_id and DsmEntryId.', v_cand_id_1, v_target_guid_1;
            END IF;
        ELSE
            -- Candidate row has SyncGuid IS NULL.
            -- Validate that existing non-null local_id does not conflict
            IF EXISTS (
                SELECT 1 FROM public."DsmQrPayments"
                WHERE "Id" = v_cand_id_1 AND "local_id" IS NOT NULL AND "local_id" <> 1
            ) THEN
                RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 1 (Id=%) has conflicting non-null local_id.', v_cand_id_1;
            END IF;

            -- Validate that existing non-null DsmEntryId does not conflict
            IF EXISTS (
                SELECT 1 FROM public."DsmQrPayments"
                WHERE "Id" = v_cand_id_1 AND "DsmEntryId" IS NOT NULL AND "DsmEntryId" <> v_parent_guid_1
            ) THEN
                RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 1 (Id=%) has conflicting non-null DsmEntryId.', v_cand_id_1;
            END IF;

            -- Safely assign target GUID and complete local_id and DsmEntryId
            UPDATE public."DsmQrPayments"
            SET "SyncGuid" = v_target_guid_1,
                "local_id" = COALESCE("local_id", 1),
                "DsmEntryId" = COALESCE("DsmEntryId", v_parent_guid_1)
            WHERE "Id" = v_cand_id_1;

            RAISE NOTICE 'Successfully reconciled Record 1 (Id=%) with SyncGuid %.', v_cand_id_1, v_target_guid_1;
        END IF;


        -- ======================================================================
        -- RECONCILIATION & COLLISION CHECK: RECORD 5
        -- Target GUID: 79521bc9-d379-4c2a-b542-f1f803f2528b
        -- Logical Specification (from client forensic record):
        --   Amount: 13055.39, Date: 2026-10-27, DsmName: 'KARTIK BHOJALE',
        --   TargetDsmName: 'KARTIK BHOJALE', Slot: 'Day', Tid: NULL, Parent: 5b0e8b07-...
        -- ======================================================================

        -- 1. Disagreement Check: Any row where local_id = 5 has differing logical fields
        SELECT COUNT(*) INTO v_conflict_local_id_5
        FROM public."DsmQrPayments"
        WHERE "local_id" = 5
          AND NOT (
              ABS("Amount" - 13055.39) < 0.001 
              AND "Date" = '2026-10-27' 
              AND TRIM("DsmName") = 'KARTIK BHOJALE'
              AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          );

        IF v_conflict_local_id_5 > 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Found row with local_id=5 that disagrees with logical payment fields for Record 5.';
        END IF;

        -- 2. Disagreement Check: Candidate row has a conflicting, non-matching parent DsmEntryId
        SELECT COUNT(*) INTO v_conflict_entry_5
        FROM public."DsmQrPayments"
        WHERE ABS("Amount" - 13055.39) < 0.001 
          AND "Date" = '2026-10-27' 
          AND TRIM("DsmName") = 'KARTIK BHOJALE'
          AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          AND "DsmEntryId" IS NOT NULL
          AND "DsmEntryId" <> v_parent_guid_5;

        IF v_conflict_entry_5 > 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Found candidate for Record 5 with conflicting parent DsmEntryId.';
        END IF;

        -- 3. Target GUID Collision Check: Does target GUID exist on an unrelated row?
        SELECT COUNT(*) INTO v_collision_count_5
        FROM public."DsmQrPayments"
        WHERE "SyncGuid" = v_target_guid_5
          AND NOT (
              ABS("Amount" - 13055.39) < 0.001 
              AND "Date" = '2026-10-27' 
              AND TRIM("DsmName") = 'KARTIK BHOJALE'
              AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          );

        IF v_collision_count_5 > 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Target GUID % belongs to another logical payment in DsmQrPayments.', v_target_guid_5;
        END IF;

        -- 4. Candidate Identification: Strict match on ALL identifying payment fields
        --    (local_id alone is NOT allowed; physical payment attributes must match; Tid is verified NULL)
        SELECT COUNT(*) INTO v_match_count_5
        FROM public."DsmQrPayments"
        WHERE ABS("Amount" - 13055.39) < 0.001 
          AND "Date" = '2026-10-27' 
          AND TRIM("DsmName") = 'KARTIK BHOJALE'
          AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          AND ("Slot" IS NULL OR TRIM("Slot") = 'Day')
          AND ("Tid" IS NULL OR TRIM("Tid") = '')
          AND ("local_id" IS NULL OR "local_id" = 5)
          AND ("DsmEntryId" IS NULL OR "DsmEntryId" = v_parent_guid_5);

        IF v_match_count_5 > 1 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Found % ambiguous candidate rows for Record 5 (Amount=13055.39, Date=2026-10-27, DsmName=KARTIK BHOJALE). Resolve duplicates before migrating.', v_match_count_5;
        ELSIF v_match_count_5 = 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: Expected candidate row for Record 5 (Amount=13055.39, Date=2026-10-27, DsmName=KARTIK BHOJALE) not found in populated DsmQrPayments table.';
        END IF;

        -- 5. Retrieve candidate row details and check existing GUID
        SELECT "Id", "SyncGuid" INTO v_cand_id_5, v_cand_guid_5
        FROM public."DsmQrPayments"
        WHERE ABS("Amount" - 13055.39) < 0.001 
          AND "Date" = '2026-10-27' 
          AND TRIM("DsmName") = 'KARTIK BHOJALE'
          AND TRIM("TargetDsmName") = 'KARTIK BHOJALE'
          AND ("Slot" IS NULL OR TRIM("Slot") = 'Day')
          AND ("Tid" IS NULL OR TRIM("Tid") = '')
          AND ("local_id" IS NULL OR "local_id" = 5)
          AND ("DsmEntryId" IS NULL OR "DsmEntryId" = v_parent_guid_5)
        LIMIT 1;

        IF v_cand_guid_5 IS NOT NULL THEN
            IF v_cand_guid_5 <> v_target_guid_5 THEN
                RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 5 (Id=%) already has a different non-null SyncGuid (%). Preserving existing GUID and aborting.', v_cand_id_5, v_cand_guid_5;
            ELSE
                -- Candidate row already has SyncGuid = target GUID.
                -- Validate that existing non-null local_id does not conflict
                IF EXISTS (
                    SELECT 1 FROM public."DsmQrPayments"
                    WHERE "Id" = v_cand_id_5 AND "local_id" IS NOT NULL AND "local_id" <> 5
                ) THEN
                    RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 5 (Id=%) already has target SyncGuid but conflicting non-null local_id.', v_cand_id_5;
                END IF;

                -- Validate that existing non-null DsmEntryId does not conflict
                IF EXISTS (
                    SELECT 1 FROM public."DsmQrPayments"
                    WHERE "Id" = v_cand_id_5 AND "DsmEntryId" IS NOT NULL AND "DsmEntryId" <> v_parent_guid_5
                ) THEN
                    RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 5 (Id=%) already has target SyncGuid but conflicting non-null DsmEntryId.', v_cand_id_5;
                END IF;

                -- Safely complete missing local_id or DsmEntryId without overwriting valid data
                UPDATE public."DsmQrPayments"
                SET "local_id" = COALESCE("local_id", 5),
                    "DsmEntryId" = COALESCE("DsmEntryId", v_parent_guid_5)
                WHERE "Id" = v_cand_id_5
                  AND ("local_id" IS NULL OR "DsmEntryId" IS NULL);

                RAISE NOTICE 'Record 5 candidate (Id=%) already has target SyncGuid %. Validated and safely completed missing local_id and DsmEntryId.', v_cand_id_5, v_target_guid_5;
            END IF;
        ELSE
            -- Candidate row has SyncGuid IS NULL.
            -- Validate that existing non-null local_id does not conflict
            IF EXISTS (
                SELECT 1 FROM public."DsmQrPayments"
                WHERE "Id" = v_cand_id_5 AND "local_id" IS NOT NULL AND "local_id" <> 5
            ) THEN
                RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 5 (Id=%) has conflicting non-null local_id.', v_cand_id_5;
            END IF;

            -- Validate that existing non-null DsmEntryId does not conflict
            IF EXISTS (
                SELECT 1 FROM public."DsmQrPayments"
                WHERE "Id" = v_cand_id_5 AND "DsmEntryId" IS NOT NULL AND "DsmEntryId" <> v_parent_guid_5
            ) THEN
                RAISE EXCEPTION 'MIGRATION ABORT: Candidate row for Record 5 (Id=%) has conflicting non-null DsmEntryId.', v_cand_id_5;
            END IF;

            -- Safely assign target GUID and complete local_id and DsmEntryId
            UPDATE public."DsmQrPayments"
            SET "SyncGuid" = v_target_guid_5,
                "local_id" = COALESCE("local_id", 5),
                "DsmEntryId" = COALESCE("DsmEntryId", v_parent_guid_5)
            WHERE "Id" = v_cand_id_5;

            RAISE NOTICE 'Successfully reconciled Record 5 (Id=%) with SyncGuid %.', v_cand_id_5, v_target_guid_5;
        END IF;

        -- ======================================================================
        -- 6. FINAL NULL CHECK: ABORT ON ANY REMAINING NULL SyncGuid
        -- (Zero random GUID generation; every historical row must be resolved)
        -- ======================================================================
        SELECT COUNT(*) INTO v_remaining_nulls
        FROM public."DsmQrPayments"
        WHERE "SyncGuid" IS NULL;

        IF v_remaining_nulls > 0 THEN
            RAISE EXCEPTION 'MIGRATION ABORT: % rows in DsmQrPayments still have NULL SyncGuid. Random GUID backfill is disabled. Inspect candidate rows in preflight diagnostics.', v_remaining_nulls;
        END IF;
    END IF;
END $$;

-- 5.2 Enforce NOT NULL and DEFAULT on SyncGuid
ALTER TABLE public."DsmQrPayments"
ALTER COLUMN "SyncGuid" SET NOT NULL,
ALTER COLUMN "SyncGuid" SET DEFAULT gen_random_uuid();


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 6: EXACT NAMED SINGLE-COLUMN UNIQUE CONSTRAINT ON SyncGuid
-- ──────────────────────────────────────────────────────────────────────────────

DO $$
DECLARE
    v_exact_named_exists BOOLEAN := FALSE;
    v_other_conname TEXT := NULL;
    v_dup_count INT := 0;
BEGIN
    -- 1. Check for duplicate non-null SyncGuids before adding or renaming constraint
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

    -- 2. Check if the exact named constraint uq_dsm_qr_payments_syncguid already exists
    SELECT EXISTS (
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
    ) INTO v_exact_named_exists;

    IF v_exact_named_exists THEN
        RAISE NOTICE 'Exact named constraint uq_dsm_qr_payments_syncguid already exists.';
    ELSE
        -- 3. Check if an equivalent single-column unique constraint exists under another name
        SELECT con.conname INTO v_other_conname
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public' 
          AND rel.relname = 'DsmQrPayments' 
          AND con.conname <> 'uq_dsm_qr_payments_syncguid'
          AND cardinality(con.conkey) = 1
          AND att.attname = 'SyncGuid'
          AND con.contype = 'u'
        LIMIT 1;

        IF v_other_conname IS NOT NULL THEN
            -- Safely rename existing equivalent constraint to uq_dsm_qr_payments_syncguid
            EXECUTE format('ALTER TABLE public."DsmQrPayments" RENAME CONSTRAINT %I TO "uq_dsm_qr_payments_syncguid"', v_other_conname);
            RAISE NOTICE 'Renamed existing equivalent unique constraint % to uq_dsm_qr_payments_syncguid', v_other_conname;
        ELSE
            -- Create exact named constraint
            ALTER TABLE public."DsmQrPayments"
            ADD CONSTRAINT "uq_dsm_qr_payments_syncguid" UNIQUE ("SyncGuid");
            RAISE NOTICE 'Created exact named single-column constraint uq_dsm_qr_payments_syncguid';
        END IF;
    END IF;
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 7: FOREIGN KEYS & ORPHAN INTEGRITY GATES (ON DELETE SET NULL)
-- ──────────────────────────────────────────────────────────────────────────────

-- 7.1 Check for Orphaned References: Abort on Unresolved Orphans (Zero Silent Nullification)
DO $$
DECLARE
    v_entry_orphans INT := 0;
    v_sub_orphans INT := 0;
BEGIN
    SELECT COUNT(*) INTO v_entry_orphans
    FROM public."DsmQrPayments" q
    LEFT JOIN public."DsmEntries" e ON q."DsmEntryId" = e."SyncGuid"
    WHERE q."DsmEntryId" IS NOT NULL AND e."SyncGuid" IS NULL;

    IF v_entry_orphans > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % orphaned DsmEntryId values in DsmQrPayments without matching DsmEntries.SyncGuid. Zero silent nullification permitted. Resolve orphans before applying migration.', v_entry_orphans;
    END IF;

    SELECT COUNT(*) INTO v_sub_orphans
    FROM public."DsmQrPayments" q
    LEFT JOIN public."DsmSubmissions" s ON q."SubmissionId" = s."Id"
    WHERE q."SubmissionId" IS NOT NULL AND s."Id" IS NULL;

    IF v_sub_orphans > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % orphaned SubmissionId values in DsmQrPayments without matching DsmSubmissions.Id. Zero silent nullification permitted. Resolve orphans before applying migration.', v_sub_orphans;
    END IF;

    RAISE NOTICE 'Orphan checks passed: 0 orphaned DsmEntryId and 0 orphaned SubmissionId references.';
END $$;

-- 7.2 Complete Verification & Recreation of DsmEntryId FK
--     (Child: public.DsmQrPayments(DsmEntryId) -> Parent: public.DsmEntries(SyncGuid) ON DELETE SET NULL)
DO $$
DECLARE
    v_fk_name TEXT;
    v_recreate BOOLEAN := TRUE;
    v_current_deltype CHAR(1);
    v_parent_schema TEXT;
    v_parent_table TEXT;
    v_parent_col TEXT;
BEGIN
    FOR v_fk_name, v_current_deltype, v_parent_schema, v_parent_table, v_parent_col IN
        SELECT 
            con.conname,
            con.confdeltype,
            confnsp.nspname,
            confrel.relname,
            confatt.attname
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
    LOOP
        IF v_parent_schema = 'public' 
           AND v_parent_table = 'DsmEntries' 
           AND v_parent_col = 'SyncGuid' 
           AND v_current_deltype = 'n' THEN
            v_recreate := FALSE;
            RAISE NOTICE 'Existing FK on DsmEntryId (%) correctly references public.DsmEntries(SyncGuid) with ON DELETE SET NULL.', v_fk_name;
        ELSE
            -- Drop ONLY if demonstrably incorrect FK on child column DsmEntryId
            RAISE NOTICE 'Dropping legacy/incorrect FK on DsmEntryId (%): references %.%(%) with confdeltype=%', v_fk_name, v_parent_schema, v_parent_table, v_parent_col, v_current_deltype;
            EXECUTE format('ALTER TABLE public."DsmQrPayments" DROP CONSTRAINT %I', v_fk_name);
        END IF;
    END LOOP;

    IF v_recreate THEN
        ALTER TABLE public."DsmQrPayments"
        ADD CONSTRAINT "fk_dsm_qr_payments_dsmentry"
        FOREIGN KEY ("DsmEntryId")
        REFERENCES public."DsmEntries"("SyncGuid")
        ON DELETE SET NULL;
        RAISE NOTICE 'Created FK fk_dsm_qr_payments_dsmentry -> public.DsmEntries(SyncGuid) ON DELETE SET NULL';
    END IF;
END $$;

-- 7.3 Complete Verification & Recreation of SubmissionId FK
--     (Child: public.DsmQrPayments(SubmissionId) -> Parent: public.DsmSubmissions(Id) ON DELETE SET NULL)
DO $$
DECLARE
    v_fk_name TEXT;
    v_recreate BOOLEAN := TRUE;
    v_current_deltype CHAR(1);
    v_parent_schema TEXT;
    v_parent_table TEXT;
    v_parent_col TEXT;
BEGIN
    FOR v_fk_name, v_current_deltype, v_parent_schema, v_parent_table, v_parent_col IN
        SELECT 
            con.conname,
            con.confdeltype,
            confnsp.nspname,
            confrel.relname,
            confatt.attname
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
    LOOP
        IF v_parent_schema = 'public' 
           AND v_parent_table = 'DsmSubmissions' 
           AND v_parent_col = 'Id' 
           AND v_current_deltype = 'n' THEN
            v_recreate := FALSE;
            RAISE NOTICE 'Existing FK on SubmissionId (%) correctly references public.DsmSubmissions(Id) with ON DELETE SET NULL.', v_fk_name;
        ELSE
            -- Drop ONLY if demonstrably incorrect FK on child column SubmissionId
            RAISE NOTICE 'Dropping legacy/incorrect FK on SubmissionId (%): references %.%(%) with confdeltype=%', v_fk_name, v_parent_schema, v_parent_table, v_parent_col, v_current_deltype;
            EXECUTE format('ALTER TABLE public."DsmQrPayments" DROP CONSTRAINT %I', v_fk_name);
        END IF;
    END LOOP;

    IF v_recreate THEN
        ALTER TABLE public."DsmQrPayments"
        ADD CONSTRAINT "fk_dsm_qr_payments_submission"
        FOREIGN KEY ("SubmissionId")
        REFERENCES public."DsmSubmissions"("Id")
        ON DELETE SET NULL;
        RAISE NOTICE 'Created FK fk_dsm_qr_payments_submission -> public.DsmSubmissions(Id) ON DELETE SET NULL';
    END IF;
END $$;

-- 7.4 Performance & Query Indexes
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_station_id" ON public."DsmQrPayments" ("station_id");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_stationid" ON public."DsmQrPayments" ("StationId");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_dsmentryid" ON public."DsmQrPayments" ("DsmEntryId");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_submissionid" ON public."DsmQrPayments" ("SubmissionId");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_date" ON public."DsmQrPayments" ("Date");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_targetdsm" ON public."DsmQrPayments" ("TargetDsmName");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_updated_at" ON public."DsmQrPayments" ("updated_at");


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 8: BULLETPROOF STATION IDENTITY IMMUTABILITY TRIGGER
-- ──────────────────────────────────────────────────────────────────────────────

CREATE OR REPLACE FUNCTION public.fn_sync_dsm_qr_payments_station_and_modtime()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    v_old_effective TEXT;
    v_new_effective TEXT;
    v_new_station_id TEXT;
    v_new_StationId TEXT;
    v_old_station_id TEXT;
    v_old_StationId TEXT;
BEGIN
    v_new_station_id := NULLIF(TRIM(NEW."station_id"), '');
    v_new_StationId  := NULLIF(TRIM(NEW."StationId"), '');

    IF TG_OP = 'INSERT' THEN
        -- If both provided on INSERT, require exact whitespace-trimmed equality
        IF v_new_station_id IS NOT NULL AND v_new_StationId IS NOT NULL THEN
            IF v_new_station_id <> v_new_StationId THEN
                RAISE EXCEPTION 'Station identifier mismatch on INSERT: station_id (%), StationId (%)', NEW."station_id", NEW."StationId";
            END IF;
        END IF;

        v_new_effective := COALESCE(v_new_station_id, v_new_StationId);
        IF v_new_effective IS NULL THEN
            RAISE EXCEPTION 'A non-empty station identifier is required on INSERT into DsmQrPayments.';
        END IF;

        NEW."station_id" := v_new_effective;
        NEW."StationId" := v_new_effective;

    ELSIF TG_OP = 'UPDATE' THEN
        v_old_station_id := NULLIF(TRIM(OLD."station_id"), '');
        v_old_StationId  := NULLIF(TRIM(OLD."StationId"), '');
        v_old_effective  := COALESCE(v_old_station_id, v_old_StationId);

        -- If both provided on UPDATE, require exact whitespace-trimmed equality
        IF v_new_station_id IS NOT NULL AND v_new_StationId IS NOT NULL THEN
            IF v_new_station_id <> v_new_StationId THEN
                RAISE EXCEPTION 'Station identifier mismatch on UPDATE: station_id (%), StationId (%)', NEW."station_id", NEW."StationId";
            END IF;
        END IF;

        v_new_effective := COALESCE(v_new_station_id, v_new_StationId);

        IF v_old_effective IS NOT NULL THEN
            -- Attempting to clear both identifiers when an identity was established
            IF v_new_effective IS NULL THEN
                RAISE EXCEPTION 'Clearing an established station identifier is prohibited on UPDATE.';
            END IF;
            -- Attempting to change or reassign established station identity
            IF v_new_effective <> v_old_effective THEN
                RAISE EXCEPTION 'Station identifier is immutable once established. Cannot change % to %.', v_old_effective, v_new_effective;
            END IF;
        ELSE
            -- Record had no established station identity (edge case): require non-empty if being updated
            IF v_new_effective IS NULL THEN
                RAISE EXCEPTION 'A non-empty station identifier is required on UPDATE when no station identity was established.';
            END IF;
        END IF;

        -- Mirror effective identity into both columns
        NEW."station_id" := COALESCE(v_new_effective, v_old_effective);
        NEW."StationId" := COALESCE(v_new_effective, v_old_effective);
    END IF;

    NEW."updated_at" := CURRENT_TIMESTAMP;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_dsm_qr_payments_station_modtime ON public."DsmQrPayments";
CREATE TRIGGER trg_dsm_qr_payments_station_modtime
BEFORE INSERT OR UPDATE ON public."DsmQrPayments"
FOR EACH ROW EXECUTE FUNCTION public.fn_sync_dsm_qr_payments_station_and_modtime();


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 9: ROW LEVEL SECURITY & LEAST-PRIVILEGE CLIENT PERMISSIONS
-- ──────────────────────────────────────────────────────────────────────────────

-- 9.1 Enable RLS
ALTER TABLE public."DsmQrPayments" ENABLE ROW LEVEL SECURITY;

-- 9.2 Security Architectural Disclosure:
-- The deployed PyroSync desktop client connects to Supabase using the SUPABASE_ANON_KEY.
-- PostgREST requests do NOT contain an authenticated user JWT claim (auth.uid() is NULL).
-- Therefore, an open policy (USING (true) WITH CHECK (true)) is strictly necessary for the
-- deployed client and PWA to synchronize without rejection.
-- Table-level triggers enforce write immutability and prevent station_id reassignment on
-- existing rows, but DO NOT provide cryptographic multi-tenant isolation. Under the anon key,
-- an anonymous client can read rows across stations or insert new rows under any station identity.
-- True cryptographic isolation requires future client authentication upgrades (e.g., station JWTs).
DROP POLICY IF EXISTS "Enable desktop and pwa access to DsmQrPayments" ON public."DsmQrPayments";
CREATE POLICY "Enable desktop and pwa access to DsmQrPayments"
ON public."DsmQrPayments"
FOR ALL
USING (true)
WITH CHECK (true);

-- 9.3 Least-Privilege Grants (CRUD only; no DDL or TRUNCATE)
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE public."DsmQrPayments" TO anon, authenticated, service_role;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_class WHERE relkind = 'S' AND relname = 'DsmQrPayments_Id_seq') THEN
        GRANT USAGE, SELECT ON SEQUENCE public."DsmQrPayments_Id_seq" TO anon, authenticated, service_role;
    END IF;
END $$;

COMMIT;
