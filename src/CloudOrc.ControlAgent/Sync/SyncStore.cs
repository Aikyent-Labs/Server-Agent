using System.Globalization;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Protocol;
using CloudOrc.Agent.Contracts.Sync;

namespace CloudOrc.ControlAgent.Sync;

public sealed record SyncRootRecord(
    string RootId,
    string ConnectionId,
    string Path,
    int Generation,
    string State,
    string? FailureCode,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? LastFullScanAt,
    bool RescanRequested);

/// <summary>Cached fingerprint of a local file (lets a rescan skip re-hashing unchanged files).</summary>
public sealed record SyncFileRecord(string RelPath, long Size, long MtimeTicks, string Sha256, string State, int Attempts);

public static class SyncFileStates
{
    public const string Synced = "SYNCED";
    public const string Pending = "PENDING";
    public const string Failed = "FAILED";
}

public sealed class SyncStore(SyncDatabase db)
{
    private static string Ts(DateTimeOffset v) => v.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset? ParseTs(object? v) => v is string s && s.Length > 0 ? DateTimeOffset.Parse(s, CultureInfo.InvariantCulture) : null;
    public static string KeyOf(string relPath) => relPath.Normalize().ToLowerInvariant();

    // ------------------------------------------------------------ policy

    public void UpsertPolicy(SyncPolicyDocument policy, DateTimeOffset now) =>
        db.InTransaction((c, tx) =>
        {
            using (var cmd = SyncDatabase.Command(c,
                """
                INSERT INTO sync_policy(connection_id, document, effective_hash, paused, applied_at)
                VALUES ($id, $doc, $hash, $paused, $at)
                ON CONFLICT(connection_id) DO UPDATE SET document = excluded.document, effective_hash = excluded.effective_hash,
                    paused = excluded.paused, applied_at = excluded.applied_at;
                """, tx,
                ("$id", policy.ConnectionId), ("$doc", JsonSerializer.Serialize(policy, ProtocolJson.Options)),
                ("$hash", policy.EffectiveHash), ("$paused", policy.State == "PAUSED" ? 1 : 0), ("$at", Ts(now))))
            {
                cmd.ExecuteNonQuery();
            }

            var keep = policy.Roots.Select(r => r.RootId).ToHashSet(StringComparer.Ordinal);
            foreach (var existing in RootIds(c, tx, policy.ConnectionId).Where(id => !keep.Contains(id)))
            {
                DeleteRoot(c, tx, existing); // removed from the policy: forget its local cache (cloud copies stay)
            }

            foreach (var root in policy.Roots)
            {
                using var cmd = SyncDatabase.Command(c,
                    """
                    INSERT INTO sync_roots(root_id, connection_id, path, rescan_requested) VALUES ($r, $c, $p, 1)
                    ON CONFLICT(root_id) DO UPDATE SET path = excluded.path, connection_id = excluded.connection_id,
                        state = CASE WHEN sync_roots.state IN ('INVALID_ROOT','REVOKED') THEN 'IDLE' ELSE sync_roots.state END,
                        rescan_requested = 1;
                    """, tx, ("$r", root.RootId), ("$c", policy.ConnectionId), ("$p", root.Path));
                cmd.ExecuteNonQuery();
            }
        });

    public IReadOnlyList<SyncPolicyDocument> Policies() =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c, "SELECT document FROM sync_policy;");
            using var r = cmd.ExecuteReader();
            var list = new List<SyncPolicyDocument>();
            while (r.Read())
            {
                if (JsonSerializer.Deserialize<SyncPolicyDocument>(r.GetString(0), ProtocolJson.Options) is { } p)
                {
                    list.Add(p);
                }
            }

            return (IReadOnlyList<SyncPolicyDocument>)list;
        });

    public bool IsPaused(string connectionId) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c, "SELECT paused FROM sync_policy WHERE connection_id = $id;", null, ("$id", connectionId));
            return cmd.ExecuteScalar() is long v && v == 1;
        });

    public bool SetPaused(string connectionId, bool paused) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c, "UPDATE sync_policy SET paused = $p WHERE connection_id = $id;", null, ("$p", paused ? 1 : 0), ("$id", connectionId));
            return cmd.ExecuteNonQuery() > 0;
        });

    public bool RemoveConnection(string connectionId)
    {
        var removed = false;
        db.InTransaction((c, tx) =>
        {
            foreach (var id in RootIds(c, tx, connectionId))
            {
                DeleteRoot(c, tx, id);
            }

            using var cmd = SyncDatabase.Command(c, "DELETE FROM sync_policy WHERE connection_id = $id;", tx, ("$id", connectionId));
            removed = cmd.ExecuteNonQuery() > 0;
        });
        return removed;
    }

    private static List<string> RootIds(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? tx, string connectionId)
    {
        using var cmd = SyncDatabase.Command(c, "SELECT root_id FROM sync_roots WHERE connection_id = $c;", tx, ("$c", connectionId));
        using var r = cmd.ExecuteReader();
        var ids = new List<string>();
        while (r.Read())
        {
            ids.Add(r.GetString(0));
        }

        return ids;
    }

    private static void DeleteRoot(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? tx, string rootId)
    {
        using var p = SyncDatabase.Command(c, "DELETE FROM sync_problems WHERE root_id = $r;", tx, ("$r", rootId));
        p.ExecuteNonQuery();
        using var a = SyncDatabase.Command(c, "DELETE FROM sync_files WHERE root_id = $r;", tx, ("$r", rootId));
        a.ExecuteNonQuery();
        using var b = SyncDatabase.Command(c, "DELETE FROM sync_roots WHERE root_id = $r;", tx, ("$r", rootId));
        b.ExecuteNonQuery();
    }

    // ------------------------------------------------------------ roots

    public IReadOnlyList<SyncRootRecord> Roots() =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c,
                "SELECT root_id, connection_id, path, generation, state, failure_code, next_attempt_at, last_full_scan_at, rescan_requested FROM sync_roots;");
            using var r = cmd.ExecuteReader();
            var list = new List<SyncRootRecord>();
            while (r.Read())
            {
                list.Add(new SyncRootRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5), ParseTs(r.IsDBNull(6) ? null : r.GetString(6)),
                    ParseTs(r.IsDBNull(7) ? null : r.GetString(7)), r.GetInt64(8) == 1));
            }

            return (IReadOnlyList<SyncRootRecord>)list;
        });

    public void SetRootState(string rootId, string state, string? failureCode = null, DateTimeOffset? nextAttemptAt = null) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c,
                "UPDATE sync_roots SET state = $s, failure_code = $f, next_attempt_at = $n WHERE root_id = $r;", null,
                ("$s", state), ("$f", failureCode), ("$n", nextAttemptAt is { } n ? Ts(n) : null), ("$r", rootId));
            cmd.ExecuteNonQuery();
        });

    public void RequestRescan(string? connectionId = null) =>
        db.Run(c =>
        {
            using var cmd = connectionId is null
                ? SyncDatabase.Command(c, "UPDATE sync_roots SET rescan_requested = 1;")
                : SyncDatabase.Command(c, "UPDATE sync_roots SET rescan_requested = 1 WHERE connection_id = $c;", null, ("$c", connectionId));
            cmd.ExecuteNonQuery();
        });

    public void MarkRootDirty(string rootId) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c, "UPDATE sync_roots SET rescan_requested = 1 WHERE root_id = $r;", null, ("$r", rootId));
            cmd.ExecuteNonQuery();
        });

    /// <summary>A completed full scan: generation advanced, rescan flag cleared.</summary>
    public void CompleteScan(string rootId, int generation, DateTimeOffset now) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c,
                "UPDATE sync_roots SET generation = $g, last_full_scan_at = $t, last_checkpoint_at = $t, rescan_requested = 0 WHERE root_id = $r;", null,
                ("$g", generation), ("$t", Ts(now)), ("$r", rootId));
            cmd.ExecuteNonQuery();
        });

    // ------------------------------------------------------------ files

    public Dictionary<string, SyncFileRecord> Files(string rootId) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c, "SELECT rel_key, rel_path, size, mtime_ticks, sha256, state, attempts FROM sync_files WHERE root_id = $r;", null, ("$r", rootId));
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, SyncFileRecord>(StringComparer.Ordinal);
            while (r.Read())
            {
                map[r.GetString(0)] = new SyncFileRecord(r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetString(5), r.GetInt32(6));
            }

            return map;
        });

    public void UpsertFile(string rootId, string relPath, long size, long mtimeTicks, string sha256, string state, string? error = null, string? cloudVersion = null) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c,
                """
                INSERT INTO sync_files(root_id, rel_key, rel_path, size, mtime_ticks, sha256, state, attempts, last_error, cloud_version)
                VALUES ($r, $k, $p, $s, $m, $h, $st, CASE WHEN $st = 'FAILED' THEN 1 ELSE 0 END, $e, $v)
                ON CONFLICT(root_id, rel_key) DO UPDATE SET rel_path = excluded.rel_path, size = excluded.size, mtime_ticks = excluded.mtime_ticks,
                    sha256 = excluded.sha256, state = excluded.state,
                    attempts = CASE WHEN excluded.state = 'FAILED' THEN sync_files.attempts + 1 ELSE 0 END,
                    last_error = excluded.last_error, cloud_version = COALESCE(excluded.cloud_version, sync_files.cloud_version);
                """, null,
                ("$r", rootId), ("$k", KeyOf(relPath)), ("$p", relPath), ("$s", size), ("$m", mtimeTicks), ("$h", sha256),
                ("$st", state), ("$e", error), ("$v", cloudVersion));
            cmd.ExecuteNonQuery();
        });

    public void RemoveFiles(string rootId, IEnumerable<string> relKeys) =>
        db.InTransaction((c, tx) =>
        {
            foreach (var key in relKeys)
            {
                using var cmd = SyncDatabase.Command(c, "DELETE FROM sync_files WHERE root_id = $r AND rel_key = $k;", tx, ("$r", rootId), ("$k", key));
                cmd.ExecuteNonQuery();
            }
        });

    /// <summary>Synced files and bytes of one root (local view: what this agent has seen committed).</summary>
    public (int Files, long Bytes) SyncedTotals(string rootId) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c, "SELECT count(*), coalesce(sum(size), 0) FROM sync_files WHERE root_id = $r AND state = 'SYNCED';", null, ("$r", rootId));
            using var r = cmd.ExecuteReader();
            return r.Read() ? (r.GetInt32(0), r.GetInt64(1)) : (0, 0L);
        });

    // ------------------------------------------------------------ problems (per-file status, AikyDoc SA-02)

    public const int MaxProblemsPerRoot = 5000;

    /// <summary>
    /// After a scan: scan-type problems become exactly what this scan found (a file that is readable again
    /// drops out); upload-type problems of files that no longer exist are forgotten. retry_requested is
    /// cleared for every file the scan looked at, because looking at it again IS the retry.
    /// </summary>
    public void ReconcileScanProblems(string rootId, IReadOnlyList<ScanProblem> found, IReadOnlyCollection<string> presentKeys, DateTimeOffset now) =>
        db.InTransaction((c, tx) =>
        {
            var foundKeys = found.Select(p => KeyOf(p.RelPath)).ToHashSet(StringComparer.Ordinal);
            var present = presentKeys as IReadOnlySet<string> ?? presentKeys.ToHashSet(StringComparer.Ordinal);
            var existing = new List<(string Key, string Reason)>();
            using (var sel = SyncDatabase.Command(c, "SELECT rel_key, reason FROM sync_problems WHERE root_id = $r;", tx, ("$r", rootId)))
            using (var r = sel.ExecuteReader())
            {
                while (r.Read())
                {
                    existing.Add((r.GetString(0), r.GetString(1)));
                }
            }

            foreach (var (key, reason) in existing)
            {
                var scanType = SyncProblemReasons.ScanReasons.Contains(reason);
                var drop = scanType ? !foundKeys.Contains(key) : !present.Contains(key) && !foundKeys.Contains(key);
                if (drop)
                {
                    using var del = SyncDatabase.Command(c, "DELETE FROM sync_problems WHERE root_id = $r AND rel_key = $k;", tx, ("$r", rootId), ("$k", key));
                    del.ExecuteNonQuery();
                }
            }

            foreach (var p in found.Take(MaxProblemsPerRoot))
            {
                UpsertProblem(c, tx, rootId, p.RelPath, p.Reason, p.Detail, p.Size, now, clearRetry: true);
            }
        });

    /// <summary>One file failed while uploading (kept until it uploads or disappears).</summary>
    public void RecordProblem(string rootId, string relPath, string reason, string? detail, long? size, DateTimeOffset now) =>
        db.Run(c => UpsertProblem(c, null, rootId, relPath, reason, detail, size, now, clearRetry: true));

    /// <summary>
    /// After the manifest: an upload-type problem of a file the cloud no longer asks for (it already has
    /// that content) is resolved.
    /// </summary>
    public void ClearUploadProblemsExcept(string rootId, IReadOnlySet<string> stillWantedKeys) =>
        db.InTransaction((c, tx) =>
        {
            var stale = new List<string>();
            using (var sel = SyncDatabase.Command(c, "SELECT rel_key, reason FROM sync_problems WHERE root_id = $r;", tx, ("$r", rootId)))
            using (var r = sel.ExecuteReader())
            {
                while (r.Read())
                {
                    if (!SyncProblemReasons.ScanReasons.Contains(r.GetString(1)) && !stillWantedKeys.Contains(r.GetString(0)))
                    {
                        stale.Add(r.GetString(0));
                    }
                }
            }

            foreach (var key in stale)
            {
                using var del = SyncDatabase.Command(c, "DELETE FROM sync_problems WHERE root_id = $r AND rel_key = $k;", tx, ("$r", rootId), ("$k", key));
                del.ExecuteNonQuery();
            }
        });

    public void ClearProblem(string rootId, string relPath) =>
        db.Run(c =>
        {
            using var cmd = SyncDatabase.Command(c, "DELETE FROM sync_problems WHERE root_id = $r AND rel_key = $k;", null, ("$r", rootId), ("$k", KeyOf(relPath)));
            cmd.ExecuteNonQuery();
        });

    private static void UpsertProblem(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? tx, string rootId, string relPath, string reason, string? detail, long? size, DateTimeOffset now, bool clearRetry)
    {
        using var cmd = SyncDatabase.Command(c,
            """
            INSERT INTO sync_problems(root_id, rel_key, rel_path, reason, detail, size, attempts, first_seen_at, last_seen_at, retry_requested)
            VALUES ($r, $k, $p, $reason, $d, $s, 1, $t, $t, 0)
            ON CONFLICT(root_id, rel_key) DO UPDATE SET rel_path = excluded.rel_path, reason = excluded.reason, detail = excluded.detail,
                size = COALESCE(excluded.size, sync_problems.size), attempts = sync_problems.attempts + 1, last_seen_at = excluded.last_seen_at,
                retry_requested = CASE WHEN $clear = 1 THEN 0 ELSE sync_problems.retry_requested END;
            """, tx,
            ("$r", rootId), ("$k", KeyOf(relPath)), ("$p", relPath), ("$reason", reason),
            ("$d", detail is { Length: > 300 } ? detail[..300] : detail), ("$s", size), ("$t", Ts(now)), ("$clear", clearRetry ? 1 : 0));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Problem files of one root, newest first, plus the total count.</summary>
    public (int Total, IReadOnlyList<Agent.Contracts.Sync.SyncProblemInfo> Items) Problems(string rootId, int limit) =>
        db.Run(c =>
        {
            int total;
            using (var count = SyncDatabase.Command(c, "SELECT count(*) FROM sync_problems WHERE root_id = $r;", null, ("$r", rootId)))
            {
                total = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using var cmd = SyncDatabase.Command(c,
                """
                SELECT rel_path, reason, detail, size, attempts, first_seen_at, last_seen_at, retry_requested
                FROM sync_problems WHERE root_id = $r ORDER BY last_seen_at DESC, rel_key LIMIT $n;
                """, null, ("$r", rootId), ("$n", Math.Max(0, limit)));
            using var r = cmd.ExecuteReader();
            var list = new List<Agent.Contracts.Sync.SyncProblemInfo>();
            while (r.Read())
            {
                list.Add(new Agent.Contracts.Sync.SyncProblemInfo(
                    r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt32(4),
                    ParseTs(r.GetString(5))!.Value, ParseTs(r.GetString(6))!.Value, r.GetInt64(7) == 1));
            }

            return (total, (IReadOnlyList<Agent.Contracts.Sync.SyncProblemInfo>)list);
        });

    /// <summary>
    /// The user asked to try these problem files again: they are flagged, their cached state is reset so
    /// the next pass re-reads them, and the root runs at once (backoff skipped). Files that synced fine are
    /// not touched - the next pass only sends the changed/failed ones. Returns how many problem rows matched.
    /// </summary>
    public int RequestRetry(string rootId, IReadOnlyCollection<string>? relPaths)
    {
        var matched = 0;
        db.InTransaction((c, tx) =>
        {
            var keys = relPaths is null ? null : relPaths.Select(KeyOf).Distinct(StringComparer.Ordinal).ToList();
            if (keys is null)
            {
                using var all = SyncDatabase.Command(c, "UPDATE sync_problems SET retry_requested = 1 WHERE root_id = $r;", tx, ("$r", rootId));
                matched = all.ExecuteNonQuery();
                using var files = SyncDatabase.Command(c,
                    "UPDATE sync_files SET mtime_ticks = -1 WHERE root_id = $r AND rel_key IN (SELECT rel_key FROM sync_problems WHERE root_id = $r);", tx, ("$r", rootId));
                files.ExecuteNonQuery();
            }
            else
            {
                foreach (var key in keys)
                {
                    using var one = SyncDatabase.Command(c, "UPDATE sync_problems SET retry_requested = 1 WHERE root_id = $r AND rel_key = $k;", tx, ("$r", rootId), ("$k", key));
                    var hit = one.ExecuteNonQuery();
                    matched += hit;
                    if (hit > 0)
                    {
                        // a stale fingerprint would let the scan reuse an old hash: force a re-read of this file
                        using var file = SyncDatabase.Command(c, "UPDATE sync_files SET mtime_ticks = -1 WHERE root_id = $r AND rel_key = $k;", tx, ("$r", rootId), ("$k", key));
                        file.ExecuteNonQuery();
                    }
                }
            }

            if (matched > 0)
            {
                using var root = SyncDatabase.Command(c, "UPDATE sync_roots SET rescan_requested = 1, next_attempt_at = NULL WHERE root_id = $r;", tx, ("$r", rootId));
                root.ExecuteNonQuery();
            }
        });
        return matched;
    }
}

/// <summary>One file the scan could not use, and why (see <see cref="SyncProblemReasons"/>).</summary>
public sealed record ScanProblem(string RelPath, string Reason, string? Detail = null, long? Size = null);
