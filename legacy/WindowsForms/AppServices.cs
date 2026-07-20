namespace PocketAgents.App;

public sealed class AppServices : IDisposable
{
    public AppServices()
    {
        Paths = AppPaths.Create();
        Log = new AppLog();
        ConfigStore = new ConfigStore(Paths.ConfigPath);
        StateStore = new StateStore(Paths.StatePath);
        Startup = new StartupManager("PocketAgents");
        CcSwitch = new CcSwitchService();
        CcSwitchRestarter = new CcSwitchDesktopRestarter();
        Bot = new TelegramBotService(ConfigStore, StateStore, Log);
    }

    public AppPaths Paths { get; }

    public AppLog Log { get; }

    public ConfigStore ConfigStore { get; }

    public StateStore StateStore { get; }

    public StartupManager Startup { get; }

    public CcSwitchService CcSwitch { get; }

    public CcSwitchDesktopRestarter CcSwitchRestarter { get; }

    public TelegramBotService Bot { get; }

    public void Dispose()
    {
        Bot.Dispose();
    }
}
