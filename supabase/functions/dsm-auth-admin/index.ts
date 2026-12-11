// Supabase Edge Function: dsm-auth-admin
// Server-side DSM Supabase Auth administration endpoint.
// Security:
//   1. Registered workstations enforce ECDSA P-256 device PoP + atomic nonce (Tertiary/Revoked denied).
//      Unenrolled single-computer workstations without Developer Cloud Auth still require verified station operator credentials.
//   2. Independent actor authorization (rate-limited):
//        - Verified Supabase Auth JWT with app_metadata.role === "DEVELOPER", OR
//        - Verified StationOperatorSessions token bound to (station_id, machine_id), OR
//        - Verified station Admin/Manager/Owner PIN checked server-side against StationOperators / synced public."Users".
//   3. Station-scoped DSM target ownership validation and PWA-compatible scoped email formatting.
// Preserves exact password characters without trimming and never logs secrets.

import { serve } from "https://deno.land/std@0.224.0/http/server.ts";
import bcrypt from "npm:bcryptjs@2.4.3";
import {
  corsHeaders,
  isAnonJwt,
  jsonResponse,
  loadEnvConfig,
  normalizeStationId,
  normalizeUsername,
  serviceRestFetch,
  serviceRpc,
  sha256HexBytes,
  validateApiKeyHeaderWithFallback,
  verifyDeveloperJwt,
  verifyOperatorPinPhc,
  verifyOperatorSessionToken,
  type EnvConfig,
  type VerifiedDevice,
  type VerifiedOperator,
} from "../_shared/security.ts";

const UUID_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const ALLOWED_WORKSTATION_ROLES = new Set(["Primary", "Secondary"]);
const ALLOWED_DSM_ADMIN_ACTOR_ROLES = new Set<"Developer" | "Manager" | "Owner">(["Developer", "Manager", "Owner"]);

function normalizeStationSlug(stationId: string): string {
  return stationId.toLowerCase().replace(/[^a-z0-9]/g, "");
}

function normalizeDigits(mobile: string): string {
  return (mobile ?? "").replace(/\D/g, "");
}

function decodeBase64(b64: string): Uint8Array {
  const clean = b64.trim();
  const bin = atob(clean);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) {
    out[i] = bin.charCodeAt(i);
  }
  return out;
}

/**
 * Computes the Supabase Auth email matching src/dsm-pwa/src/contexts/AuthContext.tsx getScopedAuthEmail().
 */
function resolveScopedAuthEmail(
  stationId: string,
  personalEmail: string,
  mobileNumber: string,
  employeeCode: string,
): string {
  const cleanStation = (stationId || "default").trim().toLowerCase().replace(/\s+/g, "_");
  const trimmed = (personalEmail || "").trim().toLowerCase();
  if (trimmed) {
    if (trimmed.startsWith(`${cleanStation}.`) || trimmed.startsWith(`${cleanStation}_`)) {
      return trimmed;
    }
    const atIdx = trimmed.indexOf("@");
    if (atIdx > 0) {
      const localPart = trimmed.slice(0, atIdx);
      const domain = trimmed.slice(atIdx + 1);
      if (domain) {
        return `${cleanStation}.${localPart}@${domain}`;
      }
    }
    return `${cleanStation}.${trimmed}@fuelpro.local`;
  }

  const mobileDigits = normalizeDigits(mobileNumber);
  if (mobileDigits) {
    return `${cleanStation}.${mobileDigits}@fuelpro.local`;
  }

  const empSlug = (employeeCode || "dsm").trim().toLowerCase().replace(/[^a-z0-9._-]/g, "");
  return `${cleanStation}.${empSlug || "dsm"}@fuelpro.local`;
}

async function resolveDeviceContext(
  req: Request,
  env: EnvConfig,
  functionPath: string,
): Promise<
  | { ok: true; body: Record<string, unknown>; device: VerifiedDevice }
  | { ok: false; response: Response }
> {
  let rawBodyBytes: Uint8Array;
  let rawBody: string;
  try {
    rawBodyBytes = new Uint8Array(await req.arrayBuffer());
    rawBody = new TextDecoder("utf-8", { fatal: true }).decode(rawBodyBytes);
  } catch {
    return { ok: false, response: jsonResponse(400, { success: false, code: "INVALID_BODY", error: "Invalid UTF-8 request body." }) };
  }

  let body: Record<string, unknown>;
  try {
    const parsed = JSON.parse(rawBody);
    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
      throw new Error("Body must be JSON object");
    }
    body = parsed as Record<string, unknown>;
  } catch {
    return { ok: false, response: jsonResponse(400, { success: false, code: "INVALID_JSON", error: "Invalid JSON request body." }) };
  }

  const action = typeof body.action === "string" ? body.action.trim() : "";
  if (!action) {
    return { ok: false, response: jsonResponse(400, { success: false, code: "MISSING_ACTION", error: "Request action is required." }) };
  }

  const headerStation = normalizeStationId(req.headers.get("x-pyrosync-station-id") ?? "");
  const bodyStation = typeof body.station_id === "string" ? normalizeStationId(body.station_id) : "";
  if (headerStation && bodyStation && headerStation !== bodyStation) {
    return { ok: false, response: jsonResponse(403, { success: false, code: "STATION_HEADER_MISMATCH", error: "Signed station header does not match payload station_id." }) };
  }
  const stationId = headerStation || bodyStation;

  const headerMachine = (req.headers.get("x-pyrosync-machine-id") ?? "").trim();
  const bodyMachine = typeof body.machine_id === "string" ? body.machine_id.trim() : "";
  if (headerMachine && bodyMachine && headerMachine !== bodyMachine) {
    return { ok: false, response: jsonResponse(403, { success: false, code: "MACHINE_HEADER_MISMATCH", error: "Signed machine header does not match payload machine_id." }) };
  }
  const machineId = headerMachine || bodyMachine;

  if (!stationId || !machineId) {
    return {
      ok: false,
      response: jsonResponse(400, {
        success: false,
        code: "STATION_AND_MACHINE_REQUIRED",
        error: "Station ID and Machine ID are required.",
      }),
    };
  }

  const devResp = await serviceRestFetch(
    env,
    `StationDevices?station_id=eq.${encodeURIComponent(stationId)}&MachineId=eq.${encodeURIComponent(machineId)}&select=station_id,MachineId,MachineName,Role,IsAuthorized,RevokedAt,RevocationReason,PublicKeySpki,KeyVersion&limit=1`,
    { method: "GET" },
  );
  if (!devResp.ok) {
    return { ok: false, response: jsonResponse(500, { success: false, code: "DEVICE_LOOKUP_FAILED", error: "Unable to verify workstation registration." }) };
  }

  const rows = (await devResp.json()) as Array<Record<string, unknown>>;
  if (!Array.isArray(rows) || rows.length === 0) {
    // Unenrolled station/workstation without Developer Cloud Auth: allow proceeding only after strict operator/developer verification.
    return {
      ok: true,
      body,
      device: {
        stationId,
        machineId,
        machineName: machineId,
        role: "Primary",
        keyVersion: 0,
      },
    };
  }

  const dev = rows[0];
  const isAuthorized = dev.IsAuthorized === true && !dev.RevokedAt;
  if (!isAuthorized) {
    return {
      ok: false,
      response: jsonResponse(403, {
        success: false,
        code: "DEVICE_REVOKED",
        error: typeof dev.RevocationReason === "string" && dev.RevocationReason.trim()
          ? dev.RevocationReason.trim()
          : "Workstation access was revoked by a station administrator.",
      }),
    };
  }

  const roleRaw = typeof dev.Role === "string" ? dev.Role.trim() : "";
  const canonicalRole: "Primary" | "Secondary" | "Tertiary" =
    roleRaw === "Primary" ? "Primary" : roleRaw === "Tertiary" ? "Tertiary" : roleRaw === "Secondary" ? "Secondary" : "Tertiary";

  if (!ALLOWED_WORKSTATION_ROLES.has(canonicalRole)) {
    const code = canonicalRole === "Tertiary" ? "TERTIARY_READ_ONLY" : "DEVICE_ROLE_FORBIDDEN";
    const errMsg = canonicalRole === "Tertiary"
      ? "Tertiary workstations are Read-Only and cannot perform this operation."
      : `Workstation role '${canonicalRole}' is not permitted for this operation.`;
    return { ok: false, response: jsonResponse(403, { success: false, code, error: errMsg }) };
  }

  const pubKeySpkiB64 = typeof dev.PublicKeySpki === "string" ? dev.PublicKeySpki.trim() : "";
  const registeredKeyVersion = typeof dev.KeyVersion === "number" ? dev.KeyVersion : 1;

  if (pubKeySpkiB64) {
    const keyVerHeader = (req.headers.get("x-pyrosync-key-version") ?? "").trim();
    const tsHeader = (req.headers.get("x-pyrosync-timestamp") ?? "").trim();
    const nonceHeader = (req.headers.get("x-pyrosync-nonce") ?? "").trim();
    const sigHeader = (req.headers.get("x-pyrosync-signature") ?? "").trim();

    if (!headerStation || !headerMachine || !keyVerHeader || !tsHeader || !nonceHeader || !sigHeader) {
      return {
        ok: false,
        response: jsonResponse(401, {
          success: false,
          code: "DEVICE_AUTH_HEADERS_REQUIRED",
          error: "Workstation cryptographic authentication headers are required.",
        }),
      };
    }

    if (!/^\d{10,13}$/.test(tsHeader)) {
      return { ok: false, response: jsonResponse(401, { success: false, code: "INVALID_TIMESTAMP", error: "Malformed request timestamp." }) };
    }
    const reqTsSeconds = Number(tsHeader);
    const nowSeconds = Math.floor(Date.now() / 1000);
    if (!Number.isFinite(reqTsSeconds) || Math.abs(nowSeconds - reqTsSeconds) > 120) {
      return { ok: false, response: jsonResponse(401, { success: false, code: "TIMESTAMP_EXPIRED", error: "Request timestamp is outside permitted clock skew window." }) };
    }

    if (nonceHeader.length < 16 || nonceHeader.length > 128) {
      return { ok: false, response: jsonResponse(401, { success: false, code: "INVALID_NONCE", error: "Request nonce format is invalid." }) };
    }

    if (!/^\d+$/.test(keyVerHeader) || Number(keyVerHeader) !== registeredKeyVersion) {
      return { ok: false, response: jsonResponse(401, { success: false, code: "DEVICE_KEY_VERSION_MISMATCH", error: "Workstation signing key version is stale or mismatched." }) };
    }

    const bodyHashHex = await sha256HexBytes(rawBodyBytes);
    const canonicalMessage =
      `POST\n${functionPath}\n${action}\n${stationId}\n${machineId}\n${registeredKeyVersion}\n${tsHeader}\n${nonceHeader}\n${bodyHashHex}`;

    let sigValid = false;
    try {
      const cryptoKey = await crypto.subtle.importKey(
        "spki",
        decodeBase64(pubKeySpkiB64),
        { name: "ECDSA", namedCurve: "P-256" },
        false,
        ["verify"],
      );
      sigValid = await crypto.subtle.verify(
        { name: "ECDSA", hash: "SHA-256" },
        cryptoKey,
        decodeBase64(sigHeader),
        new TextEncoder().encode(canonicalMessage),
      );
    } catch {
      sigValid = false;
    }

    if (!sigValid) {
      return { ok: false, response: jsonResponse(401, { success: false, code: "DEVICE_SIGNATURE_INVALID", error: "Invalid workstation cryptographic signature." }) };
    }

    const nonceRpc = await serviceRpc<{ success?: boolean; code?: string }>(env, "consume_security_request_nonce", {
      p_station_id: stationId,
      p_machine_id: machineId,
      p_nonce: nonceHeader,
      p_action: action,
      p_ttl_seconds: 300,
    });

    if (!nonceRpc.ok || !nonceRpc.data?.success) {
      return {
        ok: false,
        response: jsonResponse(401, {
          success: false,
          code: nonceRpc.data?.code ?? "NONCE_REUSED",
          error: "Request replay detected or nonce rejected.",
        }),
      };
    }
  }

  return {
    ok: true,
    body,
    device: {
      stationId,
      machineId,
      machineName: typeof dev.MachineName === "string" ? dev.MachineName : machineId,
      role: canonicalRole,
      keyVersion: registeredKeyVersion,
    },
  };
}

async function authenticateDsmAdminActor(
  req: Request,
  bearerToken: string,
  apiKeyHeader: string,
  env: EnvConfig,
  device: VerifiedDevice,
  body: Record<string, unknown>,
): Promise<{ ok: true; actor: VerifiedOperator } | { ok: false; response: Response }> {
  // 1. Real user JWT (Developer Cloud Auth)
  const isAnonBearer =
    !bearerToken ||
    bearerToken === apiKeyHeader ||
    (env.expectedAnonKey !== "" && bearerToken === env.expectedAnonKey) ||
    isAnonJwt(bearerToken);

  if (!isAnonBearer) {
    const devAuth = await verifyDeveloperJwt(bearerToken, env);
    if (!devAuth.ok) return devAuth;
    if (!ALLOWED_DSM_ADMIN_ACTOR_ROLES.has(devAuth.actor.role)) {
      return { ok: false, response: jsonResponse(403, { success: false, code: "FORBIDDEN_ROLE", error: "Operation not allowed for this role." }) };
    }
    return devAuth;
  }

  // 2. Server-issued StationOperatorSessions token if supplied
  const operatorTokenHeader = (req.headers.get("x-pyrosync-operator-token") ?? "").trim();
  if (operatorTokenHeader) {
    return await verifyOperatorSessionToken(req, env, device.stationId, device.machineId);
  }

  // 3. Server-verified station operator PIN (checks StationOperators first, then synced public."Users")
  const rawUsername = String(body.actor_username ?? "").trim();
  const rawPin = typeof body.operator_pin === "string" ? body.operator_pin : "";
  const usernameNorm = normalizeUsername(rawUsername);

  if (!usernameNorm || !rawPin) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "OPERATOR_SESSION_REQUIRED",
        error: "Operator authentication session is required. Sign in or unlock with Admin / Manager / Owner PIN.",
      }),
    };
  }

  const rateRes = await serviceRpc<{ allowed?: boolean; retry_after_seconds?: number }>(env, "check_operator_auth_rate_limit", {
    p_station_id: device.stationId,
    p_machine_id: device.machineId,
    p_username_norm: usernameNorm,
  });

  if (!rateRes.ok || !rateRes.data?.allowed) {
    return {
      ok: false,
      response: jsonResponse(429, {
        success: false,
        code: "RATE_LIMITED",
        retry_after_seconds: rateRes.data?.retry_after_seconds ?? 60,
        error: "Too many failed authentication attempts. Please wait before trying again.",
      }),
    };
  }

  // 3a. Check StationOperators table if enrolled
  const opResp = await serviceRestFetch(
    env,
    `StationOperators?station_id=eq.${encodeURIComponent(device.stationId)}&username_norm=eq.${encodeURIComponent(usernameNorm)}&select=display_username,role,pin_verifier,is_active,locked_until&limit=1`,
    { method: "GET" },
  );
  const opRows = opResp.ok ? ((await opResp.json()) as Array<Record<string, unknown>>) : [];
  if (Array.isArray(opRows) && opRows.length > 0) {
    const op = opRows[0];
    const lockedUntil = typeof op.locked_until === "string" ? Date.parse(op.locked_until) : 0;
    const valid =
      op.is_active === true &&
      (!lockedUntil || lockedUntil <= Date.now()) &&
      (await verifyOperatorPinPhc(rawPin, String(op.pin_verifier ?? ""), env));

    if (valid) {
      await serviceRpc(env, "record_operator_auth_attempt", {
        p_station_id: device.stationId,
        p_machine_id: device.machineId,
        p_username_attempted: String(op.display_username ?? rawUsername),
        p_action: `dsm_auth:${String(body.action ?? "")}`,
        p_success: true,
        p_outcome: "SUCCESS",
        p_detail: "StationOperators PIN verified",
      });
      return {
        ok: true,
        actor: {
          actorType: "OPERATOR",
          username: String(op.display_username ?? rawUsername),
          role: op.role === "Owner" ? "Owner" : "Manager",
        },
      };
    }
  } else {
    // 3b. Verify against synced public."Users" (Admin / Manager / Owner only, active only, never Developer)
    const usersResp = await serviceRestFetch(
      env,
      `Users?station_id=eq.${encodeURIComponent(device.stationId)}&IsActive=eq.true&select=Username,Role,PinHash,IsActive`,
      { method: "GET" },
    );
    if (usersResp.ok) {
      const userRows = (await usersResp.json()) as Array<Record<string, unknown>>;
      const matchedUser = (Array.isArray(userRows) ? userRows : []).find((u) => {
        const uName = normalizeUsername(String(u.Username ?? ""));
        const uRole = String(u.Role ?? "").trim();
        return (
          uName === usernameNorm &&
          (uRole === "Admin" || uRole === "Manager" || uRole === "Owner")
        );
      });

      if (matchedUser && typeof matchedUser.PinHash === "string" && matchedUser.PinHash.startsWith("$2")) {
        const pinOk = bcrypt.compareSync(rawPin, matchedUser.PinHash);
        if (pinOk) {
          await serviceRpc(env, "record_operator_auth_attempt", {
            p_station_id: device.stationId,
            p_machine_id: device.machineId,
            p_username_attempted: String(matchedUser.Username ?? rawUsername),
            p_action: `dsm_auth:${String(body.action ?? "")}`,
            p_success: true,
            p_outcome: "SUCCESS",
            p_detail: "Synced Users PIN verified",
          });
          return {
            ok: true,
            actor: {
              actorType: "OPERATOR",
              username: String(matchedUser.Username ?? rawUsername),
              role: String(matchedUser.Role) === "Owner" ? "Owner" : "Manager",
            },
          };
        }
      }
    }
  }

  await serviceRpc(env, "record_operator_auth_attempt", {
    p_station_id: device.stationId,
    p_machine_id: device.machineId,
    p_username_attempted: rawUsername || "<empty>",
    p_action: `dsm_auth:${String(body.action ?? "")}`,
    p_success: false,
    p_outcome: "INVALID_CREDENTIALS",
    p_detail: null,
  });

  return {
    ok: false,
    response: jsonResponse(401, {
      success: false,
      code: "INVALID_OPERATOR_CREDENTIALS",
      error: "Invalid operator credentials.",
    }),
  };
}

async function verifyStationDsmTarget(
  supabaseUrl: string,
  serviceRoleKey: string,
  stationId: string,
  authUserId: string,
): Promise<{ ok: true; user: Record<string, unknown> } | { ok: false; status: number; code: string; error: string }> {
  if (!UUID_REGEX.test(authUserId)) {
    return { ok: false, status: 400, code: "INVALID_AUTH_USER_ID", error: "Invalid DSM Auth user ID format." };
  }

  const getRes = await fetch(`${supabaseUrl}/auth/v1/admin/users/${encodeURIComponent(authUserId)}`, {
    method: "GET",
    headers: {
      apikey: serviceRoleKey,
      Authorization: `Bearer ${serviceRoleKey}`,
    },
  });

  if (getRes.status === 404) {
    return { ok: false, status: 404, code: "DSM_USER_NOT_FOUND", error: "Target DSM authentication account does not exist." };
  }

  if (!getRes.ok) {
    const errBody = await getRes.text();
    console.error("Failed to fetch GoTrue user during ownership verification", {
      status: getRes.status,
      stationId,
      body: errBody.slice(0, 200),
    });
    return { ok: false, status: 502, code: "AUTH_LOOKUP_FAILED", error: "Unable to verify target DSM account in cloud authentication service." };
  }

  const targetUser = (await getRes.json()) as Record<string, unknown>;
  const appMeta = (targetUser.app_metadata ?? {}) as Record<string, unknown>;
  const userMeta = (targetUser.user_metadata ?? {}) as Record<string, unknown>;

  const targetStation = normalizeStationId(
    typeof appMeta.station_id === "string"
      ? appMeta.station_id
      : typeof userMeta.station_id === "string"
      ? userMeta.station_id
      : "",
  );
  const targetRole = String(appMeta.role ?? userMeta.role ?? "").trim().toUpperCase();
  const targetEmail = String(targetUser.email ?? "").trim().toLowerCase();

  if (!targetStation) {
    return {
      ok: false,
      status: 403,
      code: "TARGET_STATION_UNSET",
      error: "Target authentication account has no station_id binding and cannot be modified from station tools.",
    };
  }

  if (targetStation !== normalizeStationId(stationId)) {
    return {
      ok: false,
      status: 403,
      code: "CROSS_STATION_DENIED",
      error: "Cross-station access denied: target DSM account belongs to another station.",
    };
  }

  const expectedPrefix = `dsm_${normalizeStationSlug(stationId)}_`;
  if (targetRole !== "DSM" && !targetEmail.startsWith(expectedPrefix)) {
    return {
      ok: false,
      status: 403,
      code: "TARGET_NOT_DSM",
      error: "Target authentication account is not a station DSM mobile account.",
    };
  }

  return { ok: true, user: targetUser };
}

async function findVerifiedOrphanDsmAccount(
  supabaseUrl: string,
  serviceRoleKey: string,
  stationId: string,
  mobileDigits: string,
  expectedAuthEmail: string,
  employeeCode: string,
  fullName: string,
): Promise<
  | { status: "matched"; user: Record<string, unknown> }
  | { status: "conflict"; reason: string }
  | { status: "not_found" }
  | { status: "error" }
> {
  const normStation = normalizeStationId(stationId);
  const reqEmp = employeeCode.trim().toUpperCase();
  const reqName = fullName.trim().toUpperCase();
  const matches: Array<Record<string, unknown>> = [];
  let sawIdentityConflict = false;

  const perPage = 100;
  for (let page = 1; page <= 25; page++) {
    const listRes = await fetch(
      `${supabaseUrl}/auth/v1/admin/users?page=${page}&per_page=${perPage}`,
      {
        method: "GET",
        headers: {
          apikey: serviceRoleKey,
          Authorization: `Bearer ${serviceRoleKey}`,
        },
      },
    );
    if (!listRes.ok) {
      console.error("Failed to list GoTrue admin users during recovery", { status: listRes.status, stationId });
      return { status: "error" };
    }

    const listJson = (await listRes.json()) as { users?: Array<Record<string, unknown>> } | Array<Record<string, unknown>>;
    const users = Array.isArray(listJson)
      ? listJson
      : Array.isArray(listJson?.users)
      ? listJson.users
      : [];

    for (const candidate of users) {
      const candidateEmail = String(candidate.email ?? "").trim().toLowerCase();
      if (candidateEmail !== expectedAuthEmail.toLowerCase()) continue;

      const appMeta = (candidate.app_metadata ?? {}) as Record<string, unknown>;
      const userMeta = (candidate.user_metadata ?? {}) as Record<string, unknown>;
      const candStation = normalizeStationId(String(appMeta.station_id ?? userMeta.station_id ?? ""));
      const candRole = String(appMeta.role ?? userMeta.role ?? "").trim().toUpperCase();
      const candMobileDigits = normalizeDigits(String(userMeta.mobile_number ?? ""));
      const mobileMismatch = Boolean(mobileDigits && candMobileDigits && candMobileDigits !== mobileDigits);

      if (!candStation || candStation !== normStation || candRole !== "DSM" || mobileMismatch) {
        sawIdentityConflict = true;
        continue;
      }

      const candEmp = String(userMeta.employee_code ?? "").trim().toUpperCase();
      const candName = String(userMeta.full_name ?? "").trim().toUpperCase();
      if ((reqEmp && candEmp && reqEmp !== candEmp) || (reqName && candName && reqName !== candName)) {
        sawIdentityConflict = true;
        continue;
      }

      const empMatches = Boolean(reqEmp && candEmp && reqEmp === candEmp);
      const nameMatches = Boolean(reqName && candName && reqName === candName);
      if (!empMatches && !nameMatches) {
        sawIdentityConflict = true;
        continue;
      }

      matches.push(candidate);
    }

    if (users.length < perPage) break;
  }

  if (matches.length === 1 && !sawIdentityConflict) {
    return { status: "matched", user: matches[0] };
  }
  if (matches.length > 1 || sawIdentityConflict) {
    return { status: "conflict", reason: "Existing cloud account could not be unambiguously matched to this DSM profile." };
  }
  return { status: "not_found" };
}

serve(async (req: Request): Promise<Response> => {
  if (req.method === "OPTIONS") {
    return new Response("ok", { headers: corsHeaders });
  }

  if (req.method !== "POST") {
    return jsonResponse(405, { success: false, code: "METHOD_NOT_ALLOWED", error: "Only POST requests are allowed." });
  }

  const env = loadEnvConfig();
  if (!env) {
    console.error("dsm-auth-admin configuration error: missing SUPABASE_URL or SUPABASE_SERVICE_ROLE_KEY");
    return jsonResponse(500, {
      success: false,
      code: "SERVER_MISCONFIGURED",
      error: "Server authentication administration environment is not configured.",
    });
  }

  const keyCheck = await validateApiKeyHeaderWithFallback(req, env);
  if (!keyCheck.ok) return keyCheck.response;

  const deviceCheck = await resolveDeviceContext(req, env, "/functions/v1/dsm-auth-admin");
  if (!deviceCheck.ok) return deviceCheck.response;

  const { body, device } = deviceCheck;
  const actorCheck = await authenticateDsmAdminActor(
    req,
    keyCheck.bearerToken,
    keyCheck.apiKeyHeader,
    env,
    device,
    body,
  );
  if (!actorCheck.ok) {
    return actorCheck.response;
  }

  const action = String(body.action ?? "").trim();
  const stationId = device.stationId;
  const machineId = device.machineId;
  const actor = actorCheck.actor;

  const adminHeaders = {
    apikey: env.serviceRoleKey,
    Authorization: `Bearer ${env.serviceRoleKey}`,
    "Content-Type": "application/json",
  };

  if (action === "create") {
    const mobileNumber = String(body.mobile_number ?? "").trim();
    const personalEmail = String(body.personal_email ?? "").trim();
    const fullName = String(body.full_name ?? "").trim();
    const employeeCode = String(body.employee_code ?? "").trim();
    const rawPassword = typeof body.password === "string" ? body.password : "";

    const mobileDigits = normalizeDigits(mobileNumber);
    if (mobileNumber && mobileDigits.length < 10) {
      return jsonResponse(400, { success: false, code: "INVALID_MOBILE", error: "A valid mobile number (min 10 digits) is required." });
    }
    if (!personalEmail && mobileDigits.length < 10) {
      return jsonResponse(400, { success: false, code: "LOGIN_IDENTIFIER_REQUIRED", error: "Email or Mobile Number (min 10 digits) is required to provision a PWA account." });
    }
    if (!rawPassword || rawPassword.length < 6) {
      return jsonResponse(400, { success: false, code: "WEAK_PASSWORD", error: "Password must be at least 6 characters." });
    }

    const authEmail = resolveScopedAuthEmail(stationId, personalEmail, mobileNumber, employeeCode);

    const createPayload = {
      email: authEmail,
      password: rawPassword,
      email_confirm: true,
      user_metadata: {
        full_name: fullName,
        employee_code: employeeCode,
        station_id: stationId,
        mobile_number: mobileNumber,
        personal_email: personalEmail,
        role: "DSM",
      },
      app_metadata: {
        station_id: stationId,
        role: "DSM",
      },
    };

    const createRes = await fetch(`${env.supabaseUrl}/auth/v1/admin/users`, {
      method: "POST",
      headers: adminHeaders,
      body: JSON.stringify(createPayload),
    });

    const respText = await createRes.text();
    if (!createRes.ok) {
      const isDuplicateConflict = respText.toLowerCase().includes("already") || createRes.status === 422;
      if (isDuplicateConflict) {
        const lookup = await findVerifiedOrphanDsmAccount(
          env.supabaseUrl,
          env.serviceRoleKey,
          stationId,
          mobileDigits,
          authEmail,
          employeeCode,
          fullName,
        );

        if (lookup.status === "matched") {
          const matchedId = String(lookup.user.id ?? "").trim();
          const targetCheck = await verifyStationDsmTarget(env.supabaseUrl, env.serviceRoleKey, stationId, matchedId);
          if (!targetCheck.ok) {
            return jsonResponse(409, {
              success: false,
              code: "GOTRUE_IDENTITY_CONFLICT",
              error: "Existing cloud account ownership verification failed.",
            });
          }

          const existingMeta = (targetCheck.user.user_metadata ?? {}) as Record<string, unknown>;
          const existingAppMeta = (targetCheck.user.app_metadata ?? {}) as Record<string, unknown>;
          const syncRes = await fetch(`${env.supabaseUrl}/auth/v1/admin/users/${encodeURIComponent(matchedId)}`, {
            method: "PUT",
            headers: adminHeaders,
            body: JSON.stringify({
              password: rawPassword,
              email_confirm: true,
              user_metadata: {
                ...existingMeta,
                full_name: fullName,
                employee_code: employeeCode,
                station_id: stationId,
                mobile_number: mobileNumber,
                personal_email: personalEmail,
                role: "DSM",
              },
              app_metadata: {
                ...existingAppMeta,
                station_id: stationId,
                role: "DSM",
              },
            }),
          });

          if (!syncRes.ok) {
            return jsonResponse(502, {
              success: false,
              code: "GOTRUE_RECOVERY_UPDATE_FAILED",
              error: "Found matching cloud DSM account but failed to synchronize credentials.",
            });
          }

          await serviceRpc(env, "record_operator_auth_attempt", {
            p_station_id: stationId,
            p_machine_id: machineId,
            p_username_attempted: actor.username,
            p_action: "dsm_auth:recover_existing",
            p_success: true,
            p_outcome: "SUCCESS",
            p_detail: `Recovered=${matchedId}`,
          });

          console.info("Recovered and linked verified DSM auth user", {
            authUserId: matchedId,
            stationId,
            machineId,
            deviceRole: device.role,
            actorRole: actor.role,
            actorUsername: actor.username,
          });
          return jsonResponse(200, { success: true, authUserId: matchedId, recoveredExisting: true });
        }

        if (lookup.status === "conflict") {
          await serviceRpc(env, "record_operator_auth_attempt", {
            p_station_id: stationId,
            p_machine_id: machineId,
            p_username_attempted: actor.username,
            p_action: "dsm_auth:recover_existing",
            p_success: false,
            p_outcome: "CONFLICT",
            p_detail: "Identity verification failed",
          });
          return jsonResponse(409, {
            success: false,
            code: "GOTRUE_IDENTITY_CONFLICT",
            error: "A cloud account with this mobile number already exists for this station and belongs to a different or unverified DSM profile.",
          });
        }

        if (lookup.status === "error") {
          return jsonResponse(502, {
            success: false,
            code: "AUTH_LOOKUP_FAILED",
            error: "Unable to verify existing cloud authentication account during recovery.",
          });
        }

        console.error("GoTrue create user conflict without verified recoverable profile", { status: createRes.status, stationId, machineId, actorRole: actor.role });
        return jsonResponse(409, {
          success: false,
          code: "GOTRUE_CREATE_FAILED",
          error: "A cloud account with this mobile number already exists for this station.",
        });
      }

      console.error("GoTrue create user failed", { status: createRes.status, stationId, machineId, actorRole: actor.role });
      return jsonResponse(502, {
        success: false,
        code: "GOTRUE_CREATE_FAILED",
        error: "Failed to provision DSM cloud authentication account.",
      });
    }

    const created = JSON.parse(respText) as Record<string, unknown>;
    const createdId = String(created.id ?? "");
    console.info("Provisioned DSM auth user", {
      authUserId: createdId,
      stationId,
      machineId,
      deviceRole: device.role,
      actorRole: actor.role,
      actorUsername: actor.username,
    });
    return jsonResponse(200, { success: true, authUserId: createdId });
  }

  if (action === "update_password" || action === "update_profile" || action === "toggle_active" || action === "delete") {
    const authUserId = String(body.auth_user_id ?? "").trim();
    const targetCheck = await verifyStationDsmTarget(env.supabaseUrl, env.serviceRoleKey, stationId, authUserId);
    if (!targetCheck.ok) {
      return jsonResponse(targetCheck.status, { success: false, code: targetCheck.code, error: targetCheck.error });
    }

    if (action === "delete") {
      const delRes = await fetch(`${env.supabaseUrl}/auth/v1/admin/users/${encodeURIComponent(authUserId)}`, {
        method: "DELETE",
        headers: adminHeaders,
      });
      if (!delRes.ok) {
        return jsonResponse(502, { success: false, code: "GOTRUE_DELETE_FAILED", error: "Failed to delete cloud DSM authentication account." });
      }
      console.info("Deleted DSM auth user", { authUserId, stationId, machineId, actorRole: actor.role, actorUsername: actor.username });
      return jsonResponse(200, { success: true, authUserId });
    }

    const targetUser = targetCheck.user;
    const existingUserMeta = (targetUser.user_metadata ?? {}) as Record<string, unknown>;
    const existingAppMeta = (targetUser.app_metadata ?? {}) as Record<string, unknown>;
    const updateBody: Record<string, unknown> = {};

    if (action === "update_password") {
      const rawNewPassword = typeof body.new_password === "string" ? body.new_password : "";
      if (!rawNewPassword || rawNewPassword.length < 6) {
        return jsonResponse(400, { success: false, code: "WEAK_PASSWORD", error: "Password must be at least 6 characters." });
      }
      updateBody.password = rawNewPassword;
    } else if (action === "toggle_active") {
      const isActive = Boolean(body.is_active);
      updateBody.ban_duration = isActive ? "none" : "876000h";
    } else if (action === "update_profile") {
      const fullName = String(body.full_name ?? "").trim();
      const employeeCode = String(body.employee_code ?? "").trim();
      const personalEmail = String(body.personal_email ?? "").trim();
      const mobileNumber = typeof body.mobile_number === "string" ? body.mobile_number.trim() : "";

      const mergedMeta: Record<string, unknown> = {
        ...existingUserMeta,
        station_id: stationId,
        role: "DSM",
        full_name: fullName,
        employee_code: employeeCode,
        personal_email: personalEmail,
      };

      if (mobileNumber && normalizeDigits(mobileNumber).length >= 10) {
        mergedMeta.mobile_number = mobileNumber;
      }
      if (personalEmail || (mobileNumber && normalizeDigits(mobileNumber).length >= 10)) {
        updateBody.email = resolveScopedAuthEmail(
          stationId,
          personalEmail,
          mobileNumber || String(existingUserMeta.mobile_number ?? ""),
          employeeCode,
        );
        updateBody.email_confirm = true;
      }

      updateBody.user_metadata = mergedMeta;
      updateBody.app_metadata = { ...existingAppMeta, station_id: stationId, role: "DSM" };

      if (typeof body.new_password === "string" && body.new_password.length > 0) {
        if (body.new_password.length < 6) {
          return jsonResponse(400, { success: false, code: "WEAK_PASSWORD", error: "Password must be at least 6 characters." });
        }
        updateBody.password = body.new_password;
      }
    }

    const patchRes = await fetch(`${env.supabaseUrl}/auth/v1/admin/users/${encodeURIComponent(authUserId)}`, {
      method: "PUT",
      headers: adminHeaders,
      body: JSON.stringify(updateBody),
    });

    if (!patchRes.ok) {
      const respText = await patchRes.text();
      console.error("GoTrue admin PUT failed", { status: patchRes.status, action, stationId, machineId, body: respText.slice(0, 150) });
      return jsonResponse(502, {
        success: false,
        code: "GOTRUE_UPDATE_FAILED",
        error: "Failed to update DSM cloud authentication account.",
      });
    }

    await serviceRpc(env, "record_operator_auth_attempt", {
      p_station_id: stationId,
      p_machine_id: machineId,
      p_username_attempted: actor.username,
      p_action: `dsm_auth:${action}`,
      p_success: true,
      p_outcome: "SUCCESS",
      p_detail: `Target=${authUserId}`,
    });

    return jsonResponse(200, { success: true, authUserId });
  }

  return jsonResponse(400, { success: false, code: "UNSUPPORTED_ACTION", error: `Unsupported action '${action}'.` });
});
