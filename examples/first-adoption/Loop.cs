using System.Net.Http.Headers;
using HoneAI;
using HoneAI.Learning;
using HoneAI.Routing;
using HoneAI.Trust;

namespace FirstAdoption;

/// <summary>The loop itself: decide, close the week, approve, teach. What it says is in <see cref="Report"/>; the rules are HoneAI's.</summary>
public sealed class Loop : IDisposable
{
    public const string Model = "model", Judge = "judge";
    private const string Pool = "judge";
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private readonly Settings _settings;
    private readonly Record _record;
    private readonly ISettlementPolicy<string> _settlement;
    private readonly HttpClient _http;
    private readonly HttpMLoopClient _mloop;
    private readonly IJudge<Item, string> _model;
    private readonly IJudge<Item, string> _judge;

    public Loop(Settings settings, Record record)
    {
        _settings = settings;
        _record = record;
        _settlement = SettlementPolicy.Categorical(settings.MayDecide, settings.MustCatch);
        _http = new HttpClient { BaseAddress = new Uri(settings.Mloop.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
        if (Environment.GetEnvironmentVariable("MLOOP_TOKEN")?.Trim() is { Length: > 0 } token)
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _mloop = new HttpMLoopClient(_http);
        // The row goes to MLoop as the table holds it; MLoop reads each value as the column it was trained on.
        _model = new MLoopJudge<Item>(_mloop, item => new MLoopPredictionRequest(item.Values.ToDictionary(v => v.Key, v => (object?)v.Value), settings.Model), Model);
        _judge = YourJudge.Create(settings);
    }

    /// <summary>The numbers of the promise, and those the example sets for a judge that is asked some hundreds of times a week. All of them are yours.</summary>
    public static ControllerPolicy Rules(Settings settings) => new(
        new LifecyclePolicy
        {
            Targets = new TrustTargets { Agreement = settings.Agreement, MissLimit = settings.MissLimit, DetectableDrop = 0.03, Deadline = Week },
            Margin = 0.01,                  // agreement is shown to be this much over the promise before a release, and under it before the right is lost
            MinimumEffectiveSample = 250,   // a week of a line that shows fewer checked answers releases nothing
            MinimumDwell = Week,
            StableWindows = 2,
            // A release is judged on what is still to come, not on the week that was seen. Without it, automatic release lets a model through that
            // misses twice the limit in 4 of 10 cases within twelve weeks; with it, in 1 of 100.
            ReleaseOnMissRateAhead = true,
            AutoRelease = settings.AutomaticRelease,
        },
        // The policy lives a week and a day: a week that nobody closes ends the model's right, and the judge answers until the next close.
        new IssuePolicy { SoftLife = Week, HardLife = Week + TimeSpan.FromDays(1), ActiveRate = 0.3 },
        new Dictionary<string, double> { [Pool] = 1_000_000 });

    /// <summary>The judge teaches the model only while it finds the defects that are known.</summary>
    public static readonly TeacherPolicy JudgeRule = new() { MinimumRecall = 0.8, Margin = 0.05 };

    /// <summary>
    /// Decides the items that have no answer yet, one by one, and gives each as soon as it is in the record. With <paramref name="asOf"/> they are dated on
    /// that day, a millisecond apart and after what was decided on it before; without it, when they are decided.
    /// </summary>
    public async IAsyncEnumerable<Decision> DecideAsync(IReadOnlyList<Item> items, DateTimeOffset? asOf)
    {
        var last = _record.Decisions().Values.Where(d => asOf is null || d.At.Date == asOf.Value.Date).Select(d => d.At).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        var at = Next();
        var policy = await _record.Policy.LoadAsync();
        var stamp = Stamp();
        var router = new TieredRouter<Item, string>([_model, _judge], _settlement, SliceKey.From<Item>("line", item => item.Line), item => item.Id,
            () => policy.InForce, new TieredRouterOptions { Clock = () => at, SettleUnverified = false });
        foreach (var item in items)
        {
            Decision decision;
            using (await _record.TurnAsync())
            {
                // A close that ran in the meantime is followed from the next decision on.
                if (Stamp() is var now && now != stamp)
                    (stamp, policy) = (now, await _record.Policy.LoadAsync());
                at = Next();
                if (policy.ClosedAt is { } closed && at < closed)
                    throw new LoopException($"The week was closed up to {Dates.Day(closed)} while this ran. What was decided before stands; run the same line again with a later --as-of for the rest.");
                decision = await DecideAsync(router, item, at);
                _record.Add(decision);
                last = at;
            }
            yield return decision;
        }

        DateTimeOffset Next()
        {
            var time = asOf ?? DateTimeOffset.UtcNow;
            return time > last ? time : last.AddMilliseconds(1);
        }
        long Stamp() => File.Exists(_record.PolicyFile) ? new FileInfo(_record.PolicyFile).Length : 0;
    }

    private async Task<Decision> DecideAsync(TieredRouter<Item, string> router, Item item, DateTimeOffset at)
    {
        RoutedDecision<string> made;
        try
        {
            made = await router.DecideAsync(item);
        }
        catch (DecisionNotSettledException none)
        {
            return new Decision
            {
                Id = item.Id, Line = item.Line, At = at, Path = none.Path,
                Refused = string.Join("; ", none.Path.Select(s => $"the {s.TierId} {(s.Answer is null ? "gave no answer" : $"said {s.Answer}")} ({s.Detail})")),
            };
        }

        var provenance = made.Prediction.Provenance;
        var evidence = RecheckRecords.FromShadow(made, _settlement).ToList();
        List<ITracedPrediction<string>> above = provenance.TierId == Judge ? [made.Prediction] : [];
        TierStep? second = null;
        if (provenance is { TierId: Model, Sample.Drawn: true })
        {
            // Settled by the model and drawn: the judge is asked as well, and is not told what the model said.
            var look = await router.RecheckAsync(item, made.DecisionId, Judge);
            evidence.Add(RecheckRecords.From(made, look, _settlement));
            second = new TierStep(look.Tier.Id, look.Tier.Kind, look.Verdict.Answered ? StepOutcome.Settled : StepOutcome.Abstained, look.Verdict.Rationale)
            {
                Version = look.Tier.Version, Answer = look.Verdict.Answered ? look.Verdict.Value : null, Confidence = look.Verdict.Confidence,
            };
            if (look.Verdict.Answered)
                above.Add(new TracedPrediction<string>(look.Verdict.Value!, new PredictionProvenance { Kind = look.Tier.Kind, TierId = look.Tier.Id, TierVersion = look.Tier.Version }));
        }

        // What the judge answered teaches the model that answered it, counted by how likely it was to be asked.
        var logged = made.Steps.First(s => s.Tier.Id == Model).Verdict.Annotations;
        var label = above.Count == 0 || logged is null ? null
            : LabelConfirmation.Decide(made.DecisionId, provenance, above, _model.Tier, [_model.Tier, _judge.Tier], _settlement, _ => null, at, annotations: logged).Label;
        return new Decision
        {
            Id = item.Id, Line = item.Line, At = at, Answer = made.Prediction.Value, Provenance = provenance, Path = provenance.Path!, SecondLook = second,
            Checked = evidence, SentUp = RecheckRecords.SentUpCaught(made, _settlement), Label = label,
        };
    }

    /// <summary>
    /// Closes the time up to <paramref name="asOf"/>, or up to now. Everything it finds is kept in one line, so a close that was stopped has closed nothing.
    /// </summary>
    public async Task<WindowCloseResult> CloseAsync(DateTimeOffset? asOf)
    {
        var state = await _record.Policy.LoadAsync();
        var from = state.ClosedAt ?? _record.Tries().Where(d => asOf is null || d.At < asOf).Select(d => (DateTimeOffset?)d.At).Min()
            ?? throw new LoopException("There is nothing to close: no decision was made yet. Start with `loop decide <table>`.");
        await AskKnownAsync(from, asOf);

        // The judge may take its time over the known items, and decisions go on meanwhile. From here on they wait, for well under a second.
        using var turn = await _record.TurnAsync();
        var now = asOf ?? DateTimeOffset.UtcNow;
        var decisions = _record.Decisions().Values.Where(d => d.At < now).ToList();
        var rechecks = new InMemoryRecheckStore();
        var sentUp = new InMemorySentUpRecheckStore();
        foreach (var decision in decisions)
        {
            foreach (var record in decision.Checked)
                await rechecks.AppendAsync(record);
            foreach (var record in decision.SentUp)
                await sentUp.AppendAsync(record);
        }
        var lines = decisions.Select(d => d.Line).Distinct().Order(StringComparer.Ordinal).Select(line =>
        {
            var week = decisions.Where(d => d.Line == line && d.At >= from).ToList();
            // The model's version is left out: it is read from the answers, as the server may have been given another one.
            return new WindowSlice(Model, line, Pool, new SliceTraffic(week.Count, week.Sum(d => d.SentUp.Count))) 
            {
                TeacherTierId = Judge, SentUpSampled = true, SentUpRate = 1,   // the judge answers all that the model sends up
            };
        }).ToList();
        return await new WindowCloser(rechecks, _record.Known, _record.Policy, sentUp).CloseAsync(new WindowCloseInput
        {
            Version = "policy-" + Dates.Day(now),
            Now = now,
            Window = now - from,   // since the last close, however long ago it was
            Slices = lines,
            Policy = Rules(_settings),
            Teacher = JudgeRule,
        });
    }

    /// <summary>Asks the judge the week's known items. Those an earlier try of this close asked are not asked again.</summary>
    private async Task AskKnownAsync(DateTimeOffset from, DateTimeOffset? asOf)
    {
        if (_settings.Known is not { Length: > 0 } path || _settings.KnownPerWeek == 0)
            return;
        var known = Table.Items(path, _settings).Where(k => k.Result is not null && _settings.MustCatch.Contains(k.Result)).ToList();
        if (known.Count == 0)
            throw new LoopException($"{path} holds no item whose \"{_settings.Result}\" is {string.Join(" or ", _settings.MustCatch)}: the judge is measured on finding those.");
        var asked = new HashSet<string>();
        await foreach (var plant in _record.Known.ReadAsync(Judge, from, DateTimeOffset.MaxValue))
            asked.Add(plant.PlantId);
        var closes = 0;
        await foreach (var kept in _record.Policy.HistoryAsync())
            closes += kept.Decided is null ? 1 : 0;
        // An item the judge has no answer to counts as not found, but not when the judge is away: that says nothing about its eye, and the week stays open.
        var without = new List<PlantRecord>();
        for (var i = 0; i < Math.Min(_settings.KnownPerWeek, known.Count); i++)
        {
            var item = known[(closes * _settings.KnownPerWeek + i) % known.Count];
            var id = $"{item.Id}@{closes + 1}";
            if (asked.Contains(id))
                continue;
            var verdict = await _judge.JudgeAsync(item, new JudgeContext { DecisionId = item.Id, SliceKey = item.Line });
            var answer = new PlantRecord
            {
                PlantId = id,
                TierId = Judge,
                TierVersion = _judge.Tier.Version,
                SliceKey = item.Line,
                JudgedAt = asOf?.AddTicks(-1) ?? DateTimeOffset.UtcNow,
                TruthMustCatch = true,
                Outcome = !verdict.Answered ? PlantOutcome.Failed : verdict.Value == item.Result ? PlantOutcome.Correct : PlantOutcome.Wrong,
                AnsweredMustCatch = verdict.Answered && _settlement.MustCatch(verdict.Value!),
            };
            if (verdict.Answered)
            {
                foreach (var one in without)
                    await _record.Known.AppendAsync(one);
                without.Clear();
                await _record.Known.AppendAsync(answer);
                continue;
            }
            without.Add(answer);
            if (without.Count == 3)
            {
                var until = (await _record.Policy.LoadAsync()).InForce is { } policy ? $" The policy in force ends on {Dates.Day(policy.HardExpiresAt)}; after that the model decides nothing." : "";
                throw new LoopException($"The week was NOT closed: the judge gave no answer to three known items in a row ({verdict.Rationale}). Put that right and run the same line again.{until}");
            }
        }
        foreach (var one in without)
            await _record.Known.AppendAsync(one);
    }

    /// <summary>A person says yes or no to the release that waits on a line.</summary>
    public async Task SayAsync(string line, bool yes, string by, DateTimeOffset at)
    {
        var closer = new WindowCloser(new InMemoryRecheckStore(), _record.Known, _record.Policy);
        var state = await _record.Policy.LoadAsync();
        if (!state.Waiting().Any(o => o.SliceKey == line))
            throw new LoopException(state.Waiting().Select(o => o.SliceKey).ToList() is { Count: > 0 } waiting
                ? $"Nothing waits on line {line}. A release waits on: {string.Join(", ", waiting)}."
                : $"Nothing waits on line {line}: the last close put no release forward{(state.Decided is { } last && last.SliceKey == line ? ", or it was answered already" : "")}. See `loop report`.");
        if (yes) await closer.ApproveAsync(Model, line, by, at);
        else await closer.RejectAsync(Model, line, by, at);
    }

    /// <summary>Sends MLoop the judge's answers it has not had, each with its weight: what `mloop retrain` learns from.</summary>
    public async Task<(int Sent, int NotFound)> TeachAsync()
    {
        var had = _record.TaughtIds();
        var sink = new MLoopFeedbackSink<string>(_mloop);
        int sent = 0, notFound = 0;
        foreach (var decision in _record.Decisions().Values.Where(d => d.Label is not null && !had.Contains(d.Id)))
        {
            try
            {
                await sink.SendAsync(decision.Label!);
                sent++;
            }
            catch (MLoopClientException gone) when (gone.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                notFound++;   // MLoop no longer has the prediction in its log
            }
            catch (Exception failed) when (failed is HttpRequestException or TaskCanceledException or MLoopClientException)
            {
                var why = failed is MLoopClientException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
                        ? "MLoop refused the token. Set MLOOP_TOKEN to one made with `mloop token` in the project that is served"
                    : failed is MLoopClientException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                        ? "MLoop's request limit was reached. Start the server with Serve__RateLimit__PermitsPerMinute=0"
                    : failed is MLoopClientException answered ? $"MLoop answered {(int)answered.StatusCode}"
                    : $"MLoop could not be reached at {_settings.Mloop}. Start it with `mloop serve`";
                throw new LoopException($"{sent} answers were sent, and then: {why}. Run `loop teach` again for the rest.");
            }
            _record.Add(new Taught(decision.Id, DateTimeOffset.UtcNow));
        }
        return (sent, notFound);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Days as they are typed and printed. A day is a day of UTC, and closing a day closes it to its end.</summary>
public static class Dates
{
    /// <summary>The last day before <paramref name="end"/>, or the time itself when it is not midnight.</summary>
    public static string Day(DateTimeOffset end)
        => end.TimeOfDay == TimeSpan.Zero ? end.AddDays(-1).ToString("yyyy-MM-dd") : end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss");

    public static DateTimeOffset Parse(string text, bool toItsEnd)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", invariant, System.Globalization.DateTimeStyles.None, out var day))
            return new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) + (toItsEnd ? TimeSpan.FromDays(1) : TimeSpan.FromHours(12));
        if (DateTimeOffset.TryParse(text, invariant, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var time))
            return time;
        throw new LoopException($"--as-of takes a day such as 2027-01-31, not '{text}'.");
    }
}
