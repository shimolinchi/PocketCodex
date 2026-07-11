using System.Net;
using System.Text;
using System.Text.Json;

namespace PocketAgents.App;

public sealed class CodexAdapter : IDisposable
{
    private readonly AppConfig _config;
    private readonly HttpClient? _httpClient;
    private readonly bool _useIpc;

    public CodexAdapter(AppConfig config)
    {
        _config = config;
        _useIpc = ShouldUseIpc(config);
        if (_useIpc)
        {
            return;
        }

        EnsureHttpConfigured(config);
        var handler = new HttpClientHandler();
        string proxy = config.Proxy.HttpProxy;
        if (!string.IsNullOrWhiteSpace(proxy) && !IsLoopbackBaseUrl(config.Codex.BaseUrl))
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }

    public async Task<string> GetProjectsTextAsync(CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            await Task.CompletedTask;
            SelectionCatalog catalog = CodexLocalCatalog.Load();
            return catalog.Projects.Count == 0
                ? "未找到本机 Codex 项目。"
                : string.Join(Environment.NewLine, catalog.Projects.Select(project => $"{project.Number}  {project.Name}"));
        }

        using JsonDocument document = await GetJsonAsync(BuildUrl(_config.Codex.ProjectsPath), cancellationToken);
        return FormatNamedItems(document.RootElement, "projects");
    }

    public async Task<SelectionCatalog> GetSelectionCatalogAsync(CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            SelectionCatalog localCatalog = CodexLocalCatalog.Load();
            try
            {
                await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(cancellationToken);
                IReadOnlyList<IpcThreadInfo> threads = await ipc.DiscoverThreadsAsync(TimeSpan.FromSeconds(2), cancellationToken);
                return MergeIpcThreads(localCatalog, threads);
            }
            catch
            {
                return localCatalog;
            }
        }

        using JsonDocument document = await GetJsonAsync(BuildUrl(_config.Codex.ProjectsPath), cancellationToken);
        List<ProjectSelection> httpProjects = ExtractProjectSelections(document.RootElement);
        return new SelectionCatalog(DateTimeOffset.UtcNow, httpProjects);
    }

    public async Task<string> GetThreadsTextAsync(string projectId, CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            SelectionCatalog catalog = CodexLocalCatalog.Load();
            ProjectSelection? project = catalog.Projects.FirstOrDefault(candidate =>
                candidate.Id.Equals(projectId, StringComparison.OrdinalIgnoreCase)
                || candidate.Number.ToString().Equals(projectId, StringComparison.OrdinalIgnoreCase)
                || candidate.Name.Equals(projectId, StringComparison.OrdinalIgnoreCase));

            if (project is not null)
            {
                await Task.CompletedTask;
                return string.Join(Environment.NewLine, project.Threads.Select(thread => $"{thread.Number}  {thread.Title}"));
            }

            await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(cancellationToken);
            IReadOnlyList<IpcThreadInfo> threads = await ipc.DiscoverThreadsAsync(TimeSpan.FromSeconds(2), cancellationToken);
            if (threads.Count == 0)
            {
                return "未找到这个项目编号。请先发送 /projects 刷新列表。";
            }

            return string.Join(Environment.NewLine, threads.Select(thread => $"{thread.Id}  {thread.Title}"));
        }

        string path = _config.Codex.ThreadsPath.Replace("{projectId}", Uri.EscapeDataString(projectId), StringComparison.Ordinal);
        using JsonDocument document = await GetJsonAsync(BuildUrl(path), cancellationToken);
        return FormatNamedItems(document.RootElement, "threads");
    }

    public async Task<string> CreateThreadAsync(string projectId, string title, CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            await Task.CompletedTask;
            throw new CodexControlUnavailableException("IPC 模式暂不支持从 Telegram 新建桌面端对话。请先在 Codex 桌面端创建或打开对话，再发送 /projects 刷新。");
        }

        string path = _config.Codex.CreateThreadPath.Replace("{projectId}", Uri.EscapeDataString(projectId), StringComparison.Ordinal);
        using JsonDocument document = await PostJsonAsync(BuildUrl(path), new { title }, cancellationToken);
        return ExtractText(document.RootElement, "Thread created.");
    }

    public async Task<CodexMessageResult> SendMessageAsync(
        string projectId,
        string threadId,
        string text,
        Func<IReadOnlyList<ApprovalRequest>, CancellationToken, Task>? onApprovals,
        Func<CodexProgressUpdate, CancellationToken, Task>? onProgress,
        CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(cancellationToken);
            return await ipc.StartTurnAsync(threadId, text, onApprovals, onProgress, cancellationToken);
        }

        string path = _config.Codex.SendMessagePath
            .Replace("{projectId}", Uri.EscapeDataString(projectId), StringComparison.Ordinal)
            .Replace("{threadId}", Uri.EscapeDataString(threadId), StringComparison.Ordinal);

        using JsonDocument document = await PostJsonAsync(BuildUrl(path), new
        {
            projectId,
            threadId,
            message = text
        }, cancellationToken);

        return new CodexMessageResult(
            ExtractText(document.RootElement, "Message sent to Codex."),
            ExtractFiles(document.RootElement),
            ExtractApprovals(document.RootElement));
    }

    public Task<CodexMessageResult> SendMessageAsync(
        string projectId,
        string threadId,
        string text,
        Func<IReadOnlyList<ApprovalRequest>, CancellationToken, Task>? onApprovals,
        CancellationToken cancellationToken)
    {
        return SendMessageAsync(projectId, threadId, text, onApprovals, onProgress: null, cancellationToken);
    }

    public Task<CodexMessageResult> SendMessageAsync(
        string projectId,
        string threadId,
        string text,
        CancellationToken cancellationToken)
    {
        return SendMessageAsync(projectId, threadId, text, onApprovals: null, onProgress: null, cancellationToken);
    }

    public async Task RespondApprovalAsync(string approvalId, string decision, CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            await Task.CompletedTask;
            throw new CodexControlUnavailableException("IPC 模式需要完整审批对象才能转发审批。请刷新审批按钮后重试。");
        }

        string path = _config.Codex.ApprovalPath.Replace("{approvalId}", Uri.EscapeDataString(approvalId), StringComparison.Ordinal);
        await PostJsonAsync(BuildUrl(path), new { decision }, cancellationToken);
    }

    public async Task RespondApprovalAsync(ApprovalRequest approval, string decision, CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(cancellationToken);
            await ipc.RespondApprovalAsync(approval, decision, cancellationToken);
            return;
        }

        await RespondApprovalAsync(approval.Id, decision, cancellationToken);
    }

    public async Task SendUserMessageAsync(string threadId, string text, string? projectId, CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(cancellationToken);
            await ipc.SendUserMessageAsync(threadId, text, projectId, cancellationToken);
            return;
        }

        throw new CodexControlUnavailableException("当前控制通道不支持向运行中的 Codex 对话追加指令。");
    }

    public async Task<string> CheckStatusAsync(CancellationToken cancellationToken)
    {
        if (_useIpc)
        {
            await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(cancellationToken);
            IReadOnlyList<IpcThreadInfo> threads = await ipc.DiscoverThreadsAsync(TimeSpan.FromMilliseconds(800), cancellationToken);
            return threads.Count == 0
                ? "Codex IPC 已连接，本地历史目录可用；当前没有捕获到正在广播的桌面线程。"
                : $"Codex IPC 已连接，本地历史目录可用；已捕获 {threads.Count} 个活跃桌面线程。";
        }

        using JsonDocument document = await GetJsonAsync(BuildUrl(_config.Codex.ProjectsPath), cancellationToken);
        return document.RootElement.ValueKind is JsonValueKind.Array or JsonValueKind.Object
            ? "Codex adapter reachable."
            : "Codex adapter returned an unexpected payload.";
    }

    public static string DescribeControlState(AppConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Codex.BaseUrl))
        {
            return $"Codex HTTP 已配置：{config.Codex.BaseUrl}";
        }

        List<string> pipes = CodexEndpointDetector.GetCodexPipeNames();
        if (pipes.Count > 0)
        {
            return "Codex 桌面端处于 IPC 模式。Telegram 轮询可用；发送 /projects 可查看本机项目和对话编号。";
        }

        return "没有检测到 Codex 控制通道。请先启动 Codex 桌面端，再点 Detect。";
    }

    public static bool IsIpcMode(AppConfig config)
    {
        return ShouldUseIpc(config);
    }

    public static bool IsControlUnavailable(Exception ex)
    {
        return ex is CodexControlUnavailableException;
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _httpClient!.GetAsync(url, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
    }

    private async Task<JsonDocument> PostJsonAsync(string url, object payload, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _httpClient!.PostAsync(url, content, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
    }

    private string BuildUrl(string path)
    {
        string baseUrl = _config.Codex.BaseUrl.TrimEnd('/');
        return path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? path
            : $"{baseUrl}/{path.TrimStart('/')}";
    }

    private static bool ShouldUseIpc(AppConfig config)
    {
        return string.IsNullOrWhiteSpace(config.Codex.BaseUrl)
            && CodexEndpointDetector.GetCodexPipeNames().Any(pipe => pipe.EndsWith(@"\codex-ipc", StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureHttpConfigured(AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Codex.BaseUrl))
        {
            throw new CodexControlUnavailableException(
                "没有配置 Codex 控制通道。请先启动 Codex 桌面端，再点 Detect。");
        }
    }

    private static bool IsLoopbackBaseUrl(string baseUrl)
    {
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri)
            && (uri.IsLoopback
                || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase));
    }

    private static SelectionCatalog MergeIpcThreads(SelectionCatalog localCatalog, IReadOnlyList<IpcThreadInfo> ipcThreads)
    {
        var projects = localCatalog.Projects
            .Select(project => project with
            {
                Threads = project.Threads
                    .Select(thread => thread with { })
                    .ToList()
            })
            .ToList();

        foreach (IpcThreadInfo thread in ipcThreads)
        {
            ProjectSelection? project = projects.FirstOrDefault(candidate =>
                candidate.Threads.Any(existing => existing.Id.Equals(thread.Id, StringComparison.OrdinalIgnoreCase)));
            ThreadSelection? existingThread = project?.Threads.FirstOrDefault(existing =>
                existing.Id.Equals(thread.Id, StringComparison.OrdinalIgnoreCase));
            if (project is not null && existingThread is not null)
            {
                int index = project.Threads.IndexOf(existingThread);
                project.Threads[index] = existingThread with
                {
                    Title = thread.Title,
                    IsActive = true
                };
                continue;
            }

            project ??= !string.IsNullOrWhiteSpace(thread.ProjectPath)
                ? projects.FirstOrDefault(candidate => SamePath(candidate.Id, thread.ProjectPath))
                : null;

            project ??= projects.FirstOrDefault(candidate =>
                candidate.Name.Equals(thread.ProjectName, StringComparison.OrdinalIgnoreCase)
                || candidate.Id.Equals(thread.ProjectName, StringComparison.OrdinalIgnoreCase));

            if (project is null)
            {
                string projectId = string.IsNullOrWhiteSpace(thread.ProjectPath)
                    ? thread.ProjectName
                    : NormalizePath(thread.ProjectPath);
                project = new ProjectSelection(projects.Count + 1, projectId, thread.ProjectName, []);
                projects.Add(project);
            }

            if (!project.Threads.Any(candidate => candidate.Id.Equals(thread.Id, StringComparison.OrdinalIgnoreCase)))
            {
                project.Threads.Add(new ThreadSelection(project.Threads.Count + 1, thread.Id, thread.Title, IsActive: true));
            }
        }

        return new SelectionCatalog(DateTimeOffset.UtcNow, projects);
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

    private static string FormatNamedItems(JsonElement root, string collectionName)
    {
        JsonElement items = root;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(collectionName, out JsonElement named))
        {
            items = named;
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            return ExtractText(root, root.ToString());
        }

        var lines = new List<string>();
        foreach (JsonElement item in items.EnumerateArray())
        {
            string id = GetString(item, "id") ?? GetString(item, "threadId") ?? GetString(item, "projectId") ?? "?";
            string name = GetString(item, "name") ?? GetString(item, "title") ?? "(untitled)";
            lines.Add($"{id}  {name}");
        }

        return lines.Count == 0 ? "No items returned." : string.Join(Environment.NewLine, lines);
    }

    private static List<ProjectSelection> ExtractProjectSelections(JsonElement root)
    {
        JsonElement items = root;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("projects", out JsonElement projects))
        {
            items = projects;
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<ProjectSelection>();
        int projectNumber = 1;
        foreach (JsonElement item in items.EnumerateArray())
        {
            string id = GetString(item, "id") ?? GetString(item, "projectId") ?? projectNumber.ToString();
            string name = GetString(item, "name") ?? GetString(item, "title") ?? "(untitled)";
            result.Add(new ProjectSelection(projectNumber, id, name, []));
            projectNumber++;
        }

        return result;
    }

    private static string ExtractText(JsonElement root, string fallback)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (string key in new[] { "text", "message", "reply", "content", "status" })
            {
                string? value = GetString(root, key);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return fallback;
    }

    private static List<string> ExtractFiles(JsonElement root)
    {
        var files = new List<string>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out JsonElement filesElement))
        {
            return files;
        }

        if (filesElement.ValueKind != JsonValueKind.Array)
        {
            return files;
        }

        foreach (JsonElement item in filesElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                files.Add(item.GetString() ?? "");
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                string? path = GetString(item, "path") ?? GetString(item, "filePath");
                if (!string.IsNullOrWhiteSpace(path))
                {
                    files.Add(path);
                }
            }
        }

        return files;
    }

    private static List<ApprovalRequest> ExtractApprovals(JsonElement root)
    {
        var approvals = new List<ApprovalRequest>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("approvals", out JsonElement approvalsElement))
        {
            return approvals;
        }

        if (approvalsElement.ValueKind != JsonValueKind.Array)
        {
            return approvals;
        }

        foreach (JsonElement item in approvalsElement.EnumerateArray())
        {
            string? id = GetString(item, "id") ?? GetString(item, "approvalId");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            approvals.Add(new ApprovalRequest(
                id,
                GetString(item, "command") ?? "",
                GetString(item, "cwd") ?? "",
                GetString(item, "reason") ?? "Codex requests approval."));
        }

        return approvals;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
    }
}

public sealed record CodexMessageResult(string Text, IReadOnlyList<string> Files, IReadOnlyList<ApprovalRequest> Approvals);

public sealed record CodexProgressUpdate(string Key, string Text);

public sealed record ApprovalRequest(
    string Id,
    string Command,
    string WorkingDirectory,
    string Reason,
    string Kind = "command",
    string? ConversationId = null,
    string? DecisionMethod = null);

public sealed class CodexControlUnavailableException : InvalidOperationException
{
    public CodexControlUnavailableException(string message)
        : base(message)
    {
    }
}
