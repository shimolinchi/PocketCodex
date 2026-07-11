using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketAgents.Core;

public sealed class HandoffStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _inboxDirectory;
    private readonly string _resultDirectory;

    public HandoffStore(string rootDirectory)
    {
        _inboxDirectory = Path.Combine(rootDirectory, "inbox");
        _resultDirectory = Path.Combine(rootDirectory, "results");
        Directory.CreateDirectory(_inboxDirectory);
        Directory.CreateDirectory(_resultDirectory);
    }

    public IReadOnlyList<(string Path, HandoffRequest Request)> ReadPending()
    {
        var pending = new List<(string, HandoffRequest)>();
        foreach (string path in Directory.EnumerateFiles(_inboxDirectory, "*.json").OrderBy(item => item, StringComparer.Ordinal))
        {
            try
            {
                HandoffRequest? request = JsonSerializer.Deserialize<HandoffRequest>(File.ReadAllText(path), JsonOptions);
                if (request is not null)
                {
                    pending.Add((path, request));
                }
            }
            catch
            {
            }
        }

        return pending;
    }

    public void Complete(string requestPath, HandoffResult result)
    {
        string resultPath = Path.Combine(_resultDirectory, $"{result.RequestId}.json");
        string tempPath = $"{resultPath}.tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(result, JsonOptions));
        File.Move(tempPath, resultPath, overwrite: true);
        File.Delete(requestPath);
    }
}

public sealed record HandoffRequest(
    string RequestId,
    AgentKind Agent,
    string SessionId,
    string Workspace,
    DateTimeOffset RequestedAt,
    string? TmuxSession = null,
    string? TranscriptPath = null);

public sealed record HandoffResult(
    string RequestId,
    bool Success,
    string Message,
    string? ProfileId = null,
    long? ChatId = null);
