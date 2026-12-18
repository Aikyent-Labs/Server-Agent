using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;

/// <summary>One request from GET api/v1/ops-jobs/agent/diagnose-requests.</summary>
public sealed class DiagnoseRequest
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("jobId")] public string? JobId { get; init; }
    [JsonPropertyName("checks")] public List<DiagnoseCheckRequest> Checks { get; init; } = [];
}

public sealed class DiagnoseCheckRequest
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("params")] public JsonElement Params { get; init; }
}

/// <summary>One answer in POST .../diagnose-requests/{id}/result. Never carries passwords or secrets.</summary>
public sealed class DiagnoseCheckResult
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";

    /// <summary>true = fine, false = problem found / check failed, null = not supported / not applicable.</summary>
    [JsonPropertyName("ok")] public bool? Ok { get; init; }

    [JsonPropertyName("detail")] public string Detail { get; init; } = "";
    [JsonPropertyName("evidence")] public Dictionary<string, object?> Evidence { get; init; } = [];

    public static DiagnoseCheckResult Unsupported(string kind) => new() { Kind = kind, Ok = null, Detail = "unsupported" };

    public static DiagnoseCheckResult Failed(string kind, string detail) => new() { Kind = kind, Ok = false, Detail = detail };
}

public static class DiagnoseJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>Accepts { requests: [...] } and the backend's usual { success, data: { requests: [...] } }.</summary>
    public static List<DiagnoseRequest> ParseRequests(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("requests", out _)
            && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            root = data;
        }

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("requests", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return list.Deserialize<List<DiagnoseRequest>>(Options)?
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .ToList() ?? [];
    }

    public static string? GetString(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public static int? GetInt(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    public static List<string> GetStrings(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0).ToList()
            : [];
}
