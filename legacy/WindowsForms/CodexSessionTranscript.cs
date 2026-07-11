using System.Text.Json;

namespace PocketAgents.App;

public static class CodexSessionTranscript
{
    public static string? FindSessionPath(string threadId)
    {
        string sessionsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex",
            "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        try
        {
            return Directory
                .EnumerateFiles(sessionsRoot, $"*{threadId}*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public static long CountLines(string path)
    {
        long count = 0;
        foreach (string _ in ReadSharedLines(path))
        {
            count++;
        }

        return count;
    }

    public static IReadOnlyList<CodexTranscriptMessage> ReadMessagesAfter(string path, long lineOffset, out long nextLineOffset)
    {
        var messages = new List<CodexTranscriptMessage>();
        long lineNumber = 0;
        foreach (string line in ReadSharedLines(path))
        {
            lineNumber++;
            if (lineNumber <= lineOffset || string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            CodexTranscriptMessage? message = TryParseMessage(line, lineNumber);
            if (message is not null)
            {
                messages.Add(message);
            }
        }

        nextLineOffset = Math.Max(lineOffset, lineNumber);
        return messages;
    }

    public static IReadOnlyList<CodexTranscriptMessage> ReadTurnMessagesEndingAt(string path, long finalLineNumber)
    {
        var messages = new List<CodexTranscriptMessage>();
        foreach ((string line, long lineNumber) in ReadSharedLinesWithNumbers(path))
        {
            if (lineNumber > finalLineNumber)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            CodexTranscriptMessage? message = TryParseMessage(line, lineNumber);
            if (message is null)
            {
                continue;
            }

            if (message.Phase == "final_answer" && message.LineNumber < finalLineNumber)
            {
                messages.Clear();
                continue;
            }

            messages.Add(message);
        }

        return messages;
    }

    public static IReadOnlyList<CodexTranscriptMessage> ReadLatestTurnMessagesForFinalText(string path, string finalText)
    {
        string target = NormalizeMessageText(finalText);
        long finalLineNumber = 0;
        foreach ((string line, long lineNumber) in ReadSharedLinesWithNumbers(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            CodexTranscriptMessage? message = TryParseMessage(line, lineNumber);
            if (message?.Phase == "final_answer"
                && NormalizeMessageText(message.Text).Equals(target, StringComparison.Ordinal))
            {
                finalLineNumber = message.LineNumber;
            }
        }

        return finalLineNumber == 0 ? [] : ReadTurnMessagesEndingAt(path, finalLineNumber);
    }

    private static CodexTranscriptMessage? TryParseMessage(string line, long lineNumber)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (GetString(root, "type") != "event_msg"
                || !root.TryGetProperty("payload", out JsonElement payload)
                || GetString(payload, "type") != "agent_message")
            {
                return null;
            }

            string? phase = GetString(payload, "phase");
            if (phase is not ("commentary" or "final_answer"))
            {
                return null;
            }

            string? text = GetString(payload, "message") ?? GetString(payload, "text");
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            DateTimeOffset? timestamp = TryGetDate(root, "timestamp") ?? TryGetDate(payload, "timestamp");
            string? itemId = GetString(payload, "item_id") ?? GetString(payload, "id");
            string key = string.IsNullOrWhiteSpace(itemId)
                ? $"{lineNumber}:{StableTextKey(text)}"
                : itemId;
            return new CodexTranscriptMessage(key, phase, text.Trim(), timestamp, lineNumber);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<string> ReadSharedLines(string path)
    {
        using FileStream? stream = TryOpenShared(path);
        if (stream is null)
        {
            yield break;
        }

        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private static IEnumerable<(string Line, long LineNumber)> ReadSharedLinesWithNumbers(string path)
    {
        long lineNumber = 0;
        foreach (string line in ReadSharedLines(path))
        {
            lineNumber++;
            yield return (line, lineNumber);
        }
    }

    private static FileStream? TryOpenShared(string path)
    {
        try
        {
            return new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
    }

    private static DateTimeOffset? TryGetDate(JsonElement element, string propertyName)
    {
        string? value = GetString(element, propertyName);
        return DateTimeOffset.TryParse(value, out DateTimeOffset parsed) ? parsed : null;
    }

    private static string StableTextKey(string text)
    {
        return text.GetHashCode(StringComparison.Ordinal).ToString("x");
    }

    private static string NormalizeMessageText(string text)
    {
        return string.Join(' ', text.Split(default(string[]), StringSplitOptions.RemoveEmptyEntries));
    }
}

public sealed record CodexTranscriptMessage(string Key, string Phase, string Text, DateTimeOffset? Timestamp, long LineNumber);
