using HoneAI.Agents.Mcp;
using IronHive.Agent.Loop;
using IronHive.Agent.Invocation;
using Microsoft.Extensions.AI;

namespace HoneAI.Agents;

/// <summary>
/// MLOps agent: wraps IronHive.Agent's <see cref="AgentLoop"/>, runs under the consumer-supplied
/// system prompt (persona), and exposes mloop-mcp tools to the LLM. The single <see cref="AgentLoop"/>
/// instance keeps conversation history across <see cref="RunAsync"/> calls (multi-turn).
///
/// Persona ownership lives with the consumer (HoneAI.Core RolePersona), not here — this type is the
/// role-neutral engine/tool wiring the ②-family roles share.
/// </summary>
public sealed class MloopAgent
{
    private readonly IAgentLoop _loop;

    private MloopAgent(IAgentLoop loop) => _loop = loop;

    /// <summary>Creates the agent: fetches the tools from <paramref name="toolProvider"/> and builds the loop from <paramref name="options"/>.</summary>
    public static async Task<MloopAgent> CreateAsync(
        MloopAgentOptions options,
        IMloopToolProvider toolProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(toolProvider);

        var tools = await toolProvider.GetToolsAsync(cancellationToken);

        // Tool calls run within a turn, through the engine's pipeline: a call repeated without progress ends the turn and a call with an argument missing
        // is told so. The retry sits inside, around one model request, so a dropped request never runs a tool twice.
        var chatClient = options.ChatClient.AsBuilder()
            .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault())
            .UseTransientRetry()
            .Build();

        var agentOptions = new AgentOptions
        {
            SystemPrompt = options.SystemPrompt,
            ModelId = options.ModelId,
            Temperature = options.Temperature,
            MaxTokens = options.MaxTokens,
            Tools = [.. tools],
        };

        var loop = new AgentLoop(chatClient, agentOptions);
        return new MloopAgent(loop);
    }

    /// <summary>Runs one user turn and returns the full response.</summary>
    public Task<AgentResponse> RunAsync(string prompt, CancellationToken cancellationToken = default)
        => _loop.RunAsync(prompt, cancellationToken);

    /// <summary>Runs one user turn, streaming response chunks.</summary>
    public IAsyncEnumerable<AgentResponseChunk> RunStreamingAsync(string prompt, CancellationToken cancellationToken = default)
        => _loop.RunStreamingAsync(prompt, cancellationToken);
}
