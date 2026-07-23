using System.Diagnostics;

namespace PocketAgents.Core;

public interface ITmuxController
{
    bool IsAvailable { get; }

    Task<bool> HasSessionAsync(string sessionName, CancellationToken cancellationToken);

    Task SendTextAsync(string sessionName, string text, CancellationToken cancellationToken);

    Task SelectChoiceAsync(string sessionName, int choiceIndex, CancellationToken cancellationToken);

    Task SetClaudePermissionModeAsync(string sessionName, string targetMode, CancellationToken cancellationToken);

    Task<string> CapturePaneAsync(string sessionName, CancellationToken cancellationToken);

    Task<IReadOnlyList<TmuxSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken);

    Task StartSessionAsync(string sessionName, string workspace, AgentKind agent, CancellationToken cancellationToken);

    Task KillSessionAsync(string sessionName, CancellationToken cancellationToken);
}

public sealed class TmuxController : ITmuxController
{
    private readonly string? _tmuxPath;
    private readonly string? _tmuxLibraryPath;
    private readonly string? _launcherPath;

    public TmuxController(string? tmuxPath = null)
    {
        _tmuxPath = ResolveExecutable(tmuxPath
            ?? Environment.GetEnvironmentVariable("POCKETAGENTS_TMUX_PATH")
            ?? "tmux");
        if (_tmuxPath is not null)
        {
            string bundledLibraryPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_tmuxPath)!, "..", "lib"));
            _tmuxLibraryPath = Directory.Exists(bundledLibraryPath) ? bundledLibraryPath : null;
            string bundledLauncher = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_tmuxPath)!, "..", "..", "..", "PocketAgents"));
            _launcherPath = ResolveExecutable(Environment.GetEnvironmentVariable("POCKETAGENTS_LAUNCHER_PATH") ?? bundledLauncher);
        }
    }

    public bool IsAvailable => _tmuxPath is not null;

    public async Task<bool> HasSessionAsync(string sessionName, CancellationToken cancellationToken)
    {
        if (_tmuxPath is null || string.IsNullOrWhiteSpace(sessionName))
        {
            return false;
        }

        int exitCode = await RunAsync(["-L", "pocketagents", "has-session", "-t", sessionName], null, cancellationToken);
        return exitCode == 0;
    }

    public async Task SendTextAsync(string sessionName, string text, CancellationToken cancellationToken)
    {
        if (_tmuxPath is null)
        {
            throw new InvalidOperationException("PocketAgents tmux runtime is unavailable.");
        }

        int loadExit = await RunAsync(["-L", "pocketagents", "load-buffer", "-"], text, cancellationToken);
        if (loadExit != 0)
        {
            throw new InvalidOperationException("Unable to load the Telegram message into tmux.");
        }

        int pasteExit = await RunAsync(["-L", "pocketagents", "paste-buffer", "-p", "-d", "-t", sessionName], null, cancellationToken);
        int enterExit = await RunAsync(["-L", "pocketagents", "send-keys", "-t", sessionName, "Enter"], null, cancellationToken);
        if (pasteExit != 0 || enterExit != 0)
        {
            throw new InvalidOperationException("The shared tmux session is no longer available.");
        }
    }

    public async Task SelectChoiceAsync(string sessionName, int choiceIndex, CancellationToken cancellationToken)
    {
        if (_tmuxPath is null)
        {
            throw new InvalidOperationException("PocketAgents tmux runtime is unavailable.");
        }

        var keys = new List<string> { "-L", "pocketagents", "send-keys", "-t", sessionName };
        keys.AddRange(Enumerable.Repeat("Up", 8));
        keys.AddRange(Enumerable.Repeat("Down", Math.Max(0, choiceIndex)));
        keys.Add("Enter");
        if (await RunAsync(keys, null, cancellationToken) != 0)
        {
            throw new InvalidOperationException("The shared tmux session is no longer available.");
        }
    }

    public async Task SetClaudePermissionModeAsync(string sessionName, string targetMode, CancellationToken cancellationToken)
    {
        if (_tmuxPath is null)
        {
            throw new InvalidOperationException("PocketAgents tmux runtime is unavailable.");
        }

        string target = NormalizeClaudeMode(targetMode);
        for (int attempt = 0; attempt < 7; attempt++)
        {
            string pane = await CapturePaneAsync(sessionName, cancellationToken);
            if (NormalizeClaudeMode(ReadClaudeMode(pane)) == target)
            {
                return;
            }

            if (attempt == 6)
            {
                break;
            }

            if (await RunAsync(["-L", "pocketagents", "send-keys", "-t", sessionName, "BTab"], null, cancellationToken) != 0)
            {
                throw new InvalidOperationException("The shared tmux session is no longer available.");
            }
            await Task.Delay(200, cancellationToken);
        }

        throw new InvalidOperationException($"Claude terminal did not switch to permission mode '{targetMode}'.");
    }

    private static string ReadClaudeMode(string pane)
    {
        string[] modes = ["accept edits", "bypass permissions", "don't ask", "dont ask", "manual", "plan", "auto"];
        return modes.FirstOrDefault(mode => pane.Contains($"{mode} mode on", StringComparison.OrdinalIgnoreCase)
            || pane.Contains($"{mode} on", StringComparison.OrdinalIgnoreCase)) ?? "";
    }

    private static string NormalizeClaudeMode(string mode) => mode.Trim().ToLowerInvariant() switch
    {
        "acceptedits" or "accept edits" => "accept edits",
        "bypasspermissions" or "bypass permissions" => "bypass permissions",
        "dontask" or "don't ask" or "dont ask" => "dont ask",
        _ => mode.Trim().ToLowerInvariant()
    };

    public async Task<string> CapturePaneAsync(string sessionName, CancellationToken cancellationToken)
    {
        if (_tmuxPath is null)
        {
            throw new InvalidOperationException("PocketAgents tmux runtime is unavailable.");
        }

        var startInfo = CreateStartInfo(["-L", "pocketagents", "capture-pane", "-p", "-J", "-t", sessionName], false);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start tmux.");
        string output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0 ? output : "";
    }

    public async Task<IReadOnlyList<TmuxSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken)
    {
        if (_tmuxPath is null) return [];
        var startInfo = CreateStartInfo(
            ["-L", "pocketagents", "list-panes", "-a", "-F", "#{session_name}\t#{pane_current_path}"], false);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start tmux.");
        string output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0) return [];
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 2))
            .Where(parts => parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]))
            .Select(parts => new TmuxSessionInfo(parts[0], parts[1]))
            .DistinctBy(item => item.SessionName, StringComparer.Ordinal)
            .ToList();
    }

    public async Task StartSessionAsync(
        string sessionName,
        string workspace,
        AgentKind agent,
        CancellationToken cancellationToken)
    {
        if (_tmuxPath is null || _launcherPath is null)
            throw new InvalidOperationException("PocketAgents launcher or tmux runtime is unavailable.");
        if (OperatingSystem.IsMacOS())
        {
            StartMacTerminal(sessionName, workspace, agent);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
                && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                throw new InvalidOperationException("当前没有可用的桌面图形会话，无法打开终端窗口。");

            (string Program, string[] Prefix)? terminal = ResolveTerminalEmulator();
            if (terminal is null) throw new InvalidOperationException("没有找到可用的桌面终端模拟器。");
            var startInfo = new ProcessStartInfo
            {
                FileName = terminal.Value.Program,
                WorkingDirectory = workspace,
                UseShellExecute = false
            };
            foreach (string argument in terminal.Value.Prefix) startInfo.ArgumentList.Add(argument);
            startInfo.ArgumentList.Add(_launcherPath);
            startInfo.ArgumentList.Add("--tmux-cli");
            startInfo.ArgumentList.Add(agent.ToString());
            startInfo.ArgumentList.Add("--");
            startInfo.Environment["POCKETAGENTS_TMUX_SESSION_NAME"] = sessionName;
            Process.Start(startInfo)?.Dispose();
        }

        for (int attempt = 0; attempt < 30; attempt++)
        {
            if (await HasSessionAsync(sessionName, cancellationToken)) return;
            await Task.Delay(200, cancellationToken);
        }
        throw new InvalidOperationException("桌面终端窗口已启动，但对应的 CLI 会话没有就绪。");
    }

    private void StartMacTerminal(string sessionName, string workspace, AgentKind agent)
    {
        const string osascript = "/usr/bin/osascript";
        if (!File.Exists(osascript))
        {
            throw new InvalidOperationException("macOS Terminal 启动器不可用。");
        }

        string command = $"cd -- {ShellQuote(workspace)}; env POCKETAGENTS_TMUX_SESSION_NAME={ShellQuote(sessionName)} {ShellQuote(_launcherPath!)} --tmux-cli {ShellQuote(agent.ToString())} --";
        string script = $"tell application \"Terminal\" to do script {AppleScriptQuote(command)}";
        var startInfo = new ProcessStartInfo
        {
            FileName = osascript,
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 macOS Terminal。");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("macOS Terminal 没有接受启动命令。");
        }
    }

    private static string ShellQuote(string value) => $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    private static string AppleScriptQuote(string value) => $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    public async Task KillSessionAsync(string sessionName, CancellationToken cancellationToken)
    {
        if (_tmuxPath is null) throw new InvalidOperationException("PocketAgents tmux runtime is unavailable.");
        int exitCode = await RunAsync(["-L", "pocketagents", "kill-session", "-t", sessionName], null, cancellationToken);
        if (exitCode != 0) throw new InvalidOperationException("终端已经结束或无法关闭。");
    }

    private static (string Program, string[] Prefix)? ResolveTerminalEmulator()
    {
        (string Name, string[] Prefix)[] candidates =
        [
            ("x-terminal-emulator", ["-e"]),
            ("gnome-terminal", ["--"]),
            ("konsole", ["-e"]),
            ("xfce4-terminal", ["-x"]),
            ("mate-terminal", ["-x"])
        ];
        foreach ((string name, string[] prefix) in candidates)
        {
            string? resolved = ResolveExecutable(name);
            if (resolved is not null) return (resolved, prefix);
        }
        return null;
    }

    private async Task<int> RunAsync(IReadOnlyList<string> arguments, string? input, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateStartInfo(arguments, input is not null);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start tmux.");
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    private ProcessStartInfo CreateStartInfo(IReadOnlyList<string> arguments, bool redirectInput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _tmuxPath!,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (_tmuxLibraryPath is not null)
        {
            string inherited = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "";
            startInfo.Environment["LD_LIBRARY_PATH"] = string.IsNullOrWhiteSpace(inherited)
                ? _tmuxLibraryPath
                : $"{_tmuxLibraryPath}{Path.PathSeparator}{inherited}";
        }

        return startInfo;
    }

    private static string? ResolveExecutable(string value)
    {
        if (Path.IsPathRooted(value))
        {
            return File.Exists(value) ? value : null;
        }

        var directories = new List<string>((Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (OperatingSystem.IsMacOS())
        {
            directories.Add("/opt/homebrew/bin");
            directories.Add("/usr/local/bin");
        }

        foreach (string directory in directories.Distinct(StringComparer.Ordinal))
        {
            string candidate = Path.Combine(directory, value);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

public sealed record TmuxSessionInfo(string SessionName, string Workspace);
