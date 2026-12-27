using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace HoneAI;

/// <summary>
/// The rules an <see cref="EvidencePromotionGate"/> judges by — registered before the candidate is measured, so the
/// evidence cannot choose its own bar.
/// </summary>
public sealed record EvidenceCriteria
{
    /// <summary>
    /// The held-out labels the candidate and the baseline (production, or the experiment the candidate names) are scored on — a file in the MLoop project, built from the
    /// labels of <c>LabelShare.Evaluation</c> (never from what the candidate trained on).
    /// </summary>
    public required string EvaluationDataPath { get; init; }

    /// <summary>The file's weight column — each held-out label's 1/(π · q).</summary>
    public string? Weight { get; init; }

    /// <summary>
    /// How much worse than the baseline the candidate may be and still be called no worse: the upper end of the paired
    /// interval for candidate − baseline loss must not exceed it. 0: no worse at all.
    /// The candidate promoted is the baseline of the next one, so what the margin allows it allows again at every promotion: over many
    /// candidates a margin wide against the difference between them lets the model sink by far more than the margin. Keep it under the
    /// differences you expect, or name an anchor (<see cref="PromotionCandidate.AnchorExperimentId"/>).
    /// </summary>
    public double Margin { get; init; }

    /// <summary>Fewest rows the comparison may rest on.</summary>
    public int MinimumRows { get; init; } = 30;

    /// <summary>
    /// The must-catch classes. When given, the candidate's recall of them on the held-out labels must not fall more
    /// than <see cref="MustCatchRecallMargin"/> under the baseline's — a model as accurate overall that catches fewer of
    /// these is not promoted.
    /// </summary>
    public IReadOnlyCollection<string>? MustCatch { get; init; }

    /// <summary>
    /// How far under the baseline's must-catch recall the candidate's may be. The two recalls are compared as numbers against
    /// this fixed margin - unlike <see cref="Margin"/>, no interval stands behind the comparison. A recall over n must-catch
    /// rows carries a standard error of about sqrt(r(1 - r) / n) (0.02 at recall 0.8 and 430 rows), so a margin under that
    /// is under the noise: two models of equal quality are then refused or promoted by chance. Choose it from the number of
    /// must-catch rows the held-out labels hold, not from the size of loss that would matter.
    /// </summary>
    public double MustCatchRecallMargin { get; init; }
}

/// <summary>
/// Evidence decides: the candidate and the baseline — the model in production, or the experiment the candidate names
/// (<see cref="PromotionCandidate.BaselineExperimentId"/>) — are scored on the same held-out labels, paired per
/// row, and the candidate is promoted when it is shown no worse (<see cref="EvidenceCriteria"/>). It never waits — the
/// labels it was given are all it will see, so evidence too thin to show the candidate no worse refuses it, and
/// production stays. The first model of a name — nothing in production, and no baseline named — is promoted. A baseline that is
/// named and not there refuses. Each rule's value, limit and outcome are on the verdict (<see cref="PromotionVerdict.Rules"/>).
/// </summary>
/// <remarks>
/// A promotion it makes is a tier's new version shown no worse (<see cref="PromotionVerdict.ProvenNoWorse"/>) — it
/// keeps the old version's standing in the trust lifecycle rather than earning it in shadow from the start.
/// </remarks>
public sealed class EvidencePromotionGate : IPromotionGate
{
    private readonly IMLoopClient _mloop;
    private readonly EvidenceCriteria _criteria;

    /// <param name="mloop">The MLoop the candidate was trained in.</param>
    /// <param name="criteria">The rules.</param>
    public EvidencePromotionGate(IMLoopClient mloop, EvidenceCriteria criteria)
    {
        _mloop = mloop ?? throw new ArgumentNullException(nameof(mloop));
        _criteria = criteria ?? throw new ArgumentNullException(nameof(criteria));
        ArgumentException.ThrowIfNullOrWhiteSpace(criteria.EvaluationDataPath, nameof(criteria));
        if (!(criteria.Margin >= 0) || !(criteria.MustCatchRecallMargin >= 0))
            throw new ArgumentOutOfRangeException(nameof(criteria), "Margins are not negative.");
        if (criteria.MinimumRows < 1)
            throw new ArgumentOutOfRangeException(nameof(criteria), criteria.MinimumRows, "At least one row.");
    }

    /// <inheritdoc />
    public async Task<PromotionVerdict> JudgeAsync(PromotionCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if ((Misnamed(candidate.BaselineExperimentId, "baseline", "to compare with production", candidate)
            ?? Misnamed(candidate.AnchorExperimentId, "anchor", "for no anchor", candidate)) is { } misnamed)
            return Refused(misnamed);

        var anchor = candidate.AnchorExperimentId?.Trim();
        var named = candidate.BaselineExperimentId?.Trim();
        if (named is null && await _mloop.GetInfoAsync(candidate.Model, cancellationToken).ConfigureAwait(false) is null)
        {
            if (anchor is null)
                return Decided(PromotionDecision.Promote, "nothing is in production to compare with — the first model", provenNoWorse: false);
            // Nothing to replace, and still a model to be held to: not a first model.
            named = anchor;
        }

        var against = named ?? "production";
        var (evaluation, missing) = await CompareAsync(candidate, against, isNamed: named is not null, cancellationToken).ConfigureAwait(false);
        if (evaluation is null)
            return Refused(missing!);

        // Every rule is judged, also after one failed: whoever reads a refusal sees all that was missing.
        var rules = Paired(evaluation, against);
        if (anchor is not null)
        {
            var anchored = evaluation;
            // Production is often the anchor itself; the comparison just made then answers both.
            if (!SameExperiment(anchor, evaluation.Against ?? against))
            {
                (anchored, missing) = await CompareAsync(candidate, anchor, isNamed: true, cancellationToken).ConfigureAwait(false);
                if (anchored is null)
                    return Refused(missing!);
            }
            rules.Add(Within(PromotionRuleNames.AnchorLossDifferenceUpper, anchored, $"the anchor {anchor}"));
        }
        if (_criteria.MustCatch is { Count: > 0 } mustCatch)
            rules.Add(await MustCatchAsync(evaluation, candidate, against, mustCatch, cancellationToken).ConfigureAwait(false));

        var failed = rules.Where(r => !r.Passed).ToList();
        // Without a paired comparison the first two rules fail for one reason, said once.
        var reason = string.Join("; ", (failed.Count > 0 ? failed : rules.Skip(1)).Select(r => r.Detail).Distinct());
        return Decided(failed.Count > 0 ? PromotionDecision.Refuse : PromotionDecision.Promote, reason, provenNoWorse: failed.Count == 0) with { Rules = rules };
    }

    private static bool SameExperiment(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? Misnamed(string? named, string role, string orNone, PromotionCandidate candidate) => named switch
    {
        null => null,
        _ when string.IsNullOrWhiteSpace(named) => $"the {role} experiment is named as an empty text; name one, or none {orNone}",
        _ when SameExperiment(named.Trim(), candidate.ExperimentId) => $"the {role} {named.Trim()} is the candidate itself",
        _ => null,
    };

    /// <summary>The candidate scored against one model on the held-out labels, or why there is none to score against.</summary>
    private async Task<(MLoopEvaluation? Evaluation, string? Missing)> CompareAsync(
        PromotionCandidate candidate, string against, bool isNamed, CancellationToken cancellationToken)
    {
        try
        {
            return (await _mloop.EvaluateAsync(new MLoopEvaluationRequest(
                _criteria.EvaluationDataPath, candidate.ExperimentId, candidate.Model, _criteria.Weight, against),
                cancellationToken).ConfigureAwait(false), null);
        }
        catch (MLoopClientException ex) when (isNamed && ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Named and not there: an answer about this candidate, not an outage and not a first model.
            return (null, $"the candidate could not be compared with {against}: {ex.Message}");
        }
    }

    private List<PromotionRule> Paired(MLoopEvaluation evaluation, string against)
    {
        var difference = Within(PromotionRuleNames.LossDifferenceUpper, evaluation, against);
        if (evaluation.Paired is not { } paired)
            return [new(PromotionRuleNames.Rows, null, _criteria.MinimumRows, AtLeast: true, Passed: false, difference.Detail), difference];

        var enough = paired.Rows >= _criteria.MinimumRows;
        return
        [
            new(PromotionRuleNames.Rows, paired.Rows, _criteria.MinimumRows, AtLeast: true, enough,
                enough ? $"{paired.Rows} held-out rows" : $"{paired.Rows} held-out rows, under the {_criteria.MinimumRows} the comparison needs"),
            difference,
        ];
    }

    /// <summary>The upper end of the paired interval against one model, held to the margin.</summary>
    private PromotionRule Within(string rule, MLoopEvaluation evaluation, string against)
    {
        if (evaluation.Paired is not { } paired)
            return new(rule, null, _criteria.Margin, AtLeast: false, Passed: false,
                $"the candidate and {against} could not be compared row by row: {evaluation.NotPaired ?? "no comparison"}");

        // Asked as "within", so an interval without an upper end (NaN) is not within.
        var within = paired.High <= _criteria.Margin;
        var interval = $"{paired.Measure} candidate − {against} {F(paired.Difference)} [{F(paired.Low)}, {F(paired.High)}] on {paired.Rows} rows";
        return new(rule, double.IsFinite(paired.High) ? paired.High : null, _criteria.Margin, AtLeast: false, within,
            within
                ? $"shown no worse: {interval}, within the margin {F(_criteria.Margin)}"
                : $"not shown no worse: {interval}, upper end over the margin {F(_criteria.Margin)}");
    }

    private async Task<PromotionRule> MustCatchAsync(
        MLoopEvaluation evaluation, PromotionCandidate candidate, string against, IReadOnlyCollection<string> mustCatch, CancellationToken cancellationToken)
    {
        var baseline = await _mloop.EvaluateAsync(new MLoopEvaluationRequest(
            _criteria.EvaluationDataPath, ExperimentId: evaluation.Against ?? candidate.BaselineExperimentId?.Trim(), Model: candidate.Model, Weight: _criteria.Weight),
            cancellationToken).ConfigureAwait(false);
        var candidateRecall = evaluation.Confusion?.Recall(mustCatch);
        double? limit = baseline.Confusion?.Recall(mustCatch) is { } b ? b - _criteria.MustCatchRecallMargin : null;
        if (candidateRecall is not { } c || limit is not { } least)
            return new(PromotionRuleNames.MustCatchRecall, candidateRecall, limit, AtLeast: true, Passed: false,
                $"no held-out row is labeled {string.Join(" / ", mustCatch)}, so must-catch recall cannot be judged");

        var theirs = F(baseline.Confusion!.Recall(mustCatch)!.Value);
        var passed = c >= least;
        return new(PromotionRuleNames.MustCatchRecall, c, least, AtLeast: true, passed, passed
            ? $"must-catch recall {F(c)} against {against}'s {theirs}"
            : $"must-catch recall {F(c)} under {against}'s {theirs} by more than {F(_criteria.MustCatchRecallMargin)}");
    }

    private static PromotionVerdict Refused(string reason) => Decided(PromotionDecision.Refuse, reason, provenNoWorse: false);

    private static PromotionVerdict Decided(PromotionDecision decision, string reason, bool provenNoWorse)
        => new(decision, reason, JudgeKind.Statistics) { ProvenNoWorse = provenNoWorse };

    private static string F(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
