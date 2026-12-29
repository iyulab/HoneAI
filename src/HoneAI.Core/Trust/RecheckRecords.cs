using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Routing;

namespace HoneAI.Trust;

/// <summary>
/// Turns what the router produced into what the trust ledger counts: a drawn decision and its blind
/// recheck into a <see cref="RecheckRecord"/>, and an escalated decision into the tiers that
/// caught a must-catch answer.
/// </summary>
public static class RecheckRecords
{
    /// <summary>
    /// The record of <paramref name="recheck"/> on <paramref name="decision"/>. Agreement is the
    /// settlement policy's predicate, so a tolerance or a same-side-of-a-limit rule counts the same
    /// way it settles. <paramref name="bundleKey"/> is what the decision was made together with
    /// (<see cref="RecheckRecord.BundleKey"/>), when the caller knows it.
    /// </summary>
    /// <exception cref="ArgumentException">The decision was not drawn for recheck, the recheck is of another decision, or it was shown the lower answer.</exception>
    public static RecheckRecord From<TValue>(
        RoutedDecision<TValue> decision, RecheckResult<TValue> recheck, ISettlementPolicy<TValue> policy, string? bundleKey = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(recheck);
        ArgumentNullException.ThrowIfNull(policy);
        if (recheck.Shown)
            throw new ArgumentException(
                "The recheck was shown the lower answer; only a blind recheck is counted in the ledger.", nameof(recheck));
        if (recheck.DecisionId != decision.DecisionId)
            throw new ArgumentException($"The recheck is of decision '{recheck.DecisionId}', not '{decision.DecisionId}'.", nameof(recheck));

        var provenance = decision.Prediction.Provenance;
        if (provenance.Sample is not { Drawn: true } sample)
            throw new ArgumentException(
                $"Decision '{decision.DecisionId}' was not drawn for recheck; only drawn decisions are weighted 1/π.", nameof(decision));

        var verdict = recheck.Verdict;
        var outcome = !verdict.Answered
            ? RecheckOutcome.UpperFailed
            : policy.Agrees(decision.Prediction.Value, verdict.Value!) ? RecheckOutcome.Agreed : RecheckOutcome.Disagreed;

        return new RecheckRecord
        {
            DecisionId = decision.DecisionId,
            TierId = provenance.TierId ?? throw new ArgumentException("The decision's provenance names no tier.", nameof(decision)),
            TierVersion = provenance.TierVersion,
            SliceKey = provenance.SliceKey ?? "",
            DecidedAt = decision.DecidedAt,
            Probability = sample.Probability,
            Knob = sample.Knob,
            KnobRates = sample.KnobRates,
            SnapshotVersion = provenance.SnapshotVersion,
            Outcome = outcome,
            Confidence = provenance.Confidence,
            Risk = sample.Signal?.Risk,
            Weight = sample.Signal?.Weight,
            UpperMustCatch = verdict.Answered && policy.MustCatch(verdict.Value!),
            CheckedBy = recheck.Tier.Id,
            CheckedByVersion = recheck.Tier.Version,
            BundleKey = bundleKey,
        };
    }

    /// <summary>The knob a shadow tier's records are drawn under: every shadowed decision is checked, so π = 1.</summary>
    public const string ShadowKnob = "shadow";

    /// <summary>
    /// The records a settled decision gives the tiers that were in shadow for its slice: a shadow tier answered
    /// something it would have settled, and the tier that did settle the decision answered it too — so the one is
    /// checked against the other at no more cost, with probability 1. Agreement and a must-catch value are the
    /// settlement policy's, counted as a live recheck counts them (the shadow tier's answer is what is checked; the
    /// settling tier's is the check), so a shadow window fills the same ledger cell a stable tier's rechecks do and the
    /// shadow → active release can be judged on it. A decision settled while a policy snapshot was expired is not a
    /// check — nothing vouched for the settling answer — and gives none. A trusted tier that answered something else than a tier
    /// below it, whose value must be caught, is recorded the same way: it did not settle, and the top's answer checks it.
    /// <para>
    /// On a ladder of three tiers or more the settling tier may be a middle one, and then it — not the teacher — is what the shadow
    /// tier was checked by (<see cref="RecheckRecord.CheckedBy"/>). A slice that declares its teacher is not released on such records
    /// (<see cref="WindowSlice.TeacherTierId"/>); the other overload gives the teacher's, from the recheck the middle tier's answer gets anyway.
    /// </para>
    /// </summary>
    public static IReadOnlyList<RecheckRecord> FromShadow<TValue>(
        RoutedDecision<TValue> decision, ISettlementPolicy<TValue> policy, string? bundleKey = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(policy);
        var provenance = decision.Prediction.Provenance;
        if (provenance.Unverified)
            return [];
        var settled = decision.Steps.LastOrDefault(s => s.Outcome == StepOutcome.Settled);
        if (settled is null || !settled.Verdict.Answered)
            return [];

        var records = new List<RecheckRecord>();
        foreach (var step in decision.Steps)
        {
            if (step.Outcome != StepOutcome.Shadowed || !step.Verdict.Answered)
                continue;
            records.Add(new RecheckRecord
            {
                DecisionId = decision.DecisionId,
                TierId = step.Tier.Id,
                TierVersion = step.Tier.Version,
                SliceKey = provenance.SliceKey ?? "",
                DecidedAt = decision.DecidedAt,
                Probability = 1.0,
                Knob = ShadowKnob,
                SnapshotVersion = provenance.SnapshotVersion,
                Outcome = policy.Agrees(step.Verdict.Value!, settled.Verdict.Value!) ? RecheckOutcome.Agreed : RecheckOutcome.Disagreed,
                Confidence = step.Verdict.Confidence,
                UpperMustCatch = policy.MustCatch(settled.Verdict.Value!),
                CheckedBy = settled.Tier.Id,
                CheckedByVersion = settled.Tier.Version,
                BundleKey = bundleKey,
            });
        }
        return records;
    }

    /// <summary>
    /// The records a blind recheck of a settled decision gives the tiers that were in shadow for its slice: the tier above judged the
    /// input alone, so its answer checks theirs as well as the settling tier's, at no more cost. Each carries the probability the decision was
    /// drawn with. Together with <see cref="FromShadow{TValue}(RoutedDecision{TValue}, ISettlementPolicy{TValue}, string?)"/> of the decisions the
    /// teacher settled itself (probability 1), they cover everything the shadow tier answered and judge it by the teacher alone, where the middle
    /// tier's own answers would pass on the mistakes the two tiers share.
    /// </summary>
    /// <exception cref="ArgumentException">The decision was not drawn for recheck, the recheck is of another decision, or it was shown the lower answer.</exception>
    public static IReadOnlyList<RecheckRecord> FromShadow<TValue>(
        RoutedDecision<TValue> decision, RecheckResult<TValue> recheck, ISettlementPolicy<TValue> policy, string? bundleKey = null)
    {
        // The settling tier's own record: the checks of what may be counted are its, and so are the draw and who judged.
        var settled = From(decision, recheck, policy, bundleKey);
        var verdict = recheck.Verdict;
        return decision.Steps
            .Where(s => s.Outcome == StepOutcome.Shadowed && s.Verdict.Answered)
            .Select(s => settled with
            {
                TierId = s.Tier.Id,
                TierVersion = s.Tier.Version,
                Outcome = !verdict.Answered
                    ? RecheckOutcome.UpperFailed
                    : policy.Agrees(s.Verdict.Value!, verdict.Value!) ? RecheckOutcome.Agreed : RecheckOutcome.Disagreed,
                Confidence = s.Verdict.Confidence,
                Risk = null,
                Weight = null,
            })
            .ToList();
    }

    /// <summary>
    /// The tiers below the settling one that answered and sent the decision up, when the answer it
    /// was settled with is a must-catch value — each one's "caught" in its ledger cell. Fully
    /// observed: every escalated decision is judged above.
    /// </summary>
    public static IReadOnlyList<string> CaughtBy<TValue>(RoutedDecision<TValue> decision, ISettlementPolicy<TValue> policy)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(policy);
        if (!policy.MustCatch(decision.Prediction.Value))
            return [];
        return decision.Steps
            .Where(s => s.Outcome == StepOutcome.Escalated)
            .Select(s => s.Tier.Id)
            .ToList();
    }

    /// <summary>
    /// The same decisions as <see cref="CaughtBy{TValue}"/>, as records that can name what they were made together with: one per tier that sent up
    /// a decision settled with a must-catch value, at probability 1. Give them as the window's sent-up records in place of the count where
    /// decisions come in bundles (<see cref="SentUpRecheck.BundleKey"/>) — a count cannot tell forty parts caught from ten photographed four times.
    /// </summary>
    public static IReadOnlyList<SentUpRecheck> SentUpCaught<TValue>(
        RoutedDecision<TValue> decision, ISettlementPolicy<TValue> policy, string? bundleKey = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(policy);
        if (!policy.MustCatch(decision.Prediction.Value))
            return [];
        var provenance = decision.Prediction.Provenance;
        return decision.Steps
            .Where(s => s.Outcome == StepOutcome.Escalated)
            .Select(s => new SentUpRecheck
            {
                DecisionId = decision.DecisionId,
                TierId = s.Tier.Id,
                TierVersion = s.Tier.Version,
                SliceKey = provenance.SliceKey ?? "",
                DecidedAt = decision.DecidedAt,
                Probability = 1.0,
                UpperMustCatch = true,
                CheckedBy = provenance.TierId,
                CheckedByVersion = provenance.TierVersion,
                BundleKey = bundleKey,
            })
            .ToList();
    }
}
