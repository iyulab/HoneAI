using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HoneAI.Learning;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

public class WindowCloseTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Start.AddDays(14);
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

    private static WindowCloseInput Input(IReadOnlyList<WindowSlice> slices, IReadOnlyList<LearnerWindow>? learners = null, TeacherPolicy? teacher = null) => new()
    {
        Version = "s-1",
        Now = Now,
        Window = Window,
        Slices = slices,
        Policy = Policy,
        Teacher = teacher ?? Floor,
        Learners = learners ?? [],
    };

    // The close so many weeks after Input's: a window is closed once.
    private static WindowCloseInput Later(WindowCloseInput input, int weeks) => input with { Now = Now + weeks * Window };

    private static List<RecheckRecord> AgreeingLater(int weeks) => Agreeing(at: (Now + weeks * Window).AddDays(-3));

    private static WindowSlice Slice(string tier = "ml", string slice = "s", string? teacher = null, string version = "v1", bool drifted = false) =>
        new(tier, slice, "tenant-a", new SliceTraffic(10_000, 3_000), version) { TeacherTierId = teacher, Caught = 400, Drifted = drifted };

    private static WindowCloseState At(TrustState state, string version = "v1", int passing = 0, string tier = "ml", string slice = "s", bool? teacherQualified = null, string teacher = "llm")
    {
        var qualified = new Dictionary<string, bool>();
        if (teacherQualified is { } q)
            qualified[teacher] = q;
        return new WindowCloseState
        {
            Standings = new Dictionary<string, SliceStanding> { [WindowCloseState.Key(tier, slice)] = new(state, Start, version, passing) },
            QualifiedTeachers = qualified,
        };
    }

    // 400 agreeing rechecks inside the closed window: enough effective sample, agreement near 1, no misses.
    private static List<RecheckRecord> Agreeing(string tier = "ml", string slice = "s", string? checkedBy = null, string? checkedByVersion = null, DateTimeOffset? at = null, int count = 400)
        => [.. Enumerable.Range(0, count).Select(i => new RecheckRecord
        {
            DecisionId = $"{tier}-{slice}-{(at ?? Now.AddDays(-3)):yyyyMMdd}-{i}",
            TierId = tier,
            SliceKey = slice,
            DecidedAt = (at ?? Now.AddDays(-3)).AddMinutes(i),
            Probability = 1,
            Outcome = RecheckOutcome.Agreed,
            CheckedBy = checkedBy,
            CheckedByVersion = checkedByVersion,
        })];

    private static List<PlantRecord> Plants(string teacher, int caught, int missed, string? version = null)
        => [.. Enumerable.Range(0, caught + missed).Select(i => new PlantRecord
        {
            PlantId = $"{teacher}-{i}",
            TierId = teacher,
            SliceKey = "s",
            JudgedAt = Now.AddDays(-2).AddMinutes(i),
            TruthMustCatch = true,
            Outcome = i < caught ? PlantOutcome.Correct : PlantOutcome.Wrong,
            AnsweredMustCatch = i < caught,
            TierVersion = version,
        })];

    private static WindowRecords Records(List<RecheckRecord> now, List<RecheckRecord>? previous = null, List<PlantRecord>? plants = null)
        => new(now, previous ?? [], plants ?? []);

    private static readonly string Key = WindowCloseState.Key("ml", "s");

    [Fact]
    public void AReleaseWaitsForAPerson_AndTheKeptStandingIsTheCommittedOne()
    {
        var result = WindowClose.Run(Input([Slice()]), Records(Agreeing()), At(TrustState.Shadow));

        var outcome = Assert.Single(result.Step.Slices);
        Assert.True(outcome.Step.AwaitsApproval);
        Assert.Equal(TrustState.Active, outcome.Step.Standing.State);
        Assert.Equal(["s"], result.Step.AwaitingApproval.Select(s => s.SliceKey));
        // Nothing is released on the driver's say-so: the snapshot and the kept state still say shadow.
        Assert.Equal(TrustState.Shadow, result.Step.Snapshot.Entries.Single().State);
        Assert.Equal(TrustState.Shadow, result.State.Standings[Key].State);
    }

    [Fact]
    public void AReleaseAlreadyPutForward_IsNotAskedTwice_ButStaysJudged()
    {
        var first = WindowClose.Run(Input([Slice()]), Records(Agreeing()), At(TrustState.Shadow));
        Assert.Equal(["s"], first.ToAsk.Select(o => o.SliceKey));

        // The next close judges the same release from the same standing: still awaiting, no longer a new question.
        var second = WindowClose.Run(Later(Input([Slice()]), 1), Records(AgreeingLater(1)), first.State);
        Assert.Equal(["s"], second.Step.AwaitingApproval.Select(o => o.SliceKey));
        Assert.Empty(second.ToAsk);
        Assert.Equal(first.State.Calls, second.State.Calls);
    }

    [Fact]
    public void ADeclinedRelease_StaysDeclinedWhileTheEvidenceProposesIt_AndIsAskedAgainOnceTheEvidenceLetsItGo()
    {
        var first = WindowClose.Run(Input([Slice()]), Records(Agreeing()), At(TrustState.Shadow));
        var declined = first.State.Reject(Assert.Single(first.Step.AwaitingApproval));
        Assert.True(declined.Calls[Key].Declined);
        Assert.Equal(TrustState.Shadow, declined.Standings[Key].State);

        var again = WindowClose.Run(Later(Input([Slice()]), 1), Records(AgreeingLater(1)), declined);
        Assert.Empty(again.ToAsk);
        Assert.True(again.State.Calls[Key].Declined);

        // A window with too little to judge by proposes nothing; the declined release is forgotten, so its return is a new question.
        var quiet = WindowClose.Run(Later(Input([Slice()]), 2), Records([]), again.State);
        Assert.Empty(quiet.Step.AwaitingApproval);
        Assert.Empty(quiet.State.Calls);
        var back = WindowClose.Run(Later(Input([Slice()]), 3), Records(AgreeingLater(3)), quiet.State);
        Assert.Equal(["s"], back.ToAsk.Select(o => o.SliceKey));
        Assert.False(back.State.Calls[Key].Declined);
    }

    [Fact]
    public void ARejection_IsRefusedOnTheTermsOfAnApproval_AndAnApprovalClearsTheCall()
    {
        var result = WindowClose.Run(Input([Slice()]), Records(Agreeing()), At(TrustState.Shadow));
        var waiting = Assert.Single(result.Step.AwaitingApproval);

        var quiet = WindowClose.Run(Input([Slice()]), Records(Agreeing()), At(TrustState.Stable));
        Assert.Throws<ArgumentException>(() => quiet.State.Reject(Assert.Single(quiet.Step.Slices)));
        var moved = result.State with { Standings = new Dictionary<string, SliceStanding> { [Key] = new(TrustState.Shadow, Now, "v2") } };
        Assert.Throws<InvalidOperationException>(() => moved.Reject(waiting));

        Assert.Empty(result.State.Approve(waiting).Calls);
    }

    [Fact]
    public void AFrozenSlice_HoldsItsStanding_AndDroppingTheFreezeLetsTheReleaseBeAsked()
    {
        var frozen = Slice() with { Freeze = new SliceFreeze("person", Now.AddDays(-1), "held while the tier is rebuilt") };
        var held = WindowClose.Run(Input([frozen]), Records(Agreeing()), At(TrustState.Shadow));
        Assert.Empty(held.Step.AwaitingApproval);
        Assert.Empty(held.ToAsk);
        Assert.Equal(TrustState.Shadow, held.State.Standings[Key].State);

        var freed = WindowClose.Run(Later(Input([Slice()]), 1), Records(AgreeingLater(1)), held.State);
        Assert.Equal(["s"], freed.ToAsk.Select(o => o.SliceKey));
    }

    [Fact]
    public void ANewSliceStartsInShadow_AndTheStateRemembersIt()
    {
        var result = WindowClose.Run(Input([Slice()]), Records(Agreeing()), WindowCloseState.Empty);

        Assert.Equal(TrustState.Shadow, result.State.Standings[Key].State);
        Assert.Equal(Now, result.State.Standings[Key].Since);
        Assert.Empty(result.Step.AwaitingApproval);
    }

    [Fact]
    public void TheSameEvidenceStateAndInputs_GiveTheSameClose()
    {
        var learner = new LearnerWindow("ml", new RetrainPolicy { MinimumNewLabels = 100, MinimumInterval = TimeSpan.FromDays(1) }, new RetrainSignals { NewLabels = 120 });
        string Run() => JsonSerializer.Serialize(WindowClose.Run(Input([Slice(teacher: "llm")], [learner]),
            Records(Agreeing(), plants: Plants("llm", 60, 0)), At(TrustState.Shadow)));

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void ATeacherShownUnqualified_TightensTheStableTierItTaught()
    {
        var result = WindowClose.Run(Input([Slice(teacher: "llm")]), Records(Agreeing(), plants: Plants("llm", caught: 0, missed: 20)), At(TrustState.Stable, teacherQualified: true));

        var teacher = Assert.Single(result.Teachers);
        Assert.True(teacher.Disqualified);
        Assert.False(teacher.Qualified);
        var outcome = Assert.Single(result.Step.Slices);
        Assert.Equal(TrustState.Active, outcome.Step.Standing.State);
        Assert.Contains("unqualified", outcome.Step.Reason, StringComparison.Ordinal);
        Assert.False(result.State.QualifiedTeachers["llm"]);
    }

    [Fact]
    public void ATeacherOnTheLine_KeepsItsQualification_UntilItsBoundIsUnderTheFloorLessTheMargin()
    {
        var plants = Plants("llm", caught: 29, missed: 1);
        var cell = TeacherLedger.Compute(plants, "llm", Now - Window, Now);
        var floor = new TeacherPolicy { MinimumRecall = Math.Round(cell.RecallLower!.Value + 0.02, 3), Margin = 0.05 };
        Assert.True(cell.RecallLower < floor.MinimumRecall && cell.RecallLower >= floor.MinimumRecall - floor.Margin);

        var wasQualified = WindowClose.Run(Input([Slice(teacher: "llm")], teacher: floor), Records(Agreeing(), plants: plants), At(TrustState.Active, teacherQualified: true));
        var wasNot = WindowClose.Run(Input([Slice(teacher: "llm")], teacher: floor), Records(Agreeing(), plants: plants), At(TrustState.Active, teacherQualified: false));

        Assert.True(Assert.Single(wasQualified.Teachers).Qualified);
        Assert.False(Assert.Single(wasNot.Teachers).Qualified);
        Assert.False(Assert.Single(wasQualified.Teachers).Disqualified);
    }

    [Fact]
    public void ANewTeacherVersion_IsReadFromTheRecords_AndTightensAStableTier()
    {
        var before = Agreeing(checkedBy: "llm", checkedByVersion: "t1", at: Now.AddDays(-10));
        var now = Agreeing(checkedBy: "llm", checkedByVersion: "t2");

        var result = WindowClose.Run(Input([Slice(teacher: "llm")]), Records(now, before, Plants("llm", 60, 0)), At(TrustState.Stable, teacherQualified: true));

        var outcome = Assert.Single(result.Step.Slices);
        Assert.Equal(TrustState.Active, outcome.Step.Standing.State);
        Assert.Contains("new version", outcome.Step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ADemotionWithinAVersion_CountsTowardRetraining_ButARestartOnANewVersionDoesNot()
    {
        var policy = new RetrainPolicy { MinimumNewLabels = 100, MinimumInterval = TimeSpan.FromDays(1), OnStaleness = false };
        var signals = new RetrainSignals { NewLabels = 5 };

        // Stable on v1, drifted, still v1: tightened to active — a demotion, and the model has 5 new labels.
        var demoted = WindowClose.Run(Input([Slice(drifted: true)], [new LearnerWindow("ml", policy, signals)]), Records(Agreeing()), At(TrustState.Stable));
        var decision = Assert.Single(demoted.Retrains).Decision;
        Assert.True(decision.Start);
        Assert.Contains("demoted", decision.Reason, StringComparison.Ordinal);

        // Stable on v1, the tier is now v2: its standing starts over, which is not the ledger finding it worse.
        var restarted = WindowClose.Run(Input([Slice(version: "v2")], [new LearnerWindow("ml", policy, signals)]), Records(Agreeing()), At(TrustState.Stable));
        Assert.Equal(TrustState.Shadow, restarted.Step.Slices.Single().Step.Standing.State);
        Assert.False(Assert.Single(restarted.Retrains).Decision.Start);
    }

    [Fact]
    public void ARunInFlight_IsNeverStartedTwice_WhateverTheWindowSays()
    {
        var policy = new RetrainPolicy { MinimumNewLabels = 100, MinimumInterval = TimeSpan.FromDays(1) };
        var result = WindowClose.Run(Input([Slice(drifted: true)], [new LearnerWindow("ml", policy, new RetrainSignals { NewLabels = 500, RunInFlight = true })]),
            Records(Agreeing()), At(TrustState.Stable));

        Assert.False(Assert.Single(result.Retrains).Decision.Start);
    }

    [Fact]
    public async Task TheCloser_ReadsTheStores_KeepsTheState_AndTheNextCloseStartsFromIt()
    {
        var rechecks = new InMemoryRecheckStore();
        var plants = new InMemoryPlantStore();
        var state = new InMemoryWindowCloseState();
        foreach (var r in Agreeing())
            await rechecks.AppendAsync(r);
        foreach (var p in Plants("llm", 60, 0))
            await plants.AppendAsync(p);
        await state.SaveAsync(At(TrustState.Shadow));

        var closer = new WindowCloser(rechecks, plants, state);
        var result = await closer.CloseAsync(Input([Slice(teacher: "llm")]));

        Assert.True(Assert.Single(result.Step.Slices).Step.AwaitsApproval);
        Assert.True(Assert.Single(result.Teachers).Qualified);
        var kept = await state.LoadAsync();
        Assert.Equal(TrustState.Shadow, kept.Standings[Key].State);
        Assert.True(kept.QualifiedTeachers["llm"]);

        // The person approves; the caller commits the release; the next window judges from there.
        var approved = result.Step.Slices.Single().Step.Standing;
        await state.SaveAsync(kept with { Standings = new Dictionary<string, SliceStanding> { [Key] = approved } });
        var next = await closer.CloseAsync(Later(Input([Slice(teacher: "llm")]), 1) with { Version = "s-2" });
        Assert.Equal(TrustState.Active, (await state.LoadAsync()).Standings[Key].State);
        Assert.Equal("s-2", next.Step.Snapshot.Version);
    }

    [Fact]
    public void AnApproval_KeepsTheStandingTheReleaseWouldBecome_AndRefusesWhatIsNotWaitingOrIsOutOfDate()
    {
        var result = WindowClose.Run(Input([Slice()]), Records(Agreeing()), At(TrustState.Shadow));
        var waiting = Assert.Single(result.Step.AwaitingApproval);

        var approved = result.State.Approve(waiting);
        Assert.Equal(TrustState.Active, approved.Standings[Key].State);

        // The same approval twice: the slice is no longer where the release was judged from.
        Assert.Throws<InvalidOperationException>(() => approved.Approve(waiting));
        // A tightening or a quiet slice has nothing waiting.
        var quiet = WindowClose.Run(Input([Slice()]), Records(Agreeing()), At(TrustState.Stable));
        Assert.Throws<ArgumentException>(() => quiet.State.Approve(Assert.Single(quiet.Step.Slices)));
        // An approval of one close cannot be committed on a state another close moved.
        var moved = result.State with { Standings = new Dictionary<string, SliceStanding> { [Key] = new(TrustState.Shadow, Now, "v2") } };
        Assert.Throws<InvalidOperationException>(() => moved.Approve(waiting));
    }

    [Fact]
    public void ATeacherAtTwoVersionsInOneClose_IsRefused()
    {
        var slices = new[] { Slice(slice: "a", teacher: "llm") with { TeacherVersion = "t1" }, Slice(slice: "b", teacher: "llm") with { TeacherVersion = "t2" } };
        Assert.Throws<ArgumentException>(() => WindowClose.Run(Input(slices), Records([]), WindowCloseState.Empty));
    }

    [Fact]
    public void ACloseOfWorkDeclaredToHaveNothingToCatch_PutsTheReleaseForward_AndTheSnapshotRecordsTheDeclaration()
    {
        var slice = Slice() with { Caught = 0, Traffic = new SliceTraffic(10_000, 0) };
        var records = new WindowRecords(Agreeing(), [], []);
        var input = Input([slice]);
        var declared = input with
        {
            Policy = Policy with { Lifecycle = Policy.Lifecycle with { Targets = Policy.Lifecycle.Targets with { NothingMustBeCaught = true } } },
        };

        var silent = WindowClose.Run(input, records, At(TrustState.Shadow));
        Assert.Empty(silent.ToAsk);
        Assert.False(silent.Step.Snapshot.NothingMustBeCaught);

        var closed = WindowClose.Run(declared, records, At(TrustState.Shadow));
        Assert.Equal(TrustState.Active, Assert.Single(closed.ToAsk).Step.To);
        Assert.True(closed.Step.Snapshot.NothingMustBeCaught);
    }

    [Fact]
    public void ASliceWithItsOwnRules_IsJudgedByThem_AndItsNeighbourByTheCloses()
    {
        // 100 agreeing rechecks: under the close's 300, over the 50 the middle tier's slice asks for.
        var fewer = Policy.Lifecycle with
        {
            MinimumEffectiveSample = 50,
            Targets = Policy.Lifecycle.Targets with { Agreement = 0.9 },
        };
        var slices = new[]
        {
            Slice("low"),
            Slice("middle") with { Lifecycle = fewer },
        };
        var state = At(TrustState.Shadow, tier: "low") with
        {
            Standings = new Dictionary<string, SliceStanding>
            {
                [WindowCloseState.Key("low", "s")] = new(TrustState.Shadow, Start, "v1"),
                [WindowCloseState.Key("middle", "s")] = new(TrustState.Shadow, Start, "v1"),
            },
        };

        var closed = WindowClose.Run(Input(slices), Records([.. Agreeing("low", count: 100), .. Agreeing("middle", count: 100)]), state);

        Assert.Equal(["middle"], closed.ToAsk.Select(o => o.TierId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASlicesOwnRules_CannotSayTheWorkHasNothingToCatch_NorThatItHas(bool own)
    {
        LifecyclePolicy Saying(bool nothing) => Policy.Lifecycle with { Targets = Policy.Lifecycle.Targets with { NothingMustBeCaught = nothing } };
        var slice = Slice() with { Lifecycle = Saying(own) };
        var policy = Policy with { Lifecycle = Saying(!own) };

        Assert.Throws<ArgumentException>(() => WindowClose.Run(Input([slice]) with { Policy = policy }, Records(Agreeing()), At(TrustState.Shadow)));

        var state = At(TrustState.Active) with { ClosedAt = Now };
        var inForce = WindowClose.Run(Input([Slice()]), Records([]), At(TrustState.Active)).Step.Snapshot;
        Assert.Throws<ArgumentException>(() => WindowClose.Tighten(
            new WindowTightenInput { Version = "s-2", Now = Now.AddDays(1), Looks = 1, Slices = [slice], Policy = policy, Teacher = Floor },
            Records([]), state, inForce));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ADecisionAMiddleTierAndTheTeacherBothJudged_IsTheTeachers_WhicheverWasKeptFirst(bool middleFirst, bool onFile)
    {
        var path = Path.Combine(Path.GetTempPath(), $"honeai-two-checkers-{Guid.NewGuid():N}.jsonl");
        try
        {
            IRecheckStore store = onFile ? new JsonlRecheckStore(path) : new InMemoryRecheckStore();
            // The middle tier shares the lower one's mistakes: it agrees where the teacher does not, in 200 of 400.
            var middle = Agreeing(checkedBy: "middle");
            var teacher = Agreeing(checkedBy: "record").Select((r, i) => i % 2 == 0 ? r with { Outcome = RecheckOutcome.Disagreed } : r).ToList();
            foreach (var record in middleFirst ? [.. middle, .. teacher] : teacher.Concat(middle))
                Assert.True(await store.AppendAsync(record));
            Assert.False(await store.AppendAsync(teacher[0]));   // a redelivery

            var states = new InMemoryWindowCloseState();
            await states.SaveAsync(At(TrustState.Active, teacherQualified: true, teacher: "record"));
            var plants = new InMemoryPlantStore();
            foreach (var plant in Plants("record", caught: 100, missed: 0))
                await plants.AppendAsync(plant);
            var closed = await new WindowCloser(store, plants, states).CloseAsync(Input([Slice(teacher: "record")]));

            Assert.Empty(closed.CheckedByOthers);
            var cell = TrustLedger.Compute(TrustLedger.OnePerDecision([.. middle, .. teacher], "record"), "ml", "s", Now - Window, Now);
            Assert.Equal((400, 0.5), (cell.Rechecks, cell.Agreement));
            Assert.Equal(TrustState.Shadow, Assert.Single(closed.Step.Slices).Committed.State);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ADecisionTwoTiersJudged_CountsOnce_WhereNoTeacherIsNamed()
    {
        var both = Agreeing(checkedBy: "middle").Concat(Agreeing(checkedBy: "record")).ToList();

        Assert.Equal(400, TrustLedger.Compute(both, "ml", "s", Now - Window, Now).Rechecks);
        // Records of one checker are the caller's, whatever their ids.
        var same = Agreeing(checkedBy: "record").Take(3).ToList();
        Assert.Equal(6, TrustLedger.OnePerDecision([.. same, .. same], "record").Count);
    }

    [Fact]
    public void WhereNothingMustBeCaught_ANamedTeacherNeedsNoPlants_AndItsRechecksAloneRelease()
    {
        var policy = Policy with { Lifecycle = Policy.Lifecycle with { Targets = Policy.Lifecycle.Targets with { NothingMustBeCaught = true } } };
        var slice = Slice(teacher: "record") with { Caught = 0 };
        WindowCloseResult Close(List<RecheckRecord> rechecks, List<PlantRecord>? plants = null)
            => WindowClose.Run(Input([slice]) with { Policy = policy }, Records(rechecks, plants: plants), At(TrustState.Shadow));

        Assert.Equal(TrustState.Active, Assert.Single(Close(Agreeing(checkedBy: "record")).ToAsk).Step.Standing.State);

        var byTheMiddle = Close(Agreeing(checkedBy: "middle"));
        Assert.Empty(byTheMiddle.ToAsk);
        Assert.Equal(400, Assert.Single(byTheMiddle.CheckedByOthers).ByTier["middle"]);

        // A teacher whose plants show it bad does not teach here either.
        Assert.Empty(Close(Agreeing(checkedBy: "record"), Plants("record", caught: 10, missed: 90)).ToAsk);
    }

    [Fact]
    public void RechecksJudgedByATierThatIsNotTheDeclaredTeacher_AreReported_AndDoNotRelease()
    {
        var slice = Slice(teacher: "record");
        var plants = Plants("record", caught: 100, missed: 0);
        List<RecheckRecord> byTeacher = Agreeing(checkedBy: "record");
        List<RecheckRecord> mixed = [.. byTeacher.Select((r, i) => i < 50 ? r with { CheckedBy = "middle" } : i < 60 ? r with { CheckedBy = null } : r)];
        // Outside the window, unanswered or not blind: none of them is a judgement the ledger counts.
        mixed.AddRange(Agreeing(checkedBy: "middle", at: Start, count: 5));
        mixed.Add(byTeacher[0] with { DecisionId = "failed", CheckedBy = "middle", Outcome = RecheckOutcome.UpperFailed });
        mixed.Add(byTeacher[0] with { DecisionId = "seen", CheckedBy = "middle", Blind = false });
        var state = At(TrustState.Shadow, teacherQualified: true, teacher: "record");

        var clean = WindowClose.Run(Input([slice]), Records(byTeacher, plants: plants), state);
        Assert.Empty(clean.CheckedByOthers);

        var closed = WindowClose.Run(Input([slice]), Records(mixed, plants: plants), state);
        var others = Assert.Single(closed.CheckedByOthers);
        Assert.Equal(("ml", "s", "record", 400, 10), (others.TierId, others.SliceKey, others.TeacherTierId, others.Judged, others.Unnamed));
        Assert.Equal(new KeyValuePair<string, int>("middle", 50), Assert.Single(others.ByTier));
        // The teacher's own (and the unnamed) are enough here; the same window without them releases nothing, however many agree.
        Assert.Equal(clean.ToAsk.Select(o => o.Step.To), closed.ToAsk.Select(o => o.Step.To));
        var onlyOthers = WindowClose.Run(Input([slice]), Records(Agreeing(checkedBy: "middle"), plants: plants), state);
        Assert.Empty(onlyOthers.ToAsk);
        Assert.Contains("effective sample 0", Assert.Single(onlyOthers.Step.Slices).Step.Reason);

        // Disagreement with any tier above still tightens a tier that settles.
        var disagreeing = Agreeing(checkedBy: "middle").Select(r => r with { Outcome = RecheckOutcome.Disagreed }).ToList();
        var down = WindowClose.Run(Input([slice]), Records(disagreeing, plants: plants), At(TrustState.Active, teacherQualified: true, teacher: "record"));
        Assert.Equal(TrustState.Shadow, Assert.Single(down.Step.Slices).Committed.State);

        // A slice that declares no teacher has nobody to be other than.
        Assert.Empty(WindowClose.Run(Input([Slice()]), Records(mixed), At(TrustState.Shadow)).CheckedByOthers);
    }

    [Fact]
    public void WhatAPoolOwes_ComesOutOfItBeforeAStableTierIsFunded()
    {
        var input = Input([Slice()]);
        var free = WindowClose.Run(input, Records(Agreeing()), At(TrustState.Stable)).Step.Pools["tenant-a"];
        Assert.Equal((0, 0), (free.Owed, free.Reserved));

        // The pool holds 20,000 a window and owes 39,000 to be worked off in two: 500 are left for new draws.
        var owing = WindowClose.Run(input with { Backlogs = new Dictionary<string, RecheckBacklog> { ["tenant-a"] = new(39_000, 2) } },
            Records(Agreeing()), At(TrustState.Stable)).Step.Pools["tenant-a"];
        Assert.Equal(500, owing.Spent, 6);
        Assert.True(owing.Spent < free.Spent);
        Assert.Equal(-19_500, owing.BacklogChange, 6);
        Assert.Equal(2, owing.WindowsToClear!.Value, 6);

        Assert.Throws<ArgumentException>(() => WindowClose.Run(input with { Backlogs = new Dictionary<string, RecheckBacklog> { ["elsewhere"] = new(1, 1) } },
            Records(Agreeing()), At(TrustState.Stable)));
    }
}
