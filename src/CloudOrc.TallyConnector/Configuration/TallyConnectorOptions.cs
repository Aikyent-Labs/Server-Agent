namespace CloudOrc.TallyConnector.Configuration;

/// <summary>
/// Connector settings: appsettings.json section "TallyConnector", optionally overridden by
/// <c>{StateDirectory}\connector.settings.json</c> (same section name) and command-line args.
/// </summary>
public sealed class TallyConnectorOptions
{
    public const string SectionName = "TallyConnector";

    /// <summary>CloudOrc API base URL, e.g. https://api.cloudorc.com (https only unless DevelopmentAllowInsecureHttp).</summary>
    public string ApiBaseUrl { get; set; } = "";

    public bool DevelopmentAllowInsecureHttp { get; set; }

    /// <summary>Optional activation code (WATC-XXXX-XXXX) used on first start when no credential is stored.</summary>
    public string? ActivationCode { get; set; }

    public string TallyHost { get; set; } = "127.0.0.1";

    public int TallyPort { get; set; } = 9000;

    /// <summary>
    /// Hosted (multi-user) server: comma-separated Windows user names of the customer. When set, the connector
    /// finds the Tally running in those users' sessions and uses the port it listens on (TallyPort = preferred).
    /// The server can replace the list via the heartbeat (tallyWindowsUsers). Empty = single-user machine.
    /// </summary>
    public string? TallyWindowsUsers { get; set; }

    public int TallyTimeoutSeconds { get; set; } = 30;

    /// <summary>Default poll interval; the server may override it via the heartbeat response (pollSeconds).</summary>
    public int PollIntervalSeconds { get; set; } = 60;

    /// <summary>Voucher date window (days back from today) used for every voucher request.</summary>
    public int LookbackDays { get; set; } = 30;

    /// <summary>false (default): the first time a company / event type is seen, existing vouchers are baselined, not sent.</summary>
    public bool BackfillOnFirstRun { get; set; }

    /// <summary>Optional folder where Tally exports invoice PDFs; empty = no document upload.</summary>
    public string? PdfExportFolder { get; set; }

    /// <summary>Empty = %ProgramData%\CloudOrc\TallyConnector\state.</summary>
    public string? StateDirectory { get; set; }

    public int OutboxMaxRows { get; set; } = 10_000;

    public int OutboxMaxAgeDays { get; set; } = 14;

    public int EventBatchSize { get; set; } = 50;

    /// <summary>Country code used for 10-digit numbers without a prefix.</summary>
    public string DefaultCountryCode { get; set; } = "91";

    public static string DefaultStateDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CloudOrc", "TallyConnector", "state");

    public string ResolvedStateDirectory =>
        string.IsNullOrWhiteSpace(StateDirectory) ? DefaultStateDirectory : StateDirectory!;

    public string LogsDirectory => Path.Combine(ResolvedStateDirectory, "logs");

    public string DatabasePath => Path.Combine(ResolvedStateDirectory, "tallyconnector.db");

    public static string SettingsFileFor(string stateDirectory) => Path.Combine(stateDirectory, "connector.settings.json");

    public int EffectiveBatchSize => Math.Clamp(EventBatchSize, 1, 50);

    /// <summary>Throws when the API URL is unusable (empty, not absolute, or plain http without the dev flag).</summary>
    public Uri ValidatedApiBase()
    {
        if (string.IsNullOrWhiteSpace(ApiBaseUrl) || !Uri.TryCreate(ApiBaseUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("TallyConnector.ApiBaseUrl is missing or not an absolute URL.");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && DevelopmentAllowInsecureHttp))
        {
            throw new InvalidOperationException(
                $"TallyConnector.ApiBaseUrl ('{ApiBaseUrl}') must use https:// (http:// only with DevelopmentAllowInsecureHttp=true for local testing).");
        }

        return uri;
    }
}
