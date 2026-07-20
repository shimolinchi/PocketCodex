namespace PocketAgents.App;

public sealed class AppLog
{
    private readonly object _sync = new();
    private readonly List<LogEntry> _entries = [];

    public event EventHandler<LogEntry>? EntryAdded;

    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_sync)
            {
                return _entries.ToArray();
            }
        }
    }

    public void Info(string message) => Write("INFO", message);

    public void Debug(string message) => Write("DEBUG", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, message);
        lock (_sync)
        {
            _entries.Add(entry);
            if (_entries.Count > 500)
            {
                _entries.RemoveRange(0, _entries.Count - 500);
            }
        }

        EntryAdded?.Invoke(this, entry);
    }
}

public sealed record LogEntry(DateTimeOffset Timestamp, string Level, string Message)
{
    public override string ToString()
    {
        return $"[{Timestamp:HH:mm:ss}] {Level} {Message}";
    }
}
