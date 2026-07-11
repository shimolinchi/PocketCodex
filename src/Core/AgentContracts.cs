namespace PocketAgents.Core;

public interface IAgentBackend
{
    AgentKind Kind { get; }

    Task<AgentStatus> CheckStatusAsync(BotProfileConfig profile, AgentSessionBinding? binding, CancellationToken cancellationToken);

    Task<AgentRunResult> StartOrResumeAsync(
        BotProfileConfig profile,
        AgentSessionBinding? binding,
        string prompt,
        bool forceNewSession,
        Func<AgentRunEvent, CancellationToken, Task<string?>>? onEvent,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AgentSessionInfo>> ListSessionsAsync(BotProfileConfig profile, CancellationToken cancellationToken);

    Task ResetSessionAsync(BotProfileConfig profile, AgentSessionBinding? binding, CancellationToken cancellationToken);
}

public sealed record AgentStatus(
    bool IsReady,
    string Message,
    string? SessionId = null);

public sealed record AgentRunResult(
    string Text,
    IReadOnlyList<string> ReferencedFiles,
    string? SessionId,
    IReadOnlyList<AgentRunEvent> Events,
    int ExitCode,
    string StandardError);

public sealed record AgentRunEvent(
    string Kind,
    string Text,
    DateTimeOffset Timestamp,
    string InteractionId = "",
    IReadOnlyList<AgentChoice>? Choices = null,
    bool RequiresResponse = false);

public sealed record AgentChoice(
    string Label,
    string Value);

public sealed record AgentSessionInfo(
    string SessionId,
    string Label,
    DateTimeOffset? UpdatedAt);
