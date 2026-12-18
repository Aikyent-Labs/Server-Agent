using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.JobsFeed;

public sealed record ActiveStep(string StepKey, string Kind, string State, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt);

/// <summary>A provisioning job the Control Agent has accepted but not finished (queued or running).</summary>
public sealed record ActiveJob(
    string JobId,
    string State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    long LastSequence,
    IReadOnlyList<ActiveStep> Steps)
{
    public ActiveStep? RunningStep => Steps.FirstOrDefault(s => s.State == "running");

    /// <summary>Newest thing that produced an event: a step start/end, else the job start/accept.</summary>
    public DateTimeOffset LastActivityAt
    {
        get
        {
            var last = StartedAt ?? CreatedAt;
            foreach (var step in Steps)
            {
                if (step.StartedAt is { } s && s > last)
                {
                    last = s;
                }

                if (step.EndedAt is { } e && e > last)
                {
                    last = e;
                }
            }

            return last;
        }
    }
}

/// <summary>A provisioning engine event still waiting in the Control Agent's outbox (written before it is sent).</summary>
public sealed record PendingEngineEvent(long OutboxSequence, string EventId, string JobId, string Route, string Payload, DateTimeOffset CreatedAt);

public interface IControlAgentJobSource
{
    IReadOnlyList<ActiveJob> ReadActiveJobs();

    /// <summary>Undelivered, non-dead engine job events created at or before <paramref name="createdBefore"/>, oldest first.</summary>
    IReadOnlyList<PendingEngineEvent> ReadPendingEngineEvents(DateTimeOffset createdBefore, int limit);
}

/// <summary>
/// READ-ONLY view of the Control Agent's own durable state - nothing new is written by the Control Agent for this:
/// - provisioning\provisioning.db (ProvisioningStore): jobs + steps; a job row is durable before it runs;
/// - state\agent-state.db (OutboxStore): every engine event is inserted here BEFORE it is sent and deleted only
///   when the backend acknowledged it (2xx / 409). A row that is still there = not acknowledged.
/// Both are SQLite WAL files; a read-only second connection never blocks the Control Agent's writer.
/// Missing / older files simply give empty lists.
/// </summary>
public sealed class ControlAgentStateReader(IOptions<JobsFeedOptions> options, ILogger<ControlAgentStateReader> logger) : IControlAgentJobSource
{
    private const string EngineRoutePrefix = "api/v1/provisioning/agent/jobs/";
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    public IReadOnlyList<ActiveJob> ReadActiveJobs()
    {
        var path = options.Value.ProvisioningDatabasePath;
        return Query(path, connection =>
        {
            var jobs = new List<(string Id, string State, DateTimeOffset Created, DateTimeOffset? Started, long Seq)>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT job_id, state, created_at, started_at, last_sequence
                    FROM prov_jobs WHERE state IN ('queued', 'running') ORDER BY created_at;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    jobs.Add((r.GetString(0), r.GetString(1), Parse(r.GetString(2)), ParseN(r, 3), r.GetInt64(4)));
                }
            }

            var steps = new Dictionary<string, List<ActiveStep>>(StringComparer.Ordinal);
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT s.job_id, s.step_key, s.kind, s.state, s.started_at, s.ended_at
                    FROM prov_steps s JOIN prov_jobs j ON j.job_id = s.job_id
                    WHERE j.state IN ('queued', 'running') ORDER BY s.job_id, s.ordinal;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var jobId = r.GetString(0);
                    if (!steps.TryGetValue(jobId, out var list))
                    {
                        steps[jobId] = list = [];
                    }

                    list.Add(new ActiveStep(r.GetString(1), r.GetString(2), r.GetString(3), ParseN(r, 4), ParseN(r, 5)));
                }
            }

            return (IReadOnlyList<ActiveJob>)jobs
                .Select(j => new ActiveJob(j.Id, j.State, j.Created, j.Started, j.Seq, steps.TryGetValue(j.Id, out var s) ? s : []))
                .ToList();
        }) ?? [];
    }

    public IReadOnlyList<PendingEngineEvent> ReadPendingEngineEvents(DateTimeOffset createdBefore, int limit)
    {
        var path = options.Value.AgentStateDatabasePath;
        return Query(path, connection =>
        {
            using var cmd = connection.CreateCommand();
            // Only state-changing engine events ("job-event"); heartbeats ("job-progress") are not worth relaying late.
            cmd.CommandText = """
                SELECT seq, event_id, job_id, route, payload, created_at FROM outbox
                WHERE dead = 0 AND kind = 'job-event' AND payload IS NOT NULL AND job_id IS NOT NULL
                  AND substr(route, 1, length($prefix)) = $prefix AND created_at <= $before
                ORDER BY seq LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$prefix", EngineRoutePrefix);
            cmd.Parameters.AddWithValue("$before", Timestamp(createdBefore));
            cmd.Parameters.AddWithValue("$limit", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<PendingEngineEvent>();
            while (r.Read())
            {
                list.Add(new PendingEngineEvent(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), Parse(r.GetString(5))));
            }

            return (IReadOnlyList<PendingEngineEvent>)list;
        }) ?? [];
    }

    /// <summary>Same text format as the Control Agent's stores (fixed width, so text order = time order).</summary>
    internal static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static DateTimeOffset? ParseN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : Parse(r.GetString(i));

    private T? Query<T>(string path, Func<SqliteConnection, T> read) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString());
            connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=2000;";
                pragma.ExecuteNonQuery();
            }

            var result = read(connection);
            lock (_warned)
            {
                _warned.Remove(path);
            }

            return result;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            bool first;
            lock (_warned)
            {
                first = _warned.Add(path);
            }

            if (first)
            {
                logger.LogWarning(ex, "Could not read {Path} (read-only); the jobs feed skips it for now.", path);
            }

            return null;
        }
    }
}
