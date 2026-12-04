using System.Text.Json.Serialization;

namespace CloudOrc.Agent.Contracts.FileTransfer;

/// <summary>
/// Fast file transfer to the server (Explorer uploads). The backend stages the uploaded file and sends a signed
/// "file.fetch" command; the Control Agent downloads it itself with several HTTP/1.1 range requests at once
/// (each on its own connection, so a per-connection speed limit applies to each part, not to the whole file),
/// checks the SHA-256 and moves it into place. No PowerShell, no base64. Wire strings must match the backend
/// (backend/src/modules/fileTransfer).
/// </summary>
public static class FileTransferCommandTypes
{
    public const string Fetch = "file.fetch";

    public static bool IsFileTransfer(string? commandType) => commandType is Fetch;
}

public static class FileTransferCapabilities
{
    /// <summary>Advertised in HELLO: this agent runs <see cref="FileTransferCommandTypes.Fetch"/>.</summary>
    public const string FetchV1 = "file.fetch.v1";
}

public static class FileTransferReasonCodes
{
    public const string Invalid = "FILE_FETCH_INVALID";
    public const string HostNotAllowed = "FILE_FETCH_HOST_NOT_ALLOWED";
    public const string PathNotAllowed = "FILE_FETCH_PATH_NOT_ALLOWED";
    public const string DownloadFailed = "FILE_FETCH_DOWNLOAD_FAILED";
    public const string SizeMismatch = "FILE_FETCH_SIZE_MISMATCH";
    public const string HashMismatch = "FILE_FETCH_HASH_MISMATCH";
    public const string WriteFailed = "FILE_FETCH_WRITE_FAILED";
    public const string Busy = "FILE_FETCH_BUSY";
}

public sealed class FileFetchParameters
{
    /// <summary>Caller's id for this transfer ([A-Za-z0-9._-], max 80). Same id = resume the same partial file.</summary>
    [JsonPropertyName("transferId")] public string? TransferId { get; init; }

    /// <summary>Absolute https URL of the staged file (must answer HTTP Range requests for parallel download).</summary>
    [JsonPropertyName("url")] public string? Url { get; init; }

    /// <summary>Absolute local path of the final file (fixed drive, no "..", not a system folder).</summary>
    [JsonPropertyName("destinationPath")] public string? DestinationPath { get; init; }

    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }

    /// <summary>Lower-case or upper-case hex SHA-256 of the whole file.</summary>
    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    /// <summary>Parallel range requests (1-16). Default from agent configuration (6).</summary>
    [JsonPropertyName("parallel")] public int? Parallel { get; init; }

    /// <summary>Bytes per range request (256 KiB - 64 MiB). Default from agent configuration (8 MiB).</summary>
    [JsonPropertyName("chunkBytes")] public long? ChunkBytes { get; init; }
}

/// <summary>TypedCommandAcceptance.data of an accepted file.fetch.</summary>
public sealed class FileFetchResult
{
    [JsonPropertyName("transferId")] public required string TransferId { get; init; }
    [JsonPropertyName("destinationPath")] public required string DestinationPath { get; init; }
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; init; }
    [JsonPropertyName("parallel")] public int Parallel { get; init; }
    [JsonPropertyName("ranged")] public bool Ranged { get; init; }
    /// <summary>Bytes already on disk from an earlier, interrupted attempt (not downloaded again).</summary>
    [JsonPropertyName("resumedBytes")] public long ResumedBytes { get; init; }
}
