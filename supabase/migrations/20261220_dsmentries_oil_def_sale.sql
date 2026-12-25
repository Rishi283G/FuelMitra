-- ============================================================================
-- Additive Migration: Add OilSale and DefSale columns to public."DsmEntries"
-- Purpose:
--   Persist manual informational Oil Sale and DEF Sale amounts entered in
--   Unified DSM Entry mode while preserving backward compatibility for older
--   desktop clients (DEFAULT 0.0).
-- ============================================================================

ALTER TABLE IF EXISTS public."DsmEntries"
    ADD COLUMN IF NOT EXISTS "OilSale" NUMERIC NOT NULL DEFAULT 0.0,
    ADD COLUMN IF NOT EXISTS "DefSale" NUMERIC NOT NULL DEFAULT 0.0;
