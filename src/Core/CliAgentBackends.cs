using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PocketAgents.Core;

public sealed class CodexCliBackend : CliAgentBackend
{
    public override AgentKind Kind => AgentKind.CodexCli;

    protected override void BuildArguments(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        bool forceNewSession,
        string prompt,
        List<string> args)
    {
        if (!profile.DangerousBypass)
        {
            AddOption(args, "--ask-for-approval", MapCodexApprovalPolicy(profile.ApprovalPolicy));
        }

        args.Add("exec");
        bool resume = !forceNewSession && !string.IsNullOrWhiteSpace(binding?.SessionId);
        if (resume)
        {
            args.Add("resume");
            args.Add("--json");
            if (!string.IsNullOrWhiteSpace(profile.Model))
            {
                args.Add("--model");
                args.Add(profile.Model);
            }

            if (profile.DangerousBypass)
            {
                args.Add("--dangerously-bypass-approvals-and-sandbox");
            }

            args.AddRange(profile.ExtraArguments);
            args.Add(binding!.SessionId);
            args.Add(prompt);
            return;
        }

        args.Add("--json");
        args.Add("-C");
        args.Add(profile.EffectiveWorkspace);
        if (!string.IsNullOrWhiteSpace(profile.Model))
        {
            args.Add("--model");
            args.Add(profile.Model);
        }

        if (profile.DangerousBypass)
        {
            args.Add("--dangerously-bypass-approvals-and-sandbox");
        }
        else
        {
            AddOption(args, "--sandbox", profile.SandboxMode);
        }

        args.AddRange(profile.ExtraArguments);
        args.Add(prompt);
    }

    protected override ParsedCliOutput ParseOutput(string stdout, string stderr)
    {
        return CliJsonParser.Parse(stdout, stderr, preferJson: true);
    }

    private static string MapCodexApprovalPolicy(string approvalPolicy)
    {
        return approvalPolicy.Trim().ToLowerInvariant() switch
        {
            "" => "on-request",
            "manual" => "on-request",
            "plan" => "on-request",
            "acceptedits" => "on-request",
            "auto" => "on-failure",
            "dontask" => "never",
            "bypasspermissions" => "never",
            _ => approvalPolicy
        };
    }
}

public sealed class ClaudeCliBackend : CliAgentBackend
{
    public override AgentKind Kind => AgentKind.ClaudeCli;

    protected override void BuildArguments(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        bool forceNewSession,
        string prompt,
        List<string> args)
    {
        args.Add("-p");
        args.Add(prompt);
        args.Add("--output-format");
        args.Add("stream-json");
        args.Add("--verbose");

        if (!forceNewSession && !string.IsNullOrWhiteSpace(binding?.SessionId))
        {
            args.Add("--resume");
            args.Add(binding.SessionId);
        }

        if (!string.IsNullOrWhiteSpace(profile.Model))
        {
            args.Add("--model");
            args.Add(profile.Model);
        }

        if (profile.DangerousBypass)
        {
            args.Add("--dangerously-skip-permissions");
        }
        else
        {
            AddOption(args, "--permission-mode", MapClaudePermissionMode(profile.ApprovalPolicy));
        }

        args.AddRange(profile.ExtraArguments);
    }

    protected override ParsedCliOutput ParseOutput(string stdout, string stderr)
    {
        return CliJsonParser.Parse(stdout, stderr, preferJson: true);
    }

    private static string MapClaudePermissionMode(string approvalPolicy)
    {
        return approvalPolicy.Trim().ToLowerInvariant() switch
        {
            "never" => "dontAsk",
            "on-failure" => "auto",
            "untrusted" => "manual",
            "on-request" => "manual",
            "" => "manual",
            _ => approvalPolicy
        };
    }
}

public abstract class CliAgentBackend : IAgentBackend
{
    public abstract AgentKind Kind { get; }

    public IReadOnlyList<string> BuildCommandArguments(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        string prompt,
        bool forceNewSession)
    {
        var args = new List<string>();
        BuildArguments(profile, binding, forceNewSession, prompt, args);
        return args;
    }

    public Task<AgentStatus> CheckStatusAsync(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        CancellationToken cancellationToken)
    {
        string cli = profile.EffectiveCliPath;
        string workspace = Path.GetFullPath(profile.EffectiveWorkspace);
        bool found = Path.IsPathRooted(cli) ? File.Exists(cli) : ResolveExecutable(cli) is not null;
        string status = found
            ? $"{profile.EffectiveName}: CLI '{cli}' configured. Workspace: {workspace}"
            : $"{profile.EffectiveName}: CLI '{cli}' was not found on PATH. Workspace: {workspace}";
        return Task.FromResult(new AgentStatus(found, status, binding?.SessionId));
    }

    public async Task<AgentRunResult> StartOrResumeAsync(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        string prompt,
        bool forceNewSession,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(profile.EffectiveWorkspace);
        var args = new List<string>();
        BuildArguments(profile, binding, forceNewSession, prompt, args);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(profile.RunTimeoutSeconds, 30, 24 * 60 * 60)));

        CliProcessResult process;
        try
        {
            process = await RunProcessAsync(
                profile.EffectiveCliPath,
                args,
                profile.EffectiveWorkspace,
                onEvent,
                ShouldKeepStandardInputOpen(profile),
                timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return new AgentRunResult(
                $"{profile.EffectiveName} timed out after {profile.RunTimeoutSeconds} seconds.",
                [],
                binding?.SessionId,
                [],
                -1,
                "");
        }

        ParsedCliOutput parsed = ParseOutput(process.StandardOutput, process.StandardError);

        foreach (AgentRunEvent item in parsed.Events.Where(item => item.RequiresResponse))
        {
            if (onEvent is not null)
            {
                await onEvent(item, cancellationToken);
            }
        }

        if (process.ExitCode != 0)
        {
            return new AgentRunResult(
                BuildFailureMessage(profile, args, process),
                [],
                parsed.SessionId ?? binding?.SessionId,
                parsed.Events,
                process.ExitCode,
                process.StandardError);
        }

        string text = string.IsNullOrWhiteSpace(parsed.Text)
            ? NonEmpty(process.StandardOutput, process.StandardError, "CLI completed without output.")
            : parsed.Text;

        return new AgentRunResult(
            text.Trim(),
            FileSendPolicy.ExtractFileReferences(text),
            parsed.SessionId ?? binding?.SessionId,
            parsed.Events,
            process.ExitCode,
            process.StandardError);
    }

    public Task<IReadOnlyList<AgentSessionInfo>> ListSessionsAsync(BotProfileConfig profile, CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentSessionInfo> sessions = [];
        return Task.FromResult(sessions);
    }

    public Task ResetSessionAsync(BotProfileConfig profile, AgentSessionBinding? binding, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    protected abstract void BuildArguments(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        bool forceNewSession,
        string prompt,
        List<string> args);

    protected abstract ParsedCliOutput ParseOutput(string stdout, string stderr);

    protected static void AddOption(List<string> args, string name, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        args.Add(name);
        args.Add(value);
    }

    private static async Task<CliProcessResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        bool keepStandardInputOpen,
        CancellationToken cancellationToken)
    {
        string executable = Path.IsPathRooted(fileName) ? fileName : ResolveExecutable(fileName) ?? fileName;
        bool useCommandShell = OperatingSystem.IsWindows()
            && Path.GetExtension(executable) is { } extension
            && (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase));

        var psi = new ProcessStartInfo
        {
            FileName = useCommandShell
                ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe"
                : executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (useCommandShell)
        {
            string command = BuildWindowsShellCommand(executable, arguments);
            psi.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            foreach (string argument in arguments)
            {
                psi.ArgumentList.Add(argument);
            }
        }

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var handledInteractionKeys = new HashSet<string>(StringComparer.Ordinal);
        object interactionLock = new();
        using var stdinLock = new SemaphoreSlim(1, 1);

        bool standardInputOpen = true;
        try
        {
            process.Start();
            if (!keepStandardInputOpen)
            {
                process.StandardInput.Close();
                standardInputOpen = false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or Win32Exception)
        {
            return new CliProcessResult(127, "", ex.Message);
        }

        async Task WriteResponseAsync(AgentRunEvent interaction)
        {
            if (onEvent is null)
            {
                return;
            }

            string? response = await onEvent(interaction, cancellationToken);
            if (!string.IsNullOrWhiteSpace(response) && standardInputOpen && !process.HasExited)
            {
                await stdinLock.WaitAsync(cancellationToken);
                try
                {
                    if (standardInputOpen && !process.HasExited)
                    {
                        await process.StandardInput.WriteLineAsync(response.AsMemory(), cancellationToken);
                        await process.StandardInput.FlushAsync(cancellationToken);
                    }
                }
                finally
                {
                    stdinLock.Release();
                }
            }
        }

        bool TryRememberInteraction(AgentRunEvent interaction)
        {
            string key = !string.IsNullOrWhiteSpace(interaction.InteractionId)
                ? $"{interaction.Kind}:{interaction.InteractionId}"
                : CliPlainPromptParser.GetInteractionKey(interaction);
            lock (interactionLock)
            {
                return handledInteractionKeys.Add(key);
            }
        }

        async Task TryHandleCompleteLineAsync(string line, bool allowPlainPrompt)
        {
            if (onEvent is null)
            {
                return;
            }

            if (CliJsonParser.TryParseInteraction(line, out AgentRunEvent? jsonInteraction)
                && jsonInteraction is { RequiresResponse: true }
                && TryRememberInteraction(jsonInteraction))
            {
                await WriteResponseAsync(jsonInteraction);
                return;
            }

            if (allowPlainPrompt
                && CliPlainPromptParser.TryParseInteraction(line, out AgentRunEvent? plainInteraction)
                && plainInteraction is { RequiresResponse: true }
                && TryRememberInteraction(plainInteraction))
            {
                await WriteResponseAsync(plainInteraction);
            }
        }

        async Task TryHandlePlainWindowAsync(string text)
        {
            if (onEvent is null)
            {
                return;
            }

            if (CliPlainPromptParser.TryParseInteraction(text, out AgentRunEvent? interaction)
                && interaction is { RequiresResponse: true }
                && TryRememberInteraction(interaction))
            {
                await WriteResponseAsync(interaction);
            }
        }

        async Task ReadStreamAsync(TextReader reader, StringBuilder target, bool allowPlainPrompt)
        {
            var line = new StringBuilder();
            var recent = new StringBuilder();
            char[] buffer = new char[256];
            while (true)
            {
                int read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                target.Append(buffer, 0, read);
                recent.Append(buffer, 0, read);
                TrimStart(recent, 4000);

                for (int i = 0; i < read; i++)
                {
                    char ch = buffer[i];
                    if (ch is '\r' or '\n')
                    {
                        string completeLine = line.ToString();
                        line.Clear();
                        if (!string.IsNullOrWhiteSpace(completeLine))
                        {
                            await TryHandleCompleteLineAsync(completeLine, allowPlainPrompt);
                        }

                        continue;
                    }

                    line.Append(ch);
                }

                await TryHandlePlainWindowAsync(recent.ToString());
            }

            if (line.Length > 0)
            {
                await TryHandleCompleteLineAsync(line.ToString(), allowPlainPrompt: false);
            }
        }

        Task readOut = Task.Run(
            () => ReadStreamAsync(process.StandardOutput, stdout, allowPlainPrompt: true),
            cancellationToken);
        Task readErr = Task.Run(
            () => ReadStreamAsync(process.StandardError, stderr, allowPlainPrompt: true),
            cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(readOut, readErr);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        return new CliProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static string BuildFailureMessage(BotProfileConfig profile, IReadOnlyList<string> args, CliProcessResult process)
    {
        string stderr = string.IsNullOrWhiteSpace(process.StandardError) ? "(no stderr)" : process.StandardError.Trim();
        string stdout = string.IsNullOrWhiteSpace(process.StandardOutput) ? "" : $"\n\nstdout:\n{TrimLong(process.StandardOutput.Trim(), 1200)}";
        return $"{profile.EffectiveName} exited with code {process.ExitCode}.\n\nCommand: {profile.EffectiveCliPath} {FormatArgsForDisplay(args)}\n\nstderr:\n{TrimLong(stderr, 1600)}{stdout}";
    }

    private static string FormatArgsForDisplay(IEnumerable<string> args)
    {
        return string.Join(' ', args.Select(arg => arg.Contains(' ') ? $"\"{arg.Replace("\"", "\\\"", StringComparison.Ordinal)}\"" : arg));
    }

    private static string NonEmpty(string first, string second, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(first))
        {
            return first;
        }

        return !string.IsNullOrWhiteSpace(second) ? second : fallback;
    }

    private static bool ShouldKeepStandardInputOpen(BotProfileConfig profile)
    {
        if (profile.DangerousBypass)
        {
            return false;
        }

        return profile.ApprovalPolicy.Trim().ToLowerInvariant() is not ("never" or "dontask" or "bypasspermissions");
    }

    private static string? ResolveExecutable(string fileName)
    {
        bool includeWindowsPathExt = OperatingSystem.IsWindows();
        foreach (string directory in ExecutableSearchDirectories())
        {
            foreach (string candidate in GetExecutableCandidates(directory, fileName, includeWindowsPathExt))
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> ExecutableSearchDirectories()
    {
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return directory;
        }

        if (OperatingSystem.IsMacOS())
        {
            yield return "/opt/homebrew/bin";
            yield return "/usr/local/bin";
            yield return "/Applications/ChatGPT.app/Contents/Resources";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "ChatGPT.app", "Contents", "Resources");
        }
    }

    internal static IEnumerable<string> GetExecutableCandidates(string directory, string fileName, bool includeWindowsPathExt)
    {
        string candidate = Path.Combine(directory, fileName);
        yield return candidate;

        if (!includeWindowsPathExt || Path.HasExtension(fileName))
        {
            yield break;
        }

        string pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD";
        foreach (string extension in pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return candidate + extension;
        }
    }

    internal static string BuildWindowsShellCommand(string executable, IReadOnlyList<string> arguments)
    {
        return string.Join(' ', [QuoteWindowsShellArg(executable), .. arguments.Select(QuoteWindowsShellArg)]);
    }

    internal static string QuoteWindowsShellArg(string value)
    {
        if (value.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuotes = value.Any(char.IsWhiteSpace)
            || value.IndexOfAny(['"', '&', '|', '<', '>', '^', '(', ')', '%', '!']) >= 0;
        if (!needsQuotes)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }

    private static string TrimLong(string value, int max)
    {
        return value.Length <= max ? value : $"{value[..max]}\n...";
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private static void TrimStart(StringBuilder builder, int maxLength)
    {
        if (builder.Length > maxLength)
        {
            builder.Remove(0, builder.Length - maxLength);
        }
    }
}

public sealed record ParsedCliOutput(
    string Text,
    string? SessionId,
    IReadOnlyList<AgentRunEvent> Events);

internal sealed record CliProcessResult(int ExitCode, string StandardOutput, string StandardError);

internal static class CliJsonParser
{
    private static readonly string[] TextPropertyNames = ["result", "text", "message", "content", "item", "output", "response", "summary", "prompt", "description", "input", "questions", "question"];

    public static ParsedCliOutput Parse(string stdout, string stderr, bool preferJson)
    {
        var events = new List<AgentRunEvent>();
        var finalTexts = new List<string>();
        string? sessionId = null;
        bool sawJson = false;

        foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParseObject(line, out JsonDocument document))
            {
                continue;
            }

            using (document)
            {
                sawJson = true;
                JsonElement root = document.RootElement;
                sessionId ??= FindString(root, "session_id")
                    ?? FindString(root, "sessionId")
                    ?? FindString(root, "thread_id")
                    ?? FindString(root, "threadId")
                    ?? FindString(root, "conversation_id")
                    ?? FindString(root, "conversationId")
                    ?? FindString(root, "session");
                string type = FindString(root, "type") ?? FindString(root, "event") ?? "";
                string? text = ExtractText(root);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                bool isFinal = type.Contains("result", StringComparison.OrdinalIgnoreCase)
                    || type.Contains("final", StringComparison.OrdinalIgnoreCase)
                    || root.TryGetProperty("result", out _)
                    || IsCodexAgentMessageCompleted(root, type);

                if (isFinal)
                {
                    finalTexts.Add(text);
                }
                else if (type.Contains("assistant", StringComparison.OrdinalIgnoreCase)
                    || type.Contains("message", StringComparison.OrdinalIgnoreCase)
                    || type.Contains("progress", StringComparison.OrdinalIgnoreCase)
                    || type.Contains("tool", StringComparison.OrdinalIgnoreCase))
                {
                    events.Add(new AgentRunEvent(string.IsNullOrWhiteSpace(type) ? "message" : type, text, DateTimeOffset.UtcNow));
                }
            }
        }

        string final = finalTexts.LastOrDefault(text => !string.IsNullOrWhiteSpace(text))
            ?? events.LastOrDefault(item => item.Kind.Contains("assistant", StringComparison.OrdinalIgnoreCase))?.Text
            ?? "";

        if (!preferJson || !sawJson)
        {
            final = stdout.Trim();
        }

        if (string.IsNullOrWhiteSpace(final) && !string.IsNullOrWhiteSpace(stderr) && !sawJson)
        {
            final = stderr.Trim();
        }

        return new ParsedCliOutput(final, sessionId, events);
    }

    public static bool TryParseInteraction(string line, out AgentRunEvent? interaction)
    {
        interaction = null;
        if (!TryParseObject(line, out JsonDocument document))
        {
            return false;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            string type = FindString(root, "type") ?? FindString(root, "event") ?? "";
            string toolName = FindString(root, "name") ?? "";
            if (!LooksInteractive(type, toolName, root))
            {
                return false;
            }

            IReadOnlyList<AgentChoice> choices = ExtractChoices(root);
            if (toolName.Equals("AskUserQuestion", StringComparison.OrdinalIgnoreCase))
            {
                choices = choices
                    .Select((choice, index) => new AgentChoice(choice.Label, (index + 1).ToString()))
                    .ToList();
                if (choices.Count == 3
                    && choices.All(choice => !choice.Label.Contains("chat", StringComparison.OrdinalIgnoreCase)))
                {
                    choices = [.. choices, new AgentChoice("Chat with Claude", "4")];
                }
            }
            if (choices.Count == 0)
            {
                choices =
                [
                    new AgentChoice("批准", "approve"),
                    new AgentChoice("拒绝", "deny")
                ];
            }

            string text = ExtractText(root) ?? "CLI 正在等待你的选择。";
            string interactionId = FindString(root, "id")
                ?? FindString(root, "request_id")
                ?? FindString(root, "approval_id")
                ?? FindString(root, "interaction_id")
                ?? Guid.NewGuid().ToString("N");
            interaction = new AgentRunEvent(
                string.IsNullOrWhiteSpace(type) ? "interaction" : type,
                text,
                DateTimeOffset.UtcNow,
                interactionId,
                choices,
                RequiresResponse: true);
            return true;
        }
    }

    private static bool LooksInteractive(string type, string toolName, JsonElement root)
    {
        if (toolName.Equals("AskUserQuestion", StringComparison.OrdinalIgnoreCase) && HasChoices(root))
        {
            return true;
        }

        if (type.Contains("approval", StringComparison.OrdinalIgnoreCase)
            || type.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || type.Contains("interaction", StringComparison.OrdinalIgnoreCase)
            || type.Contains("choice", StringComparison.OrdinalIgnoreCase)
            || type.Contains("select", StringComparison.OrdinalIgnoreCase)
            || type.Contains("confirm", StringComparison.OrdinalIgnoreCase)
            || type.Contains("plan", StringComparison.OrdinalIgnoreCase))
        {
            return HasChoices(root) || type.Contains("approval", StringComparison.OrdinalIgnoreCase) || type.Contains("permission", StringComparison.OrdinalIgnoreCase);
        }

        return HasChoices(root)
            && (root.TryGetProperty("requires_response", out JsonElement requiresResponse) && requiresResponse.ValueKind == JsonValueKind.True
                || root.TryGetProperty("interactive", out JsonElement interactive) && interactive.ValueKind == JsonValueKind.True);
    }

    private static bool IsCodexAgentMessageCompleted(JsonElement root, string type)
    {
        if (!type.Equals("item.completed", StringComparison.OrdinalIgnoreCase)
            || !root.TryGetProperty("item", out JsonElement item)
            || item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string itemType = FindString(item, "type") ?? "";
        return itemType.Equals("agent_message", StringComparison.OrdinalIgnoreCase)
            || itemType.Equals("assistant_message", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasChoices(JsonElement root)
    {
        return TryFindProperty(root, "choices", out JsonElement choices) && choices.ValueKind == JsonValueKind.Array
            || TryFindProperty(root, "options", out JsonElement options) && options.ValueKind == JsonValueKind.Array
            || TryFindProperty(root, "actions", out JsonElement actions) && actions.ValueKind == JsonValueKind.Array;
    }

    private static bool TryParseObject(string line, out JsonDocument document)
    {
        document = null!;
        string trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            document = JsonDocument.Parse(trimmed);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName)
                    && property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    return property.Value.ToString();
                }

                string? nested = FindString(property.Value, propertyName);
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    return nested;
                }
            }
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                string? nested = FindString(item, propertyName);
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static string? ExtractText(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (JsonElement item in element.EnumerateArray())
            {
                string? text = ExtractText(item);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add(text);
                }
            }

            return parts.Count == 0 ? null : string.Join('\n', parts);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string name in TextPropertyNames)
        {
            if (element.TryGetProperty(name, out JsonElement property))
            {
                string? text = ExtractText(property);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static IReadOnlyList<AgentChoice> ExtractChoices(JsonElement element)
    {
        foreach (string name in new[] { "choices", "options", "actions" })
        {
            if (TryFindProperty(element, name, out JsonElement choices) && choices.ValueKind == JsonValueKind.Array)
            {
                var result = new List<AgentChoice>();
                foreach (JsonElement item in choices.EnumerateArray())
                {
                    AgentChoice? choice = ParseChoice(item);
                    if (choice is not null)
                    {
                        result.Add(choice);
                    }
                }

                if (result.Count > 0)
                {
                    return result;
                }
            }
        }

        return [];
    }

    private static AgentChoice? ParseChoice(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            string? stringValue = item.GetString();
            return string.IsNullOrWhiteSpace(stringValue) ? null : new AgentChoice(stringValue, stringValue);
        }

        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string label = FindString(item, "label")
            ?? FindString(item, "title")
            ?? FindString(item, "text")
            ?? FindString(item, "name")
            ?? FindString(item, "display")
            ?? "";
        string value = FindString(item, "value")
            ?? FindString(item, "id")
            ?? FindString(item, "action")
            ?? FindString(item, "key")
            ?? label;
        return string.IsNullOrWhiteSpace(label) && string.IsNullOrWhiteSpace(value)
            ? null
            : new AgentChoice(string.IsNullOrWhiteSpace(label) ? value : label, value);
    }

    private static bool TryFindProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName))
                {
                    value = property.Value;
                    return true;
                }

                if (TryFindProperty(property.Value, propertyName, out value))
                {
                    return true;
                }
            }
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (TryFindProperty(item, propertyName, out value))
                {
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}

internal static class CliPlainPromptParser
{
    private const int MaxPromptLength = 2000;

    public static bool TryParseInteraction(string text, out AgentRunEvent? interaction)
    {
        interaction = null;
        string prompt = NormalizePrompt(text);
        if (string.IsNullOrWhiteSpace(prompt)
            || prompt.Length > MaxPromptLength
            || prompt.TrimStart().StartsWith('{'))
        {
            return false;
        }

        IReadOnlyList<AgentChoice> choices;
        if (TryParseNumberedChoices(prompt, out choices))
        {
            interaction = BuildInteraction(prompt, choices);
            return true;
        }

        if (TryParseYesNoPrompt(prompt, out choices))
        {
            interaction = BuildInteraction(prompt, choices);
            return true;
        }

        if (TryParseWordChoices(prompt, out choices))
        {
            interaction = BuildInteraction(prompt, choices);
            return true;
        }

        if (LooksLikeApprovalPrompt(prompt))
        {
            interaction = BuildInteraction(prompt, ApprovalChoices(useYesNoValues: true));
            return true;
        }

        return false;
    }

    public static string GetInteractionKey(AgentRunEvent interaction)
    {
        string choices = string.Join('|', (interaction.Choices ?? []).Select(choice => $"{choice.Label}={choice.Value}"));
        return $"{interaction.Kind}:{interaction.Text}:{choices}";
    }

    private static AgentRunEvent BuildInteraction(string prompt, IReadOnlyList<AgentChoice> choices)
    {
        return new AgentRunEvent(
            "plain_prompt",
            prompt,
            DateTimeOffset.UtcNow,
            Guid.NewGuid().ToString("N"),
            choices,
            RequiresResponse: true);
    }

    private static bool TryParseYesNoPrompt(string prompt, out IReadOnlyList<AgentChoice> choices)
    {
        choices = [];
        if (!Regex.IsMatch(prompt, @"(?i)(\[[yn]/[yn]\]|\([yn]/[yn]\)|\byes/no\b|\by/n\b)"))
        {
            return false;
        }

        if (!LooksLikePromptTail(prompt) && !LooksLikeApprovalPrompt(prompt))
        {
            return false;
        }

        choices = LooksLikeApprovalPrompt(prompt)
            ? ApprovalChoices(useYesNoValues: true)
            : [new AgentChoice("是", "y"), new AgentChoice("否", "n")];
        return true;
    }

    private static bool TryParseWordChoices(string prompt, out IReadOnlyList<AgentChoice> choices)
    {
        choices = [];
        Match match = Regex.Match(prompt, @"(?i)[\[(]\s*([a-z][a-z0-9_-]{1,24})\s*/\s*([a-z][a-z0-9_-]{1,24})\s*[\])]");
        if (!match.Success || !LooksLikePromptTail(prompt))
        {
            return false;
        }

        string first = match.Groups[1].Value;
        string second = match.Groups[2].Value;
        if (first.Equals("y", StringComparison.OrdinalIgnoreCase)
            || first.Equals("n", StringComparison.OrdinalIgnoreCase)
            || second.Equals("y", StringComparison.OrdinalIgnoreCase)
            || second.Equals("n", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        choices =
        [
            new AgentChoice(ToChoiceLabel(first), first),
            new AgentChoice(ToChoiceLabel(second), second)
        ];
        return true;
    }

    private static bool TryParseNumberedChoices(string prompt, out IReadOnlyList<AgentChoice> choices)
    {
        choices = [];
        if (!Regex.IsMatch(prompt, @"(?im)(select|choose|option|plan|proceed|continue|approval|permission|what would|how do you want)")
            && !Regex.IsMatch(prompt, @"(?m)(^|\n)\s*(>|»|❯)\s*$"))
        {
            return false;
        }

        MatchCollection matches = Regex.Matches(prompt, @"(?m)^\s*(?:[>»❯]\s*)?(\d{1,2})[\.)]\s+(.{1,90})\s*$");
        if (matches.Count < 2)
        {
            return false;
        }

        var result = new List<AgentChoice>();
        foreach (Match match in matches.Take(8))
        {
            string value = match.Groups[1].Value;
            string label = match.Groups[2].Value.Trim();
            result.Add(new AgentChoice(string.IsNullOrWhiteSpace(label) ? value : label, value));
        }

        choices = result;
        return true;
    }

    private static bool LooksLikeApprovalPrompt(string prompt)
    {
        return Regex.IsMatch(prompt, @"(?i)(approve|approval|allow|permission|permit|authorize|execute|command|shell|tool|run|apply|accept)")
            && LooksLikePromptTail(prompt);
    }

    private static bool LooksLikePromptTail(string prompt)
    {
        string trimmed = prompt.TrimEnd();
        return trimmed.EndsWith('?')
            || trimmed.EndsWith(':')
            || trimmed.EndsWith('>')
            || Regex.IsMatch(trimmed, @"(?i)(\[[^\]]+/[^\]]+\]|\([^)]+/[^)]+\))\s*$");
    }

    private static IReadOnlyList<AgentChoice> ApprovalChoices(bool useYesNoValues)
    {
        return
        [
            new AgentChoice("批准", useYesNoValues ? "y" : "approve"),
            new AgentChoice("拒绝", useYesNoValues ? "n" : "deny")
        ];
    }

    private static string NormalizePrompt(string text)
    {
        string prompt = text.Replace("\r", "", StringComparison.Ordinal).Trim();
        if (prompt.Length <= MaxPromptLength)
        {
            return prompt;
        }

        int start = prompt.Length - MaxPromptLength;
        int newline = prompt.IndexOf('\n', start);
        return newline >= 0 ? prompt[(newline + 1)..] : prompt[start..];
    }

    private static string ToChoiceLabel(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "approve" or "allow" or "accept" => "批准",
            "deny" or "reject" or "decline" => "拒绝",
            "yes" => "是",
            "no" => "否",
            _ => value
        };
    }
}
