using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CloudOrc.Agent.Contracts.Provisioning;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.Provisioning;

/// <summary>Protects a job spec at rest: it can hold new users' passwords and backend scripts.</summary>
public interface ISpecProtector
{
    string Protect(string plain);

    string Unprotect(string stored);
}

/// <summary>DPAPI, machine scope: only this server (as SYSTEM/Administrators, folder ACL) can read it back.</summary>
public sealed class DpapiSpecProtector : ISpecProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CloudOrc.Provisioning.Spec.v1");

    public string Protect(string plain)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI is Windows-only.");
        }

        return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine));
    }

    public string Unprotect(string stored)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI is Windows-only.");
        }

        if (!stored.StartsWith("dpapi:", StringComparison.Ordinal))
        {
            throw new CryptographicException("Unknown spec protection format.");
        }

        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[6..]), Entropy, DataProtectionScope.LocalMachine));
    }
}

/// <summary>Tests only.</summary>
public sealed class PlainSpecProtector : ISpecProtector
{
    public string Protect(string plain) => "plain:" + plain;

    public string Unprotect(string stored) => stored.StartsWith("plain:", StringComparison.Ordinal) ? stored[6..] : stored;
}

public sealed class ProvisioningJobRow
{
    public required string JobId { get; init; }
    public required string Kind { get; init; }
    public required string SlotClass { get; init; }
    public int Priority { get; init; }
    public string? CustomerKey { get; init; }
    public string? Label { get; init; }
    public required string State { get; set; }
    public string? SpecHash { get; init; }
    public string? ContextJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public bool CancelRequested { get; set; }
    public string? ReasonCode { get; set; }
    public string? Message { get; set; }
    public bool HasSpec { get; init; }
}

public sealed class ProvisioningStepRow
{
    public required string JobId { get; init; }
    public required string StepKey { get; init; }
    public int Ordinal { get; init; }
    public required string Kind { get; init; }
    public string? Label { get; init; }
    public string? ProgressKey { get; init; }
    public required string State { get; set; }
    public int Attempts { get; set; }
    public int MaxAttempts { get; init; }
    public DateTimeOffset? NotBefore { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? ReasonCode { get; set; }
    public string? Message { get; set; }
    public string? Output { get; set; }

    /// <summary>Error text of an execCompatible powershell step.</summary>
    public string? Stderr { get; set; }

    public int? ExitCode { get; set; }

    /// <summary>A value later steps can use as {{step:KEY}} (e.g. the cached installer path).</summary>
    public string? ResultValue { get; set; }
}

/// <summary>
/// Durable state of the Provisioning Engine in its OWN SQLite file (provisioning.db next to the agent state
/// database): AgentStateDatabase refuses a newer schema, so tables there would break the updater's rollback.
/// A corrupt file is moved aside and recreated - provisioning never stops the agent from starting.
/// WAL + synchronous=FULL: a step marked done survives a power cut.
/// </summary>
public sealed class ProvisioningStore : IDisposable
{
    private const int CurrentSchemaVersion = 1;
    private readonly Lock _sync = new();
    private readonly SqliteConnection _connection;
    private readonly ISpecProtector _protector;

    public ProvisioningStore(string databasePath, ISpecProtector protector, ILogger<ProvisioningStore> logger)
    {
        _protector = protector;
        DatabasePath = databasePath;
        try
        {
            _connection = Open(databasePath);
        }
        catch (Exception first) when (first is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogError(first, "provisioning.db could not be opened; moving it aside and starting empty.");
            try
            {
                MoveAside(databasePath);
                _connection = Open(databasePath);
            }
            catch (Exception second) when (second is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogError(second, "provisioning.db is unusable; provisioning state lives in memory until the agent restarts.");
                _connection = new SqliteConnection("Data Source=:memory:");
                _connection.Open();
                Initialize(_connection);
                InMemory = true;
            }
        }
    }

    public string DatabasePath { get; }

    public bool InMemory { get; }

    public void Dispose()
    {
        lock (_sync)
        {
            _connection.Dispose();
        }
    }

    // ------------------------------------------------------------------ jobs

    /// <summary>Stores a new job and its steps in one transaction (replaces an old terminal job with the same id).</summary>
    public void InsertJob(ProvisioningJobRow job, string specJson, IReadOnlyList<ProvisioningStepRow> steps)
    {
        var protectedSpec = _protector.Protect(specJson);
        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            // A replaced job keeps counting its events: the backend ignores an event number it has already passed.
            long sequence;
            using (var seqCmd = Command("SELECT last_sequence FROM prov_jobs WHERE job_id = $id;", tx, ("$id", job.JobId)))
            {
                sequence = seqCmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
            }

            Exec(tx, "DELETE FROM prov_steps WHERE job_id = $id;", ("$id", job.JobId));
            Exec(tx, "DELETE FROM prov_jobs WHERE job_id = $id;", ("$id", job.JobId));
            Exec(tx,
                """
                INSERT INTO prov_jobs(job_id, kind, slot_class, priority, customer_key, label, state, spec, spec_hash, context_json,
                    created_at, cancel_requested, last_sequence)
                VALUES ($id, $kind, $slot, $prio, $ckey, $label, $state, $spec, $hash, $ctx, $created, 0, $seq);
                """,
                ("$id", job.JobId), ("$kind", job.Kind), ("$slot", job.SlotClass), ("$prio", job.Priority), ("$ckey", job.CustomerKey),
                ("$label", job.Label), ("$state", job.State), ("$spec", protectedSpec), ("$hash", job.SpecHash), ("$ctx", job.ContextJson),
                ("$created", Ts(job.CreatedAt)), ("$seq", sequence));
            foreach (var step in steps)
            {
                Exec(tx,
                    """
                    INSERT INTO prov_steps(job_id, step_key, ordinal, kind, label, progress_key, state, attempts, max_attempts)
                    VALUES ($id, $key, $ord, $kind, $label, $pkey, $state, 0, $max);
                    """,
                    ("$id", step.JobId), ("$key", step.StepKey), ("$ord", step.Ordinal), ("$kind", step.Kind), ("$label", step.Label),
                    ("$pkey", step.ProgressKey), ("$state", step.State), ("$max", step.MaxAttempts));
            }

            tx.Commit();
        }
    }

    public ProvisioningJobRow? GetJob(string jobId) =>
        QueryJobs("WHERE job_id = $id", ("$id", jobId)).FirstOrDefault();

    public IReadOnlyList<ProvisioningJobRow> ListActiveJobs() =>
        QueryJobs($"WHERE state IN ('{ProvisioningJobStates.Queued}', '{ProvisioningJobStates.Running}') ORDER BY created_at");

    public IReadOnlyList<ProvisioningJobRow> ListAllJobs(int limit = 200) =>
        QueryJobs("ORDER BY created_at DESC LIMIT $limit", ("$limit", limit));

    public string? ReadSpec(string jobId)
    {
        string? stored;
        lock (_sync)
        {
            using var cmd = Command("SELECT spec FROM prov_jobs WHERE job_id = $id;", null, ("$id", jobId));
            stored = cmd.ExecuteScalar() as string;
        }

        return stored is null ? null : _protector.Unprotect(stored);
    }

    public void UpdateJob(ProvisioningJobRow job)
    {
        lock (_sync)
        {
            using var cmd = Command(
                """
                UPDATE prov_jobs SET state = $state, started_at = $started, ended_at = $ended, cancel_requested = $cancel,
                    reason_code = $reason, message = $msg WHERE job_id = $id;
                """,
                null,
                ("$state", job.State), ("$started", TsN(job.StartedAt)), ("$ended", TsN(job.EndedAt)),
                ("$cancel", job.CancelRequested ? 1 : 0), ("$reason", job.ReasonCode), ("$msg", job.Message), ("$id", job.JobId));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Removes the spec (passwords, scripts) of a finished job. The job and step history stay.</summary>
    public void ScrubSpec(string jobId)
    {
        lock (_sync)
        {
            using var cmd = Command("UPDATE prov_jobs SET spec = NULL WHERE job_id = $id;", null, ("$id", jobId));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Next per-job event number.</summary>
    public long NextSequence(string jobId)
    {
        lock (_sync)
        {
            using var cmd = Command("UPDATE prov_jobs SET last_sequence = last_sequence + 1 WHERE job_id = $id RETURNING last_sequence;", null, ("$id", jobId));
            var value = cmd.ExecuteScalar();
            return value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Deletes finished jobs older than <paramref name="deleteBefore"/>; wipes specs of finished jobs older than <paramref name="scrubBefore"/>.</summary>
    public (int Deleted, int Scrubbed) Prune(DateTimeOffset deleteBefore, DateTimeOffset scrubBefore)
    {
        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            const string terminal = $"('{ProvisioningJobStates.Succeeded}', '{ProvisioningJobStates.Failed}', '{ProvisioningJobStates.Cancelled}')";
            Exec(tx, $"DELETE FROM prov_steps WHERE job_id IN (SELECT job_id FROM prov_jobs WHERE state IN {terminal} AND ended_at < $before);",
                ("$before", Ts(deleteBefore)));
            var deleted = Exec(tx, $"DELETE FROM prov_jobs WHERE state IN {terminal} AND ended_at < $before;", ("$before", Ts(deleteBefore)));
            var scrubbed = Exec(tx, $"UPDATE prov_jobs SET spec = NULL WHERE spec IS NOT NULL AND state IN {terminal} AND ended_at < $before;",
                ("$before", Ts(scrubBefore)));
            tx.Commit();
            return (deleted, scrubbed);
        }
    }

    // ------------------------------------------------------------------ steps

    public IReadOnlyList<ProvisioningStepRow> GetSteps(string jobId)
    {
        lock (_sync)
        {
            using var cmd = Command(
                """
                SELECT job_id, step_key, ordinal, kind, label, progress_key, state, attempts, max_attempts, not_before, started_at, ended_at,
                       reason_code, message, output, result_value, stderr, exit_code
                FROM prov_steps WHERE job_id = $id ORDER BY ordinal;
                """,
                null, ("$id", jobId));
            using var r = cmd.ExecuteReader();
            var list = new List<ProvisioningStepRow>();
            while (r.Read())
            {
                list.Add(new ProvisioningStepRow
                {
                    JobId = r.GetString(0),
                    StepKey = r.GetString(1),
                    Ordinal = r.GetInt32(2),
                    Kind = r.GetString(3),
                    Label = Str(r, 4),
                    ProgressKey = Str(r, 5),
                    State = r.GetString(6),
                    Attempts = r.GetInt32(7),
                    MaxAttempts = r.GetInt32(8),
                    NotBefore = Date(r, 9),
                    StartedAt = Date(r, 10),
                    EndedAt = Date(r, 11),
                    ReasonCode = Str(r, 12),
                    Message = Str(r, 13),
                    Output = Str(r, 14),
                    ResultValue = Str(r, 15),
                    Stderr = Str(r, 16),
                    ExitCode = r.IsDBNull(17) ? null : r.GetInt32(17)
                });
            }

            return list;
        }
    }

    public void UpdateStep(ProvisioningStepRow step)
    {
        lock (_sync)
        {
            using var cmd = Command(
                """
                UPDATE prov_steps SET state = $state, attempts = $att, not_before = $nb, started_at = $started, ended_at = $ended,
                    reason_code = $reason, message = $msg, output = $out, result_value = $rv,
                    stderr = $err, exit_code = $exit
                WHERE job_id = $id AND step_key = $key;
                """,
                null,
                ("$state", step.State), ("$att", step.Attempts), ("$nb", TsN(step.NotBefore)), ("$started", TsN(step.StartedAt)),
                ("$ended", TsN(step.EndedAt)), ("$reason", step.ReasonCode), ("$msg", step.Message), ("$out", step.Output),
                ("$rv", step.ResultValue), ("$err", step.Stderr), ("$exit", step.ExitCode), ("$id", step.JobId), ("$key", step.StepKey));
            cmd.ExecuteNonQuery();
        }
    }

    // ------------------------------------------------------------------ internals

    private IReadOnlyList<ProvisioningJobRow> QueryJobs(string where, params (string, object?)[] args)
    {
        lock (_sync)
        {
            using var cmd = Command(
                $"""
                SELECT job_id, kind, slot_class, priority, customer_key, label, state, spec_hash, context_json, created_at, started_at, ended_at,
                       cancel_requested, reason_code, message, spec IS NOT NULL
                FROM prov_jobs {where};
                """,
                null, args);
            using var r = cmd.ExecuteReader();
            var list = new List<ProvisioningJobRow>();
            while (r.Read())
            {
                list.Add(new ProvisioningJobRow
                {
                    JobId = r.GetString(0),
                    Kind = r.GetString(1),
                    SlotClass = r.GetString(2),
                    Priority = r.GetInt32(3),
                    CustomerKey = Str(r, 4),
                    Label = Str(r, 5),
                    State = r.GetString(6),
                    SpecHash = Str(r, 7),
                    ContextJson = Str(r, 8),
                    CreatedAt = ParseTs(r.GetString(9)),
                    StartedAt = Date(r, 10),
                    EndedAt = Date(r, 11),
                    CancelRequested = r.GetInt64(12) == 1,
                    ReasonCode = Str(r, 13),
                    Message = Str(r, 14),
                    HasSpec = r.GetInt64(15) == 1
                });
            }

            return list;
        }
    }

    private SqliteCommand Command(string sql, SqliteTransaction? tx, params (string Name, object? Value)[] args)
    {
        var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return cmd;
    }

    private int Exec(SqliteTransaction tx, string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, tx, args);
        return cmd.ExecuteNonQuery();
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static DateTimeOffset? Date(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : ParseTs(r.GetString(i));

    internal static string Ts(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    private static string? TsN(DateTimeOffset? value) => value is null ? null : Ts(value.Value);

    private static DateTimeOffset ParseTs(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static SqliteConnection Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            Pragma(connection, "PRAGMA journal_mode=WAL;");
            Pragma(connection, "PRAGMA synchronous=FULL;");
            Pragma(connection, "PRAGMA busy_timeout=5000;");
            Initialize(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Initialize(SqliteConnection connection)
    {
        using var versionCmd = connection.CreateCommand();
        versionCmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(versionCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > CurrentSchemaVersion)
        {
            // A newer agent wrote this file and we were rolled back: start clean rather than misread it.
            throw new InvalidOperationException($"provisioning.db schema {version} is newer than this agent ({CurrentSchemaVersion}).");
        }

        if (version < 1)
        {
            using var tx = connection.BeginTransaction();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = SchemaV1 + "PRAGMA user_version = 1;";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        // Columns added to schema 1 after its first builds (exec-compatible results): a file written by such a
        // build gets them here instead of failing every read with "no such column".
        EnsureColumn(connection, "prov_steps", "stderr", "TEXT");
        EnsureColumn(connection, "prov_steps", "exit_code", "INTEGER");
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string type)
    {
        using (var info = connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type};";
        alter.ExecuteNonQuery();
    }

    private static void Pragma(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void MoveAside(string path)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = path + suffix;
            if (File.Exists(file))
            {
                File.Move(file, $"{path}.broken-{stamp}{suffix}", overwrite: true);
            }
        }
    }

    private const string SchemaV1 = """
        CREATE TABLE prov_jobs(
            job_id           TEXT PRIMARY KEY,
            kind             TEXT NOT NULL,
            slot_class       TEXT NOT NULL,
            priority         INTEGER NOT NULL DEFAULT 0,
            customer_key     TEXT,
            label            TEXT,
            state            TEXT NOT NULL,
            spec             TEXT,
            spec_hash        TEXT,
            context_json     TEXT,
            created_at       TEXT NOT NULL,
            started_at       TEXT,
            ended_at         TEXT,
            cancel_requested INTEGER NOT NULL DEFAULT 0,
            reason_code      TEXT,
            message          TEXT,
            last_sequence    INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX ix_prov_jobs_state ON prov_jobs(state, created_at);

        CREATE TABLE prov_steps(
            job_id        TEXT NOT NULL,
            step_key      TEXT NOT NULL,
            ordinal       INTEGER NOT NULL,
            kind          TEXT NOT NULL,
            label         TEXT,
            progress_key  TEXT,
            state         TEXT NOT NULL,
            attempts      INTEGER NOT NULL DEFAULT 0,
            max_attempts  INTEGER NOT NULL DEFAULT 3,
            not_before    TEXT,
            started_at    TEXT,
            ended_at      TEXT,
            reason_code   TEXT,
            message       TEXT,
            output        TEXT,
            result_value  TEXT,
            stderr        TEXT,
            exit_code     INTEGER,
            PRIMARY KEY(job_id, step_key));
        """;
}
