using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace PocketAgents.App;

public sealed class CodexIpcClient : IAsyncDisposable
{
    private const string PipeName = "codex-ipc";
    private static readonly TimeSpan StreamingStateFreshness = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StaleStreamingWaitLimit = TimeSpan.FromSeconds(75);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, IpcThreadInfo> _threads = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly NamedPipeClientStream _pipe;
    private Task? _reader;
    private string _clientId = "initializing-client";

    private CodexIpcClient()
    {
        _pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
    }

    public static async Task<CodexIpcClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var client = new CodexIpcClient();
        try
        {
            await client._pipe.ConnectAsync(3000, cancellationToken);
            client._reader = Task.Run(() => client.ReadLoopAsync(client._stop.Token), CancellationToken.None);
            JsonElement init = await client.SendRequestAsync("initialize", new { clientType = "pocketagents" }, cancellationToken: cancellationToken);
            if (init.TryGetProperty("result", out JsonElement result)
                && result.TryGetProperty("clientId", out JsonElement clientId)
                && clientId.ValueKind == JsonValueKind.String)
            {
                client._clientId = clientId.GetString() ?? client._clientId;
            }

            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task<IReadOnlyList<IpcThreadInfo>> DiscoverThreadsAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(wait);

        try
        {
            while (!timeout.IsCancellationRequested && _threads.IsEmpty)
            {
                await Task.Delay(100, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return _threads.Values
            .OrderByDescending(thread => thread.UpdatedAt)
            .ToList();
    }

    public Task<CodexMessageResult> StartTurnAsync(string threadId, string text, CancellationToken cancellationToken)
    {
        return StartTurnAsync(threadId, text, onApprovals: null, onProgress: null, cancellationToken);
    }

    public async Task<CodexMessageResult> StartTurnAsync(
        string threadId,
        string text,
        Func<IReadOnlyList<ApprovalRequest>, CancellationToken, Task>? onApprovals,
        Func<CodexProgressUpdate, CancellationToken, Task>? onProgress,
        CancellationToken cancellationToken)
    {
        await WaitForThreadAsync(threadId, TimeSpan.FromSeconds(8), cancellationToken);
        string clientUserMessageId = Guid.NewGuid().ToString();
        string initialAssistantKey = _threads.TryGetValue(threadId, out IpcThreadInfo? existingThread)
            ? existingThread.LastAssistantKey
            : "";
        string initialAssistantText = existingThread?.LastAssistantText ?? "";
        HashSet<string> initialProgressKeys = existingThread?.ProgressUpdates
            .Select(update => update.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var payload = new
        {
            conversationId = threadId,
            turnStartParams = new
            {
                input = new object[]
                {
                    new
                    {
                        type = "text",
                        text,
                        text_elements = Array.Empty<object>()
                    }
                },
                clientUserMessageId
            }
        };

        await SendThreadFollowerRequestWithRetryAsync(
            "thread-follower-start-turn",
            payload,
            threadId,
            cancellationToken);

        string reply = await WaitForAssistantReplyAsync(
            threadId,
            TimeSpan.FromHours(2),
            onApprovals,
            onProgress,
            initialAssistantKey,
            initialAssistantText,
            initialProgressKeys,
            cancellationToken);
        return new CodexMessageResult(reply, [], []);
    }

    public async Task SendUserMessageAsync(string threadId, string text, string? cwd, CancellationToken cancellationToken)
    {
        await WaitForThreadAsync(threadId, TimeSpan.FromSeconds(8), cancellationToken);
        string clientUserMessageId = Guid.NewGuid().ToString();
        long createdAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        object context = BuildPromptContext(text, cwd);
        object restoreMessage = new
        {
            id = clientUserMessageId,
            text,
            context,
            cwd,
            createdAt
        };

        var payload = new
        {
            conversationId = threadId,
            input = new object[]
            {
                new
                {
                    type = "text",
                    text,
                    text_elements = Array.Empty<object>()
                }
            },
            restoreMessage,
            serviceTier = (string?)null,
            attachments = Array.Empty<object>(),
            clientUserMessageId
        };

        await SendThreadFollowerRequestWithRetryAsync(
            "thread-follower-steer-turn",
            payload,
            threadId,
            cancellationToken);
    }

    private async Task SendThreadFollowerRequestWithRetryAsync(
        string method,
        object payload,
        string threadId,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await SendRequestAsync(
                    method,
                    payload,
                    version: 1,
                    timeout: TimeSpan.FromSeconds(10),
                    cancellationToken: cancellationToken);
                return;
            }
            catch (CodexControlUnavailableException ex) when (IsNoClientFound(ex) && attempt < maxAttempts)
            {
                await WaitForThreadAsync(threadId, TimeSpan.FromSeconds(5), cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
            }
        }
    }

    private async Task WaitForThreadAsync(string threadId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        while (!timeoutSource.IsCancellationRequested)
        {
            if (_threads.ContainsKey(threadId))
            {
                return;
            }

            try
            {
                await Task.Delay(250, timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static bool IsNoClientFound(Exception ex)
    {
        return ex.Message.Contains("no-client-found", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("webcontents-destroyed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsActivelyStreaming(IpcThreadInfo info)
    {
        return info.IsStreaming
            && DateTimeOffset.UtcNow - info.UpdatedAt.ToUniversalTime() <= StreamingStateFreshness;
    }

    private static object BuildPromptContext(string text, string? cwd)
    {
        string[] workspaceRoots = string.IsNullOrWhiteSpace(cwd) ? [] : [cwd];
        return new
        {
            prompt = text,
            workspaceRoots,
            imageAttachments = Array.Empty<object>(),
            fileAttachments = Array.Empty<object>(),
            pastedTextAttachments = Array.Empty<object>(),
            addedFiles = Array.Empty<object>(),
            commentAttachments = Array.Empty<object>(),
            appshotContexts = Array.Empty<object>(),
            mcpAppModelContextAttachments = Array.Empty<object>()
        };
    }

    public async Task RespondApprovalAsync(ApprovalRequest approval, string decision, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(approval.ConversationId))
        {
            throw new CodexControlUnavailableException("IPC approval is missing the Codex conversation id.");
        }

        string method = !string.IsNullOrWhiteSpace(approval.DecisionMethod)
            ? approval.DecisionMethod
            : approval.Kind.Equals("file", StringComparison.OrdinalIgnoreCase)
                ? "thread-follower-file-approval-decision"
                : "thread-follower-command-approval-decision";

        await SendRequestAsync(
            method,
            new
            {
                conversationId = approval.ConversationId,
                requestId = approval.Id,
                decision = NormalizeApprovalDecision(decision)
            },
            version: 1,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: cancellationToken);
    }

    public async Task<JsonElement> SendRequestAsync(
        string method,
        object? parameters,
        int version = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        string requestId = $"{method}:{Guid.NewGuid()}";
        var message = new
        {
            type = "request",
            requestId,
            sourceClientId = _clientId,
            version,
            method,
            @params = parameters,
            timeoutMs = timeout is null ? null : (int?)timeout.Value.TotalMilliseconds
        };

        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(requestId, completion))
        {
            throw new InvalidOperationException("Duplicate IPC request id.");
        }

        await WriteMessageAsync(message, cancellationToken);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        await using (timeoutSource.Token.Register(() => completion.TrySetCanceled(timeoutSource.Token)))
        {
            JsonElement response = await completion.Task;
            if (response.TryGetProperty("resultType", out JsonElement resultType)
                && resultType.GetString() == "error")
            {
                string error = response.TryGetProperty("error", out JsonElement errorElement)
                    ? errorElement.ToString()
                    : "unknown IPC error";
                throw new CodexControlUnavailableException($"Codex IPC request failed: {error}");
            }

            return response;
        }
    }

    private async Task<string> WaitForAssistantReplyAsync(
        string threadId,
        TimeSpan timeout,
        Func<IReadOnlyList<ApprovalRequest>, CancellationToken, Task>? onApprovals,
        Func<CodexProgressUpdate, CancellationToken, Task>? onProgress,
        string initialAssistantKey,
        string initialAssistantText,
        HashSet<string> initialProgressKeys,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        string lastAssistantKey = initialAssistantKey;
        string lastText = string.IsNullOrWhiteSpace(initialAssistantText) ? "" : initialAssistantText;
        bool hasNewAssistantText = false;
        bool sawTurnActivity = false;
        var seenApprovalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenProgressKeys = new HashSet<string>(initialProgressKeys, StringComparer.OrdinalIgnoreCase);
        DateTimeOffset lastProgress = DateTimeOffset.UtcNow;

        while (!timeoutSource.IsCancellationRequested)
        {
            if (_threads.TryGetValue(threadId, out IpcThreadInfo? info))
            {
                List<ApprovalRequest> newApprovals = info.Approvals
                    .Where(approval => seenApprovalIds.Add($"{approval.Kind}:{approval.Id}"))
                    .ToList();
                if (newApprovals.Count > 0)
                {
                    sawTurnActivity = true;
                    lastProgress = DateTimeOffset.UtcNow;
                    if (onApprovals is not null)
                    {
                        await onApprovals(newApprovals, timeoutSource.Token);
                    }
                }

                if (onProgress is not null)
                {
                    List<CodexProgressUpdate> progressUpdates = info.ProgressUpdates
                        .Where(update => seenProgressKeys.Add(update.Key))
                        .ToList();
                    foreach (CodexProgressUpdate update in progressUpdates)
                    {
                        sawTurnActivity = true;
                        lastProgress = DateTimeOffset.UtcNow;
                        await onProgress(update, timeoutSource.Token);
                    }
                }

                if (!string.IsNullOrWhiteSpace(info.LastAssistantText)
                    && !string.Equals(lastAssistantKey, info.LastAssistantKey, StringComparison.Ordinal))
                {
                    lastAssistantKey = info.LastAssistantKey;
                    lastText = info.LastAssistantText;
                    hasNewAssistantText = true;
                    lastProgress = DateTimeOffset.UtcNow;
                }

                bool isActivelyStreaming = IsActivelyStreaming(info);
                if (isActivelyStreaming)
                {
                    sawTurnActivity = true;
                    lastProgress = DateTimeOffset.UtcNow;
                }

                if (!isActivelyStreaming && !string.IsNullOrWhiteSpace(info.WarningText))
                {
                    throw new CodexControlUnavailableException(info.WarningText);
                }

                if (info.IsStreaming
                    && !isActivelyStreaming
                    && DateTimeOffset.UtcNow - info.UpdatedAt.ToUniversalTime() > StaleStreamingWaitLimit)
                {
                    throw new TimeoutException("Codex 的运行状态长时间没有更新，PocketAgents 已停止显示正在输入。请在桌面端查看该对话是否仍在运行。");
                }

                if (!isActivelyStreaming && sawTurnActivity && hasNewAssistantText && !string.IsNullOrWhiteSpace(lastText))
                {
                    return lastText;
                }
            }

            if (DateTimeOffset.UtcNow - lastProgress > TimeSpan.FromMinutes(30))
            {
                throw new TimeoutException("Codex 仍未返回最终回复，PocketAgents 已停止等待。请在桌面端查看该对话是否仍在运行。");
            }

            try
            {
                await Task.Delay(1000, timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        if (hasNewAssistantText && !string.IsNullOrWhiteSpace(lastText))
        {
            return lastText;
        }

        throw new TimeoutException("Codex 在等待时间内没有返回最终回复。请在桌面端查看该对话状态。");
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _pipe.IsConnected)
        {
            byte[]? payload = await ReadFrameAsync(cancellationToken);
            if (payload is null)
            {
                return;
            }

            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement message = document.RootElement.Clone();
            HandleMessage(message);
        }
    }

    private void HandleMessage(JsonElement message)
    {
        string? type = GetString(message, "type");
        if (type == "response")
        {
            string? requestId = GetString(message, "requestId");
            if (requestId is not null && _pending.TryRemove(requestId, out TaskCompletionSource<JsonElement>? completion))
            {
                completion.TrySetResult(message);
            }

            return;
        }

        if (type == "broadcast")
        {
            HandleBroadcast(message);
            return;
        }

        if (type == "client-discovery-request")
        {
            _ = WriteMessageAsync(new
            {
                type = "client-discovery-response",
                requestId = GetString(message, "requestId"),
                response = new { canHandle = false }
            }, _stop.Token);
        }
    }

    private void HandleBroadcast(JsonElement message)
    {
        string? method = GetString(message, "method");
        if (method != "thread-stream-state-changed")
        {
            return;
        }

        if (!message.TryGetProperty("params", out JsonElement parameters))
        {
            return;
        }

        string? conversationId = GetString(parameters, "conversationId");
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return;
        }

        string title = ExtractThreadTitle(parameters) ?? "(untitled)";
        string? projectPath = ExtractProjectPath(parameters);
        string projectName = ProjectDisplayName(projectPath) ?? "本机 Codex";
        AssistantMessageSnapshot? assistantMessage = ExtractLastAssistantMessage(parameters);
        string assistantKey = assistantMessage?.Key ?? "";
        string assistantText = assistantMessage?.Text ?? "";
        IReadOnlyList<ApprovalRequest> approvals = ExtractApprovalRequests(conversationId, parameters);
        string approvalDebugText = ExtractApprovalDebugText(parameters, approvals);
        IReadOnlyList<CodexProgressUpdate> progressUpdates = ExtractProgressUpdates(parameters);
        bool isStreaming = ExtractStreamingState(parameters);
        string warningText = ExtractWarningText(parameters) ?? "";

        _threads[conversationId] = new IpcThreadInfo(
            conversationId,
            projectName,
            title,
            assistantKey,
            assistantText,
            approvals,
            progressUpdates,
            isStreaming,
            DateTimeOffset.UtcNow,
            projectPath,
            warningText,
            approvalDebugText);
    }

    private static string? ExtractThreadTitle(JsonElement parameters)
    {
        if (parameters.TryGetProperty("change", out JsonElement change)
            && change.TryGetProperty("conversationState", out JsonElement state))
        {
            return GetString(state, "title")
                ?? GetString(state, "name")
                ?? ExtractFirstUserText(state)
                ?? GetString(state, "id");
        }

        return GetString(parameters, "title") ?? GetString(parameters, "conversationId");
    }

    private static string? ExtractProjectPath(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("change", out JsonElement change)
            || !change.TryGetProperty("conversationState", out JsonElement state))
        {
            return null;
        }

        string? cwd = GetString(state, "cwd");
        if (string.IsNullOrWhiteSpace(cwd)
            && state.TryGetProperty("environments", out JsonElement environments)
            && environments.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement environment in environments.EnumerateArray())
            {
                cwd = GetString(environment, "cwd");
                if (!string.IsNullOrWhiteSpace(cwd))
                {
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }

        return cwd;
    }

    private static string? ProjectDisplayName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static string? ExtractFirstUserText(JsonElement state)
    {
        if (!state.TryGetProperty("turns", out JsonElement turns) || turns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement turn in turns.EnumerateArray())
        {
            if (!turn.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                if (GetString(item, "type") == "userMessage")
                {
                    string? text = ExtractTextFromContent(item);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return Shorten(text, 36);
                    }
                }
            }
        }

        return null;
    }

    private static AssistantMessageSnapshot? ExtractLastAssistantMessage(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("change", out JsonElement change)
            || !change.TryGetProperty("conversationState", out JsonElement state)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement turn in turns.EnumerateArray().Reverse())
        {
            if (!turn.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            string turnId = GetString(turn, "turnId") ?? GetString(turn, "id") ?? "turn";
            JsonElement[] itemArray = items.EnumerateArray().ToArray();
            for (int itemIndex = itemArray.Length - 1; itemIndex >= 0; itemIndex--)
            {
                JsonElement item = itemArray[itemIndex];
                if ((GetString(item, "type") == "agentMessage" || IsAssistantMessage(item))
                    && IsFinalAssistantMessage(item))
                {
                    string? text = GetString(item, "text") ?? ExtractTextFromContent(item);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return new AssistantMessageSnapshot(BuildMessageKey(turnId, item, itemIndex, text), text);
                    }
                }

                if (GetString(item, "type") == "response_item"
                    && item.TryGetProperty("payload", out JsonElement payload)
                    && IsAssistantMessage(payload)
                    && IsFinalAssistantMessage(payload))
                {
                    string? text = ExtractTextFromContent(payload);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return new AssistantMessageSnapshot(BuildMessageKey(turnId, payload, itemIndex, text), text);
                    }
                }

                if (GetString(item, "type") == "event_msg"
                    && item.TryGetProperty("payload", out JsonElement eventPayload)
                    && GetString(eventPayload, "type") == "agent_message"
                    && IsFinalAssistantMessage(eventPayload))
                {
                    string? text = GetString(eventPayload, "message") ?? ExtractReadableProgressText(eventPayload);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return new AssistantMessageSnapshot(BuildMessageKey(turnId, eventPayload, itemIndex, text), text);
                    }
                }
            }
        }

        return null;
    }

    private static string BuildMessageKey(string turnId, JsonElement item, int itemIndex, string text)
    {
        string? id = GetString(item, "id");
        return string.IsNullOrWhiteSpace(id)
            ? $"{turnId}:{itemIndex}:{StableTextKey(text)}"
            : $"{turnId}:{id}";
    }

    private static IReadOnlyList<CodexProgressUpdate> ExtractProgressUpdates(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("change", out JsonElement change)
            || !change.TryGetProperty("conversationState", out JsonElement state)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        JsonElement turn = turns.EnumerateArray().LastOrDefault();
        if (turn.ValueKind != JsonValueKind.Object
            || !turn.TryGetProperty("items", out JsonElement items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var updates = new List<CodexProgressUpdate>();
        int index = 0;
        foreach (JsonElement item in items.EnumerateArray())
        {
            string? type = GetString(item, "type");
            string? id = GetString(item, "id") ?? $"{GetString(turn, "turnId") ?? "turn"}:{index++}";
            string? text = null;

            if (IsUserOrToolInput(item) || IsFinalAssistantMessage(item))
            {
                continue;
            }

            if (type == "agentMessage" || IsAssistantMessage(item))
            {
                text = GetString(item, "text") ?? ExtractTextFromContent(item);
            }
            else if (type == "response_item"
                && item.TryGetProperty("payload", out JsonElement responsePayload))
            {
                if (IsUserOrToolInput(responsePayload) || IsFinalAssistantMessage(responsePayload))
                {
                    continue;
                }

                text = ExtractReadableProgressText(responsePayload);
            }
            else if (type == "event_msg"
                && item.TryGetProperty("payload", out JsonElement eventPayload)
                && GetString(eventPayload, "type") == "agent_message")
            {
                if (IsFinalAssistantMessage(eventPayload))
                {
                    continue;
                }

                text = GetString(eventPayload, "message") ?? ExtractReadableProgressText(eventPayload);
            }
            else if (LooksLikeAgentProgressItem(item))
            {
                text = ExtractReadableProgressText(item);
            }
            else if (type is "commandExecution" or "command_execution")
            {
                text = SummarizeCommandProgress(item);
            }
            else if (type is "planUpdate" or "todoList" or "taskUpdate" or "statusUpdate")
            {
                text = ExtractTextFromContent(item) ?? GetString(item, "message") ?? GetString(item, "text");
            }
            else
            {
                text = ExtractHeuristicProgressText(item);
            }

            text = NormalizeProgressText(text);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            updates.Add(new CodexProgressUpdate($"{id}:{StableTextKey(text)}", text));
        }

        return updates;
    }

    private static bool LooksLikeAgentProgressItem(JsonElement item)
    {
        string? type = GetString(item, "type");
        string? role = GetString(item, "role");
        string? phase = GetString(item, "phase");
        return role == "assistant"
            || type is "agent_message" or "agentMessage" or "assistant_message" or "assistantMessage" or "event_msg"
            || phase is "analysis" or "commentary" or "progress" or "thinking" or "tool_call";
    }

    private static bool IsFinalAssistantMessage(JsonElement item)
    {
        string? phase = GetString(item, "phase");
        if (phase is "final_answer" or "finalAnswer")
        {
            return true;
        }

        if (item.TryGetProperty("payload", out JsonElement payload)
            && payload.ValueKind == JsonValueKind.Object)
        {
            return IsFinalAssistantMessage(payload);
        }

        return false;
    }

    private static bool IsUserOrToolInput(JsonElement item)
    {
        string? type = GetString(item, "type");
        string? role = GetString(item, "role");
        string? name = GetString(item, "name");
        if (role == "user" || type is "userMessage" or "user_message" or "function_call" or "tool_call")
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(name) && item.TryGetProperty("arguments", out _))
        {
            return true;
        }

        if (type == "response_item"
            && item.TryGetProperty("payload", out JsonElement payload))
        {
            return IsUserOrToolInput(payload);
        }

        return false;
    }

    private static string? ExtractReadableProgressText(JsonElement item)
    {
        string? text = GetString(item, "message")
            ?? GetString(item, "text")
            ?? GetString(item, "summary")
            ?? GetString(item, "title")
            ?? ExtractTextFromContent(item);
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        if (item.TryGetProperty("payload", out JsonElement payload)
            && payload.ValueKind == JsonValueKind.Object)
        {
            return GetString(payload, "message")
                ?? GetString(payload, "text")
                ?? ExtractTextFromContent(payload);
        }

        return null;
    }

    private static string? ExtractHeuristicProgressText(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !LooksLikeProgressContainer(item))
        {
            return null;
        }

        foreach (string key in new[] { "message", "text", "summary", "description", "title" })
        {
            string? value = GetString(item, key);
            if (LooksLikeHumanProgressText(value))
            {
                return value;
            }
        }

        if (item.TryGetProperty("payload", out JsonElement payload)
            && payload.ValueKind == JsonValueKind.Object)
        {
            return ExtractHeuristicProgressText(payload);
        }

        if (item.TryGetProperty("content", out JsonElement content))
        {
            string? contentText = ExtractTextFromContent(item);
            if (LooksLikeHumanProgressText(contentText))
            {
                return contentText;
            }
        }

        return null;
    }

    private static bool LooksLikeProgressContainer(JsonElement item)
    {
        string? type = GetString(item, "type");
        string? role = GetString(item, "role");
        string? phase = GetString(item, "phase");
        return role == "assistant"
            || phase is "commentary" or "analysis" or "progress"
            || type is "agent_message" or "agentMessage" or "assistant_message" or "assistantMessage" or "message" or "response_item" or "event_msg";
    }

    private static bool LooksLikeHumanProgressText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        if (trimmed.Length < 8 || trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            return false;
        }

        string lower = trimmed.ToLowerInvariant();
        return !lower.Contains("\"command\"", StringComparison.Ordinal)
            && !lower.Contains("\"arguments\"", StringComparison.Ordinal)
            && !lower.Contains("<environment_context>", StringComparison.Ordinal)
            && !lower.Contains("<permissions", StringComparison.Ordinal);
    }

    private static string? SummarizeCommandProgress(JsonElement item)
    {
        string? status = GetString(item, "status") ?? GetString(item, "state");
        if (status is not ("completed" or "succeeded" or "success" or "failed" or "error"))
        {
            return null;
        }

        string? command = GetString(item, "command")
            ?? GetString(item, "cmd")
            ?? GetString(item, "text")
            ?? ExtractTextFromContent(item);
        if (string.IsNullOrWhiteSpace(command))
        {
            return status is "failed" or "error" ? "命令执行失败。" : "命令执行完成。";
        }

        return status is "failed" or "error"
            ? $"命令执行失败：{command}"
            : $"命令执行完成：{command}";
    }

    private static string? NormalizeProgressText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string normalized = string.Join(' ', text.Split(default(string[]), StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length < 8)
        {
            return null;
        }

        return Shorten(normalized, 900);
    }

    private static string StableTextKey(string text)
    {
        return text.GetHashCode(StringComparison.Ordinal).ToString("x");
    }

    private static string? ExtractTextFromContent(JsonElement item)
    {
        if (!item.TryGetProperty("content", out JsonElement content))
        {
            return GetString(item, "text");
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return GetString(item, "text");
        }

        var parts = new List<string>();
        foreach (JsonElement part in content.EnumerateArray())
        {
            string? type = GetString(part, "type") ?? GetString(part, "content_type");
            if (type is "text" or "output_text" or "agent_text")
            {
                string? text = GetString(part, "text");
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add(text);
                }
            }
        }

        return parts.Count == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    private static bool IsAssistantMessage(JsonElement item)
    {
        string? type = GetString(item, "type");
        string? role = GetString(item, "role");
        return role == "assistant"
            && (type is null or "message" or "agent_message" or "assistant_message");
    }

    private static IReadOnlyList<ApprovalRequest> ExtractApprovalRequests(string conversationId, JsonElement parameters)
    {
        if (!TryGetConversationState(parameters, out JsonElement state)
            || !state.TryGetProperty("requests", out JsonElement requests)
            || requests.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            return [];
        }

        var approvals = new List<ApprovalRequest>();
        foreach (JsonElement request in EnumerateRequestElements(requests))
        {
            string? id = GetString(request, "id");
            string? method = GetString(request, "method");
            if (string.IsNullOrWhiteSpace(id)
                || string.IsNullOrWhiteSpace(method)
                || !request.TryGetProperty("params", out JsonElement requestParams))
            {
                continue;
            }

            if (method == "item/commandExecution/requestApproval")
            {
                approvals.Add(ExtractCommandApproval(conversationId, id, requestParams, state));
            }
            else if (method == "item/fileChange/requestApproval" || LooksLikeFileApprovalMethod(method))
            {
                ApprovalRequest? approval = ExtractFileApproval(conversationId, id, requestParams, state, method);
                if (approval is not null)
                {
                    approvals.Add(approval);
                }
            }
            else if (method.Contains("requestApproval", StringComparison.OrdinalIgnoreCase))
            {
                approvals.Add(ExtractGenericApproval(conversationId, id, method, requestParams, state));
            }
        }

        return approvals;
    }

    private static string ExtractApprovalDebugText(JsonElement parameters, IReadOnlyList<ApprovalRequest> approvals)
    {
        if (!TryGetConversationState(parameters, out JsonElement state)
            || !state.TryGetProperty("requests", out JsonElement requests)
            || requests.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            return approvals.Count == 0 ? "" : $"parsed approvals={approvals.Count}";
        }

        List<string> methods = EnumerateRequestElements(requests)
            .Select(request => GetString(request, "method"))
            .Where(method => !string.IsNullOrWhiteSpace(method))
            .Select(method => method!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        if (methods.Count == 0 && approvals.Count == 0)
        {
            return "";
        }

        string methodText = methods.Count == 0 ? "(no request methods)" : string.Join(", ", methods);
        return $"requests={methods.Count}, approvals={approvals.Count}, methods={methodText}";
    }

    private static IEnumerable<JsonElement> EnumerateRequestElements(JsonElement requests)
    {
        if (requests.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement request in requests.EnumerateArray())
            {
                yield return request;
            }
        }
        else if (requests.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in requests.EnumerateObject())
            {
                yield return property.Value;
            }
        }
    }

    private static bool TryGetConversationState(JsonElement parameters, out JsonElement state)
    {
        if (parameters.TryGetProperty("change", out JsonElement change)
            && change.TryGetProperty("conversationState", out state))
        {
            return true;
        }

        if (parameters.TryGetProperty("conversationState", out state))
        {
            return true;
        }

        state = default;
        return false;
    }

    private static ApprovalRequest ExtractCommandApproval(
        string conversationId,
        string id,
        JsonElement requestParams,
        JsonElement state)
    {
        string command = GetString(requestParams, "command") ?? "";
        if (string.IsNullOrWhiteSpace(command)
            && requestParams.TryGetProperty("commandActions", out JsonElement actions)
            && actions.ValueKind == JsonValueKind.Array)
        {
            command = string.Join(" && ", actions.EnumerateArray()
                .Select(action => GetString(action, "cmd"))
                .Where(cmd => !string.IsNullOrWhiteSpace(cmd)));
        }

        if (string.IsNullOrWhiteSpace(command)
            && requestParams.TryGetProperty("proposedExecpolicyAmendment", out JsonElement amendment)
            && amendment.ValueKind == JsonValueKind.Array)
        {
            command = string.Join(" ", amendment.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString())
                .Where(part => !string.IsNullOrWhiteSpace(part)));
        }

        string? turnId = GetString(requestParams, "turnId");
        string cwd = FindTurnCwd(state, turnId) ?? "";
        return new ApprovalRequest(
            id,
            string.IsNullOrWhiteSpace(command) ? "(command)" : command,
            cwd,
            GetString(requestParams, "reason") ?? "Codex 请求执行命令。",
            "command",
            conversationId,
            "thread-follower-command-approval-decision");
    }

    private static ApprovalRequest? ExtractFileApproval(
        string conversationId,
        string id,
        JsonElement requestParams,
        JsonElement state,
        string method)
    {
        string? itemId = GetString(requestParams, "itemId");
        JsonElement? fileChange = FindTurnItem(state, itemId, "fileChange")
            ?? FindTurnItemById(state, itemId);
        string command = SummarizeFileApproval(requestParams, fileChange);

        string? turnId = GetString(requestParams, "turnId");
        return new ApprovalRequest(
            id,
            command,
            FindTurnCwd(state, turnId) ?? GetString(requestParams, "grantRoot") ?? "",
            GetString(requestParams, "reason") ?? "是否应用这些更改？",
            "file",
            conversationId,
            "thread-follower-file-approval-decision");
    }

    private static ApprovalRequest ExtractGenericApproval(
        string conversationId,
        string id,
        string method,
        JsonElement requestParams,
        JsonElement state)
    {
        bool fileLike = LooksLikeFileApprovalMethod(method);
        string? turnId = GetString(requestParams, "turnId");
        string command = fileLike
            ? SummarizeFileApproval(requestParams, FindTurnItemById(state, GetString(requestParams, "itemId")))
            : GetString(requestParams, "command") ?? Shorten(string.Join(" ", EnumerateStrings(requestParams).Take(8)), 160);

        if (string.IsNullOrWhiteSpace(command))
        {
            command = fileLike ? "文件修改" : method;
        }

        return new ApprovalRequest(
            id,
            command,
            FindTurnCwd(state, turnId) ?? GetString(requestParams, "grantRoot") ?? "",
            GetString(requestParams, "reason") ?? (fileLike ? "是否应用这些更改？" : "Codex 请求审批。"),
            fileLike ? "file" : "command",
            conversationId,
            fileLike ? "thread-follower-file-approval-decision" : "thread-follower-command-approval-decision");
    }

    private static bool LooksLikeFileApprovalMethod(string method)
    {
        return method.Contains("file", StringComparison.OrdinalIgnoreCase)
            || method.Contains("patch", StringComparison.OrdinalIgnoreCase)
            || method.Contains("change", StringComparison.OrdinalIgnoreCase)
            || method.Contains("apply", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindTurnCwd(JsonElement state, string? turnId)
    {
        if (string.IsNullOrWhiteSpace(turnId)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement turn in turns.EnumerateArray())
        {
            if (GetString(turn, "turnId") != turnId && GetString(turn, "id") != turnId)
            {
                continue;
            }

            if (turn.TryGetProperty("params", out JsonElement parameters))
            {
                return GetString(parameters, "cwd");
            }
        }

        return null;
    }

    private static JsonElement? FindTurnItem(JsonElement state, string? itemId, string type)
    {
        if (string.IsNullOrWhiteSpace(itemId)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement turn in turns.EnumerateArray().Reverse())
        {
            if (!turn.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement item in items.EnumerateArray().Reverse())
            {
                if (GetString(item, "id") == itemId && GetString(item, "type") == type)
                {
                    return item;
                }
            }
        }

        return null;
    }

    private static JsonElement? FindTurnItemById(JsonElement state, string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement turn in turns.EnumerateArray().Reverse())
        {
            if (!turn.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement item in items.EnumerateArray().Reverse())
            {
                if (GetString(item, "id") == itemId)
                {
                    return item;
                }
            }
        }

        return null;
    }

    private static string SummarizeFileApproval(JsonElement requestParams, JsonElement? fileChange)
    {
        if (fileChange is { } item && item.TryGetProperty("changes", out JsonElement itemChanges))
        {
            return $"文件修改：{SummarizeFileChanges(itemChanges)}";
        }

        if (requestParams.TryGetProperty("changes", out JsonElement requestChanges))
        {
            return $"文件修改：{SummarizeFileChanges(requestChanges)}";
        }

        List<string> paths = ExtractPathLikeStrings(requestParams)
            .Concat(fileChange is { } change ? ExtractPathLikeStrings(change) : [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();

        return paths.Count == 0 ? "文件修改" : $"文件修改：{string.Join(", ", paths)}";
    }

    private static IEnumerable<string> ExtractPathLikeStrings(JsonElement element)
    {
        foreach (string text in EnumerateStrings(element))
        {
            if (LooksLikePath(text))
            {
                yield return text;
            }
        }
    }

    private static bool LooksLikePath(string text)
    {
        return text.Contains('\\', StringComparison.Ordinal)
            || text.Contains('/', StringComparison.Ordinal)
            || Path.HasExtension(text);
    }

    private static string SummarizeFileChanges(JsonElement changes)
    {
        if (changes.ValueKind != JsonValueKind.Array)
        {
            return changes.ToString();
        }

        List<string> files = changes.EnumerateArray()
            .Select(change => GetString(change, "path") ?? GetString(change, "filePath") ?? GetString(change, "absolutePath"))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
        return files.Count == 0 ? "待审批的文件变更" : string.Join(", ", files);
    }

    private static string? ExtractWarningText(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("change", out JsonElement change)
            || !change.TryGetProperty("conversationState", out JsonElement state)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        JsonElement last = turns.EnumerateArray().LastOrDefault();
        string? status = GetString(last, "status");
        string? text = FindImportantWarningText(last);
        if (!string.IsNullOrWhiteSpace(text))
        {
            return $"Codex 已停止：{Shorten(text, 240)}";
        }

        if (status is "failed" or "error" or "errored" or "cancelled" or "canceled")
        {
            return $"Codex 已停止，状态：{status}。请在桌面端查看详细提示。";
        }

        return null;
    }

    private static string? FindImportantWarningText(JsonElement element)
    {
        foreach (string text in EnumerateWarningFieldStrings(element))
        {
            if (LooksLikeImportantWarning(text))
            {
                return text;
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateWarningFieldStrings(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (IsWarningTextProperty(property.Name))
            {
                foreach (string value in EnumerateStrings(property.Value))
                {
                    yield return value;
                }

                continue;
            }

            if (IsWarningContainerProperty(property.Name))
            {
                foreach (string value in EnumerateWarningFieldStrings(property.Value))
                {
                    yield return value;
                }
            }
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in property.Value.EnumerateArray())
                {
                    foreach (string value in EnumerateWarningFieldStrings(item))
                    {
                        yield return value;
                    }
                }
            }
        }
    }

    private static bool IsWarningTextProperty(string name)
    {
        return name.Equals("error", StringComparison.OrdinalIgnoreCase)
            || name.Equals("errorMessage", StringComparison.OrdinalIgnoreCase)
            || name.Equals("message", StringComparison.OrdinalIgnoreCase)
            || name.Equals("reason", StringComparison.OrdinalIgnoreCase)
            || name.Equals("warning", StringComparison.OrdinalIgnoreCase)
            || name.Equals("warningText", StringComparison.OrdinalIgnoreCase)
            || name.Equals("failureReason", StringComparison.OrdinalIgnoreCase)
            || name.Equals("statusMessage", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWarningContainerProperty(string name)
    {
        return name.Equals("error", StringComparison.OrdinalIgnoreCase)
            || name.Equals("lastError", StringComparison.OrdinalIgnoreCase)
            || name.Equals("warning", StringComparison.OrdinalIgnoreCase)
            || name.Equals("failure", StringComparison.OrdinalIgnoreCase)
            || name.Equals("statusDetails", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeImportantWarning(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string lower = text.ToLowerInvariant();
        return lower.Contains("usage limit", StringComparison.Ordinal)
            || lower.Contains("usage limited", StringComparison.Ordinal)
            || lower.Contains("rate limit", StringComparison.Ordinal)
            || lower.Contains("quota", StringComparison.Ordinal)
            || lower.Contains("billing", StringComparison.Ordinal)
            || lower.Contains("temporarily unavailable", StringComparison.Ordinal);
    }

    private static IEnumerable<string> EnumerateStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                string? stringValue = element.GetString();
                if (!string.IsNullOrWhiteSpace(stringValue))
                {
                    yield return stringValue;
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    foreach (string nestedValue in EnumerateStrings(item))
                    {
                        yield return nestedValue;
                    }
                }
                break;
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    foreach (string nestedValue in EnumerateStrings(property.Value))
                    {
                        yield return nestedValue;
                    }
                }
                break;
        }
    }

    private static string Shorten(string text, int maxLength)
    {
        string normalized = string.Join(' ', text.Split(default(string[]), StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= maxLength ? normalized : $"{normalized[..maxLength]}...";
    }

    private static bool ExtractStreamingState(JsonElement parameters)
    {
        if (ExtractApprovalRequests(GetString(parameters, "conversationId") ?? "", parameters).Count > 0)
        {
            return true;
        }

        if (!parameters.TryGetProperty("change", out JsonElement change)
            || !change.TryGetProperty("conversationState", out JsonElement state)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        JsonElement last = turns.EnumerateArray().LastOrDefault();
        string? status = GetString(last, "status");
        return status is "running" or "in_progress" or "inProgress" or "pending" or "queued";
    }

    private static string NormalizeApprovalDecision(string decision)
    {
        return decision switch
        {
            "approve" or "accept" => "accept",
            "always" or "acceptForSession" => "acceptForSession",
            "deny" or "decline" => "decline",
            _ => decision
        };
    }

    private async Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(header, cancellationToken))
        {
            return null;
        }

        int length = BitConverter.ToInt32(header, 0);
        if (length <= 0 || length > 256 * 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid Codex IPC frame length: {length}");
        }

        byte[] payload = new byte[length];
        return await ReadExactAsync(payload, cancellationToken) ? payload : null;
    }

    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await _pipe.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private async Task WriteMessageAsync(object message, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(message, JsonOptions);
        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] header = BitConverter.GetBytes(payload.Length);
        await _pipe.WriteAsync(header, cancellationToken);
        await _pipe.WriteAsync(payload, cancellationToken);
        await _pipe.FlushAsync(cancellationToken);
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _pipe.Dispose();
        if (_reader is not null)
        {
            try
            {
                await _reader.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch
            {
            }
        }

        _stop.Dispose();
    }
}

public sealed record IpcThreadInfo(
    string Id,
    string ProjectName,
    string Title,
    string LastAssistantKey,
    string LastAssistantText,
    IReadOnlyList<ApprovalRequest> Approvals,
    IReadOnlyList<CodexProgressUpdate> ProgressUpdates,
    bool IsStreaming,
    DateTimeOffset UpdatedAt,
    string? ProjectPath = null,
    string WarningText = "",
    string ApprovalDebugText = "");

internal sealed record AssistantMessageSnapshot(string Key, string Text);
