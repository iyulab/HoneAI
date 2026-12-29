using Microsoft.Extensions.AI;

namespace HoneAI.Agents;

/// <summary>
/// Configuration for <see cref="MloopAgent"/>. Provider-agnostic: the consumer supplies the
/// <see cref="IChatClient"/>; HoneAI.Agents never forces a specific LLM provider.
/// </summary>
public sealed class MloopAgentOptions
{
    /// <summary>LLM chat client (any Microsoft.Extensions.AI-compatible provider).</summary>
    public required IChatClient ChatClient { get; init; }

    /// <summary>
    /// The full system prompt (persona) the agent runs under. HoneAI.Agents is persona-neutral engine
    /// wiring, so the consumer supplies this — typically <c>HoneAI.Core.RolePersona.BuildInstructions</c>
    /// for the relevant lifecycle role (e.g. Orchestrator), plus any runtime addenda (project path, etc.).
    /// </summary>
    public required string SystemPrompt { get; init; }

    /// <summary>Model id, used for token pricing/telemetry and to know the model's context window. Optional.</summary>
    public string? ModelId { get; init; }

    /// <summary>Sampling temperature. Optional.</summary>
    public float? Temperature { get; init; }

    /// <summary>
    /// The model's context window in tokens, for a model whose id does not tell it (a local one). A conversation that comes close to the window is sent with its
    /// older part summarized. Where neither tells the window, that happens after the server has refused a request as too long, if the client reports
    /// it as a <c>ContextOverflowException</c>. Optional.
    /// </summary>
    public int? MaxContextTokens { get; init; }

    /// <summary>Max output tokens. Optional.</summary>
    public int? MaxTokens { get; init; }
}
