-- ==============================================================================
-- Supabase DsmQrPayments Recovery: Read-Only Preflight Diagnostics
-- Target: Supabase Cloud Database (PostgreSQL 15+ / PostgREST)
-- Client: PyroSync Automation (Mitali Service Station / Shree Mahakaleshwar Petroleum)
-- Date: 2026-11-02
-- File: supabase/migrations/20261102_qr_preflight_diagnostics.sql
--
-- Instructions: Run this script in the Supabase SQL Editor BEFORE running the migration.
-- Every check produces an explicit PASS/FAIL result set with actionable diagnostics.
--
-- RESILIENCE GUARANTEE:
-- This script safely inspects the production database even when target migration
-- columns (SyncGuid, DsmEntryId, local_id, station_id) or base identity columns (Slot, Tid)
-- are missing. Missing or incompatible columns produce explicit visible FAIL results
-- without causing PostgreSQL parser errors (42703 undefined_column).
-- All operations are strictly READ-ONLY.
-- ==============================================================================

DROP TABLE IF EXISTS temp_preflight_results;
CREATE TEMP TABLE temp_preflight_results (
    check_id INT,
    check_category TEXT,
    check_name TEXT,
    status TEXT, -- 'PASS', 'FAIL: ...', 'ACTION REQUIRED: ...'
    details TEXT
);

DO $$
DECLARE
    -- Table existence
    v_has_table_qr BOOLEAN := FALSE;
    v_has_table_entries BOOLEAN := FALSE;
    v_has_table_sub BOOLEAN := FALSE;
    
    -- Base required identity columns
    v_has_id BOOLEAN := FALSE;
    v_has_amount BOOLEAN := FALSE;
    v_has_date BOOLEAN := FALSE;
    v_has_dsmname BOOLEAN := FALSE;
    v_has_targetdsmname BOOLEAN := FALSE;
    v_has_slot BOOLEAN := FALSE;
    v_has_tid BOOLEAN := FALSE;
    v_has_batch BOOLEAN := FALSE;
    
    -- Migration target columns
    v_has_syncguid BOOLEAN := FALSE;
    v_has_dsmentryid BOOLEAN := FALSE;
    v_has_submissionid BOOLEAN := FALSE;
    v_has_local_id BOOLEAN := FALSE;
    v_has_station_id BOOLEAN := FALSE;
    v_has_StationId BOOLEAN := FALSE;
    v_has_machine_id BOOLEAN := FALSE;
    v_has_createdat BOOLEAN := FALSE;
    v_has_updated_at BOOLEAN := FALSE;
    
    -- Candidate prerequisites validation
    v_prereqs_ready BOOLEAN := FALSE;
    v_missing_prereqs_list TEXT := '';
    
    -- Parent uniqueness
    v_entries_unique BOOLEAN := FALSE;
    v_sub_unique BOOLEAN := FALSE;
    v_conname_entries TEXT := 'NONE';
    v_conname_sub TEXT := 'NONE';
    
    -- Table stats
    v_qr_row_count INT := 0;
    v_missing_station_count INT := 0;
    v_conflict_station_count INT := 0;
    
    -- Dynamic query clauses
    v_rec1_clause TEXT := '';
    v_rec5_clause TEXT := '';
    v_reconcile_filter TEXT := '';
    
    -- Candidate matches
    v_cand_count_1 INT := 0;
    v_cand_count_5 INT := 0;
    v_cand_id_1 BIGINT := NULL;
    v_cand_id_5 BIGINT := NULL;
    v_cand_guid_1 UUID := NULL;
    v_cand_guid_5 UUID := NULL;
    
    -- Conflict counts
    v_local_id_conflict_1 INT := 0;
    v_local_id_conflict_5 INT := 0;
    v_entry_conflict_1 INT := 0;
    v_entry_conflict_5 INT := 0;
    v_collision_1 INT := 0;
    v_collision_5 INT := 0;
    
    -- GUID distribution
    v_dup_syncguid_count INT := 0;
    v_null_syncguid_count INT := 0;
    v_unresolved_null_count INT := 0;
    
    -- Orphans
    v_orphans_entry INT := 0;
    v_orphans_sub INT := 0;
    
    r RECORD;
    v_query TEXT;
BEGIN
    -- ──────────────────────────────────────────────────────────────────────────
    -- 1. Table Existence Gate
    -- ──────────────────────────────────────────────────────────────────────────
    SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'DsmQrPayments') INTO v_has_table_qr;
    SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'DsmEntries') INTO v_has_table_entries;
    SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'DsmSubmissions') INTO v_has_table_sub;

    INSERT INTO temp_preflight_results VALUES (
        1, 'Table Existence', 'Table DsmQrPayments', 
        CASE WHEN v_has_table_qr THEN 'PASS' ELSE 'FAIL: Table DsmQrPayments does not exist' END,
        CASE WHEN v_has_table_qr THEN 'Table exists in public schema' ELSE 'Missing base table' END
    );
    INSERT INTO temp_preflight_results VALUES (
        2, 'Table Existence', 'Table DsmEntries (Parent)', 
        CASE WHEN v_has_table_entries THEN 'PASS' ELSE 'FAIL: Table DsmEntries does not exist' END,
        CASE WHEN v_has_table_entries THEN 'Parent table exists in public schema' ELSE 'Missing parent table DsmEntries' END
    );
    INSERT INTO temp_preflight_results VALUES (
        3, 'Table Existence', 'Table DsmSubmissions (Parent)', 
        CASE WHEN v_has_table_sub THEN 'PASS' ELSE 'FAIL: Table DsmSubmissions does not exist' END,
        CASE WHEN v_has_table_sub THEN 'Parent table exists in public schema' ELSE 'Missing parent table DsmSubmissions' END
    );

    IF NOT v_has_table_qr THEN
        RETURN;
    END IF;

    -- Inspect existing columns and data types safely through information_schema
    FOR r IN
        SELECT column_name, data_type, udt_name
        FROM information_schema.columns
        WHERE table_schema = 'public' AND table_name = 'DsmQrPayments'
    LOOP
        IF r.column_name = 'Id' AND r.data_type IN ('bigint', 'integer', 'smallint') THEN
            v_has_id := TRUE;
        ELSIF r.column_name = 'Amount' AND r.data_type IN ('double precision', 'numeric', 'real') THEN
            v_has_amount := TRUE;
        ELSIF r.column_name = 'Date' AND r.data_type IN ('date', 'timestamp without time zone', 'timestamp with time zone') THEN
            v_has_date := TRUE;
        ELSIF r.column_name = 'DsmName' AND r.data_type IN ('character varying', 'text', 'character') THEN
            v_has_dsmname := TRUE;
        ELSIF r.column_name = 'TargetDsmName' AND r.data_type IN ('character varying', 'text', 'character') THEN
            v_has_targetdsmname := TRUE;
        ELSIF r.column_name = 'Slot' AND r.data_type IN ('character varying', 'text', 'character') THEN
            v_has_slot := TRUE;
        ELSIF r.column_name = 'Tid' AND r.data_type IN ('character varying', 'text', 'character') THEN
            v_has_tid := TRUE;
        ELSIF r.column_name = 'Batch' AND r.data_type IN ('character varying', 'text', 'character') THEN
            v_has_batch := TRUE;
        ELSIF r.column_name = 'SyncGuid' AND r.udt_name = 'uuid' THEN
            v_has_syncguid := TRUE;
        ELSIF r.column_name = 'DsmEntryId' AND r.udt_name = 'uuid' THEN
            v_has_dsmentryid := TRUE;
        ELSIF r.column_name = 'SubmissionId' AND r.udt_name = 'uuid' THEN
            v_has_submissionid := TRUE;
        ELSIF r.column_name = 'local_id' AND r.data_type IN ('integer', 'bigint', 'smallint') THEN
            v_has_local_id := TRUE;
        ELSIF r.column_name = 'station_id' AND r.data_type IN ('text', 'character varying', 'character') THEN
            v_has_station_id := TRUE;
        ELSIF r.column_name = 'StationId' AND r.data_type IN ('text', 'character varying', 'character') THEN
            v_has_StationId := TRUE;
        ELSIF r.column_name = 'machine_id' AND r.data_type IN ('text', 'character varying', 'character') THEN
            v_has_machine_id := TRUE;
        ELSIF r.column_name = 'CreatedAt' AND r.data_type IN ('timestamp with time zone', 'timestamp without time zone') THEN
            v_has_createdat := TRUE;
        ELSIF r.column_name = 'updated_at' AND r.data_type IN ('timestamp with time zone', 'timestamp without time zone') THEN
            v_has_updated_at := TRUE;
        END IF;
    END LOOP;

    -- Evaluate candidate matching prerequisites: ALL base identity columns must exist and have compatible types
    v_prereqs_ready := v_has_id AND v_has_amount AND v_has_date AND v_has_dsmname AND v_has_targetdsmname AND v_has_slot AND v_has_tid;

    IF NOT v_prereqs_ready THEN
        v_missing_prereqs_list := '';
        IF NOT v_has_id THEN v_missing_prereqs_list := v_missing_prereqs_list || 'Id, '; END IF;
        IF NOT v_has_amount THEN v_missing_prereqs_list := v_missing_prereqs_list || 'Amount, '; END IF;
        IF NOT v_has_date THEN v_missing_prereqs_list := v_missing_prereqs_list || 'Date, '; END IF;
        IF NOT v_has_dsmname THEN v_missing_prereqs_list := v_missing_prereqs_list || 'DsmName, '; END IF;
        IF NOT v_has_targetdsmname THEN v_missing_prereqs_list := v_missing_prereqs_list || 'TargetDsmName, '; END IF;
        IF NOT v_has_slot THEN v_missing_prereqs_list := v_missing_prereqs_list || 'Slot, '; END IF;
        IF NOT v_has_tid THEN v_missing_prereqs_list := v_missing_prereqs_list || 'Tid, '; END IF;
        v_missing_prereqs_list := rtrim(v_missing_prereqs_list, ', ');
    END IF;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 2. Required Migration Target Column Existence Diagnostics
    -- ──────────────────────────────────────────────────────────────────────────
    INSERT INTO temp_preflight_results VALUES (
        4, 'Schema Diagnosis', 'Column SyncGuid',
        CASE WHEN v_has_syncguid THEN 'PASS' ELSE 'ACTION REQUIRED: Column SyncGuid is missing from DsmQrPayments' END,
        CASE WHEN v_has_syncguid THEN 'Column exists with UUID type' ELSE 'Required by PostgREST on_conflict=SyncGuid; will be added by migration' END
    );
    INSERT INTO temp_preflight_results VALUES (
        5, 'Schema Diagnosis', 'Column DsmEntryId',
        CASE WHEN v_has_dsmentryid THEN 'PASS' ELSE 'ACTION REQUIRED: Column DsmEntryId is missing from DsmQrPayments' END,
        CASE WHEN v_has_dsmentryid THEN 'Column exists with UUID type' ELSE 'Required by desktop sync; will be added by migration' END
    );
    INSERT INTO temp_preflight_results VALUES (
        6, 'Schema Diagnosis', 'Column local_id',
        CASE WHEN v_has_local_id THEN 'PASS' ELSE 'ACTION REQUIRED: Column local_id is missing from DsmQrPayments' END,
        CASE WHEN v_has_local_id THEN 'Column exists with integer type' ELSE 'Required for desktop sync mappings; will be added by migration' END
    );
    INSERT INTO temp_preflight_results VALUES (
        7, 'Schema Diagnosis', 'Column station_id (snake_case)',
        CASE WHEN v_has_station_id THEN 'PASS' ELSE 'ACTION REQUIRED: Column station_id is missing from DsmQrPayments' END,
        CASE WHEN v_has_station_id THEN 'Column exists with text type' ELSE 'Required for desktop sync queries; will be added by migration' END
    );

    -- ──────────────────────────────────────────────────────────────────────────
    -- 3. Parent Column Single-Column Uniqueness Gates
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_has_table_entries THEN
        SELECT EXISTS (
            SELECT 1 FROM pg_constraint con
            JOIN pg_class rel ON rel.oid = con.conrelid
            JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
            JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
            WHERE nsp.nspname = 'public' AND rel.relname = 'DsmEntries'
              AND cardinality(con.conkey) = 1 AND att.attname = 'SyncGuid' AND con.contype IN ('p', 'u')
        ) INTO v_entries_unique;

        SELECT con.conname INTO v_conname_entries
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public' AND rel.relname = 'DsmEntries'
          AND cardinality(con.conkey) = 1 AND att.attname = 'SyncGuid' AND con.contype IN ('p', 'u')
        LIMIT 1;
    END IF;

    INSERT INTO temp_preflight_results VALUES (
        8, 'Parent Uniqueness', 'DsmEntries.SyncGuid Uniqueness Gate',
        CASE WHEN v_entries_unique THEN 'PASS' ELSE 'FAIL: DsmEntries.SyncGuid lacks single-column UNIQUE/PK constraint' END,
        format('Constraint: %s', COALESCE(v_conname_entries, 'NONE'))
    );

    IF v_has_table_sub THEN
        SELECT EXISTS (
            SELECT 1 FROM pg_constraint con
            JOIN pg_class rel ON rel.oid = con.conrelid
            JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
            JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
            WHERE nsp.nspname = 'public' AND rel.relname = 'DsmSubmissions'
              AND cardinality(con.conkey) = 1 AND att.attname = 'Id' AND con.contype IN ('p', 'u')
        ) INTO v_sub_unique;

        SELECT con.conname INTO v_conname_sub
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        WHERE nsp.nspname = 'public' AND rel.relname = 'DsmSubmissions'
          AND cardinality(con.conkey) = 1 AND att.attname = 'Id' AND con.contype IN ('p', 'u')
        LIMIT 1;
    END IF;

    INSERT INTO temp_preflight_results VALUES (
        9, 'Parent Uniqueness', 'DsmSubmissions.Id Uniqueness Gate',
        CASE WHEN v_sub_unique THEN 'PASS' ELSE 'FAIL: DsmSubmissions.Id lacks single-column UNIQUE/PK constraint' END,
        format('Constraint: %s', COALESCE(v_conname_sub, 'NONE'))
    );

    -- ──────────────────────────────────────────────────────────────────────────
    -- 4. Existing Column Type Compatibility & Base Column Presence (Check 10)
    --    - Text, varchar, char types MUST PASS for text columns.
    --    - Incompatible types MUST FAIL.
    --    - Required base identity columns (Slot, Tid) MUST FAIL if missing.
    -- ──────────────────────────────────────────────────────────────────────────
    FOR r IN
        SELECT column_name, data_type, udt_name
        FROM information_schema.columns
        WHERE table_schema = 'public' AND table_name = 'DsmQrPayments'
        ORDER BY ordinal_position
    LOOP
        INSERT INTO temp_preflight_results VALUES (
            10, 'Column Types', format('Column %s Data Type', r.column_name),
            CASE 
                WHEN r.column_name = 'Id' AND r.data_type IN ('bigint', 'integer', 'smallint') THEN 'PASS'
                WHEN r.column_name = 'Amount' AND r.data_type IN ('double precision', 'numeric', 'real') THEN 'PASS'
                WHEN r.column_name = 'Date' AND r.data_type IN ('date', 'timestamp without time zone', 'timestamp with time zone') THEN 'PASS'
                WHEN r.column_name IN ('DsmName', 'TargetDsmName', 'Slot', 'Tid', 'Batch') AND r.data_type IN ('character varying', 'text', 'character') THEN 'PASS'
                WHEN r.column_name IN ('SyncGuid', 'DsmEntryId', 'SubmissionId') AND r.udt_name = 'uuid' THEN 'PASS'
                WHEN r.column_name = 'local_id' AND r.data_type IN ('integer', 'bigint', 'smallint') THEN 'PASS'
                WHEN r.column_name IN ('station_id', 'StationId', 'machine_id') AND r.data_type IN ('text', 'character varying', 'character') THEN 'PASS'
                WHEN r.column_name IN ('CreatedAt', 'updated_at') AND r.data_type IN ('timestamp with time zone', 'timestamp without time zone') THEN 'PASS'
                ELSE 'FAIL: Incompatible data type for migration'
            END,
            format('type=%s (udt=%s)', r.data_type, r.udt_name)
        );
    END LOOP;

    -- Explicitly report missing required base identity columns in Check 10
    IF NOT v_has_slot THEN
        INSERT INTO temp_preflight_results VALUES (
            10, 'Column Types', 'Column Slot Data Type',
            'FAIL: Column Slot is missing from DsmQrPayments',
            'Required base identity column; must be added by migration before candidate reconciliation'
        );
    END IF;
    IF NOT v_has_tid THEN
        INSERT INTO temp_preflight_results VALUES (
            10, 'Column Types', 'Column Tid Data Type',
            'FAIL: Column Tid is missing from DsmQrPayments',
            'Required base identity column; must be added by migration before candidate reconciliation'
        );
    END IF;

    -- Check total row count in DsmQrPayments
    EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments"' INTO v_qr_row_count;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 5. Station Identity Presence & Conflict Diagnostics
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_has_station_id AND v_has_StationId THEN
        EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE NULLIF(TRIM(COALESCE("station_id", '''')), '''') IS NULL AND NULLIF(TRIM(COALESCE("StationId", '''')), '''') IS NULL' INTO v_missing_station_count;
        EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE NULLIF(TRIM("station_id"), '''') IS NOT NULL AND NULLIF(TRIM("StationId"), '''') IS NOT NULL AND TRIM("station_id") <> TRIM("StationId")' INTO v_conflict_station_count;
    ELSIF v_has_StationId THEN
        EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE NULLIF(TRIM(COALESCE("StationId", '''')), '''') IS NULL' INTO v_missing_station_count;
        v_conflict_station_count := 0;
    ELSIF v_has_station_id THEN
        EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE NULLIF(TRIM(COALESCE("station_id", '''')), '''') IS NULL' INTO v_missing_station_count;
        v_conflict_station_count := 0;
    ELSE
        v_missing_station_count := v_qr_row_count;
        v_conflict_station_count := 0;
    END IF;

    INSERT INTO temp_preflight_results VALUES (
        11, 'Station Identity', 'Missing Station Identity Check',
        CASE WHEN v_missing_station_count = 0 THEN 'PASS' ELSE 'FAIL: Rows found without established station identity' END,
        format('%s rows lack an established station identifier. Migration aborts if > 0.', v_missing_station_count)
    );
    INSERT INTO temp_preflight_results VALUES (
        12, 'Station Identity', 'Conflicting Station Identifiers Check',
        CASE WHEN v_conflict_station_count = 0 THEN 'PASS' ELSE 'FAIL: Conflicting station_id and StationId detected' END,
        format('%s rows have conflicting station_id and StationId values.', v_conflict_station_count)
    );

    -- ──────────────────────────────────────────────────────────────────────────
    -- Build Candidate Filters: NO WEAKENED MATCHING
    -- Must include Slot and Tid unconditionally!
    -- local_id and DsmEntryId are optional only where migration adds them initially.
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_prereqs_ready THEN
        v_rec1_clause := 'ABS("Amount" - 4540.0) < 0.001 AND "Date" = ''2026-10-24'' AND TRIM("DsmName") = ''KARTIK BHOJALE'' AND TRIM("TargetDsmName") = ''KARTIK BHOJALE'' AND ("Slot" IS NULL OR TRIM("Slot") = ''Day'') AND ("Tid" IS NULL OR TRIM("Tid") = '''')';
        IF v_has_local_id THEN v_rec1_clause := v_rec1_clause || ' AND ("local_id" IS NULL OR "local_id" = 1)'; END IF;
        IF v_has_dsmentryid THEN v_rec1_clause := v_rec1_clause || ' AND ("DsmEntryId" IS NULL OR "DsmEntryId" = ''b583e4e4-b38b-4b4a-b08c-38a25d770650''::uuid)'; END IF;

        v_rec5_clause := 'ABS("Amount" - 13055.39) < 0.001 AND "Date" = ''2026-10-27'' AND TRIM("DsmName") = ''KARTIK BHOJALE'' AND TRIM("TargetDsmName") = ''KARTIK BHOJALE'' AND ("Slot" IS NULL OR TRIM("Slot") = ''Day'') AND ("Tid" IS NULL OR TRIM("Tid") = '''')';
        IF v_has_local_id THEN v_rec5_clause := v_rec5_clause || ' AND ("local_id" IS NULL OR "local_id" = 5)'; END IF;
        IF v_has_dsmentryid THEN v_rec5_clause := v_rec5_clause || ' AND ("DsmEntryId" IS NULL OR "DsmEntryId" = ''5b0e8b07-51ce-4639-accc-1a5cbb0d4921''::uuid)'; END IF;
    END IF;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 6. Target GUID Collisions (Safe Dynamic Execution)
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_has_syncguid THEN
        IF v_prereqs_ready THEN
            v_query := 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = ''d1cb98da-ed40-4f54-aacc-98a7cb2bc4f1''::uuid AND NOT (' || v_rec1_clause || ')';
            EXECUTE v_query INTO v_collision_1;

            v_query := 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = ''79521bc9-d379-4c2a-b542-f1f803f2528b''::uuid AND NOT (' || v_rec5_clause || ')';
            EXECUTE v_query INTO v_collision_5;

            INSERT INTO temp_preflight_results VALUES (
                13, 'GUID Collision', 'Target GUID 1 Collision Check (d1cb98da-...)',
                CASE WHEN v_collision_1 = 0 THEN 'PASS' ELSE 'FAIL: Target GUID 1 belongs to another logical payment' END,
                format('Collisions detected: %s', v_collision_1)
            );
            INSERT INTO temp_preflight_results VALUES (
                14, 'GUID Collision', 'Target GUID 5 Collision Check (79521bc9-...)',
                CASE WHEN v_collision_5 = 0 THEN 'PASS' ELSE 'FAIL: Target GUID 5 belongs to another logical payment' END,
                format('Collisions detected: %s', v_collision_5)
            );
        ELSE
            EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = ''d1cb98da-ed40-4f54-aacc-98a7cb2bc4f1''::uuid' INTO v_collision_1;
            EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" = ''79521bc9-d379-4c2a-b542-f1f803f2528b''::uuid' INTO v_collision_5;

            INSERT INTO temp_preflight_results VALUES (
                13, 'GUID Collision', 'Target GUID 1 Collision Check (d1cb98da-...)',
                'FAIL: Cannot perform collision check; required identity columns missing',
                format('Target GUID 1 in table: %s (Missing identity columns: %s)', v_collision_1, v_missing_prereqs_list)
            );
            INSERT INTO temp_preflight_results VALUES (
                14, 'GUID Collision', 'Target GUID 5 Collision Check (79521bc9-...)',
                'FAIL: Cannot perform collision check; required identity columns missing',
                format('Target GUID 5 in table: %s (Missing identity columns: %s)', v_collision_5, v_missing_prereqs_list)
            );
        END IF;
    ELSE
        INSERT INTO temp_preflight_results VALUES (
            13, 'GUID Collision', 'Target GUID 1 Collision Check', 'PASS', 'SyncGuid column does not exist yet (zero collisions possible)'
        );
        INSERT INTO temp_preflight_results VALUES (
            14, 'GUID Collision', 'Target GUID 5 Collision Check', 'PASS', 'SyncGuid column does not exist yet (zero collisions possible)'
        );
    END IF;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 7. Active Payment Candidate Identification & Ambiguity
    --    Requires all identity columns (including Slot, Tid) to exist!
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_prereqs_ready THEN
        v_query := 'SELECT COUNT(*), MIN("Id") FROM public."DsmQrPayments" WHERE ' || v_rec1_clause;
        EXECUTE v_query INTO v_cand_count_1, v_cand_id_1;

        INSERT INTO temp_preflight_results VALUES (
            15, 'Candidate Identification', 'Record 1 Candidate Unambiguity',
            CASE 
                WHEN v_cand_count_1 = 1 THEN 'PASS'
                WHEN v_cand_count_1 = 0 AND v_qr_row_count = 0 THEN 'ACTION REQUIRED: Table DsmQrPayments is empty. Zero historical candidate rows present.'
                WHEN v_cand_count_1 = 0 THEN 'FAIL: Expected candidate row for Record 1 not found'
                ELSE 'FAIL: Ambiguous candidate rows found for Record 1'
            END,
            format('Matches: %s (candidate Id: %s)', v_cand_count_1, COALESCE(v_cand_id_1::text, 'NONE'))
        );

        v_query := 'SELECT COUNT(*), MIN("Id") FROM public."DsmQrPayments" WHERE ' || v_rec5_clause;
        EXECUTE v_query INTO v_cand_count_5, v_cand_id_5;

        INSERT INTO temp_preflight_results VALUES (
            16, 'Candidate Identification', 'Record 5 Candidate Unambiguity',
            CASE 
                WHEN v_cand_count_5 = 1 THEN 'PASS'
                WHEN v_cand_count_5 = 0 AND v_qr_row_count = 0 THEN 'ACTION REQUIRED: Table DsmQrPayments is empty. Zero historical candidate rows present.'
                WHEN v_cand_count_5 = 0 THEN 'FAIL: Expected candidate row for Record 5 not found'
                ELSE 'FAIL: Ambiguous candidate rows found for Record 5'
            END,
            format('Matches: %s (candidate Id: %s)', v_cand_count_5, COALESCE(v_cand_id_5::text, 'NONE'))
        );

        -- Check for local_id disagreements if column exists
        IF v_has_local_id THEN
            EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "local_id" = 1 AND NOT (' || v_rec1_clause || ')' INTO v_local_id_conflict_1;
            EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "local_id" = 5 AND NOT (' || v_rec5_clause || ')' INTO v_local_id_conflict_5;

            INSERT INTO temp_preflight_results VALUES (
                17, 'Candidate Identification', 'local_id vs Logical Fields Agreement',
                CASE WHEN (v_local_id_conflict_1 + v_local_id_conflict_5) = 0 THEN 'PASS' ELSE 'FAIL: local_id disagrees with payment fields' END,
                format('Disagreements: Record 1 = %s, Record 5 = %s', v_local_id_conflict_1, v_local_id_conflict_5)
            );
        ELSE
            INSERT INTO temp_preflight_results VALUES (
                17, 'Candidate Identification', 'local_id vs Logical Fields Agreement',
                'PASS', 'Column local_id does not exist yet (no local_id conflicts possible)'
            );
        END IF;

        -- Check for parent DsmEntryId conflicts if column exists
        IF v_has_dsmentryid THEN
            EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE (' || v_rec1_clause || ') AND "DsmEntryId" IS NOT NULL AND "DsmEntryId" <> ''b583e4e4-b38b-4b4a-b08c-38a25d770650''::uuid' INTO v_entry_conflict_1;
            EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE (' || v_rec5_clause || ') AND "DsmEntryId" IS NOT NULL AND "DsmEntryId" <> ''5b0e8b07-51ce-4639-accc-1a5cbb0d4921''::uuid' INTO v_entry_conflict_5;

            INSERT INTO temp_preflight_results VALUES (
                18, 'Candidate Identification', 'DsmEntryId Parent Agreement',
                CASE WHEN (v_entry_conflict_1 + v_entry_conflict_5) = 0 THEN 'PASS' ELSE 'FAIL: DsmEntryId parent mismatch detected' END,
                format('Mismatches: Record 1 = %s, Record 5 = %s', v_entry_conflict_1, v_entry_conflict_5)
            );
        ELSE
            INSERT INTO temp_preflight_results VALUES (
                18, 'Candidate Identification', 'DsmEntryId Parent Agreement',
                'PASS', 'Column DsmEntryId does not exist yet (no parent FK conflicts possible)'
            );
        END IF;
    ELSE
        -- Identity columns missing: produce explicit FAIL without weakened matching
        INSERT INTO temp_preflight_results VALUES (
            15, 'Candidate Identification', 'Record 1 Candidate Unambiguity',
            'FAIL: Cannot identify candidates; required identity columns missing or incompatible',
            format('Missing/incompatible identity columns: %s', v_missing_prereqs_list)
        );
        INSERT INTO temp_preflight_results VALUES (
            16, 'Candidate Identification', 'Record 5 Candidate Unambiguity',
            'FAIL: Cannot identify candidates; required identity columns missing or incompatible',
            format('Missing/incompatible identity columns: %s', v_missing_prereqs_list)
        );
        INSERT INTO temp_preflight_results VALUES (
            17, 'Candidate Identification', 'local_id vs Logical Fields Agreement',
            'FAIL: Cannot check local_id agreement; required identity columns missing or incompatible',
            format('Missing/incompatible identity columns: %s', v_missing_prereqs_list)
        );
        INSERT INTO temp_preflight_results VALUES (
            18, 'Candidate Identification', 'DsmEntryId Parent Agreement',
            'FAIL: Cannot check parent DsmEntryId agreement; required identity columns missing or incompatible',
            format('Missing/incompatible identity columns: %s', v_missing_prereqs_list)
        );
    END IF;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 8. Existing Non-Null SyncGuid Preservation on Candidates
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_has_syncguid AND v_cand_id_1 IS NOT NULL THEN
        EXECUTE format('SELECT "SyncGuid" FROM public."DsmQrPayments" WHERE "Id" = %s', v_cand_id_1) INTO v_cand_guid_1;
        INSERT INTO temp_preflight_results VALUES (
            19, 'GUID Preservation', 'Record 1 Candidate Existing GUID',
            CASE 
                WHEN v_cand_guid_1 IS NULL THEN 'PASS: SyncGuid is NULL (ready for deterministic assignment)'
                WHEN v_cand_guid_1 = 'd1cb98da-ed40-4f54-aacc-98a7cb2bc4f1'::uuid THEN 'PASS: Candidate already holds target SyncGuid'
                ELSE 'FAIL: Candidate already holds a DIFFERENT non-null SyncGuid'
            END,
            format('Current SyncGuid on candidate row %s: %s', v_cand_id_1, COALESCE(v_cand_guid_1::text, 'NULL'))
        );
    ELSE
        INSERT INTO temp_preflight_results VALUES (
            19, 'GUID Preservation', 'Record 1 Candidate Existing GUID',
            'PASS', 'SyncGuid column missing or candidate row not resolved; zero existing GUIDs to overwrite'
        );
    END IF;

    IF v_has_syncguid AND v_cand_id_5 IS NOT NULL THEN
        EXECUTE format('SELECT "SyncGuid" FROM public."DsmQrPayments" WHERE "Id" = %s', v_cand_id_5) INTO v_cand_guid_5;
        INSERT INTO temp_preflight_results VALUES (
            20, 'GUID Preservation', 'Record 5 Candidate Existing GUID',
            CASE 
                WHEN v_cand_guid_5 IS NULL THEN 'PASS: SyncGuid is NULL (ready for deterministic assignment)'
                WHEN v_cand_guid_5 = '79521bc9-d379-4c2a-b542-f1f803f2528b'::uuid THEN 'PASS: Candidate already holds target SyncGuid'
                ELSE 'FAIL: Candidate already holds a DIFFERENT non-null SyncGuid'
            END,
            format('Current SyncGuid on candidate row %s: %s', v_cand_id_5, COALESCE(v_cand_guid_5::text, 'NULL'))
        );
    ELSE
        INSERT INTO temp_preflight_results VALUES (
            20, 'GUID Preservation', 'Record 5 Candidate Existing GUID',
            'PASS', 'SyncGuid column missing or candidate row not resolved; zero existing GUIDs to overwrite'
        );
    END IF;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 9. Duplicate & Unresolved Historical SyncGuids (Check 21 & Check 22)
    --    Check 22 evaluates ALL existing rows needing reconciliation.
    --    Whether SyncGuid exists or is missing, evaluates every existing row against
    --    full Record 1 and Record 5 candidate specifications.
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_has_syncguid THEN
        EXECUTE 'SELECT COUNT(*) FROM (SELECT "SyncGuid" FROM public."DsmQrPayments" WHERE "SyncGuid" IS NOT NULL GROUP BY "SyncGuid" HAVING COUNT(*) > 1) d' INTO v_dup_syncguid_count;
        EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" WHERE "SyncGuid" IS NULL' INTO v_null_syncguid_count;
        
        INSERT INTO temp_preflight_results VALUES (
            21, 'SyncGuid Distribution', 'Duplicate Non-Null SyncGuids Check',
            CASE WHEN v_dup_syncguid_count = 0 THEN 'PASS' ELSE 'FAIL: Duplicate SyncGuids detected' END,
            format('Duplicate SyncGuid values: %s', v_dup_syncguid_count)
        );
    ELSE
        INSERT INTO temp_preflight_results VALUES (
            21, 'SyncGuid Distribution', 'Duplicate Non-Null SyncGuids Check',
            'PASS', 'SyncGuid column does not exist yet (zero duplicates possible)'
        );
    END IF;

    -- Check 22: Unresolved Historical Rows Check (Crucial: Works whether SyncGuid exists or is missing!)
    IF NOT v_prereqs_ready THEN
        INSERT INTO temp_preflight_results VALUES (
            22, 'SyncGuid Distribution', 'Unresolved Historical Rows Check',
            'FAIL: Cannot evaluate historical rows; required identity columns missing or incompatible',
            format('Missing/incompatible identity columns: %s', v_missing_prereqs_list)
        );
    ELSIF v_qr_row_count = 0 THEN
        INSERT INTO temp_preflight_results VALUES (
            22, 'SyncGuid Distribution', 'Unresolved Historical Rows Check',
            'ACTION REQUIRED: Table DsmQrPayments is empty. Zero historical rows to reconcile.',
            'Total rows: 0, Record 1 candidate count: 0, Record 5 candidate count: 0, Unresolved rows: 0.'
        );
    ELSE
        -- Table has rows: determine rows requiring reconciliation
        -- If SyncGuid column exists, inspect rows where SyncGuid IS NULL.
        -- If SyncGuid column does NOT exist, ALL existing rows in table require reconciliation!
        IF v_has_syncguid THEN
            v_reconcile_filter := '"SyncGuid" IS NULL';
        ELSE
            v_reconcile_filter := 'TRUE';
        END IF;

        v_query := format('SELECT COUNT(*) FROM public."DsmQrPayments" WHERE %s AND NOT ((%s) OR (%s))',
                          v_reconcile_filter, v_rec1_clause, v_rec5_clause);
        EXECUTE v_query INTO v_unresolved_null_count;

        INSERT INTO temp_preflight_results VALUES (
            22, 'SyncGuid Distribution', 'Unresolved Historical Rows Check',
            CASE 
                WHEN v_unresolved_null_count > 0 THEN 'FAIL: Found unresolved historical rows that cannot be reconciled'
                WHEN v_cand_count_1 <> 1 OR v_cand_count_5 <> 1 THEN 'FAIL: Candidate count requirement violated (exactly 1 required for each active record)'
                ELSE 'PASS'
            END,
            format('Total rows: %s, Record 1 candidate count: %s (expected 1), Record 5 candidate count: %s (expected 1), Unresolved rows: %s. (Random GUID backfill is disabled; unresolved rows must be 0)',
                   v_qr_row_count, v_cand_count_1, v_cand_count_5, v_unresolved_null_count)
        );
    END IF;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 10. Orphaned Foreign Keys (Safe Dynamic Execution)
    -- ──────────────────────────────────────────────────────────────────────────
    IF v_has_dsmentryid AND v_has_table_entries THEN
        EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" q LEFT JOIN public."DsmEntries" e ON q."DsmEntryId" = e."SyncGuid" WHERE q."DsmEntryId" IS NOT NULL AND e."SyncGuid" IS NULL' INTO v_orphans_entry;
        INSERT INTO temp_preflight_results VALUES (
            23, 'Orphan Integrity', 'DsmEntryId Orphan Check',
            CASE WHEN v_orphans_entry = 0 THEN 'PASS' ELSE 'FAIL: Orphaned DsmEntryId values detected' END,
            format('Orphaned rows: %s. Migration aborts if > 0.', v_orphans_entry)
        );
    ELSE
        INSERT INTO temp_preflight_results VALUES (
            23, 'Orphan Integrity', 'DsmEntryId Orphan Check',
            'PASS', 'Column DsmEntryId does not exist yet (zero orphans possible)'
        );
    END IF;

    IF v_has_submissionid AND v_has_table_sub THEN
        EXECUTE 'SELECT COUNT(*) FROM public."DsmQrPayments" q LEFT JOIN public."DsmSubmissions" s ON q."SubmissionId" = s."Id" WHERE q."SubmissionId" IS NOT NULL AND s."Id" IS NULL' INTO v_orphans_sub;
        INSERT INTO temp_preflight_results VALUES (
            24, 'Orphan Integrity', 'SubmissionId Orphan Check',
            CASE WHEN v_orphans_sub = 0 THEN 'PASS' ELSE 'FAIL: Orphaned SubmissionId values detected' END,
            format('Orphaned rows: %s. Migration aborts if > 0.', v_orphans_sub)
        );
    ELSE
        INSERT INTO temp_preflight_results VALUES (
            24, 'Orphan Integrity', 'SubmissionId Orphan Check',
            'PASS', 'Column SubmissionId does not exist yet (zero orphans possible)'
        );
    END IF;

    -- ──────────────────────────────────────────────────────────────────────────
    -- 11. Existing Foreign Key Definitions on DsmQrPayments
    -- ──────────────────────────────────────────────────────────────────────────
    FOR r IN
        SELECT 
            con.conname AS constraint_name,
            att.attname AS child_column,
            confrel.relname AS parent_table,
            confatt.attname AS parent_column,
            con.confdeltype
        FROM pg_constraint con
        JOIN pg_class rel ON rel.oid = con.conrelid
        JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
        JOIN pg_class confrel ON confrel.oid = con.confrelid
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = con.conkey[1]
        JOIN pg_attribute confatt ON confatt.attrelid = confrel.oid AND confatt.attnum = con.confkey[1]
        WHERE nsp.nspname = 'public' 
          AND rel.relname = 'DsmQrPayments' 
          AND con.contype = 'f'
    LOOP
        INSERT INTO temp_preflight_results VALUES (
            25, 'Foreign Key Inspection', format('FK %s on %s', r.constraint_name, r.child_column),
            CASE 
                WHEN r.confdeltype = 'n' THEN 'PASS: Verified ON DELETE SET NULL'
                WHEN r.confdeltype = 'c' THEN 'ACTION: Legacy FK has CASCADE (will be replaced with SET NULL)'
                ELSE format('ACTION: Legacy FK confdeltype is %s (will be replaced with SET NULL)', r.confdeltype)
            END,
            format('References %s(%s)', r.parent_table, r.parent_column)
        );
    END LOOP;

END $$;

-- ──────────────────────────────────────────────────────────────────────────────
-- Display All Diagnostic Results
-- ──────────────────────────────────────────────────────────────────────────────
SELECT 
    check_id,
    check_category,
    check_name,
    status,
    details
FROM temp_preflight_results
ORDER BY check_id;
