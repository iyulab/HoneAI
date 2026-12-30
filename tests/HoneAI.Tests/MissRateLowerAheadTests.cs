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

    // Sent-up decisions sampled one in ten and none drawn: up to that many catches went unseen, and the misses alone do not show the tier over its limit.
    [Fact]
    public void ASampleThatReachedNoSentUpDecision_IsReadAtTheRateItWasDrawnAt()
    {
        var share = TeacherLedger.ClopperPearsonLower(3, 3, 0.05);
        LedgerCell At(double? rate) => TrustLedger.Compute([Settled("ok", false, count: 1000), .. Misses(3)], "ml", "s", Start, End, sentUp: [], sentUpRate: rate);

        Assert.Equal(share * 0.1 / (share * 0.1 + (1 - share)), At(0.1).MissRateLowerAhead!.Value, 9);
        Assert.True(At(0.1).MissRateLower < 0.2);
        Assert.Equal(share, At(1).MissRateLowerAhead!.Value, 9);
        Assert.Equal(1, At(1).MissRateLower!.Value, 9);
        Assert.Equal(At(1).MissRateLowerAhead, At(null).MissRateLowerAhead);
    }

    [Fact]
    public void ARateWithoutASample_OrOutsideItsRange_IsRefused()
    {
        LedgerCell Of(IEnumerable<SentUpRecheck>? sentUp, double rate) => TrustLedger.Compute(Misses(1), "ml", "s", Start, End, sentUp: sentUp, sentUpRate: rate);

        Assert.Throws<ArgumentOutOfRangeException>(() => Of(null, 0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => Of([], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Of([], 1.1));
    }

    /// <summary>Both lower bounds pass the true miss rate in no more than 5 % of thin windows, and still show a tier that catches nothing.</summary>
    [Theory]
    [InlineData(0.4, 0.5, 0.2, 10)]
    [InlineData(0.4, 0.9, 0.1, 20)]
    [InlineData(0.3, 0.9, 0.1, 20)]
    [InlineData(0.1, 1.0, 0.1, 30)]
    public void InThinWindows_TheLowerBoundsHoldTheirLevel(double missChance, double settledRate, double sentUpRate, int mustCatch)
    {
        const int runs = 4000;
        var random = new Random(5);
        (int Ahead, int Window) Over(double chance, double limit)
        {
            int ahead = 0, window = 0;
            for (var run = 0; run < runs; run++)
            {
                int missed = 0, seen = 0, caught = 0;
                for (var i = 0; i < mustCatch; i++)
                {
                    if (random.NextDouble() < chance)
                    {
                        missed++;
                        if (random.NextDouble() < settledRate) seen++;
                    }
                    else if (random.NextDouble() < sentUpRate)
                        caught++;
                }
                var cell = TrustLedger.Compute([Settled("ok", false, settledRate, count: 100), .. Misses(seen, settledRate)], "ml", "s", Start, End,
                    sentUp: Enumerable.Range(0, caught).Select(i => SentUp($"c{i}", pi: sentUpRate)).ToList(), sentUpRate: sentUpRate);
                if (cell.MissRateLowerAhead > limit) ahead++;
                if (cell.MissRateLower > (limit < chance ? limit : (double)missed / mustCatch)) window++;
            }
            return (ahead, window);
        }

        var right = Over(missChance, missChance);
        Assert.True(right.Ahead <= 0.05 * runs, $"for decisions to come: over the truth in {right.Ahead} of {runs} windows");
        Assert.True(right.Window <= 0.05 * runs, $"in the window: over the truth in {right.Window} of {runs} windows");
        var blind = Over(1, 0.10);
        Assert.True(blind.Ahead > 0.9 * runs, $"a tier that catches nothing was shown over a limit of 0.10 in {blind.Ahead} of {runs} windows");
        Assert.True(blind.Window > 0.9 * runs, $"a tier that catches nothing was shown over a limit of 0.10 in the window in {blind.Window} of {runs}");
    }
}
