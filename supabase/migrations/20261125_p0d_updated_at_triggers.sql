-- ==============================================================================
-- PyroSync P0-D (Final Hardened): Type-Aware Write-Time updated_at Triggers
-- ==============================================================================
-- Purpose:
--   Ensure every synced table with an "updated_at" column records the actual
--   row-write instant in UTC using clock_timestamp() (NOT transaction-start
--   CURRENT_TIMESTAMP), independent of PostgreSQL session TimeZone, and executes
--   strictly LAST among all BEFORE INSERT OR UPDATE triggers on each table.
--
-- Column-Type Semantics:
--   1. timestamp with time zone (timestamptz):
--      Assigns clock_timestamp() directly (true UTC epoch instant with
--      microsecond precision, independent of session TimeZone).
--   2. timestamp without time zone (timestamp):
--      Assigns (clock_timestamp() AT TIME ZONE 'UTC') (UTC wall-clock timestamp
--      with microsecond precision, independent of session TimeZone).
--
-- Trigger Ordering Guarantee:
--   PostgreSQL executes BEFORE triggers in alphabetical order by trigger name
--   under the database's active collation. Instead of blindly assuming 'zz' is
--   final, this script checks pg_trigger using SQL collation ordering (>=) and
--   advances the 'z' prefix dynamically until our trigger name is strictly
--   greater than every other trigger on that table.
--
--   Existing multi-purpose triggers (e.g. DsmQrPayments / OpeningBalances
--   station_id immutability triggers) remain untouched and run first; our
--   hardened trigger executes strictly after them so updated_at always
--   reflects clock_timestamp().
--
-- Multiple Updates in Same Transaction:
--   Each statement/row UPDATE evaluates clock_timestamp() independently,
--   producing monotonically non-decreasing microsecond write timestamps so
--   late updates inside a long-running transaction always exceed tx start time.
--
-- Safety & Compatibility:
--   - Idempotent: cleans up superseded draft triggers (trg_p0d_set_updated_at,
--     prior trg_z*_p0d_set_updated_at) and obsolete fn_set_sync_updated_at().
--   - Schema-safe: skips missing tables/columns with NOTICE.
--   - Does NOT modify ShiftDate, LogDate, or business date columns.
--   - SCRIPT ONLY: Do NOT execute against production without explicit approval.
-- ==============================================================================

CREATE OR REPLACE FUNCTION public.fn_set_sync_updated_at_timestamptz()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    -- clock_timestamp() returns actual write instant as timestamptz, independent of session TimeZone
    NEW."updated_at" := clock_timestamp();
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.fn_set_sync_updated_at_timestamp_ntz()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    -- AT TIME ZONE 'UTC' converts clock_timestamp() -> UTC timestamp without time zone
    NEW."updated_at" := (clock_timestamp() AT TIME ZONE 'UTC');
    RETURN NEW;
END;
$$;

DO $$
DECLARE
    -- Covers all PullTableOrder data tables (44), Users (pushed in SyncedTables),
    -- Settings-synced/aux tables (TankDefinitions, CollectionTypes, AppFeatureSettings,
    -- StationLayoutPresets), and DsmQrPayments. Excludes SyncChangeLogs (uses "Timestamp").
    v_target_tables TEXT[] := ARRAY[
        'Users',
        'Settings',
        'PumpMappings',
        'DsmProfiles',
        'DsmUsers',
        'DsmDevices',
        'DsmPumpAssignments',
        'DsmApprovalAudits',
        'DsmAttendance',
        'Creditors',
        'DebtorVehicles',
        'OpeningBalances',
        'ProductMasters',
        'Shifts',
        'AgsShiftImports',
        'AgsDailySummaries',
        'CreditorRepayments',
        'OilDefInventories',
        'OilDefPurchases',
        'OilDefDailyLogs',
        'ShiftOtherCash',
        'ShiftFuelRates',
        'DsmEntries',
        'NozzleReadings',
        'PaymentCollections',
        'DebitEntries',
        'TestingEntries',
        'Expenses',
        'CashDenominations',
        'AgsNozzleReadings',
        'AgsTankStocks',
        'AuditLogs',
        'DayLocks',
        'PumpExpenses',
        'ExpenseCategories',
        'PumpExpenseCategoryItems',
        'DsmSalaryAdjustments',
        'DsmPersonalDebtors',
        'DsmPersonalDebtorRepayments',
        'PettyCashTransactions',
        'KhandharePetroleumEntries',
        'FuelTankers',
        'TankDailyStocks',
        'DsmSalaryHistories',
        'DsmSalaryPayments',
        'TankDefinitions',
        'CollectionTypes',
        'AppFeatureSettings',
        'StationLayoutPresets',
        'DsmQrPayments'
    ];
    v_table TEXT;
    v_col_type TEXT;
    v_other_triggers TEXT;
    v_trigger_fn TEXT;
    v_base_suffix CONSTANT TEXT := '_p0d_set_updated_at';
    v_prefix TEXT;
    v_trigger_name TEXT;
    v_old_p0d_trig TEXT;
    v_attached_tz INT := 0;
    v_attached_ntz INT := 0;
    v_with_preceding_triggers INT := 0;
    v_skipped_missing INT := 0;
BEGIN
    FOREACH v_table IN ARRAY v_target_tables
    LOOP
        SELECT c.data_type INTO v_col_type
        FROM information_schema.columns c
        WHERE c.table_schema = 'public'
          AND c.table_name = v_table
          AND c.column_name = 'updated_at'
          AND c.data_type IN ('timestamp with time zone', 'timestamp without time zone')
        LIMIT 1;

        IF v_col_type IS NULL THEN
            v_skipped_missing := v_skipped_missing + 1;
            RAISE NOTICE 'P0-D skipped table "%" (missing timestamp column "updated_at").', v_table;
            CONTINUE;
        END IF;

        -- Remove any previous P0-D triggers on this table cleanly for idempotency
        FOR v_old_p0d_trig IN
            SELECT t.tgname
            FROM pg_trigger t
            JOIN pg_class cls ON cls.oid = t.tgrelid
            JOIN pg_namespace ns ON ns.oid = cls.relnamespace
            WHERE ns.nspname = 'public'
              AND cls.relname = v_table
              AND NOT t.tgisinternal
              AND (
                  t.tgname = 'trg_p0d_set_updated_at'
                  OR t.tgname LIKE 'trg\_z%\_p0d\_set\_updated\_at' ESCAPE '\'
                  OR t.tgname LIKE 'z%\_p0d\_set\_updated\_at' ESCAPE '\'
              )
        LOOP
            EXECUTE format('DROP TRIGGER IF EXISTS %I ON public.%I;', v_old_p0d_trig, v_table);
        END LOOP;

        -- Inspect remaining non-internal BEFORE INSERT/UPDATE triggers (preserved intentionally)
        SELECT string_agg(t.tgname, ', ' ORDER BY t.tgname)
        INTO v_other_triggers
        FROM pg_trigger t
        JOIN pg_class cls ON cls.oid = t.tgrelid
        JOIN pg_namespace ns ON ns.oid = cls.relnamespace
        WHERE ns.nspname = 'public'
          AND cls.relname = v_table
          AND NOT t.tgisinternal
          AND (t.tgtype & 2) = 2; -- BEFORE trigger bit

        IF v_other_triggers IS NOT NULL THEN
            v_with_preceding_triggers := v_with_preceding_triggers + 1;
            RAISE NOTICE 'P0-D table "%" has existing BEFORE triggers [%] — ensuring P0-D trigger executes strictly LAST.',
                v_table, v_other_triggers;
        END IF;

        -- Guarantee final execution under PostgreSQL's active trigger name ordering.
        -- Prefer 'trg_zz_p0d_set_updated_at'; if an existing BEFORE trigger sorts >= 'trg_zz...'
        -- (e.g. a trigger starting with 'u'..'z' or 'z*'), promote to a 'zzz...' prefix so
        -- ASCII/'C' collation ordering strictly places the P0-D trigger last.
        v_prefix := 'trg_zz';
        v_trigger_name := v_prefix || v_base_suffix;
        WHILE EXISTS (
            SELECT 1
            FROM pg_trigger t
            JOIN pg_class cls ON cls.oid = t.tgrelid
            JOIN pg_namespace ns ON ns.oid = cls.relnamespace
            WHERE ns.nspname = 'public'
              AND cls.relname = v_table
              AND NOT t.tgisinternal
              AND (t.tgtype & 2) = 2
              AND t.tgname >= v_trigger_name
        ) LOOP
            IF v_prefix LIKE 'trg\_%' ESCAPE '\' THEN
                v_prefix := 'zzz';
            ELSE
                v_prefix := v_prefix || 'z';
            END IF;
            IF length(v_prefix || v_base_suffix) > 63 THEN
                RAISE EXCEPTION 'Cannot generate a final BEFORE trigger name <= 63 chars on table "%"', v_table;
            END IF;
            v_trigger_name := v_prefix || v_base_suffix;
        END LOOP;

        IF v_col_type = 'timestamp with time zone' THEN
            v_trigger_fn := 'public.fn_set_sync_updated_at_timestamptz()';
            v_attached_tz := v_attached_tz + 1;
        ELSE
            v_trigger_fn := 'public.fn_set_sync_updated_at_timestamp_ntz()';
            v_attached_ntz := v_attached_ntz + 1;
        END IF;

        EXECUTE format(
            'CREATE TRIGGER %I BEFORE INSERT OR UPDATE ON public.%I FOR EACH ROW EXECUTE FUNCTION %s;',
            v_trigger_name, v_table, v_trigger_fn
        );

        EXECUTE format(
            'CREATE INDEX IF NOT EXISTS %I ON public.%I ("updated_at");',
            'ix_p0d_' || lower(v_table) || '_updated_at', v_table
        );
    END LOOP;

    -- Remove obsolete v1 untyped trigger function if no triggers remain bound to it
    DROP FUNCTION IF EXISTS public.fn_set_sync_updated_at();

    RAISE NOTICE 'P0-D updated_at trigger summary: attached_timestamptz=%, attached_timestamp_ntz=%, tables_with_preceding_triggers=%, skipped_missing=%',
        v_attached_tz, v_attached_ntz, v_with_preceding_triggers, v_skipped_missing;
END
$$;

-- ==============================================================================
-- Staging Verification Test Procedure (Run ONLY on Staging / Isolated Test DB):
--   BEGIN;
--   -- 1. Verify UTC vs Asia/Kolkata independence AND clock_timestamp() > transaction start:
--   SET LOCAL TIME ZONE 'UTC';
--   INSERT INTO public."Creditors" ("SyncGuid", "Name", station_id)
--       VALUES ('test-p0d-tx', 'Initial Name', 'STAGING-TEST');
--   SELECT pg_sleep(1.5); -- Simulate long-running transaction after BEGIN/INSERT
--   SET LOCAL TIME ZONE 'Asia/Kolkata';
--   UPDATE public."Creditors" SET "Name" = 'Updated Later In Same Tx'
--       WHERE "SyncGuid" = 'test-p0d-tx';
--   SELECT
--       transaction_timestamp() AT TIME ZONE 'UTC' AS tx_start_utc,
--       ("updated_at" AT TIME ZONE 'UTC') AS row_updated_at_utc,
--       (("updated_at" AT TIME ZONE 'UTC') > (transaction_timestamp() AT TIME ZONE 'UTC')) AS is_strictly_later_than_tx_start
--   FROM public."Creditors"
--   WHERE "SyncGuid" = 'test-p0d-tx';
--   -- Expected: is_strictly_later_than_tx_start = true (~1.5s delta), independent of Asia/Kolkata.
--
--   -- 2. Verify P0-D trigger sorts strictly LAST among BEFORE triggers:
--   SELECT c.relname AS table_name, t.tgname AS trigger_name
--   FROM pg_trigger t
--   JOIN pg_class c ON c.oid = t.tgrelid
--   JOIN pg_namespace n ON n.oid = c.relnamespace
--   WHERE n.nspname = 'public' AND NOT t.tgisinternal AND (t.tgtype & 2) = 2
--   ORDER BY c.relname, t.tgname;
--   ROLLBACK;
-- ==============================================================================
