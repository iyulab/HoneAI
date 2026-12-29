using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>A miss rate over the limit shown for decisions to come (<see cref="LedgerCell.MissRateLowerAhead"/>, <see cref="LifecyclePolicy.TightenOnMissRateAhead"/>).</summary>
public class MissRateLowerAheadTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(28);

    private static readonly LifecyclePolicy Window = new()
    {
        Targets = new TrustTargets { Agreement = 0.80, DetectableDrop = 0.05, MissLimit = 0.10, Deadline = TimeSpan.FromDays(7) },
        Margin = 0.01,
        MinimumEffectiveSample = 100,
        MinimumDwell = TimeSpan.FromDays(7),
    };

    private static readonly LifecyclePolicy Ahead = Window with { TightenOnMissRateAhead = true };

    private static RecheckRecord Settled(string id, bool missed, double pi = 1, string? part = null, int count = 1) => new()
    {
        DecisionId = id,
        TierId = "ml",
        SliceKey = "s",
        DecidedAt = Start.AddDays(1),
        Probability = pi,
        Outcome = missed ? RecheckOutcome.Disagreed : RecheckOutcome.Agreed,
        UpperMustCatch = missed,
        BundleKey = part,
        Count = count,
    };

    private static SentUpRecheck SentUp(string id, string? part = null, double pi = 1, bool failed = false) => new()
    {
        DecisionId = id,
        TierId = "ml",
        SliceKey = "s",
        DecidedAt = Start.AddDays(1),
        Probability = pi,
        UpperMustCatch = !failed,
        UpperFailed = failed,
        BundleKey = part,
    };

    private static LedgerCell Cell(IEnumerable<RecheckRecord> misses, int caught = 0, IEnumerable<SentUpRecheck>? sentUp = null, double pi = 1)
        => TrustLedger.Compute([Settled("ok", false, pi, count: 1000), .. misses], "ml", "s", Start, End, caught, sentUp: sentUp);

    private static IEnumerable<RecheckRecord> Misses(int n, double pi = 1) => Enumerable.Range(0, n).Select(i => Settled($"m{i}", true, pi));

    private static StandingChange Look(LedgerCell cell, LifecyclePolicy policy, TrustState state = TrustState.Active)
        => TrustLifecycle.Tighten(new SliceStanding(state, Start, "v1"), cell, new LiveSignals("v1"), policy, End);

    [Theory]
    [InlineData(1, 4, false)]
    [InlineData(2, 4, false)]
    [InlineData(3, 4, true)]
    [InlineData(1, 0, false)]
    [InlineData(2, 0, true)]
    public void OneMissAmongAFewCatches_IsOverTheLimitInTheWindow_AndNotShownForDecisionsToCome(int missed, int caught, bool shown)
    {
        var cell = Cell(Misses(missed), caught);

        Assert.Equal((double)missed / (missed + caught), cell.MissRateLower!.Value, 9);
        Assert.Equal(TeacherLedger.ClopperPearsonLower(missed, missed + caught, 0.05), cell.MissRateLowerAhead!.Value, 9);
        Assert.Equal(TrustState.Shadow, Look(cell, Window).To);
        var step = Look(cell, Ahead);
        Assert.Equal(shown ? TrustState.Shadow : TrustState.Active, step.To);
        if (shown)
            Assert.Contains("for decisions to come", step.Reason);
    }

    [Fact]
    public void AStableTierStillFallsBackOnTheFirstMiss()
        => Assert.Equal(TrustState.Active, Look(Cell(Misses(1), 40), Ahead, TrustState.Stable).To);

    [Fact]
    public void TheCloseJudgesByTheSameRule()
    {
        var cell = Cell(Misses(1), 4);
        StandingChange Close(LifecyclePolicy policy) => TrustLifecycle.Release(
            new SliceStanding(TrustState.Active, Start, "v1"), cell, teacherQualified: true, new LiveSignals("v1"), policy, End);

        Assert.Equal(TrustState.Shadow, Close(Window).To);
        Assert.Equal(TrustState.Active, Close(Ahead).To);
    }

    // Four photographs of one part, all missed: one miss, not four.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FourPhotographsOfOnePartMissed_AreOneMiss(bool caughtAsRecords)
    {
        var misses = Enumerable.Range(0, 4).Select(i => Settled($"m{i}", true, part: "bad-0"));
        var cell = caughtAsRecords
            ? Cell(misses, sentUp: Enumerable.Range(0, 16).Select(i => SentUp($"c{i}", $"bad-{1 + i / 4}")))
            : Cell(misses, caught: 4);

        // 1 part of 5, or (a count names no parts) one part of four beside four decisions, 8² / (4² + 4) = 3.2 of even size: 1.6 of 3.2 → 1 of 4.
        Assert.Equal(TeacherLedger.ClopperPearsonLower(1, caughtAsRecords ? 5 : 4, 0.05), cell.MissRateLowerAhead!.Value, 9);
        Assert.Equal(TrustState.Active, Look(cell, Ahead).To);
    }

    [Fact]
    public void APartWithOnePhotographMissed_IsAQuarterOfAMiss()
    {
        var misses = Enumerable.Range(0, 4).Select(i => Settled($"m{i}", true, part: $"bad-{i}"));
        var caught = Enumerable.Range(0, 12).Select(i => SentUp($"c{i}", $"bad-{i % 4}"));

        Assert.Equal(TeacherLedger.ClopperPearsonLower(1, 4, 0.05), Cell(misses, sentUp: caught).MissRateLowerAhead!.Value, 9);
    }

    [Fact]
    public void BundlesOfOneEach_AreDecisions()
    {
        var misses = Enumerable.Range(0, 3).Select(i => Settled($"m{i}", true, part: $"bad-{i}"));
        var caught = Enumerable.Range(0, 4).Select(i => SentUp($"c{i}", $"bad-c{i}"));

        Assert.Equal(Cell(Misses(3), 4).MissRateLowerAhead, Cell(misses, sentUp: caught).MissRateLowerAhead);
    }

    // A miss is seen a quarter as often as a catch, so three seen beside four catches stand for more.
    [Fact]
    public void MissesSeenAtASmallerRate_CountForMore()
    {
        var share = TeacherLedger.ClopperPearsonLower(3, 7, 0.05);

        Assert.Equal(share / (share + (1 - share) * 0.25), Cell(Misses(3, 0.25), 4, pi: 0.25).MissRateLowerAhead!.Value, 9);
    }

    [Fact]
    public void AFailedRecheckOfASentUpDecision_MayHaveBeenACatch()
    {
        var caught = Enumerable.Range(0, 4).Select(i => SentUp($"c{i}")).ToList();

        Assert.Equal(Cell(Misses(3), 5).MissRateLowerAhead, Cell(Misses(3), sentUp: [.. caught, SentUp("f", failed: true)]).MissRateLowerAhead);
    }

    [Fact]
    public void WithNoMiss_ItIsZero_AndWithNothingToCatch_ThereIsNone()
    {
        Assert.Equal(0, Cell([], 4).MissRateLowerAhead);
        Assert.Null(Cell([]).MissRateLowerAhead);
    }
}
