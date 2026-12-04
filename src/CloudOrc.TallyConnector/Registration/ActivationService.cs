using System.Text.RegularExpressions;
using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.State;
using Microsoft.Extensions.Logging;

namespace CloudOrc.TallyConnector.Registration;

public enum ActivationOutcome
{
    Activated,
    InvalidCode,
    Rejected,
    Unreachable,
}

/// <summary>
/// Redeems an activation code: POST /api/v1/wa-connector/register { activationCode, machineName,
/// connectorVersion } → { connectorId, credential, organizationName }; the credential is stored with DPAPI.
/// </summary>
public sealed partial class ActivationService(ICloudOrcApi api, CredentialStore credentials, TimeProvider time, ILogger<ActivationService> logger)
{
    public static string? NormalizeCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var c = code.Trim().ToUpperInvariant();
        return CodePattern().IsMatch(c) ? c : null;
    }

    public async Task<ActivationOutcome> ActivateAsync(string code, CancellationToken cancellationToken)
    {
        var normalized = NormalizeCode(code);
        if (normalized is null)
        {
            logger.LogError("Activation code format is invalid (expected WATC-XXXX-XXXX).");
            return ActivationOutcome.InvalidCode;
        }

        var result = await api.RegisterAsync(new RegisterRequest(normalized, Environment.MachineName, ConnectorVersion.Current), cancellationToken).ConfigureAwait(false);
        if (result.StatusCode == 0 || result.StatusCode >= 500 || result.StatusCode == 429)
        {
            logger.LogError("CloudOrc could not be reached for activation ({Error}).", result.Error);
            return ActivationOutcome.Unreachable;
        }

        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.Body?.Credential) || string.IsNullOrWhiteSpace(result.Body?.ConnectorId))
        {
            logger.LogError("CloudOrc rejected the activation code (HTTP {Status}). Codes are single-use and expire - generate a new one in CloudOrc.", result.StatusCode);
            return ActivationOutcome.Rejected;
        }

        var body = result.Body!;
        credentials.Save(new ConnectorIdentity(body.ConnectorId!, body.OrganizationName, time.GetUtcNow()), body.Credential!);
        logger.LogInformation("Tally Connector activated for {Organization} (connector {ConnectorId}).", body.OrganizationName ?? "(unknown organisation)", body.ConnectorId);
        return ActivationOutcome.Activated;
    }

    [GeneratedRegex(@"^WATC(-[A-Z0-9]{4}){2,4}$")]
    private static partial Regex CodePattern();
}
