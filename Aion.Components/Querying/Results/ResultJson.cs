using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aion.Components.Querying.Results;

/// <summary>
/// Writes result rows as JSON for exports, copies and the JSON view.
/// </summary>
public static class ResultJson
{
    // JSON has no NaN or infinity, which databases do store, so those are written as text.
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static string Write(IReadOnlyList<Dictionary<string, object>> rows) => JsonSerializer.Serialize(rows, Options);

    public static string Write(IReadOnlyDictionary<string, object> row) => JsonSerializer.Serialize(row, Options);
}
