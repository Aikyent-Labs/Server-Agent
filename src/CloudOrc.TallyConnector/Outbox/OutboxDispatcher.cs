using System.Text.Json;
using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Outbox;

public sealed record DispatchCycleResult(int Attempted, DispatchAction? Action, TimeSpan? Delay);

/// <summary>
/// Sends ready outbox rows in batches of ≤50 to POST /api/v1/wa-connector/events. A failed batch pauses the
/// whole dispatcher (the connection is the problem, not the row) using <see cref="BackoffPolicy"/>; a
/// 401 stops dispatching until a new credential is stored.
/// </summary>
public sealed class OutboxDispatcher(
    ConnectorStore store,
    ICloudOrcApi api,
    ConnectorRuntime runtime,
    IOptions<TallyConnectorOptions> options,
    TimeProvider time,
    ILogger<OutboxDispatcher> logger)
{
    private int _consecutiveFailures;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    public DateTimeOffset PausedUntil => _pausedUntil;

    public async Task<DispatchCycleResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        runtime.Refresh();
        if (!runtime.IsActivated || now < _pausedUntil)
        {
            return new DispatchCycleResult(0, null, null);
        }

        var batch = store.ReadyBatch(now, options.Value.EffectiveBatchSize);
        if (batch.Count == 0)
        {
            return new DispatchCycleResult(0, null, null);
        }

        var events = batch.Select(ToDto).ToList();
        var result = await api.SendEventsAsync(new EventsRequest(events), cancellationToken).ConfigureAwait(false);
        var decision = BackoffPolicy.Decide(result.StatusCode, result.RetryAfter, _consecutiveFailures, Random.Shared.NextDouble());
        now = time.GetUtcNow();

        switch (decision.Action)
        {
            case DispatchAction.Success:
                _consecutiveFailures = 0;
                var statuses = (result.Body?.Results ?? [])
                    .Where(r => r.IdempotencyKey is not null)
                    .GroupBy(r => r.IdempotencyKey!, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Last().Status ?? "accepted", StringComparer.Ordinal);
                store.MarkSent(batch.Select(r => (r.Seq, statuses.GetValueOrDefault(r.IdempotencyKey, "accepted"))), now);
                logger.LogInformation("Sent {Count} event(s) to CloudOrc.", batch.Count);
                break;

            case DispatchAction.Retry:
                _consecutiveFailures++;
                _pausedUntil = now + decision.Delay;
                store.ScheduleRetry(batch.Select(r => r.Seq), _pausedUntil, result.Error ?? $"HTTP {result.StatusCode}");
                logger.LogWarning("Event dispatch failed ({Error}); {Count} event(s) kept, retry in {Delay:N0} s.",
                    result.Error ?? $"HTTP {result.StatusCode}", batch.Count, decision.Delay.TotalSeconds);
                break;

            case DispatchAction.StopReactivationRequired:
                runtime.MarkAuthInvalid();
                break;

            case DispatchAction.Reject:
                _consecutiveFailures = 0;
                store.MarkRejected(batch.Select(r => r.Seq), $"http_{result.StatusCode}", now);
                logger.LogError("CloudOrc rejected a batch of {Count} event(s) with HTTP {Status}; they will not be retried.", batch.Count, result.StatusCode);
                break;
        }

        return new DispatchCycleResult(batch.Count, decision.Action, decision.Delay);
    }

    internal static EventDto ToDto(OutboxRow row)
    {
        var payload = JsonSerializer.Deserialize<EventPayload>(row.PayloadJson, ConnectorJson.Options) ?? new EventPayload();
        if (row.DocumentRef is not null)
        {
            payload = payload with { DocumentRef = row.DocumentRef };
        }

        return new EventDto(row.EventType, row.IdempotencyKey, row.CompanyGuid, row.VoucherGuid, row.AlterId, row.OccurredAt, payload);
    }
}

public sealed class OutboxDispatcherService(OutboxDispatcher dispatcher, ILogger<OutboxDispatcherService> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await dispatcher.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (result.Action == DispatchAction.Success)
                {
                    continue; // drain the queue quickly
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox dispatch cycle failed.");
            }

            try
            {
                await Task.Delay(IdleDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
