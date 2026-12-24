using System.Globalization;
using Aion.Components.Querying.Results;

namespace Aion.Components.Querying.Editing;

/// <summary>
/// The text a grid cell editor starts from, and what the text it commits means for the cell. Edits run as SQL
/// literals, so numbers and dates are written the way the database reads them rather than in the user's culture.
/// </summary>
public static class CellEditText
{
    /// <summary>
    /// The editor's starting text for a stored value, or null for NULL so the editor can tell it from empty text.
    /// </summary>
    public static string? From(object? value, string? columnType = null) => value switch
    {
        null or DBNull => null,
        string text => text,
        DateTime { Kind: DateTimeKind.Utc } utc
            => ResultValueFormatter.Display(new DateTimeOffset(utc), columnType, CultureInfo.InvariantCulture),
        bool or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan
            => ResultValueFormatter.Display(value, columnType, CultureInfo.InvariantCulture),
        _ => ResultValueFormatter.Full(value, CultureInfo.InvariantCulture)
    };

    /// <summary>
    /// Binary values can't be written back through a text box, so their cells stay read-only.
    /// </summary>
    public static bool CanEdit(object? value) => value is not byte[];

    /// <summary>
    /// The value a committed edit stores. Text that still reads as the original keeps the original value, so
    /// opening an editor and leaving it, or retyping the same number, never records a change. Typed flags and dates
    /// become real values, which each engine's dialect writes as its own literal, and edited lines keep the
    /// original's line endings.
    /// </summary>
    public static object? Resolve(string? text, object? original, string? columnType = null, EditableColumn? rules = null)
    {
        if (text is null)
        {
            return original is null or DBNull ? original : null;
        }

        if (original is not (null or DBNull) && text == From(original, columnType))
        {
            return original;
        }

        if (rules is { IsBoolean: true } && bool.TryParse(text, out var flag))
        {
            return flag;
        }

        if (EditedDate.Read(text, original, rules?.DateFamily) is { } date)
        {
            return IsSameDate(date, original) ? original : date;
        }

        return original is string value ? RestoreLineEndings(text, value) : text;
    }

    // Two offsets can name the same moment, and a column that stores the offset tells them apart.
    private static bool IsSameDate(object date, object? original) =>
        date is DateTimeOffset edited && original is DateTimeOffset stored ? edited.EqualsExact(stored) : date.Equals(original);

    /// <summary>
    /// The text with every line ending as \n, which is what a browser's text box turns them into.
    /// </summary>
    public static string WithPlainLineBreaks(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string RestoreLineEndings(string text, string original)
    {
        var lines = WithPlainLineBreaks(text);
        if (lines == WithPlainLineBreaks(original))
        {
            return original;
        }

        var first = original.IndexOfAny(['\r', '\n']);
        return first < 0 || original[first] == '\n'
            ? text
            : lines.Replace("\n", original.AsSpan(first).StartsWith("\r\n") ? "\r\n" : "\r");
    }
}
