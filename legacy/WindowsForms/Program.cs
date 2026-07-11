using PocketAgents.App;

if (Environment.GetCommandLineArgs().Any(arg => arg.Equals("--ipc-smoke-test", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await IpcSmokeTest.RunAsync();
    return;
}

using var singleInstance = new Mutex(initiallyOwned: true, "PocketAgents.SingleInstance", out bool isFirstInstance);
if (!isFirstInstance)
{
    MessageBox.Show(
        "PocketAgents is already running. Close the existing window before starting another one.",
        "PocketAgents",
        MessageBoxButtons.OK,
        MessageBoxIcon.Information);
    return;
}

ApplicationConfiguration.Initialize();
using var services = new AppServices();
Application.Run(new MainForm(services));
