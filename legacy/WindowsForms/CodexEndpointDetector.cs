using System.Diagnostics;
using System.Text.Json;

namespace PocketAgents.App;

public static class CodexEndpointDetector
{
    private static readonly string[] ProbePaths =
    [
        "/api/projects",
        "/projects",
        "/health",
        "/api/health",
        "/"
    ];

    public static async Task<CodexEndpointDetectionResult> DetectAsync(CancellationToken cancellationToken)
    {
        List<int> candidatePorts = GetCandidatePorts();
        List<string> namedPipes = GetCodexPipeNames();
        if (candidatePorts.Count == 0)
        {
            string message = namedPipes.Count > 0
                ? "Detected Codex desktop IPC, but no Codex HTTP app-server TCP port is listening. Full desktop thread sync and approvals require a Codex IPC adapter."
                : "No Codex HTTP app-server TCP ports or Codex IPC pipes were found. Start Codex desktop, then try detection again.";
            return CodexEndpointDetectionResult.NotFound(message, namedPipes: namedPipes);
        }

        using var httpClient = new HttpClient(new HttpClientHandler
        {
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        var attempts = new List<string>();
        foreach (int port in candidatePorts)
        {
            foreach (string host in new[] { "127.0.0.1", "localhost" })
            {
                string baseUrl = $"http://{host}:{port}";
                foreach (string path in ProbePaths)
                {
                    string url = $"{baseUrl}{path}";
                    attempts.Add(url);
                    try
                    {
                        using HttpResponseMessage response = await httpClient.GetAsync(url, cancellationToken);
                        string contentType = response.Content.Headers.ContentType?.MediaType ?? "";
                        string body = await response.Content.ReadAsStringAsync(cancellationToken);
                        if (response.IsSuccessStatusCode && LooksLikeCodex(path, contentType, body))
                        {
                            return CodexEndpointDetectionResult.Found(baseUrl, path, candidatePorts, attempts, namedPipes);
                        }
                    }
                    catch
                    {
                        // Probe failures are expected while scanning local ports.
                    }
                }
            }
        }

        return CodexEndpointDetectionResult.NotFound(
            namedPipes.Count > 0
                ? "Codex desktop IPC is present, but no HTTP endpoint responded to the known probe paths. PocketAgents needs the IPC adapter for this Codex build."
                : "Codex app-server is running, but no HTTP endpoint responded to the known probe paths.",
            candidatePorts,
            attempts,
            namedPipes);
    }

    private static bool LooksLikeCodex(string path, string contentType, string body)
    {
        if (path.Contains("projects", StringComparison.OrdinalIgnoreCase)
            && (contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
                || body.TrimStart().StartsWith('{')
                || body.TrimStart().StartsWith('[')))
        {
            return true;
        }

        return body.Contains("codex", StringComparison.OrdinalIgnoreCase)
            || body.Contains("project", StringComparison.OrdinalIgnoreCase)
            || body.Contains("thread", StringComparison.OrdinalIgnoreCase)
            || body.Contains("ok", StringComparison.OrdinalIgnoreCase);
    }

    private static List<int> GetCandidatePorts()
    {
        HashSet<int> codexPids = Process.GetProcesses()
            .Where(process =>
            {
                try
                {
                    return process.ProcessName.Contains("codex", StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return false;
                }
            })
            .Select(process => process.Id)
            .ToHashSet();

        if (codexPids.Count == 0)
        {
            return [];
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Select-Object LocalAddress,LocalPort,OwningProcess | ConvertTo-Json -Compress\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (process is null)
            {
                return [];
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return ParsePorts(output, codexPids);
        }
        catch
        {
            return [];
        }
    }

    public static List<string> GetCodexPipeNames()
    {
        try
        {
            return Directory.GetFiles(@"\\.\pipe\")
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Where(name => name!.Contains("codex", StringComparison.OrdinalIgnoreCase))
                .Select(name => $@"\\.\pipe\{name}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static List<int> ParsePorts(string json, HashSet<int> codexPids)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            IEnumerable<JsonElement> elements = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray()
                : [document.RootElement];

            return elements
                .Where(element => TryGetInt(element, "OwningProcess", out int pid) && codexPids.Contains(pid))
                .Where(element => IsLoopbackListenAddress(GetString(element, "LocalAddress")))
                .Where(element => TryGetInt(element, "LocalPort", out _))
                .Select(element =>
                {
                    TryGetInt(element, "LocalPort", out int port);
                    return port;
                })
                .Distinct()
                .Order()
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static bool TryGetInt(JsonElement element, string propertyName, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out JsonElement property)
            && property.TryGetInt32(out value);
    }

    private static string GetString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out JsonElement property)
            ? property.ToString()
            : "";
    }

    private static bool IsLoopbackListenAddress(string address)
    {
        return address is "127.0.0.1" or "0.0.0.0" or "::" or "::1" || string.IsNullOrWhiteSpace(address);
    }
}

public sealed record CodexEndpointDetectionResult(
    bool IsFound,
    string? BaseUrl,
    string? ProbePath,
    string Message,
    IReadOnlyList<int> CandidatePorts,
    IReadOnlyList<string> Attempts,
    IReadOnlyList<string> NamedPipes)
{
    public static CodexEndpointDetectionResult Found(
        string baseUrl,
        string probePath,
        IReadOnlyList<int> candidatePorts,
        IReadOnlyList<string> attempts,
        IReadOnlyList<string> namedPipes)
    {
        return new CodexEndpointDetectionResult(
            true,
            baseUrl,
            probePath,
            $"Found Codex HTTP endpoint at {baseUrl} using {probePath}.",
            candidatePorts,
            attempts,
            namedPipes);
    }

    public static CodexEndpointDetectionResult NotFound(
        string message,
        IReadOnlyList<int>? candidatePorts = null,
        IReadOnlyList<string>? attempts = null,
        IReadOnlyList<string>? namedPipes = null)
    {
        return new CodexEndpointDetectionResult(false, null, null, message, candidatePorts ?? [], attempts ?? [], namedPipes ?? []);
    }
}
