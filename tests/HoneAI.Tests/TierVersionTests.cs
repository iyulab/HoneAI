using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HoneAI.Learning;
using HoneAI.Routing;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// A standing belongs to one version of a tier. A model behind a server changes when somebody promotes another one, and the program that asks it is not
/// told: what the new one answers is recorded and not settled, and what the old one showed is not counted for it.
/// </summary>
public sealed class TierVersionTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private static readonly ISettlementPolicy<string> Settlement = SettlementPolicy.Categorical(["normal"], ["defect"]);
    private static readonly string Key = WindowCloseState.Key("model", "line-a");

    private static readonly ControllerPolicy Policy = new(
        new LifecyclePolicy
        {
            Targets = new TrustTargets { Agreement = 0.95, DetectableDrop = 0.03, MissLimit = 0.05, Deadline = Week },
            Margin = 0.01,
            MinimumEffectiveSample = 100,
            MinimumDwell = Week,
        },
        new IssuePolicy { SoftLife = Week, HardLife = TimeSpan.FromDays(8), ActiveRate = 0.5 },
        new Dictionary<string, double> { ["people"] = 1_000 });

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "honeai-version-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = Start;
    private string _served = "exp-001";
    private Func<int, string> _model = Truth;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static string Truth(int n) => n % 5 == 0 ? "defect" : "normal";

    private JsonlRecheckStore Rechecks => new(Path.Combine(_dir, "rechecks.jsonl"));
    private JsonlSentUpRecheckStore SentUp => new(Path.Combine(_dir, "sent-up.jsonl"));
    private JsonlWindowCloseState State => new(Path.Combine(_dir, "state.jsonl"));
    private WindowCloser Closer => new(Rechecks, new JsonlPlantStore(Path.Combine(_dir, "plants.jsonl")), State, SentUp);

    private TieredRouter<int, string> Router(PolicySnapshot? snapshot)
    {
        var model = Judge.From<int, string>(new Tier { Id = "model", Kind = JudgeKind.Ml, Version = "as served", CostRank = 1 },
            (n, _, _) => ValueTask.FromResult(JudgeVerdict<string>.Answer(_model(n), 0.9, version: _served)));
        var person = Judge.From<int, string>(new Tier { Id = "person", Kind = JudgeKind.Human, Version = "1", CostRank = 2 },
            (n, _, _) => ValueTask.FromResult(JudgeVerdict<string>.Answer(Truth(n))));
        return new TieredRouter<int, string>([model, person], Settlement, SliceKey.From<int>("k", _ => "line-a"), n => $"d{n}", () => snapshot,
            new TieredRouterOptions { Clock = () => _now });
    }

    // Decisions of the week that ends at Start + week, from its `from`-th on, one a minute, kept as a program would keep them.
    private async Task<List<RoutedDecision<string>>> Decide(int week, int from, int count)
    {
        var router = Router((await State.LoadAsync()).InForce);
        var (rechecks, sentUp) = (Rechecks, SentUp);
        var decided = new List<RoutedDecision<string>>();
        for (var i = from; i < from + count; i++)
        {
            _now = Start + (week - 1) * Week + TimeSpan.FromMinutes(i);
            var n = week * 1000 + i;
            var decision = await router.DecideAsync(n);
            decided.Add(decision);
            foreach (var record in RecheckRecords.FromShadow(decision, Settlement))
                await rechecks.AppendAsync(record);
            foreach (var record in RecheckRecords.SentUpCaught(decision, Settlement))
                await sentUp.AppendAsync(record);
            if (decision.Prediction.Provenance is { TierId: "model", Sample.Drawn: true })
                await rechecks.AppendAsync(RecheckRecords.From(decision, await router.RecheckAsync(n, decision.DecisionId, "person"), Settlement));
        }
        return decided;
    }

    private ValueTask<WindowCloseResult> Close(int week) => Closer.CloseAsync(new WindowCloseInput
    {
        Version = $"week-{week}",
        Now = Start + week * Week,
        Window = Week,
        Slices = [new WindowSlice("model", "line-a", "people", new SliceTraffic(400, 80)) { SentUpSampled = true }],
        Policy = Policy,
        Teacher = new TeacherPolicy { MinimumRecall = 0.8 },
    });

    private static int SettledByModel(IEnumerable<RoutedDecision<string>> decisions) => decisions.Count(d => d.Prediction.Provenance.TierId == "model");

    private async Task<WindowCloseState> EarnedAndApproved()
    {
        await Decide(1, 0, 400);
        await Close(1);
        await Decide(2, 0, 400);
        var second = await Close(2);
        Assert.Equal("line-a", Assert.Single(second.State.Waiting()).SliceKey);
        await Closer.ApproveAsync("model", "line-a", "kim", Start + 2 * Week);
        await Decide(3, 0, 400);
        return (await Close(3)).State;
    }

    [Fact]
    public async Task AModelSwappedWhileTheProgramRuns_SettlesNothingOnTheStandingOfTheOldOne()
    {
        var earned = await EarnedAndApproved();
        Assert.Equal((TrustState.Active, "exp-001"), (earned.Standings[Key].State, earned.Standings[Key].TierVersion));
        Assert.Equal("exp-001", Assert.Single(earned.InForce!.Entries).TierVersion);

        var before = await Decide(4, 0, 200);
        Assert.Equal(160, SettledByModel(before));
        _served = "exp-002";
        var after = await Decide(4, 200, 200);

        Assert.Equal(0, SettledByModel(after));
        var step = after.First(d => d.Prediction.Value == "normal").Prediction.Provenance.Path![0];
        Assert.Equal((StepOutcome.Shadowed, "exp-002"), (step.Outcome, step.Version));
        Assert.Contains("exp-001", step.Detail, StringComparison.Ordinal);
        Assert.Contains("exp-002", step.Detail, StringComparison.Ordinal);

        // The close reads the version from the evidence: the new one starts in shadow and the reason names both.
        var closed = await Close(4);
        var outcome = Assert.Single(closed.Step.Slices);
        Assert.Equal((TrustState.Shadow, "exp-002"), (outcome.Committed.State, outcome.Committed.TierVersion));
        Assert.Contains("exp-001 → exp-002", outcome.Step.Reason, StringComparison.Ordinal);
        Assert.Equal(200, outcome.Window!.Rechecks + outcome.Window.Caught);

        // It earns the line as the old one did: a dwell, a window, a person.
        await Decide(5, 0, 400);
        Assert.Single((await Close(5)).State.Waiting());
    }

    [Fact]
    public async Task TheVersionThatEarnedTheLine_KeepsIt_WhenItIsPutBackBeforeTheClose()
    {
        await EarnedAndApproved();
        await Decide(4, 0, 100);
        (_served, _model) = ("exp-002", _ => "normal");   // a model that misses every defect
        Assert.Equal(0, SettledByModel(await Decide(4, 100, 100)));
        (_served, _model) = ("exp-001", Truth);
        Assert.Equal(160, SettledByModel(await Decide(4, 200, 200)));

        var closed = await Close(4);

        // What the other version missed is not held against this one.
        var outcome = Assert.Single(closed.Step.Slices);
        Assert.Equal((TrustState.Active, "exp-001"), (outcome.Committed.State, outcome.Committed.TierVersion));
        Assert.Equal(0, outcome.Window!.MissesEstimated);
    }

    [Fact]
    public async Task AnEntryThatNamesNoVersion_AppliesToWhateverAnswers()
    {
        var snapshot = new PolicySnapshot
        {
            Version = "by-hand",
            IssuedAt = Start,
            SoftExpiresAt = Start + Week,
            HardExpiresAt = Start + Week,
            Entries = [new PolicyEntry { TierId = "model", SliceKey = "line-a", State = TrustState.Active }],
        };
        Assert.Equal("exp-001", (await Router(snapshot).DecideAsync(1)).Prediction.Provenance.TierVersion);
    }

    [Fact]
    public async Task AWindowIsClosedOnce_AndACloseThatWasNotKeptCanBeRunAgain()
    {
        await Decide(1, 0, 400);
        await Close(1);
        var kept = await File.ReadAllTextAsync(Path.Combine(_dir, "state.jsonl"));

        var again = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Close(1));
        Assert.Contains("already closed", again.Message, StringComparison.Ordinal);
        Assert.Equal(kept, await File.ReadAllTextAsync(Path.Combine(_dir, "state.jsonl")));

        // A process stopped while it wrote the line: the close did not happen, policy and all, and running it again makes the same one.
        await File.WriteAllTextAsync(Path.Combine(_dir, "state.jsonl"), kept[..(kept.Length / 2)]);
        Assert.Null((await State.LoadAsync()).InForce);
        await Close(1);
        Assert.EndsWith(kept, await File.ReadAllTextAsync(Path.Combine(_dir, "state.jsonl")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheKeptStateSaysWhatTheCloseShowed_AndWhoApproved()
    {
        await EarnedAndApproved();

        var lines = await File.ReadAllLinesAsync(Path.Combine(_dir, "state.jsonl"));
        Assert.Equal(4, lines.Length);   // three closes and an approval
        var approval = System.Text.Json.JsonSerializer.Deserialize<WindowCloseState>(lines[2], JsonlFile.Options)!;
        Assert.Equal(new ReleaseDecision("model", "line-a", true, "kim", Start + 2 * Week), approval.Decided);
        Assert.Empty(approval.Waiting());
        var cell = Assert.Single(approval.LastClose).Window!;
        Assert.Equal((320, 80, 1.0), (cell.Rechecks, cell.Caught, cell.Agreement));
        Assert.Null((await State.LoadAsync()).Decided);

        var none = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Closer.ApproveAsync("model", "line-a", "kim", null));
        Assert.Contains("waits", none.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnderAnExpiredPolicy_WhatTheTierMissed_IsNotCountedAsCaught()
    {
        await EarnedAndApproved();
        _model = _ => "normal";
        // The week after a close that did not happen: the policy is past its hard life.
        var decided = await Decide(6, 0, 100);

        Assert.Equal(0, SettledByModel(decided));
        var defect = decided.First(d => d.Prediction.Value == "defect");
        Assert.Equal("policy snapshot expired", defect.Prediction.Provenance.Path![0].Detail);
        Assert.Empty(RecheckRecords.CaughtBy(defect, Settlement));
        var record = Assert.Single(RecheckRecords.FromShadow(defect, Settlement));
        Assert.Equal((RecheckOutcome.Disagreed, true), (record.Outcome, record.UpperMustCatch));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnderAnExpiredPolicy_WithNobodyAbove_TheHeldAnswerSettlesOnlyWhereTheHostLetsIt(bool settleUnverified)
    {
        var state = await EarnedAndApproved();
        var model = Judge.From<int, string>(new Tier { Id = "model", Kind = JudgeKind.Ml, Version = "?", CostRank = 1 },
            (_, _, _) => ValueTask.FromResult(JudgeVerdict<string>.Answer("normal", 0.9, version: _served)));
        var gone = Judge.From<int, string>(new Tier { Id = "person", Kind = JudgeKind.Human, Version = "1", CostRank = 2 },
            (_, _, _) => ValueTask.FromResult(JudgeVerdict<string>.Abstain("away")));
        var router = new TieredRouter<int, string>([model, gone], Settlement, SliceKey.From<int>("k", _ => "line-a"), n => $"d{n}", () => state.InForce,
            new TieredRouterOptions { Clock = () => Start + 6 * Week, SettleUnverified = settleUnverified });

        if (settleUnverified)
        {
            Assert.True((await router.DecideAsync(1)).Prediction.Provenance.Unverified);
            return;
        }
        var refused = await Assert.ThrowsAsync<DecisionNotSettledException>(() => router.DecideAsync(1));
        // What the tier below said is not lost with the refusal.
        Assert.Equal(("normal", 0.9, _served), (refused.Path[0].Answer, refused.Path[0].Confidence, refused.Path[0].Version));
        Assert.Null(refused.Path[1].Answer);
    }

    [Fact]
    public async Task TheHistory_HoldsEveryCloseAndEveryWord_InOrder()
    {
        await EarnedAndApproved();
        var history = new List<WindowCloseState>();
        await foreach (var kept in State.HistoryAsync(TestContext.Current.CancellationToken))
            history.Add(kept);

        Assert.Equal([null, null, "kim", null], history.Select(h => h.Decided?.By));
        Assert.Equal([1, 2, 2, 3], history.Select(h => (h.ClosedAt!.Value - Start) / Week));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{\"error\":\"no\"}", "token")]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":\"slow down\"}", "request limit")]
    [InlineData(HttpStatusCode.NotFound, "{\"error\":\"No production model for 'default'\"}", "No production model")]
    [InlineData(HttpStatusCode.InternalServerError, "<html>", "answered 500")]
    [InlineData(null, "", "could not be reached")]
    public async Task AServerThatCannotAnswer_IsAnAbstentionThatSaysWhy(HttpStatusCode? status, string body, string says)
    {
        var judge = new MLoopJudge<int>(Client(status, body), n => new MLoopPredictionRequest(new Dictionary<string, object?> { ["x"] = n }));

        var verdict = await judge.JudgeAsync(1, new JudgeContext { DecisionId = "d", SliceKey = "s" });

        Assert.False(verdict.Answered);
        Assert.Contains(says, verdict.Rationale, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", verdict.Rationale, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerThatWasNotReached_IsLeftAloneForAWhile_AndThenAskedAgain()
    {
        var asked = new Answers(null, "");
        var clock = new HandClock();
        var judge = new MLoopJudge<int>(new HttpMLoopClient(new HttpClient(asked) { BaseAddress = new Uri("http://localhost:5000/") }),
            n => new MLoopPredictionRequest(new Dictionary<string, object?> { ["x"] = n }))
        { Clock = clock };
        var context = new JudgeContext { DecisionId = "d", SliceKey = "s" };

        var first = await judge.JudgeAsync(1, context);
        clock.Now += TimeSpan.FromSeconds(4).Ticks;
        var second = await judge.JudgeAsync(2, context);
        Assert.Equal((1, first.Rationale), (asked.Calls, second.Rationale));

        clock.Now += TimeSpan.FromSeconds(1).Ticks;
        await judge.JudgeAsync(3, context);
        Assert.Equal(2, asked.Calls);
    }

    private sealed class HandClock : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    [Fact]
    public async Task AnAnswerOfAServedModel_CarriesItsVersionAndTheIdOfThePrediction()
    {
        const string body = """{"experimentId":"exp-007","modelSha256":"0123456789abcdef0123","predictions":[{"predictedLabel":"defect","confidence":0.8,"predictionId":"p-1"}]}""";
        var judge = new MLoopJudge<int>(Client(HttpStatusCode.OK, body), n => new MLoopPredictionRequest(new Dictionary<string, object?> { ["x"] = n }));

        var verdict = await judge.JudgeAsync(1, new JudgeContext { DecisionId = "d", SliceKey = "s" });

        Assert.Equal(("defect", 0.8, "exp-007@0123456789ab"), (verdict.Value, verdict.Confidence, verdict.Version));
        Assert.Equal("p-1", verdict.Annotations![MLoopFeedbackSink<string>.PredictionIdAnnotation]);
    }

    [Theory]
    [InlineData("Column 'temp' is missing from 1 of 1 row(s); it is read as a missing value.", false, false)]
    [InlineData("Column 'temp' is missing from 1 of 1 row(s); it is read as a missing value.", true, true)]
    [InlineData("These predictions were not logged, so they carry no predictionId: disk full", false, true)]
    public async Task ARowTheServerWarnedAbout_IsNotAnswered_UnlessTheProgramSaysSo(string warning, bool answerIncomplete, bool answered)
    {
        var body = $$"""{"experimentId":"exp-007","predictions":[{"predictedLabel":"normal","confidence":0.99}],"warnings":["{{warning}}"]}""";
        var judge = new MLoopJudge<int>(Client(HttpStatusCode.OK, body), n => new MLoopPredictionRequest(new Dictionary<string, object?> { ["x"] = n }))
        { AnswerIncompleteRows = answerIncomplete };

        var verdict = await judge.JudgeAsync(1, new JudgeContext { DecisionId = "d", SliceKey = "s" });

        Assert.Equal(answered, verdict.Answered);
        if (!answered)
            Assert.Contains("'temp' is missing", verdict.Rationale, StringComparison.Ordinal);
    }

    private static HttpMLoopClient Client(HttpStatusCode? status, string body)
        => new(new HttpClient(new Answers(status, body)) { BaseAddress = new Uri("http://localhost:5000/") });

    private sealed class Answers(HttpStatusCode? status, string body) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Interlocked.Increment(ref Calls) > 0 && status is { } code
                ? Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") })
                : throw new HttpRequestException("Connection refused (localhost:5000)");
    }
}
