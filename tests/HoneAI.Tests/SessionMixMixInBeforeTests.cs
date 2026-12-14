using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// <see cref="SessionMix.MixInBefore"/> — the mix for a queue that shows its questions one at a time: decided per question by key
/// and question alone, so the queue around it cannot move it, with the candidates given per place.
/// </summary>
public class SessionMixMixInBeforeTests
{
    private static readonly string[] Questions = [.. Enumerable.Range(0, 4000).Select(i => $"q{i}")];
    private static readonly SessionMix Mix = new() { PlantShare = 0.1, RepeatShare = 0.05 };

    private static Dictionary<PoolPurpose, IReadOnlyList<string>> Candidates(string slice) => new()
    {
        [PoolPurpose.Plant] = [.. Enumerable.Range(0, 8).Select(i => $"{slice}-p{i}")],
        [PoolPurpose.Repeat] = [.. Enumerable.Range(0, 8).Select(i => $"{slice}-r{i}")],
    };

    [Fact]
    public void TheShares_AreOfEverythingShown_AsInADealtSession()
    {
        var slots = Questions.Select(q => Mix.MixInBefore("reviewer-7", q, Candidates("a"))).ToList();
        var shown = Questions.Length + slots.Count(s => s is not null);

        var plants = slots.Count(s => s?.Purpose == PoolPurpose.Plant) / (double)shown;
        var repeats = slots.Count(s => s?.Purpose == PoolPurpose.Repeat) / (double)shown;
        Assert.InRange(plants, 0.085, 0.115);    // 0.1 of what is shown, give or take about four standard errors
        Assert.InRange(repeats, 0.038, 0.062);
        Assert.DoesNotContain(slots, s => s?.Purpose == PoolPurpose.SecondOpinion);
    }

    [Fact]
    public void SharesTogetherPastOneHalf_AreRefused_OneItemGoesBeforeAQuestionAtMost()
    {
        var half = new SessionMix { PlantShare = 0.5 };
        Assert.All(Questions.Take(200), q => Assert.Equal(PoolPurpose.Plant, half.MixInBefore("reviewer-7", q, Candidates("a"))!.Purpose));
        Assert.Throws<InvalidOperationException>(() => new SessionMix { PlantShare = 0.4, RepeatShare = 0.2 }.MixInBefore("reviewer-7", "q0", Candidates("a")));
    }

    [Fact]
    public void TheDecisionForAQuestion_DoesNotDependOnTheRestOfTheQueue()
    {
        // Asked in another order, with half the questions gone: each remaining question gets the same answer.
        var first = Questions.ToDictionary(q => q, q => Mix.MixInBefore("reviewer-7", q, Candidates("a")));
        foreach (var q in Questions.Where((_, i) => i % 2 == 0).Reverse())
            Assert.Equal(first[q], Mix.MixInBefore("reviewer-7", q, Candidates("a")));
    }

    [Fact]
    public void TheCandidates_ArePerPlace_AndTheirOrderDoesNotMatter()
    {
        var mixed = Questions.Select(q => (q, slot: Mix.MixInBefore("reviewer-7", q, Candidates("a")))).Where(x => x.slot is not null).ToList();
        Assert.NotEmpty(mixed);

        foreach (var (q, slot) in mixed.Take(50))
        {
            var reversed = Candidates("a").ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)[.. kv.Value.Reverse()]);
            Assert.Equal(slot, Mix.MixInBefore("reviewer-7", q, reversed));

            var otherSlice = Mix.MixInBefore("reviewer-7", q, Candidates("b"));
            Assert.Equal(slot!.Purpose, otherSlice!.Purpose);       // whether and what kind: the question's
            Assert.StartsWith("b-", otherSlice.Id);                 // which one: from the place's own candidates
        }
    }

    [Fact]
    public void ThePicks_SpreadOverTheCandidates_AndAnotherReviewerDrawsAnew()
    {
        var picks = Questions.Select(q => Mix.MixInBefore("reviewer-7", q, Candidates("a"))).OfType<SessionSlot>()
            .Where(s => s.Purpose == PoolPurpose.Plant).Select(s => s.Id).Distinct().Count();
        Assert.Equal(8, picks);

        var differ = Questions.Count(q => Mix.MixInBefore("reviewer-7", q, Candidates("a")) != Mix.MixInBefore("reviewer-8", q, Candidates("a")));
        Assert.True(differ > Questions.Length / 20, "another reviewer's draw is its own");
    }

    [Fact]
    public void ADrawnPurposeWithNoCandidate_LeavesTheQuestionAlone()
    {
        var plantOnly = new Dictionary<PoolPurpose, IReadOnlyList<string>> { [PoolPurpose.Plant] = ["p0"] };
        var slots = Questions.Select(q => (with: Mix.MixInBefore("reviewer-7", q, Candidates("a")), only: Mix.MixInBefore("reviewer-7", q, plantOnly))).ToList();

        Assert.All(slots.Where(s => s.with?.Purpose == PoolPurpose.Repeat), s => Assert.Null(s.only));
        Assert.All(slots.Where(s => s.with?.Purpose == PoolPurpose.Plant), s => Assert.Equal(new SessionSlot("p0", PoolPurpose.Plant), s.only));
        Assert.All(Questions, q => Assert.Null(Mix.MixInBefore("reviewer-7", q, null)));
        Assert.All(Questions.Take(200), q => Assert.Null(SessionMix.RechecksOnly.MixInBefore("reviewer-7", q, Candidates("a"))));
    }

    [Fact]
    public void ARecheckKey_OrAnIdGivenTwice_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => Mix.MixInBefore("reviewer-7", "q0",
            new Dictionary<PoolPurpose, IReadOnlyList<string>> { [PoolPurpose.Recheck] = ["x"] }));
        Assert.Throws<ArgumentException>(() => Mix.MixInBefore("reviewer-7", "q0",
            new Dictionary<PoolPurpose, IReadOnlyList<string>> { [PoolPurpose.Plant] = ["x", "x"] }));
        Assert.Throws<ArgumentException>(() => Mix.MixInBefore("reviewer-7", " ", Candidates("a")));
    }
}
