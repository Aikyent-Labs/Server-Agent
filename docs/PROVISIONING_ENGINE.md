# Provisioning Engine (Control Agent) — Phase 1 + backend Phase 2

Per-server provisioning lane inside the existing **CloudOrcControlAgent** Windows service (no new exe, no new
service). It is idle until the backend sends `provision.job.submit`; the old `powershell-exec` path is untouched,
so a backend that does not use the engine keeps working exactly as today.

Code: `src/CloudOrc.ControlAgent/Provisioning/`, contract: `src/CloudOrc.Agent.Contracts/Provisioning/ProvisioningProtocol.cs`,
Watchdog support: `src/CloudOrc.WatchdogAgent/Provisioning/`. Tests: `tests/*/Provisioning*`.

## What the backend (Phase 2) uses

**Capability**: HELLO lists `provision.engine.v1` on server agents (Windows, not Tally-local, `Provisioning:Enabled`).
Only send jobs to agents that advertise it; others stay on the current flow.

**Typed commands** (same signed/allow-listed/durable-inbox channel as backup commands):

| Command | Parameters | Reply `data` |
|---|---|---|
| `provision.job.submit` | `ProvisioningJobSpec` | `{ state }` |
| `provision.job.status` | `{ jobId }` | `ProvisioningJobSnapshot` (steps, attempts, reasons) |
| `provision.job.cancel` | `{ jobId }` | `{ state }` — running step finishes, rest skipped |
| `provision.job.retry` | `{ jobId }` | `{ state }` — failed/skipped steps only; finished steps kept |
| `provision.engine.status` | – | `ProvisioningEngineSnapshot` (slots, queue, OS, Watchdog snapshot + restart history) |
| `provision.engine.drain` | `{ reason }` | snapshot — queued jobs wait, running ones finish |
| `provision.engine.resume` | – | snapshot |

**Submit is idempotent**: same `jobId` + same spec = no second run (returns current state); same `jobId` +
different spec while active = `JOB_ID_CONFLICT`; same spec after failure = retry.

**Events** go through the durable outbox (at-least-once) to `POST api/v1/provisioning/agent/jobs/{jobId}/events`.
`eventId = "{jobId}:{sequence}"`, `sequence` strictly increases per job (also across retries) — dedupe on it.
Types: `job.accepted/started/resumed/heartbeat/succeeded/failed/cancelled`, `step.started/succeeded/retrying/failed/skipped`.
Every event has `progressKey` (the backend's progress catalog key), `stepsDone/stepsTotal`, `context` (echo of the
spec's `context`, e.g. subscriptionId) and `agentId`. Heartbeat every 10 s per running job. These map 1:1 to socket
updates for the admin panel.

## Job spec

```json
{
  "jobId": "pj_123", "kind": "customer", "priority": 0, "customerKey": "cust_42",
  "label": "Sharma Traders - 2 users + Tally", "context": { "subscriptionId": "sub_9" },
  "steps": [
    { "key": "disk",    "kind": "disk.check",    "parameters": { "drive": "E", "minFreeMb": 2048 } },
    { "key": "folders", "kind": "folder.ensure", "dependsOn": ["disk"], "progressKey": "workspace_folders",
      "parameters": { "paths": ["E:\\Customers\\Sharma"] } },
    { "key": "group",   "kind": "group.ensure",  "parameters": { "name": "CC_Sharma" } },
    { "key": "user:rahul", "kind": "user.ensure", "progressKey": "windows_users",
      "parameters": { "username": "sharma.rahul", "password": "…" } },
    { "key": "groups:rahul", "kind": "group.add-member", "dependsOn": ["user:rahul", "group"],
      "parameters": { "username": "sharma.rahul", "groups": ["sid:S-1-5-32-555", "CC_Sharma"] } },
    { "key": "acl", "kind": "acl.grant", "dependsOn": ["folders", "group"],
      "parameters": { "path": "E:\\Customers\\Sharma", "identity": "CC_Sharma", "rights": "modify" } },
    { "key": "tally", "kind": "powershell", "dependsOn": ["acl"], "slotClass": "heavy",
      "locks": ["installer"], "timeoutSeconds": 1500, "parameters": { "script": "<today's exact script>" } }
  ]
}
```

- `powershell` steps carry **today's backend scripts unchanged** → same result on the server. Native steps
  (`folder.ensure`, `acl.grant`, `user.ensure`, `group.ensure`, `group.add-member`, `disk.check`,
  `installer.cache`) do the same thing as `New-Item` / `icacls` / `net user` / `net localgroup` without starting
  PowerShell, and work on every Windows language (groups by SID).
- `installer.cache` result = cached installer path; later scripts use it as `{{step:KEY}}`.
- Limits: 200 steps, spec 2 MB, script 512 000 chars (no 32 K limit), attempts 1–5 (default 3), timeout 10–7200 s
  (default 300), 5 locks per step. Names: user `[A-Za-z0-9_.-]{1,20}`; paths local `X:\…` only.
- Script steps require `ControlAgent:PowerShellExecEnabled` and `Provisioning:AllowScriptSteps`.

## How it runs

- Slots per server: **fast 1** (kind `user` — a person waits), **normal 2** (customer setup), **heavy 1**
  (publish / installers). Normal drops to 1 when the Watchdog sees CPU ≥ 85 % or free RAM < 1 GB.
- Order: priority, then round-robin by `customerKey` (one customer's 10 jobs never block another customer), then age.
- Locks: `appcontrol`, `firewall`, `installer` (+ waits up to 10 min while another `msiexec` runs).
- Retries with backoff 5 / 15 / 45 s for retryable failures (not for password-policy / access-denied / disk-full).
- Durable: `provisioning.db` (own SQLite file, WAL, spec DPAPI-encrypted, wiped on success / after 24 h on
  failure). After an agent restart, interrupted steps run again (all steps are idempotent) — `job.resumed`.
- Timeout → step stopped; a step that does not stop → engine **degraded** → no new work → Watchdog restarts the
  agent → jobs resume.
- `agent.update` is deferred (`UPDATE_DEFERRED_JOB_RUNNING`) while a step runs; no new step starts for up to
  10 minutes so the next attempt finds the engine idle (released at once when the update is rejected / fails).
- `execCompatible` powershell steps: always **one attempt** (whatever `maxAttempts` says), a **fresh runspace**
  used once (no function / alias / StrictMode of another script), no `{{step:}}` substitution; every failure
  (time limit, hung, crash, agent restart) reaches the backend as an exec result with the reason in `stderr`.
  An agent restart in the middle of such a step fails it (`AGENT_RESTARTED`) — it is never run a second time.
- A hung step stops new work at once, but tells the Watchdog to restart only when no other step is running
  (or after 30 minutes), so another customer's running step is not cut.
- `user.ensure`: `passwordNeverExpires` / `userCannotChangePassword` / `enable` not sent = on create the same
  defaults as today's `New-LocalUser` (expires per policy, may change, enabled), on an existing user unchanged
  (a suspended user stays disabled). A user is never created without a password.
- `acl.grant` writes an explicit entry even when a parent folder already grants the right (like `icacls /grant`).
- Startup recovery can never stop the agent service: an unreadable job is marked failed, the others continue.
  A `provisioning.db` from an early build gets the `stderr` / `exit_code` columns added on open.

## Watchdog additions

- Reads `…\ControlAgent\provisioning\engine-heartbeat.json`: stale (> 120 s) or degraded heartbeat of the running
  agent process counts as a failed health check (same 3-strike, rate-limited restart). Missing file / file of
  another process = ignored, so it can never cause a restart loop.
- Writes `server-snapshot.json` every 30 s (CPU, RAM, drives, msiexec busy, pending reboot, key services, OS build)
  with plain Windows APIs (no PowerShell, no WMI) and `recovery-history.json` (last 20 restarts + reason).

## Configuration (`appsettings.json` → `Provisioning`)

`Enabled`, `FastSlots`, `NormalSlots`, `HeavySlots`, `RunspacePoolSize`, `AllowScriptSteps`, `HeartbeatSeconds`,
`HungGraceSeconds`, `BusyCpuPercent`, `BusyAvailableMemoryMb`, `InstallerBusyMaxWaitSeconds`, `RetentionDays`,
`FailedSpecRetentionHours`. (Array settings such as `RetryBackoffSeconds` are left out of appsettings on purpose:
.NET appends configured array items to the defaults.)

## Not yet verified

- Real runs on Windows Server 2012 / 2012 R2 / 2016 / 2019 / 2022 / 2025 (unit tests ran on Windows 11 only).
- netapi32 **writes** (create user / group / membership) — only read paths were exercised here, by design.
- Backend side (Phase 2): built and unit-tested, never run against a real agent / database (see below).

## Phase 2 — backend (`Cloude_Website/backend/src/modules/provisioningEngine/`)

**Off by default.** Nothing changes until `PROVISIONING_ENGINE_ENABLED=true` is set on the backend. Then, per
script, the engine is used only when all of these hold — otherwise the old `powershell-exec` path runs it, unchanged:
the server's switch is on (admin panel → Infrastructure → Provisioning Lanes; never switched = `PROVISIONING_ENGINE_DEFAULT_MODE`, default off), the agent advertises
`provision.engine.v1`, migration `0517_provisioning_engine.sql` is applied, the script belongs to a provisioning
lane, its operation is not a transfer / backup / monitoring one, it is ≤ 512 000 chars, and the call has no
`priority` / `idempotencyKey` / `expiresAt` (those keep their own semantics on the old path).

**Which scripts** (`provisioningLane.context.js`, AsyncLocalStorage):
- Windows-queue jobs: user (`create-windows-user`, `reinstate-…`, `reset-windows-user-password`, `ensure-assigned-rdp`,
  `tally-user-reprovision`), customer (`prepare-drive-workspace`, `ensure-customer-windows-group`,
  `complete-customer-drive-assignment`, `partner-pool-workspace-setup`, `ensure-customer-virtual-drive`,
  `sync-tsplus-customer-workspace`, `application-configuration`, `demo-provision`), publish (`software-install`,
  `software-repository-deploy`, `admin-server-lifecycle`, `admin-server-publish-lifecycle`), and partner
  subscription activation. Everything else keeps the old path.
- Scripts outside a job recognised by `logContext.operation` (e.g. `CREATE_USER`, `tsplus_restrictions`).
- Any script that edits AppControl.ini or runs an installer, on a server where lanes are on, so it takes the same
  server-wide lock as the jobs there.
- Windows worker → API (`/internal/agent/exec`) carries the lane in the body (AsyncLocalStorage does not cross HTTP).

**How one script runs** (`provisioningEngine.service.js`): the script becomes one `powershell` step with
`execCompatible: true`, `maxAttempts: 1` (same text, same success rule, same output as `powershell-exec`; the
2012 LocalAccounts shim added exactly as before). Locks from the script text (`appcontrol`, `tsplus`,
`installer`, `firewall`, `registry` writes); slot: installer → heavy, user → fast, publish → heavy, else normal.
Row in `provisioning_engine_jobs` → `provision.job.submit` → the caller waits for the terminal event (woken at
once on this API instance, DB read every 1.5 s otherwise; a job silent for 45 s is asked with
`provision.job.status`). Refused before running (old agent, disabled, invalid, draining) or agent not connected
→ old path. Submit timed out (unknown) → wait for its events, **never run twice**. Deadline = run timeout +
`PROVISIONING_ENGINE_MAX_QUEUE_WAIT_MS` (20 min) → cancel + "Agent command timed out" like today.

**Events**: `POST /api/v1/provisioning/agent/jobs/:jobId/events` (agent credential, own 8 MB parser) —
200 applied / unknown job ignored, 409 duplicate, 403 job of another server, 400 malformed. Terminal states are
sticky; events de-duplicated on `eventId`.

**Leader sweep** (every 60 s): active jobs quiet > 90 s are checked on the agent; `JOB_NOT_FOUND` after 5 min →
`lost`; no answer for 6 h → `lost`. History pruned every 6 h (events 7 d, output 3 d, jobs 30 d).

**API orchestrator** (`services/socket/apiJobOrchestrator.js`): waiting jobs are picked per server — a server
with `WINRM_SERVER_MAX_CONCURRENT` (default 2) running jobs no longer holds global slots, other servers'
jobs start. Lock-free / critical jobs are never held per server. Global cap: 4 as before, 24 when
`PROVISIONING_ENGINE_ENABLED=true` (`API_WINRM_ORCHESTRATOR_CONCURRENCY` always wins).

**Admin**: `/api/v1/admin/provisioning-engine/{overview, jobs, jobs/:id, jobs/:id/cancel,
servers/:id/mode, servers/:id/refresh|drain|resume}` (SERVER.VIEW / SERVER.CREATE), Socket.IO namespace
`/admin-provisioning-engine` (snapshot, job-update, server-update), page `/servers/provisioning-lanes`.

**Rollout**
1. Apply `0517_provisioning_engine.sql` (rollback: `drizzle/rollback/0517_provisioning_engine.down.sql`).
2. Deploy the backend (flag still off → no change).
3. Update the agent on one test server; check the panel shows it "Agent too old" → capable.
4. Set `PROVISIONING_ENGINE_ENABLED=true`. Every server stays on the old path (a server never switched in the
   panel uses `PROVISIONING_ENGINE_DEFAULT_MODE`, default `off`). Turn lanes **on** for the test server only, run a
   customer + user provisioning there, compare the server result with today's.
5. Turn servers on one by one (or set `PROVISIONING_ENGINE_DEFAULT_MODE=auto` once all are proven). Later, with lanes proven, `WINRM_SERVER_MAX_CONCURRENT` can go to 3–4.
Kill switch: server switch "Turn off" (next script uses the old path) or the env flag.

Tests: `npm run test:provisioning-engine` (pure + service flow with a fake agent; no database).
