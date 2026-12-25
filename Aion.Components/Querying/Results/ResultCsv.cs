using System.Text;

namespace Aion.Components.Querying.Results;

/// <summary>
/// Rows as CSV, for the exports and the copies, with every value written in full.
/// </summary>
public static class ResultCsv
{
    /// <param name="columnTypes">Each column's type as the provider names it, in the order of <paramref name="columns"/>.</param>
    public static string Write(
        IEnumerable<string> headers,
        IReadOnlyList<string> columns,
        IReadOnlyList<string?>? columnTypes,
        IEnumerable<Dictionary<string, object>> rows)
    {
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(",", headers.Select(Escape)));

        foreach (var row in rows)
        {
            csv.AppendLine(string.Join(",", columns.Select((column, ordinal) =>
                Escape(ResultValueFormatter.Full(row.GetValueOrDefault(column), columnTypes?.ElementAtOrDefault(ordinal)) ?? ""))));
        }

        return csv.ToString();
    }

    private static string Escape(string field) =>
        field.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{field.Replace("\"", "\"\"")}\"" : field;
}
