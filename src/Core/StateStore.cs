using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PocketAgents.Core;

public sealed class StateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _sync = new();
    private readonly string _path;
    private AppState _state;

    public StateStore(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _state = Load();
        Save();
    }

    public long GetTelegramOffset(string profileId)
    {
        lock (_sync)
        {
            return _state.TelegramOffsets.TryGetValue(profileId, out long offset) ? offset : 0;
        }
    }

    public bool EnsureTelegramBotIdentity(string profileId, string botToken)
    {
        string fingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(botToken.Trim())));

        lock (_sync)
        {
            if (_state.TelegramBotFingerprints.TryGetValue(profileId, out string? current)
                && current.Equals(fingerprint, StringComparison.Ordinal))
            {
                return false;
            }

            _state.TelegramBotFingerprints[profileId] = fingerprint;
            _state.TelegramOffsets.Remove(profileId);
            _state.LastChatIds.Remove(profileId);
            RemoveScopedEntries(_state.AgentSessions, profileId);
            RemoveScopedEntries(_state.ActiveHandoffs, profileId);
            _state.Transcripts.RemoveAll(item =>
                item.ProfileId.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            Save();
            return true;
        }
    }

    public void SetTelegramOffset(string profileId, long offset)
    {
        lock (_sync)
        {
            _state.TelegramOffsets[profileId] = Math.Max(offset, GetTelegramOffset(profileId));
            Save();
        }
    }

    public long? GetLastChatId(string profileId)
    {
        lock (_sync)
        {
            if (_state.LastChatIds.TryGetValue(profileId, out long chatId))
            {
                return chatId;
            }

            string prefix = $"{profileId}:";
            return _state.AgentSessions
                .Where(item => item.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.Value.UpdatedAt)
                .Select(item => long.TryParse(item.Key[prefix.Length..], out long parsed) ? (long?)parsed : null)
                .FirstOrDefault(item => item.HasValue);
        }
    }

    public void SetLastChatId(string profileId, long chatId)
    {
        lock (_sync)
        {
            _state.LastChatIds[profileId] = chatId;
            Save();
        }
    }

    public AgentSessionBinding? GetAgentSession(string profileId, long chatId)
    {
        lock (_sync)
        {
            return _state.AgentSessions.TryGetValue(BuildScopedKey(profileId, chatId), out AgentSessionBinding? binding)
                ? binding
                : null;
        }
    }

    public void SetAgentSession(string profileId, long chatId, string sessionId, string? projectId = null)
    {
        lock (_sync)
        {
            _state.AgentSessions[BuildScopedKey(profileId, chatId)] = new AgentSessionBinding(sessionId, DateTimeOffset.UtcNow, projectId);
            Save();
        }
    }

    public void ClearAgentSession(string profileId, long chatId)
    {
        lock (_sync)
        {
            if (_state.AgentSessions.Remove(BuildScopedKey(profileId, chatId)))
            {
                Save();
            }
        }
    }

    public void AddTranscript(string profileId, long chatId, string role, string text)
    {
        lock (_sync)
        {
            _state.Transcripts.Add(new TranscriptEntry(profileId, chatId, role, text, DateTimeOffset.UtcNow));
            if (_state.Transcripts.Count > 2000)
            {
                _state.Transcripts.RemoveRange(0, _state.Transcripts.Count - 2000);
            }

            Save();
        }
    }

    public ActiveHandoffBinding? GetActiveHandoff(string profileId, long chatId)
    {
        lock (_sync)
        {
            return _state.ActiveHandoffs.TryGetValue(BuildScopedKey(profileId, chatId), out ActiveHandoffBinding? binding)
                ? binding
                : null;
        }
    }

    public IReadOnlyList<(string ProfileId, long ChatId, ActiveHandoffBinding Binding)> GetActiveHandoffs()
    {
        lock (_sync)
        {
            return _state.ActiveHandoffs.Select(item =>
            {
                int separator = item.Key.LastIndexOf(':');
                string profileId = separator < 0 ? item.Key : item.Key[..separator];
                long chatId = separator < 0 || !long.TryParse(item.Key[(separator + 1)..], out long parsed) ? 0 : parsed;
                return (profileId, chatId, item.Value);
            }).Where(item => item.chatId != 0).ToList();
        }
    }

    public void SetActiveHandoff(string profileId, long chatId, ActiveHandoffBinding binding)
    {
        lock (_sync)
        {
            _state.ActiveHandoffs[BuildScopedKey(profileId, chatId)] = binding;
            Save();
        }
    }

    public bool ClearActiveHandoff(string profileId, long chatId)
    {
        lock (_sync)
        {
            bool removed = _state.ActiveHandoffs.Remove(BuildScopedKey(profileId, chatId));
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    private static string BuildScopedKey(string profileId, long chatId)
    {
        return $"{profileId}:{chatId}";
    }

    private static void RemoveScopedEntries<T>(Dictionary<string, T> entries, string profileId)
    {
        string prefix = $"{profileId}:";
        foreach (string key in entries.Keys
                     .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            entries.Remove(key);
        }
    }

    private AppState Load()
    {
        if (!File.Exists(_path))
        {
            return new AppState();
        }

        try
        {
            string json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<AppState>(json, JsonOptions) ?? new AppState();
        }
        catch
        {
            return new AppState();
        }
    }

    private void Save()
    {
        string tempPath = $"{_path}.tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(_state, JsonOptions));
        File.Move(tempPath, _path, overwrite: true);
    }
}

public sealed class AppState
{
    public Dictionary<string, string> TelegramBotFingerprints { get; set; } = [];

    public Dictionary<string, long> TelegramOffsets { get; set; } = [];

    public Dictionary<string, long> LastChatIds { get; set; } = [];

    public Dictionary<string, AgentSessionBinding> AgentSessions { get; set; } = [];

    public List<TranscriptEntry> Transcripts { get; set; } = [];

    public Dictionary<string, ActiveHandoffBinding> ActiveHandoffs { get; set; } = [];
}

public sealed record AgentSessionBinding(string SessionId, DateTimeOffset UpdatedAt, string? ProjectId = null);

public sealed record TranscriptEntry(string ProfileId, long ChatId, string Role, string Text, DateTimeOffset Timestamp);

public sealed record ActiveHandoffBinding(
    string SessionId,
    AgentKind Agent,
    string TmuxSession,
    string TranscriptPath,
    long TranscriptOffset,
    string? PendingMobilePrompt,
    DateTimeOffset StartedAt);
