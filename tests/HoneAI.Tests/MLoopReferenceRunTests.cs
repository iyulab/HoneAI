using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using HoneAI.Routing;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// The whole loop against a real MLoop server: a model trained by the <c>mloop</c> CLI and served by <c>mloop serve</c> is the lowest
/// tier, wrapped in a judge over <see cref="HttpMLoopClient"/>. Its answers are routed, checked in shadow against the teacher, recorded,
/// and counted at each window's close; a person approves the release it earns, and the next close's snapshot lets it settle decisions
/// itself. Every close and approval reopens the JSONL files, as a host that runs once per window does. Runs where <c>HONEAI_MLOOP</c>
/// names an <c>mloop</c> executable (CI installs the version the client is checked against); skipped elsewhere.
/// </summary>
public sealed class MLoopReferenceRunTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private const int DecisionsPerWeek = 400;

    private static readonly Tier Model = new() { Id = "model", Kind = JudgeKind.Ml, Version = "exp-001", CostRank = 1 };
    private static readonly Tier Teacher = new() { Id = "teacher", Kind = JudgeKind.Llm, Version = "t1", CostRank = 2 };
    private static readonly ISettlementPolicy<string> Settlement = SettlementPolicy.Categorical(["normal"], ["defect"]);

    private static readonly ControllerPolicy Policy = new(
        new LifecyclePolicy
        {
            // A week here has some 80 defects, and that many caught with none missed bounds the miss rate at about 2.4 %: a 2 % promise
            // would need a bigger week. The numbers are the consumer's to set.
            Targets = new TrustTargets { Agreement = 0.95, DetectableDrop = 0.03, MissLimit = 0.05, Deadline = TimeSpan.FromDays(7) },
            Margin = 0.01,
            MinimumEffectiveSample = 300,
            MinimumDwell = TimeSpan.FromDays(7),
            StableWindows = 2,
        },
        // Closed once a week, so a snapshot lives past the next close: a site whose snapshot outlived its hard life fails closed and
        // every lower tier goes up — the lives are set against the cadence the host closes at.
        new IssuePolicy { SoftLife = TimeSpan.FromDays(7), HardLife = TimeSpan.FromDays(8), ActiveRate = 0.3 },
        new Dictionary<string, double> { ["plant"] = 20_000 });

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "honeai-mloop-run-" + Guid.NewGuid().ToString("N"));
    private Process? _serve;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        try { _serve?.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        _serve?.Dispose();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    // A part, measured on two sensors: a defect when the first reads high. Deterministic, so the model can learn it and the teacher is the truth.
    private sealed record Part(int N)
    {
        public string Id => $"part-{N}";
        public double X1 => (N * 37 % 1000) / 1000.0;
        public double X2 => (N * 91 % 1000) / 1000.0;
        public string Truth => X1 > 0.8 ? "defect" : "normal";
    }

    [Fact]
    public async Task AModelServedByMLoop_EarnsItsSliceInShadow_IsApprovedByAPerson_AndThenSettlesDecisionsItself()
    {
        var mloop = Environment.GetEnvironmentVariable("HONEAI_MLOOP");
        if (string.IsNullOrWhiteSpace(mloop))
        {
            // The job that installs mloop says so: there, a missing executable is a broken job, not a test to skip.
            if (Environment.GetEnvironmentVariable("HONEAI_MLOOP_REQUIRED") == "1")
                Assert.Fail("HONEAI_MLOOP_REQUIRED is set but HONEAI_MLOOP names no mloop executable.");
            Assert.Skip("Set HONEAI_MLOOP to an mloop executable to run the loop against a real MLoop server.");
        }

        // A project with one trained model, served.
        Directory.CreateDirectory(_dir);
        await Run(mloop, _dir, "init", "plant", "--task", "binary-classification");
        var project = Path.Combine(_dir, "plant");
        var rows = new StringBuilder("x1,x2,status\n");
        foreach (var part in Enumerable.Range(10_000, 800).Select(n => new Part(n)))
            rows.Append(CultureInfo.InvariantCulture, $"{part.X1:F3},{part.X2:F3},{part.Truth}\n");
        await File.WriteAllTextAsync(Path.Combine(project, "datasets", "train.csv"), rows.ToString());
        await Run(mloop, project, "train", "datasets/train.csv", "--label", "status", "--time", "15", "--input-contract", "parts/1");
        var token = (await Run(mloop, project, "token", "-r", "admin", "-q")).Trim().Split('\n')[^1].Trim();
        var port = FreePort();
        var serve = new ProcessStartInfo(mloop) { WorkingDirectory = project, ArgumentList = { "serve", "--port", port.ToString(CultureInfo.InvariantCulture) }, RedirectStandardOutput = true, RedirectStandardError = true };
        serve.Environment["Serve__RateLimit__PermitsPerMinute"] = Environment.GetEnvironmentVariable("HONEAI_MLOOP_PERMITS") ?? "0";
        _serve = Process.Start(serve)!;
        _serve.OutputDataReceived += (_, _) => { };
        _serve.ErrorDataReceived += (_, _) => { };
        _serve.BeginOutputReadLine();
        _serve.BeginErrorReadLine();
        var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await WaitForHealth(http);
        var client = new HttpMLoopClient(http);

        // Rows prepared another way are refused; rows that do not say how are answered, and the answer says it was not checked.
        var asked = new Dictionary<string, object?> { ["x1"] = 1.0, ["x2"] = 1.0 };
        Assert.Null((await client.PredictAsync(new MLoopPredictionRequest(asked, InputContract: "parts/1"))).Value.InputContractUnchecked);
        var refused = await Assert.ThrowsAsync<MLoopClientException>(() => client.PredictAsync(new MLoopPredictionRequest(asked, InputContract: "parts/2")));
        Assert.Contains("parts/2", refused.Message, StringComparison.Ordinal);
        Assert.Equal("parts/1", (await client.PredictAsync(new MLoopPredictionRequest(asked))).Value.InputContractUnchecked?.Trained);

        // The tiers: the served model, and a teacher that knows the truth.
        var model = Judge.From<Part, string>(Model, async (part, _, ct) =>
        {
            var answer = await client.PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["x1"] = part.X1, ["x2"] = part.X2 }, InputContract: "parts/1"), ct);
            return JudgeVerdict<string>.Answer(LabelOf(answer.Value), answer.Provenance.Confidence);
        });
        var teacher = Judge.From<Part, string>(Teacher, (part, _, _) => ValueTask.FromResult(JudgeVerdict<string>.Answer(part.Truth)));

        // The stores a host keeps between runs.
        var rechecksPath = Path.Combine(_dir, "rechecks.jsonl");
        var plantsPath = Path.Combine(_dir, "plants.jsonl");
        var statePath = Path.Combine(_dir, "window-state.jsonl");
        WindowCloser Closer() => new(new JsonlRecheckStore(rechecksPath), new JsonlPlantStore(plantsPath), new JsonlWindowCloseState(statePath));
        PolicySnapshot? snapshot = null;

        // One week of decisions: routed by the snapshot in force, recorded as the router produced them.
        async Task<(int SettledByModel, int Caught)> Route(int week)
        {
            var end = Start + week * Week;
            var rechecks = new JsonlRecheckStore(rechecksPath);
            var plants = new JsonlPlantStore(plantsPath);
            // Mid-week, under the snapshot the last close issued.
            var clock = end.AddDays(-3);
            var router = new TieredRouter<Part, string>([model, teacher], Settlement, SliceKey.From<Part>("line-v1", _ => "line-a"),
                part => part.Id, () => snapshot, new TieredRouterOptions { Clock = () => clock });
            int settledByModel = 0, caught = 0;
            for (var i = 0; i < DecisionsPerWeek; i++)
            {
                clock = end.AddDays(-3).AddMinutes(i);
                var part = new Part(week * 1000 + i);
                var decision = await router.DecideAsync(part);
                foreach (var record in RecheckRecords.FromShadow(decision, Settlement))
                    await rechecks.AppendAsync(record);
                caught += RecheckRecords.CaughtBy(decision, Settlement).Count(t => t == Model.Id);
                if (decision.Prediction.Provenance.TierId == Model.Id)
                {
                    settledByModel++;
                    if (decision.Prediction.Provenance.Sample is { Drawn: true })
                        await rechecks.AppendAsync(RecheckRecords.From(decision, await router.RecheckAsync(part, decision.DecisionId, Teacher.Id), Settlement));
                }
            }
            // The teacher's own measurement: planted parts whose answer is known.
            for (var i = 0; i < 60; i++)
            {
                var plant = new Part(900_000 + week * 100 + i);
                await plants.AppendAsync(new PlantRecord
                {
                    PlantId = $"plant-{week}-{i}",
                    TierId = Teacher.Id,
                    SliceKey = "line-a",
                    JudgedAt = end.AddDays(-2).AddMinutes(i),
                    TruthMustCatch = true,
                    Outcome = PlantOutcome.Correct,
                    AnsweredMustCatch = true,
                });
            }
            return (settledByModel, caught);
        }

        async Task<WindowCloseResult> Close(int week, int caught)
        {
            var slice = new WindowSlice(Model.Id, "line-a", "plant", new SliceTraffic(10_000, 3_000), Model.Version) { TeacherTierId = Teacher.Id, Caught = caught };
            var result = await Closer().CloseAsync(new WindowCloseInput
            {
                Version = $"line-{week}",
                Now = Start + week * Week,
                Window = Week,
                Slices = [slice],
                Policy = Policy,
                Teacher = new TeacherPolicy { MinimumRecall = 0.8, Margin = 0.05 },
            });
            snapshot = result.Step.Snapshot;
            return result;
        }

        // Week 1: no snapshot yet — the model is in shadow, the teacher settles everything, and the model's answers are checked against it.
        var w1 = await Route(1);
        Assert.Equal(0, w1.SettledByModel);
        var c1 = await Close(1, w1.Caught);
        Assert.Equal(TrustState.Shadow, c1.State.Standings[WindowCloseState.Key(Model.Id, "line-a")].State);

        // Week 2: the dwell has passed and the model agreed with the teacher — a release waits for a person, who approves it.
        var w2 = await Route(2);
        Assert.Equal(0, w2.SettledByModel);
        var c2 = await Close(2, w2.Caught);
        var waiting = Assert.Single(c2.Step.AwaitingApproval);
        await Closer().ApproveAsync(waiting);

        // Week 3: the close issues a snapshot with the model active — and from then the model settles what it may.
        var w3 = await Route(3);
        var c3 = await Close(3, w3.Caught);
        Assert.Equal(TrustState.Active, c3.State.Standings[WindowCloseState.Key(Model.Id, "line-a")].State);
        var w4 = await Route(4);
        Assert.True(w4.SettledByModel > DecisionsPerWeek / 2, $"the model settled {w4.SettledByModel} of {DecisionsPerWeek}");
    }

    // A binary model's answer names its class; the client returns MLoop's outputs as they came.
    private static string LabelOf(MLoopPredictionResult answer)
        => answer.Outputs.TryGetValue("predictedLabel", out var label) && label is not null
            ? label.ToString()!
            : throw new InvalidOperationException("The answer names no class: " + string.Join(", ", answer.Outputs.Keys));

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitForHealth(HttpClient http)
    {
        for (var i = 0; i < 120; i++)
        {
            try
            {
                if ((await http.GetAsync("health")).IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(500);
        }
        throw new TimeoutException("mloop serve did not answer /health within a minute.");
    }

    private static async Task<string> Run(string mloop, string workingDirectory, params string[] args)
    {
        var info = new ProcessStartInfo(mloop) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        info.Environment["NO_COLOR"] = "1";
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"mloop {string.Join(' ', args)} exited {process.ExitCode}: {await stderr}{await stdout}");
        return await stdout;
    }
}
