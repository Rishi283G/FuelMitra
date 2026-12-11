-- ==============================================================================
-- Supabase Coordinated Production Schema Migration (Hardened)
-- Target: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Client: PyroSync Automation (Mitali Service Station / Shree Mahakaleshwar Petroleum)
-- Date: 2026-11-02
-- File: supabase/migrations/20261102_coordinated_schema_sync_migration.sql
--
-- Tables Addressed:
-- 1. "DsmQrPayments"      -> Enforce exact single-column SyncGuid unique constraint (fixes 42P10),
--                            reconcile known client identities, add DsmEntryId FK (ON DELETE SET NULL),
--                            dynamically recreate SubmissionId FK (ON DELETE SET NULL),
--                            harmonize station_id without conflict, attach immutability trigger.
-- 2. "DsmPersonalDebtors" -> Semantically classify historical anchors and add EntryType column + index.
-- 3. "OpeningBalances"    -> Create table with SyncGuid PK, station partial unique index,
--                            and Creditors(SyncGuid) FK (ON DELETE SET NULL).
-- 4. "SyncChangeLogs"     -> Preserved intact.
--
-- Safety Guarantees:
-- 1. 100% Transactional (BEGIN ... COMMIT). Aborts on any orphan, conflict, missing parent, or ambiguity.
-- 2. Zero silent orphan nullification. Zero blind random GUID overwrites.
-- 3. Exact single-column uniqueness verified for PostgREST on_conflict=SyncGuid.
-- 4. Least-privilege grants (SELECT, INSERT, UPDATE, DELETE) instead of blanket GRANT ALL.
-- ==============================================================================

BEGIN;

-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 1: PARENT TABLE INTEGRITY & EXACT SINGLE-COLUMN UNIQUENESS GATES
-- ──────────────────────────────────────────────────────────────────────────────

DO $$
DECLARE
    v_dsmentries_unique BOOLEAN := FALSE;
    v_submissions_unique BOOLEAN := FALSE;
    v_creditors_unique BOOLEAN := FALSE;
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

    -- Gate 1.3: Verify public.Creditors.SyncGuid has single-column PRIMARY KEY or UNIQUE constraint
    SELECT EXISTS (
        SELECT 1 FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'Creditors'
          AND cardinality(con.conkey) = 1
          AND att.attname = 'SyncGuid'
          AND con.contype IN ('p', 'u')
    ) INTO v_creditors_unique;

    IF NOT v_creditors_unique THEN
        RAISE EXCEPTION 'MIGRATION ABORT: public.Creditors.SyncGuid does not have an exact single-column PRIMARY KEY or UNIQUE constraint. Cannot safely create FK.';
    END IF;
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 2: DsmQrPayments UPGRADE & INTEGRITY
-- ──────────────────────────────────────────────────────────────────────────────

-- 2.1 Ensure base table exists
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

-- 2.2 Add columns safely
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "SyncGuid" UUID NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "DsmEntryId" UUID NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "SubmissionId" UUID NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "local_id" INTEGER NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "station_id" TEXT NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "machine_id" TEXT NULL;
ALTER TABLE public."DsmQrPayments" ADD COLUMN IF NOT EXISTS "updated_at" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now()) NOT NULL;

-- 2.3 Station Identity Whitespace-Normalized Pre-Backfill Conflict Validation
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
        RAISE EXCEPTION 'MIGRATION ABORT: Found % rows in DsmQrPayments with whitespace-normalized conflicting station identifiers.', v_conflicts;
    END IF;
END $$;

-- 2.4 Harmonize dual station identifiers
UPDATE public."DsmQrPayments"
SET "station_id" = TRIM("StationId")
WHERE NULLIF(TRIM("station_id"), '') IS NULL AND NULLIF(TRIM("StationId"), '') IS NOT NULL;

UPDATE public."DsmQrPayments"
SET "StationId" = TRIM("station_id")
WHERE NULLIF(TRIM("StationId"), '') IS NULL AND NULLIF(TRIM("station_id"), '') IS NOT NULL;

-- 2.5 Reconcile Known Client Records with Exact-One-Row Matching & Duplicate Validation
DO $$
DECLARE
    v_match_count_1 INT := 0;
    v_match_count_5 INT := 0;
    v_existing_guid_1 INT := 0;
    v_existing_guid_5 INT := 0;
    v_remaining_nulls INT := 0;
BEGIN
    -- Check if target GUIDs already exist on any row
    SELECT COUNT(*) INTO v_existing_guid_1 FROM public."DsmQrPayments" WHERE "SyncGuid" = 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid;
    SELECT COUNT(*) INTO v_existing_guid_5 FROM public."DsmQrPayments" WHERE "SyncGuid" = '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid;

    -- Record 1 candidate matching
    SELECT COUNT(*) INTO v_match_count_1
    FROM public."DsmQrPayments"
    WHERE "SyncGuid" IS NULL
      AND (
          "local_id" = 1 
          OR (ABS("Amount" - 4540.0) < 0.001 AND "Date" = '2026-10-24' AND TRIM("DsmName") = 'KARTIK BHOJALE')
      );

    IF v_match_count_1 > 1 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % ambiguous matches for Record 1 (Amount=4540.0, Date=2026-10-24, DsmName=KARTIK BHOJALE). Resolve duplicates before migrating.', v_match_count_1;
    ELSIF v_match_count_1 = 1 AND v_existing_guid_1 = 0 THEN
        UPDATE public."DsmQrPayments"
        SET "SyncGuid" = 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid,
            "local_id" = COALESCE("local_id", 1)
        WHERE "SyncGuid" IS NULL
          AND (
              "local_id" = 1 
              OR (ABS("Amount" - 4540.0) < 0.001 AND "Date" = '2026-10-24' AND TRIM("DsmName") = 'KARTIK BHOJALE')
          );
        RAISE NOTICE 'Reconciled Record 1 with SyncGuid d1cb98da-ed40-4f54-aacc-98a7cb2bc4f1';
    END IF;

    -- Record 5 candidate matching
    SELECT COUNT(*) INTO v_match_count_5
    FROM public."DsmQrPayments"
    WHERE "SyncGuid" IS NULL
      AND (
          "local_id" = 5 
          OR (ABS("Amount" - 13055.39) < 0.001 AND "Date" = '2026-10-27' AND TRIM("DsmName") = 'KARTIK BHOJALE')
      );

    IF v_match_count_5 > 1 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % ambiguous matches for Record 5 (Amount=13055.39, Date=2026-10-27, DsmName=KARTIK BHOJALE). Resolve duplicates before migrating.', v_match_count_5;
    ELSIF v_match_count_5 = 1 AND v_existing_guid_5 = 0 THEN
        UPDATE public."DsmQrPayments"
        SET "SyncGuid" = '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid,
            "local_id" = COALESCE("local_id", 5)
        WHERE "SyncGuid" IS NULL
          AND (
              "local_id" = 5 
              OR (ABS("Amount" - 13055.39) < 0.001 AND "Date" = '2026-10-27' AND TRIM("DsmName") = 'KARTIK BHOJALE')
          );
        RAISE NOTICE 'Reconciled Record 5 with SyncGuid 79521bc9-d379-4c2a-b542-f1f803f2528b';
    END IF;

    -- Check remaining NULL SyncGuids: Abort if unresolved rows remain
    SELECT COUNT(*) INTO v_remaining_nulls
    FROM public."DsmQrPayments"
    WHERE "SyncGuid" IS NULL;

    IF v_remaining_nulls > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: % rows in DsmQrPayments have NULL SyncGuid and cannot be unambiguously mapped. Random GUID backfill is disabled. Inspect candidate rows in preflight.', v_remaining_nulls;
    END IF;
END $$;

-- 2.6 Enforce NOT NULL and DEFAULT on SyncGuid
ALTER TABLE public."DsmQrPayments"
ALTER COLUMN "SyncGuid" SET NOT NULL,
ALTER COLUMN "SyncGuid" SET DEFAULT gen_random_uuid();

-- 2.7 Verify / Enforce Exact Single-Column UNIQUE Constraint on SyncGuid
DO $$
DECLARE
    v_has_single_unique BOOLEAN := FALSE;
    v_dup_count INT := 0;
BEGIN
    -- Check for duplicate non-null SyncGuids before adding constraint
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

    -- Verify exact single-column constraint exists
    SELECT EXISTS (
        SELECT 1 FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public' 
          AND rel.relname = 'DsmQrPayments' 
          AND cardinality(con.conkey) = 1
          AND att.attname = 'SyncGuid'
          AND con.contype IN ('p', 'u')
    ) INTO v_has_single_unique;

    IF NOT v_has_single_unique THEN
        ALTER TABLE public."DsmQrPayments"
        ADD CONSTRAINT "uq_dsm_qr_payments_syncguid" UNIQUE ("SyncGuid");
        RAISE NOTICE 'Created single-column constraint uq_dsm_qr_payments_syncguid';
    ELSE
        RAISE NOTICE 'Single-column unique constraint or index on DsmQrPayments.SyncGuid already exists.';
    END IF;
END $$;

-- 2.8 Foreign-Key Orphan Checks: Abort on Unresolved Orphans (Zero Silent Mutation)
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
        RAISE EXCEPTION 'MIGRATION ABORT: Found % orphaned DsmEntryId values in DsmQrPayments without matching DsmEntries.SyncGuid. Resolve orphans before applying migration.', v_entry_orphans;
    END IF;

    SELECT COUNT(*) INTO v_sub_orphans
    FROM public."DsmQrPayments" q
    LEFT JOIN public."DsmSubmissions" s ON q."SubmissionId" = s."Id"
    WHERE q."SubmissionId" IS NOT NULL AND s."Id" IS NULL;

    IF v_sub_orphans > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % orphaned SubmissionId values in DsmQrPayments without matching DsmSubmissions.Id. Resolve orphans before applying migration.', v_sub_orphans;
    END IF;
END $$;

-- 2.9 Attach Foreign Key fk_dsm_qr_payments_dsmentry (ON DELETE SET NULL)
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'DsmQrPayments'
          AND con.conname = 'fk_dsm_qr_payments_dsmentry'
    ) THEN
        ALTER TABLE public."DsmQrPayments"
        ADD CONSTRAINT "fk_dsm_qr_payments_dsmentry"
        FOREIGN KEY ("DsmEntryId")
        REFERENCES public."DsmEntries"("SyncGuid")
        ON DELETE SET NULL;
        RAISE NOTICE 'Created FK fk_dsm_qr_payments_dsmentry -> DsmEntries(SyncGuid) ON DELETE SET NULL';
    END IF;
END $$;

-- 2.10 Dynamic Drop of Legacy SubmissionId FK & Recreation with Approved ON DELETE SET NULL
DO $$
DECLARE
    v_fk_name TEXT;
    v_recreate BOOLEAN := TRUE;
BEGIN
    FOR v_fk_name IN
        SELECT con.conname
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'DsmQrPayments'
          AND cardinality(con.conkey) = 1
          AND att.attname = 'SubmissionId'
          AND con.contype = 'f'
    LOOP
        -- Check referenced table and delete action
        IF (SELECT confdeltype FROM pg_constraint WHERE conname = v_fk_name) = 'n' THEN
            v_recreate := FALSE;
            RAISE NOTICE 'Existing FK on SubmissionId (%) already has ON DELETE SET NULL.', v_fk_name;
        ELSE
            RAISE NOTICE 'Dropping legacy FK on SubmissionId (%): confdeltype is not SET NULL.', v_fk_name;
            EXECUTE format('ALTER TABLE public."DsmQrPayments" DROP CONSTRAINT %I', v_fk_name);
        END IF;
    END LOOP;

    IF v_recreate THEN
        ALTER TABLE public."DsmQrPayments"
        ADD CONSTRAINT "fk_dsm_qr_payments_submission"
        FOREIGN KEY ("SubmissionId")
        REFERENCES public."DsmSubmissions"("Id")
        ON DELETE SET NULL;
        RAISE NOTICE 'Created FK fk_dsm_qr_payments_submission -> DsmSubmissions(Id) ON DELETE SET NULL';
    END IF;
END $$;

-- 2.11 Indexes for DsmQrPayments
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_station_id" ON public."DsmQrPayments" ("station_id");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_stationid" ON public."DsmQrPayments" ("StationId");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_dsmentryid" ON public."DsmQrPayments" ("DsmEntryId");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_submissionid" ON public."DsmQrPayments" ("SubmissionId");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_date" ON public."DsmQrPayments" ("Date");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_targetdsm" ON public."DsmQrPayments" ("TargetDsmName");
CREATE INDEX IF NOT EXISTS "ix_dsm_qr_payments_updated_at" ON public."DsmQrPayments" ("updated_at");


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 3: DsmPersonalDebtors (Semantic EntryType Classification)
-- ──────────────────────────────────────────────────────────────────────────────

-- 3.1 Add EntryType as nullable initially to allow semantic backfill
ALTER TABLE public."DsmPersonalDebtors"
ADD COLUMN IF NOT EXISTS "EntryType" VARCHAR(50) NULL;

-- 3.2 Semantic Classification of Historical Anchors (Preserves all existing non-null classifications)
-- Step A: Deactivated Opening Balances (explicit string evidence only)
UPDATE public."DsmPersonalDebtors"
SET "EntryType" = 'DeactivatedOpening'
WHERE "EntryType" IS NULL
  AND "Amount" = 0.0
  AND (
      COALESCE("Remarks", '') ILIKE '%Opening Balance%'
      OR COALESCE("FuelProduct", '') ILIKE '%Opening Balance%'
  );

-- Step B: Active Opening Balances (explicit string evidence only)
UPDATE public."DsmPersonalDebtors"
SET "EntryType" = 'OpeningBalance'
WHERE "EntryType" IS NULL
  AND "Amount" > 0.0
  AND (
      COALESCE("Remarks", '') ILIKE '%Opening Balance%'
      OR COALESCE("FuelProduct", '') ILIKE '%Opening Balance%'
  );

-- Step C: Routine Operational Borrowings (unambiguous operational evidence)
UPDATE public."DsmPersonalDebtors"
SET "EntryType" = 'Operational'
WHERE "EntryType" IS NULL
  AND (
      "DsmEntryId" IS NOT NULL
      OR "DeductFromSalary" = TRUE
      OR COALESCE("FuelProduct", '') IN ('MS', 'HSD', 'SPEED', 'CNG', 'POWER', 'XP95')
  );

-- Step D: Verification gate: Abort if any record cannot be deterministically classified
DO $$
DECLARE
    v_unclassified INT := 0;
BEGIN
    SELECT COUNT(*) INTO v_unclassified
    FROM public."DsmPersonalDebtors"
    WHERE "EntryType" IS NULL;

    IF v_unclassified > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % unclassified rows in DsmPersonalDebtors where EntryType is NULL. Review in preflight before applying.', v_unclassified;
    END IF;
END $$;

-- 3.3 Set Column Constraints & Default
ALTER TABLE public."DsmPersonalDebtors"
ALTER COLUMN "EntryType" SET NOT NULL,
ALTER COLUMN "EntryType" SET DEFAULT 'Operational';

-- 3.4 Index on EntryType
CREATE INDEX IF NOT EXISTS "idx_dsm_personal_debtors_entry_type"
ON public."DsmPersonalDebtors" ("EntryType");


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 4: OpeningBalances CREATION & RELATIONS
-- ──────────────────────────────────────────────────────────────────────────────

-- 4.1 Create Table with exact EF Core & SyncEngine schema
CREATE TABLE IF NOT EXISTS public."OpeningBalances" (
    "SyncGuid" UUID NOT NULL DEFAULT gen_random_uuid(),
    "station_id" TEXT NOT NULL,
    "local_id" INTEGER NULL,
    "machine_id" TEXT NULL,
    "OpeningBalanceId" INTEGER NULL,
    "EntityType" VARCHAR(50) NOT NULL,
    "EntityIdentifier" VARCHAR(200) NOT NULL,
    "CreditorId" UUID NULL,
    "OpeningDate" TIMESTAMP NOT NULL,
    "Amount" DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    "Notes" TEXT NULL,
    "IsActive" BOOLEAN NOT NULL DEFAULT TRUE,
    "CreatedBy" VARCHAR(100) NULL,
    "CreatedAt" TIMESTAMP NOT NULL DEFAULT NOW(),
    "UpdatedAt" TIMESTAMP NOT NULL DEFAULT NOW(),
    "created_at" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now()) NOT NULL,
    "updated_at" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now()) NOT NULL,
    CONSTRAINT "pk_opening_balances" PRIMARY KEY ("SyncGuid")
);

-- 4.2 Validate existing partially created table if applicable (check column compatibility)
DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM information_schema.columns 
        WHERE table_schema = 'public' AND table_name = 'OpeningBalances' AND column_name = 'CreditorId'
          AND data_type <> 'uuid'
    ) THEN
        RAISE EXCEPTION 'MIGRATION ABORT: OpeningBalances.CreditorId exists but is not of type UUID.';
    END IF;
END $$;

-- 4.3 Add missing columns safely if table pre-existed in partial state
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "SyncGuid" UUID DEFAULT gen_random_uuid();
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "station_id" TEXT;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "local_id" INTEGER;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "machine_id" TEXT;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "OpeningBalanceId" INTEGER;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "EntityType" VARCHAR(50);
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "EntityIdentifier" VARCHAR(200);
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "CreditorId" UUID;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "OpeningDate" TIMESTAMP;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "Amount" DOUBLE PRECISION DEFAULT 0.0;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "Notes" TEXT;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "IsActive" BOOLEAN DEFAULT TRUE;
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "CreatedBy" VARCHAR(100);
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "CreatedAt" TIMESTAMP DEFAULT NOW();
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "UpdatedAt" TIMESTAMP DEFAULT NOW();
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "created_at" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now());
ALTER TABLE public."OpeningBalances" ADD COLUMN IF NOT EXISTS "updated_at" TIMESTAMP WITH TIME ZONE DEFAULT timezone('utc'::text, now());

-- 4.4 Partial Unique Constraint (At most one active opening balance per entity per station)
CREATE UNIQUE INDEX IF NOT EXISTS "idx_opening_balances_active_unique"
ON public."OpeningBalances" ("station_id", "EntityType", "EntityIdentifier")
WHERE "IsActive" = TRUE;

-- 4.5 Performance Indexes
CREATE INDEX IF NOT EXISTS "idx_opening_balances_station_id" ON public."OpeningBalances" ("station_id");
CREATE INDEX IF NOT EXISTS "idx_opening_balances_creditor_id" ON public."OpeningBalances" ("CreditorId");
CREATE INDEX IF NOT EXISTS "idx_opening_balances_updated_at" ON public."OpeningBalances" ("updated_at");

-- 4.6 Check for Orphaned CreditorId References (if table pre-existed)
DO $$
DECLARE
    v_cred_orphans INT := 0;
BEGIN
    SELECT COUNT(*) INTO v_cred_orphans
    FROM public."OpeningBalances" o
    LEFT JOIN public."Creditors" c ON o."CreditorId" = c."SyncGuid"
    WHERE o."CreditorId" IS NOT NULL AND c."SyncGuid" IS NULL;

    IF v_cred_orphans > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % orphaned CreditorId references in OpeningBalances without matching Creditors.SyncGuid.', v_cred_orphans;
    END IF;
END $$;

-- 4.7 Attach Foreign Key to Creditors(SyncGuid) ON DELETE SET NULL
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        WHERE nsp.nspname = 'public'
          AND rel.relname = 'OpeningBalances'
          AND con.conname = 'fk_opening_balances_creditor'
    ) THEN
        ALTER TABLE public."OpeningBalances"
        ADD CONSTRAINT "fk_opening_balances_creditor"
        FOREIGN KEY ("CreditorId")
        REFERENCES public."Creditors"("SyncGuid")
        ON DELETE SET NULL;
        RAISE NOTICE 'Created FK fk_opening_balances_creditor -> Creditors(SyncGuid) ON DELETE SET NULL';
    END IF;
END $$;


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 5: BULLETPROOF STATION IDENTITY IMMUTABILITY TRIGGERS
-- ──────────────────────────────────────────────────────────────────────────────

-- 5.1 Trigger for DsmQrPayments
CREATE OR REPLACE FUNCTION public.fn_sync_dsm_qr_payments_station_and_modtime()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    v_old_effective TEXT;
    v_new_effective TEXT;
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NULLIF(TRIM(NEW."station_id"), '') IS NOT NULL AND NULLIF(TRIM(NEW."StationId"), '') IS NOT NULL THEN
            IF TRIM(NEW."station_id") <> TRIM(NEW."StationId") THEN
                RAISE EXCEPTION 'Station identifier mismatch on INSERT: station_id (%), StationId (%)', NEW."station_id", NEW."StationId";
            END IF;
        END IF;
        v_new_effective := COALESCE(NULLIF(TRIM(NEW."station_id"), ''), NULLIF(TRIM(NEW."StationId"), ''));
        IF v_new_effective IS NULL THEN
            RAISE EXCEPTION 'A non-empty station identifier is required on INSERT into DsmQrPayments.';
        END IF;
        NEW."station_id" := v_new_effective;
        NEW."StationId" := v_new_effective;
    ELSIF TG_OP = 'UPDATE' THEN
        -- Reject conflicting incoming updates
        IF NULLIF(TRIM(NEW."station_id"), '') IS NOT NULL AND NULLIF(TRIM(NEW."StationId"), '') IS NOT NULL THEN
            IF TRIM(NEW."station_id") <> TRIM(NEW."StationId") THEN
                RAISE EXCEPTION 'Station identifier mismatch on UPDATE: station_id (%), StationId (%)', NEW."station_id", NEW."StationId";
            END IF;
        END IF;

        v_old_effective := COALESCE(NULLIF(TRIM(OLD."station_id"), ''), NULLIF(TRIM(OLD."StationId"), ''));
        v_new_effective := COALESCE(NULLIF(TRIM(NEW."station_id"), ''), NULLIF(TRIM(NEW."StationId"), ''));

        IF v_old_effective IS NOT NULL THEN
            IF v_new_effective IS NULL THEN
                RAISE EXCEPTION 'Clearing an established station identifier is prohibited.';
            END IF;
            IF v_new_effective <> v_old_effective THEN
                RAISE EXCEPTION 'Station identifier is immutable once established. Cannot change % to %.', v_old_effective, v_new_effective;
            END IF;
        END IF;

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

-- 5.2 Trigger for OpeningBalances
CREATE OR REPLACE FUNCTION public.fn_sync_opening_balances_station_and_modtime()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NULLIF(TRIM(NEW."station_id"), '') IS NULL THEN
            RAISE EXCEPTION 'station_id is required on INSERT into OpeningBalances.';
        END IF;
    ELSIF TG_OP = 'UPDATE' THEN
        IF NULLIF(TRIM(OLD."station_id"), '') IS NOT NULL THEN
            IF NULLIF(TRIM(NEW."station_id"), '') IS NULL THEN
                RAISE EXCEPTION 'Clearing station_id on OpeningBalances is prohibited.';
            END IF;
            IF TRIM(NEW."station_id") <> TRIM(OLD."station_id") THEN
                RAISE EXCEPTION 'station_id is immutable on OpeningBalances. Cannot change % to %.', OLD."station_id", NEW."station_id";
            END IF;
        END IF;
    END IF;

    NEW."updated_at" := CURRENT_TIMESTAMP;
    NEW."UpdatedAt" := CURRENT_TIMESTAMP;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_opening_balances_station_modtime ON public."OpeningBalances";
CREATE TRIGGER trg_opening_balances_station_modtime
BEFORE INSERT OR UPDATE ON public."OpeningBalances"
FOR EACH ROW EXECUTE FUNCTION public.fn_sync_opening_balances_station_and_modtime();


-- ──────────────────────────────────────────────────────────────────────────────
-- SECTION 6: ROW LEVEL SECURITY & LEAST-PRIVILEGE CLIENT PERMISSIONS
-- ──────────────────────────────────────────────────────────────────────────────

-- 6.1 Enable RLS
ALTER TABLE public."DsmQrPayments" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."OpeningBalances" ENABLE ROW LEVEL SECURITY;

-- 6.2 Security Architectural Disclosure:
-- The deployed PyroSync desktop client connects to Supabase using the anon key.
-- PostgREST requests do not contain a station-scoped authenticated JWT claim.
-- auth.uid() evaluates to NULL for desktop sync.
-- Therefore, USING (true) policies are strictly required for the deployed client to function.
-- Table-level triggers enforce write immutability and prevent cross-station identifier tampering,
-- but do not provide cryptographic tenant isolation for SELECT queries under the anon key.
DROP POLICY IF EXISTS "Enable desktop and pwa access to DsmQrPayments" ON public."DsmQrPayments";
CREATE POLICY "Enable desktop and pwa access to DsmQrPayments"
ON public."DsmQrPayments"
FOR ALL
USING (true)
WITH CHECK (true);

DROP POLICY IF EXISTS "Enable desktop access to OpeningBalances" ON public."OpeningBalances";
CREATE POLICY "Enable desktop access to OpeningBalances"
ON public."OpeningBalances"
FOR ALL
USING (true)
WITH CHECK (true);

-- 6.3 Explicit Least-Privilege Grants (CRUD only; no DDL or TRUNCATE)
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE public."DsmQrPayments" TO anon, authenticated, service_role;
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE public."OpeningBalances" TO anon, authenticated, service_role;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_class WHERE relkind = 'S' AND relname = 'DsmQrPayments_Id_seq') THEN
        GRANT USAGE, SELECT ON SEQUENCE public."DsmQrPayments_Id_seq" TO anon, authenticated, service_role;
    END IF;
END $$;

COMMIT;
