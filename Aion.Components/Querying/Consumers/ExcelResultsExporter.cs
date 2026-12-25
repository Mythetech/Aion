using Mythetech.Framework.Infrastructure.Files;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Results;
using Mythetech.Framework.Infrastructure.MessageBus;
using Aion.Components.Shared.Snackbar.Commands;
using Microsoft.Extensions.Logging;
using MudBlazor;

namespace Aion.Components.Querying.Consumers;

public class ExcelResultsExporter : IConsumer<ExportResultsToExcel>
{
    private readonly QueryState _state;
    private readonly ILogger<ExcelResultsExporter> _logger;
    private readonly IMessageBus _bus;
    private readonly IFileSaveService _service;

    public ExcelResultsExporter(QueryState state, ILogger<ExcelResultsExporter> logger, IMessageBus bus, IFileSaveService service)
    {
        _state = state;
        _logger = logger;
        _bus = bus;
        _service = service;
    }

    public async Task Consume(ExportResultsToExcel message)
    {
        var result = message.Result ?? _state.Active?.Result;
        
        if (result == null)
        {
            _logger.LogWarning("No query result available to export");
            await _bus.PublishAsync(new AddNotification("No results available to export", Severity.Warning));
            return;
        }

        try
        {
            var workbook = ResultWorkbook.Write("Query Results", result.Headers(), result.Columns, result.ColumnTypes, result.Rows);

            var fileName = $"query_results_{DateTime.Now:yyyyMMddHHmmss}.xlsx";

            // Handed over as bytes: in the browser a picked file name is not a writable path.
            if (!await _service.SaveFileAsync(fileName, workbook))
            {
                await _bus.PublishAsync(new AddNotification("Excel export cancelled", Severity.Info));
                return;
            }

            _logger.LogInformation("Exported query results to Excel: {FileName}", fileName);
            await _bus.PublishAsync(new AddNotification(ResultExportText.Exported(result.Rows.Count, message.TotalRows, fileName), Severity.Success));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export query results to Excel");
            await _bus.PublishAsync(new AddNotification("Failed to export results to Excel", Severity.Error));
        }
    }
} 