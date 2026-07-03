using System.Collections.Concurrent;

namespace PocketCodex.App;

public sealed class TelegramBotService : IDisposable
{
    private readonly ConfigStore _configStore;
    private readonly StateStore _stateStore;
    private readonly AppLog _log;
    private readonly ConcurrentDictionary<string, ApprovalRequest> _approvals = new();
    private readonly List<ApprovalRule> _approvalRules = [];
    private CancellationTokenSource? _stop;
    private Task? _runner;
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
            await client.SendMessageAsync(chatId, "This PocketCodex host is not configured for your Telegram user ID.", cancellationToken);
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

            await ForwardToCodexAsync(client, chatId, text, config, cancellationToken);
            return;
        }

        if (message.Document is not null || message.Photo is { Count: > 0 })
        {
            await HandleIncomingFileAsync(client, chatId, message, config, cancellationToken);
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
                    await client.SendMessageAsync(chatId, HelpText, cancellationToken);
                    break;
                case "/status":
                    ChatBinding? binding = _stateStore.GetBinding(chatId);
                    string status = await SafeCodexStatusAsync(config, cancellationToken);
                    await client.SendMessageAsync(chatId, $"Binding: {FormatBinding(binding)}\n{status}", cancellationToken);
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
                case "/approvaltest":
                case "/testapproval":
                case "/审批测试":
                    await client.SendMessageAsync(chatId, ApprovalTestText, cancellationToken);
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
        try
        {
            thinkingStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            typingTask = RunTypingIndicatorAsync(client, chatId, thinkingStop.Token);

            using var codex = new CodexAdapter(config);
            CodexMessageResult result = await codex.SendMessageAsync(binding.ProjectId, binding.ThreadId, text, cancellationToken);
            thinkingStop.Cancel();
            await SafeWaitAsync(typingTask);

            _stateStore.AddTranscript(chatId, "codex", result.Text);
            await client.SendMessageAsync(chatId, result.Text, cancellationToken);

            foreach (ApprovalRequest approval in result.Approvals)
            {
                if (await TryAutoApproveAsync(approval, config, cancellationToken))
                {
                    await client.SendMessageAsync(chatId, $"Auto-approved similar command:\n{approval.Command}", cancellationToken);
                    continue;
                }

                await SendApprovalRequestAsync(client, chatId, approval, cancellationToken);
            }

            if (FileSendPolicy.LooksLikeSendIntent(text))
            {
                foreach (string file in result.Files)
                {
                    await SendResolvedFileAsync(client, chatId, file, config, cancellationToken);
                }
            }
        }
        catch (CodexControlUnavailableException ex)
        {
            _log.Warn($"Codex forward skipped: {ex.Message}");
            await client.SendMessageAsync(chatId, ex.Message, cancellationToken);
        }
        catch (Exception ex)
        {
            _log.Error($"Codex forward failed: {ex.Message}");
            await client.SendMessageAsync(chatId, $"Codex adapter is not ready: {ex.Message}", cancellationToken);
        }
        finally
        {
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
        await codex.RespondApprovalAsync(
            approval.Id,
            decision == "always" ? "approve" : decision,
            cancellationToken);
        if (decision == "always")
        {
            AddApprovalRule(approval);
        }

        _approvals.TryRemove(approvalId, out _);
        await client.AnswerCallbackQueryAsync(callback.Id, $"Sent: {decision}", cancellationToken);
        if (callback.Message is not null)
        {
            await client.SendMessageAsync(callback.Message.Chat.Id, $"Approval sent: {decision}\n{approval.Command}", cancellationToken);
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
        await codex.RespondApprovalAsync(approval.Id, "approve", cancellationToken);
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
        _approvals[approval.Id] = approval;
        var markup = new InlineKeyboardMarkup
        {
            InlineKeyboard =
            [
                [
                    new InlineKeyboardButton { Text = "是", CallbackData = $"approval|approve|{approval.Id}" },
                    new InlineKeyboardButton { Text = "总是同意类似命令", CallbackData = $"approval|always|{approval.Id}" },
                    new InlineKeyboardButton { Text = "否", CallbackData = $"approval|deny|{approval.Id}" }
                ]
            ]
        };

        string message = $"Codex 需要审批：\n{approval.Reason}\n\n命令：\n{approval.Command}\n\n工作目录：\n{approval.WorkingDirectory}";
        await client.SendMessageAsync(chatId, message, markup, cancellationToken);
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
        await client.SendMessageAsync(chatId, FormatCatalog(catalog), cancellationToken);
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

    private static bool IsAllowedUser(AppConfig config, long userId)
    {
        return long.TryParse(config.Telegram.AllowedUserId, out long allowedUserId) && allowedUserId == userId;
    }

    private static string FormatBinding(ChatBinding? binding)
    {
        return binding is null
            ? "未选择"
            : $"project={binding.ProjectId}, thread={binding.ThreadId}";
    }

    private const string HelpText = """
PocketCodex 命令：
/status 查看连接和当前选择
/projects 刷新项目和对话编号
/threads <项目编号> 查看项目下对话
/use <项目编号> <对话编号> 切换对话
/new <项目编号> [标题] 新建对话
/send <路径> 发送工作区文件
/approvaltest 说明如何测试命令审批

普通消息和上传的文件会发送到当前选择的 Codex 对话。
""";

    private const string ApprovalTestText = """
审批测试方法：
1. 在 Codex 桌面端把当前对话设置为需要审批的模式。
2. Telegram 先发送 /projects，再用 /use <项目编号> <对话编号> 选中这个桌面对话。
3. 发送：请在当前目录创建一个 approval-test.txt 文件，内容写 hello。
4. 如果 IPC 捕获到审批请求，Telegram 会弹出“是 / 总是同意类似命令 / 否”按钮。

当前限制：PocketCodex 目前只能处理 Codex 控制通道返回的 approvals；如果桌面端 IPC 没把审批事件暴露给本客户端，就不会弹按钮。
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
        return Path.Combine(root, ".pocketcodex-inbox");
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
