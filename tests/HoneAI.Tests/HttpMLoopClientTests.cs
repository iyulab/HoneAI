using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HoneAI;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// Unit tests for <see cref="HttpMLoopClient"/> against a stub <see cref="HttpMessageHandler"/>.
/// The canned responses mirror MLoop's actual REST shapes (grounded against
/// MLoop.API/Program.cs): /predict → {predictions:[…]}, /train → 202 {jobId},
/// /promote → 200, /info → {name,task,metrics}.
/// </summary>
public class HttpMLoopClientTests
{
    private static HttpMLoopClient Client(StubHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("http://mloop.local/") });

    [Fact]
    public async Task Predict_MapsRowToOutputsAndAttachesAutoMlProvenance()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "modelName": "weld",
              "task": "binary",
              "predictions": [
                { "predictedLabel": "NG", "probabilities": { "OK": 0.18, "NG": 0.82 } }
              ]
            }
            """));
        var client = Client(handler);

        var pred = await client.PredictAsync(new MLoopPredictionRequest(
            new Dictionary<string, object?> { ["temp"] = 36.5 }, Model: "weld"));

        Assert.Equal("NG", pred.Value.Outputs["predictedLabel"]);
        Assert.Equal(JudgeKind.Ml, pred.Provenance.Kind);
        Assert.Equal(0.82, pred.Provenance.Confidence!.Value, precision: 6);
        Assert.Equal("mloop:binary", pred.Provenance.Rationale);

        // Request shape: POST predict?name=weld with the single feature row as an array.
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Contains("predict?name=weld", handler.LastUri);
        Assert.Contains("\"temp\":36.5", handler.LastBody);
        Assert.StartsWith("[", handler.LastBody!.TrimStart());
    }

    [Fact]
    public async Task Predict_AsksAnExperimentToAnswer_AndTakesItsAnswerForTheShadows()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "experimentId": "exp-007", "modelSha256": "ab12", "task": "binary",
              "predictions": [ { "predictedLabel": "NG", "predictionId": "p-9" } ] }
            """));

        var pred = await Client(handler).PredictAsync(new MLoopPredictionRequest(
            new Dictionary<string, object?> { ["t"] = 1 }, Model: "weld", Experiment: "exp-007"));

        Assert.Contains("predict?name=weld&experiment=exp-007", handler.LastUri);
        Assert.Equal("exp-007", pred.Value.Model!.ExperimentId);
        Assert.Equal("p-9", pred.Value.PredictionId);

        // No experiment, no query: production answers, as before.
        await Client(handler).PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }));
        Assert.EndsWith("predict", handler.LastUri);
        await Client(handler).PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }, Experiment: "exp-007"));
        Assert.EndsWith("predict?experiment=exp-007", handler.LastUri);

        // The server trims the id and answers with it trimmed: a padded id is the same experiment.
        var padded = await Client(handler).PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }, Experiment: " exp-007 "));
        Assert.EndsWith("predict?experiment=exp-007", handler.LastUri);
        Assert.Equal("exp-007", padded.Value.Model!.ExperimentId);
    }

    [Fact]
    public async Task Predict_NamesItsInputContract_AndReadsWhetherTheServerCouldCheckIt()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "experimentId": "exp-3", "task": "binary",
              "inputContractUnchecked": { "requested": "prep v2" },
              "warnings": ["Input contract not checked"],
              "predictions": [ { "predictedLabel": "NG" } ] }
            """));
        var client = Client(handler);

        var pred = await client.PredictAsync(new MLoopPredictionRequest(
            new Dictionary<string, object?> { ["t"] = 1 }, Model: "weld", InputContract: " prep v2 "));
        Assert.EndsWith("predict?name=weld&inputContract=prep%20v2", handler.LastRequest!.RequestUri!.AbsoluteUri);
        Assert.Equal(new MLoopUncheckedInputContract("prep v2", null), pred.Value.InputContractUnchecked);
        Assert.False(pred.Value.Outputs.ContainsKey("inputContractUnchecked"));

        // None named, none in the query; a blank one is the caller's mistake, not «no contract».
        await client.PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }));
        Assert.DoesNotContain("inputContract", handler.LastUri);
        await Assert.ThrowsAsync<ArgumentException>(() => client.PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }, InputContract: " ")));
    }

    [Fact]
    public async Task Predict_UnderAnotherInputContract_IsTheServersRefusal()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Conflict,
            """{ "error": "The rows were prepared under input contract 'prep-v1', but experiment exp-3 was trained under 'prep-v2'" }"""));

        var refused = await Assert.ThrowsAsync<MLoopClientException>(() => Client(handler).PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }, InputContract: "prep-v1")));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("prep-v2", refused.Message);
    }

    [Fact]
    public async Task Predict_RefusesSeveralAnswersForItsOneRow()
    {
        // A server that reads a text value with line breaks as several rows answers once for each line.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            """{ "count": 3, "predictions": [ { "predictedLabel": "NG" }, { "predictedLabel": "OK" }, { "predictedLabel": "OK" } ] }"""));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Client(handler).PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?> { ["text"] = "first line\nsecond\nthird" })));
        Assert.Contains("3 predictions for 1 row", error.Message);
    }

    [Fact]
    public async Task Predict_RefusesAShadowAnswerThatAnotherModelGave()
    {
        // A server that does not read `experiment` answers with production — or does not say who answered.
        foreach (var body in new[]
        {
            """{ "experimentId": "exp-001", "predictions": [ { "predictedLabel": "OK" } ] }""",
            """{ "predictions": [ { "predictedLabel": "OK" } ] }""",
        })
        {
            var handler = new StubHandler(_ => Json(HttpStatusCode.OK, body));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Client(handler).PredictAsync(
                new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }, Experiment: "exp-007")));
            Assert.Contains("exp-007", error.Message);
        }

        await Assert.ThrowsAsync<ArgumentException>(() => Client(new StubHandler(_ => Json(HttpStatusCode.OK, "{}"))).PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }, Experiment: " ")));
    }

    [Fact]
    public async Task PredictImages_CanAskAnExperimentToAnswerToo()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "experimentId": "exp-003", "task": "image-classification", "predictions": [ { "predictedLabel": "ok" } ] }
            """));

        var answered = await Client(handler).PredictImagesAsync(
            new MLoopImagePredictionRequest([new byte[] { 1, 2, 3 }], Model: "parts", Experiment: "exp-003"));

        Assert.Single(answered);
        Assert.Contains("predict?name=parts&experiment=exp-003", handler.LastUri);
    }

    [Fact]
    public async Task PredictImages_CanAskAnObjectDetectorForItsLowerScoringBoxes()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "experimentId": "exp-005", "task": "object-detection",
              "predictions": [ { "detections": [ { "label": "scratch", "score": 0.31, "x0": 1, "y0": 2, "x1": 30, "y1": 40 } ] } ] }
            """));

        var answered = await Client(handler).PredictImagesAsync(
            new MLoopImagePredictionRequest([new byte[] { 1 }], Model: "parts", ScoreThreshold: 0.3));

        Assert.Contains("predict?name=parts&scoreThreshold=0.3", handler.LastUri);
        Assert.True(answered[0].Value.Outputs.ContainsKey("detections"));   // the answer passes through as the server wrote it

        var plain = new StubHandler(_ => Json(HttpStatusCode.OK, """{ "task": "object-detection", "predictions": [ { "detections": [] } ] }"""));
        await Client(plain).PredictImagesAsync(new MLoopImagePredictionRequest([new byte[] { 1 }]));
        Assert.DoesNotContain("scoreThreshold", plain.LastUri);   // no value, the server's own operating point
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    public async Task PredictImages_RefusesAScoreThresholdTheServerWouldRefuse(double threshold)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Client(handler).PredictImagesAsync(
            new MLoopImagePredictionRequest([new byte[] { 1 }], ScoreThreshold: threshold)));
    }

    [Fact]
    public async Task Predict_NamesTheAnsweringModel_ByExperimentAndContent()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "experimentId": "exp-004", "modelSha256": "90d449d5", "task": "binary",
              "predictions": [ { "predictedLabel": "NG" } ] }
            """));

        var pred = await Client(handler).PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }));

        Assert.Equal(new MLoopModel("exp-004", "90d449d5"), pred.Value.Model);
    }

    [Fact]
    public async Task Predict_FromAServerThatNamesNoModel_HasNone()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{ "predictions": [ { "predictedLabel": "NG" } ] }"""));

        var pred = await Client(handler).PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }));

        Assert.Null(pred.Value.Model);
    }

    [Fact]
    public async Task Predict_SurfacesTheLoggedPredictionId_NotAsAnOutput()
    {
        // MLoop logs a served row and returns the id feedback is recorded against.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "task": "binary", "predictions": [ { "predictedLabel": "NG", "predictionId": "9f2c4e1a7b3d5f60" } ] }
            """));

        var pred = await Client(handler).PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["t"] = 1 }));

        Assert.Equal("9f2c4e1a7b3d5f60", pred.Value.PredictionId);
        Assert.False(pred.Value.Outputs.ContainsKey("predictionId"));
    }

    [Fact]
    public async Task PredictImages_SendsTheImagesThemselves_AndTracesEachAnswerInOrder()
    {
        // MLoop 0.45 POST /predict for an image-classification model: {"images": [base64, …]} → one row per image.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "modelName": "parts",
              "task": "image-classification",
              "predictions": [
                { "predictedLabel": "scratch", "probabilities": { "ok": 0.1, "scratch": 0.9 }, "confidence": 0.9, "predictionId": "a1" },
                { "predictedLabel": "ok", "probabilities": { "ok": 0.7, "scratch": 0.3 }, "confidence": 0.7, "predictionId": "a2" }
              ]
            }
            """));
        byte[] first = [0x89, 0x50, 0x4E, 0x47], second = [0xFF, 0xD8, 0xFF];

        var answers = await Client(handler).PredictImagesAsync(new MLoopImagePredictionRequest([first, second], Model: "parts"));

        Assert.Equal(2, answers.Count);
        Assert.Equal("scratch", answers[0].Value.Outputs["predictedLabel"]);
        Assert.Equal(0.9, answers[0].Provenance.Confidence!.Value, precision: 6);
        Assert.Equal("a2", answers[1].Value.PredictionId);
        Assert.Equal("mloop:image-classification", answers[1].Provenance.Rationale);
        Assert.All(answers, a => Assert.Equal(JudgeKind.Ml, a.Provenance.Kind));
        Assert.Contains("predict?name=parts", handler.LastUri);
        Assert.Contains($"\"images\":[\"{Convert.ToBase64String(first)}\",\"{Convert.ToBase64String(second)}\"]", handler.LastBody);
    }

    [Fact]
    public async Task PredictImages_ReadsAnImageAnomalyAnswer_AsAScoreWithNoConfidenceOfItsOwn()
    {
        // MLoop POST /predict for an image-anomaly model answers per image in "images": a distance score, the crop it
        // scored and the patch distances — not "predictions", and not a probability.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "modelName": "tiles",
              "task": "image-anomaly",
              "baseline": 1.4,
              "images": [
                { "score": 6.8, "crop": { "x0": 0, "y0": 0, "x1": 224, "y1": 224 }, "distances": [0.2, 6.8] },
                { "score": 1.1, "crop": { "x0": 0, "y0": 0, "x1": 224, "y1": 224 }, "distances": [0.3, 1.1] }
              ]
            }
            """));

        var answers = await Client(handler).PredictImagesAsync(new MLoopImagePredictionRequest([new byte[] { 1 }, new byte[] { 2 }], Model: "tiles"));

        Assert.Equal(2, answers.Count);
        Assert.Equal(6.8, Convert.ToDouble(answers[0].Value.Outputs["score"]), precision: 6);
        Assert.Equal(0.0, answers[0].Provenance.Confidence!.Value);   // 6.8 is a distance: reading it as a confidence would call the worst image certain
        Assert.Equal("mloop:image-anomaly", answers[1].Provenance.Rationale);
    }

    [Fact]
    public async Task PredictImages_RefusesAnAnswerThatDoesNotCoverEveryImage()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{ "predictions": [ { "predictedLabel": "ok" } ] }"""));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(handler).PredictImagesAsync(new MLoopImagePredictionRequest([new byte[] { 1 }, new byte[] { 2 }])));
    }

    [Fact]
    public async Task PredictImages_ASkippedImage_IsMLoopsRefusalWithItsIndex()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest, """{ "error": "Image 1 could not be decoded", "index": 1 }"""));

        var refusal = await Assert.ThrowsAsync<MLoopClientException>(() =>
            Client(handler).PredictImagesAsync(new MLoopImagePredictionRequest([new byte[] { 1 }, new byte[] { 2 }])));
        Assert.Equal(HttpStatusCode.BadRequest, refusal.StatusCode);
        Assert.Contains("\"index\": 1", refusal.Message);
    }

    [Fact]
    public async Task Embed_ReturnsTheVectorsWithTheEncoderThatMadeThem()
    {
        // MLoop 0.44+ POST /embed?encoder=<id> → {encoder{id,version,sha256,dimension,normalized}, vectors}.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "encoder": { "id": "dinov2-small", "version": "1", "sha256": "f22797ea", "dimension": 3, "normalized": true },
              "vectors": [ [0.6, 0.8, 0.0], [0.0, 0.0, 1.0] ]
            }
            """));

        var embedding = await Client(handler).EmbedAsync(new MLoopEmbeddingRequest([new byte[] { 1 }, new byte[] { 2 }], Encoder: "dinov2-small"));

        Assert.Equal(new MLoopEncoder("dinov2-small", "1", "f22797ea", 3, true), embedding.Encoder);
        Assert.Equal([0.6f, 0.8f, 0f], embedding.Vectors[0]);
        Assert.Equal([0f, 0f, 1f], embedding.Vectors[1]);
        Assert.Contains("embed?encoder=dinov2-small", handler.LastUri);
        Assert.Contains("\"images\":[\"AQ==\",\"Ag==\"]", handler.LastBody);
    }

    [Fact]
    public async Task EmbedTexts_SendsTheTexts_AndReadsTheTextEncodersIdentityAndTheTruncatedCount()
    {
        // MLoop 0.46+ POST /embed?encoder=<id> with {"texts": […]} → {encoder{…, kind, tokenizerSha256}, vectors, truncated}.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "encoder": { "id": "multilingual-minilm", "version": "1", "sha256": "10f7a088", "dimension": 2, "normalized": true,
                           "preprocessor": "xlm-roberta/1", "kind": "text", "tokenizerSha256": "cfc8146a" },
              "vectors": [ [0.6, 0.8], [1.0, 0.0] ],
              "truncated": 1
            }
            """));

        var embedding = await Client(handler).EmbedTextsAsync(new MLoopTextEmbeddingRequest(["배송이 빨라요", "long text"], Encoder: "multilingual-minilm"));

        Assert.Equal(new MLoopEncoder("multilingual-minilm", "1", "10f7a088", 2, true, "xlm-roberta/1", "text", "cfc8146a"), embedding.Encoder);
        Assert.Equal([0.6f, 0.8f], embedding.Vectors[0]);
        Assert.Equal(1, embedding.Truncated);
        Assert.Contains("embed?encoder=multilingual-minilm", handler.LastUri);
        Assert.Contains("\"texts\":[", handler.LastBody);
        Assert.DoesNotContain("images", handler.LastBody);
    }

    [Fact]
    public async Task EmbedTexts_AnsweredWithAnotherCount_IsAnError()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "encoder": { "id": "e", "version": "1", "dimension": 1, "normalized": true, "kind": "text" }, "vectors": [ [1.0] ] }
            """));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(handler).EmbedTextsAsync(new MLoopTextEmbeddingRequest(["a", "b"])));
    }

    [Fact]
    public async Task Embed_WithoutAnEncoder_LeavesTheChoiceToTheServer()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "encoder": { "id": "e", "version": "1", "sha256": null, "dimension": 1, "normalized": true }, "vectors": [ [1.0] ] }
            """));

        var embedding = await Client(handler).EmbedAsync(new MLoopEmbeddingRequest([new byte[] { 1 }]));

        Assert.EndsWith("embed", handler.LastUri);
        Assert.Null(embedding.Encoder.Sha256);
    }

    [Fact]
    public async Task Embed_ReadsThePreprocessorRevision_PartOfTheSpacesIdentity()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "encoder": { "id": "e", "version": "1", "sha256": "ab", "dimension": 1, "normalized": true, "preprocessor": "pillow/2" }, "vectors": [ [1.0] ] }
            """));

        var embedding = await Client(handler).EmbedAsync(new MLoopEmbeddingRequest([new byte[] { 1 }]));

        Assert.Equal("pillow/2", embedding.Encoder.Preprocessor);
        Assert.Null(embedding.Grid);
        Assert.Null(embedding.Patches);
    }

    [Fact]
    public async Task Embed_WithPatches_AsksForThem_AndReadsTheGridAndEachImagesCrop()
    {
        // MLoop 0.46+ POST /embed?patches=true → also grid{rows,columns,patchSize,cropSize} and patches[{crop, vectors}].
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "encoder": { "id": "e", "version": "1", "sha256": "ab", "dimension": 2, "normalized": true, "preprocessor": "pillow/2" },
              "vectors": [ [1.0, 0.0] ],
              "grid": { "rows": 1, "columns": 2, "patchSize": 14, "cropSize": 28 },
              "patches": [ { "crop": { "x0": 10.5, "y0": 0, "x1": 66.5, "y1": 28 }, "vectors": [ [0.0, 1.0], [0.6, 0.8] ] } ]
            }
            """));

        var embedding = await Client(handler).EmbedAsync(new MLoopEmbeddingRequest([new byte[] { 1 }], Encoder: "e", Patches: true));

        Assert.Contains("embed?encoder=e&patches=true", handler.LastUri);
        Assert.Equal(new MLoopPatchGrid(1, 2, 14, 28), embedding.Grid);
        var image = Assert.Single(embedding.Patches!);
        Assert.Equal(new MLoopImageRegion(10.5, 0, 66.5, 28), image.Crop);
        Assert.Equal([0.6f, 0.8f], image.Vectors[1]);
    }

    [Fact]
    public async Task Embed_WithPatches_FromAServerThatIgnoresTheAsk_IsAnError()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "encoder": { "id": "e", "version": "1", "sha256": "ab", "dimension": 1, "normalized": true }, "vectors": [ [1.0] ] }
            """));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(handler).EmbedAsync(new MLoopEmbeddingRequest([new byte[] { 1 }], Patches: true)));

        Assert.Contains("0.46", ex.Message);
    }

    [Fact]
    public async Task RecordFeedback_PostsTheValueSourceAndWeight()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{ "recorded": true }"""));

        await Client(handler).RecordFeedbackAsync(new MLoopFeedback("9f2c4e1a7b3d5f60", "NG", "person-a@1", 4.0));

        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.EndsWith("feedback", handler.LastUri);
        Assert.Contains("\"predictionId\":\"9f2c4e1a7b3d5f60\"", handler.LastBody);
        Assert.Contains("\"actualValue\":\"NG\"", handler.LastBody);
        Assert.Contains("\"source\":\"person-a@1\"", handler.LastBody);
        Assert.Contains("\"weight\":4", handler.LastBody);
    }

    [Fact]
    public async Task CreateSample_PostsTheRequest_AndReadsTheFile()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "modelName": "weld", "path": ".mloop/samples/weld_20261021.csv", "sampledCount": 10, "labeledCount": 4,
              "totalAvailable": 12, "strategy": "FeedbackPriority", "labelColumn": "y", "weightColumn": "weight" }
            """));

        var sample = await Client(handler).CreateSampleAsync(new MLoopSampleRequest("weld", 10, "feedback-priority"));

        Assert.Equal(new MLoopSample(".mloop/samples/weld_20261021.csv", 10, 4, "y", "weight"), sample);
        Assert.EndsWith("samples", handler.LastUri);
        Assert.Contains("\"strategy\":\"feedback-priority\"", handler.LastBody);
    }

    [Fact]
    public async Task Train_SendsAdditionalDataFiles_OnlyWhenThereAreAny()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Accepted, """{ "jobId": "job-1" }"""));
        var client = Client(handler);

        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification", "weld", [".mloop/samples/s.csv"], "weight"));
        Assert.Contains("\"additionalDataFiles\":[\".mloop/samples/s.csv\"]", handler.LastBody);
        Assert.Contains("\"weight\":\"weight\"", handler.LastBody);

        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification"));
        Assert.DoesNotContain("additionalDataFiles", handler.LastBody);
        Assert.DoesNotContain("promote", handler.LastBody);                // MLoop's default: it promotes

        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification", Promote: false));
        Assert.Contains("\"promote\":false", handler.LastBody);
    }

    // An image task has no label column to name (the label is the folder): a null label was sent as "" and read by the server as a
    // column named «», which failed every image-task run. Unset is absent, like the other optional fields.
    // A client on another machine cannot write into the server's project folder: the file travels as the body of POST datasets, its
    // name in the query (the name decides table or zip), and the answer's path is what Train takes.
    [Fact]
    public async Task UploadDataset_SendsTheFileAsTheBody_AndReturnsThePathTrainTakes()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Created, """
            { "id": "ds-20261118-010203-abcd1234", "kind": "table", "dataFile": "datasets/uploads/ds-20261118-010203-abcd1234/weld data.csv",
              "files": 1, "bytes": 24, "createdAt": "2026-11-18T01:02:03.5Z" }
            """));
        var client = Client(handler);
        using var content = new System.IO.MemoryStream("a,b,y\n1,2,x\n3,4,z\n"u8.ToArray());

        var dataset = await client.UploadDatasetAsync(new MLoopDatasetUpload("weld data.csv", content, "binary-classification"));

        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Contains("datasets?fileName=weld%20data.csv&task=binary-classification", handler.LastRequest!.RequestUri!.AbsoluteUri);
        Assert.Equal("a,b,y\n1,2,x\n3,4,z\n", handler.LastBody);
        Assert.Equal("ds-20261118-010203-abcd1234", dataset.Id);
        Assert.Equal("table", dataset.Kind);
        Assert.Equal("datasets/uploads/ds-20261118-010203-abcd1234/weld data.csv", dataset.DataPath);
        Assert.Equal((1, 24L), (dataset.Files, dataset.Bytes));
        Assert.Equal(new DateTimeOffset(2026, 11, 18, 1, 2, 3, 500, TimeSpan.Zero), dataset.CreatedAt);

        // No task named: no task asked for — the server leaves the shape unchecked, as an absent field does elsewhere.
        using var again = new System.IO.MemoryStream("x"u8.ToArray());
        await client.UploadDatasetAsync(new MLoopDatasetUpload("d.csv", again));
        Assert.DoesNotContain("task=", handler.LastRequest!.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task UploadDataset_CarriesTheServersRefusal_NotAnEmptyResult()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest, """{ "error": "The upload is not a table for binary-classification." }"""));
        using var content = new System.IO.MemoryStream("x"u8.ToArray());

        var ex = await Assert.ThrowsAsync<MLoopClientException>(
            () => Client(handler).UploadDatasetAsync(new MLoopDatasetUpload("d.zip", content, "binary-classification")));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("not a table", ex.Message);
    }

    [Fact]
    public async Task DeleteDataset_SaysWhetherThereWasOne_AndRefusesWhileAJobTrainsOnIt()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/gone")
            ? Json(HttpStatusCode.NotFound, """{ "error": "No dataset 'gone'." }""")
            : request.RequestUri.AbsolutePath.EndsWith("/busy")
                ? Json(HttpStatusCode.Conflict, """{ "error": "Job 'job-1' is training on dataset 'busy'; remove it when the job has finished." }""")
                : new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = Client(handler);

        Assert.True(await client.DeleteDatasetAsync("ds-1"));
        Assert.Equal(HttpMethod.Delete, handler.LastRequest!.Method);
        Assert.False(await client.DeleteDatasetAsync("gone"));
        var ex = await Assert.ThrowsAsync<MLoopClientException>(() => client.DeleteDatasetAsync("busy"));
        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Contains("training on dataset", ex.Message);
    }

    [Fact]
    public async Task Train_LeavesTheLabelAndTheTaskOut_WhenTheyAreNotSet()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Accepted, """{ "jobId": "job-1" }"""));
        var client = Client(handler);

        await client.TrainAsync(new MLoopTrainRequest("datasets/images", Label: null, Task: null, Model: "vision"));

        Assert.DoesNotContain("labelColumn", handler.LastBody);
        Assert.DoesNotContain("\"task\"", handler.LastBody);
        Assert.Contains("\"dataFile\":\"datasets/images\"", handler.LastBody);

        await client.TrainAsync(new MLoopTrainRequest("datasets/images", Label: "  ", Task: "image-classification"));
        Assert.DoesNotContain("labelColumn", handler.LastBody);
        Assert.Contains("\"task\":\"image-classification\"", handler.LastBody);
    }

    [Fact]
    public async Task Train_ForwardsBalanceBudgetMetricSplitAndRows_OnlyWhenSet()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Accepted, """{ "jobId": "job-1" }"""));
        var client = Client(handler);

        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification",
            Balance: "auto", TimeLimitSeconds: 120, Metric: "auc", TestSplit: 0.25, MaxRows: 50000));
        Assert.Contains("\"balance\":\"auto\"", handler.LastBody);
        Assert.Contains("\"timeLimitSeconds\":120", handler.LastBody);
        Assert.Contains("\"metric\":\"auc\"", handler.LastBody);
        Assert.Contains("\"testSplit\":0.25", handler.LastBody);
        Assert.Contains("\"maxRows\":50000", handler.LastBody);

        // Unset: absent, so the project's mloop.yaml decides — as an absent CLI option does.
        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification"));
        foreach (var field in new[] { "balance", "timeLimitSeconds", "metric", "testSplit", "maxRows" })
            Assert.DoesNotContain($"\"{field}\"", handler.LastBody);
    }

    [Fact]
    public async Task Train_AsksForAPortableModel_OnlyWhenSet_AndTheJobEchoesWhatTheServerRead()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Accepted, """{ "jobId": "job-1" }""")
            : Json(HttpStatusCode.OK, request.RequestUri!.AbsolutePath.EndsWith("job-1")
                ? """{ "jobId": "job-1", "status": "Completed", "experimentId": "exp-4", "portable": true }"""
                : """{ "jobId": "job-2", "status": "Completed", "experimentId": "exp-5" }"""));
        var client = Client(handler);

        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification", Model: "scope-a", Portable: true));
        Assert.Contains("\"portable\":true", handler.LastBody);
        Assert.True((await client.GetJobAsync("job-1"))!.Portable);

        // An explicit false is sent (it overrides a project definition that says portable); unset leaves the field out entirely.
        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification", Portable: false));
        Assert.Contains("\"portable\":false", handler.LastBody);
        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification"));
        Assert.DoesNotContain("portable", handler.LastBody);

        // A server that does not report it (older than 0.52) leaves the answer unknown rather than false.
        Assert.Null((await client.GetJobAsync("job-2"))!.Portable);
    }

    [Fact]
    public async Task Train_SendsTheInputContract_OnlyWhenNamed_AndInfoReadsProductions()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Accepted, """{ "jobId": "job-1" }""")
            : Json(HttpStatusCode.OK, """{ "name": "weld", "experimentId": "exp-4", "inputContract": "prep-v2" }"""));
        var client = Client(handler);

        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification", InputContract: " prep-v2 "));
        Assert.Contains("\"inputContract\":\"prep-v2\"", handler.LastBody);
        await client.TrainAsync(new MLoopTrainRequest("d.csv", "y", "binary-classification"));
        Assert.DoesNotContain("inputContract", handler.LastBody);

        Assert.Equal("prep-v2", (await client.GetInfoAsync("weld"))!.InputContract);
    }

    [Fact]
    public async Task GetJob_ReadsWhetherMLoopPromoted_WhyItKeptTheModel_AndWhyAJobFailed()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("job-1")
            ? Json(HttpStatusCode.OK, """
                { "jobId": "job-1", "status": "Completed", "experimentId": "exp-4", "promoted": false,
                  "keptInStagingReason": "promote: false was requested",
                  "warnings": ["Near-perfect on held-out rows (auc 1.0000)"] }
                """)
            : Json(HttpStatusCode.OK, """{ "jobId": "job-2", "status": "Failed", "statusMessage": "Label column 'y' not found" }"""));
        var client = Client(handler);

        var kept = await client.GetJobAsync("job-1");
        var failed = await client.GetJobAsync("job-2");

        Assert.Equal(false, kept!.Promoted);
        Assert.Equal("promote: false was requested", kept.KeptInStagingReason);
        Assert.Equal(["Near-perfect on held-out rows (auc 1.0000)"], kept.Warnings);
        Assert.Null(failed!.Promoted);                                      // not reported: unknown, not «no»
        Assert.Null(failed.Warnings);
        Assert.Equal("Label column 'y' not found", failed.StatusMessage);
    }

    [Fact]
    public async Task RecordFeedback_UnknownPrediction_IsAClientError()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound, """{ "title": "Prediction not found" }"""));

        var error = await Assert.ThrowsAsync<MLoopClientException>(
            () => Client(handler).RecordFeedbackAsync(new MLoopFeedback("0000000000000000", "NG")));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }

    [Fact]
    public async Task Predict_FallsBackToScoreWhenNoProbabilities()
    {
        // Regression with no conformal band (old model / bare point estimate) → the scalar score itself.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "task": "regression", "predictions": [ { "score": 0.4 } ] }
            """));

        var pred = await Client(handler).PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?>()));

        Assert.Equal(0.4, pred.Provenance.Confidence!.Value, precision: 6);
    }

    [Fact]
    public async Task Predict_PrefersServerConfidence_OverLocalDerivation()
    {
        // MLoop owns the confidence rule (ConfidencePolicy) and sends it as a `confidence` field. When
        // present it wins, even if the raw probabilities would derive a different value locally.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "task": "binary-classification", "predictions": [
                { "predictedLabel": "NG", "confidence": 0.42, "probabilities": { "NG": 0.95, "OK": 0.05 } } ] }
            """));

        var pred = await Client(handler).PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?>()));

        Assert.Equal(0.42, pred.Provenance.Confidence!.Value, precision: 6); // server value, not max-prob 0.95
    }

    [Theory]
    // D17 — regression confidence from the conformal band width, not the raw Score. confidence =
    // 1 − min(halfWidth / |Score|, 1): a narrow band (certain) is high-confidence, a wide band (the
    // heteroscedastic σ-model flags an uncertain row) low. Before the fix ConfidenceOf clamped the raw
    // Score (a predicted target value, e.g. 15) to [0,1] → meaningless confidence 1.0 for every row.
    [InlineData(15.0, 14.0, 16.0, 0.9333)]  // narrow band (half=1)  → trusted
    [InlineData(15.0, 12.0, 18.0, 0.8000)]  // moderate band (half=3)
    [InlineData(15.0, 8.0, 22.0, 0.5333)]   // wide band (half=7)     → escalate-worthy
    public async Task Predict_RegressionBand_MapsWidthToConfidence(double score, double lower, double upper, double expected)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, $$"""
            { "task": "regression", "predictions": [ { "score": {{score.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "scoreLowerBound": {{lower.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "scoreUpperBound": {{upper.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "intervalConfidence": 0.9 } ] }
            """));

        var pred = await Client(handler).PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?>()));

        Assert.Equal(expected, pred.Provenance.Confidence!.Value, precision: 3);
    }

    [Theory]
    // Anomaly confidence is distance from the 0.5 decision boundary, normalized: |score-0.5|*2
    // (RandomizedPca Score ∈ [0,1], threshold 0.5 — Microsoft.ML docs). Confidence is in the
    // anomaly/normal DECISION, not P(anomaly): a strong anomaly AND a strong inlier are both
    // high-confidence; only boundary scores are low-confidence. D10 — before the fix ConfidenceOf
    // read only `probabilities`/`score`, ignored `anomalyScore`, so every anomaly row scored 0.
    [InlineData(0.986, 0.972)]  // strong anomaly  → trusted
    [InlineData(0.197, 0.606)]  // borderline normal
    [InlineData(0.05, 0.90)]    // strong inlier   → trusted (NOT low-confidence)
    [InlineData(0.5, 0.0)]      // exactly on the boundary → no confidence
    [InlineData(1.0, 1.0)]      // most anomalous
    public async Task Predict_AnomalyScore_MapsToBoundaryDistanceConfidence(double anomalyScore, double expected)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, $$"""
            { "task": "anomaly-detection", "predictions": [ { "isAnomaly": true, "anomalyScore": {{anomalyScore.ToString(System.Globalization.CultureInfo.InvariantCulture)}} } ] }
            """));

        var pred = await Client(handler).PredictAsync(
            new MLoopPredictionRequest(new Dictionary<string, object?>()));

        Assert.Equal(expected, pred.Provenance.Confidence!.Value, precision: 3);
    }

    [Fact]
    public async Task Predict_ThrowsMLoopClientExceptionOnServerError()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.InternalServerError, """{ "error": "boom" }"""));

        var ex = await Assert.ThrowsAsync<MLoopClientException>(() =>
            Client(handler).PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?>())));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Fact]
    public async Task Train_PostsRequiredFieldsAndReturnsQueuedJob()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Accepted, """
            { "jobId": "job-7", "message": "Training job created." }
            """));

        var job = await Client(handler).TrainAsync(
            new MLoopTrainRequest("data.csv", Label: "target", Task: "binary", Model: "weld"));

        Assert.Equal("job-7", job.Id);
        Assert.Equal("queued", job.Status);
        Assert.Contains("\"dataFile\":\"data.csv\"", handler.LastBody);
        Assert.Contains("\"labelColumn\":\"target\"", handler.LastBody);
        Assert.Contains("\"task\":\"binary\"", handler.LastBody);
    }

    [Fact]
    public async Task Promote_PostsExperimentAndModel()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{ "promoted": true }"""));

        await Client(handler).PromoteAsync("weld", "exp-003");

        Assert.Contains("promote", handler.LastUri);
        Assert.Contains("\"experimentId\":\"exp-003\"", handler.LastBody);
        Assert.Contains("\"name\":\"weld\"", handler.LastBody);
    }

    [Fact]
    public async Task GetInfo_ParsesTaskAndMetricsMap()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "name": "weld", "task": "binary", "metrics": { "auc": 0.93, "f1": 0.88 } }
            """));

        var info = await Client(handler).GetInfoAsync("weld");

        Assert.NotNull(info);
        Assert.Equal("weld", info!.Model);
        Assert.Equal("binary", info.Task);
        Assert.Equal(0.93, info.Metrics!["auc"]);
        Assert.Equal(0.88, info.Metrics["f1"]);
    }

    [Fact]
    public async Task CancelJob_SendsADelete_AndReadsTheJobAsTheServerAnswered()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Accepted, """
            { "jobId": "job-7", "status": "Running", "cancelRequestedAt": "2026-12-04T01:02:03Z" }
            """));

        var job = await Client(handler).CancelJobAsync("job-7");

        Assert.EndsWith("/jobs/job-7", handler.LastUri);
        Assert.Equal(HttpMethod.Delete, handler.LastMethod);
        Assert.Equal("running", job!.Status);   // in the contract's words, as GetJobAsync reads them
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 1, 2, 3, TimeSpan.Zero), job.CancelRequestedAt);
    }

    [Fact]
    public async Task CancelJob_AnUnknownJobIsNull_AndAJobDecidingItsPromotionIsAnError()
    {
        var unknown = new StubHandler(_ => Json(HttpStatusCode.NotFound, """{ "error": "Job 'x' not found." }"""));
        Assert.Null(await Client(unknown).CancelJobAsync("x"));

        var tooLate = new StubHandler(_ => Json(HttpStatusCode.Conflict, """{ "error": "Job 'y' is deciding its promotion; it completes." }"""));
        var refused = await Assert.ThrowsAsync<MLoopClientException>(() => Client(tooLate).CancelJobAsync("y"));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task Evaluate_ReadsMetricsConfusionAndThePairedComparison()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "modelName": "weld", "experimentId": "exp-4", "task": "multiclass-classification", "weightColumn": "w",
              "metrics": { "macro_accuracy": 0.81 },
              "confusion": { "classes": ["ok", "danger"], "counts": [[8, 2], [1, 9]], "total": 20 },
              "comparison": {
                "against": "exp-2", "metrics": { "macro_accuracy": 0.78 },
                "paired": { "measure": "error_rate", "rows": 20, "candidate": 0.15, "baseline": 0.2,
                            "difference": -0.05, "low": -0.12, "high": 0.02, "verdict": "Indistinguishable" }
              },
              "warnings": ["2 rows overlap the training data"]
            }
            """));

        var evaluation = await Client(handler).EvaluateAsync(
            new MLoopEvaluationRequest("eval.csv", "exp-4", "weld", Weight: "w", Against: "production"));

        Assert.EndsWith("/evaluate", handler.LastUri);
        Assert.Contains("\"against\":\"production\"", handler.LastBody);
        Assert.Contains("\"weight\":\"w\"", handler.LastBody);
        Assert.Equal("exp-4", evaluation.ExperimentId);
        Assert.Equal(0.81, evaluation.Metrics["macro_accuracy"]);
        Assert.Equal(0.9, evaluation.Confusion!.Recall(["DANGER"]));                // 9 of 10, names ignore case
        Assert.Equal("exp-2", evaluation.Against);
        Assert.Equal(new MLoopPairedComparison("error_rate", 20, 0.15, 0.2, -0.05, -0.12, 0.02, "Indistinguishable"), evaluation.Paired);
        Assert.Equal(["2 rows overlap the training data"], evaluation.Warnings);
        Assert.Equal("w", evaluation.WeightColumn);
    }

    [Fact]
    public async Task Evaluate_SaysNoWeight_WhenEveryRowCountedOnce()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "modelName": "weld", "experimentId": "exp-4", "task": "binary-classification", "metrics": { "auc": 0.9 } }
            """));

        var evaluation = await Client(handler).EvaluateAsync(new MLoopEvaluationRequest("eval.csv", "exp-4", "weld", Weight: "w"));

        Assert.Null(evaluation.WeightColumn);
    }

    [Fact]
    public async Task Evaluate_AnImageAnomalyFolder_NamesItsNormalClass_AndReadsWhichSubfoldersWereWhich()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "experimentId": "exp-3", "task": "image-anomaly", "metrics": { "auroc": 0.97 },
              "normalClasses": ["pass"], "anomalyClasses": ["crack", "scratch"] }
            """));

        var evaluation = await Client(handler).EvaluateAsync(
            new MLoopEvaluationRequest("datasets/uploads/u1", "exp-3", NormalClass: "pass"));

        Assert.Contains("\"normalClass\":\"pass\"", handler.LastBody);
        Assert.Equal(0.97, evaluation.Metrics["auroc"]);
        Assert.Equal(["pass"], evaluation.NormalClasses);
        Assert.Equal(["crack", "scratch"], evaluation.AnomalyClasses);
    }

    [Fact]
    public async Task Evaluate_SendsNoNormalClass_WhenNoneIsSet_SoAnOlderServerTakesTheBody()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{ "experimentId": "exp-4", "metrics": { "auc": 0.9 } }"""));

        var evaluation = await Client(handler).EvaluateAsync(new MLoopEvaluationRequest("eval.csv", "exp-4"));

        Assert.DoesNotContain("normalClass", handler.LastBody);
        Assert.Null(evaluation.NormalClasses);
        Assert.Null(evaluation.AnomalyClasses);
    }

    [Fact]
    public async Task Evaluate_SaysWhyAComparisonWasNotPaired_AndRefusesASkippedEvaluation()
    {
        var notPaired = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "experimentId": "exp-4", "metrics": { "r_squared": 0.7 },
              "comparison": { "against": "exp-2", "metrics": {}, "notPaired": "ranking has no per-row measure to pair" } }
            """));
        var evaluation = await Client(notPaired).EvaluateAsync(new MLoopEvaluationRequest("eval.csv", "exp-4", Against: "production"));
        Assert.Null(evaluation.Paired);
        Assert.Null(evaluation.Confusion);
        Assert.Contains("per-row", evaluation.NotPaired!);

        var skipped = new StubHandler(_ => Json(HttpStatusCode.OK, """{ "status": "skipped", "reason": "no_production_model" }"""));
        await Assert.ThrowsAsync<MLoopClientException>(() => Client(skipped).EvaluateAsync(new MLoopEvaluationRequest("eval.csv")));
    }

    [Fact]
    public async Task Rollback_ReadsWhatProductionWasPutBackTo()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "modelName": "weld", "experimentId": "exp-2", "previousExperimentId": "exp-4", "backupPath": "x" }
            """));

        var rollback = await Client(handler).RollbackAsync("weld");

        Assert.Equal(new MLoopRollback("exp-2", "exp-4"), rollback);
        Assert.Contains("\"name\":\"weld\"", handler.LastBody);

        var conflict = new StubHandler(_ => Json(HttpStatusCode.Conflict, """{ "error": "nothing to roll back to" }"""));
        var error = await Assert.ThrowsAsync<MLoopClientException>(() => Client(conflict).RollbackAsync("weld"));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
    }

    [Fact]
    public async Task GetInfo_ReturnsNullOnNotFound()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound, """{ "error": "no model" }"""));

        Assert.Null(await Client(handler).GetInfoAsync("ghost"));
    }

    [Fact]
    public async Task GetJob_CompletedJob_CarriesExperimentAndMetrics()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "jobId": "job-7",
              "status": "Completed",
              "experimentId": "exp-003",
              "metrics": { "auc": 0.94 },
              "bestTrainer": "LightGbm"
            }
            """));

        var job = await Client(handler).GetJobAsync("job-7");

        Assert.NotNull(job);
        Assert.Equal("job-7", job!.Id);
        Assert.Equal("completed", job.Status); // the contract's word, whatever case MLoop writes
        Assert.Equal("exp-003", job.ExperimentId);
        Assert.Equal(0.94, job.Metrics!["auc"]);
        Assert.Contains("jobs/job-7", handler.LastUri);
    }

    [Fact]
    public async Task GetJob_RunningJob_HasNoExperimentYet()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "jobId": "job-7", "status": "Running" }
            """));

        var job = await Client(handler).GetJobAsync("job-7");

        Assert.Equal("running", job!.Status);
        Assert.Null(job.ExperimentId);
        Assert.Null(job.Metrics);
    }

    [Fact]
    public async Task GetJob_ReturnsNullOnNotFound()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound, """{ "error": "no job" }"""));

        Assert.Null(await Client(handler).GetJobAsync("ghost"));
    }

    [Fact]
    public async Task Forecast_MapsPointsWithBandsAndSendsHorizonObjectBody()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {
              "task": "forecasting",
              "count": 3,
              "predictions": [
                { "score": 10.0, "scoreLowerBound": 9.0,  "scoreUpperBound": 11.0, "intervalConfidence": 0.95, "confidence": 0.9 },
                { "score": 10.5, "scoreLowerBound": 9.0,  "scoreUpperBound": 12.0, "intervalConfidence": 0.95, "confidence": 0.8 },
                { "score": 11.0, "scoreLowerBound": 8.5,  "scoreUpperBound": 13.5, "intervalConfidence": 0.95, "confidence": 0.7 }
              ]
            }
            """));
        var client = Client(handler);

        var forecast = await client.ForecastAsync(new MLoopForecastRequest(Horizon: 3, Model: "demand"));

        Assert.Equal(3, forecast.Value.Points.Count);
        Assert.Equal(10.0, forecast.Value.Points[0].Value);
        Assert.Equal(9.0, forecast.Value.Points[0].LowerBound);
        Assert.Equal(13.5, forecast.Value.Points[2].UpperBound);
        Assert.Equal(0.95, forecast.Value.Points[1].IntervalConfidence);

        Assert.Equal(JudgeKind.Ml, forecast.Provenance.Kind);
        // A forecast's confidence is its weakest step's.
        Assert.Equal(0.7, forecast.Provenance.Confidence!.Value, precision: 6);
        Assert.Equal("mloop:forecasting", forecast.Provenance.Rationale);

        // Request shape: a JSON *object* {"horizon":3} — not the row-array every other task posts.
        Assert.Contains("predict?name=demand", handler.LastUri);
        Assert.Contains("\"horizon\":3", handler.LastBody);
        Assert.StartsWith("{", handler.LastBody!.TrimStart());
    }

    [Fact]
    public async Task Forecast_NullHorizon_SendsEmptyObjectBody()
    {
        // {} = "use the model's trained horizon"; /predict always requires a JSON body.
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            { "task": "forecasting", "count": 1, "predictions": [ { "score": 5.0 } ] }
            """));

        var forecast = await Client(handler).ForecastAsync(new MLoopForecastRequest());

        Assert.Single(forecast.Value.Points);
        Assert.Equal(5.0, forecast.Value.Points[0].Value);
        Assert.Null(forecast.Value.Points[0].LowerBound);
        Assert.Equal("{}", handler.LastBody!.Trim());
    }

    [Fact]
    public async Task Forecast_MismatchedHorizon_SurfacesServerError()
    {
        // MLoop fails fast with an actionable 400 naming the trained horizon — that must
        // propagate, not be swallowed into an empty forecast.
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest,
            """{ "error": "this forecasting model was trained with a fixed horizon of 5" }"""));

        var ex = await Assert.ThrowsAsync<MLoopClientException>(
            () => Client(handler).ForecastAsync(new MLoopForecastRequest(Horizon: 99)));
        Assert.Contains("fixed horizon of 5", ex.Message);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastUri { get; private set; }
        public string? LastBody { get; private set; }
        public HttpMethod? LastMethod { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastUri = request.RequestUri?.ToString();
            LastMethod = request.Method;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request);
        }
    }
}
