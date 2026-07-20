namespace PocketAgents.Core;

public static class WorkspaceMemoryPolicy
{
    public const string StartMarker = "<!-- PocketAgents unified memory: start -->";
    public const string EndMarker = "<!-- PocketAgents unified memory: end -->";

    private const string ManagedBlock = """
<!-- PocketAgents unified memory: start -->
## Unified Project Memory

1. At the start of every new conversation, before the first substantive response, read permanent memory `~/.pocketagents/MEMORY.md` and this workspace's `MEMORY.md`, `AGENTS.md`, and `CLAUDE.md`.
2. After every completed substantive conversation turn, before the final response, automatically save and compact both memory scopes even without an explicit request.
3. Put cross-project preferences and general conventions in `~/.pocketagents/MEMORY.md`; put project decisions, constraints, verified facts, and unfinished work in this workspace's `MEMORY.md`.
4. Remove obsolete, resolved, unrelated, incidental, and duplicate details while preserving important memory. Compress wording before deleting; never delete essentials solely for length.
5. Keep each memory file normally within about 3,000 Chinese characters or 1,500 English words as a soft limit.
6. Never save secrets, credentials, raw conversations, transient logs, one-off errors, or unverified guesses.
7. Do not use Claude private/auto-memory or write memory into `AGENTS.md`, `CLAUDE.md`, or `TASK_MEMORY.md`; those are instruction/migration inputs only.
<!-- PocketAgents unified memory: end -->
""";

    public static void Ensure(string workspace)
    {
        string root = Path.GetFullPath(workspace);
        if (!Directory.Exists(root)) return;

        string memoryPath = Path.Combine(root, "MEMORY.md");
        if (!File.Exists(memoryPath)) File.WriteAllText(memoryPath, "# Project Memory\n");
        EnsureEntryFile(Path.Combine(root, "AGENTS.md"));
        EnsureEntryFile(Path.Combine(root, "CLAUDE.md"));
    }

    private static void EnsureEntryFile(string path)
    {
        string current = File.Exists(path) ? File.ReadAllText(path) : "";
        int start = current.IndexOf(StartMarker, StringComparison.Ordinal);
        int end = start < 0 ? -1 : current.IndexOf(EndMarker, start, StringComparison.Ordinal);
        string updated;
        if (start >= 0 && end >= 0)
        {
            end += EndMarker.Length;
            updated = current[..start].TrimEnd() + "\n\n" + ManagedBlock + current[end..].TrimStart('\r', '\n');
        }
        else
        {
            string prefix = current.TrimEnd();
            updated = prefix.Length == 0 ? ManagedBlock : $"{prefix}\n\n{ManagedBlock}";
        }
        File.WriteAllText(path, updated.TrimEnd() + "\n");
    }
}
