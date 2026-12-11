# `dsm-auth-admin` Supabase Edge Function

Server-side Edge Function that manages Supabase Auth accounts for PyroSync DSM mobile users without storing `SUPABASE_SERVICE_ROLE_KEY` on any desktop workstation.

## Actions

- `create` — Creates a DSM Supabase Auth account scoped to `station_id` (`dsm_<station>_<mobile>@pyrosync.app`).
- `update_password` — Updates a DSM user's login password without trimming user-supplied whitespace.
- `update_profile` — Updates password (if supplied) and profile metadata (`full_name`, `employee_code`, `mobile_number`, `personal_email`).
- `toggle_active` — Bans (`876000h`) or unbans (`none`) a DSM Auth account.
- `delete` — Deletes a DSM Auth account.

## Server-Side Security Checks

1. Rejects requests missing `apikey` / `Bearer` credentials or mismatched `SUPABASE_ANON_KEY` (when configured).
2. Verifies caller `actor_role` (`Manager`, `Owner`, `Developer`, `Admin`).
3. Looks up `(station_id, machine_id)` in `StationDevices` using server-side `SUPABASE_SERVICE_ROLE_KEY`:
   - Rejects unregistered machines (`DEVICE_NOT_REGISTERED`).
   - Rejects revoked machines (`DEVICE_REVOKED`).
   - Rejects `Tertiary` computers (`TERTIARY_READ_ONLY`).
   - Allows authorized `Primary` and `Secondary` computers.
4. Before any modification on an existing `auth_user_id`, verifies target user's `station_id` matches the caller station and is a `DSM` account (`STATION_MISMATCH` / `NOT_DSM_USER`).
5. Never logs passwords, JWTs, or `service_role` keys.

## Manual Deployment (Run Only When Authorized)

```bash
supabase functions deploy dsm-auth-admin --project-ref <YOUR_PROJECT_REF>
```

Ensure `SUPABASE_URL`, `SUPABASE_ANON_KEY`, and `SUPABASE_SERVICE_ROLE_KEY` are configured in the Supabase project's Edge Function environment secrets.
