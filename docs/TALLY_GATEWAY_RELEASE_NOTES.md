# Tally gateway fix: release notes (agent 1.6.30, proposed)

Date: 2026-12-21. Scope: CloudOrc Control Agent, profile TallyLocal and server profile (typed command `tally.http.post`).
Status: code complete and unit-tested. Not yet committed, tagged or built as an installer.

## 1. Root cause of the 2026-12-21 outage

**The hang is not in the agent. It comes from the request the API sends.** Every failing `TALLY_DATA_PULL`
was a **JSON** request: `Content-Type: application/json`, `svExportFormat = jsonex`, and an inline TDL collection
filtered by a `System`/`Formulae` definition. TallyPrime never answers that request: it sends no status line
and no headers, and keeps the socket open (CLOSE_WAIT). The agent then reported the truth: no answer in 120 s.

Evidence:

| Check | Result |
|---|---|
| `server_agent_commands` for the PC, 2026-12-21 | Each pull = company list (XML, 2–60 ms, OK), then 100 ms later the data request (JSON) → `TALLY_TIMEOUT` after exactly 120 s. **All 12 failures are JSON exports.** The JSON *import* at 07:15:53 succeeded in 305 ms. No other call was in flight on the port at the time. |
| Exact failing JSON bodies + headers, replayed with **plain curl** against TallyPrime on a test PC | No answer in 25 s. The same pulls as **XML** (`buildPullPageRequestXml`) answer in **~3 ms**. |
| Bisecting the JSON | A JSON TDL collection without a `Filter` answers in 2 ms. Adding the `Formulae` definition + `Filter` → no answer. Putting the formulae first or in their own `tdlmessage` entry still hangs with the real bodies. An **XML** request whose `Filter` names an undefined formula hangs in the same way. So TallyPrime does not resolve the JSON-defined formula, hits a TDL error and blocks. |
| After one such JSON request | Tally often (not always) also stops answering every **TDL-filtered XML** request until TallyPrime is restarted, while the built-in "List of Companies" still answers in 3 ms. **That is why the probe and inventory stayed HEALTHY and Udit's direct "List of Ledgers" test was fast.** |

Hypotheses from the brief:

| # | Hypothesis | Verdict |
|---|---|---|
| 1 | Chunked body / no Content-Length | Ruled out: the old path sent `ByteArrayContent` (known length); curl with Content-Length hangs the same way. |
| 2 | `Expect: 100-continue` | Ruled out: not sent for `ByteArrayContent` by SocketsHttpHandler; curl without Expect hangs the same way. |
| 3 | Keep-alive / stale pooled socket | Ruled out as the cause: Tally answers correctly on a reused connection even after 70 s idle. (The new transport uses a new connection + `Connection: close` anyway.) |
| 4 | Leaked per-port slot | Ruled out: release was already in `finally`, and a gate wait was reported as `TALLY_BUSY`, never `TALLY_TIMEOUT`. No call was in flight when each data request started. |
| 5 | Wrong host/port | Ruled out: same 127.0.0.1:9000 path answered the company list 100 ms before each failure. |
| 6 | Encoding | Ruled out: the JSON bodies are pure ASCII. |
| 7 | Tally modal dialog / busy | **Partly the mechanism:** the JSON TDL request puts TallyPrime into a blocked TDL-error state for filtered requests. It is caused by the request, not by the user. |
| 8 | Watchdog / service restarts | Not the cause of the timeouts. A separate, real bug was found and fixed: a `COMMAND_RESULT` that was ready while the WebSocket was reconnecting could be dropped (see 2.7). The earlier `Agent is not connected` / `NOT_DELIVERED` push failures fit that pattern and a backend restart. |

**Fix that makes the pulls work: in the API, send `TALLY_DATA_PULL` as XML (or JSON without
`Filter`/`Formulae`, filtering AlterIDs on the API side).** See section 6. No agent change can make TallyPrime answer
a request it swallows. This release makes the agent report it in seconds, with the right reason.

## 2. What changed in the agent

1. **New HTTP path** (`TallyWire.cs`, `TallySocketTransport`): raw HTTP/1.1 socket on 127.0.0.1 (IPv4). One new
   connection per call, `Connection: close`, explicit `Content-Length`, never chunked, never `Expect`, no BOM added,
   no proxy, redirects or credentials. The response is read by Content-Length, chunked, or until close; it is capped
   at `maxResponseBytes` (`truncated:true`) and returned undecoded (UTF-16 LE + BOM passes through).
   `bodySha256` = hash of the decoded bytes. gzip is applied only when `acceptEncoding:'gzip'` was sent and the body
   is ≥ 1 KiB.
2. **Timeouts per phase:** connect 5 s → `TALLY_UNREACHABLE` / `connect`. After connect, `send` / `first_byte` /
   `read` share the `timeoutSec` budget → `TALLY_TIMEOUT`. The total never goes past `expiresAt`.
3. **Per-port gate** (`TallyHttpGateway`): one gate per (127.0.0.1, port), `PortConcurrency` 1 (1–2). It is released
   exactly once on every path. The queue wait is ≤ min(30 s, time left to `expiresAt`) → `TALLY_BUSY`, phase
   `queue`: "Another Tally request is still running on port 9000 (started 12s ago, command <id>)".
   **Stuck-call watchdog:** a call past `timeoutSec + StuckGraceSec` gets its socket closed and its gate released,
   and `STUCK_CALL_ABORTED` is logged.
4. **Ping + company check:** before a company-scoped request, if the port had no success for `PingBeforeDataSec`
   (or the inventory says the company is closed), the agent sends a 5 s "List of Companies":
   * no answer → `TALLY_TIMEOUT`, phase `ping`, detail `TALLY_NOT_RESPONDING`, message "TallyPrime is not
     responding — it may be showing a dialog box; bring Tally to the front and close the dialog".
   * company not in the list → `AGENT_ERROR`, detail `COMPANY_NOT_LOADED`, "Company '<name>' is not open in
     TallyPrime" (measured: 3–150 ms). Nothing is sent.
   * ping answers but the request does not → `TALLY_TIMEOUT`, detail `REQUEST_NOT_ANSWERED`, `pingOk:true`,
     `companyLoaded`, with a message that says TallyPrime is running but stuck on this request.
5. **Exact error reporting** (capability `tally.http.post.diag@1`, all fields optional and additive):
   `error.phase`, `error.detail`, `error.company`, `error.companyLoaded`, `error.pingOk`, plus `latencyMs`,
   `queueWaitMs`, `bytesSent`, `bytesReceived`, `port`, `inFlight`, `agentVersion`, and `timings`
   {queueMs, pingMs, connectMs, sendMs, firstByteMs, readMs}. Validation refusals carry phase `queue` (nothing sent).
   The v1 result of an older reader is unchanged (unit-tested JSON shape).
6. **Readable log:** `%ProgramData%\CloudOrc\ControlAgent\logs\tally-gateway-YYYYMMDD.log`, one JSON line per
   command (and per refusal / stuck abort / failed inventory call). It never contains bodies, tokens or signatures:
   only the body length and SHA-256. Rotated daily, kept 14 days, 50 MB per file (then `-1`, `-2`, …). Users get
   **read** on these files and list-only on the folder; `controlagent-*.log` stay admin-only. New typed command
   **`agent.logs.tail`** (`agent.logs.tail@1`, allowlisted to `tally-gateway`, 1–200 lines).
7. **No lost results on reconnect:** the WebSocket send loop now peeks → sends → commits. A result that was ready
   during a reconnect is sent after it (same `commandId`; the API dedups). A message that fails 3 times is dropped
   with a warning, so it can never block heartbeats.
8. **Watchdog** does not restart the Control Agent while a Tally call is inside its limit + grace (new health
   fields `tallyCallsInFlight`, `tallyCallProtectedUntil`; kept when the health pipe stops answering).
9. **Ports / inventory:** the allowlist (configured ∪ discovered) is logged on start and on every change, and is
   re-scanned every 5 min plus on demand. Each inventory instance now reports `productVersion` and `answersXml`.
   The probe, inventory and data commands all use the same transport.

## 3. Settings (`appsettings.json`, section `TallyGateway`)

| Setting | Default | Meaning |
|---|---|---|
| `PortConcurrency` | 1 | Calls per port (1–2). Old name `MaxConcurrentPerPort` still read. |
| `ConnectTimeoutSec` | 5 | TCP connect budget. Old name `ConnectTimeoutSeconds` still read. |
| `PingBeforeDataSec` | 60 | Ping before a company request after this idle time; 0 = off. |
| `StuckGraceSec` | 15 | Grace after `timeoutSec` before the watchdog aborts a call. |
| `LogsReadableByUsers` | true | Users may read `tally-gateway-*.log`. |
| `QueueWaitMaxSec` | 30 | Longest gate wait (also bounded by `expiresAt`). |
| `Enabled` | true | **Rollback switch:** `false` = no capability advertised, no handler. |

## 4. Test results

* Unit tests: **ControlAgent 712/712, Watchdog 120/120 pass.** New coverage (`TallyGatewayDiagTests.cs`,
  `TallyCallProtectionTests.cs`): exact request bytes (Content-Length, no chunked, no Expect, `Connection: close`,
  new connection each call); fake Tally (a) no Content-Length + close, (b) never answers, (c) 1 byte/s,
  (d) refuses chunked, (e) keep-alive held open; per-phase codes; closed connection; UTF-16 passthrough;
  truncation with and without Content-Length; gzip ≥ 1 KiB keeps diagnostics; gate released on success /
  connect failure / closed / bad response / timeout / cancel / exception / agent stop / expiry while queued;
  `TALLY_BUSY` names the holder; stuck-call abort with a transport that ignores cancellation; ping /
  `COMPANY_NOT_LOADED` < 1 s / dialog message / ping-OK-but-no-answer; company read from XML and JSON; log content,
  rotation, retention, Users-read ACL; `agent.logs.tail` allowlist; send-queue peek/commit; watchdog defer rule.
* Real TallyPrime on a test PC (EDU mode, **no company could be loaded there**, so the full-data cases still have to
  run on Udit's PC):

| Case | Result |
|---|---|
| XML GROUP / VOUCHER_TYPE / LEDGER pull, company not open | `AGENT_ERROR` / `COMPANY_NOT_LOADED` in 151 / 6 / 3 ms; nothing sent |
| Same pulls, ping off | HTTP 200 in 11 / 3 / 3 ms |
| 5 parallel LEDGER pulls | 5/5 OK, 0 timeouts, queued (waits 0, 2, 6, 8, 14 ms), 23 ms total |
| JSON GROUP pull exactly as sent on 12-21 | `TALLY_TIMEOUT` / `first_byte` / `REQUEST_NOT_ANSWERED`, true message |
| Filtered XML right after that JSON | also hangs (Tally blocked) → `TALLY_TIMEOUT` / `first_byte` |
| Tally closed | `TALLY_UNREACHABLE` / `connect` in 1.1 s |
| Log | one JSON line per command, phase timings, `BUILTIN\Users:(R)` on the file |

**Still to run on Udit's PC after the API switches pulls to XML (acceptance 1, 2, 4, 6, 7):** FULL pulls for "Udit
Company" and "Test Company" back-to-back and 5 in parallel; a sales voucher push + verify; a real Tally dialog open;
diagnostics online in the portal.

## 5. Not in this release

* HMAC key distribution and Ed25519 signing (allowed to defer, §9).
* Installer `CloudOrcTallySetup.exe` and version: CI builds both from the release tag. Proposed tag `uat-v1.6.30`
  (installed: 1.6.29). Not tagged yet.

## 6. Needed on the API side (hand to the CloudOrc team)

1. **Blocking: switch `TALLY_DATA_PULL` to XML** for masters (and vouchers) — `buildPullPageRequestXml` already
   exists and answers in ms. Or keep JSON but drop `Filter` + `System:Formulae` and filter AlterIDs in the API.
   Check `tally.sync.pullRequest.seed.formats.js` (the JSON seed templates) and any Request Studio templates that
   put a `Formulae` system definition in JSON.
2. After that change, ask the user to **restart TallyPrime on the PC once** (it may still be blocked by the last
   JSON request). Then reset the circuit `resource:<pc>:9000` (`POST /connections/:id/circuit/reset`, with a
   reason) and re-queue the 4 RETRY_WAIT + 2 QUEUED pulls. Review the 81 dead-letter deliveries before any resend.
3. **LOCAL_AGENT diagnostics show offline:** `agent_endpoints.last_seen_at` for this PC is fresh (08:53:32Z on
   12-21, state `active`, agent 1.6.29). So the agent updates it; `GET /connections/:id/diagnostics` reads the wrong
   table (`servers`) for `transport = LOCAL_AGENT`. API-only fix; the agent sends nothing new for it.
4. **Map the new result fields:** treat `TALLY_BUSY` (phase `queue`) as "not sent", never as a transport failure
   for the circuit breaker. Today `parseTypedResult` throws `AGENT_COMMAND_FAILED` for it. Show `error.phase`,
   `COMPANY_NOT_LOADED`, the dialog message and `REQUEST_NOT_ANSWERED` to the user. When `tally.http.post.diag@1`
   is advertised, show `queueWaitMs` / `timings` in job details. Add `agent.logs.tail` to the diagnostics page.
5. Optional: count `REQUEST_NOT_ANSWERED` with `pingOk:true` as "the request is bad / Tally stuck on it", not as
   "Tally unreachable". Retrying the same request only keeps TallyPrime blocked.
