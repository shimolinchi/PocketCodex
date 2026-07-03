using System.Text.Json;

namespace PocketCodex.App;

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

    public ChatBinding? GetBinding(long chatId)
    {
        lock (_sync)
        {
            return _state.Bindings.TryGetValue(chatId.ToString(), out var binding) ? binding : null;
        }
    }

    public void SetBinding(long chatId, string projectId, string threadId)
    {
        lock (_sync)
        {
            _state.Bindings[chatId.ToString()] = new ChatBinding(projectId, threadId, DateTimeOffset.UtcNow);
            Save();
        }
    }

    public void SetSelectionCatalog(long chatId, SelectionCatalog catalog)
    {
        lock (_sync)
        {
            _state.SelectionCatalogs[chatId.ToString()] = catalog;
            Save();
        }
    }

    public SelectionCatalog? GetSelectionCatalog(long chatId)
    {
        lock (_sync)
        {
            return _state.SelectionCatalogs.TryGetValue(chatId.ToString(), out SelectionCatalog? catalog) ? catalog : null;
        }
    }

    public void AddTranscript(long chatId, string role, string text)
    {
        lock (_sync)
        {
            _state.Transcripts.Add(new TranscriptEntry(chatId, role, text, DateTimeOffset.UtcNow));
            if (_state.Transcripts.Count > 1000)
            {
                _state.Transcripts.RemoveRange(0, _state.Transcripts.Count - 1000);
            }

            Save();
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
    public Dictionary<string, ChatBinding> Bindings { get; set; } = [];

    public Dictionary<string, SelectionCatalog> SelectionCatalogs { get; set; } = [];

    public List<TranscriptEntry> Transcripts { get; set; } = [];
}

public sealed record ChatBinding(string ProjectId, string ThreadId, DateTimeOffset UpdatedAt);

public sealed record SelectionCatalog(DateTimeOffset UpdatedAt, List<ProjectSelection> Projects);

public sealed record ProjectSelection(int Number, string Id, string Name, List<ThreadSelection> Threads);

public sealed record ThreadSelection(int Number, string Id, string Title);

public sealed record TranscriptEntry(long ChatId, string Role, string Text, DateTimeOffset Timestamp);
