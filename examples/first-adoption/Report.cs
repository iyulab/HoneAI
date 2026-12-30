using HoneAI;
using HoneAI.Trust;

namespace FirstAdoption;

/// <summary>
/// A week of a line: what was decided and by whom, what the judge was asked for it, and what the close found. An item refused in one week and
/// decided in a later one is in both.
/// </summary>
public sealed record LineWeek
{
    public required string Line { get; init; }
    public required int Decisions { get; init; }
    public required int ByModel { get; init; }
    public required int ByJudge { get; init; }
    public required int Refused { get; init; }

    /// <summary>Why the decisions the model did not settle went up.</summary>
    public required WentUp WentUp { get; init; }

    /// <summary>What the judge was asked: for a first answer, for a second look at what the model settled, and about known items.</summary>
    public required int JudgeAnswers { get; init; }
    public required int SecondLooks { get; init; }
    public required int KnownAsked { get; init; }

    /// <summary>How many of all these got no answer. A second look without one is not asked again: what the model settled there stays unchecked.</summary>
    public required int Unanswered { get; init; }

    /// <summary>What the model let through and a second look then said must be caught. The answer given stands in the record; these are yours to act on.</summary>
    public required IReadOnlyList<string> LetThrough { get; init; }

    /// <summary>Decisions less everything the judge was asked; below 0 while the model earns the line.</summary>
    public int Saved => Decisions - JudgeAnswers - SecondLooks - KnownAsked;

    /// <summary>What the close found; null in the week that is still open.</summary>
    public Found? Found { get; init; }
}

/// <param name="NotEarned">The model was in shadow on the line.</param>
/// <param name="OtherVersion">The answer came from another version of the model than the one that earned the line.</param>
/// <param name="MustCatch">The model said something that always goes to the judge.</param>
/// <param name="ModelUnavailable">The model gave no answer: it could not be asked, or the row was not whole.</param>
/// <param name="PolicyExpired">The week before was never closed.</param>
/// <param name="Reasons">Why the model gave no answer, and how often.</param>
public sealed record WentUp(int NotEarned, int OtherVersion, int MustCatch, int ModelUnavailable, int PolicyExpired, IReadOnlyDictionary<string, int> Reasons);

/// <summary>The numbers a close rests on. A second look drawn with probability p counts 1/p; everything else counts 1.</summary>
/// <param name="Version">The version of the model that was judged; only its answers count.</param>
/// <param name="Checked">Answers of the model that it may settle (`mayDecide`) and the judge gave an answer to as well.</param>
/// <param name="Agreement">The weighted share of those that agreed, and its 95% interval.</param>
/// <param name="Caught">Must-catch items the model sent up.</param>
/// <param name="MissesSeen">Must-catch items the model called harmless, as the judge saw them, and <paramref name="MissesEstimated"/> weighted.</param>
/// <param name="MissRate">MissesEstimated / (MissesEstimated + Caught).</param>
/// <param name="MissRateAtMost">The most it may be in the decisions to come (95%): what a release is judged on.</param>
/// <param name="From">The standing before, <paramref name="To"/> after, and <paramref name="Reason"/> why.</param>
/// <param name="Waits">The release waits for a person.</param>
public sealed record Found(string Version, int Checked, double? Agreement, double? AgreementLower, double? AgreementUpper, int Caught, int MissesSeen,
    double MissesEstimated, double? MissRate, double? MissRateAtMost, TrustState From, TrustState To, bool Waits, string Reason);

/// <summary>A closed week, or the one still open (<see cref="Closed"/> is null).</summary>
public sealed record WeekReport(string? Closed, DateTimeOffset From, DateTimeOffset To, string? Policy, JudgeFound Judge, IReadOnlyList<LineWeek> Lines);

/// <param name="Known">Known items the judge was asked.</param>
/// <param name="Found">Those it found.</param>
/// <param name="Qualified">Whether that is enough to teach the model; null in the open week.</param>
public sealed record JudgeFound(int Known, int Found, bool? Qualified);

/// <summary>A change of a line's standing, or a word on one.</summary>
/// <param name="At">When.</param>
/// <param name="What">put-forward · approved · declined · released · lost · new-version · started.</param>
/// <param name="By">Who or what decided it: a name, "automatic", or "the rules".</param>
/// <param name="Version">The version of the model it is about.</param>
/// <param name="InForceFrom">The day of the close that put an approval in force, or "the next close" when none did yet.</param>
public sealed record Change(DateTimeOffset At, string What, string By, string Version, TrustState From, TrustState To, string Reason, Found? Numbers, string? InForceFrom = null);

/// <summary>How a line stands now.</summary>
/// <param name="Decides">Who settles what need not be caught: the model or the judge.</param>
/// <param name="Version">The version of the model the standing is of.</param>
/// <param name="Since">When the model began to decide, or the standing with the judge began.</param>
/// <param name="AnswersNow">The version that gave the last answer.</param>
public sealed record LineNow(string Line, string Decides, TrustState Standing, string Version, string? AnswersNow, DateTimeOffset Since, string By, bool Waits, string Why);

/// <summary>Reads the record back. It writes nothing.</summary>
public sealed class Report
{
    private readonly IReadOnlyList<Decision> _tries;
    private readonly IReadOnlyDictionary<string, Decision> _decisions;
    private readonly List<WindowCloseState> _history = [];
    private readonly List<PlantRecord> _known = [];

    private Report(IReadOnlyList<Decision> tries) => (_tries, _decisions) = (tries, Record.LastOfEach(tries));

    public static async Task<Report> ReadAsync(Record record)
    {
        var report = new Report([.. record.Tries()]);
        await foreach (var kept in record.Policy.HistoryAsync())
            report._history.Add(kept);
        await foreach (var known in record.Known.ReadAsync(Loop.Judge, DateTimeOffset.MinValue, DateTimeOffset.MaxValue))
            report._known.Add(known);
        return report;
    }

    private IEnumerable<WindowCloseState> Closes => _history.Where(h => h.Decided is null);
    public WindowCloseState Now => _history.LastOrDefault() ?? WindowCloseState.Empty;
    public Decision? Decision(string id) => _decisions.GetValueOrDefault(id);

    /// <summary>Every closed week, oldest first, and the open one when something happened in it.</summary>
    public IReadOnlyList<WeekReport> Weeks()
    {
        List<WeekReport> weeks = [];
        if (_decisions.Count == 0)
            return weeks;
        var from = _tries.Min(d => d.At);
        foreach (var close in Closes)
        {
            var to = close.ClosedAt!.Value;
            weeks.Add(Week(from, to, close));
            from = to;
        }
        if (_decisions.Values.Any(d => d.At >= from))
            weeks.Add(Week(from, _decisions.Values.Max(d => d.At), null));
        return weeks;
    }

    private WeekReport Week(DateTimeOffset from, DateTimeOffset to, WindowCloseState? close)
    {
        // As it was in that week: what is decided later does not take a refusal out of a week that is closed.
        var decisions = Record.LastOfEach(_tries.Where(d => d.At >= from && (close is null || d.At < to))).Values.ToList();
        var known = _known.Where(k => k.JudgedAt >= from && (close is null || k.JudgedAt < to)).ToList();
        var lines = decisions.Select(d => d.Line).Concat(close?.LastClose.Select(o => o.SliceKey) ?? []).Distinct().Order(StringComparer.Ordinal);
        return new WeekReport(close is null ? null : Dates.Day(to), from, to, close?.InForce?.Version,
            new JudgeFound(known.Count, known.Count(k => k.AnsweredMustCatch), close?.QualifiedTeachers.GetValueOrDefault(Loop.Judge)),
            lines.Select(line => Line(line, decisions.Where(d => d.Line == line).ToList(), known.Where(k => k.SliceKey == line).ToList(),
                close?.LastClose.FirstOrDefault(o => o.SliceKey == line))).ToList());
    }

    private static LineWeek Line(string line, List<Decision> decisions, List<PlantRecord> known, SliceOutcome? close)
    {
        var up = decisions.Where(d => d.Provenance?.TierId != Loop.Model).Select(d => d.Path[0]).ToList();
        var gone = up.Where(s => s.Outcome == StepOutcome.Abstained).ToList();
        int Shadowed(Func<string, bool> why) => up.Count(s => s.Outcome == StepOutcome.Shadowed && why(s.Detail ?? ""));
        bool Other(string why) => why.StartsWith("answered by version", StringComparison.Ordinal);
        bool Expired(string why) => why.StartsWith("policy snapshot expired", StringComparison.Ordinal);
        return new LineWeek
        {
            Line = line,
            Decisions = decisions.Count,
            ByModel = decisions.Count(d => d.Provenance?.TierId == Loop.Model),
            ByJudge = decisions.Count(d => d.Provenance?.TierId == Loop.Judge),
            Refused = decisions.Count(d => d.Refused is not null),
            WentUp = new WentUp(Shadowed(w => !Other(w) && !Expired(w)), Shadowed(Other), up.Count(s => s.Outcome == StepOutcome.Escalated), gone.Count, Shadowed(Expired),
                gone.GroupBy(s => s.Detail ?? "no reason given").ToDictionary(g => g.Key, g => g.Count())),
            JudgeAnswers = decisions.Count(d => d.Path.Any(s => s.TierId == Loop.Judge)),
            SecondLooks = decisions.Count(d => d.SecondLook is not null),
            KnownAsked = known.Count,
            Unanswered = decisions.Count(d => d.Path.Any(s => s.TierId == Loop.Judge && s.Answer is null)) + decisions.Count(d => d.SecondLook is { Answer: null })
                + known.Count(k => k.Outcome == PlantOutcome.Failed),
            LetThrough = decisions.Where(d => d.Provenance?.TierId == Loop.Model && d.Checked.Any(r => r.UpperMustCatch && r.Outcome != RecheckOutcome.UpperFailed)).Select(d => d.Id).ToList(),
            Found = close is null ? null : FoundBy(close, decisions),
        };
    }

    private static Found? FoundBy(SliceOutcome close, IReadOnlyList<Decision> decisions)
    {
        if (close.Window is not { } cell)
            return null;
        var version = close.Step.Standing.TierVersion;
        var misses = decisions.SelectMany(d => d.Checked).Count(r => r.TierVersion == version && r.UpperMustCatch && r.Outcome != RecheckOutcome.UpperFailed);
        return new Found(version, cell.Rechecks - cell.UpperFailures, cell.Agreement, cell.AgreementLower, cell.AgreementUpper, cell.Caught, misses, cell.MissesEstimated,
            cell.MissRate, cell.MissRateUpperAhead, close.Step.From, close.Step.To, close.Step.AwaitsApproval, close.Step.Reason);
    }

    /// <summary>Every change of a line's standing, oldest first, with what it rests on.</summary>
    public IReadOnlyList<Change> Changes(string line)
    {
        List<Change> changes = [];
        var weeks = Weeks().Where(w => w.Closed is not null).ToDictionary(w => w.To);
        SliceStanding? before = null;
        SliceOutcome? judged = null;
        var approved = -1;   // the approval whose policy no close has issued yet
        foreach (var kept in _history)
        {
            if (kept.Decided is { } word)
            {
                if (word.SliceKey == line && judged is not null)
                {
                    var next = judged.Step.Standing;
                    changes.Add(new Change(word.At ?? kept.ClosedAt!.Value, word.Approved ? "approved" : "declined", word.By ?? "somebody", next.TierVersion, judged.Step.From,
                        word.Approved ? judged.Step.To : judged.Step.From, judged.Step.Reason, Numbers(kept), word.Approved ? "the next close" : null));
                    if (word.Approved)
                        (before, approved) = (next, changes.Count - 1);
                }
                continue;
            }
            if (kept.LastClose.FirstOrDefault(o => o.SliceKey == line) is not { } close)
                continue;
            judged = close;
            if (approved >= 0)
            {
                changes[approved] = changes[approved] with { InForceFrom = Dates.Day(kept.ClosedAt!.Value) };
                approved = -1;
            }
            var (step, now) = (close.Step, close.Committed);
            string? what = before is null ? "started"
                : step.AwaitsApproval ? (kept.Calls.TryGetValue(WindowCloseState.Key(Loop.Model, line), out var call) && call.Declined ? null : "put-forward")
                : now.TierVersion != before.TierVersion && before.TierVersion.Length > 0 ? "new-version"
                : step.To > step.From ? "released"
                : step.To < step.From ? "lost"
                : null;
            if (what is not null)
                changes.Add(new Change(kept.ClosedAt!.Value, what, what == "released" ? "automatic" : "the rules", now.TierVersion, step.From, step.To,
                    what == "started" ? "the model's answers are compared with the judge's, and settle nothing" : step.Reason, Numbers(kept)));
            before = now;
        }
        return changes;

        Found? Numbers(WindowCloseState kept) => weeks.GetValueOrDefault(kept.ClosedAt!.Value)?.Lines.FirstOrDefault(l => l.Line == line)?.Found;
    }

    /// <summary>How every line stands at <paramref name="at"/>, or after the last thing recorded.</summary>
    public IReadOnlyList<LineNow> Lines(DateTimeOffset? at = null)
    {
        // What was recorded last is what answers now, whatever day it was dated on.
        var last = _decisions.Values.Select(d => d.At).Append(Now.ClosedAt ?? DateTimeOffset.MinValue).Max();
        var expired = Now.InForce is { } policy && policy.IsHardExpired(at ?? last);
        return _decisions.Values.Select(d => d.Line).Distinct().Order(StringComparer.Ordinal).Select(line =>
        {
            var answers = _decisions.Values.Where(d => d.Line == line && d.Path[0].Outcome != StepOutcome.Abstained).LastOrDefault()?.Path[0].Version;
            var kept = Now.Standings.GetValueOrDefault(WindowCloseState.Key(Loop.Model, line));
            var entry = Now.InForce?.Entries.FirstOrDefault(e => e.SliceKey == line);
            var waits = Now.Waiting().Any(o => o.SliceKey == line);
            if (kept is null || entry is null)
                return new LineNow(line, Loop.Judge, TrustState.Shadow, answers ?? "", answers, _decisions.Values.Where(d => d.Line == line).Min(d => d.At), "the rules", false,
                    "no week was closed yet");
            var other = answers is not null && entry.TierVersion is not null && answers != entry.TierVersion;
            var decides = entry.State != TrustState.Shadow && !expired && !other ? Loop.Model : Loop.Judge;
            var changes = Changes(line);
            var change = changes.LastOrDefault(c => c.What is "approved" or "released" or "lost" or "new-version" or "started");
            var why = decides == Loop.Model ? "it earned the line"
                : expired ? $"the policy ended on {Dates.Day(Now.InForce!.HardExpiresAt)}: close the week"
                : other ? $"{answers} answers now, and {(entry.State != TrustState.Shadow ? $"{entry.TierVersion} earned the line" : $"the last close judged {entry.TierVersion}")}: the new one has to earn it"
                : waits ? $"a release waits: `loop approve {line}`"
                : kept.State != TrustState.Shadow ? "approved; the model settles from the next close on"
                : changes.LastOrDefault() is { What: "declined" } no ? $"{no.By} declined the release"
                : Now.LastClose.FirstOrDefault(o => o.SliceKey == line)?.Step.Reason ?? "";
            return new LineNow(line, decides, kept.State, kept.TierVersion, answers, decides == Loop.Model ? DecidesSince(line) : kept.Since, change?.By ?? "the rules", waits, why);
        }).ToList();
    }

    /// <summary>When the first of the policies in a row began that let the model decide on the line; the approval came a close earlier.</summary>
    private DateTimeOffset DecidesSince(string line)
    {
        DateTimeOffset? since = null;
        string? version = null;
        foreach (var close in Closes)
        {
            var entry = close.InForce?.Entries.FirstOrDefault(e => e.SliceKey == line);
            if (entry is null || entry.State == TrustState.Shadow)
                since = null;
            else if (since is null || entry.TierVersion != version)
                (since, version) = (close.ClosedAt, entry.TierVersion);
        }
        return since!.Value;
    }
}
