-- ==============================================================================
-- Rollback: Remove additive DsmEntries."ReconciledToPumpGuid" column & index
-- ==============================================================================

BEGIN;
SET LOCAL lock_timeout = '5s';

DROP INDEX IF EXISTS public."idx_dsm_entries_reconciled_to_pump_guid";

ALTER TABLE public."DsmEntries"
    DROP COLUMN IF EXISTS "ReconciledToPumpGuid";

COMMIT;
