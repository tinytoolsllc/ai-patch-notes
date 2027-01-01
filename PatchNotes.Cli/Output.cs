using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PatchNotes.Cli;

/// <param name="Path">Property to show, with dots for nested ones.</param>
internal sealed record Column(string Header, string Path);

internal static class Output
{
    private const int MaxCellWidth = 60;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static void Json(TextWriter writer, JsonNode node) => writer.WriteLine(node.ToJsonString(Indented));

    public static void Table(TextWriter writer, IEnumerable<JsonNode?> items, IReadOnlyList<Column> columns)
    {
        var rows = items.Select(item => columns.Select(c => Cell(Find(item, c.Path))).ToArray()).ToList();
        if (rows.Count == 0)
        {
            writer.WriteLine("Nothing to show.");
            return;
        }

        var widths = columns.Select((c, i) => Math.Max(c.Header.Length, rows.Max(r => r[i].Length))).ToArray();
        WriteRow(writer, columns.Select(c => c.Header.ToUpperInvariant()).ToArray(), widths);
        foreach (var row in rows) WriteRow(writer, row, widths);
    }

    public static void Details(TextWriter writer, JsonObject item)
    {
        var width = item.Max(p => p.Key.Length);
        foreach (var (name, value) in item)
            writer.WriteLine($"{name.PadRight(width)}  {(value is JsonArray list ? $"{list.Count} items" : Cell(value, int.MaxValue))}");
    }

    private static void WriteRow(TextWriter writer, string[] cells, int[] widths) =>
        writer.WriteLine(string.Join("  ", cells.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());

    private static JsonNode? Find(JsonNode? node, string path) =>
        path.Split('.').Aggregate(node, (current, name) => (current as JsonObject)?[name]);

    internal static string Cell(JsonNode? value, int maxWidth = MaxCellWidth)
    {
        var text = value switch
        {
            null => "-",
            JsonValue v when v.GetValueKind() == JsonValueKind.True => "yes",
            JsonValue v when v.GetValueKind() == JsonValueKind.False => "no",
            JsonValue v when v.GetValueKind() == JsonValueKind.String => FormatString((string)v!),
            _ => value.ToJsonString(),
        };

        // Names and messages come from other people; control characters could drive the terminal.
        text = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));
        return text.Length <= maxWidth ? text : text[..(maxWidth - 1)] + "…";
    }

    private static string FormatString(string text) =>
        text.Length >= 19 && text[4] == '-' && text[10] == 'T'
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture)
            : text;
}
