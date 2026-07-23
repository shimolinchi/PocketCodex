using System.Text.Json.Serialization;

namespace PocketAgents.Core;

public sealed class AppConfig
{
    public TelegramConfig Telegram { get; set; } = new();

    public List<BotProfileConfig> BotProfiles { get; set; } = [];

    public ProxyConfig Proxy { get; set; } = new();

    public CodexConfig Codex { get; set; } = new();

    public FileConfig Files { get; set; } = new();

    public AppearanceConfig Appearance { get; set; } = new();

    public static AppConfig CreateDefault()
    {
        string workspace = Environment.CurrentDirectory;
        string allowedUser = Environment.GetEnvironmentVariable("POCKETAGENTS_TELEGRAM_USER_ID") ?? "";

        return new AppConfig
        {
            Telegram =
            {
                ApiBaseUrl = Environment.GetEnvironmentVariable("POCKETAGENTS_TELEGRAM_API_BASE_URL") ?? "https://api.telegram.org",
                FileBaseUrl = Environment.GetEnvironmentVariable("POCKETAGENTS_TELEGRAM_FILE_BASE_URL") ?? "https://api.telegram.org/file"
            },
            Proxy =
            {
                HttpProxy = Environment.GetEnvironmentVariable("http_proxy")
                    ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
                    ?? "",
                HttpsProxy = Environment.GetEnvironmentVariable("https_proxy")
                    ?? Environment.GetEnvironmentVariable("HTTPS_PROXY")
                    ?? ""
            },
            Files =
            {
                WorkspaceRoot = workspace
            },
            BotProfiles =
            [
                new BotProfileConfig
                {
                    Id = "codex",
                    DisplayName = "Codex CLI",
                    Agent = AgentKind.CodexCli,
                    BotToken = Environment.GetEnvironmentVariable("POCKETAGENTS_CODEX_BOT_TOKEN") ?? "",
                    AllowedUserId = allowedUser,
                    Workspace = workspace,
                    CliPath = "codex"
                },
                new BotProfileConfig
                {
                    Id = "claude",
                    DisplayName = "Claude Code",
                    Agent = AgentKind.ClaudeCli,
                    BotToken = Environment.GetEnvironmentVariable("POCKETAGENTS_CLAUDE_BOT_TOKEN") ?? "",
                    AllowedUserId = allowedUser,
                    Workspace = workspace,
                    CliPath = "claude"
                }
            ]
        };
    }
}

public enum AgentKind
{
    CodexCli,
    ClaudeCli,
    CodexDesktop
}

public sealed class BotProfileConfig
{
    public string Id { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public bool Enabled { get; set; }

    public AgentKind Agent { get; set; } = AgentKind.CodexCli;

    public string BotToken { get; set; } = "";

    public string AllowedUserId { get; set; } = "";

    public string Workspace { get; set; } = "";

    public string CliPath { get; set; } = "";

    public string Model { get; set; } = "";

    public string ApprovalPolicy { get; set; } = "on-request";

    public string SandboxMode { get; set; } = "workspace-write";

    public bool DangerousBypass { get; set; }

    public int PollTimeoutSeconds { get; set; } = 25;

    public int RunTimeoutSeconds { get; set; } = 1800;

    public List<string> ExtraArguments { get; set; } = [];

    [JsonIgnore]
    public string EffectiveId => string.IsNullOrWhiteSpace(Id)
        ? Agent.ToString().ToLowerInvariant()
        : Id.Trim();

    [JsonIgnore]
    public string EffectiveName => string.IsNullOrWhiteSpace(DisplayName)
        ? EffectiveId
        : DisplayName.Trim();

    [JsonIgnore]
    public string EffectiveWorkspace => string.IsNullOrWhiteSpace(Workspace)
        ? Environment.CurrentDirectory
        : Workspace;

    [JsonIgnore]
    public string EffectiveCliPath => string.IsNullOrWhiteSpace(CliPath)
        ? Agent == AgentKind.ClaudeCli ? "claude" : "codex"
        : CliPath;
}

public sealed class TelegramConfig
{
    public bool Enabled { get; set; }

    public string BotToken { get; set; } = "";

    public string AllowedUserId { get; set; } = "";

    public int PollTimeoutSeconds { get; set; } = 25;

    public string ApiBaseUrl { get; set; } = "https://api.telegram.org";

    public string FileBaseUrl { get; set; } = "https://api.telegram.org/file";
}

public sealed class ProxyConfig
{
    public string HttpProxy { get; set; } = "";

    public string HttpsProxy { get; set; } = "";
}

public sealed class CodexConfig
{
    public string BaseUrl { get; set; } = "";

    public string ProjectsPath { get; set; } = "/api/projects";

    public string ThreadsPath { get; set; } = "/api/projects/{projectId}/threads";

    public string CreateThreadPath { get; set; } = "/api/projects/{projectId}/threads";

    public string SendMessagePath { get; set; } = "/api/threads/{threadId}/messages";

    public string ApprovalPath { get; set; } = "/api/approvals/{approvalId}";
}

public sealed class FileConfig
{
    public string WorkspaceRoot { get; set; } = AppContext.BaseDirectory;

    public long MaxSendBytes { get; set; } = 49L * 1024 * 1024;
}

public sealed class AppearanceConfig
{
    public string Theme { get; set; } = "Clash Dark";

    public string FontFamily { get; set; } = "";

    public int FontSize { get; set; } = 13;

    public int FontWeight { get; set; } = 400;
}
