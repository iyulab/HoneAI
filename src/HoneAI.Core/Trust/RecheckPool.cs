using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HoneAI.Trust;

/// <summary>The reach of a tier in a slice over a window: how many of its pooled decisions a judge reached.</summary>
/// <param name="TierId">The tier measured.</param>
/// <param name="SliceKey">The slice.</param>
/// <param name="Pooled">Decisions pooled.</param>
/// <param name="Reached">Of those, the ones a judge answered, passed or could not tell.</param>
/// <param name="Unsure">Of the reached, the ones the judge could not tell (<see cref="PoolResponseKind.Unsure"/>) — in <paramref name="Reached"/>, but with no record in the account.</param>
public sealed record PoolReach(string TierId, string SliceKey, int Pooled, int Reached, int Unsure = 0)
{
    /// <summary>The share reached, r — what each reached decision's π is multiplied by.</summary>
    public double Rate => Pooled == 0 ? 0 : (double)Reached / Pooled;
}

/// <summary>
/// What a judging session mixes in besides rechecks — shares of the session, together under 1 — so planted items,
/// repeats and second opinions reach the judge among the rechecks, looking the same.
/// </summary>
public sealed record SessionMix
{
    /// <summary>Rechecks only.</summary>
    public static SessionMix RechecksOnly { get; } = new();

    /// <summary>The share of planted items — the judge's own measurement.</summary>
    public double PlantShare { get; init; }

    /// <summary>The share of repeats — decisions this judge answered at least <see cref="MinimumRepeatGap"/> ago.</summary>
    public double RepeatShare { get; init; }

    /// <summary>The share of second opinions — decisions another judge answered.</summary>
    public double SecondOpinionShare { get; init; }

    /// <summary>How long before an answered decision comes back to the same judge as a repeat — long enough not to be remembered.</summary>
    public TimeSpan MinimumRepeatGap { get; init; } = TimeSpan.FromDays(7);

    internal IEnumerable<(PoolPurpose Purpose, double Share)> Shares =>
        [(PoolPurpose.Plant, PlantShare), (PoolPurpose.Repeat, RepeatShare), (PoolPurpose.SecondOpinion, SecondOpinionShare)];

    /// <summary>
    /// One session of <paramref name="count"/> items: the mixed-in shares taken from <paramref name="mixIns"/>, the rest from
    /// <paramref name="reals"/> — the decision of <see cref="RecheckPool.PresentAsync"/> without a pool, for a caller that keeps its own
    /// queue of questions. How many of each purpose is the share of <paramref name="count"/> (a purpose with fewer candidates gives
    /// its place to reals); which candidates, and which places in the session the mixed-in items take, are fixed by
    /// <paramref name="sessionKey"/> and the candidate's id alone — never by what the item holds, so a planted item cannot be told
    /// from its place or its kind. <paramref name="reals"/> keep the caller's order (its priorities) in the places left to them.
    /// The same arguments deal the same session.
    /// </summary>
    /// <param name="sessionKey">The session's key — a reviewer's pseudonymous key and whatever the caller wants a new deal for.</param>
    /// <param name="count">How many items the session shows.</param>
    /// <param name="reals">The caller's own questions, in its order; the first ones fill the places the mix leaves.</param>
    /// <param name="mixIns">The candidates of each mixed-in purpose (<see cref="PoolPurpose.Plant"/>, <see cref="PoolPurpose.Repeat"/>,
    /// <see cref="PoolPurpose.SecondOpinion"/>) the caller has already found eligible for this reviewer; an absent purpose has none.</param>
    /// <exception cref="ArgumentException">A <see cref="PoolPurpose.Recheck"/> key in <paramref name="mixIns"/>, or an id given twice in one list.</exception>
    public IReadOnlyList<SessionSlot> Deal(
        string sessionKey, int count, IReadOnlyList<string> reals, IReadOnlyDictionary<PoolPurpose, IReadOnlyList<string>>? mixIns = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentNullException.ThrowIfNull(reals);
        Validate();
        Distinct(reals, nameof(reals));
        if (mixIns is not null)
        {
            if (mixIns.ContainsKey(PoolPurpose.Recheck))
                throw new ArgumentException("Rechecks are the caller's own questions (reals), not a mixed-in purpose.", nameof(mixIns));
            foreach (var list in mixIns.Values)
                Distinct(list, nameof(mixIns));
        }

        var chosen = new List<SessionSlot>();
        foreach (var (purpose, share) in Shares)
        {
            if (mixIns is null || !mixIns.TryGetValue(purpose, out var candidates))
                continue;
            chosen.AddRange(candidates
                .OrderBy(id => Order(sessionKey, purpose, id))
                .Take((int)Math.Round(count * share, MidpointRounding.AwayFromZero))
                .Select(id => new SessionSlot(id, purpose)));
        }
        var taken = reals.Take(Math.Max(0, count - chosen.Count)).Select(id => new SessionSlot(id, PoolPurpose.Recheck)).ToList();

        // The places: every chosen item ranked by its number; the mixed-in ones keep theirs, the reals fill the rest in order.
        var pattern = chosen.Concat(taken).OrderBy(slot => Order(sessionKey, slot.Purpose, slot.Id)).Take(count).ToList();
        var nextReal = 0;
        return [.. pattern.Select(slot => slot.Purpose == PoolPurpose.Recheck ? taken[nextReal++] : slot)];
    }

    /// <summary>
    /// For a caller whose queue shows its questions one at a time rather than as a session: whether a mixed-in item goes just before
    /// the question <paramref name="anchorId"/>, and which — <c>null</c> when none does. Whether one goes, and of which purpose, follows
    /// from <paramref name="sessionKey"/> and <paramref name="anchorId"/> alone, and nothing else in the queue (questions arriving,
    /// others answered and gone) moves the decision for a question already shown. The shares keep their meaning — of everything the
    /// reviewer is shown — so each question draws a mixed-in item of a purpose with chance share ÷ (1 − the shares together); at most
    /// one goes before a question, so the shares together may not pass one half here. Which
    /// candidate follows from the key, the anchor and the candidate's id, never from what the item holds or the list's order; adding a
    /// candidate changes the pick only when it ranks first. The candidates are given per place — the caller passes the ones eligible
    /// next to this question (its slice, not yet seen by this reviewer); a purpose drawn with no candidate leaves the question alone.
    /// Once a mixed-in item has been shown, the caller keeps it with its anchor: the eligible set can change later, and with it the pick.
    /// </summary>
    /// <param name="sessionKey">The reviewer's pseudonymous key and whatever the caller wants a new draw for.</param>
    /// <param name="anchorId">The caller's question about to be shown.</param>
    /// <param name="mixIns">The candidates of each mixed-in purpose eligible at this place; an absent purpose has none.</param>
    /// <exception cref="ArgumentException">A <see cref="PoolPurpose.Recheck"/> key in <paramref name="mixIns"/>, or an id given twice in one list.</exception>
    /// <exception cref="InvalidOperationException">The mixed-in shares together pass one half.</exception>
    public SessionSlot? MixInBefore(string sessionKey, string anchorId, IReadOnlyDictionary<PoolPurpose, IReadOnlyList<string>>? mixIns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(anchorId);
        Validate();
        if (mixIns is not null)
        {
            if (mixIns.ContainsKey(PoolPurpose.Recheck))
                throw new ArgumentException("Rechecks are the caller's own questions, not a mixed-in purpose.", nameof(mixIns));
            foreach (var list in mixIns.Values)
                Distinct(list, nameof(mixIns));
        }

        var mixed = PlantShare + RepeatShare + SecondOpinionShare;
        if (mixed > 0.5)
            throw new InvalidOperationException(
                "One mixed-in item at most goes before each question, so the shares together cannot pass one half here; use Deal for a whole session.");

        // A draw in [0, 1) fixed by the reviewer and the question, laid over the per-question chances one after another: a share s
        // of everything shown is s ÷ (1 − mixed) per question, since the questions themselves are 1 − mixed of it.
        var draw = (Hash(sessionKey + "\nbefore\n" + anchorId) >> 11) * (1.0 / (1UL << 53));
        var edge = 0.0;
        foreach (var (purpose, share) in Shares)
        {
            edge += share / (1 - mixed);
            if (draw >= edge)
                continue;
            if (mixIns is null || !mixIns.TryGetValue(purpose, out var candidates) || candidates.Count == 0)
                return null;
            var place = sessionKey + "\n" + anchorId;
            return new SessionSlot(candidates.MinBy(id => Order(place, purpose, id))!, purpose);
        }
        return null;
    }

    // A number fixed by the session, the purpose and the id: an order nothing about the item can sway.
    internal static ulong Order(string sessionKey, PoolPurpose purpose, string id) => Hash(sessionKey + "\n" + purpose + "\n" + id);

    private static ulong Hash(string text)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
        return BinaryPrimitives.ReadUInt64BigEndian(hash);
    }

    private static void Distinct(IReadOnlyList<string> ids, string name)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id, name);
            if (!seen.Add(id))
                throw new ArgumentException($"'{id}' is given twice.", name);
        }
    }

    internal void Validate()
    {
        if (Shares.Any(s => !(s.Share >= 0)) || !(PlantShare + RepeatShare + SecondOpinionShare < 1))
            throw new InvalidOperationException("Mixed-in shares are not negative and together under 1 — a session is mostly rechecks.");
        if (MinimumRepeatGap < TimeSpan.Zero)
            throw new InvalidOperationException("MinimumRepeatGap is not negative.");
    }
}

/// <summary>One place of a dealt session (<see cref="SessionMix.Deal"/>): the id the caller gave and why it is shown.</summary>
public sealed record SessionSlot(string Id, PoolPurpose Purpose);

/// <summary>What a closed window of the pool gives the ledger.</summary>
/// <param name="Closed">
/// Every item decided in the window has been answered, passed or has expired. Until then the reach is not known and
/// nothing is given: an item still waiting could yet be reached.
/// </param>
/// <param name="Records">The rechecks of settled decisions, one per reached item, at π × r.</param>
/// <param name="Reach">The reach per tier and slice, over settled and sent-up decisions together — they share one queue.</param>
public sealed record PoolAccount(bool Closed, IReadOnlyList<RecheckRecord> Records, IReadOnlyList<PoolReach> Reach)
{
    /// <summary>
    /// The reached decisions the tier had sent up (<see cref="PoolItem.SentUp"/>), at π × r — what
    /// <see cref="TrustLedger.Compute"/> takes beside <see cref="Records"/> when sent-up decisions are seen by sample.
    /// </summary>
    public IReadOnlyList<SentUpRecheck> SentUp { get; init; } = [];
}

/// <summary>
/// The recheck pool for a judge that comes when it comes: drawn decisions wait in it (<see cref="IRecheckPoolStore"/>),
/// a judge is shown them in an order that has nothing to do with the decisions, and when a window closes the reached
/// ones become rechecks for the ledger.
/// </summary>
/// <remarks>
/// <para>
/// What makes an unreached item ignorable is the order: it is fixed by a hash of the decision id and the session, so
/// whether an item is reached depends on how much the judge had time for, not on the item. The reached items are then
/// a random thinning of the pooled ones, at the rate r the window shows — each counts at π × r, and an unreached or
/// expired item is left out rather than counted as a failure. An item the judge saw and passed is a failure of the
/// tier above, counted at both ends of an interval as an abstention is.
/// </para>
/// <para>
/// The reach is measured per tier and slice over the window. Within it the assumption is that reach does not depend on
/// the item — what the hashed order buys — and not on when in the window the decision came; a consumer whose judges
/// come in bursts sets windows short enough that a burst covers them evenly.
/// </para>
/// </remarks>
public static class RecheckPool
{
    /// <summary>
    /// Up to <paramref name="count"/> items to show <paramref name="reviewerKey"/> now — rechecks, with planted items,
    /// repeats and second opinions mixed in at the shares of <paramref name="mix"/> — in an order fixed by the decision,
    /// the purpose and <paramref name="sessionKey"/>, never by the item. A recheck is held for the reviewer until
    /// <paramref name="now"/> + <paramref name="hold"/>; one already answered, expired, or held by someone else is not
    /// offered, and the reviewer's own unexpired holds are offered before anyone else's free ones. A share with nothing to offer is filled with rechecks.
    /// </summary>
    /// <param name="store">The pool.</param>
    /// <param name="reviewerKey">Who is judging — a pseudonymous key.</param>
    /// <param name="sessionKey">This session's key — a new one deals a new order.</param>
    /// <param name="count">How many to offer.</param>
    /// <param name="now">Now.</param>
    /// <param name="hold">How long an offered recheck stays theirs.</param>
    /// <param name="tierId">Only items of this measured tier; every tier when null.</param>
    /// <param name="mix">What else to mix in; rechecks only when null.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static async Task<IReadOnlyList<PoolPresentation>> PresentAsync(
        IRecheckPoolStore store, string reviewerKey, string sessionKey, int count, DateTimeOffset now, TimeSpan hold,
        string? tierId = null, SessionMix? mix = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if (hold <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(hold), hold, "A hold lasts some time.");
        mix ??= SessionMix.RechecksOnly;
        mix.Validate();

        var rechecks = new List<(PoolItem Item, bool Own)>();
        var candidates = new Dictionary<PoolPurpose, List<PoolItem>>
        {
            [PoolPurpose.Plant] = [],
            [PoolPurpose.Repeat] = [],
            [PoolPurpose.SecondOpinion] = [],
        };
        await foreach (var entry in store.ReadAsync(DateTimeOffset.MinValue, now, cancellationToken).ConfigureAwait(false))
        {
            var item = entry.Item;
            if (tierId is not null && item.TierId != tierId)
                continue;
            bool AnsweredBy(PoolPurpose purpose) => entry.ResponsesOf(purpose).Any(r => r.ReviewerKey == reviewerKey);

            if (item.Kind == PoolItemKind.Plant)
            {
                if (item.ExpiresAt > now && !AnsweredBy(PoolPurpose.Plant))
                    candidates[PoolPurpose.Plant].Add(item);
                continue;
            }
            if (entry.Response is { } first)
            {
                // Answered: a repeat for the one who answered (after a while, so it is not remembered), a second
                // opinion for anyone else — each once per judge.
                if (first.Kind == PoolResponseKind.Answered && first.ReviewerKey == reviewerKey)
                {
                    if (now - first.RespondedAt >= mix.MinimumRepeatGap && !AnsweredBy(PoolPurpose.Repeat))
                        candidates[PoolPurpose.Repeat].Add(item);
                }
                else if (first.Kind == PoolResponseKind.Answered && first.ReviewerKey is not null && !AnsweredBy(PoolPurpose.SecondOpinion))
                {
                    candidates[PoolPurpose.SecondOpinion].Add(item);
                }
                continue;
            }
            if (item.ExpiresAt <= now)
                continue;
            var held = entry.Lease is { } lease && lease.Until > now;
            var own = held && entry.Lease!.ReviewerKey == reviewerKey;
            if (!held || own)
                rechecks.Add((item, own));
        }

        // The pool's items under one id each — tier and decision, as the order has always been keyed.
        static string Id(PoolItem item) => item.TierId + "\n" + item.DecisionId;
        var byId = new Dictionary<(PoolPurpose, string), PoolItem>();
        foreach (var (purpose, list) in candidates)
            foreach (var item in list)
                byId[(purpose, Id(item))] = item;
        // The reviewer's own unexpired holds first, then the rest in the session's order.
        var reals = rechecks
            .OrderByDescending(x => x.Own)
            .ThenBy(x => SessionMix.Order(sessionKey, PoolPurpose.Recheck, Id(x.Item)))
            .Select(x => x.Item)
            .ToList();
        foreach (var item in reals)
            byId[(PoolPurpose.Recheck, Id(item))] = item;

        var dealt = mix.Deal(sessionKey, count, [.. reals.Select(Id)],
            candidates.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)[.. c.Value.Select(Id)]));
        var shown = dealt.Select(slot => (Item: byId[(slot.Purpose, slot.Id)], slot.Purpose)).ToList();

        foreach (var (item, _) in shown.Where(c => c.Purpose == PoolPurpose.Recheck))
            await store.LeaseAsync(new PoolLease(item.DecisionId, item.TierId, reviewerKey, now + hold), cancellationToken).ConfigureAwait(false);
        return [.. shown.Select(c => new PoolPresentation(c.Item.DecisionId, c.Item.TierId, c.Item.SliceKey, c.Item.InputRef, c.Purpose))];
    }

    /// <summary>
    /// The rechecks the window [<paramref name="from"/>, <paramref name="to"/>) of decision time gives the ledger, once
    /// it is closed at <paramref name="now"/>.
    /// </summary>
    public static async Task<PoolAccount> AccountAsync(
        IRecheckPoolStore store, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var entries = new List<PoolEntry>();
        await foreach (var entry in store.ReadAsync(from, to, cancellationToken).ConfigureAwait(false))
            entries.Add(entry);
        return Account(entries, now);
    }

    /// <summary>The account of <paramref name="entries"/> — one window's — at <paramref name="now"/>.</summary>
    public static PoolAccount Account(IReadOnlyCollection<PoolEntry> entries, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entries);
        entries = entries.Where(e => e.Item.Kind == PoolItemKind.Recheck).ToList();
        var reach = entries
            .GroupBy(e => (e.Item.TierId, e.Item.SliceKey))
            .OrderBy(g => g.Key.TierId, StringComparer.Ordinal).ThenBy(g => g.Key.SliceKey, StringComparer.Ordinal)
            .Select(g => new PoolReach(g.Key.TierId, g.Key.SliceKey, g.Count(), g.Count(e => e.Response is not null),
                g.Count(e => e.Response?.Kind == PoolResponseKind.Unsure)))
            .ToList();
        if (entries.Any(e => e.Response is null && e.Item.ExpiresAt > now))
            return new PoolAccount(false, [], reach);

        var rate = reach.ToDictionary(r => (r.TierId, r.SliceKey), r => r.Rate);
        var judged = entries
            .Where(e => e.Response is not null && e.Response.Kind != PoolResponseKind.Unsure)
            .OrderBy(e => e.Item.DecidedAt)
            .ToList();
        var records = judged
            .Where(e => !e.Item.SentUp)
            .Select(e => Record(e.Item, e.Response!, rate[(e.Item.TierId, e.Item.SliceKey)]))
            .ToList();
        var sentUp = judged
            .Where(e => e.Item.SentUp)
            .Select(e => SentUpRecord(e.Item, e.Response!, rate[(e.Item.TierId, e.Item.SliceKey)]))
            .ToList();
        return new PoolAccount(true, records, reach) { SentUp = sentUp };
    }

    private static RecheckRecord Record(PoolItem item, PoolResponse response, double reachRate) => new()
    {
        DecisionId = item.DecisionId,
        TierId = item.TierId,
        SliceKey = item.SliceKey,
        DecidedAt = item.DecidedAt,
        Probability = item.Probability * reachRate,
        Knob = item.Knob,
        KnobRates = item.KnobRates,
        SnapshotVersion = item.SnapshotVersion,
        Outcome = response.Kind == PoolResponseKind.Skipped
            ? RecheckOutcome.UpperFailed
            : response.Outcome ?? throw new InvalidOperationException(
                $"The answer to '{item.DecisionId}' says neither agreed nor disagreed."),
        UpperMustCatch = response.Kind == PoolResponseKind.Answered && response.UpperMustCatch,
        Confidence = item.Confidence,
        Risk = item.Risk,
        Weight = item.Weight,
        CheckedBy = response.CheckedBy,
        CheckedByVersion = response.CheckedByVersion,
        Blind = true,
        BundleKey = item.BundleKey,
    };

    private static SentUpRecheck SentUpRecord(PoolItem item, PoolResponse response, double reachRate) => new()
    {
        DecisionId = item.DecisionId,
        TierId = item.TierId,
        SliceKey = item.SliceKey,
        DecidedAt = item.DecidedAt,
        Probability = item.Probability * reachRate,
        UpperFailed = response.Kind == PoolResponseKind.Skipped,
        UpperMustCatch = response.Kind == PoolResponseKind.Answered && response.UpperMustCatch,
        CheckedBy = response.CheckedBy,
        CheckedByVersion = response.CheckedByVersion,
        Blind = true,
        BundleKey = item.BundleKey,
    };
}
