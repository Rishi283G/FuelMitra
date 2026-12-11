-- ============================================================================
-- Migration: 20261207_security_remediation_hardening.sql
-- Purpose:
--   1. Enforce canonical UPPER(BTRIM(station_id)) across device & pairing tables
--      with preflight collision and duplicate-Primary safety gates.
--   2. Add ECDSA P-256 public-key columns and versioning to StationDevices.
--   3. Create SecurityRequestNonces for atomic single-use replay protection.
--   4. Create StationOperators, StationOperatorSessions, StationAuthRateLimits,
--      and StationOperatorAuthAudits for independent server-side operator auth.
--   5. Replace permissive RLS policies on StationDevices & StationPairingCodes
--      with strict deny-by-default / service_role-only access, and block anon
--      direct UPDATE/DELETE mutations on DsmSubmissions while preserving PWA
--      authenticated policies.
--   6. Harden StationDevices & DsmSubmissions RPCs with Tertiary/revocation
--      enforcement and strict REVOKE/GRANT EXECUTE privileges.
-- ============================================================================

BEGIN;

-- ── 0. Preflight Assertions (Abort loudly on ambiguous data) ────────────────

DO $$
DECLARE
    v_case_collisions INT := 0;
    v_collision_sample TEXT := '';
    v_multi_primaries INT := 0;
    v_primary_sample TEXT := '';
    v_invalid_station_ids INT := 0;
BEGIN
    IF to_regclass('public."StationDevices"') IS NULL THEN
        RAISE EXCEPTION 'MIGRATION ABORT: public."StationDevices" does not exist. Apply 20261121_multi_computer_tables.sql first.';
    END IF;

    IF to_regclass('public."StationPairingCodes"') IS NULL THEN
        RAISE EXCEPTION 'MIGRATION ABORT: public."StationPairingCodes" does not exist. Apply 20261121_multi_computer_tables.sql first.';
    END IF;

    IF to_regclass('public."DsmSubmissions"') IS NULL THEN
        RAISE EXCEPTION 'MIGRATION ABORT: public."DsmSubmissions" does not exist.';
    END IF;

    -- Check blank / null station_id values before normalization
    SELECT COUNT(*) INTO v_invalid_station_ids
    FROM public."StationDevices"
    WHERE NULLIF(BTRIM(station_id), '') IS NULL;

    IF v_invalid_station_ids > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % StationDevices rows with NULL/blank station_id.', v_invalid_station_ids;
    END IF;

    -- Check case-insensitive (station_id, MachineId) collisions across distinct raw station_id strings
    SELECT COUNT(*),
           COALESCE(STRING_AGG(UPPER(BTRIM(station_id)) || ':' || "MachineId", ', '), '')
    INTO v_case_collisions, v_collision_sample
    FROM (
        SELECT UPPER(BTRIM(station_id)) AS norm_station, "MachineId", MIN(station_id) AS min_st, MAX(station_id) AS max_st
        FROM public."StationDevices"
        GROUP BY UPPER(BTRIM(station_id)), "MachineId"
        HAVING COUNT(*) > 1
    ) dup;

    IF v_case_collisions > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % case-insensitive (station_id, MachineId) collisions in StationDevices [%]. Resolve colliding rows deterministically before applying migration.',
            v_case_collisions, v_collision_sample;
    END IF;

    -- Check duplicate active Primary devices under UPPER(BTRIM(station_id))
    SELECT COUNT(*),
           COALESCE(STRING_AGG(norm_station, ', '), '')
    INTO v_multi_primaries, v_primary_sample
    FROM (
        SELECT UPPER(BTRIM(station_id)) AS norm_station
        FROM public."StationDevices"
        WHERE LOWER(BTRIM("Role")) = 'primary' AND "IsAuthorized" = TRUE AND "RevokedAt" IS NULL
        GROUP BY UPPER(BTRIM(station_id))
        HAVING COUNT(*) > 1
    ) multi;

    IF v_multi_primaries > 0 THEN
        RAISE EXCEPTION 'MIGRATION ABORT: Found % station(s) with multiple active Primary rows under UPPER(BTRIM(station_id)) [%]. Run 20261206 deduplication or demote duplicates manually first.',
            v_multi_primaries, v_primary_sample;
    END IF;
END $$;

-- ── 1. Canonicalize station_id Values, Trigger & Constraints ────────────────

UPDATE public."StationDevices"
SET station_id = UPPER(BTRIM(station_id)),
    "Role" = CASE LOWER(BTRIM("Role"))
        WHEN 'primary' THEN 'Primary'
        WHEN 'tertiary' THEN 'Tertiary'
        ELSE 'Secondary'
    END
WHERE station_id IS DISTINCT FROM UPPER(BTRIM(station_id))
   OR "Role" NOT IN ('Primary', 'Secondary', 'Tertiary');

UPDATE public."StationPairingCodes"
SET station_id = UPPER(BTRIM(station_id))
WHERE station_id IS DISTINCT FROM UPPER(BTRIM(station_id))
  AND NULLIF(BTRIM(station_id), '') IS NOT NULL;

CREATE OR REPLACE FUNCTION public.fn_normalize_station_id_upper()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = public, pg_temp
AS $$
BEGIN
    IF NEW.station_id IS NULL OR NULLIF(BTRIM(NEW.station_id), '') IS NULL THEN
        RAISE EXCEPTION 'station_id cannot be null or empty';
    END IF;
    NEW.station_id := UPPER(BTRIM(NEW.station_id));
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_station_devices_normalize_station_id ON public."StationDevices";
CREATE TRIGGER trg_station_devices_normalize_station_id
    BEFORE INSERT OR UPDATE OF station_id ON public."StationDevices"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_normalize_station_id_upper();

DROP TRIGGER IF EXISTS trg_station_pairing_codes_normalize_station_id ON public."StationPairingCodes";
CREATE TRIGGER trg_station_pairing_codes_normalize_station_id
    BEFORE INSERT OR UPDATE OF station_id ON public."StationPairingCodes"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_normalize_station_id_upper();

ALTER TABLE public."StationDevices"
    DROP CONSTRAINT IF EXISTS chk_station_devices_station_id_canonical;
ALTER TABLE public."StationDevices"
    ADD CONSTRAINT chk_station_devices_station_id_canonical
    CHECK (station_id = UPPER(BTRIM(station_id)) AND LENGTH(station_id) > 0);

ALTER TABLE public."StationPairingCodes"
    DROP CONSTRAINT IF EXISTS chk_station_pairing_codes_station_id_canonical;
ALTER TABLE public."StationPairingCodes"
    ADD CONSTRAINT chk_station_pairing_codes_station_id_canonical
    CHECK (station_id = UPPER(BTRIM(station_id)) AND LENGTH(station_id) > 0);

-- Re-assert canonical single-primary unique index & role constraint
ALTER TABLE public."StationDevices"
    DROP CONSTRAINT IF EXISTS chk_station_devices_role;
ALTER TABLE public."StationDevices"
    ADD CONSTRAINT chk_station_devices_role CHECK ("Role" IN ('Primary', 'Secondary', 'Tertiary'));

DROP INDEX IF EXISTS public.ux_station_devices_single_primary;
CREATE UNIQUE INDEX ux_station_devices_single_primary
    ON public."StationDevices" (station_id)
    WHERE ("Role" = 'Primary' AND "IsAuthorized" = TRUE);

-- ── 2. Device Public-Key & Versioning Columns on StationDevices ─────────────

ALTER TABLE public."StationDevices"
    ADD COLUMN IF NOT EXISTS "PublicKeySpki" TEXT NULL,
    ADD COLUMN IF NOT EXISTS "KeyThumbprint" TEXT NULL,
    ADD COLUMN IF NOT EXISTS "KeyVersion" INT NOT NULL DEFAULT 1,
    ADD COLUMN IF NOT EXISTS "KeyUpdatedAt" TIMESTAMPTZ NULL,
    ADD COLUMN IF NOT EXISTS "LastAuthMethod" TEXT NULL;

-- ── 3. Replay Protection Table (SecurityRequestNonces) ──────────────────────

CREATE TABLE IF NOT EXISTS public."SecurityRequestNonces" (
    station_id TEXT NOT NULL,
    machine_id TEXT NOT NULL,
    nonce TEXT NOT NULL,
    action TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (station_id, machine_id, nonce)
);

CREATE INDEX IF NOT EXISTS idx_security_request_nonces_expires
    ON public."SecurityRequestNonces" (expires_at);

DROP TRIGGER IF EXISTS trg_security_nonces_normalize_station_id ON public."SecurityRequestNonces";
CREATE TRIGGER trg_security_nonces_normalize_station_id
    BEFORE INSERT OR UPDATE OF station_id ON public."SecurityRequestNonces"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_normalize_station_id_upper();

-- ── 4. Independent Operator Credentials, Sessions, Rate Limits & Audits ─────

CREATE TABLE IF NOT EXISTS public."StationOperators" (
    id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
    station_id TEXT NOT NULL,
    username_norm TEXT NOT NULL,
    display_username TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('Manager', 'Owner')),
    pin_verifier TEXT NOT NULL,
    verifier_version INT NOT NULL DEFAULT 1,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    failed_attempts INT NOT NULL DEFAULT 0,
    last_failed_at TIMESTAMPTZ NULL,
    locked_until TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_station_operators_user UNIQUE (station_id, username_norm)
);

CREATE INDEX IF NOT EXISTS idx_station_operators_station
    ON public."StationOperators" (station_id, is_active);

DROP TRIGGER IF EXISTS trg_station_operators_normalize_station_id ON public."StationOperators";
CREATE TRIGGER trg_station_operators_normalize_station_id
    BEFORE INSERT OR UPDATE OF station_id ON public."StationOperators"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_normalize_station_id_upper();

CREATE TABLE IF NOT EXISTS public."StationOperatorSessions" (
    token_hash TEXT PRIMARY KEY,
    station_id TEXT NOT NULL,
    machine_id TEXT NOT NULL,
    username_norm TEXT NOT NULL,
    resolved_role TEXT NOT NULL CHECK (resolved_role IN ('Manager', 'Owner')),
    expires_at TIMESTAMPTZ NOT NULL,
    revoked_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_station_operator_sessions_lookup
    ON public."StationOperatorSessions" (station_id, machine_id, expires_at);

DROP TRIGGER IF EXISTS trg_station_operator_sessions_normalize_station_id ON public."StationOperatorSessions";
CREATE TRIGGER trg_station_operator_sessions_normalize_station_id
    BEFORE INSERT OR UPDATE OF station_id ON public."StationOperatorSessions"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_normalize_station_id_upper();

CREATE TABLE IF NOT EXISTS public."StationAuthRateLimits" (
    scope_key TEXT PRIMARY KEY,
    station_id TEXT NOT NULL,
    attempt_count INT NOT NULL DEFAULT 0,
    window_started_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    blocked_until TIMESTAMPTZ NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

DROP TRIGGER IF EXISTS trg_station_auth_rate_limits_normalize_station_id ON public."StationAuthRateLimits";
CREATE TRIGGER trg_station_auth_rate_limits_normalize_station_id
    BEFORE INSERT OR UPDATE OF station_id ON public."StationAuthRateLimits"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_normalize_station_id_upper();

CREATE TABLE IF NOT EXISTS public."StationOperatorAuthAudits" (
    id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
    station_id TEXT NOT NULL,
    machine_id TEXT NOT NULL,
    username_attempted TEXT NOT NULL,
    action TEXT NOT NULL,
    outcome TEXT NOT NULL,
    detail TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_station_operator_auth_audits_station_time
    ON public."StationOperatorAuthAudits" (station_id, created_at DESC);

DROP TRIGGER IF EXISTS trg_station_operator_auth_audits_normalize_station_id ON public."StationOperatorAuthAudits";
CREATE TRIGGER trg_station_operator_auth_audits_normalize_station_id
    BEFORE INSERT OR UPDATE OF station_id ON public."StationOperatorAuthAudits"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_normalize_station_id_upper();

-- ── 5. Strict Table RLS Lockdown ────────────────────────────────────────────

ALTER TABLE public."StationDevices" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."StationPairingCodes" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."StationPairingAttempts" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."SecurityRequestNonces" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."StationOperators" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."StationOperatorSessions" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."StationAuthRateLimits" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."StationOperatorAuthAudits" ENABLE ROW LEVEL SECURITY;

-- Drop insecure open policies on StationDevices & StationPairingCodes
DROP POLICY IF EXISTS "Allow station devices read/write" ON public."StationDevices";
DROP POLICY IF EXISTS "Primary PC insert pairing code" ON public."StationPairingCodes";
DROP POLICY IF EXISTS "Service role full access station devices" ON public."StationDevices";
DROP POLICY IF EXISTS "Service role full access pairing code" ON public."StationPairingCodes";
DROP POLICY IF EXISTS "Service role full access pairing attempts" ON public."StationPairingAttempts";
DROP POLICY IF EXISTS "Service role full access security nonces" ON public."SecurityRequestNonces";
DROP POLICY IF EXISTS "Service role full access station operators" ON public."StationOperators";
DROP POLICY IF EXISTS "Service role full access operator sessions" ON public."StationOperatorSessions";
DROP POLICY IF EXISTS "Service role full access auth rate limits" ON public."StationAuthRateLimits";
DROP POLICY IF EXISTS "Service role full access operator audits" ON public."StationOperatorAuthAudits";

CREATE POLICY "Service role full access station devices"
    ON public."StationDevices" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

CREATE POLICY "Service role full access pairing code"
    ON public."StationPairingCodes" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

CREATE POLICY "Service role full access pairing attempts"
    ON public."StationPairingAttempts" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

CREATE POLICY "Service role full access security nonces"
    ON public."SecurityRequestNonces" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

CREATE POLICY "Service role full access station operators"
    ON public."StationOperators" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

CREATE POLICY "Service role full access operator sessions"
    ON public."StationOperatorSessions" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

CREATE POLICY "Service role full access auth rate limits"
    ON public."StationAuthRateLimits" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

CREATE POLICY "Service role full access operator audits"
    ON public."StationOperatorAuthAudits" FOR ALL TO service_role USING (TRUE) WITH CHECK (TRUE);

-- Protect DsmSubmissions from direct anon UPDATE/DELETE bypasses WITHOUT modifying authenticated PWA policies
DO $$
DECLARE
    v_rls_enabled BOOLEAN := FALSE;
    v_pol RECORD;
BEGIN
    SELECT relrowsecurity INTO v_rls_enabled
    FROM pg_class c
    JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname = 'public' AND c.relname = 'DsmSubmissions';

    FOR v_pol IN
        SELECT policyname, cmd, roles
        FROM pg_policies
        WHERE schemaname = 'public' AND tablename = 'DsmSubmissions'
    LOOP
        RAISE NOTICE 'Existing DsmSubmissions policy: name=%, cmd=%, roles=%', v_pol.policyname, v_pol.cmd, v_pol.roles;
    END LOOP;

    IF v_rls_enabled THEN
        DROP POLICY IF EXISTS "Block anon direct DsmSubmissions updates" ON public."DsmSubmissions";
        DROP POLICY IF EXISTS "Block anon direct DsmSubmissions deletes" ON public."DsmSubmissions";

        CREATE POLICY "Block anon direct DsmSubmissions updates"
            ON public."DsmSubmissions" AS RESTRICTIVE
            FOR UPDATE TO anon
            USING (FALSE) WITH CHECK (FALSE);

        CREATE POLICY "Block anon direct DsmSubmissions deletes"
            ON public."DsmSubmissions" AS RESTRICTIVE
            FOR DELETE TO anon
            USING (FALSE);
    ELSE
        RAISE NOTICE 'WARNING: public."DsmSubmissions" does not have RLS enabled yet; anon trigger safeguard installed below while preserving authenticated PWA writes.';
    END IF;
END $$;

-- Safeguard trigger: blocks raw PostgREST `anon` UPDATE/DELETE regardless of RLS state,
-- while leaving authenticated PWA users and SECURITY DEFINER / service_role RPCs unaffected.
CREATE OR REPLACE FUNCTION public.fn_block_anon_direct_dsm_submission_mutations()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = public, pg_temp
AS $$
BEGIN
    IF CURRENT_USER = 'anon' THEN
        RAISE EXCEPTION 'Direct anon mutations on DsmSubmissions are disabled for security. Use authenticated submission endpoints.'
            USING ERRCODE = '42501';
    END IF;
    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_block_anon_direct_dsm_submission_mutations ON public."DsmSubmissions";
CREATE TRIGGER trg_block_anon_direct_dsm_submission_mutations
    BEFORE UPDATE OR DELETE ON public."DsmSubmissions"
    FOR EACH ROW
    EXECUTE FUNCTION public.fn_block_anon_direct_dsm_submission_mutations();

-- ── 6. Replay, Rate-Limit & Audit Helper Functions (service_role only) ──────

CREATE OR REPLACE FUNCTION public.consume_security_request_nonce(
    p_station_id TEXT,
    p_machine_id TEXT,
    p_nonce TEXT,
    p_action TEXT,
    p_ttl_seconds INT DEFAULT 300
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_nonce TEXT := BTRIM(COALESCE(p_nonce, ''));
    v_action TEXT := BTRIM(COALESCE(p_action, ''));
    v_inserted TEXT;
BEGIN
    IF v_station_id = '' OR v_machine_id = '' OR LENGTH(v_nonce) < 16 THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_NONCE_INPUT');
    END IF;

    -- Bounded opportunistic cleanup of expired nonces
    DELETE FROM public."SecurityRequestNonces"
    WHERE expires_at < NOW()
      AND ctid IN (
          SELECT ctid FROM public."SecurityRequestNonces"
          WHERE expires_at < NOW()
          LIMIT 250
      );

    INSERT INTO public."SecurityRequestNonces" (station_id, machine_id, nonce, action, expires_at)
    VALUES (
        v_station_id,
        v_machine_id,
        v_nonce,
        v_action,
        NOW() + MAKE_INTERVAL(secs => GREATEST(60, LEAST(COALESCE(p_ttl_seconds, 300), 900)))
    )
    ON CONFLICT (station_id, machine_id, nonce) DO NOTHING
    RETURNING nonce INTO v_inserted;

    IF v_inserted IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'NONCE_REUSED');
    END IF;

    RETURN jsonb_build_object('success', true, 'code', 'ACCEPTED');
END;
$$;

REVOKE ALL ON FUNCTION public.consume_security_request_nonce(TEXT, TEXT, TEXT, TEXT, INT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.consume_security_request_nonce(TEXT, TEXT, TEXT, TEXT, INT) TO service_role;

CREATE OR REPLACE FUNCTION public.check_operator_auth_rate_limit(
    p_station_id TEXT,
    p_machine_id TEXT,
    p_username_norm TEXT
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_user_norm TEXT := LOWER(BTRIM(COALESCE(p_username_norm, '')));
    v_blocked_until TIMESTAMPTZ;
    v_user_lock TIMESTAMPTZ;
    v_retry_secs INT := 0;
BEGIN
    SELECT MAX(blocked_until) INTO v_blocked_until
    FROM public."StationAuthRateLimits"
    WHERE scope_key IN (
        'user:' || v_station_id || ':' || v_user_norm,
        'dev:' || v_station_id || ':' || v_machine_id,
        'station:' || v_station_id
    )
      AND blocked_until > NOW();

    SELECT locked_until INTO v_user_lock
    FROM public."StationOperators"
    WHERE station_id = v_station_id AND username_norm = v_user_norm
      AND locked_until > NOW();

    IF v_user_lock IS NOT NULL AND (v_blocked_until IS NULL OR v_user_lock > v_blocked_until) THEN
        v_blocked_until := v_user_lock;
    END IF;

    IF v_blocked_until IS NOT NULL THEN
        v_retry_secs := GREATEST(1, CEIL(EXTRACT(EPOCH FROM (v_blocked_until - NOW())))::INT);
        RETURN jsonb_build_object(
            'allowed', false,
            'code', 'RATE_LIMITED',
            'retry_after_seconds', v_retry_secs
        );
    END IF;

    RETURN jsonb_build_object('allowed', true, 'retry_after_seconds', 0);
END;
$$;

REVOKE ALL ON FUNCTION public.check_operator_auth_rate_limit(TEXT, TEXT, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.check_operator_auth_rate_limit(TEXT, TEXT, TEXT) TO service_role;

CREATE OR REPLACE FUNCTION public.record_operator_auth_attempt(
    p_station_id TEXT,
    p_machine_id TEXT,
    p_username_attempted TEXT,
    p_action TEXT,
    p_success BOOLEAN,
    p_outcome TEXT,
    p_detail TEXT DEFAULT NULL
)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_user_norm TEXT := LOWER(BTRIM(COALESCE(p_username_attempted, '')));
    v_scopes TEXT[] := ARRAY[
        'user:' || v_station_id || ':' || v_user_norm,
        'dev:' || v_station_id || ':' || v_machine_id,
        'station:' || v_station_id
    ];
    v_scope TEXT;
    v_count INT;
    v_delay_secs INT;
    v_threshold INT;
BEGIN
    INSERT INTO public."StationOperatorAuthAudits"
        (station_id, machine_id, username_attempted, action, outcome, detail)
    VALUES
        (v_station_id, v_machine_id, COALESCE(NULLIF(BTRIM(p_username_attempted), ''), '<empty>'), p_action, p_outcome, p_detail);

    IF p_success THEN
        DELETE FROM public."StationAuthRateLimits"
        WHERE scope_key = v_scopes[1] OR scope_key = v_scopes[2];

        UPDATE public."StationOperators"
        SET failed_attempts = 0,
            last_failed_at = NULL,
            locked_until = NULL,
            updated_at = NOW()
        WHERE station_id = v_station_id AND username_norm = v_user_norm;
        RETURN;
    END IF;

    -- Progressive backoff & temporary lockout per scope:
    --   user scope:    progressive from attempt 2, 15m lockout at 5+ failures in 15m
    --   device scope:  progressive from attempt 4, 15m lockout at 10+ failures in 15m
    --   station scope: 10m lockout at 25+ failures in 15m
    FOR i IN 1..3 LOOP
        v_scope := v_scopes[i];
        v_threshold := CASE i WHEN 1 THEN 5 WHEN 2 THEN 10 ELSE 25 END;

        INSERT INTO public."StationAuthRateLimits" (scope_key, station_id, attempt_count, window_started_at, updated_at)
        VALUES (v_scope, v_station_id, 1, NOW(), NOW())
        ON CONFLICT (scope_key) DO UPDATE
        SET attempt_count = CASE
                WHEN public."StationAuthRateLimits".window_started_at < (NOW() - INTERVAL '15 minutes') THEN 1
                ELSE public."StationAuthRateLimits".attempt_count + 1
            END,
            window_started_at = CASE
                WHEN public."StationAuthRateLimits".window_started_at < (NOW() - INTERVAL '15 minutes') THEN NOW()
                ELSE public."StationAuthRateLimits".window_started_at
            END,
            updated_at = NOW()
        RETURNING attempt_count INTO v_count;

        v_delay_secs := CASE
            WHEN v_count >= v_threshold THEN 900
            WHEN i = 1 AND v_count >= 2 THEN LEAST(120, POWER(2, v_count - 1)::INT)
            WHEN i = 2 AND v_count >= 4 THEN LEAST(120, POWER(2, v_count - 3)::INT)
            ELSE 0
        END;

        IF v_delay_secs > 0 THEN
            UPDATE public."StationAuthRateLimits"
            SET blocked_until = GREATEST(COALESCE(blocked_until, NOW()), NOW() + MAKE_INTERVAL(secs => v_delay_secs))
            WHERE scope_key = v_scope;
        END IF;
    END LOOP;

    UPDATE public."StationOperators"
    SET failed_attempts = CASE
            WHEN last_failed_at IS NULL OR last_failed_at < (NOW() - INTERVAL '15 minutes') THEN 1
            ELSE failed_attempts + 1
        END,
        last_failed_at = NOW(),
        locked_until = CASE
            WHEN (CASE WHEN last_failed_at IS NULL OR last_failed_at < (NOW() - INTERVAL '15 minutes') THEN 1 ELSE failed_attempts + 1 END) >= 5
            THEN NOW() + INTERVAL '15 minutes'
            ELSE locked_until
        END,
        updated_at = NOW()
    WHERE station_id = v_station_id AND username_norm = v_user_norm;
END;
$$;

REVOKE ALL ON FUNCTION public.record_operator_auth_attempt(TEXT, TEXT, TEXT, TEXT, BOOLEAN, TEXT, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.record_operator_auth_attempt(TEXT, TEXT, TEXT, TEXT, BOOLEAN, TEXT, TEXT) TO service_role;

-- ── 7. Hardened Device Management & Pairing RPCs (service_role only) ────────

-- Drop insecure/permissive legacy signatures so anon cannot invoke them
DROP FUNCTION IF EXISTS public.register_station_device(TEXT, TEXT, TEXT, TEXT);
DROP FUNCTION IF EXISTS public.update_station_device_role(TEXT, TEXT, TEXT, TEXT);
DROP FUNCTION IF EXISTS public.set_station_device_authorization(TEXT, TEXT, TEXT, BOOLEAN, TEXT);
DROP FUNCTION IF EXISTS public.redeem_station_pairing_code(TEXT, TEXT, TEXT);
DROP FUNCTION IF EXISTS public.revoke_station_device(TEXT, TEXT, TEXT);
DROP FUNCTION IF EXISTS public.heartbeat_station_device(TEXT, TEXT);

CREATE OR REPLACE FUNCTION public.register_station_device(
    p_station_id TEXT,
    p_machine_id TEXT,
    p_machine_name TEXT,
    p_requested_role TEXT DEFAULT 'Secondary',
    p_public_key_spki TEXT DEFAULT NULL,
    p_key_thumbprint TEXT DEFAULT NULL,
    p_key_version INT DEFAULT 1,
    p_actor_is_developer BOOLEAN DEFAULT FALSE
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_machine_name TEXT := COALESCE(NULLIF(BTRIM(p_machine_name), ''), v_machine_id);
    v_requested_role TEXT := CASE LOWER(BTRIM(COALESCE(p_requested_role, 'secondary')))
        WHEN 'primary' THEN 'Primary'
        WHEN 'tertiary' THEN 'Tertiary'
        ELSE 'Secondary'
    END;
    v_pubkey TEXT := NULLIF(BTRIM(COALESCE(p_public_key_spki, '')), '');
    v_thumb TEXT := NULLIF(BTRIM(COALESCE(p_key_thumbprint, '')), '');
    v_key_ver INT := GREATEST(1, COALESCE(p_key_version, 1));
    v_existing RECORD;
    v_has_primary BOOLEAN := FALSE;
    v_effective_role TEXT;
BEGIN
    IF v_station_id = '' OR v_machine_id = '' THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'Station ID and Machine ID are required.');
    END IF;

    IF NOT COALESCE(p_actor_is_developer, FALSE) THEN
        RETURN jsonb_build_object('success', false, 'code', 'DEVELOPER_AUTH_REQUIRED', 'error', 'Only verified Developer authorization may register devices or bind initial public keys.');
    END IF;

    IF v_pubkey IS NULL OR v_thumb IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'PUBLIC_KEY_REQUIRED', 'error', 'Device ECDSA public key is required for secure registration.');
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext(v_station_id));

    SELECT * INTO v_existing
    FROM public."StationDevices"
    WHERE station_id = v_station_id AND "MachineId" = v_machine_id
    FOR UPDATE;

    IF FOUND THEN
        IF v_existing."IsAuthorized" = FALSE OR v_existing."RevokedAt" IS NOT NULL THEN
            RETURN jsonb_build_object(
                'success', false,
                'code', 'DEVICE_REVOKED',
                'is_authorized', false,
                'role', v_existing."Role",
                'revocation_reason', v_existing."RevocationReason",
                'error', COALESCE(v_existing."RevocationReason", 'This computer authorization was revoked by a station administrator.')
            );
        END IF;

        -- Preserve existing server role unless registering Primary when none exists
        SELECT EXISTS (
            SELECT 1 FROM public."StationDevices"
            WHERE station_id = v_station_id AND "Role" = 'Primary' AND "IsAuthorized" = TRUE AND "MachineId" <> v_machine_id
        ) INTO v_has_primary;

        IF v_requested_role = 'Primary' AND NOT v_has_primary THEN
            v_effective_role := 'Primary';
        ELSE
            v_effective_role := v_existing."Role";
        END IF;

        UPDATE public."StationDevices"
        SET "MachineName" = v_machine_name,
            "Role" = v_effective_role,
            "PublicKeySpki" = v_pubkey,
            "KeyThumbprint" = v_thumb,
            "KeyVersion" = v_key_ver,
            "KeyUpdatedAt" = NOW(),
            "LastSeen" = NOW(),
            "updated_at" = NOW()
        WHERE id = v_existing.id;

        RETURN jsonb_build_object(
            'success', true,
            'code', 'UPDATED',
            'machine_id', v_machine_id,
            'role', v_effective_role,
            'key_version', v_key_ver,
            'is_authorized', true
        );
    END IF;

    SELECT EXISTS (
        SELECT 1 FROM public."StationDevices"
        WHERE station_id = v_station_id AND "Role" = 'Primary' AND "IsAuthorized" = TRUE
    ) INTO v_has_primary;

    IF v_requested_role = 'Primary' AND v_has_primary THEN
        v_effective_role := 'Secondary';
    ELSIF NOT v_has_primary AND v_requested_role = 'Primary' THEN
        v_effective_role := 'Primary';
    ELSIF v_requested_role = 'Tertiary' THEN
        v_effective_role := 'Tertiary';
    ELSE
        v_effective_role := 'Secondary';
    END IF;

    INSERT INTO public."StationDevices" (
        station_id, "MachineId", "MachineName", "Role", "IsAuthorized",
        "PublicKeySpki", "KeyThumbprint", "KeyVersion", "KeyUpdatedAt",
        "PairedAt", "LastSeen", "created_at", "updated_at"
    )
    VALUES (
        v_station_id, v_machine_id, v_machine_name, v_effective_role, TRUE,
        v_pubkey, v_thumb, v_key_ver, NOW(),
        NOW(), NOW(), NOW(), NOW()
    );

    RETURN jsonb_build_object(
        'success', true,
        'code', 'REGISTERED',
        'machine_id', v_machine_id,
        'role', v_effective_role,
        'key_version', v_key_ver,
        'is_authorized', true
    );
END;
$$;

REVOKE ALL ON FUNCTION public.register_station_device(TEXT, TEXT, TEXT, TEXT, TEXT, TEXT, INT, BOOLEAN) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.register_station_device(TEXT, TEXT, TEXT, TEXT, TEXT, TEXT, INT, BOOLEAN) TO service_role;

CREATE OR REPLACE FUNCTION public.update_station_device_role(
    p_station_id TEXT,
    p_actor_machine_id TEXT,
    p_target_machine_id TEXT,
    p_new_role TEXT,
    p_actor_is_developer BOOLEAN DEFAULT FALSE
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_actor_id TEXT := BTRIM(COALESCE(p_actor_machine_id, ''));
    v_target_id TEXT := BTRIM(COALESCE(p_target_machine_id, ''));
    v_new_role TEXT := CASE LOWER(BTRIM(COALESCE(p_new_role, '')))
        WHEN 'primary' THEN 'Primary'
        WHEN 'secondary' THEN 'Secondary'
        WHEN 'tertiary' THEN 'Tertiary'
        ELSE NULL
    END;
    v_actor RECORD;
    v_target RECORD;
BEGIN
    IF v_station_id = '' OR v_target_id = '' OR v_new_role IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'Valid station_id, target machine_id, and role (Primary/Secondary/Tertiary) are required.');
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext(v_station_id));

    IF NOT COALESCE(p_actor_is_developer, FALSE) THEN
        IF v_actor_id = '' THEN
            RETURN jsonb_build_object('success', false, 'code', 'UNAUTHORIZED_ACTOR', 'error', 'Actor workstation identity is required.');
        END IF;

        SELECT * INTO v_actor
        FROM public."StationDevices"
        WHERE station_id = v_station_id AND "MachineId" = v_actor_id;

        IF NOT FOUND THEN
            RETURN jsonb_build_object('success', false, 'code', 'ACTOR_NOT_REGISTERED', 'error', 'Acting workstation is not registered.');
        END IF;

        IF v_actor."IsAuthorized" = FALSE OR v_actor."RevokedAt" IS NOT NULL THEN
            RETURN jsonb_build_object('success', false, 'code', 'ACTOR_REVOKED', 'error', 'Acting workstation has been revoked.');
        END IF;

        IF v_actor."Role" <> 'Primary' THEN
            RETURN jsonb_build_object('success', false, 'code', 'FORBIDDEN_NOT_PRIMARY', 'error', 'Only the authorized Primary computer or verified Developer may assign computer roles.');
        END IF;
    END IF;

    SELECT * INTO v_target
    FROM public."StationDevices"
    WHERE station_id = v_station_id AND "MachineId" = v_target_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'TARGET_NOT_FOUND', 'error', 'Target computer is not registered for this station.');
    END IF;

    IF v_new_role = 'Primary' THEN
        IF v_target."IsAuthorized" = FALSE OR v_target."RevokedAt" IS NOT NULL THEN
            RETURN jsonb_build_object('success', false, 'code', 'TARGET_REVOKED', 'error', 'Cannot promote a revoked computer to Primary. Re-authorize it first.');
        END IF;

        UPDATE public."StationDevices"
        SET "Role" = 'Secondary',
            "updated_at" = NOW()
        WHERE station_id = v_station_id
          AND "MachineId" <> v_target_id
          AND "Role" = 'Primary';
    ELSIF v_target."Role" = 'Primary' THEN
        RETURN jsonb_build_object('success', false, 'code', 'CANNOT_DEMOTE_PRIMARY', 'error', 'Cannot demote the active Primary computer directly. Promote another authorized computer to Primary instead.');
    END IF;

    UPDATE public."StationDevices"
    SET "Role" = v_new_role,
        "updated_at" = NOW()
    WHERE id = v_target.id;

    RETURN jsonb_build_object(
        'success', true,
        'code', 'ROLE_UPDATED',
        'station_id', v_station_id,
        'machine_id', v_target_id,
        'role', v_new_role
    );
END;
$$;

REVOKE ALL ON FUNCTION public.update_station_device_role(TEXT, TEXT, TEXT, TEXT, BOOLEAN) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.update_station_device_role(TEXT, TEXT, TEXT, TEXT, BOOLEAN) TO service_role;

CREATE OR REPLACE FUNCTION public.set_station_device_authorization(
    p_station_id TEXT,
    p_actor_machine_id TEXT,
    p_target_machine_id TEXT,
    p_is_authorized BOOLEAN,
    p_reason TEXT DEFAULT NULL,
    p_actor_is_developer BOOLEAN DEFAULT FALSE
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_actor_id TEXT := BTRIM(COALESCE(p_actor_machine_id, ''));
    v_target_id TEXT := BTRIM(COALESCE(p_target_machine_id, ''));
    v_actor RECORD;
    v_target RECORD;
BEGIN
    IF v_station_id = '' OR v_target_id = '' OR p_is_authorized IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'station_id, target machine_id, and authorization flag are required.');
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext(v_station_id));

    IF NOT COALESCE(p_actor_is_developer, FALSE) THEN
        IF v_actor_id = '' THEN
            RETURN jsonb_build_object('success', false, 'code', 'UNAUTHORIZED_ACTOR', 'error', 'Actor workstation identity is required.');
        END IF;

        IF v_actor_id = v_target_id AND p_is_authorized = FALSE THEN
            RETURN jsonb_build_object('success', false, 'code', 'CANNOT_REVOKE_SELF', 'error', 'You cannot revoke authorization for the current computer.');
        END IF;

        SELECT * INTO v_actor
        FROM public."StationDevices"
        WHERE station_id = v_station_id AND "MachineId" = v_actor_id;

        IF NOT FOUND OR v_actor."IsAuthorized" = FALSE OR v_actor."RevokedAt" IS NOT NULL THEN
            RETURN jsonb_build_object('success', false, 'code', 'ACTOR_NOT_AUTHORIZED', 'error', 'Acting workstation is not authorized.');
        END IF;

        IF v_actor."Role" <> 'Primary' THEN
            RETURN jsonb_build_object('success', false, 'code', 'FORBIDDEN_NOT_PRIMARY', 'error', 'Only the Primary computer or verified Developer may authorize or revoke computers.');
        END IF;
    END IF;

    SELECT * INTO v_target
    FROM public."StationDevices"
    WHERE station_id = v_station_id AND "MachineId" = v_target_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'TARGET_NOT_FOUND', 'error', 'Target computer not found.');
    END IF;

    IF p_is_authorized = FALSE AND v_target."Role" = 'Primary' THEN
        RETURN jsonb_build_object('success', false, 'code', 'CANNOT_REVOKE_PRIMARY', 'error', 'Cannot revoke the active Primary computer. Assign another computer as Primary first.');
    END IF;

    UPDATE public."StationDevices"
    SET "IsAuthorized" = p_is_authorized,
        "RevocationReason" = CASE WHEN p_is_authorized THEN NULL ELSE COALESCE(NULLIF(BTRIM(p_reason), ''), 'Revoked by administrator') END,
        "RevokedAt" = CASE WHEN p_is_authorized THEN NULL ELSE NOW() END,
        "updated_at" = NOW()
    WHERE id = v_target.id;

    RETURN jsonb_build_object(
        'success', true,
        'code', CASE WHEN p_is_authorized THEN 'REAUTHORIZED' ELSE 'REVOKED' END,
        'machine_id', v_target_id,
        'is_authorized', p_is_authorized
    );
END;
$$;

REVOKE ALL ON FUNCTION public.set_station_device_authorization(TEXT, TEXT, TEXT, BOOLEAN, TEXT, BOOLEAN) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.set_station_device_authorization(TEXT, TEXT, TEXT, BOOLEAN, TEXT, BOOLEAN) TO service_role;

CREATE OR REPLACE FUNCTION public.rotate_station_device_key(
    p_station_id TEXT,
    p_machine_id TEXT,
    p_new_public_key_spki TEXT,
    p_new_key_thumbprint TEXT,
    p_expected_current_version INT
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_dev RECORD;
    v_next_ver INT;
BEGIN
    IF v_station_id = '' OR v_machine_id = '' OR NULLIF(BTRIM(COALESCE(p_new_public_key_spki, '')), '') IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'Station ID, Machine ID, and new public key are required.');
    END IF;

    SELECT * INTO v_dev
    FROM public."StationDevices"
    WHERE station_id = v_station_id AND "MachineId" = v_machine_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'DEVICE_NOT_REGISTERED', 'error', 'Device not found.');
    END IF;

    IF v_dev."IsAuthorized" = FALSE OR v_dev."RevokedAt" IS NOT NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'DEVICE_REVOKED', 'error', 'Revoked devices cannot rotate keys.');
    END IF;

    IF COALESCE(v_dev."KeyVersion", 1) <> p_expected_current_version THEN
        RETURN jsonb_build_object('success', false, 'code', 'KEY_VERSION_CONFLICT', 'error', 'Current key version mismatch.');
    END IF;

    v_next_ver := COALESCE(v_dev."KeyVersion", 1) + 1;

    UPDATE public."StationDevices"
    SET "PublicKeySpki" = BTRIM(p_new_public_key_spki),
        "KeyThumbprint" = BTRIM(p_new_key_thumbprint),
        "KeyVersion" = v_next_ver,
        "KeyUpdatedAt" = NOW(),
        "updated_at" = NOW()
    WHERE id = v_dev.id;

    RETURN jsonb_build_object('success', true, 'code', 'KEY_ROTATED', 'key_version', v_next_ver);
END;
$$;

REVOKE ALL ON FUNCTION public.rotate_station_device_key(TEXT, TEXT, TEXT, TEXT, INT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.rotate_station_device_key(TEXT, TEXT, TEXT, TEXT, INT) TO service_role;

CREATE OR REPLACE FUNCTION public.create_station_pairing_code(
    p_station_id TEXT,
    p_actor_machine_id TEXT,
    p_pairing_code TEXT,
    p_formatted_code TEXT,
    p_expires_at TIMESTAMPTZ
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_actor_id TEXT := BTRIM(COALESCE(p_actor_machine_id, ''));
    v_clean_code TEXT := UPPER(BTRIM(COALESCE(p_pairing_code, '')));
    v_actor RECORD;
BEGIN
    IF v_station_id = '' OR v_actor_id = '' OR LENGTH(v_clean_code) <> 8 THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'Invalid station, machine, or pairing code.');
    END IF;

    IF p_expires_at IS NULL OR p_expires_at <= NOW() OR p_expires_at > (NOW() + INTERVAL '60 minutes') THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_EXPIRY', 'error', 'Pairing expiry must be between 1 and 60 minutes.');
    END IF;

    SELECT * INTO v_actor
    FROM public."StationDevices"
    WHERE station_id = v_station_id AND "MachineId" = v_actor_id;

    IF NOT FOUND OR v_actor."IsAuthorized" = FALSE OR v_actor."RevokedAt" IS NOT NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'DEVICE_NOT_AUTHORIZED', 'error', 'Workstation is not authorized.');
    END IF;

    IF v_actor."Role" <> 'Primary' THEN
        RETURN jsonb_build_object('success', false, 'code', 'FORBIDDEN_NOT_PRIMARY', 'error', 'Only the Primary computer can create pairing codes.');
    END IF;

    INSERT INTO public."StationPairingCodes" (
        "PairingCode", "FormattedCode", station_id, "EncryptedCredentials",
        "CreatedAt", "ExpiresAt", "IsUsed", "CreatedByMachineId"
    )
    VALUES (
        v_clean_code, p_formatted_code, v_station_id, 'SERVER_VALIDATED_ONLY',
        NOW(), p_expires_at, FALSE, v_actor_id
    )
    ON CONFLICT ("PairingCode") DO NOTHING;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'CODE_COLLISION', 'error', 'Pairing code collision; please retry.');
    END IF;

    RETURN jsonb_build_object('success', true, 'code', 'CREATED', 'formatted_code', p_formatted_code, 'expires_at', p_expires_at);
END;
$$;

REVOKE ALL ON FUNCTION public.create_station_pairing_code(TEXT, TEXT, TEXT, TEXT, TIMESTAMPTZ) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.create_station_pairing_code(TEXT, TEXT, TEXT, TEXT, TIMESTAMPTZ) TO service_role;

CREATE OR REPLACE FUNCTION public.redeem_station_pairing_code(
    p_pairing_code TEXT,
    p_machine_id TEXT,
    p_machine_name TEXT,
    p_public_key_spki TEXT,
    p_key_thumbprint TEXT,
    p_key_version INT DEFAULT 1
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_clean_code TEXT := UPPER(REPLACE(REPLACE(REPLACE(BTRIM(COALESCE(p_pairing_code, '')), 'PYRO-', ''), '-', ''), ' ', ''));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_machine_name TEXT := COALESCE(NULLIF(BTRIM(p_machine_name), ''), v_machine_id);
    v_pubkey TEXT := NULLIF(BTRIM(COALESCE(p_public_key_spki, '')), '');
    v_thumb TEXT := NULLIF(BTRIM(COALESCE(p_key_thumbprint, '')), '');
    v_key_ver INT := GREATEST(1, COALESCE(p_key_version, 1));
    v_recent_attempts INT;
    v_pairing RECORD;
    v_existing_dev RECORD;
    v_existing_dev_found BOOLEAN := FALSE;
    v_norm_station TEXT;
BEGIN
    IF v_clean_code = '' OR LENGTH(v_clean_code) <> 8 OR v_machine_id = '' OR v_pubkey IS NULL OR v_thumb IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'Valid 8-character pairing code, Machine ID, and device public key are required.');
    END IF;

    SELECT COUNT(*) INTO v_recent_attempts
    FROM public."StationPairingAttempts"
    WHERE "MachineId" = v_machine_id
      AND "Success" = FALSE
      AND "AttemptedAt" > (NOW() - INTERVAL '15 minutes');

    IF v_recent_attempts >= 5 THEN
        RETURN jsonb_build_object('success', false, 'code', 'RATE_LIMITED', 'error', 'Too many failed pairing attempts (rate limit). Please wait 15 minutes before trying again.');
    END IF;

    SELECT * INTO v_pairing
    FROM public."StationPairingCodes"
    WHERE UPPER(BTRIM("PairingCode")) = v_clean_code
    FOR UPDATE;

    IF NOT FOUND THEN
        INSERT INTO public."StationPairingAttempts" ("MachineId", "Success") VALUES (v_machine_id, FALSE);
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_CODE', 'error', 'Invalid pairing code.');
    END IF;

    IF v_pairing."IsUsed" THEN
        INSERT INTO public."StationPairingAttempts" ("MachineId", "Success") VALUES (v_machine_id, FALSE);
        RETURN jsonb_build_object('success', false, 'code', 'CODE_ALREADY_USED', 'error', 'This pairing code has already been used. Please generate a new code on the primary PC.');
    END IF;

    IF v_pairing."ExpiresAt" <= NOW() THEN
        INSERT INTO public."StationPairingAttempts" ("MachineId", "Success") VALUES (v_machine_id, FALSE);
        RETURN jsonb_build_object('success', false, 'code', 'CODE_EXPIRED', 'error', 'This pairing code has expired. Please generate a new code on the primary PC.');
    END IF;

    v_norm_station := UPPER(BTRIM(v_pairing.station_id));

    PERFORM pg_advisory_xact_lock(hashtext(v_norm_station));

    -- Check existing device record: NEVER overwrite a revoked device or active Primary
    SELECT * INTO v_existing_dev
    FROM public."StationDevices"
    WHERE station_id = v_norm_station AND "MachineId" = v_machine_id
    FOR UPDATE;
    v_existing_dev_found := FOUND;

    IF v_existing_dev_found THEN
        IF v_existing_dev."IsAuthorized" = FALSE OR v_existing_dev."RevokedAt" IS NOT NULL THEN
            INSERT INTO public."StationPairingAttempts" ("MachineId", "Success") VALUES (v_machine_id, FALSE);
            RETURN jsonb_build_object(
                'success', false,
                'code', 'DEVICE_REVOKED',
                'error', 'This workstation was revoked by a station administrator. Pairing cannot automatically re-authorize it.'
            );
        END IF;

        IF v_existing_dev."Role" = 'Primary' THEN
            INSERT INTO public."StationPairingAttempts" ("MachineId", "Success") VALUES (v_machine_id, FALSE);
            RETURN jsonb_build_object(
                'success', false,
                'code', 'PRIMARY_OVERWRITE_BLOCKED',
                'error', 'This workstation is registered as the station Primary computer and cannot be overwritten via pairing redemption.'
            );
        END IF;
    END IF;

    UPDATE public."StationPairingCodes"
    SET "IsUsed" = TRUE,
        "UsedAt" = NOW(),
        "UsedByMachineId" = v_machine_id
    WHERE id = v_pairing.id;

    IF v_existing_dev_found THEN
        UPDATE public."StationDevices"
        SET "MachineName" = v_machine_name,
            "Role" = 'Secondary',
            "PublicKeySpki" = v_pubkey,
            "KeyThumbprint" = v_thumb,
            "KeyVersion" = v_key_ver,
            "KeyUpdatedAt" = NOW(),
            "PairedAt" = COALESCE("PairedAt", NOW()),
            "LastSeen" = NOW(),
            "updated_at" = NOW()
        WHERE id = v_existing_dev.id;
    ELSE
        INSERT INTO public."StationDevices" (
            station_id, "MachineId", "MachineName", "Role", "IsAuthorized",
            "PublicKeySpki", "KeyThumbprint", "KeyVersion", "KeyUpdatedAt",
            "PairedAt", "LastSeen", "created_at", "updated_at"
        )
        VALUES (
            v_norm_station, v_machine_id, v_machine_name, 'Secondary', TRUE,
            v_pubkey, v_thumb, v_key_ver, NOW(),
            NOW(), NOW(), NOW(), NOW()
        );
    END IF;

    INSERT INTO public."StationPairingAttempts" ("MachineId", "Success") VALUES (v_machine_id, TRUE);

    RETURN jsonb_build_object(
        'success', true,
        'code', 'PAIRED',
        'station_id', v_norm_station,
        'role', 'Secondary',
        'key_version', v_key_ver
    );
END;
$$;

REVOKE ALL ON FUNCTION public.redeem_station_pairing_code(TEXT, TEXT, TEXT, TEXT, TEXT, INT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.redeem_station_pairing_code(TEXT, TEXT, TEXT, TEXT, TEXT, INT) TO service_role;

CREATE OR REPLACE FUNCTION public.check_and_heartbeat_station_device(
    p_station_id TEXT,
    p_machine_id TEXT
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_dev RECORD;
BEGIN
    IF v_station_id = '' OR v_machine_id = '' THEN
        RETURN jsonb_build_object('success', false, 'is_authorized', false, 'code', 'INVALID_INPUT');
    END IF;

    SELECT * INTO v_dev
    FROM public."StationDevices"
    WHERE station_id = v_station_id AND "MachineId" = v_machine_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', true, 'registered', false, 'is_authorized', false, 'code', 'DEVICE_NOT_REGISTERED');
    END IF;

    IF v_dev."IsAuthorized" = FALSE OR v_dev."RevokedAt" IS NOT NULL THEN
        RETURN jsonb_build_object(
            'success', true,
            'registered', true,
            'is_authorized', false,
            'role', v_dev."Role",
            'revocation_reason', v_dev."RevocationReason",
            'code', 'DEVICE_REVOKED'
        );
    END IF;

    UPDATE public."StationDevices"
    SET "LastSeen" = NOW(),
        "updated_at" = NOW()
    WHERE id = v_dev.id;

    RETURN jsonb_build_object(
        'success', true,
        'registered', true,
        'is_authorized', true,
        'role', v_dev."Role",
        'key_version', v_dev."KeyVersion",
        'code', 'AUTHORIZED'
    );
END;
$$;

REVOKE ALL ON FUNCTION public.check_and_heartbeat_station_device(TEXT, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.check_and_heartbeat_station_device(TEXT, TEXT) TO service_role;

-- ── 8. Hardened DSM Submission RPCs (Enforce Device Role <> Tertiary + Auth)

-- Internal helper to assert device permission for mutating a station's DSM submissions
CREATE OR REPLACE FUNCTION public.fn_assert_station_device_can_mutate_dsm(
    p_station_id TEXT,
    p_machine_id TEXT
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_dev RECORD;
BEGIN
    IF v_station_id = '' OR v_machine_id = '' OR UPPER(v_machine_id) = 'LEGACY' THEN
        RETURN jsonb_build_object('allowed', false, 'code', 'INVALID_DEVICE_IDENTITY', 'error', 'Valid workstation Machine ID is required.');
    END IF;

    SELECT * INTO v_dev
    FROM public."StationDevices"
    WHERE station_id = v_station_id AND "MachineId" = v_machine_id;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('allowed', false, 'code', 'DEVICE_NOT_REGISTERED', 'error', 'This computer is not registered for this station.');
    END IF;

    IF v_dev."IsAuthorized" = FALSE OR v_dev."RevokedAt" IS NOT NULL THEN
        RETURN jsonb_build_object('allowed', false, 'code', 'DEVICE_REVOKED', 'error', COALESCE(v_dev."RevocationReason", 'Workstation authorization was revoked by a station administrator.'));
    END IF;

    IF v_dev."Role" = 'Tertiary' THEN
        RETURN jsonb_build_object('allowed', false, 'code', 'TERTIARY_READ_ONLY', 'error', 'Tertiary workstations operate in Read-Only mode and cannot claim, approve, or reject DSM submissions.');
    END IF;

    RETURN jsonb_build_object('allowed', true, 'role', v_dev."Role");
END;
$$;

REVOKE ALL ON FUNCTION public.fn_assert_station_device_can_mutate_dsm(TEXT, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.fn_assert_station_device_can_mutate_dsm(TEXT, TEXT) TO service_role;

CREATE OR REPLACE FUNCTION public.claim_dsm_submission(
    p_submission_id UUID,
    p_machine_id TEXT,
    p_approved_by TEXT,
    p_lock_id TEXT
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_sub RECORD;
    v_dev_check JSONB;
    v_new_claim_token TEXT;
    v_new_version INT;
BEGIN
    IF p_submission_id IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'submission_id cannot be null');
    END IF;

    SELECT * INTO v_sub
    FROM public."DsmSubmissions"
    WHERE "Id" = p_submission_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'NOT_FOUND', 'error', 'Submission not found');
    END IF;

    v_dev_check := public.fn_assert_station_device_can_mutate_dsm(v_sub."StationId", p_machine_id);
    IF NOT (v_dev_check->>'allowed')::BOOLEAN THEN
        RETURN jsonb_build_object('success', false, 'code', v_dev_check->>'code', 'error', v_dev_check->>'error');
    END IF;

    IF v_sub."ProcessingStatus" = 'Completed' OR v_sub."Status" = 'Approved' THEN
        RETURN jsonb_build_object(
            'success', false,
            'code', 'ALREADY_COMPLETED',
            'error', 'Submission already completed remotely.'
        );
    END IF;

    IF v_sub."Status" = 'Rejected' THEN
        RETURN jsonb_build_object(
            'success', false,
            'code', 'ALREADY_REJECTED',
            'error', 'Submission has already been rejected.'
        );
    END IF;

    IF v_sub."ProcessingStatus" IN ('Claimed', 'LocalProcessing')
       AND v_sub."ClaimedByMachineId" IS NOT NULL
       AND v_sub."ClaimedByMachineId" <> p_machine_id
       AND v_sub."ClaimedAt" >= (NOW() - INTERVAL '5 minutes') THEN
        RETURN jsonb_build_object(
            'success', false,
            'code', 'CONFLICT_LEASE_ACTIVE',
            'error', 'Submission is currently being processed by workstation ' || v_sub."ClaimedByMachineId",
            'claimed_by', v_sub."ClaimedByMachineId",
            'claimed_at', v_sub."ClaimedAt"
        );
    END IF;

    v_new_claim_token := gen_random_uuid()::TEXT;
    v_new_version := COALESCE(v_sub."ClaimVersion", 0) + 1;

    UPDATE public."DsmSubmissions"
    SET "ProcessingStatus" = 'Claimed',
        "ClaimedByMachineId" = p_machine_id,
        "ClaimedAt" = NOW(),
        "ClaimToken" = v_new_claim_token,
        "ClaimVersion" = v_new_version,
        "ApprovalLockId" = p_lock_id,
        "ApprovedBy" = p_approved_by,
        "ApprovedAt" = COALESCE("ApprovedAt", NOW()),
        "updated_at" = NOW()
    WHERE "Id" = p_submission_id;

    RETURN jsonb_build_object(
        'success', true,
        'code', 'CLAIMED',
        'claim_token', v_new_claim_token,
        'claim_version', v_new_version,
        'claimed_at', NOW()
    );
END;
$$;

REVOKE ALL ON FUNCTION public.claim_dsm_submission(UUID, TEXT, TEXT, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.claim_dsm_submission(UUID, TEXT, TEXT, TEXT) TO service_role;

CREATE OR REPLACE FUNCTION public.renew_dsm_lease(
    p_submission_id UUID,
    p_machine_id TEXT,
    p_claim_token TEXT,
    p_claim_version INT DEFAULT NULL
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_sub RECORD;
    v_dev_check JSONB;
BEGIN
    IF p_submission_id IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'submission_id cannot be null');
    END IF;

    SELECT * INTO v_sub
    FROM public."DsmSubmissions"
    WHERE "Id" = p_submission_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'NOT_FOUND', 'error', 'Submission not found');
    END IF;

    v_dev_check := public.fn_assert_station_device_can_mutate_dsm(v_sub."StationId", p_machine_id);
    IF NOT (v_dev_check->>'allowed')::BOOLEAN THEN
        RETURN jsonb_build_object('success', false, 'code', v_dev_check->>'code', 'error', v_dev_check->>'error');
    END IF;

    IF v_sub."ProcessingStatus" = 'Completed' THEN
        RETURN jsonb_build_object('success', false, 'code', 'ALREADY_COMPLETED', 'error', 'Submission already completed.');
    END IF;

    IF p_claim_token IS NOT NULL AND v_sub."ClaimToken" IS DISTINCT FROM p_claim_token THEN
        RETURN jsonb_build_object('success', false, 'code', 'FENCING_VIOLATION_STALE_TOKEN', 'error', 'Fencing violation: Lease has been reassigned to another claim.');
    END IF;

    IF p_claim_version IS NOT NULL AND v_sub."ClaimVersion" <> p_claim_version THEN
        RETURN jsonb_build_object('success', false, 'code', 'FENCING_VIOLATION_STALE_VERSION', 'error', 'Fencing violation: Stale claim version.');
    END IF;

    IF p_machine_id IS NOT NULL AND v_sub."ClaimedByMachineId" IS NOT NULL AND v_sub."ClaimedByMachineId" <> p_machine_id THEN
        RETURN jsonb_build_object('success', false, 'code', 'OWNERSHIP_MISMATCH', 'error', 'Ownership mismatch.');
    END IF;

    UPDATE public."DsmSubmissions"
    SET "ClaimedAt" = NOW(),
        "updated_at" = NOW()
    WHERE "Id" = p_submission_id;

    RETURN jsonb_build_object('success', true, 'code', 'RENEWED', 'claimed_at', NOW());
END;
$$;

REVOKE ALL ON FUNCTION public.renew_dsm_lease(UUID, TEXT, TEXT, INT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.renew_dsm_lease(UUID, TEXT, TEXT, INT) TO service_role;

-- Drop insecure 3-arg complete_dsm_approval and legacy approve_dsm_submission wrapper
DROP FUNCTION IF EXISTS public.complete_dsm_approval(UUID, TEXT, TEXT);
DROP FUNCTION IF EXISTS public.approve_dsm_submission(UUID, TEXT, TEXT);

CREATE OR REPLACE FUNCTION public.complete_dsm_approval(
    p_submission_id UUID,
    p_machine_id TEXT,
    p_lock_id TEXT,
    p_claim_token TEXT DEFAULT NULL,
    p_claim_version INT DEFAULT NULL
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_sub RECORD;
    v_dev_check JSONB;
BEGIN
    IF p_submission_id IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'submission_id cannot be null');
    END IF;

    SELECT * INTO v_sub
    FROM public."DsmSubmissions"
    WHERE "Id" = p_submission_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'NOT_FOUND', 'error', 'Submission not found');
    END IF;

    v_dev_check := public.fn_assert_station_device_can_mutate_dsm(v_sub."StationId", p_machine_id);
    IF NOT (v_dev_check->>'allowed')::BOOLEAN THEN
        RETURN jsonb_build_object('success', false, 'code', v_dev_check->>'code', 'error', v_dev_check->>'error');
    END IF;

    IF v_sub."ProcessingStatus" = 'Completed' THEN
        IF (p_claim_token IS NOT NULL AND v_sub."ClaimToken" = p_claim_token)
           OR (p_claim_token IS NULL AND v_sub."ApprovalLockId" = p_lock_id) THEN
            RETURN jsonb_build_object('success', true, 'code', 'ALREADY_COMPLETED_SAME_CLAIM', 'message', 'Already marked completed by this claim');
        ELSE
            RETURN jsonb_build_object('success', false, 'code', 'ALREADY_COMPLETED_OTHER_CLAIM', 'error', 'This submission was already completed by another claim or workstation.');
        END IF;
    END IF;

    IF p_claim_token IS NOT NULL AND v_sub."ClaimToken" IS DISTINCT FROM p_claim_token THEN
        RETURN jsonb_build_object('success', false, 'code', 'FENCING_VIOLATION_STALE_TOKEN', 'error', 'Fencing violation: Stale claim token.');
    END IF;

    IF p_claim_version IS NOT NULL AND v_sub."ClaimVersion" <> p_claim_version THEN
        RETURN jsonb_build_object('success', false, 'code', 'FENCING_VIOLATION_STALE_VERSION', 'error', 'Fencing violation: Stale claim version.');
    END IF;

    IF p_claim_token IS NULL AND v_sub."ApprovalLockId" IS NOT NULL AND v_sub."ApprovalLockId" <> p_lock_id THEN
        RETURN jsonb_build_object('success', false, 'code', 'LOCK_MISMATCH', 'error', 'Lock mismatch during completion');
    END IF;

    IF p_machine_id IS NOT NULL AND v_sub."ClaimedByMachineId" IS NOT NULL AND v_sub."ClaimedByMachineId" <> p_machine_id THEN
        RETURN jsonb_build_object('success', false, 'code', 'OWNERSHIP_MISMATCH', 'error', 'Ownership mismatch.');
    END IF;

    IF v_sub."ClaimedAt" < (NOW() - INTERVAL '5 minutes') THEN
        RETURN jsonb_build_object('success', false, 'code', 'LEASE_EXPIRED', 'error', 'Claim lease expired. Workstation did not maintain active lease.');
    END IF;

    UPDATE public."DsmSubmissions"
    SET "Status" = 'Approved',
        "ProcessingStatus" = 'Completed',
        "LocalCompletedAt" = NOW(),
        "LocalCompletedByMachineId" = p_machine_id,
        "updated_at" = NOW()
    WHERE "Id" = p_submission_id;

    RETURN jsonb_build_object('success', true, 'code', 'COMPLETED', 'message', 'Completed successfully');
END;
$$;

REVOKE ALL ON FUNCTION public.complete_dsm_approval(UUID, TEXT, TEXT, TEXT, INT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.complete_dsm_approval(UUID, TEXT, TEXT, TEXT, INT) TO service_role;

CREATE OR REPLACE FUNCTION public.reject_dsm_submission(
    p_submission_id UUID,
    p_machine_id TEXT,
    p_reason TEXT
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_sub RECORD;
    v_dev_check JSONB;
BEGIN
    IF p_submission_id IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'submission_id cannot be null');
    END IF;

    SELECT * INTO v_sub
    FROM public."DsmSubmissions"
    WHERE "Id" = p_submission_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'NOT_FOUND', 'error', 'Submission not found');
    END IF;

    v_dev_check := public.fn_assert_station_device_can_mutate_dsm(v_sub."StationId", p_machine_id);
    IF NOT (v_dev_check->>'allowed')::BOOLEAN THEN
        RETURN jsonb_build_object('success', false, 'code', v_dev_check->>'code', 'error', v_dev_check->>'error');
    END IF;

    IF v_sub."Status" <> 'Pending' OR v_sub."ProcessingStatus" = 'Completed' THEN
        RETURN jsonb_build_object('success', false, 'code', 'CONFLICT', 'error', 'Concurrency conflict: The submission has already been processed.');
    END IF;

    UPDATE public."DsmSubmissions"
    SET "Status" = 'Rejected',
        "RejectionReason" = COALESCE(NULLIF(BTRIM(p_reason), ''), 'Rejected by manager'),
        "updated_at" = NOW()
    WHERE "Id" = p_submission_id;

    RETURN jsonb_build_object('success', true, 'code', 'REJECTED');
END;
$$;

REVOKE ALL ON FUNCTION public.reject_dsm_submission(UUID, TEXT, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.reject_dsm_submission(UUID, TEXT, TEXT) TO service_role;

CREATE OR REPLACE FUNCTION public.reset_dsm_submission_to_pending(
    p_submission_id UUID,
    p_machine_id TEXT
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_sub RECORD;
    v_dev_check JSONB;
BEGIN
    IF p_submission_id IS NULL THEN
        RETURN jsonb_build_object('success', false, 'code', 'INVALID_INPUT', 'error', 'submission_id cannot be null');
    END IF;

    SELECT * INTO v_sub
    FROM public."DsmSubmissions"
    WHERE "Id" = p_submission_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'code', 'NOT_FOUND', 'error', 'Submission not found');
    END IF;

    v_dev_check := public.fn_assert_station_device_can_mutate_dsm(v_sub."StationId", p_machine_id);
    IF NOT (v_dev_check->>'allowed')::BOOLEAN THEN
        RETURN jsonb_build_object('success', false, 'code', v_dev_check->>'code', 'error', v_dev_check->>'error');
    END IF;

    UPDATE public."DsmSubmissions"
    SET "Status" = 'Pending',
        "ProcessingStatus" = 'Pending',
        "ApprovedAt" = NULL,
        "ApprovedBy" = NULL,
        "ApprovalLockId" = NULL,
        "ClaimedByMachineId" = NULL,
        "ClaimedAt" = NULL,
        "ClaimToken" = NULL,
        "LocalCompletedAt" = NULL,
        "LocalCompletedByMachineId" = NULL,
        "updated_at" = NOW()
    WHERE "Id" = p_submission_id;

    RETURN jsonb_build_object('success', true, 'code', 'RESET_TO_PENDING');
END;
$$;

REVOKE ALL ON FUNCTION public.reset_dsm_submission_to_pending(UUID, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.reset_dsm_submission_to_pending(UUID, TEXT) TO service_role;

-- Reload PostgREST schema cache cleanly
NOTIFY pgrst, 'reload schema';

COMMIT;
