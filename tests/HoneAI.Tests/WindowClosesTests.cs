using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HoneAI.Learning;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>A slice whose window spans several closes (<see cref="WindowSlice.WindowCloses"/>), beside slices that close every time.</summary>
public class WindowClosesTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private static readonly string Thin = WindowCloseState.Key("ml", "thin");

    private static readonly ControllerPolicy Policy = new(
        new LifecyclePolicy
        {
            Targets = new TrustTargets { Agreement = 0.9, DetectableDrop = 0.05, MissLimit = 0.05, Deadline = TimeSpan.FromDays(7) },
            Margin = 0.01,
            MinimumEffectiveSample = 300,
            MinimumDwell = TimeSpan.Zero,
            StableWindows = 2,
        },
        new IssuePolicy { SoftLife = TimeSpan.FromDays(8), HardLife = TimeSpan.FromDays(10), ActiveRate = 0.3 },
        new Dictionary<string, double> { ["p"] = 1e6 });

    private static DateTimeOffset End(int week) => Start + (week * Week);

    private static WindowSlice Slice(string slice = "thin", int closes = 4, int caught = 100) =>
        new("ml", slice, "p", new SliceTraffic(1000, caught), "v1") { WindowCloses = closes, Caught = caught };

    private static WindowCloseInput Close(int week, int looks = 0, params WindowSlice[] slices) => new()
    {
        Version = $"w{week}",
        Now = End(week),
        Window = Week,
        Slices = slices.Length == 0 ? [Slice()] : slices,
        Policy = Policy,
        Teacher = new TeacherPolicy { MinimumRecall = 0.8 },
        LooksBetweenCloses = looks,
    };

    // `count` rechecks of the week ending at End(week), the first `disagreed` answered differently above.
    private static IEnumerable<RecheckRecord> Rechecks(int week, int count, int disagreed = 0, string slice = "thin", string? teacherVersion = null) =>
        Enumerable.Range(0, count).Select(i => new RecheckRecord
        {
            DecisionId = $"{slice}-{week}-{i}",
            TierId = "ml",
            SliceKey = slice,
            DecidedAt = End(week - 1).AddMinutes(i),
            Probability = 1,
            Outcome = i < disagreed ? RecheckOutcome.Disagreed : RecheckOutcome.Agreed,
            CheckedBy = teacherVersion is null ? null : "llm",
            CheckedByVersion = teacherVersion,
        });

    private static WindowCloseState At(TrustState state, int week = 0) => new()
    {
        Standings = new Dictionary<string, SliceStanding> { [Thin] = new(state, Start, "v1") },
        ClosedAt = End(week),
    };

    private static WindowCloseResult Run(WindowCloseInput input, IEnumerable<RecheckRecord> rechecks, WindowCloseState state)
    {
        var all = rechecks.ToList();
        var from = input.Now - input.Window;
        return WindowClose.Run(input, new WindowRecords(all, [.. all.Where(r => r.DecidedAt >= from - input.Window && r.DecidedAt < from)], []), state);
    }

    private static SliceOutcome Of(WindowCloseResult result, string slice = "thin") => result.Step.Slices.Single(s => s.SliceKey == slice);

    [Fact]
    public void AThinSlice_GathersItsClosesAndIsJudgedAtTheLast_WhileItsNeighbourClosesEveryTime()
    {
        WindowSlice[] slices = [Slice(), Slice("wide", closes: 1)];
        var state = WindowCloseState.Empty;
        var rechecks = new List<RecheckRecord>();
        for (var week = 1; week <= 4; week++)
        {
            rechecks.AddRange(Rechecks(week, 100).Concat(Rechecks(week, 400, slice: "wide")));
            var closed = Run(Close(week, slices: slices), rechecks, state);
            state = closed.State;
            Assert.True(Of(closed, "wide").Step.AwaitsApproval);
            Assert.Equal(week == 4, Of(closed).Step.AwaitsApproval);
            if (week == 4)
                break;
            Assert.Contains($"close {week} of 4", Of(closed).Step.Reason);
            Assert.Equal(new OpenWindow(Start, week, 4, 0, week * 100), state.OpenWindows[Thin]);
            Assert.DoesNotContain(WindowCloseState.Key("ml", "wide"), state.OpenWindows.Keys);
        }
        Assert.Empty(state.OpenWindows);   // the fifth close starts the next window

        // One close at a time, the same rechecks never reach the sample a release asks for.
        Assert.Contains("effective sample 100", Of(Run(Close(4, slices: [Slice(closes: 1)]), rechecks, WindowCloseState.Empty)).Step.Reason);
    }

    [Fact]
    public void ACloseBeforeTheLast_Tightens_OnEverythingGathered_AtTheConfidenceOfAllItsJudgements()
    {
        var first = Rechecks(1, 100, disagreed: 17).ToList();
        var both = first.Concat(Rechecks(2, 100, disagreed: 17)).ToList();
        // 83 %: not shown under the bar of 89 % by one week at the confidence of four judgements, and shown by two.
        var one = Run(Close(1), first, At(TrustState.Stable));
        Assert.False(Of(one).Step.Moved, Of(one).Step.Reason);
        var two = Run(Close(2), both, one.State);
        Assert.Equal((TrustState.Stable, TrustState.Shadow), (Of(two).Step.From, Of(two).Step.To));
        Assert.Empty(two.State.OpenWindows);   // judged on it: the next window starts here

        var bound = TrustLedger.Compute(both, "ml", "thin", Start, End(2), 200, TrustLedger.ConfidenceForLooks(4)).AgreementUpper;
        Assert.Contains($"{bound:P1}", Of(two).Step.Reason);
    }

    [Theory]
    [InlineData("drift")]
    [InlineData("teacher version")]
    public void AWarning_EndsTheWindow_SoNothingFromBeforeItReleases(string warning)
    {
        var rechecks = Rechecks(1, 100, teacherVersion: "a").Concat(Rechecks(2, 100, teacherVersion: warning == "drift" ? "a" : "b")).ToList();
        var one = Run(Close(1), rechecks.Take(100), At(TrustState.Shadow));
        Assert.Equal(1, one.State.OpenWindows[Thin].Closes);
        var two = Run(Close(2, slices: [Slice() with { Drifted = warning == "drift" }]), rechecks, one.State);
        Assert.Empty(two.State.OpenWindows);
        Assert.Equal(End(2), WindowClose.WindowStart(Slice(), two.State, End(2), 0));
    }

    [Fact]
    public void ATeacherVersionOfAnEarlierClose_IsNotNewAtALaterOne()
    {
        // Nobody rechecked in week 2, so the stretch before week 3 names no version; the window's own first week does.
        var rechecks = Rechecks(1, 100, teacherVersion: "a").Concat(Rechecks(3, 100, teacherVersion: "b")).ToList();
        var one = Run(Close(1), rechecks.Take(100), At(TrustState.Stable));
        var two = Run(Close(2), rechecks.Take(100), one.State);
        var three = Run(Close(3), rechecks, two.State);
        Assert.Equal(TrustState.Stable, Of(two).Step.To);
        Assert.Equal(TrustState.Active, Of(three).Step.To);
        Assert.Contains("new version", Of(three).Step.Reason);
    }

    [Fact]
    public void AnotherDeclaration_StartsTheWindowOver_AndAGapIsRefused()
    {
        var rechecks = Rechecks(1, 100).Concat(Rechecks(2, 100)).ToList();
        var one = Run(Close(1), rechecks.Take(100), At(TrustState.Shadow));

        Assert.Equal(new OpenWindow(End(1), 1, 3, 0, 100), Run(Close(2, slices: [Slice(closes: 3)]), rechecks, one.State).State.OpenWindows[Thin]);
        Assert.Equal(new OpenWindow(End(1), 1, 4, 2, 100), Run(Close(2, looks: 2), rechecks, one.State).State.OpenWindows[Thin]);
        Assert.Contains("no gap", Assert.Throws<ArgumentException>(() => Run(Close(3), rechecks, one.State)).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => Run(Close(2, slices: [Slice(closes: 0)]), rechecks, one.State));
        // Every slice of one close: a host that skipped a week closes as before.
        Run(Close(3, slices: [Slice(closes: 1)]), rechecks, one.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARelease_IsAskedOnce_AndStaysOpenToAnAnswerWhileTheNextWindowFills(bool approve)
    {
        var rechecks = Enumerable.Range(1, 8).SelectMany(w => Rechecks(w, 100)).ToList();
        var state = At(TrustState.Shadow);
        SliceOutcome? waiting = null;
        for (var week = 1; week <= 4; week++)
        {
            var closed = Run(Close(week), rechecks.Where(r => r.DecidedAt < End(week)), state);
            state = closed.State;
            waiting = closed.ToAsk.SingleOrDefault();
        }
        if (!approve)
            state = state.Reject(waiting!);
        state = Run(Close(5), rechecks.Where(r => r.DecidedAt < End(5)), state).State;
        if (approve)
        {
            Assert.Equal(TrustState.Active, state.Approve(waiting!).Standings[Thin].State);
            return;
        }
        for (var week = 6; week <= 8; week++)
        {
            var closed = Run(Close(week), rechecks.Where(r => r.DecidedAt < End(week)), state);
            state = closed.State;
            Assert.Empty(closed.ToAsk);   // declined, and proposed again by the same evidence
        }
        Assert.True(state.Calls[Thin].Declined);
    }

    [Fact]
    public async Task TheCloser_ReadsBackToWhereTheWindowStarts_ThroughAFile()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "state.jsonl");
            // A line kept before a window could span several closes.
            await File.WriteAllTextAsync(path, """{"Standings":{},"QualifiedTeachers":{}}""" + "\n", TestContext.Current.CancellationToken);
            var store = new InMemoryRecheckStore();
            foreach (var record in Enumerable.Range(1, 4).SelectMany(w => Rechecks(w, 100)))
                await store.AppendAsync(record, TestContext.Current.CancellationToken);
            for (var week = 1; week <= 4; week++)
            {
                var closer = new WindowCloser(store, new InMemoryPlantStore(), new JsonlWindowCloseState(path));   // a process per close
                var closed = await closer.CloseAsync(Close(week), TestContext.Current.CancellationToken);
                Assert.Equal(week == 4, Of(closed).Step.AwaitsApproval);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ALookBetweenCloses_JudgesTheWholeWindow_AndEndsItWhenItMovesTheSlice()
    {
        var first = Rechecks(1, 100, disagreed: 17).ToList();
        var one = Run(Close(1, looks: 1), first, At(TrustState.Stable));
        Assert.False(Of(one).Step.Moved);
        WindowTightenInput Look(int closes) => new()
        {
            Version = "look",
            Now = End(1).AddDays(3),
            Looks = 1,
            Slices = [Slice(closes: closes)],
            Policy = Policy,
            Teacher = new TeacherPolicy { MinimumRecall = 0.8 },
        };
        var both = first.Concat(Rechecks(2, 120, disagreed: 24)).ToList();
        var look = WindowClose.Tighten(Look(4), new WindowRecords(both, [], []), one.State, one.Step.Snapshot);
        var moved = Assert.Single(look.Changed);
        Assert.Equal(TrustState.Shadow, moved.Step.To);
        var bound = TrustLedger.Compute(both, "ml", "thin", Start, End(1).AddDays(3), 200, TrustLedger.ConfidenceForLooks(8)).AgreementUpper;
        Assert.Contains($"{bound:P1}", moved.Step.Reason);
        Assert.Empty(look.State.OpenWindows);

        // The close then starts the next window where the running stretch does.
        Assert.Equal(new OpenWindow(End(1), 1, 4, 1, 100), Run(Close(2, looks: 1), both, look.State).State.OpenWindows[Thin]);
    }

    [Fact]
    public void TheRateASliceNeeds_IsSizedForItsWindow()
    {
        double Rate(int closes) => Of(Run(Close(1, slices: [Slice(closes: closes)]), [], At(TrustState.Stable))).Need.AgreementTerm;
        Assert.Equal(Rate(1) / 4, Rate(4), 9);
    }
}
