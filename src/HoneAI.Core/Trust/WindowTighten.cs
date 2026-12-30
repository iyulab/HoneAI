using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Learning;

namespace HoneAI.Trust;

/// <summary>Everything a look between two closes reads except the recorded evidence, the kept state and the snapshot in force.</summary>
public sealed record WindowTightenInput
{
    /// <summary>The version of the patched snapshot, when the look moves anything.</summary>
    public required string Version { get; init; }

    /// <summary>
    /// The look's time. The running window is [the last close (<see cref="WindowCloseState.ClosedAt"/>), <see cref="Now"/>), and for a slice whose window
    /// spans several closes, from where that one starts (<see cref="WindowClose.WindowStart"/>).
    /// </summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>
    /// How many times the running window is looked at between its closes — declared before the first look and the same at every look of the
    /// window. Each look, and the close, judges at <see cref="TrustLedger.ConfidenceForLooks"/>(Looks + 1, <see cref="Confidence"/>) —
    /// (Looks + 1) × <see cref="WindowSlice.WindowCloses"/> for a slice whose window spans several closes: the
    /// window's chance of a bound-based tightening (agreement shown low, miss rate shown high) of a tier that meets its bar stays within the
    /// family confidence for these looks, spaced evenly in rechecks. The rules that read no bound — a seen must-catch miss on a stable tier,
    /// drift, a teacher shown unqualified — act whenever they are seen, so looks bring them forward. A look past the declared number is
    /// refused; the promise is for the looks declared, not for calls by the clock.
    /// </summary>
    public required int Looks { get; init; }

    /// <summary>The tiers in slices to judge — the same description a close is given (<see cref="WindowSlice.Caught"/> counts the running window).</summary>
    public required IReadOnlyList<WindowSlice> Slices { get; init; }

    /// <summary>What the controller applies.</summary>
    public required ControllerPolicy Policy { get; init; }

    /// <summary>The floor a teacher must clear; a teacher shown under it less the margin is acted on.</summary>
    public required TeacherPolicy Teacher { get; init; }

    /// <summary>The family confidence the looks and the close share.</summary>
    public double Confidence { get; init; } = TrustLedger.DefaultConfidence;
}

/// <summary>What a look between closes did to one tier in one slice.</summary>
/// <param name="TierId">The tier.</param>
/// <param name="SliceKey">The slice.</param>
/// <param name="Before">The kept standing the look judged from.</param>
/// <param name="Step">What <see cref="TrustLifecycle.Tighten"/> returned — committed at once; tightening never waits.</param>
/// <param name="Rollback">
/// Production is put back now (<see cref="RollbackRule.Demands"/>, judged from the standing the window began with): acting on it is the
/// caller's, at the look rather than at the close. Demanded once a window, however many looks moved the slice.
/// </param>
public sealed record SliceTightening(string TierId, string SliceKey, SliceStanding Before, StandingChange Step, bool Rollback);

/// <summary>A look between closes.</summary>
/// <param name="Slices">Each tier in each slice judged.</param>
/// <param name="DisqualifiedTeachers">Teachers the running window shows unqualified; the tiers they teach were tightened for it.</param>
/// <param name="Snapshot">
/// The snapshot in force with the moved slices re-issued, under <see cref="WindowTightenInput.Version"/> — the same issue time and expiries,
/// every other entry as it was; null when nothing moved. Send it to the sites at once: the router judges by the snapshot it holds.
/// </param>
/// <param name="OverBudget">
/// Pools whose rechecks the re-issued slices take past their budget, by how many per window. The snapshot is returned anyway: an active tier
/// is rechecked at the active rate whatever its pool holds, as at a close.
/// </param>
/// <param name="State">The state to keep.</param>
public sealed record WindowTightenResult(
    IReadOnlyList<SliceTightening> Slices, IReadOnlyList<string> DisqualifiedTeachers, PolicySnapshot? Snapshot,
    IReadOnlyDictionary<string, double> OverBudget, WindowCloseState State)
{
    /// <summary>The slices the look moved down or restarted.</summary>
    public IEnumerable<SliceTightening> Changed => Slices.Where(s => s.Step.Standing != s.Before);
}

public static partial class WindowClose
{
    /// <summary>
    /// Looks at the running window between two closes and tightens where the evidence already shows it — the tightening a close would do,
    /// done sooner. Only <see cref="TrustLifecycle.Tighten"/> runs: no release is judged, no teacher qualification is written, no budget is
    /// shared. A demotion is committed in the state at once and kept for the next close's retrain signal (<see cref="WindowCloseState.Demotions"/>);
    /// a release a person was asked about for a slice that moved is withdrawn.
    /// </summary>
    /// <remarks>
    /// A slice the state keeps no standing for is not judged (it has not been closed, so it is in shadow). A slice whose tier version changed is
    /// left to the close; the router already treats the new version's answers as in shadow. A seen must-catch miss whose
    /// recheck probability is 1 is counted exactly, so its miss-rate lower bound is 1/(1 + caught) at any confidence: early in a window, with
    /// few decisions caught, one such miss demotes the slice to shadow — as the close would on the same evidence, only sooner, and so more often.
    /// <see cref="LifecyclePolicy.TightenOnMissRateAhead"/> asks for a rate over the limit to be shown for decisions to come instead.
    /// </remarks>
    /// <param name="input">What the look reads besides the evidence.</param>
    /// <param name="records">The evidence of the running window. <see cref="WindowRecords.PreviousRechecks"/> is not read.</param>
    /// <param name="state">The kept state.</param>
    /// <param name="inForce">
    /// The snapshot the sites route by — the last close's, or the last look's. Refused when an entry disagrees with the kept standing: the look
    /// copies the entries it does not move, so an older snapshot would hand back a state the slice has left.
    /// </param>
    public static WindowTightenResult Tighten(WindowTightenInput input, WindowRecords records, WindowCloseState state, PolicySnapshot inForce)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(inForce);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Version);
        if (input.Looks < 1)
            throw new ArgumentOutOfRangeException(nameof(input), input.Looks, "A window looked at between its closes is looked at once or more.");
        if (state.LooksTaken > 0 && state.DeclaredLooks != input.Looks)
            throw new ArgumentException(
                $"The running window was declared {state.DeclaredLooks} looks; this look declares {input.Looks}. The looks of a window are declared once.",
                nameof(input));
        if (state.LooksTaken >= input.Looks)
            throw new InvalidOperationException(
                $"The running window has had its {input.Looks} declared looks; the next judgement is its close.");
        var from = state.ClosedAt
            ?? throw new InvalidOperationException("The state records no close; a window is looked at between two closes, after the first.");
        if (input.Now <= from)
            throw new ArgumentOutOfRangeException(nameof(input), input.Now, "A look comes after the last close.");
        if (inForce.Entries.FirstOrDefault(e => state.Standings.TryGetValue(WindowCloseState.Key(e.TierId, e.SliceKey), out var kept) && kept.State != e.State) is { } stale)
            throw new ArgumentException(
                $"The snapshot in force has tier '{stale.TierId}' in slice '{stale.SliceKey}' {stale.State}, and the kept standing is " +
                $"{state.Standings[WindowCloseState.Key(stale.TierId, stale.SliceKey)].State}; look against the snapshot last issued — after an " +
                "approval, the one issued for it.", nameof(inForce));
        if (input.Slices.GroupBy(s => (s.TierId, s.SliceKey)).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            throw new ArgumentException($"Tier '{repeated.Key.TierId}' in slice '{repeated.Key.SliceKey}' is looked at twice.", nameof(input));

        var teacherConfidence = TrustLedger.ConfidenceForLooks(input.Looks + 1, input.Teacher.Confidence);

        var disqualified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in input.Slices.Where(s => s.TeacherTierId is not null).GroupBy(s => s.TeacherTierId!, StringComparer.Ordinal))
        {
            var versions = group.Select(s => s.TeacherVersion).Where(v => v is not null).Distinct(StringComparer.Ordinal).ToList();
            if (versions.Count > 1)
                throw new ArgumentException($"Teacher '{group.Key}' is at versions {string.Join(", ", versions)} in the same look.", nameof(input));
            var cell = TeacherLedger.Compute(records.Plants, group.Key, from, input.Now, sliceKey: null, teacherConfidence, judgedBy: null,
                tierVersion: versions.SingleOrDefault());
            if (TeacherLedger.Disqualifies(cell, input.Teacher.MinimumRecall, input.Teacher.Margin))
                disqualified.Add(group.Key);
        }

        var standings = state.Standings.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var demotions = state.Demotions.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var calls = state.Calls.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var filling = state.OpenWindows.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var entries = inForce.Entries.ToDictionary(e => WindowCloseState.Key(e.TierId, e.SliceKey), e => e, StringComparer.Ordinal);
        var outcomes = new List<SliceTightening>();
        var moved = new List<WindowSlice>();
        foreach (var slice in input.Slices)
        {
            bool OfThisSlice(string tierId, string sliceKey) => tierId == slice.TierId && sliceKey == slice.SliceKey;
            var open = Running(slice, state, from, input.Looks);
            if (slice.SentUpSampled && slice.Caught != 0)
                throw new ArgumentException(
                    $"Tier '{slice.TierId}' in slice '{slice.SliceKey}' declares {nameof(WindowSlice.SentUpSampled)} and gives a caught count of " +
                    $"{slice.Caught}; the sent-up decisions come in as a sample or as a count, not both.", nameof(input));
            if (slice.SentUpRate is { } rate && !(slice.SentUpSampled && rate > 0 && rate <= 1))
                throw new ArgumentException(
                    $"Tier '{slice.TierId}' in slice '{slice.SliceKey}' gives {nameof(WindowSlice.SentUpRate)} {rate}; it is the rate in (0, 1] of a sample, " +
                    $"and goes with {nameof(WindowSlice.SentUpSampled)}.", nameof(input));
            if (!slice.SentUpSampled && records.SentUp.Any(r => OfThisSlice(r.TierId, r.SliceKey) && r.DecidedAt >= open.Since && r.DecidedAt < input.Now))
                throw new ArgumentException(
                    $"Tier '{slice.TierId}' in slice '{slice.SliceKey}' has sampled judgments of sent-up decisions in the window and does not " +
                    $"declare {nameof(WindowSlice.SentUpSampled)}; they would be left out of its miss rate.", nameof(records));

            var key = WindowCloseState.Key(slice.TierId, slice.SliceKey);
            if (!standings.TryGetValue(key, out var before))
                continue;
            if (!entries.ContainsKey(key))
                throw new ArgumentException(
                    $"Tier '{slice.TierId}' in slice '{slice.SliceKey}' has a kept standing and no entry in the snapshot in force; look against the snapshot the last close issued.",
                    nameof(inForce));

            var current = CurrentVersion(slice, records, state, input.Now);
            bool OfThisVersion(string? version) => version is null || version == current;
            if (!string.Equals(current, before.TierVersion, StringComparison.Ordinal))
            {
                outcomes.Add(new SliceTightening(slice.TierId, slice.SliceKey, before,
                    new StandingChange(before.State, before.State, $"tier version changed ({before.TierVersion} → {current}); judged at the close", false, before),
                    Rollback: false));
                continue;
            }
            var running = TrustLedger.Compute(TrustLedger.OnePerDecision(records.Rechecks.Where(r => OfThisSlice(r.TierId, r.SliceKey) && OfThisVersion(r.TierVersion)), slice.TeacherTierId), slice.TierId, slice.SliceKey, open.Since, input.Now, open.Caught + slice.Caught,
                TightenConfidence(slice, input.Looks, input.Confidence) ?? input.Confidence,
                sentUp: slice.SentUpSampled ? records.SentUp.Where(r => OfThisVersion(r.TierVersion)) : null,
                sentUpRate: slice.SentUpRate);
            var signals = new LiveSignals(current, slice.Drifted, slice.VersionProvenNoWorse,
                TeacherDisqualified: slice.TeacherTierId is { } teacher && disqualified.Contains(teacher));
            var step = TrustLifecycle.Tighten(before, running, signals, TrustController.LifecycleOf(slice.TierId, slice.SliceKey, slice.Lifecycle, input.Policy), input.Now);

            var rollback = false;
            if (step.Standing != before)
            {
                standings[key] = step.Standing;
                calls.Remove(key);
                filling.Remove(key);   // judged on it; the next window starts where the running stretch does
                if (step.To < step.From)
                {
                    var pending = demotions.GetValueOrDefault(key) ?? new PendingDemotion(before, RolledBack: false);
                    rollback = !pending.RolledBack && RollbackRule.Demands(pending.Began, step);
                    demotions[key] = pending with { RolledBack = pending.RolledBack || rollback };
                }
                if (step.To != step.From)
                    moved.Add(slice);
            }
            outcomes.Add(new SliceTightening(slice.TierId, slice.SliceKey, before, step, rollback));
        }

        PolicySnapshot? snapshot = null;
        var overBudget = new Dictionary<string, double>(StringComparer.Ordinal);
        if (moved.Count > 0)
        {
            var issue = input.Policy.Issue;
            foreach (var slice in moved)
            {
                var key = WindowCloseState.Key(slice.TierId, slice.SliceKey);
                var old = entries[key];
                // The entry a close would issue for the new standing, from the knobs the entry in force carries.
                var others = old.SampleRates?.Where(kv => kv.Key != issue.PromiseKnob).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                entries[key] = PolicySnapshotIssuer.Entry(new SliceIssue(slice.TierId, slice.SliceKey, standings[key])
                {
                    OtherKnobRates = others is { Count: > 0 } ? others : null,
                    Selection = old.Selection,
                    AbstainQuantile = old.AbstainQuantile,
                    AbstainExpectedLossAbove = old.AbstainExpectedLossAbove,
                }, issue);
            }
            snapshot = inForce with
            {
                Version = input.Version,
                Entries = inForce.Entries.Select(e => entries[WindowCloseState.Key(e.TierId, e.SliceKey)]).ToList(),
            };

            foreach (var pool in moved.Select(s => s.Pool).Distinct(StringComparer.Ordinal))
            {
                if (!input.Policy.PoolBudgets.TryGetValue(pool, out var budget))
                    throw new ArgumentException($"Pool '{pool}' has no budget.", nameof(input));
                var spend = input.Slices.Where(s => s.Pool == pool)
                    .Sum(s => (entries.GetValueOrDefault(WindowCloseState.Key(s.TierId, s.SliceKey))?.SampleRates?.GetValueOrDefault(issue.PromiseKnob) ?? 0)
                        * s.Traffic.Decisions);
                if (spend > budget)
                    overBudget[pool] = spend - budget;
            }
        }

        return new WindowTightenResult(outcomes, [.. disqualified.Order(StringComparer.Ordinal)], snapshot, overBudget,
            state with
            {
                Standings = standings,
                Calls = calls,
                Demotions = demotions,
                OpenWindows = filling,
                DeclaredLooks = input.Looks,
                LooksTaken = state.LooksTaken + 1,
                InForce = snapshot ?? inForce,
                Decided = null,
            });
    }
}
