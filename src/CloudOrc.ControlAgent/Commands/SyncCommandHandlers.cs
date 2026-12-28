using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Sync;
using CloudOrc.ControlAgent.Backup;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.Sync;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Commands;

/// <summary>
/// AikySpace sync typed commands (spec §08). Like every typed command they arrive signed and
/// allow-listed through <see cref="TypedCommandDispatcher"/>; none of them can run arbitrary code -
/// they only change which folders are read and uploaded.
/// </summary>
public sealed class SyncPolicyApplyHandler(SyncStore store, SyncCoordinator coordinator, IOptions<ControlAgentOptions> agentOptions, TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => SyncCommandTypes.PolicyApply;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var policy = context.Parameters<SyncPolicyApplyParameters>()?.Policy;
        var errors = SyncPathPolicy.Validate(policy, agentOptions.Value.DataDirectory);
        if (errors.Count > 0)
        {
            var code = errors.Any(e => e.Contains("folder", StringComparison.OrdinalIgnoreCase)) ? SyncReasonCodes.PathNotAllowed : SyncReasonCodes.PolicyInvalid;
            return Task.FromResult(TypedCommandDispatcher.Rejected(code, string.Join(" ", errors.Take(5))));
        }

        // store canonical paths only - what is executed is exactly what was validated
        var canonical = new SyncPolicyDocument
        {
            ConnectionId = policy!.ConnectionId,
            State = policy.State,
            Direction = policy.Direction,
            AllowedRoots = policy.AllowedRoots,
            RescanMinutes = policy.RescanMinutes,
            ResourceProfile = policy.ResourceProfile,
            MaxUploadMbps = policy.MaxUploadMbps,
            BandwidthWindows = policy.BandwidthWindows,
            PolicyVersion = policy.PolicyVersion,
            EffectiveHash = policy.EffectiveHash,
            Roots = policy.Roots.Select(r => new SyncRootSpec { RootId = r.RootId, Path = SyncPathPolicy.Canonical(r.Path)!, Excludes = r.Excludes }).ToList()
        };
        store.UpsertPolicy(canonical, time.GetUtcNow());
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = $"Sync policy {canonical.PolicyVersion} applied ({canonical.Roots.Count} folder(s))." });
    }
}

public sealed class SyncPolicyRemoveHandler(SyncStore store, SyncCoordinator coordinator) : ITypedCommandHandler
{
    public string CommandType => SyncCommandTypes.PolicyRemove;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var id = context.Parameters<SyncConnectionParameters>()?.ConnectionId;
        if (!BackupPolicyValidator.IsSafeId(id))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PolicyInvalid, "connectionId is required."));
        }

        var removed = store.RemoveConnection(id!);
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = removed ? "Sync stopped; files already in AikyDrive stay there." : "Nothing to remove." });
    }
}

public sealed class SyncPauseHandler(SyncStore store, SyncCoordinator coordinator) : ITypedCommandHandler
{
    public string CommandType => SyncCommandTypes.Pause;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken) =>
        SyncStateHandlers.Toggle(context, store, coordinator, paused: true);
}

public sealed class SyncResumeHandler(SyncStore store, SyncCoordinator coordinator) : ITypedCommandHandler
{
    public string CommandType => SyncCommandTypes.Resume;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken) =>
        SyncStateHandlers.Toggle(context, store, coordinator, paused: false);
}

public sealed class SyncRescanHandler(SyncStore store, SyncCoordinator coordinator) : ITypedCommandHandler
{
    public string CommandType => SyncCommandTypes.Rescan;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var id = context.Parameters<SyncConnectionParameters>()?.ConnectionId;
        store.RequestRescan(BackupPolicyValidator.IsSafeId(id) ? id : null);
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = "Rescan requested." });
    }
}

/// <summary>sync.revoke - stop immediately and forget local sync state for the connection.</summary>
public sealed class SyncRevokeHandler(SyncStore store, SyncCoordinator coordinator) : ITypedCommandHandler
{
    public string CommandType => SyncCommandTypes.Revoke;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var id = context.Parameters<SyncConnectionParameters>()?.ConnectionId;
        if (!BackupPolicyValidator.IsSafeId(id))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PolicyInvalid, "connectionId is required."));
        }

        store.RemoveConnection(id!);
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = "Sync revoked." });
    }
}

/// <summary>
/// sync.estimate - read-only: how many files/bytes a folder holds before it is synced (AikyDoc §04A
/// "estimate count/bytes, show duplicates and quota", SV-10). Same path rules as a sync root; reads only
/// directory metadata, never file contents.
/// </summary>
public sealed class SyncEstimateHandler(SyncStore store, IOptions<ControlAgentOptions> agentOptions) : ITypedCommandHandler, IInboxResultCompactor
{
    public string CommandType => SyncCommandTypes.Estimate;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<SyncEstimateParameters>() ?? new SyncEstimateParameters();
        var allowed = DiscoveryBrowseHandler.NormalizeRoots(p.AllowedRoots);
        var path = SyncPathPolicy.Canonical(p.Path);
        var reject = SyncPathPolicy.RejectReason(p.Path, allowed, agentOptions.Value.DataDirectory);
        if (path is null || reject is not null)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PathNotAllowed, reject ?? "A local folder path is required."));
        }

        if (!Directory.Exists(path))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.RootMissing, "That folder does not exist on this server."));
        }

        if (p.Excludes.Count > 200 || p.Excludes.Any(e => e is null || e.Length > 260))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PolicyInvalid, "Too many or too long exclude patterns."));
        }

        // files already synced by an existing root of the SAME folder are counted as "already in the cloud"
        IReadOnlyDictionary<string, SyncFileRecord>? cache = null;
        if (BackupPolicyValidator.IsSafeId(p.RootId)
            && store.Roots().FirstOrDefault(r => r.RootId == p.RootId) is { } root
            && string.Equals(SyncPathPolicy.Canonical(root.Path), path, StringComparison.OrdinalIgnoreCase))
        {
            cache = store.Files(root.RootId);
        }

        var budget = TimeSpan.FromSeconds(Math.Clamp(p.MaxSeconds ?? SyncEstimator.DefaultSeconds, 1, SyncEstimator.MaxSeconds));
        return Task.Run(() =>
        {
            var result = SyncEstimator.Estimate(path, new SyncGlob(p.Excludes), cache, p.MaxFileBytes, budget, cancellationToken);
            return new TypedCommandAcceptance
            {
                Accepted = true,
                Message = $"{result.Files} file(s), {result.Bytes} bytes{(result.Truncated ? " (partial: time limit reached)" : "")}.",
                Data = result
            };
        }, cancellationToken);
    }

    /// <summary>A replayed estimate would be stale anyway: keep only the summary line in the inbox.</summary>
    public TypedCommandAcceptance CompactForInbox(TypedCommandAcceptance acceptance) =>
        acceptance.Data is null ? acceptance : new TypedCommandAcceptance { Accepted = acceptance.Accepted, ReasonCode = acceptance.ReasonCode, Message = acceptance.Message };
}

/// <summary>sync.status - read-only: per-root state and the files that are not synced, with the reason (SA-02, SV-25).</summary>
public sealed class SyncStatusHandler(SyncStore store, SyncCoordinator coordinator) : ITypedCommandHandler, IInboxResultCompactor
{
    public const int DefaultProblems = 100;
    public const int MaxProblems = 500;

    public string CommandType => SyncCommandTypes.Status;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<SyncStatusParameters>() ?? new SyncStatusParameters();
        if ((p.ConnectionId is not null && !BackupPolicyValidator.IsSafeId(p.ConnectionId)) || (p.RootId is not null && !BackupPolicyValidator.IsSafeId(p.RootId)))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PolicyInvalid, "Invalid connectionId or rootId."));
        }

        var limit = Math.Clamp(p.MaxProblems ?? DefaultProblems, 0, MaxProblems);
        var live = coordinator.LiveStates;
        var roots = store.Roots()
            .Where(r => (p.ConnectionId is null || r.ConnectionId == p.ConnectionId) && (p.RootId is null || r.RootId == p.RootId))
            .Select(r =>
            {
                var (files, bytes) = store.SyncedTotals(r.RootId);
                var (total, items) = store.Problems(r.RootId, limit);
                return new SyncRootStatus(
                    r.RootId, r.ConnectionId, r.Path, live.TryGetValue(r.RootId, out var s) ? s : r.State, r.FailureCode, r.Generation,
                    r.LastFullScanAt, r.NextAttemptAt, files, bytes, total, items);
            })
            .ToList();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = $"{roots.Count} sync folder(s).", Data = new SyncStatusResult(roots) });
    }

    public TypedCommandAcceptance CompactForInbox(TypedCommandAcceptance acceptance) =>
        acceptance.Data is null ? acceptance : new TypedCommandAcceptance { Accepted = acceptance.Accepted, ReasonCode = acceptance.ReasonCode, Message = acceptance.Message };
}

/// <summary>
/// sync.retry_files - try only the named problem files again (or all of one root). Files that already
/// synced are not re-sent: the next pass re-reads the flagged files and the cloud asks only for changes.
/// </summary>
public sealed class SyncRetryFilesHandler(SyncStore store, SyncCoordinator coordinator) : ITypedCommandHandler
{
    public const int MaxPaths = 500;

    public string CommandType => SyncCommandTypes.RetryFiles;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<SyncRetryFilesParameters>() ?? new SyncRetryFilesParameters();
        if (!BackupPolicyValidator.IsSafeId(p.RootId))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PolicyInvalid, "rootId is required."));
        }

        if (store.Roots().All(r => r.RootId != p.RootId))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.NotConfigured, "This folder is not synced by this server."));
        }

        if (!p.All && (p.Paths.Count == 0 || p.Paths.Count > MaxPaths || p.Paths.Any(x => !IsSafeRelPath(x))))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PolicyInvalid, $"Give 1-{MaxPaths} relative file paths, or all=true."));
        }

        var requested = p.All ? 0 : p.Paths.Count;
        var matched = store.RequestRetry(p.RootId!, p.All ? null : p.Paths);
        if (matched > 0)
        {
            coordinator.Wake();
        }

        return Task.FromResult(new TypedCommandAcceptance
        {
            Accepted = true,
            Message = matched > 0 ? $"{matched} file(s) will be tried again now." : "None of these files has a problem to retry.",
            Data = new SyncRetryFilesResult(p.RootId!, requested, matched)
        });
    }

    /// <summary>Relative, '/'-separated, no drive, no "..", no control characters - a key into the problem list, never a path to open.</summary>
    internal static bool IsSafeRelPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= 1024 && !Path.IsPathRooted(path) && !path.Contains(':')
        && !path.Contains('\\') && !path.Split('/').Any(s => s == "..") && !path.Any(char.IsControl);
}

internal static class SyncStateHandlers
{
    public static Task<TypedCommandAcceptance> Toggle(TypedCommandContext context, SyncStore store, SyncCoordinator coordinator, bool paused)
    {
        var id = context.Parameters<SyncConnectionParameters>()?.ConnectionId;
        if (!BackupPolicyValidator.IsSafeId(id))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.PolicyInvalid, "connectionId is required."));
        }

        if (!store.SetPaused(id!, paused))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(SyncReasonCodes.NotConfigured, "No sync policy for this connection."));
        }

        if (!paused)
        {
            store.RequestRescan(id);
        }

        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = paused ? "Sync paused." : "Sync resumed." });
    }
}
