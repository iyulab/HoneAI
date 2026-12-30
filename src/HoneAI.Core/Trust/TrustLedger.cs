using System;
using System.Collections.Generic;
using System.Linq;

namespace HoneAI.Trust;

/// <summary>
/// Computes a <see cref="LedgerCell"/> from the recheck records of one tier, slice and window.
/// </summary>
/// <remarks>
/// <para>
/// Each recheck stands for 1/π decisions like it, so agreement is the Horvitz–Thompson ratio of
/// agreed to answered weight — unbiased however the draw was tilted, as long as every π is
/// recorded and above zero. The interval is Wilson's, on the smaller of the Kish effective sample
/// size of those weights and the size their outcomes' own variance implies (<see cref="RatioSize"/>) — and, where records
/// name what they were decided together with (<see cref="RecheckRecord.BundleKey"/>), no more than the number of such
/// bundles (<see cref="BundleSize"/>). A recheck the tier above did not answer is not dropped: hard inputs fail more often,
/// so dropping them would flatter the tier. It counts as a disagreement at the interval's lower end
/// and as an agreement at its upper end.
/// </para>
/// <para>
/// The miss rate is conditional — of the must-catch decisions, the share the tier settled instead
/// of sending up. The ones it sent up and the tier above confirmed (<c>caught</c>) are all observed
/// and come in as a count; the ones it settled are seen only through rechecks and are estimated at
/// 1/π each. Its upper bound treats every failed recheck as a miss and finds the largest number of
/// misses still consistent, at the stated confidence, with seeing so few — an exact binomial bound
/// at the window's smallest π. With none seen this is ln(1/α)/π, the "zero misses is not zero"
/// rule: a tier that settled a few hundred decisions without a seen miss has not shown a 2% rate.
/// </para>
/// <para>
/// When the sent-up decisions are seen only by sample too (<c>sentUp</c>), the rate is still the share of the window's
/// must-catch decisions the tier settled, now estimated from both samples at 1/π each, and its bounds depend on the
/// probabilities alone. All 1: the window was judged whole, and the bounds are its counts (failed ones counted as a miss
/// above and as caught below). One probability below 1: conditional on the must-catch decisions seen, an exact one-sided
/// (Clopper–Pearson) bound on the share of them that were settled. Mixed probabilities: each of the two counts is bounded
/// exactly at half the error level — the misses at the window's smallest π above and its largest below, the caught the
/// other way round — but where every sent-up decision was judged the caught are a count, not a sample, and the bounds are
/// those of giving that count. That last form holds its level but is wide when the probabilities differ a lot; one queue over both
/// kinds, thinned at one rate, keeps one probability. In a Monte Carlo of the three forms the one-sided coverage was 0.97
/// or more in every case at 95 % confidence, failures included.
/// </para>
/// </remarks>
public static class TrustLedger
{
    /// <summary>The confidence intervals and bounds are stated at unless asked otherwise.</summary>
    public const double DefaultConfidence = 0.95;

    /// <summary>
    /// The confidence to compute a running cell at when it will be looked at <paramref name="looks"/> times in a window
    /// (<see cref="TrustLifecycle.Tighten"/> on a cell that grows with the window), so that the chance of tightening a tier
    /// that meets its bar at any look stays within <paramref name="familyConfidence"/>. A look at the default confidence is a
    /// test at 5 %; fifty of them on the same rechecks are not — in a simulation a tier at its promise was tightened in 6.8 %
    /// of windows at fifty looks, 0.95 each, and a tier exactly at the tightening bar in 21 %.
    /// <para>
    /// The looks are the same rechecks growing, so they are correlated, and the correction that fits is Pocock's constant
    /// boundary for equally spaced looks: the one interval width that keeps the chance of an interval missing at any look
    /// within the family. The union bound, 1 − (1 − family) / looks, keeps the same promise with a wider interval — at twelve
    /// looks it tightened a tier standing on its line in 1.7 % of windows against 3.6 % here (the promise is 5 %), and caught
    /// a one-window drop of the agreement 72 % of the time against 79 %. The boundary assumes the looks are equally spaced in
    /// rechecks. Above <see cref="MaxExactLooks"/> looks the union bound is used.
    /// </para>
    /// </summary>
    public static double ConfidenceForLooks(int looks, double familyConfidence = DefaultConfidence)
    {
        if (looks < 1)
            throw new ArgumentOutOfRangeException(nameof(looks), looks, "A window is looked at once or more.");
        if (familyConfidence is <= 0 or >= 1)
            throw new ArgumentOutOfRangeException(nameof(familyConfidence), familyConfidence, "Confidence lies strictly between 0 and 1.");
        if (looks == 1)
            return familyConfidence;
        if (looks > MaxExactLooks)
            return 1 - (1 - familyConfidence) / looks;
        var z = PocockBoundary.Critical(looks, 1 - familyConfidence);
        return 1 - PocockBoundary.TwoSidedTail(z);
    }

    /// <summary>The most looks <see cref="ConfidenceForLooks"/> solves exactly; above it the union bound is used.</summary>
    public const int MaxExactLooks = PocockBoundary.MaxLooks;

    /// <summary>
    /// The records with each decision counted once: where two tiers above checked the same decision (<see cref="RecheckRecord.CheckedBy"/>) — on a
    /// ladder of three tiers or more, the middle one that settled it and the teacher that rechecked it — the records of <paramref name="teacherTierId"/>
    /// stand, and where it judged none of them, those of the tier that comes first. Two judgements of one decision are not two decisions.
    /// </summary>
    /// <param name="records">Recheck records of any tiers and slices, in the order they were recorded.</param>
    /// <param name="teacherTierId">The tier whose judgement stands over another's; null when none is declared.</param>
    public static IReadOnlyList<RecheckRecord> OnePerDecision(IEnumerable<RecheckRecord> records, string? teacherTierId = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        static (string, string, string, DateTimeOffset, bool) Key(RecheckRecord r) => (r.TierId, r.SliceKey, r.DecisionId, r.DecidedAt, r.Blind);
        var all = records as IReadOnlyList<RecheckRecord> ?? [.. records];
        var checker = new Dictionary<(string, string, string, DateTimeOffset, bool), string?>(all.Count);
        var twice = false;
        foreach (var r in all)
        {
            if (checker.TryAdd(Key(r), r.CheckedBy) || checker[Key(r)] == r.CheckedBy)
                continue;
            twice = true;
            if (teacherTierId is not null && r.CheckedBy == teacherTierId)
                checker[Key(r)] = teacherTierId;
        }
        return twice ? [.. all.Where(r => checker[Key(r)] == r.CheckedBy)] : all;
    }

    /// <summary>Computes the cell for <paramref name="tierId"/> × <paramref name="sliceKey"/> over [<paramref name="from"/>, <paramref name="to"/>).</summary>
    /// <param name="records">Recheck records, a decision two tiers checked counted once (<see cref="OnePerDecision"/>); those outside the tier, slice or window are ignored, and so is one whose checker was shown the answer it checks (<see cref="RecheckRecord.Blind"/>) — a check that saw the answer agrees with it more often, and the ledger counts only agreement the checker reached alone.</param>
    /// <param name="tierId">The tier whose rechecks the cell counts.</param>
    /// <param name="sliceKey">The slice the cell is about.</param>
    /// <param name="from">Start of the window of decision time (inclusive).</param>
    /// <param name="to">End of the window of decision time (exclusive).</param>
    /// <param name="caught">Must-catch decisions the tier sent up and the tier above confirmed in the window.</param>
    /// <param name="confidence">The confidence of the cell's bounds, strictly between 0 and 1.</param>
    /// <param name="knob">Counts only the records this knob alone would have drawn, re-weighted at its rate (<see cref="KnobSubsample"/>); null counts every record.</param>
    /// <param name="sentUp">
    /// The sample of the decisions the tier sent up, when the tier above does not judge all of them (<c>PoolAccount.SentUp</c>);
    /// null when <paramref name="caught"/> counts them. Not both, and not with <paramref name="knob"/> — a sent-up decision
    /// carries no knob rates to re-weight it by. Agreement is over <paramref name="records"/> alone.
    /// </param>
    /// <param name="sentUpRate">
    /// The least probability a decision sent up in the window was judged at, for <paramref name="sentUp"/>: a sample that reached none
    /// cannot say it, and the lower bounds of the miss rate depend on it. At 1 an empty sample means that nothing was sent up to catch; at 0.1, that
    /// up to nine in ten catches went unseen. Null reads an empty sample as 1, the side on which a tier that catches nothing loses its right — and so
    /// may one that keeps its limit.
    /// </param>
    public static LedgerCell Compute(
        IEnumerable<RecheckRecord> records,
        string tierId,
        string sliceKey,
        DateTimeOffset from,
        DateTimeOffset to,
        int caught = 0,
        double confidence = DefaultConfidence,
        string? knob = null,
        IEnumerable<SentUpRecheck>? sentUp = null,
        double? sentUpRate = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (sentUpRate is { } given && (sentUp is null || !(given > 0 && given <= 1)))
            throw new ArgumentOutOfRangeException(nameof(sentUpRate), given, "The rate of a sample of sent-up decisions lies in (0, 1], and is given with the sample.");
        if (caught < 0)
            throw new ArgumentOutOfRangeException(nameof(caught), caught, "The caught count cannot be negative.");
        if (confidence is <= 0 or >= 1)
            throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Confidence lies strictly between 0 and 1.");

        var window = OnePerDecision(records
            .Where(r => r.TierId == tierId && r.SliceKey == sliceKey && r.DecidedAt >= from && r.DecidedAt < to && r.Blind)).ToList();
        if (knob is not null)
            window = KnobSubsample(window, knob);
        foreach (var r in window)
        {
            if (!(r.Probability > 0 && r.Probability <= 1))
                throw new ArgumentException(
                    $"Recheck of decision '{r.DecisionId}' has probability {r.Probability}; a recheck is drawn at a probability in (0, 1].",
                    nameof(records));
            if (r.Count < 1)
                throw new ArgumentException(
                    $"Recheck record '{r.DecisionId}' has count {r.Count}; a record stands for one recheck or more.",
                    nameof(records));
        }

        List<SentUpRecheck>? sentUpWindow = null;
        if (sentUp is not null)
        {
            if (caught != 0)
                throw new ArgumentException("The sent-up decisions come in as a count or as a sample, not both — one would be counted twice.", nameof(caught));
            if (knob is not null)
                throw new ArgumentException("A knob's sub-sample re-weights records by their knob rates; sent-up decisions carry none.", nameof(knob));
            sentUpWindow = sentUp
                .Where(r => r.TierId == tierId && r.SliceKey == sliceKey && r.DecidedAt >= from && r.DecidedAt < to && r.Blind)
                .ToList();
            foreach (var r in sentUpWindow)
            {
                if (!(r.Probability > 0 && r.Probability <= 1))
                    throw new ArgumentException(
                        $"Sent-up recheck of decision '{r.DecisionId}' has probability {r.Probability}; it is drawn at a probability in (0, 1].",
                        nameof(sentUp));
            }
        }

        // The least rate the sent-up decisions were seen at: what was reached says it, and what was declared where that is less or nothing was reached.
        double? leastSentUpPi = sentUpWindow is { Count: > 0 } ? Math.Min(sentUpWindow.Min(r => r.Probability), sentUpRate ?? 1) : sentUpRate;

        var answered = window.Where(r => r.Outcome != RecheckOutcome.UpperFailed).ToList();
        var failed = Copies(window) - Copies(answered);

        // A record of k stands for k rechecks: its weight is k copies of 1/π.
        double Weight(RecheckRecord r) => r.Count / r.Probability;
        var answeredWeight = answered.Sum(Weight);
        var agreedWeight = answered.Where(r => r.Outcome == RecheckOutcome.Agreed).Sum(Weight);
        var failedWeight = window.Where(r => r.Outcome == RecheckOutcome.UpperFailed).Sum(Weight);
        var z = NormalQuantile(1 - (1 - confidence) / 2);

        double? agreement = null, lower = null, upper = null;
        if (answered.Count > 0)
            agreement = agreedWeight / answeredWeight;
        if (window.Count > 0)
        {
            var allWeight = answeredWeight + failedWeight;
            lower = Wilson(agreedWeight / allWeight, RatioSize(window, r => r.Outcome == RecheckOutcome.Agreed ? 1 : 0), z).Lower;
            upper = Wilson((agreedWeight + failedWeight) / allWeight, RatioSize(window, r => r.Outcome == RecheckOutcome.Disagreed ? 0 : 1), z).Upper;
        }

        var misses = answered.Where(r => r.UpperMustCatch).ToList();
        var missesEstimated = misses.Sum(Weight);
        double? missRate = missesEstimated + caught > 0 ? missesEstimated / (missesEstimated + caught) : null;

        // Every sent-up decision judged: the records are a count of the caught that also names them.
        var sentUpWhole = sentUpWindow is { Count: > 0 } && window.Count > 0 && leastSentUpPi >= 1 - 1e-12;
        var failedSentUp = 0;
        if (sentUpWhole)
        {
            caught = sentUpWindow!.Count(r => !r.UpperFailed && r.UpperMustCatch);
            failedSentUp = sentUpWindow!.Count(r => r.UpperFailed);
            missRate = missesEstimated + caught > 0 ? missesEstimated / (missesEstimated + caught) : null;
        }

        double? missRateUpper = null, missesUpperCount = null;
        if (window.Count > 0)
        {
            var seen = Copies(misses) + failed;
            var smallestPi = window.Min(r => r.Probability);
            var missesUpper = BinomialCountUpperBound(seen, smallestPi, 1 - confidence);
            missesUpperCount = missesUpper;
            if (missesUpper + caught > 0)
                missRateUpper = Math.Max(missesUpper / (missesUpper + caught), missRate ?? 0);
        }

        double? missRateLower = null;
        if (missRate is not null)
        {
            var missesLower = misses.Count == 0 ? 0 : BinomialCountLowerBound(Copies(misses), misses.Max(r => r.Probability), 1 - confidence);
            var caughtMost = caught + failedSentUp;
            missRateLower = missesLower + caughtMost > 0 ? Math.Min(missesLower / (missesLower + caughtMost), missRate.Value) : 0;
        }

        var caughtCount = caught;
        if (sentUpWindow is not null && !sentUpWhole)
        {
            var confirmed = sentUpWindow.Where(r => !r.UpperFailed && r.UpperMustCatch).ToList();
            var caughtEstimated = confirmed.Sum(r => 1.0 / r.Probability);
            caughtCount = (int)Math.Round(caughtEstimated);
            missRate = missesEstimated + caughtEstimated > 0 ? missesEstimated / (missesEstimated + caughtEstimated) : null;
            var probabilities = window.Select(r => r.Probability).Concat(sentUpWindow.Select(r => r.Probability)).ToList();
            if (probabilities.Count > 0 && leastSentUpPi is { } least)
                probabilities.Add(least);
            if (probabilities.Count == 0)
            {
                missRateUpper = null;
                missRateLower = null;
            }
            else
            {
                var (low, high) = SampledMissBounds(
                    Copies(misses), confirmed.Count, failed, sentUpWindow.Count(r => r.UpperFailed),
                    probabilities.Min(), probabilities.Max(), 1 - confidence);
                missRateUpper = missRate is { } point ? Math.Max(high, point) : high;
                missRateLower = missRate is { } p ? Math.Min(low, p) : null;
            }
        }

        var seenAsMissed = Copies(misses) + failed;
        var seenAsCaught = sentUpWindow is null ? caught : sentUpWindow.Count(r => !r.UpperFailed && r.UpperMustCatch);
        var missRateUpperAhead = MissBoundAhead(
            seenAsMissed, seenAsCaught,
            settledPi: window.Count > 0 ? window.Min(r => r.Probability) : 1,
            sentUpPi: sentUpWindow is { Count: > 0 } ? sentUpWindow.Max(r => r.Probability) : 1,
            1 - confidence);
        var bundled = sentUpWindow is null ? null : BundledMissBoundAhead(window, sentUpWindow, 1 - confidence);
        if (bundled is { } byBundle && !(missRateUpperAhead > byBundle.Bound))
            missRateUpperAhead = byBundle.Bound;

        // The other way for the lower bound: a failed recheck is no miss, and a failed one of a sent-up decision may have been a catch.
        double? missRateLowerAhead = null;
        if (missRate is not null)
        {
            var failedUp = sentUpWindow?.Count(r => r.UpperFailed) ?? 0;
            missRateLowerAhead = misses.Count == 0 ? 0 : OddsTurnedBack(
                Math.Min(
                    TeacherLedger.ClopperPearsonLower(Copies(misses), Copies(misses) + seenAsCaught + failedUp, 1 - confidence),
                    BundledMissedShareLower(misses, sentUpWindow, seenAsCaught, 1 - confidence)),
                settledPi: window.Max(r => r.Probability),
                sentUpPi: leastSentUpPi ?? 1);
        }

        return new LedgerCell
        {
            TierId = tierId,
            SliceKey = sliceKey,
            WindowStart = from,
            WindowEnd = to,
            Rechecks = Copies(window),
            UpperFailures = failed,
            EffectiveSampleSize = Math.Min(EffectiveSize(answered.Select(r => (1.0 / r.Probability, r.Count))), BundleSize(answered) ?? double.PositiveInfinity),
            Agreement = agreement,
            AgreementLower = lower,
            AgreementUpper = upper,
            MissesEstimated = missesEstimated,
            Caught = caughtCount,
            SentUpRechecks = sentUpWindow?.Count,
            MissRate = missRate,
            MissRateUpper = missRateUpper,
            MissRateUpperAhead = missRateUpperAhead,
            MustCatchBundles = bundled?.Bundles,
            MissesUpper = missesUpperCount,
            MissRateLower = missRateLower,
            MissRateLowerAhead = missRateLowerAhead,
            Confidence = confidence,
            ConfidenceRankAuc = ConfidenceRankAuc(answered),
        };
    }

    // The chance q that a must-catch decision is missed. One is seen as missed at q·π(settled) and as caught at (1 − q)·π(sent up),
    // so of those seen the missed share s has the odds of q times π(settled)/π(sent up): bound s exactly, then turn the odds back.
    private static double? MissBoundAhead(int missed, int caught, double settledPi, double sentUpPi, double alpha)
    {
        if (missed + caught == 0)
            return null;
        var caughtShare = TeacherLedger.ClopperPearsonLower(caught, missed + caught, alpha);
        return OddsTurnedBack(1 - caughtShare, settledPi, sentUpPi);
    }

    // The chance of a miss from the share of misses among the must-catch decisions seen, when the settled ones are seen at one rate and the sent-up at another.
    private static double OddsTurnedBack(double missedShare, double settledPi, double sentUpPi)
        => missedShare * sentUpPi / (missedShare * sentUpPi + (1 - missedShare) * settledPi);

    // The least share of misses that the bundles seen allow, each bundle an observation between 0 (all caught) and 1 (all missed). Of all such
    // observations with one mean the all-or-nothing ones spread most, so the binomial bound holds for the others. Bundles of different sizes count as
    // Kish's number of them; what is not whole is rounded towards fewer misses among more bundles. 1 where no bundle repeats: the bound on decisions says it all.
    private static double BundledMissedShareLower(List<RecheckRecord> misses, List<SentUpRecheck>? sentUp, int caught, double alpha)
    {
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        long sumSquares = 0;
        foreach (var r in misses)
        {
            if (r.BundleKey is null) sumSquares += r.Count;
            else sizes[r.BundleKey] = sizes.GetValueOrDefault(r.BundleKey) + r.Count;
        }
        if (sentUp is null)
            sumSquares += caught;
        else
        {
            foreach (var r in sentUp.Where(r => r.UpperMustCatch || r.UpperFailed))
            {
                if (r.BundleKey is null) sumSquares++;
                else sizes[r.BundleKey] = sizes.GetValueOrDefault(r.BundleKey) + 1;
            }
            caught = sentUp.Count(r => r.UpperMustCatch || r.UpperFailed);
        }
        if (sizes.Values.All(n => n == 1))
            return 1;
        sumSquares += sizes.Values.Sum(n => (long)n * n);
        var missed = Copies(misses);
        double seen = missed + caught;
        var bundles = seen * seen / sumSquares;
        return TeacherLedger.ClopperPearsonLower((int)Math.Floor(missed / seen * bundles + 1e-9), (int)Math.Ceiling(bundles - 1e-9), alpha);
    }

    // The chance q that a bundle holding a must-catch decision has one missed. A missed bundle is seen as missed at π or more (one of its misses
    // was drawn), and otherwise may be seen as caught by its other decisions; a caught one is seen at 1 at most. So of the bundles seen, the
    // share seen as missed is at least q·π: bound that share exactly, then divide by the smallest π. Null when no bundle repeats among the
    // records, or no sent-up one is named: then the bound on decisions says it all.
    private static (double Bound, int Bundles)? BundledMissBoundAhead(List<RecheckRecord> window, List<SentUpRecheck> sentUp, double alpha)
    {
        if (sentUp.All(r => r.BundleKey is null))
            return null;
        var repeats = window.Select(r => (r.BundleKey, r.Count)).Concat(sentUp.Select(r => (r.BundleKey, Count: 1)))
            .Where(r => r.BundleKey is not null)
            .GroupBy(r => r.BundleKey, StringComparer.Ordinal)
            .Any(g => g.Sum(r => r.Count) > 1);
        if (!repeats)
            return null;

        // A record without a key is a bundle of its own — each of the rechecks it stands for.
        var missedRecords = window.Where(r => r.UpperMustCatch || r.Outcome == RecheckOutcome.UpperFailed).ToList();
        var missedKeys = missedRecords.Where(r => r.BundleKey is not null).Select(r => r.BundleKey!).ToHashSet(StringComparer.Ordinal);
        var missed = missedKeys.Count + missedRecords.Where(r => r.BundleKey is null).Sum(r => r.Count);
        var caughtRecords = sentUp.Where(r => !r.UpperFailed && r.UpperMustCatch).ToList();
        var caught = caughtRecords.Count(r => r.BundleKey is null)
                     + caughtRecords.Where(r => r.BundleKey is not null).Select(r => r.BundleKey!).Distinct(StringComparer.Ordinal).Count(k => !missedKeys.Contains(k));
        if (missed + caught == 0)
            return null;
        var missedShare = 1 - TeacherLedger.ClopperPearsonLower(caught, missed + caught, alpha);
        var settledPi = window.Count > 0 ? window.Min(r => r.Probability) : 1;
        return (Math.Min(1, missedShare / settledPi), missed + caught);
    }

    // The share of the window's must-catch decisions the tier settled, when both the settled and the sent-up ones are seen by
    // sample: the method depends on the probabilities alone (the class remarks), never on which result is narrower.
    private static (double Lower, double Upper) SampledMissBounds(
        int misses, int caught, int failedSettled, int failedSentUp, double smallestPi, double largestPi, double alpha)
    {
        var upperSeen = misses + failedSettled + caught;
        var lowerSeen = misses + caught + failedSentUp;
        if (smallestPi >= 1 - 1e-12)
        {
            return (lowerSeen > 0 ? (double)misses / lowerSeen : 0,
                    upperSeen > 0 ? (double)(misses + failedSettled) / upperSeen : 1);
        }
        if (largestPi - smallestPi < 1e-12)
        {
            return (lowerSeen > 0 ? TeacherLedger.ClopperPearsonLower(misses, lowerSeen, alpha) : 0,
                    upperSeen > 0 ? 1 - TeacherLedger.ClopperPearsonLower(caught, upperSeen, alpha) : 1);
        }
        var missesUpper = BinomialCountUpperBound(misses + failedSettled, smallestPi, alpha / 2);
        var caughtLower = BinomialCountLowerBound(caught, largestPi, alpha / 2);
        var missesLower = BinomialCountLowerBound(misses, largestPi, alpha / 2);
        var caughtUpper = BinomialCountUpperBound(caught + failedSentUp, smallestPi, alpha / 2);
        return (missesLower + caughtUpper > 0 ? missesLower / (missesLower + caughtUpper) : 0,
                missesUpper + caughtLower > 0 ? missesUpper / (missesUpper + caughtLower) : 1);
    }

    /// <summary>
    /// The records <paramref name="knob"/> alone would have drawn, each re-weighted at that knob's
    /// rate. A decision is drawn when one uniform number — fixed by its id and snapshot version —
    /// falls under π, the largest knob rate; it falls under a knob's own rate exactly when that knob
    /// alone would have drawn it. So the sub-sample is a draw at the knob's rate, and the other
    /// knobs' tilt drops out. Records without knob rates or a snapshot version cannot be placed and
    /// are left out.
    /// </summary>
    public static List<RecheckRecord> KnobSubsample(IEnumerable<RecheckRecord> records, string knob)
    {
        var subsample = new List<RecheckRecord>();
        foreach (var r in records)
        {
            if (r.Count != 1)
                throw new ArgumentException(
                    $"Recheck record '{r.DecisionId}' stands for {r.Count} rechecks; a knob's sub-sample draws each decision by its own id, so it takes records of one.",
                    nameof(records));
            if (r.KnobRates is null || r.SnapshotVersion is null || !r.KnobRates.TryGetValue(knob, out var rate) || rate <= 0)
                continue;
            rate = Math.Min(rate, 1.0);
            if (HoneAI.Routing.RecheckDraw.Uniform(r.DecisionId, r.SnapshotVersion) < rate)
                subsample.Add(r with { Probability = rate, Knob = knob });
        }
        return subsample;
    }

    /// <summary>
    /// The window that stands for the last <paramref name="decisions"/> settled decisions before
    /// <paramref name="asOf"/>: the most recent rechecks, taken until their 1/π weights add up to
    /// <paramref name="decisions"/>. A cell over it is the "recent window" promise — a cumulative
    /// promise lags a tier that has moved.
    /// </summary>
    /// <returns>The window start (the oldest decision time taken), or null when there is no recheck.</returns>
    public static DateTimeOffset? RecentWindowStart(
        IEnumerable<RecheckRecord> records, string tierId, string sliceKey, DateTimeOffset asOf, double decisions)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (!(decisions > 0))
            throw new ArgumentOutOfRangeException(nameof(decisions), decisions, "A window stands for a positive number of decisions.");
        double covered = 0;
        DateTimeOffset? start = null;
        foreach (var r in OnePerDecision(records
                     .Where(r => r.TierId == tierId && r.SliceKey == sliceKey && r.DecidedAt < asOf && r.Probability > 0))
                     .OrderByDescending(r => r.DecidedAt))
        {
            start = r.DecidedAt;
            covered += r.Count / r.Probability;
            if (covered >= decisions)
                break;
        }
        return start;
    }

    /// <summary>
    /// The latest window before <paramref name="asOf"/> whose answered, blind rechecks reach an effective sample size of
    /// <paramref name="effectiveSize"/> — the size a cell over it reports (<see cref="LedgerCell.EffectiveSampleSize"/>):
    /// Kish's size of the 1/π weights, and no more than <see cref="BundleSize"/> where records name a bundle. This is the
    /// window to close on when rechecks come in bundles: forty rechecks of four sessions do not reach a size of 35, and
    /// a window counted in rechecks (<see cref="RecentWindowStart"/>) would close on them all the same.
    /// </summary>
    /// <returns>
    /// The window start (the oldest decision time taken), or null when the rechecks before <paramref name="asOf"/> never
    /// reach that size. The size is not monotone in the window — one long bundle can pull it down — so the start returned
    /// is the first, going back in time, at which it is reached.
    /// </returns>
    public static DateTimeOffset? RecentWindowStartOfSize(
        IEnumerable<RecheckRecord> records, string tierId, string sliceKey, DateTimeOffset asOf, double effectiveSize)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (!(effectiveSize > 0))
            throw new ArgumentOutOfRangeException(nameof(effectiveSize), effectiveSize, "A window is closed on a positive effective sample size.");
        var bundles = new Dictionary<string, double>(StringComparer.Ordinal);
        double sum = 0, sumSquares = 0, bundledSquares = 0;
        // Records of one instant enter together: a window is cut by time, so it holds all of them or none.
        foreach (var instant in OnePerDecision(records
                     .Where(r => r.TierId == tierId && r.SliceKey == sliceKey && r.DecidedAt < asOf && r.Probability > 0
                                 && r.Blind && r.Outcome != RecheckOutcome.UpperFailed))
                     .GroupBy(r => r.DecidedAt)
                     .OrderByDescending(g => g.Key))
        {
            foreach (var r in instant)
            {
                var w = 1.0 / r.Probability;
                sum += r.Count * w;
                sumSquares += r.Count * w * w;
                if (r.BundleKey is null)
                {
                    bundledSquares += r.Count * w * w;
                    continue;
                }
                var before = bundles.GetValueOrDefault(r.BundleKey);
                var after = before + r.Count * w;
                bundles[r.BundleKey] = after;
                bundledSquares += after * after - before * before;
            }
            var size = Math.Min(sum * sum / sumSquares, sum * sum / bundledSquares);
            if (size >= effectiveSize * (1 - 1e-12))
                return instant.Key;
        }
        return null;
    }

    /// <summary>
    /// Weighted Mann–Whitney: the probability that a disagreed recheck's confidence is below an
    /// agreed one's, each pair weighted by the product of the two 1/π weights; ties count half.
    /// </summary>
    public static double? ConfidenceRankAuc(IEnumerable<RecheckRecord> answered)
        => RankAuc(answered
            .Where(r => r.Confidence is { } c && !double.IsNaN(c) && r.Outcome != RecheckOutcome.UpperFailed)
            .Select(r => (-r.Confidence!.Value, r.Count / r.Probability, r.Outcome == RecheckOutcome.Disagreed)));

    /// <summary>
    /// Weighted Mann–Whitney over scored observations: the probability that a disagreed one scores
    /// above an agreed one, each pair weighted by the product of their weights; ties count half.
    /// Null without both a disagreed and an agreed observation.
    /// </summary>
    public static double? RankAuc(IEnumerable<(double Score, double Weight, bool Disagreed)> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        var ranked = observations.OrderBy(x => x.Score).ToList();
        var disagreedTotal = ranked.Where(x => x.Disagreed).Sum(x => x.Weight);
        var agreedTotal = ranked.Where(x => !x.Disagreed).Sum(x => x.Weight);
        if (disagreedTotal == 0 || agreedTotal == 0)
            return null;

        // Sweep in score order: for each group of equal score, a disagreed observation wins against
        // every agreed one below it and ties against the ones level with it.
        double agreedBelow = 0, favorable = 0;
        for (var i = 0; i < ranked.Count;)
        {
            var j = i;
            double groupAgreed = 0, groupDisagreed = 0;
            while (j < ranked.Count && ranked[j].Score == ranked[i].Score)
            {
                if (ranked[j].Disagreed) groupDisagreed += ranked[j].Weight; else groupAgreed += ranked[j].Weight;
                j++;
            }
            favorable += groupDisagreed * (agreedBelow + 0.5 * groupAgreed);
            agreedBelow += groupAgreed;
            i = j;
        }
        return favorable / (disagreedTotal * agreedTotal);
    }

    /// <summary>
    /// The sample size a weighted ratio of 0/1 outcomes is judged on: the smaller of Kish's size and the size its own
    /// linearized variance implies, n = p̂(1 − p̂) / V̂ with V̂ = Σw²(y − p̂)² / (Σw)².
    /// </summary>
    /// <remarks>
    /// Kish's size reads the weights alone, which is the variance only when the outcomes do not depend on them. Where
    /// the draw was tilted toward the decisions that fail (what a good selection signal does) the ratio is steadier than
    /// Kish says and the interval merely stays wide; where it was tilted away from them (a signal that points the wrong
    /// way) it is less steady, and an interval on Kish's size covered the true agreement 0.90–0.93 of the time instead of
    /// 0.95 in a Monte Carlo of the ledger. Taking the smaller size widens the interval in that case and leaves
    /// it as it was in every other — uniform weights give the same size both ways, and a window with no variation in its
    /// outcomes (all agreed, none agreed) has no variance estimate and keeps Kish's.
    /// </remarks>
    private static double RatioSize(IReadOnlyList<RecheckRecord> records, Func<RecheckRecord, double> outcome)
    {
        double sum = 0, sumSquares = 0, hit = 0;
        foreach (var r in records)
        {
            var w = 1.0 / r.Probability;
            sum += r.Count * w;
            sumSquares += r.Count * w * w;
            hit += r.Count * w * outcome(r);
        }
        var kish = sum * sum / sumSquares;
        var p = hit / sum;
        double residual = 0;
        foreach (var r in records)
        {
            var w = 1.0 / r.Probability;
            var d = outcome(r) - p;
            residual += r.Count * w * w * d * d;
        }
        var size = kish;
        if (residual > 0)
        {
            var linearized = p * (1 - p) * sum * sum / residual;
            if (linearized < kish * (1 - 1e-9))
                size = linearized;
        }
        return BundleSize(records) is { } bundles && bundles < size ? bundles : size;
    }

    /// <summary>
    /// The size a window of bundled rechecks is judged on at most: Kish's size over the bundles' total weights,
    /// (ΣW)² / ΣW² — the number of bundles when they weigh the same. Null when no record names a bundle (nothing to
    /// correct, and the window's size is exactly what it was).
    /// </summary>
    /// <remarks>
    /// Rechecks of one session or task tend to agree or disagree together, and an interval that counts them as
    /// independent is too narrow: in a simulation with sessions of ten decisions on average and a within-session
    /// correlation of 0.2, the lower bound of a 40-recheck window lay above the true agreement 18 % of the time instead
    /// of 3 %. This is the size that holds whatever the dependence inside a bundle — for a given agreement, a window that
    /// all agrees is likeliest when each bundle moves as one, and then the bundles are the observations. Estimating the
    /// dependence from the window instead (a bundle-level variance) gave narrower intervals that did not hold their level
    /// when a window had few bundles — up to 20 % above the truth — so it is not used. The price is that a tier gains
    /// ground only on a window that holds enough bundles, however many rechecks each has. A record without a key is a
    /// bundle of its own, each of its <see cref="RecheckRecord.Count"/> copies separately.
    /// </remarks>
    public static double? BundleSize(IEnumerable<RecheckRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        Dictionary<string, double>? bundles = null;
        double sum = 0, sumSquares = 0;
        foreach (var r in records)
        {
            var w = 1.0 / r.Probability;
            sum += r.Count * w;
            if (r.BundleKey is null)
            {
                sumSquares += r.Count * w * w;
                continue;
            }
            bundles ??= new Dictionary<string, double>(StringComparer.Ordinal);
            bundles[r.BundleKey] = bundles.GetValueOrDefault(r.BundleKey) + r.Count * w;
        }
        if (bundles is null)
            return null;
        foreach (var total in bundles.Values)
            sumSquares += total * total;
        return sum * sum / sumSquares;
    }

    /// <summary>Kish's effective sample size of weighted observations: (Σw)² / Σw².</summary>
    public static double EffectiveSize(IEnumerable<double> weights)
    {
        double sum = 0, sumSquares = 0;
        foreach (var w in weights)
        {
            sum += w;
            sumSquares += w * w;
        }
        return sumSquares == 0 ? 0 : sum * sum / sumSquares;
    }

    // Kish's size over weights each repeated a number of times — a counted recheck record without its copies.
    private static double EffectiveSize(IEnumerable<(double Weight, int Copies)> weights)
    {
        double sum = 0, sumSquares = 0;
        foreach (var (w, k) in weights)
        {
            sum += k * w;
            sumSquares += k * w * w;
        }
        return sumSquares == 0 ? 0 : sum * sum / sumSquares;
    }

    // The rechecks the records stand for.
    private static int Copies(IEnumerable<RecheckRecord> records) => records.Sum(r => r.Count);

    /// <summary>Wilson score interval for a proportion <paramref name="p"/> observed over <paramref name="n"/> (possibly fractional) trials.</summary>
    public static (double Lower, double Upper) Wilson(double p, double n, double z)
    {
        if (n <= 0)
            return (0, 1);
        var z2 = z * z;
        var denominator = 1 + z2 / n;
        var center = (p + z2 / (2 * n)) / denominator;
        var half = z * Math.Sqrt(p * (1 - p) / n + z2 / (4 * n * n)) / denominator;
        return (Math.Max(0, center - half), Math.Min(1, center + half));
    }

    /// <summary>
    /// The largest count <c>M</c> such that seeing at most <paramref name="seen"/> of <c>M</c>
    /// events, each seen with probability <paramref name="probability"/>, still has probability
    /// above <paramref name="alpha"/>. One-sided exact binomial bound on how many there were.
    /// </summary>
    public static double BinomialCountUpperBound(int seen, double probability, double alpha)
    {
        if (seen < 0) throw new ArgumentOutOfRangeException(nameof(seen));
        if (probability >= 1) return seen;

        // P(X ≤ seen | M) falls as M grows; find the last M where it is still above alpha.
        long low = seen, high = Math.Max(seen + 1, 1);
        while (BinomialCdf(seen, high, probability) > alpha)
        {
            low = high;
            high *= 2;
            if (high > 1L << 40)
                return double.PositiveInfinity;
        }
        while (high - low > 1)
        {
            var mid = low + (high - low) / 2;
            if (BinomialCdf(seen, mid, probability) > alpha) low = mid; else high = mid;
        }
        return low;
    }

    /// <summary>
    /// The smallest count <c>M</c> such that seeing at least <paramref name="seen"/> of <c>M</c> events,
    /// each seen with probability <paramref name="probability"/>, still has probability above
    /// <paramref name="alpha"/>. One-sided exact binomial bound on how few there were.
    /// </summary>
    public static double BinomialCountLowerBound(int seen, double probability, double alpha)
    {
        if (seen < 0) throw new ArgumentOutOfRangeException(nameof(seen));
        if (seen == 0 || probability >= 1) return seen;

        // P(X ≥ seen | M) = 1 − P(X ≤ seen − 1 | M) rises with M; find the first M where it exceeds alpha.
        bool Plausible(long m) => 1 - BinomialCdf(seen - 1, m, probability) > alpha;
        long low = seen, high = seen;
        while (!Plausible(high))
        {
            low = high;
            high *= 2;
            if (high > 1L << 40)
                return double.PositiveInfinity;
        }
        if (high == seen)
            return seen;
        while (high - low > 1)
        {
            var mid = low + (high - low) / 2;
            if (Plausible(mid)) high = mid; else low = mid;
        }
        return high;
    }

    /// <summary>P(X ≤ k) for X ~ Binomial(n, p), summed in log space.</summary>
    public static double BinomialCdf(int k, long n, double p)
    {
        if (k >= n) return 1;
        if (p <= 0) return 1;
        var logP = Math.Log(p);
        var logQ = double.LogP1(-p);
        double total = 0;
        for (var i = 0; i <= k; i++)
            total += Math.Exp(LogChoose(n, i) + i * logP + (n - i) * logQ);
        return Math.Min(1, total);
    }

    private static double LogChoose(long n, long k) => LogGamma(n + 1) - LogGamma(k + 1) - LogGamma(n - k + 1);

    // Lanczos approximation (g = 7, n = 9), accurate to ~1e-15 for positive arguments.
    private static readonly double[] Lanczos =
    [
        0.99999999999980993, 676.5203681218851, -1259.1392167224028, 771.32342877765313,
        -176.61502916214059, 12.507343278686905, -0.13857109526572012, 9.9843695780195716e-6,
        1.5056327351493116e-7,
    ];

    private static double LogGamma(double x)
    {
        if (x < 0.5)
            return Math.Log(Math.PI / Math.Abs(Math.Sin(Math.PI * x))) - LogGamma(1 - x);
        x -= 1;
        var a = Lanczos[0];
        var t = x + 7.5;
        for (var i = 1; i < 9; i++)
            a += Lanczos[i] / (x + i);
        return 0.5 * Math.Log(2 * Math.PI) + (x + 0.5) * Math.Log(t) - t + Math.Log(a);
    }

    /// <summary>The standard normal quantile (Acklam's rational approximation, relative error &lt; 1.2e-9).</summary>
    public static double NormalQuantile(double p)
    {
        if (p is <= 0 or >= 1)
            throw new ArgumentOutOfRangeException(nameof(p), p, "A quantile lies strictly between 0 and 1.");

        double[] a = [-3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00];
        double[] b = [-5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01, -1.328068155288572e+01];
        double[] c = [-7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00];
        double[] d = [7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00];
        const double low = 0.02425, high = 1 - low;

        if (p < low)
        {
            var q = Math.Sqrt(-2 * Math.Log(p));
            return (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) /
                   ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        if (p > high)
        {
            var q = Math.Sqrt(-2 * Math.Log(1 - p));
            return -(((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) /
                    ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        var r = p - 0.5;
        var s = r * r;
        return (((((a[0] * s + a[1]) * s + a[2]) * s + a[3]) * s + a[4]) * s + a[5]) * r /
               (((((b[0] * s + b[1]) * s + b[2]) * s + b[3]) * s + b[4]) * s + 1);
    }
}
