using System;
using System.Collections.Generic;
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
/// </remarks>
/// <typeparam name="TInput">What is judged.</typeparam>
public sealed class MLoopJudge<TInput> : IJudge<TInput, string>
{
    /// <summary>The version of a tier whose model has not answered yet.</summary>
    public const string NotAnswered = "not answered";

    private readonly IMLoopClient _client;
    private readonly Func<TInput, MLoopPredictionRequest> _requestOf;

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

    /// <inheritdoc />
    public async ValueTask<JudgeVerdict<string>> JudgeAsync(TInput input, JudgeContext context, CancellationToken cancellationToken = default)
    {
        ITracedPrediction<MLoopPredictionResult> answer;
        try
        {
            answer = await _client.PredictAsync(_requestOf(input), cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return JudgeVerdict<string>.Abstain("MLoop could not be reached: is `mloop serve` running at the address given?");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return JudgeVerdict<string>.Abstain("MLoop did not answer in time");
        }
        catch (MLoopClientException refused)
        {
            return JudgeVerdict<string>.Abstain(Refusal(refused));
        }

        var result = answer.Value;
        var version = result.Model?.Version;
        if (!result.Outputs.TryGetValue("predictedLabel", out var label) || label?.ToString() is not { Length: > 0 } value)
            return JudgeVerdict<string>.Abstain("MLoop's answer names no class: the served model is not a classifier", version: version);
        return JudgeVerdict<string>.Answer(value, answer.Provenance.Confidence, version: version,
            annotations: result.PredictionId is { Length: > 0 } id
                ? new Dictionary<string, string> { [MLoopFeedbackSink<string>.PredictionIdAnnotation] = id }
                : null);
    }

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
