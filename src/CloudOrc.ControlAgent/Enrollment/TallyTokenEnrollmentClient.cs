using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Enrollment;
using CloudOrc.Agent.Contracts.Tally;

namespace CloudOrc.ControlAgent.Enrollment;

/// <summary>
/// CloudOrc Tally Agent on a customer's own PC (Aiky Fusion §12): connect - and reconnect - with the Local PC Tally
/// token. POST {token's address}/api/v1/agent/tally/connect {token, endpoint_binding, agent_version}. The answer is the
/// same <see cref="EnrollmentResponse"/> as an activation code, so <see cref="EnrollmentFinalizer"/> stores it the same
/// way. The token never expires and binds to the first machine that uses it: the backend refuses it on any other
/// machine (409 TOKEN_BOUND_TO_OTHER_SYSTEM) and gives this machine a NEW credential on every connect.
/// </summary>
public sealed class TallyTokenEnrollmentClient(HttpClient httpClient)
{
    public async Task<EnrollmentOutcome> ConnectAsync(
        TallyAgentTokenData token,
        string rawToken,
        EndpointBinding binding,
        string agentVersion,
        CancellationToken cancellationToken)
    {
        if (!token.IsLocal)
        {
            return EnrollmentOutcome.Failure(TallyAgentToken.WrongModeMessage(token.Mode));
        }

        var request = new TallyTokenConnectRequest
        {
            Token = rawToken.Trim(),
            EndpointBinding = binding,
            AgentVersion = agentVersion
        };

        HttpResponseMessage response;
        try
        {
            var url = new Uri(new Uri(token.ApiBase + "/"), ControlPlaneRoutes.AgentTallyConnect);
            response = await httpClient.PostAsJsonAsync(url, request, Transport.BackendApiClient.SnakeCaseJson, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return EnrollmentOutcome.Failure($"Could not reach CloudOrc ({token.ApiBase}). Check the internet connection and try again. ({ex.Message})");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var serverMessage = await ReadErrorMessageAsync(response, cancellationToken).ConfigureAwait(false);
                return EnrollmentOutcome.Failure(serverMessage ?? response.StatusCode switch
                {
                    // CloudOrc always explains a refused token itself (serverMessage). A bare 400/404/5xx comes from
                    // something in between - a stopped tunnel, a proxy, a wrong address - so never blame the token.
                    HttpStatusCode.BadRequest or HttpStatusCode.NotFound or >= HttpStatusCode.InternalServerError =>
                        $"The CloudOrc server is not reachable at {token.ApiBase} right now (answer {(int)response.StatusCode}). The token was not checked. Try again later, or create a new token if the CloudOrc address has changed.",
                    HttpStatusCode.Gone => "This Tally token was revoked in CloudOrc. Ask for a new token.",
                    HttpStatusCode.Conflict => "This Tally token is already connected to another computer. Use \"Release system\" in the CloudOrc portal first.",
                    HttpStatusCode.TooManyRequests => "Too many attempts. Wait a few minutes and try again.",
                    HttpStatusCode.Forbidden => "The owner of this Tally token is not active in CloudOrc.",
                    _ => $"Connecting failed ({(int)response.StatusCode})."
                });
            }

            EnrollmentResponse? payload;
            try
            {
                payload = await response.Content.ReadFromJsonAsync<EnrollmentResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return EnrollmentOutcome.Failure("CloudOrc returned an unreadable answer.");
            }

            if (payload is null || string.IsNullOrWhiteSpace(payload.AgentId) || string.IsNullOrWhiteSpace(payload.ServerId)
                || string.IsNullOrWhiteSpace(payload.BackendUrl) || string.IsNullOrWhiteSpace(payload.Credential))
            {
                return EnrollmentOutcome.Failure("CloudOrc returned an incomplete answer.");
            }

            return EnrollmentOutcome.Success(payload);
        }
    }

    /// <summary>The backend's readable message ({"error":{"code","message"}}), or null.</summary>
    private static async Task<string?> ReadErrorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object
                && err.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                var m = msg.GetString();
                return string.IsNullOrWhiteSpace(m) ? null : m.Length > 300 ? m[..300] : m;
            }
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or TaskCanceledException)
        {
            // fall back to the status text
        }

        return null;
    }
}
