namespace PocketAgents.App;

internal static class IpcSmokeTest
{
    public static async Task<int> RunAsync()
    {
        await using CodexIpcClient ipc = await CodexIpcClient.ConnectAsync(CancellationToken.None);
        IReadOnlyList<IpcThreadInfo> threads = await ipc.DiscoverThreadsAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        Console.WriteLine($"threads={threads.Count}");
        foreach (IpcThreadInfo thread in threads.Take(10))
        {
            Console.WriteLine($"{thread.Id} {thread.Title}");
        }

        string? sendText = Environment.GetCommandLineArgs()
            .SkipWhile(arg => !arg.Equals("--send", StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(sendText) && threads.Count > 0)
        {
            CodexMessageResult result = await ipc.StartTurnAsync(threads[0].Id, sendText, CancellationToken.None);
            Console.WriteLine(result.Text);
        }

        return 0;
    }
}
