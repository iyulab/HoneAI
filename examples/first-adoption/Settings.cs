using System.Text.Json;
using System.Text.Json.Serialization;

namespace FirstAdoption;

/// <summary>What <c>settings.json</c> says. Paths in it are read from the folder the program is started in, as the file is.</summary>
public sealed record Settings
{
    public string Mloop { get; init; } = "http://127.0.0.1:5000";
    public string? Model { get; init; }
    public string Id { get; init; } = "id";
    public string Line { get; init; } = "line";
    public string Result { get; init; } = "result";
    public IReadOnlyList<string> MayDecide { get; init; } = [];
    public IReadOnlyList<string> MustCatch { get; init; } = [];
    public JudgeSettings Judge { get; init; } = new();
    public string? Known { get; init; }
    public int KnownPerWeek { get; init; } = 30;
    public double Agreement { get; init; } = 0.95;
    public double MissLimit { get; init; } = 0.05;
    public bool AutomaticRelease { get; init; }
    public string Record { get; init; } = "record";

    public const string File = "settings.json";

    private static readonly JsonSerializerOptions Reading = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static Settings Load()
    {
        if (!System.IO.File.Exists(File))
            throw new LoopException($"There is no {File} in {Directory.GetCurrentDirectory()}. Run the program in the folder of the example.");
        Settings settings;
        try
        {
            settings = JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File), Reading) ?? new Settings();
        }
        catch (JsonException wrong)
        {
            var where = wrong.LineNumber is { } line ? $" at line {line + 1}" : "";
            var unknown = wrong.Message.StartsWith("The JSON property '", StringComparison.Ordinal) ? $": there is no setting '{wrong.Message.Split('\'')[1]}'" : "";
            throw new LoopException($"{File} cannot be read{where}{unknown}.");
        }
        if (settings.MayDecide.Count == 0 || settings.MustCatch.Count == 0)
            throw new LoopException($"{File} names no answer under \"mayDecide\" or none under \"mustCatch\": the model settles the first, and the second always goes to the judge.");
        if (settings.Agreement is <= 0 or >= 0.99 || settings.MissLimit is <= 0 or >= 1)
            throw new LoopException($"{File}: \"agreement\" lies between 0 and 0.99 and \"missLimit\" between 0 and 1.");
        if (settings.KnownPerWeek < 0)
            throw new LoopException($"{File}: \"knownPerWeek\" is 0 or more.");
        if (!Uri.TryCreate(settings.Mloop, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
            throw new LoopException($"{File}: \"mloop\" is the address of the server, such as http://127.0.0.1:5000.");
        return settings;
    }
}

public sealed record JudgeSettings
{
    /// <summary>A table with the columns id and answer.</summary>
    public string? Answers { get; init; }

    /// <summary>A program and its arguments: it reads one item a line, as JSON, and writes one answer a line.</summary>
    public IReadOnlyList<string>? Program { get; init; }

    public double TimeoutSeconds { get; init; } = 60;
}

/// <summary>Something the person who runs the program can act on: its message is all they see.</summary>
public sealed class LoopException(string message) : Exception(message);
