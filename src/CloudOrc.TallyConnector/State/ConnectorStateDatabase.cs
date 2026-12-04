using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace CloudOrc.TallyConnector.State;

/// <summary>
/// Local durable state (same pattern as CloudOrc.ControlAgent's AgentStateDatabase): SQLite with WAL +
/// synchronous=FULL, one connection serialized by a lock, multi-row changes in one transaction, and the
/// state folder ACL reduced to SYSTEM + Administrators. Never holds the credential (that is a DPAPI file).
/// </summary>
public sealed class ConnectorStateDatabase : IDisposable
{
    private const int CurrentSchemaVersion = 1;

    private readonly Lock _sync = new();
    private readonly SqliteConnection _connection;
    private readonly ILogger _logger;

    public ConnectorStateDatabase(string databasePath, ILogger logger, bool hardenDirectoryAcl = true)
    {
        _logger = logger;
        DatabasePath = databasePath;

        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        Directory.CreateDirectory(directory);
        if (hardenDirectoryAcl && OperatingSystem.IsWindows())
        {
            StateDirectorySecurity.TryHarden(directory, logger);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();

        Execute("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA synchronous=FULL;");
        Execute("PRAGMA busy_timeout=5000;");
        Migrate();
    }

    public string DatabasePath { get; }

    public T Run<T>(Func<SqliteConnection, T> action)
    {
        lock (_sync)
        {
            return action(_connection);
        }
    }

    public T InTransaction<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        lock (_sync)
        {
            using var transaction = _connection.BeginTransaction();
            var result = action(_connection, transaction);
            transaction.Commit();
            return result;
        }
    }

    public void InTransaction(Action<SqliteConnection, SqliteTransaction> action) =>
        InTransaction<object?>((c, t) => { action(c, t); return null; });

    public void Dispose()
    {
        lock (_sync)
        {
            _connection.Dispose();
        }
    }

    public static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static SqliteCommand Command(SqliteConnection connection, string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void Migrate()
    {
        using var versionCommand = _connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(versionCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Tally Connector state database schema version {version} is newer than this build supports ({CurrentSchemaVersion}).");
        }

        if (version < 1)
        {
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = SchemaV1;
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA user_version = 1;";
            command.ExecuteNonQuery();
            transaction.Commit();
            _logger.LogInformation("Tally Connector state database created at {Path} (schema v1).", DatabasePath);
        }
    }

    private const string SchemaV1 = """
        CREATE TABLE kv(
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL);

        -- Last AlterID processed per company + event type (one row per enabled voucher family).
        CREATE TABLE watermarks(
            company_guid  TEXT NOT NULL,
            event_type    TEXT NOT NULL,
            last_alter_id INTEGER NOT NULL,
            updated_at    TEXT NOT NULL,
            PRIMARY KEY(company_guid, event_type));

        -- Every idempotency key ever emitted: an altered voucher (same GUID, higher AlterID) never re-emits.
        CREATE TABLE emitted(
            idempotency_key TEXT PRIMARY KEY,
            company_guid    TEXT NOT NULL,
            voucher_guid    TEXT NOT NULL,
            event_type      TEXT NOT NULL,
            alter_id        INTEGER NOT NULL,
            emitted_at      TEXT NOT NULL);
        CREATE INDEX ix_emitted_at ON emitted(emitted_at);

        -- state: awaiting_pdf | ready | sent | rejected
        CREATE TABLE outbox(
            seq             INTEGER PRIMARY KEY AUTOINCREMENT,
            idempotency_key TEXT NOT NULL UNIQUE,
            event_type      TEXT NOT NULL,
            company_guid    TEXT NOT NULL,
            voucher_guid    TEXT NOT NULL,
            alter_id        INTEGER NOT NULL,
            occurred_at     TEXT NOT NULL,
            voucher_number  TEXT,
            payload_json    TEXT NOT NULL,
            document_ref    TEXT,
            state           TEXT NOT NULL,
            pdf_polls       INTEGER NOT NULL DEFAULT 0,
            attempts        INTEGER NOT NULL DEFAULT 0,
            next_attempt_at TEXT NOT NULL,
            last_error      TEXT,
            server_status   TEXT,
            created_at      TEXT NOT NULL,
            sent_at         TEXT);
        CREATE INDEX ix_outbox_ready ON outbox(state, next_attempt_at, seq);
        """;
}

internal static class StateDirectorySecurity
{
    [SupportedOSPlatform("windows")]
    public static void TryHarden(string directory, ILogger logger)
    {
        // Unelevated (developer / test) runs would lock themselves out of their own state folder.
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) && !identity.IsSystem)
            {
                logger.LogDebug("Not elevated - the ACL of {Directory} is left unchanged.", directory);
                return;
            }
        }

        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or PrivilegeNotHeldException)
        {
            logger.LogWarning("Could not restrict the ACL of {Directory} to SYSTEM and Administrators: {Error}", directory, ex.Message);
        }
    }
}
