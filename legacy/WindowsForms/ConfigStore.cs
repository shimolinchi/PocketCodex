using System.Text.Json;

namespace PocketAgents.App;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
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
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tempPath = $"{_path}.tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(config, JsonOptions));
            File.Move(tempPath, _path, overwrite: true);
            Current = config;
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

        return config;
    }
}
