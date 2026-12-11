-- ============================================================================
-- PyroSync Issue 6: Primary / Secondary / Tertiary Computer Role Architecture
-- Migration: 20261206_computer_roles_and_security.sql
--
-- IMPORTANT: Do NOT run against live production without explicit authorization.
-- Requires: 20261121_multi_computer_tables.sql applied previously.
-- ============================================================================

-- 1. Normalize legacy/invalid StationDevices."Role" values before adding constraint
UPDATE public."StationDevices"
SET "Role" = CASE
    WHEN UPPER(TRIM("Role")) = 'PRIMARY' THEN 'Primary'
    WHEN UPPER(TRIM("Role")) = 'TERTIARY' THEN 'Tertiary'
    ELSE 'Secondary'
END
WHERE "Role" IS NULL
   OR "Role" NOT IN ('Primary', 'Secondary', 'Tertiary');

-- 2. Resolve any accidental duplicate active Primary rows (keep oldest PairedAt/ctid as Primary)
WITH ranked_primaries AS (
    SELECT
        ctid,
        "station_id",
        ROW_NUMBER() OVER (
            PARTITION BY "station_id"
            ORDER BY "PairedAt" ASC NULLS LAST, "MachineId" ASC
        ) AS rn
    FROM public."StationDevices"
    WHERE "Role" = 'Primary'
      AND "IsAuthorized" = true
)
UPDATE public."StationDevices" d
SET "Role" = 'Secondary',
    updated_at = NOW()
FROM ranked_primaries rp
WHERE d.ctid = rp.ctid
  AND rp.rn > 1;

-- 3. Enforce Role domain constraint & max-1-active-Primary partial unique index per station
ALTER TABLE public."StationDevices"
    DROP CONSTRAINT IF EXISTS chk_station_devices_role;

ALTER TABLE public."StationDevices"
    ADD CONSTRAINT chk_station_devices_role
    CHECK ("Role" IN ('Primary', 'Secondary', 'Tertiary'));

DROP INDEX IF EXISTS ux_station_devices_single_primary;
CREATE UNIQUE INDEX ux_station_devices_single_primary
    ON public."StationDevices" ("station_id")
    WHERE ("Role" = 'Primary' AND "IsAuthorized" = true);

-- 4. Server-authoritative device registration RPC
--    - Never re-authorizes a revoked machine automatically
--    - Never self-promotes to Primary if an authorized Primary already exists
CREATE OR REPLACE FUNCTION public.register_station_device(
    p_station_id text,
    p_machine_id text,
    p_machine_name text,
    p_requested_role text DEFAULT 'Secondary'
)
RETURNS jsonb
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public
AS $$
DECLARE
    v_station_id text := TRIM(COALESCE(p_station_id, ''));
    v_machine_id text := TRIM(COALESCE(p_machine_id, ''));
    v_machine_name text := NULLIF(TRIM(COALESCE(p_machine_name, '')), '');
    v_req_role text := CASE
        WHEN UPPER(TRIM(COALESCE(p_requested_role, ''))) = 'PRIMARY' THEN 'Primary'
        WHEN UPPER(TRIM(COALESCE(p_requested_role, ''))) = 'TERTIARY' THEN 'Tertiary'
        ELSE 'Secondary'
    END;
    v_existing record;
    v_has_primary boolean;
    v_assigned_role text;
BEGIN
    IF v_station_id = '' OR v_machine_id = '' THEN
        RETURN jsonb_build_object('success', false, 'error', 'station_id and machine_id are required.');
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext(UPPER(v_station_id)));

    SELECT *
    INTO v_existing
    FROM public."StationDevices"
    WHERE LOWER("station_id") = LOWER(v_station_id)
      AND "MachineId" = v_machine_id
    LIMIT 1;

    IF FOUND THEN
        -- Revoked device must never self-reauthorize via registration
        IF v_existing."IsAuthorized" = false OR v_existing."RevokedAt" IS NOT NULL THEN
            RETURN jsonb_build_object(
                'success', true,
                'role', v_existing."Role",
                'is_authorized', false,
                'revocation_reason', COALESCE(v_existing."RevocationReason", 'Device access revoked by administrator.')
            );
        END IF;

        UPDATE public."StationDevices"
        SET "MachineName" = COALESCE(v_machine_name, "MachineName"),
            "LastSeen" = NOW(),
            updated_at = NOW()
        WHERE LOWER("station_id") = LOWER(v_station_id)
          AND "MachineId" = v_machine_id;

        RETURN jsonb_build_object(
            'success', true,
            'role', v_existing."Role",
            'is_authorized', true
        );
    END IF;

    SELECT EXISTS (
        SELECT 1
        FROM public."StationDevices"
        WHERE LOWER("station_id") = LOWER(v_station_id)
          AND "Role" = 'Primary'
          AND "IsAuthorized" = true
    ) INTO v_has_primary;

    IF NOT v_has_primary AND v_req_role = 'Primary' THEN
        v_assigned_role := 'Primary';
    ELSIF v_req_role = 'Tertiary' THEN
        v_assigned_role := 'Tertiary';
    ELSE
        v_assigned_role := 'Secondary';
    END IF;

    INSERT INTO public."StationDevices" (
        "station_id",
        "MachineId",
        "MachineName",
        "Role",
        "IsAuthorized",
        "PairedAt",
        "LastSeen",
        updated_at
    )
    VALUES (
        v_station_id,
        v_machine_id,
        COALESCE(v_machine_name, v_machine_id),
        v_assigned_role,
        true,
        NOW(),
        NOW(),
        NOW()
    );

    RETURN jsonb_build_object(
        'success', true,
        'role', v_assigned_role,
        'is_authorized', true
    );
END;
$$;

-- 5. Server-authoritative role transfer/assignment RPC
--    - Enforces at most 1 active Primary (atomically demotes existing Primary -> Secondary)
--    - Prevents stranding a station without a Primary computer
--    - Rejects calls from revoked or Tertiary computers
CREATE OR REPLACE FUNCTION public.update_station_device_role(
    p_station_id text,
    p_actor_machine_id text,
    p_target_machine_id text,
    p_new_role text
)
RETURNS jsonb
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public
AS $$
DECLARE
    v_station_id text := TRIM(COALESCE(p_station_id, ''));
    v_actor_id text := TRIM(COALESCE(p_actor_machine_id, ''));
    v_target_id text := TRIM(COALESCE(p_target_machine_id, ''));
    v_new_role text := CASE
        WHEN UPPER(TRIM(COALESCE(p_new_role, ''))) = 'PRIMARY' THEN 'Primary'
        WHEN UPPER(TRIM(COALESCE(p_new_role, ''))) = 'SECONDARY' THEN 'Secondary'
        WHEN UPPER(TRIM(COALESCE(p_new_role, ''))) = 'TERTIARY' THEN 'Tertiary'
        ELSE ''
    END;
    v_actor record;
    v_target record;
BEGIN
    IF v_station_id = '' OR v_target_id = '' OR v_new_role = '' THEN
        RETURN jsonb_build_object('success', false, 'error', 'Valid station_id, target machine_id, and role (Primary/Secondary/Tertiary) are required.');
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext(UPPER(v_station_id)));

    IF v_actor_id <> '' THEN
        SELECT *
        INTO v_actor
        FROM public."StationDevices"
        WHERE LOWER("station_id") = LOWER(v_station_id)
          AND "MachineId" = v_actor_id
        LIMIT 1;

        IF FOUND AND (v_actor."IsAuthorized" = false OR v_actor."Role" = 'Tertiary') THEN
            RETURN jsonb_build_object('success', false, 'error', 'This computer is not authorized to change computer roles.');
        END IF;
    END IF;

    SELECT *
    INTO v_target
    FROM public."StationDevices"
    WHERE LOWER("station_id") = LOWER(v_station_id)
      AND "MachineId" = v_target_id
    LIMIT 1;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'error', 'Target computer was not found for this station.');
    END IF;

    IF v_target."Role" = 'Primary' AND v_new_role <> 'Primary' THEN
        RETURN jsonb_build_object(
            'success', false,
            'error', 'Cannot demote the active Primary computer directly. Promote another authorized computer to Primary instead.'
        );
    END IF;

    IF v_new_role = 'Primary' THEN
        IF v_target."IsAuthorized" = false THEN
            RETURN jsonb_build_object('success', false, 'error', 'Cannot promote a revoked computer to Primary. Re-authorize it first.');
        END IF;

        -- Atomically demote any other active Primary on this station before promoting target
        UPDATE public."StationDevices"
        SET "Role" = 'Secondary',
            updated_at = NOW()
        WHERE LOWER("station_id") = LOWER(v_station_id)
          AND "MachineId" <> v_target_id
          AND "Role" = 'Primary';
    END IF;

    UPDATE public."StationDevices"
    SET "Role" = v_new_role,
        updated_at = NOW()
    WHERE LOWER("station_id") = LOWER(v_station_id)
      AND "MachineId" = v_target_id;

    RETURN jsonb_build_object(
        'success', true,
        'machine_id', v_target_id,
        'role', v_new_role
    );
END;
$$;

-- 6. Server-authoritative device revocation / re-authorization RPC
CREATE OR REPLACE FUNCTION public.set_station_device_authorization(
    p_station_id text,
    p_actor_machine_id text,
    p_target_machine_id text,
    p_is_authorized boolean,
    p_reason text DEFAULT NULL
)
RETURNS jsonb
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public
AS $$
DECLARE
    v_station_id text := TRIM(COALESCE(p_station_id, ''));
    v_actor_id text := TRIM(COALESCE(p_actor_machine_id, ''));
    v_target_id text := TRIM(COALESCE(p_target_machine_id, ''));
    v_actor record;
    v_target record;
BEGIN
    IF v_station_id = '' OR v_target_id = '' THEN
        RETURN jsonb_build_object('success', false, 'error', 'station_id and target machine_id are required.');
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext(UPPER(v_station_id)));

    IF v_actor_id <> '' THEN
        SELECT *
        INTO v_actor
        FROM public."StationDevices"
        WHERE LOWER("station_id") = LOWER(v_station_id)
          AND "MachineId" = v_actor_id
        LIMIT 1;

        IF FOUND AND (v_actor."IsAuthorized" = false OR v_actor."Role" = 'Tertiary') THEN
            RETURN jsonb_build_object('success', false, 'error', 'This computer is not authorized to revoke or restore devices.');
        END IF;
    END IF;

    SELECT *
    INTO v_target
    FROM public."StationDevices"
    WHERE LOWER("station_id") = LOWER(v_station_id)
      AND "MachineId" = v_target_id
    LIMIT 1;

    IF NOT FOUND THEN
        RETURN jsonb_build_object('success', false, 'error', 'Target computer was not found.');
    END IF;

    IF NOT p_is_authorized THEN
        IF v_target."Role" = 'Primary' THEN
            RETURN jsonb_build_object('success', false, 'error', 'Cannot revoke the station Primary computer. Transfer Primary role to another workstation first.');
        END IF;

        IF v_actor_id <> '' AND v_actor_id = v_target_id THEN
            RETURN jsonb_build_object('success', false, 'error', 'Cannot revoke authorization for the current computer.');
        END IF;
    END IF;

    UPDATE public."StationDevices"
    SET "IsAuthorized" = p_is_authorized,
        "RevocationReason" = CASE WHEN p_is_authorized THEN NULL ELSE COALESCE(NULLIF(TRIM(p_reason), ''), 'Revoked by administrator') END,
        "RevokedAt" = CASE WHEN p_is_authorized THEN NULL ELSE NOW() END,
        updated_at = NOW()
    WHERE LOWER("station_id") = LOWER(v_station_id)
      AND "MachineId" = v_target_id;

    RETURN jsonb_build_object(
        'success', true,
        'machine_id', v_target_id,
        'is_authorized', p_is_authorized
    );
END;
$$;
