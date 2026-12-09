using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// A recheck record with <see cref="RecheckRecord.Count"/> k stands for k rechecks alike in every field: every ledger figure
/// read from it equals the figure read from k separate records.
/// </summary>
public class RecheckCountTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static RecheckRecord Row(string id, double pi, RecheckOutcome outcome, bool mustCatch = false, double? confidence = null,
        int hour = 0, int count = 1) => new()
        {
            DecisionId = id,
            TierId = "ml",
            SliceKey = "s",
            DecidedAt = Start.AddHours(hour),
            Probability = pi,
            Outcome = outcome,
            UpperMustCatch = mustCatch,
            Confidence = confidence,
            Count = count,
        };

    // (π, outcome, must-catch, confidence, hour, count) — mixed weights, every outcome, misses, ties in confidence.
    private static readonly (double Pi, RecheckOutcome Outcome, bool MustCatch, double? Confidence, int Hour, int Count)[] Groups =
    [
        (0.1, RecheckOutcome.Agreed, false, 0.9, 1, 40),
        (0.1, RecheckOutcome.Disagreed, false, 0.6, 2, 3),
        (0.5, RecheckOutcome.Agreed, false, 0.9, 3, 25),
        (0.5, RecheckOutcome.Disagreed, true, 0.7, 4, 2),
        (0.25, RecheckOutcome.UpperFailed, false, null, 5, 4),
        (1.0, RecheckOutcome.Agreed, false, 0.6, 6, 7),
        (1.0, RecheckOutcome.Disagreed, true, 0.9, 7, 1),
    ];

    private static List<RecheckRecord> Batched()
        => Groups.Select((g, i) => Row($"batch-{i}", g.Pi, g.Outcome, g.MustCatch, g.Confidence, g.Hour, g.Count)).ToList();

    private static List<RecheckRecord> Expanded()
        => Groups.SelectMany((g, i) => Enumerable.Range(0, g.Count)
            .Select(j => Row($"d-{i}-{j}", g.Pi, g.Outcome, g.MustCatch, g.Confidence, g.Hour))).ToList();

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void A_counted_record_gives_the_cell_its_copies_give(int caught)
    {
        var batched = TrustLedger.Compute(Batched(), "ml", "s", Start, Start.AddDays(1), caught);
        var expanded = TrustLedger.Compute(Expanded(), "ml", "s", Start, Start.AddDays(1), caught);

        Assert.Equal(expanded.Rechecks, batched.Rechecks);
        Assert.Equal(expanded.UpperFailures, batched.UpperFailures);
        Assert.Equal(expanded.Caught, batched.Caught);
        Same(expanded.EffectiveSampleSize, batched.EffectiveSampleSize);
        Same(expanded.Agreement, batched.Agreement);
        Same(expanded.AgreementLower, batched.AgreementLower);
        Same(expanded.AgreementUpper, batched.AgreementUpper);
        Same(expanded.MissesEstimated, batched.MissesEstimated);
        Same(expanded.MissRate, batched.MissRate);
        Same(expanded.MissRateUpper, batched.MissRateUpper);
        Same(expanded.MissesUpper, batched.MissesUpper);
        Same(expanded.MissRateLower, batched.MissRateLower);
        Same(expanded.ConfidenceRankAuc, batched.ConfidenceRankAuc);
        Assert.Equal(Groups.Sum(g => g.Count), batched.Rechecks);
    }

    [Fact]
    public void A_counted_record_gives_the_cell_its_copies_give_when_the_sent_up_decisions_are_sampled()
    {
        var sentUp = Enumerable.Range(0, 12).Select(i => new SentUpRecheck
        {
            DecisionId = $"up-{i}",
            TierId = "ml",
            SliceKey = "s",
            DecidedAt = Start.AddHours(8),
            Probability = i % 2 == 0 ? 0.5 : 0.2,
            UpperMustCatch = i % 3 != 0,
            UpperFailed = i == 5,
        }).ToList();
        var batched = TrustLedger.Compute(Batched(), "ml", "s", Start, Start.AddDays(1), sentUp: sentUp);
        var expanded = TrustLedger.Compute(Expanded(), "ml", "s", Start, Start.AddDays(1), sentUp: sentUp);

        Assert.Equal(expanded.Caught, batched.Caught);
        Same(expanded.MissRate, batched.MissRate);
        Same(expanded.MissRateUpper, batched.MissRateUpper);
        Same(expanded.MissRateLower, batched.MissRateLower);
        Assert.NotNull(batched.MissRateUpper);
    }

    [Fact]
    public void A_counted_record_covers_the_decisions_its_copies_cover()
    {
        foreach (var decisions in new[] { 5.0, 50, 120, 400, 1_000 })
        {
            Assert.Equal(
                TrustLedger.RecentWindowStart(Expanded(), "ml", "s", Start.AddDays(1), decisions),
                TrustLedger.RecentWindowStart(Batched(), "ml", "s", Start.AddDays(1), decisions));
        }
    }

    [Fact]
    public void A_record_of_one_is_what_a_record_always_was()
        => Assert.Equal(1, new RecheckRecord
        {
            DecisionId = "d",
            TierId = "ml",
            SliceKey = "s",
            DecidedAt = Start,
            Probability = 1,
            Outcome = RecheckOutcome.Agreed,
        }.Count);

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void A_count_below_one_is_refused(int count)
    {
        var e = Assert.Throws<ArgumentException>(() =>
            TrustLedger.Compute([Row("d", 0.5, RecheckOutcome.Agreed, count: count)], "ml", "s", Start, Start.AddDays(1)));
        Assert.Contains("count", e.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_knob_sub_sample_refuses_a_counted_record()
    {
        // A knob's sub-sample draws each decision by its own id; k decisions under one id cannot be drawn apart.
        var record = Row("batch", 0.5, RecheckOutcome.Agreed, count: 3) with
        {
            SnapshotVersion = "v1",
            KnobRates = new Dictionary<string, double> { ["k"] = 0.5 },
        };
        var e = Assert.Throws<ArgumentException>(() => TrustLedger.KnobSubsample([record], "k"));
        Assert.Contains("batch", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_selection_fit_refuses_a_counted_record()
    {
        // The fit holds out rechecks by decision id; k decisions under one id would all fall on one side.
        var e = Assert.Throws<ArgumentException>(() => SelectionFit.Fit(
            [Row("batch", 0.5, RecheckOutcome.Disagreed, count: 2) with { Risk = 0.3 }], [], SelectionShape.Variance));
        Assert.Contains("batch", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_jsonl_store_keeps_the_count_and_reads_an_older_line_as_one()
    {
        var path = Path.Combine(Path.GetTempPath(), $"honeai-count-{Guid.NewGuid():N}.jsonl");
        try
        {
            var store = new JsonlRecheckStore(path);
            Assert.True(await store.AppendAsync(Row("batch-a", 0.5, RecheckOutcome.Agreed, count: 40)));
            Assert.True(await store.AppendAsync(Row("batch-b", 0.5, RecheckOutcome.Agreed, count: 40)));
            // A line written before the count existed.
            var older = File.ReadAllLines(path)[0].Replace("\"count\":40,", "").Replace(",\"count\":40", "").Replace("batch-a", "old");
            Assert.DoesNotContain("count", older, StringComparison.Ordinal);
            File.AppendAllText(path, older + Environment.NewLine);

            var read = new List<RecheckRecord>();
            await foreach (var r in new JsonlRecheckStore(path).ReadAsync("ml", "s", Start, Start.AddDays(1)))
                read.Add(r);
            Assert.Equal([("batch-a", 40), ("batch-b", 40), ("old", 1)], read.Select(r => (r.DecisionId, r.Count)).OrderBy(x => x.DecisionId));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void Same(double? expected, double? actual)
    {
        Assert.Equal(expected.HasValue, actual.HasValue);
        if (expected is { } x)
            Assert.Equal(x, actual!.Value, 9);
    }
}
