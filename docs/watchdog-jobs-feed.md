# Watchdog jobs feed (admin "Jobs" page)

Added 2026-12-18. Code: `src/CloudOrc.WatchdogAgent/JobsFeed/`, tests: `tests/CloudOrc.WatchdogAgent.Tests/JobsFeed/`.
The Control Agent, its provisioning engine protocol, the backup agent and `agent-metrics.json` are unchanged.

## What the Watchdog now does

`JobsFeedService` (hosted service) runs three loops next to the existing monitor. Each loop has its own gate:
a **404** (backend without these routes) is logged once and the route is tried again every
`NotFoundBackoffMinutes` (10); other failures back off 5 s → 10 s → … → 5 min, logged once per failure streak.
A failing feed never touches the monitoring / recovery loop.

| Loop | Every | What |
|---|---|---|
| Heartbeat | 10 s | `POST api/v1/ops-jobs/agent/heartbeat` |
| Relay + hung jobs | 5 s | re-send undelivered provisioning engine events; report hung jobs (`job.stuck`) |
| Diagnose | 10 s | `GET api/v1/ops-jobs/agent/diagnose-requests`, run read-only checks, `POST .../{id}/result` |

### 1. Heartbeat

Body exactly as agreed (`at`, `watchdogVersion`, `agents[]`, `host`, `runningJobs[]`), plus two additive fields
per running job: `state` (`queued`/`running`), and `stuck` + `stuckReason`.

- `serverAgent`: pid / CPU / memory are the numbers the monitor cycle already measured for `agent-metrics.json`
  (kept in memory: `AgentMetricsFile.Latest`; the file itself is written exactly as before). `memoryMb` = working set.
  `version` = the exe's ProductVersion. `lastProgressAt` = `writtenAt` of the engine heartbeat file when it belongs
  to the running process.
- `backupAgent`: service `CloudOrcBackupAgent` → PID via `QueryServiceStatusEx` (no WMI), own CPU sampler.
  `lastProgressAt` is always `null` (the backup agent has no progress file the Watchdog can read).
- `host`: total CPU (GetSystemTimes), memory used %, every fixed drive (same APIs as `server-snapshot.json`).
- `runningJobs`: jobs in `provisioning.db` with state `queued` or `running` (accepted, not finished);
  `stepKey`/`since` = the running step (else `null` / job start or accept time).

### 2. Durable journal + relay (reuses what exists — no new journal file)

The Control Agent already writes every engine event durably **before** sending it: `OutboxProvisioningEventSink`
inserts it into the outbox of `C:\ProgramData\CloudOrc\ControlAgent\state\agent-state.db` (SQLite WAL,
synchronous=FULL), and `OutboxDispatcherService` deletes the row only when the backend acknowledged it (2xx or
409 duplicate). So "row still in the outbox" = "not acknowledged", and the journal is pruned by the agent itself
(delivered rows deleted at once, dead rows after 7 days; finished jobs leave `provisioning.db` after
`Provisioning:RetentionDays` = 7). Therefore no separate `jobs\journal\*.jsonl` was added and the Control Agent
was not changed.

The Watchdog opens both SQLite files **read-only** (never writes them). Every 5 s it takes outbox rows with
`kind = 'job-event'`, route `api/v1/provisioning/agent/jobs/…`, `dead = 0`, older than `RelayAfterSeconds` (5),
in outbox order, and POSTs the stored body unchanged to the stored route. 2xx/409 → remembered, not sent again;
400/403/413/422 → skipped for good (the agent parks those as dead too); anything else → stop, keep order, back off.
Double delivery is safe: the backend de-duplicates on `eventId` (`provisioning_engine_events.event_id`,
`ON CONFLICT DO NOTHING` → 409) and the agent deletes its row when its own retry gets that 409.
Heartbeat events (`job-progress`) are not relayed.

### 3. Hung jobs

A job counts as stuck when:
- the Control Agent process is not running and the job is queued/running, or
- the job is running and its current step (or, between steps, the next pending step) has produced no event for
  longer than `StuckStepMinutes` (5), or the per-kind value in `StuckStepMinutesByKind`
  (e.g. `{"installer.cache": 30, "powershell": 20}`). "Event" = a step start/end time or the job start in
  `provisioning.db`. Queued jobs are never stuck while the agent runs.

Every heartbeat carries `stuck`/`stuckReason`. In addition (unless `SendStuckEvents=false`) one event is posted to
the normal engine events endpoint, at most once per job per `StuckReportRepeatMinutes` (5):

```json
{ "eventId": "<jobId>:watchdog-stuck:yyyyMMddHHmm", "jobId": "...", "sequence": <job's current last_sequence>,
  "type": "job.stuck", "agentId": "...", "at": "...", "jobState": "running",
  "message": "[stepKey] step 'stepKey' (kind) has produced no event for 7 min (limit 5 min)",
  "source": "watchdog", "quietSince": "..." }
```

The backend validator accepts any non-empty `type` (`known: false`), an unknown type changes no job state, the same
`sequence` keeps `last_sequence` unchanged, and there is no `stepKey`, so no step row is touched. It is purely
informational. The Watchdog never cancels, restarts or retries a job because of it.

### 4. Diagnose requests

Answer to the GET may be `{ "requests": [...] }` or the usual `{ "success": true, "data": { "requests": [...] } }`.
At most 10 requests per poll and 25 checks per request. Checks run one after the other, each with a 20 s timeout
(`DiagnoseCheckTimeoutSeconds`); a check that does not stop in time is answered `ok:false, "timed out after 20s"`.
A request is run once: if posting the result fails, the same result is re-posted for up to 10 minutes.
Result body: `{ "checks": [ { "kind", "ok", "detail", "evidence" } ], "at": "..." }`. All text goes through
`SecretRedactor`; no check reads passwords or secrets.

| kind | params | evidence / ok |
|---|---|---|
| `service` | `name` | installed, status, startType, pid. ok = Running |
| `disk` | – | every fixed drive free/total GB. ok = every drive ≥ 1 GB free |
| `localUser` | `username` (`.\x` / `SERVER\x` → local `x`) | exists, enabled, lockedOut, passwordNeverExpires, local groups (incl. indirect). ok = exists, enabled, not locked |
| `localGroup` | `name` or `sid:S-1-5-32-555` | exists, members (DOMAIN\name). ok = exists |
| `pathAccess` | `path`, `principals[]` | exists; per principal: allowed (Allow with RX / Modify / Full), best level, DENY entries; all ACEs. ok = exists and every principal allowed and not denied. Uses `icacls <path>` (listing only), not Get-Acl |
| `file` | `path` | exists, size, modifiedAt (folders: isDirectory) |
| `eventLog` | `sinceMinutes` (default 60, max 7 days) | newest ≤ 20 Critical/Error events of System + Application (log, at, source, eventId, message ≤ 400 chars). ok = none found |
| `process` | `name` (`.exe` optional) | pid, cpu % over 0.5 s, memoryMb, sessionId per instance. ok = running |
| anything else | | `ok: null, detail: "unsupported"` |

Principal matching: `CC_acme` matches `SERVER\CC_acme`; `SERVER\CC_acme` matches only itself (case-insensitive).
Account names in icacls output can be localized (e.g. a German `VORDEFINIERT\Benutzer`) — the backend should
send machine-local names it created (CC_…, user names), not built-in ones.

### 5. Auth and backend address

The Watchdog uses the Control Agent's own identity, read from `C:\ProgramData\CloudOrc\ControlAgent\enrollment.dat`
(DPAPI LocalMachine, same entropy as `EnrolledStateStore`; both services run as SYSTEM and the folder is
SYSTEM + Administrators only). It is re-read when the file changes, so a renewed session credential is picked up.
Requests carry `Authorization: Bearer <credential>` and, when one was issued, the same mTLS client certificate
(LocalMachine\My by thumbprint) — what `requireAgentForEngineEvents` / `requireAgent` check today.
Base URL: `JobsFeed:BackendUrlOverride`, else enrolled `ApiBaseUrl`, else derived from the enrolled WebSocket URL
(same rules as `ControlPlaneAddress`). The Control Agent's own `Backup:ApiBaseUrl` override in its appsettings is
NOT seen by the Watchdog — set `JobsFeed:BackendUrlOverride` on servers that use it. Not enrolled → idle, one log line.
The credential is never logged.

## Configuration (`appsettings.json` → `JobsFeed`)

| Key | Default | |
|---|---|---|
| `Enabled` | `true` | off = Watchdog exactly as before |
| `ControlAgentDataDirectory` | `C:\ProgramData\CloudOrc\ControlAgent` | enrollment.dat, state\agent-state.db, provisioning\provisioning.db |
| `BackendUrlOverride` | empty | see above |
| `AllowInsecureHttp` | `false` | allow http:// (dev) |
| `BackupAgentServiceName` | `CloudOrcBackupAgent` | |
| `HeartbeatIntervalSeconds` | 10 | |
| `RelayCheckIntervalSeconds` | 5 | |
| `RelayAfterSeconds` | 5 | outbox age before the Watchdog relays |
| `RelayEnabled` | `true` | |
| `StuckStepMinutes` | 5 | |
| `StuckStepMinutesByKind` | `{}` | per step kind |
| `StuckReportRepeatMinutes` | 5 | |
| `SendStuckEvents` | `true` | heartbeat flag is always sent |
| `DiagnosePollSeconds` | 10 | |
| `DiagnoseCheckTimeoutSeconds` | 20 | |
| `NotFoundBackoffMinutes` | 10 | |
| `HttpTimeoutSeconds` | 15 | |

New package references in the Watchdog: `Microsoft.Data.Sqlite` (native e_sqlite3 is published in the
WatchdogAgent folder), `System.Security.Cryptography.ProtectedData`, `System.Diagnostics.EventLog`.

## What the backend must provide

1. `POST /api/v1/ops-jobs/agent/heartbeat` — agent auth like `requireAgentForEngineEvents` (Bearer + mTLS when
   `BACKUP_V2_REQUIRE_MTLS=1`), server = the agent's endpoint; any 2xx = accepted. Tolerate the extra fields
   `runningJobs[].state/stuck/stuckReason`.
2. `GET /api/v1/ops-jobs/agent/diagnose-requests` — same auth, only this server's open requests.
3. `POST /api/v1/ops-jobs/agent/diagnose-requests/:id/result` — same auth; 2xx or 409 = stored. 400/403/410/422 make
   the Watchdog drop that result. A request should stop being listed once its result is stored.
4. Engine events endpoint (existing): nothing required. Optional: `provisioning_engine_events` stores only
   `(event_id, job_id, sequence, type)`, so the `job.stuck` message is not kept — store `message` for
   `type = 'job.stuck'` (or use the heartbeat's `stuckReason`) if the page should show the reason. Note that each
   `job.stuck` event also sets `last_event_at = now()` on the job (≤ once per 5 min).
5. Until 1–3 exist every server's Watchdog sends one heartbeat and one diagnose poll per 10 minutes (404) — harmless.

## Not tested (needs a real server)

Only unit tests ran on the dev PC (not as SYSTEM, no Control Agent service installed, no backend). Not verified:
- reading the real `enrollment.dat` / `agent-state.db` / `provisioning.db` as SYSTEM while the Control Agent runs
  (WAL read-only open next to the live writer; a WAL file left by a stopped agent);
- the backend accepting the Watchdog's requests (Bearer, mTLS certificate selection), and the `job.stuck` event
  end to end; the ops-jobs routes do not exist yet;
- relay timing against a real broken Control Agent connection;
- the Backup Agent PID/version lookup on a server with the Backup Agent installed;
- `localUser` / `localGroup` / `pathAccess` against real CC_ groups and Tally folders, localized Windows, Server 2012/2016;
- `eventLog` as SYSTEM on servers with large logs (time per query);
- packaging / updater rollout of the new Watchdog files.
