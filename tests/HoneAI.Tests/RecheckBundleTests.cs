using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// Rechecks that name what they were decided together with (<see cref="RecheckRecord.BundleKey"/>) are not counted as
/// independent evidence: the agreement interval and the effective sample size rest on the bundles, not on the rechecks.
/// </summary>
public class RecheckBundleTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly double Z = TrustLedger.NormalQuantile(0.975);

    private static RecheckRecord Row(string id, string? bundle, RecheckOutcome outcome = RecheckOutcome.Agreed, double pi = 1.0, int count = 1) => new()
    {
        DecisionId = id,
        TierId = "ml",
        SliceKey = "s",
        DecidedAt = Start.AddMinutes(1),
        Probability = pi,
        Outcome = outcome,
        BundleKey = bundle,
        Count = count,
    };

    private static LedgerCell Cell(IEnumerable<RecheckRecord> records) => TrustLedger.Compute(records, "ml", "s", Start, Start.AddDays(1));

    private static List<RecheckRecord> Forty(Func<int, string?> bundleOf, int disagreed = 0)
        => Enumerable.Range(0, 40)
            .Select(i => Row($"d-{i}", bundleOf(i), i < disagreed ? RecheckOutcome.Disagreed : RecheckOutcome.Agreed))
            .ToList();

    [Fact]
    public void Forty_agreeing_rechecks_of_four_sessions_count_as_four()
    {
        var cell = Cell(Forty(i => $"session-{i / 10}"));

        Assert.Equal(4.0, cell.EffectiveSampleSize, 9);
        Assert.Equal(1.0, cell.Agreement);
        Assert.Equal(TrustLedger.Wilson(1.0, 4, Z).Lower, cell.AgreementLower!.Value, 9);
        Assert.True(cell.AgreementLower < 0.52, $"the lower bound of four all-agreeing bundles is about 0.51, got {cell.AgreementLower}");
    }

    [Fact]
    public void Without_a_key_the_cell_is_what_it_was()
    {
        var plain = Cell(Forty(_ => null, disagreed: 3));

        Assert.Null(TrustLedger.BundleSize(Forty(_ => null)));
        Assert.Equal(40.0, plain.EffectiveSampleSize, 9);
        Assert.Equal(TrustLedger.Wilson(37.0 / 40, 40, Z).Lower, plain.AgreementLower!.Value, 9);
    }

    [Fact]
    public void A_bundle_of_one_each_is_no_bundling()
    {
        var plain = Cell(Forty(_ => null, disagreed: 3));
        var own = Cell(Forty(i => $"session-{i}", disagreed: 3));

        Assert.Equal(plain.EffectiveSampleSize, own.EffectiveSampleSize, 9);
        Assert.Equal(plain.AgreementLower!.Value, own.AgreementLower!.Value, 9);
        Assert.Equal(plain.AgreementUpper!.Value, own.AgreementUpper!.Value, 9);
    }

    [Fact]
    public void The_key_narrows_nothing_and_moves_no_point_estimate()
    {
        var plain = Cell(Forty(_ => null, disagreed: 6));
        var bundled = Cell(Forty(i => $"session-{i / 8}", disagreed: 6));

        Assert.Equal(plain.Agreement, bundled.Agreement);
        Assert.Equal(plain.Rechecks, bundled.Rechecks);
        Assert.True(bundled.AgreementLower < plain.AgreementLower);
        Assert.True(bundled.AgreementUpper > plain.AgreementUpper);
        Assert.Equal(5.0, bundled.EffectiveSampleSize, 9);
    }

    [Fact]
    public void Unequal_bundles_count_for_less_than_their_number()
    {
        // 30 rechecks of one session and 10 of another: (40)² / (30² + 10²) = 1.6.
        var cell = Cell(Forty(i => i < 30 ? "long" : "short"));

        Assert.Equal(1.6, cell.EffectiveSampleSize, 9);
    }

    [Fact]
    public void A_record_without_a_key_is_a_bundle_of_its_own_beside_keyed_ones()
    {
        // One session of 10 and 30 decisions that stand alone: (40)² / (10² + 30·1²).
        var cell = Cell(Forty(i => i < 10 ? "session" : null));

        Assert.Equal(1600.0 / 130, cell.EffectiveSampleSize, 9);
    }

    [Fact]
    public void A_counted_record_with_a_key_is_its_copies_in_that_bundle()
    {
        var counted = new[] { Row("a", "s1", count: 10), Row("b", "s2", count: 10), Row("c", "s2", RecheckOutcome.Disagreed, count: 2) };
        var expanded = Enumerable.Range(0, 10).Select(i => Row($"a-{i}", "s1"))
            .Concat(Enumerable.Range(0, 10).Select(i => Row($"b-{i}", "s2")))
            .Concat(Enumerable.Range(0, 2).Select(i => Row($"c-{i}", "s2", RecheckOutcome.Disagreed)))
            .ToList();

        var a = Cell(counted);
        var b = Cell(expanded);

        Assert.Equal(b.EffectiveSampleSize, a.EffectiveSampleSize, 9);
        Assert.Equal(b.AgreementLower!.Value, a.AgreementLower!.Value, 9);
        Assert.Equal(b.AgreementUpper!.Value, a.AgreementUpper!.Value, 9);
        // A counted record with no key stays k separate bundles.
        Assert.Null(TrustLedger.BundleSize([Row("x", null, count: 10)]));
    }

    [Fact]
    public void Bundles_weigh_what_their_rechecks_stand_for()
    {
        // Two sessions drawn at π = 0.5 (weight 2 each recheck) and one at π = 1: totals 8, 8 and 4 → 20² / (64 + 64 + 16).
        var records = Enumerable.Range(0, 4).Select(i => Row($"a-{i}", "s1", pi: 0.5))
            .Concat(Enumerable.Range(0, 4).Select(i => Row($"b-{i}", "s2", pi: 0.5)))
            .Concat(Enumerable.Range(0, 4).Select(i => Row($"c-{i}", "s3")))
            .ToList();

        Assert.Equal(400.0 / 144, TrustLedger.BundleSize(records)!.Value, 9);
        Assert.Equal(400.0 / 144, Cell(records).EffectiveSampleSize, 9);
    }

    private static RecheckRecord At(int minutesBefore, string? bundle, RecheckOutcome outcome = RecheckOutcome.Agreed) => new()
    {
        DecisionId = $"t-{minutesBefore}",
        TierId = "ml",
        SliceKey = "s",
        DecidedAt = Start.AddDays(1).AddMinutes(-minutesBefore),
        Probability = 1.0,
        Outcome = outcome,
        BundleKey = bundle,
    };

    [Fact]
    public void A_window_closed_on_a_size_reaches_back_until_enough_bundles_are_in_it()
    {
        // Sessions of ten, newest first: the recheck taken k minutes before the end is of session (k - 1) / 10.
        var records = Enumerable.Range(1, 400).Select(k => At(k, $"session-{(k - 1) / 10}")).ToList();
        var asOf = Start.AddDays(1);

        var byRechecks = TrustLedger.RecentWindowStart(records, "ml", "s", asOf, decisions: 40);
        var bySize = TrustLedger.RecentWindowStartOfSize(records, "ml", "s", asOf, effectiveSize: 35);

        // Forty rechecks are four sessions: a size of 4, far from 35.
        Assert.Equal(4.0, TrustLedger.Compute(records, "ml", "s", byRechecks!.Value, asOf).EffectiveSampleSize, 9);
        // The size is first reached when 35 whole sessions are in the window: 350 rechecks back.
        Assert.Equal(asOf.AddMinutes(-350), bySize);
        var cell = TrustLedger.Compute(records, "ml", "s", bySize!.Value, asOf);
        Assert.Equal(350, cell.Rechecks);
        Assert.Equal(35.0, cell.EffectiveSampleSize, 9);
    }

    [Fact]
    public void A_window_closed_on_a_size_counts_plain_rechecks_one_each_and_leaves_out_the_unanswered()
    {
        var records = Enumerable.Range(1, 60)
            .Select(k => At(k, null, k % 3 == 0 ? RecheckOutcome.UpperFailed : RecheckOutcome.Agreed)).ToList();
        var asOf = Start.AddDays(1);

        var start = TrustLedger.RecentWindowStartOfSize(records, "ml", "s", asOf, effectiveSize: 20);

        // Two of every three are answered: the twentieth answered one is the 29th back.
        Assert.Equal(asOf.AddMinutes(-29), start);
        Assert.Equal(20.0, TrustLedger.Compute(records, "ml", "s", start!.Value, asOf).EffectiveSampleSize, 9);
    }

    [Fact]
    public void A_size_the_rechecks_never_reach_closes_no_window()
    {
        var records = Enumerable.Range(1, 100).Select(k => At(k, "one-long-session")).ToList();

        Assert.Null(TrustLedger.RecentWindowStartOfSize(records, "ml", "s", Start.AddDays(1), effectiveSize: 2));
        Assert.Null(TrustLedger.RecentWindowStartOfSize([], "ml", "s", Start.AddDays(1), effectiveSize: 1));
    }

    [Fact]
    public async Task The_key_is_kept_by_the_file_store()
    {
        var path = Path.Combine(Path.GetTempPath(), $"honeai-bundle-{Guid.NewGuid():N}.jsonl");
        try
        {
            var store = new JsonlRecheckStore(path);
            Assert.True(await store.AppendAsync(Row("d-1", "session-7")));
            Assert.True(await store.AppendAsync(Row("d-2", null)));

            var read = new List<RecheckRecord>();
            await foreach (var r in new JsonlRecheckStore(path).ReadAsync("ml", "s", Start, Start.AddDays(1)))
                read.Add(r);

            Assert.Equal("session-7", read.Single(r => r.DecisionId == "d-1").BundleKey);
            Assert.Null(read.Single(r => r.DecisionId == "d-2").BundleKey);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
