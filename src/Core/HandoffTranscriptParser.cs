using System.Text.Json;

namespace PocketAgents.Core;

public sealed record HandoffTranscriptEvent(
    string Role,
    string Text,
    IReadOnlyList<AgentChoice>? Choices = null);

public static class HandoffTranscriptParser
{
    public static HandoffTranscriptEvent? Parse(AgentKind agent, string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            return agent is AgentKind.CodexCli or AgentKind.CodexDesktop ? ParseCodex(root) : ParseClaude(root);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static HandoffTranscriptEvent? ParseCodex(JsonElement root)
    {
        if (GetString(root, "type") != "event_msg" || !root.TryGetProperty("payload", out JsonElement payload))
        {
            return null;
        }

        return GetString(payload, "type") switch
        {
            "user_message" => Build("user", GetString(payload, "message")),
            "agent_message" => Build("assistant", GetString(payload, "message")),
            _ => null
        };
    }

    private static HandoffTranscriptEvent? ParseClaude(JsonElement root)
    {
        string? type = GetString(root, "type");
        if (type == "user" && root.TryGetProperty("message", out JsonElement userMessage))
        {
            if (root.TryGetProperty("isMeta", out JsonElement isMeta) && isMeta.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            return Build("user", ReadContent(userMessage));
        }

        if (type == "assistant" && root.TryGetProperty("message", out JsonElement assistantMessage))
        {
            HandoffTranscriptEvent? interaction = ReadClaudeInteraction(assistantMessage);
            if (interaction is not null)
            {
                return interaction;
            }

            return Build("assistant", ReadContent(assistantMessage));
        }

        return null;
    }

    private static HandoffTranscriptEvent? ReadClaudeInteraction(JsonElement message)
    {
        if (!message.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement item in content.EnumerateArray())
        {
            if (GetString(item, "type") != "tool_use"
                || !string.Equals(GetString(item, "name"), "AskUserQuestion", StringComparison.OrdinalIgnoreCase)
                || !item.TryGetProperty("input", out JsonElement input)
                || !input.TryGetProperty("questions", out JsonElement questions)
                || questions.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            JsonElement question = questions.EnumerateArray().FirstOrDefault();
            if (question.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var choices = new List<AgentChoice>();
            if (question.TryGetProperty("options", out JsonElement options) && options.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement option in options.EnumerateArray())
                {
                    string? label = GetString(option, "label");
                    if (!string.IsNullOrWhiteSpace(label))
                    {
                        choices.Add(new AgentChoice(label, (choices.Count + 1).ToString()));
                    }
                }
            }

            choices.Add(new AgentChoice("Type something.", (choices.Count + 1).ToString()));
            choices.Add(new AgentChoice("Chat about this", (choices.Count + 1).ToString()));
            string prompt = GetString(question, "question") ?? "请选择一个选项";
            return new HandoffTranscriptEvent("assistant", prompt, choices);
        }

        return null;
    }

    private static string ReadContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out JsonElement content))
        {
            return "";
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? "";
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        return string.Join("\n", content.EnumerateArray()
            .Where(item => GetString(item, "type") == "text")
            .Select(item => GetString(item, "text"))
            .Where(text => !string.IsNullOrWhiteSpace(text)));
    }

    private static HandoffTranscriptEvent? Build(string role, string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? null : new HandoffTranscriptEvent(role, text.Trim());
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
