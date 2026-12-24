using System.Globalization;
using Aion.Components.Scaffolding;

namespace Aion.Components.Querying.Editing;

/// <summary>
/// Reads the text typed over a date or time back into the kind of value the driver gave. The dialect then writes it in
/// a form that means the same in every session; as text, SQL Server's language can swap the day and month, and
/// PostgreSQL's time zone can shift the time.
/// </summary>
public static class EditedDate
{
    private static readonly string[] TimeFormats = ["", " H:mm", " H:mm:ss.FFFFFFF", " h:mm tt", " h:mm:ss.FFFFFFF tt"];
    private static readonly string[] OffsetFormats = ["", "K", " K", "zz", " zz"];

    private static readonly string[] LocalFormats = [.. TimeFormats.Select(time => $"yyyy-M-d{time}")];

    private static readonly string[] ZonedFormats =
        [.. LocalFormats.SelectMany(local => OffsetFormats.Select(offset => local + offset))];

    private static readonly string[] DurationFormats =
        [@"h\:mm", @"h\:mm\:ss", @"h\:mm\:ss\.FFFFFFF", @"d\.h\:mm\:ss", @"d\.h\:mm\:ss\.FFFFFFF"];

    /// <param name="original">The cell's value, whose kind the typed text takes.</param>
    /// <param name="columnFamily">The column's type, which decides for a cell that holds NULL.</param>
    /// <returns>The value, or null when the text is not a year-first date or the cell holds something else.</returns>
    public static object? Read(string text, object? original, ColumnTypeFamily? columnFamily) => original switch
    {
        DateTime { Kind: DateTimeKind.Utc } => ReadZoned(text)?.UtcDateTime,
        DateTime => ReadLocal(text),
        DateTimeOffset => ReadZoned(text),
        TimeSpan => ReadDuration(text),
        not (null or DBNull) => null,
        _ when columnFamily is ColumnTypeFamily.Date or ColumnTypeFamily.DateTime => ReadLocal(text),
        _ when columnFamily is ColumnTypeFamily.DateTimeOffset => ReadZoned(text),
        _ => null
    };

    private static DateTime? ReadLocal(string text) =>
        DateTime.TryParseExact(YearFirst(text), LocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value
            : null;

    // The grid shows these times in UTC, so a time typed without an offset is UTC too.
    private static DateTimeOffset? ReadZoned(string text) =>
        DateTimeOffset.TryParseExact(YearFirst(text), ZonedFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;

    private static TimeSpan? ReadDuration(string text)
    {
        var trimmed = text.Trim();
        var isNegative = trimmed.StartsWith('-');
        return TimeSpan.TryParseExact(isNegative ? trimmed[1..] : trimmed, DurationFormats, CultureInfo.InvariantCulture, out var value)
            ? isNegative ? -value : value
            : null;
    }

    // "2024/3/4T09:15" and "2024-03-04 09:15" are the same date to a reader, so they are read the same.
    private static string YearFirst(string text)
    {
        var trimmed = text.Trim();
        var end = trimmed.IndexOfAny(['T', 't', ' ']);
        return end < 0 ? trimmed.Replace('/', '-') : $"{trimmed[..end].Replace('/', '-')} {trimmed[(end + 1)..].TrimStart()}";
    }
}
