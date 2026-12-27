namespace HoneAI;

/// <summary>What a promotion gate decided for a trained model.</summary>
public enum PromotionDecision
{
    /// <summary>Put it in production.</summary>
    Promote = 0,

    /// <summary>Keep production as it is; the run completes without promotion.</summary>
    Refuse = 1,

    /// <summary>Not decided yet — a person has not reviewed it, a shadow has not earned its standing. The run waits and resumes.</summary>
    Wait = 2,
}

/// <summary>A trained model a promotion gate decides on.</summary>
/// <param name="RunId">The lifecycle run that trained it.</param>
/// <param name="Model">The MLoop model name.</param>
/// <param name="ExperimentId">The experiment the training produced.</param>
public sealed record PromotionCandidate(string RunId, string Model, string ExperimentId)
{
    /// <summary>The id a review of it is kept under (<see cref="LifecycleRequest.ReviewId"/>, or the run id).</summary>
    public string? ReviewId { get; init; }

    /// <summary>Its metrics on MLoop's own held-out rows.</summary>
    public IReadOnlyDictionary<string, double>? Metrics { get; init; }

    /// <summary>MLoop's warnings about it.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>When its training completed.</summary>
    public DateTimeOffset? TrainedAt { get; init; }

    /// <summary>
    /// The experiment the candidate is to be compared with (<see cref="LifecycleRequest.BaselineExperimentId"/>); null: the one in
    /// MLoop's production. For a consumer that keeps which version it uses in a registry of its own and predicts by experiment:
    /// nothing is in production there, and without a name every candidate reads as the first model. An experiment that is named and
    /// not there is a refusal, never a first model. Read by <c>EvidencePromotionGate</c>.
    /// </summary>
    public string? BaselineExperimentId { get; init; }

    /// <summary>
    /// A fixed experiment the candidate is held to besides the one it would replace; null: none. Each promotion becomes the next
    /// comparison's baseline, so a loss within the margin can be allowed again at every one of them and add up; against an anchor
    /// the margin is allowed once. Keep the name yourself, and move it only to a candidate shown better than the anchor
    /// (<see cref="PromotionRuleNames.AnchorLossDifferenceUpper"/> under 0). Named and not there refuses. Read by <c>EvidencePromotionGate</c>.
    /// </summary>
    public string? AnchorExperimentId { get; init; }

    /// <summary>What it learned from, when the run was given it (<see cref="LifecycleRequest.TrainingSet"/>).</summary>
    public TrainingSetManifest? TrainingSet { get; init; }
}

/// <summary>One rule a promotion gate judged by: what was measured, the limit it was held to, and whether it held.</summary>
/// <param name="Name">Which rule — for <c>EvidencePromotionGate</c>, one of <see cref="PromotionRuleNames"/>.</param>
/// <param name="Value">What was measured; null when it could not be.</param>
/// <param name="Limit">The limit; null when it depends on a measurement that could not be made.</param>
/// <param name="AtLeast">The value must be at least the limit; false: at most.</param>
/// <param name="Passed">Whether it held. A rule that could not be measured did not.</param>
/// <param name="Detail">The rule's outcome in words.</param>
public sealed record PromotionRule(string Name, double? Value, double? Limit, bool AtLeast, bool Passed, string Detail);

/// <summary>The rules <c>EvidencePromotionGate</c> reports (<see cref="PromotionRule.Name"/>).</summary>
public static class PromotionRuleNames
{
    /// <summary>Held-out rows both models answered, against the fewest the comparison may rest on.</summary>
    public const string Rows = "rows";

    /// <summary>The upper end of the paired interval for candidate − baseline loss, against the registered margin.</summary>
    public const string LossDifferenceUpper = "loss_difference_upper";

    /// <summary>
    /// The same upper end against the anchor (<see cref="PromotionCandidate.AnchorExperimentId"/>), held to the same margin; reported when an
    /// anchor is named. Under 0, the candidate is shown better than the anchor and can be the next one.
    /// </summary>
    public const string AnchorLossDifferenceUpper = "anchor_loss_difference_upper";

    /// <summary>The candidate's recall of the must-catch classes, against the baseline's less the registered margin.</summary>
    public const string MustCatchRecall = "must_catch_recall";
}

/// <summary>A promotion gate's decision, and why.</summary>
/// <param name="Decision">What it decided.</param>
/// <param name="Reason">Why — for the run's trail; what the decision rests on, in words a person can check.</param>
/// <param name="DecidedBy">Who decided: <see cref="JudgeKind.Human"/> for a review, <see cref="JudgeKind.Statistics"/> for evidence.</param>
public sealed record PromotionVerdict(PromotionDecision Decision, string? Reason, JudgeKind DecidedBy)
{
    /// <summary>
    /// The candidate was shown no worse than the model it was compared with — the evidence a tier's new version keeps its
    /// standing on (<c>LiveSignals.VersionProvenNoWorse</c>) instead of starting again in shadow.
    /// </summary>
    public bool ProvenNoWorse { get; init; }

    /// <summary>
    /// Every rule the gate judged by, each with its value, limit and outcome — also the ones after the first that failed. Null from a
    /// gate that judges by none (a person's review), or when nothing was compared.
    /// </summary>
    public IReadOnlyList<PromotionRule>? Rules { get; init; }

    /// <summary>Who decided, when a person did — a review's <see cref="ReviewDecision.ReviewerKey"/>; null for evidence.</summary>
    public string? By { get; init; }
}

/// <summary>
/// Decides whether a trained model goes to production — the review stage of <see cref="IModelLifecycle"/>. A person's
/// review is one gate (the default); evidence on held-out labels and a shadow's earned standing are others. A gate
/// that cannot decide yet answers <see cref="PromotionDecision.Wait"/>, and the run asks it again when resumed — so it
/// must answer the same candidate the same way, without side effects beyond the first ask (opening a review once).
/// </summary>
public interface IPromotionGate
{
    /// <summary>Decides on <paramref name="candidate"/>.</summary>
    Task<PromotionVerdict> JudgeAsync(PromotionCandidate candidate, CancellationToken cancellationToken = default);
}
