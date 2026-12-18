using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;

namespace CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;

/// <summary>A fixed, READ-ONLY check the backend may ask for. Never changes the server, never returns secrets.</summary>
public interface IDiagnoseCheck
{
    string Kind { get; }

    Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken);
}

/// <summary>
/// Runs the checks of one diagnose request one after the other, each with its own timeout. A check that does not
/// stop in time (e.g. a blocking Windows call) is abandoned and answered "timed out". Unknown kinds answer
/// ok = null, "unsupported". All text is passed through <see cref="SecretRedactor"/> as a last line of defence.
/// </summary>
public sealed class DiagnoseRunner(IEnumerable<IDiagnoseCheck> checks, TimeSpan checkTimeout)
{
    public const int MaxChecksPerRequest = 25;

    private readonly Dictionary<string, IDiagnoseCheck> _checks = checks.ToDictionary(c => c.Kind, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> Kinds => _checks.Keys;

    public async Task<List<DiagnoseCheckResult>> RunAsync(DiagnoseRequest request, CancellationToken cancellationToken)
    {
        var results = new List<DiagnoseCheckResult>();
        foreach (var check in request.Checks.Take(MaxChecksPerRequest))
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(Scrub(await RunOneAsync(check, cancellationToken).ConfigureAwait(false)));
        }

        return results;
    }

    private async Task<DiagnoseCheckResult> RunOneAsync(DiagnoseCheckRequest request, CancellationToken cancellationToken)
    {
        var kind = request.Kind ?? "";
        if (!_checks.TryGetValue(kind, out var check))
        {
            return DiagnoseCheckResult.Unsupported(kind);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(checkTimeout);
        var task = Task.Run(() => check.RunAsync(request.Params, timeout.Token), CancellationToken.None);
        try
        {
            var finished = await Task.WhenAny(task, Task.Delay(checkTimeout, cancellationToken)).ConfigureAwait(false);
            if (finished != task)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observe a late failure
                return DiagnoseCheckResult.Failed(kind, $"timed out after {checkTimeout.TotalSeconds:F0}s");
            }

            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return DiagnoseCheckResult.Failed(kind, $"timed out after {checkTimeout.TotalSeconds:F0}s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DiagnoseCheckResult.Failed(kind, $"check failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static DiagnoseCheckResult Scrub(DiagnoseCheckResult result) => new()
    {
        Kind = result.Kind,
        Ok = result.Ok,
        Detail = SecretRedactor.Redact(result.Detail) ?? "",
        Evidence = result.Evidence.ToDictionary(kv => kv.Key, kv => ScrubValue(kv.Value))
    };

    private static object? ScrubValue(object? value) => value switch
    {
        string s => SecretRedactor.Redact(s),
        _ => value
    };
}
