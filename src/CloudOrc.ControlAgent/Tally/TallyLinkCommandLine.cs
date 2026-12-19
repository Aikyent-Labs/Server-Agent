using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Protocol;
using CloudOrc.Agent.Contracts.Tally;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// <c>CloudOrc.ControlAgent.exe tally-link --token CLT1...</c> (CloudOrcTallySetup.exe "On this CloudOrc server", or by
/// hand): hands a CloudOrc SERVER Tally token to the RUNNING agent service over the local status pipe; the service sends
/// it on its own authenticated WebSocket (<see cref="TallyLinkService"/>) and answers when CloudOrc accepted or refused it.
/// Exit codes: 0 linked, 2 bad arguments / not a token, 20 refused by CloudOrc, 21 agent service not reachable,
/// 22 a Local PC token (use tally-connect).
/// </summary>
public static class TallyLinkCommandLine
{
    public const int ExitLinked = 0;
    public const int ExitInvalidArguments = 2;
    public const int ExitRefused = 20;
    public const int ExitServiceUnavailable = 21;
    public const int ExitWrongMode = 22;

    public static async Task<int> RunAsync(string[] args)
    {
        var token = Argument(args, "--token");
        if (token is null)
        {
            Console.Error.WriteLine("Usage: CloudOrc.ControlAgent.exe tally-link --token CLT1....");
            return ExitInvalidArguments;
        }

        if (!TallyAgentToken.TryParse(token, allowInsecureHttp: true, out var data, out var error))
        {
            Console.Error.WriteLine(error);
            return ExitInvalidArguments;
        }

        if (!data!.IsServer)
        {
            Console.Error.WriteLine(TallyAgentToken.WrongModeMessage(data.Mode) + " (On a PC run: CloudOrc.ControlAgent.exe tally-connect --token ...)");
            return ExitWrongMode;
        }

        LocalStatusResponse? response;
        try
        {
            await using var pipe = new NamedPipeClientStream(".", LocalStatusProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            await pipe.ConnectAsync(15_000, timeout.Token).ConfigureAwait(false);
            var request = JsonSerializer.Serialize(new LocalStatusRequest { Action = LocalStatusProtocol.ActionTallyLink, Code = token.Trim() }, ProtocolJson.Options) + "\n";
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request), timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            response = line is null ? null : JsonSerializer.Deserialize<LocalStatusResponse>(line, ProtocolJson.Options);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"The CloudOrc Agent service on this server did not answer ({ex.Message}). Start the service CloudOrcControlAgent and try again.");
            return ExitServiceUnavailable;
        }

        if (response is null)
        {
            Console.Error.WriteLine("The CloudOrc Agent service on this server did not answer.");
            return ExitServiceUnavailable;
        }

        if (!response.Ok)
        {
            Console.Error.WriteLine($"Tally link refused: {response.Error ?? response.TallyMessage ?? "unknown reason"}");
            return ExitRefused;
        }

        Console.WriteLine(response.TallyMessage ?? "Tally linked to CloudOrc.");
        return ExitLinked;
    }

    internal static string? Argument(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }

            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(name.Length + 1)..];
            }
        }

        return null;
    }
}
