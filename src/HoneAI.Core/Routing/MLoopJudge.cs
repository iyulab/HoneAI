using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HoneAI.Learning;

namespace HoneAI.Routing;

/// <summary>
/// A classification model behind <c>mloop serve</c>, as a tier. Its verdict is the class MLoop predicts, with the version of the model that
/// predicted it (<see cref="MLoopModel.Version"/>): the server answers with whatever was promoted last, so the version is read from every answer
/// and a promotion while the program runs takes the standing from the new model until it has earned its own.
/// </summary>
/// <remarks>
/// A server that cannot answer is an abstention that says why in words a person can act on — not reached, too slow, the token refused, the request
/// limit reached — so a decision goes up and the record tells it from one the model was not allowed to settle. A mistake in the
/// row itself (400) abstains with what the server said. The id MLoop logged the prediction under is kept with the verdict
/// (<see cref="MLoopFeedbackSink{TValue}.PredictionIdAnnotation"/>), for feedback.
/// <para>
/// MLoop answers a row that lacks a column of the model, or holds a value there that it cannot read or never saw, as if the value were missing, and says so in
/// a warning; the answer looks as sure as any other. Trust was earned on whole rows, so the judge abstains with that warning, unless
/// <see cref="AnswerIncompleteRows"/> is set.
/// </para>
/// <para>
/// After a call that did not reach the server or got no answer in time, the server is not asked again for <see cref="PauseAfterFailure"/>: the judge abstains
/// at once with the same reason. Finding out costs seconds each time (a refused connection takes about two on Windows, a silent server the whole
/// time-out), and a program with a thousand decisions to route would pay them a thousand times.
/// </para>
/// </remarks>
/// <typeparam name="TInput">What is judged.</typeparam>
public sealed class MLoopJudge<TInput> : IJudge<TInput, string>
{
    /// <summary>The version of a tier whose model has not answered yet.</summary>
    public const string NotAnswered = "not answered";

    private readonly IMLoopClient _client;
    private readonly Func<TInput, MLoopPredictionRequest> _requestOf;
    private Silence? _silence;

    /// <param name="client">The MLoop server.</param>
    /// <param name="requestOf">The row the model reads, and the model asked when it is not the default one.</param>
    /// <param name="tierId">The tier's id.</param>
    /// <param name="costRank">Its place in the cost order.</param>
    public MLoopJudge(IMLoopClient client, Func<TInput, MLoopPredictionRequest> requestOf, string tierId = "model", int costRank = 1)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _requestOf = requestOf ?? throw new ArgumentNullException(nameof(requestOf));
        ArgumentException.ThrowIfNullOrWhiteSpace(tierId);
        Tier = new Tier { Id = tierId, Kind = JudgeKind.Ml, Version = NotAnswered, CostRank = costRank };
    }

    /// <summary>The tier. Its version is <see cref="NotAnswered"/>; a decision carries the version that answered.</summary>
    public Tier Tier { get; }

    /// <summary>
    /// Give the model's answer also for a row MLoop warned about a column of. For a model that was trained on rows with gaps and meets them every day;
    /// a column that disappears altogether then goes unnoticed as well. Default <see langword="false"/>.
    /// </summary>
    public bool AnswerIncompleteRows { get; init; }

    /// <summary>How long the server is left alone after it could not be reached or did not answer in time. Default 5 seconds; zero asks it every time.</summary>
    public TimeSpan PauseAfterFailure { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Time source for <see cref="PauseAfterFailure"/>. Defaults to the system's.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask<JudgeVerdict<string>> JudgeAsync(TInput input, JudgeContext context, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _silence) is { } silence && Clock.GetElapsedTime(silence.Since) < PauseAfterFailure)
            return JudgeVerdict<string>.Abstain(silence.Reason);

        ITracedPrediction<MLoopPredictionResult> answer;
        try
        {
            answer = await _client.PredictAsync(_requestOf(input), cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Silent("MLoop could not be reached: is `mloop serve` running at the address given?");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Silent("MLoop did not answer in time");
        }
        catch (MLoopClientException refused)
        {
            return JudgeVerdict<string>.Abstain(Refusal(refused));
        }

        var result = answer.Value;
        var version = result.Model?.Version;
        if (!result.Outputs.TryGetValue("predictedLabel", out var label) || label?.ToString() is not { Length: > 0 } value)
            return JudgeVerdict<string>.Abstain("MLoop's answer names no class: the served model is not a classifier", version: version);
        if (!AnswerIncompleteRows && result.Warnings?.FirstOrDefault(AboutTheRow) is { } warning)
            return JudgeVerdict<string>.Abstain($"the row is not what the model was trained on: {warning.TrimEnd('.')}", version: version);
        return JudgeVerdict<string>.Answer(value, answer.Provenance.Confidence, version: version,
            annotations: result.PredictionId is { Length: > 0 } id
                ? new Dictionary<string, string> { [MLoopFeedbackSink<string>.PredictionIdAnnotation] = id }
                : null);
    }

    // MLoop begins every warning about a value of the row with its column; the others are about the log or the model's files.
    private static bool AboutTheRow(string warning) => warning.StartsWith("Column '", StringComparison.Ordinal);

    private JudgeVerdict<string> Silent(string reason)
    {
        Volatile.Write(ref _silence, new Silence(Clock.GetTimestamp(), reason));
        return JudgeVerdict<string>.Abstain(reason);
    }

    private sealed record Silence(long Since, string Reason);

    private static string Refusal(MLoopClientException refused) => refused.StatusCode switch
    {
        HttpStatusCode.Unauthorized => "MLoop refused the token (401): make one with `mloop token` in the project that is served",
        HttpStatusCode.Forbidden => "MLoop refused the token (403): it does not carry the right to predict",
        HttpStatusCode.TooManyRequests => "MLoop's request limit was reached (429): raise Serve:RateLimit:PermitsPerMinute on the server (0 is none)",
        var status => $"MLoop answered {(int)status}{(SaidBy(refused.Message) is { } said ? $": {said}" : "")}",
    };

    // The server's own sentence, out of the body the client quotes.
    private static string? SaidBy(string message)
    {
        var start = message.IndexOf('{');
        if (start < 0)
            return null;
        try
        {
            using var body = JsonDocument.Parse(message[start..]);
            return body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
