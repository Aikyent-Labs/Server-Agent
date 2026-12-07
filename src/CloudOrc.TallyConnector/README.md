# CloudOrc Tally Connector (WhatsApp, Phase 1)

Windows Worker Service that watches a local Tally (TallyPrime / ERP 9) over its HTTP XML port and
sends **voucher events** to CloudOrc so CloudOrc can send WhatsApp messages
(spec CO-MOD-COM-WA-001 v2.1 §11). It only **reads** from Tally and never writes to it.

| Tally voucher (incl. user types under it) | Event |
|---|---|
| Sales | `tally.sales_invoice.created.v1` |
| Receipt | `tally.receipt.recorded.v1` |
| Sales Order | `tally.sales_order.created.v1` |
| Delivery Note | `tally.delivery_note.created.v1` |
| Credit Note | `tally.credit_note.created.v1` |

CloudOrc decides which events are switched on, and which company is watched (heartbeat response).

## Requirements

- Windows 10/11 or Server 2016+, .NET 10 runtime (or a self-contained publish).
- Tally running on the same machine with the HTTP server on (F1 Help > Settings > Connectivity >
  "TallyPrime acts as" = Server / Both, port default **9000**) and the company loaded.
- Outbound HTTPS to the CloudOrc API.

## Install

```powershell
dotnet publish src\CloudOrc.TallyConnector -c Release -r win-x64 --self-contained -o "C:\Program Files\CloudOrc\TallyConnector"
```

Edit `appsettings.json` next to the exe (at least `ApiBaseUrl`), then, **as Administrator**:

```powershell
cd "C:\Program Files\CloudOrc\TallyConnector"
.\CloudOrc.TallyConnector.exe --activate WATC-XXXX-XXXX     # code from CloudOrc > WhatsApp > Tally Connector
sc.exe create CloudOrcTallyConnector binPath= "\"C:\Program Files\CloudOrc\TallyConnector\CloudOrc.TallyConnector.exe\"" start= delayed-auto
sc.exe start CloudOrcTallyConnector
```

`--activate` exits with 0 = activated, 2 = bad code format, 3 = code rejected (used / expired),
4 = CloudOrc unreachable. Instead of the CLI, `TallyConnector:ActivationCode` can be set in the config;
the service redeems it once on start-up.

To run in a console (testing): `.\CloudOrc.TallyConnector.exe` (Ctrl+C stops it).
`--version` prints the version.

**Re-activation:** if CloudOrc answers 401 (connector revoked / credential rotated), sending stops and the
log says `re-activation required`. Run `--activate` with a new code; the running service picks up the new
credential within a minute (no restart needed). Queued events are kept and sent afterwards.

## CloudOrc hosted servers ("Connect Tally", one connector per subscription)

On a CloudOrc (TSplus) server the customer has no admin rights. A customer can have several subscriptions, on one
server or on different servers, each with its own workspace folder, Windows users and Tally. On these servers the
**CloudOrc Server Agent runs this connector itself**, one per subscription, inside its own process: these source files
are linked into `CloudOrc.ControlAgent` (`Tally/TallyHostManager.cs`, services from `ConnectorServices.cs`). Nothing is
downloaded and no separate service is installed. The portal (**WhatsApp > Notifications > Connect Tally**) sends the
signed typed command `tally.subscription.apply` and the agent answers within seconds: activated and running, or the
reason (activation refused, CloudOrc not reachable, bad parameters). `tally.subscription.remove` stops it. The agent
advertises `tally.hosted.v1`; `Tally:Enabled=false` in the agent's appsettings switches the module off. Per subscription:

- state `C:\ProgramData\CloudOrc\TallyConnector\s-<sub8>\` (own credential, outbox); the agent keeps the list of its
  connectors in `C:\ProgramData\CloudOrc\TallyConnector\agent-subscriptions.json` (no secrets) and starts them again
  after a restart;
- a free port on that server (9101, 9102, ...) written to the subscription's own `tally.ini` (`Client Server=Both`,
  `ServerPort`), backup `tally.ini.cloudorc-bak` (restored on Remove). The tally.ini is the recorded Tally install of the
  subscription, else the first `tally.ini` next to a `tally.exe` in the subscription's folder.
- Older installs (a separate `CloudOrcTally_<sub8>` Windows service and binaries under
  `C:\Program Files\CloudOrc\TallyConnector`) are taken over: the agent stops and deletes the old service, keeps the same
  state folder (same credential and outbox - nothing is sent twice) and deletes the old binaries once no old service is
  left. The backend maintenance does this by itself once the server's agent advertises `tally.hosted.v1`.
- Each subscription has its own event settings and its own Tally companies - one Tally can hold several companies and
  the customer ticks the ones that send. The heartbeat answer carries `companyGuids` (every chosen company; empty =
  every open company); `companyGuid` is still sent for connectors before 1.1 (the single chosen company, else none -
  they then read every open company and the backend ignores events of companies not chosen). A subscription that is
  no longer active gets all events switched off at its next heartbeat; the backend maintenance removes its connector.

`TallyWindowsUsers` (the subscription's Windows users, refreshed by the heartbeat) turns on discovery: each poll the
connector finds the Tally running in those users' sessions and the port it listens on, so it also works before Tally
was restarted with its new port. The heartbeat reports `tallyIssue` (`TALLY_NOT_OPEN`, `TALLY_PORT_OFF`,
`TALLY_PORT_USED_BY_OTHER_USER`, `TALLY_NOT_REACHABLE`), shown in plain words in the portal.

The standalone exe (this project) is for a customer's own computer only (manual install with an activation code).

## Configuration (`TallyConnector` section)

| Key | Default | Meaning |
|---|---|---|
| `ApiBaseUrl` | – | CloudOrc API base URL, `https://` required |
| `DevelopmentAllowInsecureHttp` | `false` | allow `http://` (local testing only) |
| `ActivationCode` | empty | optional one-time activation code |
| `TallyHost` / `TallyPort` | `127.0.0.1` / `9000` | Tally HTTP server (with `TallyWindowsUsers`: preferred port) |
| `TallyWindowsUsers` | empty | hosted server: customer's Windows users whose Tally is read (port found automatically) |
| `TallyTimeoutSeconds` | `30` | per Tally request |
| `PollIntervalSeconds` | `60` | poll interval; the server's `pollSeconds` overrides it (15–3600) |
| `LookbackDays` | `30` | voucher date window (vouchers dated earlier are not seen) |
| `BackfillOnFirstRun` | `false` | `false`: existing vouchers are baselined, only new ones are sent |
| `PdfExportFolder` | empty | folder where Tally exports invoice PDFs (optional, see below) |
| `StateDirectory` | `%ProgramData%\CloudOrc\TallyConnector\state` | state, credential, logs |
| `OutboxMaxRows` / `OutboxMaxAgeDays` | `10000` / `14` | local queue caps (oldest dropped with a warning) |
| `EventBatchSize` | `50` | events per request (max 50) |
| `DefaultCountryCode` | `91` | country code for 10-digit numbers |

Overrides: `{StateDirectory}\connector.settings.json` (same JSON shape) and command line
(`--TallyConnector:TallyPort=9001`).

## Files in the state folder

ACL is reduced to SYSTEM + Administrators when running elevated.

- `credential.dat` – connector credential, DPAPI (LocalMachine) encrypted. Never logged.
- `connector.json` – connector id + organisation name (not secret).
- `tallyconnector.db` – SQLite (WAL, synchronous=FULL): outbox, AlterID watermarks, emitted keys.
- `logs\tallyconnector-YYYYMMDD.log` – 14 days. Phone numbers are masked (last 2 digits only).

## How it works

Every poll: Tally company list → `POST /api/v1/wa-connector/heartbeat` (companies, Tally reachable,
queue depth, version → enabled events, companies, poll interval) → for each watched company, vouchers with
`AlterID > last seen` (per company + event type) are exported, mapped to events and written to the local
outbox **before** anything is sent. A separate dispatcher sends them in batches of ≤50 to
`POST /api/v1/wa-connector/events`, with exponential backoff (5 s → 15 min) while offline and
`Retry-After` honoured for 429/503.

- **Idempotency key** `tally:{connectorId}:{companyGuid}:{voucherGuid}:{eventType}`. An edited / re-saved
  voucher (same GUID, higher AlterID) never creates a second event; the key ledger is kept 400 days.
- **First run** (or an event type newly switched on): the watermark starts at the company's current
  AlterID, so history is not sent (unless `BackfillOnFirstRun`).
- **Company restored from backup** (AlterID went down): watermarks re-baseline; already emitted
  vouchers are still suppressed.
- **Party sync** (data quality): on first run and once a day,
  `POST /api/v1/wa-connector/parties` with all Sundry Debtor/Creditor ledgers `{ name, mobile }`
  (≤5,000 per request).
- **PDF (optional)**: when `PdfExportFolder` is set, the connector looks for `*.pdf` whose name contains
  the voucher number (e.g. `INV-1048 Acme.pdf`; `/` in numbers may appear as `-`/`_`), written within 10
  minutes, ≤5 MB, uploads it to `POST /api/v1/wa-connector/documents` and adds `documentRef` to the event.
  If none is found within 2 polls the event is sent without it.

## What data leaves the machine

Only these fields, only to the configured CloudOrc API:

- **Events:** event type, idempotency key, company GUID, voucher GUID, AlterID, detection time, and
  `partyName`, `partyMobile` (E.164, or null if missing/invalid), `voucherNumber`, `voucherDate`,
  `amount` (party total), `currency` (INR), `dueDate` (if a bill credit period exists),
  `documentRef` (only if a PDF was uploaded).
- **Heartbeat:** loaded company names + GUIDs, Tally reachable yes/no, queue depth, connector version.
- **Party sync:** party ledger names + mobile numbers (normalized, or the raw text when invalid).
- **Documents:** only the matched invoice PDF, and only when `PdfExportFolder` is configured.
- **Activation:** activation code, machine name, connector version.

Nothing else is sent: no item lines, non-party ledger entries, narration, GSTIN, addresses, balances
or Tally licence data. (A voucher's ledger entries are read locally only to find the party line and its
credit period. Item lines, narration, GSTIN and addresses are not even requested from Tally.)
