using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.DriveGuard;
using CloudOrc.ControlAgent.Workspace;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.DriveGuard;

/// <summary>
/// Local pipe for the Tally launcher (CloudeLaunchTally.ps1): one JSON line in ("these drives are visible in my
/// session"), one JSON line out (ok / recheck / wrong). The user is the OS identity of the pipe client - a request
/// can only ever check (and fix) its own account. Local authenticated users only, network denied.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DriveGuardPipeServer(DriveGuardService guard, ILogger<DriveGuardPipeServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Drive Guard pipe listening on '{Pipe}'.", DriveGuardProtocol.PipeName);
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    DriveGuardProtocol.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    CreateSecurity());

                await server.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                var connection = server;
                server = null;
                _ = Task.Run(() => ServeAsync(connection, stoppingToken), CancellationToken.None);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Drive Guard pipe error; recreating.");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        await using (pipe)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var line = await ReadLineAsync(pipe, timeout.Token).ConfigureAwait(false);

                PipeClientIdentity? caller = null;
                try
                {
                    caller = PipeClientIdentity.Resolve(pipe);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Drive Guard pipe: could not identify the client.");
                }

                DriveGuardPipeResponse response;
                var request = Parse(line);
                if (caller is null || !caller.IsInteractiveUser)
                {
                    response = new DriveGuardPipeResponse { Ok = true, Verdict = DriveGuardVerdicts.NotManaged, Message = "Not a signed-in user session." };
                }
                else if (request?.Action != DriveGuardProtocol.ActionCheck)
                {
                    response = new DriveGuardPipeResponse { Ok = true, Verdict = DriveGuardVerdicts.NotManaged, Message = "Unknown action." };
                }
                else
                {
                    var visible = (request.Visible ?? []).Take(26).ToList();
                    response = await guard.CheckLaunchAsync(caller.BareUserName, visible, request.Final, timeout.Token).ConfigureAwait(false);
                }

                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, DriveGuardProtocol.JsonOptions) + "\n");
                await pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
                await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                logger.LogDebug(ex, "Drive Guard pipe client disconnected.");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Drive Guard pipe request failed.");
            }
        }
    }

    internal static DriveGuardPipeRequest? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<DriveGuardPipeRequest>(line, DriveGuardProtocol.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[DriveGuardProtocol.MaxPipeMessageBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer[total] == (byte)'\n')
            {
                return Encoding.UTF8.GetString(buffer, 0, total);
            }

            total += read;
        }

        return total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total);
    }
}
