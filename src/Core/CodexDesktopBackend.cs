using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PocketAgents.Core;

public sealed class CodexDesktopBackend : IAgentBackend
{
    public AgentKind Kind => AgentKind.CodexDesktop;

    public Task<AgentStatus> CheckStatusAsync(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        CancellationToken cancellationToken)
    {
        string? executable = CodexAppServerClient.ResolveCodexExecutable(profile.EffectiveCliPath);
        string message = executable is null
            ? $"{profile.EffectiveName}: 找不到支持 app-server 的 Codex 可执行文件。"
            : $"{profile.EffectiveName}: Codex app-server 已就绪。Workspace: {Path.GetFullPath(profile.EffectiveWorkspace)}";
        return Task.FromResult(new AgentStatus(executable is not null, message, binding?.SessionId));
    }

    public async Task<AgentRunResult> StartOrResumeAsync(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        string prompt,
        bool forceNewSession,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        CancellationToken cancellationToken)
    {
        string workspace = Path.GetFullPath(binding?.ProjectId ?? profile.EffectiveWorkspace);
        Directory.CreateDirectory(workspace);
        await using var client = await CodexAppServerClient.StartAsync(profile, cancellationToken);
        CodexDesktopTurnResult result = await client.RunTurnAsync(
            forceNewSession ? null : binding?.SessionId,
            workspace,
            prompt,
            onEvent,
            cancellationToken);

        return new AgentRunResult(
            result.Text,
            FileSendPolicy.ExtractFileReferences(result.Text),
            result.ThreadId,
            result.Events,
            0,
            "");
    }

    public async Task<IReadOnlyList<AgentSessionInfo>> ListSessionsAsync(
        BotProfileConfig profile,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CodexDesktopThread> threads = await ListThreadsAsync(profile, profile.EffectiveWorkspace, cancellationToken);
        return threads.Select(thread => new AgentSessionInfo(thread.Id, thread.Title, thread.UpdatedAt)).ToList();
    }

    public Task ResetSessionAsync(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public async Task<string> GetProjectsTextAsync(BotProfileConfig profile, CancellationToken cancellationToken)
    {
        IReadOnlyList<CodexDesktopProject> projects = await LoadProjectsAsync(profile, cancellationToken);
        if (projects.Count == 0)
        {
            return "未找到本机 Codex Desktop 项目。";
        }

        return string.Join('\n', projects.Select(project =>
            $"{project.Number}  {project.Name}  ({project.Threads.Count} 个对话)\n   {project.Id}"));
    }

    public async Task<string> GetThreadsTextAsync(
        BotProfileConfig profile,
        string projectToken,
        CancellationToken cancellationToken)
    {
        CodexDesktopProject project = await ResolveProjectAsync(profile, projectToken, cancellationToken);
        if (project.Threads.Count == 0)
        {
            return $"项目 {project.Name} 暂无对话。";
        }

        return $"{project.Name}\n" + string.Join('\n', project.Threads.Select(thread =>
            $"{thread.Number}  {thread.Title}\n   {thread.Id}"));
    }

    public async Task<CodexDesktopSelection> ResolveSelectionAsync(
        BotProfileConfig profile,
        string projectToken,
        string threadToken,
        CancellationToken cancellationToken)
    {
        CodexDesktopProject project = await ResolveProjectAsync(profile, projectToken, cancellationToken);
        CodexDesktopThread? thread = project.Threads.FirstOrDefault(candidate =>
            candidate.Id.Equals(threadToken, StringComparison.OrdinalIgnoreCase)
            || candidate.Number.ToString().Equals(threadToken, StringComparison.OrdinalIgnoreCase)
            || candidate.Title.Equals(threadToken, StringComparison.OrdinalIgnoreCase));
        if (thread is null)
        {
            throw new InvalidOperationException("没有找到这个对话编号。请先发送 /threads <项目编号> 刷新列表。");
        }

        return new CodexDesktopSelection(project.Id, project.Name, thread.Id, thread.Title);
    }

    private async Task<CodexDesktopProject> ResolveProjectAsync(
        BotProfileConfig profile,
        string token,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CodexDesktopProject> projects = await LoadProjectsAsync(profile, cancellationToken);
        CodexDesktopProject? project = projects.FirstOrDefault(candidate =>
            candidate.Id.Equals(token, StringComparison.OrdinalIgnoreCase)
            || candidate.Number.ToString().Equals(token, StringComparison.OrdinalIgnoreCase)
            || candidate.Name.Equals(token, StringComparison.OrdinalIgnoreCase));
        return project ?? throw new InvalidOperationException("没有找到这个项目编号。请先发送 /projects 刷新列表。");
    }

    private async Task<IReadOnlyList<CodexDesktopProject>> LoadProjectsAsync(
        BotProfileConfig profile,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CodexDesktopThread> threads = await ListThreadsAsync(profile, cwd: null, cancellationToken);
        return threads
            .Where(thread => !string.IsNullOrWhiteSpace(thread.Cwd))
            .GroupBy(thread => Path.GetFullPath(thread.Cwd), PathComparer.Instance)
            .OrderByDescending(group => group.Max(thread => thread.UpdatedAt))
            .Select((group, index) => new CodexDesktopProject(
                index + 1,
                group.Key,
                ProjectName(group.Key),
                group.OrderByDescending(thread => thread.UpdatedAt)
                    .Select((thread, threadIndex) => thread with { Number = threadIndex + 1 })
                    .ToList()))
            .ToList();
    }

    private static string ProjectName(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetFileName(trimmed) is { Length: > 0 } name ? name : path;
    }

    private static async Task<IReadOnlyList<CodexDesktopThread>> ListThreadsAsync(
        BotProfileConfig profile,
        string? cwd,
        CancellationToken cancellationToken)
    {
        await using var client = await CodexAppServerClient.StartAsync(profile, cancellationToken);
        return await client.ListThreadsAsync(cwd, cancellationToken);
    }

    private sealed class PathComparer : IEqualityComparer<string>
    {
        public static PathComparer Instance { get; } = new();

        public bool Equals(string? left, string? right) => string.Equals(
            left?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        public int GetHashCode(string value) => (OperatingSystem.IsWindows() ? value.ToUpperInvariant() : value)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .GetHashCode(StringComparison.Ordinal);
    }
}

public sealed record CodexDesktopProject(
    int Number,
    string Id,
    string Name,
    IReadOnlyList<CodexDesktopThread> Threads);

public sealed record CodexDesktopThread(
    int Number,
    string Id,
    string Title,
    string Cwd,
    DateTimeOffset? UpdatedAt);

public sealed record CodexDesktopSelection(
    string ProjectId,
    string ProjectName,
    string ThreadId,
    string ThreadTitle);

internal sealed record CodexDesktopTurnResult(
    string ThreadId,
    string Text,
    IReadOnlyList<AgentRunEvent> Events);

internal sealed class CodexAppServerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Process _process;
    private readonly BotProfileConfig _profile;
    private readonly StreamWriter _input;
    private readonly StreamReader _output;
    private readonly Task<string> _stderr;
    private int _requestId;

    private CodexAppServerClient(Process process, BotProfileConfig profile)
    {
        _process = process;
        _profile = profile;
        _input = process.StandardInput;
        _output = process.StandardOutput;
        _stderr = process.StandardError.ReadToEndAsync();
    }

    public static async Task<CodexAppServerClient> StartAsync(
        BotProfileConfig profile,
        CancellationToken cancellationToken)
    {
        string executable = ResolveCodexExecutable(profile.EffectiveCliPath)
            ?? throw new FileNotFoundException($"找不到 Codex 可执行文件：{profile.EffectiveCliPath}");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetFullPath(profile.EffectiveWorkspace),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("app-server");
        startInfo.ArgumentList.Add("--stdio");
        var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is FileNotFoundException or Win32Exception)
        {
            process.Dispose();
            throw new InvalidOperationException($"无法启动 Codex app-server：{ex.Message}", ex);
        }

        var client = new CodexAppServerClient(process, profile);
        try
        {
            await client.SendRequestAsync(
                "initialize",
                new
                {
                    clientInfo = new { name = "pocketagents", title = "PocketAgents", version = "1.0" },
                    capabilities = new { experimentalApi = true }
                },
                onEvent: null,
                events: null,
                cancellationToken);
            await client.WriteAsync(new { method = "initialized", @params = new { } }, cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task<IReadOnlyList<CodexDesktopThread>> ListThreadsAsync(string? cwd, CancellationToken cancellationToken)
    {
        JsonElement response = await SendRequestAsync(
            "thread/list",
            new
            {
                cwd,
                limit = 200,
                sortKey = "updated_at",
                sortDirection = "desc",
                sourceKinds = new[] { "cli", "vscode", "appServer" },
                useStateDbOnly = false
            },
            onEvent: null,
            events: null,
            cancellationToken);
        if (!response.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<CodexDesktopThread>();
        foreach (JsonElement item in data.EnumerateArray())
        {
            string id = GetString(item, "id") ?? GetString(item, "sessionId") ?? "";
            string threadCwd = GetString(item, "cwd") ?? "";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(threadCwd))
            {
                continue;
            }

            string title = GetString(item, "name") ?? GetString(item, "preview") ?? $"对话 {id[..Math.Min(8, id.Length)]}";
            DateTimeOffset? updatedAt = GetUnixTime(item, "updatedAt") ?? GetUnixTime(item, "createdAt");
            result.Add(new CodexDesktopThread(result.Count + 1, id, Shorten(title), threadCwd, updatedAt));
        }

        return result;
    }

    public async Task<CodexDesktopTurnResult> RunTurnAsync(
        string? threadId,
        string workspace,
        string prompt,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        CancellationToken cancellationToken)
    {
        var events = new List<AgentRunEvent>();
        JsonElement threadResponse;
        if (string.IsNullOrWhiteSpace(threadId))
        {
            threadResponse = await SendRequestAsync(
                "thread/start",
                new
                {
                    cwd = workspace,
                    model = EmptyToNull(_profile.Model),
                    approvalPolicy = MapApprovalPolicy(_profile),
                    sandbox = MapSandboxMode(_profile)
                },
                onEvent,
                events,
                cancellationToken);
        }
        else
        {
            threadResponse = await SendRequestAsync(
                "thread/resume",
                new
                {
                    threadId,
                    cwd = workspace,
                    model = EmptyToNull(_profile.Model),
                    approvalPolicy = MapApprovalPolicy(_profile),
                    sandbox = MapSandboxMode(_profile)
                },
                onEvent,
                events,
                cancellationToken);
        }

        string activeThreadId = GetString(threadResponse, "thread", "id")
            ?? GetString(threadResponse, "thread", "sessionId")
            ?? threadId
            ?? throw new InvalidOperationException("Codex app-server 没有返回 thread id。");
        JsonElement turnResponse = await SendRequestAsync(
            "turn/start",
            new
            {
                threadId = activeThreadId,
                input = new[] { new { type = "text", text = prompt } },
                clientUserMessageId = Guid.NewGuid().ToString(),
                cwd = workspace,
                model = EmptyToNull(_profile.Model),
                approvalPolicy = MapApprovalPolicy(_profile),
                sandboxPolicy = MapSandboxPolicy(_profile, workspace)
            },
            onEvent,
            events,
            cancellationToken);
        string turnId = GetString(turnResponse, "turn", "id")
            ?? throw new InvalidOperationException("Codex app-server 没有返回 turn id。");

        string text = await WaitForTurnAsync(activeThreadId, turnId, onEvent, events, cancellationToken);
        return new CodexDesktopTurnResult(activeThreadId, text, events);
    }

    private async Task<JsonElement> SendRequestAsync(
        string method,
        object parameters,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        List<AgentRunEvent>? events,
        CancellationToken cancellationToken)
    {
        int id = Interlocked.Increment(ref _requestId);
        await WriteAsync(new { id, method, @params = parameters }, cancellationToken);
        while (true)
        {
            JsonElement message = await ReadMessageAsync(cancellationToken);
            if (message.TryGetProperty("id", out JsonElement responseId)
                && responseId.ValueKind == JsonValueKind.Number
                && responseId.TryGetInt32(out int numericId)
                && numericId == id)
            {
                if (message.TryGetProperty("error", out JsonElement error))
                {
                    throw new InvalidOperationException($"Codex app-server 请求 {method} 失败：{error}");
                }

                return message.TryGetProperty("result", out JsonElement result)
                    ? result.Clone()
                    : default;
            }

            await HandleServerMessageAsync(message, onEvent, events, cancellationToken);
        }
    }

    private async Task<string> WaitForTurnAsync(
        string threadId,
        string turnId,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        List<AgentRunEvent> events,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        while (true)
        {
            JsonElement message = await ReadMessageAsync(cancellationToken);
            string method = GetString(message, "method") ?? "";
            if (method == "item/agentMessage/delta"
                && GetString(message, "params", "threadId") == threadId
                && GetString(message, "params", "turnId") == turnId)
            {
                text.Append(GetString(message, "params", "delta"));
                continue;
            }

            if (method == "turn/completed"
                && GetString(message, "params", "threadId") == threadId
                && GetString(message, "params", "turn", "id") == turnId)
            {
                string? failure = GetTurnFailure(message);
                if (!string.IsNullOrWhiteSpace(failure))
                {
                    throw new InvalidOperationException(failure);
                }

                string finalText = text.ToString().Trim();
                return string.IsNullOrWhiteSpace(finalText) ? "Codex Desktop 已完成，但没有返回文本。" : finalText;
            }

            await HandleServerMessageAsync(message, onEvent, events, cancellationToken);
        }
    }

    private async Task HandleServerMessageAsync(
        JsonElement message,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        List<AgentRunEvent>? events,
        CancellationToken cancellationToken)
    {
        if (!message.TryGetProperty("id", out JsonElement id)
            || !message.TryGetProperty("method", out JsonElement methodElement))
        {
            return;
        }

        string method = methodElement.GetString() ?? "";
        if (!method.EndsWith("/requestApproval", StringComparison.Ordinal))
        {
            await WriteErrorAsync(id, -32601, $"PocketAgents 不支持服务端请求：{method}", cancellationToken);
            return;
        }

        JsonElement parameters = message.TryGetProperty("params", out JsonElement value) ? value : default;
        IReadOnlyList<AgentChoice> choices = BuildApprovalChoices(parameters);
        string detail = GetString(parameters, "command")
            ?? GetString(parameters, "reason")
            ?? "Codex Desktop 请求执行本地操作。";
        var agentEvent = new AgentRunEvent(
            "approval",
            detail,
            DateTimeOffset.UtcNow,
            GetString(parameters, "itemId") ?? Guid.NewGuid().ToString("n"),
            choices,
            RequiresResponse: true);
        events?.Add(agentEvent);
        string? decision = onEvent is null ? null : await onEvent(agentEvent, cancellationToken);
        decision = choices.Any(choice => choice.Value == decision) ? decision : "decline";
        if (method == "item/permissions/requestApproval")
        {
            // Permissions requests use a different response shape than command/file approvals.
            // An empty profile is the deny path; accepting echoes the requested grant profile.
            object grantedPermissions = decision != "decline"
                && parameters.TryGetProperty("permissions", out JsonElement permissions)
                    ? (object)permissions.Clone()
                    : new { };
            await WriteResponseAsync(
                id,
                new
                {
                    permissions = grantedPermissions,
                    scope = decision == "acceptForSession" ? "session" : "turn"
                },
                cancellationToken);
            return;
        }

        await WriteResponseAsync(id, new { decision }, cancellationToken);
    }

    private static IReadOnlyList<AgentChoice> BuildApprovalChoices(JsonElement parameters)
    {
        string[] decisions = parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("availableDecisions", out JsonElement available)
            && available.ValueKind == JsonValueKind.Array
                ? available.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? "").Where(item => item.Length > 0).ToArray()
                : ["accept", "decline"];
        return decisions.Select(decision => new AgentChoice(decision switch
        {
            "accept" => "允许",
            "acceptForSession" => "本会话允许",
            "decline" => "拒绝",
            "cancel" => "拒绝并停止",
            _ => decision
        }, decision)).ToList();
    }

    private async Task<JsonElement> ReadMessageAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            string? line = await _output.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                string error = await _stderr;
                throw new InvalidOperationException($"Codex app-server 已退出。{(string.IsNullOrWhiteSpace(error) ? "" : $" {error.Trim()}")}");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }
    }

    private Task WriteAsync(object payload, CancellationToken cancellationToken)
    {
        return WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions), cancellationToken);
    }

    private Task WriteResponseAsync(JsonElement id, object result, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["id"] = JsonNode.Parse(id.GetRawText()),
            ["result"] = JsonSerializer.SerializeToNode(result, JsonOptions)
        };
        return WriteLineAsync(payload.ToJsonString(JsonOptions), cancellationToken);
    }

    private Task WriteErrorAsync(JsonElement id, int code, string message, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["id"] = JsonNode.Parse(id.GetRawText()),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        };
        return WriteLineAsync(payload.ToJsonString(JsonOptions), cancellationToken);
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        await _input.WriteLineAsync(line.AsMemory(), cancellationToken);
        await _input.FlushAsync(cancellationToken);
    }

    internal static string? ResolveCodexExecutable(string value)
    {
        if (Path.IsPathRooted(value))
        {
            return File.Exists(value) ? value : null;
        }

        var directories = new List<string>((Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (OperatingSystem.IsMacOS())
        {
            directories.AddRange([
                "/opt/homebrew/bin",
                "/usr/local/bin",
                "/Applications/ChatGPT.app/Contents/Resources",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "ChatGPT.app", "Contents", "Resources")
            ]);
        }

        foreach (string directory in directories.Distinct(StringComparer.Ordinal))
        {
            string candidate = Path.Combine(directory, value);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (OperatingSystem.IsWindows() && !Path.HasExtension(value))
            {
                foreach (string extension in (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                             .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (File.Exists(candidate + extension))
                    {
                        return candidate + extension;
                    }
                }
            }
        }

        return null;
    }

    private static string? GetString(JsonElement element, params string[] path)
    {
        JsonElement current = element;
        foreach (string segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static DateTimeOffset? GetUnixTime(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || !value.TryGetInt64(out long timestamp))
        {
            return null;
        }

        return timestamp > 100_000_000_000
            ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
            : DateTimeOffset.FromUnixTimeSeconds(timestamp);
    }

    private static string? GetTurnFailure(JsonElement message)
    {
        string? status = GetString(message, "params", "turn", "status")
            ?? GetString(message, "params", "turn", "status", "type");
        if (status is null || status is "completed" or "success")
        {
            return null;
        }

        string detail = GetString(message, "params", "turn", "error", "message")
            ?? GetString(message, "params", "turn", "error")
            ?? status;
        return $"Codex Desktop turn 失败：{detail}";
    }

    private static string Shorten(string value)
    {
        string singleLine = string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= 80 ? singleLine : singleLine[..77] + "...";
    }

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string MapApprovalPolicy(BotProfileConfig profile)
    {
        if (profile.DangerousBypass)
        {
            return "never";
        }

        return profile.ApprovalPolicy.Trim().ToLowerInvariant() switch
        {
            "never" or "dontask" => "never",
            "untrusted" => "untrusted",
            _ => "on-request"
        };
    }

    private static string MapSandboxMode(BotProfileConfig profile)
    {
        if (profile.DangerousBypass)
        {
            return "danger-full-access";
        }

        return profile.SandboxMode.Trim().ToLowerInvariant() switch
        {
            "read-only" => "read-only",
            "danger-full-access" => "danger-full-access",
            _ => "workspace-write"
        };
    }

    private static object MapSandboxPolicy(BotProfileConfig profile, string workspace)
    {
        return MapSandboxMode(profile) switch
        {
            "read-only" => new { type = "readOnly", networkAccess = false },
            "danger-full-access" => new { type = "dangerFullAccess" },
            _ => new
            {
                type = "workspaceWrite",
                writableRoots = new[] { Path.GetFullPath(workspace) },
                networkAccess = false,
                excludeTmpdirEnvVar = false,
                excludeSlashTmp = false
            }
        };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _input.Close();
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
        finally
        {
            _process.Dispose();
        }
    }
}
