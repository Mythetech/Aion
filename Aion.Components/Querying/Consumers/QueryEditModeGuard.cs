using Aion.Components.Connections;
using Aion.Components.Querying.Editing;
using Aion.Components.Querying.Events;
using Aion.Components.Shared.Snackbar.Commands;
using MudBlazor;
using Mythetech.Framework.Infrastructure.MessageBus;

namespace Aion.Components.Querying.Consumers;

/// <summary>
/// Keeps edit mode tied to the rows it was entered for. When a tab runs SQL that no longer reads the edit table
/// from the same connection and database, or the new results lack the primary key, edit mode ends so edits are
/// never written against the wrong table. Pending changes are dropped on every re-run because they refer to rows
/// of the previous result. Read-only rows keep their table only for foreign key links, which go quietly once the
/// SQL reads something else, since they would point from another table's columns.
/// </summary>
public class QueryEditModeGuard : IConsumer<QueryExecuted>
{
    private readonly ConnectionState _connectionState;
    private readonly IMessageBus _bus;

    public QueryEditModeGuard(ConnectionState connectionState, IMessageBus bus)
    {
        _connectionState = connectionState;
        _bus = bus;
    }

    public async Task Consume(QueryExecuted message)
    {
        var query = message.Query;
        var metadata = query.EditMetadata;
        if (metadata == null || OnlyPlanned(message))
        {
            return;
        }

        if (!metadata.IsEditMode)
        {
            if (await GetSourceChangeAsync(query, metadata, message.ExecutedSql) != null)
            {
                query.EditMetadata = null;
            }

            return;
        }

        var exitReason = await GetExitReasonAsync(query, metadata, message.ExecutedSql);
        if (exitReason != null)
        {
            query.EditMetadata = null;
            await _bus.PublishAsync(new AddNotification($"Edit mode ended: {exitReason}.", Severity.Info));
            return;
        }

        if (metadata.EditState.HasChanges)
        {
            metadata.EditState.DiscardAllChanges();
            await _bus.PublishAsync(new AddNotification(
                "Pending edits were discarded because the query ran again.", Severity.Warning));
        }
    }

    // A plan loads no other rows, so what was entered for the earlier ones still applies.
    private static bool OnlyPlanned(QueryExecuted message) =>
        message.ResultKind != QueryResultKind.Results || message.RunKind is QueryRunKind.Explain or QueryRunKind.ExplainAnalyze;

    private async Task<string?> GetExitReasonAsync(QueryModel query, QueryEditMetadata metadata, string executedSql)
    {
        if (await GetSourceChangeAsync(query, metadata, executedSql) is { } sourceChange)
        {
            return sourceChange;
        }

        var result = query.Result;
        if (result is { Success: true })
        {
            var missingKeys = metadata.ColumnMetadata
                .Where(c => c.IsPrimaryKey && !result.Columns.Contains(c.Name, StringComparer.OrdinalIgnoreCase))
                .Select(c => c.Name)
                .ToList();

            if (missingKeys.Count > 0)
            {
                return $"the results do not include the primary key column(s) {string.Join(", ", missingKeys)}";
            }
        }

        return null;
    }

    // Why the rows no longer come from the metadata's table, or null while they still do.
    private async Task<string?> GetSourceChangeAsync(QueryModel query, QueryEditMetadata metadata, string executedSql)
    {
        if (query.ConnectionId != metadata.ConnectionId || query.DatabaseName != metadata.SourceDatabase)
        {
            return "the query now runs against a different connection or database";
        }

        var parsed = EditableQueryParser.Parse(executedSql);
        if (parsed.Target == null)
        {
            return $"the query is no longer a simple SELECT from '{metadata.SourceTable}'";
        }

        var target = parsed.Target;
        var sameTable = target.Table.Equals(metadata.SourceTable, StringComparison.OrdinalIgnoreCase)
            && (target.Schema == null || target.Schema.Equals(metadata.SourceSchema ?? "", StringComparison.OrdinalIgnoreCase));
        if (!sameTable)
        {
            return $"the query no longer reads from '{metadata.SourceTable}'";
        }

        // A failed run shows no rows to edit, and its session may not be able to answer.
        if (query.Result is not { Success: true })
        {
            return null;
        }

        var (table, error) = await _connectionState.FindTableAsync(query, target);
        if (error != null)
        {
            return $"could not check which table '{target.Name}' is ({error})";
        }

        if (table == null)
        {
            return $"the query no longer reads from '{metadata.SourceTable}'";
        }

        return table.Name == metadata.SourceTable && table.Schema == (metadata.SourceSchema ?? "")
            ? null
            : $"'{target.Name}' now reads from '{table.DisplayName}'";
    }
}
