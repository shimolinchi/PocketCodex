using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace PocketAgents.Core;

public interface ICcSwitchService
{
    CcSwitchCatalog LoadProviders(AgentKind agent);

    IReadOnlyList<CcSwitchModelMapping> LoadModelMappings(AgentKind agent);

    CcSwitchProvider SwitchProvider(AgentKind agent, string providerId);
}

public sealed class CcSwitchService : ICcSwitchService
{
    private readonly string _homeDirectory;
    private readonly string _userHomeDirectory;

    public CcSwitchService(string? homeDirectory = null, string? userHomeDirectory = null)
    {
        _homeDirectory = homeDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cc-switch");
        _userHomeDirectory = userHomeDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public CcSwitchCatalog LoadProviders(AgentKind agent)
    {
        string dbPath = DatabasePath();
        if (!File.Exists(dbPath))
        {
            throw new InvalidOperationException("没有找到 ~/.cc-switch/cc-switch.db。");
        }

        string appType = AppType(agent);
        var providers = new List<CcSwitchProvider>();
        using var connection = OpenConnection(dbPath, readOnly: true);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            select id, name, is_current
            from providers
            where app_type = $appType
            order by coalesce(sort_index, 999999), lower(name), id
            """;
        command.Parameters.AddWithValue("$appType", appType);
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            providers.Add(new CcSwitchProvider(
                reader.GetString(0),
                reader.IsDBNull(1) ? reader.GetString(0) : reader.GetString(1),
                !reader.IsDBNull(2) && reader.GetInt32(2) != 0));
        }

        return new CcSwitchCatalog(providers);
    }

    public IReadOnlyList<CcSwitchModelMapping> LoadModelMappings(AgentKind agent)
    {
        if (agent != AgentKind.ClaudeCli)
        {
            return [];
        }

        string dbPath = DatabasePath();
        if (!File.Exists(dbPath))
        {
            throw new InvalidOperationException("没有找到 ~/.cc-switch/cc-switch.db。");
        }

        using var connection = OpenConnection(dbPath, readOnly: true);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            select settings_config
            from providers
            where app_type = $appType and is_current = 1
            order by coalesce(sort_index, 999999), id
            limit 1
            """;
        command.Parameters.AddWithValue("$appType", AppType(agent));
        string? settingsJson = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return [];
        }

        JsonObject provider = JsonNode.Parse(settingsJson)?.AsObject()
            ?? throw new InvalidOperationException("cc-switch 配置格式无效。");
        return ReadClaudeModelMappings(provider);
    }

    public CcSwitchProvider SwitchProvider(AgentKind agent, string providerId)
    {
        string appType = AppType(agent);
        string dbPath = DatabasePath();
        using var connection = OpenConnection(dbPath, readOnly: false);
        (string name, string settingsJson) = ReadProvider(connection, appType, providerId);
        using SqliteTransaction transaction = connection.BeginTransaction();
        using (SqliteCommand reset = connection.CreateCommand())
        {
            reset.Transaction = transaction;
            reset.CommandText = "update providers set is_current = 0 where app_type = $appType";
            reset.Parameters.AddWithValue("$appType", appType);
            reset.ExecuteNonQuery();
        }

        using (SqliteCommand update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "update providers set is_current = 1 where app_type = $appType and id = $id";
            update.Parameters.AddWithValue("$appType", appType);
            update.Parameters.AddWithValue("$id", providerId);
            if (update.ExecuteNonQuery() == 0)
            {
                throw new InvalidOperationException("cc-switch 中没有找到该配置。");
            }
        }

        transaction.Commit();
        WriteCurrentProvider(appType, providerId);
        ApplyProvider(agent, settingsJson);
        return new CcSwitchProvider(providerId, name, true);
    }

    private static (string Name, string SettingsJson) ReadProvider(
        SqliteConnection connection,
        string appType,
        string providerId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "select name, settings_config from providers where app_type = $appType and id = $id";
        command.Parameters.AddWithValue("$appType", appType);
        command.Parameters.AddWithValue("$id", providerId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new InvalidOperationException("cc-switch 中没有找到该配置。");
        }

        return (reader.GetString(0), reader.GetString(1));
    }

    private static IReadOnlyList<CcSwitchModelMapping> ReadClaudeModelMappings(JsonObject provider)
    {
        if (provider["env"] is not JsonObject env)
        {
            return [];
        }

        var mappings = new List<CcSwitchModelMapping>();
        foreach (string role in new[] { "OPUS", "SONNET", "HAIKU" })
        {
            string modelKey = $"ANTHROPIC_DEFAULT_{role}_MODEL";
            string? requestModel = env[modelKey]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(requestModel))
            {
                continue;
            }

            string nameKey = $"{modelKey}_NAME";
            string name = env[nameKey]?.GetValue<string>()?.Trim() ?? requestModel.Trim();
            mappings.Add(new CcSwitchModelMapping(role, name, requestModel.Trim(), role.ToLowerInvariant()));
        }

        return mappings;
    }

    private void ApplyProvider(AgentKind agent, string settingsJson)
    {
        JsonObject provider = JsonNode.Parse(settingsJson)?.AsObject()
            ?? throw new InvalidOperationException("cc-switch 配置格式无效。");
        if (agent == AgentKind.CodexCli)
        {
            string codexHome = Path.Combine(_userHomeDirectory, ".codex");
            Directory.CreateDirectory(codexHome);
            if (provider["config"]?.GetValue<string>() is { Length: > 0 } config)
            {
                string configPath = Path.Combine(codexHome, "config.toml");
                BackupFile(configPath);
                WriteAtomic(configPath, config.TrimEnd() + Environment.NewLine);
            }

            if (provider["auth"] is JsonObject auth)
            {
                string authPath = Path.Combine(codexHome, "auth.json");
                BackupFile(authPath);
                WriteAtomic(
                    authPath,
                    auth.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }

            return;
        }

        string claudeHome = Path.Combine(_userHomeDirectory, ".claude");
        string settingsPath = Path.Combine(claudeHome, "settings.json");
        Directory.CreateDirectory(claudeHome);
        JsonObject settings = ReadObject(settingsPath);
        foreach ((string key, JsonNode? value) in provider)
        {
            settings[key] = value?.DeepClone();
        }

        BackupFile(settingsPath);
        WriteAtomic(settingsPath, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private void BackupFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        string backupDirectory = Path.Combine(_homeDirectory, "backups");
        Directory.CreateDirectory(backupDirectory);
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
        string destination = Path.Combine(backupDirectory, $"pocketagents-{Path.GetFileName(path)}-{timestamp}.bak");
        File.Copy(path, destination, overwrite: false);
    }

    private void WriteCurrentProvider(string appType, string providerId)
    {
        string settingsPath = Path.Combine(_homeDirectory, "settings.json");
        JsonObject settings = ReadObject(settingsPath);
        string suffix = appType == "claude" ? "Claude" : "Codex";
        settings[$"currentProvider{suffix}"] = providerId;
        WriteAtomic(settingsPath, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static JsonObject ReadObject(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        return JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? [];
    }

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tempPath = $"{path}.pocketagents.tmp";
        File.WriteAllText(tempPath, content);
        File.Move(tempPath, path, overwrite: true);
    }

    private string DatabasePath() => Path.Combine(_homeDirectory, "cc-switch.db");

    private static string AppType(AgentKind agent) => agent == AgentKind.ClaudeCli ? "claude" : "codex";

    private static SqliteConnection OpenConnection(string path, bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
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
}

public sealed record CcSwitchCatalog(IReadOnlyList<CcSwitchProvider> Providers);

public sealed record CcSwitchProvider(string Id, string Name, bool IsCurrent);

public sealed record CcSwitchModelMapping(
    string Role,
    string Name,
    string RequestModel,
    string SelectionValue);
