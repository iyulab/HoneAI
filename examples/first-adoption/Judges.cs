using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using HoneAI;
using HoneAI.Routing;

namespace FirstAdoption;

/// <summary>
/// The judge you trust today: every decision goes to it until the model has earned a line, and afterwards what must be caught still does.
/// </summary>
/// <remarks>
/// REPLACE THIS WITH YOUR OWN, in one of three ways:
/// 1. a table of answers — "judge": { "answers": "file.csv" } in settings.json;
/// 2. a program in any language — "judge": { "program": [ ... ] } in settings.json;
/// 3. a method in C#, for a person at a screen or an LLM's API — write it as <see cref="AskAsync"/> below and return it from <see cref="Create"/>.
/// Whichever it is: return null when it has no answer (the decision is refused, and can be sent again), and never tell it what the model said.
/// </remarks>
public static class YourJudge
{
    /// <summary>What answers. Its version is yours to change when the judge changes (a new prompt, another person): the evidence starts over.</summary>
    private static readonly Tier Tier = new() { Id = "judge", Kind = JudgeKind.Human, Version = "1", CostRank = 2 };

    /// <summary>What the judge is asked, and what it answers: a value of settings.json, or a reason why there is none.</summary>
    public delegate ValueTask<(string? Answer, string? WhyNone)> AskAsync(Item item, CancellationToken cancellationToken);

    public static IJudge<Item, string> Create(Settings settings)
    {
        AskAsync ask =
            settings.Judge.Program is { Count: > 0 } program ? new JudgeProgram(program, TimeSpan.FromSeconds(settings.Judge.TimeoutSeconds)).AskAsync
            : settings.Judge.Answers is { } answers ? FromTable(answers, settings)
            : throw new LoopException($"{Settings.File} names no judge: give \"judge\" a table of \"answers\" or a \"program\".");
        // 3. In C#: ask = async (item, ct) => (await MyApi.ClassifyAsync(item.Values, ct), null);

        var known = settings.MayDecide.Concat(settings.MustCatch).ToHashSet();
        return Judge.From<Item, string>(Tier, async (item, _, ct) =>
        {
            var (answer, whyNone) = await ask(item, ct);
            return answer is null ? JudgeVerdict<string>.Abstain(whyNone ?? "the judge had no answer")
                : known.Contains(answer) ? JudgeVerdict<string>.Answer(answer)
                : JudgeVerdict<string>.Abstain($"the judge answered '{answer}', and {Settings.File} knows {string.Join(", ", known)}");
        });
    }

    private static AskAsync FromTable(string path, Settings settings)
    {
        Dictionary<string, string>? answers = null;
        return (item, _) =>
        {
            if (answers is null)
            {
                if (!File.Exists(path))
                    return ValueTask.FromResult<(string?, string?)>((null, $"the judge's table {path} is not there"));
                var (header, rows) = Table.Read(path);
                int id = Table.Column(path, header, settings.Id), answer = Table.Column(path, header, "answer");
                answers = rows.GroupBy(r => r[id]).ToDictionary(g => g.Key, g => g.Last()[answer]);
            }
            return ValueTask.FromResult<(string?, string?)>(answers.TryGetValue(item.Id, out var said) ? (said, null) : (null, $"the judge's table {path} has no answer for it"));
        };
    }
}

/// <summary>
/// A judge that is a program: it is started once, gets one item a line as a JSON object (id and the values), and writes the answer as one line.
/// A program that answers one line and ends works too; it is started again for the next item. An empty line is no answer.
/// </summary>
public sealed class JudgeProgram
{
    private static readonly JsonSerializerOptions AsWritten = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IReadOnlyList<string> _command;
    private readonly TimeSpan _timeout;
    private Process? _process;
    private string? _lastError;

    public JudgeProgram(IReadOnlyList<string> command, TimeSpan timeout)
    {
        _command = command;
        _timeout = timeout;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
    }

    public async ValueTask<(string? Answer, string? WhyNone)> AskAsync(Item item, CancellationToken cancellationToken)
    {
        var name = string.Join(' ', _command);
        var question = JsonSerializer.Serialize(new Dictionary<string, string>(item.Values) { ["id"] = item.Id }, AsWritten);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        // Twice: a program that ended after its last answer is started again, once.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var fresh = _process is null;
            try
            {
                _process ??= Start();
                await _process.StandardInput.WriteLineAsync(question.AsMemory(), limit.Token);
                await _process.StandardInput.FlushAsync(limit.Token);
                if (await _process.StandardOutput.ReadLineAsync(limit.Token) is { } answer)
                    return answer.Trim() is { Length: > 0 } said ? (said, null) : (null, "the judge had no answer");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                _process = null;
                return (null, $"the judge `{name}` could not be started");
            }
            catch (IOException)
            {
                // It ended while it was being written to.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Stop();
                return (null, $"the judge `{name}` did not answer in {_timeout.TotalSeconds:0} seconds (does it write its answer out at once?)");
            }
            Stop();
            if (fresh)
                break;
        }
        return (null, $"the judge `{name}` ended without an answer{(_lastError is { } why ? $": {why}" : "")}");
    }

    private Process Start()
    {
        _lastError = null;
        var start = new ProcessStartInfo(_command[0])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in _command.Skip(1))
            start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, line) => _lastError = string.IsNullOrWhiteSpace(line.Data) ? _lastError : line.Data;
        process.BeginErrorReadLine();
        return process;
    }

    private void Stop()
    {
        if (_process is not { } process)
            return;
        _process = null;
        try
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(500))
                process.Kill(entireProcessTree: true);
            process.WaitForExit();   // and what it said last has been read
        }
        catch (Exception ended) when (ended is IOException or InvalidOperationException)
        {
            // It is gone already.
        }
        process.Dispose();
    }
}
