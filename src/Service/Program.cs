using PocketAgents.Core;

if (HasOption(args, "--help") || HasOption(args, "-h"))
{
    PrintUsage();
    return;
}

string? home = GetOption(args, "--home");
bool initConfig = HasOption(args, "--init-config");
AppPaths paths = AppPaths.Create(home);
var log = new AppLog();
log.EntryAdded += (_, entry) => Console.WriteLine(entry.ToString());

var configStore = new ConfigStore(paths.ConfigPath);
var stateStore = new StateStore(paths.StatePath);

if (initConfig)
{
    Console.WriteLine($"Config initialized: {paths.ConfigPath}");
    return;
}

AppConfig config = configStore.Snapshot();
int enabledCount = config.BotProfiles.Count(profile => profile.Enabled);
if (enabledCount == 0)
{
    Console.WriteLine($"No enabled bot profiles. Edit {paths.ConfigPath} and set botProfiles[].enabled=true.");
    return;
}

using var service = new TelegramAgentService(configStore, stateStore, log, handoffDirectory: paths.HandoffDirectory);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();

Console.WriteLine($"PocketAgents service starting with {enabledCount} enabled profile(s).");
Console.WriteLine($"Config: {paths.ConfigPath}");
Console.WriteLine($"State:  {paths.StatePath}");
await service.RunUntilCancelledAsync(stop.Token);

static string? GetOption(string[] args, string name)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }

    return null;
}

static bool HasOption(string[] args, string name)
{
    return args.Any(arg => arg.Equals(name, StringComparison.OrdinalIgnoreCase));
}

static void PrintUsage()
{
    Console.WriteLine("""
PocketAgents.Service

Usage:
  dotnet run --project src/Service/Service.csproj -- --init-config --home ~/.pocketagents
  dotnet run --project src/Service/Service.csproj -- --home ~/.pocketagents
  ./PocketAgents.Service --home ~/.pocketagents

Options:
  --home <path>      PocketAgents home directory. Defaults to $POCKETAGENTS_HOME or ~/.pocketagents.
  --init-config      Create or migrate data/config.json, then exit.
  -h, --help         Show this help.

Configure data/config.json with two botProfiles to control Codex CLI and Claude Code CLI from separate Telegram bots.
""");
}
