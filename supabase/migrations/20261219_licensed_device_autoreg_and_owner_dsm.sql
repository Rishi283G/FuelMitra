-- Additive migration: Support automatic licensed workstation registration
-- for copied/authorized client databases without requiring Developer login,
-- while preserving unique MachineId, ECDSA keypair binding, and revocation checks.

CREATE OR REPLACE FUNCTION public.register_licensed_station_device(
    p_station_id TEXT,
    p_machine_id TEXT,
    p_machine_name TEXT,
    p_public_key_spki TEXT,
    p_key_thumbprint TEXT,
    p_key_version INT DEFAULT 1,
    p_license_key TEXT DEFAULT NULL,
    p_license_customer TEXT DEFAULT NULL,
    p_license_device_id TEXT DEFAULT NULL
)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
BEGIN
    -- Fail-closed security containment (v1.3.99):
    -- Reject license-only workstation self-enrollment until cryptographic license
    -- verification and station-bound enrollment proofs are deployed.
    -- Existing StationDevices rows remain untouched; use redeem_station_pairing_code
    -- or register_station_device (Developer JWT).
    RETURN jsonb_build_object(
        'success', false,
        'code', 'AUTO_REGISTRATION_DISABLED',
        'error', 'Automatic license-only workstation registration is disabled. Use a Primary pairing code or Developer registration.'
    );
END;
$$;

REVOKE ALL ON FUNCTION public.register_licensed_station_device(TEXT, TEXT, TEXT, TEXT, TEXT, INT, TEXT, TEXT, TEXT) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.register_licensed_station_device(TEXT, TEXT, TEXT, TEXT, TEXT, INT, TEXT, TEXT, TEXT) TO service_role;

-- Ensure Settings supports shift manager names and station branding across multi-PC sync
ALTER TABLE IF EXISTS public."Settings"
    ADD COLUMN IF NOT EXISTS "Shift1Manager" TEXT,
    ADD COLUMN IF NOT EXISTS "Shift2Manager" TEXT,
    ADD COLUMN IF NOT EXISTS "Shift3Manager" TEXT,
    ADD COLUMN IF NOT EXISTS "StationSubtitle" TEXT,
    ADD COLUMN IF NOT EXISTS "StationAddress" TEXT,
    ADD COLUMN IF NOT EXISTS "StationContact" TEXT,
    ADD COLUMN IF NOT EXISTS "OilCompany" TEXT,
    ADD COLUMN IF NOT EXISTS "CustomLogoPath" TEXT;
