using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HoneAI;

/// <summary>How a blind recheck of a settled decision came out.</summary>
public enum RecheckOutcome
{
    /// <summary>The tier above answered, and its answer agrees with the settled one (by the settlement policy's predicate).</summary>
    Agreed = 0,

    /// <summary>The tier above answered differently.</summary>
    Disagreed = 1,

    /// <summary>
    /// The tier above gave no answer — it abstained, was cut off, or timed out. Not random: hard
    /// inputs fail more often, so the ledger counts these at both ends of an interval rather than
    /// dropping them.
    /// </summary>
    UpperFailed = 2,
}

/// <summary>
/// One settled decision that was drawn for recheck, and what the tier above said about it.
/// </summary>
/// <remarks>
/// Every recheck is of a decision a lower tier <i>settled</i> — a decision that went up was judged
/// above anyway and needs no recheck. So a recheck whose upper answer is a must-catch value is a
/// miss: the lower tier settled something it should have sent up.
/// </remarks>
public sealed record RecheckRecord
{
    /// <summary>The decision's id — with <see cref="TierId"/> and <see cref="CheckedBy"/>, the key a recheck is recorded under once.</summary>
    public required string DecisionId { get; init; }

    /// <summary>The tier that settled the decision (the one being measured).</summary>
    public required string TierId { get; init; }

    /// <summary>
    /// The version of that tier that answered. A window's close counts only the version it judges, so what one model showed is not
    /// evidence for the next. Null on records written before it was kept; those are counted for whatever version is judged.
    /// </summary>
    public string? TierVersion { get; init; }

    /// <summary>The input's slice.</summary>
    public required string SliceKey { get; init; }

    /// <summary>
    /// When the decision was made. Windows are assigned by this, not by when the recheck came back,
    /// so a late result does not move a window it does not belong to.
    /// </summary>
    public required DateTimeOffset DecidedAt { get; init; }

    /// <summary>The probability π the decision was drawn with (from its provenance's sample draw).</summary>
    public required double Probability { get; init; }

    /// <summary>The knob that set π.</summary>
    public string? Knob { get; init; }

    /// <summary>Every knob's rate when the decision was drawn (<see cref="SampleDraw.KnobRates"/>).</summary>
    public IReadOnlyDictionary<string, double>? KnobRates { get; init; }

    /// <summary>The policy snapshot the decision was made under.</summary>
    public string? SnapshotVersion { get; init; }

    /// <summary>How the recheck came out.</summary>
    public required RecheckOutcome Outcome { get; init; }

    /// <summary>The settling tier's confidence in the answer it settled, when it gave one.</summary>
    public double? Confidence { get; init; }

    /// <summary>The selection signal's raw risk for the decision (<see cref="SelectionSignal.Risk"/>), when there was one — what a calibration is fitted on.</summary>
    public double? Risk { get; init; }

    /// <summary>The selection signal's weight for the decision (<see cref="SelectionSignal.Weight"/>), when there was a signal.</summary>
    public double? Weight { get; init; }

    /// <summary>The tier above answered with a must-catch value. Meaningless when <see cref="Outcome"/> is <see cref="RecheckOutcome.UpperFailed"/>.</summary>
    public bool UpperMustCatch { get; init; }

    /// <summary>The tier that rechecked (the teacher).</summary>
    public string? CheckedBy { get; init; }

    /// <summary>The version of the tier that rechecked, when known — what lets a ledger tell evidence taken from one teacher from evidence taken from its successor. Null on records written before it was kept.</summary>
    public string? CheckedByVersion { get; init; }

    /// <summary>The checker did not see the settled answer. A recheck is blind by default.</summary>
    public bool Blind { get; init; } = true;

    /// <summary>
    /// What this decision was made together with — a session, a task, a batch: decisions that tend to be right or wrong
    /// together. Null when the decision stands alone. A ledger does not count the rechecks of one bundle as independent
    /// evidence: the size its agreement interval rests on is at most the number of bundles in the window (fewer when
    /// they differ in weight), which is the size that holds however closely a bundle's decisions move together. A record
    /// without a key is a bundle of its own. One key per record: where two groupings apply, name the wider one.
    /// </summary>
    /// <remarks>
    /// The wider interval holds a tier back in both directions: it gains ground later, and one that already has ground loses it
    /// later, because its agreement has to be shown under the target from as few bundles. So when a consumer starts naming bundles,
    /// the tiers that gained ground on records without a key go back to shadow (<c>SliceStanding.New</c>): their standing rests on
    /// rechecks counted as independent, and windows that name the bundles would take long to show it wrong.
    /// </remarks>
    public string? BundleKey { get; init; }

    /// <summary>
    /// How many rechecks alike in every other field this record stands for — 1 by default. A ledger reads a record of
    /// <c>k</c> exactly as <c>k</c> separate records, so a consumer with thousands of identical rechecks (same π, same
    /// outcome) need not hold each one. <see cref="DecisionId"/> then names the group, not a decision. Paths that place a
    /// recheck by its own decision id — a knob's sub-sample, a selection fit's held-out half — refuse a record of more than one.
    /// </summary>
    public int Count { get; init; } = 1;
}

/// <summary>
/// One decision a tier <i>sent up</i> that the tier above was asked about only by sample — what a miss rate needs when the
/// tier above does not judge everything sent to it (one blind queue over a tier's settled and sent-up decisions alike, for a
/// judge who comes when they can). It is not a <see cref="RecheckRecord"/>: a recheck measures what the tier settled, and
/// a sent-up decision is not that.
/// </summary>
public sealed record SentUpRecheck
{
    /// <summary>The decision's id.</summary>
    public required string DecisionId { get; init; }

    /// <summary>The tier that sent the decision up (the one being measured).</summary>
    public required string TierId { get; init; }

    /// <summary>The version of that tier that sent it up (<see cref="RecheckRecord.TierVersion"/>).</summary>
    public string? TierVersion { get; init; }

    /// <summary>The input's slice.</summary>
    public required string SliceKey { get; init; }

    /// <summary>When the decision was made — windows are assigned by this.</summary>
    public required DateTimeOffset DecidedAt { get; init; }

    /// <summary>The probability π the decision was drawn with, reach included.</summary>
    public required double Probability { get; init; }

    /// <summary>The tier above gave no answer — it passed, was cut off, or timed out.</summary>
    public bool UpperFailed { get; init; }

    /// <summary>The tier above answered with a must-catch value.</summary>
    public bool UpperMustCatch { get; init; }

    /// <summary>The tier that judged.</summary>
    public string? CheckedBy { get; init; }

    /// <summary>The version of the tier that judged, when known.</summary>
    public string? CheckedByVersion { get; init; }

    /// <summary>The checker did not see that the tier sent the decision up, nor its answer. Blind by default; a sighted one is not counted.</summary>
    public bool Blind { get; init; } = true;

    /// <summary>
    /// What this decision was made together with — the same key as the settled decisions of that bundle carry
    /// (<see cref="RecheckRecord.BundleKey"/>). With it <see cref="LedgerCell.MissRateUpperAhead"/> counts bundles: four photographs of one
    /// part, all sent up and confirmed, are one part caught. Null when the decision stands alone.
    /// </summary>
    public string? BundleKey { get; init; }
}

/// <summary>
/// Where the sampled judgments of sent-up decisions are kept and read back — the counterpart of
/// <see cref="IRecheckStore"/>, kept apart so that nothing reading rechecks of settled decisions can pick one up.
/// Needed only where the tier above judges what a tier sent up by sample. Implemented by the consumer for its
/// operational store; HoneAI.Core has in-memory and JSONL reference implementations.
/// </summary>
public interface ISentUpRecheckStore
{
    /// <summary>
    /// Records <paramref name="record"/> unless a record for the same decision and tier exists;
    /// returns whether it was recorded. A retried or duplicated delivery does not count twice.
    /// </summary>
    ValueTask<bool> AppendAsync(SentUpRecheck record, CancellationToken cancellationToken = default);

    /// <summary>
    /// The records of <paramref name="tierId"/> in <paramref name="sliceKey"/> whose decision time
    /// falls in [<paramref name="from"/>, <paramref name="to"/>).
    /// </summary>
    IAsyncEnumerable<SentUpRecheck> ReadAsync(
        string tierId, string sliceKey, DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Where recheck results are kept and read back. Implemented by the consumer for its operational
/// store; HoneAI.Core has in-memory and JSONL reference implementations.
/// </summary>
public interface IRecheckStore
{
    /// <summary>
    /// Records <paramref name="record"/> unless a record for the same decision, tier and checker
    /// (<see cref="RecheckRecord.CheckedBy"/>) exists; returns whether it was recorded. A retried or duplicated delivery does not
    /// count twice. Keep the records of two checkers of one decision both: which one stands is the reader's question
    /// (<c>TrustLedger.OnePerDecision</c>), and a store that keeps the first loses the teacher's when a middle tier's came before it.
    /// </summary>
    ValueTask<bool> AppendAsync(RecheckRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// The records of <paramref name="tierId"/> in <paramref name="sliceKey"/> whose decision time
    /// falls in [<paramref name="from"/>, <paramref name="to"/>).
    /// </summary>
    IAsyncEnumerable<RecheckRecord> ReadAsync(
        string tierId, string sliceKey, DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One cell of the trust ledger: a tier in a slice over a window of decision time.
/// </summary>
public sealed record LedgerCell
{
    /// <summary>The tier whose rechecks the cell counts: the one that settled the decisions.</summary>
    public required string TierId { get; init; }
    /// <summary>The slice the cell is about.</summary>
    public required string SliceKey { get; init; }
    /// <summary>Start of the window of decision time.</summary>
    public required DateTimeOffset WindowStart { get; init; }
    /// <summary>End of the window of decision time.</summary>
    public required DateTimeOffset WindowEnd { get; init; }

    /// <summary>Rechecks in the window, failed ones included.</summary>
    public required int Rechecks { get; init; }

    /// <summary>Rechecks the tier above did not answer.</summary>
    public required int UpperFailures { get; init; }

    /// <summary>Share of rechecks the tier above did not answer (unweighted).</summary>
    public double UpperFailureRate => Rechecks == 0 ? 0 : (double)UpperFailures / Rechecks;

    /// <summary>
    /// Effective sample size of the answered rechecks — what the interval's width rests on, and a condition for a tier
    /// to gain ground. Kish's size under their 1/π weights; where records name a bundle
    /// (<see cref="RecheckRecord.BundleKey"/>), no more than Kish's size over the bundles' total weights, so forty
    /// rechecks of four sessions count as about four.
    /// </summary>
    public required double EffectiveSampleSize { get; init; }

    /// <summary>
    /// Agreement over the answered rechecks, each weighted by 1/π (Horvitz–Thompson ratio).
    /// Null when nothing was answered.
    /// </summary>
    public double? Agreement { get; init; }

    /// <summary>Lower end of the agreement interval, with every failed recheck counted as a disagreement.</summary>
    public double? AgreementLower { get; init; }

    /// <summary>Upper end of the agreement interval, with every failed recheck counted as an agreement.</summary>
    public double? AgreementUpper { get; init; }

    /// <summary>Must-catch decisions the tier settled, estimated from the rechecks (Σ 1/π over the misses seen).</summary>
    public required double MissesEstimated { get; init; }

    /// <summary>
    /// Must-catch decisions the tier sent up and the tier above confirmed — fully observed, not sampled. When the sent-up
    /// decisions were seen by sample (<see cref="SentUpRechecks"/> is not null) this is their estimate, Σ 1/π over the
    /// confirmed ones seen, rounded.
    /// </summary>
    public required int Caught { get; init; }

    /// <summary>
    /// The sent-up decisions drawn for a sample in the window, failed ones included, when the cell was computed from such a
    /// sample; null when <see cref="Caught"/> came in as a count. Then <see cref="MissRateUpper"/> and
    /// <see cref="MissRateLower"/> are bounds on the window's miss share from the two samples (see the ledger's remarks), not
    /// from a count.
    /// </summary>
    public int? SentUpRechecks { get; init; }

    /// <summary>
    /// Conditional miss rate: misses ÷ (misses + caught). Null with neither.
    /// <para>
    /// Not the share of all decisions that were missed must-catch ones. That per-decision rate is this one times the
    /// must-catch share of the decisions the tier handled — (misses + caught) ÷ handled — so the two differ by the
    /// prevalence: with must-catch decisions at 2 % of what a tier handles, a conditional rate of 25 % is a per-decision
    /// rate of 0.5 %. A gate a consumer states per decision is a different limit from this one.
    /// </para>
    /// </summary>
    public double? MissRate { get; init; }

    /// <summary>
    /// Upper bound on the conditional miss rate at the ledger's confidence, counting every failed
    /// recheck as a miss (the worst it could hide). Null when there is no caught decision and no
    /// miss to bound against.
    /// <para>
    /// It is <c>U ÷ (U + Caught)</c>, never under <see cref="MissRate"/>, where <c>U</c> is <see cref="MissesUpper"/>: the
    /// largest number of must-catch decisions the tier settled in this window that is still consistent, at the stated
    /// confidence, with seeing so few of them through the rechecks (an exact binomial bound at the window's smallest
    /// π; the misses seen plus the failed rechecks are what was seen). It bounds what happened in the window — a count
    /// that exists whether or not it was looked at — not the chance that the next decision is missed. So a window in
    /// which every settled decision was rechecked (π = 1) leaves nothing unobserved: <c>U</c> is the number of misses
    /// and failed rechecks seen, and it is 0 when there were none, however small <see cref="Caught"/> is. The bound
    /// only widens where decisions were not rechecked (π &lt; 1). For decisions not yet made, read
    /// <see cref="MissRateUpperAhead"/>.
    /// </para>
    /// </summary>
    public double? MissRateUpper { get; init; }

    /// <summary>
    /// Upper bound, at the ledger's confidence, on the chance that the tier misses the next must-catch decision — where
    /// <see cref="MissRateUpper"/> bounds the share missed in this window. It depends on how many must-catch decisions were seen:
    /// with none of them missed and everything rechecked it is 0.10 after 29 and 0.05 after 59, while the window's own bound is 0
    /// after one. Null when no must-catch decision was seen and no recheck failed.
    /// <para>
    /// An exact one-sided binomial bound on the misses among the must-catch decisions seen, every failed recheck of a settled one
    /// counted as a miss, corrected for settled decisions being seen at the smallest π of the window and sent-up ones at the
    /// largest. It takes the decisions as independent draws of the same kind of work: it does not cover a change in the
    /// work, and is too narrow where must-catch decisions come in bundles that are missed together — unless the records say so.
    /// </para>
    /// <para>
    /// Where the sent-up decisions come as records that name their bundles (<see cref="SentUpRecheck.BundleKey"/>), it also covers the chance
    /// that the next bundle holding a must-catch decision has one missed: a bundle with any miss seen is a missed bundle, one with only
    /// caught decisions is a caught one, and the larger of the two bounds is given. Everything rechecked and none missed, 0.10 then takes 29
    /// <i>bundles</i> (<see cref="MustCatchBundles"/>). Where settled decisions are rechecked at π below 1 a missed bundle may show only its
    /// caught decisions, so the bound on bundles is divided by π and is wide at a small one. A caught <i>count</i> names no bundles and leaves the bound on decisions alone.
    /// </para>
    /// </summary>
    public double? MissRateUpperAhead { get; init; }

    /// <summary>
    /// The bundles <see cref="MissRateUpperAhead"/> was counted over — those with a must-catch decision seen, or a failed recheck. Null when it
    /// was counted over decisions alone: no sent-up record names a bundle, or no bundle holds more than one decision.
    /// </summary>
    public int? MustCatchBundles { get; init; }

    /// <summary>
    /// Upper bound on the must-catch decisions the tier settled in the window, at the ledger's confidence — the count
    /// behind <see cref="MissRateUpper"/>, counting every failed recheck as a miss. Unlike the rate it does not
    /// depend on how many must-catch decisions were caught, so a slice where none was can still be judged against an
    /// absolute allowance. It comes from the settled rechecks alone, at the full error level, whether the sent-up
    /// decisions came in as a count or as a sample (<see cref="SentUpRechecks"/> — the rate's bounds are then made from
    /// both samples, not from this count). Null for a window with no settled recheck.
    /// </summary>
    public double? MissesUpper { get; init; }

    /// <summary>
    /// Lower bound on the conditional miss rate at the ledger's confidence — what a tier is demoted on
    /// (a miss rate shown to exceed the limit, not merely not shown to be under it). Failed rechecks
    /// count as no miss here, the opposite of <see cref="MissRateUpper"/>. Null under the same
    /// conditions as <see cref="MissRate"/>; 0 when no miss was seen.
    /// </summary>
    public double? MissRateLower { get; init; }

    /// <summary>
    /// Lower bound, at the ledger's confidence, on the chance that the tier misses the next must-catch decision — where
    /// <see cref="MissRateLower"/> bounds the share missed in this window. Everything rechecked, one missed and four caught, the share
    /// missed is 0.20 whatever the confidence, and this says 0.01. Null under the same conditions as <see cref="MissRate"/>; 0 when no miss was seen.
    /// <para>
    /// An exact one-sided binomial bound on the misses among the must-catch decisions seen, a failed recheck counted as no miss, corrected for
    /// settled decisions being seen at the largest π of the window and sent-up ones at the smallest. Where records name a bundle
    /// (<see cref="RecheckRecord.BundleKey"/>) the bundles are counted too, each by the share of its must-catch decisions that was missed, and the
    /// smaller of the two bounds is given: four photographs of one part, all missed, are one miss. Like
    /// <see cref="MissRateUpperAhead"/> it does not cover a change in the work within the window: misses that began late in it are
    /// weighed against the catches from before.
    /// </para>
    /// </summary>
    public double? MissRateLowerAhead { get; init; }

    /// <summary>The confidence the interval and the bound are stated at.</summary>
    public required double Confidence { get; init; }

    /// <summary>
    /// Whether the settling tier's confidence ranks its mistakes: the 1/π-weighted probability that
    /// a disagreed recheck carried lower confidence than an agreed one (ties count half). 0.5 is no
    /// better than chance; it is what a tier must beat before abstaining on its least confident
    /// answers means anything. Null without both an agreed and a disagreed recheck that carry a
    /// confidence.
    /// </summary>
    public double? ConfidenceRankAuc { get; init; }
}
