using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace PocketCodex.App;

public sealed class CodexIpcClient : IAsyncDisposable
{
    private const string PipeName = "codex-ipc";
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
            JsonElement init = await client.SendRequestAsync("initialize", new { clientType = "pocket-codex" }, cancellationToken: cancellationToken);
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

    public async Task<CodexMessageResult> StartTurnAsync(string threadId, string text, CancellationToken cancellationToken)
    {
        string clientUserMessageId = Guid.NewGuid().ToString();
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

        await SendRequestAsync(
            "thread-follower-start-turn",
            payload,
            version: 1,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: cancellationToken);

        string reply = await WaitForAssistantReplyAsync(threadId, TimeSpan.FromHours(2), cancellationToken);
        return new CodexMessageResult(reply, [], []);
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

    private async Task<string> WaitForAssistantReplyAsync(string threadId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        string lastText = "";
        DateTimeOffset lastProgress = DateTimeOffset.UtcNow;
        while (!timeoutSource.IsCancellationRequested)
        {
            if (_threads.TryGetValue(threadId, out IpcThreadInfo? info))
            {
                if (!string.IsNullOrWhiteSpace(info.LastAssistantText)
                    && !string.Equals(lastText, info.LastAssistantText, StringComparison.Ordinal))
                {
                    lastText = info.LastAssistantText;
                    lastProgress = DateTimeOffset.UtcNow;
                }

                if (info.IsStreaming)
                {
                    lastProgress = DateTimeOffset.UtcNow;
                }

                if (!info.IsStreaming && !string.IsNullOrWhiteSpace(lastText))
                {
                    return lastText;
                }
            }

            if (DateTimeOffset.UtcNow - lastProgress > TimeSpan.FromMinutes(30))
            {
                throw new TimeoutException("Codex 仍未返回最终回复，PocketCodex 已停止等待。请在桌面端查看该对话是否仍在运行。");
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

        if (!string.IsNullOrWhiteSpace(lastText))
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
        string projectName = ExtractProjectName(parameters) ?? "本机 Codex";
        string assistantText = ExtractLastAssistantText(parameters) ?? "";
        bool isStreaming = ExtractStreamingState(parameters);

        _threads[conversationId] = new IpcThreadInfo(
            conversationId,
            projectName,
            title,
            assistantText,
            isStreaming,
            DateTimeOffset.UtcNow);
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

    private static string? ExtractProjectName(JsonElement parameters)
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

        string trimmed = cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? cwd : name;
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

    private static string? ExtractLastAssistantText(JsonElement parameters)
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

            foreach (JsonElement item in items.EnumerateArray().Reverse())
            {
                if (GetString(item, "type") == "agentMessage")
                {
                    string? text = GetString(item, "text");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
            }
        }

        return null;
    }

    private static string? ExtractTextFromContent(JsonElement item)
    {
        if (!item.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
        {
            return GetString(item, "text");
        }

        foreach (JsonElement part in content.EnumerateArray())
        {
            if (GetString(part, "type") == "text")
            {
                return GetString(part, "text");
            }
        }

        return null;
    }

    private static string Shorten(string text, int maxLength)
    {
        string normalized = string.Join(' ', text.Split(default(string[]), StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= maxLength ? normalized : $"{normalized[..maxLength]}...";
    }

    private static bool ExtractStreamingState(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("change", out JsonElement change)
            || !change.TryGetProperty("conversationState", out JsonElement state)
            || !state.TryGetProperty("turns", out JsonElement turns)
            || turns.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        JsonElement last = turns.EnumerateArray().LastOrDefault();
        string? status = GetString(last, "status");
        return status is "running" or "in_progress" or "pending";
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
    string LastAssistantText,
    bool IsStreaming,
    DateTimeOffset UpdatedAt);
