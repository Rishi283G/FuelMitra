-- Additive Migration: Station Sync Telemetry (Phase 6 / ISS-11)
-- STATUS: LOCAL ADDITIVE MIGRATION — DO NOT EXECUTE AGAINST PRODUCTION WITHOUT APPROVAL.
-- Purpose:
--   Introduces cloud-visible synchronization telemetry separate from StationDevices.LastSeen.
--   StationDevices.LastSeen remains strictly a connectivity heartbeat and MUST NEVER be
--   treated as proof of successful business data synchronization.
-- Compatibility & Design Notes:
--   1. Aligns with PyroSync Client Portal draft 003_station_sync_telemetry.sql while remaining
--      independently deployable before Group 5 portal tables (portal_stations) exist.
--   2. Binds telemetry writes strictly to verified public."StationDevices" rows
--      (station_id, "MachineId", "IsAuthorized", "RevokedAt", "Role").
--   3. Protects table behind service_role-only RLS; Desktop/anonymous callers cannot bypass
--      Edge Function ECDSA Proof-of-Possession or report telemetry for another station.

CREATE TABLE IF NOT EXISTS public.station_sync_telemetry (
    id BIGSERIAL PRIMARY KEY,
    station_id TEXT NOT NULL,
    machine_id TEXT NOT NULL,
    installation_id TEXT,
    device_role TEXT NOT NULL CHECK (device_role IN ('Primary', 'Secondary', 'Tertiary')),
    last_heartbeat_at TIMESTAMPTZ,
    last_successful_sync_at TIMESTAMPTZ,
    last_successful_push_at TIMESTAMPTZ,
    last_successful_pull_at TIMESTAMPTZ,
    pending_change_count INT NOT NULL DEFAULT 0 CHECK (pending_change_count >= 0),
    needs_review_count INT NOT NULL DEFAULT 0 CHECK (needs_review_count >= 0),
    desktop_version TEXT,
    sync_status TEXT NOT NULL DEFAULT 'Unknown' CHECK (sync_status IN ('Recent', 'Delayed', 'Stale', 'Unknown')),
    last_error_code TEXT,
    last_error_at TIMESTAMPTZ,
    telemetry_reported_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT chk_telemetry_station_canonical CHECK (
        station_id = UPPER(BTRIM(station_id))
        AND LENGTH(BTRIM(station_id)) BETWEEN 1 AND 80
    ),
    CONSTRAINT chk_telemetry_machine_nonempty CHECK (LENGTH(BTRIM(machine_id)) > 0),
    CONSTRAINT ux_station_sync_telemetry_station_machine UNIQUE (station_id, machine_id)
);

CREATE INDEX IF NOT EXISTS ix_station_sync_telemetry_station
    ON public.station_sync_telemetry (station_id, updated_at DESC);

ALTER TABLE public.station_sync_telemetry ENABLE ROW LEVEL SECURITY;

REVOKE ALL ON TABLE public.station_sync_telemetry FROM PUBLIC, anon, authenticated;
GRANT ALL ON TABLE public.station_sync_telemetry TO service_role;

DROP POLICY IF EXISTS "Service role full access station_sync_telemetry" ON public.station_sync_telemetry;
CREATE POLICY "Service role full access station_sync_telemetry"
    ON public.station_sync_telemetry
    FOR ALL TO service_role
    USING (TRUE)
    WITH CHECK (TRUE);

-- Pure status evaluator: computes sync status strictly from confirmed sync timestamps.
-- Never uses last_heartbeat_at (StationDevices.LastSeen) to infer synchronization health.
CREATE OR REPLACE FUNCTION public.compute_station_sync_status(
    p_last_successful_sync_at TIMESTAMPTZ,
    p_last_successful_push_at TIMESTAMPTZ,
    p_last_successful_pull_at TIMESTAMPTZ,
    p_reference_time TIMESTAMPTZ DEFAULT NOW(),
    p_delayed_after_minutes INT DEFAULT 30,
    p_stale_after_minutes INT DEFAULT 180
)
RETURNS TEXT
LANGUAGE plpgsql
IMMUTABLE
AS $$
DECLARE
    v_latest_sync TIMESTAMPTZ;
    v_age INTERVAL;
    v_delayed INTERVAL := make_interval(mins => GREATEST(1, COALESCE(p_delayed_after_minutes, 30)));
    v_stale INTERVAL := make_interval(mins => GREATEST(2, COALESCE(p_stale_after_minutes, 180)));
BEGIN
    IF v_stale <= v_delayed THEN
        v_stale := v_delayed + INTERVAL '1 minute';
    END IF;

    v_latest_sync := NULLIF(
        GREATEST(
            COALESCE(p_last_successful_sync_at, '-infinity'::TIMESTAMPTZ),
            COALESCE(p_last_successful_push_at, '-infinity'::TIMESTAMPTZ),
            COALESCE(p_last_successful_pull_at, '-infinity'::TIMESTAMPTZ)
        ),
        '-infinity'::TIMESTAMPTZ
    );

    IF v_latest_sync IS NULL THEN
        RETURN 'Unknown';
    END IF;

    v_age := COALESCE(p_reference_time, NOW()) - v_latest_sync;
    IF v_age <= v_delayed THEN
        RETURN 'Recent';
    ELSIF v_age <= v_stale THEN
        RETURN 'Delayed';
    ELSE
        RETURN 'Stale';
    END IF;
END;
$$;

-- Authorized server-side upsert RPC (service_role only, invoked after Edge Function PoP validation).
CREATE OR REPLACE FUNCTION public.upsert_station_sync_telemetry(
    p_station_id TEXT,
    p_machine_id TEXT,
    p_installation_id TEXT DEFAULT NULL,
    p_device_role TEXT DEFAULT 'Secondary',
    p_last_heartbeat_at TIMESTAMPTZ DEFAULT NULL,
    p_last_successful_sync_at TIMESTAMPTZ DEFAULT NULL,
    p_last_successful_push_at TIMESTAMPTZ DEFAULT NULL,
    p_last_successful_pull_at TIMESTAMPTZ DEFAULT NULL,
    p_pending_change_count INT DEFAULT 0,
    p_needs_review_count INT DEFAULT 0,
    p_desktop_version TEXT DEFAULT NULL,
    p_last_error_code TEXT DEFAULT NULL,
    p_last_error_at TIMESTAMPTZ DEFAULT NULL
)
RETURNS public.station_sync_telemetry
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
DECLARE
    v_station_id TEXT := UPPER(BTRIM(COALESCE(p_station_id, '')));
    v_machine_id TEXT := BTRIM(COALESCE(p_machine_id, ''));
    v_installation_id TEXT := NULLIF(BTRIM(COALESCE(p_installation_id, '')), '');
    v_device_role TEXT := BTRIM(COALESCE(p_device_role, ''));
    v_now TIMESTAMPTZ := NOW();
    v_reg_authorized BOOLEAN;
    v_reg_revoked_at TIMESTAMPTZ;
    v_reg_role TEXT;
    v_reg_last_seen TIMESTAMPTZ;
    v_effective_heartbeat TIMESTAMPTZ;
    v_effective_sync TIMESTAMPTZ;
    v_effective_push TIMESTAMPTZ;
    v_effective_pull TIMESTAMPTZ;
    v_existing public.station_sync_telemetry;
    v_has_existing BOOLEAN := FALSE;
    v_status TEXT;
    v_row public.station_sync_telemetry;
BEGIN
    IF v_station_id = '' OR v_machine_id = '' OR v_device_role = '' THEN
        RAISE EXCEPTION 'INVALID_TELEMETRY_IDENTITY';
    END IF;

    IF v_device_role NOT IN ('Primary', 'Secondary', 'Tertiary') THEN
        RAISE EXCEPTION 'INVALID_DEVICE_ROLE';
    END IF;

    -- Verify machine authorization against authoritative StationDevices registry.
    SELECT sd."IsAuthorized", sd."RevokedAt", sd."Role", sd."LastSeen"
    INTO v_reg_authorized, v_reg_revoked_at, v_reg_role, v_reg_last_seen
    FROM public."StationDevices" sd
    WHERE UPPER(BTRIM(sd.station_id)) = v_station_id
      AND sd."MachineId" = v_machine_id
    LIMIT 1;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'TELEMETRY_MACHINE_NOT_REGISTERED';
    END IF;

    IF v_reg_authorized IS DISTINCT FROM TRUE OR v_reg_revoked_at IS NOT NULL THEN
        RAISE EXCEPTION 'TELEMETRY_MACHINE_REVOKED_OR_INACTIVE';
    END IF;

    IF v_reg_role IS DISTINCT FROM v_device_role THEN
        RAISE EXCEPTION 'TELEMETRY_DEVICE_ROLE_MISMATCH';
    END IF;

    -- Serialize concurrent telemetry retries for the same (station_id, machine_id).
    PERFORM pg_advisory_xact_lock(
        hashtextextended('tel|' || v_station_id || '|' || v_machine_id, 0)
    );

    SELECT *
    INTO v_existing
    FROM public.station_sync_telemetry
    WHERE station_id = v_station_id
      AND machine_id = v_machine_id;
    v_has_existing := FOUND;

    -- Never regress or erase confirmed successful sync timestamps on failed sync telemetry reports.
    v_effective_heartbeat := NULLIF(
        GREATEST(
            COALESCE(p_last_heartbeat_at, '-infinity'::TIMESTAMPTZ),
            COALESCE(v_reg_last_seen, '-infinity'::TIMESTAMPTZ),
            COALESCE(CASE WHEN v_has_existing THEN v_existing.last_heartbeat_at ELSE NULL END, '-infinity'::TIMESTAMPTZ)
        ),
        '-infinity'::TIMESTAMPTZ
    );

    v_effective_push := NULLIF(
        GREATEST(
            COALESCE(p_last_successful_push_at, '-infinity'::TIMESTAMPTZ),
            COALESCE(CASE WHEN v_has_existing THEN v_existing.last_successful_push_at ELSE NULL END, '-infinity'::TIMESTAMPTZ)
        ),
        '-infinity'::TIMESTAMPTZ
    );

    v_effective_pull := NULLIF(
        GREATEST(
            COALESCE(p_last_successful_pull_at, '-infinity'::TIMESTAMPTZ),
            COALESCE(CASE WHEN v_has_existing THEN v_existing.last_successful_pull_at ELSE NULL END, '-infinity'::TIMESTAMPTZ)
        ),
        '-infinity'::TIMESTAMPTZ
    );

    v_effective_sync := NULLIF(
        GREATEST(
            COALESCE(p_last_successful_sync_at, '-infinity'::TIMESTAMPTZ),
            COALESCE(v_effective_push, '-infinity'::TIMESTAMPTZ),
            COALESCE(v_effective_pull, '-infinity'::TIMESTAMPTZ),
            COALESCE(CASE WHEN v_has_existing THEN v_existing.last_successful_sync_at ELSE NULL END, '-infinity'::TIMESTAMPTZ)
        ),
        '-infinity'::TIMESTAMPTZ
    );

    v_status := public.compute_station_sync_status(
        v_effective_sync,
        v_effective_push,
        v_effective_pull,
        v_now,
        30,
        180
    );

    INSERT INTO public.station_sync_telemetry (
        station_id,
        machine_id,
        installation_id,
        device_role,
        last_heartbeat_at,
        last_successful_sync_at,
        last_successful_push_at,
        last_successful_pull_at,
        pending_change_count,
        needs_review_count,
        desktop_version,
        sync_status,
        last_error_code,
        last_error_at,
        telemetry_reported_at,
        updated_at
    ) VALUES (
        v_station_id,
        v_machine_id,
        v_installation_id,
        v_device_role,
        v_effective_heartbeat,
        v_effective_sync,
        v_effective_push,
        v_effective_pull,
        GREATEST(0, COALESCE(p_pending_change_count, 0)),
        GREATEST(0, COALESCE(p_needs_review_count, 0)),
        NULLIF(LEFT(BTRIM(COALESCE(p_desktop_version, '')), 40), ''),
        v_status,
        NULLIF(LEFT(BTRIM(COALESCE(p_last_error_code, '')), 80), ''),
        CASE WHEN NULLIF(BTRIM(COALESCE(p_last_error_code, '')), '') IS NULL THEN NULL ELSE COALESCE(p_last_error_at, v_now) END,
        v_now,
        v_now
    )
    ON CONFLICT (station_id, machine_id) DO UPDATE SET
        installation_id = COALESCE(EXCLUDED.installation_id, public.station_sync_telemetry.installation_id),
        device_role = EXCLUDED.device_role,
        last_heartbeat_at = EXCLUDED.last_heartbeat_at,
        last_successful_sync_at = EXCLUDED.last_successful_sync_at,
        last_successful_push_at = EXCLUDED.last_successful_push_at,
        last_successful_pull_at = EXCLUDED.last_successful_pull_at,
        pending_change_count = EXCLUDED.pending_change_count,
        needs_review_count = EXCLUDED.needs_review_count,
        desktop_version = COALESCE(EXCLUDED.desktop_version, public.station_sync_telemetry.desktop_version),
        sync_status = EXCLUDED.sync_status,
        last_error_code = EXCLUDED.last_error_code,
        last_error_at = EXCLUDED.last_error_at,
        telemetry_reported_at = v_now,
        updated_at = v_now
    RETURNING * INTO v_row;

    RETURN v_row;
END;
$$;

REVOKE ALL ON FUNCTION public.upsert_station_sync_telemetry(
    TEXT, TEXT, TEXT, TEXT, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, INT, INT, TEXT, TEXT, TIMESTAMPTZ
) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.upsert_station_sync_telemetry(
    TEXT, TEXT, TEXT, TEXT, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, INT, INT, TEXT, TEXT, TIMESTAMPTZ
) TO service_role;

-- Read RPC evaluating live sync staleness relative to server NOW() for future Portal / admin consumers.
CREATE OR REPLACE FUNCTION public.get_station_sync_telemetry_summary(
    p_station_id TEXT,
    p_delayed_after_minutes INT DEFAULT 30,
    p_stale_after_minutes INT DEFAULT 180
)
RETURNS TABLE (
    station_id TEXT,
    machine_id TEXT,
    installation_id TEXT,
    device_role TEXT,
    last_heartbeat_at TIMESTAMPTZ,
    last_successful_sync_at TIMESTAMPTZ,
    last_successful_push_at TIMESTAMPTZ,
    last_successful_pull_at TIMESTAMPTZ,
    pending_change_count INT,
    needs_review_count INT,
    desktop_version TEXT,
    sync_status TEXT,
    last_error_code TEXT,
    last_error_at TIMESTAMPTZ,
    telemetry_reported_at TIMESTAMPTZ,
    updated_at TIMESTAMPTZ
)
LANGUAGE sql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
    SELECT
        t.station_id,
        t.machine_id,
        t.installation_id,
        t.device_role,
        t.last_heartbeat_at,
        t.last_successful_sync_at,
        t.last_successful_push_at,
        t.last_successful_pull_at,
        t.pending_change_count,
        t.needs_review_count,
        t.desktop_version,
        public.compute_station_sync_status(
            t.last_successful_sync_at,
            t.last_successful_push_at,
            t.last_successful_pull_at,
            NOW(),
            p_delayed_after_minutes,
            p_stale_after_minutes
        ) AS sync_status,
        t.last_error_code,
        t.last_error_at,
        t.telemetry_reported_at,
        t.updated_at
    FROM public.station_sync_telemetry t
    WHERE t.station_id = UPPER(BTRIM(COALESCE(p_station_id, '')))
    ORDER BY t.updated_at DESC;
$$;

REVOKE ALL ON FUNCTION public.get_station_sync_telemetry_summary(TEXT, INT, INT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.get_station_sync_telemetry_summary(TEXT, INT, INT) TO service_role;
