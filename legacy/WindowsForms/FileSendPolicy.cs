using System.Text.RegularExpressions;

namespace PocketAgents.App;

public static class FileSendPolicy
{
    private const string SendableExtensionsPattern =
        "png|jpg|jpeg|webp|gif|bmp|svg|pdf|pptx|ppt|docx|doc|xlsx|xls|csv|zip|rar|7z|txt|md|cs|json|html|htm|xml|toml|yaml|yml";

    private static readonly Regex MarkdownLinkPattern = new(
        @"!?\[[^\]]*\]\(<(?<angle>[^>]+)>\)|!?\[[^\]]*\]\((?<plain>[^)]+)\)",
        RegexOptions.Compiled);

    private static readonly Regex WindowsPathPattern = new(
        $@"(?<path>[A-Za-z]:\\[^\r\n<>""|?*]+?\.(?:{SendableExtensionsPattern}))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PosixPathPattern = new(
        $@"(?<path>/(?:[^\s<>""'|]+/)*[^\s<>""'|]+\.(?:{SendableExtensionsPattern}))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RelativePathPattern = new(
        $@"(?<path>(?:[\w .\-\u4e00-\u9fff]+[\\/])*[\w .\-\u4e00-\u9fff]+\.(?:{SendableExtensionsPattern}))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] SendIntentWords =
    [
        "发给我",
        "发送",
        "传给",
        "导出",
        "下载",
        "文件",
        "图片",
        "图像",
        "ppt",
        "powerpoint",
        "excel",
        "word",
        "pdf"
    ];

    public static bool LooksLikeSendIntent(string text)
    {
        return SendIntentWords.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<string> ExtractFileReferences(string text)
    {
        var paths = new List<string>();
        foreach (Match match in MarkdownLinkPattern.Matches(text))
        {
            string value = match.Groups["angle"].Success
                ? match.Groups["angle"].Value
                : match.Groups["plain"].Value;
            AddCandidate(paths, value);
        }

        foreach (Match match in WindowsPathPattern.Matches(text))
        {
            AddCandidate(paths, match.Groups["path"].Value);
        }

        foreach (Match match in PosixPathPattern.Matches(text))
        {
            AddCandidate(paths, match.Groups["path"].Value);
        }

        foreach (Match match in RelativePathPattern.Matches(text))
        {
            AddCandidate(paths, match.Groups["path"].Value);
        }

        return paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string ResolveAllowedFile(string workspaceRoot, string requestedPath, long maxBytes)
    {
        return ResolveAllowedFile([workspaceRoot], requestedPath, maxBytes);
    }

    public static string ResolveAllowedFile(IEnumerable<string?> allowedRoots, string requestedPath, long maxBytes)
    {
        string normalizedRequest = NormalizeIncomingPath(requestedPath);
        List<string> roots = allowedRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.GetFullPath(root!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (roots.Count == 0)
        {
            throw new InvalidOperationException("No allowed workspace root is configured.");
        }

        string candidate = Path.IsPathRooted(normalizedRequest)
            ? Path.GetFullPath(normalizedRequest)
            : Path.GetFullPath(Path.Combine(roots[0], normalizedRequest));

        if (!roots.Any(root => IsUnderRoot(candidate, root)))
        {
            throw new InvalidOperationException("File is outside the configured workspace root.");
        }

        if (!File.Exists(candidate))
        {
            throw new FileNotFoundException("File does not exist.", candidate);
        }

        var info = new FileInfo(candidate);
        if (info.Length > maxBytes)
        {
            throw new InvalidOperationException($"File is too large for Telegram sending: {info.Length} bytes.");
        }

        return candidate;
    }

    private static void AddCandidate(List<string> paths, string value)
    {
        string candidate = NormalizeIncomingPath(value);
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            paths.Add(candidate);
        }
    }

    private static string NormalizeIncomingPath(string value)
    {
        string path = value.Trim().Trim('"', '\'', '`');
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            path = path[7..];
        }

        if (path.StartsWith("/c/", StringComparison.OrdinalIgnoreCase) && path.Length > 3)
        {
            path = $"C:\\{path[3..].Replace('/', '\\')}";
        }

        return Uri.UnescapeDataString(path);
    }

    private static bool IsUnderRoot(string candidate, string root)
    {
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : $"{root}{Path.DirectorySeparatorChar}";

        return candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)
            || candidate.Equals(root, StringComparison.OrdinalIgnoreCase);
    }
}
