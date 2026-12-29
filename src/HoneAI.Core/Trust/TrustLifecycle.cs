using System;

namespace HoneAI.Trust;

/// <summary>
/// The rules a tier's standing in a slice moves by. People set every number here; the lifecycle
/// only applies them.
/// </summary>
public sealed record LifecyclePolicy
{
    /// <summary>The promise — agreement p0 and the must-catch miss limit m are read from it.</summary>
    public required TrustTargets Targets { get; init; }

    /// <summary>
    /// The margin ε: release needs the agreement's lower bound at p0 + ε, demotion its upper bound
    /// under p0 − ε. The gap between them keeps a slice on the boundary from flapping.
    /// </summary>
    public required double Margin { get; init; }

    /// <summary>Effective sample size a window must reach before it can release anything.</summary>
    /// <remarks>
    /// A floor, not the size at which a release becomes likely. The release test asks for the agreement's lower bound at the target
    /// plus the margin, and how large a window that takes depends on how far above it the tier really is: an agreement near 0.95 has
    /// a lower bound above 0.90 only from a size of about 150. Where rechecks carry a <see cref="RecheckRecord.BundleKey"/> the size
    /// is counted in bundles, so a window closed on a number of rechecks rarely reaches it — close on the size
    /// (<see cref="TrustLedger.RecentWindowStartOfSize"/>).
    /// </remarks>
    public required double MinimumEffectiveSample { get; init; }

    /// <summary>Share of rechecks the tier above may fail to answer in a window that releases.</summary>
    public double MaximumUpperFailureRate { get; init; } = 0.1;

    /// <summary>Time a tier stays in a state before it can be released from it (T).</summary>
    public required TimeSpan MinimumDwell { get; init; }

    /// <summary>Consecutive releasing windows an active tier needs to become stable (K).</summary>
    public int StableWindows { get; init; } = 3;

    /// <summary>
    /// Whether a release also needs the miss limit shown for decisions not yet made (<see cref="LedgerCell.MissRateUpperAhead"/>),
    /// not only kept in the window (<see cref="LedgerCell.MissRateUpper"/>). Off unless set.
    /// </summary>
    /// <remarks>
    /// In shadow every decision is rechecked, so the window's bound is the share seen: a tier whose true miss rate is a little over
    /// the limit keeps within it in many windows and is released. With this on it has to show the limit as it shows the agreement, and
    /// the price is evidence: with no miss seen, 29 must-catch decisions in a window for a limit of 0.10, 59 for 0.05, 149 for
    /// 0.02 — that many bundles, where the sent-up decisions are records that name theirs (<see cref="SentUpRecheck.BundleKey"/>). Where a window holds fewer nothing is released; gather more in one (<c>WindowSlice.WindowCloses</c>). It
    /// applies where a release is judged on the miss rate, so not to one within <see cref="TrustTargets.HiddenMustCatchLimit"/> or to
    /// work declared <see cref="TrustTargets.NothingMustBeCaught"/>. Tightening is unchanged (<see cref="TightenOnMissRateAhead"/>).
    /// </remarks>
    public bool ReleaseOnMissRateAhead { get; init; }

    /// <summary>
    /// Whether a tier is put back to shadow on its miss rate only when a rate over the limit is shown for decisions not yet made
    /// (<see cref="LedgerCell.MissRateLowerAhead"/>), not when the window alone went over it (<see cref="LedgerCell.MissRateLower"/>). Off unless set.
    /// </summary>
    /// <remarks>
    /// Where every settled decision is rechecked, or a miss was seen at a recheck probability of 1, the window's bound is the share seen: early in a window,
    /// or in a short one, a single miss among a few catches is over the limit, and a tier that keeps its limit is put back again and again. With this on, one
    /// miss among few catches is not enough, and the price is time: a tier that did get worse goes on missing until it shows. With a limit
    /// of 0.10 and no catch, two misses show it; beside four catches, three. A stable tier still falls back to active on the first miss seen, an active one's run toward stable
    /// still starts over, and low agreement still puts a tier back. It applies to the looks between closes and to the close alike.
    /// </remarks>
    public bool TightenOnMissRateAhead { get; init; }

    /// <summary>
    /// Whether a release may take effect without a person. Off until the consumer's shadow
    /// measurement has shown the controller's numbers; until then every release waits for approval.
    /// Tightening never waits.
    /// </summary>
    public bool AutoRelease { get; init; }
}

/// <summary>Where a tier stands in a slice, and since when.</summary>
/// <param name="State">The state.</param>
/// <param name="Since">When it entered the state.</param>
/// <param name="TierVersion">The tier's version the standing was earned with; a new version starts over.</param>
/// <param name="PassingWindows">Consecutive releasing windows while active.</param>
public sealed record SliceStanding(TrustState State, DateTimeOffset Since, string TierVersion, int PassingWindows = 0)
{
    /// <summary>A new slice, or a tier's new version: shadow from <paramref name="now"/>.</summary>
    public static SliceStanding New(string tierVersion, DateTimeOffset now) => new(TrustState.Shadow, now, tierVersion);

    /// <summary>
    /// The standing of a slice cut from <paramref name="parent"/> by a refined slice key — one whose
    /// slices each lie inside one old slice. The child inherits the parent's standing and dwell but is
    /// rechecked at the active rate until it shows itself once: a stable parent's child is active one
    /// window short of stable, an active parent's child keeps its run. A key change that is not a
    /// refinement starts every slice in shadow (<see cref="New"/>), and is a person's decision.
    /// </summary>
    public static SliceStanding Refined(SliceStanding parent, LifecyclePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(policy);
        return parent.State switch
        {
            TrustState.Stable => parent with { State = TrustState.Active, PassingWindows = Math.Max(0, policy.StableWindows - 1) },
            _ => parent,
        };
    }
}

/// <summary>
/// One judgement of a standing: where it goes and why. <see cref="AwaitsApproval"/> marks a release
/// that may not take effect until a person approves it — <see cref="Standing"/> is then the standing
/// it would become.
/// </summary>
public sealed record StandingChange(TrustState From, TrustState To, string Reason, bool AwaitsApproval, SliceStanding Standing)
{
    /// <summary>The state moved.</summary>
    public bool Moved => From != To;
}

/// <summary>Live signals that the world a tier was measured in has moved.</summary>
/// <param name="TierVersion">The tier's current version.</param>
/// <param name="Drifted">Its inputs or answers have moved (a PSI, a CUSUM, a falling recent window). Moves a stable tier to active; an active one stays, as it is rechecked already.</param>
/// <param name="VersionProvenNoWorse">
/// A new version was shown no worse than the one it replaces, on the same weighted evaluation set
/// (for an ML tier, MLoop's paired comparison <c>evaluate --against</c>). It then starts active
/// instead of in shadow — never stable, and never above where the old version stood.
/// </param>
/// <param name="TeacherDisqualified">
/// The tier above is shown unqualified to teach it (<c>TeacherLedger.Disqualifies</c>). A stable tier was released on rechecks
/// the teacher no longer shows it can make, so it falls back to active, where it is rechecked at the active rate; an active
/// tier's run toward stable starts over.
/// </param>
/// <param name="TeacherVersionChanged">
/// The tier above is a new version (<c>TeacherVersions.Changed</c>). The tier's standing was earned on rechecks by the old one,
/// and nothing yet says the new one would have judged the same: a stable tier falls back to active, where it is rechecked at the
/// active rate, and an active tier's run toward stable starts over. Not a judgment against the new teacher — only that the evidence
/// is no longer taken from the teacher that is there.
/// </param>
public sealed record LiveSignals(
    string TierVersion, bool Drifted = false, bool VersionProvenNoWorse = false, bool TeacherDisqualified = false, bool TeacherVersionChanged = false);

/// <summary>
/// The lifecycle of a tier in a slice — shadow, active, stable — judged on the trust ledger.
/// </summary>
/// <remarks>
/// <para>
/// Release and tightening are judged by different rules, which is what keeps them from flapping and
/// keeps the statistics honest. <b>Release</b> (<see cref="Release"/>) happens only at a window's end,
/// on a fixed-sample test over that closed window: enough effective sample, the agreement's lower
/// bound at p0 + ε, the miss rate's upper bound within m (the window's own, and with
/// <see cref="LifecyclePolicy.ReleaseOnMissRateAhead"/> the one for decisions to come; unless the work is declared to have nothing
/// that must be caught, <see cref="TrustTargets.NothingMustBeCaught"/>), a qualified teacher, the tier above
/// answering, and the minimum dwell passed. Shadow → active takes one such window; active → stable
/// takes <see cref="LifecyclePolicy.StableWindows"/> in a row.
/// </para>
/// <para>
/// <b>Tightening</b> (<see cref="Tighten"/>) may happen at any time, on a running cell. Looking at a
/// running cell again and again inflates a fixed-confidence bound's error, so the cell passed in
/// should be computed at a stricter confidence than release uses — a union bound over the looks
/// standing in for a confidence sequence. A new tier version → shadow, or active when it was shown
/// no worse than the old one (<see cref="LiveSignals.VersionProvenNoWorse"/>). A must-catch miss rate shown
/// above m (the window's own, or with <see cref="LifecyclePolicy.TightenOnMissRateAhead"/> the one for decisions to come), or agreement shown under p0 − ε → shadow. A single seen miss, agreement shown under p0,
/// or drifted inputs → stable falls back to active, where it is rechecked at the active rate.
/// </para>
/// </remarks>
public static class TrustLifecycle
{
    /// <summary>Judges a closed window for release. Tightening is judged first: a window that tightens does not release.</summary>
    /// <param name="standing">Where the tier stands.</param>
    /// <param name="window">The ledger cell over the closed window.</param>
    /// <param name="teacherQualified">The tier above is qualified to teach it (its must-catch recall bound clears the floor).</param>
    /// <param name="signals">The tier's live signals.</param>
    /// <param name="policy">The rules.</param>
    /// <param name="now">The window's end.</param>
    /// <param name="tightenCell">
    /// The cell the tightening is judged on, when it is not <paramref name="window"/>: a window that was also looked at between its closes
    /// is tightened at the confidence of all its looks (<see cref="TrustLedger.ConfidenceForLooks"/>), the close among them, while the
    /// release test keeps its fixed-sample cell. Null judges both on <paramref name="window"/>.
    /// </param>
    public static StandingChange Release(
        SliceStanding standing, LedgerCell window, bool teacherQualified, LiveSignals signals, LifecyclePolicy policy, DateTimeOffset now,
        LedgerCell? tightenCell = null)
    {
        var tightened = Tighten(standing, tightenCell ?? window, signals, policy, now);
        if (tightened.Moved || tightened.Standing != standing)
            return tightened;

        if (standing.State == TrustState.Stable)
            return Stay(standing, "stable; nothing to release");

        var blocked = ReleaseBlocker(standing, window, teacherQualified, policy, now);
        if (blocked is not null)
            return Stay(standing with { PassingWindows = 0 }, blocked);

        // What a person approving the release reads: which condition was not asked for, and on whose word.
        string Met(string reason) => policy.Targets.NothingMustBeCaught ? reason + "; no miss condition, as the work was declared to have nothing that must be caught" : reason;
        if (standing.State == TrustState.Shadow)
            return Releasing(standing, new SliceStanding(TrustState.Active, now, standing.TierVersion), Met("window met every release condition"), policy);

        var passing = standing.PassingWindows + 1;
        return passing >= policy.StableWindows
            ? Releasing(standing, new SliceStanding(TrustState.Stable, now, standing.TierVersion), Met($"{passing} windows in a row met every release condition"), policy)
            : Stay(standing with { PassingWindows = passing }, $"{passing} of {policy.StableWindows} windows toward stable");
    }

    /// <summary>Judges a running cell for tightening. Never waits for approval.</summary>
    public static StandingChange Tighten(SliceStanding standing, LedgerCell running, LiveSignals signals, LifecyclePolicy policy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(standing);
        ArgumentNullException.ThrowIfNull(running);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(policy);
        RecheckRate.Validate(policy.Targets);
        var p0 = policy.Targets.Agreement;
        var m = policy.Targets.MissLimit;

        if (!string.Equals(signals.TierVersion, standing.TierVersion, StringComparison.Ordinal))
        {
            var changed = $"tier version changed ({standing.TierVersion} → {signals.TierVersion})";
            return signals.VersionProvenNoWorse && standing.State != TrustState.Shadow
                ? Tightening(standing, new SliceStanding(TrustState.Active, now, signals.TierVersion), changed + "; shown no worse, so active")
                : Tightening(standing, SliceStanding.New(signals.TierVersion, now), changed);
        }
        if (standing.State == TrustState.Shadow)
            return Stay(standing, "shadow");
        if (ContradictsDeclaration(running, policy.Targets))
            return Tightening(standing, new SliceStanding(TrustState.Shadow, now, standing.TierVersion), Contradiction(running));

        if (signals.TeacherDisqualified || signals.TeacherVersionChanged)
        {
            var lost = signals.TeacherDisqualified
                ? "the tier above is shown unqualified to teach"
                : "the tier above is a new version; the evidence was taken from the one before it";
            if (standing.State == TrustState.Stable)
                return Tightening(standing, new SliceStanding(TrustState.Active, now, standing.TierVersion), lost);
            if (standing.PassingWindows > 0)
                return Stay(standing with { PassingWindows = 0 }, lost + "; the run toward stable starts over");
        }

        var missRateLower = policy.TightenOnMissRateAhead ? running.MissRateLowerAhead : running.MissRateLower;
        if (missRateLower > m)
            return Tightening(standing, new SliceStanding(TrustState.Shadow, now, standing.TierVersion),
                $"must-catch miss rate shown above {m:P1}{(policy.TightenOnMissRateAhead ? " for decisions to come" : "")} (lower bound {missRateLower:P1})");
        if (running.AgreementUpper < p0 - policy.Margin)
            return Tightening(standing, new SliceStanding(TrustState.Shadow, now, standing.TierVersion), $"agreement shown under {p0 - policy.Margin:P1} (upper bound {running.AgreementUpper:P1})");

        if (standing.State == TrustState.Stable)
        {
            if (running.MissesEstimated > 0)
                return Tightening(standing, new SliceStanding(TrustState.Active, now, standing.TierVersion), "a must-catch miss was seen");
            if (running.AgreementUpper < p0)
                return Tightening(standing, new SliceStanding(TrustState.Active, now, standing.TierVersion), $"agreement shown under {p0:P1} (upper bound {running.AgreementUpper:P1})");
            if (signals.Drifted)
                return Tightening(standing, new SliceStanding(TrustState.Active, now, standing.TierVersion), "inputs or answers drifted");
        }
        else if (running.MissesEstimated > 0 && standing.PassingWindows > 0)
        {
            // An active tier is already rechecked at the active rate; a seen miss restarts its run toward stable.
            return Stay(standing with { PassingWindows = 0 }, "a must-catch miss was seen; the run toward stable starts over");
        }
        return Stay(standing, "no tightening condition met");
    }

    /// <summary>What to do about a slice held on the miss rate because it has no must-catch decision to take a rate of.</summary>
    /// <remarks>The lifecycle does not know whether the policy has a must-catch value, so the first remedy named is the one that accepts no miss.</remarks>
    private const string NoneToCatch =
        $"; no must-catch decision was caught in the window: a longer window gathers some, {nameof(TrustTargets)}.{nameof(TrustTargets.HiddenMustCatchLimit)} " +
        $"releases without one by accepting that many unseen misses, and only work that has no such value by definition sets {nameof(TrustTargets.NothingMustBeCaught)}";

    /// <summary>A must-catch decision in the window of work declared to have none.</summary>
    private static bool ContradictsDeclaration(LedgerCell cell, TrustTargets targets)
        => targets.NothingMustBeCaught && (cell.Caught > 0 || cell.MissesEstimated > 0);

    private static string Contradiction(LedgerCell cell)
        => $"the work was declared to have nothing that must be caught ({nameof(TrustTargets.NothingMustBeCaught)}), and the window has a must-catch decision " +
           $"({cell.Caught} caught, {cell.MissesEstimated:F1} missed); set a miss limit for it";

    private static string? ReleaseBlocker(SliceStanding standing, LedgerCell window, bool teacherQualified, LifecyclePolicy policy, DateTimeOffset now)
    {
        if (ContradictsDeclaration(window, policy.Targets))
            return Contradiction(window);
        var p0 = policy.Targets.Agreement;
        if (now - standing.Since < policy.MinimumDwell)
            return $"{Days(now - standing.Since)} in this standing, and a release takes {Days(policy.MinimumDwell)}";
        if (window.EffectiveSampleSize < policy.MinimumEffectiveSample)
            return $"effective sample {window.EffectiveSampleSize:F0} is under {policy.MinimumEffectiveSample:F0}";
        if (!(window.AgreementLower >= p0 + policy.Margin))
            return $"agreement lower bound {window.AgreementLower:P1} is under {p0 + policy.Margin:P1}";
        // L allows must-catch decisions the rechecks did not see; a miss they did see is not hidden, so a window with one is
        // judged on the rate alone — the allowance does not release a slice the tightening would put back.
        var limit = policy.Targets.HiddenMustCatchLimit;
        var seenMiss = window.MissesEstimated > 0;
        var withinAllowance = limit > 0 && !seenMiss && window.MissesUpper is { } hidden && hidden <= limit;
        if (!withinAllowance && !policy.Targets.NothingMustBeCaught)
        {
            if (window.MissRateUpper is null)
                return "no caught must-catch decision to bound the miss rate against" + (limit <= 0
                    ? NoneToCatch
                    : window.MissesUpper is { } bound ? $", and the hidden must-catch count {bound:F1} is over {limit:F1}" : "");
            if (window.MissRateUpper > policy.Targets.MissLimit)
                return limit <= 0
                    ? $"miss rate upper bound {window.MissRateUpper:P1} is over {policy.Targets.MissLimit:P1}" + (window.Caught == 0 ? NoneToCatch : "")
                    : seenMiss
                        ? $"miss rate upper bound {window.MissRateUpper:P1} is over {policy.Targets.MissLimit:P1}, and a must-catch miss was seen — the hidden allowance ({limit:F1}) covers only misses the rechecks did not see"
                        : $"miss rate upper bound {window.MissRateUpper:P1} is over {policy.Targets.MissLimit:P1}, and the hidden must-catch count {window.MissesUpper:F1} is over {limit:F1}";
            if (policy.ReleaseOnMissRateAhead && !(window.MissRateUpperAhead <= policy.Targets.MissLimit))
                return $"the miss rate within {policy.Targets.MissLimit:P1} is not shown for decisions to come (upper bound {window.MissRateUpperAhead:P1}, " +
                       $"from {window.Caught} caught and {window.MissesEstimated:F1} missed{(window.MustCatchBundles is { } bundles ? $", in {bundles} bundles" : "")}); a longer window gathers more must-catch decisions";
        }
        if (!teacherQualified)
            return "the tier above is not qualified to teach" + (policy.Targets.NothingMustBeCaught
                ? "; its qualification is a must-catch recall, which work with nothing to catch cannot show — judge such a tier as taught by a qualified teacher, as WindowClose does"
                : "");
        if (window.UpperFailureRate > policy.MaximumUpperFailureRate)
            return $"the tier above failed {window.UpperFailureRate:P0} of rechecks (limit {policy.MaximumUpperFailureRate:P0})";
        return null;
    }

    private static string Days(TimeSpan time) => time.TotalDays == 1 ? "1 day" : $"{time.TotalDays.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} days";

    private static StandingChange Stay(SliceStanding standing, string reason) => new(standing.State, standing.State, reason, false, standing);

    private static StandingChange Tightening(SliceStanding from, SliceStanding to, string reason) => new(from.State, to.State, reason, false, to);

    private static StandingChange Releasing(SliceStanding from, SliceStanding to, string reason, LifecyclePolicy policy)
        => new(from.State, to.State, reason, !policy.AutoRelease, to);
}

/// <summary>When a promoted model is put back.</summary>
public static class RollbackRule
{
    /// <summary>
    /// Whether <paramref name="step"/>, judged from <paramref name="before"/>, demands putting production back to what
    /// the version replaced: it tightened the same version from settling (active or stable) to shadow — the ledger
    /// showed it missing must-catch values above the limit, or agreeing under the target's margin. A stable version
    /// falling back to active is rechecked more, not rolled back; a new version starting in shadow is not a demotion.
    /// </summary>
    /// <param name="before">The standing the step was judged from.</param>
    /// <param name="step">What <see cref="TrustLifecycle.Tighten"/> or <see cref="TrustLifecycle.Release"/> returned.</param>
    public static bool Demands(SliceStanding before, StandingChange step)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(step);
        return before.State != TrustState.Shadow
            && step.To == TrustState.Shadow
            && string.Equals(before.TierVersion, step.Standing.TierVersion, StringComparison.Ordinal);
    }
}

/// <summary>Reads MLoop's drift of a model as the staleness signal of the tier it serves.</summary>
public static class StalenessWatch
{
    /// <summary>
    /// Whether the model's inputs or answers moved at least to <paramref name="level"/> — in the slice
    /// value <paramref name="sliceValue"/> when MLoop reported one for it, else overall. A window MLoop
    /// could not measure is not drift: it is no evidence, and the ledger's own numbers still tighten.
    /// </summary>
    public static bool Drifted(MLoopDrift drift, MLoopDriftLevel level = MLoopDriftLevel.Significant, string? sliceValue = null)
    {
        ArgumentNullException.ThrowIfNull(drift);
        if (!drift.Measured)
            return false;
        var report = sliceValue is not null && drift.Slices?.TryGetValue(sliceValue, out var slice) == true ? slice : drift.Report!;
        return report.MovedAtLeast(level);
    }
}
