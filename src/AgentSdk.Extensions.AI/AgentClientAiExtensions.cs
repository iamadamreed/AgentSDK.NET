using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using Microsoft.Extensions.AI;

namespace AgentSdk.Extensions.AI;

/// <summary>
/// Extension methods adapting <see cref="IAgentClient"/> to <c>Microsoft.Extensions.AI</c> abstractions.
/// </summary>
/// <remarks>
/// All overloads return an <see cref="AgentClientChatClient"/> wrapper that leaves ownership of the
/// underlying <see cref="IAgentClient"/> with the caller; disposing the returned <see cref="IChatClient"/>
/// does not dispose <see cref="IAgentClient"/>.
/// </remarks>
public static class AgentClientAiExtensions
{
    /// <summary>
    /// Wraps an <see cref="IAgentClient"/> as an <see cref="IChatClient"/> using a session options factory
    /// with default metadata and <c>closeAfterRun = true</c>.
    /// </summary>
    /// <param name="agentClient">The agent client to adapt.</param>
    /// <param name="sessionOptionsFactory">Factory creating base <see cref="AgentSessionOptions"/> for each request.</param>
    /// <returns>An <see cref="IChatClient"/> backed by <paramref name="agentClient"/>.</returns>
    public static IChatClient AsIChatClient(
        this IAgentClient agentClient,
        Func<AgentSessionOptions> sessionOptionsFactory)
    {
        return new AgentClientChatClient(agentClient, sessionOptionsFactory);
    }

    /// <summary>
    /// Wraps an <see cref="IAgentClient"/> as an <see cref="IChatClient"/> using a session options factory.
    /// </summary>
    /// <param name="agentClient">The agent client to adapt.</param>
    /// <param name="sessionOptionsFactory">Factory creating base <see cref="AgentSessionOptions"/> for each request.</param>
    /// <param name="providerName">Optional provider name reported in <see cref="ChatClientMetadata"/>.</param>
    /// <param name="defaultModelId">Optional default model identifier reported in <see cref="ChatClientMetadata"/>.</param>
    /// <param name="closeAfterRun">Whether to close each run session upon completion.</param>
    /// <returns>An <see cref="IChatClient"/> backed by <paramref name="agentClient"/>.</returns>
    public static IChatClient AsIChatClient(
        this IAgentClient agentClient,
        Func<AgentSessionOptions> sessionOptionsFactory,
        string? providerName,
        string? defaultModelId,
        bool closeAfterRun)
    {
        return new AgentClientChatClient(
            agentClient,
            sessionOptionsFactory,
            providerName,
            defaultModelId,
            closeAfterRun);
    }

    /// <summary>
    /// Wraps an <see cref="IAgentClient"/> as an <see cref="IChatClient"/> using base session settings.
    /// </summary>
    /// <param name="agentClient">The agent client to adapt.</param>
    /// <param name="workingDirectory">Working directory assigned to created sessions.</param>
    /// <param name="agent">Optional agent slug or profile name.</param>
    /// <param name="provider">Optional provider identifier override.</param>
    /// <param name="defaultModelId">Optional default model identifier reported in <see cref="ChatClientMetadata"/>.</param>
    /// <param name="closeAfterRun">Whether to close each run session upon completion.</param>
    /// <returns>An <see cref="IChatClient"/> backed by <paramref name="agentClient"/>.</returns>
    public static IChatClient AsIChatClient(
        this IAgentClient agentClient,
        string workingDirectory,
        string? agent = null,
        AgentProviderId? provider = null,
        string? defaultModelId = null,
        bool closeAfterRun = true)
    {
        return new AgentClientChatClient(
            agentClient,
            workingDirectory,
            agent,
            provider,
            defaultModelId,
            closeAfterRun);
    }
}
