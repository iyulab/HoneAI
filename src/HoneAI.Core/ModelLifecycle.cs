using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HoneAI;

/// <summary>
/// Orchestrates train → (poll) → review → promote over an <see cref="IMLoopClient"/> and an
/// <see cref="IPromotionGate"/> as a resumable run: the run is saved to an <see cref="ILifecycleStore"/>
/// after every step, a gate that cannot decide yet leaves the run waiting rather than a wait in memory, and
/// <see cref="ResumeAsync"/> continues a run from where it stopped — in this process or another, after
/// a restart, days later. Consumer-specific stages (dataset export, init, inspect) stay in the consumer;
/// this capstone starts at training. A <see cref="IProvenanceSink"/> may record each stage outcome.
/// </summary>
/// <remarks>
/// The gate decides promotion: a person's review (<see cref="ReviewPromotionGate"/>, what the
/// <see cref="IReviewStore"/> constructor wires), evidence on held-out labels (<see cref="EvidencePromotionGate"/>),
/// or the consumer's own. A refusal settles the run before promote. A call to MLoop that gets no answer (a dropped connection,
/// a timeout, a 5xx / 408 / 429) does not settle it: the run stays where it was with a <c>retrying</c> step and the next
/// <see cref="ResumeAsync"/> repeats the stage — only an answer (a job reported failed, a 4xx) is a verdict. One instance serializes the runs it resumes by
/// id; two processes resuming the same run at once is the consumer's to prevent (a queue delivers a run to one worker).
/// </remarks>
public sealed class ModelLifecycle : IModelLifecycle
{
    private readonly IMLoopClient _mloop;
    private readonly IPromotionGate _gate;
    private readonly ILifecycleStore _runs;
    private readonly IProvenanceSink? _provenance;
    private readonly Func<CancellationToken, Task> _pollDelay;
    private readonly int _maxPolls;
    private readonly Func<string> _runIdFactory;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _runLocks = new(StringComparer.Ordinal);

    /// <param name="mloop">Client for train/poll/promote.</param>
    /// <param name="reviews">Where a person's review is opened and its decision read — the gate is <see cref="ReviewPromotionGate"/>.</param>
    /// <param name="runs">Where runs are saved between steps; defaults to this process's memory.</param>
    /// <param name="provenance">Optional sink recording each stage outcome.</param>
    /// <param name="pollDelay">Delay between job polls; defaults to 2s. Pass a no-op for tests.</param>
    /// <param name="maxPolls">Max job polls before giving up; defaults to 150.</param>
    /// <param name="runIdFactory">Run id source; defaults to a new GUID per run.</param>
    /// <param name="clock">Time source for <see cref="LifecycleRun.UpdatedAt"/>; defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    public ModelLifecycle(
        IMLoopClient mloop,
        IReviewStore reviews,
        ILifecycleStore? runs = null,
        IProvenanceSink? provenance = null,
        Func<CancellationToken, Task>? pollDelay = null,
        int maxPolls = 150,
        Func<string>? runIdFactory = null,
        Func<DateTimeOffset>? clock = null)
        : this(mloop, new ReviewPromotionGate(reviews ?? throw new ArgumentNullException(nameof(reviews))),
            runs, provenance, pollDelay, maxPolls, runIdFactory, clock)
    {
    }

    /// <param name="mloop">Client for train/poll/promote.</param>
    /// <param name="gate">What decides whether a trained model is promoted.</param>
    /// <param name="runs">Where runs are saved between steps; defaults to this process's memory.</param>
    /// <param name="provenance">Optional sink recording each stage outcome.</param>
    /// <param name="pollDelay">Delay between job polls; defaults to 2s. Pass a no-op for tests.</param>
    /// <param name="maxPolls">Max job polls before giving up; defaults to 150.</param>
    /// <param name="runIdFactory">Run id source; defaults to a new GUID per run.</param>
    /// <param name="clock">Time source for <see cref="LifecycleRun.UpdatedAt"/>; defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    public ModelLifecycle(
        IMLoopClient mloop,
        IPromotionGate gate,
        ILifecycleStore? runs = null,
        IProvenanceSink? provenance = null,
        Func<CancellationToken, Task>? pollDelay = null,
        int maxPolls = 150,
        Func<string>? runIdFactory = null,
        Func<DateTimeOffset>? clock = null)
    {
        _mloop = mloop ?? throw new ArgumentNullException(nameof(mloop));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _runs = runs ?? new InMemoryLifecycleStore();
        _provenance = provenance;
        _pollDelay = pollDelay ?? (ct => Task.Delay(TimeSpan.FromSeconds(2), ct));
        if (maxPolls < 1)
            throw new ArgumentOutOfRangeException(nameof(maxPolls));
        _maxPolls = maxPolls;
        _runIdFactory = runIdFactory ?? (() => Guid.NewGuid().ToString("N"));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public Task<LifecycleRun?> GetAsync(string runId, CancellationToken cancellationToken = default)
        => _runs.GetAsync(runId, cancellationToken);

    /// <inheritdoc />
    public async Task<LifecycleRun> StartAsync(LifecycleRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var runId = _runIdFactory();
        var gate = _runLocks.GetOrAdd(runId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = await SaveAsync(new LifecycleRun(runId, "running", [])
            {
                Request = request,
                ReviewId = request.ReviewId ?? runId,
            }, cancellationToken).ConfigureAwait(false);

            var stage = LifecycleStage.Export;
            try
            {
                // Export: the confirmed labels recorded as feedback become a retraining set merged into training.
                // Promotion waits for the review, so MLoop keeps the experiment in staging — left to itself it
                // promotes a better model the moment training ends, before anyone has reviewed it.
                var training = request.Training with { Promote = false };
                if (request.Feedback is { } feedback)
                {
                    var sample = await _mloop.CreateSampleAsync(feedback with { Model = feedback.Model ?? training.Model }, cancellationToken)
                        .ConfigureAwait(false);
                    run = await RecordAsync(run, LifecycleStage.Export, "completed",
                        $"{sample.Path}: {sample.LabeledRows} of {sample.Rows} rows with feedback"
                        + (sample.WeightColumn is { } w ? $", weighted by '{w}'" : string.Empty), JudgeKind.Ml, cancellationToken)
                        .ConfigureAwait(false);
                    // Rows weighted by the labels' trust / π are trained on as weighted — unless the request says otherwise.
                    training = training with
                    {
                        AdditionalDataPaths = [.. training.AdditionalDataPaths ?? [], sample.Path],
                        Weight = training.Weight ?? sample.WeightColumn,
                    };
                }

                stage = LifecycleStage.Train;
                var job = await _mloop.TrainAsync(training, cancellationToken).ConfigureAwait(false);
                run = await RecordAsync(run with { JobId = job.Id }, LifecycleStage.Train, "running", job.Id, JudgeKind.Ml, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The stage that threw: a training run MLoop refused failed at Train.
                return await FailAsync(run, stage, ex.Message, cancellationToken).ConfigureAwait(false);
            }

            return await ContinueAsync(run, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<LifecycleRun?> ResumeAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var gate = _runLocks.GetOrAdd(runId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = await _runs.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            if (run is null || run.IsSettled)
                return run;
            return await ContinueAsync(run, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    // Drives a saved run from where its trail says it stopped: training (poll the recorded job), then
    // the review (open it, read it), then promote. Each step is saved before the next begins, so a run
    // interrupted anywhere resumes at the step it had not finished.
    private async Task<LifecycleRun> ContinueAsync(LifecycleRun run, CancellationToken cancellationToken)
    {
        var stage = LifecycleStage.Train;
        try
        {
            if (!run.Steps.Any(s => s.Stage == LifecycleStage.Evaluate))
            {
                if (run.JobId is not { } jobId)
                    return await FailAsync(run, LifecycleStage.Train, "the training job was not recorded before the run stopped", cancellationToken)
                        .ConfigureAwait(false);

                var job = await _mloop.GetJobAsync(jobId, cancellationToken).ConfigureAwait(false)
                          ?? new MLoopJob(jobId, "unknown");
                job = await PollToCompletionAsync(job, cancellationToken).ConfigureAwait(false);
                // The polls ran out while MLoop still has the job queued or running: the run is not over, only this stretch of
                // waiting. It stays `running`, saved, and ResumeAsync polls the recorded job again — a training that outlasts
                // maxPolls × the poll delay (a queue behind a worker, hours) is the ordinary case of a service, not a failure.
                // Only a job that failed, or that MLoop does not know, ends the run.
                if (!IsTerminal(job.Status) && !IsUnknown(job.Status))
                    return await SaveAsync(run, cancellationToken).ConfigureAwait(false);
                if (!IsCompleted(job.Status))
                {
                    return await FailAsync(run, LifecycleStage.Train,
                        $"job {job.Id} status={job.Status}" + (job.StatusMessage is { } why ? $": {why}" : string.Empty), cancellationToken)
                        .ConfigureAwait(false);
                }

                // Evaluate (metrics carried by the completed job). The run asked MLoop to keep the experiment in
                // staging; a server that ignores the request promotes on its own, and the review below no longer gates it.
                stage = LifecycleStage.Evaluate;
                var detail = DescribeMetrics(job.Metrics);
                if (job.Promoted == true)
                    detail = (detail is null ? string.Empty : detail + "; ") + "MLoop already promoted this experiment — the server ignored promote=false";
                // MLoop's warnings about the model belong in front of the reviewer who decides on it.
                if (job.Warnings is { Count: > 0 } warnings)
                    detail = (detail is null ? string.Empty : detail + "; ") + "MLoop warns: " + string.Join("; ", warnings);
                run = await RecordAsync(run with { ExperimentId = job.ExperimentId, Metrics = job.Metrics, Warnings = job.Warnings, TrainedAt = _clock() },
                    LifecycleStage.Evaluate, "completed",
                    detail, JudgeKind.Ml, cancellationToken).ConfigureAwait(false);
            }

            // Review: the gate decides — asked again on every resume until it does. A verdict to promote, once on the trail, stands:
            // a promotion that has to be retried does not ask the gate (or the person) again.
            stage = LifecycleStage.Review;
            if (run.ExperimentId is not { Length: > 0 } experimentId)
                return await FailAsync(run, LifecycleStage.Promote, "no experimentId on completed job", cancellationToken)
                    .ConfigureAwait(false);
            var model = run.Request?.Training.Model ?? "default";
            if (!run.Steps.Any(s => s is { Stage: LifecycleStage.Review, Status: "completed" }))
            {
                var verdict = await _gate.JudgeAsync(new PromotionCandidate(run.RunId, model, experimentId)
                {
                    ReviewId = run.ReviewId ?? run.RunId,
                    Metrics = run.Metrics,
                    Warnings = run.Warnings,
                    TrainedAt = run.TrainedAt,
                    TrainingSet = run.Request?.TrainingSet,
                    BaselineExperimentId = run.Request?.BaselineExperimentId,
                    AnchorExperimentId = run.Request?.AnchorExperimentId,
                }, cancellationToken).ConfigureAwait(false);
                if (verdict.Decision == PromotionDecision.Wait)
                {
                    return run.Status == "waiting_review"
                        ? run
                        : await SaveAsync(run with { Status = "waiting_review" }, cancellationToken).ConfigureAwait(false);
                }

                var promote = verdict.Decision == PromotionDecision.Promote;
                run = await RecordAsync(run with { ProvenNoWorse = promote && verdict.ProvenNoWorse, PromotionRules = verdict.Rules }, LifecycleStage.Review,
                    promote ? "completed" : "rejected", verdict.Reason, verdict.DecidedBy, cancellationToken, verdict.By).ConfigureAwait(false);
                if (!promote)
                    return await SaveAsync(run with { Status = "completed" }, cancellationToken).ConfigureAwait(false); // completed without promotion
            }

            // Promote — the step that changes production, so a retry must not repeat it blindly. What production was is taken
            // and saved *before* the call (a rollback puts back exactly that and never undoes a later promotion), and a promotion
            // begun earlier whose answer never came is checked against production before it is made again: the server may have
            // done it, and asking for it twice would record the experiment as replacing itself.
            stage = LifecycleStage.Promote;
            var begun = run.Steps.LastOrDefault(s => s.Stage == LifecycleStage.Promote) is { Status: "running" or "retrying" };
            if (!begun)
            {
                var production = await _mloop.GetInfoAsync(model, cancellationToken).ConfigureAwait(false);
                var before = production?.ExperimentId;
                // A promotion that changes how rows must be prepared is a migration, not only a better model: said on the trail and
                // kept on the run, so the consumer switches its preparation with production and a rollback is known to switch it back.
                var trainedUnder = Contract(run.Request?.Training.InputContract);
                var replacedUnder = before is null ? null : Contract(production?.InputContract);
                run = await SaveAsync(run with
                {
                    Status = "running",
                    ReplacedExperimentId = before,
                    ReplacedInputContract = replacedUnder,
                    MigratesInputContract = before is not null && !string.Equals(trainedUnder, replacedUnder, StringComparison.Ordinal),
                    Steps = [.. run.Steps, new LifecycleStep(LifecycleStage.Promote, "running", before is null ? experimentId : $"{experimentId}, replacing {before}")],
                }, cancellationToken).ConfigureAwait(false);
            }
            var inProduction = begun
                ? (await _mloop.GetInfoAsync(model, cancellationToken).ConfigureAwait(false))?.ExperimentId
                : null;
            if (!string.Equals(inProduction, experimentId, StringComparison.OrdinalIgnoreCase))
                await _mloop.PromoteAsync(model, experimentId, cancellationToken).ConfigureAwait(false);
            // The outcome takes the place of the marks that led to it, so a promotion that went through is one line on the trail.
            run = await RecordAsync(run with { Steps = [.. run.Steps.Where(s => s is not { Stage: LifecycleStage.Promote, Status: "running" or "retrying" })] },
                LifecycleStage.Promote, "completed",
                (run.ReplacedExperimentId is null ? experimentId : $"{experimentId}, replacing {run.ReplacedExperimentId}")
                + (run.MigratesInputContract ? $"; input contract {Said(run.ReplacedInputContract)} → {Said(Contract(run.Request?.Training.InputContract))}" : string.Empty),
                JudgeKind.Ml, cancellationToken)
                .ConfigureAwait(false);
            return await SaveAsync(run with { Status = "completed" }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (TransientFailure.Is(ex) && !cancellationToken.IsCancellationRequested)
        {
            // The call ended in an exception that says nothing about the job or the experiment — the server was unreachable or
            // asked to be tried again. The run is not over: it keeps its place and the next ResumeAsync repeats this stage.
            return await RetryLaterAsync(run, stage, ex.Message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await FailAsync(run, stage, ex.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<LifecycleRun?> RollBackAsync(string runId, string reason, string? by = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var gate = _runLocks.GetOrAdd(runId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = await _runs.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            if (run is null)
                return null;
            if (!run.Steps.Any(s => s.Stage == LifecycleStage.Promote && s.Status == "completed") || run.ExperimentId is not { } promoted)
                return await NoteAsync(run, $"{reason} — the run did not promote, so there is nothing to put back", by, cancellationToken).ConfigureAwait(false);
            if (run.Status == "rolled_back")
                return run;
            if (run.ReplacedExperimentId is not { } replaced)
                return await NoteAsync(run, $"{reason} — {promoted} was the first model, there is nothing to put back", by, cancellationToken).ConfigureAwait(false);

            var model = run.Request?.Training.Model ?? "default";
            var current = (await _mloop.GetInfoAsync(model, cancellationToken).ConfigureAwait(false))?.ExperimentId;
            if (!string.Equals(current, promoted, StringComparison.OrdinalIgnoreCase))
                return await NoteAsync(run, $"{reason} — production is now {current ?? "empty"}, not {promoted}; a later change is not undone in this run's name",
                    by, cancellationToken).ConfigureAwait(false);

            var rollback = await _mloop.RollbackAsync(model, replaced, cancellationToken).ConfigureAwait(false);
            run = await RecordAsync(run, LifecycleStage.Rollback, "completed", $"{reason} — {promoted} → {rollback.ExperimentId}"
                + (run.MigratesInputContract ? $"; input contract back to {Said(run.ReplacedInputContract)}" : string.Empty),
                by is null ? JudgeKind.Ml : JudgeKind.Human, cancellationToken, by).ConfigureAwait(false);
            return await SaveAsync(run with { Status = "rolled_back" }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var run = await _runs.GetAsync(runId, cancellationToken).ConfigureAwait(false);
            return run is null ? null : await NoteAsync(run, $"{reason} — rollback failed: {ex.Message}", by, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    // An input contract as MLoop keeps it (trimmed; blank is none), and as the trail says it.
    private static string? Contract(string? contract) => string.IsNullOrWhiteSpace(contract) ? null : contract.Trim();

    private static string Said(string? contract) => contract is null ? "(none)" : $"'{contract}'";

    // A rollback that did not happen, on the trail; the run keeps its status.
    private Task<LifecycleRun> NoteAsync(LifecycleRun run, string detail, string? by, CancellationToken cancellationToken)
        => SaveAsync(run with { Steps = [.. run.Steps, new LifecycleStep(LifecycleStage.Rollback, "skipped", detail) { By = by }] }, cancellationToken);

    private async Task<LifecycleRun> RecordAsync(
        LifecycleRun run, LifecycleStage stage, string status, string? detail, JudgeKind kind, CancellationToken cancellationToken, string? by = null)
    {
        run = await SaveAsync(run with { Status = "running", Steps = [.. run.Steps, new LifecycleStep(stage, status, detail) { By = by }] }, cancellationToken)
            .ConfigureAwait(false);
        if (_provenance is not null)
        {
            await _provenance.AppendAsync(run.RunId,
                new PredictionProvenance { Kind = kind, JudgedBy = by, Rationale = $"{stage}:{status}" },
                cancellationToken).ConfigureAwait(false);
        }
        return run;
    }

    private Task<LifecycleRun> FailAsync(LifecycleRun run, LifecycleStage stage, string detail, CancellationToken cancellationToken)
        => SaveAsync(run with { Status = "failed", Steps = [.. run.Steps, new LifecycleStep(stage, "failed", detail)] }, cancellationToken);

    // A stage that could not be reached, on the trail as `retrying` — told apart from `failed`, which is a job or a refusal MLoop
    // answered. A tick that fails again replaces its own line, so an outage of many ticks is one entry carrying the latest reason.
    private Task<LifecycleRun> RetryLaterAsync(LifecycleRun run, LifecycleStage stage, string detail, CancellationToken cancellationToken)
    {
        var step = new LifecycleStep(stage, "retrying", detail);
        IReadOnlyList<LifecycleStep> steps = run.Steps is [.., { Status: "retrying" } last] && last.Stage == stage
            ? [.. run.Steps.Take(run.Steps.Count - 1), step]
            : [.. run.Steps, step];
        return SaveAsync(run with { Status = run.Status == "waiting_review" ? run.Status : "running", Steps = steps }, cancellationToken);
    }

    private async Task<LifecycleRun> SaveAsync(LifecycleRun run, CancellationToken cancellationToken)
    {
        run = run with { UpdatedAt = _clock() };
        await _runs.SaveAsync(run, cancellationToken).ConfigureAwait(false);
        return run;
    }

    private async Task<MLoopJob> PollToCompletionAsync(MLoopJob job, CancellationToken ct)
    {
        for (var i = 0; i < _maxPolls && !IsTerminal(job.Status); i++)
        {
            await _pollDelay(ct).ConfigureAwait(false);
            var latest = await _mloop.GetJobAsync(job.Id, ct).ConfigureAwait(false);
            if (latest is null)
            {
                job = job with { Status = UnknownStatus };
                break;
            }
            job = latest;
        }
        return job;
    }

    // Whether a call to MLoop that ended in an exception says nothing about what it was asked — no answer came
    // (HttpRequestException, a timeout) or the server asked to be tried again (5xx, 408, 429). Any other answer
    // — a refusal (4xx), a job reported failed — is a verdict, and a bug in a client is not an outage.
    private static class TransientFailure
    {
        public static bool Is(Exception ex) => ex switch
        {
            MLoopClientException c => (int)c.StatusCode >= 500
                || c.StatusCode is System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests,
            System.Net.Http.HttpRequestException => true,
            TimeoutException => true,
            // The client's own timeout surfaces as a cancellation carrying a TimeoutException; whether the caller cancelled is
            // the caller's token, checked where this is used.
            OperationCanceledException { InnerException: TimeoutException } => true,
            _ => false,
        };
    }

    private const string UnknownStatus = "unknown";
    private static bool IsUnknown(string status) => string.Equals(status, UnknownStatus, StringComparison.OrdinalIgnoreCase);
    private static bool IsCompleted(string status) => string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
    // A cancelled job (MLoop 0.55+) ended too: without it the run would poll a job that will never run again.
    private static bool IsTerminal(string status)
        => IsCompleted(status) || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
           || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);

    private static string? DescribeMetrics(IReadOnlyDictionary<string, double>? metrics)
    {
        if (metrics is null || metrics.Count == 0)
            return null;
        return string.Join(", ", metrics.Select(kv => $"{kv.Key}={kv.Value:0.###}"));
    }
}
