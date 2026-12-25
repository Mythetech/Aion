using System.Globalization;
using Aion.Components.Querying.Results;
using Aion.Contracts.Queries;

namespace Aion.Web.Providers;

/// <summary>
/// The SQLite library hands back a number it has no conversion for, such as any integer from 256 up, as text, and
/// integers beyond 32 bits as doubles.
/// </summary>
public static class SqliteWasmNumbers
{
    private const double LargestExactInteger = 9_007_199_254_740_991;

    public static void Restore(QueryResult result)
    {
        for (var ordinal = 0; ordinal < result.Columns.Count; ordinal++)
        {
            var type = result.ColumnType(ordinal);
            var key = result.Columns[ordinal];

            // NUMERIC and DECIMAL columns are called TEXT too, but a real text column never holds a number.
            var restorable = type is "INTEGER" or "REAL" || type == "TEXT" && result.Rows.Any(row => ResultValueFormatter.IsNumber(row[key]));
            if (!restorable) continue;

            foreach (var row in result.Rows)
            {
                row[key] = Restore(row[key], type);
            }
        }
    }

    private static object Restore(object value, string? type) => value switch
    {
        double whole when type == "INTEGER" && double.IsInteger(whole) && Math.Abs(whole) <= LargestExactInteger => (long)whole,
        // Text that a number would not be written as, like 007, was stored as text.
        string text when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                         && number.ToString(CultureInfo.InvariantCulture) == text => type == "REAL" ? (double)number : (object)number,
        _ => value
    };
}
