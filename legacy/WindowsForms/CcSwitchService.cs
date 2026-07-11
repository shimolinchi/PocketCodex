using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace PocketAgents.App;

public sealed class CcSwitchService
{
    private readonly string _homeDirectory;

    public CcSwitchService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cc-switch"))
    {
    }

    public CcSwitchService(string homeDirectory)
    {
        _homeDirectory = homeDirectory;
    }

    public CcSwitchCatalog LoadCodexProviders()
    {
        string dbPath = Path.Combine(_homeDirectory, "cc-switch.db");
        string settingsPath = Path.Combine(_homeDirectory, "settings.json");
        if (!File.Exists(dbPath))
        {
            throw new InvalidOperationException("没有找到 cc-switch 数据库。");
        }

        string? currentProviderId = ReadCurrentProviderFromJson(settingsPath);
        var providers = new List<CcSwitchProvider>();
        using var connection = OpenConnection(dbPath, readOnly: true);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            select id, name, is_current, provider_type, sort_index, website_url
            from providers
            where app_type = 'codex'
            order by coalesce(sort_index, 999999), lower(name), id
            """;

        using SqliteDataReader reader = command.ExecuteReader();
        int number = 1;
        while (reader.Read())
        {
            string id = reader.GetString(0);
            string name = reader.IsDBNull(1) ? id : reader.GetString(1);
            bool isCurrent = (!reader.IsDBNull(2) && reader.GetInt32(2) != 0)
                || id.Equals(currentProviderId, StringComparison.OrdinalIgnoreCase);
            string providerType = reader.IsDBNull(3) ? "" : reader.GetString(3);
            string website = reader.IsDBNull(5) ? "" : reader.GetString(5);
            providers.Add(new CcSwitchProvider(number++, id, name, isCurrent, providerType, website));
        }

        return new CcSwitchCatalog(providers);
    }

    public CcSwitchProvider SwitchCodexProvider(int number)
    {
        CcSwitchCatalog catalog = LoadCodexProviders();
        CcSwitchProvider provider = catalog.Providers.FirstOrDefault(item => item.Number == number)
            ?? throw new InvalidOperationException("没有找到这个 cc-switch 编号。请先发送 /cc 查看列表。");

        SwitchCodexProvider(provider.Id);
        return provider with { IsCurrent = true };
    }

    public void SwitchCodexProvider(string providerId)
    {
        string dbPath = Path.Combine(_homeDirectory, "cc-switch.db");
        string settingsPath = Path.Combine(_homeDirectory, "settings.json");
        if (!File.Exists(dbPath))
        {
            throw new InvalidOperationException("没有找到 cc-switch 数据库。");
        }

        using var connection = OpenConnection(dbPath, readOnly: false);
        CodexProviderSettings providerSettings = ReadProviderSettings(connection, providerId);
        using SqliteTransaction transaction = connection.BeginTransaction();

        using (SqliteCommand reset = connection.CreateCommand())
        {
            reset.Transaction = transaction;
            reset.CommandText = "update providers set is_current = 0 where app_type = 'codex'";
            reset.ExecuteNonQuery();
        }

        using (SqliteCommand update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "update providers set is_current = 1 where app_type = 'codex' and id = $id";
            update.Parameters.AddWithValue("$id", providerId);
            if (update.ExecuteNonQuery() == 0)
            {
                throw new InvalidOperationException("cc-switch 中没有这个 Codex provider。");
            }
        }

        transaction.Commit();
        WriteCurrentProviderToJson(settingsPath, providerId);
        ApplyCodexProviderSettings(providerSettings);
    }

    private static CodexProviderSettings ReadProviderSettings(SqliteConnection connection, string providerId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            select settings_config
            from providers
            where app_type = 'codex' and id = $id
            """;
        command.Parameters.AddWithValue("$id", providerId);
        object? value = command.ExecuteScalar();
        if (value is not string json || string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException("cc-switch 中这个 Codex provider 没有 settings_config。");
        }

        using JsonDocument document = JsonDocument.Parse(json);
        string config = document.RootElement.TryGetProperty("config", out JsonElement configElement)
            && configElement.ValueKind == JsonValueKind.String
            ? configElement.GetString() ?? ""
            : "";

        var auth = new JsonObject();
        if (document.RootElement.TryGetProperty("auth", out JsonElement authElement)
            && authElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in authElement.EnumerateObject())
            {
                auth[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
        }

        return new CodexProviderSettings(config, auth);
    }

    private void ApplyCodexProviderSettings(CodexProviderSettings providerSettings)
    {
        string codexHome = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex");
        Directory.CreateDirectory(codexHome);

        if (!string.IsNullOrWhiteSpace(providerSettings.ConfigToml))
        {
            string configPath = Path.Combine(codexHome, "config.toml");
            BackupFile(configPath);
            WriteAllTextAtomic(configPath, NormalizeLineEndings(providerSettings.ConfigToml));
        }

        string authPath = Path.Combine(codexHome, "auth.json");
        BackupFile(authPath);
        WriteAllTextAtomic(
            authPath,
            providerSettings.Auth.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private void BackupFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        string backupDirectory = Path.Combine(_homeDirectory, "backups");
        Directory.CreateDirectory(backupDirectory);
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string fileName = $"pocketagents-{Path.GetFileName(path)}-{timestamp}.bak";
        File.Copy(path, Path.Combine(backupDirectory, fileName), overwrite: false);
    }

    private static void WriteAllTextAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tempPath = $"{path}.pocketagents.tmp";
        File.WriteAllText(tempPath, content);
        File.Move(tempPath, path, overwrite: true);
    }

    private static string NormalizeLineEndings(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        return normalized.EndsWith('\n') ? normalized : $"{normalized}\n";
    }

    private static SqliteConnection OpenConnection(string dbPath, bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        };

        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using SqliteCommand busy = connection.CreateCommand();
        busy.CommandText = "pragma busy_timeout = 3000";
        busy.ExecuteNonQuery();
        return connection;
    }

    private static string? ReadCurrentProviderFromJson(string settingsPath)
    {
        if (!File.Exists(settingsPath))
        {
            return null;
        }

        try
        {
            using FileStream stream = OpenShared(settingsPath, FileAccess.Read);
            using JsonDocument document = JsonDocument.Parse(stream);
            return document.RootElement.TryGetProperty("currentProviderCodex", out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteCurrentProviderToJson(string settingsPath, string providerId)
    {
        JsonObject root;
        if (File.Exists(settingsPath))
        {
            using FileStream stream = OpenShared(settingsPath, FileAccess.Read);
            root = JsonNode.Parse(stream)?.AsObject() ?? [];
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            root = [];
        }

        root["currentProviderCodex"] = providerId;
        string tempPath = $"{settingsPath}.tmp";
        File.WriteAllText(tempPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tempPath, settingsPath, overwrite: true);
    }

    private static FileStream OpenShared(string path, FileAccess access)
    {
        return new FileStream(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);
    }
}

public sealed record CcSwitchCatalog(IReadOnlyList<CcSwitchProvider> Providers);

public sealed record CcSwitchProvider(
    int Number,
    string Id,
    string Name,
    bool IsCurrent,
    string ProviderType,
    string Website);

internal sealed record CodexProviderSettings(string ConfigToml, JsonObject Auth);
