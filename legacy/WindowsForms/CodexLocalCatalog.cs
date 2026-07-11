using System.Text.Json;

namespace PocketAgents.App;

public static class CodexLocalCatalog
{
    private const int MaxTitleLength = 52;

    public static SelectionCatalog Load()
    {
        string codexHome = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex");

        if (!Directory.Exists(codexHome))
        {
            return new SelectionCatalog(DateTimeOffset.UtcNow, []);
        }

        CatalogState state = LoadGlobalState(Path.Combine(codexHome, ".codex-global-state.json"));
        Dictionary<string, SessionTitle> titles = LoadSessionIndex(Path.Combine(codexHome, "session_index.jsonl"));
        state.IndexedThreadIds.UnionWith(titles.Keys);
        Dictionary<string, LocalSession> sessions = LoadSessions(Path.Combine(codexHome, "sessions"));

        foreach ((string id, string clientId) in state.ClientIdsByThreadId)
        {
            if (state.PromptHistory.TryGetValue(clientId, out string? clientTitle)
                && !titles.ContainsKey(id))
            {
                titles[id] = new SessionTitle(clientTitle, DateTimeOffset.MinValue);
            }
        }

        foreach ((string id, string promptTitle) in state.PromptHistory)
        {
            if (!titles.ContainsKey(id))
            {
                titles[id] = new SessionTitle(promptTitle, DateTimeOffset.MinValue);
            }
        }

        var candidates = new List<LocalThread>();
        foreach (LocalSession session in sessions.Values)
        {
            if (IsTemporarySession(session))
            {
                continue;
            }

            string? overrideRoot = state.ThreadWorkspaceRoots.TryGetValue(session.Id, out string? threadRoot)
                ? threadRoot
                : null;
            string projectPath = overrideRoot
                ?? (state.ProjectlessThreadIds.Contains(session.Id)
                    ? state.ProjectlessWorkspaceHints.GetValueOrDefault(session.Id, session.Cwd)
                    : session.Cwd);

            if (string.IsNullOrWhiteSpace(projectPath))
            {
                continue;
            }

            candidates.Add(new LocalThread(
                session.Id,
                NormalizePath(projectPath),
                ResolveTitle(session, titles),
                ResolveUpdatedAt(session, titles),
                IsCurrentThread(session.Id, state)));
        }

        List<string> projectPaths = DistinctPaths(state.ProjectOrder.Count > 0
            ? state.ProjectOrder
            : state.SavedWorkspaceRoots);

        state.Threads.AddRange(candidates.Where(thread => thread.IsCurrent));

        foreach (string projectPath in projectPaths)
        {
            bool alreadyHasCurrentThread = state.Threads.Any(thread => SamePath(thread.ProjectPath, projectPath));
            if (alreadyHasCurrentThread)
            {
                continue;
            }

            LocalThread? latestProjectThread = candidates
                .Where(thread => SamePath(thread.ProjectPath, projectPath))
                .OrderByDescending(thread => thread.UpdatedAt)
                .FirstOrDefault();

            if (latestProjectThread is not null)
            {
                state.Threads.Add(latestProjectThread);
            }
        }

        foreach (string path in state.Threads.Select(thread => thread.ProjectPath))
        {
            if (!projectPaths.Any(existing => SamePath(existing, path)))
            {
                projectPaths.Add(NormalizePath(path));
            }
        }

        var projects = new List<ProjectSelection>();
        foreach (string projectPath in projectPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            List<LocalThread> threads = state.Threads
                .Where(thread => SamePath(thread.ProjectPath, projectPath))
                .GroupBy(thread => thread.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(thread => thread.UpdatedAt).First())
                .OrderByDescending(thread => thread.UpdatedAt)
                .ToList();

            if (threads.Count == 0)
            {
                continue;
            }

            projects.Add(new ProjectSelection(
                projects.Count + 1,
                projectPath,
                ProjectDisplayName(projectPath),
                threads
                    .Select((thread, index) => new ThreadSelection(index + 1, thread.Id, thread.Title))
                    .ToList()));
        }

        return new SelectionCatalog(DateTimeOffset.UtcNow, DisambiguateProjectNames(projects));
    }

    private static CatalogState LoadGlobalState(string path)
    {
        var state = new CatalogState();
        if (!File.Exists(path))
        {
            return state;
        }

        using FileStream? stream = TryOpenShared(path);
        if (stream is null)
        {
            return state;
        }

        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;

        state.ProjectOrder.AddRange(ReadStringArray(root, "project-order"));
        state.SavedWorkspaceRoots.AddRange(ReadStringArray(root, "electron-saved-workspace-roots"));
        state.ProjectlessThreadIds.UnionWith(ReadStringArray(root, "projectless-thread-ids"));

        ReadStringDictionary(root, "thread-workspace-root-hints", state.ProjectlessWorkspaceHints);

        if (root.TryGetProperty("thread-writable-roots", out JsonElement writableRoots)
            && writableRoots.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in writableRoots.EnumerateObject())
            {
                string? rootPath = property.Value.ValueKind == JsonValueKind.Array
                    ? property.Value.EnumerateArray()
                        .FirstOrDefault(item => item.ValueKind == JsonValueKind.String)
                        .GetString()
                    : null;

                if (!string.IsNullOrWhiteSpace(rootPath))
                {
                    state.ThreadWorkspaceRoots[property.Name] = rootPath;
                }
            }
        }

        if (root.TryGetProperty("electron-persisted-atom-state", out JsonElement atomState)
            && atomState.ValueKind == JsonValueKind.Object)
        {
            ReadPromptHistory(atomState, state.PromptHistory);
        }

        foreach (JsonProperty property in root.EnumerateObject())
        {
            const string prefix = "thread-client-id-v1:";
            if (!property.Name.StartsWith(prefix, StringComparison.Ordinal)
                || property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string decoded = Uri.UnescapeDataString(property.Name[prefix.Length..]);
            if (decoded.StartsWith("local:", StringComparison.OrdinalIgnoreCase))
            {
                state.ClientIdsByThreadId[decoded["local:".Length..]] = property.Value.GetString() ?? "";
            }
        }

        return state;
    }

    private static Dictionary<string, SessionTitle> LoadSessionIndex(string path)
    {
        var titles = new Dictionary<string, SessionTitle>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
        {
            return titles;
        }

        try
        {
            foreach (string line in ReadSharedLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    using JsonDocument document = JsonDocument.Parse(line);
                    JsonElement root = document.RootElement;
                    string? id = GetString(root, "id");
                    string? title = GetString(root, "thread_name");
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
                    {
                        continue;
                    }

                    titles[id] = new SessionTitle(
                        Shorten(title),
                        TryGetDate(root, "updated_at") ?? DateTimeOffset.MinValue);
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return titles;
    }

    private static Dictionary<string, LocalSession> LoadSessions(string sessionsRoot)
    {
        var sessions = new Dictionary<string, LocalSession>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(sessionsRoot))
        {
            return sessions;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories);
        }
        catch (IOException)
        {
            return sessions;
        }
        catch (UnauthorizedAccessException)
        {
            return sessions;
        }

        foreach (string file in files)
        {
            LocalSession? session = TryReadSession(file);
            if (session is not null)
            {
                sessions[session.Id] = session;
            }
        }

        return sessions;
    }

    private static LocalSession? TryReadSession(string path)
    {
        string? id = null;
        string? cwd = null;
        string? source = null;
        string? originator = null;
        string? firstUserText = null;
        DateTimeOffset updatedAt = File.GetLastWriteTimeUtc(path);
        int linesRead = 0;

        try
        {
            foreach (string line in ReadSharedLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                linesRead++;
                try
                {
                    using JsonDocument document = JsonDocument.Parse(line);
                    JsonElement root = document.RootElement;

                    if (GetString(root, "type") == "session_meta"
                        && root.TryGetProperty("payload", out JsonElement payload))
                    {
                        id = GetString(payload, "session_id") ?? GetString(payload, "id") ?? id;
                        cwd = GetString(payload, "cwd") ?? cwd;
                        source = GetString(payload, "source") ?? source;
                        originator = GetString(payload, "originator") ?? originator;
                        updatedAt = TryGetDate(payload, "timestamp") ?? updatedAt;
                    }

                    string? userText = ExtractUserText(root);
                    if (!LooksLikeInjectedContext(userText))
                    {
                        firstUserText ??= userText;
                    }
                }
                catch (JsonException)
                {
                }

                if (!string.IsNullOrWhiteSpace(id)
                    && !string.IsNullOrWhiteSpace(cwd)
                    && !string.IsNullOrWhiteSpace(firstUserText))
                {
                    break;
                }

                if (linesRead > 200 && !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(cwd))
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(cwd)
            ? null
            : new LocalSession(id, cwd, firstUserText, updatedAt, source, originator);
    }

    private static bool IsTemporarySession(LocalSession session)
    {
        return string.Equals(session.Source, "exec", StringComparison.OrdinalIgnoreCase)
            || string.Equals(session.Originator, "codex_exec", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCurrentThread(string id, CatalogState state)
    {
        return state.IndexedThreadIds.Contains(id)
            || state.ThreadWorkspaceRoots.ContainsKey(id)
            || state.ClientIdsByThreadId.ContainsKey(id);
    }

    private static string ResolveTitle(LocalSession session, Dictionary<string, SessionTitle> titles)
    {
        if (titles.TryGetValue(session.Id, out SessionTitle? title)
            && !string.IsNullOrWhiteSpace(title.Title))
        {
            return title.Title;
        }

        return string.IsNullOrWhiteSpace(session.FirstUserText)
            ? $"对话 {session.Id[..Math.Min(session.Id.Length, 8)]}"
            : Shorten(session.FirstUserText);
    }

    private static DateTimeOffset ResolveUpdatedAt(LocalSession session, Dictionary<string, SessionTitle> titles)
    {
        if (titles.TryGetValue(session.Id, out SessionTitle? title)
            && title.UpdatedAt > DateTimeOffset.MinValue)
        {
            return title.UpdatedAt;
        }

        return session.UpdatedAt;
    }

    private static void ReadPromptHistory(JsonElement atomState, Dictionary<string, string> result)
    {
        if (!atomState.TryGetProperty("prompt-history", out JsonElement history)
            || history.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in history.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            string? first = property.Value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

            if (!string.IsNullOrWhiteSpace(first))
            {
                result[property.Name] = Shorten(first);
            }
        }
    }

    private static string? ExtractUserText(JsonElement root)
    {
        string? type = GetString(root, "type");
        if (type == "event_msg"
            && root.TryGetProperty("payload", out JsonElement eventPayload)
            && GetString(eventPayload, "type") == "user_message")
        {
            return GetString(eventPayload, "message");
        }

        if (type == "response_item"
            && root.TryGetProperty("payload", out JsonElement responsePayload)
            && GetString(responsePayload, "type") == "message"
            && GetString(responsePayload, "role") == "user")
        {
            return ExtractContentText(responsePayload);
        }

        return null;
    }

    private static string? ExtractContentText(JsonElement payload)
    {
        if (!payload.TryGetProperty("content", out JsonElement content)
            || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement item in content.EnumerateArray())
        {
            string? text = GetString(item, "text");
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }

    private static bool LooksLikeInjectedContext(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        string trimmed = text.TrimStart();
        return trimmed.StartsWith("<environment_context>", StringComparison.Ordinal)
            || trimmed.StartsWith("<permissions", StringComparison.Ordinal)
            || trimmed.StartsWith("<app-context>", StringComparison.Ordinal)
            || trimmed.StartsWith("<collaboration_mode>", StringComparison.Ordinal)
            || trimmed.StartsWith("<skills_instructions>", StringComparison.Ordinal)
            || trimmed.StartsWith("<plugins_instructions>", StringComparison.Ordinal);
    }

    private static List<string> ReadStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToList();
    }

    private static void ReadStringDictionary(JsonElement root, string propertyName, Dictionary<string, string> target)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement dictionary)
            || dictionary.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in dictionary.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(property.Value.GetString()))
            {
                target[property.Name] = property.Value.GetString()!;
            }
        }
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
    }

    private static DateTimeOffset? TryGetDate(JsonElement element, string propertyName)
    {
        string? value = GetString(element, propertyName);
        return DateTimeOffset.TryParse(value, out DateTimeOffset parsed) ? parsed : null;
    }

    private static FileStream? TryOpenShared(string path)
    {
        try
        {
            return new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<string> ReadSharedLines(string path)
    {
        using FileStream? stream = TryOpenShared(path);
        if (stream is null)
        {
            yield break;
        }

        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private static string ProjectDisplayName(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static List<ProjectSelection> DisambiguateProjectNames(List<ProjectSelection> projects)
    {
        HashSet<string> duplicateNames = projects
            .GroupBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (duplicateNames.Count == 0)
        {
            return projects;
        }

        return projects
            .Select(project => duplicateNames.Contains(project.Name)
                ? project with { Name = $"{project.Name} ({project.Id})" }
                : project)
            .ToList();
    }

    private static bool SamePath(string left, string right)
    {
        return NormalizePath(left).Equals(NormalizePath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        string trimmed = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return trimmed;
        }
    }

    private static List<string> DistinctPaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string normalized = NormalizePath(path);
            if (!result.Any(existing => SamePath(existing, normalized)))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static string Shorten(string text)
    {
        string normalized = string.Join(' ', text.Split(default(string[]), StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= MaxTitleLength
            ? normalized
            : $"{normalized[..MaxTitleLength]}...";
    }

    private sealed class CatalogState
    {
        public List<string> ProjectOrder { get; } = [];
        public List<string> SavedWorkspaceRoots { get; } = [];
        public HashSet<string> IndexedThreadIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ProjectlessThreadIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ProjectlessWorkspaceHints { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ThreadWorkspaceRoots { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> PromptHistory { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ClientIdsByThreadId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<LocalThread> Threads { get; } = [];
    }

    private sealed record LocalSession(
        string Id,
        string Cwd,
        string? FirstUserText,
        DateTimeOffset UpdatedAt,
        string? Source,
        string? Originator);

    private sealed record LocalThread(
        string Id,
        string ProjectPath,
        string Title,
        DateTimeOffset UpdatedAt,
        bool IsCurrent);

    private sealed record SessionTitle(string Title, DateTimeOffset UpdatedAt);
}
