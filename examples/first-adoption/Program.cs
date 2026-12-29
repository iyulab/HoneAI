// A model served by `mloop serve` earns the right to decide alone, line by line, below a judge you trust already.
//
//   loop decide <table>      decide the items of a table
//   loop close               close the week: the line for your scheduler
//   loop approve <line>      let the model decide on a line that is ready (or: decline <line>)
//   loop teach               send the judge's answers to MLoop, for `mloop retrain`
//   loop report              the lines and the weeks      · loop show <id>: one decision   · loop line <line>: how its standing came to be
//
// Options: --as-of <day>   the day it happens on, instead of now      --by <name>   who approves
//          --json          the answer as JSON                         --all         every row, not the first twenty
//
// What to replace with your own is in settings.json and Judges.cs. README.md tells the rest.
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FirstAdoption;
using HoneAI;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = new UTF8Encoding(false);
var asJson = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
};
string? asOf = null, by = null;
bool json = false, all = false;
var words = new List<string>();
try
{
    for (var i = 0; i < args.Length; i++)
    {
        string Value() => ++i < args.Length ? args[i] : throw new LoopException($"{args[i - 1]} needs a value.");
        switch (args[i])
        {
            case "--as-of": asOf = Value(); break;
            case "--by": by = Value(); break;
            case "--json": json = true; break;
            case "--all": all = true; break;
            case "--help" or "-h": words.Insert(0, "help"); break;
            case var option when option.StartsWith("--", StringComparison.Ordinal): throw new LoopException($"There is no option {option}. `loop help` lists them.");
            case var word: words.Add(word); break;
        }
    }
    string Argument(string what) => words.Count > 1 ? words[1] : throw new LoopException($"`loop {words[0]}` needs {what}.");
    switch (words.FirstOrDefault() ?? "help")
    {
        case "decide": return await Decide(Argument("a table: `loop decide parts.csv`"));
        case "close": return await Close();
        case "approve": return await Say(Argument("a line: `loop approve a`"), yes: true);
        case "decline": return await Say(Argument("a line: `loop decline a`"), yes: false);
        case "teach": return await Teach();
        case "report": return await ShowReport();
        case "show": return await ShowDecision(Argument("the id of a decision"));
        case "line": return await ShowLine(Argument("a line"));
        case "help": Console.WriteLine(Help); return 0;
        case var other: throw new LoopException($"There is no command '{other}'. `loop help` lists them.");
    }
}
catch (LoopException said)
{
    Console.Error.WriteLine(said.Message);
    return 1;
}
catch (Exception unforeseen) when (unforeseen is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"The record or a table could not be read or written: {unforeseen.Message}");
    Console.Error.WriteLine("What was recorded before stands. Put that right and run the same line again.");
    return 1;
}

// What was cut short is skipped everywhere; whoever reads the record is told once a command.
static Record Opened(Settings settings)
{
    var record = new Record(settings.Record);
    foreach (var (file, line, remedy) in record.CutLines())
        Console.Error.WriteLine($"{file}: line {line} was cut short and is skipped. {remedy}");
    return record;
}

DateTimeOffset Moment(bool toItsEnd) => asOf is null ? DateTimeOffset.UtcNow : Dates.Parse(asOf, toItsEnd);
void Json(object value) => Console.WriteLine(JsonSerializer.Serialize(value, asJson));
static string Percent(double? share) => share is { } s ? s.ToString("P1", CultureInfo.InvariantCulture).Replace(" ", "") : "-";
static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm");

async Task<int> Decide(string path)
{
    var settings = Settings.Load();
    var record = Opened(settings);
    var items = Table.Items(path, settings);
    using var alone = record.Alone("decide") ?? throw new LoopException("Another `loop decide` is running on this record. Nothing was decided; run this line again when it is done.");
    var at = Moment(toItsEnd: false);
    var state = await record.Policy.LoadAsync();
    if (state.ClosedAt is { } closed && at < closed)
        throw new LoopException($"The record is closed up to {Dates.Day(closed)}: a decision cannot be added to a week that is closed. " +
            (asOf is null ? "It was closed for a later day than today; give the day with --as-of." : "Give a later --as-of."));
    var had = record.Decisions();
    var open = items.Where(i => !had.TryGetValue(i.Id, out var before) || before.Refused is not null).ToList();
    using var loop = new Loop(settings, record);
    var made = new List<Decision>();
    await foreach (var decision in loop.DecideAsync(open, asOf is null ? null : at))
    {
        made.Add(decision);
        if (json)
            continue;
        if (all || made.Count <= 20)
            Console.WriteLine(OneLine(decision));
        else if (made.Count == 21)
            Console.WriteLine($"... and {open.Count - 20} more (--all prints them; `loop show <id>` shows one)");
    }
    var gone = made.Where(d => d.Path[0].Outcome == StepOutcome.Abstained).GroupBy(d => d.Path[0].Detail ?? "no reason given").ToDictionary(g => g.Key, g => g.Count());
    var refused = made.Where(d => d.Refused is not null).ToList();
    var letThrough = made.Where(d => ByModel(d) && d.SecondLook?.Answer is { } seen && settings.MustCatch.Contains(seen)).Select(d => d.Id).ToList();
    if (json)
    {
        Json(new { decided = made.Count - refused.Count, byModel = made.Count(ByModel), byJudge = made.Count(d => d.Provenance?.TierId == Loop.Judge), refused = refused.Count, alreadyDecided = items.Count - open.Count, modelUnavailable = gone, letThrough, decisions = made });
        return refused.Count > 0 ? 1 : 0;
    }
    Console.WriteLine();
    Console.WriteLine($"{made.Count - refused.Count} decided: {made.Count(ByModel)} by the model, {made.Count(d => d.Provenance?.TierId == Loop.Judge)} by the judge.{(items.Count > open.Count ? $" {items.Count - open.Count} had an answer already and were left alone." : "")}");
    foreach (var (why, count) in gone)
        Console.WriteLine($"The model gave no answer to {count}, which went to the judge: {Ended(why)}");
    if (letThrough.Count > 0)
        Console.WriteLine($"SECOND LOOK: the judge says {string.Join(" or ", settings.MustCatch)} of {letThrough.Count} the model let through: {string.Join(", ", letThrough)}.");
    foreach (var unseen in made.Where(d => d.SecondLook is { Answer: null }).GroupBy(d => d.SecondLook!.Detail ?? "no reason given"))
        Console.WriteLine($"{unseen.Count()} second looks at what the model settled got no answer from the judge, so nobody checked those: {Ended(unseen.Key)}");
    if (refused.Count == 0)
        return 0;
    Console.Error.WriteLine($"{refused.Count} REFUSED: nobody who may settle them had an answer.");
    foreach (var why in refused.GroupBy(d => d.Path[^1].Detail ?? ""))
        Console.Error.WriteLine($"  {why.Count()}: {Ended(why.Key)}");
    Console.Error.WriteLine("Put that right and run the same line again: only these are asked.");
    return 1;
}

static string Ended(string sentence) => sentence.EndsWith('?') ? sentence : sentence + ".";

static bool ByModel(Decision d) => d.Provenance?.TierId == Loop.Model;

static string OneLine(Decision d)
{
    var model = d.Path[0];
    var said = model.Answer is null ? $"the model gave no answer" : $"the model said {model.Answer}{(model.Confidence is { } sure ? $" ({sure:0.00})" : "")}";
    var why = d.Refused is not null ? d.Path[^1].Detail
        : ByModel(d) ? $"it earned line {d.Line}{(d.SecondLook is { } look ? $"; second look: the judge said {look.Answer ?? "nothing"}" : "")}"
        : model.Outcome switch
        {
            StepOutcome.Escalated => "which always goes to the judge",
            StepOutcome.Shadowed when model.Detail == "in shadow for this slice" => $"in shadow on line {d.Line}",
            _ => model.Detail,
        };
    return $"{d.Id,-12} line {d.Line}  {d.Answer ?? "REFUSED",-8} by {d.Provenance?.TierId ?? "nobody",-6} {said}, {why}";
}

async Task<int> Close()
{
    var settings = Settings.Load();
    var record = Opened(settings);
    var now = Moment(toItsEnd: true);
    using var alone = record.Alone("close");
    if (alone is null)
    {
        if (json) Json(new { closed = false, reason = "another close is running" });
        else Console.WriteLine("Another `loop close` or `loop approve` is running on this record. This one changed nothing; nothing is left to do.");
        return 0;
    }
    if ((await record.Policy.LoadAsync()).ClosedAt is { } closed && closed >= now)
    {
        if (json) Json(new { closed = false, reason = $"already closed up to {Dates.Day(closed)}" });
        else Console.WriteLine($"The record is closed up to {Dates.Day(closed)} already. This close changed nothing.");
        return 0;
    }
    using var loop = new Loop(settings, record);
    await loop.CloseAsync(asOf is null ? null : now);
    var report = await Report.ReadAsync(record);
    var week = report.Weeks().Last(w => w.Closed is not null);
    if (json)
    {
        Json(new { closed = true, week, waiting = report.Now.Waiting().Select(o => o.SliceKey) });
        return 0;
    }
    Print(week);
    foreach (var waiting in report.Now.Waiting())
        Console.WriteLine($"Line {waiting.SliceKey} waits for you: `loop approve {waiting.SliceKey} --by <your name>`. The model decides there from the next close after that.");
    return 0;
}

void Print(WeekReport week)
{
    Console.WriteLine($"Week {week.From.UtcDateTime:yyyy-MM-dd} to {week.Closed ?? $"now ({Time(week.To)}), still open"}{(week.Policy is null ? "" : $"   {week.Policy}")}");
    foreach (var line in week.Lines)
    {
        Console.WriteLine($"  line {line.Line}   {line.Decisions} decisions: {line.ByModel} by the model, {line.ByJudge} by the judge{(line.Refused > 0 ? $", {line.Refused} refused" : "")}");
        var up = line.WentUp;
        var reasons = new (int Count, string Why)[] { (up.NotEarned, "in shadow"), (up.MustCatch, $"must be caught"), (up.OtherVersion, "another version of the model than the one that earned the line"), (up.PolicyExpired, "the policy had expired"), (up.ModelUnavailable, "the model could not be asked") };
        if (reasons.Any(r => r.Count > 0))
            Console.WriteLine($"           went to the judge: {string.Join(", ", reasons.Where(r => r.Count > 0).Select(r => $"{r.Count} {r.Why}"))}");
        foreach (var (why, count) in up.Reasons)
            Console.WriteLine($"             {count}: {why}");
        Console.WriteLine($"           judge asked {line.JudgeAnswers + line.SecondLooks + line.KnownAsked} times ({line.JudgeAnswers} first answers, {line.SecondLooks} second looks, {line.KnownAsked} known items{(line.Unanswered > 0 ? $"; {line.Unanswered} of them got no answer" : "")}): {(line.Saved >= 0 ? $"{line.Saved} saved" : $"{-line.Saved} more than without the model")}");
        if (line.LetThrough.Count > 0)
            Console.WriteLine($"           a second look says these had to be caught, and the model let them through: {string.Join(", ", line.LetThrough)}");
        if (line.Found is not { } found)
            continue;
        Console.WriteLine($"           {found.Version}: {found.Checked} answers checked, {Percent(found.Agreement)} agree; of what must be caught it sent up {found.Caught} and missed {found.MissesSeen} seen ({found.MissesEstimated:0.#} estimated, {Percent(found.MissRate)}; at most {Percent(found.MissRateAtMost)} to come)");
        Console.WriteLine($"           {Standing(found, line)}");
    }
    Console.WriteLine($"  judge    found {week.Judge.Found} of {week.Judge.Known} known items{week.Judge.Qualified switch { true => ": it may teach the model", false => $": NOT enough to teach the model (at least {Percent(Loop.JudgeRule.MinimumRecall)} must be shown), so nothing is released on its word", null => "" }}");
}

static string Standing(Found f, LineWeek week) => f.Waits ? $"READY: {f.Reason}"
    : f.To > f.From ? $"RELEASED automatically: {f.Reason}"
    : f.To < f.From ? $"THE RIGHT IS LOST: {f.Reason}"
    : f.To == TrustState.Shadow ? $"stays with the judge: {f.Reason}"
    : f.Checked == 0 ? $"the model keeps the line, and none of its answers was checked this week: {NothingChecked(week)}"
    : "the model keeps the line: nothing shown against it";

static string NothingChecked(LineWeek week)
    => week.Decisions == 0 ? "nothing was decided here"
    : week.WentUp.ModelUnavailable == week.Decisions ? "it gave none, as it could not be asked"
    : week.SecondLooks > 0 && week.Unanswered > 0 ? "the judge gave no answer to the second looks"
    : "none was drawn for a second look";

async Task<int> Say(string line, bool yes)
{
    var settings = Settings.Load();
    var record = Opened(settings);
    using var alone = record.Alone("close") ?? throw new LoopException("A `loop close` is running on this record. Nothing was changed; run this line again when it is done.");
    using var loop = new Loop(settings, record);
    by ??= Environment.UserName;
    // With the days given by hand, today is not a day of the record: the word is dated at the close it answers.
    var closed = (await record.Policy.LoadAsync()).ClosedAt;
    var at = asOf is not null ? Moment(toItsEnd: false) : closed > DateTimeOffset.UtcNow ? closed.Value : DateTimeOffset.UtcNow;
    await loop.SayAsync(line, yes, by, at);
    if (json) Json(new { line, approved = yes, by, at });
    else Console.WriteLine(yes ? $"Approved by {by}: the model decides on line {line} from the next `loop close` on. Until then the judge does." : $"Declined by {by}: line {line} stays with the judge.");
    return 0;
}

async Task<int> Teach()
{
    var settings = Settings.Load();
    var record = Opened(settings);
    using var alone = record.Alone("teach") ?? throw new LoopException("Another `loop teach` is running on this record. This one sent nothing.");
    using var loop = new Loop(settings, record);
    var (sent, notFound) = await loop.TeachAsync();
    if (json) Json(new { sent, notFound });
    else Console.WriteLine($"{sent} answers of the judge sent to MLoop{(notFound > 0 ? $"; {notFound} were about predictions MLoop has no longer" : "")}. `mloop retrain` learns from them.");
    return 0;
}

async Task<int> ShowReport()
{
    var report = await Report.ReadAsync(Opened(Settings.Load()));
    var weeks = report.Weeks();
    if (weeks.Count == 0)
        throw new LoopException("Nothing is recorded yet. Start with `loop decide <table>`.");
    var lines = report.Lines(asOf is null ? null : Moment(toItsEnd: false));
    var one = words.Count > 1 ? weeks.Where(w => w.Closed == words[1]).ToList() : null;
    if (one is { Count: 0 })
        throw new LoopException($"No week was closed on {words[1]}. Closed: {string.Join(", ", weeks.Where(w => w.Closed is not null).Select(w => w.Closed))}.");
    if (json)
    {
        Json(new { policy = report.Now.InForce?.Version, expires = report.Now.InForce?.HardExpiresAt, lines, weeks = one ?? weeks });
        return 0;
    }
    if (one is not null)
    {
        Print(one[0]);
        return 0;
    }
    foreach (var line in lines)
        Console.WriteLine($"line {line.Line}   the {line.Decides} decides{(line.Decides == Loop.Model ? $" since {Time(line.Since)} ({line.Version}, {(line.By == "automatic" ? "released automatically" : $"approved by {line.By}")})" : "")}: {line.Why}");
    if (report.Now.InForce is { } policy)
        Console.WriteLine($"{policy.Version} is in force until {Time(policy.HardExpiresAt)}; after that the judge decides everything until the next close.");
    Console.WriteLine();
    Console.WriteLine("week closed   line  decisions  by model  judge asked  saved   checked   agree  sent up  missed  standing");
    foreach (var week in weeks)
        foreach (var l in week.Lines)
            Console.WriteLine($"{week.Closed ?? "(open)",-12}  {l.Line,-4}  {l.Decisions,9}  {l.ByModel,8}  {l.JudgeAnswers + l.SecondLooks + l.KnownAsked,11}  {l.Saved,5}  {l.Found?.Checked,8}  {Percent(l.Found?.Agreement),6}  {l.Found?.Caught,7}  {l.Found?.MissesSeen,6}  {(l.Found is not { } f ? "" : f.Waits ? "ready, waits" : f.To < f.From ? "right lost" : f.To > f.From ? "released" : f.To == TrustState.Shadow ? "judge" : "model")}");
    if (weeks.SelectMany(w => w.Lines).Sum(l => l.WentUp.ModelUnavailable) is > 0 and var unavailable)
        Console.WriteLine($"{unavailable} decisions went to the judge because the model could not be asked (`loop report <week>` says why).");
    foreach (var week in weeks.Where(w => w.Judge.Qualified == false))
        Console.WriteLine($"{week.Closed}: the judge found {week.Judge.Found} of {week.Judge.Known} known items, too few to teach the model; nothing could be released.");
    Console.WriteLine("`loop report <week>` shows one week, `loop line <line>` how a line's standing came to be, `loop show <id>` one decision.");
    return 0;
}

async Task<int> ShowDecision(string id)
{
    var report = await Report.ReadAsync(Opened(Settings.Load()));
    if (report.Decision(id) is not { } d)
        throw new LoopException($"No decision {id} is recorded.");
    var p = d.Provenance;
    if (json)
    {
        Json(new { d.Id, d.Line, d.At, d.Answer, d.Refused, settledBy = p?.TierId, version = p?.TierVersion, standing = p?.TierId == Loop.Model ? p.TrustState : null, policy = p?.SnapshotVersion, said = d.Path, drawn = p?.Sample?.Drawn, probability = p?.Sample?.Probability, d.SecondLook });
        return 0;
    }
    Console.WriteLine($"{d.Id}   line {d.Line}   {d.Answer ?? "REFUSED"}   {Time(d.At)}");
    Console.WriteLine($"settled by   {(p is null ? $"nobody: {d.Refused}" : ByModel(d) ? $"the model, {p.TierVersion}: {p.TrustState?.ToString().ToLowerInvariant()} on line {d.Line} under {p.SnapshotVersion}" : $"the judge{(p.SnapshotVersion is null ? "; no policy yet" : $", under {p.SnapshotVersion}")}")}");
    foreach (var s in d.Path)
        Console.WriteLine($"{s.TierId,-12} {(s.TierId == Loop.Model ? s.Version + " " : "")}{(s.Answer is null ? "gave no answer" : $"said {s.Answer}")}{(s.Confidence is { } sure ? $" ({sure:0.000})" : "")}{(s.Detail is null ? "" : $": {s.Detail}")}");
    if (p?.Sample is { } draw)
        Console.WriteLine($"second look  {(draw.Drawn ? "drawn" : "not drawn")}, with probability {draw.Probability:0.##}{(d.SecondLook is { } look ? $": the judge said {look.Answer ?? $"nothing ({look.Detail})"}" : "")}");
    return 0;
}

async Task<int> ShowLine(string line)
{
    var report = await Report.ReadAsync(Opened(Settings.Load()));
    var now = report.Lines().FirstOrDefault(l => l.Line == line) ?? throw new LoopException($"No decision of a line {line} is recorded.");
    var changes = report.Changes(line);
    if (json)
    {
        Json(new { now, changes });
        return 0;
    }
    Console.WriteLine($"line {line}   the {now.Decides} decides: {now.Why}");
    foreach (var c in changes)
    {
        var what = c.What switch
        {
            "started" => "in shadow", "put-forward" => "ready, waits for a person", "approved" => $"approved by {c.By}, in force from {(c.InForceFrom == "the next close" ? c.InForceFrom : $"the close of {c.InForceFrom}")}", "declined" => $"declined by {c.By}",
            "released" => "RELEASED automatically", "lost" => "RIGHT LOST", _ => "another version, in shadow",
        };
        Console.WriteLine($"{Dates.Day(c.At),-19}  {what}   {c.Version}");
        Console.WriteLine($"                     {c.Reason}");
        if (c.Numbers is { } n)
            Console.WriteLine($"                     on {n.Checked} answers checked, {Percent(n.Agreement)} agree; {n.Caught} sent up, {n.MissesSeen} missed ({Percent(n.MissRate)}; at most {Percent(n.MissRateAtMost)} to come)");
    }
    return 0;
}

partial class Program
{
    private const string Help = """
        loop decide <table>     decide the items of a table (csv); one that has an answer is left alone
        loop close              close the week up to now: compares the model with the judge and issues the policy
        loop approve <line>     let the model decide on a line that is ready (decline <line>: not now)
        loop teach              send the judge's answers to MLoop, for `mloop retrain`
        loop report [<week>]    how the lines stand and every week, or one week
        loop show <id>          one decision: who answered, what each said, under which policy
        loop line <line>        how a line's standing came to be

        --as-of <day>   the day it happens on, instead of now (a day of UTC; close: to its end)
        --by <name>     who approves or declines
        --json          the answer as JSON
        --all           decide: print every row
        The server's token is read from the environment variable MLOOP_TOKEN. Exit code: 0, or 1 when something was refused or failed.
        """;
}
