using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HoneAI.Learning;
using HoneAI.Routing;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

public class WindowTightenTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Closed = Start.AddDays(14);
    private static readonly DateTimeOffset Look = Closed.AddHours(12);
    private static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private static readonly ControllerPolicy Policy = new(
        new LifecyclePolicy
        {
            Targets = new TrustTargets { Agreement = 0.95, DetectableDrop = 0.03, MissLimit = 0.02, Deadline = TimeSpan.FromDays(7) },
            Margin = 0.01,
            MinimumEffectiveSample = 300,
            MinimumDwell = TimeSpan.FromDays(7),
            StableWindows = 2,
        },
        new IssuePolicy { SoftLife = TimeSpan.FromDays(1), HardLife = TimeSpan.FromDays(3), ActiveRate = 0.3 },
        new Dictionary<string, double> { ["tenant-a"] = 20_000 });

    private static readonly TeacherPolicy Floor = new() { MinimumRecall = 0.8, Margin = 0.05 };

    private static WindowCloseInput CloseInput(IReadOnlyList<WindowSlice> slices, DateTimeOffset now, int looks = 0, IReadOnlyList<LearnerWindow>? learners = null, ControllerPolicy? policy = null) => new()
    {
        Version = "s-" + now.ToString("MMddHH"),
        Now = now,
        Window = Window,
        Slices = slices,
        Policy = policy ?? Policy,
        Teacher = Floor,
        Learners = learners ?? [],
        LooksBetweenCloses = looks,
    };

    private static WindowTightenInput LookInput(IReadOnlyList<WindowSlice> slices, int looks = 2, DateTimeOffset? now = null, ControllerPolicy? policy = null) => new()
    {
        Version = "look-" + (now ?? Look).ToString("MMddHH"),
        Now = now ?? Look,
        Looks = looks,
        Slices = slices,
        Policy = policy ?? Policy,
        Teacher = Floor,
    };

    private static WindowSlice Slice(string slice = "s", string? teacher = null, string version = "v1", int caught = 400) =>
        new("ml", slice, "tenant-a", new SliceTraffic(10_000, 3_000), version) { TeacherTierId = teacher, Caught = caught };

    private static WindowCloseState At(TrustState state, int passing = 0, params string[] slices)
    {
        var standings = (slices.Length == 0 ? ["s"] : slices)
            .ToDictionary(s => WindowCloseState.Key("ml", s), _ => new SliceStanding(state, Start, "v1", passing));
        return new WindowCloseState { Standings = standings, QualifiedTeachers = new Dictionary<string, bool> { ["llm"] = true } };
    }

    // Rechecks of one slice from `at` on, a minute apart: `disagreed` of them answered differently by the tier above, `missed` of
    // those on must-catch decisions.
    private static List<RecheckRecord> Rechecks(DateTimeOffset at, int count, int disagreed = 0, int missed = 0, string slice = "s")
        => [.. Enumerable.Range(0, count).Select(i => new RecheckRecord
        {
            DecisionId = $"ml-{slice}-{at:yyyyMMddHH}-{i}",
            TierId = "ml",
            SliceKey = slice,
            DecidedAt = at.AddMinutes(i),
            Probability = 1,
            Outcome = i < disagreed ? RecheckOutcome.Disagreed : RecheckOutcome.Agreed,
            UpperMustCatch = i < missed,
        })];

    private static WindowRecords Records(List<RecheckRecord> rechecks, List<PlantRecord>? plants = null) => new(rechecks, [], plants ?? []);

    private static List<PlantRecord> Plants(DateTimeOffset at, int caught, int missed)
        => [.. Enumerable.Range(0, caught + missed).Select(i => new PlantRecord
        {
            PlantId = $"llm-{at:yyyyMMddHH}-{i}",
            TierId = "llm",
            SliceKey = "s",
            JudgedAt = at.AddMinutes(i),
            TruthMustCatch = true,
            Outcome = i < caught ? PlantOutcome.Correct : PlantOutcome.Wrong,
            AnsweredMustCatch = i < caught,
        })];

    // A close at `Closed` of stable slices, each with a window of agreeing rechecks: the snapshot in force for the looks.
    private static WindowCloseResult ClosedStable(params string[] slices) => ClosedStable(Policy, slices);

    private static WindowCloseResult ClosedStable(ControllerPolicy policy, params string[] slices)
    {
        var names = slices.Length == 0 ? ["s"] : slices;
        var rechecks = names.SelectMany(s => Rechecks(Closed.AddDays(-3), 400, slice: s)).ToList();
        var result = WindowClose.Run(CloseInput([.. names.Select(s => Slice(s))], Closed, policy: policy), Records(rechecks), At(TrustState.Stable, 0, names));
        Assert.All(result.Step.Snapshot.Entries, e => Assert.Equal(TrustState.Stable, e.State));
        return result;
    }

    private static readonly string Key = WindowCloseState.Key("ml", "s");

    [Fact]
    public void ALookThatShowsAStableTierWorse_DemotesItAtOnce_AndPatchesOnlyItsEntry()
    {
        var closed = ClosedStable("s", "t");
        var running = Rechecks(Closed.AddHours(1), 300, disagreed: 60).Concat(Rechecks(Closed.AddHours(1), 300, slice: "t")).ToList();

        var look = WindowClose.Tighten(LookInput([Slice("s"), Slice("t")]), Records(running), closed.State, closed.Step.Snapshot);

        var moved = Assert.Single(look.Changed);
        Assert.Equal("s", moved.SliceKey);
        Assert.Equal(TrustState.Shadow, moved.Step.Standing.State);
        Assert.True(moved.Rollback);
        var snapshot = Assert.IsType<PolicySnapshot>(look.Snapshot);
        var inForce = closed.Step.Snapshot;
        Assert.Equal(LookInput([]).Version, snapshot.Version);
        Assert.Equal(inForce.IssuedAt, snapshot.IssuedAt);
        Assert.Equal(inForce.SoftExpiresAt, snapshot.SoftExpiresAt);
        Assert.Equal(inForce.HardExpiresAt, snapshot.HardExpiresAt);
        var patched = snapshot.Entries.Single(e => e.SliceKey == "s");
        Assert.Equal(TrustState.Shadow, patched.State);
        Assert.Null(patched.SampleRates);
        // The other slice's entry is the one in force, rate and all.
        Assert.Equal(inForce.Entries.Single(e => e.SliceKey == "t"), snapshot.Entries.Single(e => e.SliceKey == "t"));
        Assert.Equal(inForce.Entries.Select(e => e.SliceKey), snapshot.Entries.Select(e => e.SliceKey));

        Assert.Equal(TrustState.Shadow, look.State.Standings[Key].State);
        Assert.Equal(TrustState.Stable, look.State.Demotions[Key].Began.State);
        Assert.Equal((2, 1), (look.State.DeclaredLooks, look.State.LooksTaken));
        Assert.Empty(look.OverBudget);
    }

    [Fact]
    public async Task ThePatchedSnapshot_GivenToTheRouter_PutsTheDemotedTierInShadow()
    {
        var closed = ClosedStable();
        var look = WindowClose.Tighten(LookInput([Slice()]), Records(Rechecks(Closed.AddHours(1), 300, disagreed: 60)), closed.State, closed.Step.Snapshot);
        var ml = new Tier { Id = "ml", Kind = JudgeKind.Ml, Version = "v1", CostRank = 1 };
        var top = new Tier { Id = "person", Kind = JudgeKind.Human, Version = "p1", CostRank = 2 };
        var policy = SettlementPolicy.Categorical(new[] { "OK" }, Array.Empty<string>());

        async Task<StepOutcome> FirstStep(PolicySnapshot snapshot)
        {
            var router = new TieredRouter<string, string>(
                [Judge.Constant<string, string>(ml, "OK", 0.99), Judge.Constant<string, string>(top, "OK")],
                policy, SliceKey.From<string>("k", _ => "s"), id => id, () => snapshot, new TieredRouterOptions { Clock = () => Look });
            return (await router.RouteAsync("d-1")).Provenance.Path![0].Outcome;
        }

        Assert.NotEqual(StepOutcome.Shadowed, await FirstStep(closed.Step.Snapshot));
        Assert.Equal(StepOutcome.Shadowed, await FirstStep(look.Snapshot!));
    }

    [Fact]
    public void TwoLooksInOneWindow_DemandTheRollbackOnce_FromTheStandingTheWindowBeganWith_AndTheCloseCountsTheDemotionOnce()
    {
        var closed = ClosedStable();
        // One seen must-catch miss among many caught: a stable tier goes back to active, not to shadow — no rollback.
        var first = WindowClose.Tighten(LookInput([Slice()]), Records(Rechecks(Closed.AddHours(1), 300, disagreed: 1, missed: 1)),
            closed.State, closed.Step.Snapshot);
        var down = Assert.Single(first.Changed);
        Assert.Equal(TrustState.Active, down.Step.Standing.State);
        Assert.False(down.Rollback);
        Assert.Equal(0.3, first.Snapshot!.Entries.Single().SampleRates![Policy.Issue.PromiseKnob]);

        // The window gets worse: active to shadow, and the rollback is judged from stable — where the window began.
        var later = Closed.AddDays(2);
        var worse = Rechecks(Closed.AddHours(1), 300, disagreed: 1, missed: 1).Concat(Rechecks(Closed.AddDays(1), 300, disagreed: 90)).ToList();
        var second = WindowClose.Tighten(LookInput([Slice()], now: later), Records(worse), first.State, first.Snapshot);
        Assert.True(Assert.Single(second.Changed).Rollback);
        Assert.Equal(TrustState.Stable, second.State.Demotions[Key].Began.State);
        Assert.True(second.State.Demotions[Key].RolledBack);

        // Two looks were declared; a third is refused — the next judgement is the close.
        Assert.Throws<InvalidOperationException>(() =>
            WindowClose.Tighten(LookInput([Slice()], now: later.AddHours(1)), Records(worse), second.State, second.Snapshot!));
        // A close that declares fewer looks than the window took is refused too.
        var closeAt = Closed.AddDays(7);
        var learner = new LearnerWindow("ml", new RetrainPolicy { MinimumNewLabels = 100, MinimumInterval = TimeSpan.FromDays(1), OnStaleness = false },
            new RetrainSignals { NewLabels = 5 });
        Assert.Throws<ArgumentException>(() => WindowClose.Run(CloseInput([Slice()], closeAt, looks: 1, [learner]), Records(worse), second.State));

        // The close finds the slice already in shadow; the demotion of its window is still counted toward retraining, once.
        var close = WindowClose.Run(CloseInput([Slice()], closeAt, looks: 2, [learner]), Records(worse), second.State);
        var decision = Assert.Single(close.Retrains).Decision;
        Assert.True(decision.Start);
        Assert.Contains("demoted", decision.Reason, StringComparison.Ordinal);
        Assert.Empty(close.State.Demotions);
        Assert.Equal((0, 0), (close.State.DeclaredLooks, close.State.LooksTaken));
    }

    [Fact]
    public void ALookOnTheSameEvidenceAsTheClose_LeavesTheCloseNothingToTighten()
    {
        var closed = ClosedStable();
        var running = Rechecks(Closed.AddHours(1), 300, disagreed: 60);
        var look = WindowClose.Tighten(LookInput([Slice()]), Records(running), closed.State, closed.Step.Snapshot);
        Assert.Equal(TrustState.Shadow, look.State.Standings[Key].State);

        var close = WindowClose.Run(CloseInput([Slice()], Closed.AddDays(7), looks: 2), Records(running), look.State);
        var outcome = Assert.Single(close.Step.Slices);
        Assert.Equal(TrustState.Shadow, outcome.Step.From);
        Assert.False(RollbackRule.Demands(look.State.Standings[Key], outcome.Step));
    }

    [Fact]
    public void AReleaseAwaitingApproval_IsWithdrawnWhenALookDemotesTheSlice()
    {
        // An active tier one passing window from stable: the close puts its release in front of a person.
        var next = WindowClose.Run(CloseInput([Slice()], Closed), Records(Rechecks(Closed.AddDays(-3), 400)), At(TrustState.Active, passing: 1));
        var toStable = Assert.Single(next.Step.AwaitingApproval);
        Assert.Equal(TrustState.Stable, toStable.Step.To);

        var look = WindowClose.Tighten(LookInput([Slice()]), Records(Rechecks(Closed.AddHours(1), 300, disagreed: 60)), next.State, next.Step.Snapshot);

        Assert.Equal(TrustState.Shadow, look.State.Standings[Key].State);
        Assert.Empty(look.State.Calls);
        Assert.Throws<InvalidOperationException>(() => look.State.Approve(toStable));
    }

    [Fact]
    public void AThinRunningCell_WithOneSeenMissAndFewCaught_IsDemotedToShadow_AsTheCloseWouldOnTheSameEvidence()
    {
        // One miss at recheck probability 1 is counted exactly: its miss-rate lower bound is 1/(1 + 10) at any confidence, over the 2% limit.
        var closed = ClosedStable();
        var running = Rechecks(Closed.AddHours(1), 20, disagreed: 1, missed: 1);

        var look = WindowClose.Tighten(LookInput([Slice(caught: 10)]), Records(running), closed.State, closed.Step.Snapshot);
        var step = Assert.Single(look.Changed).Step;
        Assert.Equal(TrustState.Shadow, step.To);
        Assert.Contains("must-catch miss rate", step.Reason, StringComparison.Ordinal);

        var close = WindowClose.Run(CloseInput([Slice(caught: 10)], Closed.AddDays(7)), Records(running), closed.State);
        Assert.Equal(TrustState.Shadow, Assert.Single(close.Step.Slices).Step.To);
    }

    [Fact]
    public void EvidenceThatTightensAtTheFixedConfidence_ButNotAtTheConfidenceOfAllTheLooks_TightensNeitherALookNorTheClose()
    {
        const int looks = 2;
        var perLook = TrustLedger.ConfidenceForLooks(looks + 1);
        var standing = new SliceStanding(TrustState.Stable, Start, "v1");
        var signals = new LiveSignals("v1", false, false);
        bool Tightens(int disagreed, double confidence)
        {
            var cell = TrustLedger.Compute(Rechecks(Closed.AddHours(1), 400, disagreed), "ml", "s", Closed, Look, 400, confidence);
            return TrustLifecycle.Tighten(standing, cell, signals, Policy.Lifecycle, Look).Standing != standing;
        }
        var between = Enumerable.Range(1, 60).First(d => Tightens(d, TrustLedger.DefaultConfidence) && !Tightens(d, perLook));
        var running = Rechecks(Closed.AddHours(1), 400, between);

        var closed = ClosedStable();
        var look = WindowClose.Tighten(LookInput([Slice()], looks), Records(running), closed.State, closed.Step.Snapshot);
        Assert.Empty(look.Changed);
        Assert.Null(look.Snapshot);

        var closeAt = Closed.AddDays(7);
        Assert.Equal(TrustState.Stable, Assert.Single(WindowClose.Run(CloseInput([Slice()], closeAt, looks), Records(running), look.State).Step.Slices).Step.To);
        // Without the looks the same close tightens: the looks cost the close some power, as the design says.
        Assert.NotEqual(TrustState.Stable, Assert.Single(WindowClose.Run(CloseInput([Slice()], closeAt), Records(running), closed.State).Step.Slices).Step.To);
    }

    [Fact]
    public void TheLooks_LeaveTheReleaseTestOnItsFixedSampleCell()
    {
        var running = Rechecks(Closed.AddDays(-3), 400);
        var plain = WindowClose.Run(CloseInput([Slice()], Closed), Records(running), At(TrustState.Shadow));
        var looked = WindowClose.Run(CloseInput([Slice()], Closed, looks: 3), Records(running), At(TrustState.Shadow));

        Assert.Equal(plain.Step.Slices.Single().Step, looked.Step.Slices.Single().Step);
        Assert.True(looked.Step.Slices.Single().Step.AwaitsApproval);
    }

    [Fact]
    public void ANewTierVersionBetweenCloses_IsLeftToTheClose()
    {
        // The rechecks carry no version: the running window cannot tell v1's from v2's, so the look does not judge the slice.
        var closed = ClosedStable();
        var running = Records(Rechecks(Closed.AddHours(1), 300, disagreed: 60));
        var look = WindowClose.Tighten(LookInput([Slice(version: "v2")]), running, closed.State, closed.Step.Snapshot);

        Assert.Empty(look.Changed);
        Assert.Contains("judged at the close", Assert.Single(look.Slices).Step.Reason, StringComparison.Ordinal);
        Assert.Null(look.Snapshot);
        Assert.Empty(look.State.Demotions);

        var close = WindowClose.Run(CloseInput([Slice(version: "v2")], Closed.AddDays(7), looks: 2), running, look.State);
        Assert.Equal(("v2", TrustState.Shadow), (close.State.Standings[Key].TierVersion, close.State.Standings[Key].State));
    }

    [Fact]
    public void ATeacherShownUnqualifiedBetweenCloses_TightensTheStableTierItTaught_AndLeavesItsQualificationToTheClose()
    {
        var closed = ClosedStable();
        var look = WindowClose.Tighten(LookInput([Slice(teacher: "llm")]),
            Records(Rechecks(Closed.AddHours(1), 300), Plants(Closed.AddHours(1), caught: 0, missed: 20)), closed.State, closed.Step.Snapshot);

        Assert.Equal(["llm"], look.DisqualifiedTeachers);
        Assert.Equal(TrustState.Active, Assert.Single(look.Changed).Step.Standing.State);
        Assert.Equal(closed.State.QualifiedTeachers, look.State.QualifiedTeachers);
    }

    [Fact]
    public void ALookIsDeclared_AndASliceNotYetClosedIsNotJudged()
    {
        var closed = ClosedStable();
        var running = Records(Rechecks(Closed.AddHours(1), 300, disagreed: 60, slice: "new"));
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowClose.Tighten(LookInput([Slice()], looks: 0), running, closed.State, closed.Step.Snapshot));
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowClose.Tighten(LookInput([Slice()], now: Closed), running, closed.State, closed.Step.Snapshot));

        var look = WindowClose.Tighten(LookInput([Slice("new")]), running, closed.State, closed.Step.Snapshot);
        Assert.Empty(look.Slices);
        Assert.Null(look.Snapshot);
        // A later look of the same window declares the same number.
        Assert.Throws<ArgumentException>(() => WindowClose.Tighten(LookInput([Slice()], looks: 3), running, look.State, closed.Step.Snapshot));
    }

    [Fact]
    public void AStateKeptBeforeLooksBetweenCloses_LoadsWithNoneTaken()
    {
        var kept = JsonSerializer.Deserialize<WindowCloseState>("""{"Standings":{},"QualifiedTeachers":{},"Calls":{}}""")!;
        Assert.Empty(kept.Demotions);
        Assert.Equal((0, 0), (kept.DeclaredLooks, kept.LooksTaken));
        var roundTrip = JsonSerializer.Deserialize<WindowCloseState>(JsonSerializer.Serialize(ClosedStable().State with
        {
            Demotions = new Dictionary<string, PendingDemotion> { [Key] = new(new SliceStanding(TrustState.Stable, Start, "v1"), true) },
            DeclaredLooks = 2,
            LooksTaken = 1,
        }))!;
        Assert.Null(kept.ClosedAt);
        Assert.Equal(Closed, roundTrip.ClosedAt);
        Assert.True(roundTrip.Demotions[Key].RolledBack);
        Assert.Equal((2, 1), (roundTrip.DeclaredLooks, roundTrip.LooksTaken));
    }

    [Fact]
    public void ALookAgainstAnOlderSnapshot_IsRefused_RatherThanHandingBackAStateTheSliceHasLeft()
    {
        var closed = ClosedStable("s", "t");
        var first = WindowClose.Tighten(LookInput([Slice("s"), Slice("t")]),
            Records([.. Rechecks(Closed.AddHours(1), 300, disagreed: 60), .. Rechecks(Closed.AddHours(1), 300, slice: "t")]), closed.State, closed.Step.Snapshot);
        Assert.Equal(TrustState.Shadow, first.State.Standings[Key].State);

        var worseT = Records([.. Rechecks(Closed.AddHours(1), 300, disagreed: 60), .. Rechecks(Closed.AddHours(1), 300, disagreed: 60, slice: "t")]);
        var later = LookInput([Slice("s"), Slice("t")], now: Closed.AddDays(1));
        Assert.Throws<ArgumentException>(() => WindowClose.Tighten(later, worseT, first.State, closed.Step.Snapshot));
        var second = WindowClose.Tighten(later, worseT, first.State, first.Snapshot!);
        Assert.All(second.Snapshot!.Entries, e => Assert.Equal(TrustState.Shadow, e.State));
    }

    [Fact]
    public void TheLooksAndTheClose_JudgeOneWindow_FromTheLastClose()
    {
        // No close yet: nothing to look between.
        var never = At(TrustState.Stable);
        Assert.Throws<InvalidOperationException>(() =>
            WindowClose.Tighten(LookInput([Slice()]), Records([]), never, ClosedStable().Step.Snapshot));

        var closed = ClosedStable();
        Assert.Equal(Closed, closed.State.ClosedAt);
        var running = Records(Rechecks(Closed.AddHours(1), 300));
        var look = WindowClose.Tighten(LookInput([Slice()]), running, closed.State, closed.Step.Snapshot);
        // A close whose window does not start where the looks' did is refused; one that does is taken, and starts the next window.
        Assert.Throws<ArgumentException>(() => WindowClose.Run(CloseInput([Slice()], Closed.AddDays(8), looks: 2), running, look.State));
        var close = WindowClose.Run(CloseInput([Slice()], Closed.AddDays(7), looks: 2), running, look.State);
        Assert.Equal(Closed.AddDays(7), close.State.ClosedAt);
    }

    [Fact]
    public void ALookThatPutsAStableTierBackToTheActiveRate_SaysWhichPoolItTakesPastItsBudget()
    {
        var tight = Policy with { PoolBudgets = new Dictionary<string, double> { ["tenant-a"] = 2_000 } };
        var closed = ClosedStable(tight);
        var look = WindowClose.Tighten(LookInput([Slice()], policy: tight), Records(Rechecks(Closed.AddHours(1), 300, disagreed: 1, missed: 1)),
            closed.State, closed.Step.Snapshot);

        Assert.Equal(TrustState.Active, Assert.Single(look.Changed).Step.Standing.State);
        // The active rate over the slice's decisions: 0.3 × 10,000 = 3,000 rechecks a window, 1,000 past the pool's 2,000.
        Assert.Equal(1_000, look.OverBudget["tenant-a"], 6);
        Assert.Equal(0.3, look.Snapshot!.Entries.Single().SampleRates![tight.Issue.PromiseKnob]);
    }

    [Fact]
    public async Task TheCloser_LooksAtTheRunningWindowInTheStores_AndKeepsTheState()
    {
        var closed = ClosedStable();
        var rechecks = new InMemoryRecheckStore();
        foreach (var r in Rechecks(Closed.AddHours(1), 300))
            await rechecks.AppendAsync(r);
        // A recheck from before the snapshot in force is the closed window's, not the running one's.
        foreach (var r in Rechecks(Closed.AddDays(-1), 300, disagreed: 300))
            await rechecks.AppendAsync(r);
        var state = new InMemoryWindowCloseState();
        await state.SaveAsync(closed.State);

        var look = await new WindowCloser(rechecks, new InMemoryPlantStore(), state).TightenAsync(LookInput([Slice()]), closed.Step.Snapshot);

        Assert.Empty(look.Changed);
        Assert.Equal(1, (await state.LoadAsync()).LooksTaken);
    }
}
