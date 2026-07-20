namespace PocketAgents.App;

public sealed class AppConfig
{
    public TelegramConfig Telegram { get; set; } = new();

    public ProxyConfig Proxy { get; set; } = new();

    public CodexConfig Codex { get; set; } = new();

    public FileConfig Files { get; set; } = new();

    public AppearanceConfig Appearance { get; set; } = new();

    public static AppConfig CreateDefault()
    {
        return new AppConfig
        {
            Proxy =
            {
                HttpProxy = Environment.GetEnvironmentVariable("http_proxy")
                    ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
                    ?? "http://127.0.0.1:7890",
                HttpsProxy = Environment.GetEnvironmentVariable("https_proxy")
                    ?? Environment.GetEnvironmentVariable("HTTPS_PROXY")
                    ?? "http://127.0.0.1:7890"
            },
            Files =
            {
                WorkspaceRoot = AppContext.BaseDirectory
            }
        };
    }
}

public sealed class TelegramConfig
{
    public bool Enabled { get; set; }

    public string BotToken { get; set; } = "";

    public string AllowedUserId { get; set; } = "";

    public int PollTimeoutSeconds { get; set; } = 25;
}

public sealed class ProxyConfig
{
    public string HttpProxy { get; set; } = "http://127.0.0.1:7890";

    public string HttpsProxy { get; set; } = "http://127.0.0.1:7890";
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

    public float FontSize { get; set; } = 9F;
}
