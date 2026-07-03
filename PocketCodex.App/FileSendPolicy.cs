namespace PocketCodex.App;

public static class FileSendPolicy
{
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

    public static string ResolveAllowedFile(string workspaceRoot, string requestedPath, long maxBytes)
    {
        string root = Path.GetFullPath(workspaceRoot);
        string candidate = Path.IsPathRooted(requestedPath)
            ? Path.GetFullPath(requestedPath)
            : Path.GetFullPath(Path.Combine(root, requestedPath));

        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : $"{root}{Path.DirectorySeparatorChar}";

        if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) && !candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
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
}
