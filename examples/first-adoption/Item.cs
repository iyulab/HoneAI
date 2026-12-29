using System.Text;

namespace FirstAdoption;

/// <summary>One thing to decide: its id, the line it belongs to, and the values the model and the judge read, as the table holds them.</summary>
public sealed record Item(string Id, string Line, IReadOnlyDictionary<string, string> Values, string? Result);

/// <summary>Reads a table of items: comma-separated, with a header, values in quotes where they need them.</summary>
public static class Table
{
    public static IReadOnlyList<Item> Items(string path, Settings settings)
    {
        var (header, rows) = Read(path);
        int id = Column(path, header, settings.Id), line = Column(path, header, settings.Line), result = Array.IndexOf(header, settings.Result);
        var items = rows.Select(row => new Item(row[id], row[line],
            Enumerable.Range(0, header.Length).Where(i => i != id && i != result).ToDictionary(i => header[i], i => row[i]),
            result < 0 ? null : row[result])).ToList();
        if (items.FindIndex(i => i.Id.Length == 0 || i.Line.Length == 0) is >= 0 and var empty)
            throw new LoopException($"{path}: item {empty + 1} has no {(items[empty].Id.Length == 0 ? settings.Id : settings.Line)}.");
        if (items.GroupBy(i => i.Id).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new LoopException($"{path}: the id {twice.Key} is there {twice.Count()} times. An id names one decision.");
        return items;
    }

    public static int Column(string path, string[] header, string name)
        => Array.IndexOf(header, name) is >= 0 and var at ? at
            : throw new LoopException($"{path} has no column '{name}'; it has {string.Join(", ", header)}. The names are set in {Settings.File}.");

    public static (string[] Header, List<string[]> Rows) Read(string path)
    {
        if (!File.Exists(path))
            throw new LoopException($"There is no file {path} (read from {Directory.GetCurrentDirectory()}).");
        var rows = Parse(File.ReadAllText(path));
        if (rows.Count == 0)
            throw new LoopException($"{path} is empty.");
        var header = rows[0];
        if (rows.FindIndex(r => r.Length != header.Length) is >= 0 and var odd)
            throw new LoopException($"{path}: row {odd + 1} has {rows[odd].Length} values and the header names {header.Length}.");
        rows.RemoveAt(0);
        return (header, rows);
    }

    private static List<string[]> Parse(string text)
    {
        List<string[]> rows = [];
        List<string> row = [];
        var value = new StringBuilder();
        var quoted = false;
        void EndRow()
        {
            row.Add(value.ToString());
            value.Clear();
            if (row.Count > 1 || row[0].Length > 0)
                rows.Add([.. row]);
            row.Clear();
        }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') value.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { value.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && value.Length == 0) quoted = true;
            else if (c == ',') { row.Add(value.ToString()); value.Clear(); }
            else if (c == '\n') EndRow();
            else if (c != '\r') value.Append(c);
        }
        if (value.Length > 0 || row.Count > 0) EndRow();
        return rows;
    }
}
