using System;
using System.Collections.Generic;
using System.Linq;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// <see cref="SessionMix.Deal"/> — the session's mix decided without a pool, for a caller with its own question queue: the
/// shares as counts, the caller's order kept for its questions, the planted items placed and picked by key and id alone.
/// </summary>
public class SessionMixDealTests
{
    private static readonly string[] Questions = [.. Enumerable.Range(0, 30).Select(i => $"q{i}")];
    private static readonly string[] Plants = [.. Enumerable.Range(0, 12).Select(i => $"p{i}")];
    private static readonly SessionMix Mix = new() { PlantShare = 0.2 };

    private static IReadOnlyDictionary<PoolPurpose, IReadOnlyList<string>> PlantsOnly(IReadOnlyList<string> plants)
        => new Dictionary<PoolPurpose, IReadOnlyList<string>> { [PoolPurpose.Plant] = plants };

    [Fact]
    public void TheShare_IsACount_AndTheQuestionsKeepTheCallersOrder()
    {
        var session = Mix.Deal("reviewer-7", 20, Questions, PlantsOnly(Plants));

        Assert.Equal(20, session.Count);
        Assert.Equal(4, session.Count(s => s.Purpose == PoolPurpose.Plant));
        Assert.Equal(Questions.Take(16), session.Where(s => s.Purpose == PoolPurpose.Recheck).Select(s => s.Id));
        Assert.True(session.Take(10).Select(s => s.Purpose).Distinct().Count() > 1, "planted items are spread, not stacked at one end");
    }

    [Fact]
    public void TheSameArguments_DealTheSameSession_AndAnotherKeyAnother()
    {
        var once = Mix.Deal("reviewer-7", 20, Questions, PlantsOnly(Plants));
        var again = Mix.Deal("reviewer-7", 20, Questions, PlantsOnly([.. Plants.Reverse()]));
        var other = Mix.Deal("reviewer-8", 20, Questions, PlantsOnly(Plants));

        Assert.Equal(once, again);                       // the candidates' order does not matter, only their ids
        Assert.NotEqual(once, other);
    }

    [Fact]
    public void WhichPlant_AndWhere_DoNotDependOnTheOtherCandidatesOrQuestions()
    {
        // A planted item's pick is its rank by key and id: adding a candidate that ranks lower changes nothing.
        var session = Mix.Deal("reviewer-7", 20, Questions, PlantsOnly(Plants));
        var picked = session.Where(s => s.Purpose == PoolPurpose.Plant).Select(s => s.Id).ToHashSet();
        var unpicked = Plants.Except(picked).ToList();
        var withFewer = Mix.Deal("reviewer-7", 20, Questions, PlantsOnly([.. picked, .. unpicked.Take(2)]));

        Assert.Equal(picked, withFewer.Where(s => s.Purpose == PoolPurpose.Plant).Select(s => s.Id).ToHashSet());
    }

    [Fact]
    public void APurposeWithTooFewCandidates_GivesItsPlacesToQuestions()
    {
        var session = Mix.Deal("reviewer-7", 20, Questions, PlantsOnly(["p0"]));

        Assert.Equal(20, session.Count);
        Assert.Single(session, s => s.Purpose == PoolPurpose.Plant);
        Assert.Equal(19, session.Count(s => s.Purpose == PoolPurpose.Recheck));
        // Too few of both: the session is shorter, and the share stays a share of the count asked for.
        var short_ = Mix.Deal("reviewer-7", 20, ["q0", "q1"], PlantsOnly(["p0", "p1", "p2", "p3", "p4"]));
        Assert.Equal((4, 2), (short_.Count(s => s.Purpose == PoolPurpose.Plant), short_.Count(s => s.Purpose == PoolPurpose.Recheck)));
    }

    [Fact]
    public void Refusals()
    {
        Assert.Throws<ArgumentException>(() => Mix.Deal("k", 5, ["q0", "q0"]));
        Assert.Throws<ArgumentException>(() => Mix.Deal("k", 5, Questions, PlantsOnly(["p0", "p0"])));
        Assert.Throws<ArgumentException>(() => Mix.Deal("k", 5, Questions,
            new Dictionary<PoolPurpose, IReadOnlyList<string>> { [PoolPurpose.Recheck] = ["x"] }));
        Assert.Throws<InvalidOperationException>(() => new SessionMix { PlantShare = 0.7, RepeatShare = 0.3 }.Deal("k", 5, Questions));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mix.Deal("k", 0, Questions));
    }
}
