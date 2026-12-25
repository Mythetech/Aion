using System.Text.Json;
using Mythetech.Framework.Infrastructure.Files;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Results;
using Aion.Components.Shared.Snackbar.Commands;
using Microsoft.Extensions.Logging;
using MudBlazor;
using Mythetech.Framework.Infrastructure.MessageBus;

namespace Aion.Components.Querying.Consumers;

/// <summary>
/// Exports selected rows to CSV, JSON, or Excel files.
/// </summary>
public class SelectedRowsExporter : IConsumer<ExportSelectedRows>
{
    private readonly ILogger<SelectedRowsExporter> _logger;
    private readonly IMessageBus _bus;
    private readonly IFileSaveService _saveService;

    public SelectedRowsExporter(ILogger<SelectedRowsExporter> logger, IMessageBus bus, IFileSaveService saveService)
    {
        _logger = logger;
        _bus = bus;
        _saveService = saveService;
    }

    public async Task Consume(ExportSelectedRows message)
    {
        if (message.Rows.Count == 0)
        {
            await _bus.PublishAsync(new AddNotification("No rows selected to export", Severity.Warning));
            return;
        }

        try
        {
            var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");

            switch (message.Format.ToLowerInvariant())
            {
                case "csv":
                    await ExportToCsvAsync(message, timestamp);
                    break;
                case "json":
                    await ExportToJsonAsync(message, timestamp);
                    break;
                case "excel":
                    await ExportToExcelAsync(message, timestamp);
                    break;
                default:
                    await _bus.PublishAsync(new AddNotification($"Unknown export format: {message.Format}", Severity.Error));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export selected rows to {Format}", message.Format);
            await _bus.PublishAsync(new AddNotification($"Failed to export rows to {message.Format}", Severity.Error));
        }
    }

    private async Task ExportToCsvAsync(ExportSelectedRows message, string timestamp)
    {
        var csv = ResultCsv.Write(message.Headers ?? message.Columns, message.Columns, message.ColumnTypes, message.Rows);

        var fileName = $"selected_rows_{timestamp}.csv";
        var success = await _saveService.SaveFileAsync(fileName, csv);

        if (success)
        {
            _logger.LogInformation("Exported {Count} rows to CSV: {FileName}", message.Rows.Count, fileName);
            await _bus.PublishAsync(new AddNotification($"Exported {message.Rows.Count} rows to {fileName}", Severity.Success));
        }
        else
        {
            await _bus.PublishAsync(new AddNotification("CSV export cancelled", Severity.Info));
        }
    }

    private async Task ExportToJsonAsync(ExportSelectedRows message, string timestamp)
    {
        var json = JsonSerializer.Serialize(message.Rows, new JsonSerializerOptions { WriteIndented = true });

        var fileName = $"selected_rows_{timestamp}.json";
        var success = await _saveService.SaveFileAsync(fileName, json);

        if (success)
        {
            _logger.LogInformation("Exported {Count} rows to JSON: {FileName}", message.Rows.Count, fileName);
            await _bus.PublishAsync(new AddNotification($"Exported {message.Rows.Count} rows to {fileName}", Severity.Success));
        }
        else
        {
            await _bus.PublishAsync(new AddNotification("JSON export cancelled", Severity.Info));
        }
    }

    private async Task ExportToExcelAsync(ExportSelectedRows message, string timestamp)
    {
        var workbook = ResultWorkbook.Write("Selected Rows", message.Headers ?? message.Columns, message.Columns, message.ColumnTypes, message.Rows);

        var fileName = $"selected_rows_{timestamp}.xlsx";

        // Handed over as bytes: in the browser a picked file name is not a writable path.
        if (!await _saveService.SaveFileAsync(fileName, workbook))
        {
            await _bus.PublishAsync(new AddNotification("Excel export cancelled", Severity.Info));
            return;
        }

        _logger.LogInformation("Exported {Count} rows to Excel: {FileName}", message.Rows.Count, fileName);
        await _bus.PublishAsync(new AddNotification($"Exported {message.Rows.Count} rows to {fileName}", Severity.Success));
    }
}
