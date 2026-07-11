using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PocketAgents.Core;

public interface ICodexSideConversationService
{
    Task<string> RunAsync(
        BotProfileConfig profile,
        ProxyConfig proxy,
        string sourceThreadId,
        string prompt,
        CancellationToken cancellationToken);
}

public sealed class CodexSideConversationService : ICodexSideConversationService
{
    public async Task<string> RunAsync(
        BotProfileConfig profile,
        ProxyConfig proxy,
        string sourceThreadId,
        string prompt,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(profile.RunTimeoutSeconds, 30, 24 * 60 * 60)));

        using Process process = StartProcess(profile, proxy);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await WriteRequestAsync(process, 1, "initialize", new
            {
                clientInfo = new { name = "PocketAgents", version = "1" },
                capabilities = new { experimentalApi = true }
            }, timeout.Token);
            _ = await ReadResponseAsync(process, 1, timeout.Token);

            await WriteRequestAsync(process, 2, "thread/fork", new
            {
                threadId = sourceThreadId,
                ephemeral = true,
                cwd = profile.EffectiveWorkspace,
                model = string.IsNullOrWhiteSpace(profile.Model) ? null : profile.Model,
                approvalPolicy = "never",
                sandbox = "read-only",
                excludeTurns = true
            }, timeout.Token);
            string forkResponse = await ReadResponseAsync(process, 2, timeout.Token);
            string forkThreadId = ParseForkThreadId(forkResponse);

            await WriteRequestAsync(process, 3, "turn/start", new
            {
                threadId = forkThreadId,
                input = new[] { new { type = "text", text = prompt } },
                approvalPolicy = "never"
            }, timeout.Token);
            _ = await ReadResponseAsync(process, 3, timeout.Token);
            return await ReadTurnResultAsync(process, forkThreadId, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Codex /btw 侧对话超时。");
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            try
            {
                await process.WaitForExitAsync(CancellationToken.None);
                _ = await stderrTask;
            }
            catch
            {
            }
        }
    }

    internal static string ParseForkThreadId(string response)
    {
        using JsonDocument document = JsonDocument.Parse(response);
        if (document.RootElement.TryGetProperty("result", out JsonElement result)
            && result.TryGetProperty("thread", out JsonElement thread)
            && thread.TryGetProperty("id", out JsonElement id)
            && !string.IsNullOrWhiteSpace(id.GetString()))
        {
            return id.GetString()!;
        }

        throw new InvalidOperationException("Codex CLI 没有返回临时 fork 的 thread id。");
    }

    private static Process StartProcess(BotProfileConfig profile, ProxyConfig proxy)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = profile.EffectiveCliPath,
            WorkingDirectory = profile.EffectiveWorkspace,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("app-server");
        startInfo.ArgumentList.Add("--stdio");
        SetProxyEnvironment(startInfo, proxy);

        var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
            return process;
        }
        catch (Exception ex) when (ex is FileNotFoundException or Win32Exception)
        {
            process.Dispose();
            throw new InvalidOperationException($"无法启动 Codex CLI：{profile.EffectiveCliPath}", ex);
        }
    }

    private static async Task WriteRequestAsync(
        Process process,
        int id,
        string method,
        object parameters,
        CancellationToken cancellationToken)
    {
        string request = JsonSerializer.Serialize(new { id, method, @params = parameters });
        await process.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
    }

    private static async Task<string> ReadResponseAsync(
        Process process,
        int requestId,
        CancellationToken cancellationToken)
    {
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                if (!root.TryGetProperty("id", out JsonElement id)
                    || id.ValueKind != JsonValueKind.Number
                    || id.GetInt32() != requestId)
                {
                    continue;
                }

                if (root.TryGetProperty("error", out JsonElement error))
                {
                    string message = error.TryGetProperty("message", out JsonElement value)
                        ? value.GetString() ?? error.ToString()
                        : error.ToString();
                    throw new InvalidOperationException($"Codex CLI 请求失败：{message}");
                }

                return line;
            }
            catch (JsonException)
            {
            }
        }

        throw new InvalidOperationException("Codex CLI 在侧对话完成前已退出。");
    }

    private static async Task<string> ReadTurnResultAsync(
        Process process,
        string threadId,
        CancellationToken cancellationToken)
    {
        var result = new StringBuilder();
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                string method = root.TryGetProperty("method", out JsonElement methodElement)
                    ? methodElement.GetString() ?? ""
                    : "";
                if (!root.TryGetProperty("params", out JsonElement parameters)
                    || !parameters.TryGetProperty("threadId", out JsonElement notificationThread)
                    || notificationThread.GetString() != threadId)
                {
                    continue;
                }

                if (method == "item/completed"
                    && parameters.TryGetProperty("item", out JsonElement item)
                    && item.TryGetProperty("type", out JsonElement type)
                    && type.GetString() == "agentMessage"
                    && item.TryGetProperty("text", out JsonElement text))
                {
                    result.Clear();
                    result.Append(text.GetString());
                }
                else if (method == "turn/completed")
                {
                    return result.Length == 0 ? "侧对话已完成，但没有返回文本。" : result.ToString().Trim();
                }
            }
            catch (JsonException)
            {
            }
        }

        throw new InvalidOperationException("Codex CLI 在侧对话完成前已退出。");
    }

    private static void SetProxyEnvironment(ProcessStartInfo startInfo, ProxyConfig proxy)
    {
        if (!string.IsNullOrWhiteSpace(proxy.HttpProxy))
        {
            startInfo.Environment["HTTP_PROXY"] = proxy.HttpProxy;
            startInfo.Environment["http_proxy"] = proxy.HttpProxy;
        }

        if (!string.IsNullOrWhiteSpace(proxy.HttpsProxy))
        {
            startInfo.Environment["HTTPS_PROXY"] = proxy.HttpsProxy;
            startInfo.Environment["https_proxy"] = proxy.HttpsProxy;
        }
    }
}
