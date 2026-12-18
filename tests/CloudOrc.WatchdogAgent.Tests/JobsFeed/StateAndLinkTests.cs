using System.Security.Cryptography;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Enrollment;
using CloudOrc.WatchdogAgent.JobsFeed;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.Tests.JobsFeed;

/// <summary>Reads files shaped exactly like the Control Agent's (schemas copied from ProvisioningStore / AgentStateDatabase).</summary>
public sealed class StateAndLinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cloudorc-wd-feed", Guid.NewGuid().ToString("N"));
    private readonly JobsFeedOptions _options;

    public StateAndLinkTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new JobsFeedOptions { ControlAgentDataDirectory = _dir };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ControlAgentStateReader Reader() => new(Options.Create(_options), NullLogger<ControlAgentStateReader>.Instance);

    private static string Ts(DateTimeOffset t) => ControlAgentStateReader.Timestamp(t);

    private static void Exec(string path, string sql, params (string, object?)[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Missing_files_give_empty_lists()
    {
        Assert.Empty(Reader().ReadActiveJobs());
        Assert.Empty(Reader().ReadPendingEngineEvents(DateTimeOffset.UtcNow, 10));
    }

    [Fact]
    public void Reads_queued_and_running_jobs_with_their_steps_read_only()
    {
        var db = _options.ProvisioningDatabasePath;
        var t = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        Exec(db, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE prov_jobs(job_id TEXT PRIMARY KEY, kind TEXT NOT NULL, slot_class TEXT NOT NULL, priority INTEGER NOT NULL DEFAULT 0,
                customer_key TEXT, label TEXT, state TEXT NOT NULL, spec TEXT, spec_hash TEXT, context_json TEXT, created_at TEXT NOT NULL,
                started_at TEXT, ended_at TEXT, cancel_requested INTEGER NOT NULL DEFAULT 0, reason_code TEXT, message TEXT,
                last_sequence INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE prov_steps(job_id TEXT NOT NULL, step_key TEXT NOT NULL, ordinal INTEGER NOT NULL, kind TEXT NOT NULL, label TEXT,
                progress_key TEXT, state TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, max_attempts INTEGER NOT NULL DEFAULT 3,
                not_before TEXT, started_at TEXT, ended_at TEXT, reason_code TEXT, message TEXT, output TEXT, result_value TEXT,
                stderr TEXT, exit_code INTEGER, PRIMARY KEY(job_id, step_key));
            """);
        Exec(db, """
            INSERT INTO prov_jobs(job_id, kind, slot_class, state, spec, created_at, started_at, last_sequence) VALUES
              ('run1', 'customer', 'normal', 'running', 'dpapi:secret', $t0, $t1, 9),
              ('q1', 'user', 'fast', 'queued', NULL, $t1, NULL, 1),
              ('done1', 'user', 'fast', 'succeeded', NULL, $t0, $t0, 20);
            INSERT INTO prov_steps(job_id, step_key, ordinal, kind, state, started_at, ended_at) VALUES
              ('run1', 'folder', 0, 'folder.ensure', 'succeeded', $t1, $t2),
              ('run1', 'user', 1, 'user.ensure', 'running', $t2, NULL),
              ('q1', 'a', 0, 'folder.ensure', 'pending', NULL, NULL),
              ('done1', 'a', 0, 'folder.ensure', 'succeeded', $t0, $t0);
            """, ("$t0", Ts(t)), ("$t1", Ts(t.AddMinutes(1))), ("$t2", Ts(t.AddMinutes(2))));

        var jobs = Reader().ReadActiveJobs();

        Assert.Equal(["run1", "q1"], jobs.Select(j => j.JobId));
        var run = jobs[0];
        Assert.Equal(9, run.LastSequence);
        Assert.Equal("user", run.RunningStep!.StepKey);
        Assert.Equal(t.AddMinutes(2), run.RunningStep.StartedAt);
        Assert.Equal(t.AddMinutes(2), run.LastActivityAt);
        Assert.Null(jobs[1].RunningStep);
    }

    [Fact]
    public void Pending_engine_events_are_the_undelivered_non_dead_job_events_older_than_the_cutoff()
    {
        var db = _options.AgentStateDatabasePath;
        var now = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        Exec(db, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE outbox(seq INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, route TEXT NOT NULL,
                payload TEXT, file_path TEXT, content_type TEXT, job_id TEXT, is_terminal INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at TEXT NOT NULL, last_error TEXT, dead INTEGER NOT NULL DEFAULT 0);
            """);
        void Add(string id, string kind, string route, DateTimeOffset at, int dead = 0) =>
            Exec(db, "INSERT INTO outbox(event_id, kind, route, payload, job_id, created_at, next_attempt_at, dead) VALUES ($id, $kind, $route, '{}', 'j1', $at, $at, $dead);",
                ("$id", id), ("$kind", kind), ("$route", route), ("$at", Ts(at)), ("$dead", dead));

        const string engine = "api/v1/provisioning/agent/jobs/j1/events";
        Add("j1:1", "job-event", engine, now.AddSeconds(-60));
        Add("j1:2", "job-progress", engine, now.AddSeconds(-50)); // heartbeat: not relayed
        Add("b1:1", "job-event", "api/v1/backup/jobs/b1/events", now.AddSeconds(-40)); // backup: not ours
        Add("j1:3", "job-event", engine, now.AddSeconds(-30), dead: 1); // parked by the agent
        Add("j1:4", "job-event", engine, now.AddSeconds(-10));
        Add("j1:5", "job-event", engine, now.AddSeconds(-1)); // too new

        var pending = Reader().ReadPendingEngineEvents(now.AddSeconds(-5), 50);

        Assert.Equal(["j1:1", "j1:4"], pending.Select(p => p.EventId));
        Assert.Equal(engine, pending[0].Route);
        Assert.Equal("{}", pending[0].Payload);
    }

    [Fact]
    public void Unreadable_database_gives_an_empty_list_instead_of_throwing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_options.ProvisioningDatabasePath)!);
        File.WriteAllText(_options.ProvisioningDatabasePath, "this is not sqlite");
        Assert.Empty(Reader().ReadActiveJobs());
    }

    [Fact]
    public void Enrollment_file_of_the_control_agent_is_read_with_the_same_dpapi_entropy()
    {
        var state = new EnrolledAgentState
        {
            AgentId = "agent-7",
            ServerId = "srv-7",
            BackendUrl = "wss://api.example.test:8443/agent",
            Credential = "cred-abc",
            EnrolledAtUtc = DateTimeOffset.UtcNow,
            ClientCertificateThumbprint = "ABC123"
        };
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(state), EnrollmentAgentLinkSource.Entropy, DataProtectionScope.LocalMachine);
        File.WriteAllBytes(_options.EnrollmentFilePath, bytes);

        var link = new EnrollmentAgentLinkSource(Options.Create(_options), NullLogger<EnrollmentAgentLinkSource>.Instance).Current();

        Assert.NotNull(link);
        Assert.Equal(new Uri("https://api.example.test:8443/"), link.BaseAddress);
        Assert.Equal("cred-abc", link.Credential);
        Assert.Equal("agent-7", link.AgentId);
        Assert.Equal("ABC123", link.ClientCertificateThumbprint);
    }

    [Fact]
    public void Not_enrolled_or_garbage_file_gives_no_link()
    {
        var source = new EnrollmentAgentLinkSource(Options.Create(_options), NullLogger<EnrollmentAgentLinkSource>.Instance);
        Assert.Null(source.Current());
        File.WriteAllBytes(_options.EnrollmentFilePath, [1, 2, 3]);
        Assert.Null(source.Current());
    }

    [Theory]
    [InlineData("https://override.test", "https://enrolled.test/", "wss://ws.test/agent", false, "https://override.test/")]
    [InlineData(null, "https://enrolled.test/api", "wss://ws.test/agent", false, "https://enrolled.test/api/")]
    [InlineData(null, null, "wss://ws.test/agent", false, "https://ws.test/")]
    [InlineData(null, null, "ws://localhost:5000/agent", false, null)]
    [InlineData(null, null, "ws://localhost:5000/agent", true, "http://localhost:5000/")]
    [InlineData("http://insecure.test", null, null, false, null)]
    public void Backend_address_follows_the_control_agent_rules(string? overrideUrl, string? apiBase, string? ws, bool insecure, string? expected) =>
        Assert.Equal(expected, EnrollmentAgentLinkSource.ResolveBaseAddress(overrideUrl, apiBase, ws, insecure)?.ToString());
}
