# PyroSync v1.3.87 — One-Machine Pilot Guide

> **Scope**: Install `PyroSync_Setup_v1.3.87.exe` on **one pilot PC only** first. Keep the remaining station machines on `v1.3.86` during observation; wire formats remain compatible (`ReconciledToPumpGuid` additive dual-write).

---

## 1. Pre-Install Backup (Required Before Running Setup)

1. Close **PyroSync** completely on the pilot machine (verify no `FuelPro.UI.exe` process remains in Task Manager).
2. Locate the local database folder (`%LOCALAPPDATA%\FuelPro\` or the installation/data directory containing `fuelPro.db`).
3. Create a timestamped backup folder (e.g., `Desktop\PyroSync_PrePilot_v1386_Backup_YYYYMMDD_HHMM\`) and copy **all three SQLite files** together:
   - `fuelPro.db`
   - `fuelPro.db-wal` (if present)
   - `fuelPro.db-shm` (if present)
4. Keep `PyroSync_Setup_v1.3.86.exe` on the desktop or USB drive alongside the backup so rollback requires zero download.

---

## 2. Pilot Install Steps

1. Run **`PyroSync_Setup_v1.3.87.exe`** as Administrator and complete the wizard into the existing PyroSync install directory.
2. Launch PyroSync and sign in normally. On first startup, `SqliteLegacySchemaEnsurer` and `SeedData` apply additive SQLite changes only (`SyncTombstones`, `SyncChangeLogs.NeedsReview`/`ReviewReason`, and local-only `DsmUsers` credential columns — no destructive table drops).
3. Verify basic UI readiness before syncing:
   - Status bar shows accurate Online or `"Offline — Waiting to reconnect"` state.
   - Open **DSM Entry**: confirm **Save** enables immediately on edits and **Verify & Retry Save** button is present.
   - Open **Developer Control Center → Diagnostics / Data Integrity**: confirm **Dry-Run Pending** and **Find Duplicate Child Rows** load cleanly (stale-log cleanup stays dry-run only; nothing auto-applies).

---

## 3. What to Watch in the First-Sync Log

Open the latest log in `%LOCALAPPDATA%\FuelPro\logs\` (and the Diagnostics tab) after the first pull/push cycle and check for:

| Check | Expected | Action if Non-Zero / Present |
|---|---|---|
| **`22P02`** (invalid syntax / type mismatch) | **0 occurrences** | Stop pilot immediately and collect log + `SyncChangeLogs` sample. |
| **`23503`** (foreign-key violation) | **0 occurrences** | Confirm whether legacy integer-only rows are deferring cleanly or if parent ordering failed. |
| **`SqliteException`** | **0 occurrences** | Record exact table/column from log and halt rollout. |
| **`NeedsReview` count** | Record initial baseline (and run **Dry-Run Pending** once to inspect stale conflicts without mutating anything) | Review conflicting items via **Keep Remote** / **Keep Local** only with station operator verification; do not auto-clear differing records. |
| **Push / Pull summary line** | 1 concise summary line per cycle; incremental checkpoint advances when no table fetch fails | Confirm `Synced` or stable `Needs review (N)` without full history re-pulls every 3s. |
| **Duplicate / Mismatch scans** | Run **Find Duplicate Child Rows** (read-only) to verify counts match expectations | Soft-delete duplicates only after explicit confirmation per debtor/row. |

---

## 4. Exact Rollback Steps (`v1.3.87` → `v1.3.86`)

If any blocker appears during the pilot:

1. Close **PyroSync** completely and confirm `FuelPro.UI.exe` is not running.
2. Run **`PyroSync_Setup_v1.3.86.exe`** as Administrator to reinstall `v1.3.86` over the program folder.
3. **Database handling**:
   - **Fast binary rollback (keeps new pilot entries)**: `v1.3.86` is verified compatible with the `v1.3.87` SQLite schema (`SyncTombstones` and added columns are safely ignored; reading/writing `DsmEntries`, `DebitEntries`, and `CashDenominations` works on `v1.3.86`). Start `v1.3.86` and verify DSM Entry open/save works.
   - **Full state rollback (only if reverting local data changes)**: Close PyroSync again, move the current `fuelPro.db` (`-wal`, `-shm`) out to a quarantine folder, and restore the pre-pilot `fuelPro.db`, `fuelPro.db-wal`, and `fuelPro.db-shm` copies from Section 1 before launching `v1.3.86`.
