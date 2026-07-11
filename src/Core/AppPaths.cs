namespace PocketAgents.Core;

public sealed class AppPaths
{
    private AppPaths(string rootDirectory)
    {
        RootDirectory = rootDirectory;
        DataDirectory = Path.Combine(rootDirectory, "data");
        ConfigPath = Path.Combine(DataDirectory, "config.json");
        StatePath = Path.Combine(DataDirectory, "state.json");
        HandoffDirectory = Path.Combine(DataDirectory, "handoff");
    }

    public string RootDirectory { get; }

    public string DataDirectory { get; }

    public string ConfigPath { get; }

    public string StatePath { get; }

    public string HandoffDirectory { get; }

    public static AppPaths Create(string? rootDirectory = null)
    {
        string root = !string.IsNullOrWhiteSpace(rootDirectory)
            ? rootDirectory
            : Environment.GetEnvironmentVariable("POCKETAGENTS_HOME")
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".pocketagents");

        Directory.CreateDirectory(root);
        return new AppPaths(root);
    }
}
