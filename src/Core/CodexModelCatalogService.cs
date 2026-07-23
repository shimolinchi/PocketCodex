using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace PocketAgents.Core;

public interface ICodexModelCatalogService
{
    Task<IReadOnlyList<CodexModelCatalogItem>> LoadModelsAsync(
        BotProfileConfig profile,
        ProxyConfig proxy,
        CancellationToken cancellationToken);
}

public sealed class CodexModelCatalogService : ICodexModelCatalogService
{
    public async Task<IReadOnlyList<CodexModelCatalogItem>> LoadModelsAsync(
        BotProfileConfig profile,
        ProxyConfig proxy,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        string executable = CodexAppServerClient.ResolveCodexExecutable(profile.EffectiveCliPath)
            ?? throw new InvalidOperationException($"无法找到 Codex CLI/app-server：{profile.EffectiveCliPath}");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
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

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is FileNotFoundException or Win32Exception)
        {
            throw new InvalidOperationException($"无法启动 Codex CLI：{profile.EffectiveCliPath}", ex);
        }

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await WriteRequestAsync(
                process,
                new
                {
                    id = 1,
                    method = "initialize",
                    @params = new
                    {
                        clientInfo = new { name = "PocketAgents", version = "1" },
                        capabilities = new { experimentalApi = true }
                    }
                },
                timeout.Token);
            _ = await ReadResponseAsync(process, 1, timeout.Token);

            await WriteRequestAsync(
                process,
                new
                {
                    id = 2,
                    method = "model/list",
                    @params = new { includeHidden = false, limit = 100 }
                },
                timeout.Token);
            string response = await ReadResponseAsync(process, 2, timeout.Token);
            return ParseModelListResponse(response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("查询 Codex 可用模型超时。");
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

    internal static IReadOnlyList<CodexModelCatalogItem> ParseModelListResponse(string response)
    {
        using JsonDocument document = JsonDocument.Parse(response);
        if (!document.RootElement.TryGetProperty("result", out JsonElement result)
            || !result.TryGetProperty("data", out JsonElement data)
            || data.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Codex CLI 没有返回有效的模型列表。");
        }

        var models = new List<CodexModelCatalogItem>();
        foreach (JsonElement item in data.EnumerateArray())
        {
            string model = item.GetProperty("model").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(model))
            {
                continue;
            }

            models.Add(new CodexModelCatalogItem(
                item.GetProperty("id").GetString() ?? model,
                model,
                item.GetProperty("displayName").GetString() ?? model,
                item.TryGetProperty("description", out JsonElement description) ? description.GetString() ?? "" : "",
                item.TryGetProperty("isDefault", out JsonElement isDefault) && isDefault.GetBoolean()));
        }

        return models;
    }

    private static async Task WriteRequestAsync(
        Process process,
        object request,
        CancellationToken cancellationToken)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), cancellationToken);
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
                if (document.RootElement.TryGetProperty("id", out JsonElement id)
                    && id.ValueKind == JsonValueKind.Number
                    && id.GetInt32() == requestId)
                {
                    return line;
                }
            }
            catch (JsonException)
            {
            }
        }

        throw new InvalidOperationException("Codex CLI 在返回模型列表前已退出。");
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

public sealed record CodexModelCatalogItem(
    string Id,
    string Model,
    string DisplayName,
    string Description,
    bool IsDefault);
