-- ==============================================================================
-- PyroSync: Additive DsmEntries.ReconciledToPumpGuid (uuid NULL) Migration
-- ==============================================================================
-- Backward-compatible across mixed workstation versions:
--   - Leaves integer DsmEntries."ReconciledToPumpId" untouched so older builds
--     continue reading/writing integers without FormatException or 22P02.
--   - Adds nullable uuid column "ReconciledToPumpGuid" and a partial index
--     for non-null slave lookups.
-- ==============================================================================

BEGIN;
SET LOCAL lock_timeout = '5s';

ALTER TABLE public."DsmEntries"
    ADD COLUMN IF NOT EXISTS "ReconciledToPumpGuid" uuid NULL;

CREATE INDEX IF NOT EXISTS "idx_dsm_entries_reconciled_to_pump_guid"
    ON public."DsmEntries" ("ReconciledToPumpGuid")
    WHERE "ReconciledToPumpGuid" IS NOT NULL;

COMMIT;
