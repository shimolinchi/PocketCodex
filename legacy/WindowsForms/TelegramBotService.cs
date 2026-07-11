using System.Collections.Concurrent;
using System.Net;

namespace PocketAgents.App;

public sealed class TelegramBotService : IDisposable
{
    private const int ProgressPageSize = 5;
    private static readonly TimeSpan StreamingStateFreshness = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ChatWorkStaleAfter = TimeSpan.FromMinutes(2);

    private readonly ConfigStore _configStore;
    private readonly StateStore _stateStore;
    private readonly AppLog _log;
    private readonly CcSwitchService _ccSwitch = new();
    private readonly CodexDesktopRestarter _codexRestarter = new();
    private readonly CcSwitchDesktopRestarter _ccSwitchRestarter = new();
    private readonly GitDiffSummaryService _gitDiff = new();
    private readonly ConcurrentDictionary<string, ApprovalRequest> _approvals = new();
    private readonly ConcurrentDictionary<string, byte> _announcedApprovals = new();
    private readonly ConcurrentDictionary<string, ProgressTranscript> _progressTranscripts = new();
    private readonly ConcurrentDictionary<string, FileCallback> _fileCallbacks = new();
    private readonly ConcurrentDictionary<string, string> _fileButtonSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DesktopMirrorState> _desktopMirrorStates = new();
    private readonly ConcurrentDictionary<string, string> _approvalDebugStates = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _chatQueues = new();
    private readonly ConcurrentDictionary<long, ChatWorkStatus> _chatWork = new();
    private readonly List<ApprovalRule> _approvalRules = [];
    private CancellationTokenSource? _stop;
    private Task? _runner;
    private Task? _approvalMonitor;
    private long _offset;

    public TelegramBotService(ConfigStore configStore, StateStore stateStore, AppLog log)
    {
        _configStore = configStore;
        _stateStore = stateStore;
        _log = log;
    }

    public bool IsRunning => _runner is { IsCompleted: false };

    public void ApplyConfig()
    {
        AppConfig config = _configStore.Snapshot();
        if (config.Telegram.Enabled)
        {
            Start();
        }
        else
        {
            Stop();
        }
    }

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        AppConfig config = _configStore.Snapshot();
        if (string.IsNullOrWhiteSpace(config.Telegram.BotToken))
        {
            _log.Warn("Telegram bot token is empty; bot not started.");
            return;
        }

        if (string.IsNullOrWhiteSpace(config.Telegram.AllowedUserId))
        {
            _log.Warn("Allowed Telegram user ID is empty; bot not started.");
            return;
        }

        _stop = new CancellationTokenSource();
        _runner = Task.Run(() => RunAsync(_stop.Token));
        _approvalMonitor = Task.Run(() => RunApprovalMonitorAsync(_stop.Token));
        _log.Info("Telegram bot started.");
    }

    public void Stop()
    {
        if (_stop is null)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
        _stop = null;
        _approvalMonitor = null;
        _log.Info("Telegram bot stopping.");
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            AppConfig config = _configStore.Snapshot();
            try
            {
                using var client = new TelegramClient(config.Telegram.BotToken, config.Proxy);
                await client.DeleteWebhookAsync(cancellationToken);
                List<TelegramUpdate> updates = await client.GetUpdatesAsync(
                    _offset,
                    Math.Clamp(config.Telegram.PollTimeoutSeconds, 5, 60),
                    cancellationToken);

                foreach (TelegramUpdate update in updates)
                {
                    _offset = Math.Max(_offset, update.UpdateId + 1);
                    await HandleUpdateAsync(client, update, config, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (TelegramConflictException ex)
            {
                _log.Error(ex.Message);
                AppConfig stoppedConfig = _configStore.Snapshot();
                stoppedConfig.Telegram.Enabled = false;
                _configStore.Save(stoppedConfig);
                break;
            }
            catch (Exception ex)
            {
                _log.Error($"Telegram polling failed: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
        }

        _log.Info("Telegram bot stopped.");
    }

    private async Task RunApprovalMonitorAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            AppConfig config = _configStore.Snapshot();
            if (!config.Telegram.Enabled
                || string.IsNullOrWhiteSpace(config.Telegram.BotToken)
                || !CodexAdapter.IsIpcMode(config))
            {
                await DelayQuietlyAsync(TimeSpan.FromSeconds(5), cancellationToken);
                continue;
            }

            try
            {
                await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(cancellationToken);
                using var client = new TelegramClient(config.Telegram.BotToken, config.Proxy);

                while (!cancellationToken.IsCancellationRequested)
                {
                    IReadOnlyList<IpcThreadInfo> threads = await ipc.DiscoverThreadsAsync(TimeSpan.FromSeconds(2), cancellationToken);
                    IReadOnlyList<ChatBindingSnapshot> bindings = _stateStore.GetBindingsSnapshot();

                    foreach (IpcThreadInfo thread in threads)
                    {
                        foreach (ChatBindingSnapshot binding in bindings.Where(item =>
                            item.Binding.ThreadId.Equals(thread.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            LogApprovalDebugIfChanged(thread);
                            await MirrorDesktopThreadAsync(client, binding.ChatId, thread, cancellationToken);
                            if (thread.Approvals.Count > 0)
                            {
                                await HandleApprovalsAsync(client, binding.ChatId, thread.Approvals, config, cancellationToken);
                            }
                        }
                    }

                    await DelayQuietlyAsync(TimeSpan.FromSeconds(1), cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"IPC approval monitor paused: {ex.Message}");
                await DelayQuietlyAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    private async Task MirrorDesktopThreadAsync(
        TelegramClient client,
        long chatId,
        IpcThreadInfo thread,
        CancellationToken cancellationToken)
    {
        DesktopMirrorState state = GetDesktopMirrorState(
            chatId,
            thread.Id,
            thread.LastAssistantKey,
            thread.ProgressUpdates.Select(update => update.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));

        string? sessionPath = CodexSessionTranscript.FindSessionPath(thread.Id);
        if (string.IsNullOrWhiteSpace(sessionPath))
        {
            return;
        }

        if (!string.Equals(state.SessionPath, sessionPath, StringComparison.OrdinalIgnoreCase))
        {
            state.SessionPath = sessionPath;
            state.LineOffset = CodexSessionTranscript.CountLines(sessionPath);
            state.SeenTranscriptKeys.Clear();
            state.IgnoreTranscriptBefore = DateTimeOffset.UtcNow;
            ClearPendingFinal(state);
            return;
        }

        if (await HandleThreadWarningAsync(client, chatId, thread, state, cancellationToken))
        {
            return;
        }

        await SendStreamingChatActionAsync(client, chatId, thread, state, cancellationToken);

        await TryFlushPendingFinalAsync(client, chatId, thread, state, cancellationToken);

        IReadOnlyList<CodexTranscriptMessage> messages = CodexSessionTranscript.ReadMessagesAfter(
            sessionPath,
            state.LineOffset,
            out long nextOffset);
        state.LineOffset = nextOffset;

        foreach (CodexTranscriptMessage message in messages)
        {
            if (!state.SeenTranscriptKeys.Add($"{message.Phase}:{message.Key}"))
            {
                continue;
            }

            if (message.Phase == "commentary")
            {
                if (!IsCurrentProgressTranscriptMessage(message, state))
                {
                    continue;
                }

                await EnsureDiffBaselineAsync(state, thread.ProjectPath, cancellationToken);
                await TrackProgressMessageAsync(client, chatId, state, message.Text, message.Timestamp, cancellationToken);

                continue;
            }

            if (message.Phase == "final_answer")
            {
                if (!IsCurrentFinalTranscriptMessage(message, state))
                {
                    continue;
                }

                state.PendingFinalKey = message.Key;
                state.PendingFinalText = message.Text;
                state.PendingFinalTimestamp = message.Timestamp ?? DateTimeOffset.UtcNow;
                state.PendingFinalLineNumber = message.LineNumber;
                await TryFlushPendingFinalAsync(client, chatId, thread, state, cancellationToken);
            }
        }

        await TryFlushPendingFinalAsync(client, chatId, thread, state, cancellationToken);
    }

    private void LogApprovalDebugIfChanged(IpcThreadInfo thread)
    {
        if (string.IsNullOrWhiteSpace(thread.ApprovalDebugText))
        {
            return;
        }

        string key = thread.Id;
        if (_approvalDebugStates.TryGetValue(key, out string? previous)
            && previous.Equals(thread.ApprovalDebugText, StringComparison.Ordinal))
        {
            return;
        }

        _approvalDebugStates[key] = thread.ApprovalDebugText;
        _log.Info($"IPC approval trace: {thread.Title} / {thread.ApprovalDebugText}");
    }

    private async Task<bool> HandleThreadWarningAsync(
        TelegramClient client,
        long chatId,
        IpcThreadInfo thread,
        DesktopMirrorState state,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(thread.WarningText))
        {
            lock (state.SyncRoot)
            {
                state.LastWarningKey = null;
                state.LastWarningAt = null;
            }

            return false;
        }

        string warningText = FormatCodexWarningText(thread.WarningText.Trim());
        string warningKey = StableProgressKey($"{thread.Id}:{warningText}");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long? lineOffset = string.IsNullOrWhiteSpace(state.SessionPath)
            ? null
            : CodexSessionTranscript.CountLines(state.SessionPath);
        bool shouldSend;
        lock (state.SyncRoot)
        {
            shouldSend = !string.Equals(state.LastWarningKey, warningKey, StringComparison.Ordinal);
            state.LastWarningKey = warningKey;
            state.LastWarningAt = now;
            state.IgnoreTranscriptBefore = now;
            state.CurrentTurnStartedAt = null;
            state.DiffBaseline = null;
            state.SeenTranscriptKeys.Clear();
            if (lineOffset is not null)
            {
                state.LineOffset = lineOffset.Value;
            }

            ClearPendingFinal(state);
        }

        TrackedProgressSnapshot progress = DrainTrackedProgress(state);
        foreach (long messageId in progress.MessageIds)
        {
            await TryDeleteMessageAsync(client, chatId, messageId, cancellationToken);
        }

        if (shouldSend)
        {
            await client.SendMessageAsync(chatId, warningText, cancellationToken);
        }

        CompleteChatWorkForThread(chatId, thread.Id, "Codex warning observed");
        return true;
    }

    private static async Task SendStreamingChatActionAsync(
        TelegramClient client,
        long chatId,
        IpcThreadInfo thread,
        DesktopMirrorState state,
        CancellationToken cancellationToken)
    {
        if (!IsThreadActivelyStreaming(thread))
        {
            lock (state.SyncRoot)
            {
                state.LastTypingSentAt = null;
            }

            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (state.SyncRoot)
        {
            state.LastStreamingSeenAt = now;
            if (state.LastTypingSentAt is not null
                && now - state.LastTypingSentAt.Value < TimeSpan.FromSeconds(4))
            {
                return;
            }

            state.LastTypingSentAt = now;
        }

        await client.SendChatActionAsync(chatId, "typing", cancellationToken);
    }

    private static string FormatCodexWarningText(string warningText)
    {
        int keywordIndex = IndexOfWarningKeyword(warningText);
        if (keywordIndex >= 0)
        {
            return $"Codex \u5df2\u505c\u6b62\uff1a{warningText[keywordIndex..].Trim()}";
        }

        return warningText;
    }

    private static bool IsThreadActivelyStreaming(IpcThreadInfo thread)
    {
        return thread.IsStreaming
            && DateTimeOffset.UtcNow - thread.UpdatedAt.ToUniversalTime() <= StreamingStateFreshness;
    }

    private static int IndexOfWarningKeyword(string text)
    {
        string lower = text.ToLowerInvariant();
        string[] keywords =
        [
            "usage limit",
            "usage limited",
            "rate limit",
            "quota",
            "billing",
            "temporarily unavailable"
        ];

        int index = -1;
        foreach (string keyword in keywords)
        {
            int candidate = lower.IndexOf(keyword, StringComparison.Ordinal);
            if (candidate >= 0 && (index < 0 || candidate < index))
            {
                index = candidate;
            }
        }

        return index;
    }

    private DesktopMirrorState GetDesktopMirrorState(
        long chatId,
        string threadId,
        string lastAssistantKey = "",
        HashSet<string>? seenProgressKeys = null)
    {
        string mirrorKey = $"{chatId}:{threadId}";
        DesktopMirrorState state = _desktopMirrorStates.GetOrAdd(
            mirrorKey,
            _ => new DesktopMirrorState(
                lastAssistantKey,
                seenProgressKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
        state.ChatId = chatId;
        state.ThreadId = threadId;
        LoadPersistedProgress(state);
        return state;
    }

    private void LoadPersistedProgress(DesktopMirrorState state)
    {
        lock (state.SyncRoot)
        {
            if (state.PersistenceLoaded || string.IsNullOrWhiteSpace(state.ThreadId))
            {
                return;
            }

            state.PersistenceLoaded = true;
            PersistedProgressState? persisted = _stateStore.GetProgress(state.ChatId, state.ThreadId);
            if (persisted is null)
            {
                return;
            }

            foreach (string text in persisted.Texts.Where(text => !string.IsNullOrWhiteSpace(text)))
            {
                string normalized = text.Trim();
                if (state.SentProgressKeys.Add(StableProgressKey(normalized)))
                {
                    state.ProgressTexts.Add(normalized);
                }
            }

            foreach (long messageId in persisted.MessageIds)
            {
                if (!state.ProgressMessageIds.Contains(messageId))
                {
                    state.ProgressMessageIds.Add(messageId);
                }
            }

            state.CurrentTurnStartedAt = persisted.StartedAt;
            if (!string.IsNullOrWhiteSpace(persisted.DiffRepositoryRoot)
                && persisted.DiffFiles is { Count: > 0 })
            {
                state.DiffBaseline = new GitDiffSnapshot(
                    persisted.DiffRepositoryRoot,
                    persisted.DiffFiles.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    private void SaveTrackedProgress(DesktopMirrorState state)
    {
        if (string.IsNullOrWhiteSpace(state.ThreadId))
        {
            return;
        }

        PersistedProgressState snapshot;
        lock (state.SyncRoot)
        {
            snapshot = new PersistedProgressState(
                state.ProgressTexts.ToList(),
                state.ProgressMessageIds.ToList(),
                state.CurrentTurnStartedAt,
                DateTimeOffset.UtcNow,
                state.DiffBaseline?.RepositoryRoot,
                state.DiffBaseline?.Files.Values.ToList());
        }

        _stateStore.SaveProgress(state.ChatId, state.ThreadId, snapshot);
    }

    private async Task EnsureDiffBaselineAsync(
        DesktopMirrorState state,
        string? projectPath,
        CancellationToken cancellationToken)
    {
        lock (state.SyncRoot)
        {
            if (state.DiffBaseline is not null)
            {
                return;
            }
        }

        GitDiffSnapshot? baseline = await _gitDiff.CaptureAsync(projectPath, cancellationToken);
        lock (state.SyncRoot)
        {
            state.DiffBaseline ??= baseline;
        }
    }

    private async Task TrackProgressMessageAsync(
        TelegramClient client,
        long chatId,
        DesktopMirrorState state,
        string text,
        DateTimeOffset? timestamp,
        CancellationToken cancellationToken)
    {
        string progressText = FormatProgressText(text).Trim();
        if (string.IsNullOrWhiteSpace(progressText))
        {
            return;
        }

        string key = StableProgressKey(progressText);
        DateTimeOffset startedAt = timestamp?.ToUniversalTime() ?? DateTimeOffset.UtcNow;
        bool tracked = false;
        lock (state.SyncRoot)
        {
            if (!state.SentProgressKeys.Add(key))
            {
                return;
            }

            if (state.CurrentTurnStartedAt is null || startedAt < state.CurrentTurnStartedAt.Value.ToUniversalTime())
            {
                state.CurrentTurnStartedAt = startedAt;
            }

            state.ProgressTexts.Add(progressText);
            tracked = true;
        }

        if (tracked)
        {
            SaveTrackedProgress(state);
        }

        TelegramMessage? sent = await client.SendMessageAndGetAsync(chatId, progressText, cancellationToken);
        if (sent is not null)
        {
            lock (state.SyncRoot)
            {
                state.ProgressMessageIds.Add(sent.MessageId);
            }
        }

        if (tracked)
        {
            SaveTrackedProgress(state);
        }
    }

    private static bool IsRealtimeTranscriptMessage(CodexTranscriptMessage message)
    {
        if (message.Timestamp is null)
        {
            return true;
        }

        TimeSpan age = DateTimeOffset.UtcNow - message.Timestamp.Value.ToUniversalTime();
        return age >= TimeSpan.FromSeconds(-5) && age <= TimeSpan.FromSeconds(12);
    }

    private static bool IsCurrentProgressTranscriptMessage(CodexTranscriptMessage message, DesktopMirrorState state)
    {
        if (!IsRealtimeTranscriptMessage(message))
        {
            return false;
        }

        if (message.Timestamp is null)
        {
            return true;
        }

        DateTimeOffset timestamp = message.Timestamp.Value.ToUniversalTime();
        return timestamp >= state.IgnoreTranscriptBefore.ToUniversalTime() - TimeSpan.FromSeconds(2);
    }

    private static bool IsCurrentFinalTranscriptMessage(CodexTranscriptMessage message, DesktopMirrorState state)
    {
        string finalKey = StableProgressKey(message.Text);
        lock (state.SyncRoot)
        {
            if (state.SentFinalKeys.Contains(finalKey))
            {
                return false;
            }
        }

        if (message.Timestamp is null)
        {
            return state.CurrentTurnStartedAt is not null || state.ProgressTexts.Count > 0;
        }

        DateTimeOffset timestamp = message.Timestamp.Value.ToUniversalTime();
        if (timestamp < state.IgnoreTranscriptBefore.ToUniversalTime() - TimeSpan.FromSeconds(2))
        {
            return false;
        }

        if (state.CurrentTurnStartedAt is not null
            && timestamp < state.CurrentTurnStartedAt.Value.ToUniversalTime() - TimeSpan.FromSeconds(2))
        {
            return false;
        }

        TimeSpan age = DateTimeOffset.UtcNow - timestamp;
        return age >= TimeSpan.FromSeconds(-5) && age <= TimeSpan.FromMinutes(2);
    }

    private async Task TryFlushPendingFinalAsync(
        TelegramClient client,
        long chatId,
        IpcThreadInfo thread,
        DesktopMirrorState state,
        CancellationToken cancellationToken)
    {
        if (IsThreadActivelyStreaming(thread)
            || !string.IsNullOrWhiteSpace(thread.WarningText)
            || string.IsNullOrWhiteSpace(state.PendingFinalText))
        {
            if (!string.IsNullOrWhiteSpace(thread.WarningText))
            {
                lock (state.SyncRoot)
                {
                    ClearPendingFinal(state);
                }
            }

            return;
        }

        lock (state.SyncRoot)
        {
            if (state.LastWarningAt is not null
                && state.PendingFinalTimestamp is not null
                && state.PendingFinalTimestamp.Value.ToUniversalTime() <= state.LastWarningAt.Value.ToUniversalTime().AddSeconds(2))
            {
                ClearPendingFinal(state);
                return;
            }

            if (state.CurrentTurnStartedAt is null && state.ProgressTexts.Count == 0)
            {
                ClearPendingFinal(state);
                return;
            }
        }

        IReadOnlyList<CodexTranscriptMessage> turnMessages = ReadPendingTurnMessages(state);
        TrackedProgressSnapshot progress = DrainTrackedProgress(state);
        foreach (long messageId in progress.MessageIds)
        {
            await TryDeleteMessageAsync(client, chatId, messageId, cancellationToken);
        }

        IReadOnlyList<string> progressTexts = MergeProgressTexts(
            progress.Texts,
            turnMessages
                .Where(message => message.Phase == "commentary")
                .Select(message => message.Text));
        TimeSpan? elapsed = ComputeElapsed(progress.StartedAt, state.PendingFinalTimestamp, turnMessages);
        GitDiffSummary? diffSummary = await _gitDiff.CaptureDeltaAsync(
            progress.DiffBaseline,
            thread.ProjectPath,
            cancellationToken);
        string summary = state.PendingFinalText;
        if (!TryClaimFinal(state, summary))
        {
            ClearPendingFinal(state);
            return;
        }

        ClearPendingFinal(state);

        await SendFinalSummaryAsync(client, chatId, summary, progressTexts, elapsed, diffSummary, cancellationToken);
        CompleteChatWorkForThread(chatId, thread.Id, "desktop final observed");
    }

    private static IReadOnlyList<CodexTranscriptMessage> ReadPendingTurnMessages(DesktopMirrorState state)
    {
        string? sessionPath;
        long? finalLineNumber;
        lock (state.SyncRoot)
        {
            sessionPath = state.SessionPath;
            finalLineNumber = state.PendingFinalLineNumber;
        }

        if (string.IsNullOrWhiteSpace(sessionPath) || finalLineNumber is null)
        {
            return [];
        }

        return CodexSessionTranscript.ReadTurnMessagesEndingAt(sessionPath, finalLineNumber.Value);
    }

    private static IReadOnlyList<CodexTranscriptMessage> ReadLatestTurnMessagesForFinalText(
        string threadId,
        string finalText)
    {
        string? sessionPath = CodexSessionTranscript.FindSessionPath(threadId);
        return string.IsNullOrWhiteSpace(sessionPath)
            ? []
            : CodexSessionTranscript.ReadLatestTurnMessagesForFinalText(sessionPath, finalText);
    }

    private static IReadOnlyList<string> MergeProgressTexts(
        IEnumerable<string> primary,
        IEnumerable<string> secondary)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (string text in primary.Concat(secondary))
        {
            string normalized = text.Trim();
            if (string.IsNullOrWhiteSpace(normalized) || !seen.Add(StableProgressKey(normalized)))
            {
                continue;
            }

            result.Add(normalized);
        }

        return result;
    }

    private static TimeSpan? ComputeElapsed(
        DateTimeOffset? trackedStartedAt,
        DateTimeOffset? pendingFinalTimestamp,
        IReadOnlyList<CodexTranscriptMessage> turnMessages)
    {
        DateTimeOffset? transcriptStart = turnMessages
            .Where(message => message.Phase == "commentary" && message.Timestamp is not null)
            .Select(message => message.Timestamp!.Value.ToUniversalTime())
            .Order()
            .FirstOrDefault();
        if (transcriptStart == default)
        {
            transcriptStart = null;
        }

        DateTimeOffset? transcriptEnd = pendingFinalTimestamp?.ToUniversalTime()
            ?? turnMessages
                .Where(message => message.Phase == "final_answer" && message.Timestamp is not null)
                .Select(message => message.Timestamp!.Value.ToUniversalTime())
                .OrderDescending()
                .FirstOrDefault();
        if (transcriptEnd == default)
        {
            transcriptEnd = null;
        }

        DateTimeOffset? start = transcriptStart;
        if (trackedStartedAt is not null
            && (start is null || trackedStartedAt.Value.ToUniversalTime() < start.Value))
        {
            start = trackedStartedAt.Value.ToUniversalTime();
        }

        if (start is null)
        {
            return null;
        }

        DateTimeOffset end = transcriptEnd ?? DateTimeOffset.UtcNow;
        return end >= start.Value ? end - start.Value : null;
    }

    private async Task HandleUpdateAsync(
        TelegramClient client,
        TelegramUpdate update,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (update.CallbackQuery is not null)
        {
            await HandleCallbackAsync(client, update.CallbackQuery, config, cancellationToken);
            return;
        }

        if (update.Message is not { } message)
        {
            return;
        }

        long userId = message.From?.Id ?? 0;
        long chatId = message.Chat.Id;
        if (!IsAllowedUser(config, userId))
        {
            await client.SendMessageAsync(chatId, "This PocketAgents host is not configured for your Telegram user ID.", cancellationToken);
            _log.Warn($"Rejected Telegram user {userId}.");
            return;
        }

        if (message.Text is { } text)
        {
            _stateStore.AddTranscript(chatId, "telegram", text);

            if (text.StartsWith('/'))
            {
                await HandleCommandAsync(client, chatId, text, config, cancellationToken);
                return;
            }

            EnqueueCodexText(chatId, text, config);
            return;
        }

        if (message.Document is not null || message.Photo is { Count: > 0 })
        {
            EnqueueIncomingFile(chatId, message, config);
            return;
        }
    }

    private async Task HandleCommandAsync(
        TelegramClient client,
        long chatId,
        string text,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string command = parts[0].Split('@')[0].ToLowerInvariant();

        try
        {
            switch (command)
            {
                case "/start":
                case "/help":
                    await client.SendMessageAsync(chatId, HelpText, BuildCommandKeyboard(), cancellationToken);
                    break;
                case "/hide_menu":
                case "/hidemenu":
                    await client.SendMessageAsync(chatId, "已隐藏常用命令按钮。", new ReplyKeyboardRemove(), cancellationToken);
                    break;
                case "/status":
                    string status = await SafeCodexStatusAsync(config, cancellationToken);
                    string bindingStatus = await FormatBindingStatusAsync(chatId, config, cancellationToken);
                    await client.SendMessageAsync(chatId, $"{bindingStatus}\n{FormatWorkStatus(chatId)}\n{status}", cancellationToken);
                    break;
                case "/cc":
                case "/ccswitch":
                    await ListCcSwitchProvidersAsync(client, chatId, cancellationToken);
                    break;
                case "/ccuse":
                case "/switchcc":
                    await SwitchCcProviderAsync(client, chatId, parts, cancellationToken);
                    break;
                case "/projects":
                    await ListProjectsAsync(client, chatId, config, cancellationToken);
                    break;
                case "/threads":
                    await ListThreadsAsync(client, chatId, parts, config, cancellationToken);
                    break;
                case "/use":
                    await UseThreadAsync(client, chatId, parts, cancellationToken);
                    break;
                case "/new":
                    await NewThreadAsync(client, chatId, parts, config, cancellationToken);
                    break;
                case "/send":
                    await SendExplicitFileAsync(client, chatId, parts, config, cancellationToken);
                    break;
                default:
                    await client.SendMessageAsync(chatId, "未知命令。发送 /help 查看可用命令。", cancellationToken);
                    break;
            }
        }
        catch (CodexControlUnavailableException ex)
        {
            _log.Warn($"Codex control unavailable: {ex.Message}");
            await client.SendMessageAsync(chatId, ex.Message, cancellationToken);
        }
        catch (Exception ex)
        {
            _log.Error($"Command failed: {ex.Message}");
            await client.SendMessageAsync(chatId, $"Command failed: {ex.Message}", cancellationToken);
        }
    }

    private void EnqueueCodexText(long chatId, string text, AppConfig config)
    {
        _ = Task.Run(async () =>
        {
            ClearStaleChatWorkIfNeeded(chatId);
            if (IsChatWorkActive(chatId)
                && await TrySendGuidanceToActiveTurnAsync(chatId, text, config, _stop?.Token ?? CancellationToken.None))
            {
                return;
            }

            await RunQueuedChatWorkAsync(
                chatId,
                "当前 Codex 还在处理，已放入队列。",
                async (client, token) => await ForwardToCodexAsync(client, chatId, text, config, token),
                config,
                _stop?.Token ?? CancellationToken.None);
        }, CancellationToken.None);
    }

    private async Task<bool> TrySendGuidanceToActiveTurnAsync(
        long chatId,
        string text,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        ChatBinding? binding = _stateStore.GetBinding(chatId);
        if (binding is null)
        {
            return false;
        }

        try
        {
            using var codex = new CodexAdapter(config);
            PreserveActiveTurnProgress(chatId, binding.ThreadId);
            await codex.SendUserMessageAsync(binding.ThreadId, text, binding.ProjectId, cancellationToken);
            _stateStore.AddTranscript(chatId, "telegram-guidance", text);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"Active-turn guidance failed, queued instead: {ex.Message}");
            return false;
        }
    }

    private void PreserveActiveTurnProgress(long chatId, string threadId)
    {
        string mirrorKey = $"{chatId}:{threadId}";
        DesktopMirrorState state = _desktopMirrorStates.GetOrAdd(
            mirrorKey,
            _ => new DesktopMirrorState("", new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

        lock (state.SyncRoot)
        {
            state.ChatId = chatId;
            state.ThreadId = threadId;
            state.CurrentTurnStartedAt ??= DateTimeOffset.UtcNow;
            ClearPendingFinal(state);
        }

        SaveTrackedProgress(state);
    }

    private async Task ResetDesktopMirrorBaselineAsync(
        TelegramClient? client,
        long chatId,
        string threadId,
        string? projectPath,
        bool markActive,
        CancellationToken cancellationToken)
    {
        string mirrorKey = $"{chatId}:{threadId}";
        DesktopMirrorState state = _desktopMirrorStates.GetOrAdd(
            mirrorKey,
            _ => new DesktopMirrorState("", new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

        string? sessionPath = CodexSessionTranscript.FindSessionPath(threadId);
        state.SessionPath = sessionPath;
        state.LineOffset = string.IsNullOrWhiteSpace(sessionPath)
            ? 0
            : CodexSessionTranscript.CountLines(sessionPath);
        await DeleteTrackedProgressMessagesAsync(client, chatId, state, cancellationToken);
        lock (state.SyncRoot)
        {
            state.SeenTranscriptKeys.Clear();
            state.ProgressTexts.Clear();
            state.ProgressMessageIds.Clear();
            state.SentProgressKeys.Clear();
            state.SentFinalKeys.Clear();
            state.LastWarningKey = null;
            state.LastWarningAt = null;
            ClearPendingFinal(state);
        }
        if (!string.IsNullOrWhiteSpace(state.ThreadId))
        {
            _stateStore.ClearProgress(state.ChatId, state.ThreadId);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        GitDiffSnapshot? baseline = markActive
            ? await _gitDiff.CaptureAsync(projectPath, cancellationToken)
            : null;
        lock (state.SyncRoot)
        {
            state.IgnoreTranscriptBefore = now;
            state.CurrentTurnStartedAt = markActive ? now : null;
            state.DiffBaseline = baseline;
        }
        if (markActive)
        {
            SaveTrackedProgress(state);
        }
    }

    private void EnqueueIncomingFile(long chatId, TelegramMessage message, AppConfig config)
    {
        _ = Task.Run(async () =>
        {
            ClearStaleChatWorkIfNeeded(chatId);
            await RunQueuedChatWorkAsync(
                chatId,
                "正在等待前一个 Codex 请求结束",
                async (client, token) => await HandleIncomingFileAsync(client, chatId, message, config, token),
                config,
                _stop?.Token ?? CancellationToken.None);
        }, CancellationToken.None);
    }

    private async Task RunQueuedChatWorkAsync(
        long chatId,
        string queuedText,
        Func<TelegramClient, CancellationToken, Task> work,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        SemaphoreSlim queue = _chatQueues.GetOrAdd(chatId, _ => new SemaphoreSlim(1, 1));
        bool queued = queue.CurrentCount == 0;
        using var client = new TelegramClient(config.Telegram.BotToken, config.Proxy);

        if (queued)
        {
            await client.SendMessageAsync(chatId, queuedText, cancellationToken);
        }

        await queue.WaitAsync(cancellationToken);
        using CancellationTokenSource workStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ChatBinding? binding = _stateStore.GetBinding(chatId);
        var status = new ChatWorkStatus("Codex 正在处理", DateTimeOffset.Now, binding?.ThreadId, workStop);
        _chatWork[chatId] = status;
        try
        {
            await work(client, workStop.Token);
        }
        catch (OperationCanceledException) when (workStop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error($"Queued chat work failed: {ex.Message}");
            try
            {
                await client.SendMessageAsync(chatId, $"后台任务失败：{ex.Message}", CancellationToken.None);
            }
            catch
            {
            }
        }
        finally
        {
            _chatWork.TryRemove(new KeyValuePair<long, ChatWorkStatus>(chatId, status));
            queue.Release();
        }
    }

    private bool IsChatWorkActive(long chatId)
    {
        ClearStaleChatWorkIfNeeded(chatId);
        return _chatWork.ContainsKey(chatId);
    }

    private void ClearStaleChatWorkIfNeeded(long chatId)
    {
        if (!_chatWork.TryGetValue(chatId, out ChatWorkStatus? status))
        {
            return;
        }

        TimeSpan age = DateTimeOffset.Now - status.StartedAt;
        if (age < ChatWorkStaleAfter || HasFreshStreamingForChat(chatId))
        {
            return;
        }

        status.Stop.Cancel();
        _chatWork.TryRemove(new KeyValuePair<long, ChatWorkStatus>(chatId, status));
        _log.Warn($"Cleared stale Telegram chat work for chat {chatId}; age={Math.Max(0, (int)age.TotalSeconds)}s.");
    }

    private void CompleteChatWorkForThread(long chatId, string threadId, string reason)
    {
        if (!_chatWork.TryGetValue(chatId, out ChatWorkStatus? status)
            || string.IsNullOrWhiteSpace(status.ThreadId)
            || !status.ThreadId.Equals(threadId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        status.Stop.Cancel();
        _chatWork.TryRemove(new KeyValuePair<long, ChatWorkStatus>(chatId, status));
        _log.Info($"Released Telegram chat work for chat {chatId}, thread {threadId}: {reason}.");
    }

    private bool HasFreshStreamingForChat(long chatId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string prefix = $"{chatId}:";
        foreach (KeyValuePair<string, DesktopMirrorState> item in _desktopMirrorStates)
        {
            if (!item.Key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            lock (item.Value.SyncRoot)
            {
                if (item.Value.LastStreamingSeenAt is not null
                    && now - item.Value.LastStreamingSeenAt.Value <= StreamingStateFreshness)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task ForwardToCodexAsync(
        TelegramClient client,
        long chatId,
        string text,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        ChatBinding? binding = _stateStore.GetBinding(chatId);
        if (binding is null)
        {
            await client.SendMessageAsync(chatId, "还没有选择对话。请先发送 /projects，再用 /use <项目编号> <对话编号> 切换。", cancellationToken);
            return;
        }

        CancellationTokenSource? thinkingStop = null;
        Task? typingTask = null;
        if (!await EnsureBoundThreadIsControllableAsync(client, chatId, binding, config, cancellationToken))
        {
            return;
        }

        await ResetDesktopMirrorBaselineAsync(client, chatId, binding.ThreadId, binding.ProjectId, markActive: true, cancellationToken);
        DesktopMirrorState progressState = GetDesktopMirrorState(chatId, binding.ThreadId);
        bool finalHandled = false;
        try
        {
            thinkingStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            typingTask = RunTypingIndicatorAsync(client, chatId, thinkingStop.Token);

            using var codex = new CodexAdapter(config);
            CodexMessageResult result = await codex.SendMessageAsync(
                binding.ProjectId,
                binding.ThreadId,
                text,
                async (approvals, token) => await HandleApprovalsAsync(client, chatId, approvals, config, token),
                async (progress, token) => await TrackProgressMessageAsync(client, chatId, progressState, progress.Text, null, token),
                cancellationToken);
            thinkingStop.Cancel();
            await SafeWaitAsync(typingTask);

            _stateStore.AddTranscript(chatId, "codex", result.Text);
            bool claimedFinal = TryClaimFinal(progressState, result.Text);
            TrackedProgressSnapshot progressSnapshot = DrainTrackedProgress(progressState);
            foreach (long messageId in progressSnapshot.MessageIds)
            {
                await TryDeleteMessageAsync(client, chatId, messageId, cancellationToken);
            }

            if (claimedFinal)
            {
                IReadOnlyList<CodexTranscriptMessage> turnMessages = ReadLatestTurnMessagesForFinalText(
                    binding.ThreadId,
                    result.Text);
                IReadOnlyList<string> progressTexts = MergeProgressTexts(
                    progressSnapshot.Texts,
                    turnMessages
                        .Where(message => message.Phase == "commentary")
                        .Select(message => message.Text));
                TimeSpan? elapsed = ComputeElapsed(progressSnapshot.StartedAt, null, turnMessages)
                    ?? (progressSnapshot.StartedAt is null ? null : DateTimeOffset.UtcNow - progressSnapshot.StartedAt.Value);
                GitDiffSummary? diffSummary = await _gitDiff.CaptureDeltaAsync(
                    progressSnapshot.DiffBaseline,
                    binding.ProjectId,
                    cancellationToken);
                await SendFinalSummaryAsync(
                    client,
                    chatId,
                    result.Text,
                    progressTexts,
                    elapsed,
                    diffSummary,
                    cancellationToken);
            }

            finalHandled = true;
            await HandleApprovalsAsync(client, chatId, result.Approvals, config, cancellationToken);

            if (FileSendPolicy.LooksLikeSendIntent(text))
            {
                await SendReferencedFilesAsync(client, chatId, result, binding, config, cancellationToken);
            }
        }
        catch (CodexControlUnavailableException ex)
        {
            _log.Warn($"Codex forward skipped: {ex.Message}");
            await client.SendMessageAsync(chatId, FormatCodexUnavailableMessage(ex), cancellationToken);
        }
        catch (Exception ex)
        {
            _log.Error($"Codex forward failed: {ex.Message}");
            await client.SendMessageAsync(chatId, $"Codex adapter is not ready: {ex.Message}", cancellationToken);
        }
        finally
        {
            if (!finalHandled)
            {
                TrackedProgressSnapshot progressSnapshot = DrainTrackedProgress(progressState);
                foreach (long messageId in progressSnapshot.MessageIds)
                {
                    await TryDeleteMessageAsync(client, chatId, messageId, CancellationToken.None);
                }
            }

            thinkingStop?.Cancel();
            if (typingTask is not null)
            {
                await SafeWaitAsync(typingTask);
            }

            thinkingStop?.Dispose();
        }
    }

    private async Task HandleIncomingFileAsync(
        TelegramClient client,
        long chatId,
        TelegramMessage message,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        try
        {
            ChatBinding? binding = _stateStore.GetBinding(chatId);
            if (binding is null)
            {
                await client.SendMessageAsync(chatId, "收到文件，但还没有选择 Codex 对话。请先发送 /projects，再用 /use <项目编号> <对话编号> 切换。", cancellationToken);
                return;
            }

            TelegramIncomingFile incoming = SelectIncomingFile(message);
            if (string.IsNullOrWhiteSpace(incoming.FileId))
            {
                await client.SendMessageAsync(chatId, "没有识别到可下载的 Telegram 文件。", cancellationToken);
                return;
            }

            if (incoming.FileSize is > 49L * 1024 * 1024)
            {
                await client.SendMessageAsync(chatId, "这个文件超过 49MB，暂时不下载。", cancellationToken);
                return;
            }

            using var codex = new CodexAdapter(config);
            SelectionCatalog catalog = await codex.GetSelectionCatalogAsync(cancellationToken);
            ProjectSelection? project = catalog.Projects.FirstOrDefault(candidate =>
                candidate.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase));
            string inboxRoot = GetInboxRoot(project?.Id ?? binding.ProjectId, config.Files.WorkspaceRoot);
            string fileName = MakeSafeFileName(incoming.FileName);
            string destination = GetUniquePath(Path.Combine(inboxRoot, fileName));

            await client.SendMessageAsync(chatId, "收到文件，正在下载并转发给 Codex...", cancellationToken);
            await client.SendChatActionAsync(chatId, "upload_document", cancellationToken);
            TelegramFileInfo fileInfo = await client.GetFileAsync(incoming.FileId, cancellationToken);
            if (string.IsNullOrWhiteSpace(fileInfo.FilePath))
            {
                await client.SendMessageAsync(chatId, "Telegram 没有返回文件路径，下载失败。", cancellationToken);
                return;
            }

            await client.DownloadFileAsync(fileInfo.FilePath, destination, cancellationToken);

            string caption = string.IsNullOrWhiteSpace(message.Caption)
                ? ""
                : $"\n你的附言：{message.Caption}";
            string prompt = $"我通过 Telegram 上传了一个文件，已经保存到本机路径：{destination}{caption}\n请读取这个文件，并根据我的附言或上下文继续处理。";
            _stateStore.AddTranscript(chatId, "telegram-file", prompt);
            await ForwardToCodexAsync(client, chatId, prompt, config, cancellationToken);
        }
        catch (Exception ex)
        {
            _log.Error($"Telegram file handling failed: {ex.Message}");
            await client.SendMessageAsync(chatId, $"文件转发失败：{ex.Message}", cancellationToken);
        }
    }

    private static string FormatProgressText(string text)
    {
        return text;
    }

    private static string FormatCodexUnavailableMessage(CodexControlUnavailableException ex)
    {
        if (ex.Message.Contains("no-client-found", StringComparison.OrdinalIgnoreCase))
        {
            return "当前选择的 Codex 对话没有在桌面端处于可控制状态。请先在 Codex 桌面端打开或聚焦这个项目/对话，然后在 Telegram 发送 /projects，重新选择标注为“活跃”的对话。";
        }

        return ex.Message;
    }

    private async Task<bool> EnsureBoundThreadIsControllableAsync(
        TelegramClient client,
        long chatId,
        ChatBinding binding,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        try
        {
            using var codex = new CodexAdapter(config);
            SelectionCatalog catalog = await codex.GetSelectionCatalogAsync(cancellationToken);
            _stateStore.SetSelectionCatalog(chatId, catalog);

            ThreadSelection? currentThread = FindBoundThread(catalog, binding);
            if (currentThread?.IsActive == true)
            {
                return true;
            }

            bool hasAnyActiveThread = catalog.Projects.Any(project => project.Threads.Any(thread => thread.IsActive));
            if (!hasAnyActiveThread)
            {
                return true;
            }

            ProjectSelection? currentProject = catalog.Projects.FirstOrDefault(project =>
                project.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase));
            string targetName = currentProject is null
                ? ShortId(binding.ProjectId)
                : currentThread is null
                    ? currentProject.Name
                    : $"{currentProject.Name} / {currentThread.Title}";
            string activeHint = FormatActiveThreadHint(catalog, binding.ProjectId);

            await client.SendMessageAsync(
                chatId,
                $"当前绑定的对话不是桌面端活跃对话，暂时不能通过 IPC 控制：{targetName}\n\n请先在 Codex 桌面端打开或聚焦这个项目/对话，然后在 Telegram 发送 /projects，选择标注为“活跃”的对话。{activeHint}",
                cancellationToken);
            return false;
        }
        catch (Exception ex)
        {
            _log.Warn($"Unable to verify active Codex thread before sending: {ex.Message}");
            return true;
        }
    }

    private static ThreadSelection? FindBoundThread(SelectionCatalog catalog, ChatBinding binding)
    {
        return catalog.Projects
            .FirstOrDefault(project => project.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase))
            ?.Threads.FirstOrDefault(thread => thread.Id.Equals(binding.ThreadId, StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatActiveThreadHint(SelectionCatalog catalog, string projectId)
    {
        ProjectSelection? project = catalog.Projects.FirstOrDefault(candidate =>
            candidate.Id.Equals(projectId, StringComparison.OrdinalIgnoreCase));
        List<ThreadSelection> activeThreads = project?.Threads.Where(thread => thread.IsActive).Take(3).ToList()
            ?? [];
        if (activeThreads.Count == 0)
        {
            activeThreads = catalog.Projects
                .SelectMany(candidate => candidate.Threads.Where(thread => thread.IsActive)
                    .Select(thread => new ThreadSelection(thread.Number, thread.Id, $"{candidate.Name} / {thread.Title}", true)))
                .Take(3)
                .ToList();
        }

        if (activeThreads.Count == 0)
        {
            return "";
        }

        return "\n\n当前检测到的活跃对话：\n" + string.Join('\n', activeThreads.Select(thread => $"活跃 {thread.Title}"));
    }

    private static string StableProgressKey(string text)
    {
        return string.Join(' ', text.Split(default(string[]), StringSplitOptions.RemoveEmptyEntries));
    }

    private static async Task TryDeleteMessageAsync(
        TelegramClient client,
        long chatId,
        long messageId,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.DeleteMessageAsync(chatId, messageId, cancellationToken);
        }
        catch
        {
        }
    }

    private static async Task DeleteTrackedProgressMessagesAsync(
        TelegramClient? client,
        long chatId,
        DesktopMirrorState state,
        CancellationToken cancellationToken)
    {
        if (client is null || state.ProgressMessageIds.Count == 0)
        {
            return;
        }

        List<long> messageIds;
        lock (state.SyncRoot)
        {
            messageIds = state.ProgressMessageIds.ToList();
        }

        foreach (long messageId in messageIds)
        {
            await TryDeleteMessageAsync(client, chatId, messageId, cancellationToken);
        }
    }

    private TrackedProgressSnapshot DrainTrackedProgress(DesktopMirrorState state)
    {
        lock (state.SyncRoot)
        {
            var snapshot = new TrackedProgressSnapshot(
                state.ProgressTexts.ToList(),
                state.ProgressMessageIds.ToList(),
                state.CurrentTurnStartedAt,
                state.DiffBaseline);

            state.ProgressTexts.Clear();
            state.ProgressMessageIds.Clear();
            state.SentProgressKeys.Clear();
            state.CurrentTurnStartedAt = null;
            state.DiffBaseline = null;
            if (!string.IsNullOrWhiteSpace(state.ThreadId))
            {
                _stateStore.ClearProgress(state.ChatId, state.ThreadId);
            }

            return snapshot;
        }
    }

    private static void ClearPendingFinal(DesktopMirrorState state)
    {
        state.PendingFinalKey = null;
        state.PendingFinalText = null;
        state.PendingFinalTimestamp = null;
        state.PendingFinalLineNumber = null;
    }

    private static bool TryClaimFinal(DesktopMirrorState state, string text)
    {
        lock (state.SyncRoot)
        {
            if (!state.SentFinalKeys.Add(StableProgressKey(text)))
            {
                return false;
            }

            state.IgnoreTranscriptBefore = DateTimeOffset.UtcNow;
            return true;
        }
    }

    private async Task SendFinalSummaryAsync(
        TelegramClient client,
        long chatId,
        string summary,
        IReadOnlyList<string> progressTexts,
        TimeSpan? elapsed,
        GitDiffSummary? diffSummary,
        CancellationToken cancellationToken)
    {
        List<string> distinctProgress = progressTexts
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();

        bool hasDiff = diffSummary is { Files.Count: > 0 };
        if (distinctProgress.Count == 0 && !hasDiff)
        {
            await client.SendMessageAsync(chatId, summary, cancellationToken);
            return;
        }

        CleanupExpiredProgressTranscripts();
        CleanupExpiredFileCallbacks();
        string callbackId = Guid.NewGuid().ToString("N")[..12];
        string collapsedButtonText = FormatHandledDuration(elapsed);
        InlineKeyboardMarkup? markup = BuildSummaryMarkup(
            distinctProgress.Count == 0 ? null : (collapsedButtonText, callbackId),
            hasDiff ? diffSummary : null);
        string messageText = BuildFinalSummaryHtml(summary, hasDiff ? diffSummary : null);

        if (distinctProgress.Count > 0)
        {
            _progressTranscripts[callbackId] = new ProgressTranscript(
                chatId,
                distinctProgress,
                DateTimeOffset.UtcNow.AddHours(2),
                [],
                collapsedButtonText,
                0,
                null,
                messageText);
        }

        TelegramMessage? sent = await client.SendHtmlMessageAndGetAsync(
            chatId,
            messageText,
            markup,
            cancellationToken);
        if (sent is not null
            && distinctProgress.Count > 0
            && _progressTranscripts.TryGetValue(callbackId, out ProgressTranscript? transcript))
        {
            _progressTranscripts[callbackId] = transcript with { SummaryMessageId = sent.MessageId };
        }
    }

    private static string FormatHandledDuration(TimeSpan? elapsed)
    {
        TimeSpan value = elapsed ?? TimeSpan.Zero;
        int totalSeconds = Math.Max(0, (int)Math.Round(value.TotalSeconds));
        int minutes = totalSeconds / 60;
        int seconds = totalSeconds % 60;
        return minutes > 0
            ? $"已处理 {minutes}分{seconds}秒"
            : $"已处理 {seconds}秒";
    }

    private async Task SendDiffSummaryAsync(
        TelegramClient client,
        long chatId,
        GitDiffSummary? diffSummary,
        CancellationToken cancellationToken)
    {
        if (diffSummary is null || diffSummary.Files.Count == 0)
        {
            return;
        }

        CleanupExpiredFileCallbacks();
        InlineKeyboardMarkup? markup = BuildDiffFileMarkup(diffSummary);
        await client.SendHtmlMessageAndGetAsync(chatId, FormatDiffSummaryHtml(diffSummary), markup, cancellationToken);
    }

    private InlineKeyboardMarkup? BuildSummaryMarkup(
        (string Text, string CallbackId)? progress,
        GitDiffSummary? diffSummary)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        if (progress is not null)
        {
            rows.Add(
            [
                new InlineKeyboardButton
                {
                    Text = progress.Value.Text,
                    CallbackData = $"progress|show|{progress.Value.CallbackId}"
                }
            ]);
        }

        rows.AddRange(BuildDiffFileRows(diffSummary));
        return rows.Count == 0 ? null : new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private InlineKeyboardMarkup? BuildDiffFileMarkup(GitDiffSummary summary)
    {
        List<List<InlineKeyboardButton>> rows = BuildDiffFileRows(summary);
        return rows.Count == 0 ? null : new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private List<List<InlineKeyboardButton>> BuildDiffFileRows(GitDiffSummary? summary)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        if (summary is null)
        {
            return rows;
        }

        foreach (GitFileDiffStats file in summary.Files.Take(20))
        {
            string callbackId = Guid.NewGuid().ToString("N")[..12];
            string absolutePath = Path.Combine(
                summary.RepositoryRoot,
                file.Path.Replace('/', Path.DirectorySeparatorChar));
            _fileCallbacks[callbackId] = new FileCallback(absolutePath, DateTimeOffset.UtcNow.AddHours(2));
            _fileButtonSizes[file.Path] = FormatFileSize(absolutePath);
            rows.Add(
            [
                new InlineKeyboardButton
                {
                    Text = $"查看 {ShortenButtonText(file.Path)}",
                    CallbackData = $"file|{callbackId}"
                }
            ]);
        }

        return rows;
    }

    private static string BuildFinalSummaryHtml(string summary, GitDiffSummary? diffSummary)
    {
        string encodedSummary = WebUtility.HtmlEncode(summary);
        return diffSummary is { Files.Count: > 0 }
            ? $"{encodedSummary}\n\n{FormatDiffSummaryHtml(diffSummary)}"
            : encodedSummary;
    }

    private static string FormatDiffSummaryHtml(GitDiffSummary summary)
    {
        int additions = summary.Files.Sum(file => file.Additions);
        int deletions = summary.Files.Sum(file => file.Deletions);
        var lines = new List<string>
        {
            $"已编辑 {summary.Files.Count} 个文件  +{additions}  -{deletions}"
        };

        foreach (GitFileDiffStats file in summary.Files.Take(20))
        {
            lines.Add($"{file.Path}  +{file.Additions}  -{file.Deletions}");
        }

        if (summary.Files.Count > 20)
        {
            lines.Add($"... 还有 {summary.Files.Count - 20} 个文件");
        }

        return $"<blockquote>{WebUtility.HtmlEncode(string.Join('\n', lines))}</blockquote>";
    }

    private string ShortenButtonText(string text)
    {
        string fileName = Path.GetFileName(text.Replace('/', Path.DirectorySeparatorChar));
        string value = string.IsNullOrWhiteSpace(fileName) ? text : fileName;
        string suffix = _fileButtonSizes.TryGetValue(text, out string? size) && !string.IsNullOrWhiteSpace(size)
            ? $" {size}"
            : "";
        int maxNameLength = Math.Max(12, 40 - suffix.Length);
        string name = value.Length <= maxNameLength ? value : $"{value[..Math.Max(0, maxNameLength - 3)]}...";
        return $"{name}{suffix}";
    }

    private static string FormatFileSize(string path)
    {
        try
        {
            long bytes = new FileInfo(path).Length;
            if (bytes < 1024)
            {
                return $"{bytes} B";
            }

            double kib = bytes / 1024d;
            if (kib < 1024)
            {
                return $"{Math.Ceiling(kib)} KB";
            }

            return $"{kib / 1024d:0.#} MB";
        }
        catch
        {
            return "";
        }
    }

    private void CleanupExpiredFileCallbacks()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, FileCallback> item in _fileCallbacks)
        {
            if (item.Value.ExpiresAt <= now)
            {
                _fileCallbacks.TryRemove(item.Key, out _);
            }
        }
    }

    private static string Truncate(string text, int maxLength)
    {
        return text.Length <= maxLength ? text : $"{text[..maxLength]}\n...";
    }

    private void CleanupExpiredProgressTranscripts()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, ProgressTranscript> item in _progressTranscripts)
        {
            if (item.Value.ExpiresAt <= now)
            {
                _progressTranscripts.TryRemove(item.Key, out _);
            }
        }
    }

    private async Task HandleCallbackAsync(
        TelegramClient client,
        TelegramCallbackQuery callback,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (!IsAllowedUser(config, callback.From.Id))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "User is not allowed.", cancellationToken);
            return;
        }

        string[] parts = (callback.Data ?? "").Split('|');
        _stateStore.AddTranscript(
            callback.Message?.Chat.Id ?? callback.From.Id,
            "telegram-callback",
            callback.Data ?? "(empty)");

        if (parts.Length == 2 && parts[0] == "preview" && parts[1] == "hide")
        {
            if (callback.Message is not null)
            {
                await TryDeleteMessageAsync(client, callback.Message.Chat.Id, callback.Message.MessageId, cancellationToken);
            }

            await client.AnswerCallbackQueryAsync(callback.Id, "已隐藏片段。", cancellationToken);
            return;
        }

        if (parts.Length == 2 && parts[0] == "file")
        {
            await HandleFileCallbackAsync(client, callback, parts[1], cancellationToken);
            return;
        }

        if (parts.Length == 3 && parts[0] == "progress")
        {
            await HandleProgressCallbackAsync(client, callback, parts[1], parts[2], cancellationToken);
            return;
        }

        if (parts.Length == 2 && parts[0] == "ccuse")
        {
            await HandleCcSwitchCallbackAsync(client, callback, parts[1], cancellationToken);
            return;
        }

        if (parts.Length == 2 && parts[0] == "proj")
        {
            await HandleProjectCallbackAsync(client, callback, parts[1], config, cancellationToken);
            return;
        }

        if (parts.Length == 3 && parts[0] == "thread")
        {
            await HandleThreadCallbackAsync(client, callback, parts[1], parts[2], cancellationToken);
            return;
        }

        if (parts.Length != 3 || parts[0] != "approval")
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "Unknown action.", cancellationToken);
            return;
        }

        string decision = parts[1];
        string approvalId = parts[2];
        if (!_approvals.TryGetValue(approvalId, out ApprovalRequest? approval))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "Approval request is no longer active.", cancellationToken);
            return;
        }

        using var codex = new CodexAdapter(config);
        await codex.RespondApprovalAsync(approval, decision, cancellationToken);
        if (decision == "always" && approval.Kind.Equals("command", StringComparison.OrdinalIgnoreCase))
        {
            AddApprovalRule(approval);
        }

        _approvals.TryRemove(approvalId, out _);
        _announcedApprovals.TryRemove(BuildApprovalAnnouncementKey(approval), out _);
        await client.AnswerCallbackQueryAsync(callback.Id, FormatApprovalCallbackAnswer(decision), cancellationToken);
        if (callback.Message is not null)
        {
            await client.SendMessageAsync(callback.Message.Chat.Id, FormatApprovalDecisionMessage(decision, approval), cancellationToken);
        }
    }

    private async Task HandleCcSwitchCallbackAsync(
        TelegramClient client,
        TelegramCallbackQuery callback,
        string numberText,
        CancellationToken cancellationToken)
    {
        if (callback.Message is null)
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "消息已失效。", cancellationToken);
            return;
        }

        if (!int.TryParse(numberText, out int number))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "无效的代理编号。", cancellationToken);
            return;
        }

        await client.AnswerCallbackQueryAsync(callback.Id, "正在切换 cc-switch...", cancellationToken);
        string result = await SwitchCcProviderAsync(number, cancellationToken);
        CcSwitchCatalog catalog = _ccSwitch.LoadCodexProviders();
        await client.EditMessageTextAsync(
            callback.Message.Chat.Id,
            callback.Message.MessageId,
            $"{FormatCcSwitchProviders(catalog)}\n\n{result}",
            EmptyInlineKeyboardMarkup(),
            cancellationToken);
    }

    private async Task HandleProjectCallbackAsync(
        TelegramClient client,
        TelegramCallbackQuery callback,
        string projectNumberText,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (callback.Message is null)
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "消息已失效。", cancellationToken);
            return;
        }

        long chatId = callback.Message.Chat.Id;
        SelectionCatalog? catalog = _stateStore.GetSelectionCatalog(chatId);
        if (catalog is null)
        {
            using var codex = new CodexAdapter(config);
            catalog = await codex.GetSelectionCatalogAsync(cancellationToken);
            _stateStore.SetSelectionCatalog(chatId, catalog);
        }

        if (projectNumberText.Equals("back", StringComparison.OrdinalIgnoreCase))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "请选择项目。", cancellationToken);
            await EditOrSendMessageAsync(
                client,
                chatId,
                callback.Message.MessageId,
                FormatProjectsPrompt(catalog),
                BuildProjectSelectionMarkup(catalog, _stateStore.GetBinding(chatId)),
                cancellationToken);
            return;
        }

        ProjectSelection? project = ResolveProject(catalog, projectNumberText);
        if (project is null)
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "没有找到这个项目，请重新发送 /projects。", cancellationToken);
            return;
        }

        await client.AnswerCallbackQueryAsync(callback.Id, $"已选择项目：{project.Name}", cancellationToken);
        await EditOrSendMessageAsync(
            client,
            chatId,
            callback.Message.MessageId,
            FormatThreadSelectionPrompt(project, _stateStore.GetBinding(chatId)),
            BuildThreadSelectionMarkup(project, _stateStore.GetBinding(chatId)),
            cancellationToken);
    }

    private async Task HandleThreadCallbackAsync(
        TelegramClient client,
        TelegramCallbackQuery callback,
        string projectNumberText,
        string threadNumberText,
        CancellationToken cancellationToken)
    {
        if (callback.Message is null)
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "消息已失效。", cancellationToken);
            return;
        }

        long chatId = callback.Message.Chat.Id;
        SelectionCatalog? catalog = _stateStore.GetSelectionCatalog(chatId);
        ProjectSelection? project = ResolveProject(catalog, projectNumberText);
        ThreadSelection? thread = ResolveThread(project, threadNumberText);
        if (project is null || thread is null)
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "没有找到这个对话，请重新发送 /projects。", cancellationToken);
            return;
        }

        _stateStore.SetBinding(chatId, project.Id, thread.Id);
        await ResetDesktopMirrorBaselineAsync(client, chatId, thread.Id, project.Id, markActive: false, cancellationToken);
        string activeHint = thread.IsActive
            ? ""
            : "\n\n注意：这个对话当前是历史记录，未检测到桌面端活跃控制通道。发送任务前请先在 Codex 桌面端打开或聚焦这个对话。";
        await client.AnswerCallbackQueryAsync(callback.Id, thread.IsActive ? $"已切换：{thread.Title}" : "已绑定历史对话，请先在桌面端打开。", cancellationToken);
        await EditOrSendMessageAsync(
            client,
            chatId,
            callback.Message.MessageId,
            $"已切换：{project.Name} / {thread.Title}{activeHint}",
            EmptyInlineKeyboardMarkup(),
            cancellationToken);
    }

    private async Task HandleProgressCallbackAsync(
        TelegramClient client,
        TelegramCallbackQuery callback,
        string action,
        string callbackId,
        CancellationToken cancellationToken)
    {
        CleanupExpiredProgressTranscripts();
        if (!_progressTranscripts.TryGetValue(callbackId, out ProgressTranscript? transcript)
            || transcript.ChatId != callback.Message?.Chat.Id)
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "中间进展已过期。", cancellationToken);
            return;
        }

        long chatId = transcript.ChatId;
        if (action == "hide")
        {
            HashSet<long> messageIdsToDelete = transcript.ExpandedMessageIds.ToHashSet();
            if (callback.Message is not null)
            {
                messageIdsToDelete.Add(callback.Message.MessageId);
            }

            foreach (long messageId in messageIdsToDelete)
            {
                await TryDeleteMessageAsync(client, chatId, messageId, cancellationToken);
            }

            ProgressTranscript hidden = transcript with { ExpandedMessageIds = [], ExpandedCount = 0 };
            _progressTranscripts[callbackId] = hidden;
            if (transcript.SummaryMessageId is not null)
            {
                await TryEditSummaryMarkupAsync(
                    client,
                    chatId,
                    transcript.SummaryMessageId.Value,
                    transcript.SummaryText,
                    BuildProgressMarkup(transcript.CollapsedButtonText, "show", callbackId),
                    cancellationToken);
            }

            await client.AnswerCallbackQueryAsync(callback.Id, "已隐藏中间进展。", cancellationToken);
            return;
        }

        if (action is not ("show" or "next"))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "Unknown action.", cancellationToken);
            return;
        }

        if (callback.Message is not null && callback.Message.Text is { } callbackText)
        {
            await TryEditMessageTextAsync(client, chatId, callback.Message.MessageId, callbackText, cancellationToken);
        }

        ProgressTranscript updated = await SendProgressPageAsync(client, transcript, callbackId, cancellationToken);
        _progressTranscripts[callbackId] = updated;

        await client.AnswerCallbackQueryAsync(callback.Id, "已展开中间进展。", cancellationToken);
        return;
    }

#if false
        var expandedIds = new List<long>();
        foreach ((string message, int index) in transcript.Messages.Select((message, index) => (message, index)))
        {
            TelegramMessage? sent = await client.SendMessageAndGetAsync(
                chatId,
                $"进展 {index + 1}/{transcript.Messages.Count}：\n{message}",
                cancellationToken);
            if (sent is not null)
            {
                expandedIds.Add(sent.MessageId);
            }
        }

        _progressTranscripts[callbackId] = transcript with { ExpandedMessageIds = expandedIds };
        if (summaryMessageId is not null && callback.Message?.Text is { } summaryText)
        {
            await TryEditSummaryMarkupAsync(client, chatId, summaryMessageId.Value, summaryText, BuildProgressMarkup("隐藏中间进展", "hide", callbackId), cancellationToken);
        }

        await client.AnswerCallbackQueryAsync(callback.Id, "已展开中间进展。", cancellationToken);
    }

#endif

    private async Task HandleFileCallbackAsync(
        TelegramClient client,
        TelegramCallbackQuery callback,
        string callbackId,
        CancellationToken cancellationToken)
    {
        CleanupExpiredFileCallbacks();
        long chatId = callback.Message?.Chat.Id ?? 0;
        if (!_fileCallbacks.TryGetValue(callbackId, out FileCallback? file))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "文件链接已过期。", cancellationToken);
            return;
        }

        if (!File.Exists(file.Path))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "文件不存在。", cancellationToken);
            return;
        }

        if (IsCodePreviewFile(file.Path))
        {
            await client.AnswerCallbackQueryAsync(callback.Id, "正在发送修改片段...", cancellationToken);
            await SendChangedCodeSnippetsAsync(client, chatId, file.Path, cancellationToken);
            return;
        }

        await client.AnswerCallbackQueryAsync(callback.Id, "正在发送文件...", cancellationToken);
        await client.SendDocumentAsync(chatId, file.Path, cancellationToken);
    }

    private async Task SendChangedCodeSnippetsAsync(
        TelegramClient client,
        long chatId,
        string path,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<GitFileChangedSnippet> snippets = await _gitDiff.GetChangedSnippetsAsync(path, cancellationToken);
        if (snippets.Count == 0)
        {
            await client.SendMessageAsync(chatId, "没有找到这个文件的未提交修改片段。", BuildHidePreviewMarkup(), cancellationToken);
            return;
        }

        string html = BuildChangedSnippetHtml(path, snippets);
        await client.SendHtmlMessageAndGetAsync(chatId, html, BuildHidePreviewMarkup(), cancellationToken);
    }

    private static string BuildChangedSnippetHtml(string path, IReadOnlyList<GitFileChangedSnippet> snippets)
    {
        var sections = new List<string>
        {
            $"<b>{WebUtility.HtmlEncode(Path.GetFileName(path))}</b>"
        };

        foreach (GitFileChangedSnippet snippet in snippets.Take(8))
        {
            string lines = string.Join('\n', snippet.Lines).TrimEnd();
            sections.Add($"第 {snippet.StartLine}-{snippet.EndLine} 行\n<pre>{WebUtility.HtmlEncode(lines)}</pre>");
        }

        if (snippets.Count > 8)
        {
            sections.Add($"... 还有 {snippets.Count - 8} 个修改片段");
        }

        string html = string.Join("\n\n", sections);
        return html.Length > 3900 ? $"{html[..3800]}\n..." : html;
    }

    private static InlineKeyboardMarkup BuildHidePreviewMarkup()
    {
        return new InlineKeyboardMarkup
        {
            InlineKeyboard =
            [
                [
                    new InlineKeyboardButton { Text = "隐藏片段", CallbackData = "preview|hide" }
                ]
            ]
        };
    }

    private static bool IsCodePreviewFile(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".cs" or ".json" or ".xml" or ".xaml"
            or ".csproj" or ".sln" or ".config" or ".yml" or ".yaml"
            or ".js" or ".ts" or ".tsx" or ".jsx" or ".css" or ".html"
            or ".py" or ".ps1" or ".sh" or ".bat";
    }

    private static async Task<ProgressTranscript> SendProgressPageAsync(
        TelegramClient client,
        ProgressTranscript transcript,
        string callbackId,
        CancellationToken cancellationToken)
    {
        int start = Math.Clamp(transcript.ExpandedCount, 0, transcript.Messages.Count);
        int end = Math.Min(start + ProgressPageSize, transcript.Messages.Count);
        if (start >= end)
        {
            return transcript;
        }

        var expandedIds = transcript.ExpandedMessageIds.ToList();
        for (int index = start; index < end; index++)
        {
            bool isLastInPage = index == end - 1;
            bool hasMore = end < transcript.Messages.Count;
            InlineKeyboardMarkup? markup = isLastInPage
                ? BuildProgressPageMarkup(callbackId, hasMore)
                : null;
            TelegramMessage? sent = await client.SendMessageAndGetAsync(
                transcript.ChatId,
                $"进展 {index + 1}/{transcript.Messages.Count}：\n{transcript.Messages[index]}",
                markup,
                replyToMessageId: null,
                cancellationToken);
            if (sent is not null)
            {
                expandedIds.Add(sent.MessageId);
            }
        }

        return transcript with
        {
            ExpandedMessageIds = expandedIds,
            ExpandedCount = end
        };
    }

    private static InlineKeyboardMarkup BuildProgressMarkup(string text, string action, string callbackId)
    {
        return new InlineKeyboardMarkup
        {
            InlineKeyboard =
            [
                [
                    new InlineKeyboardButton { Text = text, CallbackData = $"progress|{action}|{callbackId}" }
                ]
            ]
        };
    }

    private static ReplyKeyboardMarkup BuildCommandKeyboard()
    {
        return new ReplyKeyboardMarkup
        {
            Keyboard =
            [
                [Button("/status"), Button("/projects")],
                [Button("/cc"), Button("/help")],
                [Button("/hide_menu")]
            ],
            ResizeKeyboard = true,
            IsPersistent = true
        };
    }

    private static KeyboardButton Button(string text)
    {
        return new KeyboardButton { Text = text };
    }

    private static InlineKeyboardMarkup BuildProgressPageMarkup(string callbackId, bool hasMore)
    {
        List<InlineKeyboardButton> buttons =
        [
            new InlineKeyboardButton { Text = "隐藏", CallbackData = $"progress|hide|{callbackId}" }
        ];
        if (hasMore)
        {
            buttons.Add(new InlineKeyboardButton { Text = "继续展开", CallbackData = $"progress|next|{callbackId}" });
        }

        return new InlineKeyboardMarkup
        {
            InlineKeyboard = [buttons]
        };
    }

    private static async Task TryEditSummaryMarkupAsync(
        TelegramClient client,
        long chatId,
        long messageId,
        string text,
        InlineKeyboardMarkup markup,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.EditHtmlMessageTextAsync(chatId, messageId, text, markup, cancellationToken);
        }
        catch
        {
        }
    }

    private static async Task TryEditMessageTextAsync(
        TelegramClient client,
        long chatId,
        long messageId,
        string text,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.EditMessageTextAsync(chatId, messageId, text, cancellationToken);
        }
        catch
        {
        }
    }

    private static async Task EditOrSendMessageAsync(
        TelegramClient client,
        long chatId,
        long messageId,
        string text,
        InlineKeyboardMarkup markup,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.EditMessageTextAsync(chatId, messageId, text, markup, cancellationToken);
        }
        catch
        {
            await client.SendMessageAsync(chatId, text, markup, cancellationToken);
        }
    }

    private async Task HandleApprovalsAsync(
        TelegramClient client,
        long chatId,
        IReadOnlyList<ApprovalRequest> approvals,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        foreach (ApprovalRequest approval in approvals)
        {
            string announcementKey = BuildApprovalAnnouncementKey(approval);
            if (!_announcedApprovals.TryAdd(announcementKey, 0))
            {
                continue;
            }

            try
            {
                if (await TryAutoApproveAsync(approval, config, cancellationToken))
                {
                    await client.SendMessageAsync(chatId, $"已自动同意类似命令：\n{approval.Command}", cancellationToken);
                    continue;
                }

                await SendApprovalRequestAsync(client, chatId, approval, cancellationToken);
            }
            catch
            {
                _announcedApprovals.TryRemove(announcementKey, out _);
                throw;
            }
        }
    }

    private async Task<bool> TryAutoApproveAsync(
        ApprovalRequest approval,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        ApprovalRule? rule;
        lock (_approvalRules)
        {
            rule = _approvalRules.FirstOrDefault(candidate => candidate.Matches(approval));
        }

        if (rule is null)
        {
            return false;
        }

        using var codex = new CodexAdapter(config);
        await codex.RespondApprovalAsync(approval, "approve", cancellationToken);
        _log.Info($"Auto-approved command by rule: {rule.CommandPrefix}");
        return true;
    }

    private void AddApprovalRule(ApprovalRequest approval)
    {
        string prefix = ApprovalRule.BuildPrefix(approval.Command);
        lock (_approvalRules)
        {
            if (_approvalRules.Any(rule =>
                rule.WorkingDirectory.Equals(approval.WorkingDirectory, StringComparison.OrdinalIgnoreCase)
                && rule.CommandPrefix.Equals(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _approvalRules.Add(new ApprovalRule(approval.WorkingDirectory, prefix, DateTimeOffset.UtcNow.AddHours(8)));
        }

        _log.Info($"Added temporary approval rule: {prefix}");
    }

    private async Task SendApprovalRequestAsync(
        TelegramClient client,
        long chatId,
        ApprovalRequest approval,
        CancellationToken cancellationToken)
    {
        string callbackId = Guid.NewGuid().ToString("N")[..12];
        _approvals[callbackId] = approval;
        var markup = new InlineKeyboardMarkup
        {
            InlineKeyboard =
            [
                [
                    new InlineKeyboardButton { Text = "是", CallbackData = $"approval|approve|{callbackId}" }
                ],
                [
                    new InlineKeyboardButton { Text = "是，且本次会话不再询问", CallbackData = $"approval|always|{callbackId}" }
                ],
                [
                    new InlineKeyboardButton { Text = "否，请告知 Codex 如何调整", CallbackData = $"approval|deny|{callbackId}" }
                ]
            ]
        };

        string targetLabel = approval.Kind.Equals("file", StringComparison.OrdinalIgnoreCase) ? "变更" : "命令";
        string message = string.IsNullOrWhiteSpace(approval.WorkingDirectory)
            ? $"Codex 需要审批：\n{approval.Reason}\n\n{targetLabel}：\n{approval.Command}"
            : $"Codex 需要审批：\n{approval.Reason}\n\n{targetLabel}：\n{approval.Command}\n\n工作目录：\n{approval.WorkingDirectory}";
        await client.SendMessageAsync(chatId, message, markup, cancellationToken);
    }

    private static string FormatApprovalCallbackAnswer(string decision)
    {
        return decision switch
        {
            "approve" => "已同意。",
            "always" => "已同意，本次会话不再询问。",
            "deny" => "已拒绝。",
            _ => "已发送审批结果。"
        };
    }

    private static string FormatApprovalDecisionMessage(string decision, ApprovalRequest approval)
    {
        return decision switch
        {
            "approve" => $"已同意：\n{approval.Command}",
            "always" => $"已同意，本次会话不再询问：\n{approval.Command}",
            "deny" => "已拒绝。你可以继续发送调整要求，我会转给当前 Codex 对话。",
            _ => $"已发送审批结果：{decision}"
        };
    }

    private static string BuildApprovalAnnouncementKey(ApprovalRequest approval)
    {
        return $"{approval.Kind}:{approval.ConversationId}:{approval.Id}";
    }

    private static async Task<string> SafeCodexStatusAsync(AppConfig config, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.Codex.BaseUrl))
        {
            await Task.CompletedTask;
            return CodexAdapter.DescribeControlState(config);
        }

        try
        {
            using var codex = new CodexAdapter(config);
            return await codex.CheckStatusAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return $"Codex 连接未就绪：{ex.Message}";
        }
    }

    private async Task ListProjectsAsync(
        TelegramClient client,
        long chatId,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        using var codex = new CodexAdapter(config);
        SelectionCatalog catalog = await codex.GetSelectionCatalogAsync(cancellationToken);
        _stateStore.SetSelectionCatalog(chatId, catalog);
        InlineKeyboardMarkup? markup = catalog.Projects.Count == 0
            ? null
            : BuildProjectSelectionMarkup(catalog, _stateStore.GetBinding(chatId));
        await client.SendMessageAsync(chatId, FormatProjectsPrompt(catalog), markup, cancellationToken);
    }

    private async Task ListThreadsAsync(
        TelegramClient client,
        long chatId,
        string[] parts,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        string? projectId = parts.Length >= 2 ? parts[1] : _stateStore.GetBinding(chatId)?.ProjectId;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            await client.SendMessageAsync(chatId, "用法：/threads <项目编号>", cancellationToken);
            return;
        }

        SelectionCatalog? catalog = _stateStore.GetSelectionCatalog(chatId);
        ProjectSelection? selectedProject = ResolveProject(catalog, projectId);
        if (selectedProject is not null)
        {
            await client.SendMessageAsync(chatId, FormatProjectThreads(selectedProject), cancellationToken);
            return;
        }

        using var codex = new CodexAdapter(config);
        await client.SendMessageAsync(chatId, await codex.GetThreadsTextAsync(projectId, cancellationToken), cancellationToken);
    }

    private async Task UseThreadAsync(TelegramClient client, long chatId, string[] parts, CancellationToken cancellationToken)
    {
        if (parts.Length < 3)
        {
            await client.SendMessageAsync(chatId, "用法：/use <项目编号> <对话编号>", cancellationToken);
            return;
        }

        SelectionCatalog? catalog = _stateStore.GetSelectionCatalog(chatId);
        ProjectSelection? project = ResolveProject(catalog, parts[1]);
        ThreadSelection? thread = ResolveThread(project, parts[2]);
        if (project is null || thread is null)
        {
            await client.SendMessageAsync(chatId, "没有找到这个编号。请先发送 /projects 刷新列表，再用 /use <项目编号> <对话编号>。", cancellationToken);
            return;
        }

        _stateStore.SetBinding(chatId, project.Id, thread.Id);
        await ResetDesktopMirrorBaselineAsync(client, chatId, thread.Id, project.Id, markActive: false, cancellationToken);
        await client.SendMessageAsync(chatId, $"已切换：{project.Name} / {thread.Title}", cancellationToken);
    }

    private async Task NewThreadAsync(
        TelegramClient client,
        long chatId,
        string[] parts,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2)
        {
            await client.SendMessageAsync(chatId, "用法：/new <项目编号> [标题]", cancellationToken);
            return;
        }

        string title = parts.Length >= 3 ? string.Join(' ', parts.Skip(2)) : $"Telegram {DateTime.Now:yyyy-MM-dd HH:mm}";
        using var codex = new CodexAdapter(config);
        await client.SendMessageAsync(chatId, await codex.CreateThreadAsync(parts[1], title, cancellationToken), cancellationToken);
    }

    private async Task SendExplicitFileAsync(
        TelegramClient client,
        long chatId,
        string[] parts,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2)
        {
            await client.SendMessageAsync(chatId, "用法：/send <工作区相对路径>", cancellationToken);
            return;
        }

        await SendResolvedFileAsync(client, chatId, string.Join(' ', parts.Skip(1)), config, cancellationToken);
    }

    private async Task ListCcSwitchProvidersAsync(
        TelegramClient client,
        long chatId,
        CancellationToken cancellationToken)
    {
        CcSwitchCatalog catalog = _ccSwitch.LoadCodexProviders();
        if (catalog.Providers.Count == 0)
        {
            await client.SendMessageAsync(chatId, "cc-switch 中没有找到 Codex 代理。", cancellationToken);
            return;
        }

        await client.SendMessageAsync(
            chatId,
            FormatCcSwitchProviders(catalog),
            BuildCcSwitchProviderMarkup(catalog),
            cancellationToken);
    }

    private async Task SwitchCcProviderAsync(
        TelegramClient client,
        long chatId,
        string[] parts,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2 || !int.TryParse(parts[1], out int number))
        {
            await client.SendMessageAsync(chatId, "用法：/ccuse <编号>", cancellationToken);
            return;
        }

        string result = await SwitchCcProviderAsync(number, cancellationToken);
        await client.SendMessageAsync(chatId, result, cancellationToken);
    }

    private async Task<string> SwitchCcProviderAsync(int number, CancellationToken cancellationToken)
    {
        CcSwitchStopResult ccSwitchStop = await _ccSwitchRestarter.StopAsync(cancellationToken);
        CcSwitchProvider provider = _ccSwitch.SwitchCodexProvider(number);
        CcSwitchStartResult ccSwitchStart = await _ccSwitchRestarter.StartAsync(ccSwitchStop.ExecutablePath, cancellationToken);
        CodexRestartResult codexRestart = await _codexRestarter.RestartAsync(cancellationToken);
        return $"已切换 cc-switch Codex 代理：{provider.Name}\n{FormatCcSwitchRefreshMessage(ccSwitchStop, ccSwitchStart)}\n{codexRestart.Message}";
    }

    private static string FormatCcSwitchRefreshMessage(CcSwitchStopResult stop, CcSwitchStartResult start)
    {
        if (!start.Started)
        {
            return start.Message;
        }

        return $"已刷新 cc-switch 图形界面，关闭 {stop.Stopped}/{stop.Total} 个旧进程。";
    }

    private static async Task SendResolvedFileAsync(
        TelegramClient client,
        long chatId,
        string path,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        string resolved = FileSendPolicy.ResolveAllowedFile(
            config.Files.WorkspaceRoot,
            path,
            config.Files.MaxSendBytes);
        await client.SendDocumentAsync(chatId, resolved, cancellationToken);
    }

    private async Task SendReferencedFilesAsync(
        TelegramClient client,
        long chatId,
        CodexMessageResult result,
        ChatBinding binding,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        List<string> candidates = result.Files
            .Concat(FileSendPolicy.ExtractFileReferences(result.Text))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var sent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in candidates)
        {
            try
            {
                string resolved = FileSendPolicy.ResolveAllowedFile(
                    [binding.ProjectId, config.Files.WorkspaceRoot],
                    candidate,
                    config.Files.MaxSendBytes);
                if (!sent.Add(resolved))
                {
                    continue;
                }

                await client.SendDocumentAsync(chatId, resolved, cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Skipped referenced file '{candidate}': {ex.Message}");
            }
        }
    }

    private static bool IsAllowedUser(AppConfig config, long userId)
    {
        return long.TryParse(config.Telegram.AllowedUserId, out long allowedUserId) && allowedUserId == userId;
    }

    private async Task<string> FormatBindingStatusAsync(long chatId, AppConfig config, CancellationToken cancellationToken)
    {
        ChatBinding? binding = _stateStore.GetBinding(chatId);
        if (binding is null)
        {
            return "当前对话：未选择";
        }

        SelectionCatalog? catalog = _stateStore.GetSelectionCatalog(chatId);
        ProjectSelection? project = catalog?.Projects.FirstOrDefault(candidate =>
            candidate.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase));

        try
        {
            using var codex = new CodexAdapter(config);
            catalog = await codex.GetSelectionCatalogAsync(cancellationToken);
            _stateStore.SetSelectionCatalog(chatId, catalog);
            project = catalog.Projects.FirstOrDefault(candidate =>
                candidate.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
        }

        ThreadSelection? thread = project?.Threads.FirstOrDefault(candidate =>
            candidate.Id.Equals(binding.ThreadId, StringComparison.OrdinalIgnoreCase));

        if (project is not null && thread is not null)
        {
            return $"当前对话：{project.Name} / {thread.Title}\n状态：{FormatThreadState(thread)}";
        }

        return $"当前对话：{ShortId(binding.ProjectId)} / {ShortId(binding.ThreadId)}";
    }

    private static string FormatCcSwitchProviders(CcSwitchCatalog catalog)
    {
        var lines = new List<string> { "cc-switch Codex 代理：" };
        foreach (CcSwitchProvider provider in catalog.Providers)
        {
            string marker = provider.IsCurrent ? "当前" : "可选";
            string suffix = string.IsNullOrWhiteSpace(provider.ProviderType) ? "" : $" [{provider.ProviderType}]";
            lines.Add($"{marker} {provider.Number}. {provider.Name}{suffix}");
        }

        lines.Add("点击下方按钮即可切换。");
        return string.Join('\n', lines);
    }

    private static InlineKeyboardMarkup BuildCcSwitchProviderMarkup(CcSwitchCatalog catalog)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        foreach (CcSwitchProvider provider in catalog.Providers)
        {
            string currentPrefix = provider.IsCurrent ? "当前 " : "";
            string suffix = string.IsNullOrWhiteSpace(provider.ProviderType) ? "" : $" [{provider.ProviderType}]";
            rows.Add(
            [
                new InlineKeyboardButton
                {
                    Text = $"{currentPrefix}{provider.Number}. {provider.Name}{suffix}",
                    CallbackData = $"ccuse|{provider.Number}"
                }
            ]);
        }

        return new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private static InlineKeyboardMarkup EmptyInlineKeyboardMarkup()
    {
        return new InlineKeyboardMarkup { InlineKeyboard = [] };
    }

    private static string FormatProjectsPrompt(SelectionCatalog catalog)
    {
        if (catalog.Projects.Count == 0)
        {
            return "还没有捕获到 Codex 对话。请在桌面端打开或聚焦一个对话后再发送 /projects。";
        }

        var lines = new List<string> { "请选择项目：" };
        foreach (ProjectSelection project in catalog.Projects)
        {
            lines.Add($"{project.Number}. {project.Name}");
        }

        lines.Add("点项目按钮查看其中的对话。");
        return string.Join('\n', lines);
    }

    private static InlineKeyboardMarkup BuildProjectSelectionMarkup(SelectionCatalog catalog, ChatBinding? binding)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        foreach (ProjectSelection project in catalog.Projects)
        {
            bool isCurrent = binding is not null
                && project.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase);
            string activePrefix = project.Threads.Any(thread => thread.IsActive) ? "活跃 " : "";
            rows.Add(
            [
                new InlineKeyboardButton
                {
                    Text = $"{(isCurrent ? "当前 " : "")}{activePrefix}{project.Number}. {CompactButtonText(project.Name, 38)}",
                    CallbackData = $"proj|{project.Number}"
                }
            ]);
        }

        return new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private static string FormatThreadSelectionPrompt(ProjectSelection project, ChatBinding? binding)
    {
        if (project.Threads.Count == 0)
        {
            return $"{project.Number}. {project.Name}\n暂无对话。";
        }

        var lines = new List<string> { $"{project.Number}. {project.Name}", "请选择对话：" };
        foreach (ThreadSelection thread in project.Threads)
        {
            bool isCurrent = binding is not null
                && project.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase)
                && thread.Id.Equals(binding.ThreadId, StringComparison.OrdinalIgnoreCase);
            lines.Add($"{(isCurrent ? "当前 " : "")}{FormatThreadState(thread)} {thread.Number}. {thread.Title}");
        }

        return string.Join('\n', lines);
    }

    private static InlineKeyboardMarkup BuildThreadSelectionMarkup(ProjectSelection project, ChatBinding? binding)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        foreach (ThreadSelection thread in project.Threads)
        {
            bool isCurrent = binding is not null
                && project.Id.Equals(binding.ProjectId, StringComparison.OrdinalIgnoreCase)
                && thread.Id.Equals(binding.ThreadId, StringComparison.OrdinalIgnoreCase);
            rows.Add(
            [
                new InlineKeyboardButton
                {
                    Text = $"{(isCurrent ? "当前 " : "")}{FormatThreadState(thread)} {thread.Number}. {CompactButtonText(thread.Title, 40)}",
                    CallbackData = $"thread|{project.Number}|{thread.Number}"
                }
            ]);
        }

        rows.Add(
        [
            new InlineKeyboardButton { Text = "返回项目", CallbackData = "proj|back" }
        ]);
        return new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private static string FormatThreadState(ThreadSelection thread)
    {
        return thread.IsActive ? "活跃" : "历史";
    }

    private static string CompactButtonText(string text, int maxLength)
    {
        string normalized = string.Join(' ', text.Split(default(string[]), StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "(untitled)";
        }

        return normalized.Length <= maxLength ? normalized : $"{normalized[..maxLength]}...";
    }

    private static string ShortId(string value)
    {
        return value.Length <= 12 ? value : value[..12];
    }

    private string FormatWorkStatus(long chatId)
    {
        if (!_chatWork.TryGetValue(chatId, out ChatWorkStatus? status))
        {
            return "Task: 空闲";
        }

        TimeSpan elapsed = DateTimeOffset.Now - status.StartedAt;
        return $"Task: {status.Text}，已运行 {Math.Max(0, (int)elapsed.TotalSeconds)} 秒";
    }

    private const string HelpText = """
PocketAgents 命令：
/status 查看连接和当前选择
/projects 用按钮选择项目和对话
/threads <项目编号> 查看项目下对话
/use <项目编号> <对话编号> 切换对话
/new <项目编号> [标题] 新建对话
/send <路径> 发送工作区文件
/cc 查看并切换 cc-switch Codex 代理
/hide_menu 隐藏常用命令按钮

普通消息和上传的文件会发送到当前选择的 Codex 对话。
""";

    private static string FormatCatalog(SelectionCatalog catalog)
    {
        if (catalog.Projects.Count == 0)
        {
            return "还没有捕获到 Codex 对话。请在桌面端打开或聚焦一个对话后再发送 /projects。";
        }

        var lines = new List<string> { "项目和对话：" };
        foreach (ProjectSelection project in catalog.Projects)
        {
            lines.Add($"{project.Number}. {project.Name}");
            if (project.Threads.Count == 0)
            {
                lines.Add("  (暂无对话)");
                continue;
            }

            foreach (ThreadSelection thread in project.Threads)
            {
                lines.Add($"  {thread.Number}. {thread.Title}");
            }
        }

        lines.Add("使用：/use <项目编号> <对话编号>");
        return string.Join('\n', lines);
    }

    private static string FormatProjectThreads(ProjectSelection project)
    {
        if (project.Threads.Count == 0)
        {
            return $"{project.Number}. {project.Name}\n暂无对话。";
        }

        var lines = new List<string> { $"{project.Number}. {project.Name}" };
        lines.AddRange(project.Threads.Select(thread => $"  {thread.Number}. {thread.Title}"));
        lines.Add("使用：/use <项目编号> <对话编号>");
        return string.Join('\n', lines);
    }

    private static ProjectSelection? ResolveProject(SelectionCatalog? catalog, string token)
    {
        if (catalog is null)
        {
            return null;
        }

        if (int.TryParse(token, out int number))
        {
            return catalog.Projects.FirstOrDefault(project => project.Number == number);
        }

        return catalog.Projects.FirstOrDefault(project =>
            project.Id.Equals(token, StringComparison.OrdinalIgnoreCase)
            || project.Name.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    private static ThreadSelection? ResolveThread(ProjectSelection? project, string token)
    {
        if (project is null)
        {
            return null;
        }

        if (int.TryParse(token, out int number))
        {
            return project.Threads.FirstOrDefault(thread => thread.Number == number);
        }

        return project.Threads.FirstOrDefault(thread =>
            thread.Id.Equals(token, StringComparison.OrdinalIgnoreCase)
            || thread.Title.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task RunTypingIndicatorAsync(TelegramClient client, long chatId, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await client.SendChatActionAsync(chatId, "typing", cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
            }
        }
    }

    private static async Task SafeWaitAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static TelegramIncomingFile SelectIncomingFile(TelegramMessage message)
    {
        if (message.Document is not null)
        {
            return new TelegramIncomingFile(
                message.Document.FileId,
                message.Document.FileName ?? "telegram-file",
                message.Document.FileSize);
        }

        TelegramPhotoSize? photo = message.Photo?
            .OrderByDescending(item => item.Width * item.Height)
            .FirstOrDefault();

        return photo is null
            ? new TelegramIncomingFile("", "telegram-file", null)
            : new TelegramIncomingFile(photo.FileId, $"telegram-photo-{message.MessageId}.jpg", photo.FileSize);
    }

    private static string GetInboxRoot(string? projectRoot, string fallbackRoot)
    {
        string root = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? projectRoot
            : fallbackRoot;
        return Path.Combine(root, ".pocketagents-inbox");
    }

    private static string MakeSafeFileName(string fileName)
    {
        string safe = string.Join('_', fileName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        return string.IsNullOrWhiteSpace(safe) ? $"telegram-file-{DateTime.Now:yyyyMMdd-HHmmss}" : safe;
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        string directory = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(directory, $"{name}-{i}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    public void Dispose()
    {
        Stop();
    }
}

internal sealed record TelegramIncomingFile(string FileId, string FileName, long? FileSize);

internal sealed record ChatWorkStatus(
    string Text,
    DateTimeOffset StartedAt,
    string? ThreadId,
    CancellationTokenSource Stop);

internal sealed class DesktopMirrorState(string lastAssistantKey, HashSet<string> seenProgressKeys)
{
    public object SyncRoot { get; } = new();

    public long ChatId { get; set; }

    public string ThreadId { get; set; } = "";

    public bool PersistenceLoaded { get; set; }

    public string LastAssistantKey { get; set; } = lastAssistantKey;

    public HashSet<string> SeenProgressKeys { get; } = seenProgressKeys;

    public string? SessionPath { get; set; }

    public long LineOffset { get; set; }

    public HashSet<string> SeenTranscriptKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTimeOffset IgnoreTranscriptBefore { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? CurrentTurnStartedAt { get; set; }

    public GitDiffSnapshot? DiffBaseline { get; set; }

    public List<string> ProgressTexts { get; } = [];

    public List<long> ProgressMessageIds { get; } = [];

    public HashSet<string> SentProgressKeys { get; } = new(StringComparer.Ordinal);

    public HashSet<string> SentFinalKeys { get; } = new(StringComparer.Ordinal);

    public string? PendingFinalKey { get; set; }

    public string? PendingFinalText { get; set; }

    public DateTimeOffset? PendingFinalTimestamp { get; set; }

    public long? PendingFinalLineNumber { get; set; }

    public string? LastWarningKey { get; set; }

    public DateTimeOffset? LastWarningAt { get; set; }

    public DateTimeOffset? LastTypingSentAt { get; set; }

    public DateTimeOffset? LastStreamingSeenAt { get; set; }
}

internal sealed record ProgressTranscript(
    long ChatId,
    IReadOnlyList<string> Messages,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<long> ExpandedMessageIds,
    string CollapsedButtonText,
    int ExpandedCount,
    long? SummaryMessageId,
    string SummaryText);

internal sealed record TrackedProgressSnapshot(
    IReadOnlyList<string> Texts,
    IReadOnlyList<long> MessageIds,
    DateTimeOffset? StartedAt,
    GitDiffSnapshot? DiffBaseline);

internal sealed record FileCallback(string Path, DateTimeOffset ExpiresAt);

internal sealed record ApprovalRule(string WorkingDirectory, string CommandPrefix, DateTimeOffset ExpiresAt)
{
    public bool Matches(ApprovalRequest approval)
    {
        return DateTimeOffset.UtcNow <= ExpiresAt
            && WorkingDirectory.Equals(approval.WorkingDirectory, StringComparison.OrdinalIgnoreCase)
            && approval.Command.StartsWith(CommandPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildPrefix(string command)
    {
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(' ', parts.Take(Math.Min(parts.Length, 2)));
    }
}
