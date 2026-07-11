using System.Diagnostics;

namespace PocketAgents.App;

public sealed class CodexDesktopRestarter
{
    public async Task<CodexRestartResult> RestartAsync(CancellationToken cancellationToken)
    {
        List<ProcessSnapshot> processes = GetCodexProcesses();
        string? executablePath = processes
            .Where(process => process.ProcessName.Equals("Codex", StringComparison.OrdinalIgnoreCase))
            .Select(process => process.Path)
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && Path.GetFileName(path).Equals("Codex.exe", StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new CodexRestartResult(false, "没有找到正在运行的 Codex 桌面端，已切换代理但没有重启 Codex。");
        }

        foreach (ProcessSnapshot snapshot in processes)
        {
            try
            {
                using Process? process = Process.GetProcessById(snapshot.Id);
                if (process.HasExited)
                {
                    continue;
                }

                if (process.ProcessName.Equals("Codex", StringComparison.OrdinalIgnoreCase))
                {
                    process.CloseMainWindow();
                }
            }
            catch
            {
            }
        }

        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);

        int stopped = 0;
        foreach (ProcessSnapshot snapshot in processes)
        {
            try
            {
                using Process? process = Process.GetProcessById(snapshot.Id);
                if (process.HasExited)
                {
                    stopped++;
                    continue;
                }

                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(cancellationToken);
                stopped++;
            }
            catch
            {
            }
        }

        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        Process.Start(new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = true
        });

        return new CodexRestartResult(true, $"已重启 Codex 桌面端，关闭 {stopped}/{processes.Count} 个旧进程。");
    }

    private static List<ProcessSnapshot> GetCodexProcesses()
    {
        var result = new List<ProcessSnapshot>();
        foreach (Process process in Process.GetProcesses())
        {
            try
            {
                string name = process.ProcessName;
                if (!name.Equals("Codex", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("codex", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? path = process.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(path)
                    || !path.Contains(@"\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(new ProcessSnapshot(process.Id, name, path));
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        return result;
    }

    private sealed record ProcessSnapshot(int Id, string ProcessName, string Path);
}

public sealed record CodexRestartResult(bool Restarted, string Message);
