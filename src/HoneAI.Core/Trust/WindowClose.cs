using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Learning;

namespace HoneAI.Trust;

/// <summary>The floor a teacher must clear to teach the tier below. People set it; the driver only applies it.</summary>
public sealed record TeacherPolicy
{
    /// <summary>The must-catch recall a teacher's lower bound has to reach (<see cref="TeacherLedger.Qualifies(TeacherCell, double)"/>).</summary>
    public required double MinimumRecall { get; init; }

    /// <summary>
    /// The margin that keeps a teacher on the line from flipping with every window: a qualified teacher keeps its qualification
    /// until its bound is under <see cref="MinimumRecall"/> − margin. 0 is no margin.
    /// </summary>
    public double Margin { get; init; }

    /// <summary>The confidence of the recall bounds.</summary>
    public double Confidence { get; init; } = TrustLedger.DefaultConfidence;
}

/// <summary>
/// One tier in one slice as a window closes: what the caller knows that the recorded rechecks do not — the traffic it expects, the
/// tier above that teaches it, and the live signals it measured elsewhere.
/// </summary>
/// <param name="TierId">The tier.</param>
/// <param name="SliceKey">The slice.</param>
/// <param name="Pool">The pool of tier-above capacity its rechecks come from.</param>
/// <param name="Traffic">What the slice is expected to see in the next window.</param>
/// <param name="TierVersion">
/// The tier's current version; a slice not yet seen starts in shadow on it. Null reads it from the evidence: the version that gave the
/// last recorded answer of the window (<see cref="RecheckRecord.TierVersion"/>), and the one the kept standing is of when none is recorded.
/// Leave it null for a model behind a server, which changes without the program that asks it. Only the answers of this version, and those
/// that name none, are counted.
/// </param>
public sealed record WindowSlice(string TierId, string SliceKey, string Pool, SliceTraffic Traffic, string? TierVersion = null)
{
    /// <summary>
    /// The tier above that teaches this one (its rechecks and plants are read by this id). Null when nothing teaches it — the
    /// tier is then judged as taught by a qualified teacher, which is the caller's statement that no teacher needs measuring.
    /// A slice that declares one is released on the rechecks that teacher judged: those that name another tier
    /// (<see cref="RecheckRecord.CheckedBy"/>) are left out of the release and still tighten, unless the teacher judged the same decision:
    /// then its judgement is the one counted. For work declared <see cref="TrustTargets.NothingMustBeCaught"/> the teacher needs no
    /// qualification, which is a recall of must-catch plants; name it so that its rechecks alone release.
    /// </summary>
    public string? TeacherTierId { get; init; }

    /// <summary>
    /// The teacher's current version. Given, only plants judged at that version count toward its qualification (a new version is
    /// not qualified on the old one's plants); null counts every version pooled.
    /// </summary>
    public string? TeacherVersion { get; init; }

    /// <summary>
    /// Must-catch decisions the tier sent up and the tier above confirmed in the window (<see cref="TrustLedger.Compute"/>) — a
    /// count, which says the tier above judged every decision sent up. 0 on a slice that declares <see cref="SentUpSampled"/>.
    /// </summary>
    public int Caught { get; init; }

    /// <summary>
    /// The tier above judges what this tier sent up only by sample. The miss rate then comes from the sampled judgments of
    /// the window (<see cref="WindowRecords.SentUp"/>), none of them included: a window that reached no sent-up decision
    /// is a sample that saw nothing, not a count of zero. It is a property of how the slice is judged, so it is declared and
    /// not inferred from whether records turned up — and records for a slice that does not declare it are refused rather
    /// than left out.
    /// <para>
    /// Declare it as well where the tier above judges them all and they are given as records at probability 1
    /// (<see cref="RecheckRecords.SentUpCaught{TValue}"/>), so that each can name its bundle: the bounds are those of the count.
    /// </para>
    /// </summary>
    public bool SentUpSampled { get; init; }

    /// <summary>
    /// The least probability a decision this tier sent up in the window was judged at (<see cref="TrustLedger.Compute"/>), with
    /// <see cref="SentUpSampled"/>: 1 where the tier above judges them all, π × the reach where a pool samples them. Give it wherever the sample is
    /// thin. A window that reached no sent-up decision cannot tell «nothing was sent up» from «nothing was drawn»; left out, it is read as the first, and a tier
    /// that keeps its limit may be put back on misses whose catches nobody looked at.
    /// </summary>
    public double? SentUpRate { get; init; }

    /// <summary>The tier's inputs or answers have moved (<see cref="StalenessWatch.Drifted"/> on the consumer's drift reading).</summary>
    /// <remarks>
    /// It takes a <see cref="TrustState.Stable"/> slice back to <see cref="TrustState.Active"/>, and no work away from an active one, which is
    /// rechecked at the active rate already: that one goes back to shadow when the rechecks show it. Judging them between closes
    /// (<see cref="WindowClose.Tighten"/>) shows it sooner.
    /// </remarks>
    public bool Drifted { get; init; }

    /// <summary>A new tier version was shown no worse than the one it replaces (<see cref="LiveSignals.VersionProvenNoWorse"/>).</summary>
    public bool VersionProvenNoWorse { get; init; }

    /// <summary>
    /// The rules this tier moves by in this slice, where they are not the close's (<see cref="ControllerPolicy.Lifecycle"/>); null follows
    /// the close's. On a ladder the middle tiers see what the ones below let through — fewer decisions, and harder ones — so the sample a window
    /// must reach, or the promise itself, may need to be another there. The confidence stays the close's (for a longer window see
    /// <see cref="WindowCloses"/>), and so does whether the work has a must-catch value (<see cref="TrustTargets.NothingMustBeCaught"/>).
    /// </summary>
    public LifecyclePolicy? Lifecycle { get; init; }

    /// <summary>
    /// How many closes this slice's window spans; 1 is the close's own window. A slice too thin to show anything in one gathers the rechecks of
    /// several, while the others close as often as before: it is judged for release at the last of them, on all of it, and every close before
    /// only tightens — at <see cref="TrustLedger.ConfidenceForLooks"/> of every judgement the window gets, looks between closes included. The recheck rate is sized for the longer window.
    /// <para>
    /// The window ends early, and the next starts at that close, when the standing moves or a live signal warns (a drift, a teacher that is
    /// a new version or shown unqualified): what follows is judged on evidence taken after it. Another number here, or another number of
    /// looks, starts it over from the last close. <see cref="Traffic"/> and <see cref="Caught"/> stay those of one close, which adds the counts up, and
    /// a teacher is qualified on the plants of the close's own window. <see cref="LifecyclePolicy.StableWindows"/> and
    /// <see cref="TrustTargets.HiddenMustCatchLimit"/> are of the slice's window, and a breach may go unseen that much longer.
    /// </para>
    /// </summary>
    public int WindowCloses { get; init; } = 1;

    /// <summary>A person's hold on the slice.</summary>
    public SliceFreeze? Freeze { get; init; }

    /// <summary>Rates of knobs other than the promise knob (<see cref="SliceWindow.OtherKnobRates"/>).</summary>
    public IReadOnlyDictionary<string, double>? OtherKnobRates { get; init; }

    /// <summary>How knobs tilt toward decisions worth checking (<see cref="SliceWindow.Selection"/>).</summary>
    public IReadOnlyDictionary<string, KnobSelection>? Selection { get; init; }

    /// <summary>The abstain quantile a person asked for (<see cref="SliceWindow.AbstainQuantile"/>).</summary>
    public double? AbstainQuantile { get; init; }

    /// <summary>The expected-loss threshold above which the tier abstains (<see cref="SliceWindow.AbstainExpectedLossAbove"/>).</summary>
    public double? AbstainExpectedLossAbove { get; init; }

    /// <summary>Whether the tier's confidence is calibrated (<see cref="SliceWindow.Calibrated"/>).</summary>
    public bool Calibrated { get; init; } = true;
}

/// <summary>A learning tier whose retraining is judged at the window's close, with what the driver cannot read from the ledger.</summary>
/// <param name="TierId">The learning tier — its slices' drift and demotions are what the retrain decision reads.</param>
/// <param name="Policy">When it retrains.</param>
/// <param name="Signals">What the caller measured: last training, a run in flight, new labels, held-out rows, gate refusals. The
/// driver adds the model's staleness and demotion from the window.</param>
public sealed record LearnerWindow(string TierId, RetrainPolicy Policy, RetrainSignals Signals);

/// <summary>Everything a window's close reads except the recorded evidence and the kept state. A clock is not one of them: <see cref="Now"/> is given.</summary>
public sealed record WindowCloseInput
{
    /// <summary>The snapshot version to issue.</summary>
    public required string Version { get; init; }

    /// <summary>The window's end.</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>The window's length: the closed window is [<see cref="Now"/> − <see cref="Window"/>, <see cref="Now"/>), and the stretch before it, the one a teacher's change of version is looked for against, is the same length.</summary>
    public required TimeSpan Window { get; init; }

    /// <summary>Every tier in every slice that closes.</summary>
    public required IReadOnlyList<WindowSlice> Slices { get; init; }

    /// <summary>What the controller applies — all of it set by people.</summary>
    public required ControllerPolicy Policy { get; init; }

    /// <summary>The floor a teacher must clear.</summary>
    public required TeacherPolicy Teacher { get; init; }

    /// <summary>
    /// Rechecks each pool already owes — drawn, and not judged yet — by pool (<see cref="RecheckBacklog"/>). Their share comes out of the
    /// pool before new rechecks above the floors are funded; give the pool's whole capacity as its budget, not what is left after them.
    /// </summary>
    public IReadOnlyDictionary<string, RecheckBacklog> Backlogs { get; init; } = new Dictionary<string, RecheckBacklog>();

    /// <summary>The learning tiers whose retraining is judged.</summary>
    public IReadOnlyList<LearnerWindow> Learners { get; init; } = [];

    /// <summary>The version of the slice key (<see cref="TrustController.Close"/>).</summary>
    public string? SliceKeyVersion { get; init; }

    /// <summary>The confidence of the ledger cells.</summary>
    public double Confidence { get; init; } = TrustLedger.DefaultConfidence;

    /// <summary>
    /// How many times the window was declared to be looked at between its closes (<see cref="WindowClose.Tighten"/>); 0 when it is closed
    /// only. With K looks the close is one more look at the same window — its window must start where the last close ended — and its tightening is judged at
    /// <see cref="TrustLedger.ConfidenceForLooks"/>(K + 1, <see cref="Confidence"/>), while the release test keeps its fixed-sample cell at
    /// <see cref="Confidence"/>. Fewer than the window's looks took is refused — the promise of the looks would not hold.
    /// </summary>
    public int LooksBetweenCloses { get; init; }
}

/// <summary>The recorded evidence a window's close reads.</summary>
/// <param name="Rechecks">
/// Recheck records of the closed window, any tier and slice (those outside a slice's cell are ignored). For a slice whose window spans several
/// closes, from <see cref="WindowClose.WindowStart"/> on.
/// </param>
/// <param name="PreviousRechecks">Recheck records of the stretch before it.</param>
/// <param name="Plants">Plant records of the closed window, any teacher.</param>
public sealed record WindowRecords(
    IReadOnlyList<RecheckRecord> Rechecks, IReadOnlyList<RecheckRecord> PreviousRechecks, IReadOnlyList<PlantRecord> Plants)
{
    /// <summary>
    /// Sampled judgments of sent-up decisions of the closed window, for the slices that declare
    /// <see cref="WindowSlice.SentUpSampled"/> (<see cref="PoolAccount.SentUp"/>) — from the same start as <see cref="Rechecks"/>.
    /// </summary>
    public IReadOnlyList<SentUpRecheck> SentUp { get; init; } = [];

    /// <summary>The same of the stretch before it — read, with <see cref="PreviousRechecks"/>, for a teacher's change of version.</summary>
    public IReadOnlyList<SentUpRecheck> PreviousSentUp { get; init; } = [];
}

/// <summary>A release a person has been put in front of: the standing it was judged from, where it would go, and whether the person declined it.</summary>
/// <param name="From">The committed standing the release was judged from.</param>
/// <param name="To">The state the release would move the slice to.</param>
/// <param name="Declined">A person said no — the same release is not put forward again until the evidence proposes a different one.</param>
public sealed record ReleaseCall(SliceStanding From, TrustState To, bool Declined = false);

/// <summary>A demotion made between two closes, kept until the next close reads it.</summary>
/// <param name="Began">The standing the window began with — what the window's rollback is judged from, however many looks moved the slice.</param>
/// <param name="RolledBack">A look of the window already demanded the rollback (<see cref="RollbackRule.Demands"/>); it is not demanded again.</param>
public sealed record PendingDemotion(SliceStanding Began, bool RolledBack);

/// <summary>A slice's window that spans several closes and has not had them all (<see cref="WindowSlice.WindowCloses"/>).</summary>
/// <param name="Since">Where it starts.</param>
/// <param name="Closes">The closes it has had.</param>
/// <param name="Of">The closes it spans.</param>
/// <param name="Looks">The looks between closes it was declared to have, at each.</param>
/// <param name="Caught">The must-catch decisions counted at the closes it has had (<see cref="WindowSlice.Caught"/>).</param>
public sealed record OpenWindow(DateTimeOffset Since, int Closes, int Of, int Looks, int Caught);

/// <summary>What a person said about a release that waited (<see cref="WindowCloseState.Decided"/>).</summary>
/// <param name="TierId">The tier.</param>
/// <param name="SliceKey">The slice.</param>
/// <param name="Approved">Approved, or declined.</param>
/// <param name="By">Who, when the caller said.</param>
/// <param name="At">When, when the caller said.</param>
public sealed record ReleaseDecision(string TierId, string SliceKey, bool Approved, string? By, DateTimeOffset? At);

/// <summary>
/// What the driver keeps between windows. Standings are the committed ones; a release awaiting approval is not in them until a person approves and
/// the caller commits it. The policy in force and what the last close showed are kept with them, so that one save is the whole close: a process
/// stopped before it leaves the window open, one stopped after it has lost nothing.
/// </summary>
public sealed record WindowCloseState
{
    /// <summary>Nothing kept yet: every slice starts in shadow, no teacher was qualified.</summary>
    public static WindowCloseState Empty { get; } = new();

    /// <summary>Committed standings by <see cref="Key"/>.</summary>
    public IReadOnlyDictionary<string, SliceStanding> Standings { get; init; } = new Dictionary<string, SliceStanding>();

    /// <summary>Whether each teacher tier was qualified at the last close (what the qualification margin is held against).</summary>
    public IReadOnlyDictionary<string, bool> QualifiedTeachers { get; init; } = new Dictionary<string, bool>();

    /// <summary>
    /// The releases already put in front of a person, by <see cref="Key"/>: a close that judges the same release again does not ask again
    /// (<see cref="WindowCloseResult.ToAsk"/>), and a declined one stays declined while the evidence keeps proposing exactly it. An entry goes when
    /// the slice no longer awaits a release or awaits a different one, so a release that comes back later is a new question.
    /// </summary>
    public IReadOnlyDictionary<string, ReleaseCall> Calls { get; init; } = new Dictionary<string, ReleaseCall>();

    /// <summary>
    /// The demotions made between the closes of the running window, by <see cref="Key"/>: the next close counts them in its learners'
    /// <see cref="RetrainSignals.Demoted"/>, once, and forgets them. Empty in a state kept before there were looks between closes.
    /// </summary>
    public IReadOnlyDictionary<string, PendingDemotion> Demotions { get; init; } = new Dictionary<string, PendingDemotion>();

    /// <summary>
    /// The windows that span several closes and are still filling, by <see cref="Key"/>. A slice whose window is one close, or that just had its
    /// last, has none.
    /// </summary>
    public IReadOnlyDictionary<string, OpenWindow> OpenWindows { get; init; } = new Dictionary<string, OpenWindow>();

    /// <summary>The end of the last close — where the running window starts; null before the first close, or in a state kept before there were looks between closes.</summary>
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>
    /// The snapshot in force: the last close's, or the last look's that moved something. Read it here to route by it — it is kept in the same save as
    /// the standings it says. Null before the first close, or in a state kept before it was.
    /// </summary>
    public PolicySnapshot? InForce { get; init; }

    /// <summary>What the last close judged for each tier and slice, and on which numbers (<see cref="SliceOutcome.Window"/>).</summary>
    public IReadOnlyList<SliceOutcome> LastClose { get; init; } = [];

    /// <summary>What a person said, on the state kept for it (<see cref="WindowCloser.ApproveAsync(string, string, string?, DateTimeOffset?, CancellationToken)"/>); null on a state a close or a look kept.</summary>
    public ReleaseDecision? Decided { get; init; }

    /// <summary>The releases of the last close that still wait for a person: not approved, not declined, and the slice has not moved on.</summary>
    public IEnumerable<SliceOutcome> Waiting() => LastClose.Where(o => o.Step.AwaitsApproval
        && Standings.TryGetValue(Key(o.TierId, o.SliceKey), out var kept) && kept == o.Committed
        && !(Calls.TryGetValue(Key(o.TierId, o.SliceKey), out var call) && call.Declined));

    /// <summary>The looks between closes the running window was declared to have (<see cref="WindowTightenInput.Looks"/>); 0 before the first.</summary>
    public int DeclaredLooks { get; init; }

    /// <summary>The looks the running window has taken.</summary>
    public int LooksTaken { get; init; }

    /// <summary>The key of a tier in a slice in <see cref="Standings"/>.</summary>
    public static string Key(string tierId, string sliceKey) => tierId + "\u001f" + sliceKey;

    /// <summary>
    /// The state after a person approved <paramref name="waiting"/>: the slice keeps the standing the release would become
    /// (<see cref="StandingChange.Standing"/>). Refused when the outcome is not a release awaiting approval, or when the kept standing
    /// is no longer the one the release was judged from — a later close or another approval moved the slice on, and committing the
    /// old judgement would release a tier on evidence that is out of date.
    /// </summary>
    /// <param name="waiting">An outcome of <see cref="ControllerStep.AwaitingApproval"/> from the close this state came out of (or a later one that left it waiting).</param>
    /// <param name="by">Who approved it, for the record (<see cref="Decided"/>).</param>
    /// <param name="at">When.</param>
    public WindowCloseState Approve(SliceOutcome waiting, string? by = null, DateTimeOffset? at = null)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        if (!waiting.Step.AwaitsApproval)
            throw new ArgumentException($"Tier '{waiting.TierId}' in slice '{waiting.SliceKey}' has no release waiting for an approval.", nameof(waiting));
        var key = Key(waiting.TierId, waiting.SliceKey);
        if (!Standings.TryGetValue(key, out var kept) || kept != waiting.Committed)
            throw new InvalidOperationException(
                $"Tier '{waiting.TierId}' in slice '{waiting.SliceKey}' is no longer where the release was judged from; close the window again.");
        var standings = Standings.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        standings[key] = waiting.Step.Standing;
        var calls = Calls.Where(kv => kv.Key != key).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        return this with { Standings = standings, Calls = calls, Decided = new ReleaseDecision(waiting.TierId, waiting.SliceKey, Approved: true, by, at) };
    }

    /// <summary>
    /// The state after a person declined <paramref name="waiting"/>: the standing stays as it is and the same release is not put forward
    /// again (<see cref="WindowCloseResult.ToAsk"/>) while the evidence keeps proposing it. Refused on the same terms as <see cref="Approve"/>.
    /// </summary>
    public WindowCloseState Reject(SliceOutcome waiting, string? by = null, DateTimeOffset? at = null)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        if (!waiting.Step.AwaitsApproval)
            throw new ArgumentException($"Tier '{waiting.TierId}' in slice '{waiting.SliceKey}' has no release waiting for an approval.", nameof(waiting));
        var key = Key(waiting.TierId, waiting.SliceKey);
        if (!Standings.TryGetValue(key, out var kept) || kept != waiting.Committed)
            throw new InvalidOperationException(
                $"Tier '{waiting.TierId}' in slice '{waiting.SliceKey}' is no longer where the release was judged from; close the window again.");
        var calls = Calls.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        calls[key] = new ReleaseCall(kept, waiting.Step.Standing.State, Declined: true);
        return this with { Calls = calls, Decided = new ReleaseDecision(waiting.TierId, waiting.SliceKey, Approved: false, by, at) };
    }
}

/// <summary>A teacher's standing at the close.</summary>
/// <param name="TierId">The teacher tier.</param>
/// <param name="Qualified">Qualified to teach after this window (with the margin held against <paramref name="WasQualified"/>).</param>
/// <param name="WasQualified">Qualified at the last close.</param>
/// <param name="Disqualified">Shown unqualified — the most its plants allow is under the floor less the margin.</param>
/// <param name="Cell">The plants' cell.</param>
public sealed record TeacherOutcome(string TierId, bool Qualified, bool WasQualified, bool Disqualified, TeacherCell Cell);

/// <summary>
/// A slice's window in which rechecks were judged by a tier that is not the teacher the slice declares, or by one the record does not name.
/// Those of another tier are left out of the release and counted in the tightening; those that name nobody are counted in both. What stands behind the
/// declared teacher (its plants, its qualification) does not stand behind either. On a ladder of three tiers this is what happens while a middle
/// tier settles: the lowest tier's shadow answers are then compared with the middle tier's, and two tiers that learned from the same data can agree
/// on the same mistakes. Many of them mean the shadow tier's records should come from the middle tier's rechecks
/// (<see cref="RecheckRecords.FromShadow{TValue}(HoneAI.Routing.RoutedDecision{TValue}, HoneAI.Routing.RecheckResult{TValue}, ISettlementPolicy{TValue}, string?)"/>).
/// </summary>
/// <param name="TierId">The tier rechecked.</param>
/// <param name="SliceKey">The slice.</param>
/// <param name="TeacherTierId">The teacher the slice declares (<see cref="WindowSlice.TeacherTierId"/>).</param>
/// <param name="Judged">Rechecks of the window the tier above answered, whoever it was.</param>
/// <param name="ByTier">Of those, how many each other tier judged, by <see cref="RecheckRecord.CheckedBy"/>.</param>
/// <param name="Unnamed">Of those, how many do not say who judged them.</param>
public sealed record OtherCheckers(
    string TierId, string SliceKey, string TeacherTierId, int Judged, IReadOnlyDictionary<string, int> ByTier, int Unnamed);

/// <summary>The retraining decision for a learning tier — what to do is the consumer's (<see cref="IModelLifecycle.StartAsync"/>).</summary>
public sealed record RetrainOutcome(string TierId, RetrainDecision Decision);

/// <summary>A window's close: the controller's step, the teachers' standing, the retrain decisions and the state to keep.</summary>
/// <param name="Step">The snapshot to send to sites, what each slice got and why, each pool's sharing.</param>
/// <param name="Teachers">Each teacher the slices name.</param>
/// <param name="Retrains">Each learner's decision.</param>
/// <param name="State">The state to keep — committed standings, teacher qualification, the snapshot issued and the releases already put in front of a person.</param>
public sealed record WindowCloseResult(
    ControllerStep Step, IReadOnlyList<TeacherOutcome> Teachers, IReadOnlyList<RetrainOutcome> Retrains, WindowCloseState State)
{
    /// <summary>
    /// The releases awaiting a person that this close is the first to judge: a release an earlier close already put forward, or one a person
    /// declined, is in <see cref="ControllerStep.AwaitingApproval"/> (the judgement still stands) but not here, so a person is not asked twice.
    /// </summary>
    public IReadOnlyList<SliceOutcome> ToAsk { get; init; } = [];

    /// <summary>
    /// The slices whose rechecks were not all judged by the teacher they declare — why such a slice has fewer rechecks behind its release than were
    /// recorded, or, for those that name nobody, what to read before a release is approved.
    /// </summary>
    public IReadOnlyList<OtherCheckers> CheckedByOthers { get; init; } = [];
}

/// <summary>
/// «A window closes, once»: the ledger is computed, each teacher is judged, the lifecycle moves and the snapshot is issued
/// (<see cref="TrustController.Close"/>), and each learning tier's retraining is decided (<see cref="RetrainPolicy.Decide"/>) — as a
/// pure function of the evidence, the state and what people set. No model is called, no clock is read, nothing is stored.
/// </summary>
/// <remarks>
/// <para>
/// It applies only the numbers people set (the controller policy, the teacher's floor, each learner's retrain policy) and invents no
/// threshold. The same evidence, state and inputs give the same result. The manual paths are not bypassed: a release awaits a
/// person unless <see cref="LifecyclePolicy.AutoRelease"/> is on, a frozen slice is held, tightening is committed at once — all of
/// it is <see cref="TrustController"/>'s, which this calls unchanged. Hosting and scheduling are the consumer's
/// (<see cref="WindowCloser"/> reads the stores and keeps the state).
/// </para>
/// <para>
/// A teacher's change of version is read from the recorded judgments themselves — of settled decisions and, where they are
/// sampled, of sent-up ones — against the stretch before (the rule of <see cref="TeacherVersions.Changed"/>), and a teacher
/// shown unqualified or changed tightens the tiers it taught (<see cref="LiveSignals"/>).
/// A learning tier counts as demoted when a slice of it moved down within the same version of the tier; a restart on a new version
/// is not a demotion, or every retraining would cause the next one.
/// </para>
/// </remarks>
public static partial class WindowClose
{
    /// <summary>Closes the window ending at <see cref="WindowCloseInput.Now"/>.</summary>
    public static WindowCloseResult Run(WindowCloseInput input, WindowRecords records, WindowCloseState state)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(state);
        if (input.Window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(input), input.Window, "The window has a length.");
        if (input.LooksBetweenCloses < 0)
            throw new ArgumentOutOfRangeException(nameof(input), input.LooksBetweenCloses, "Looks between closes are counted from 0.");
        if (input.LooksBetweenCloses < state.LooksTaken)
            throw new ArgumentException(
                $"The window was looked at {state.LooksTaken} times between its closes (declared {state.DeclaredLooks}), and the close declares " +
                $"{input.LooksBetweenCloses}; the close is one more look and is judged at the confidence of all of them.", nameof(input));
        if (state.ClosedAt >= input.Now)
            throw new InvalidOperationException(
                $"The window ending at {input.Now:O} is already closed (the last close ended at {state.ClosedAt:O}). A window is closed once: closing it " +
                "again would count its evidence twice toward a release.");
        var from = input.Now - input.Window;
        if (state.LooksTaken > 0 && state.ClosedAt != from)
            throw new ArgumentException(
                $"The window was looked at between its closes from {state.ClosedAt:O}, the last close, and this close starts its window at {from:O}; " +
                "the looks and the close judge one window, so the close's window starts where the last close ended.", nameof(input));

        // The teachers: one qualification per teacher tier, from plants of the closed window at the teacher's current version.
        var teachers = new Dictionary<string, TeacherOutcome>(StringComparer.Ordinal);
        foreach (var group in input.Slices.Where(s => s.TeacherTierId is not null).GroupBy(s => s.TeacherTierId!, StringComparer.Ordinal))
        {
            var versions = group.Select(s => s.TeacherVersion).Where(v => v is not null).Distinct(StringComparer.Ordinal).ToList();
            if (versions.Count > 1)
                throw new ArgumentException($"Teacher '{group.Key}' is at versions {string.Join(", ", versions)} in the same close.", nameof(input));
            var cell = TeacherLedger.Compute(records.Plants, group.Key, from, input.Now, sliceKey: null, input.Teacher.Confidence, judgedBy: null,
                tierVersion: versions.SingleOrDefault());
            var was = state.QualifiedTeachers.GetValueOrDefault(group.Key);
            teachers[group.Key] = new TeacherOutcome(group.Key,
                TeacherLedger.Qualifies(cell, input.Teacher.MinimumRecall, input.Teacher.Margin, was), was,
                TeacherLedger.Disqualifies(cell, input.Teacher.MinimumRecall, input.Teacher.Margin), cell);
        }

        var windows = new List<SliceWindow>(input.Slices.Count);
        var others = new List<OtherCheckers>();
        var filling = new Dictionary<string, OpenWindow>(StringComparer.Ordinal);
        var versionsNow = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slice in input.Slices)
        {
            bool OfThisSlice(string tierId, string sliceKey) => tierId == slice.TierId && sliceKey == slice.SliceKey;
            var current = CurrentVersion(slice, records, state, input.Now);
            versionsNow[WindowCloseState.Key(slice.TierId, slice.SliceKey)] = current;
            // What another version of the tier answered is not evidence about this one. A record that names none is from before it was kept.
            bool OfThisVersion(string? version) => version is null || version == current;
            if (slice.SentUpSampled && slice.Caught != 0)
                throw new ArgumentException(
                    $"Tier '{slice.TierId}' in slice '{slice.SliceKey}' declares {nameof(WindowSlice.SentUpSampled)} and gives a caught count of " +
                    $"{slice.Caught}; the sent-up decisions come in as a sample or as a count, not both.", nameof(input));
            if (slice.SentUpRate is { } rate && !(slice.SentUpSampled && rate > 0 && rate <= 1))
                throw new ArgumentException(
                    $"Tier '{slice.TierId}' in slice '{slice.SliceKey}' gives {nameof(WindowSlice.SentUpRate)} {rate}; it is the rate in (0, 1] of a sample, " +
                    $"and goes with {nameof(WindowSlice.SentUpSampled)}.", nameof(input));
            if (!slice.SentUpSampled && records.SentUp.Any(r => OfThisSlice(r.TierId, r.SliceKey) && r.DecidedAt >= WindowStart(slice, state, from, input.LooksBetweenCloses) && r.DecidedAt < input.Now))
                throw new ArgumentException(
                    $"Tier '{slice.TierId}' in slice '{slice.SliceKey}' has sampled judgments of sent-up decisions in the window and does not " +
                    $"declare {nameof(WindowSlice.SentUpSampled)}; they would be left out of its miss rate.", nameof(records));

            var key = WindowCloseState.Key(slice.TierId, slice.SliceKey);
            var open = Running(slice, state, from, input.LooksBetweenCloses);
            if (open.Closes > 0 && state.ClosedAt != from)
                throw new ArgumentException(
                    $"The window of tier '{slice.TierId}' in slice '{slice.SliceKey}' has had {open.Closes} of its {open.Of} closes, the last at " +
                    $"{state.ClosedAt:O}, and this close starts at {from:O}; a window that spans several closes has no gap between them, so the " +
                    "close starts where the last one ended.", nameof(input));
            var since = open.Since;
            var closes = open.Closes + 1;
            var caught = open.Caught + slice.Caught;
            var confidence = TightenConfidence(slice, input.LooksBetweenCloses, input.Confidence);
            var standing = state.Standings.GetValueOrDefault(key) ?? SliceStanding.New(current, input.Now);
            if (standing.TierVersion.Length == 0)
                standing = standing with { TierVersion = current };   // nothing had answered yet; the first version that did starts where the slice stands
            var teacher = slice.TeacherTierId is { } id ? teachers[id] : null;
            // A decision the teacher judged besides a middle tier is the teacher's.
            var rechecks = TrustLedger.OnePerDecision(records.Rechecks.Where(r => OfThisSlice(r.TierId, r.SliceKey) && OfThisVersion(r.TierVersion)), slice.TeacherTierId);
            var sentUp = slice.SentUpSampled ? records.SentUp.Where(r => OfThisVersion(r.TierVersion)).ToList() : null;
            var mixed = CheckedByOthersThan(slice, rechecks, since, input.Now);
            if (mixed is not null)
                others.Add(mixed);
            LedgerCell Cell(IEnumerable<RecheckRecord> counted, double at) => TrustLedger.Compute(
                counted, slice.TierId, slice.SliceKey, since, input.Now, caught, at, sentUp: sentUp, sentUpRate: slice.SentUpRate);
            // Released on what the declared teacher judged; tightened on everything, as disagreement with any tier above is a warning.
            var othersNamed = mixed is { ByTier.Count: > 0 };
            var cell = Cell(othersNamed ? rechecks.Where(r => r.CheckedBy is null || r.CheckedBy == slice.TeacherTierId) : rechecks, input.Confidence);
            var tightenCell = othersNamed || confidence is not null ? Cell(rechecks, confidence ?? input.Confidence) : null;
            // Whether a teacher's version is new at this close: against the stretch before it, and the closes its window has already had.
            var judged = records.Rechecks.Where(r => OfThisSlice(r.TierId, r.SliceKey)).Select(r => (r.DecidedAt, r.CheckedBy, r.CheckedByVersion))
                .Concat(records.SentUp.Where(r => OfThisSlice(r.TierId, r.SliceKey)).Select(r => (r.DecidedAt, r.CheckedBy, r.CheckedByVersion)))
                .Where(r => r.DecidedAt >= since && r.DecidedAt < input.Now).ToList();
            var versionChanged = TeacherVersions.AnyNewVersion(
                records.PreviousRechecks.Where(r => OfThisSlice(r.TierId, r.SliceKey)).Select(r => (r.CheckedBy, r.CheckedByVersion))
                    .Concat(records.PreviousSentUp.Where(r => OfThisSlice(r.TierId, r.SliceKey)).Select(r => (r.CheckedBy, r.CheckedByVersion)))
                    .Concat(judged.Where(r => r.DecidedAt < from).Select(r => (r.CheckedBy, r.CheckedByVersion))),
                judged.Where(r => r.DecidedAt >= from).Select(r => (r.CheckedBy, r.CheckedByVersion)));
            var signals = new LiveSignals(current, slice.Drifted, slice.VersionProvenNoWorse,
                TeacherDisqualified: teacher?.Disqualified ?? false, TeacherVersionChanged: versionChanged);
            // Its qualification is a recall of must-catch plants: where nothing must be caught there is none to show, and only one shown bad counts.
            var qualifies = teacher is null || teacher.Qualified
                || ((slice.Lifecycle ?? input.Policy.Lifecycle).Targets.NothingMustBeCaught && !teacher.Disqualified);
            windows.Add(new SliceWindow(slice.TierId, slice.SliceKey, slice.Pool, standing, cell, qualifies, signals, slice.Traffic)
            {
                TightenWindow = tightenCell,
                WindowCloses = slice.WindowCloses,
                ClosesSoFar = closes,
                Lifecycle = slice.Lifecycle,
                OtherKnobRates = slice.OtherKnobRates,
                Freeze = slice.Freeze,
                Selection = slice.Selection,
                AbstainQuantile = slice.AbstainQuantile,
                AbstainExpectedLossAbove = slice.AbstainExpectedLossAbove,
                Calibrated = slice.Calibrated,
            });
            if (closes < slice.WindowCloses && !signals.Drifted && !signals.TeacherDisqualified && !signals.TeacherVersionChanged)
                filling[key] = open with { Closes = closes, Caught = caught };
        }

        var step = TrustController.Close(input.Version, input.Now, windows, input.Policy, input.SliceKeyVersion, input.Backlogs);

        var standings = state.Standings.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        foreach (var outcome in step.Slices)
        {
            var key = WindowCloseState.Key(outcome.TierId, outcome.SliceKey);
            standings[key] = outcome.Committed;
            // A standing that moved was judged on this window; the next one starts here.
            if (state.Standings.TryGetValue(key, out var before) && before != outcome.Committed)
                filling.Remove(key);
        }
        var qualified = state.QualifiedTeachers.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        foreach (var teacher in teachers.Values)
            qualified[teacher.TierId] = teacher.Qualified;

        string VersionOf(WindowSlice s) => versionsNow[WindowCloseState.Key(s.TierId, s.SliceKey)];
        var retrains = new List<RetrainOutcome>(input.Learners.Count);
        foreach (var learner in input.Learners)
        {
            var mine = input.Slices.Where(s => s.TierId == learner.TierId).ToList();
            var demoted = step.Slices.Any(o => o.TierId == learner.TierId && o.Step.To < o.Step.From
                && state.Standings.TryGetValue(WindowCloseState.Key(o.TierId, o.SliceKey), out var before)
                && mine.Any(s => s.SliceKey == o.SliceKey && string.Equals(VersionOf(s), before.TierVersion, StringComparison.Ordinal)));
            // A demotion between the closes counts here, at the close of its window — the look committed it, so the close sees the slice
            // already down and would not count it.
            demoted = demoted || mine.Any(s => state.Demotions.TryGetValue(WindowCloseState.Key(s.TierId, s.SliceKey), out var pending)
                && string.Equals(VersionOf(s), pending.Began.TierVersion, StringComparison.Ordinal));
            var signals = learner.Signals with
            {
                Stale = learner.Signals.Stale || mine.Any(s => s.Drifted),
                Demoted = learner.Signals.Demoted || demoted,
            };
            retrains.Add(new RetrainOutcome(learner.TierId, learner.Policy.Decide(signals, input.Now)));
        }

        var calls = new Dictionary<string, ReleaseCall>(StringComparer.Ordinal);
        var toAsk = new List<SliceOutcome>();
        // A slice whose window is still filling was not judged for release: what a person was asked, or declined, stands.
        foreach (var key in windows.Where(w => w.ClosesSoFar < w.WindowCloses).Select(w => WindowCloseState.Key(w.TierId, w.SliceKey)))
        {
            if (state.Calls.TryGetValue(key, out var asked) && asked.From == standings[key])
                calls[key] = asked;
        }
        foreach (var outcome in step.AwaitingApproval)
        {
            var key = WindowCloseState.Key(outcome.TierId, outcome.SliceKey);
            var call = new ReleaseCall(outcome.Committed, outcome.Step.Standing.State);
            if (state.Calls.TryGetValue(key, out var asked) && asked.From == call.From && asked.To == call.To)
                calls[key] = asked;
            else
            {
                calls[key] = call;
                toAsk.Add(outcome);
            }
        }

        return new WindowCloseResult(step, [.. teachers.Values], retrains,
            new WindowCloseState
            {
                Standings = standings,
                QualifiedTeachers = qualified,
                Calls = calls,
                OpenWindows = filling,
                ClosedAt = input.Now,
                InForce = step.Snapshot,
                LastClose = step.Slices,
            })
        { ToAsk = toAsk, CheckedByOthers = others };
    }

    /// <summary>
    /// Where the window of <paramref name="slice"/> starts, for a judgement whose own window starts at <paramref name="from"/> (a close's
    /// <see cref="WindowCloseInput.Now"/> − <see cref="WindowCloseInput.Window"/>, or the last close for a look): <paramref name="from"/> itself, or
    /// earlier for a slice whose window spans several closes and is still filling. The records given for the slice reach back to it.
    /// </summary>
    /// <param name="slice">The slice.</param>
    /// <param name="state">The kept state.</param>
    /// <param name="from">Where the judgement's own window starts.</param>
    /// <param name="looks">The looks between closes the judgement declares.</param>
    public static DateTimeOffset WindowStart(WindowSlice slice, WindowCloseState state, DateTimeOffset from, int looks)
    {
        ArgumentNullException.ThrowIfNull(slice);
        ArgumentNullException.ThrowIfNull(state);
        return Running(slice, state, from, looks).Since;
    }

    // The version judged: the one declared, or the one the evidence says answered last, or the one the kept standing is of. Empty when nothing says.
    private static string CurrentVersion(WindowSlice slice, WindowRecords records, WindowCloseState state, DateTimeOffset now)
    {
        if (slice.TierVersion is { } declared)
            return declared;
        var last = records.Rechecks.Where(r => r.TierId == slice.TierId && r.SliceKey == slice.SliceKey).Select(r => (r.DecidedAt, r.TierVersion))
            .Concat(records.SentUp.Where(r => r.TierId == slice.TierId && r.SliceKey == slice.SliceKey).Select(r => (r.DecidedAt, r.TierVersion)))
            .Where(r => r.TierVersion is not null && r.DecidedAt < now)
            .OrderBy(r => r.DecidedAt)
            .LastOrDefault().TierVersion;
        return last ?? state.Standings.GetValueOrDefault(WindowCloseState.Key(slice.TierId, slice.SliceKey))?.TierVersion ?? "";
    }

    // The slice's window as the judgement finds it: the one still filling, when it was declared as it is now, or one that starts at `from`.
    private static OpenWindow Running(WindowSlice slice, WindowCloseState state, DateTimeOffset from, int looks)
    {
        if (slice.WindowCloses < 1)
            throw new ArgumentOutOfRangeException(nameof(slice), slice.WindowCloses,
                $"The window of tier '{slice.TierId}' in slice '{slice.SliceKey}' spans one close or more.");
        return state.OpenWindows.TryGetValue(WindowCloseState.Key(slice.TierId, slice.SliceKey), out var open) && open.Of == slice.WindowCloses && open.Looks == looks
            ? open
            : new OpenWindow(from, 0, slice.WindowCloses, looks, 0);
    }

    // The confidence of the tightening of a window judged more than once; null when its close is its only judgement.
    private static double? TightenConfidence(WindowSlice slice, int looks, double family)
        => slice.WindowCloses * (looks + 1) is > 1 and var judgements ? TrustLedger.ConfidenceForLooks(judgements, family) : null;

    private static OtherCheckers? CheckedByOthersThan(WindowSlice slice, IReadOnlyList<RecheckRecord> rechecks, DateTimeOffset from, DateTimeOffset to)
    {
        if (slice.TeacherTierId is not { } teacher)
            return null;
        var judged = rechecks.Where(r => r.TierId == slice.TierId && r.SliceKey == slice.SliceKey && r.DecidedAt >= from && r.DecidedAt < to
            && r.Blind && r.Outcome != RecheckOutcome.UpperFailed).ToList();
        var byTier = judged.Where(r => r.CheckedBy is not null && r.CheckedBy != teacher).GroupBy(r => r.CheckedBy!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var unnamed = judged.Count(r => r.CheckedBy is null);
        return byTier.Count == 0 && unnamed == 0
            ? null
            : new OtherCheckers(slice.TierId, slice.SliceKey, teacher, judged.Count, byTier, unnamed);
    }
}
