// Supabase Edge Function: dsm-submission-admin
// Hardened server-side gateway for DSM submission state transitions:
//   claim | renew | complete | reject | reset_pending
// Enforces:
//   1. Registered Primary/Secondary workstation ECDSA P-256 signature + atomic nonce (Tertiary denied).
//   2. Independent actor authorization (Manager/Owner operator session OR Developer JWT).
//   3. service_role-only execution of DsmSubmissions mutation RPCs.

import { serve } from "https://deno.land/std@0.224.0/http/server.ts";
import {
  authenticateActor,
  corsHeaders,
  jsonResponse,
  loadEnvConfig,
  serviceRpc,
  validateApiKeyHeaderWithFallback,
  verifyDeviceRequestPoP,
} from "../_shared/security.ts";

const ALLOWED_WORKSTATION_ROLES = new Set(["Primary", "Secondary"]);
const ALLOWED_SUBMISSION_ACTORS = new Set<"Developer" | "Manager" | "Owner">(["Developer", "Manager", "Owner"]);

serve(async (req: Request): Promise<Response> => {
  if (req.method === "OPTIONS") {
    return new Response("ok", { headers: corsHeaders });
  }

  if (req.method !== "POST") {
    return jsonResponse(405, { success: false, code: "METHOD_NOT_ALLOWED", error: "Only POST requests are allowed." });
  }

  const env = loadEnvConfig();
  if (!env) {
    return jsonResponse(500, { success: false, code: "SERVER_MISCONFIGURED", error: "Server environment is not configured." });
  }

  const keyCheck = await validateApiKeyHeaderWithFallback(req, env);
  if (!keyCheck.ok) return keyCheck.response;

  const deviceCheck = await verifyDeviceRequestPoP(
    req,
    env,
    "/functions/v1/dsm-submission-admin",
    ALLOWED_WORKSTATION_ROLES,
  );
  if (!deviceCheck.ok) return deviceCheck.response;

  const { body, device } = deviceCheck;
  const actorCheck = await authenticateActor(
    req,
    keyCheck.bearerToken,
    env,
    device,
    ALLOWED_SUBMISSION_ACTORS,
    keyCheck.apiKeyHeader,
  );
  if (!actorCheck.ok) return actorCheck.response;

  const action = String(body.action ?? "").trim();
  const submissionId = String(body.submission_id ?? "").trim();
  if (!submissionId) {
    return jsonResponse(400, { success: false, code: "INVALID_INPUT", error: "submission_id is required." });
  }

  if (action === "claim") {
    const lockId = String(body.lock_id ?? "").trim();
    const res = await serviceRpc<Record<string, unknown>>(env, "claim_dsm_submission", {
      p_submission_id: submissionId,
      p_machine_id: device.machineId,
      p_approved_by: actorCheck.actor.username,
      p_lock_id: lockId,
    });
    if (!res.ok) {
      return jsonResponse(502, { success: false, code: "CLAIM_RPC_ERROR", error: "Failed to execute claim." });
    }
    return jsonResponse(res.data?.success ? 200 : 409, res.data ?? { success: false });
  }

  if (action === "renew") {
    const claimToken = String(body.claim_token ?? "").trim();
    const claimVersion = body.claim_version === undefined || body.claim_version === null ? null : Number(body.claim_version);
    const res = await serviceRpc<Record<string, unknown>>(env, "renew_dsm_lease", {
      p_submission_id: submissionId,
      p_machine_id: device.machineId,
      p_claim_token: claimToken,
      p_claim_version: claimVersion,
    });
    if (!res.ok) {
      return jsonResponse(502, { success: false, code: "RENEW_RPC_ERROR", error: "Failed to renew lease." });
    }
    return jsonResponse(res.data?.success ? 200 : 409, res.data ?? { success: false });
  }

  if (action === "complete") {
    const lockId = String(body.lock_id ?? "").trim();
    const claimToken = typeof body.claim_token === "string" && body.claim_token ? body.claim_token : null;
    const claimVersion = body.claim_version === undefined || body.claim_version === null ? null : Number(body.claim_version);
    const res = await serviceRpc<Record<string, unknown>>(env, "complete_dsm_approval", {
      p_submission_id: submissionId,
      p_machine_id: device.machineId,
      p_lock_id: lockId,
      p_claim_token: claimToken,
      p_claim_version: claimVersion,
    });
    if (!res.ok) {
      return jsonResponse(502, { success: false, code: "COMPLETE_RPC_ERROR", error: "Failed to complete approval." });
    }
    return jsonResponse(res.data?.success ? 200 : 409, res.data ?? { success: false });
  }

  if (action === "reject") {
    const reason = String(body.reason ?? "").trim();
    const res = await serviceRpc<Record<string, unknown>>(env, "reject_dsm_submission", {
      p_submission_id: submissionId,
      p_machine_id: device.machineId,
      p_reason: reason,
    });
    if (!res.ok) {
      return jsonResponse(502, { success: false, code: "REJECT_RPC_ERROR", error: "Failed to reject submission." });
    }
    return jsonResponse(res.data?.success ? 200 : 409, res.data ?? { success: false });
  }

  if (action === "reset_pending") {
    const res = await serviceRpc<Record<string, unknown>>(env, "reset_dsm_submission_to_pending", {
      p_submission_id: submissionId,
      p_machine_id: device.machineId,
    });
    if (!res.ok) {
      return jsonResponse(502, { success: false, code: "RESET_RPC_ERROR", error: "Failed to reset submission." });
    }
    return jsonResponse(res.data?.success ? 200 : 409, res.data ?? { success: false });
  }

  return jsonResponse(400, { success: false, code: "UNSUPPORTED_ACTION", error: `Unsupported action '${action}'.` });
});
