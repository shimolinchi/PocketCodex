using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketAgents.Core;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();
    private readonly string _path;

    public ConfigStore(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        Current = Migrate(Load());
        Save(Current);
    }

    public AppConfig Current { get; private set; }

    public AppConfig Snapshot()
    {
        lock (_sync)
        {
            return JsonSerializer.Deserialize<AppConfig>(
                JsonSerializer.Serialize(Current, JsonOptions),
                JsonOptions)!;
        }
    }

    public void Save(AppConfig config)
    {
        lock (_sync)
        {
            Current = Migrate(config);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tempPath = $"{_path}.tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(Current, JsonOptions));
            File.Move(tempPath, _path, overwrite: true);
        }
    }

    private AppConfig Load()
    {
        if (!File.Exists(_path))
        {
            return AppConfig.CreateDefault();
        }

        try
        {
            string json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? AppConfig.CreateDefault();
        }
        catch
        {
            string backupPath = $"{_path}.broken-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            File.Copy(_path, backupPath, overwrite: true);
            return AppConfig.CreateDefault();
        }
    }

    private static AppConfig Migrate(AppConfig config)
    {
        if (config.Codex.BaseUrl.Equals("http://127.0.0.1:1455", StringComparison.OrdinalIgnoreCase))
        {
            config.Codex.BaseUrl = "";
        }

        if (config.BotProfiles.Count == 0
            && (!string.IsNullOrWhiteSpace(config.Telegram.BotToken)
                || !string.IsNullOrWhiteSpace(config.Telegram.AllowedUserId)))
        {
            config.BotProfiles.Add(new BotProfileConfig
            {
                Id = "codex",
                DisplayName = "Codex CLI",
                Enabled = config.Telegram.Enabled,
                Agent = AgentKind.CodexCli,
                BotToken = config.Telegram.BotToken,
                AllowedUserId = config.Telegram.AllowedUserId,
                Workspace = config.Files.WorkspaceRoot,
                CliPath = "codex",
                PollTimeoutSeconds = config.Telegram.PollTimeoutSeconds
            });
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int unnamed = 1;
        foreach (BotProfileConfig profile in config.BotProfiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                profile.Id = $"{profile.Agent.ToString().ToLowerInvariant()}-{unnamed++}";
            }

            string baseId = profile.Id.Trim();
            string candidate = baseId;
            int suffix = 2;
            while (!seen.Add(candidate))
            {
                candidate = $"{baseId}-{suffix++}";
            }

            profile.Id = candidate;
            if (string.IsNullOrWhiteSpace(profile.Workspace))
            {
                profile.Workspace = config.Files.WorkspaceRoot;
            }

            if (string.IsNullOrWhiteSpace(profile.CliPath))
            {
                profile.CliPath = profile.Agent == AgentKind.ClaudeCli ? "claude" : "codex";
            }

            if (profile.PollTimeoutSeconds <= 0)
            {
                profile.PollTimeoutSeconds = 25;
            }

            if (profile.RunTimeoutSeconds <= 0)
            {
                profile.RunTimeoutSeconds = 1800;
            }
        }

        return config;
    }
}
