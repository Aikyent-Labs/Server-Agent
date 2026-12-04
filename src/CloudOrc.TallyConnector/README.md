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

## Configuration (`TallyConnector` section)

| Key | Default | Meaning |
|---|---|---|
| `ApiBaseUrl` | – | CloudOrc API base URL, `https://` required |
| `DevelopmentAllowInsecureHttp` | `false` | allow `http://` (local testing only) |
| `ActivationCode` | empty | optional one-time activation code |
| `TallyHost` / `TallyPort` | `127.0.0.1` / `9000` | Tally HTTP server |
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
queue depth, version → enabled events, company, poll interval) → for each watched company, vouchers with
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
