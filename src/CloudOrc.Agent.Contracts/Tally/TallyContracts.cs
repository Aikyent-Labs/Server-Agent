using System.Text.Json.Serialization;

namespace CloudOrc.Agent.Contracts.Tally;

/// <summary>
/// WhatsApp "Connect Tally" on hosted servers: the Server Agent itself runs the Tally Connector of each subscription
/// (no download, no separate service). Wire strings MUST match the CloudOrc backend: backupV2/bv2.constants.js
/// (COMMAND_TYPES.TALLY_*, CAPABILITIES.TALLY_HOSTED_V1) and whatsapp/wa.tallyHosted.js.
/// </summary>
public static class TallyCommandTypes
{
    /// <summary>Start (or restart with new settings) the connector of one subscription.</summary>
    public const string Apply = "tally.subscription.apply";

    /// <summary>Stop the connector of one subscription, restore its tally.ini and delete its state.</summary>
    public const string Remove = "tally.subscription.remove";

    public static bool IsTally(string? commandType) => commandType is Apply or Remove;
}

public static class TallyCapabilities
{
    public const string HostedV1 = "tally.hosted.v1";
}

public static class TallyReasonCodes
{
    public const string Invalid = "TALLY_INVALID";
    public const string Disabled = "TALLY_DISABLED";
    public const string StartFailed = "TALLY_START_FAILED";
}

public sealed class TallyApplyParameters
{
    [JsonPropertyName("subscriptionId")]
    public string? SubscriptionId { get; init; }

    /// <summary>CloudOrc API base the connector talks to (heartbeat, events).</summary>
    [JsonPropertyName("apiBaseUrl")]
    public string? ApiBaseUrl { get; init; }

    [JsonPropertyName("allowInsecureHttp")]
    public bool AllowInsecureHttp { get; init; }

    /// <summary>One-time code; used only when this subscription has no stored credential yet.</summary>
    [JsonPropertyName("activationCode")]
    public string? ActivationCode { get; init; }

    [JsonPropertyName("tallyPort")]
    public int TallyPort { get; init; }

    /// <summary>Comma-separated Windows users of the subscription (their Tally is the one read).</summary>
    [JsonPropertyName("windowsUsers")]
    public string? WindowsUsers { get; init; }

    /// <summary>The subscription's tally.ini when known; otherwise it is looked up under <see cref="SearchRoot"/>.</summary>
    [JsonPropertyName("tallyIni")]
    public string? TallyIni { get; init; }

    [JsonPropertyName("searchRoot")]
    public string? SearchRoot { get; init; }
}

public sealed class TallyRemoveParameters
{
    [JsonPropertyName("subscriptionId")]
    public string? SubscriptionId { get; init; }

    [JsonPropertyName("tallyIni")]
    public string? TallyIni { get; init; }
}

/// <summary>data of an accepted tally.subscription.apply.</summary>
public sealed class TallyApplyResult
{
    [JsonPropertyName("running")]
    public bool Running { get; init; }

    /// <summary>tally.ini that now has the subscription's port, or null (not found / not writable).</summary>
    [JsonPropertyName("tallyIni")]
    public string? TallyIni { get; init; }

    /// <summary>An old separately installed connector service of this subscription was removed.</summary>
    [JsonPropertyName("legacyRemoved")]
    public bool LegacyRemoved { get; init; }

    [JsonPropertyName("activated")]
    public bool Activated { get; init; }
}
