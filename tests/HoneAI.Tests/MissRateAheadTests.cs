using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>The miss limit shown for decisions to come (<see cref="LedgerCell.MissRateUpperAhead"/>, <see cref="LifecyclePolicy.ReleaseOnMissRateAhead"/>).</summary>
public class MissRateAheadTests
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

    private static readonly LifecyclePolicy Ahead = Window with { ReleaseOnMissRateAhead = true };

    private static RecheckRecord Settled(string id, RecheckOutcome outcome, bool mustCatch, double pi, int count = 1) => new()
    {
        DecisionId = id,
        TierId = "ml",
        SliceKey = "s",
        DecidedAt = Start.AddDays(1),
        Probability = pi,
        Outcome = outcome,
        UpperMustCatch = mustCatch,
        Count = count,
    };

    private static LedgerCell Cell(int missed, int caught, int failed = 0, double pi = 1, IEnumerable<SentUpRecheck>? sentUp = null)
    {
        var records = new List<RecheckRecord> { Settled("ok", RecheckOutcome.Agreed, false, pi, 1000) };
        if (missed > 0) records.Add(Settled("miss", RecheckOutcome.Disagreed, true, pi, missed));
        if (failed > 0) records.Add(Settled("failed", RecheckOutcome.UpperFailed, false, pi, failed));
        return TrustLedger.Compute(records, "ml", "s", Start, End, caught, sentUp: sentUp);
    }

    private static StandingChange Judge(LedgerCell cell, LifecyclePolicy policy)
        => TrustLifecycle.Release(SliceStanding.New("v1", Start), cell, teacherQualified: true, new LiveSignals("v1"), policy, End);

    [Theory]
    [InlineData(28, false)]
    [InlineData(29, true)]
    public void WithNoMissSeen_ALimitOfTenPercentTakes29MustCatchDecisions(int caught, bool released)
    {
        var cell = Cell(0, caught);

        Assert.Equal(0, cell.MissRateUpper);
        Assert.Equal(1 - Math.Pow(0.05, 1.0 / caught), cell.MissRateUpperAhead!.Value, 9);
        Assert.Equal(TrustState.Active, Judge(cell, Window).To);
        Assert.Equal(released ? TrustState.Active : TrustState.Shadow, Judge(cell, Ahead).To);
    }

    [Fact]
    public void AShareWithinTheLimitInTheWindow_IsNotTheLimitShown_AndTheReasonSaysWhatItRestsOn()
    {
        var step = Judge(Cell(3, 37), Ahead);

        Assert.Equal(TrustState.Shadow, step.To);
        Assert.Contains("not shown for decisions to come", step.Reason);
        Assert.Contains("37 caught and 3.0 missed", step.Reason);
    }

    [Fact]
    public void AFailedRecheckCountsAsAMiss_AndNothingSeenIsNoBound()
    {
        Assert.Equal(Cell(3, 100).MissRateUpperAhead, Cell(1, 100, failed: 2).MissRateUpperAhead);
        Assert.Null(Cell(0, 0).MissRateUpperAhead);
        Assert.Equal(TrustState.Shadow, Judge(Cell(0, 0), Ahead).To);
    }

    [Fact]
    public void SettledAndSentUpSeenAtOneRate_NeedNoCorrection_AndSettledSeenMoreRarelyWidensTheBound()
    {
        var sentUp = Enumerable.Range(0, 60).Select(i => new SentUpRecheck
        {
            DecisionId = $"u{i}",
            TierId = "ml",
            SliceKey = "s",
            DecidedAt = Start.AddDays(1),
            Probability = 0.3,
            UpperMustCatch = true,
        }).ToList();

        Assert.Equal(Cell(2, 60).MissRateUpperAhead!.Value, Cell(2, 0, pi: 0.3, sentUp: sentUp).MissRateUpperAhead!.Value, 9);
        Assert.True(Cell(2, 60, pi: 0.3).MissRateUpperAhead > Cell(2, 60).MissRateUpperAhead);
    }

    [Fact]
    public void WorkWithNothingToCatch_AndAWindowWithinTheHiddenAllowance_AreNotAskedForIt()
    {
        Assert.Equal(TrustState.Active, Judge(Cell(0, 0), Ahead with { Targets = Ahead.Targets with { NothingMustBeCaught = true } }).To);
        Assert.Equal(TrustState.Active, Judge(Cell(0, 5), Ahead with { Targets = Ahead.Targets with { HiddenMustCatchLimit = 1 } }).To);
    }

    /// <summary>A tier whose true miss rate is over the limit is rarely shown within it, whatever share of its settled decisions is rechecked.</summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(0.3)]
    public void TheBoundHoldsItsLevel(double pi)
    {
        const int runs = 4000;
        var random = new Random(7);
        int byWindow = 0, ahead = 0;
        for (var run = 0; run < runs; run++)
        {
            int missed = 0, caught = 0;
            for (var i = 0; i < 100; i++)
            {
                if (random.NextDouble() >= 0.11) caught++;
                else if (random.NextDouble() < pi) missed++;
            }
            var cell = Cell(missed, caught, pi: pi);
            if (cell.MissRateUpper <= 0.10) byWindow++;
            if (cell.MissRateUpperAhead <= 0.10) ahead++;
        }
        Assert.True(ahead <= 0.05 * runs, $"shown within the limit in {ahead} of {runs} windows");
        if (pi == 1.0)
            Assert.True(byWindow > 0.3 * runs, $"the window's share was within the limit in only {byWindow} of {runs}");
    }
}
