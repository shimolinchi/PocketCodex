using System.Text.Json;

namespace PocketAgents.Core;

public static class AgentTranscriptLocator
{
    public static (string SessionId, string TranscriptPath)? FindLatest(
        AgentKind agent,
        string workspace,
        DateTimeOffset? notBefore = null)
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            agent is AgentKind.CodexCli or AgentKind.CodexDesktop ? ".codex/sessions" : ".claude/projects");
        if (!Directory.Exists(root)) return null;
        string target = Path.GetFullPath(workspace);
        foreach (string path in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                     .Where(path => !path.Split(Path.DirectorySeparatorChar).Contains("subagents"))
                     .Where(path => notBefore is null
                         || File.GetLastWriteTimeUtc(path) >= notBefore.Value.UtcDateTime.AddSeconds(-2))
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            (string? SessionId, string? Workspace) metadata = ReadMetadata(agent, path);
            if (!string.IsNullOrWhiteSpace(metadata.SessionId)
                && !string.IsNullOrWhiteSpace(metadata.Workspace)
                && PathEquals(target, metadata.Workspace))
            {
                return (metadata.SessionId, Path.GetFullPath(path));
            }
        }
        return null;
    }

    private static (string? SessionId, string? Workspace) ReadMetadata(AgentKind agent, string path)
    {
        try
        {
            string? sessionId = null;
            string? workspace = null;
            foreach (string line in File.ReadLines(path).TakeLast(4000).Reverse())
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                if (agent == AgentKind.ClaudeCli)
                {
                    sessionId ??= GetString(root, "sessionId");
                    workspace ??= GetString(root, "cwd");
                }
                else if (GetString(root, "type") == "session_meta"
                    && root.TryGetProperty("payload", out JsonElement payload))
                {
                    sessionId ??= GetString(payload, "id");
                    workspace ??= GetString(payload, "cwd");
                }
                if (sessionId is not null && workspace is not null) return (sessionId, workspace);
            }
        }
        catch (Exception) when (File.Exists(path)) { }
        return (null, null);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool PathEquals(string left, string right)
    {
        try
        {
            return Path.GetFullPath(left).Equals(Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch { return false; }
    }
}
