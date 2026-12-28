using System.Globalization;
using System.Text.Json;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static CloudOrc.TallyConnector.State.ConnectorStateDatabase;

namespace CloudOrc.TallyConnector.State;

/// <summary>Watermarks, emitted-key ledger, durable outbox and small key/value state.</summary>
public sealed class ConnectorStore(ConnectorStateDatabase db, IOptions<TallyConnectorOptions> options, ILogger<ConnectorStore> logger)
{
    /// <summary>Sent / rejected rows are kept this long for diagnostics, then deleted (dedupe lives in "emitted").</summary>
    public static readonly TimeSpan FinishedRetention = TimeSpan.FromDays(2);

    /// <summary>Emitted keys are kept this long - an alteration of a voucher older than this could re-emit.</summary>
    public static readonly TimeSpan EmittedRetention = TimeSpan.FromDays(400);

    // ------------------------------------------------------------------ kv

    public string? GetValue(string key) => db.Run(c =>
    {
        using var cmd = Command(c, "SELECT value FROM kv WHERE key = $k", null, ("$k", key));
        return cmd.ExecuteScalar() as string;
    });

    public void SetValue(string key, string value) => db.Run(c =>
    {
        using var cmd = Command(c, "INSERT INTO kv(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", null, ("$k", key), ("$v", value));
        return cmd.ExecuteNonQuery();
    });

    // ------------------------------------------------------------------ watermarks

    public IReadOnlyDictionary<string, long> GetWatermarks(string companyGuid) => db.Run(c =>
    {
        using var cmd = Command(c, "SELECT event_type, last_alter_id FROM watermarks WHERE company_guid = $c", null, ("$c", companyGuid));
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        while (r.Read())
        {
            d[r.GetString(0)] = r.GetInt64(1);
        }

        return (IReadOnlyDictionary<string, long>)d;
    });

    public void SetWatermarks(string companyGuid, IReadOnlyDictionary<string, long> watermarks, DateTimeOffset now) =>
        db.InTransaction((c, t) => WriteWatermarks(c, t, companyGuid, watermarks, now));

    /// <summary>Forget watermarks of event types that are no longer enabled (re-enabling baselines again).</summary>
    public void RemoveWatermarksExcept(string companyGuid, IReadOnlySet<string> keepEventTypes) => db.InTransaction((c, t) =>
    {
        using var select = Command(c, "SELECT event_type FROM watermarks WHERE company_guid = $c", t, ("$c", companyGuid));
        var stale = new List<string>();
        using (var r = select.ExecuteReader())
        {
            while (r.Read())
            {
                if (!keepEventTypes.Contains(r.GetString(0)))
                {
                    stale.Add(r.GetString(0));
                }
            }
        }

        foreach (var eventType in stale)
        {
            using var delete = Command(c, "DELETE FROM watermarks WHERE company_guid = $c AND event_type = $e", t, ("$c", companyGuid), ("$e", eventType));
            delete.ExecuteNonQuery();
        }
    });

    // ------------------------------------------------------------------ detection commit

    /// <summary>
    /// Persists newly detected events and the advanced watermarks in ONE transaction (crash-safe: either
    /// both or neither). An event whose idempotency key was emitted before (voucher altered / re-saved) is
    /// skipped. Returns the events actually enqueued.
    /// </summary>
    public IReadOnlyList<DetectedEvent> CommitDetection(
        string companyGuid,
        IReadOnlyList<DetectedEvent> events,
        IReadOnlyDictionary<string, long> watermarks,
        bool awaitPdf,
        DateTimeOffset now) =>
        CommitDetection(companyGuid, events, watermarks, _ => awaitPdf, now);

    /// <summary>As above; <paramref name="awaitPdf"/> decides per event whether it first waits for its PDF.</summary>
    public IReadOnlyList<DetectedEvent> CommitDetection(
        string companyGuid,
        IReadOnlyList<DetectedEvent> events,
        IReadOnlyDictionary<string, long> watermarks,
        Func<DetectedEvent, bool> awaitPdf,
        DateTimeOffset now)
    {
        var enqueued = db.InTransaction((c, t) =>
        {
            var added = new List<DetectedEvent>();
            foreach (var e in events)
            {
                using var mark = Command(c,
                    "INSERT OR IGNORE INTO emitted(idempotency_key, company_guid, voucher_guid, event_type, alter_id, emitted_at) VALUES($k, $c, $v, $e, $a, $t)",
                    t, ("$k", e.IdempotencyKey), ("$c", e.CompanyGuid), ("$v", e.VoucherGuid), ("$e", e.EventType), ("$a", e.AlterId), ("$t", Timestamp(now)));
                if (mark.ExecuteNonQuery() == 0)
                {
                    continue;
                }

                var state = awaitPdf(e) && !string.IsNullOrEmpty(e.Payload.VoucherNumber) ? OutboxStates.AwaitingPdf : OutboxStates.Ready;
                using var insert = Command(c, """
                    INSERT INTO outbox(idempotency_key, event_type, company_guid, voucher_guid, alter_id, occurred_at, voucher_number,
                                       payload_json, state, next_attempt_at, created_at)
                    VALUES($k, $e, $c, $v, $a, $o, $n, $p, $s, $t, $t)
                    """, t,
                    ("$k", e.IdempotencyKey), ("$e", e.EventType), ("$c", e.CompanyGuid), ("$v", e.VoucherGuid), ("$a", e.AlterId),
                    ("$o", Timestamp(e.OccurredAt)), ("$n", e.Payload.VoucherNumber),
                    ("$p", JsonSerializer.Serialize(e.Payload with { DocumentRef = null }, ConnectorJson.Options)), ("$s", state), ("$t", Timestamp(now)));
                insert.ExecuteNonQuery();
                added.Add(e);
            }

            WriteWatermarks(c, t, companyGuid, watermarks, now);
            return added;
        });

        EnforceCaps(now);
        return enqueued;
    }

    // ------------------------------------------------------------------ outbox

    public int QueueDepth() => db.Run(c =>
    {
        using var cmd = Command(c, "SELECT COUNT(*) FROM outbox WHERE state IN ('awaiting_pdf', 'ready')");
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    });

    public IReadOnlyList<OutboxRow> ReadyBatch(DateTimeOffset now, int limit) =>
        Query("WHERE state = 'ready' AND next_attempt_at <= $now ORDER BY seq LIMIT $limit", ("$now", Timestamp(now)), ("$limit", limit));

    public IReadOnlyList<OutboxRow> AwaitingPdf() =>
        Query("WHERE state = 'awaiting_pdf' ORDER BY seq LIMIT 200");

    public OutboxRow? Get(string idempotencyKey) =>
        Query("WHERE idempotency_key = $k", ("$k", idempotencyKey)).FirstOrDefault();

    public IReadOnlyList<OutboxRow> All() => Query("ORDER BY seq");

    public void MarkSent(IEnumerable<(long Seq, string ServerStatus)> results, DateTimeOffset now) => db.InTransaction((c, t) =>
    {
        foreach (var (seq, status) in results)
        {
            using var cmd = Command(c, "UPDATE outbox SET state = 'sent', server_status = $s, sent_at = $t, last_error = NULL WHERE seq = $q", t,
                ("$s", status), ("$t", Timestamp(now)), ("$q", seq));
            cmd.ExecuteNonQuery();
        }
    });

    public void MarkRejected(IEnumerable<long> seqs, string serverStatus, DateTimeOffset now) => db.InTransaction((c, t) =>
    {
        foreach (var seq in seqs)
        {
            using var cmd = Command(c, "UPDATE outbox SET state = 'rejected', server_status = $s, sent_at = $t WHERE seq = $q", t,
                ("$s", serverStatus), ("$t", Timestamp(now)), ("$q", seq));
            cmd.ExecuteNonQuery();
        }
    });

    public void ScheduleRetry(IEnumerable<long> seqs, DateTimeOffset nextAttemptAt, string error) => db.InTransaction((c, t) =>
    {
        foreach (var seq in seqs)
        {
            using var cmd = Command(c, "UPDATE outbox SET attempts = attempts + 1, next_attempt_at = $n, last_error = $e WHERE seq = $q", t,
                ("$n", Timestamp(nextAttemptAt)), ("$e", error.Length > 500 ? error[..500] : error), ("$q", seq));
            cmd.ExecuteNonQuery();
        }
    });

    /// <summary>PDF found and uploaded: attach the reference and release the event for sending.</summary>
    public void AttachDocument(long seq, string documentRef) => db.Run(c =>
    {
        using var cmd = Command(c, "UPDATE outbox SET document_ref = $d, state = 'ready' WHERE seq = $q AND state = 'awaiting_pdf'", null, ("$d", documentRef), ("$q", seq));
        return cmd.ExecuteNonQuery();
    });

    /// <summary>One more poll without a PDF; after <paramref name="maxPolls"/> the event is sent without one.</summary>
    public bool RecordPdfMiss(long seq, int maxPolls) => db.Run(c =>
    {
        using var cmd = Command(c, """
            UPDATE outbox SET pdf_polls = pdf_polls + 1,
                              state = CASE WHEN pdf_polls + 1 >= $max THEN 'ready' ELSE state END
            WHERE seq = $q AND state = 'awaiting_pdf'
            RETURNING state
            """, null, ("$max", maxPolls), ("$q", seq));
        return cmd.ExecuteScalar() as string == OutboxStates.Ready;
    });

    /// <summary>
    /// Bounds: unsent rows older than OutboxMaxAgeDays and the oldest unsent rows beyond OutboxMaxRows are
    /// dropped (logged as a warning); finished rows after 2 days; emitted keys after 400 days.
    /// </summary>
    public int EnforceCaps(DateTimeOffset now)
    {
        var o = options.Value;
        var maxRows = Math.Max(1, o.OutboxMaxRows);
        var maxAge = TimeSpan.FromDays(Math.Max(1, o.OutboxMaxAgeDays));
        var (byAge, byCount) = db.InTransaction((c, t) =>
        {
            using var age = Command(c, "DELETE FROM outbox WHERE state IN ('awaiting_pdf', 'ready') AND created_at < $cut", t, ("$cut", Timestamp(now - maxAge)));
            var a = age.ExecuteNonQuery();
            using var pending = Command(c, "SELECT COUNT(*) FROM outbox WHERE state IN ('awaiting_pdf', 'ready')", t);
            var excess = Convert.ToInt32(pending.ExecuteScalar(), CultureInfo.InvariantCulture) - maxRows;
            var n = 0;
            if (excess > 0)
            {
                using var count = Command(c, """
                    DELETE FROM outbox WHERE seq IN (
                        SELECT seq FROM outbox WHERE state IN ('awaiting_pdf', 'ready') ORDER BY seq LIMIT $excess)
                    """, t, ("$excess", excess));
                n = count.ExecuteNonQuery();
            }
            using var finished = Command(c, "DELETE FROM outbox WHERE state IN ('sent', 'rejected') AND sent_at < $cut", t, ("$cut", Timestamp(now - FinishedRetention)));
            finished.ExecuteNonQuery();
            using var emitted = Command(c, "DELETE FROM emitted WHERE emitted_at < $cut", t, ("$cut", Timestamp(now - EmittedRetention)));
            emitted.ExecuteNonQuery();
            return (a, n);
        });

        if (byAge > 0)
        {
            logger.LogWarning("Outbox: dropped {Count} unsent event(s) older than {Days} days.", byAge, maxAge.TotalDays);
        }

        if (byCount > 0)
        {
            logger.LogWarning("Outbox: dropped the {Count} oldest unsent event(s) - the queue is capped at {Max} rows.", byCount, maxRows);
        }

        return byAge + byCount;
    }

    // ------------------------------------------------------------------ helpers

    private static void WriteWatermarks(SqliteConnection c, SqliteTransaction t, string companyGuid, IReadOnlyDictionary<string, long> watermarks, DateTimeOffset now)
    {
        foreach (var (eventType, alterId) in watermarks)
        {
            using var cmd = Command(c, """
                INSERT INTO watermarks(company_guid, event_type, last_alter_id, updated_at) VALUES($c, $e, $a, $t)
                ON CONFLICT(company_guid, event_type) DO UPDATE SET last_alter_id = excluded.last_alter_id, updated_at = excluded.updated_at
                """, t, ("$c", companyGuid), ("$e", eventType), ("$a", alterId), ("$t", Timestamp(now)));
            cmd.ExecuteNonQuery();
        }
    }

    private IReadOnlyList<OutboxRow> Query(string where, params (string, object?)[] parameters) => db.Run(c =>
    {
        using var cmd = Command(c, $"""
            SELECT seq, idempotency_key, event_type, company_guid, voucher_guid, alter_id, occurred_at, voucher_number, payload_json,
                   document_ref, state, pdf_polls, attempts, next_attempt_at, server_status, created_at
            FROM outbox {where}
            """, null, parameters);
        using var r = cmd.ExecuteReader();
        var list = new List<OutboxRow>();
        while (r.Read())
        {
            list.Add(new OutboxRow(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
                ParseTimestamp(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8),
                r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.GetInt32(11), r.GetInt32(12),
                ParseTimestamp(r.GetString(13)), r.IsDBNull(14) ? null : r.GetString(14), ParseTimestamp(r.GetString(15))));
        }

        return (IReadOnlyList<OutboxRow>)list;
    });
}
