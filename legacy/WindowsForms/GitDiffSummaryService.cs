using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace PocketAgents.App;

public sealed class GitDiffSummaryService
{
    private const int MaxChangedSnippetCount = 8;
    private const int MaxChangedSnippetLines = 160;
    private const int MaxUntrackedPreviewLines = 80;

    public async Task<GitDiffSnapshot?> CaptureAsync(string? workspaceRoot, CancellationToken cancellationToken)
    {
        string? root = await GetRepositoryRootAsync(workspaceRoot, cancellationToken);
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        IReadOnlyDictionary<string, GitFileDiffStats> stats = await ReadStatsAsync(root, cancellationToken);
        return new GitDiffSnapshot(root, stats);
    }

    public async Task<GitDiffSummary?> CaptureDeltaAsync(
        GitDiffSnapshot? baseline,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        if (baseline is null)
        {
            return null;
        }

        GitDiffSnapshot? current = await CaptureAsync(baseline.RepositoryRoot, cancellationToken);
        if (current is null)
        {
            return null;
        }

        if (!SamePath(baseline.RepositoryRoot, current.RepositoryRoot))
        {
            return null;
        }

        IReadOnlyDictionary<string, GitFileDiffStats> before = baseline.Files;

        var files = new List<GitFileDiffStats>();
        foreach (GitFileDiffStats currentFile in current.Files.Values)
        {
            before.TryGetValue(currentFile.Path, out GitFileDiffStats? oldFile);
            int additions = Math.Max(0, currentFile.Additions - (oldFile?.Additions ?? 0));
            int deletions = Math.Max(0, currentFile.Deletions - (oldFile?.Deletions ?? 0));
            if (additions == 0 && deletions == 0 && oldFile is not null)
            {
                continue;
            }

            files.Add(new GitFileDiffStats(currentFile.Path, additions, deletions));
        }

        return files.Count == 0
            ? null
            : new GitDiffSummary(current.RepositoryRoot, files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public static string Format(GitDiffSummary summary)
    {
        int additions = summary.Files.Sum(file => file.Additions);
        int deletions = summary.Files.Sum(file => file.Deletions);
        var lines = new List<string>
        {
            $"已编辑 {summary.Files.Count} 个文件  +{additions}  -{deletions}"
        };

        foreach (GitFileDiffStats file in summary.Files.Take(20))
        {
            lines.Add($"{file.Path}  +{file.Additions}  -{file.Deletions}");
        }

        if (summary.Files.Count > 20)
        {
            lines.Add($"... 还有 {summary.Files.Count - 20} 个文件");
        }

        return string.Join('\n', lines);
    }

    public async Task<IReadOnlyList<GitFileChangedSnippet>> GetChangedSnippetsAsync(
        string absolutePath,
        CancellationToken cancellationToken)
    {
        string? root = await GetRepositoryRootAsync(absolutePath, cancellationToken);
        if (string.IsNullOrWhiteSpace(root))
        {
            return [];
        }

        string relativePath = Path.GetRelativePath(root, absolutePath).Replace('\\', '/');
        string diff = await RunGitAsync(root, $"diff --unified=3 -- {QuoteArg(relativePath)}", cancellationToken);
        List<GitFileChangedSnippet> snippets = LimitChangedSnippets(ParseChangedSnippets(diff));
        if (snippets.Count > 0)
        {
            return snippets;
        }

        string status = await RunGitAsync(root, $"status --porcelain --untracked-files=all -- {QuoteArg(relativePath)}", cancellationToken);
        if (SplitLines(status).Any(line => line.StartsWith("?? ", StringComparison.Ordinal)))
        {
            return ReadUntrackedSnippet(absolutePath);
        }

        return [];
    }

    private static List<GitFileChangedSnippet> ParseChangedSnippets(string diff)
    {
        var snippets = new List<GitFileChangedSnippet>();
        GitFileChangedSnippetBuilder? current = null;
        int newLine = 0;
        int oldLine = 0;

        foreach (string line in SplitLines(diff))
        {
            Match header = Regex.Match(line, @"^@@ -(?<old>\d+)(?:,\d+)? \+(?<new>\d+)(?:,(?<count>\d+))? @@");
            if (header.Success)
            {
                FlushSnippet();
                oldLine = int.Parse(header.Groups["old"].Value);
                newLine = int.Parse(header.Groups["new"].Value);
                current = new GitFileChangedSnippetBuilder(newLine);
                continue;
            }

            if (current is null
                || line.StartsWith("+++", StringComparison.Ordinal)
                || line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("+", StringComparison.Ordinal))
            {
                current.AddLine(newLine, line);
                newLine++;
                continue;
            }

            if (line.StartsWith("-", StringComparison.Ordinal))
            {
                current.AddLine(Math.Max(1, newLine), line);
                oldLine++;
                continue;
            }

            if (line.StartsWith(" ", StringComparison.Ordinal))
            {
                oldLine++;
                newLine++;
            }
        }

        FlushSnippet();
        return snippets;

        void FlushSnippet()
        {
            if (current is not null && current.Lines.Count > 0)
            {
                snippets.Add(current.Build());
            }
        }
    }

    private static IReadOnlyList<GitFileChangedSnippet> ReadUntrackedSnippet(string absolutePath)
    {
        try
        {
            FileInfo file = new(absolutePath);
            if (!file.Exists)
            {
                return [];
            }

            var lines = new List<string>();
            using var stream = new FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            while (lines.Count < MaxUntrackedPreviewLines && reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }

            if (lines.Count == 0)
            {
                return [];
            }

            return
            [
                new GitFileChangedSnippet(1, lines.Count, lines.Select(line => $"+{line}").ToList())
            ];
        }
        catch
        {
            return [];
        }
    }

    private static List<GitFileChangedSnippet> LimitChangedSnippets(IReadOnlyList<GitFileChangedSnippet> snippets)
    {
        var limited = new List<GitFileChangedSnippet>();
        int remainingLines = MaxChangedSnippetLines;

        foreach (GitFileChangedSnippet snippet in snippets.Take(MaxChangedSnippetCount))
        {
            if (remainingLines <= 0)
            {
                break;
            }

            IReadOnlyList<string> lines = snippet.Lines;
            if (lines.Count > remainingLines)
            {
                lines = lines.Take(remainingLines).Concat(["... diff too large; showing first changed lines only"]).ToList();
            }

            limited.Add(snippet with { Lines = lines });
            remainingLines -= lines.Count;
        }

        return limited;
    }

    private static async Task<IReadOnlyDictionary<string, GitFileDiffStats>> ReadStatsAsync(
        string repositoryRoot,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, GitFileDiffStats>(StringComparer.OrdinalIgnoreCase);

        string numstat = await RunGitAsync(repositoryRoot, "diff --numstat -- .", cancellationToken);
        foreach (string line in SplitLines(numstat))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3)
            {
                continue;
            }

            if (!int.TryParse(parts[0], out int additions) || !int.TryParse(parts[1], out int deletions))
            {
                additions = 0;
                deletions = 0;
            }

            string path = NormalizeGitPath(parts[^1]);
            result[path] = new GitFileDiffStats(path, additions, deletions);
        }

        string status = await RunGitAsync(repositoryRoot, "status --porcelain --untracked-files=all", cancellationToken);
        foreach (string line in SplitLines(status))
        {
            if (!line.StartsWith("?? ", StringComparison.Ordinal) || line.Length <= 3)
            {
                continue;
            }

            string path = NormalizeGitPath(line[3..]);
            if (result.ContainsKey(path))
            {
                continue;
            }

            string fullPath = Path.Combine(repositoryRoot, path.Replace('/', Path.DirectorySeparatorChar));
            int additions = CountFileLines(fullPath);
            result[path] = new GitFileDiffStats(path, additions, 0);
        }

        return result;
    }

    private static async Task<string?> GetRepositoryRootAsync(string? workspaceRoot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return null;
        }

        string cwd = Directory.Exists(workspaceRoot)
            ? workspaceRoot
            : Path.GetDirectoryName(workspaceRoot) ?? workspaceRoot;

        try
        {
            string output = await RunGitAsync(cwd, "rev-parse --show-toplevel", cancellationToken);
            string root = output.Trim();
            return string.IsNullOrWhiteSpace(root) ? null : root;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> RunGitAsync(string workingDirectory, string arguments, CancellationToken cancellationToken)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        process.Start();
        string stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        string stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(stderr.Trim());
        }

        return stdout;
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private static string NormalizeGitPath(string path)
    {
        string normalized = path.Trim().Trim('"').Replace('\\', '/');
        Match rename = Regex.Match(normalized, @"^(.*)\s=>\s(.*)$");
        return rename.Success ? rename.Groups[2].Value.Trim().Replace('\\', '/') : normalized;
    }

    private static string QuoteArg(string value)
    {
        return $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }

    private static int CountFileLines(string path)
    {
        try
        {
            FileInfo file = new(path);
            if (!file.Exists || file.Length > 1024 * 1024)
            {
                return 0;
            }

            int count = 0;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is not null)
            {
                count++;
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }

    private static bool SamePath(string left, string right)
    {
        return NormalizePath(left).Equals(NormalizePath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}

public sealed record GitDiffSnapshot(string RepositoryRoot, IReadOnlyDictionary<string, GitFileDiffStats> Files);

public sealed record GitDiffSummary(string RepositoryRoot, IReadOnlyList<GitFileDiffStats> Files);

public sealed record GitFileDiffStats(string Path, int Additions, int Deletions);

public sealed record GitFileChangedSnippet(int StartLine, int EndLine, IReadOnlyList<string> Lines);

internal sealed class GitFileChangedSnippetBuilder(int fallbackLine)
{
    private int _startLine = int.MaxValue;
    private int _endLine;

    public List<string> Lines { get; } = [];

    public void AddLine(int lineNumber, string text)
    {
        _startLine = Math.Min(_startLine, lineNumber);
        _endLine = Math.Max(_endLine, lineNumber);
        Lines.Add(text);
    }

    public GitFileChangedSnippet Build()
    {
        int start = _startLine == int.MaxValue ? fallbackLine : _startLine;
        int end = Math.Max(start, _endLine);
        return new GitFileChangedSnippet(start, end, Lines.ToList());
    }
}
