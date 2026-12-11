-- ==============================================================================
-- PyroSync v1.3.85: Post-Migration Verification for DsmEntries.ReconciledToPumpId
-- ==============================================================================
-- PURPOSE:
--   Read-only verification queries to run after executing
--   20261207_dsmentries_reconciled_to_pump_guid.sql.
-- ==============================================================================

-- 1. Confirm column data_type is 'text'
SELECT c.data_type
FROM information_schema.columns c
WHERE c.table_schema = 'public'
  AND c.table_name = 'DsmEntries'
  AND c.column_name = 'ReconciledToPumpId';

-- 2. Confirm all non-null ReconciledToPumpId values are valid UUID strings and remaining_numeric_rows = 0
SELECT
    COUNT(*) FILTER (WHERE "ReconciledToPumpId" IS NOT NULL) AS total_non_null,
    COUNT(*) FILTER (WHERE "ReconciledToPumpId" ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$') AS valid_guid_rows,
    COUNT(*) FILTER (WHERE "ReconciledToPumpId" ~ '^[0-9]+$') AS remaining_numeric_rows
FROM public."DsmEntries";

-- 3. Inspect any remaining numeric rows (should return 0 rows)
SELECT "SyncGuid", station_id, machine_id, local_id, "ShiftId", "DsmName", "PumpId", "ReconciledToPumpId"
FROM public."DsmEntries"
WHERE "ReconciledToPumpId" IS NOT NULL
  AND "ReconciledToPumpId" ~ '^[0-9]+$';

-- 4. should be 0: GUID references that point at nothing
SELECT COUNT(*) AS dangling_refs FROM public."DsmEntries" s
LEFT JOIN public."DsmEntries" p ON p."SyncGuid"::TEXT = s."ReconciledToPumpId"
WHERE s."ReconciledToPumpId" IS NOT NULL AND p."SyncGuid" IS NULL;

-- 5. live and backup row counts should be equal
SELECT (SELECT COUNT(*) FROM public."DsmEntries") AS live_rows,
       (SELECT COUNT(*) FROM public."DsmEntries_bak_20261207") AS backup_rows;

-- 6. trigger check: expect at least 1 row
SELECT tgname FROM pg_trigger
WHERE tgrelid = 'public."DsmEntries"'::regclass
  AND NOT tgisinternal AND tgname LIKE '%p0d_set_updated_at%';
