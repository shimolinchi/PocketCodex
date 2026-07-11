namespace PocketAgents.App;

public sealed class AppPaths
{
    private AppPaths(string rootDirectory)
    {
        RootDirectory = rootDirectory;
        DataDirectory = Path.Combine(rootDirectory, "data");
        ConfigPath = Path.Combine(DataDirectory, "config.json");
        StatePath = Path.Combine(DataDirectory, "state.json");
    }

    public string RootDirectory { get; }

    public string DataDirectory { get; }

    public string ConfigPath { get; }

    public string StatePath { get; }

    public static AppPaths Create()
    {
        string exeDirectory = AppContext.BaseDirectory;

        if (CanWriteTo(exeDirectory))
        {
            return new AppPaths(exeDirectory);
        }

        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PocketAgents");

        Directory.CreateDirectory(fallback);
        return new AppPaths(fallback);
    }

    private static bool CanWriteTo(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
