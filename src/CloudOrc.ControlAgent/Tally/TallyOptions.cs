namespace CloudOrc.ControlAgent.Tally;

/// <summary>appsettings "Tally": the hosted Tally Connector module (one connector per subscription, in this process).</summary>
public sealed class TallyOptions
{
    public const string SectionName = "Tally";

    /// <summary>Advertise tally.hosted.v1 and run the connectors. false = switched off at once (kill switch).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Per-subscription state (credential, outbox) lives in {StateRoot}\s-&lt;sub8&gt; - the same folder the old
    /// separately installed connector used, so its credential and outbox carry over.</summary>
    public string StateRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CloudOrc", "TallyConnector");

    /// <summary>Binaries of the old separately installed connector; deleted once no old service is left.</summary>
    public string LegacyBinRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CloudOrc", "TallyConnector");

    public int PollIntervalSeconds { get; set; } = 30;
}
