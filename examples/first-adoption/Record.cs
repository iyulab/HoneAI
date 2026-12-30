using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using HoneAI;
using HoneAI.Learning;
using HoneAI.Trust;

namespace FirstAdoption;

/// <summary>A decision as it was made: the answer and where it came from, and what it is evidence of. One line of decisions.jsonl.</summary>
public sealed record Decision
{
    public required string Id { get; init; }
    public required string Line { get; init; }
    public required DateTimeOffset At { get; init; }

    /// <summary>The answer; null when nobody who may settle it had one (<see cref="Refused"/> says why).</summary>
    public string? Answer { get; init; }
    public string? Refused { get; init; }

    /// <summary>Who answered, in which version, under which policy, and whether it was drawn for a second look, as HoneAI stamped it.</summary>
    public PredictionProvenance? Provenance { get; init; }

    /// <summary>What each of them said, from the model up.</summary>
    public required IReadOnlyList<TierStep> Path { get; init; }

    /// <summary>The judge's answer to one the model settled and that was drawn for a second look.</summary>
    public TierStep? SecondLook { get; init; }

    /// <summary>What it is evidence of: the model's answers that somebody above it checked, and what must be caught that it sent up.</summary>
    public IReadOnlyList<RecheckRecord> Checked { get; init; } = [];
    public IReadOnlyList<SentUpRecheck> SentUp { get; init; } = [];

    /// <summary>The label it makes for the model, with its weight (`loop teach` sends it).</summary>
    public ConfirmedLabel<string>? Label { get; init; }
}

/// <summary>A decision whose label reached MLoop. One line of taught.jsonl.</summary>
public sealed record Taught(string Id, DateTimeOffset At);

/// <summary>
/// The record: a folder of files, one JSON object a line. A line is written whole or not at all, and one that a stop of the machine cut short
/// is skipped, as if it had not been written; <see cref="CutLines"/> says what to do about it.
/// </summary>
/// <remarks>
/// decisions.jsonl  every decision and what it is evidence of (the last line of an id is the one that counts)
/// known.jsonl      every known item the judge was asked (HoneAI's plant store)
/// policy.jsonl     every close and every word of a person: the standings, the policy in force and the numbers they rest on (HoneAI's window state)
/// taught.jsonl     the decisions whose labels were sent to MLoop
/// </remarks>
public sealed class Record(string folder)
{
    /// <summary>How the files are written, HoneAI's own among them.</summary>
    public static readonly JsonSerializerOptions Lines = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string PolicyFile => Path.Combine(folder, "policy.jsonl");
    public JsonlWindowCloseState Policy => new(PolicyFile);
    public JsonlPlantStore Known => new(Path.Combine(folder, "known.jsonl"));
    private string DecisionsFile => Path.Combine(folder, "decisions.jsonl");
    private string TaughtFile => Path.Combine(folder, "taught.jsonl");

    /// <summary>The decisions by id, in the order they were made.</summary>
    public IReadOnlyDictionary<string, Decision> Decisions() => LastOfEach(Tries());

    /// <summary>Everything `decide` recorded: an item that was refused and decided later is in it twice.</summary>
    public IEnumerable<Decision> Tries() => Read<Decision>(DecisionsFile);

    /// <summary>The last word on each id, in the order they were made.</summary>
    public static IReadOnlyDictionary<string, Decision> LastOfEach(IEnumerable<Decision> tries)
    {
        var byId = new Dictionary<string, Decision>();
        foreach (var decision in tries)
        {
            byId.Remove(decision.Id);
            byId[decision.Id] = decision;
        }
        return byId;
    }

    public void Add(Decision decision) => Append(DecisionsFile, decision);

    public IReadOnlySet<string> TaughtIds() => Read<Taught>(TaughtFile).Select(t => t.Id).ToHashSet();

    public void Add(Taught taught) => Append(TaughtFile, taught);

    /// <summary>
    /// One program at a time does <paramref name="what"/>: null when another one does it now. The system lets go of the file when the program
    /// that holds it ends, however it ends, so nothing is left to clean up.
    /// </summary>
    public IDisposable? Alone(string what)
    {
        Directory.CreateDirectory(folder);
        try
        {
            return new FileStream(Path.Combine(folder, what + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException held) when ((held.HResult & 0xFFFF) is 32 or 33 or 11 or 35)   // Windows · Windows · Linux · macOS: it is in use
        {
            return null;
        }
    }

    /// <summary>
    /// Waits for the turn that a decision and the counting of a close take one after the other, so that no decision is dated into a week while
    /// it is being closed and then counted in none. Who waits longest is next: the turn is asked for in a queue of one.
    /// </summary>
    public async Task<IDisposable> TurnAsync()
    {
        using var next = await WaitAsync("queue");
        return await WaitAsync("turn");

        async Task<IDisposable> WaitAsync(string what)
        {
            IDisposable? mine;
            while ((mine = Alone(what)) is null)
                await Task.Delay(5);
            return mine;
        }
    }

    /// <summary>
    /// The lines that cannot be read, because a stop of the machine cut them short, each with what to do about it. They are skipped, and somebody
    /// should know. One that was put right since, or that nothing can be done about any more, is not named again.
    /// </summary>
    public IEnumerable<(string File, int Line, string Remedy)> CutLines()
    {
        const string judged = "It was the judge's answer to a known item: the next `loop close` asks for it again if its week is still open.";
        foreach (var (path, again, remedy) in new (string, bool, Func<string?, string>)[]
        {
            (DecisionsFile, true, id => $"The decision{(id is null ? "" : $" on {id}")} counts as not made: run its `loop decide` again, with a later --as-of if its week is closed."),
            (Path.Combine(folder, "known.jsonl"), false, _ => judged),
            (PolicyFile, false, _ => "The last `loop close`, `loop approve` or `loop decline` does not count: run it again."),
            (TaughtFile, false, _ => "MLoop may have that answer already: `loop teach` sends it again, and it counts once."),
        })
        {
            if (!File.Exists(path))
                continue;
            var cut = new List<(int Line, string? Id)>();
            var number = 0;
            using var reader = Open(path);
            while (reader.ReadLine() is { } line)
            {
                number++;
                if (line.Length == 0)
                    continue;
                if (!IsWhole(line))
                    cut.Add((number, again ? Id(line) : null));
                else if (cut.Count > 0 && again)
                {
                    // Only the same id again puts it right.
                    if (Id(line) is { } id)
                        cut.RemoveAll(c => c.Id == id);
                }
                else
                    cut.Clear();   // a later close or word took its place; `teach` sends everything that is not in its file
            }
            foreach (var (line, id) in cut)
                yield return (path, line, remedy(id));
        }

        // The id is what a line begins with, so it is there unless almost all of the line is gone.
        static string? Id(string line)
        {
            var found = System.Text.RegularExpressions.Regex.Match(line, """^\{"id":("(?:[^"\\]|\\.)*")""");
            return found.Success ? JsonSerializer.Deserialize<string>(found.Groups[1].Value) : null;
        }

        static bool IsWhole(string line)
        {
            try
            {
                using var _ = JsonDocument.Parse(line);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    private static StreamReader Open(string path) => new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);

    private static IEnumerable<T> Read<T>(string path)
    {
        if (!File.Exists(path))
            yield break;
        using var reader = Open(path);
        while (reader.ReadLine() is { } line)
        {
            T? value;
            try
            {
                value = line.Length == 0 ? default : JsonSerializer.Deserialize<T>(line, Lines);
            }
            catch (JsonException)
            {
                continue;   // cut short
            }
            if (value is not null)
                yield return value;
        }
    }

    private void Append<T>(string path, T value)
    {
        Directory.CreateDirectory(folder);
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var line = JsonSerializer.Serialize(value, Lines) + "\n";
        if (file.Length > 0)
        {
            file.Seek(-1, SeekOrigin.End);
            if (file.ReadByte() != '\n')
                line = "\n" + line;   // the line before was cut short: this one starts on its own
        }
        file.Seek(0, SeekOrigin.End);
        file.Write(Encoding.UTF8.GetBytes(line));
    }
}
