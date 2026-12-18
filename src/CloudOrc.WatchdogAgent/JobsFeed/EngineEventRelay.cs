using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CloudOrc.WatchdogAgent.JobsFeed;

/// <summary>
/// Second delivery path for provisioning engine events. The Control Agent writes every event to its durable outbox
/// before sending it and deletes the row only when the backend acknowledged it; a row older than
/// <see cref="JobsFeedOptions.RelayAfterSeconds"/> therefore means "not delivered" (Control Agent down, its
/// connection broken, or its outbox in backoff). The Watchdog then POSTs the very same body to the very same
/// endpoint (api/v1/provisioning/agent/jobs/{jobId}/events). Safe to double-send: the backend de-duplicates on
/// eventId (provisioning_engine_events.event_id, 409 on a repeat) and the Control Agent deletes its row when its
/// own later attempt gets that 409. The Watchdog never writes to the Control Agent's database.
///
/// Also posts the informational "job.stuck" event (unknown types are stored but change no job state on the backend).
/// </summary>
public sealed class EngineEventRelay(
    IControlAgentJobSource source,
    IJobsFeedTransport transport,
    JobsFeedOptions options,
    EndpointGate gate,
    TimeProvider time,
    ILogger logger)
{
    public const string StuckEventType = "job.stuck";
    private const int BatchSize = 50;

    // eventIds this Watchdog already delivered (or gave up on), until the Control Agent's outbox drops them.
    private readonly Dictionary<string, DateTimeOffset> _handled = new(StringComparer.Ordinal);

    public int RelayedTotal { get; private set; }

    /// <returns>How many events were delivered in this pass.</returns>
    public async Task<int> RelayPendingAsync(CancellationToken cancellationToken)
    {
        if (!options.RelayEnabled || !gate.IsOpen)
        {
            return 0;
        }

        var now = time.GetUtcNow();
        var pending = source.ReadPendingEngineEvents(now - TimeSpan.FromSeconds(Math.Max(1, options.RelayAfterSeconds)), BatchSize);

        // Rows the Control Agent has since delivered are gone from the outbox: forget them.
        var stillPending = pending.Select(p => p.EventId).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _handled.Keys.Where(k => !stillPending.Contains(k) && now - _handled[k] > TimeSpan.FromMinutes(1)).ToList())
        {
            _handled.Remove(gone);
        }

        var delivered = 0;
        foreach (var item in pending)
        {
            if (_handled.ContainsKey(item.EventId))
            {
                continue;
            }

            var response = await transport.PostJsonAsync(item.Route, item.Payload, cancellationToken).ConfigureAwait(false);
            if (gate.Record(response, duplicateIsSuccess: true))
            {
                _handled[item.EventId] = now;
                delivered++;
                RelayedTotal++;
                logger.LogInformation(
                    "Relayed provisioning event {EventId} of job {JobId}: the Control Agent had not delivered it for {Seconds:F0}s ({Status}).",
                    item.EventId, item.JobId, (now - item.CreatedAt).TotalSeconds, response.IsDuplicate ? "backend already had it" : "delivered");
                continue;
            }

            if (response.StatusCode is 400 or 403 or 413 or 422)
            {
                // The backend refuses this body for good; the Control Agent parks it as dead the same way.
                _handled[item.EventId] = now;
                logger.LogWarning("Backend rejected relayed event {EventId} ({Status}); not relaying it again.", item.EventId, response.Describe());
                continue;
            }

            break; // transient / 404: keep order, the gate decides when to try again
        }

        return delivered;
    }

    /// <summary>One informational "job.stuck" event per job (the caller throttles). Returns true when the backend took it.</summary>
    public async Task<bool> SendStuckAsync(StuckJob stuck, ActiveJob job, CancellationToken cancellationToken)
    {
        if (!options.SendStuckEvents || !gate.IsOpen)
        {
            return false;
        }

        var now = time.GetUtcNow();
        var json = BuildStuckEvent(stuck, job, transport.AgentId, now);
        var response = await transport.PostJsonAsync(EventsRoute(job.JobId), json, cancellationToken).ConfigureAwait(false);
        var ok = gate.Record(response, duplicateIsSuccess: true);
        if (ok)
        {
            logger.LogWarning("Provisioning job {JobId} looks stuck: {Reason}. Reported to the backend.", job.JobId, stuck.Reason);
        }

        return ok;
    }

    internal static string EventsRoute(string jobId) => $"api/v1/provisioning/agent/jobs/{Uri.EscapeDataString(jobId)}/events";

    /// <summary>
    /// Same shape as ProvisioningJobEvent. Sequence = the job's current last sequence, so the backend's
    /// last_sequence (GREATEST) does not move; no stepKey, so no step row is touched; the step is named in the message.
    /// </summary>
    internal static string BuildStuckEvent(StuckJob stuck, ActiveJob job, string? agentId, DateTimeOffset now) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["eventId"] = $"{job.JobId}:watchdog-stuck:{now.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}",
            ["jobId"] = job.JobId,
            ["sequence"] = job.LastSequence,
            ["type"] = StuckEventType,
            ["agentId"] = agentId,
            ["at"] = now,
            ["jobState"] = job.State,
            ["message"] = stuck.StepKey is null ? stuck.Reason : $"[{stuck.StepKey}] {stuck.Reason}",
            ["source"] = "watchdog",
            ["quietSince"] = stuck.QuietSince
        });
}
