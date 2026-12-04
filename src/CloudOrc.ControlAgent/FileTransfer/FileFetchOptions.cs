namespace CloudOrc.ControlAgent.FileTransfer;

/// <summary>"FileFetch" section: limits of the fast file transfer (file.fetch).</summary>
public sealed class FileFetchOptions
{
    public const string SectionName = "FileFetch";

    /// <summary>Range requests at once when the command does not say (each on its own HTTP/1.1 connection).</summary>
    public int DefaultParallel { get; set; } = 6;

    public int MaxParallel { get; set; } = 16;

    public long DefaultChunkBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>Transfers running at once on this server; more wait their turn (so one server's link is not flooded).</summary>
    public int MaxConcurrentTransfers { get; set; } = 3;

    /// <summary>How long a transfer may wait for a free slot before it is refused as busy.</summary>
    public int QueueWaitSeconds { get; set; } = 900;

    /// <summary>Tries per range request (network drop, 5xx) before the transfer fails; waits 1, 2, 4 ... 30 s between.</summary>
    public int ChunkAttempts { get; set; } = 8;

    public int ChunkTimeoutSeconds { get; set; } = 180;

    public long MaxFileBytes { get; set; } = 20L * 1024 * 1024 * 1024;

    /// <summary>
    /// Extra hosts files may be fetched from. The backend host (BackendConnection.Url) and hosts in its parent
    /// domain are always allowed.
    /// </summary>
    public string[] AllowedHosts { get; set; } = [];

    /// <summary>Tests only: allow http:// on localhost.</summary>
    public bool AllowLoopbackHttp { get; set; }
}
