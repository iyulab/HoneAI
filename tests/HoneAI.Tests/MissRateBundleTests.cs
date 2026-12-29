using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// Must-catch decisions that come in bundles (<see cref="SentUpRecheck.BundleKey"/>): four photographs of one part caught are one part caught,
/// and a part with one photograph missed is a missed part.
/// </summary>
public class MissRateBundleTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(28);

    private static RecheckRecord Settled(string id, string? part, bool missed = false, double pi = 1, bool failed = false) => new()
    {
        DecisionId = id,
        TierId = "ml",
        SliceKey = "s",
        DecidedAt = Start.AddDays(1),
        Probability = pi,
        Outcome = failed ? RecheckOutcome.UpperFailed : missed ? RecheckOutcome.Disagreed : RecheckOutcome.Agreed,
        UpperMustCatch = missed,
        BundleKey = part,
    };

    private static SentUpRecheck Caught(string id, string? part, bool failed = false) => new()
    {
        DecisionId = id,
        TierId = "ml",
        SliceKey = "s",
        DecidedAt = Start.AddDays(1),
        Probability = 1,
        UpperMustCatch = !failed,
        UpperFailed = failed,
        BundleKey = part,
    };

    private static LedgerCell Cell(IEnumerable<RecheckRecord> settled, IEnumerable<SentUpRecheck>? sentUp, int caught = 0)
        => TrustLedger.Compute(settled, "ml", "s", Start, End, caught, sentUp: sentUp);

    private static List<RecheckRecord> GoodParts(int parts = 90, double pi = 1)
        => [.. Enumerable.Range(0, parts * 4).Select(i => Settled($"g{i}", $"good-{i / 4}", pi: pi))];

    private static List<SentUpRecheck> CaughtParts(int parts, int photographs = 4)
        => [.. Enumerable.Range(0, parts * photographs).Select(i => Caught($"c{i}", $"bad-{i / photographs}"))];

    [Fact]
    public void TenPartsCaughtInFortyPhotographs_AreTenAndNotForty()
    {
        var cell = Cell(GoodParts(), CaughtParts(10));

        Assert.Equal(1 - Math.Pow(0.05, 1.0 / 10), cell.MissRateUpperAhead!.Value, 9);
        Assert.Equal(10, cell.MustCatchBundles);
        // The window's own share is about the photographs that were judged, and stays what it is.
        Assert.Equal(40, cell.Caught);
        Assert.Equal(0, cell.MissRateUpper);
    }

    [Theory]
    [InlineData(28, false)]
    [InlineData(29, true)]
    public void ALimitOfTenPercent_Takes29Parts(int parts, bool released)
    {
        var policy = new LifecyclePolicy
        {
            Targets = new TrustTargets { Agreement = 0.80, DetectableDrop = 0.05, MissLimit = 0.10, Deadline = TimeSpan.FromDays(7) },
            Margin = 0.01,
            MinimumEffectiveSample = 80,
            MinimumDwell = TimeSpan.FromDays(7),
            ReleaseOnMissRateAhead = true,
        };

        var step = TrustLifecycle.Release(SliceStanding.New("v1", Start), Cell(GoodParts(), CaughtParts(parts)), teacherQualified: true, new LiveSignals("v1"), policy, End);

        Assert.Equal(released ? TrustState.Active : TrustState.Shadow, step.To);
        if (!released)
            Assert.Contains("in 28 bundles", step.Reason);
    }

    [Fact]
    public void APartWithOnePhotographMissed_IsAMissedPart()
    {
        // Part 0: one photograph missed, three caught. As parts, 1 of 10 missed; as photographs, 1 of 40.
        var settled = GoodParts();
        settled.Add(Settled("m", "bad-0", missed: true));
        var cell = Cell(settled, CaughtParts(10).Skip(1).ToList());

        Assert.Equal(10, cell.MustCatchBundles);
        Assert.Equal(1 - TeacherLedger.ClopperPearsonLower(9, 10, 0.05), cell.MissRateUpperAhead!.Value, 9);
    }

    [Fact]
    public void AFailedRecheckMayHideAMiss_SoItsPartCountsAsMissed()
    {
        var failed = GoodParts();
        failed.Add(Settled("f", "bad-0", failed: true));
        var missed = GoodParts();
        missed.Add(Settled("f", "bad-0", missed: true));

        Assert.Equal(Cell(missed, CaughtParts(10)).MissRateUpperAhead, Cell(failed, CaughtParts(10)).MissRateUpperAhead);
    }

    [Fact]
    public void WithoutARepeatedBundle_OrWithACount_TheBoundIsOnDecisions()
    {
        var alone = Enumerable.Range(0, 90).Select(i => Settled($"g{i}", $"good-{i}")).ToList();

        Assert.Equal(Cell(alone, null, 40).MissRateUpperAhead!.Value, Cell(alone, CaughtParts(40, photographs: 1)).MissRateUpperAhead!.Value, 12);
        Assert.Null(Cell(alone, CaughtParts(40, photographs: 1)).MustCatchBundles);
        Assert.Equal(Cell(GoodParts(), null, 40).MissRateUpperAhead!.Value,
            Cell(GoodParts(), Enumerable.Range(0, 40).Select(i => Caught($"c{i}", null))).MissRateUpperAhead!.Value, 12);
        Assert.Null(Cell(GoodParts(), null, 40).MustCatchBundles);
    }

    [Fact]
    public void ADecisionWithoutAKey_IsABundleOfItsOwn()
        => Assert.Equal(13, Cell(GoodParts(), [.. CaughtParts(10), Caught("x", null), Caught("y", null), Caught("z", null)]).MustCatchBundles);

    /// <summary>Bundles never make the bound smaller: many photographs of one missed part are few parts, but many missed decisions.</summary>
    [Fact]
    public void TheLargerOfTheTwoBoundsIsGiven()
    {
        var settled = GoodParts();
        settled.AddRange(Enumerable.Range(0, 20).Select(i => Settled($"m{i}", "bad-x", missed: true)));
        var byDecision = Cell(settled.Select(r => r with { BundleKey = null }), null, 40).MissRateUpperAhead;

        Assert.Equal(byDecision!.Value, Cell(settled, CaughtParts(40, photographs: 1)).MissRateUpperAhead!.Value, 12);
    }

    /// <summary>Every sent-up decision judged is a count, however the settled ones were sampled.</summary>
    [Theory]
    [InlineData(1.0, 0)]
    [InlineData(0.3, 0)]
    [InlineData(0.3, 2)]
    public void SentUpDecisionsAllJudged_GiveTheBoundsOfTheirCount(double pi, int failed)
    {
        var settled = GoodParts(pi: pi);
        settled.Add(Settled("m", null, missed: true, pi: pi));
        var sentUp = Enumerable.Range(0, 40).Select(i => Caught($"c{i}", null)).Concat(Enumerable.Range(0, failed).Select(i => Caught($"f{i}", null, failed: true)));
        var counted = Cell(settled, null, 40);
        var named = Cell(settled, sentUp);

        Assert.Equal(counted.MissRate, named.MissRate);
        Assert.Equal(counted.MissRateUpper, named.MissRateUpper);
        Assert.Equal(counted.MissRateUpperAhead, named.MissRateUpperAhead);
        Assert.Equal(counted.Caught, named.Caught);
        // A sent-up decision the tier above did not answer may be one more caught.
        Assert.Equal(Cell(settled, null, 40 + failed).MissRateLower, named.MissRateLower);
    }

    /// <summary>
    /// A tier that misses 11% of the bad parts — one, some or all of a part's photographs — is shown within 10% in no more than 5% of windows.
    /// Counted by photograph it is shown so far more often.
    /// </summary>
    [Theory]
    [InlineData(1.0, 100)]
    [InlineData(0.5, 200)]
    public void TheBoundHoldsItsLevel_WhenPartsAreMissedTogether(double pi, int parts)
    {
        const int runs = 2000;
        var random = new Random(11);
        int byPart = 0, byPhotograph = 0;
        for (var run = 0; run < runs; run++)
        {
            var settled = new List<RecheckRecord> { Settled("g0", "good-0", pi: pi), Settled("g1", "good-0", pi: pi) };
            var sentUp = new List<SentUpRecheck>();
            for (var part = 0; part < parts; part++)
            {
                var missed = random.NextDouble() < 0.11 ? 1 + random.Next(4) : 0;
                for (var photograph = 0; photograph < 4; photograph++)
                {
                    if (photograph >= missed)
                        sentUp.Add(Caught($"{part}-{photograph}", $"bad-{part}"));
                    else if (random.NextDouble() < pi)
                        settled.Add(Settled($"{part}-{photograph}", $"bad-{part}", missed: true, pi: pi));
                }
            }
            if (Cell(settled, sentUp).MissRateUpperAhead <= 0.10) byPart++;
            if (Cell(settled, null, sentUp.Count).MissRateUpperAhead <= 0.10) byPhotograph++;
        }
        Assert.True(byPart <= 0.05 * runs, $"shown within the limit in {byPart} of {runs} windows");
        Assert.True(byPhotograph > 0.3 * runs, $"by photograph in only {byPhotograph} of {runs}: the case does not show the difference");
    }
}
