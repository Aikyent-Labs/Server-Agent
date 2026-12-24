using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Diagnostics;
using CloudOrc.ControlAgent.Commands;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// agent.logs.tail (typed, allowlisted, read-only): the last 1-200 lines of the tally-gateway log, so the portal can
/// show what the agent did without anybody logging into the PC. Only the tally-gateway log is allowlisted - it never
/// contains bodies, secrets, tokens or signatures.
/// </summary>
public sealed class AgentLogsTailHandler(TallyGatewayLog log) : ITypedCommandHandler
{
    public string CommandType => AgentLogCommandTypes.Tail;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<AgentLogsTailParameters>();
        var name = p?.Log ?? AgentLogNames.TallyGateway;
        if (!string.Equals(name, AgentLogNames.TallyGateway, StringComparison.Ordinal))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected("LOG_NOT_ALLOWED", $"Log '{Truncate(name)}' is not allowlisted (allowed: {AgentLogNames.TallyGateway})."));
        }

        if (p?.Lines is { } n && n is < 1 or > 200)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected("INVALID_PARAMETERS", "lines must be 1-200."));
        }

        var (lines, files) = log.Tail(p?.Lines ?? 200);
        return Task.FromResult(new TypedCommandAcceptance
        {
            Accepted = true,
            Data = new AgentLogsTailResult { Log = name, Lines = lines, Files = files }
        });
    }

    private static string Truncate(string s) => s.Length <= 40 ? s : s[..40];
}

/// <summary>
/// Re-reads the Tally listen ports every <see cref="TallyGatewayOptions.PortRescanSeconds"/> (default 5 min) even when
/// nothing asks, so the allowlist (and its log line) follows a Tally that moved ports. Requests still trigger an
/// on-demand read for an unknown port.
/// </summary>
public sealed class TallyPortRescanService(TallyPortAllowlist ports, IOptions<TallyGatewayOptions> options, ILogger<TallyPortRescanService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var every = TimeSpan.FromSeconds(Math.Clamp(options.Value.PortRescanSeconds, 30, 3600));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ports.Discovered(forceRefresh: true);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Tally port rescan failed.");
            }

            try
            {
                await Task.Delay(every, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
