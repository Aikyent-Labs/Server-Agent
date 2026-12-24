# CloudOrc Tally Agent 1.6.30: upgrade note

**What changed.** Tally data commands now fail fast and say why:
- Tally closed: "could not connect", in about 5 s or less.
- Tally frozen: "may be showing a dialog box", in about 5 s.
- Company not open: "Company 'X' is not open in TallyPrime", in under 1 s.
- Another request still running: "Another Tally request is still running…", which is not counted as a Tally failure.

Each request uses a fresh connection to Tally. The agent never waits forever: a stuck call is aborted 15 s after
its limit. A result that is ready while the internet connection drops is sent after reconnect instead of being lost.
The watchdog no longer restarts the agent in the middle of a Tally call.

**Install.** Run the new `CloudOrcTallySetup.exe` over the old one. No token or settings change is needed; existing
settings keep working.

**New settings** (optional, `C:\Program Files\CloudOrc\Agents\ControlAgent\appsettings.json`, section `TallyGateway`):
`PortConcurrency` (1), `ConnectTimeoutSec` (5), `PingBeforeDataSec` (60), `StuckGraceSec` (15),
`LogsReadableByUsers` (true). Restart the service `CloudOrcControlAgent` after a change.

**Reading the log.** Any Windows user (no admin needed) can open
`C:\ProgramData\CloudOrc\ControlAgent\logs\tally-gateway-YYYYMMDD.log` (paste the path into Notepad or Explorer's
address bar). Each line is one Tally request in JSON:
- `result`: `OK` or the error code.
- `phase`: where it stopped (`queue`, `ping`, `connect`, `send`, `first_byte`, `read`).
- Timings in ms: `queueWaitMs`, `connectMs`, `firstByteMs`, `readMs`.
- `company`, `port`, and `message`.

Request and response contents are never written. Support can also read the last 200 lines remotely
(`agent.logs.tail`).

**Roll back.** Set `"TallyGateway": { "Enabled": false }` and restart `CloudOrcControlAgent`. The PC then stops
offering Tally commands. Or reinstall the previous `CloudOrcTallySetup.exe` (1.6.29).
