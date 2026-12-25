using System.Globalization;
using System.Numerics;
using ClosedXML.Excel;

namespace Aion.Components.Querying.Results;

/// <summary>
/// Rows as an Excel workbook. Numbers and dates are written as such when Excel can hold them exactly; anything it
/// would round or can't represent is written as text instead.
/// </summary>
public static class ResultWorkbook
{
    private const int MaxCellText = 32_767;

    // Excel keeps 15 significant digits.
    private const decimal LargestExactInteger = 999_999_999_999_999m;

    // Without a number format, Excel shows 12 digits or more as 1.23457E+11.
    private const double SmallestAbbreviated = 1e11;

    // Excel counts 1900 as a leap year, so earlier dates are a day off.
    private static readonly DateTime FirstExactDate = new(1900, 3, 1);

    /// <param name="columnTypes">Each column's type as the provider names it, in the order of <paramref name="columns"/>.</param>
    public static byte[] Write(
        string sheetName,
        IReadOnlyList<string> headers,
        IReadOnlyList<string> columns,
        IReadOnlyList<string?>? columnTypes,
        IReadOnlyList<Dictionary<string, object>> rows)
    {
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add(sheetName);

        for (var col = 0; col < headers.Count; col++)
        {
            worksheet.Cell(1, col + 1).Value = headers[col];
        }

        for (var row = 0; row < rows.Count; row++)
        {
            for (var col = 0; col < columns.Count; col++)
            {
                SetValue(worksheet.Cell(row + 2, col + 1), rows[row].GetValueOrDefault(columns[col]), columnTypes?.ElementAtOrDefault(col));
            }
        }

        worksheet.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void SetValue(IXLCell cell, object? value, string? columnType)
    {
        if (value is bool flag)
        {
            cell.Value = flag;
        }
        else if (AsExactNumber(value, columnType) is { } number)
        {
            cell.Value = number;
            if (Math.Abs(number) is >= SmallestAbbreviated and <= (double)LargestExactInteger && double.IsInteger(number))
            {
                cell.Style.NumberFormat.Format = "0";
            }
        }
        else if (AsExactDate(value) is { } date)
        {
            cell.Value = date;
            cell.Style.DateFormat.Format =
                date.TimeOfDay == TimeSpan.Zero ? "yyyy-mm-dd" : date.Millisecond == 0 ? "yyyy-mm-dd hh:mm:ss" : "yyyy-mm-dd hh:mm:ss.000";
        }
        else
        {
            cell.Value = FitCell(ResultValueFormatter.Full(value, columnType) ?? "");
        }
    }

    private static double? AsExactNumber(object? value, string? columnType)
    {
        switch (value)
        {
            case double d:
                return double.IsFinite(d) ? d : null;
            case float f:
                return float.IsFinite(f) ? double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) : null;
            case BigInteger big:
                return BigInteger.Abs(big) <= (BigInteger)LargestExactInteger ? (double)big : null;
            // PGlite sends numeric values as text so no digits are lost.
            case string text when ResultValueFormatter.IsNumericType(columnType)
                                  && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                return AsExactNumber(parsed);
            default:
                return ResultValueFormatter.IsNumber(value) ? AsExactNumber(Convert.ToDecimal(value, CultureInfo.InvariantCulture)) : null;
        }
    }

    private static double? AsExactNumber(decimal value)
    {
        var kept = ((double)value).ToString("G15", CultureInfo.InvariantCulture);
        return decimal.Parse(kept, NumberStyles.Float, CultureInfo.InvariantCulture) == value ? (double)value : null;
    }

    // A date with an offset, or with more than milliseconds, stays text because Excel would drop that part.
    private static DateTime? AsExactDate(object? value) => value switch
    {
        DateOnly day when day.ToDateTime(TimeOnly.MinValue) is var midnight && midnight >= FirstExactDate => midnight,
        DateTime { Kind: not DateTimeKind.Utc } date when date >= FirstExactDate && date.Ticks % TimeSpan.TicksPerMillisecond == 0 => date,
        _ => null
    };

    private static string FitCell(string text)
    {
        if (text.Length <= MaxCellText)
            return text;

        var note = $"… ({text.Length} characters)";
        return text[..(MaxCellText - note.Length)] + note;
    }
}
