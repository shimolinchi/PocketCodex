using System.Diagnostics;

namespace PocketAgents.App;

public sealed class CcSwitchDesktopRestarter
{
    public async Task<CcSwitchRestartResult> RestartAsync(CancellationToken cancellationToken)
    {
        CcSwitchStopResult stop = await StopAsync(cancellationToken);
        CcSwitchStartResult start = await StartAsync(stop.ExecutablePath, cancellationToken);
        return new CcSwitchRestartResult(
            start.Started,
            start.Started
                ? $"已刷新 cc-switch 图形界面，关闭 {stop.Stopped}/{stop.Total} 个旧进程。"
                : start.Message);
    }

    public async Task<CcSwitchStopResult> StopAsync(CancellationToken cancellationToken)
    {
        List<ProcessSnapshot> processes = GetCcSwitchProcesses();
        string? executablePath = processes
            .Select(process => process.Path)
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));

        executablePath ??= GetDefaultExecutablePath();
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return new CcSwitchStopResult(null, 0, processes.Count);
        }

        foreach (ProcessSnapshot snapshot in processes)
        {
            try
            {
                using Process process = Process.GetProcessById(snapshot.Id);
                if (!process.HasExited)
                {
                    process.CloseMainWindow();
                }
            }
            catch
            {
            }
        }

        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

        int stopped = 0;
        foreach (ProcessSnapshot snapshot in processes)
        {
            try
            {
                using Process process = Process.GetProcessById(snapshot.Id);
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

        return new CcSwitchStopResult(executablePath, stopped, processes.Count);
    }

    public async Task<CcSwitchStartResult> StartAsync(string? executablePath, CancellationToken cancellationToken)
    {
        executablePath ??= GetDefaultExecutablePath();
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return new CcSwitchStartResult(false, "没有找到 cc-switch 图形界面程序，已切换配置但没有刷新 cc-switch 窗口。");
        }

        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        Process.Start(new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = true
        });

        return new CcSwitchStartResult(true, "已启动 cc-switch 图形界面。");
    }

    private static string GetDefaultExecutablePath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "CC Switch",
            "cc-switch.exe");
    }

    private static List<ProcessSnapshot> GetCcSwitchProcesses()
    {
        var result = new List<ProcessSnapshot>();
        foreach (Process process in Process.GetProcesses())
        {
            try
            {
                if (!process.ProcessName.Equals("cc-switch", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? path = process.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                result.Add(new ProcessSnapshot(process.Id, path));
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

    private sealed record ProcessSnapshot(int Id, string Path);
}

public sealed record CcSwitchRestartResult(bool Restarted, string Message);
public sealed record CcSwitchStopResult(string? ExecutablePath, int Stopped, int Total);
public sealed record CcSwitchStartResult(bool Started, string Message);
