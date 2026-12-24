using System.Text.Json.Serialization;

namespace CloudOrc.Agent.Contracts.Diagnostics;

/// <summary>
/// agent.logs.tail: read-only, allowlisted view of one agent log so the portal can show it without anybody logging
/// into the PC. Only logs that never contain secrets, tokens or request/response bodies are allowlisted
/// (today: the tally-gateway log). Advertised as <c>agent.logs.tail@1</c>.
/// </summary>
public static class AgentLogCommandTypes
{
    public const string Tail = "agent.logs.tail";

    public static bool IsLogs(string? commandType) => commandType is Tail;
}

/// <summary>Allowlisted log names.</summary>
public static class AgentLogNames
{
    public const string TallyGateway = "tally-gateway";
}

public sealed class AgentLogsTailParameters
{
    /// <summary>Log name from <see cref="AgentLogNames"/>.</summary>
    [JsonPropertyName("log")] public string? Log { get; init; }

    /// <summary>1-200 (default 200).</summary>
    [JsonPropertyName("lines")] public int? Lines { get; init; }
}

public sealed class AgentLogsTailResult
{
    [JsonPropertyName("v")] public int V { get; init; } = 1;

    [JsonPropertyName("log")] public required string Log { get; init; }

    /// <summary>Oldest first; each entry is one log line (JSON text for the tally-gateway log).</summary>
    [JsonPropertyName("lines")] public IReadOnlyList<string> Lines { get; init; } = [];

    /// <summary>Files the lines were read from, newest last (names only, no paths).</summary>
    [JsonPropertyName("files")] public IReadOnlyList<string> Files { get; init; } = [];
}
