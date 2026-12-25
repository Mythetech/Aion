using System.Text.Json;
using Aion.Components.Infrastructure.Commands;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Results;
using Aion.Components.Shared.Snackbar;
using Aion.Components.Shared.Snackbar.Commands;
using MudBlazor;
using Mythetech.Framework.Infrastructure.MessageBus;

namespace Aion.Components.Querying.Consumers;

/// <summary>
/// Handles clipboard operations for query result cells and rows.
/// </summary>
public class ResultClipboardHandler :
    IConsumer<CopyCellToClipboard>,
    IConsumer<CopyRowToClipboard>,
    IConsumer<CopySelectedRowsToClipboard>
{
    private readonly IMessageBus _bus;

    public ResultClipboardHandler(IMessageBus bus)
    {
        _bus = bus;
    }

    public async Task Consume(CopyCellToClipboard message)
    {
        await _bus.PublishAsync(new CopyToClipboard(message.Value));
        await _bus.PublishAsync(new AddNotification("Cell copied to clipboard", Severity.Info));
    }

    public async Task Consume(CopyRowToClipboard message)
    {
        var text = message.Format.Equals("Json", StringComparison.OrdinalIgnoreCase)
            ? FormatRowAsJson(message.Row)
            : ResultCsv.Write(message.Headers ?? message.Columns, message.Columns, message.ColumnTypes, [message.Row]);

        await _bus.PublishAsync(new CopyToClipboard(text));
        await _bus.PublishAsync(new AddNotification("Row copied to clipboard", Severity.Info));
    }

    public async Task Consume(CopySelectedRowsToClipboard message)
    {
        if (message.Rows.Count == 0)
        {
            await _bus.PublishAsync(new AddNotification("No rows selected", Severity.Warning));
            return;
        }

        var text = message.Format.Equals("Json", StringComparison.OrdinalIgnoreCase)
            ? FormatRowsAsJson(message.Rows)
            : ResultCsv.Write(message.Headers ?? message.Columns, message.Columns, message.ColumnTypes, message.Rows);

        await _bus.PublishAsync(new CopyToClipboard(text));
        await _bus.PublishAsync(new AddNotification($"{message.Rows.Count} row(s) copied to clipboard", Severity.Info));
    }

    private static string FormatRowAsJson(Dictionary<string, object> row)
    {
        return JsonSerializer.Serialize(row, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string FormatRowsAsJson(List<Dictionary<string, object>> rows)
    {
        return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true });
    }
}
