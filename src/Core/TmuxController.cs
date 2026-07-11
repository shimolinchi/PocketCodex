using System.Diagnostics;

namespace PocketAgents.Core;

public interface ITmuxController
{
    bool IsAvailable { get; }

    Task<bool> HasSessionAsync(string sessionName, CancellationToken cancellationToken);

    Task SendTextAsync(string sessionName, string text, CancellationToken cancellationToken);

    Task SelectChoiceAsync(string sessionName, int choiceIndex, CancellationToken cancellationToken);

    Task CycleClaudePermissionModeAsync(string sessionName, int count, CancellationToken cancellationToken);

    Task<string> CapturePaneAsync(string sessionName, CancellationToken cancellationToken);
}

public sealed class TmuxController : ITmuxController
{
    private readonly string? _tmuxPath;

    public TmuxController(string? tmuxPath = null)
    {
        _tmuxPath = ResolveExecutable(tmuxPath
            ?? Environment.GetEnvironmentVariable("POCKETAGENTS_TMUX_PATH")
            ?? "tmux");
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

    public async Task CycleClaudePermissionModeAsync(string sessionName, int count, CancellationToken cancellationToken)
    {
        if (_tmuxPath is null)
        {
            throw new InvalidOperationException("PocketAgents tmux runtime is unavailable.");
        }

        if (count <= 0)
        {
            return;
        }

        var keys = new List<string> { "-L", "pocketagents", "send-keys", "-t", sessionName, "Escape" };
        keys.AddRange(Enumerable.Repeat("BTab", count));
        if (await RunAsync(keys, null, cancellationToken) != 0)
        {
            throw new InvalidOperationException("The shared tmux session is no longer available.");
        }
    }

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

        return startInfo;
    }

    private static string? ResolveExecutable(string value)
    {
        if (Path.IsPathRooted(value))
        {
            return File.Exists(value) ? value : null;
        }

        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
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
