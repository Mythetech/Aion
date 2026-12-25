using Aion.Components.Connections;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Editing;
using Aion.Components.Shared.Snackbar.Commands;
using Aion.Contracts.Queries;
using Aion.Contracts.Queries.Editing;
using Microsoft.Extensions.Logging;
using MudBlazor;
using Mythetech.Framework.Infrastructure.MessageBus;

namespace Aion.Components.Querying.Consumers;

/// <summary>
/// Handles ApplyPendingChanges command - generates and executes SQL for pending edits. Success is only reported
/// when every UPDATE and DELETE touched exactly the one row it targets, whenever the provider reports row counts.
/// Edits run where the tab's own statements do, so an open transaction takes them in and only its Commit keeps them.
/// </summary>
public class PendingChangesApplier : IConsumer<ApplyPendingChanges>
{
    private readonly PendingChangesSqlBuilder _sqlBuilder;
    private readonly ConnectionState _connectionState;
    private readonly IMessageBus _bus;
    private readonly ILogger<PendingChangesApplier> _logger;

    public PendingChangesApplier(
        PendingChangesSqlBuilder sqlBuilder,
        ConnectionState connectionState,
        IMessageBus bus,
        ILogger<PendingChangesApplier> logger)
    {
        _sqlBuilder = sqlBuilder;
        _connectionState = connectionState;
        _bus = bus;
        _logger = logger;
    }

    public async Task Consume(ApplyPendingChanges message)
    {
        var query = message.Query;
        var editState = message.EditState;
        var editableResult = message.EditableResult;

        if (!editState.HasChanges)
        {
            await _bus.PublishAsync(new AddNotification("No changes to apply", Severity.Info));
            return;
        }

        if (query.IsExecuting)
        {
            await _bus.PublishAsync(new AddNotification("Wait for the running statement to finish, then apply the changes.", Severity.Warning));
            return;
        }

        var changes = editState.PendingChanges.ToList();
        PendingChangesSql plan;
        try
        {
            plan = await _sqlBuilder.BuildAsync(editableResult, changes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to prepare pending changes for {Table}", editableResult.SourceTable);
            await _bus.PublishAsync(new AddNotification($"Failed to apply changes: {ex.Message}", Severity.Error));
            return;
        }

        var generation = plan.Generation;
        if (!generation.IsValid)
        {
            await _bus.PublishAsync(new AddNotification(generation.ValidationError!, Severity.Error));
            return;
        }

        if (generation.StatementCount == 0)
        {
            await _bus.PublishAsync(new AddNotification("No SQL statements generated", Severity.Warning));
            return;
        }

        _logger.LogInformation("Applying {Count} change(s) to {Table}", generation.StatementCount, editableResult.SourceTable);

        var statements = plan.Generation.Statements;
        var (inTabTransaction, failure) = await _connectionState.ExecuteEditsInTransactionAsync(
            query, editableResult.ConnectionId, editableResult.SourceDatabase, statements.Select(s => s.Sql).ToList(),
            (index, result) => DescribeProblem(statements[index], result, editableResult));
        if (failure == null && !inTabTransaction)
        {
            failure = await ExecuteAsync(plan, editableResult);
        }

        if (failure != null)
        {
            _logger.LogWarning("Pending changes to {Table} were not applied: {Failure}", editableResult.SourceTable, failure);
            await _bus.PublishAsync(new AddNotification($"Failed to apply changes: {failure}", Severity.Error));
            return;
        }

        editableResult.TakeOver(changes);
        var allStillWanted = editState.RemoveChanges(changes);

        await _bus.PublishAsync(new AddNotification(
            inTabTransaction
                ? $"Applied {generation.StatementCount} change(s) in this tab's open transaction. Commit to keep them."
                : $"Applied {generation.StatementCount} change(s) successfully", Severity.Success));

        if (!allStillWanted)
        {
            await _bus.PublishAsync(new AddNotification("A change you undid was already being saved. Check the rows, and edit them again if needed.", Severity.Warning));
        }

        if (editState.HasChanges)
        {
            // Reloading would drop them, because they refer to the rows on screen.
            await _bus.PublishAsync(new AddNotification("Edits made in the meantime are still pending. Apply or discard them, then run the query again.", Severity.Info));
            return;
        }

        await ReloadRowsAsync(query, editableResult);
    }

    private async Task ReloadRowsAsync(QueryModel query, EditableQueryResult editableResult)
    {
        var showsSameDatabase = query.ConnectionId == editableResult.ConnectionId && query.DatabaseName == editableResult.SourceDatabase;
        var showsRows = query is { ResultKind: QueryResultKind.Results, Result.Success: true };
        if (query.ResultSql is not { } sql || !showsRows || !showsSameDatabase || EditableQueryParser.Parse(sql).Target == null)
        {
            await _bus.PublishAsync(new AddNotification("Run the query again to see the rows as they are now.", Severity.Info));
            return;
        }

        await _bus.PublishAsync(new RefreshQueryResults(query, sql));
    }

    /// <returns>A description of what went wrong, or null when every statement succeeded.</returns>
    private async Task<string?> ExecuteAsync(PendingChangesSql plan, EditableQueryResult editableResult)
    {
        var provider = plan.Provider;
        var connectionString = plan.ConnectionString;
        string? transactionId = null;

        try
        {
            if (plan.Generation.RequiresTransaction)
            {
                var transaction = await provider.BeginTransactionAsync(connectionString);
                transactionId = transaction.Id;
                _logger.LogInformation("Started transaction {TransactionId}", transactionId);
            }

            foreach (var statement in plan.Generation.Statements)
            {
                _logger.LogDebug("Executing SQL: {Statement}", statement.Sql);

                var result = transactionId != null
                    ? await provider.ExecuteInTransactionAsync(connectionString, statement.Sql, transactionId, CancellationToken.None)
                    : await provider.ExecuteQueryAsync(connectionString, statement.Sql, CancellationToken.None);

                var problem = DescribeProblem(statement, result, editableResult);
                if (problem != null)
                {
                    return await AbandonAsync(plan, transactionId, problem, statement.ExpectsSingleRow && RowsChanged(result) > 1);
                }
            }

            if (transactionId != null)
            {
                await provider.CommitTransactionAsync(connectionString, transactionId);
                _logger.LogInformation("Committed transaction {TransactionId}", transactionId);
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply pending changes to {Table}", editableResult.SourceTable);
            return await AbandonAsync(plan, transactionId, ex.Message, changedRows: false);
        }
    }

    private static int? RowsChanged(QueryResult result) => result.LastStatementRowsAffected ?? result.RowsAffected;

    private static string? DescribeProblem(GeneratedStatement statement, QueryResult result, EditableQueryResult editableResult)
    {
        if (!string.IsNullOrEmpty(result.Error))
        {
            return $"{DescribeChange(statement.Change, editableResult)} failed: {result.Error}";
        }

        // A null count means the provider cannot tell, which is not evidence of a problem.
        if (statement.ExpectsSingleRow && RowsChanged(result) is { } affected && affected != 1)
        {
            var hint = affected == 0 ? " The row may have been changed or deleted since it was loaded." : "";
            return $"{DescribeChange(statement.Change, editableResult)} affected {affected} rows instead of 1.{hint}";
        }

        return null;
    }

    private async Task<string> AbandonAsync(PendingChangesSql plan, string? transactionId, string problem, bool changedRows)
    {
        if (transactionId == null)
        {
            return changedRows
                ? $"{problem} The statement ran outside a transaction, so those rows were changed."
                : problem;
        }

        try
        {
            await plan.Provider.RollbackTransactionAsync(plan.ConnectionString, transactionId);
            _logger.LogInformation("Rolled back transaction {TransactionId}", transactionId);
            return $"{problem} All changes were rolled back.";
        }
        catch (Exception rollbackEx)
        {
            _logger.LogError(rollbackEx, "Failed to rollback transaction {TransactionId}", transactionId);
            return $"{problem} Rolling back also failed: {rollbackEx.Message}";
        }
    }

    private static string DescribeChange(PendingChange change, EditableQueryResult editableResult)
    {
        var action = change.Type switch
        {
            ChangeType.Insert => "Insert",
            ChangeType.Update => "Update",
            ChangeType.Delete => "Delete",
            _ => change.Type.ToString()
        };

        if (change.Type == ChangeType.Insert)
        {
            return $"{action} of new row {change.RowIndex + 1}";
        }

        var key = string.Join(", ", editableResult.PrimaryKeyColumns
            .Select(pk => $"{pk} = {change.OriginalValues.GetValueOrDefault(pk)}"));
        return $"{action} of row {change.RowIndex + 1} ({key})";
    }
}
