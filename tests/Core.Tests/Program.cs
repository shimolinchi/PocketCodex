using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketAgents.Core;

var tests = new List<(string Name, Func<Task> Run)>
{
    ("ConfigStore migrates legacy telegram config into a codex profile", TestConfigMigrationAsync),
    ("ConfigStore reads string agent profile config", TestStringAgentConfigAsync),
    ("ConfigStore preserves desktop font settings", TestAppearanceConfigRoundTripAsync),
    ("ConfigStore writes clean default Codex and Claude profiles", TestDefaultConfigSerializationAsync),
    ("StateStore scopes sessions and offsets by profile", TestStateScopingAsync),
    ("Codex Desktop backend preserves project/thread bindings", TestCodexDesktopBindingAsync),
    ("StateStore clears bot-scoped state when a profile token changes", TestTelegramBotIdentityChangeAsync),
    ("Workspace memory policy preserves files and installs once", TestWorkspaceMemoryPolicyAsync),
    ("FileSendPolicy blocks workspace escape", TestFilePolicyAsync),
    ("CcSwitchService applies Codex and Claude providers", TestCcSwitchServiceAsync),
    ("Codex model catalog parses app-server model list", TestCodexModelCatalogParserAsync),
    ("CLI backends build cross-platform command arguments", TestCliArgumentPreviewAsync),
    ("CLI backend helpers support Windows command shims", TestWindowsCommandShimHelpers),
    ("CodexCliBackend builds new and resume commands", TestCodexBackendAsync),
    ("ClaudeCliBackend builds resume command", TestClaudeBackendAsync),
    ("CLI backends parse real stream JSON samples", TestRealCliJsonSamplesAsync),
    ("Handoff transcript parser reads Codex and Claude conversations", TestHandoffTranscriptParserAsync),
    ("TelegramAgentService routes two bots to Codex and Claude CLIs", TestTelegramServiceRoutesTwoBotsAsync),
    ("TelegramAgentService enforces allowed users per bot profile", TestTelegramAllowedUsersAreProfileSpecificAsync),
    ("TelegramAgentService sends profile-specific help menus", TestTelegramHelpMenusAreProfileSpecificAsync),
    ("TelegramAgentService offers read and save memory actions", TestTelegramMemoryMenuAsync),
    ("TelegramAgentService /diff returns workspace changes", TestTelegramDiffCommandAsync),
    ("TelegramAgentService /btw preserves the main Codex session", TestTelegramBtwCommandAsync),
    ("TelegramAgentService automatically accepts desktop handoff", TestDesktopHandoffAsync),
    ("TelegramAgentService synchronizes Claude permission mode into active handoff", TestClaudeHandoffPermissionModeAsync),
    ("TelegramAgentService mirrors Claude terminal approval menus", TestClaudeTerminalApprovalMenuAsync),
    ("TelegramAgentService switches only matching desktop terminals", TestTerminalSwitchMenuAsync),
    ("TelegramAgentService applies button-driven profile settings", TestTelegramManagementMenusAsync),
    ("TelegramAgentService /new starts a fresh CLI session", TestTelegramNewCommandStartsFreshSessionAsync),
    ("TelegramAgentService /reset clears only the current profile chat", TestTelegramResetClearsOnlyCurrentProfileChatAsync),
    ("TelegramAgentService /status reports the current profile session", TestTelegramStatusReportsCurrentProfileSessionAsync),
    ("TelegramAgentService sends one final message for Claude stream JSON", TestClaudeStreamJsonSendsSingleFinalMessageAsync),
    ("TelegramAgentService maps CLI interactions to Telegram buttons", TestTelegramButtonsDriveCliInteractionAsync),
    ("TelegramAgentService maps plain CLI prompts to Telegram buttons", TestPlainCliPromptDrivesTelegramButtonsAsync),
    ("TelegramAgentService maps stderr CLI prompts to Telegram buttons", TestStderrCliPromptDrivesTelegramButtonsAsync),
    ("TelegramAgentService maps Claude plan menus to Telegram buttons", TestClaudePlanMenuDrivesTelegramButtonsAsync),
    ("Claude plan parser preserves three choices plus Chat with Claude", TestClaudeFourChoicePlanParserAsync)
};

if (Environment.GetEnvironmentVariable("POCKETAGENTS_REAL_CLI_TEST") == "1")
{
    tests.Add(("TelegramAgentService routes real Codex and Claude CLIs", TestTelegramServiceRoutesRealClisAsync));
}

if (Environment.GetEnvironmentVariable("POCKETAGENTS_REAL_CODEX_DESKTOP_TEST") == "1")
{
    tests.Add(("Codex Desktop backend lists real app-server threads", TestRealCodexDesktopCatalogAsync));
}

foreach ((string name, Func<Task> run) in tests)
{
    await run();
    Console.WriteLine($"PASS {name}");
}

static async Task TestWorkspaceMemoryPolicyAsync()
{
    string dir = CreateTempDir();
    await File.WriteAllTextAsync(Path.Combine(dir, "AGENTS.md"), "existing codex rules\n");
    await File.WriteAllTextAsync(Path.Combine(dir, "CLAUDE.md"), "existing claude rules\n");
    WorkspaceMemoryPolicy.Ensure(dir);
    WorkspaceMemoryPolicy.Ensure(dir);
    string agents = await File.ReadAllTextAsync(Path.Combine(dir, "AGENTS.md"));
    string claude = await File.ReadAllTextAsync(Path.Combine(dir, "CLAUDE.md"));
    Assert(File.Exists(Path.Combine(dir, "MEMORY.md")), "memory policy should create canonical MEMORY.md");
    Assert(agents.Contains("existing codex rules", StringComparison.Ordinal), "memory policy should preserve AGENTS.md");
    Assert(claude.Contains("existing claude rules", StringComparison.Ordinal), "memory policy should preserve CLAUDE.md");
    Assert(agents.Split(WorkspaceMemoryPolicy.StartMarker).Length == 2, "AGENTS memory policy should be idempotent");
    Assert(claude.Split(WorkspaceMemoryPolicy.StartMarker).Length == 2, "CLAUDE memory policy should be idempotent");
}

static async Task TestConfigMigrationAsync()
{
    string dir = CreateTempDir();
    string path = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(path, """
{
  "telegram": {
    "enabled": true,
    "botToken": "token",
    "allowedUserId": "42",
    "pollTimeoutSeconds": 10
  },
  "files": {
    "workspaceRoot": "/tmp/work",
    "maxSendBytes": 123
  }
}
""");
    var store = new ConfigStore(path);
    AppConfig config = store.Snapshot();
    Assert(config.BotProfiles.Count == 1, "legacy config should create one profile");
    Assert(config.BotProfiles[0].Id == "codex", "legacy profile id");
    Assert(config.BotProfiles[0].Enabled, "legacy enabled");
    Assert(config.BotProfiles[0].AllowedUserId == "42", "legacy user");
}

static async Task TestStringAgentConfigAsync()
{
    string dir = CreateTempDir();
    string path = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(path, """
{
  "botProfiles": [
    {
      "id": "claude",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "token",
      "allowedUserId": "42",
      "workspace": "/tmp/work",
      "cliPath": "claude"
    }
  ]
}
""");
    var store = new ConfigStore(path);
    AppConfig config = store.Snapshot();
    Assert(config.BotProfiles.Count == 1, "profile count");
    Assert(config.BotProfiles[0].Agent == AgentKind.ClaudeCli, "string agent enum");
}

static async Task TestAppearanceConfigRoundTripAsync()
{
    string dir = CreateTempDir();
    string path = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(path, """
{
  "appearance": {
    "theme": "Cloud",
    "fontFamily": "Noto Sans CJK SC",
    "fontSize": 10,
    "fontWeight": 500
  }
}
""");

    _ = new ConfigStore(path);
    using JsonDocument saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
    JsonElement appearance = saved.RootElement.GetProperty("appearance");
    Assert(appearance.GetProperty("fontFamily").GetString() == "Noto Sans CJK SC", "font family should survive service startup");
    Assert(appearance.GetProperty("fontSize").GetInt32() == 10, "font size should survive service startup");
    Assert(appearance.GetProperty("fontWeight").GetInt32() == 500, "font weight should survive service startup");
}

static Task TestDefaultConfigSerializationAsync()
{
    string dir = CreateTempDir();
    string path = Path.Combine(dir, "config.json");
    var store = new ConfigStore(path);
    AppConfig config = store.Snapshot();
    Assert(config.BotProfiles.Count >= 2, "default profile count");
    Assert(config.BotProfiles.Any(profile => profile.Id == "codex" && profile.Agent == AgentKind.CodexCli && profile.CliPath == "codex"), "default codex profile");
    Assert(config.BotProfiles.Any(profile => profile.Id == "claude" && profile.Agent == AgentKind.ClaudeCli && profile.CliPath == "claude" && profile.DisplayName == "Claude Code"), "default claude code profile");

    string saved = File.ReadAllText(path);
    Assert(!saved.Contains("effectiveId", StringComparison.OrdinalIgnoreCase), "effectiveId should not be serialized");
    Assert(!saved.Contains("effectiveName", StringComparison.OrdinalIgnoreCase), "effectiveName should not be serialized");
    Assert(!saved.Contains("effectiveWorkspace", StringComparison.OrdinalIgnoreCase), "effectiveWorkspace should not be serialized");
    Assert(!saved.Contains("effectiveCliPath", StringComparison.OrdinalIgnoreCase), "effectiveCliPath should not be serialized");
    return Task.CompletedTask;
}

static Task TestStateScopingAsync()
{
    string dir = CreateTempDir();
    var store = new StateStore(Path.Combine(dir, "state.json"));
    store.SetTelegramOffset("codex", 10);
    store.SetTelegramOffset("claude", 20);
    store.SetAgentSession("codex", 100, "codex-session");
    store.SetAgentSession("claude", 100, "claude-session");

    Assert(store.GetTelegramOffset("codex") == 10, "codex offset");
    Assert(store.GetTelegramOffset("claude") == 20, "claude offset");
    Assert(store.GetAgentSession("codex", 100)?.SessionId == "codex-session", "codex session");
    Assert(store.GetAgentSession("claude", 100)?.SessionId == "claude-session", "claude session");
    Assert(store.GetLastChatId("codex") == 100, "existing session should provide handoff chat fallback");
    store.SetLastChatId("codex", 200);
    Assert(store.GetLastChatId("codex") == 200, "explicit recent chat should override session fallback");
    return Task.CompletedTask;
}

static Task TestCodexDesktopBindingAsync()
{
    string dir = CreateTempDir();
    var store = new StateStore(Path.Combine(dir, "state.json"));
    store.SetAgentSession("codex-desktop", 300, "desktop-thread", "/tmp/desktop-project");
    AgentSessionBinding? binding = store.GetAgentSession("codex-desktop", 300);
    Assert(binding?.SessionId == "desktop-thread", "desktop thread id should persist");
    Assert(binding?.ProjectId == "/tmp/desktop-project", "desktop project id should persist");

    var profile = new BotProfileConfig { Agent = AgentKind.CodexDesktop };
    IAgentBackend backend = new AgentBackendFactory().Get(profile);
    Assert(backend is CodexDesktopBackend, "factory should register Codex Desktop backend");
    Assert(profile.EffectiveCliPath == "codex", "Codex Desktop should default to the Codex app-server executable");
    return Task.CompletedTask;
}

static async Task TestRealCodexDesktopCatalogAsync()
{
    var profile = new BotProfileConfig
    {
        Id = "codex-desktop-real",
        DisplayName = "Codex Desktop",
        Agent = AgentKind.CodexDesktop,
        Workspace = Environment.CurrentDirectory,
        CliPath = "codex"
    };
    var backend = new CodexDesktopBackend();
    AgentStatus status = await backend.CheckStatusAsync(profile, null, CancellationToken.None);
    Assert(status.IsReady, status.Message);
    IReadOnlyList<AgentSessionInfo> sessions = await backend.ListSessionsAsync(profile, CancellationToken.None);
    Assert(sessions.Count > 0, "real Codex app-server should return at least one thread for the current workspace");
    string projects = await backend.GetProjectsTextAsync(profile, CancellationToken.None);
    Assert(projects.Contains(Path.GetFileName(Environment.CurrentDirectory), StringComparison.Ordinal), "real desktop catalog should include the current project");
}

static Task TestTelegramBotIdentityChangeAsync()
{
    string dir = CreateTempDir();
    string statePath = Path.Combine(dir, "state.json");
    var store = new StateStore(statePath);

    Assert(store.EnsureTelegramBotIdentity("codex", "first-token"), "first bot identity should initialize state");
    store.SetTelegramOffset("codex", 500);
    store.SetLastChatId("codex", 42);
    store.SetAgentSession("codex", 42, "old-session");
    store.SetActiveHandoff("codex", 42, new ActiveHandoffBinding(
        "old-session", AgentKind.CodexCli, "old-tmux", "old.jsonl", 100, null, DateTimeOffset.UtcNow));
    store.AddTranscript("codex", 42, "telegram", "old message");

    Assert(!store.EnsureTelegramBotIdentity("codex", "first-token"), "same token should preserve state");
    Assert(store.GetTelegramOffset("codex") == 500, "same token offset preserved");
    Assert(store.EnsureTelegramBotIdentity("codex", "second-token"), "changed token should reset state");
    Assert(store.GetTelegramOffset("codex") == 0, "changed token offset cleared");
    Assert(store.GetLastChatId("codex") is null, "changed token chat cleared");
    Assert(store.GetAgentSession("codex", 42) is null, "changed token session cleared");
    Assert(store.GetActiveHandoff("codex", 42) is null, "changed token handoff cleared");

    string persisted = File.ReadAllText(statePath);
    Assert(!persisted.Contains("first-token", StringComparison.Ordinal), "raw bot token must not be persisted");
    Assert(!persisted.Contains("second-token", StringComparison.Ordinal), "replacement bot token must not be persisted");
    return Task.CompletedTask;
}

static async Task TestFilePolicyAsync()
{
    string root = CreateTempDir();
    string inside = Path.Combine(root, "ok.txt");
    await File.WriteAllTextAsync(inside, "ok");
    string outside = Path.Combine(CreateTempDir(), "no.txt");
    await File.WriteAllTextAsync(outside, "no");

    Assert(FileSendPolicy.ResolveAllowedFile(root, "ok.txt", 100) == inside, "inside file");
    AssertThrows<InvalidOperationException>(() => FileSendPolicy.ResolveAllowedFile(root, outside, 100), "outside file");
}

static async Task TestCcSwitchServiceAsync()
{
    string root = CreateTempDir();
    string ccHome = Path.Combine(root, ".cc-switch");
    string userHome = Path.Combine(root, "user");
    Directory.CreateDirectory(ccHome);
    string dbPath = Path.Combine(ccHome, "cc-switch.db");
    await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
    {
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            create table providers (
                id text not null,
                app_type text not null,
                name text not null,
                settings_config text not null,
                sort_index integer,
                is_current integer not null default 0,
                primary key (id, app_type)
            );
            insert into providers values ('codex-one', 'codex', 'Codex One', '{"auth":{"OPENAI_API_KEY":"test"},"config":"model = \"gpt-test\""}', 0, 0);
            insert into providers values ('claude-one', 'claude', 'Claude One', '{"env":{"ANTHROPIC_BASE_URL":"https://example.test","ANTHROPIC_DEFAULT_OPUS_MODEL_NAME":"Claude Mapped Opus","ANTHROPIC_DEFAULT_OPUS_MODEL":"upstream-opus"}}', 0, 0);
            """;
        await command.ExecuteNonQueryAsync();
    }

    var service = new CcSwitchService(ccHome, userHome);
    Assert(service.LoadProviders(AgentKind.CodexCli).Providers.Count == 1, "load Codex cc-switch providers");
    service.SwitchProvider(AgentKind.CodexCli, "codex-one");
    service.SwitchProvider(AgentKind.ClaudeCli, "claude-one");

    Assert(service.LoadModelMappings(AgentKind.CodexCli).Count == 0, "Codex models should not come from cc-switch");
    CcSwitchModelMapping claudeModel = service.LoadModelMappings(AgentKind.ClaudeCli).Single();
    Assert(claudeModel.Role == "OPUS", "read Claude model role from cc-switch env key");
    Assert(claudeModel.Name == "Claude Mapped Opus", "read Claude model name from cc-switch env");
    Assert(claudeModel.RequestModel == "upstream-opus", "read Claude request model from cc-switch env");

    Assert(File.ReadAllText(Path.Combine(userHome, ".codex", "config.toml")).Contains("gpt-test", StringComparison.Ordinal), "apply Codex config");
    Assert(File.ReadAllText(Path.Combine(userHome, ".codex", "auth.json")).Contains("OPENAI_API_KEY", StringComparison.Ordinal), "apply Codex auth");
    Assert(File.ReadAllText(Path.Combine(userHome, ".claude", "settings.json")).Contains("ANTHROPIC_BASE_URL", StringComparison.Ordinal), "apply Claude settings");
    string ccSettings = File.ReadAllText(Path.Combine(ccHome, "settings.json"));
    Assert(ccSettings.Contains("currentProviderCodex", StringComparison.Ordinal), "store current Codex provider");
    Assert(ccSettings.Contains("currentProviderClaude", StringComparison.Ordinal), "store current Claude provider");
}

static Task TestCodexModelCatalogParserAsync()
{
    const string response = """
{"id":2,"result":{"data":[{"id":"gpt-current","model":"gpt-current","displayName":"GPT Current","description":"Current model","hidden":false,"isDefault":true},{"id":"gpt-fast","model":"gpt-fast","displayName":"GPT Fast","description":"Fast model","hidden":false,"isDefault":false}],"nextCursor":null}}
""";
    IReadOnlyList<CodexModelCatalogItem> models = CodexModelCatalogService.ParseModelListResponse(response);
    Assert(models.Count == 2, "parse every Codex model");
    Assert(models[0] == new CodexModelCatalogItem("gpt-current", "gpt-current", "GPT Current", "Current model", true), "parse default Codex model metadata");
    Assert(models[1].Model == "gpt-fast", "parse selectable Codex model value");
    return Task.CompletedTask;
}

static async Task TestCodexBackendAsync()
{
    string dir = CreateTempDir();
    string argsFile = Path.Combine(dir, "codex.args");
    string cli = await CreateFakeCliAsync(
        dir,
        "codex",
        argsFile,
        """{"type":"result","session_id":"codex-session","result":"codex ok"}""");
    var profile = new BotProfileConfig
    {
        Id = "codex",
        Agent = AgentKind.CodexCli,
        CliPath = cli,
        Workspace = dir,
        ApprovalPolicy = "on-request",
        SandboxMode = "workspace-write"
    };
    var backend = new CodexCliBackend();

    AgentRunResult first = await backend.StartOrResumeAsync(profile, null, "hello world", forceNewSession: true, null, CancellationToken.None);
    Assert(first.Text == "codex ok", $"codex text: {first.Text}");
    Assert(first.SessionId == "codex-session", "codex session id");
    string firstArgs = await File.ReadAllTextAsync(argsFile);
    Assert(firstArgs.Contains("exec", StringComparison.Ordinal), "codex exec");
    Assert(firstArgs.Contains("--json", StringComparison.Ordinal), "codex json");
    Assert(firstArgs.Contains("-C", StringComparison.Ordinal), "codex cwd");
    Assert(firstArgs.Contains("--sandbox workspace-write", StringComparison.Ordinal), "codex sandbox");
    Assert(firstArgs.Contains("--ask-for-approval on-request", StringComparison.Ordinal), "codex approval");
    Assert(firstArgs.IndexOf("--ask-for-approval", StringComparison.Ordinal) < firstArgs.IndexOf("exec", StringComparison.Ordinal), "codex approval is a top-level option");

    await backend.StartOrResumeAsync(profile, new AgentSessionBinding("previous", DateTimeOffset.UtcNow), "again", forceNewSession: false, null, CancellationToken.None);
    string resumeArgs = await File.ReadAllTextAsync(argsFile);
    Assert(resumeArgs.Contains("resume", StringComparison.Ordinal), "codex resume");
    Assert(resumeArgs.Contains("previous", StringComparison.Ordinal), "codex resume id");
    Assert(!resumeArgs.Contains("-C", StringComparison.Ordinal), "codex resume should use process cwd instead of -C");
    Assert(resumeArgs.IndexOf("--ask-for-approval", StringComparison.Ordinal) < resumeArgs.IndexOf("exec", StringComparison.Ordinal), "codex resume approval is a top-level option");
}

static Task TestHandoffTranscriptParserAsync()
{
    HandoffTranscriptEvent? codexUser = HandoffTranscriptParser.Parse(
        AgentKind.CodexCli,
        """{"type":"event_msg","payload":{"type":"user_message","message":"codex user"}}""");
    HandoffTranscriptEvent? codexAgent = HandoffTranscriptParser.Parse(
        AgentKind.CodexCli,
        """{"type":"event_msg","payload":{"type":"agent_message","message":"codex answer","phase":"final_answer"}}""");
    HandoffTranscriptEvent? claudeUser = HandoffTranscriptParser.Parse(
        AgentKind.ClaudeCli,
        """{"type":"user","message":{"role":"user","content":"claude user"},"isMeta":false}""");
    HandoffTranscriptEvent? claudeAgent = HandoffTranscriptParser.Parse(
        AgentKind.ClaudeCli,
        """{"type":"assistant","message":{"role":"assistant","content":[{"type":"thinking","thinking":"hidden"},{"type":"text","text":"claude answer"}]}}""");
    HandoffTranscriptEvent? claudeMeta = HandoffTranscriptParser.Parse(
        AgentKind.ClaudeCli,
        """{"type":"user","message":{"role":"user","content":"internal"},"isMeta":true}""");
    HandoffTranscriptEvent? claudeQuestion = HandoffTranscriptParser.Parse(
        AgentKind.ClaudeCli,
        """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"AskUserQuestion","input":{"questions":[{"question":"切换空间是什么意思？","options":[{"label":"切换本次 CLI 会话的工作目录"},{"label":"在机器人里切换工作空间"},{"label":"其他意思"}]}]}}]}}""");

    Assert(codexUser == new HandoffTranscriptEvent("user", "codex user"), "Codex handoff user event");
    Assert(codexAgent == new HandoffTranscriptEvent("assistant", "codex answer"), "Codex handoff assistant event");
    Assert(claudeUser == new HandoffTranscriptEvent("user", "claude user"), "Claude handoff user event");
    Assert(claudeAgent == new HandoffTranscriptEvent("assistant", "claude answer"), "Claude handoff assistant text");
    Assert(claudeMeta is null, "Claude internal meta prompts must not be mirrored");
    Assert(claudeQuestion?.Choices?.Count == 5, "Claude handoff question should include options and both built-in choices");
    Assert(claudeQuestion?.Choices?[0].Label == "切换本次 CLI 会话的工作目录", "Claude handoff option label");
    return Task.CompletedTask;
}

static Task TestCliArgumentPreviewAsync()
{
    var codex = new CodexCliBackend();
    var codexProfile = new BotProfileConfig
    {
        Id = "codex",
        Agent = AgentKind.CodexCli,
        Workspace = "/workspace/project",
        ApprovalPolicy = "on-request",
        SandboxMode = "workspace-write"
    };

    IReadOnlyList<string> codexNew = codex.BuildCommandArguments(codexProfile, null, "hello", forceNewSession: true);
    AssertSequenceContains(codexNew, ["--ask-for-approval", "on-request", "exec", "--json"], "codex new top-level approval");
    AssertSequenceContains(codexNew, ["-C", "/workspace/project"], "codex new workspace");
    AssertSequenceContains(codexNew, ["--sandbox", "workspace-write"], "codex new sandbox");
    Assert(codexNew[^1] == "hello", "codex prompt last");

    IReadOnlyList<string> codexResume = codex.BuildCommandArguments(
        codexProfile,
        new AgentSessionBinding("session-1", DateTimeOffset.UtcNow),
        "again",
        forceNewSession: false);
    AssertSequenceContains(codexResume, ["--ask-for-approval", "on-request", "exec", "resume", "--json"], "codex resume top-level approval");
    Assert(codexResume[^2] == "session-1" && codexResume[^1] == "again", "codex resume session and prompt");

    codexProfile.ApprovalPolicy = "plan";
    IReadOnlyList<string> codexPlan = codex.BuildCommandArguments(codexProfile, null, "plan", forceNewSession: true);
    AssertSequenceContains(codexPlan, ["--ask-for-approval", "on-request", "exec"], "codex maps claude plan mode to supported approval policy");

    codexProfile.DangerousBypass = true;
    IReadOnlyList<string> codexDanger = codex.BuildCommandArguments(codexProfile, null, "danger", forceNewSession: true);
    Assert(!codexDanger.Contains("--ask-for-approval"), "codex dangerous omits approval policy");
    AssertSequenceContains(codexDanger, ["--dangerously-bypass-approvals-and-sandbox"], "codex dangerous flag");

    var claude = new ClaudeCliBackend();
    var claudeProfile = new BotProfileConfig
    {
        Id = "claude",
        Agent = AgentKind.ClaudeCli,
        ApprovalPolicy = "never"
    };
    IReadOnlyList<string> claudeArgs = claude.BuildCommandArguments(
        claudeProfile,
        new AgentSessionBinding("claude-session", DateTimeOffset.UtcNow),
        "hello",
        forceNewSession: false);
    AssertSequenceContains(claudeArgs, ["-p", "hello", "--output-format", "stream-json"], "claude print stream json");
    Assert(claudeArgs.Contains("--verbose"), "claude stream-json requires verbose");
    AssertSequenceContains(claudeArgs, ["--resume", "claude-session"], "claude resume");
    AssertSequenceContains(claudeArgs, ["--permission-mode", "dontAsk"], "claude never approval mapping");

    claudeProfile.ApprovalPolicy = "plan";
    IReadOnlyList<string> claudePlan = claude.BuildCommandArguments(claudeProfile, null, "plan", forceNewSession: true);
    AssertSequenceContains(claudePlan, ["--permission-mode", "plan"], "claude plan permission mode");

    claudeProfile.DangerousBypass = true;
    IReadOnlyList<string> claudeDanger = claude.BuildCommandArguments(claudeProfile, null, "danger", forceNewSession: true);
    AssertSequenceContains(claudeDanger, ["--dangerously-skip-permissions"], "claude dangerous flag");
    return Task.CompletedTask;
}

static Task TestWindowsCommandShimHelpers()
{
    string originalPathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? "";
    try
    {
        Environment.SetEnvironmentVariable("PATHEXT", ".COM;.EXE;.BAT;.CMD");
        IReadOnlyList<string> candidates = CliAgentBackend.GetExecutableCandidates("C:\\Tools", "claude", includeWindowsPathExt: true).ToList();
        string expectedBase = Path.Combine("C:\\Tools", "claude");
        Assert(candidates.Contains(expectedBase), "windows shim candidates include base name");
        Assert(candidates.Contains(expectedBase + ".CMD"), "windows shim candidates include PATHEXT cmd");
        Assert(CliAgentBackend.GetExecutableCandidates("C:\\Tools", "claude.cmd", includeWindowsPathExt: true).Count() == 1, "explicit extension should not duplicate PATHEXT");

        string command = CliAgentBackend.BuildWindowsShellCommand(
            "C:\\Program Files\\nodejs\\claude.cmd",
            ["-p", "hello world", "--permission-mode", "dontAsk"]);
        Assert(command.Contains("\"C:\\Program Files\\nodejs\\claude.cmd\"", StringComparison.Ordinal), "cmd shim executable should be quoted");
        Assert(command.Contains("\"hello world\"", StringComparison.Ordinal), "cmd shim argument with spaces should be quoted");
        Assert(command.Contains("--permission-mode dontAsk", StringComparison.Ordinal), "cmd shim simple args should remain readable");
    }
    finally
    {
        Environment.SetEnvironmentVariable("PATHEXT", originalPathExt);
    }

    return Task.CompletedTask;
}

static async Task TestClaudeBackendAsync()
{
    string dir = CreateTempDir();
    string argsFile = Path.Combine(dir, "claude.args");
    string cli = await CreateFakeCliAsync(
        dir,
        "claude",
        argsFile,
        """{"type":"result","session_id":"claude-session","result":"claude ok"}""");
    var profile = new BotProfileConfig
    {
        Id = "claude",
        Agent = AgentKind.ClaudeCli,
        CliPath = cli,
        Workspace = dir
    };
    var backend = new ClaudeCliBackend();

    AgentRunResult result = await backend.StartOrResumeAsync(
        profile,
        new AgentSessionBinding("old-claude", DateTimeOffset.UtcNow),
        "hello",
        forceNewSession: false,
        null,
        CancellationToken.None);
    Assert(result.Text == "claude ok", "claude text");
    string args = await File.ReadAllTextAsync(argsFile);
    Assert(args.Contains("-p", StringComparison.Ordinal), "claude print");
    Assert(args.Contains("--output-format", StringComparison.Ordinal), "claude output format");
    Assert(args.Contains("--verbose", StringComparison.Ordinal), "claude verbose stream json");
    Assert(args.Contains("--resume", StringComparison.Ordinal), "claude resume");
    Assert(args.Contains("old-claude", StringComparison.Ordinal), "claude resume id");
    Assert(args.Contains("--permission-mode manual", StringComparison.Ordinal), "claude permission mode");

    profile.DangerousBypass = true;
    await backend.StartOrResumeAsync(
        profile,
        null,
        "danger",
        forceNewSession: true,
        null,
        CancellationToken.None);
    string dangerArgs = await File.ReadAllTextAsync(argsFile);
    Assert(dangerArgs.Contains("--dangerously-skip-permissions", StringComparison.Ordinal), "claude dangerous bypass");
}

static async Task TestRealCliJsonSamplesAsync()
{
    string dir = CreateTempDir();
    string codexArgs = Path.Combine(dir, "codex-real.args");
    string codexCli = await CreateFakeCliAsync(
        dir,
        "codex-real",
        codexArgs,
        """
{"type":"thread.started","thread_id":"codex-real-thread"}
{"type":"turn.started"}
{"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"POCKETAGENTS_CODEX_OK"}}
{"type":"turn.completed","usage":{"input_tokens":1,"output_tokens":1}}
""");

    var codexResult = await new CodexCliBackend().StartOrResumeAsync(
        new BotProfileConfig
        {
            Id = "codex",
            Agent = AgentKind.CodexCli,
            CliPath = codexCli,
            Workspace = dir,
            ApprovalPolicy = "never"
        },
        null,
        "hello",
        forceNewSession: true,
        null,
        CancellationToken.None);
    Assert(codexResult.Text == "POCKETAGENTS_CODEX_OK", "codex real JSON text");
    Assert(codexResult.SessionId == "codex-real-thread", "codex thread id parsed");

    string claudeArgs = Path.Combine(dir, "claude-real.args");
    string claudeCli = await CreateFakeCliAsync(
        dir,
        "claude-real",
        claudeArgs,
        """
{"type":"system","subtype":"init","session_id":"claude-real-session"}
{"type":"assistant","message":{"content":[{"type":"text","text":"POCKETAGENTS_CLAUDE_OK"}]}}
{"type":"result","subtype":"success","result":"POCKETAGENTS_CLAUDE_OK","session_id":"claude-real-session"}
""");

    var claudeResult = await new ClaudeCliBackend().StartOrResumeAsync(
        new BotProfileConfig
        {
            Id = "claude",
            Agent = AgentKind.ClaudeCli,
            CliPath = claudeCli,
            Workspace = dir,
            ApprovalPolicy = "dontAsk"
        },
        null,
        "hello",
        forceNewSession: true,
        null,
        CancellationToken.None);
    Assert(claudeResult.Text == "POCKETAGENTS_CLAUDE_OK", "claude real JSON text");
    Assert(claudeResult.SessionId == "claude-real-session", "claude session id parsed");
}

static async Task TestTelegramServiceRoutesTwoBotsAsync()
{
    string dir = CreateTempDir();
    string codexArgs = Path.Combine(dir, "codex.args");
    string claudeArgs = Path.Combine(dir, "claude.args");
    string codexCli = await CreateFakeCliAsync(
        dir,
        "codex-e2e",
        codexArgs,
        """{"type":"result","session_id":"codex-e2e-session","result":"codex e2e ok"}""");
    string claudeCli = await CreateFakeCliAsync(
        dir,
        "claude-e2e",
        claudeArgs,
        """{"type":"result","session_id":"claude-e2e-session","result":"claude e2e ok"}""");

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 1000, 42, 500, "codex prompt");
    telegram.EnqueueTextUpdate("claude-token", 2000, 42, 600, "claude prompt");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(codexCli)}}",
      "approvalPolicy": "never",
      "sandboxMode": "workspace-write",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    },
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(claudeCli)}}",
      "approvalPolicy": "never",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "codex e2e ok")
                && telegram.HasSentMessage("claude-token", "claude e2e ok"),
            TimeSpan.FromSeconds(10),
            "both bot responses");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert((await File.ReadAllTextAsync(codexArgs)).Contains("codex prompt", StringComparison.Ordinal), "codex prompt routed");
    Assert((await File.ReadAllTextAsync(claudeArgs)).Contains("claude prompt", StringComparison.Ordinal), "claude prompt routed");
    Assert(stateStore.GetTelegramOffset("codex") == 1001, "codex offset stored");
    Assert(stateStore.GetTelegramOffset("claude") == 2001, "claude offset stored");
    Assert(stateStore.GetAgentSession("codex", 500)?.SessionId == "codex-e2e-session", "codex session stored");
    Assert(stateStore.GetAgentSession("claude", 600)?.SessionId == "claude-e2e-session", "claude session stored");
}

static async Task TestTelegramHelpMenusAreProfileSpecificAsync()
{
    string dir = CreateTempDir();
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 1100, 42, 501, "/help");
    telegram.EnqueueTextUpdate("codex-token", 1101, 42, 501, "/status");
    telegram.EnqueueTextUpdate("claude-token", 2100, 42, 601, "/help");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "codex",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    },
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "claude",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "当前 profile：Codex CLI")
                && telegram.HasSentMessage("codex-token", "当前后端：CodexCli")
                && telegram.HasSentMessage("claude-token", "当前 profile：Claude Code")
                && telegram.HasSentMessage("claude-token", "当前后端：ClaudeCli"),
            TimeSpan.FromSeconds(10),
            "profile-specific help menus");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(telegram.HasReplyKeyboardButton("codex-token", "/status"), "common command button should send the original slash command");
    Assert(telegram.HasReplyKeyboardButton("claude-token", "/memory"), "Claude common keyboard should include /memory");
    Assert(telegram.HasReplyKeyboardLayout("codex-token", 3, 3, allowShortLastRow: true), "common command keyboard should include /terminal in compact rows");
    Assert(telegram.HasReplyKeyboardButton("codex-token", "/terminal"), "common command keyboard should include /terminal");
    Assert(telegram.HasSentMessage("codex-token", "Profile: Codex CLI"), "descriptive status button should route to /status");
    Assert(telegram.HasSentMessage("codex-token", "Codex 官方常用命令"), "codex help should include Codex commands");
    Assert(telegram.HasSentMessage("claude-token", "Claude Code 官方常用命令"), "claude help should include Claude commands");
    Assert(telegram.HasReplyKeyboardButton("codex-token", "/workspace"), "codex keyboard should include /workspace");
    Assert(telegram.HasReplyKeyboardButton("claude-token", "/permissions"), "claude keyboard should include /permissions");
    Assert(!telegram.HasSentMessage("codex-token", "Claude Code"), "codex help should not mention claude profile");
    Assert(!telegram.HasSentMessage("claude-token", "Codex CLI"), "claude help should not mention codex profile");
}

static async Task TestTelegramMemoryMenuAsync()
{
    string dir = CreateTempDir();
    await File.WriteAllTextAsync(Path.Combine(dir, "MEMORY.md"), "durable project memory");
    await File.WriteAllTextAsync(Path.Combine(dir, "AGENTS.md"), "codex project instructions");
    await File.WriteAllTextAsync(Path.Combine(dir, "CLAUDE.md"), "claude project instructions");
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.AutoClickInlineButtons = false;
    telegram.EnqueueTextUpdate("codex-token", 2200, 42, 701, "/memory");
    telegram.EnqueueCallbackUpdate("codex-token", 2201, 42, 701, "pm:1:0");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "codex",
      "pollTimeoutSeconds": 5
    }
  ]
}
""");

    using var service = new TelegramAgentService(
        new ConfigStore(configPath),
        new StateStore(Path.Combine(dir, "state.json")),
        new AppLog());
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "durable project memory")
                && telegram.HasSentMessage("codex-token", "codex project instructions")
                && telegram.HasSentMessage("codex-token", "claude project instructions"),
            TimeSpan.FromSeconds(10),
            "read memory button");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(telegram.HasSentMessage("codex-token", "读取记忆"), "memory menu should include read action");
    Assert(telegram.HasSentMessage("codex-token", "保存记忆"), "memory menu should include save action");
    Assert(!telegram.HasSentMessage("codex-token", "正在整理并保存"), "opening memory menu should not save immediately");
}

static async Task TestTelegramDiffCommandAsync()
{
    string dir = CreateTempDir();
    await RunCommandAsync("git", ["init", "-q"], dir);
    await RunCommandAsync("git", ["config", "user.email", "test@example.test"], dir);
    await RunCommandAsync("git", ["config", "user.name", "PocketAgents Tests"], dir);
    string tracked = Path.Combine(dir, "tracked.txt");
    await File.WriteAllTextAsync(tracked, "before\n");
    await RunCommandAsync("git", ["add", "tracked.txt"], dir);
    await RunCommandAsync("git", ["commit", "-qm", "initial"], dir);
    await File.WriteAllTextAsync(tracked, "after from diff command\n");

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 2250, 42, 702, "/diff");
    string configPath = await WriteSingleProfileConfigAsync(dir, telegram, "codex-token", 42, 5);
    using var service = new TelegramAgentService(
        new ConfigStore(configPath),
        new StateStore(Path.Combine(dir, "state.json")),
        new AppLog());
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "+after from diff command"),
            TimeSpan.FromSeconds(10),
            "diff command output");
    }
    finally
    {
        await service.StopAsync();
    }
}

static async Task TestTelegramBtwCommandAsync()
{
    string dir = CreateTempDir();
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 2260, 42, 703, "/btw");
    telegram.EnqueueTextUpdate("codex-token", 2261, 42, 703, "compare these approaches");
    string configPath = await WriteSingleProfileConfigAsync(dir, telegram, "codex-token", 42, 5);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    stateStore.EnsureTelegramBotIdentity("codex", "codex-token");
    stateStore.SetAgentSession("codex", 703, "main-thread-id");
    var sideConversation = new FakeCodexSideConversationService();
    using var service = new TelegramAgentService(
        new ConfigStore(configPath),
        stateStore,
        new AppLog(),
        codexSideConversationService: sideConversation);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "ephemeral side answer"),
            TimeSpan.FromSeconds(10),
            "btw side conversation response");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(sideConversation.SourceThreadId == "main-thread-id", "/btw should fork the current main session");
    Assert(sideConversation.Prompt == "compare these approaches", "/btw should forward its prompt");
    Assert(telegram.HasSentMessage("codex-token", "下一条消息将在临时 fork 中处理"), "/btw without arguments should wait for the next message");
    Assert(stateStore.GetAgentSession("codex", 703)?.SessionId == "main-thread-id", "/btw must not replace the main session binding");
}

static async Task TestDesktopHandoffAsync()
{
    string dir = CreateTempDir();
    string desktopWorkspace = Path.Combine(dir, "desktop-workspace");
    Directory.CreateDirectory(desktopWorkspace);
    await File.WriteAllTextAsync(Path.Combine(desktopWorkspace, "MEMORY.md"), "desktop memory");
    using var telegram = await FakeTelegramServer.StartAsync();
    string configPath = await WriteSingleProfileConfigAsync(dir, telegram, "codex-token", 42, 5);
    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var tmux = new FakeTmuxController("shared-codex");
    string transcriptPath = Path.Combine(dir, "desktop-session-id.jsonl");
    await File.WriteAllTextAsync(transcriptPath, "");

    string handoffDirectory = Path.Combine(dir, "handoff");
    string inbox = Path.Combine(handoffDirectory, "inbox");
    Directory.CreateDirectory(inbox);
    const string requestId = "desktop-handoff-test";
    await File.WriteAllTextAsync(Path.Combine(inbox, $"{requestId}.json"), $$"""
{
  "requestId": "{{requestId}}",
  "agent": "CodexCli",
  "sessionId": "desktop-session-id",
  "workspace": "{{JsonEscape(desktopWorkspace)}}",
  "requestedAt": "{{DateTimeOffset.UtcNow:O}}",
  "tmuxSession": "shared-codex",
  "transcriptPath": "{{JsonEscape(transcriptPath)}}"
}
""");

    using var service = new TelegramAgentService(
        configStore,
        stateStore,
        new AppLog(),
        tmuxController: tmux,
        handoffDirectory: handoffDirectory);
    service.Start();
    try
    {
        await WaitForAsync(
            () => stateStore.GetActiveHandoff("codex", 42) is not null,
            TimeSpan.FromSeconds(10),
            "automatic desktop handoff activation");
        Assert(!telegram.HasSentMessage("codex-token", "桌面会话已开启双向同步"), "handoff should not send a status message to Telegram");

        await File.AppendAllTextAsync(transcriptPath, """
{"type":"event_msg","payload":{"type":"user_message","message":"desktop question"}}
{"type":"event_msg","payload":{"type":"agent_message","message":"desktop answer"}}

""");
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "desktop question")
                && telegram.HasSentMessage("codex-token", "desktop answer"),
            TimeSpan.FromSeconds(10),
            "desktop transcript mirrored to Telegram");

        telegram.EnqueueTextUpdate("codex-token", 7801, 42, 42, "phone question");
        await WaitForAsync(
            () => tmux.SentTexts.Contains("phone question"),
            TimeSpan.FromSeconds(10),
            "Telegram prompt injected into tmux");
        Assert(telegram.HasChatAction("codex-token", 42, "typing"), "tmux handoff should show Telegram typing while the agent works");
        await File.AppendAllTextAsync(transcriptPath, """
{"type":"event_msg","payload":{"type":"user_message","message":"phone question"}}
{"type":"event_msg","payload":{"type":"agent_message","message":"phone answer"}}

""");
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "phone answer"),
            TimeSpan.FromSeconds(10),
            "tmux response mirrored to Telegram");
        Assert(telegram.CountSentMessages("codex-token", "phone question") == 0, "mobile prompt should not be echoed back to Telegram");

        telegram.EnqueueTextUpdate("codex-token", 7802, 42, 42, "/cancel_handoff");
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "已取消桌面终端同步"),
            TimeSpan.FromSeconds(10),
            "cancel handoff command");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(stateStore.GetAgentSession("codex", 42)?.SessionId == "desktop-session-id", "handoff should use the configured Telegram ID without prior bot interaction");
    Assert(stateStore.GetActiveHandoff("codex", 42) is null, "/cancel_handoff should clear only the active terminal bridge");
    Assert(Path.GetFullPath(configStore.Snapshot().BotProfiles[0].Workspace) == Path.GetFullPath(desktopWorkspace), "handoff should synchronize the desktop workspace");
    string resultPath = Path.Combine(handoffDirectory, "results", $"{requestId}.json");
    Assert(File.Exists(resultPath), "handoff should write a terminal-readable result");
    Assert((await File.ReadAllTextAsync(resultPath)).Contains("\"success\": true", StringComparison.Ordinal), "handoff result should report success");
}

static async Task TestTelegramAllowedUsersAreProfileSpecificAsync()
{
    string dir = CreateTempDir();
    string codexArgs = Path.Combine(dir, "codex-allowed.args");
    string claudeArgs = Path.Combine(dir, "claude-allowed.args");
    string codexCli = await CreateFakeCliAsync(
        dir,
        "codex-allowed",
        codexArgs,
        """{"type":"result","session_id":"codex-allowed-session","result":"codex allowed ok"}""");
    string claudeCli = await CreateFakeCliAsync(
        dir,
        "claude-allowed",
        claudeArgs,
        """{"type":"result","session_id":"claude-allowed-session","result":"claude allowed ok"}""");

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 1200, 43, 700, "wrong codex user");
    telegram.EnqueueTextUpdate("claude-token", 2200, 42, 800, "wrong claude user");
    telegram.EnqueueTextUpdate("codex-token", 1201, 42, 701, "right codex user");
    telegram.EnqueueTextUpdate("claude-token", 2201, 43, 801, "right claude user");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(codexCli)}}",
      "approvalPolicy": "never",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    },
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-token",
      "allowedUserId": "43",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(claudeCli)}}",
      "approvalPolicy": "dontAsk",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "codex allowed ok")
                && telegram.HasSentMessage("claude-token", "claude allowed ok")
                && telegram.CountSentMessages("codex-token", "not configured for your Telegram user ID") == 1
                && telegram.CountSentMessages("claude-token", "not configured for your Telegram user ID") == 1,
            TimeSpan.FromSeconds(10),
            "per-profile allowed user routing");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert((await File.ReadAllTextAsync(codexArgs)).Contains("right codex user", StringComparison.Ordinal), "codex should run allowed user prompt");
    Assert(!(await File.ReadAllTextAsync(codexArgs)).Contains("wrong codex user", StringComparison.Ordinal), "codex should reject disallowed user prompt");
    Assert((await File.ReadAllTextAsync(claudeArgs)).Contains("right claude user", StringComparison.Ordinal), "claude should run allowed user prompt");
    Assert(!(await File.ReadAllTextAsync(claudeArgs)).Contains("wrong claude user", StringComparison.Ordinal), "claude should reject disallowed user prompt");
}

static async Task TestTelegramManagementMenusAsync()
{
    string dir = CreateTempDir();
    string child = Path.Combine(dir, "child-workspace");
    Directory.CreateDirectory(child);
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.AutoClickInlineButtons = false;
    telegram.EnqueueTextUpdate("codex-token", 3000, 42, 700, "/model");
    telegram.EnqueueCallbackUpdate("codex-token", 3001, 42, 700, "pm:1:1");
    telegram.EnqueueTextUpdate("codex-token", 3002, 42, 700, "/permissions");
    telegram.EnqueueCallbackUpdate("codex-token", 3003, 42, 700, "pm:2:2");
    telegram.EnqueueTextUpdate("codex-token", 3004, 42, 700, "/workspace");
    telegram.EnqueueCallbackUpdate("codex-token", 3005, 42, 700, "pm:3:1");
    telegram.EnqueueCallbackUpdate("codex-token", 3006, 42, 700, "pm:4:1");
    telegram.EnqueueTextUpdate("codex-token", 3007, 42, 700, "/cc");
    telegram.EnqueueCallbackUpdate("codex-token", 3008, 42, 700, "pm:5:1");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "codex",
      "approvalPolicy": "on-request",
      "sandboxMode": "workspace-write",
      "pollTimeoutSeconds": 5
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var fakeCcSwitch = new FakeCcSwitchService();
    var fakeCodexModels = new FakeCodexModelCatalogService();
    var log = new AppLog();
    using var service = new TelegramAgentService(
        configStore,
        stateStore,
        log,
        ccSwitchService: fakeCcSwitch,
        codexModelCatalogService: fakeCodexModels);
    service.Start();
    try
    {
        await WaitForAsync(
            () => configStore.Snapshot().BotProfiles[0].Model == ""
                && configStore.Snapshot().BotProfiles[0].ApprovalPolicy == "never"
                && Path.GetFullPath(configStore.Snapshot().BotProfiles[0].Workspace) == Path.GetFullPath(child)
                && fakeCcSwitch.SelectedProviderId == "provider-2",
            TimeSpan.FromSeconds(10),
            "button-driven profile settings");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(telegram.HasSentMessage("codex-token", "Codex Beta｜codex-beta"), "Codex CLI model buttons should come from its model catalog");
    Assert(telegram.HasSingleColumnKeyboard("codex-token", "Codex Beta"), "each Codex model button should occupy its own row");
    Assert(telegram.HasSentMessage("codex-token", "模型已切换：codex-beta"), "queried Codex model selection should be applied before provider reset");
    Assert(telegram.HasSentMessage("codex-token", "确认当前目录"), "workspace confirm button should be sent");
    Assert(telegram.HasSentMessage("codex-token", "provider-2"), "cc-switch buttons should be sent");
    Assert(stateStore.GetAgentSession("codex", 700) is null, "workspace/provider changes should clear the old session");
}

static async Task TestClaudeHandoffPermissionModeAsync()
{
    string dir = CreateTempDir();
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.AutoClickInlineButtons = false;
    telegram.EnqueueTextUpdate("claude-token", 2900, 42, 710, "/permissions");
    telegram.EnqueueCallbackUpdate("claude-token", 2901, 42, 710, "pm:1:3");
    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": { "apiBaseUrl": "{{telegram.ApiBaseUrl}}", "fileBaseUrl": "{{telegram.FileBaseUrl}}" },
  "botProfiles": [{
    "id": "claude", "displayName": "Claude Code", "enabled": true,
    "agent": "ClaudeCli", "botToken": "claude-token", "allowedUserId": "42",
    "workspace": "{{JsonEscape(dir)}}", "cliPath": "claude", "approvalPolicy": "manual",
    "pollTimeoutSeconds": 5
  }]
}
""");
    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    stateStore.EnsureTelegramBotIdentity("claude", "claude-token");
    stateStore.SetActiveHandoff("claude", 710, new ActiveHandoffBinding(
        "session", AgentKind.ClaudeCli, "shared-claude", Path.Combine(dir, "missing.jsonl"),
        0, null, DateTimeOffset.UtcNow));
    var tmux = new FakeTmuxController("shared-claude");
    using var service = new TelegramAgentService(
        configStore, stateStore, new AppLog(), tmuxController: tmux,
        handoffDirectory: Path.Combine(dir, "handoff"));
    service.Start();
    try
    {
        await WaitForAsync(
            () => configStore.Snapshot().BotProfiles[0].ApprovalPolicy == "auto"
                && tmux.PermissionModes.Contains("auto"),
            TimeSpan.FromSeconds(10),
            "Claude live permission mode synchronization");
    }
    finally
    {
        await service.StopAsync();
    }
}

static async Task TestClaudeTerminalApprovalMenuAsync()
{
    string dir = CreateTempDir();
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.AutoClickInlineButtons = false;
    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": { "apiBaseUrl": "{{telegram.ApiBaseUrl}}", "fileBaseUrl": "{{telegram.FileBaseUrl}}" },
  "botProfiles": [{
    "id": "claude", "displayName": "Claude Code", "enabled": true,
    "agent": "ClaudeCli", "botToken": "claude-token", "allowedUserId": "42",
    "workspace": "{{JsonEscape(dir)}}", "cliPath": "claude", "pollTimeoutSeconds": 5
  }]
}
""");
    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    stateStore.EnsureTelegramBotIdentity("claude", "claude-token");
    stateStore.SetActiveHandoff("claude", 720, new ActiveHandoffBinding(
        "session", AgentKind.ClaudeCli, "approval-claude", Path.Combine(dir, "missing.jsonl"),
        0, null, DateTimeOffset.UtcNow));
    var tmux = new FakeTmuxController("approval-claude")
    {
        PaneText = """
Choose a deployment strategy:
 ❯ 1. Rolling update
   2. Blue-green deployment
   3. Cancel
"""
    };
    using var service = new TelegramAgentService(
        configStore, stateStore, new AppLog(), tmuxController: tmux,
        handoffDirectory: Path.Combine(dir, "handoff"));
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("claude-token", "Blue-green deployment")
                && telegram.HasSentMessage("claude-token", "Choose a deployment strategy"),
            TimeSpan.FromSeconds(10),
            "Claude terminal approval buttons");
        telegram.EnqueueCallbackUpdate("claude-token", 2950, 42, 720, "pa:1:1");
        await WaitForAsync(
            () => tmux.SelectedChoices.Contains(1),
            TimeSpan.FromSeconds(10),
            "Claude terminal approval selection");
    }
    finally
    {
        await service.StopAsync();
    }
}

static async Task TestTerminalSwitchMenuAsync()
{
    string dir = CreateTempDir();
    string firstWorkspace = Path.Combine(dir, "first");
    string secondWorkspace = Path.Combine(dir, "second");
    Directory.CreateDirectory(firstWorkspace);
    Directory.CreateDirectory(secondWorkspace);
    string transcript = Path.Combine(dir, "second-session.jsonl");
    await File.WriteAllTextAsync(transcript, "");
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.AutoClickInlineButtons = false;
    telegram.EnqueueTextUpdate("codex-token", 2960, 42, 730, "/terminal");
    telegram.EnqueueCallbackUpdate("codex-token", 2961, 42, 730, "pm:1:1");
    string configPath = await WriteSingleProfileConfigAsync(dir, telegram, "codex-token", 42, 5);
    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    stateStore.EnsureTelegramBotIdentity("codex", "codex-token");
    stateStore.SetActiveHandoff("codex", 999, new ActiveHandoffBinding(
        "second-session", AgentKind.CodexCli, "pocketagents-codex-second",
        transcript, 0, null, DateTimeOffset.UtcNow));
    var tmux = new FakeTmuxController("pocketagents-codex-first");
    tmux.Sessions.Clear();
    tmux.Sessions.Add(new TmuxSessionInfo("pocketagents-codex-first", firstWorkspace));
    tmux.Sessions.Add(new TmuxSessionInfo("pocketagents-codex-second", secondWorkspace));
    tmux.Sessions.Add(new TmuxSessionInfo("pocketagents-claude-hidden", dir));
    using var service = new TelegramAgentService(configStore, stateStore, new AppLog(), tmuxController: tmux);
    service.Start();
    try
    {
        await WaitForAsync(
            () => stateStore.GetActiveHandoff("codex", 730)?.TmuxSession == "pocketagents-codex-second"
                && stateStore.GetAgentSession("codex", 730)?.SessionId == "second-session",
            TimeSpan.FromSeconds(10),
            "matching terminal selection");
        telegram.EnqueueTextUpdate("codex-token", 2962, 42, 730, "/terminal");
        telegram.EnqueueCallbackUpdate("codex-token", 2963, 42, 730, "pm:2:2");
        await WaitForAsync(
            () => tmux.StartedSessions.Count == 1
                && stateStore.GetActiveHandoff("codex", 730)?.SessionId == "",
            TimeSpan.FromSeconds(10),
            "new terminal selection");
        telegram.EnqueueTextUpdate("codex-token", 2964, 42, 730, "/terminal");
        telegram.EnqueueCallbackUpdate("codex-token", 2965, 42, 730, "pm:3:4");
        telegram.EnqueueCallbackUpdate("codex-token", 2966, 42, 730, "pm:4:1");
        await WaitForAsync(
            () => tmux.KilledSessions.Contains("pocketagents-codex-second")
                && stateStore.GetActiveHandoff("codex", 999) is null,
            TimeSpan.FromSeconds(10),
            "terminal deletion");
        int newButtonCount = telegram.CountSentMessages("codex-token", "＋ 新建终端");
        tmux.Sessions.Clear();
        telegram.EnqueueTextUpdate("codex-token", 2967, 42, 730, "/terminal");
        await WaitForAsync(
            () => telegram.CountSentMessages("codex-token", "＋ 新建终端") > newButtonCount,
            TimeSpan.FromSeconds(10),
            "new terminal button without running terminals");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(telegram.HasSentMessage("codex-token", "first｜"), "Codex terminal menu should include first Codex terminal");
    Assert(telegram.HasSentMessage("codex-token", "second｜"), "Codex terminal menu should include second Codex terminal");
    Assert(telegram.HasSingleColumnKeyboard("codex-token", "first｜"), "terminal switch buttons should use the full row");
    Assert(telegram.HasSentMessage("codex-token", "删除终端"), "terminal menu should include the delete manager");
    Assert(!telegram.HasSentMessage("codex-token", "claude-hidden"), "Codex terminal menu must exclude Claude terminals");
    Assert(Path.GetFullPath(configStore.Snapshot().BotProfiles[0].Workspace) == Path.GetFullPath(secondWorkspace), "terminal switch should update workspace");
    Assert(tmux.StartedSessions.Single().StartsWith("pocketagents-codex-", StringComparison.Ordinal), "new terminal must match the Codex bot agent");
}

static async Task TestTelegramNewCommandStartsFreshSessionAsync()
{
    string dir = CreateTempDir();
    string argsFile = Path.Combine(dir, "codex-new.args");
    string cli = await CreateFakeCliAsync(
        dir,
        "codex-new",
        argsFile,
        """{"type":"result","session_id":"new-codex-session","result":"new codex ok"}""");

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 1300, 42, 777, "/new fresh prompt");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(cli)}}",
      "approvalPolicy": "never",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    stateStore.EnsureTelegramBotIdentity("codex", "codex-token");
    stateStore.SetAgentSession("codex", 777, "old-codex-session");
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "new codex ok"),
            TimeSpan.FromSeconds(10),
            "new command final response");
    }
    finally
    {
        await service.StopAsync();
    }

    string args = await File.ReadAllTextAsync(argsFile);
    Assert(args.Contains("fresh prompt", StringComparison.Ordinal), "/new should pass trailing prompt");
    Assert(!args.Contains("resume", StringComparison.Ordinal), "/new should not resume previous session");
    Assert(!args.Contains("old-codex-session", StringComparison.Ordinal), "/new should clear previous session id");
    Assert(stateStore.GetAgentSession("codex", 777)?.SessionId == "new-codex-session", "/new should store new session");
}

static async Task TestTelegramResetClearsOnlyCurrentProfileChatAsync()
{
    string dir = CreateTempDir();
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 1400, 42, 777, "/reset");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "codex",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    },
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "claude",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    stateStore.EnsureTelegramBotIdentity("codex", "codex-token");
    stateStore.EnsureTelegramBotIdentity("claude", "claude-token");
    stateStore.SetAgentSession("codex", 777, "codex-chat-777");
    stateStore.SetAgentSession("codex", 778, "codex-chat-778");
    stateStore.SetAgentSession("claude", 777, "claude-chat-777");
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "已清除当前 chat 的 CLI 会话绑定。"),
            TimeSpan.FromSeconds(10),
            "reset acknowledgement");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(stateStore.GetAgentSession("codex", 777) is null, "/reset should clear current profile chat");
    Assert(stateStore.GetAgentSession("codex", 778)?.SessionId == "codex-chat-778", "/reset should not clear other chat for same profile");
    Assert(stateStore.GetAgentSession("claude", 777)?.SessionId == "claude-chat-777", "/reset should not clear other profile for same chat");
}

static async Task TestTelegramStatusReportsCurrentProfileSessionAsync()
{
    string dir = CreateTempDir();
    string codexCli = await CreateFakeCliAsync(
        dir,
        "codex-status",
        Path.Combine(dir, "codex-status.args"),
        """{"type":"result","session_id":"unused","result":"unused"}""");
    string claudeCli = await CreateFakeCliAsync(
        dir,
        "claude-status",
        Path.Combine(dir, "claude-status.args"),
        """{"type":"result","session_id":"unused","result":"unused"}""");

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 1500, 42, 777, "/status");
    telegram.EnqueueTextUpdate("claude-token", 2500, 42, 777, "/status");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(codexCli)}}",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    },
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(claudeCli)}}",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    stateStore.EnsureTelegramBotIdentity("codex", "codex-token");
    stateStore.EnsureTelegramBotIdentity("claude", "claude-token");
    stateStore.SetAgentSession("codex", 777, "codex-status-session");
    stateStore.SetAgentSession("claude", 777, "claude-status-session");
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "Profile: Codex CLI")
                && telegram.HasSentMessage("codex-token", "Agent: CodexCli")
                && telegram.HasSentMessage("codex-token", "Session: codex-status-session")
                && telegram.HasSentMessage("claude-token", "Profile: Claude Code")
                && telegram.HasSentMessage("claude-token", "Agent: ClaudeCli")
                && telegram.HasSentMessage("claude-token", "Session: claude-status-session"),
            TimeSpan.FromSeconds(10),
            "profile-specific status responses");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(telegram.HasSentMessage("codex-token", $"Workspace: {Path.GetFullPath(dir)}"), "codex status should include workspace");
    Assert(telegram.HasSentMessage("claude-token", $"Workspace: {Path.GetFullPath(dir)}"), "claude status should include workspace");
    Assert(!telegram.HasSentMessage("codex-token", "claude-status-session"), "codex status should not report claude session");
    Assert(!telegram.HasSentMessage("claude-token", "codex-status-session"), "claude status should not report codex session");
}

static async Task TestTelegramServiceRoutesRealClisAsync()
{
    Assert(CommandExists("codex"), "codex CLI must be available for real CLI test");
    Assert(CommandExists("claude"), "claude CLI must be available for real CLI test");

    string dir = CreateTempDir();
    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-real-token", 5000, 42, 900, "Reply exactly: POCKETAGENTS_CODEX_SERVICE_OK");
    telegram.EnqueueTextUpdate("claude-real-token", 6000, 42, 901, "Reply exactly: POCKETAGENTS_CLAUDE_SERVICE_OK");

    string workspace = Environment.CurrentDirectory;
    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex-real",
      "displayName": "Codex CLI Real",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-real-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(workspace)}}",
      "cliPath": "codex",
      "approvalPolicy": "never",
      "sandboxMode": "read-only",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 180
    },
    {
      "id": "claude-real",
      "displayName": "Claude Code Real",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-real-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(workspace)}}",
      "cliPath": "claude",
      "approvalPolicy": "dontAsk",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 180
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-real-token", "POCKETAGENTS_CODEX_SERVICE_OK")
                && telegram.HasSentMessage("claude-real-token", "POCKETAGENTS_CLAUDE_SERVICE_OK"),
            TimeSpan.FromSeconds(180),
            "real Codex and Claude bot responses");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(stateStore.GetAgentSession("codex-real", 900)?.SessionId is { Length: > 0 }, "real codex session stored");
    Assert(stateStore.GetAgentSession("claude-real", 901)?.SessionId is { Length: > 0 }, "real claude session stored");
}

static async Task TestClaudeStreamJsonSendsSingleFinalMessageAsync()
{
    string dir = CreateTempDir();
    string claudeArgs = Path.Combine(dir, "claude-stream.args");
    string claudeCli = await CreateFakeCliAsync(
        dir,
        "claude-stream",
        claudeArgs,
        """
{"type":"system","subtype":"init","session_id":"claude-stream-session"}
{"type":"assistant","message":{"content":[{"type":"text","text":"POCKETAGENTS_CLAUDE_ONCE"}]}}
{"type":"result","subtype":"success","result":"POCKETAGENTS_CLAUDE_ONCE","session_id":"claude-stream-session"}
""");

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("claude-token", 2500, 42, 650, "claude once prompt");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(claudeCli)}}",
      "approvalPolicy": "dontAsk",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("claude-token", "POCKETAGENTS_CLAUDE_ONCE"),
            TimeSpan.FromSeconds(10),
            "claude stream final response");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert(telegram.CountSentMessages("claude-token", "POCKETAGENTS_CLAUDE_ONCE") == 1, "claude stream JSON should send one final response");
}

static async Task TestTelegramButtonsDriveCliInteractionAsync()
{
    string dir = CreateTempDir();
    string argsFile = Path.Combine(dir, "interactive.args");
    string choiceFile = Path.Combine(dir, "interactive.choice");
    string cli = await CreateFakeInteractiveCliAsync(dir, "interactive-cli", argsFile, choiceFile);

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 3000, 42, 700, "needs approval");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(cli)}}",
      "approvalPolicy": "on-request",
      "sandboxMode": "workspace-write",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "choice:approve"),
            TimeSpan.FromSeconds(10),
            "interactive final response");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert((await File.ReadAllTextAsync(choiceFile)).TrimEnd('\r', '\n') == "approve", "CLI should receive Telegram button choice on stdin");
    Assert(telegram.HasSentMessage("codex-token", "Allow command execution?"), "interaction prompt sent");
    Assert(telegram.HasSentMessage("codex-token", "Approve"), "selection acknowledgement sent");
}

static async Task TestPlainCliPromptDrivesTelegramButtonsAsync()
{
    string dir = CreateTempDir();
    string argsFile = Path.Combine(dir, "plain-interactive.args");
    string choiceFile = Path.Combine(dir, "plain-interactive.choice");
    string cli = await CreateFakePlainInteractiveCliAsync(dir, "plain-interactive-cli", argsFile, choiceFile);

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 4000, 42, 800, "needs plain approval");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(cli)}}",
      "approvalPolicy": "on-request",
      "sandboxMode": "workspace-write",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "plain-choice:y"),
            TimeSpan.FromSeconds(10),
            "plain interactive final response");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert((await File.ReadAllTextAsync(choiceFile)).TrimEnd('\r', '\n') == "y", "plain prompt should receive first Telegram button choice on stdin");
    Assert(telegram.HasSentMessage("codex-token", "Approve command execution? [y/N]"), "plain interaction prompt sent");
    Assert(telegram.HasSentMessage("codex-token", "批准"), "plain selection acknowledgement sent");
}

static async Task TestStderrCliPromptDrivesTelegramButtonsAsync()
{
    string dir = CreateTempDir();
    string argsFile = Path.Combine(dir, "stderr-interactive.args");
    string choiceFile = Path.Combine(dir, "stderr-interactive.choice");
    string cli = await CreateFakeStderrPlainInteractiveCliAsync(dir, "stderr-interactive-cli", argsFile, choiceFile);

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.EnqueueTextUpdate("codex-token", 5000, 42, 900, "needs stderr approval");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "codex-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(cli)}}",
      "approvalPolicy": "on-request",
      "sandboxMode": "workspace-write",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("codex-token", "stderr-choice:y"),
            TimeSpan.FromSeconds(10),
            "stderr interactive final response");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert((await File.ReadAllTextAsync(choiceFile)).TrimEnd('\r', '\n') == "y", "stderr prompt should receive first Telegram button choice on stdin");
    Assert(telegram.HasSentMessage("codex-token", "Execute command from stderr? [y/N]"), "stderr interaction prompt sent");
    Assert(telegram.HasSentMessage("codex-token", "批准"), "stderr selection acknowledgement sent");
}

static async Task TestClaudePlanMenuDrivesTelegramButtonsAsync()
{
    string dir = CreateTempDir();
    string argsFile = Path.Combine(dir, "claude-plan.args");
    string choiceFile = Path.Combine(dir, "claude-plan.choice");
    string cli = await CreateFakePlanInteractiveCliAsync(dir, "claude-plan-cli", argsFile, choiceFile);

    using var telegram = await FakeTelegramServer.StartAsync();
    telegram.AutoClickInlineButtonIndex = 3;
    telegram.EnqueueTextUpdate("claude-token", 6000, 42, 1000, "make a plan");

    string configPath = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(configPath, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "claude-token",
      "allowedUserId": "42",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "{{JsonEscape(cli)}}",
      "approvalPolicy": "plan",
      "sandboxMode": "workspace-write",
      "pollTimeoutSeconds": 5,
      "runTimeoutSeconds": 30
    }
  ]
}
""");

    var configStore = new ConfigStore(configPath);
    var stateStore = new StateStore(Path.Combine(dir, "state.json"));
    var log = new AppLog();
    using var service = new TelegramAgentService(configStore, stateStore, log);
    service.Start();
    try
    {
        await WaitForAsync(
            () => telegram.HasSentMessage("claude-token", "plan-choice:4"),
            TimeSpan.FromSeconds(10),
            "Claude plan menu final response");
    }
    finally
    {
        await service.StopAsync();
    }

    Assert((await File.ReadAllTextAsync(choiceFile)).TrimEnd('\r', '\n') == "4", "Claude plan menu should write the fourth selection to stdin");
    Assert(telegram.HasSentMessage("claude-token", "How do you want to proceed?"), "Claude plan menu prompt sent");
    Assert(telegram.HasSentMessage("claude-token", "Use PostgreSQL"), "Claude plan first option sent");
    Assert(telegram.HasSentMessage("claude-token", "Use SQLite"), "Claude plan second option sent");
    Assert(telegram.HasSentMessage("claude-token", "Use an in-memory store"), "Claude plan third option sent");
    Assert(telegram.HasSentMessage("claude-token", "Chat with Claude"), "Claude plan chat option sent");
}

static Task TestClaudeFourChoicePlanParserAsync()
{
    const string prompt = """
How should the data layer be implemented?
1. Use PostgreSQL
2. Use SQLite
3. Use an in-memory store
4. Chat with Claude
> 
""";
    Assert(CliPlainPromptParser.TryParseInteraction(prompt, out AgentRunEvent? interaction), "four-choice plan prompt should parse");
    Assert(interaction?.Choices?.Count == 4, "four-choice plan should preserve every option");
    Assert(interaction!.Choices![3].Label == "Chat with Claude", "fourth plan option label");
    Assert(interaction.Choices[3].Value == "4", "fourth plan option should write 4 to stdin");

    const string structured = """
{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tool-1","name":"AskUserQuestion","input":{"questions":[{"question":"Choose a database","options":[{"label":"PostgreSQL","description":"Production database"},{"label":"SQLite","description":"Local database"},{"label":"In-memory","description":"Test implementation"}],"multiSelect":false}]}}]}}
""";
    Assert(CliJsonParser.TryParseInteraction(structured, out AgentRunEvent? structuredInteraction), "Claude AskUserQuestion event should parse");
    Assert(structuredInteraction?.Text.Contains("Choose a database", StringComparison.Ordinal) == true, "structured question text");
    Assert(structuredInteraction?.Choices?.Count == 4, "three structured choices should add Chat with Claude");
    Assert(structuredInteraction!.Choices![3] == new AgentChoice("Chat with Claude", "4"), "structured Chat with Claude choice");
    return Task.CompletedTask;
}

static async Task<string> WriteSingleProfileConfigAsync(
    string dir,
    FakeTelegramServer telegram,
    string token,
    long userId,
    int pollTimeoutSeconds)
{
    string path = Path.Combine(dir, "config.json");
    await File.WriteAllTextAsync(path, $$"""
{
  "telegram": {
    "apiBaseUrl": "{{telegram.ApiBaseUrl}}",
    "fileBaseUrl": "{{telegram.FileBaseUrl}}"
  },
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "{{token}}",
      "allowedUserId": "{{userId}}",
      "workspace": "{{JsonEscape(dir)}}",
      "cliPath": "codex",
      "pollTimeoutSeconds": {{pollTimeoutSeconds}},
      "runTimeoutSeconds": 30
    }
  ]
}
""");
    return path;
}

static async Task RunCommandAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
{
    var startInfo = new ProcessStartInfo
    {
        FileName = fileName,
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    foreach (string argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {fileName}");
    string stdout = await process.StandardOutput.ReadToEndAsync();
    string stderr = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    Assert(process.ExitCode == 0, $"{fileName} failed: {stdout} {stderr}");
}

static async Task<string> CreateFakeCliAsync(string dir, string name, string argsFile, string outputLine)
{
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        string launcher = await CreateWindowsPowerShellLauncherAsync(dir, name);
        string script = Path.ChangeExtension(launcher, ".ps1");
        await File.WriteAllTextAsync(script, $"""
$args -join ' ' | Set-Content -LiteralPath '{PowerShellSingleQuote(argsFile)}'
Write-Output '{PowerShellSingleQuote(outputLine)}'
""");
        return launcher;
    }

    string path = Path.Combine(dir, name);
    string escapedArgsFile = argsFile.Replace("'", "'\\''", StringComparison.Ordinal);
    string escapedOutput = outputLine.Replace("'", "'\\''", StringComparison.Ordinal);
    await File.WriteAllTextAsync(path, $"""
#!/usr/bin/env bash
printf '%s\n' "$*" > '{escapedArgsFile}'
printf '%s\n' '{escapedOutput}'
""");
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    return path;
}

static async Task<string> CreateFakeInteractiveCliAsync(string dir, string name, string argsFile, string choiceFile)
{
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        string launcher = await CreateWindowsPowerShellLauncherAsync(dir, name);
        string script = Path.ChangeExtension(launcher, ".ps1");
        string windowsInteractionJson = """{"type":"interaction","id":"approval-1","text":"Allow command execution?","choices":[{"label":"Approve","value":"approve"},{"label":"Deny","value":"deny"}]}""";
        await File.WriteAllTextAsync(script, $$"""
$args -join ' ' | Set-Content -LiteralPath '{{PowerShellSingleQuote(argsFile)}}'
Write-Output '{{PowerShellSingleQuote(windowsInteractionJson)}}'
$choice = [Console]::In.ReadLine()
$choice | Set-Content -LiteralPath '{{PowerShellSingleQuote(choiceFile)}}'
Write-Output ('{"type":"result","session_id":"interactive-session","result":"choice:' + $choice + '"}')
""");
        return launcher;
    }

    string path = Path.Combine(dir, name);
    string escapedArgsFile = argsFile.Replace("'", "'\\''", StringComparison.Ordinal);
    string escapedChoiceFile = choiceFile.Replace("'", "'\\''", StringComparison.Ordinal);
    string interactionJson = """{"type":"interaction","id":"approval-1","text":"Allow command execution?","choices":[{"label":"Approve","value":"approve"},{"label":"Deny","value":"deny"}]}""";
    string escapedInteraction = interactionJson.Replace("'", "'\\''", StringComparison.Ordinal);
    await File.WriteAllTextAsync(path, $$"""
#!/usr/bin/env bash
printf '%s\n' "$*" > '{{escapedArgsFile}}'
printf '%s\n' '{{escapedInteraction}}'
IFS= read -r choice
printf '%s\n' "$choice" > '{{escapedChoiceFile}}'
printf '{"type":"result","session_id":"interactive-session","result":"choice:%s"}\n' "$choice"
""");
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    return path;
}

static async Task<string> CreateFakePlainInteractiveCliAsync(string dir, string name, string argsFile, string choiceFile)
{
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        string launcher = await CreateWindowsPowerShellLauncherAsync(dir, name);
        string script = Path.ChangeExtension(launcher, ".ps1");
        await File.WriteAllTextAsync(script, $$"""
$args -join ' ' | Set-Content -LiteralPath '{{PowerShellSingleQuote(argsFile)}}'
[Console]::Out.Write('Approve command execution? [y/N] ')
$choice = [Console]::In.ReadLine()
$choice | Set-Content -LiteralPath '{{PowerShellSingleQuote(choiceFile)}}'
Write-Output ('{"type":"result","session_id":"plain-interactive-session","result":"plain-choice:' + $choice + '"}')
""");
        return launcher;
    }

    string path = Path.Combine(dir, name);
    string escapedArgsFile = argsFile.Replace("'", "'\\''", StringComparison.Ordinal);
    string escapedChoiceFile = choiceFile.Replace("'", "'\\''", StringComparison.Ordinal);
    await File.WriteAllTextAsync(path, $$"""
#!/usr/bin/env bash
printf '%s\n' "$*" > '{{escapedArgsFile}}'
printf 'Approve command execution? [y/N] '
IFS= read -r choice
printf '%s\n' "$choice" > '{{escapedChoiceFile}}'
printf '\n{"type":"result","session_id":"plain-interactive-session","result":"plain-choice:%s"}\n' "$choice"
""");
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    return path;
}

static async Task<string> CreateFakeStderrPlainInteractiveCliAsync(string dir, string name, string argsFile, string choiceFile)
{
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        string launcher = await CreateWindowsPowerShellLauncherAsync(dir, name);
        string script = Path.ChangeExtension(launcher, ".ps1");
        await File.WriteAllTextAsync(script, $$"""
$args -join ' ' | Set-Content -LiteralPath '{{PowerShellSingleQuote(argsFile)}}'
[Console]::Error.Write('Execute command from stderr? [y/N] ')
[Console]::Error.Flush()
$choice = [Console]::In.ReadLine()
$choice | Set-Content -LiteralPath '{{PowerShellSingleQuote(choiceFile)}}'
Write-Output ('{"type":"result","session_id":"stderr-interactive-session","result":"stderr-choice:' + $choice + '"}')
""");
        return launcher;
    }

    string path = Path.Combine(dir, name);
    string escapedArgsFile = argsFile.Replace("'", "'\\''", StringComparison.Ordinal);
    string escapedChoiceFile = choiceFile.Replace("'", "'\\''", StringComparison.Ordinal);
    await File.WriteAllTextAsync(path, $$"""
#!/usr/bin/env bash
printf '%s\n' "$*" > '{{escapedArgsFile}}'
printf 'Execute command from stderr? [y/N] ' >&2
IFS= read -r choice
printf '%s\n' "$choice" > '{{escapedChoiceFile}}'
printf '{"type":"result","session_id":"stderr-interactive-session","result":"stderr-choice:%s"}\n' "$choice"
""");
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    return path;
}

static async Task<string> CreateFakePlanInteractiveCliAsync(string dir, string name, string argsFile, string choiceFile)
{
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        string launcher = await CreateWindowsPowerShellLauncherAsync(dir, name);
        string script = Path.ChangeExtension(launcher, ".ps1");
        string interaction = """{"type":"plan_choice","id":"claude-plan-choice","text":"How do you want to proceed?","choices":[{"label":"Use PostgreSQL","value":"1"},{"label":"Use SQLite","value":"2"},{"label":"Use an in-memory store","value":"3"},{"label":"Chat with Claude","value":"4"}]}""";
        await File.WriteAllTextAsync(script, $$"""
$args -join ' ' | Set-Content -LiteralPath '{{PowerShellSingleQuote(argsFile)}}'
Write-Output '{{PowerShellSingleQuote(interaction)}}'
$choice = [Console]::In.ReadLine()
$choice | Set-Content -LiteralPath '{{PowerShellSingleQuote(choiceFile)}}'
Write-Output ('{"type":"result","session_id":"claude-plan-session","result":"plan-choice:' + $choice + '"}')
""");
        return launcher;
    }

    string path = Path.Combine(dir, name);
    string escapedArgsFile = argsFile.Replace("'", "'\\''", StringComparison.Ordinal);
    string escapedChoiceFile = choiceFile.Replace("'", "'\\''", StringComparison.Ordinal);
    string interactionJson = """{"type":"plan_choice","id":"claude-plan-choice","text":"How do you want to proceed?","choices":[{"label":"Use PostgreSQL","value":"1"},{"label":"Use SQLite","value":"2"},{"label":"Use an in-memory store","value":"3"},{"label":"Chat with Claude","value":"4"}]}""";
    string escapedInteraction = interactionJson.Replace("'", "'\\''", StringComparison.Ordinal);
    await File.WriteAllTextAsync(path, $$"""
#!/usr/bin/env bash
printf '%s\n' "$*" > '{{escapedArgsFile}}'
printf '%s\n' '{{escapedInteraction}}'
IFS= read -r choice
printf '%s\n' "$choice" > '{{escapedChoiceFile}}'
printf '\n{"type":"result","session_id":"claude-plan-session","result":"plan-choice:%s"}\n' "$choice"
""");
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    return path;
}

static async Task<string> CreateWindowsPowerShellLauncherAsync(string dir, string name)
{
    string path = Path.Combine(dir, $"{name}.cmd");
    string scriptName = $"{name}.ps1";
    await File.WriteAllTextAsync(path, $"""
@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0{scriptName}" %*
exit /b %ERRORLEVEL%
""");
    return path;
}

static string PowerShellSingleQuote(string value)
{
    return value.Replace("'", "''", StringComparison.Ordinal);
}

static bool CommandExists(string command)
{
    string? path = Environment.GetEnvironmentVariable("PATH");
    if (string.IsNullOrWhiteSpace(path))
    {
        return false;
    }

    foreach (string directory in path.Split(Path.PathSeparator))
    {
        string candidate = Path.Combine(directory, command);
        if (File.Exists(candidate))
        {
            return true;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD";
            foreach (string extension in pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (File.Exists(candidate + extension))
                {
                    return true;
                }
            }
        }
    }

    return false;
}

static string CreateTempDir()
{
    string dir = Path.Combine(Path.GetTempPath(), $"pocketagents-tests-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    return dir;
}

static string JsonEscape(string value)
{
    return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}

static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout, string message)
{
    TimeSpan effectiveTimeout = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        ? TimeSpan.FromTicks(timeout.Ticks * 6)
        : timeout;
    DateTimeOffset deadline = DateTimeOffset.UtcNow + effectiveTimeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
        if (condition())
        {
            return;
        }

        await Task.Delay(100);
    }

    throw new InvalidOperationException($"Timed out waiting for {message}.");
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void AssertSequenceContains(IReadOnlyList<string> values, IReadOnlyList<string> expected, string message)
{
    if (expected.Count == 0)
    {
        return;
    }

    for (int i = 0; i <= values.Count - expected.Count; i++)
    {
        bool matches = true;
        for (int j = 0; j < expected.Count; j++)
        {
            if (!values[i + j].Equals(expected[j], StringComparison.Ordinal))
            {
                matches = false;
                break;
            }
        }

        if (matches)
        {
            return;
        }
    }

    throw new InvalidOperationException($"{message}. Actual: {string.Join(' ', values)}");
}

static void AssertThrows<T>(Action action, string message)
    where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        return;
    }

    throw new InvalidOperationException(message);
}

internal sealed class FakeTelegramServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<TelegramUpdate>> _updates = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<TelegramRequest> _requests = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private long _nextUpdateId = 100000;

    private FakeTelegramServer(string prefix)
    {
        ApiBaseUrl = prefix.TrimEnd('/');
        FileBaseUrl = $"{ApiBaseUrl}/file";
        _listener.Prefixes.Add($"{ApiBaseUrl}/");
        _listener.Start();
        _loop = Task.Run(RunAsync);
    }

    public string ApiBaseUrl { get; }

    public string FileBaseUrl { get; }

    public bool AutoClickInlineButtons { get; set; } = true;

    public int AutoClickInlineButtonIndex { get; set; }

    public bool HasChatAction(string token, long chatId, string action)
    {
        return _requests.Any(request =>
        {
            if (request.Token != token || request.Method != "sendChatAction") return false;
            try
            {
                using JsonDocument document = JsonDocument.Parse(request.Body);
                return document.RootElement.GetProperty("chat_id").GetInt64() == chatId
                    && document.RootElement.GetProperty("action").GetString() == action;
            }
            catch { return false; }
        });
    }

    public static Task<FakeTelegramServer> StartAsync()
    {
        int port = GetFreePort();
        return Task.FromResult(new FakeTelegramServer($"http://127.0.0.1:{port}"));
    }

    public void EnqueueTextUpdate(string token, long updateId, long userId, long chatId, string text)
    {
        ConcurrentQueue<TelegramUpdate> queue = _updates.GetOrAdd(token, _ => new ConcurrentQueue<TelegramUpdate>());
        queue.Enqueue(new TelegramUpdate
        {
            UpdateId = updateId,
            Message = new TelegramMessage
            {
                MessageId = (int)updateId,
                From = new TelegramUser { Id = userId },
                Chat = new TelegramChat { Id = chatId },
                Text = text
            }
        });
    }

    public void EnqueueCallbackUpdate(string token, long updateId, long userId, long chatId, string data)
    {
        ConcurrentQueue<TelegramUpdate> queue = _updates.GetOrAdd(token, _ => new ConcurrentQueue<TelegramUpdate>());
        queue.Enqueue(new TelegramUpdate
        {
            UpdateId = updateId,
            CallbackQuery = new TelegramCallbackQuery
            {
                Id = $"callback-{updateId}",
                From = new TelegramUser { Id = userId },
                Message = new TelegramMessage { MessageId = (int)updateId, Chat = new TelegramChat { Id = chatId } },
                Data = data
            }
        });
    }

    public bool HasSentMessage(string token, string contains)
    {
        return _requests.Any(request =>
            request.Token == token
            && request.Method == "sendMessage"
            && (request.Body.Contains(contains, StringComparison.Ordinal)
                || JsonBodyContainsString(request.Body, contains)));
    }

    public int CountSentMessages(string token, string contains)
    {
        return _requests.Count(request =>
            request.Token == token
            && request.Method == "sendMessage"
            && (request.Body.Contains(contains, StringComparison.Ordinal)
                || JsonBodyContainsString(request.Body, contains)));
    }

    public bool HasSentText(string token, string contains)
    {
        return _requests.Any(request =>
        {
            if (request.Token != token || request.Method != "sendMessage")
            {
                return false;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(request.Body);
                return document.RootElement.TryGetProperty("text", out JsonElement text)
                    && text.GetString()?.Contains(contains, StringComparison.Ordinal) == true;
            }
            catch
            {
                return false;
            }
        });
    }

    public bool HasSingleColumnKeyboard(string token, string buttonContains)
    {
        return _requests.Any(request =>
        {
            if (request.Token != token || request.Method != "sendMessage")
            {
                return false;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(request.Body);
                if (!document.RootElement.TryGetProperty("reply_markup", out JsonElement markup)
                    || !markup.TryGetProperty("inline_keyboard", out JsonElement keyboard))
                {
                    return false;
                }

                JsonElement[] rows = keyboard.EnumerateArray().ToArray();
                return rows.Length > 0
                    && rows.All(row => row.GetArrayLength() == 1)
                    && rows.Any(row => row[0].GetProperty("text").GetString()?.Contains(buttonContains, StringComparison.Ordinal) == true);
            }
            catch
            {
                return false;
            }
        });
    }

    public bool HasReplyKeyboardLayout(string token, int rowCount, int buttonsPerRow, bool allowShortLastRow = false)
    {
        return _requests.Any(request =>
        {
            if (request.Token != token || request.Method != "sendMessage")
            {
                return false;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(request.Body);
                if (!document.RootElement.TryGetProperty("reply_markup", out JsonElement markup)
                    || !markup.TryGetProperty("keyboard", out JsonElement keyboard))
                {
                    return false;
                }

                JsonElement[] rows = keyboard.EnumerateArray().ToArray();
                return rows.Length == rowCount
                    && rows.Take(rows.Length - 1).All(row => row.GetArrayLength() == buttonsPerRow)
                    && (rows[^1].GetArrayLength() == buttonsPerRow
                        || (allowShortLastRow && rows[^1].GetArrayLength() > 0));
            }
            catch
            {
                return false;
            }
        });
    }

    public bool HasReplyKeyboardButton(string token, string text)
    {
        return _requests.Any(request =>
        {
            if (request.Token != token || request.Method != "sendMessage") return false;
            try
            {
                using JsonDocument document = JsonDocument.Parse(request.Body);
                JsonElement rows = document.RootElement.GetProperty("reply_markup").GetProperty("keyboard");
                return rows.EnumerateArray().SelectMany(row => row.EnumerateArray()).Any(button =>
                    button.GetProperty("text").GetString() == text);
            }
            catch { return false; }
        });
    }

    public bool HasTerminalKeyboardRows(string token, string summaryContains)
    {
        return _requests.Any(request =>
        {
            if (request.Token != token || request.Method != "sendMessage") return false;
            try
            {
                using JsonDocument document = JsonDocument.Parse(request.Body);
                JsonElement rows = document.RootElement.GetProperty("reply_markup").GetProperty("inline_keyboard");
                return rows.EnumerateArray().Any(row => row.GetArrayLength() == 2
                    && row[0].GetProperty("text").GetString()?.Contains(summaryContains, StringComparison.Ordinal) == true
                    && row[1].GetProperty("text").GetString() == "删");
            }
            catch { return false; }
        });
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        string body = "";
        if (context.Request.HasEntityBody)
        {
            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            body = await reader.ReadToEndAsync();
        }

        (string token, string method) = ParseRoute(context.Request.Url?.AbsolutePath ?? "");
        _requests.Enqueue(new TelegramRequest(token, method, body));

        object response = method switch
        {
            "getUpdates" => BuildUpdatesResponse(token),
            "sendMessage" => new { ok = true, result = new { message_id = 1, chat = new { id = 1 } } },
            "deleteWebhook" or "sendChatAction" or "answerCallbackQuery" => new { ok = true, result = true },
            _ => new { ok = true, result = new { } }
        };

        if (method == "sendMessage" && AutoClickInlineButtons)
        {
            TryAutoClickInlineButton(token, body);
        }

        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response));
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private object BuildUpdatesResponse(string token)
    {
        var result = new List<object>();
        if (_updates.TryGetValue(token, out ConcurrentQueue<TelegramUpdate>? queue))
        {
            while (queue.TryDequeue(out TelegramUpdate? update))
            {
                if (update.CallbackQuery is not null)
                {
                    result.Add(new
                    {
                        update_id = update.UpdateId,
                        callback_query = new
                        {
                            id = update.CallbackQuery.Id,
                            from = new { id = update.CallbackQuery.From.Id },
                            message = new
                            {
                                message_id = update.CallbackQuery.Message?.MessageId ?? 1,
                                chat = new { id = update.CallbackQuery.Message?.Chat.Id ?? 0 }
                            },
                            data = update.CallbackQuery.Data
                        }
                    });
                    continue;
                }

                result.Add(new
                {
                    update_id = update.UpdateId,
                    message = new
                    {
                        message_id = update.Message?.MessageId ?? 1,
                        from = new { id = update.Message?.From?.Id ?? 0 },
                        chat = new { id = update.Message?.Chat.Id ?? 0 },
                        text = update.Message?.Text
                    }
                });
            }
        }

        return new { ok = true, result };
    }

    private void TryAutoClickInlineButton(string token, string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("chat_id", out JsonElement chatElement))
            {
                return;
            }

            long chatId = chatElement.ValueKind == JsonValueKind.Number
                ? chatElement.GetInt64()
                : long.Parse(chatElement.GetString() ?? "0");
            var callbackDataItems = new List<string>();
            CollectStringProperties(root, "callback_data", callbackDataItems);
            string? callbackData = callbackDataItems.Count == 0
                ? null
                : callbackDataItems[Math.Clamp(AutoClickInlineButtonIndex, 0, callbackDataItems.Count - 1)];
            if (string.IsNullOrWhiteSpace(callbackData))
            {
                return;
            }

            ConcurrentQueue<TelegramUpdate> queue = _updates.GetOrAdd(token, _ => new ConcurrentQueue<TelegramUpdate>());
            queue.Enqueue(new TelegramUpdate
            {
                UpdateId = Interlocked.Increment(ref _nextUpdateId),
                CallbackQuery = new TelegramCallbackQuery
                {
                    Id = $"callback-{_nextUpdateId}",
                    From = new TelegramUser { Id = 42 },
                    Message = new TelegramMessage
                    {
                        MessageId = 9000,
                        Chat = new TelegramChat { Id = chatId }
                    },
                    Data = callbackData
                }
            });
        }
        catch
        {
        }
    }

    private static bool TryFindProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName))
                {
                    value = property.Value;
                    return true;
                }

                if (TryFindProperty(property.Value, propertyName, out value))
                {
                    return true;
                }
            }
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (TryFindProperty(item, propertyName, out value))
                {
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static void CollectStringProperties(JsonElement element, string propertyName, List<string> values)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName) && property.Value.ValueKind == JsonValueKind.String)
                {
                    values.Add(property.Value.GetString() ?? "");
                }
                else
                {
                    CollectStringProperties(property.Value, propertyName, values);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                CollectStringProperties(item, propertyName, values);
            }
        }
    }

    private static bool JsonBodyContainsString(string body, string contains)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return JsonElementContainsString(document.RootElement, contains);
        }
        catch
        {
            return false;
        }
    }

    private static bool JsonElementContainsString(JsonElement element, string contains)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString()?.Contains(contains, StringComparison.Ordinal) == true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (JsonElementContainsString(property.Value, contains))
                {
                    return true;
                }
            }
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (JsonElementContainsString(item, contains))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (string Token, string Method) ParseRoute(string path)
    {
        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].StartsWith("bot", StringComparison.Ordinal))
        {
            return (parts[0]["bot".Length..], parts[1]);
        }

        if (parts.Length >= 3 && parts[0] == "file" && parts[1].StartsWith("bot", StringComparison.Ordinal))
        {
            return (parts[1]["bot".Length..], string.Join('/', parts.Skip(2)));
        }

        return ("", "");
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _listener.Close();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
        _stop.Dispose();
    }

    private sealed record TelegramRequest(string Token, string Method, string Body);
}

internal sealed class FakeCcSwitchService : ICcSwitchService
{
    public string? SelectedProviderId { get; private set; }

    public CcSwitchCatalog LoadProviders(AgentKind agent)
    {
        return new CcSwitchCatalog(
        [
            new CcSwitchProvider("provider-1", "provider-1", true),
            new CcSwitchProvider("provider-2", "provider-2", false)
        ]);
    }

    public IReadOnlyList<CcSwitchModelMapping> LoadModelMappings(AgentKind agent)
    {
        if (agent == AgentKind.CodexCli)
        {
            throw new InvalidOperationException("Codex model lookup must not use cc-switch.");
        }

        return
        [
            new CcSwitchModelMapping("MODEL-A", "Mapped Alpha", "upstream-alpha", "mapped-alpha"),
            new CcSwitchModelMapping("MODEL-B", "Mapped Beta", "upstream-beta", "mapped-beta")
        ];
    }

    public CcSwitchProvider SwitchProvider(AgentKind agent, string providerId)
    {
        SelectedProviderId = providerId;
        return new CcSwitchProvider(providerId, providerId, true);
    }
}

internal sealed class FakeCodexModelCatalogService : ICodexModelCatalogService
{
    public Task<IReadOnlyList<CodexModelCatalogItem>> LoadModelsAsync(
        BotProfileConfig profile,
        ProxyConfig proxy,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CodexModelCatalogItem> models =
        [
            new CodexModelCatalogItem("codex-alpha", "codex-alpha", "Codex Alpha", "Default", true),
            new CodexModelCatalogItem("codex-beta", "codex-beta", "Codex Beta", "Fast", false)
        ];
        return Task.FromResult(models);
    }
}

internal sealed class FakeCodexSideConversationService : ICodexSideConversationService
{
    public string? SourceThreadId { get; private set; }

    public string? Prompt { get; private set; }

    public Task<string> RunAsync(
        BotProfileConfig profile,
        ProxyConfig proxy,
        string sourceThreadId,
        string prompt,
        CancellationToken cancellationToken)
    {
        SourceThreadId = sourceThreadId;
        Prompt = prompt;
        return Task.FromResult("ephemeral side answer");
    }
}

internal sealed class FakeTmuxController(string sessionName) : ITmuxController
{
    public ConcurrentQueue<string> SentTexts { get; } = new();
    public ConcurrentQueue<int> SelectedChoices { get; } = new();
    public ConcurrentQueue<string> PermissionModes { get; } = new();
    public string PaneText { get; set; } = "";
    public List<TmuxSessionInfo> Sessions { get; } = [new(sessionName, Directory.GetCurrentDirectory())];
    public ConcurrentQueue<string> StartedSessions { get; } = new();
    public ConcurrentQueue<string> KilledSessions { get; } = new();

    public bool IsAvailable => true;

    public Task<bool> HasSessionAsync(string candidate, CancellationToken cancellationToken)
    {
        return Task.FromResult(candidate == sessionName);
    }

    public Task SendTextAsync(string candidate, string text, CancellationToken cancellationToken)
    {
        if (candidate != sessionName)
        {
            throw new InvalidOperationException("Unknown fake tmux session.");
        }

        SentTexts.Enqueue(text);
        return Task.CompletedTask;
    }

    public Task SelectChoiceAsync(string candidate, int choiceIndex, CancellationToken cancellationToken)
    {
        if (candidate != sessionName) throw new InvalidOperationException("Unknown fake tmux session.");
        SelectedChoices.Enqueue(choiceIndex);
        return Task.CompletedTask;
    }

    public Task SetClaudePermissionModeAsync(string candidate, string targetMode, CancellationToken cancellationToken)
    {
        if (candidate != sessionName) throw new InvalidOperationException("Unknown fake tmux session.");
        PermissionModes.Enqueue(targetMode);
        return Task.CompletedTask;
    }

    public Task<string> CapturePaneAsync(string candidate, CancellationToken cancellationToken)
    {
        if (candidate != sessionName) throw new InvalidOperationException("Unknown fake tmux session.");
        return Task.FromResult(PaneText);
    }

    public Task<IReadOnlyList<TmuxSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<TmuxSessionInfo>>(Sessions);
    }

    public Task StartSessionAsync(string candidate, string workspace, AgentKind agent, CancellationToken cancellationToken)
    {
        StartedSessions.Enqueue(candidate);
        Sessions.Add(new TmuxSessionInfo(candidate, workspace));
        return Task.CompletedTask;
    }

    public Task KillSessionAsync(string candidate, CancellationToken cancellationToken)
    {
        KilledSessions.Enqueue(candidate);
        Sessions.RemoveAll(item => item.SessionName == candidate);
        return Task.CompletedTask;
    }
}
