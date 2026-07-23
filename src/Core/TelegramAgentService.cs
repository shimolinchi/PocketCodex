using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PocketAgents.Core;

public sealed class TelegramAgentService : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly ConfigStore _configStore;
    private readonly StateStore _stateStore;
    private readonly AppLog _log;
    private readonly AgentBackendFactory _backendFactory;
    private readonly ICcSwitchService _ccSwitchService;
    private readonly ICodexModelCatalogService _codexModelCatalogService;
    private readonly ICodexSideConversationService _codexSideConversationService;
    private readonly ITmuxController _tmuxController;
    private readonly HandoffStore? _handoffStore;
    private readonly ConcurrentDictionary<string, Task> _profileTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _profileStops = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BotProfileConfig> _runtimeProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _chatQueues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PendingInteraction> _pendingInteractions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PendingMenu> _pendingMenus = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _pendingSidePrompts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HandoffPromptState> _handoffPrompts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _handoffTyping = new(StringComparer.OrdinalIgnoreCase);
    private long _interactionSequence;
    private long _menuSequence;
    private CancellationTokenSource? _stop;
    private Task? _handoffTask;

    public TelegramAgentService(
        ConfigStore configStore,
        StateStore stateStore,
        AppLog log,
        AgentBackendFactory? backendFactory = null,
        ICcSwitchService? ccSwitchService = null,
        ICodexModelCatalogService? codexModelCatalogService = null,
        ICodexSideConversationService? codexSideConversationService = null,
        ITmuxController? tmuxController = null,
        string? handoffDirectory = null)
    {
        _configStore = configStore;
        _stateStore = stateStore;
        _log = log;
        _backendFactory = backendFactory ?? new AgentBackendFactory();
        _ccSwitchService = ccSwitchService ?? new CcSwitchService();
        _codexModelCatalogService = codexModelCatalogService ?? new CodexModelCatalogService();
        _codexSideConversationService = codexSideConversationService ?? new CodexSideConversationService();
        _tmuxController = tmuxController ?? new TmuxController();
        _handoffStore = string.IsNullOrWhiteSpace(handoffDirectory) ? null : new HandoffStore(handoffDirectory);
    }

    public bool IsRunning => _stop is { IsCancellationRequested: false };

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        _stop = new CancellationTokenSource();
        AppConfig config = _configStore.Snapshot();
        foreach (BotProfileConfig profile in config.BotProfiles.Where(item => item.Enabled))
        {
            StartProfile(profile, config.Proxy, config.Telegram, _stop.Token);
        }

        if (_handoffStore is not null)
        {
            _handoffTask = Task.Run(() => RunHandoffLoopAsync(_stop.Token), CancellationToken.None);
        }

        _log.Info("PocketAgents service started.");
    }

    public async Task RunUntilCancelledAsync(CancellationToken cancellationToken)
    {
        Start();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            await StopAsync();
        }
    }

    public async Task StopAsync()
    {
        if (_stop is null)
        {
            return;
        }

        _stop.Cancel();
        foreach (CancellationTokenSource source in _profileStops.Values)
        {
            source.Cancel();
        }

        try
        {
            await Task.WhenAll(_profileTasks.Values).WaitAsync(TimeSpan.FromSeconds(10));
            if (_handoffTask is not null)
            {
                await _handoffTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch
        {
        }

        foreach (CancellationTokenSource source in _profileStops.Values)
        {
            source.Dispose();
        }

        _profileTasks.Clear();
        _profileStops.Clear();
        _runtimeProfiles.Clear();
        _handoffTask = null;
        _stop.Dispose();
        _stop = null;
        _log.Info("PocketAgents service stopped.");
    }

    private void StartProfile(BotProfileConfig profile, ProxyConfig proxy, TelegramConfig telegram, CancellationToken parentToken)
    {
        EnsureWorkspaceMemoryPolicy(profile.EffectiveWorkspace);
        string profileId = profile.EffectiveId;
        if (string.IsNullOrWhiteSpace(profile.BotToken))
        {
            _log.Warn($"Profile '{profileId}' has no Telegram bot token; skipped.");
            return;
        }

        if (string.IsNullOrWhiteSpace(profile.AllowedUserId))
        {
            _log.Warn($"Profile '{profileId}' has no allowed Telegram user ID; skipped.");
            return;
        }

        if (_stateStore.EnsureTelegramBotIdentity(profileId, profile.BotToken))
        {
            _log.Info($"Profile '{profileId}' Telegram bot identity changed; stale offset, session, and handoff state cleared.");
        }

        CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        _profileStops[profileId] = stop;
        _runtimeProfiles[profileId] = profile;
        _profileTasks[profileId] = Task.Run(() => RunProfileAsync(profile, proxy, telegram, stop.Token), CancellationToken.None);
        _log.Info($"Profile '{profileId}' started for {profile.Agent}.");
    }

    private async Task RunProfileAsync(BotProfileConfig profile, ProxyConfig proxy, TelegramConfig telegram, CancellationToken cancellationToken)
    {
        string profileId = profile.EffectiveId;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var client = new TelegramClient(profile.BotToken, proxy, telegram);
                await client.DeleteWebhookAsync(cancellationToken);
                long offset = _stateStore.GetTelegramOffset(profileId);
                List<TelegramUpdate> updates = await client.GetUpdatesAsync(
                    offset,
                    Math.Clamp(profile.PollTimeoutSeconds, 5, 60),
                    cancellationToken);

                foreach (TelegramUpdate update in updates)
                {
                    _stateStore.SetTelegramOffset(profileId, update.UpdateId + 1);
                    await HandleUpdateAsync(client, profile, proxy, telegram, update, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (TelegramConflictException ex)
            {
                _log.Error($"Profile '{profileId}' stopped: {ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                _log.Error($"Profile '{profileId}' polling failed: {ex.Message}");
                await DelayQuietlyAsync(RetryDelay, cancellationToken);
            }
        }

        _log.Info($"Profile '{profileId}' stopped.");
    }

    private async Task RunHandoffLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            foreach ((string path, HandoffRequest request) in _handoffStore!.ReadPending())
            {
                await ProcessHandoffAsync(path, request, cancellationToken);
            }

            try
            {
                await SyncActiveHandoffsAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"Desktop handoff synchronization failed: {ex.Message}");
            }

            await DelayQuietlyAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    private async Task ProcessHandoffAsync(
        string requestPath,
        HandoffRequest request,
        CancellationToken cancellationToken)
    {
        HandoffResult Failure(string message) => new(request.RequestId, false, message);

        try
        {
            if (string.IsNullOrWhiteSpace(request.RequestId)
                || string.IsNullOrWhiteSpace(request.SessionId)
                || string.IsNullOrWhiteSpace(request.Workspace))
            {
                _handoffStore!.Complete(requestPath, Failure("移交请求缺少 session 或工作空间。"));
                return;
            }

            if (DateTimeOffset.UtcNow - request.RequestedAt > TimeSpan.FromMinutes(10))
            {
                _handoffStore!.Complete(requestPath, Failure("移交请求已经过期。"));
                return;
            }

            string workspace = Path.GetFullPath(request.Workspace);
            if (!Directory.Exists(workspace))
            {
                _handoffStore!.Complete(requestPath, Failure($"工作空间不存在：{workspace}"));
                return;
            }

            if (!_tmuxController.IsAvailable)
            {
                _handoffStore!.Complete(requestPath, Failure("PocketAgents tmux 运行时不可用，请重新运行发布包。"));
                return;
            }

            if (string.IsNullOrWhiteSpace(request.TmuxSession)
                || !await _tmuxController.HasSessionAsync(request.TmuxSession, cancellationToken))
            {
                _handoffStore!.Complete(
                    requestPath,
                    Failure("当前 CLI 不是由 PocketAgents tmux 包装器启动的。请退出本次 CLI 后重新运行 codex 或 claude。"));
                return;
            }

            string transcriptPath = request.TranscriptPath ?? "";
            if (string.IsNullOrWhiteSpace(transcriptPath)
                || !File.Exists(transcriptPath)
                || !Path.GetFileName(transcriptPath).Contains(request.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                _handoffStore!.Complete(requestPath, Failure("没有找到当前 CLI 会话记录，无法开启双向同步。"));
                return;
            }

            AppConfig config = _configStore.Snapshot();
            BotProfileConfig? profile = config.BotProfiles
                .Where(item => item.Enabled
                    && item.Agent == request.Agent
                    && !string.IsNullOrWhiteSpace(item.BotToken)
                    && long.TryParse(item.AllowedUserId, out _))
                .OrderByDescending(item => PathEquals(item.EffectiveWorkspace, workspace))
                .FirstOrDefault();
            if (profile is null)
            {
                _handoffStore!.Complete(
                    requestPath,
                    Failure($"没有找到已启用且配置了 Bot Token 和 Telegram ID 的 {request.Agent} Profile。"));
                return;
            }

            long configuredChatId = long.Parse(profile.AllowedUserId);
            long chatId = _stateStore.GetLastChatId(profile.EffectiveId) ?? configuredChatId;
            profile.Workspace = workspace;
            EnsureWorkspaceMemoryPolicy(workspace);
            _configStore.Save(config);
            if (_runtimeProfiles.TryGetValue(profile.EffectiveId, out BotProfileConfig? runtimeProfile))
            {
                runtimeProfile.Workspace = workspace;
            }

            _stateStore.SetAgentSession(profile.EffectiveId, chatId, request.SessionId);
            _stateStore.SetActiveHandoff(
                profile.EffectiveId,
                chatId,
                new ActiveHandoffBinding(
                    request.SessionId,
                    request.Agent,
                    request.TmuxSession,
                    Path.GetFullPath(transcriptPath),
                    new FileInfo(transcriptPath).Length,
                    null,
                    DateTimeOffset.UtcNow));
            _handoffStore!.Complete(
                requestPath,
                new HandoffResult(request.RequestId, true, "移交成功。", profile.EffectiveId, chatId));
            _log.Info($"Profile '{profile.EffectiveId}' accepted desktop handoff for session '{request.SessionId}'.");
        }
        catch (Exception ex)
        {
            _log.Error($"Desktop handoff failed: {ex.Message}");
            _handoffStore!.Complete(requestPath, Failure($"移交失败：{ex.Message}"));
        }
    }

    private async Task SyncActiveHandoffsAsync(CancellationToken cancellationToken)
    {
        AppConfig config = _configStore.Snapshot();
        foreach ((string profileId, long chatId, ActiveHandoffBinding binding) in _stateStore.GetActiveHandoffs())
        {
            ActiveHandoffBinding currentBinding = binding;
            BotProfileConfig? profile = config.BotProfiles.FirstOrDefault(item =>
                item.Enabled && item.EffectiveId.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                continue;
            }

            string scopedKey = HandoffScopedKey(profileId, chatId);
            using var client = new TelegramClient(profile.BotToken, config.Proxy, config.Telegram);
            await RenewHandoffTypingAsync(client, chatId, scopedKey, cancellationToken);

            if (!File.Exists(currentBinding.TranscriptPath)
                && AgentTranscriptLocator.FindLatest(
                    currentBinding.Agent,
                    profile.EffectiveWorkspace,
                    string.IsNullOrWhiteSpace(currentBinding.SessionId) ? currentBinding.StartedAt : null) is { } discovered)
            {
                currentBinding = currentBinding with
                {
                    SessionId = discovered.SessionId,
                    TranscriptPath = discovered.TranscriptPath,
                    TranscriptOffset = 0
                };
                _stateStore.SetAgentSession(profileId, chatId, discovered.SessionId);
                _stateStore.SetActiveHandoff(profileId, chatId, currentBinding);
            }
            await SyncClaudeTerminalPromptAsync(profile, chatId, currentBinding, config, cancellationToken);
            if (!File.Exists(currentBinding.TranscriptPath))
            {
                continue;
            }

            long fileLength = new FileInfo(currentBinding.TranscriptPath).Length;
            if (fileLength <= currentBinding.TranscriptOffset)
            {
                continue;
            }

            byte[] bytes;
            await using (var stream = new FileStream(
                currentBinding.TranscriptPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Seek(currentBinding.TranscriptOffset, SeekOrigin.Begin);
                bytes = new byte[checked((int)Math.Min(fileLength - currentBinding.TranscriptOffset, 4 * 1024 * 1024))];
                int read = await stream.ReadAsync(bytes, cancellationToken);
                if (read != bytes.Length)
                {
                    Array.Resize(ref bytes, read);
                }
            }

            int lastNewline = Array.LastIndexOf(bytes, (byte)'\n');
            if (lastNewline < 0)
            {
                continue;
            }

            string chunk = System.Text.Encoding.UTF8.GetString(bytes, 0, lastNewline + 1);
            string? pendingPrompt = currentBinding.PendingMobilePrompt;
            foreach (string line in chunk.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                HandoffTranscriptEvent? item = HandoffTranscriptParser.Parse(currentBinding.Agent, line);
                if (item is null)
                {
                    continue;
                }

                if (item.Role == "user" && pendingPrompt is not null && item.Text == pendingPrompt)
                {
                    pendingPrompt = null;
                    continue;
                }

                if (item.Choices is { Count: > 0 } choices)
                {
                    _handoffTyping.TryRemove(scopedKey, out _);
                    string decisionId = Interlocked.Increment(ref _interactionSequence).ToString("x");
                    _pendingInteractions[decisionId] = new PendingInteraction(
                        profile.EffectiveId, chatId, choices, null, currentBinding.TmuxSession);
                    var interaction = new AgentRunEvent(
                        "interaction", item.Text, DateTimeOffset.UtcNow,
                        Choices: choices, RequiresResponse: true);
                    await client.SendMessageAsync(
                        chatId,
                        BuildInteractionText(profile, interaction),
                        BuildInteractionKeyboard(decisionId, choices),
                        cancellationToken);
                    continue;
                }

                if (item.Role == "user")
                {
                    await StartHandoffTypingAsync(client, chatId, scopedKey, cancellationToken);
                }
                else
                {
                    _handoffTyping.TryRemove(scopedKey, out _);
                }
                string message = item.Role == "user" ? $"桌面：\n{item.Text}" : item.Text;
                await SendLongTextAsync(client, chatId, message, cancellationToken);
                _stateStore.AddTranscript(profileId, chatId, $"handoff-{item.Role}", item.Text);
            }

            _stateStore.SetActiveHandoff(
                profileId,
                chatId,
                currentBinding with
                {
                    TranscriptOffset = currentBinding.TranscriptOffset + lastNewline + 1,
                    PendingMobilePrompt = pendingPrompt
                });
        }
    }

    private async Task SyncClaudeTerminalPromptAsync(
        BotProfileConfig profile,
        long chatId,
        ActiveHandoffBinding binding,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (binding.Agent != AgentKind.ClaudeCli)
        {
            return;
        }

        string scopedKey = HandoffScopedKey(profile.EffectiveId, chatId);
        string pane = await _tmuxController.CapturePaneAsync(binding.TmuxSession, cancellationToken);
        (string Prompt, IReadOnlyList<AgentChoice> Choices)? parsed = ParseClaudeTerminalInteraction(pane);
        if (parsed is null)
        {
            if (_handoffPrompts.TryRemove(scopedKey, out HandoffPromptState? stale))
            {
                _pendingInteractions.TryRemove(stale.DecisionId, out _);
            }
            return;
        }

        string fingerprint = $"{parsed.Value.Prompt}\n{string.Join("\n", parsed.Value.Choices.Select(choice => choice.Label))}";
        if (_handoffPrompts.TryGetValue(scopedKey, out HandoffPromptState? existing)
            && existing.Fingerprint == fingerprint)
        {
            return;
        }
        if (existing is not null)
        {
            _pendingInteractions.TryRemove(existing.DecisionId, out _);
        }

        string decisionId = Interlocked.Increment(ref _interactionSequence).ToString("x");
        _handoffPrompts[scopedKey] = new HandoffPromptState(fingerprint, decisionId);
        _pendingInteractions[decisionId] = new PendingInteraction(
            profile.EffectiveId, chatId, parsed.Value.Choices, null, binding.TmuxSession);
        _handoffTyping.TryRemove(scopedKey, out _);
        using var client = new TelegramClient(profile.BotToken, config.Proxy, config.Telegram);
        var interaction = new AgentRunEvent(
            "interaction", parsed.Value.Prompt, DateTimeOffset.UtcNow,
            Choices: parsed.Value.Choices, RequiresResponse: true);
        await client.SendMessageAsync(
            chatId,
            BuildInteractionText(profile, interaction),
            BuildInteractionKeyboard(decisionId, parsed.Value.Choices),
            cancellationToken);
    }

    private static (string Prompt, IReadOnlyList<AgentChoice> Choices)? ParseClaudeTerminalInteraction(string pane)
    {
        string[] lines = pane.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        var options = new List<(int Line, int Number, string Label, bool Selected)>();
        for (int i = 0; i < lines.Length; i++)
        {
            Match match = Regex.Match(lines[i], @"^\s*(?<cursor>[❯>])?\s*(?<number>\d+)\.\s+(?<label>.+?)\s*$");
            if (match.Success && int.TryParse(match.Groups["number"].Value, out int number))
            {
                options.Add((i, number, match.Groups["label"].Value, match.Groups["cursor"].Success));
            }
        }

        int selectedIndex = options.FindLastIndex(item => item.Selected);
        if (selectedIndex < 0)
        {
            return null;
        }

        int first = selectedIndex;
        while (first > 0
            && options[first].Number == options[first - 1].Number + 1
            && options[first].Line - options[first - 1].Line <= 3)
        {
            first--;
        }
        int last = selectedIndex;
        while (last + 1 < options.Count
            && options[last + 1].Number == options[last].Number + 1
            && options[last + 1].Line - options[last].Line <= 3)
        {
            last++;
        }
        if (last - first + 1 < 2)
        {
            return null;
        }

        string prompt = "请选择一个选项";
        for (int i = options[first].Line - 1; i >= Math.Max(0, options[first].Line - 8); i--)
        {
            string candidate = lines[i].Trim();
            if (candidate.Length == 0 || candidate.All(ch => ch is '─' or '━' or '-' or '=')) continue;
            prompt = candidate.TrimStart('●', '❯', '>').Trim();
            break;
        }

        IReadOnlyList<AgentChoice> choices = options.Skip(first).Take(last - first + 1)
            .Select(item => new AgentChoice(item.Label, item.Number.ToString()))
            .ToList();
        return (prompt, choices);
    }

    private static bool PathEquals(string left, string right)
    {
        try
        {
            return Path.GetFullPath(left).Equals(
                Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private async Task HandleUpdateAsync(
        TelegramClient client,
        BotProfileConfig profile,
        ProxyConfig proxy,
        TelegramConfig telegram,
        TelegramUpdate update,
        CancellationToken cancellationToken)
    {
        if (update.Message is not { } message)
        {
            if (update.CallbackQuery is { } callbackQuery)
            {
                await HandleCallbackQueryAsync(client, profile, callbackQuery, cancellationToken);
            }

            return;
        }

        long userId = message.From?.Id ?? 0;
        long chatId = message.Chat.Id;
        if (!IsAllowedUser(profile, userId))
        {
            await client.SendMessageAsync(chatId, "This PocketAgents host is not configured for your Telegram user ID.", cancellationToken);
            _log.Warn($"Profile '{profile.EffectiveId}' rejected Telegram user {userId}.");
            return;
        }

        _stateStore.SetLastChatId(profile.EffectiveId, chatId);

        if (message.Text is { } text)
        {
            string routedText = NormalizeCommandText(text);
            _stateStore.AddTranscript(profile.EffectiveId, chatId, "telegram", routedText);
            if (routedText.StartsWith('/'))
            {
                await HandleCommandAsync(client, profile, proxy, telegram, chatId, routedText, cancellationToken);
                return;
            }

            string sidePromptKey = $"{profile.EffectiveId}:{chatId}";
            if (_pendingSidePrompts.TryRemove(sidePromptKey, out _))
            {
                await StartSideConversationAsync(
                    client,
                    profile,
                    proxy,
                    telegram,
                    chatId,
                    ["/btw", text],
                    cancellationToken);
                return;
            }

            _ = Task.Run(() => RunQueuedChatWorkAsync(
                profile,
                proxy,
                telegram,
                chatId,
                async (workClient, token) => await ForwardToAgentAsync(workClient, profile, chatId, text, forceNewSession: false, token),
                cancellationToken), CancellationToken.None);
            return;
        }

        if (message.Document is not null || message.Photo is { Count: > 0 })
        {
            _ = Task.Run(() => RunQueuedChatWorkAsync(
                profile,
                proxy,
                telegram,
                chatId,
                async (workClient, token) => await HandleIncomingFileAsync(workClient, profile, chatId, message, token),
                cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleCommandAsync(
        TelegramClient client,
        BotProfileConfig profile,
        ProxyConfig proxy,
        TelegramConfig telegram,
        long chatId,
        string text,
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
                    await client.SendMessageAsync(chatId, BuildHelpText(profile), BuildCommandKeyboard(), cancellationToken);
                    break;
                case "/hide_menu":
                case "/hidemenu":
                    await client.SendMessageAsync(chatId, "已隐藏常用命令按钮。", new ReplyKeyboardRemove(), cancellationToken);
                    break;
                case "/status":
                    await SendStatusAsync(client, profile, chatId, cancellationToken);
                    break;
                case "/workspace":
                case "/cd":
                    await SendWorkspaceMenuAsync(client, profile, chatId, profile.EffectiveWorkspace, cancellationToken);
                    break;
                case "/model":
                    await SendModelMenuAsync(client, profile, proxy, chatId, cancellationToken);
                    break;
                case "/approval":
                case "/permissions":
                    await SendApprovalMenuAsync(client, profile, chatId, cancellationToken);
                    break;
                case "/cc":
                case "/ccswitch":
                    if (profile.Agent == AgentKind.CodexDesktop)
                    {
                        await client.SendMessageAsync(chatId, "Codex Desktop 直接使用桌面端/app-server 配置，不经过 cc-switch。", cancellationToken);
                    }
                    else
                    {
                        await SendCcSwitchMenuAsync(client, profile, chatId, cancellationToken);
                    }
                    break;
                case "/memory":
                case "/memories":
                    await SendMemoryMenuAsync(client, profile, chatId, cancellationToken);
                    break;
                case "/terminal":
                case "/terminals":
                    if (profile.Agent == AgentKind.CodexDesktop)
                    {
                        await client.SendMessageAsync(chatId, "Codex Desktop Profile 直接绑定桌面对话，不使用 CLI tmux 终端。请使用 /projects。", cancellationToken);
                    }
                    else
                    {
                        await SendTerminalMenuAsync(client, profile, chatId, cancellationToken);
                    }
                    break;
                case "/diff":
                    await SendDiffAsync(client, profile, chatId, cancellationToken);
                    break;
                case "/btw":
                    await StartSideConversationAsync(client, profile, proxy, telegram, chatId, parts, cancellationToken);
                    break;
                case "/cancel_handoff":
                case "/cancelhandoff":
                    _handoffTyping.TryRemove(HandoffScopedKey(profile.EffectiveId, chatId), out _);
                    if (_stateStore.ClearActiveHandoff(profile.EffectiveId, chatId))
                    {
                        await client.SendMessageAsync(chatId, "已取消桌面终端同步。桌面 CLI 会继续运行。", cancellationToken);
                    }
                    else
                    {
                        await client.SendMessageAsync(chatId, "当前没有正在进行的桌面移交。", cancellationToken);
                    }

                    break;
                case "/new":
                    _stateStore.ClearAgentSession(profile.EffectiveId, chatId);
                    if (parts.Length > 1)
                    {
                        _ = Task.Run(() => RunQueuedChatWorkAsync(
                            profile,
                            proxy,
                            telegram,
                            chatId,
                            async (workClient, token) => await ForwardToAgentAsync(workClient, profile, chatId, string.Join(' ', parts.Skip(1)), forceNewSession: true, token),
                            cancellationToken), CancellationToken.None);
                    }
                    else
                    {
                        await client.SendMessageAsync(chatId, profile.Agent == AgentKind.CodexDesktop
                            ? "已清除当前对话绑定。下一条普通消息会创建新的 Codex Desktop 对话。"
                            : "已清除当前会话绑定。下一条普通消息会创建新的 CLI 会话。", cancellationToken);
                    }

                    break;
                case "/reset":
                    _stateStore.ClearAgentSession(profile.EffectiveId, chatId);
                    await client.SendMessageAsync(chatId, profile.Agent == AgentKind.CodexDesktop
                        ? "已清除当前 chat 的 Codex Desktop 对话绑定。"
                        : "已清除当前 chat 的 CLI 会话绑定。", cancellationToken);
                    break;
                case "/send":
                    await SendExplicitFileAsync(client, profile, chatId, parts, cancellationToken);
                    break;
                case "/projects":
                    if (profile.Agent != AgentKind.CodexDesktop)
                    {
                        await client.SendMessageAsync(chatId, "项目/对话切换只适用于 Codex Desktop Profile。当前 bot 是 CLI 模式。", cancellationToken);
                        break;
                    }

                    await client.SendMessageAsync(
                        chatId,
                        await GetCodexDesktopBackend(profile).GetProjectsTextAsync(profile, cancellationToken),
                        cancellationToken);
                    break;
                case "/threads":
                    if (profile.Agent != AgentKind.CodexDesktop)
                    {
                        await client.SendMessageAsync(chatId, "项目/对话切换只适用于 Codex Desktop Profile。当前 bot 是 CLI 模式。", cancellationToken);
                        break;
                    }

                    if (parts.Length < 2)
                    {
                        await client.SendMessageAsync(chatId, "用法：/threads <项目编号>", cancellationToken);
                        break;
                    }

                    await client.SendMessageAsync(
                        chatId,
                        await GetCodexDesktopBackend(profile).GetThreadsTextAsync(profile, parts[1], cancellationToken),
                        cancellationToken);
                    break;
                case "/use":
                    if (profile.Agent != AgentKind.CodexDesktop)
                    {
                        await client.SendMessageAsync(chatId, "项目/对话切换只适用于 Codex Desktop Profile。当前 bot 是 CLI 模式。", cancellationToken);
                        break;
                    }

                    if (parts.Length < 3)
                    {
                        await client.SendMessageAsync(chatId, "用法：/use <项目编号> <对话编号>", cancellationToken);
                        break;
                    }

                    CodexDesktopSelection selection = await GetCodexDesktopBackend(profile)
                        .ResolveSelectionAsync(profile, parts[1], parts[2], cancellationToken);
                    _stateStore.SetAgentSession(profile.EffectiveId, chatId, selection.ThreadId, selection.ProjectId);
                    await client.SendMessageAsync(
                        chatId,
                        $"已绑定 Codex Desktop 对话：{selection.ProjectName} / {selection.ThreadTitle}\nSession: {selection.ThreadId}",
                        cancellationToken);
                    break;
                case "/ccuse":
                case "/switchcc":
                    await client.SendMessageAsync(chatId, "这个命令只适用于旧版 Codex Desktop 控制通道；当前 Profile 不支持。", cancellationToken);
                    break;
                default:
                    await client.SendMessageAsync(chatId, "未知命令。发送 /help 查看可用命令。", cancellationToken);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Error($"Profile '{profile.EffectiveId}' command failed: {ex.Message}");
            await client.SendMessageAsync(chatId, $"Command failed: {ex.Message}", cancellationToken);
        }
    }

    private async Task RunQueuedChatWorkAsync(
        BotProfileConfig profile,
        ProxyConfig proxy,
        TelegramConfig telegram,
        long chatId,
        Func<TelegramClient, CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        string queueKey = $"{profile.EffectiveId}:{chatId}";
        SemaphoreSlim queue = _chatQueues.GetOrAdd(queueKey, _ => new SemaphoreSlim(1, 1));
        bool queued = queue.CurrentCount == 0;
        if (queued)
        {
            using var queueClient = new TelegramClient(profile.BotToken, proxy, telegram);
            await queueClient.SendMessageAsync(chatId, "当前 CLI 还在处理，已放入队列。", cancellationToken);
        }

        await queue.WaitAsync(cancellationToken);
        try
        {
            using var workClient = new TelegramClient(profile.BotToken, proxy, telegram);
            await work(workClient, cancellationToken);
        }
        catch (Exception ex)
        {
            _log.Error($"Profile '{profile.EffectiveId}' queued work failed: {ex.Message}");
            using var errorClient = new TelegramClient(profile.BotToken, proxy, telegram);
            await errorClient.SendMessageAsync(chatId, $"后台任务失败：{ex.Message}", CancellationToken.None);
        }
        finally
        {
            queue.Release();
        }
    }

    private async Task ForwardToAgentAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        string text,
        bool forceNewSession,
        CancellationToken cancellationToken)
    {
        ActiveHandoffBinding? handoff = forceNewSession
            ? null
            : _stateStore.GetActiveHandoff(profile.EffectiveId, chatId);
        if (handoff is not null)
        {
            if (!await _tmuxController.HasSessionAsync(handoff.TmuxSession, cancellationToken))
            {
                _handoffTyping.TryRemove(HandoffScopedKey(profile.EffectiveId, chatId), out _);
                _stateStore.ClearActiveHandoff(profile.EffectiveId, chatId);
                await client.SendMessageAsync(chatId, "桌面 tmux 会话已经结束，已取消移交。下一条消息将创建普通 CLI 会话。", cancellationToken);
                return;
            }

            _stateStore.SetActiveHandoff(
                profile.EffectiveId,
                chatId,
                handoff with { PendingMobilePrompt = text });
            await StartHandoffTypingAsync(
                client, chatId, HandoffScopedKey(profile.EffectiveId, chatId), cancellationToken);
            await _tmuxController.SendTextAsync(handoff.TmuxSession, text, cancellationToken);
            return;
        }

        IAgentBackend backend = _backendFactory.Get(profile);
        AgentSessionBinding? binding = forceNewSession
            ? null
            : _stateStore.GetAgentSession(profile.EffectiveId, chatId);

        using CancellationTokenSource typingStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task typingTask = RunTypingIndicatorAsync(client, chatId, typingStop.Token);
        AgentRunResult result;
        try
        {
            result = await backend.StartOrResumeAsync(
                profile,
                binding,
                text,
                forceNewSession,
                async (agentEvent, token) => await SendInteractionAndWaitAsync(client, profile, chatId, agentEvent, token),
                cancellationToken);
        }
        finally
        {
            typingStop.Cancel();
            await SafeWaitAsync(typingTask);
        }

        if (!string.IsNullOrWhiteSpace(result.SessionId))
        {
            _stateStore.SetAgentSession(
                profile.EffectiveId,
                chatId,
                result.SessionId,
                profile.Agent == AgentKind.CodexDesktop ? binding?.ProjectId ?? profile.EffectiveWorkspace : null);
        }

        _stateStore.AddTranscript(profile.EffectiveId, chatId, profile.Agent.ToString(), result.Text);
        await client.SendMessageAsync(chatId, result.Text, cancellationToken);

        if (FileSendPolicy.LooksLikeSendIntent(text))
        {
            await SendReferencedFilesAsync(client, profile, chatId, result, cancellationToken);
        }
    }

    private CodexDesktopBackend GetCodexDesktopBackend(BotProfileConfig profile)
    {
        return _backendFactory.Get(profile) as CodexDesktopBackend
            ?? throw new InvalidOperationException("Codex Desktop 后端未注册。");
    }

    private async Task<string?> SendInteractionAndWaitAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        AgentRunEvent agentEvent,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentChoice> choices = agentEvent.Choices ?? [];
        if (!agentEvent.RequiresResponse || choices.Count == 0)
        {
            await client.SendMessageAsync(chatId, agentEvent.Text, cancellationToken);
            return null;
        }

        string decisionId = Interlocked.Increment(ref _interactionSequence).ToString("x");
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingInteraction(profile.EffectiveId, chatId, choices, completion, null);
        _pendingInteractions[decisionId] = pending;

        try
        {
            await client.SendMessageAsync(
                chatId,
                BuildInteractionText(profile, agentEvent),
                BuildInteractionKeyboard(decisionId, choices),
                cancellationToken);

            using CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            return await completion.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _pendingInteractions.TryRemove(decisionId, out _);
        }
    }

    private async Task HandleCallbackQueryAsync(
        TelegramClient client,
        BotProfileConfig profile,
        TelegramCallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        long userId = callbackQuery.From.Id;
        long chatId = callbackQuery.Message?.Chat.Id ?? 0;
        if (!IsAllowedUser(profile, userId))
        {
            await client.AnswerCallbackQueryAsync(callbackQuery.Id, "没有权限", cancellationToken);
            _log.Warn($"Profile '{profile.EffectiveId}' rejected Telegram callback user {userId}.");
            return;
        }

        _stateStore.SetLastChatId(profile.EffectiveId, chatId);

        if (callbackQuery.Data?.StartsWith("pm:", StringComparison.Ordinal) == true)
        {
            try
            {
                await HandleMenuCallbackAsync(client, profile, callbackQuery, chatId, cancellationToken);
            }
            catch (Exception ex)
            {
                _log.Error($"Profile '{profile.EffectiveId}' menu failed: {ex.Message}");
                await client.AnswerCallbackQueryAsync(callbackQuery.Id, "应用失败", cancellationToken);
                await client.SendMessageAsync(chatId, $"操作失败：{ex.Message}", cancellationToken);
            }
            return;
        }

        if (callbackQuery.Data?.StartsWith("ptd:", StringComparison.Ordinal) == true)
        {
            try
            {
                await HandleTerminalDeleteCallbackAsync(client, profile, callbackQuery, chatId, cancellationToken);
            }
            catch (Exception ex)
            {
                _log.Error($"Profile '{profile.EffectiveId}' terminal deletion failed: {ex.Message}");
                await client.AnswerCallbackQueryAsync(callbackQuery.Id, "关闭失败", cancellationToken);
                await client.SendMessageAsync(chatId, $"关闭终端失败：{ex.Message}", cancellationToken);
            }
            return;
        }

        if (callbackQuery.Data?.StartsWith("pc:", StringComparison.Ordinal) == true)
        {
            string command = callbackQuery.Data[3..];
            await client.AnswerCallbackQueryAsync(callbackQuery.Id, "", cancellationToken);
            await HandleCommandAsync(client, profile, _configStore.Snapshot().Proxy, _configStore.Snapshot().Telegram, chatId, command, cancellationToken);
            return;
        }

        if (!TryParseInteractionCallback(callbackQuery.Data, out string decisionId, out int choiceIndex)
            || !_pendingInteractions.TryGetValue(decisionId, out PendingInteraction? pending)
            || !pending.ProfileId.Equals(profile.EffectiveId, StringComparison.OrdinalIgnoreCase)
            || pending.ChatId != chatId
            || choiceIndex < 0
            || choiceIndex >= pending.Choices.Count)
        {
            await client.AnswerCallbackQueryAsync(callbackQuery.Id, "这个选择已过期", cancellationToken);
            return;
        }

        AgentChoice choice = pending.Choices[choiceIndex];
        if (pending.TmuxSession is not null)
        {
            _pendingInteractions.TryRemove(decisionId, out _);
            await _tmuxController.SelectChoiceAsync(pending.TmuxSession, choiceIndex, cancellationToken);
        }
        else
        {
            pending.Completion?.TrySetResult(choice.Value);
        }
        await client.AnswerCallbackQueryAsync(callbackQuery.Id, $"已选择：{choice.Label}", cancellationToken);
        await client.SendMessageAsync(chatId, $"已选择：{choice.Label}", cancellationToken);
    }

    private async Task HandleMenuCallbackAsync(
        TelegramClient client,
        BotProfileConfig profile,
        TelegramCallbackQuery callbackQuery,
        long chatId,
        CancellationToken cancellationToken)
    {
        if (!TryParseMenuCallback(callbackQuery.Data, out string menuId, out int choiceIndex)
            || !_pendingMenus.TryRemove(menuId, out PendingMenu? menu)
            || !menu.ProfileId.Equals(profile.EffectiveId, StringComparison.OrdinalIgnoreCase)
            || menu.ChatId != chatId
            || choiceIndex < 0
            || choiceIndex >= menu.Choices.Count)
        {
            await client.AnswerCallbackQueryAsync(callbackQuery.Id, "这个菜单已过期", cancellationToken);
            return;
        }

        MenuChoice choice = menu.Choices[choiceIndex];
        switch (menu.Kind)
        {
            case MenuKind.Workspace:
                if (choice.Value.StartsWith("browse:", StringComparison.Ordinal))
                {
                    string path = choice.Value["browse:".Length..];
                    await client.AnswerCallbackQueryAsync(callbackQuery.Id, choice.Label, cancellationToken);
                    await SendWorkspaceMenuAsync(client, profile, chatId, path, cancellationToken);
                    return;
                }

                string workspace = choice.Value["confirm:".Length..];
                EnsureWorkspaceMemoryPolicy(workspace);
                SaveProfileChanges(profile, item => item.Workspace = workspace);
                _stateStore.ClearAgentSession(profile.EffectiveId, chatId);
                await CompleteMenuSelectionAsync(client, callbackQuery.Id, chatId, $"工作空间已切换：\n{workspace}", cancellationToken);
                return;

            case MenuKind.Model:
                SaveProfileChanges(profile, item => item.Model = choice.Value);
                await CompleteMenuSelectionAsync(
                    client,
                    callbackQuery.Id,
                    chatId,
                    $"模型已切换：{(string.IsNullOrWhiteSpace(choice.Value) ? "CLI 默认" : choice.Value)}",
                    cancellationToken);
                return;

            case MenuKind.Approval:
                string[] approval = choice.Value.Split('|');
                if (profile.Agent == AgentKind.ClaudeCli
                    && _stateStore.GetActiveHandoff(profile.EffectiveId, chatId) is { } approvalHandoff)
                {
                    await _tmuxController.SetClaudePermissionModeAsync(
                        approvalHandoff.TmuxSession,
                        approval[0],
                        cancellationToken);
                }
                SaveProfileChanges(profile, item =>
                {
                    item.ApprovalPolicy = approval[0];
                    if (approval.Length > 1 && !string.IsNullOrWhiteSpace(approval[1]))
                    {
                        item.SandboxMode = approval[1];
                    }
                    item.DangerousBypass = approval.Length > 2 && bool.Parse(approval[2]);
                });
                await CompleteMenuSelectionAsync(client, callbackQuery.Id, chatId, $"审批模式已切换：{choice.Label}", cancellationToken);
                return;

            case MenuKind.CcSwitch:
                CcSwitchProvider provider = _ccSwitchService.SwitchProvider(profile.Agent, choice.Value);
                SaveProfileChanges(profile, item => item.Model = "");
                _stateStore.ClearAgentSession(profile.EffectiveId, chatId);
                await CompleteMenuSelectionAsync(client, callbackQuery.Id, chatId, $"cc-switch 已切换：{provider.Name}", cancellationToken);
                return;

            case MenuKind.Memory:
                await client.AnswerCallbackQueryAsync(callbackQuery.Id, choice.Label, cancellationToken);
                if (choice.Value == "read")
                {
                    await ReadMemoryAsync(client, profile, chatId, cancellationToken);
                }
                else
                {
                    AppConfig config = _configStore.Snapshot();
                    await SaveMemoryAsync(client, profile, config.Proxy, config.Telegram, chatId, cancellationToken);
                }
                return;

            case MenuKind.Terminal:
                if (choice.Value == "new")
                {
                    await StartTerminalAsync(client, profile, callbackQuery.Id, chatId, cancellationToken);
                    return;
                }
                if (choice.Value == "delete-menu")
                {
                    await client.AnswerCallbackQueryAsync(callbackQuery.Id, "选择要关闭的终端", cancellationToken);
                    await SendTerminalDeleteMenuAsync(client, profile, chatId, cancellationToken);
                    return;
                }
                await SwitchTerminalAsync(client, profile, callbackQuery.Id, chatId, choice.Value, cancellationToken);
                return;

            case MenuKind.TerminalDelete:
                await DeleteTerminalAsync(client, profile, callbackQuery.Id, chatId, choice.Value, cancellationToken);
                return;
        }
    }

    private async Task HandleTerminalDeleteCallbackAsync(
        TelegramClient client,
        BotProfileConfig profile,
        TelegramCallbackQuery callbackQuery,
        long chatId,
        CancellationToken cancellationToken)
    {
        if (!TryParseTerminalDeleteCallback(callbackQuery.Data, out string menuId, out int choiceIndex)
            || !_pendingMenus.TryRemove(menuId, out PendingMenu? menu)
            || menu.Kind != MenuKind.Terminal
            || !menu.ProfileId.Equals(profile.EffectiveId, StringComparison.OrdinalIgnoreCase)
            || menu.ChatId != chatId
            || choiceIndex < 0
            || choiceIndex >= menu.Choices.Count
            || menu.Choices[choiceIndex].Value == "new")
        {
            await client.AnswerCallbackQueryAsync(callbackQuery.Id, "这个终端菜单已过期", cancellationToken);
            return;
        }

        string sessionName = menu.Choices[choiceIndex].Value;
        await DeleteTerminalAsync(client, profile, callbackQuery.Id, chatId, sessionName, cancellationToken);
    }

    private async Task DeleteTerminalAsync(
        TelegramClient client,
        BotProfileConfig profile,
        string callbackId,
        long chatId,
        string sessionName,
        CancellationToken cancellationToken)
    {
        await _tmuxController.KillSessionAsync(sessionName, cancellationToken);
        foreach ((string boundProfile, long boundChat, ActiveHandoffBinding binding) in _stateStore.GetActiveHandoffs()
                     .Where(item => item.Binding.TmuxSession == sessionName))
        {
            _stateStore.ClearActiveHandoff(boundProfile, boundChat);
            _stateStore.ClearAgentSession(boundProfile, boundChat);
        }
        await client.AnswerCallbackQueryAsync(callbackId, "已关闭", cancellationToken);
        await client.SendMessageAsync(chatId, $"已关闭终端：{sessionName}", cancellationToken);
        await SendTerminalMenuAsync(client, profile, chatId, cancellationToken);
    }

    private async Task SendTerminalMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        string prefix = profile.Agent == AgentKind.CodexCli ? "pocketagents-codex-" : "pocketagents-claude-";
        IReadOnlyList<TmuxSessionInfo> sessions = (await _tmuxController.ListSessionsAsync(cancellationToken))
            .Where(item => item.SessionName.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();
        ActiveHandoffBinding? current = _stateStore.GetActiveHandoff(profile.EffectiveId, chatId);
        var choices = sessions.Select(item => new MenuChoice(
            $"{(current?.TmuxSession == item.SessionName ? "● " : "")}{SummarizeTerminalWorkspace(item.Workspace)}｜{item.SessionName[^Math.Min(10, item.SessionName.Length)..]}",
            item.SessionName)).ToList();
        choices.Add(new MenuChoice("＋ 新建终端", "new"));
        if (sessions.Count > 0)
        {
            choices.Add(new MenuChoice("删除终端", "delete-menu"));
        }
        await SendMenuAsync(
            client, profile, chatId, MenuKind.Terminal,
            $"选择 {profile.Agent} 桌面终端\n当前：{current?.TmuxSession ?? "未绑定"}",
            choices, cancellationToken, onePerRow: true);
    }

    private async Task SendTerminalDeleteMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        string prefix = profile.Agent == AgentKind.CodexCli ? "pocketagents-codex-" : "pocketagents-claude-";
        IReadOnlyList<MenuChoice> choices = (await _tmuxController.ListSessionsAsync(cancellationToken))
            .Where(item => item.SessionName.StartsWith(prefix, StringComparison.Ordinal))
            .Select(item => new MenuChoice($"删 {SummarizeTerminalWorkspace(item.Workspace)}", item.SessionName))
            .ToList();
        if (choices.Count == 0)
        {
            await client.SendMessageAsync(chatId, "当前没有可以关闭的终端。", cancellationToken);
            return;
        }
        await SendMenuAsync(
            client, profile, chatId, MenuKind.TerminalDelete,
            "选择要关闭的终端", choices, cancellationToken, onePerRow: true);
    }

    private static string SummarizeTerminalWorkspace(string workspace)
    {
        string full = Path.GetFullPath(workspace);
        string[] parts = full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => full,
            1 => $"../{parts[0]}",
            _ => $"../{parts[^2]}/{parts[^1]}"
        };
    }

    private async Task StartTerminalAsync(
        TelegramClient client,
        BotProfileConfig profile,
        string callbackId,
        long chatId,
        CancellationToken cancellationToken)
    {
        if (profile.Agent == AgentKind.CodexDesktop)
        {
            throw new InvalidOperationException("Codex Desktop Profile 不使用 CLI tmux 终端，请使用 /projects 选择桌面对话。");
        }

        string workspace = Path.GetFullPath(profile.EffectiveWorkspace);
        EnsureWorkspaceMemoryPolicy(workspace);
        string agentName = profile.Agent == AgentKind.CodexCli ? "codex" : "claude";
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string sessionName = $"pocketagents-{agentName}-{suffix}";
        await _tmuxController.StartSessionAsync(sessionName, workspace, profile.Agent, cancellationToken);
        _stateStore.ClearAgentSession(profile.EffectiveId, chatId);
        _stateStore.SetActiveHandoff(profile.EffectiveId, chatId, new ActiveHandoffBinding(
            "", profile.Agent, sessionName, "", 0, null, DateTimeOffset.UtcNow));
        await CompleteMenuSelectionAsync(
            client, callbackId, chatId,
            $"已新建并切换到 {profile.Agent} 终端。\n工作空间：{workspace}\n下一条消息将直接发送到新终端。",
            cancellationToken);
    }

    private async Task SwitchTerminalAsync(
        TelegramClient client,
        BotProfileConfig profile,
        string callbackId,
        long chatId,
        string sessionName,
        CancellationToken cancellationToken)
    {
        string prefix = profile.Agent == AgentKind.CodexCli ? "pocketagents-codex-" : "pocketagents-claude-";
        TmuxSessionInfo? terminal = (await _tmuxController.ListSessionsAsync(cancellationToken))
            .FirstOrDefault(item => item.SessionName == sessionName && item.SessionName.StartsWith(prefix, StringComparison.Ordinal));
        if (terminal is null)
        {
            throw new InvalidOperationException("所选终端已经结束或不属于当前机器人。 ");
        }

        ActiveHandoffBinding? known = _stateStore.GetActiveHandoffs()
            .Where(item => item.Binding.Agent == profile.Agent && item.Binding.TmuxSession == sessionName)
            .Select(item => item.Binding)
            .FirstOrDefault();
        (string SessionId, string TranscriptPath)? located = known is null
            ? AgentTranscriptLocator.FindLatest(profile.Agent, terminal.Workspace)
            : (known.SessionId, known.TranscriptPath);
        if (located is null || !File.Exists(located.Value.TranscriptPath))
        {
            throw new InvalidOperationException("找到了终端，但还没有找到对应的 CLI 会话记录。请先在该终端发送一条消息后重试。");
        }

        EnsureWorkspaceMemoryPolicy(terminal.Workspace);
        SaveProfileChanges(profile, item => item.Workspace = terminal.Workspace);
        string promptKey = $"{profile.EffectiveId}:{chatId}";
        if (_handoffPrompts.TryRemove(promptKey, out HandoffPromptState? oldPrompt))
        {
            _pendingInteractions.TryRemove(oldPrompt.DecisionId, out _);
        }
        _stateStore.SetAgentSession(profile.EffectiveId, chatId, located.Value.SessionId);
        _stateStore.SetActiveHandoff(profile.EffectiveId, chatId, new ActiveHandoffBinding(
            located.Value.SessionId,
            profile.Agent,
            sessionName,
            located.Value.TranscriptPath,
            new FileInfo(located.Value.TranscriptPath).Length,
            null,
            DateTimeOffset.UtcNow));
        await CompleteMenuSelectionAsync(
            client, callbackId, chatId,
            $"已切换桌面终端：\n{terminal.Workspace}\n{sessionName}", cancellationToken);
    }

    private static async Task CompleteMenuSelectionAsync(
        TelegramClient client,
        string callbackId,
        long chatId,
        string message,
        CancellationToken cancellationToken)
    {
        await client.AnswerCallbackQueryAsync(callbackId, "已应用", cancellationToken);
        await client.SendMessageAsync(chatId, message, cancellationToken);
    }

    private async Task SendWorkspaceMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        string requestedPath,
        CancellationToken cancellationToken)
    {
        string current = Path.GetFullPath(requestedPath);
        if (!Directory.Exists(current))
        {
            throw new DirectoryNotFoundException($"目录不存在：{current}");
        }

        var choices = new List<MenuChoice>();
        DirectoryInfo? parent = Directory.GetParent(current);
        if (parent is not null)
        {
            choices.Add(new MenuChoice("⬆ 上一级", $"browse:{parent.FullName}"));
        }

        foreach (string directory in Directory.EnumerateDirectories(current)
                     .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                     .Take(12))
        {
            choices.Add(new MenuChoice($"📁 {Path.GetFileName(directory)}", $"browse:{Path.GetFullPath(directory)}"));
        }

        choices.Add(new MenuChoice("✓ 确认当前目录", $"confirm:{current}"));
        await SendMenuAsync(client, profile, chatId, MenuKind.Workspace, $"选择工作空间\n当前目录：{current}", choices, cancellationToken);
    }

    private async Task SendModelMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        ProxyConfig proxy,
        long chatId,
        CancellationToken cancellationToken)
    {
        string current = string.IsNullOrWhiteSpace(profile.Model) ? "CLI 默认" : profile.Model;
        if (profile.Agent is AgentKind.CodexCli or AgentKind.CodexDesktop)
        {
            IReadOnlyList<CodexModelCatalogItem> codexModels =
                await _codexModelCatalogService.LoadModelsAsync(profile, proxy, cancellationToken);
            if (codexModels.Count == 0)
            {
                await client.SendMessageAsync(chatId, "Codex 没有返回可用模型。", cancellationToken);
                return;
            }

            var codexChoices = codexModels
                .Select(model => new MenuChoice(
                    $"{(model.IsDefault ? "● " : "")}{model.DisplayName}｜{model.Model}",
                    model.Model))
                .ToList();
            await SendMenuAsync(
                client,
                profile,
                chatId,
                MenuKind.Model,
                $"选择 {(profile.Agent == AgentKind.CodexDesktop ? "Codex Desktop" : "Codex CLI")} 模型\n当前：{current}",
                codexChoices,
                cancellationToken);
            return;
        }

        IReadOnlyList<CcSwitchModelMapping> models = _ccSwitchService.LoadModelMappings(profile.Agent);
        if (models.Count == 0)
        {
            await client.SendMessageAsync(chatId, "当前 cc-switch 配置中没有模型映射。", cancellationToken);
            return;
        }

        var choices = models
            .Select(model => new MenuChoice(
                $"角色：{model.Role}｜名称：{model.Name}｜实际请求模型：{model.RequestModel}",
                model.SelectionValue))
            .ToList();
        await SendMenuAsync(
            client,
            profile,
            chatId,
            MenuKind.Model,
            $"选择 {profile.Agent} 模型\n当前：{current}",
            choices,
            cancellationToken);
    }

    private async Task SendApprovalMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MenuChoice> choices = profile.Agent == AgentKind.ClaudeCli
            ?
            [
                new("Manual（逐项确认）", "manual||false"),
                new("Accept Edits", "acceptEdits||false"),
                new("Plan", "plan||false"),
                new("Auto", "auto||false"),
                new("Don't Ask", "dontAsk||false")
            ]
            :
            [
                new("只读", "on-request|read-only|false"),
                new("按需审批", "on-request|workspace-write|false"),
                new("不询问（工作区）", "never|workspace-write|false"),
                new("完全访问", "never|danger-full-access|false")
            ];
        await SendMenuAsync(
            client,
            profile,
            chatId,
            MenuKind.Approval,
            $"选择 {profile.Agent} 审批模式\n当前：{profile.ApprovalPolicy}",
            choices,
            cancellationToken);
    }

    private async Task SendCcSwitchMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        CcSwitchCatalog catalog = _ccSwitchService.LoadProviders(profile.Agent);
        if (catalog.Providers.Count == 0)
        {
            await client.SendMessageAsync(chatId, $"cc-switch 中没有 {profile.Agent} 配置。", cancellationToken);
            return;
        }

        List<MenuChoice> choices = catalog.Providers
            .Select(item => new MenuChoice($"{(item.IsCurrent ? "● " : "")}{item.Name}", item.Id))
            .ToList();
        await SendMenuAsync(client, profile, chatId, MenuKind.CcSwitch, $"选择 {profile.Agent} 的 cc-switch 配置", choices, cancellationToken);
    }

    private async Task SendMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        MenuKind kind,
        string text,
        IReadOnlyList<MenuChoice> choices,
        CancellationToken cancellationToken,
        bool onePerRow = false)
    {
        string menuId = Interlocked.Increment(ref _menuSequence).ToString("x");
        _pendingMenus[menuId] = new PendingMenu(kind, profile.EffectiveId, chatId, choices);
        await client.SendMessageAsync(
            chatId,
            text,
            kind == MenuKind.Terminal
                ? BuildTerminalKeyboard(menuId, choices)
                : BuildMenuKeyboard(menuId, choices, onePerRow: onePerRow || kind == MenuKind.Model),
            cancellationToken);
    }

    private void SaveProfileChanges(BotProfileConfig runtimeProfile, Action<BotProfileConfig> change)
    {
        change(runtimeProfile);
        AppConfig config = _configStore.Snapshot();
        BotProfileConfig stored = config.BotProfiles.First(item =>
            item.EffectiveId.Equals(runtimeProfile.EffectiveId, StringComparison.OrdinalIgnoreCase));
        change(stored);
        _configStore.Save(config);
    }

    private void EnsureWorkspaceMemoryPolicy(string workspace)
    {
        try
        {
            WorkspaceMemoryPolicy.Ensure(workspace);
        }
        catch (Exception ex)
        {
            _log.Warn($"Unable to install unified memory policy in '{workspace}': {ex.Message}");
        }
    }

    private async Task SaveMemoryAsync(
        TelegramClient client,
        BotProfileConfig profile,
        ProxyConfig proxy,
        TelegramConfig telegram,
        long chatId,
        CancellationToken cancellationToken)
    {
        string memoryFile = MemoryFileName(profile);
        string prompt = $"请按统一记忆规范整理记忆：先读取 ~/.pocketagents/MEMORY.md 以及当前工作空间的 MEMORY.md、AGENTS.md、CLAUDE.md。把跨项目长期有效的用户偏好和通用约定合并到 ~/.pocketagents/MEMORY.md；把当前项目的约定、架构决策、验证事实和未完成事项合并到工作空间 MEMORY.md。分别删除失效、已解决、无关和重复内容并压缩措辞，但不要删除重要记忆。不要保存密钥、令牌、完整对话、临时日志、一次性报错或未经验证的猜测。不要把记忆写回 AGENTS.md 或 CLAUDE.md。";
        await client.SendMessageAsync(chatId, $"正在整理并保存到 {memoryFile}...", cancellationToken);
        _ = Task.Run(() => RunQueuedChatWorkAsync(
            profile,
            proxy,
            telegram,
            chatId,
            async (workClient, token) => await ForwardToAgentAsync(workClient, profile, chatId, prompt, forceNewSession: false, token),
            cancellationToken), CancellationToken.None);
    }

    private async Task SendMemoryMenuAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        await SendMenuAsync(
            client,
            profile,
            chatId,
            MenuKind.Memory,
            "记忆：永久记忆 + 当前工作空间记忆",
            [new MenuChoice("读取记忆", "read"), new MenuChoice("保存记忆", "save")],
            cancellationToken);
    }

    private static async Task ReadMemoryAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        var memoryFiles = new (string File, string Path)[]
        {
            ("永久记忆 ~/.pocketagents/MEMORY.md", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pocketagents", "MEMORY.md")),
            ("工作空间 MEMORY.md", Path.Combine(profile.EffectiveWorkspace, "MEMORY.md")),
            ("工作空间 AGENTS.md", Path.Combine(profile.EffectiveWorkspace, "AGENTS.md")),
            ("工作空间 CLAUDE.md", Path.Combine(profile.EffectiveWorkspace, "CLAUDE.md"))
        };
        var existing = memoryFiles
            .Where(item => File.Exists(item.Path))
            .ToList();
        if (existing.Count == 0)
        {
            await client.SendMessageAsync(chatId, "当前没有永久记忆或工作空间记忆。", cancellationToken);
            return;
        }

        foreach ((string memoryFile, string path) in existing)
        {
            string content = (await File.ReadAllTextAsync(path, cancellationToken)).Trim();
            if (content.Length == 0)
            {
                await client.SendMessageAsync(chatId, $"{memoryFile} 目前是空文件。", cancellationToken);
                continue;
            }

            await client.SendMessageAsync(chatId, $"{memoryFile}：", cancellationToken);
            const int chunkSize = 3500;
            for (int offset = 0; offset < content.Length; offset += chunkSize)
            {
                int length = Math.Min(chunkSize, content.Length - offset);
                await client.SendMessageAsync(chatId, content.Substring(offset, length), cancellationToken);
            }
        }
    }

    private static string MemoryFileName(BotProfileConfig profile) => "MEMORY.md";

    private async Task StartSideConversationAsync(
        TelegramClient client,
        BotProfileConfig profile,
        ProxyConfig proxy,
        TelegramConfig telegram,
        long chatId,
        string[] parts,
        CancellationToken cancellationToken)
    {
        if (profile.Agent != AgentKind.CodexCli)
        {
            await client.SendMessageAsync(chatId, "/btw 目前只适用于 Codex CLI。", cancellationToken);
            return;
        }

        if (parts.Length < 2)
        {
            AgentSessionBinding? current = _stateStore.GetAgentSession(profile.EffectiveId, chatId);
            if (string.IsNullOrWhiteSpace(current?.SessionId))
            {
                await client.SendMessageAsync(chatId, "当前没有可 fork 的 Codex 主会话，请先发送一条普通消息。", cancellationToken);
                return;
            }

            _pendingSidePrompts[$"{profile.EffectiveId}:{chatId}"] = true;
            await client.SendMessageAsync(chatId, "请发送侧对话问题。下一条消息将在临时 fork 中处理。", cancellationToken);
            return;
        }

        AgentSessionBinding? binding = _stateStore.GetAgentSession(profile.EffectiveId, chatId);
        if (string.IsNullOrWhiteSpace(binding?.SessionId))
        {
            await client.SendMessageAsync(chatId, "当前没有可 fork 的 Codex 主会话，请先发送一条普通消息。", cancellationToken);
            return;
        }

        string prompt = string.Join(' ', parts.Skip(1));
        string sourceThreadId = binding.SessionId;
        await client.SendMessageAsync(chatId, "正在临时 fork 中处理侧对话...", cancellationToken);
        _ = Task.Run(() => RunQueuedChatWorkAsync(
            profile,
            proxy,
            telegram,
            chatId,
            async (workClient, token) =>
            {
                string result = await _codexSideConversationService.RunAsync(
                    profile,
                    proxy,
                    sourceThreadId,
                    prompt,
                    token);
                await SendLongTextAsync(workClient, chatId, result, token);
            },
            cancellationToken), CancellationToken.None);
    }

    private static async Task SendDiffAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = profile.EffectiveWorkspace,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in new[] { "diff", "--no-ext-diff", "--no-color", "HEAD", "--" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            await client.SendMessageAsync(chatId, $"无法执行 git diff：{ex.Message}", cancellationToken);
            return;
        }

        string output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        string error = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            await client.SendMessageAsync(chatId, $"git diff 执行失败：{error.Trim()}", cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            await client.SendMessageAsync(chatId, "当前工作区没有已跟踪文件差异。", cancellationToken);
            return;
        }

        await client.SendMessageAsync(chatId, "当前工作区差异：", cancellationToken);
        await SendLongTextAsync(client, chatId, output.TrimEnd(), cancellationToken);
    }

    private static async Task SendLongTextAsync(
        TelegramClient client,
        long chatId,
        string content,
        CancellationToken cancellationToken)
    {
        const int chunkSize = 3500;
        for (int offset = 0; offset < content.Length; offset += chunkSize)
        {
            int length = Math.Min(chunkSize, content.Length - offset);
            await client.SendMessageAsync(chatId, content.Substring(offset, length), cancellationToken);
        }
    }

    private async Task HandleIncomingFileAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        TelegramMessage message,
        CancellationToken cancellationToken)
    {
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

        string inboxRoot = FileSendPolicy.GetInboxRoot(profile.EffectiveWorkspace);
        string fileName = FileSendPolicy.MakeSafeFileName(incoming.FileName);
        string destination = FileSendPolicy.GetUniquePath(Path.Combine(inboxRoot, fileName));

        await client.SendMessageAsync(chatId, "收到文件，正在下载并转发给 CLI...", cancellationToken);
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
        _stateStore.AddTranscript(profile.EffectiveId, chatId, "telegram-file", prompt);
        await ForwardToAgentAsync(client, profile, chatId, prompt, forceNewSession: false, cancellationToken);
    }

    private async Task SendStatusAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        CancellationToken cancellationToken)
    {
        IAgentBackend backend = _backendFactory.Get(profile);
        AgentSessionBinding? binding = _stateStore.GetAgentSession(profile.EffectiveId, chatId);
        AgentStatus status = await backend.CheckStatusAsync(profile, binding, cancellationToken);
        string session = string.IsNullOrWhiteSpace(status.SessionId) ? "未绑定" : status.SessionId;
        string model = profile.Agent == AgentKind.CodexDesktop
            ? "Codex Desktop app-server"
            : string.IsNullOrWhiteSpace(profile.Model) ? "CLI 默认" : profile.Model;
        ActiveHandoffBinding? handoff = _stateStore.GetActiveHandoff(profile.EffectiveId, chatId);
        string handoffState = handoff is null ? "未开启" : $"双向同步中 ({handoff.TmuxSession})";
        await client.SendMessageAsync(
            chatId,
            $"Profile: {profile.EffectiveName}\nAgent: {profile.Agent}\nWorkspace: {Path.GetFullPath(profile.EffectiveWorkspace)}\nModel: {model}\nApproval: {profile.ApprovalPolicy}\nSession: {session}\nHandoff: {handoffState}\nStatus: {status.Message}",
            cancellationToken);
    }

    private async Task SendExplicitFileAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        string[] parts,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2)
        {
            await client.SendMessageAsync(chatId, "用法：/send <工作区相对路径>", cancellationToken);
            return;
        }

        string resolved = FileSendPolicy.ResolveAllowedFile(
            profile.EffectiveWorkspace,
            string.Join(' ', parts.Skip(1)),
            49L * 1024 * 1024);
        await client.SendDocumentAsync(chatId, resolved, cancellationToken);
    }

    private async Task SendReferencedFilesAsync(
        TelegramClient client,
        BotProfileConfig profile,
        long chatId,
        AgentRunResult result,
        CancellationToken cancellationToken)
    {
        var sent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in result.ReferencedFiles)
        {
            try
            {
                string resolved = FileSendPolicy.ResolveAllowedFile(
                    profile.EffectiveWorkspace,
                    candidate,
                    49L * 1024 * 1024);
                if (!sent.Add(resolved))
                {
                    continue;
                }

                await client.SendDocumentAsync(chatId, resolved, cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Profile '{profile.EffectiveId}' skipped referenced file '{candidate}': {ex.Message}");
            }
        }
    }

    private static bool IsAllowedUser(BotProfileConfig profile, long userId)
    {
        return long.TryParse(profile.AllowedUserId, out long allowedUserId) && allowedUserId == userId;
    }

    private static string BuildHelpText(BotProfileConfig profile)
    {
        string agentCommands = profile.Agent == AgentKind.ClaudeCli
            ? """
Claude Code 官方常用命令（终端内）：
/model 选择模型
/permissions 管理工具权限
/plan 进入 Plan Mode
/compact 压缩上下文
/clear 开始新对话
/resume 恢复对话
/init 初始化 CLAUDE.md
/memory 管理项目记忆
/context 查看上下文占用
/review 审查 Pull Request
"""
            : profile.Agent == AgentKind.CodexDesktop
            ? """
Codex Desktop：
/projects 查看本机项目
/threads <项目编号> 查看项目对话
/use <项目编号> <对话编号> 绑定桌面对话
"""
            : """
Codex 官方常用命令（终端内）：
/model 选择模型
/permissions 调整审批与沙箱权限
/status 查看模型、审批、目录和上下文
/plan 进入计划模式
/diff 查看工作树差异
/review 审查当前更改
/new 开始新任务
/compact 压缩上下文
/init 生成 AGENTS.md
/memories 管理记忆
""";

        return $"""
PocketAgents 常用命令：
/status 查看当前 CLI、workspace、model 和 session
/workspace 用目录按钮切换工作空间
/cc 用按钮切换 cc-switch 配置
/model 用按钮切换模型
/permissions 用按钮切换审批模式
/memory 读取或保存项目记忆
/terminal 用按钮切换当前桌面终端
/diff 查看当前工作区差异
/btw <问题> 在临时 fork 中开始侧对话
/cancel_handoff 取消桌面终端双向同步

其他命令：
/new [第一条消息] 创建新 CLI 会话
/reset 清除当前 chat 的 session 绑定
/send <路径> 发送工作区文件
/hide_menu 隐藏常用命令按钮

{agentCommands}
当前 profile：{profile.EffectiveName}
当前后端：{profile.Agent}
""";
    }

    private static ReplyKeyboardMarkup BuildCommandKeyboard()
    {
        return new ReplyKeyboardMarkup
        {
            Keyboard =
            [
                [Button("/status"), Button("/workspace"), Button("/terminal")],
                [Button("/cc"), Button("/model"), Button("/permissions")],
                [Button("/memory")]
            ],
            ResizeKeyboard = true,
            IsPersistent = true
        };
    }

    private static string NormalizeCommandText(string text)
    {
        return text.Trim() switch
        {
            "查看状态" => "/status",
            "切换空间" => "/workspace",
            "切换配置" => "/cc",
            "切换模型" => "/model",
            "审批模式" => "/permissions",
            "项目记忆" => "/memory",
            _ => text
        };
    }

    private static KeyboardButton Button(string text)
    {
        return new KeyboardButton { Text = text };
    }

    private static string BuildInteractionText(BotProfileConfig profile, AgentRunEvent agentEvent)
    {
        return $"""
{profile.EffectiveName} 需要你选择：

{agentEvent.Text}
""";
    }

    private static InlineKeyboardMarkup BuildInteractionKeyboard(string decisionId, IReadOnlyList<AgentChoice> choices)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        var current = new List<InlineKeyboardButton>();
        int count = Math.Min(choices.Count, 8);
        for (int i = 0; i < count; i++)
        {
            current.Add(new InlineKeyboardButton
            {
                Text = TrimButtonText(choices[i].Label),
                CallbackData = $"pa:{decisionId}:{i}"
            });

            if (current.Count == 2)
            {
                rows.Add(current);
                current = [];
            }
        }

        if (current.Count > 0)
        {
            rows.Add(current);
        }

        return new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private static InlineKeyboardMarkup BuildMenuKeyboard(
        string menuId,
        IReadOnlyList<MenuChoice> choices,
        bool onePerRow = false)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        int columns = onePerRow ? 1 : 2;
        for (int i = 0; i < choices.Count; i += columns)
        {
            var row = new List<InlineKeyboardButton>();
            for (int j = i; j < Math.Min(i + columns, choices.Count); j++)
            {
                row.Add(new InlineKeyboardButton
                {
                    Text = TrimButtonText(choices[j].Label, onePerRow ? 64 : 32),
                    CallbackData = $"pm:{menuId}:{j}"
                });
            }
            rows.Add(row);
        }

        return new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private static InlineKeyboardMarkup BuildTerminalKeyboard(string menuId, IReadOnlyList<MenuChoice> choices)
    {
        var rows = new List<List<InlineKeyboardButton>>();
        for (int i = 0; i < choices.Count; i++)
        {
            rows.Add(
            [
                new InlineKeyboardButton { Text = TrimButtonText(choices[i].Label, 64), CallbackData = $"pm:{menuId}:{i}" }
            ]);
        }
        return new InlineKeyboardMarkup { InlineKeyboard = rows };
    }

    private static bool TryParseTerminalDeleteCallback(string? data, out string menuId, out int choiceIndex)
    {
        menuId = "";
        choiceIndex = -1;
        if (string.IsNullOrWhiteSpace(data)) return false;
        string[] parts = data.Split(':');
        if (parts.Length != 3 || parts[0] != "ptd") return false;
        menuId = parts[1];
        return int.TryParse(parts[2], out choiceIndex);
    }

    private static bool TryParseMenuCallback(string? data, out string menuId, out int choiceIndex)
    {
        menuId = "";
        choiceIndex = -1;
        if (string.IsNullOrWhiteSpace(data))
        {
            return false;
        }

        string[] parts = data.Split(':');
        if (parts.Length != 3 || parts[0] != "pm")
        {
            return false;
        }

        menuId = parts[1];
        return int.TryParse(parts[2], out choiceIndex);
    }

    private static bool TryParseInteractionCallback(string? data, out string decisionId, out int choiceIndex)
    {
        decisionId = "";
        choiceIndex = -1;
        if (string.IsNullOrWhiteSpace(data))
        {
            return false;
        }

        string[] parts = data.Split(':');
        if (parts.Length != 3 || parts[0] != "pa")
        {
            return false;
        }

        decisionId = parts[1];
        return int.TryParse(parts[2], out choiceIndex);
    }

    private static string TrimButtonText(string text, int maxLength = 32)
    {
        string trimmed = string.IsNullOrWhiteSpace(text) ? "选择" : text.Trim();
        return trimmed.Length <= maxLength ? trimmed : $"{trimmed[..(maxLength - 1)]}…";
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

    private static string HandoffScopedKey(string profileId, long chatId) => $"{profileId}:{chatId}";

    private async Task StartHandoffTypingAsync(
        TelegramClient client,
        long chatId,
        string scopedKey,
        CancellationToken cancellationToken)
    {
        _handoffTyping[scopedKey] = DateTimeOffset.UtcNow.AddSeconds(4);
        try
        {
            await client.SendChatActionAsync(chatId, "typing", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A transient chat-action failure must not block the actual terminal prompt.
        }
    }

    private async Task RenewHandoffTypingAsync(
        TelegramClient client,
        long chatId,
        string scopedKey,
        CancellationToken cancellationToken)
    {
        if (_handoffTyping.TryGetValue(scopedKey, out DateTimeOffset nextSend)
            && nextSend <= DateTimeOffset.UtcNow)
        {
            await StartHandoffTypingAsync(client, chatId, scopedKey, cancellationToken);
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

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }
}

internal sealed record TelegramIncomingFile(string FileId, string FileName, long? FileSize);

internal sealed record HandoffPromptState(string Fingerprint, string DecisionId);

internal sealed record PendingInteraction(
    string ProfileId,
    long ChatId,
    IReadOnlyList<AgentChoice> Choices,
    TaskCompletionSource<string>? Completion,
    string? TmuxSession);

internal enum MenuKind
{
    Workspace,
    Model,
    Approval,
    CcSwitch,
    Memory,
    Terminal,
    TerminalDelete
}

internal sealed record MenuChoice(string Label, string Value);

internal sealed record PendingMenu(
    MenuKind Kind,
    string ProfileId,
    long ChatId,
    IReadOnlyList<MenuChoice> Choices);
