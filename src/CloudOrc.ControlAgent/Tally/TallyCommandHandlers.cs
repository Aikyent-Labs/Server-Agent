using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Commands;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// tally.subscription.apply: start (or restart) one subscription's Tally connector inside the agent and answer with the
/// result at once - activation refused, CloudOrc unreachable, bad parameters come back in the same reply. Signed and
/// allow-listed like every typed command; it cannot run anything but the built-in connector.
/// </summary>
public sealed class TallyApplyHandler(TallyHostManager manager) : ITypedCommandHandler
{
    public string CommandType => TallyCommandTypes.Apply;

    public async Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<TallyApplyParameters>();
        if (p is null)
        {
            return TypedCommandDispatcher.Rejected(TallyReasonCodes.Invalid, "Parameters are missing.");
        }

        try
        {
            var result = await manager.ApplyAsync(p, cancellationToken).ConfigureAwait(false);
            return new TypedCommandAcceptance
            {
                Accepted = true,
                Message = result.LegacyRemoved ? "Tally connector runs in the Server Agent (old service removed)." : "Tally connector runs in the Server Agent.",
                Data = result,
            };
        }
        catch (TallyCommandException ex)
        {
            return TypedCommandDispatcher.Rejected(ex.ReasonCode, ex.Message);
        }
    }
}

/// <summary>tally.subscription.remove: stop one subscription's connector, restore its tally.ini, delete its state.</summary>
public sealed class TallyRemoveHandler(TallyHostManager manager) : ITypedCommandHandler
{
    public string CommandType => TallyCommandTypes.Remove;

    public async Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<TallyRemoveParameters>();
        if (p is null)
        {
            return TypedCommandDispatcher.Rejected(TallyReasonCodes.Invalid, "Parameters are missing.");
        }

        try
        {
            var removed = await manager.RemoveAsync(p, cancellationToken).ConfigureAwait(false);
            return new TypedCommandAcceptance { Accepted = true, Message = removed ? "Tally connector removed." : "Nothing to remove." };
        }
        catch (TallyCommandException ex)
        {
            return TypedCommandDispatcher.Rejected(ex.ReasonCode, ex.Message);
        }
    }
}
