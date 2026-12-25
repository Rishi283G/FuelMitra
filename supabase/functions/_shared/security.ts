// Shared security primitives for PyroSync Supabase Edge Functions.
// Enforces:
//   - Raw-body SHA-256 hashing before JSON parsing (preserves exact whitespace)
//   - Strict timestamp skew check + ECDSA P-256 device PoP BEFORE atomic nonce insert
//   - Case-canonical station_id normalization (UPPER(TRIM))
//   - Independent Developer JWT verification (app_metadata.role === "DEVELOPER")
//   - Independent Operator authentication via memory-hard scrypt PHC verifier,
//     optional HMAC pepper, rate limiting, progressive backoff, and audit logging.
//
// Algorithm note: Supabase Edge Runtime (Deno) lacks native WebCrypto Argon2id and
// WASM Argon2 bundles are prone to isolate cold-start/memory constraints. We use
// memory-hard scrypt via node:crypto (N=16384, r=8, p=1, 16 MiB) + optional server
// HMAC pepper in a versioned PHC format ($v1$scrypt$...) supporting seamless
// upgrade to $v2$argon2id$... when native support is available.

import { scrypt as nodeScrypt, randomBytes, timingSafeEqual } from "node:crypto";

export const corsHeaders: Record<string, string> = {
  "Access-Control-Allow-Origin": "*",
  "Access-Control-Allow-Headers":
    "authorization, x-client-info, apikey, content-type, x-pyrosync-station-id, x-pyrosync-machine-id, x-pyrosync-key-version, x-pyrosync-timestamp, x-pyrosync-nonce, x-pyrosync-signature, x-pyrosync-operator-token",
  "Access-Control-Allow-Methods": "POST, OPTIONS",
};

export interface EnvConfig {
  supabaseUrl: string;
  serviceRoleKey: string;
  expectedAnonKey: string;
  operatorPepper: string;
}

export interface VerifiedDevice {
  stationId: string;
  machineId: string;
  machineName: string;
  role: "Primary" | "Secondary" | "Tertiary";
  keyVersion: number;
}

export interface VerifiedOperator {
  actorType: "DEVELOPER" | "OPERATOR";
  username: string;
  role: "Developer" | "Manager" | "Owner";
  authUserId?: string;
}

export function jsonResponse(status: number, payload: Record<string, unknown>): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { ...corsHeaders, "Content-Type": "application/json" },
  });
}

export function loadEnvConfig(): EnvConfig | null {
  const supabaseUrl = (Deno.env.get("SUPABASE_URL") ?? "").replace(/\/+$/, "");
  const serviceRoleKey = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY") ?? "";
  const expectedAnonKey = Deno.env.get("SUPABASE_ANON_KEY") ?? "";
  const operatorPepper = Deno.env.get("OPERATOR_PIN_PEPPER") ?? "";
  if (!supabaseUrl || !serviceRoleKey) {
    return null;
  }
  return { supabaseUrl, serviceRoleKey, expectedAnonKey, operatorPepper };
}

export function normalizeStationId(value: string): string {
  return (value ?? "").trim().toUpperCase();
}

export function normalizeUsername(value: string): string {
  return (value ?? "").trim().toLowerCase();
}

export async function serviceRestFetch(
  env: EnvConfig,
  pathAndQuery: string,
  init: RequestInit = {},
): Promise<Response> {
  const headers = new Headers(init.headers ?? {});
  headers.set("apikey", env.serviceRoleKey);
  headers.set("Authorization", `Bearer ${env.serviceRoleKey}`);
  if (init.body && !headers.has("Content-Type")) {
    headers.set("Content-Type", "application/json");
  }
  return await fetch(`${env.supabaseUrl}/rest/v1/${pathAndQuery}`, {
    ...init,
    headers,
  });
}

export async function serviceRpc<T = Record<string, unknown>>(
  env: EnvConfig,
  rpcName: string,
  payload: Record<string, unknown>,
): Promise<{ ok: boolean; status: number; data: T | null; rawText: string }> {
  const resp = await serviceRestFetch(env, `rpc/${rpcName}`, {
    method: "POST",
    body: JSON.stringify(payload),
  });
  const rawText = await resp.text();
  let parsed: T | null = null;
  try {
    parsed = rawText ? (JSON.parse(rawText) as T) : null;
  } catch {
    parsed = null;
  }
  return { ok: resp.ok, status: resp.status, data: parsed, rawText };
}

export function validateApiKeyHeader(req: Request, env: EnvConfig): { ok: true; bearerToken: string } | { ok: false; response: Response } {
  const authHeader = req.headers.get("authorization") ?? "";
  const apiKeyHeader = req.headers.get("apikey") ?? "";
  if (!authHeader.startsWith("Bearer ") || !apiKeyHeader) {
    return { ok: false, response: jsonResponse(401, { success: false, code: "UNAUTHORIZED", error: "Missing authentication headers." }) };
  }
  const bearerToken = authHeader.slice(7).trim();
  if (!bearerToken) {
    return { ok: false, response: jsonResponse(401, { success: false, code: "UNAUTHORIZED", error: "Missing bearer token." }) };
  }
  // Never accept service_role credentials from client requests
  if (apiKeyHeader === env.serviceRoleKey || bearerToken === env.serviceRoleKey) {
    return { ok: false, response: jsonResponse(403, { success: false, code: "FORBIDDEN_KEY", error: "Privileged keys cannot be supplied by clients." }) };
  }
  if (env.expectedAnonKey && apiKeyHeader !== env.expectedAnonKey) {
    return { ok: false, response: jsonResponse(401, { success: false, code: "INVALID_API_KEY", error: "Invalid API credentials." }) };
  }
  return { ok: true, bearerToken };
}

export function isServiceRoleJwt(token: string): boolean {
  try {
    const parts = (token ?? "").split(".");
    if (parts.length !== 3) return false;
    const b64 = parts[1].replace(/-/g, "+").replace(/_/g, "/").padEnd(Math.ceil(parts[1].length / 4) * 4, "=");
    const payload = JSON.parse(atob(b64)) as Record<string, unknown>;
    return String(payload.role ?? "").trim().toLowerCase() === "service_role";
  } catch {
    return false;
  }
}

export function isAnonJwt(token: string): boolean {
  try {
    const parts = (token ?? "").split(".");
    if (parts.length !== 3) return false;
    const b64 = parts[1].replace(/-/g, "+").replace(/_/g, "/").padEnd(Math.ceil(parts[1].length / 4) * 4, "=");
    const payload = JSON.parse(atob(b64)) as Record<string, unknown>;
    return String(payload.role ?? "").trim().toLowerCase() === "anon";
  } catch {
    return false;
  }
}

export async function validateApiKeyHeaderWithFallback(
  req: Request,
  env: EnvConfig,
): Promise<{ ok: true; bearerToken: string; apiKeyHeader: string } | { ok: false; response: Response }> {
  const authHeader = req.headers.get("authorization") ?? "";
  const apiKeyHeader = (req.headers.get("apikey") ?? "").trim();
  if (!authHeader.startsWith("Bearer ") || !apiKeyHeader) {
    return { ok: false, response: jsonResponse(401, { success: false, code: "UNAUTHORIZED", error: "Missing authentication headers." }) };
  }
  const bearerToken = authHeader.slice(7).trim();
  if (!bearerToken) {
    return { ok: false, response: jsonResponse(401, { success: false, code: "UNAUTHORIZED", error: "Missing bearer token." }) };
  }
  if (
    apiKeyHeader === env.serviceRoleKey ||
    bearerToken === env.serviceRoleKey ||
    isServiceRoleJwt(apiKeyHeader) ||
    isServiceRoleJwt(bearerToken)
  ) {
    return { ok: false, response: jsonResponse(403, { success: false, code: "FORBIDDEN_KEY", error: "Privileged keys cannot be supplied by clients." }) };
  }

  if (!env.expectedAnonKey || apiKeyHeader === env.expectedAnonKey) {
    return { ok: true, bearerToken, apiKeyHeader };
  }

  // Fallback check for projects where runtime SUPABASE_ANON_KEY (e.g., publishable key)
  // differs from the project's legacy anon JWT key still held by desktop builds.
  try {
    const checkResp = await fetch(`${env.supabaseUrl}/auth/v1/settings`, {
      method: "GET",
      headers: { apikey: apiKeyHeader },
    });
    if (checkResp.ok) {
      return { ok: true, bearerToken, apiKeyHeader };
    }
  } catch {
    // Fall through to INVALID_API_KEY
  }

  return { ok: false, response: jsonResponse(401, { success: false, code: "INVALID_API_KEY", error: "Invalid API credentials." }) };
}

export async function sha256HexBytes(bytes: Uint8Array): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return Array.from(new Uint8Array(digest))
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
}

export async function sha256HexText(text: string): Promise<string> {
  return await sha256HexBytes(new TextEncoder().encode(text));
}

function base64ToBytes(b64: string): Uint8Array {
  const clean = b64.trim();
  const bin = atob(clean);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) {
    out[i] = bin.charCodeAt(i);
  }
  return out;
}

export async function verifyDeviceRequestPoP(
  req: Request,
  env: EnvConfig,
  functionPath: string,
  allowedRoles: ReadonlySet<string>,
): Promise<
  | { ok: true; rawBody: string; body: Record<string, unknown>; device: VerifiedDevice }
  | { ok: false; response: Response }
> {
  // 1. Read exact raw UTF-8 body before parsing JSON
  let rawBodyBytes: Uint8Array;
  let rawBody: string;
  try {
    const ab = await req.arrayBuffer();
    rawBodyBytes = new Uint8Array(ab);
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

  // 2. Validate signed headers and timestamp skew BEFORE DB nonce writes
  const stationHeader = normalizeStationId(req.headers.get("x-pyrosync-station-id") ?? "");
  const machineHeader = (req.headers.get("x-pyrosync-machine-id") ?? "").trim();
  const keyVerHeader = (req.headers.get("x-pyrosync-key-version") ?? "").trim();
  const tsHeader = (req.headers.get("x-pyrosync-timestamp") ?? "").trim();
  const nonceHeader = (req.headers.get("x-pyrosync-nonce") ?? "").trim();
  const sigHeader = (req.headers.get("x-pyrosync-signature") ?? "").trim();

  if (!stationHeader || !machineHeader || !keyVerHeader || !tsHeader || !nonceHeader || !sigHeader) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "DEVICE_AUTH_HEADERS_REQUIRED",
        error: "Workstation cryptographic authentication headers are required.",
      }),
    };
  }

  if (typeof body.station_id === "string" && body.station_id.trim() !== "" && normalizeStationId(body.station_id) !== stationHeader) {
    return { ok: false, response: jsonResponse(403, { success: false, code: "STATION_HEADER_MISMATCH", error: "Signed station header does not match payload station_id." }) };
  }
  if (typeof body.machine_id === "string" && body.machine_id.trim() !== "" && body.machine_id.trim() !== machineHeader) {
    return { ok: false, response: jsonResponse(403, { success: false, code: "MACHINE_HEADER_MISMATCH", error: "Signed machine header does not match payload machine_id." }) };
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

  if (!/^\d+$/.test(keyVerHeader)) {
    return { ok: false, response: jsonResponse(401, { success: false, code: "INVALID_KEY_VERSION", error: "Invalid key version header." }) };
  }
  const keyVersion = Number(keyVerHeader);

  // 3. Retrieve registered device & public key using canonical station_id
  const devResp = await serviceRestFetch(
    env,
    `StationDevices?station_id=eq.${encodeURIComponent(stationHeader)}&MachineId=eq.${encodeURIComponent(machineHeader)}&select=station_id,MachineId,MachineName,Role,IsAuthorized,RevokedAt,RevocationReason,PublicKeySpki,KeyVersion&limit=1`,
    { method: "GET" },
  );
  if (!devResp.ok) {
    return { ok: false, response: jsonResponse(500, { success: false, code: "DEVICE_LOOKUP_FAILED", error: "Unable to verify workstation registration." }) };
  }

  const rows = (await devResp.json()) as Array<Record<string, unknown>>;
  if (!Array.isArray(rows) || rows.length === 0) {
    return { ok: false, response: jsonResponse(403, { success: false, code: "DEVICE_NOT_REGISTERED", error: "This computer is not registered for the station." }) };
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

  const pubKeySpkiB64 = typeof dev.PublicKeySpki === "string" ? dev.PublicKeySpki.trim() : "";
  if (!pubKeySpkiB64) {
    return {
      ok: false,
      response: jsonResponse(403, {
        success: false,
        code: "DEVICE_KEY_NOT_ENROLLED",
        error: "Workstation cryptographic key is not enrolled. Contact Developer Control Center to register this PC.",
      }),
    };
  }

  const registeredKeyVersion = typeof dev.KeyVersion === "number" ? dev.KeyVersion : 1;
  if (keyVersion !== registeredKeyVersion) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "DEVICE_KEY_VERSION_MISMATCH",
        error: "Workstation signing key version is stale or mismatched.",
      }),
    };
  }

  // 4. Verify ECDSA P-256 signature BEFORE consuming nonce
  const bodyHashHex = await sha256HexBytes(rawBodyBytes);
  const canonicalMessage =
    `POST\n${functionPath}\n${action}\n${stationHeader}\n${machineHeader}\n${keyVersion}\n${tsHeader}\n${nonceHeader}\n${bodyHashHex}`;

  let sigValid = false;
  try {
    const spkiBytes = base64ToBytes(pubKeySpkiB64);
    const sigBytes = base64ToBytes(sigHeader);
    const cryptoKey = await crypto.subtle.importKey(
      "spki",
      spkiBytes,
      { name: "ECDSA", namedCurve: "P-256" },
      false,
      ["verify"],
    );
    sigValid = await crypto.subtle.verify(
      { name: "ECDSA", hash: "SHA-256" },
      cryptoKey,
      sigBytes,
      new TextEncoder().encode(canonicalMessage),
    );
  } catch {
    sigValid = false;
  }

  if (!sigValid) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "DEVICE_SIGNATURE_INVALID",
        error: "Invalid workstation cryptographic signature.",
      }),
    };
  }

  // 5. Atomically insert nonce ONLY AFTER signature succeeds (blocks replay & prevents unauthenticated nonce DoS)
  const nonceRpc = await serviceRpc<{ success?: boolean; code?: string }>(env, "consume_security_request_nonce", {
    p_station_id: stationHeader,
    p_machine_id: machineHeader,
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

  // 6. Enforce device role against allowed roles for this endpoint/action
  if (!allowedRoles.has(canonicalRole)) {
    const code = canonicalRole === "Tertiary" ? "TERTIARY_READ_ONLY" : "DEVICE_ROLE_FORBIDDEN";
    const errMsg = canonicalRole === "Tertiary"
      ? "Tertiary workstations are Read-Only and cannot perform this operation."
      : `Workstation role '${canonicalRole}' is not permitted for this operation.`;
    return { ok: false, response: jsonResponse(403, { success: false, code, error: errMsg }) };
  }

  return {
    ok: true,
    rawBody,
    body,
    device: {
      stationId: stationHeader,
      machineId: machineHeader,
      machineName: typeof dev.MachineName === "string" ? dev.MachineName : machineHeader,
      role: canonicalRole,
      keyVersion: registeredKeyVersion,
    },
  };
}

export async function verifyDeveloperJwt(
  bearerToken: string,
  env: EnvConfig,
): Promise<{ ok: true; actor: VerifiedOperator } | { ok: false; response: Response }> {
  if (!bearerToken || isAnonJwt(bearerToken) || (env.expectedAnonKey && bearerToken === env.expectedAnonKey)) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "DEVELOPER_JWT_REQUIRED",
        error: "Developer Supabase Auth session is required.",
      }),
    };
  }

  const userResp = await fetch(`${env.supabaseUrl}/auth/v1/user`, {
    method: "GET",
    headers: {
      apikey: env.serviceRoleKey,
      Authorization: `Bearer ${bearerToken}`,
    },
  });

  if (!userResp.ok) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "INVALID_DEVELOPER_SESSION",
        error: "Developer authentication session is invalid or expired.",
      }),
    };
  }

  const user = (await userResp.json()) as Record<string, unknown>;
  const appMeta = (user.app_metadata ?? {}) as Record<string, unknown>;
  const appRole = typeof appMeta.role === "string" ? appMeta.role.trim().toUpperCase() : "";
  if (appRole !== "DEVELOPER") {
    return {
      ok: false,
      response: jsonResponse(403, {
        success: false,
        code: "FORBIDDEN_NOT_DEVELOPER",
        error: "Authenticated cloud account lacks server-verified DEVELOPER authorization.",
      }),
    };
  }

  return {
    ok: true,
    actor: {
      actorType: "DEVELOPER",
      username: typeof user.email === "string" ? user.email : "Developer",
      role: "Developer",
      authUserId: typeof user.id === "string" ? user.id : undefined,
    },
  };
}

async function applyOptionalPepper(pin: string, pepper: string): Promise<Uint8Array> {
  if (!pepper) {
    return new TextEncoder().encode(pin);
  }
  const key = await crypto.subtle.importKey(
    "raw",
    new TextEncoder().encode(pepper),
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign"],
  );
  const sig = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(`pyrosync:pin:v1:${pin}`));
  return new Uint8Array(sig);
}

function scryptDerive(secretBytes: Uint8Array, saltBytes: Uint8Array, N: number, r: number, p: number): Promise<Uint8Array> {
  return new Promise((resolve, reject) => {
    nodeScrypt(secretBytes, saltBytes, 32, { N, r, p, maxmem: 64 * 1024 * 1024 }, (err, derivedKey) => {
      if (err) reject(err);
      else resolve(new Uint8Array(derivedKey));
    });
  });
}

export async function hashOperatorPinPhc(pin: string, env: EnvConfig): Promise<string> {
  const N = 16384;
  const r = 8;
  const p = 1;
  const salt = new Uint8Array(randomBytes(16));
  const secret = await applyOptionalPepper(pin, env.operatorPepper);
  const dk = await scryptDerive(secret, salt, N, r, p);
  const saltB64 = btoa(String.fromCharCode(...salt));
  const dkB64 = btoa(String.fromCharCode(...dk));
  return `$v1$scrypt$N=${N},r=${r},p=${p}$${saltB64}$${dkB64}`;
}

export async function verifyOperatorPinPhc(pin: string, storedPhc: string, env: EnvConfig): Promise<boolean> {
  const parts = (storedPhc ?? "").split("$");
  // Expected: ["", "v1", "scrypt", "N=16384,r=8,p=1", "<salt>", "<hash>"]
  if (parts.length !== 6 || parts[1] !== "v1" || parts[2] !== "scrypt") {
    return false;
  }
  const params = Object.fromEntries(parts[3].split(",").map((kv) => kv.split("=")));
  const N = Number(params.N ?? "16384");
  const r = Number(params.r ?? "8");
  const p = Number(params.p ?? "1");
  const salt = base64ToBytes(parts[4]);
  const expected = base64ToBytes(parts[5]);
  const secret = await applyOptionalPepper(pin, env.operatorPepper);
  const actual = await scryptDerive(secret, salt, N, r, p);
  if (actual.length !== expected.length) return false;
  return timingSafeEqual(actual, expected);
}

export async function verifyOperatorSessionToken(
  req: Request,
  env: EnvConfig,
  stationId: string,
  machineId: string,
): Promise<{ ok: true; actor: VerifiedOperator } | { ok: false; response: Response }> {
  const rawToken = (req.headers.get("x-pyrosync-operator-token") ?? "").trim();
  if (!rawToken) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "OPERATOR_SESSION_REQUIRED",
        error: "Operator authentication session is required. Re-unlock with your station Manager or Owner PIN.",
      }),
    };
  }

  const tokenHash = await sha256HexText(rawToken);
  const nowIso = new Date().toISOString();
  const sessResp = await serviceRestFetch(
    env,
    `StationOperatorSessions?token_hash=eq.${encodeURIComponent(tokenHash)}&station_id=eq.${encodeURIComponent(stationId)}&machine_id=eq.${encodeURIComponent(machineId)}&revoked_at=is.null&expires_at=gt.${encodeURIComponent(nowIso)}&select=username_norm,resolved_role,expires_at&limit=1`,
    { method: "GET" },
  );
  if (!sessResp.ok) {
    return { ok: false, response: jsonResponse(500, { success: false, code: "OPERATOR_SESSION_LOOKUP_FAILED", error: "Failed to verify operator session." }) };
  }

  const sessRows = (await sessResp.json()) as Array<Record<string, unknown>>;
  if (!Array.isArray(sessRows) || sessRows.length === 0) {
    return {
      ok: false,
      response: jsonResponse(401, {
        success: false,
        code: "OPERATOR_SESSION_EXPIRED",
        error: "Operator session expired or invalid for this workstation. Unlock again with your PIN.",
      }),
    };
  }

  const usernameNorm = String(sessRows[0].username_norm ?? "");
  // Re-verify active state, lock expiry, and role from authoritative StationOperators table
  const opResp = await serviceRestFetch(
    env,
    `StationOperators?station_id=eq.${encodeURIComponent(stationId)}&username_norm=eq.${encodeURIComponent(usernameNorm)}&is_active=eq.true&select=display_username,role,is_active,locked_until&limit=1`,
    { method: "GET" },
  );
  const opRows = opResp.ok ? ((await opResp.json()) as Array<Record<string, unknown>>) : [];
  const lockedUntil = opRows.length > 0 && typeof opRows[0].locked_until === "string"
    ? Date.parse(opRows[0].locked_until)
    : 0;
  if (!Array.isArray(opRows) || opRows.length === 0 || (lockedUntil && lockedUntil > Date.now())) {
    return {
      ok: false,
      response: jsonResponse(403, {
        success: false,
        code: "OPERATOR_INACTIVE_OR_LOCKED",
        error: "Operator account is inactive, locked, or not authorized for this station.",
      }),
    };
  }

  const role = opRows[0].role === "Owner" ? "Owner" : "Manager";
  return {
    ok: true,
    actor: {
      actorType: "OPERATOR",
      username: String(opRows[0].display_username ?? usernameNorm),
      role,
    },
  };
}

export async function authenticateActor(
  req: Request,
  bearerToken: string,
  env: EnvConfig,
  device: VerifiedDevice,
  allowedRoles: ReadonlySet<"Developer" | "Manager" | "Owner">,
  apiKeyHeader = "",
): Promise<{ ok: true; actor: VerifiedOperator } | { ok: false; response: Response }> {
  // If client presents a real user JWT (not an anon/publishable key), check Developer JWT path
  const isAnonBearer =
    !bearerToken ||
    isAnonJwt(bearerToken) ||
    (env.expectedAnonKey !== "" && bearerToken === env.expectedAnonKey) ||
    (apiKeyHeader !== "" && bearerToken === apiKeyHeader && !bearerToken.includes("."));

  if (!isAnonBearer) {
    const devAuth = await verifyDeveloperJwt(bearerToken, env);
    if (!devAuth.ok) return devAuth;
    if (!allowedRoles.has("Developer")) {
      return { ok: false, response: jsonResponse(403, { success: false, code: "FORBIDDEN_ROLE", error: "Operation not allowed for this role." }) };
    }
    return devAuth;
  }

  // Otherwise verify server-issued operator session bound to this device & station
  const opAuth = await verifyOperatorSessionToken(req, env, device.stationId, device.machineId);
  if (!opAuth.ok) return opAuth;

  if (!allowedRoles.has(opAuth.actor.role)) {
    return {
      ok: false,
      response: jsonResponse(403, {
        success: false,
        code: opAuth.actor.role === "Owner" ? "OWNER_READ_ONLY" : "OPERATOR_ROLE_FORBIDDEN",
        error: `Account role '${opAuth.actor.role}' is not authorized for this operation.`,
      }),
    };
  }

  return opAuth;
}
