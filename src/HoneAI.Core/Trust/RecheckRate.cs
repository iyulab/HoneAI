using System;
using System.Collections.Generic;
using System.Linq;

namespace HoneAI.Trust;

/// <summary>
/// What a consumer promises about one tier, and how fast a breach must show. Only people set these:
/// the controller derives recheck probabilities from them and never moves them.
/// </summary>
public sealed record TrustTargets
{
    /// <summary>The agreement with the tier above the tier is held to (p0).</summary>
    public required double Agreement { get; init; }

    /// <summary>
    /// How far across its bars a tier must be for the window to see it (δ): a tier δ above the release bar p0 + ε is
    /// released, and one δ under the tightening bar p0 − ε is tightened, each with probability <see cref="Power"/>.
    /// </summary>
    public required double DetectableDrop { get; init; }

    /// <summary>
    /// The largest conditional must-catch miss rate tolerated (m) — of the must-catch decisions, the
    /// share the tier settled instead of sending up. Misses are not prevented in real time; they are
    /// found within <see cref="Deadline"/>, and up to this rate is accepted in the meantime.
    /// <para>
    /// Not the share of all decisions that were missed must-catch ones. That per-decision rate is this one times the
    /// must-catch share of the decisions the tier handled — (misses + caught) ÷ handled — so the two differ by the
    /// prevalence: with must-catch decisions at 2 % of what a tier handles, a conditional rate of 25 % is a per-decision
    /// rate of 0.5 %. A gate a consumer states per decision is a different limit from this one.
    /// </para>
    /// </summary>
    public required double MissLimit { get; init; }

    /// <summary>
    /// The must-catch decisions a window may hide in a slice, however few were caught (L; 0 = none beyond the miss rate).
    /// The miss rate is a share of the must-catch decisions the slice has, so a slice where the tier above caught none
    /// has rate 1 for any miss at all and can never be released on it. This is the person's statement of how many hidden
    /// must-catch decisions per window the consumer accepts there: a window whose hidden count is shown to be at most L
    /// meets the miss condition, and the recheck rate is sized to show it. Where the tier above does catch some, the
    /// larger of this and the rate's allowance m·C/(1 − m) applies.
    /// <para>
    /// Only hidden decisions: a window in which the rechecks saw a must-catch miss is not released on this allowance, only
    /// on the rate — the tightening would put the slice straight back. And it is a count the consumer accepts wherever a
    /// must-catch value is defined: a slice released on L before its must-catch values were set allows L hidden misses the
    /// moment they are.
    /// </para>
    /// <para>
    /// How large: with no miss seen, rechecks drawn at a rate π show a hidden count of at most ln(1/α)/π, about 3/π at the default
    /// <see cref="Alpha"/>. A limit under that is never met — at an active rate of 0.3 it has to be 10 or more.
    /// </para>
    /// </summary>
    public double HiddenMustCatchLimit { get; init; }

    /// <summary>
    /// The person's statement that this work has, by definition, no answer that must be caught — picking one of hundreds of codes, where a
    /// wrong one is a disagreement like any other. The miss condition is then left out of the release and of the recheck rate; the agreement,
    /// the teacher's qualification, the tier above answering and the rechecks themselves stay.
    /// <para>
    /// Never inferred: an empty list of must-catch values may be one nobody filled in, and a window with none caught may have hidden some.
    /// It covers every slice closed under these targets and cannot be stated for one of them: a slice's own policy
    /// (<see cref="WindowSlice.Lifecycle"/>) that differs from the close's on this is refused. For work that has must-catch values and a slice that rarely sees one, set
    /// <see cref="HiddenMustCatchLimit"/> instead; the two together are refused.
    /// </para>
    /// <para>
    /// The library cannot tell a wrong statement until a must-catch decision turns up (one caught, or a miss seen in a recheck). From then on the
    /// statement does not hold: nothing is released on it, and a tier that was goes back to shadow, since its standing never
    /// had the miss condition to meet.
    /// </para>
    /// </summary>
    public bool NothingMustBeCaught { get; init; }

    /// <summary>How long a breach may go unseen (D) — the window a release is judged on.</summary>
    public required TimeSpan Deadline { get; init; }

    /// <summary>Significance of the bounds (α).</summary>
    public double Alpha { get; init; } = 0.05;

    /// <summary>Probability of seeing a tier <see cref="DetectableDrop"/> across a bar when there is one (1 − β).</summary>
    public double Power { get; init; } = 0.8;

    /// <summary>The smallest recheck probability any settled decision is drawn at. Above zero, always.</summary>
    public double RateFloor { get; init; } = 0.01;

    /// <summary>The largest recheck probability — at it, the tier saves nothing.</summary>
    public double RateCeiling { get; init; } = 1.0;
}

/// <summary>What a slice is expected to see in one window of <see cref="TrustTargets.Deadline"/>.</summary>
/// <param name="Decisions">Decisions the tier settles in the slice.</param>
/// <param name="Caught">Must-catch decisions the tier sends up and the tier above confirms (C_D).</param>
public sealed record SliceTraffic(double Decisions, double Caught);

/// <summary>Which term of <see cref="RecheckRate.Solve"/> set a recheck probability.</summary>
public static class RateTerm
{
    /// <summary>The must-catch bound: enough misses must be drawn to bound the miss rate by m.</summary>
    public const string Miss = "miss";

    /// <summary>The agreement tests: enough rechecks for release and tightening to see a tier δ across their bars.</summary>
    public const string Agreement = "agreement";

    /// <summary>Neither term needed more than the floor.</summary>
    public const string Floor = "floor";

    /// <summary>The budget could not fund the rate either term needed (<see cref="RecheckBudget"/>).</summary>
    public const string Budget = "budget";
}

/// <summary>A recheck probability and why it is what it is.</summary>
/// <param name="Rate">The probability, within [floor, ceiling].</param>
/// <param name="SetBy">The term that set it (<see cref="RateTerm"/>).</param>
/// <param name="MissTerm">π the miss bound needs, before clipping; infinite when no must-catch decision is expected.</param>
/// <param name="AgreementTerm">π the agreement test needs, before clipping; infinite when no decision is expected.</param>
/// <param name="Capped">
/// The term needed more than the ceiling. A capped slice cannot show its promise within the deadline
/// and stays with the tier above — by design for small slices where risk is rare.
/// </param>
public sealed record RecheckRateChoice(double Rate, string SetBy, double MissTerm, double AgreementTerm, bool Capped);

/// <summary>
/// Derives the recheck probability a stable tier needs in a slice from what the consumer promised.
/// </summary>
/// <remarks>
/// <para>
/// <b>Misses.</b> A miss is seen only when its decision is drawn, so with M misses in a window and
/// none drawn, M ≤ ln(1/α)/π at confidence 1 − α. Bounding the conditional rate M / (M + C) by m
/// then needs π_miss = ln(1/α) · (1 − m) / (m · C), C being the must-catch decisions caught in the
/// window. The rarer risk is in a slice, the larger π — at the ceiling, the slice stays up.
/// </para>
/// <para>
/// <b>Agreement.</b> The rechecks a window needs are those the lifecycle's own tests need, not a test of
/// the promise alone. Release asks the agreement's lower bound (Wilson, two-sided at α) to clear the bar
/// b = p0 + ε, so it must clear it with probability 1 − β for a tier δ above the bar:
/// n_release = (z_c·√(b(1 − b)) + z_β·√(p₁(1 − p₁)))² / (p₁ − b)², p₁ = b + δ (z_c = z_{1−α/2}), with the
/// continuity correction a count needs (n′ = n/4 · (1 + √(1 + 2/(n·|p₁ − b|)))²). Tightening asks
/// the upper bound to fall under b′ = p0 − ε, so it must do so for a tier δ below that bar: the same
/// formula with b′ and p₂ = b′ − δ. The window needs the larger of the two, and π_agreement = n / decisions.
/// A bar too close to 1 for p₁ to lie under it cannot be cleared — the term is infinite and the slice
/// stays up. Tightening is judged on a running cell at the confidence the caller computes it at — stricter
/// than release's, to pay for the repeated looks (see <see cref="TrustLifecycle"/>) — so it fires early on a
/// clear drop, while release is judged exactly at the boundary.
/// </para>
/// <para>π = clip(max(π_miss, π_agreement), floor, ceiling).</para>
/// </remarks>
public static class RecheckRate
{
    /// <summary>The recheck probability <paramref name="traffic"/> needs under <paramref name="policy"/>.</summary>
    public static RecheckRateChoice Solve(LifecyclePolicy policy, SliceTraffic traffic)
    {
        Validate(policy);
        var targets = policy.Targets;
        ArgumentNullException.ThrowIfNull(traffic);
        if (traffic.Decisions < 0 || traffic.Caught < 0)
            throw new ArgumentOutOfRangeException(nameof(traffic), traffic, "Expected counts cannot be negative.");

        // Zero misses seen among rechecks at π bound the hidden count by ln(1/α)/π; the allowance it must fit under is the
        // rate's m·C/(1 − m) or the person's absolute limit, whichever is larger.
        var allowance = Math.Max(targets.MissLimit * traffic.Caught / (1 - targets.MissLimit), targets.HiddenMustCatchLimit);
        // Work declared to have nothing to catch has no miss to bound — unless some is expected after all, which contradicts it.
        var miss = targets.NothingMustBeCaught && traffic.Caught <= 0 ? 0 : allowance > 0 ? Math.Log(1 / targets.Alpha) / allowance : double.PositiveInfinity;
        var agreement = traffic.Decisions > 0
            ? RechecksForAgreement(policy) / traffic.Decisions
            : double.PositiveInfinity;

        var needed = Math.Max(miss, agreement);
        var setBy = needed <= targets.RateFloor ? RateTerm.Floor : miss >= agreement ? RateTerm.Miss : RateTerm.Agreement;
        var rate = Math.Clamp(needed, targets.RateFloor, targets.RateCeiling);
        return new RecheckRateChoice(rate, setBy, miss, agreement, needed > targets.RateCeiling);
    }

    /// <summary>
    /// Rechecks a window needs for its release and tightening tests to see a tier
    /// <see cref="TrustTargets.DetectableDrop"/> across their bars with probability <see cref="TrustTargets.Power"/>:
    /// the larger of <see cref="RechecksToRelease"/> and <see cref="RechecksToTighten"/>.
    /// </summary>
    public static double RechecksForAgreement(LifecyclePolicy policy)
    {
        Validate(policy);
        return Math.Max(RechecksToRelease(policy), RechecksToTighten(policy));
    }

    /// <summary>
    /// Rechecks that let a tier whose true agreement is δ above the release bar p0 + ε clear it with probability
    /// <see cref="TrustTargets.Power"/>. Infinite when p0 + ε + δ reaches 1 — no sample size clears a bar above certainty.
    /// </summary>
    public static double RechecksToRelease(LifecyclePolicy policy)
    {
        Validate(policy);
        var bar = policy.Targets.Agreement + policy.Margin;
        var truth = bar + policy.Targets.DetectableDrop;
        return truth >= 1 ? double.PositiveInfinity : SampleSize(policy.Targets, bar, truth);
    }

    /// <summary>
    /// Rechecks that let a tier whose true agreement is δ below the tightening bar p0 − ε fall under it with probability
    /// <see cref="TrustTargets.Power"/>. Zero when the bar is not above 0 — nothing could fall under it.
    /// </summary>
    public static double RechecksToTighten(LifecyclePolicy policy)
    {
        Validate(policy);
        var bar = policy.Targets.Agreement - policy.Margin;
        if (bar <= 0) return 0;
        return SampleSize(policy.Targets, bar, Math.Max(0, bar - policy.Targets.DetectableDrop));
    }

    private static double SampleSize(TrustTargets targets, double bar, double truth)
    {
        var zBound = TrustLedger.NormalQuantile(1 - targets.Alpha / 2);
        var zPower = TrustLedger.NormalQuantile(targets.Power);
        var gap = Math.Abs(truth - bar);
        var spread = zBound * Math.Sqrt(bar * (1 - bar)) + zPower * Math.Sqrt(truth * (1 - truth));
        var normal = spread * spread / (gap * gap);
        // Fleiss' continuity correction: the bound moves in steps of 1/n, so the normal sample size reaches the asked
        // power only about three windows in four (measured against the exact binomial: 0.77 and 0.79 for 0.8 asked).
        var corrected = normal / 4 * Math.Pow(1 + Math.Sqrt(1 + 2 / (normal * gap)), 2);
        return corrected;
    }

    internal static void Validate(LifecyclePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        Validate(policy.Targets);
        if (!(policy.Margin >= 0 && policy.Margin < 1))
            throw new ArgumentOutOfRangeException(nameof(policy), policy.Margin, "The margin ε lies in [0, 1).");
    }

    internal static void Validate(TrustTargets targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        static void Open(double value, string name)
        {
            if (!(value > 0 && value < 1))
                throw new ArgumentOutOfRangeException(name, value, $"{name} lies strictly between 0 and 1.");
        }
        Open(targets.Agreement, nameof(TrustTargets.Agreement));
        Open(targets.DetectableDrop, nameof(TrustTargets.DetectableDrop));
        Open(targets.MissLimit, nameof(TrustTargets.MissLimit));
        Open(targets.Alpha, nameof(TrustTargets.Alpha));
        Open(targets.Power, nameof(TrustTargets.Power));
        if (!(targets.HiddenMustCatchLimit >= 0 && double.IsFinite(targets.HiddenMustCatchLimit)))
            throw new ArgumentOutOfRangeException(nameof(targets), targets.HiddenMustCatchLimit, "The hidden must-catch limit is a finite count of zero or more.");
        if (targets.NothingMustBeCaught && targets.HiddenMustCatchLimit > 0)
            throw new ArgumentException(
                $"{nameof(TrustTargets.NothingMustBeCaught)} says there is no must-catch value, and {nameof(TrustTargets.HiddenMustCatchLimit)} " +
                $"({targets.HiddenMustCatchLimit}) accepts hidden ones; set one of them.", nameof(targets));
        if (targets.Deadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(targets), targets.Deadline, "The deadline must be positive.");
        if (!(targets.RateFloor > 0 && targets.RateFloor <= targets.RateCeiling && targets.RateCeiling <= 1))
            throw new ArgumentOutOfRangeException(nameof(targets), targets.RateFloor,
                "Recheck probabilities need 0 < floor ≤ ceiling ≤ 1: a settled decision is never beyond recheck.");
    }
}

/// <summary>One slice asking for rechecks out of a pool.</summary>
/// <param name="SliceKey">The slice.</param>
/// <param name="Decisions">Decisions the tier is expected to settle in the slice per window.</param>
/// <param name="Need">The rate the slice needs (<see cref="RecheckRate.Solve"/>).</param>
/// <param name="MissExposure">
/// Upper bound on the must-catch decisions the slice may be missing per window — its miss-rate upper
/// bound times its must-catch volume. <c>null</c> for a slice not yet measured, which ranks first:
/// the bound of what is unknown is large, so a new slice is funded before a known one.
/// </param>
public sealed record BudgetRequest(string SliceKey, double Decisions, RecheckRateChoice Need, double? MissExposure)
{
    /// <summary>The floor this slice keeps, where its policy sets another than the pool's; null keeps the pool's.</summary>
    public double? RateFloor { get; init; }
}

/// <summary>
/// Rechecks a pool already owes: drawn in earlier windows and not judged yet. An allocation that leaves them out hands the whole
/// capacity to new draws, so what is drawn equals what is judged and the backlog never shrinks.
/// </summary>
/// <param name="Owed">How many wait.</param>
/// <param name="Windows">Over how many windows to work them off — 1 clears them in the next window, if the pool holds that many.</param>
public sealed record RecheckBacklog(double Owed, double Windows)
{
    internal double PerWindow
    {
        get
        {
            if (!(Owed >= 0 && double.IsFinite(Owed)))
                throw new ArgumentOutOfRangeException(nameof(Owed), Owed, "The rechecks owed are a finite count of zero or more.");
            if (!(Windows > 0 && double.IsFinite(Windows)))
                throw new ArgumentOutOfRangeException(nameof(Windows), Windows, "The backlog is worked off over more than zero windows.");
            return Owed / Windows;
        }
    }
}

/// <summary>A slice's share of the pool.</summary>
/// <param name="SliceKey">The slice.</param>
/// <param name="Rate">The probability its settled decisions are drawn at.</param>
/// <param name="Rechecks">Expected rechecks per window: rate × decisions.</param>
/// <param name="Funded">It got the rate it needs; a slice that did not cannot meet its release conditions and stays where it is.</param>
/// <param name="SetBy">The term that set the rate, or <see cref="RateTerm.Budget"/> when the pool ran short.</param>
public sealed record BudgetGrant(string SliceKey, double Rate, double Rechecks, bool Funded, string SetBy);

/// <summary>How one pool's rechecks were shared, whether the floors alone overran it, and where its backlog goes.</summary>
/// <param name="Grants">Each slice's share.</param>
/// <param name="Spent">New rechecks drawn per window.</param>
/// <param name="Budget">Rechecks the tier above can judge per window — all of it, what is set aside for a backlog included.</param>
public sealed record BudgetAllocation(IReadOnlyList<BudgetGrant> Grants, double Spent, double Budget)
{
    /// <summary>
    /// More is drawn than the pool holds: the floors every slice keeps cost more than that, and they were kept. From one window to the next
    /// the rechecks waiting then grow. False while a backlog shrinks, however large it is.
    /// </summary>
    public bool OverBudget => Spent > Budget + 1e-9;

    /// <summary>The rechecks already owed (<see cref="RecheckBacklog.Owed"/>); 0 when no backlog was given.</summary>
    public double Owed { get; init; }

    /// <summary>
    /// How many rechecks per window were set aside for the backlog before anything new was funded. The floors are kept beside it, so
    /// where they do not fit in the rest, less than this is worked off (<see cref="BacklogChange"/>).
    /// </summary>
    public double Reserved { get; init; }

    /// <summary>
    /// How the backlog moves in the next window if the traffic comes as expected: what is drawn less what can be judged. Negative while it
    /// shrinks, and never by more than is owed.
    /// </summary>
    public double BacklogChange => Math.Max(-Owed, Spent - Budget);

    /// <summary>
    /// Windows until nothing is owed at this window's rates: 0 when nothing is, null when the backlog does not shrink.
    /// </summary>
    public double? WindowsToClear => Owed <= 0 ? 0 : Budget - Spent > 1e-9 ? Owed / (Budget - Spent) : null;
}

/// <summary>
/// Shares one pool of tier-above capacity (a tenant's share of throughput, a day's cost, a person's
/// weekly hours — in rechecks per window) among the slices that ask for it.
/// </summary>
/// <remarks>
/// Every slice keeps its floor first, whatever the pool holds — a settled decision is never beyond
/// recheck, and that is the minimum exploration that keeps an unmeasured slice from staying
/// unmeasured. The rest goes to the slices whose possible misses are largest, a new slice first; a
/// slice is funded in full before the next is considered, and the last one funded may get part of
/// its need. A shortfall leaves slices unfunded, which keeps them with the tier above: the pool
/// leans toward quality, never toward settling unverified. Planting budget is a separate pool.
/// <para>
/// Rechecks drawn earlier and still waiting are given as a <see cref="RecheckBacklog"/>: its share per window comes out of the pool before
/// anything above the floors is funded, and the allocation says whether the backlog shrinks and when it is gone
/// (<see cref="BudgetAllocation.BacklogChange"/>). Do not take it out of the budget as well.
/// </para>
/// </remarks>
public static class RecheckBudget
{
    /// <summary>Shares <paramref name="budget"/> rechecks per window among <paramref name="requests"/>.</summary>
    /// <param name="budget">Rechecks the tier above can judge per window.</param>
    /// <param name="requests">The slices asking.</param>
    /// <param name="rateFloor">The floor every slice keeps, unless it states its own (<see cref="BudgetRequest.RateFloor"/>).</param>
    /// <param name="backlog">Rechecks already owed; null when none are, or when the budget is net of them.</param>
    public static BudgetAllocation Allocate(double budget, IReadOnlyList<BudgetRequest> requests, double rateFloor, RecheckBacklog? backlog = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (budget < 0 || double.IsNaN(budget))
            throw new ArgumentOutOfRangeException(nameof(budget), budget, "The budget cannot be negative.");
        if (!(rateFloor > 0 && rateFloor <= 1))
            throw new ArgumentOutOfRangeException(nameof(rateFloor), rateFloor, "The floor lies in (0, 1].");
        if (requests.FirstOrDefault(r => r.RateFloor is { } own && !(own > 0 && own <= 1)) is { } floorless)
            throw new ArgumentOutOfRangeException(nameof(requests), floorless.RateFloor, $"The floor of slice '{floorless.SliceKey}' lies in (0, 1].");
        if (requests.GroupBy(r => r.SliceKey, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            throw new ArgumentException($"Slice '{repeated.Key}' asks twice.", nameof(requests));
        var reserved = Math.Min(budget, backlog?.PerWindow ?? 0);

        var rates = requests.ToDictionary(r => r.SliceKey, r => Math.Min(r.RateFloor ?? rateFloor, r.Need.Rate), StringComparer.Ordinal);
        var spent = requests.Sum(r => rates[r.SliceKey] * r.Decisions);

        var left = budget - reserved - spent;
        foreach (var r in requests.OrderByDescending(r => r.MissExposure ?? double.PositiveInfinity).ThenBy(r => r.SliceKey, StringComparer.Ordinal))
        {
            if (left <= 0)
                break;
            if (r.Decisions <= 0)
                continue;
            var extra = (r.Need.Rate - rates[r.SliceKey]) * r.Decisions;
            if (extra <= 0)
                continue;
            var granted = Math.Min(extra, left);
            rates[r.SliceKey] += granted / r.Decisions;
            left -= granted;
            spent += granted;
        }

        var grants = requests.Select(r =>
        {
            var rate = rates[r.SliceKey];
            var funded = rate >= r.Need.Rate - 1e-12;
            return new BudgetGrant(r.SliceKey, rate, rate * r.Decisions, funded, funded ? r.Need.SetBy : RateTerm.Budget);
        }).ToList();
        return new BudgetAllocation(grants, spent, budget) { Owed = backlog?.Owed ?? 0, Reserved = reserved };
    }
}
