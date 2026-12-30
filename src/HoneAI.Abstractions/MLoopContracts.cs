namespace HoneAI;

/// <summary>Request to run a prediction against a promoted MLoop model.</summary>
/// <param name="Features">Feature name → value map for a single prediction row.</param>
/// <param name="Model">Target model name; <see langword="null"/> uses MLoop's default model.</param>
/// <param name="Experiment">
/// The experiment to answer with (MLoop <c>POST /predict?experiment=</c>) — a candidate in staging, scored on the same
/// input while production keeps serving, which is how a challenger answers as a shadow before it is promoted.
/// <see langword="null"/> is the production model. The answer names the experiment that gave it
/// (<see cref="MLoopPredictionResult.Model"/>); a server that answers with another one is refused, not passed on as the shadow's.
/// </param>
/// <param name="InputContract">
/// How <paramref name="Features"/> were prepared, by the name the model was trained under (<see cref="MLoopTrainRequest.InputContract"/>;
/// MLoop <c>?inputContract=</c>). The server refuses the row (409, an <c>MLoopClientException</c> naming both) when the answering experiment
/// was trained under another one, and answers with <see cref="MLoopPredictionResult.InputContractUnchecked"/> when only one side names
/// one. <see langword="null"/> names none.
/// </param>
public sealed record MLoopPredictionRequest(
    IReadOnlyDictionary<string, object?> Features,
    string? Model = null,
    string? Experiment = null,
    string? InputContract = null);

/// <summary>
/// Request to classify images against an MLoop image-classification model, sending the images themselves — their
/// encoded bytes (JPEG, PNG, …) — so the caller and the MLoop server need not share a disk (MLoop 0.45+ <c>POST /predict</c>).
/// </summary>
/// <param name="Images">The images, at most 64 in one request; answered in the order given.</param>
/// <param name="Model">Target model name; <see langword="null"/> uses MLoop's default model.</param>
/// <param name="Experiment">The experiment to answer with, as in <see cref="MLoopPredictionRequest.Experiment"/>; <see langword="null"/> is production.</param>
/// <param name="ScoreThreshold">
/// An object-detection model only (MLoop 0.49+ <c>?scoreThreshold=</c>): report the boxes scoring at least this, above 0 and at
/// most 1. <see langword="null"/> is the server's operating point (0.5). A detector trained by 0.49 keeps every box down to 0.05,
/// so a lower value shows the boxes a not-yet-confident detector finds - a judge that ranks or filters boxes itself needs them.
/// Another task ignores it; a server before 0.49 answers at 0.5 whatever is asked.
/// </param>
/// <param name="InputContract">How the images were prepared, as in <see cref="MLoopPredictionRequest.InputContract"/>.</param>
public sealed record MLoopImagePredictionRequest(
    IReadOnlyList<ReadOnlyMemory<byte>> Images,
    string? Model = null,
    string? Experiment = null,
    double? ScoreThreshold = null,
    string? InputContract = null);

/// <summary>Request to turn images into vectors with an encoder installed on the MLoop server (MLoop 0.44+ <c>POST /embed</c>).</summary>
/// <param name="Images">The images' encoded bytes, at most 64 in one request (8 with <paramref name="Patches"/>); answered in the order given.</param>
/// <param name="Encoder">The installed encoder's id; <see langword="null"/> when the server has exactly one.</param>
/// <param name="Patches">
/// Also each image's patch vectors (MLoop 0.46+ <c>?patches=true</c>): one per region of the image, for a local
/// difference one vector per image averages away, and where it is.
/// </param>
public sealed record MLoopEmbeddingRequest(
    IReadOnlyList<ReadOnlyMemory<byte>> Images,
    string? Encoder = null,
    bool Patches = false);

/// <summary>
/// Request to turn texts into vectors with a text encoder installed on the MLoop server (MLoop 0.46+ <c>POST /embed</c>
/// with <c>{"texts": […]}</c>) — sentence vectors of Korean and some fifty other languages with
/// <c>multilingual-minilm</c>, whose cosine says how close two texts are in meaning.
/// </summary>
/// <param name="Texts">The texts, at most 256 in one request; answered in the order given.</param>
/// <param name="Encoder">The installed text encoder's id; <see langword="null"/> when the server has exactly one.</param>
public sealed record MLoopTextEmbeddingRequest(IReadOnlyList<string> Texts, string? Encoder = null);

/// <summary>
/// Which encoder made a set of vectors — what a caller keeps beside them and compares before mixing vectors from two
/// calls: vectors that differ in <see cref="Id"/>, <see cref="Sha256"/> or <see cref="Preprocessor"/> are not in one space.
/// </summary>
/// <param name="Id">The encoder's id.</param>
/// <param name="Version">Its definition's version.</param>
/// <param name="Sha256">Its weights' SHA-256; with <paramref name="Id"/> and <paramref name="Preprocessor"/>, the identity of the vector space.</param>
/// <param name="Dimension">The length of each vector.</param>
/// <param name="Normalized">Whether the vectors are L2-normalized — cosine similarity is then their dot product.</param>
/// <param name="Preprocessor">
/// The revision of how MLoop turned the images into the encoder's input (<c>pillow/2</c>): the same weights give other
/// vectors when it changes. <see langword="null"/> from a server before MLoop 0.46, which does not report it. For a text
/// encoder, how text became token ids (<c>xlm-roberta/1</c>).
/// </param>
/// <param name="Kind">What the encoder reads — <c>image</c> or <c>text</c>; <see langword="null"/> from a server before MLoop 0.46.</param>
/// <param name="TokenizerSha256">
/// A text encoder's tokenizer model's SHA-256 — other pieces are other vectors, so it belongs to the space's identity as
/// <see cref="Sha256"/> does. <see langword="null"/> for an image encoder.
/// </param>
public sealed record MLoopEncoder(
    string Id, string Version, string? Sha256, int Dimension, bool Normalized, string? Preprocessor = null,
    string? Kind = null, string? TokenizerSha256 = null);

/// <summary>How an encoder's patches tile the square crop it read: <see cref="Rows"/> × <see cref="Columns"/> patches of <see cref="PatchSize"/> pixels, row by row.</summary>
public sealed record MLoopPatchGrid(int Rows, int Columns, int PatchSize, int CropSize);

/// <summary>A rectangle of an image in its own pixels: left, top, right, bottom.</summary>
public sealed record MLoopImageRegion(double X0, double Y0, double X1, double Y1);

/// <summary>
/// One image's patch vectors, row by row over the grid: patch (r, c) covers the r-th of <see cref="MLoopPatchGrid.Rows"/>
/// equal bands of <see cref="Crop"/>'s height and the c-th of <see cref="MLoopPatchGrid.Columns"/> of its width.
/// </summary>
/// <param name="Crop">The part of the image the encoder read, in the image's own pixels.</param>
/// <param name="Vectors">One vector per patch, normalized as the encoder's vectors are.</param>
public sealed record MLoopImagePatches(MLoopImageRegion Crop, IReadOnlyList<float[]> Vectors);

/// <summary>
/// Vectors with the encoder that made them, one per image (or text) in the order sent — and, when patches were asked
/// for, the grid and each image's patch vectors (same order). Of texts, <see cref="Truncated"/>: how many were longer
/// than the encoder reads, their vectors being of their beginning.
/// </summary>
public sealed record MLoopEmbedding(
    MLoopEncoder Encoder,
    IReadOnlyList<float[]> Vectors,
    MLoopPatchGrid? Grid = null,
    IReadOnlyList<MLoopImagePatches>? Patches = null,
    int? Truncated = null);

/// <summary>
/// The model that answered (MLoop's <c>experimentId</c> and <c>modelSha256</c>). The experiment id names it inside one
/// MLoop project only — <c>exp-001</c> is in every project — so a record kept across projects or servers keys answers
/// by <see cref="Sha256"/>, as an embedding is keyed by its <see cref="MLoopEncoder.Sha256"/>.
/// </summary>
/// <param name="ExperimentId">The answering experiment in the server's project; <see langword="null"/> when not reported.</param>
/// <param name="Sha256">The model file's SHA-256; <see langword="null"/> from a server that does not report it.</param>
public sealed record MLoopModel(string? ExperimentId, string? Sha256)
{
    /// <summary>
    /// The version a judge gives its answers under (<see cref="JudgeVerdict{TValue}.Version"/>): the experiment and the start of the file's
    /// hash, <c>exp-002@1f0c9a7be2d4</c>, or the one of them the server reported. Null when it reported neither.
    /// </summary>
    public string? Version => (ExperimentId, Sha256) switch
    {
        ({ } id, { Length: > 12 } sha) => $"{id}@{sha[..12]}",
        ({ } id, { Length: > 0 } sha) => $"{id}@{sha}",
        ({ } id, _) => id,
        (null, { Length: > 12 } sha) => sha[..12],
        (null, var sha) => sha,
    };
}

/// <summary>Outcome of an MLoop prediction — predicted output columns keyed by name.</summary>
/// <param name="Outputs">Predicted column name → value (label, score, probability, …).</param>
/// <param name="PredictionId">
/// The id MLoop logged the prediction under — what <see cref="IMLoopClient.RecordFeedbackAsync"/> takes to
/// record its actual value. <see langword="null"/> when the server did not log it.
/// </param>
/// <param name="Model">The model that answered; <see langword="null"/> when the server reported neither part.</param>
/// <param name="InputContractUnchecked">
/// The answer was given without checking the input contract, because only one of the request and the answering experiment named
/// one — a model trained before contracts were named, or a request that named none. <see langword="null"/> when both named the
/// same one or neither did.
/// </param>
/// <param name="Warnings">
/// What MLoop says about the request beside the answer: a column of the model the row did not hold, a value that is no number where one was
/// expected or that training never saw, a prediction that was not logged. The answer reads as sure as one without. Null when it said nothing.
/// </param>
public sealed record MLoopPredictionResult(
    IReadOnlyDictionary<string, object?> Outputs, string? PredictionId = null, MLoopModel? Model = null,
    MLoopUncheckedInputContract? InputContractUnchecked = null, IReadOnlyList<string>? Warnings = null);

/// <summary>An input contract MLoop could not check (its <c>inputContractUnchecked</c>): which side named one.</summary>
/// <param name="Requested">The contract the request named; <see langword="null"/> when it named none.</param>
/// <param name="Trained">The contract the answering experiment was trained under; <see langword="null"/> when it was trained without one.</param>
public sealed record MLoopUncheckedInputContract(string? Requested, string? Trained);

/// <summary>The actual value of a logged prediction (MLoop <c>POST /feedback</c>).</summary>
/// <param name="PredictionId">The id MLoop logged the prediction under (<see cref="MLoopPredictionResult.PredictionId"/>).</param>
/// <param name="ActualValue">The actual value.</param>
/// <param name="Source">Where it came from — free text.</param>
/// <param name="Weight">
/// How much the row counts in training and evaluation built from feedback (for a row reviewed with
/// probability π, 1/π); <see langword="null"/> counts 1.
/// </param>
public sealed record MLoopFeedback(string PredictionId, object ActualValue, string? Source = null, double? Weight = null);

/// <summary>
/// Request for a forecasting-model prediction. Forecasting is horizon-based, not row-based
/// (a stateful SSA model forecasts a fixed number of steps past its training series), so it has
/// its own request shape (MLoop 0.20+ <c>POST /predict</c> forecasting contract).
/// </summary>
/// <param name="Horizon">Steps to forecast; <see langword="null"/> uses the model's trained horizon.
/// A value that differs from the trained horizon fails fast server-side.</param>
/// <param name="Model">Target model name; <see langword="null"/> uses MLoop's default model.</param>
public sealed record MLoopForecastRequest(
    int? Horizon = null,
    string? Model = null);

/// <summary>One forecast step with its native SSA confidence band (when the model provides one).</summary>
/// <param name="Value">Forecast point estimate.</param>
/// <param name="LowerBound">Band lower bound; <see langword="null"/> when the model has no band.</param>
/// <param name="UpperBound">Band upper bound; <see langword="null"/> when the model has no band.</param>
/// <param name="IntervalConfidence">Coverage level of the band (e.g. 0.95).</param>
public sealed record MLoopForecastPoint(
    double Value,
    double? LowerBound = null,
    double? UpperBound = null,
    double? IntervalConfidence = null);

/// <summary>Ordered forecast — index 0 is the first step after the training series.</summary>
/// <param name="Points">The forecast steps.</param>
/// <param name="Model">The model that answered; <see langword="null"/> when the server reported neither part.</param>
public sealed record MLoopForecastResult(IReadOnlyList<MLoopForecastPoint> Points, MLoopModel? Model = null);

/// <summary>Request to start an MLoop training run.</summary>
/// <param name="DataPath">Path to the training dataset.</param>
/// <param name="Label">Label column; <see langword="null"/> for unsupervised tasks.</param>
/// <param name="Task">ML task type (e.g. "regression", "binary"); <see langword="null"/> to let MLoop infer.</param>
/// <param name="Model">Target model name; <see langword="null"/> uses the default model.</param>
/// <param name="AdditionalDataPaths">
/// Files merged after <paramref name="DataPath"/> — a retraining set from <see cref="IMLoopClient.CreateSampleAsync"/>.
/// A file without the model's weight column counts its rows 1.
/// </param>
/// <param name="Weight">The column that weights the rows; <see langword="null"/> leaves it to the project's definition.</param>
/// <param name="Promote">
/// <see langword="false"/> keeps the trained experiment in staging (MLoop <c>"promote": false</c>) for the caller to promote
/// with <see cref="IMLoopClient.PromoteAsync"/> once it has decided; <see langword="true"/> lets MLoop promote it when it beats
/// production and passes the gates.
/// </param>
/// <param name="Balance">Class balancing of the training part (MLoop <c>balance</c>: <c>auto</c>, <c>none</c> or a target ratio); <see langword="null"/> leaves it to MLoop.</param>
/// <param name="TimeLimitSeconds">The training budget; <see langword="null"/> leaves it to the project's configuration.</param>
/// <param name="Metric">The metric to optimize (MLoop's names, e.g. <c>auc</c>); <see langword="null"/> leaves it to the project, then the task.</param>
/// <param name="TestSplit">The held-out share; <see langword="null"/> leaves it to the project.</param>
/// <param name="MaxRows">Rows to sample the data down to; <see langword="null"/> trains on all.</param>
/// <param name="Portable">
/// <see langword="true"/> trains a model that exports to ONNX (MLoop 0.52+ <c>"portable": true</c>, the request-level counterpart of
/// <c>mloop train --portable</c>) — what a free-text column needs to export; a task that has no ONNX form is refused with 400.
/// <see langword="null"/> leaves it to the project's definition for the model, and the request is then exactly what it was without
/// this member. <see cref="MLoopJob.Portable"/> says whether the server honoured it.
/// </param>
/// <param name="InputContract">
/// Your name for how the training rows were prepared — the version of your own preprocessing (MLoop <c>"inputContract"</c>, as
/// <c>mloop train --input-contract</c>). Kept with the experiment and returned by <see cref="IMLoopClient.GetInfoAsync"/>; a prediction
/// naming another one is refused (<see cref="MLoopPredictionRequest.InputContract"/>). MLoop compares it and reads nothing in it.
/// <see langword="null"/> names none, and the request is then exactly what it was without this member.
/// </param>
public sealed record MLoopTrainRequest(
    string DataPath,
    string? Label = null,
    string? Task = null,
    string? Model = null,
    IReadOnlyList<string>? AdditionalDataPaths = null,
    string? Weight = null,
    bool Promote = true,
    string? Balance = null,
    int? TimeLimitSeconds = null,
    string? Metric = null,
    double? TestSplit = null,
    int? MaxRows = null,
    bool? Portable = null,
    string? InputContract = null);

/// <summary>A retraining set to build from a model's logged predictions and their feedback (MLoop <c>POST /samples</c>).</summary>
/// <param name="Model">Target model name; <see langword="null"/> uses the default model.</param>
/// <param name="Rows">How many logged predictions to take; <see langword="null"/> for MLoop's default.</param>
/// <param name="Strategy">MLoop's sampling strategy; <see langword="null"/> for its default. <c>feedback-priority</c> takes the rows with feedback first.</param>
public sealed record MLoopSampleRequest(string? Model = null, int? Rows = null, string? Strategy = null);

/// <summary>A retraining set MLoop wrote.</summary>
/// <param name="Path">The file, relative to the MLoop project — what <see cref="MLoopTrainRequest.AdditionalDataPaths"/> takes.</param>
/// <param name="Rows">Rows written.</param>
/// <param name="LabeledRows">Of those, rows with feedback; the rest have an empty label and training drops them.</param>
/// <param name="LabelColumn">The column the feedback was written under.</param>
/// <param name="WeightColumn">The column the rows are weighted under; <see langword="null"/> when none was written.</param>
public sealed record MLoopSample(string Path, int Rows, int LabeledRows, string? LabelColumn = null, string? WeightColumn = null);

/// <summary>A training file to put on the MLoop server (MLoop 0.52+ <c>POST /datasets</c>).</summary>
/// <param name="FileName">
/// The file's name with its extension: it decides how the server reads the bytes — a table (<c>.csv</c>, <c>.tsv</c>, a workbook, …) or a
/// <c>.zip</c> of a directory dataset (images).
/// </param>
/// <param name="Content">The bytes. Read to the end; the caller disposes it.</param>
/// <param name="Task">
/// The task the data is for; <see langword="null"/> leaves its shape unchecked. With one, the server refuses a table that is not one
/// for a table task or a directory not in the task's layout now, with the reason <c>POST /train</c> would give.
/// </param>
public sealed record MLoopDatasetUpload(string FileName, Stream Content, string? Task = null);

/// <summary>A dataset MLoop stored (<see cref="IMLoopClient.UploadDatasetAsync"/>).</summary>
/// <param name="Id">The upload's identifier — what <see cref="IMLoopClient.DeleteDatasetAsync"/> takes.</param>
/// <param name="Kind"><c>table</c> (one file) or <c>directory</c> (a zip's content).</param>
/// <param name="DataPath">Its path in the MLoop project — what <see cref="MLoopTrainRequest.DataPath"/> takes.</param>
/// <param name="Files">Files stored.</param>
/// <param name="Bytes">Bytes stored.</param>
/// <param name="CreatedAt">When the server stored it.</param>
public sealed record MLoopDataset(string Id, string Kind, string DataPath, int Files, long Bytes, DateTimeOffset CreatedAt);

/// <summary>Handle to an MLoop training job, including its result once completed.</summary>
/// <param name="Id">Job identifier (poll with <see cref="IMLoopClient.GetJobAsync"/>).</param>
/// <param name="Status">Coarse status, in lower case: "queued", "running", "completed", "failed", "cancelled" — or "unknown" when the server did not say.</param>
/// <param name="ExperimentId">The produced experiment id, once the job has completed.</param>
/// <param name="Metrics">Evaluation metrics by name, once the job has completed.</param>
/// <param name="Promoted">
/// Whether MLoop put the experiment in production; <see langword="null"/> until the job completes, or from a server that
/// does not report it. A caller that trained with <see cref="MLoopTrainRequest.Promote"/> <see langword="false"/> reads it
/// to confirm the model stayed in staging — a server older than MLoop 0.42 ignores the request and promotes.
/// </param>
/// <param name="KeptInStagingReason">Why the experiment stayed in staging, when it did.</param>
/// <param name="StatusMessage">What MLoop says about the job's status — why it failed, when it did.</param>
/// <param name="Warnings">
/// MLoop's diagnostics about the trained model — a held-out score so near-perfect it may come from a leaked column, an
/// accuracy that hides a class. Empty when there are none; <see langword="null"/> from a server that does not report them.
/// </param>
/// <param name="Portable">
/// What the server read of <see cref="MLoopTrainRequest.Portable"/>: the job echoes the request's <c>portable</c> (<see langword="false"/>
/// when the request did not ask — the project's definition for the model may still make the experiment portable); <see langword="null"/>
/// from a server that does not report it. A caller that asked for a portable model reads <see langword="true"/> as «the server took the
/// field» and <see langword="null"/> as «a server older than MLoop 0.52, which ignores an unknown field».
/// </param>
/// <param name="CancelRequestedAt">
/// When a cancellation was asked for (<see cref="IMLoopClient.CancelJobAsync"/>); a running job reads it until it stops and reads
/// <c>Cancelled</c>. <see langword="null"/> when none was, or from a server before MLoop 0.55.
/// </param>
public sealed record MLoopJob(
    string Id,
    string Status,
    string? ExperimentId = null,
    IReadOnlyDictionary<string, double>? Metrics = null,
    bool? Promoted = null,
    string? KeptInStagingReason = null,
    string? StatusMessage = null,
    IReadOnlyList<string>? Warnings = null,
    bool? Portable = null,
    DateTimeOffset? CancelRequestedAt = null);

/// <summary>Metadata for a production MLoop model.</summary>
/// <param name="Model">Model name.</param>
/// <param name="Task">ML task type, when known.</param>
/// <param name="Metrics">Evaluation metrics by name (e.g. "auc", "f1", "rSquared); empty/null when none.</param>
/// <param name="ExperimentId">The experiment in production; <see langword="null"/> from a server that does not say.</param>
/// <param name="InputContract">
/// The input contract production was trained under (<see cref="MLoopTrainRequest.InputContract"/>) — how rows must be prepared for it;
/// <see langword="null"/> when it was trained without one, or the server does not say.
/// </param>
public sealed record MLoopModelInfo(
    string Model,
    string? Task = null,
    IReadOnlyDictionary<string, double>? Metrics = null,
    string? ExperimentId = null,
    string? InputContract = null);

/// <summary>Request for how far a production model's recent inputs and answers have moved (MLoop <c>GET /drift</c>).</summary>
/// <param name="Model">Target model name; <see langword="null"/> uses MLoop's default model.</param>
/// <param name="Rows">How many of the most recent logged predictions to compare; <see langword="null"/> for MLoop's default.</param>
/// <param name="SliceBy">An input column to report drift per value of — typically the column a slice key is built from.</param>
public sealed record MLoopDriftRequest(string? Model = null, int? Rows = null, string? SliceBy = null);

/// <summary>How far a distribution moved, by MLoop's reading of the population stability index.</summary>
public enum MLoopDriftLevel
{
    /// <summary>PSI under 0.1.</summary>
    None = 0,

    /// <summary>PSI from 0.1 to 0.25.</summary>
    Moderate = 1,

    /// <summary>PSI of 0.25 or more.</summary>
    Significant = 2,
}

/// <summary>One column's — or the answers' — drift.</summary>
/// <param name="Column">The column, or MLoop's name for the answers.</param>
/// <param name="Psi">Its population stability index against the training profile.</param>
/// <param name="Level">How MLoop reads it.</param>
public sealed record MLoopColumnDrift(string Column, double Psi, MLoopDriftLevel Level);

/// <summary>A window's drift: the inputs' columns (most moved first) and the model's answers.</summary>
/// <param name="Rows">Logged predictions compared.</param>
/// <param name="Level">The level of the most moved input column.</param>
/// <param name="Features">Every profiled input column, most moved first.</param>
/// <param name="Prediction">The answers' drift; <see langword="null"/> when the model was trained without an answer profile.</param>
public sealed record MLoopDriftReport(int Rows, MLoopDriftLevel Level, IReadOnlyList<MLoopColumnDrift> Features, MLoopColumnDrift? Prediction)
{
    /// <summary>The inputs or the answers moved at least to <paramref name="level"/>.</summary>
    public bool MovedAtLeast(MLoopDriftLevel level) => Level >= level || Prediction?.Level >= level;
}

/// <summary>
/// The drift of a production model: measured or not (and why), the overall report, and one report per
/// slice value when asked.
/// </summary>
/// <param name="Status">MLoop's status — <c>Measured</c>, <c>NoProduction</c>, <c>NoProfile</c> or <c>TooFewRows</c>.</param>
/// <param name="ExperimentId">The production experiment the window was compared against.</param>
/// <param name="Message">MLoop's one-line reading.</param>
/// <param name="Report">The overall report; <see langword="null"/> unless measured.</param>
/// <param name="Slices">Report per value of the slice column; <see langword="null"/> unless asked.</param>
public sealed record MLoopDrift(
    string Status,
    string? ExperimentId,
    string Message,
    MLoopDriftReport? Report,
    IReadOnlyDictionary<string, MLoopDriftReport>? Slices = null)
{
    /// <summary>The window was compared. Anything else is no evidence either way — not "no drift".</summary>
    public bool Measured => Status == "Measured" && Report is not null;
}

/// <summary>What production was put back to (MLoop <c>POST /rollback</c>).</summary>
/// <param name="ExperimentId">The experiment now in production.</param>
/// <param name="PreviousExperimentId">The one it replaced.</param>
public sealed record MLoopRollback(string ExperimentId, string? PreviousExperimentId);

/// <summary>Request to score an experiment on labeled rows (MLoop <c>POST /evaluate</c>).</summary>
/// <param name="TestDataPath">The labeled file, relative to the MLoop project — for a picture model, a folder of pictures (an uploaded folder dataset; MLoop 0.55 or later).</param>
/// <param name="ExperimentId">The experiment to score; <see langword="null"/> scores the one in production.</param>
/// <param name="Model">Target model name; <see langword="null"/> uses MLoop's default model.</param>
/// <param name="Weight">The file's weight column (a held-out label's 1/(π · q)).</param>
/// <param name="Against">Another experiment, or <c>production</c>, to score on the same rows and pair with it.</param>
/// <param name="NormalClass">
/// For an image-anomaly model: the subfolder of normal pictures, when it is not named <c>normal</c>, <c>good</c> or <c>ok</c>
/// (MLoop 0.55 or later — an older server refuses the field, so it is sent only when set).
/// </param>
public sealed record MLoopEvaluationRequest(
    string TestDataPath, string? ExperimentId = null, string? Model = null, string? Weight = null, string? Against = null,
    string? NormalClass = null);

/// <summary>How a classifier's answers fell against the labels: <see cref="Counts"/>[actual][predicted], weighted.</summary>
/// <param name="Classes">The class names, in the model's order.</param>
/// <param name="Counts">Weighted rows per (actual, predicted) pair.</param>
public sealed record MLoopConfusion(IReadOnlyList<string> Classes, IReadOnlyList<IReadOnlyList<double>> Counts)
{
    /// <summary>
    /// Of the rows labeled with one of <paramref name="classes"/>, the weighted share answered with one of them — the
    /// recall of a set of classes; <see langword="null"/> when no row has such a label. Names match ignoring case.
    /// </summary>
    public double? Recall(IEnumerable<string> classes)
    {
        ArgumentNullException.ThrowIfNull(classes);
        var wanted = new HashSet<string>(classes, StringComparer.OrdinalIgnoreCase);
        var indices = Enumerable.Range(0, Classes.Count).Where(i => wanted.Contains(Classes[i])).ToList();
        double rows = 0, caught = 0;
        foreach (var a in indices)
        {
            rows += Counts[a].Sum();
            caught += indices.Sum(p => Counts[a][p]);
        }
        return rows > 0 ? caught / rows : null;
    }
}

/// <summary>A candidate and a baseline scored on the same rows, paired per row.</summary>
/// <param name="Measure">The per-row loss — <c>error_rate</c> or <c>squared_error</c>.</param>
/// <param name="Rows">Rows both answered.</param>
/// <param name="Candidate">The candidate's weighted mean loss.</param>
/// <param name="Baseline">The baseline's.</param>
/// <param name="Difference">Candidate − baseline; negative favors the candidate.</param>
/// <param name="Low">Lower end of the 95% paired interval for <paramref name="Difference"/>.</param>
/// <param name="High">Upper end.</param>
/// <param name="Verdict">MLoop's reading — <c>CandidateBetter</c>, <c>BaselineBetter</c> or <c>Indistinguishable</c>.</param>
public sealed record MLoopPairedComparison(
    string Measure, int Rows, double Candidate, double Baseline, double Difference, double Low, double High, string Verdict);

/// <summary>An experiment scored on labeled rows (MLoop <c>POST /evaluate</c>).</summary>
/// <param name="ExperimentId">The experiment scored.</param>
/// <param name="Metrics">Its metrics.</param>
/// <param name="Confusion">How a classifier's answers fell; <see langword="null"/> for other tasks.</param>
/// <param name="Against">The experiment it was compared with, when asked.</param>
/// <param name="Paired">The per-row comparison; <see langword="null"/> when not asked, or when the task cannot be paired.</param>
/// <param name="NotPaired">Why a comparison that was asked for could not be paired.</param>
/// <param name="Warnings">MLoop's warnings about the rows (overlap with the training data, a weight it ignored).</param>
/// <param name="NormalClasses">For an image-anomaly model: the subfolders scored as normal.</param>
/// <param name="AnomalyClasses">For an image-anomaly model: the subfolders scored as anomalous.</param>
/// <param name="WeightColumn">The column the rows were counted by — the one asked for, else the one the experiment was trained
/// with when the file has it; <see langword="null"/> when every row counted once (MLoop's <c>weightColumn</c>).</param>
public sealed record MLoopEvaluation(
    string ExperimentId,
    IReadOnlyDictionary<string, double> Metrics,
    MLoopConfusion? Confusion = null,
    string? Against = null,
    MLoopPairedComparison? Paired = null,
    string? NotPaired = null,
    IReadOnlyList<string>? Warnings = null,
    IReadOnlyList<string>? NormalClasses = null,
    IReadOnlyList<string>? AnomalyClasses = null,
    string? WeightColumn = null);
