namespace HoneAI;

/// <summary>
/// A trust-loop role an agent plays when reasoning about a prediction. This is
/// <b>not</b> a new agent type — role execution is delegated to an agent framework
/// (e.g. IronHive's <c>IAgent</c>/<c>IAgentOrchestrator</c>); this enum is the
/// <b>identifier of the trust-loop seat</b> a given agent occupies, used as the
/// role↔agent binding key and stamped onto <see cref="PredictionProvenance.Role"/>
/// (which role at which layer gave the judgment). It parallels <see cref="JudgeKind"/> — the
/// kind says <i>what sort of judge</i> answered; the role says <i>which expert
/// persona</i> it played.
/// </summary>
public enum AgentRole
{
    /// <summary>Turns a problem on the floor into an ML problem: the task, the label and the metric.</summary>
    Translator,

    /// <summary>Runs exploration, feature work, trainer choice and training, through the MLoop MCP tools.</summary>
    Orchestrator,

    /// <summary>Judges what is escalated to the top tier, standing in for an expert in the task's domain.</summary>
    DomainExpert,

    /// <summary>Checks an ML prediction a second time.</summary>
    Inspector,

    /// <summary>Interprets, explains and reports results.</summary>
    Operator,

    /// <summary>Arbitrates when roles disagree (multi-agent).</summary>
    Arbiter,
}
