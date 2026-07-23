namespace PocketAgents.Core;

public sealed class AgentBackendFactory
{
    private readonly IReadOnlyDictionary<AgentKind, IAgentBackend> _backends;

    public AgentBackendFactory()
    {
        _backends = new Dictionary<AgentKind, IAgentBackend>
        {
            [AgentKind.CodexCli] = new CodexCliBackend(),
            [AgentKind.ClaudeCli] = new ClaudeCliBackend(),
            [AgentKind.CodexDesktop] = new CodexDesktopBackend()
        };
    }

    public IAgentBackend Get(BotProfileConfig profile)
    {
        if (_backends.TryGetValue(profile.Agent, out IAgentBackend? backend))
        {
            return backend;
        }

        throw new InvalidOperationException($"Unsupported agent kind: {profile.Agent}");
    }
}
