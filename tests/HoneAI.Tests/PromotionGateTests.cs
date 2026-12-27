using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HoneAI;
using Xunit;

namespace HoneAI.Tests;

public class PromotionGateTests
{
    private static readonly PromotionCandidate Candidate = new("run-1", "weld", "exp-4") { ReviewId = "rev-1" };

    private static MLoopEvaluation Scored(string id, double low, double high, int rows = 200, double[][]? counts = null) => new(
        id, new Dictionary<string, double> { ["macro_accuracy"] = 0.8 },
        new MLoopConfusion(["ok", "danger"], counts is null ? [[90, 10], [5, 95]] : [counts[0], counts[1]]),
        Paired: new MLoopPairedComparison("error_rate", rows, 0.1, 0.11, (low + high) / 2, low, high, "Indistinguishable"));

    private static (EvidencePromotionGate Gate, EvaluatingMLoop MLoop) Evidence(EvidenceCriteria? criteria = null, params MLoopEvaluation[] evaluations)
    {
        var mloop = new EvaluatingMLoop { Production = "exp-2" };
        foreach (var e in evaluations)
            mloop.Evaluations[e.ExperimentId] = e;
        return (new EvidencePromotionGate(mloop, criteria ?? new EvidenceCriteria { EvaluationDataPath = "eval.csv", Weight = "w" }), mloop);
    }

    [Fact]
    public async Task Evidence_PromotesACandidateShownNoWorse_OnTheHeldOutLabels()
    {
        var (gate, mloop) = Evidence(null, Scored("exp-4", -0.04, 0.0));

        var verdict = await gate.JudgeAsync(Candidate);

        Assert.Equal(PromotionDecision.Promote, verdict.Decision);
        Assert.True(verdict.ProvenNoWorse);
        Assert.Equal(JudgeKind.Statistics, verdict.DecidedBy);
        Assert.Contains("shown no worse", verdict.Reason);
        var asked = Assert.Single(mloop.Asked);
        Assert.Equal(new MLoopEvaluationRequest("eval.csv", "exp-4", "weld", "w", "production"), asked);
    }

    [Fact]
    public async Task Evidence_RefusesWhenTheIntervalReachesPastTheMargin_OrRestsOnTooFewRows()
    {
        var (worse, _) = Evidence(null, Scored("exp-4", -0.02, 0.03));
        var refused = await worse.JudgeAsync(Candidate);
        Assert.Equal(PromotionDecision.Refuse, refused.Decision);
        Assert.False(refused.ProvenNoWorse);
        Assert.Contains("not shown no worse", refused.Reason);

        // Within a registered margin of 0.05, the same interval is no worse.
        var (margin, _) = Evidence(new EvidenceCriteria { EvaluationDataPath = "eval.csv", Margin = 0.05 }, Scored("exp-4", -0.02, 0.03));
        Assert.Equal(PromotionDecision.Promote, (await margin.JudgeAsync(Candidate)).Decision);

        var (thin, _) = Evidence(null, Scored("exp-4", -0.04, 0.0, rows: 12));
        Assert.Contains("12 held-out rows", (await thin.JudgeAsync(Candidate)).Reason);
    }

    [Fact]
    public async Task Evidence_RefusesACandidateThatCatchesFewerMustCatchValues_ThoughNoWorseOverall()
    {
        var criteria = new EvidenceCriteria { EvaluationDataPath = "eval.csv", MustCatch = ["danger"], MustCatchRecallMargin = 0.02 };
        var (gate, mloop) = Evidence(criteria,
            Scored("exp-4", -0.05, -0.01, counts: [[98, 2], [12, 88]]),    // recall of danger 0.88
            Scored("exp-2", 0, 0, counts: [[90, 10], [5, 95]]));            // production 0.95

        var verdict = await gate.JudgeAsync(Candidate);

        Assert.Equal(PromotionDecision.Refuse, verdict.Decision);
        Assert.Contains("must-catch recall 0.88 under production's 0.95", verdict.Reason);
        Assert.Equal(2, mloop.Asked.Count);
        Assert.Null(mloop.Asked[1].Against);                                // production alone, on the same rows
        Assert.Equal("exp-2", mloop.Asked[1].ExperimentId);
    }

    [Fact]
    public async Task Evidence_PromotesTheFirstModel_AndRefusesWhatCannotBePaired()
    {
        var (first, mloop) = Evidence(null, Scored("exp-4", 0, 0));
        mloop.Production = null;
        var verdict = await first.JudgeAsync(Candidate);
        Assert.Equal(PromotionDecision.Promote, verdict.Decision);
        Assert.False(verdict.ProvenNoWorse);                               // nothing to be no worse than
        Assert.Empty(mloop.Asked);

        var (unpaired, _) = Evidence(null, Scored("exp-4", 0, 0) with { Paired = null, NotPaired = "ranking has no per-row measure" });
        Assert.Contains("per-row measure", (await unpaired.JudgeAsync(Candidate)).Reason);
    }

    [Fact]
    public async Task Evidence_ComparesWithTheBaselineTheCandidateNames_ThoughNothingIsInProduction()
    {
        var criteria = new EvidenceCriteria { EvaluationDataPath = "eval.csv", MustCatch = ["danger"] };
        var (gate, mloop) = Evidence(criteria, Scored("exp-4", 0.02, 0.08), Scored("exp-3", 0, 0));
        mloop.Production = null;                                            // the consumer keeps what it uses in its own registry

        var verdict = await gate.JudgeAsync(Candidate with { BaselineExperimentId = "exp-3" });

        Assert.Equal(PromotionDecision.Refuse, verdict.Decision);           // a worse candidate, once promoted as «the first model»
        Assert.Contains("candidate − exp-3", verdict.Reason);
        Assert.Equal("exp-3", mloop.Asked[0].Against);
        Assert.Equal("exp-3", mloop.Asked[1].ExperimentId);
    }

    [Theory]
    [InlineData("exp-9", "no such experiment")]
    [InlineData("exp-4", "the candidate itself")]
    [InlineData(" ", "empty text")]
    public async Task Evidence_RefusesABaselineThatIsNamedAndCannotBeCompared_NeverAFirstModel(string baseline, string why)
    {
        var (gate, mloop) = Evidence(null, Scored("exp-4", -0.04, 0.0));
        mloop.Production = null;

        var verdict = await gate.JudgeAsync(Candidate with { BaselineExperimentId = baseline });

        Assert.Equal(PromotionDecision.Refuse, verdict.Decision);
        Assert.Contains(why, verdict.Reason);
    }

    [Fact]
    public async Task Evidence_ReportsEveryRule_AlsoAfterTheFirstThatFailed()
    {
        var criteria = new EvidenceCriteria { EvaluationDataPath = "eval.csv", Margin = 0.01, MustCatch = ["danger"], MustCatchRecallMargin = 0.02 };
        var (gate, _) = Evidence(criteria,
            Scored("exp-4", -0.02, 0.03, rows: 12, counts: [[98, 2], [12, 88]]),
            Scored("exp-2", 0, 0, counts: [[90, 10], [5, 95]]));

        var verdict = await gate.JudgeAsync(Candidate);

        Assert.Equal(PromotionDecision.Refuse, verdict.Decision);
        Assert.Collection(verdict.Rules!,
            r => Assert.Equal((PromotionRuleNames.Rows, 12d, 30d, true, false), (r.Name, r.Value, r.Limit, r.AtLeast, r.Passed)),
            r => Assert.Equal((PromotionRuleNames.LossDifferenceUpper, 0.03, 0.01, false, false), (r.Name, r.Value, r.Limit, r.AtLeast, r.Passed)),
            r =>
            {
                Assert.Equal((PromotionRuleNames.MustCatchRecall, true, false), (r.Name, r.AtLeast, r.Passed));
                Assert.Equal(0.88, r.Value!.Value, 6);
                Assert.Equal(0.93, r.Limit!.Value, 6);
            });
        Assert.All(verdict.Rules!, r => Assert.Contains(r.Detail, verdict.Reason));

        var (passes, _) = Evidence(null, Scored("exp-4", -0.04, 0.0));
        Assert.All((await passes.JudgeAsync(Candidate)).Rules!, r => Assert.True(r.Passed));
    }

    [Fact]
    public async Task Evidence_RefusesAnIntervalWithoutAnUpperEnd()
    {
        var (gate, _) = Evidence(null, Scored("exp-4", double.NaN, double.NaN));

        var verdict = await gate.JudgeAsync(Candidate);

        Assert.Equal(PromotionDecision.Refuse, verdict.Decision);
        Assert.Null(verdict.Rules![1].Value);
    }

    [Fact]
    public async Task Review_WaitsForTheDecision_ThenFollowsIt()
    {
        var reviews = new InMemoryReviewStore();
        var gate = new ReviewPromotionGate(reviews);

        Assert.Equal(PromotionDecision.Wait, (await gate.JudgeAsync(Candidate)).Decision);
        Assert.Equal(PromotionDecision.Wait, (await gate.JudgeAsync(Candidate)).Decision);   // asked again: one review
        Assert.Single(await reviews.ListPendingAsync());

        await reviews.DecideAsync("rev-1", new ReviewDecision("Approve", "looks right"));
        var verdict = await gate.JudgeAsync(Candidate);
        Assert.Equal((PromotionDecision.Promote, "looks right", JudgeKind.Human), (verdict.Decision, verdict.Reason, verdict.DecidedBy));
    }

    [Theory]
    [InlineData(0.04, PromotionDecision.Promote)]
    [InlineData(0.09, PromotionDecision.Refuse)]
    public async Task Evidence_HoldsTheCandidateToTheAnchorToo_SoSmallLossesDoNotAddUp(double againstAnchor, PromotionDecision expected)
    {
        var (gate, mloop) = Evidence(new EvidenceCriteria { EvaluationDataPath = "eval.csv", Margin = 0.05 }, Scored("exp-4", -0.02, 0.03));
        mloop.Against["exp-1"] = Scored("exp-4", 0.0, againstAnchor);

        var verdict = await gate.JudgeAsync(Candidate with { AnchorExperimentId = " exp-1 " });

        Assert.Equal(expected, verdict.Decision);
        Assert.Equal(expected == PromotionDecision.Promote, verdict.ProvenNoWorse);
        Assert.Equal(["production", "exp-1"], mloop.Asked.ConvertAll(a => a.Against));
        var rule = Assert.Single(verdict.Rules!, r => r.Name == PromotionRuleNames.AnchorLossDifferenceUpper);
        Assert.Equal((againstAnchor, 0.05), (rule.Value, rule.Limit));
        Assert.Contains("the anchor exp-1", rule.Detail);
        // The other rules are of the model it would replace, as without an anchor.
        Assert.Equal(0.03, Assert.Single(verdict.Rules!, r => r.Name == PromotionRuleNames.LossDifferenceUpper).Value);
    }

    [Fact]
    public async Task Evidence_AsksOnce_WhenProductionIsTheAnchor()
    {
        var (gate, mloop) = Evidence(null, Scored("exp-4", -0.04, -0.01));

        var verdict = await gate.JudgeAsync(Candidate with { AnchorExperimentId = "exp-2" });

        Assert.Equal(PromotionDecision.Promote, verdict.Decision);
        Assert.Single(mloop.Asked);
        Assert.Equal(-0.01, Assert.Single(verdict.Rules!, r => r.Name == PromotionRuleNames.AnchorLossDifferenceUpper).Value);
    }

    [Fact]
    public async Task Evidence_WithNothingInProduction_ComparesWithTheAnchor_NotAsAFirstModel()
    {
        var (gate, mloop) = Evidence(null);
        mloop.Production = null;
        mloop.Evaluations["exp-4"] = Scored("exp-4", 0.0, 0.2);
        mloop.Evaluations["exp-1"] = Scored("exp-1", 0.0, 0.0);

        var verdict = await gate.JudgeAsync(Candidate with { AnchorExperimentId = "exp-1" });

        Assert.Equal(PromotionDecision.Refuse, verdict.Decision);
        Assert.Equal("exp-1", Assert.Single(mloop.Asked).Against);
    }

    [Theory]
    [InlineData("exp-9", "exp-9")]
    [InlineData("exp-4", "the candidate itself")]
    [InlineData(" ", "empty text")]
    public async Task Evidence_RefusesAnAnchorThatCannotBeComparedWith(string anchor, string said)
    {
        var (gate, _) = Evidence(null, Scored("exp-4", -0.04, 0.0));

        var verdict = await gate.JudgeAsync(Candidate with { AnchorExperimentId = anchor });

        Assert.Equal(PromotionDecision.Refuse, verdict.Decision);
        Assert.Contains(said, verdict.Reason);
    }

    private sealed class EvaluatingMLoop : IMLoopClient
    {
        /// <summary>What the comparison with one experiment answers, where it is not the candidate's one answer.</summary>
        public Dictionary<string, MLoopEvaluation> Against { get; } = new();
        public string? Production { get; set; }
        public Dictionary<string, MLoopEvaluation> Evaluations { get; } = new();
        public List<MLoopEvaluationRequest> Asked { get; } = new();

        public Task<MLoopModelInfo?> GetInfoAsync(string? model = null, CancellationToken ct = default)
            => Task.FromResult(Production is null ? null : new MLoopModelInfo(model ?? "default", "binary"));

        public Task<MLoopEvaluation> EvaluateAsync(MLoopEvaluationRequest request, CancellationToken ct = default)
        {
            Asked.Add(request);
            var evaluation = Evaluations[request.ExperimentId!];
            if (request.Against is null)
                return Task.FromResult(evaluation with { Paired = null });
            if (Against.TryGetValue(request.Against, out var compared))
                return Task.FromResult(compared with { Against = request.Against });
            // As the server: `production` or an experiment id, and 404 for one the model does not have.
            var against = request.Against == "production" ? Production : request.Against;
            if (against is null || (against != Production && !Evaluations.ContainsKey(against)))
                throw new MLoopClientException($"against {request.Against}: no such experiment.", System.Net.HttpStatusCode.NotFound);
            return Task.FromResult(evaluation with { Against = against });
        }

        public Task<MLoopRollback> RollbackAsync(string model, string? to = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ITracedPrediction<MLoopPredictionResult>> PredictAsync(MLoopPredictionRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ITracedPrediction<MLoopPredictionResult>>> PredictImagesAsync(MLoopImagePredictionRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopEmbedding> EmbedAsync(MLoopEmbeddingRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopEmbedding> EmbedTextsAsync(MLoopTextEmbeddingRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopDataset> UploadDatasetAsync(MLoopDatasetUpload upload, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteDatasetAsync(string datasetId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ITracedPrediction<MLoopForecastResult>> ForecastAsync(MLoopForecastRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopJob> TrainAsync(MLoopTrainRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopJob?> CancelJobAsync(string jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopJob?> GetJobAsync(string jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PromoteAsync(string model, string experimentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopDrift> GetDriftAsync(MLoopDriftRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordFeedbackAsync(MLoopFeedback feedback, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MLoopSample> CreateSampleAsync(MLoopSampleRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
