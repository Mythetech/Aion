using Mythetech.Framework.Infrastructure.MessageBus;
using Aion.Components.Querying;
using Aion.Components.Querying.Editing;
using Aion.Components.Querying.Events;
using Aion.Components.Shared.Snackbar;
using Aion.Contracts.Connections;
using Aion.Contracts.Database;
using Aion.Contracts.Queries;
using MudBlazor;
using Aion.Components.Connections.Events;
using Aion.Components.Connections.Secrets;
using Aion.Components.Shared.Snackbar.Commands;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Aion.Components.Connections;

public class ConnectionState
{
    private readonly IConnectionService _connectionService;
    private readonly IDatabaseProviderFactory _providerFactory;
    private readonly IMessageBus _messageBus;
    private readonly ILogger<ConnectionState> _logger;
    private readonly IConnectionSecretStore _secretStore;
    private readonly ConcurrentDictionary<Guid, TabSession> _tabSessions = new();
    private readonly ConcurrentDictionary<string, TransactionSession> _openTransactions = new();

    /// <summary>
    /// Where a tab's open transaction lives. Kept until it ends, so ending it never depends on the connection still
    /// being listed.
    /// </summary>
    private sealed record TransactionSession(
        QueryModel Query, Guid ConnectionId, string? DatabaseName, IDatabaseProvider Provider, string ConnectionString);

    public ConnectionState(IConnectionService connectionService, IDatabaseProviderFactory providerFactory, IMessageBus bus, ILogger<ConnectionState> logger,
        IConnectionSecretStore secretStore)
    {
        _connectionService = connectionService;
        _providerFactory = providerFactory;
        _messageBus = bus;
        _logger = logger;
        _secretStore = secretStore;
    }

    public const string PasswordNotStoredReason = "The password isn't stored. Enter it to connect.";
    
    public event Action? ConnectionStateChanged;
    
    protected void OnConnectionStateChanged() => ConnectionStateChanged?.Invoke();
    
    protected async Task NotifyQueryChanged() => await _messageBus.PublishAsync(new QueryChanged());
    
    public List<ConnectionModel> Connections { get; set; } = [];

    public async Task InitializeAsync()
    {
        await _connectionService.InitializeAsync();
        var savedConnections = await _connectionService.GetSavedConnections();
        Connections = savedConnections.ToList();

        foreach (var connection in Connections)
        {
            connection.HealthStatus = ConnectionHealthStatus.Checking;
        }

        OnConnectionStateChanged();

        // One at a time, so connections kept in 1Password share one unlock instead of each asking for it.
        foreach (var connection in Connections.ToList())
        {
            await LoadPasswordAsync(connection);
        }

        // Concurrent so several unreachable servers cost one driver timeout at startup, not one each.
        await Task.WhenAll(Connections.ToList().Select(RefreshDatabaseAsync));

        OnConnectionStateChanged();
    }

    /// <summary>
    /// Tries to reach the server and list its databases without changing any state.
    /// </summary>
    public async Task<ConnectionResult> TestConnectionAsync(string connectionString, DatabaseType type)
    {
        try
        {
            var databases = await _connectionService.GetDatabasesAsync(connectionString, type);

            return databases is null
                ? ConnectionResult.Failed("The server did not return a list of databases.")
                : ConnectionResult.Connected(databases);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not connect to {DatabaseType} server", type);
            return ConnectionResult.FromException(ex);
        }
    }

    /// <summary>
    /// Connects a new connection and, only when the server answers, marks it active, saves it and announces it.
    /// </summary>
    public async Task<ConnectionResult> ConnectAsync(ConnectionModel connection, PasswordChoice passwordChoice = PasswordChoice.DontStore)
    {
        var result = await TestConnectionAsync(connection.ConnectionString, connection.Type);
        if (!result.Success)
            return result;

        ApplyConnectionResult(connection, result);

        await KeepPasswordAsync(connection, passwordChoice, previousPassword: null);
        await _connectionService.AddConnection(connection);
        Connections.Add(connection);

        await _messageBus.PublishAsync(new AddNotification($"Connected to {connection.Name}", Severity.Success));
        OnConnectionStateChanged();

        return result;
    }

    public const string ActualPlanInTransactionMessage =
        "Actual query plans can't be captured while this tab has an open transaction. Commit or roll back first, or turn off the actual plan.";

    public const string CancelledMessage = "The query was cancelled before it finished.";

    public const string NoEstimatedPlansMessage = "This database engine can't show estimated plans.";

    public const string NoActualPlansMessage = "This database engine can't capture actual plans.";

    public Task<QueryResult> ExecuteQueryAsync(QueryModel query, CancellationToken cancellationToken) =>
        ExecuteQueryAsync(query, query.Query, cancellationToken);

    public Task<QueryResult> ExecuteQueryAsync(QueryModel query, string sql, CancellationToken cancellationToken) =>
        ExecuteQueryAsync(query, sql, QueryRunKind.Execute, cancellationToken);

    /// <summary>
    /// Runs <paramref name="sql"/> as the tab's statement, or only plans it when <paramref name="kind"/> asks
    /// for a plan. The tab's own text is never touched, so running a selection, or editing while a run is in
    /// progress, leaves the editor as the user left it.
    /// </summary>
    public async Task<QueryResult> ExecuteQueryAsync(QueryModel query, string sql, QueryRunKind kind, CancellationToken cancellationToken)
    {
        var connection = Connections.FirstOrDefault(x => x.Id == query.ConnectionId);
        if (connection == null) return new QueryResult { Error = "Connection not found" };

        var provider = GetProvider(connection.Type);
        var connectionString = provider.UpdateConnectionString(connection.ConnectionString, query.DatabaseName);

        var executed = await RunOnTabSessionAsync();
        await _messageBus.PublishAsync(executed.Event);
        if (executed.EndedTransaction is { } ended) await ReportEndedTransactionAsync(query, connection.Id, ended, executed.Result);
        return executed.Result;

        // Published only after the tab's session is free again, because consumers look things up on it.
        async Task<(QueryResult Result, QueryExecuted Event, TransactionInfo? EndedTransaction)> RunOnTabSessionAsync()
        {
            var tabSession = SessionOf(query);
            using var running = tabSession.StartRun(cancellationToken);
            QueryResult result;
            TransactionInfo? ended = null;
            try
            {
                // Busy already while it waits, and again below because what it waits for clears that when it is done.
                query.StartExecution(sql);
                using var turn = await tabSession.TakeTurnAsync(running.Token);
                try
                {
                    result = await RunStatementAsync(query, connection, provider, connectionString, sql, kind, running.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Error executing query");
                    result = new QueryResult { Error = ex.Message };
                    query.SetResult(result);
                }

                var executedEvent = new QueryExecuted(query) { RunKind = kind };
                if (result.TransactionEnded) ended = ForgetTransaction(query);
                return (result, executedEvent, ended);
            }
            catch (OperationCanceledException)
            {
                result = new QueryResult { Error = CancelledMessage, Cancelled = true };
                query.SetResult(result);
                return (result, new QueryExecuted(query) { RunKind = kind }, null);
            }
        }
    }

    private async Task<QueryResult> RunStatementAsync(QueryModel query, ConnectionModel connection, IDatabaseProvider provider,
        string connectionString, string sql, QueryRunKind kind, CancellationToken cancellationToken)
    {
        query.StartExecution(sql);
        await NotifyQueryChanged();

        switch (kind)
        {
            case QueryRunKind.Explain:
                return await ExplainAsync(query, provider, connectionString, sql, cancellationToken);
            case QueryRunKind.ExplainAnalyze when provider is IActualQueryPlanProvider analyzePlans:
                return await CaptureActualPlanAsync(query, analyzePlans, connectionString, sql, cancellationToken);
            case QueryRunKind.ExplainAnalyze:
                return Refuse(query, NoActualPlansMessage);
        }

        var isUserRun = kind == QueryRunKind.Execute;
        if (isUserRun && query.IncludeEstimatedPlan && provider is IEstimatedQueryPlanProvider estimatedPlans)
        {
            query.EstimatedPlan = await GetEstimatedPlanAsync(estimatedPlans, connectionString, sql, cancellationToken);
            await NotifyQueryChanged();
        }

        if (isUserRun && query.IncludeActualPlan && provider is IActualQueryPlanProvider actualPlans)
        {
            return await CaptureActualPlanAsync(query, actualPlans, connectionString, sql, cancellationToken);
        }

        if (isUserRun && query.UseTransaction && !query.HasOpenTransaction
            && await BeginTransactionAsync(query, connection, provider, connectionString) is { } failure)
        {
            return Refuse(query, $"Could not start a transaction, so the statement was not run. {failure}");
        }

        QueryResult result;
        if (query.Transaction is { Status: TransactionStatus.Active } transaction)
        {
            // Once a transaction is open every run in the tab joins it, even if the toggle was
            // switched off: running outside it could block on the tab's own locks.
            result = await provider.ExecuteInTransactionAsync(connectionString, sql, transaction.Id, cancellationToken);
            // A statement that outlasted the wait to close its tab must not bring back a transaction that was rolled back.
            if (result.Success && query.Transaction?.Id == transaction.Id)
            {
                query.Transaction = transaction.WithStatementExecuted(result.RowsAffected);
            }
        }
        else
        {
            result = await provider.ExecuteQueryAsync(connectionString, sql, cancellationToken);
        }

        query.SetResult(result);

        if (!result.Success && (result.Error?.Contains("Failed to connect") ?? false))
        {
            connection.Active = false;
            OnConnectionStateChanged();
        }

        return result;
    }

    private static async Task<QueryPlan> GetEstimatedPlanAsync(
        IEstimatedQueryPlanProvider plans, string connectionString, string query, CancellationToken cancellationToken)
    {
        try
        {
            return await plans.GetEstimatedPlanAsync(connectionString, query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new QueryPlan { PlanType = "Estimated", PlanFormat = "TEXT", PlanContent = $"Error getting plan: {ex.Message}" };
        }
    }

    /// <summary>
    /// Plans the statement without running it. Unlike the estimated plan taken alongside a run, a planner
    /// error is the whole answer here, so it is reported as the run's error rather than as plan text.
    /// </summary>
    private async Task<QueryResult> ExplainAsync(
        QueryModel query, IDatabaseProvider provider, string connectionString, string sql, CancellationToken cancellationToken)
    {
        if (provider is not IEstimatedQueryPlanProvider plans)
        {
            return Refuse(query, NoEstimatedPlansMessage);
        }

        // Cleared first so a failed explain never leaves an earlier statement's plan on screen.
        query.EstimatedPlan = null;
        query.EstimatedPlan = await plans.GetEstimatedPlanAsync(connectionString, sql, cancellationToken);

        var result = new QueryResult();
        query.SetResult(result, QueryResultKind.EstimatedPlan);
        return result;
    }

    private static QueryResult Refuse(QueryModel query, string message)
    {
        var result = new QueryResult { Error = message };
        query.SetResult(result);
        return result;
    }

    private async Task<QueryResult> CaptureActualPlanAsync(
        QueryModel query, IActualQueryPlanProvider plans, string connectionString, string sql, CancellationToken cancellationToken)
    {
        QueryResult result;
        if (query.HasOpenTransaction)
        {
            result = new QueryResult { Error = ActualPlanInTransactionMessage };
            query.SetResult(result);
        }
        else
        {
            // Cleared first so a failed capture never leaves an earlier statement's plan on screen.
            query.ActualPlan = null;
            query.ActualPlan = await plans.GetActualPlanAsync(connectionString, sql, cancellationToken);
            result = new QueryResult();
            query.SetResult(result, QueryResultKind.ActualPlan);
        }

        return result;
    }

    /// <returns>Why the transaction could not start, or null when it did.</returns>
    private async Task<string?> BeginTransactionAsync(
        QueryModel query, ConnectionModel connection, IDatabaseProvider provider, string connectionString)
    {
        TransactionInfo transaction;
        try
        {
            transaction = await provider.BeginTransactionAsync(connectionString);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start a transaction for query {QueryId}", query.Id);
            return ex.Message;
        }

        _openTransactions[transaction.Id] = new TransactionSession(query, connection.Id, query.DatabaseName, provider, connectionString);
        query.Transaction = transaction;

        // Closing a tab or deleting a connection rolls back the transactions open at that moment, which this one was not yet.
        if (SessionOf(query).IsClosed || !Connections.Contains(connection))
        {
            await RollBackAsync(query, transaction);
            return "The tab was closed or its connection was deleted.";
        }

        _logger.LogInformation("Started transaction {TransactionId} for query {QueryId}", transaction.Id, query.Id);
        await _messageBus.PublishAsync(new TransactionStarted(connection.Id, query.Id, transaction));
        return null;
    }

    private TransactionSession? FindSession(QueryModel query, TransactionInfo transaction)
    {
        if (_openTransactions.TryGetValue(transaction.Id, out var session)) return session;

        var connection = Connections.FirstOrDefault(x => x.Id == query.ConnectionId);
        if (connection == null) return null;

        var provider = GetProvider(connection.Type);
        return new TransactionSession(query, connection.Id, query.DatabaseName, provider,
            provider.UpdateConnectionString(connection.ConnectionString, query.DatabaseName));
    }

    /// <summary>How many tabs have a transaction open on the connection.</summary>
    public int CountOpenTransactions(Guid connectionId) => _openTransactions.Values.Count(session => session.ConnectionId == connectionId);

    private const string EditsSavepoint = "aion_grid_edits";

    /// <summary>
    /// Runs grid edits where the tab's own statements run: in its open transaction, or in a new one when the tab is set
    /// to use transactions. Either all of them stay in it or none do, and only Commit or Rollback ends it.
    /// </summary>
    /// <param name="describeProblem">Why a statement's result means the edits must be undone, or null when it is fine.</param>
    /// <returns>
    /// Whether the tab has a transaction for the edits, without which nothing ran and they need one of their own; and
    /// what went wrong, or null when nothing did.
    /// </returns>
    public async Task<(bool InTransaction, string? Failure)> ExecuteEditsInTransactionAsync(QueryModel query, Guid? connectionId,
        string? databaseName, IReadOnlyList<string> statements, Func<int, QueryResult, string?> describeProblem)
    {
        if (query.IsExecuting) return (query.HasOpenTransaction, "This tab is still running a statement.");

        var tabSession = SessionOf(query);
        using var running = tabSession.StartRun(CancellationToken.None);
        (TransactionInfo? Transaction, Guid ConnectionId)? ended = null;
        try
        {
            using var turn = await tabSession.TakeTurnAsync(running.Token);
            query.IsExecuting = true;
            await NotifyQueryChanged();
            try
            {
                var failure = await PrepareTransactionForEditsAsync(query, connectionId, databaseName);
                if (failure != null || !query.HasOpenTransaction) return (query.HasOpenTransaction, failure);

                failure = await ExecuteEditsAsync(query, statements, describeProblem,
                    session => ended = (ForgetTransaction(query), session.ConnectionId), running.Token);
                return (true, failure);
            }
            finally
            {
                query.IsExecuting = false;
            }
        }
        catch (OperationCanceledException)
        {
            return (true, "The tab was closed or its connection was deleted.");
        }
        finally
        {
            await NotifyQueryChanged();
            if (ended is { Transaction: { } lost, ConnectionId: var id }) await ReportEndedTransactionAsync(query, id, lost, result: null);
        }
    }

    /// <returns>Why the edits can't run, or null when they can. Then the tab has a transaction open, or wants none.</returns>
    private async Task<string?> PrepareTransactionForEditsAsync(QueryModel query, Guid? connectionId, string? databaseName)
    {
        if (query.Transaction is { Status: TransactionStatus.Active } transaction)
        {
            return FindSession(query, transaction) is { } session
                   && session.ConnectionId == connectionId && session.DatabaseName == databaseName
                ? null
                : "This tab's open transaction is on another database. Commit or roll back first.";
        }

        if (!query.UseTransaction) return null;

        var connection = Connections.FirstOrDefault(x => x.Id == connectionId);
        if (connection == null || query.ConnectionId != connectionId || query.DatabaseName != databaseName)
        {
            return "This tab now points to another database. Switch it back to apply these changes in a transaction.";
        }

        var provider = GetProvider(connection.Type);
        var failure = await BeginTransactionAsync(query, connection, provider,
            provider.UpdateConnectionString(connection.ConnectionString, databaseName));
        return failure == null ? null : $"Could not start a transaction. {failure}";
    }

    /// <returns>What went wrong, or null when every statement ran.</returns>
    private async Task<string?> ExecuteEditsAsync(QueryModel query, IReadOnlyList<string> statements,
        Func<int, QueryResult, string?> describeProblem, Action<TransactionSession> transactionEnded, CancellationToken cancellationToken)
    {
        if (query.Transaction is not { Status: TransactionStatus.Active } transaction || FindSession(query, transaction) is not { } session)
            return "This tab has no open transaction.";
        if (session.Provider is not ISqlDialectProvider { Dialect: { } dialect })
            return "This database engine can't undo edits inside an open transaction. Commit or roll back first.";

        var undo = false;
        try
        {
            var savepoint = await RunAsync(dialect.SetSavepoint(EditsSavepoint));
            if (!savepoint.Success) return await AbandonAsync(savepoint, savepoint.Error!);
            undo = true;

            var progress = transaction;
            for (var i = 0; i < statements.Count; i++)
            {
                var result = await RunAsync(statements[i], cancellationToken);
                if (!result.TransactionEnded) cancellationToken.ThrowIfCancellationRequested();

                var problem = describeProblem(i, result)
                              ?? (result.TransactionEnded ? "The statement ended the transaction, so check which changes were kept." : null);
                if (problem != null) return await AbandonAsync(result, problem);
                progress = progress.WithStatementExecuted(result.RowsAffected);
            }

            if (dialect.ReleaseSavepoint(EditsSavepoint) is { } release)
            {
                var released = await RunAsync(release);
                if (!released.Success) return await AbandonAsync(released, released.Error!);
            }

            if (query.Transaction?.Id == transaction.Id) query.Transaction = progress;
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Whoever cancelled is about to roll back the whole transaction.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to run edits in transaction {TransactionId}", transaction.Id);
            return await AbandonAsync(new QueryResult(), ex.Message);
        }

        Task<QueryResult> RunAsync(string sql, CancellationToken cancelled = default) =>
            session.Provider.ExecuteInTransactionAsync(session.ConnectionString, sql, transaction.Id, cancelled);

        async Task<string> AbandonAsync(QueryResult failed, string problem)
        {
            if (failed.TransactionEnded)
            {
                transactionEnded(session);
                return problem;
            }

            if (!undo) return problem;

            string? failure;
            try
            {
                var undone = await RunAsync(dialect.RollBackToSavepoint(EditsSavepoint));
                if (undone.TransactionEnded) transactionEnded(session);
                failure = undone.Error;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to undo edits in transaction {TransactionId}", transaction.Id);
                failure = ex.Message;
            }

            return failure == null
                ? $"{problem} None of the changes were kept, and the transaction is still open."
                : $"{problem} Undoing the changes also failed: {failure} Roll back the transaction to undo them.";
        }
    }

    /// <summary>
    /// Commits the tab's open transaction. On failure the transaction stays open in the tab so the
    /// user can still roll it back, and the error is shown as a notification.
    /// </summary>
    public async Task<bool> CommitTransactionAsync(QueryModel query)
    {
        if (query.Transaction is not { Status: TransactionStatus.Active } wanted) return false;
        if (await IsStillRunningAsync(query)) return false;

        TransactionSession? session;
        TransactionInfo finished;
        string? failure = null;
        using (await SessionOf(query).TakeTurnAsync(CancellationToken.None))
        {
            if (query.Transaction is not { Status: TransactionStatus.Active } transaction || transaction.Id != wanted.Id) return false;

            finished = transaction;
            session = FindSession(query, transaction);
            if (session == null)
            {
                failure = "Commit failed: the connection for this transaction no longer exists.";
            }
            else
            {
                try
                {
                    await session.Provider.CommitTransactionAsync(session.ConnectionString, transaction.Id);
                    ForgetTransaction(query);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to commit transaction {TransactionId}", transaction.Id);
                    failure = $"Commit failed: {ex.Message}{Environment.NewLine}Use Rollback to close the transaction.";
                }
            }
        }

        if (failure != null)
        {
            await _messageBus.PublishAsync(new AddNotification(failure, Severity.Error));
            return false;
        }

        await PublishFinishedAsync(query, session!.ConnectionId, finished.WithStatus(TransactionStatus.Committed), committed: true);
        await _messageBus.PublishAsync(new AddNotification("Transaction committed", Severity.Success));
        return true;
    }

    /// <summary>
    /// Rolls back the tab's open transaction. Providers release the underlying session even when
    /// ROLLBACK itself fails, so the tab is always cleared and any error is shown as a notification.
    /// </summary>
    public async Task RollbackTransactionAsync(QueryModel query, string successMessage = "Transaction rolled back")
    {
        if (query.Transaction is not { Status: TransactionStatus.Active } wanted) return;
        if (await IsStillRunningAsync(query)) return;

        (Guid ConnectionId, TransactionInfo Finished, string? Failure) end;
        using (await SessionOf(query).TakeTurnAsync(CancellationToken.None))
        {
            if (query.Transaction is not { Status: TransactionStatus.Active } transaction || transaction.Id != wanted.Id) return;
            end = await RollBackAsync(query, transaction);
        }

        await ReportRollbackAsync(query, end, successMessage);
    }

    // Waiting instead would end the transaction with changes the user has not seen the result of.
    private async Task<bool> IsStillRunningAsync(QueryModel query)
    {
        if (!query.IsExecuting) return false;

        await _messageBus.PublishAsync(new AddNotification(
            "Wait for the running statement to finish, or cancel it, then end the transaction.", Severity.Info));
        return true;
    }

    /// <summary>
    /// Ends a closed tab's work: nothing starts on its session any more, and its open transaction is rolled back.
    /// </summary>
    public async Task CloseTabAsync(QueryModel query, string rolledBackMessage)
    {
        SessionOf(query).Close();
        await AbandonTransactionAsync(query, rolledBackMessage);
    }

    // Some drivers don't answer a cancel, and closing a tab must not wait for their statement.
    private static readonly TimeSpan CancelPatience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Rolls back the open transaction of a tab or connection that is going away, after which nobody could end it. Its
    /// running statement is stopped first.
    /// </summary>
    private async Task AbandonTransactionAsync(QueryModel query, string successMessage)
    {
        if (!query.HasOpenTransaction && !query.UseTransaction) return;

        var tabSession = SessionOf(query);
        await tabSession.CancelRunsAsync();

        (Guid ConnectionId, TransactionInfo Finished, string? Failure) end;
        using (await tabSession.TakeLastTurnAsync(CancelPatience))
        {
            if (query.Transaction is not { Status: TransactionStatus.Active } transaction) return;
            end = await RollBackAsync(query, transaction);
        }

        await ReportRollbackAsync(query, end, successMessage);
    }

    // Only for a caller that has its turn on the tab's session.
    private async Task<(Guid ConnectionId, TransactionInfo Finished, string? Failure)> RollBackAsync(QueryModel query, TransactionInfo transaction)
    {
        var session = FindSession(query, transaction);
        string? failure = null;
        if (session == null)
        {
            failure = "the connection for this transaction no longer exists.";
        }
        else
        {
            try
            {
                await session.Provider.RollbackTransactionAsync(session.ConnectionString, transaction.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to roll back transaction {TransactionId}", transaction.Id);
                failure = ex.Message;
            }
        }

        ForgetTransaction(query);
        return (session?.ConnectionId ?? Guid.Empty, transaction, failure);
    }

    private async Task ReportRollbackAsync(
        QueryModel query, (Guid ConnectionId, TransactionInfo Finished, string? Failure) end, string successMessage)
    {
        await PublishFinishedAsync(query, end.ConnectionId, end.Finished.WithStatus(TransactionStatus.RolledBack), committed: false);
        await _messageBus.PublishAsync(end.Failure == null
            ? new AddNotification(successMessage, Severity.Info)
            : new AddNotification($"Rollback reported an error: {end.Failure}", Severity.Warning));
    }

    /// <summary>
    /// The server ended the tab's transaction by itself, so there is nothing left to commit or roll back.
    /// </summary>
    /// <param name="result">What the statement that ended it returned, or null when its error is reported elsewhere.</param>
    private async Task ReportEndedTransactionAsync(QueryModel query, Guid connectionId, TransactionInfo transaction, QueryResult? result)
    {
        var outcomeUnknown = result is { Error: null };
        await PublishFinishedAsync(query, connectionId, transaction.WithStatus(TransactionStatus.RolledBack), committed: false, outcomeUnknown);
        await _messageBus.PublishAsync(new AddNotification(outcomeUnknown
            ? $"A statement in \"{query.Name}\" ended its transaction. Check your data to see whether its changes were kept."
            : $"The transaction in \"{query.Name}\" ended before you committed it. The result explains why.", Severity.Warning));
    }

    private TransactionInfo? ForgetTransaction(QueryModel query)
    {
        var transaction = query.Transaction;
        query.Transaction = null;
        if (transaction is { } ended) _openTransactions.TryRemove(ended.Id, out _);
        return transaction;
    }

    private async Task PublishFinishedAsync(
        QueryModel query, Guid connectionId, TransactionInfo finished, bool committed, bool outcomeUnknown = false)
    {
        await _messageBus.PublishAsync(new TransactionFinished(connectionId, query.Id, finished, committed) { IsOutcomeUnknown = outcomeUnknown });
        await NotifyQueryChanged();
    }

    private TabSession SessionOf(QueryModel query) => _tabSessions.GetOrAdd(query.Id, _ => new TabSession());

    /// <summary>
    /// Reconnects and lists the databases again. Databases that are still there keep their models, and whatever
    /// had been loaded for them is loaded again, so an expanded schema tree keeps its shape with current data.
    /// </summary>
    public async Task<ConnectionResult> RefreshDatabaseAsync(ConnectionModel connection)
    {
        // Logging in without the password would only fail, and servers can lock accounts after failed logins.
        if (connection.HealthStatus == ConnectionHealthStatus.NeedsPassword)
            return ConnectionResult.Failed(connection.LastError ?? PasswordNotStoredReason);

        var result = await TestConnectionAsync(connection.ConnectionString, connection.Type);
        ApplyConnectionResult(connection, result);
        OnConnectionStateChanged();

        if (result.Success)
        {
            foreach (var database in connection.Databases.ToList())
            {
                await RefreshSchemaAsync(connection, database);
            }
        }

        return result;
    }

    public void MarkHealthCheckStarted(ConnectionModel connection)
    {
        connection.HealthStatus = ConnectionHealthStatus.Checking;
        OnConnectionStateChanged();
    }

    public void ApplyHealthCheck(ConnectionModel connection, ConnectionHealthCheckResult result)
    {
        SetHealth(connection, result.IsHealthy, result.TimedOut, result.ErrorMessage, result.CheckTime);
        OnConnectionStateChanged();
    }

    public void RecordActivity(Guid connectionId)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == connectionId);
        if (connection != null)
        {
            connection.LastActivityTime = DateTime.UtcNow;
        }
    }

    private static void ApplyConnectionResult(ConnectionModel connection, ConnectionResult result)
    {
        if (result.Success)
        {
            var known = connection.Databases.DistinctBy(db => db.Name).ToDictionary(db => db.Name);
            connection.Databases = result.Databases
                .Select(name => known.GetValueOrDefault(name) ?? new DatabaseModel { Name = name })
                .ToList();
        }

        SetHealth(connection, result.Success, result.TimedOut, result.Error, DateTime.UtcNow);
    }

    private static void SetHealth(ConnectionModel connection, bool healthy, bool timedOut, string? error, DateTime checkedAt)
    {
        connection.Active = healthy;
        connection.LastError = healthy ? null : error;
        connection.LastHealthCheckTime = checkedAt;
        connection.HealthStatus = healthy
            ? ConnectionHealthStatus.Healthy
            : timedOut ? ConnectionHealthStatus.Timeout : ConnectionHealthStatus.Unhealthy;
    }

    public bool SupportsIndexes(DatabaseType type) => _providerFactory.GetProvider(type) is IDatabaseIndexProvider;

    public bool SupportsRoutines(DatabaseType type) => _providerFactory.GetProvider(type) is IDatabaseRoutineProvider;

    public bool SupportsViews(DatabaseType type) => _providerFactory.GetProvider(type) is IDatabaseViewProvider;

    public bool SupportsEstimatedPlan(DatabaseType type) => _providerFactory.GetProvider(type) is IEstimatedQueryPlanProvider;

    public bool SupportsActualPlan(DatabaseType type) => _providerFactory.GetProvider(type) is IActualQueryPlanProvider;

    public bool SupportsCreatingTables(DatabaseType type) => _providerFactory.GetProvider(type) is ISqlDialectProvider;

    public bool SupportsCreatingDatabases(DatabaseType type) => _providerFactory.GetProvider(type) is IDatabaseCreationProvider;

    // Every schema load below records a failure on the model instead of throwing: callers range from the
    // schema tree to autocomplete, and each decides whether a failure matters to it by reading the state.

    public Task<SchemaLoadState> LoadTablesAsync(ConnectionModel connection, DatabaseModel database) =>
        database.TablesState.IsLoaded ? Task.FromResult(database.TablesState) : FetchTablesAsync(connection, database);

    public Task<SchemaLoadState> LoadIndexesAsync(ConnectionModel connection, DatabaseModel database) =>
        database.IndexesState.IsLoaded ? Task.FromResult(database.IndexesState) : FetchIndexesAsync(connection, database);

    public Task<SchemaLoadState> LoadViewsAsync(ConnectionModel connection, DatabaseModel database) =>
        database.ViewsState.IsLoaded ? Task.FromResult(database.ViewsState) : FetchViewsAsync(connection, database);

    public Task<SchemaLoadState> LoadRoutinesAsync(ConnectionModel connection, DatabaseModel database) =>
        database.RoutinesState.IsLoaded ? Task.FromResult(database.RoutinesState) : FetchRoutinesAsync(connection, database);

    public Task<SchemaLoadState> LoadColumnsAsync(ConnectionModel connection, DatabaseModel database, string schema, string table) =>
        database.LoadedColumnTables.Contains(new TableInfo(schema, table).DisplayName)
            ? Task.FromResult(SchemaLoadState.Loaded)
            : FetchColumnsAsync(connection, database, new TableInfo(schema, table));

    /// <summary>
    /// Which table a name in the tab's SQL means. Where the same name can exist in several schemas the server decides,
    /// asked on the tab's own session because its search path applies there.
    /// </summary>
    /// <returns>The table, or null when there is none by that name; and why it could not be looked up, if it couldn't.</returns>
    public async Task<(TableInfo? Table, string? Error)> FindTableAsync(QueryModel query, EditableQueryTarget target)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == query.ConnectionId);
        if (connection == null) return (null, "The connection no longer exists.");

        var provider = GetProvider(connection.Type);
        if ((provider as ISqlDialectProvider)?.Dialect.FindTable(target.Name) is not { } sql)
        {
            var database = connection.Databases.FirstOrDefault(d => d.Name == query.DatabaseName);
            if (database == null) return (null, "The database is not listed.");

            var state = await LoadTablesAsync(connection, database);
            return state.IsFailed ? (null, state.Error) : (FindListedTable(database, target), null);
        }

        QueryResult result;
        TransactionInfo? ended = null;
        try
        {
            using var turn = await SessionOf(query).TakeTurnAsync(CancellationToken.None);
            if (query.Transaction is { Status: TransactionStatus.Active } transaction && FindSession(query, transaction) is { } session)
            {
                result = await session.Provider.ExecuteInTransactionAsync(session.ConnectionString, sql, transaction.Id, CancellationToken.None);
                if (result.TransactionEnded) ended = ForgetTransaction(query);
            }
            else
            {
                result = await provider.ExecuteQueryAsync(
                    provider.UpdateConnectionString(connection.ConnectionString, query.DatabaseName), sql, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look up table {Table}", target.Name);
            return (null, ex.Message);
        }

        if (ended is { } lost) await ReportEndedTransactionAsync(query, connection.Id, lost, result);
        if (!result.Success) return (null, result.Error);

        return result.Rows.FirstOrDefault() is { } row
            ? (new TableInfo($"{row["schema_name"]}", $"{row["table_name"]}"), null)
            : (null, null);
    }

    // Names can differ only by case, so an exact match wins over the engine's usual case-insensitive one.
    private static TableInfo? FindListedTable(DatabaseModel database, EditableQueryTarget target)
    {
        return Find(StringComparison.Ordinal) ?? Find(StringComparison.OrdinalIgnoreCase);

        TableInfo? Find(StringComparison comparison) => database.Tables.FirstOrDefault(t =>
            t.Name.Equals(target.Table, comparison)
            && (string.IsNullOrEmpty(target.Schema) || t.Schema.Equals(target.Schema, comparison)));
    }

    /// <summary>
    /// A table's columns, foreign keys included, loaded first when they are not yet. Null when the database is not
    /// listed or the columns could not be read, which the load has already recorded for the schema tree.
    /// </summary>
    public async Task<IReadOnlyList<ColumnInfo>?> GetTableColumnsAsync(ConnectionModel connection, string databaseName, string schema, string table)
    {
        var database = connection.Databases.FirstOrDefault(d => d.Name == databaseName);
        if (database == null)
        {
            return null;
        }

        var state = await LoadColumnsAsync(connection, database, schema, table);
        return state.IsLoaded ? database.TableColumns.GetValueOrDefault(new TableInfo(schema, table).DisplayName) : null;
    }

    /// <summary>
    /// Loads again every part of the database's schema that was loaded or failed to load, and forgets the
    /// columns of tables that no longer exist. Parts nobody asked for stay unloaded.
    /// </summary>
    public async Task RefreshSchemaAsync(ConnectionModel connection, DatabaseModel database)
    {
        var columnTables = database.LoadedColumnTables.Concat(database.ColumnStates.Keys).Distinct().ToList();

        if (database.TablesState.Status != SchemaLoadStatus.NotLoaded)
        {
            await FetchTablesAsync(connection, database);
        }

        if (database.ViewsState.Status != SchemaLoadStatus.NotLoaded)
        {
            await FetchViewsAsync(connection, database);
        }

        // Views keep their columns in the same place as tables, so a column load is kept while either lists it.
        var tables = (database.TablesState.IsLoaded ? database.Tables : [])
            .Concat(database.ViewsState.IsLoaded ? database.Views : [])
            .DistinctBy(t => t.DisplayName)
            .ToDictionary(t => t.DisplayName);

        // Sequential on purpose: the loads share the model's collections, and a refresh only reloads what
        // the user has open.
        var forgotColumns = false;
        foreach (var key in columnTables)
        {
            if (tables.TryGetValue(key, out var table))
            {
                await FetchColumnsAsync(connection, database, table);
            }
            else
            {
                ForgetColumns(database, key);
                forgotColumns = true;
            }
        }

        if (database.IndexesState.Status != SchemaLoadStatus.NotLoaded)
        {
            await FetchIndexesAsync(connection, database);
        }

        if (database.RoutinesState.Status != SchemaLoadStatus.NotLoaded)
        {
            await FetchRoutinesAsync(connection, database);
        }

        if (forgotColumns)
        {
            OnConnectionStateChanged();
        }
    }

    /// <summary>
    /// Brings the schema up to date after a statement that changed it ran on the connection. A change to the
    /// databases lists them again; anything else reloads what was loaded for the database it ran against.
    /// </summary>
    public async Task RefreshAfterSchemaChangeAsync(Guid connectionId, string? databaseName, bool databasesChanged)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == connectionId);
        if (connection == null) return;

        if (databasesChanged)
        {
            await RefreshDatabaseAsync(connection);
            return;
        }

        var database = connection.Databases.FirstOrDefault(d => d.Name == databaseName);
        if (database != null)
        {
            await RefreshSchemaAsync(connection, database);
        }
    }

    /// <summary>
    /// Counts the rows of the database's listed tables again after a statement changed its rows. Only exact
    /// counts are worth it: an estimate comes from statistics the engine updates on its own schedule, which one
    /// statement rarely moves. The tables stay listed while they are counted, and nothing else is reloaded, so the
    /// tree neither flickers nor loses what the user had open.
    /// </summary>
    public async Task RefreshRowCountsAsync(Guid connectionId, string? databaseName)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == connectionId);
        var database = connection?.Databases.FirstOrDefault(d => d.Name == databaseName);
        if (connection == null || database is not { TablesState.IsLoaded: true }
            || !database.Tables.Any(t => t.RowCount is { IsEstimate: false }))
            return;

        Dictionary<string, TableRowCount?> counts;
        try
        {
            var connectionString = GetProvider(connection.Type).UpdateConnectionString(connection.ConnectionString, database.Name);
            var tables = await _connectionService.GetTablesAsync(connectionString, database.Name, connection.Type);
            counts = tables.DistinctBy(t => t.DisplayName).ToDictionary(t => t.DisplayName, t => t.RowCount);
        }
        catch (Exception ex)
        {
            // The counts it had are still the best it can show, so a failure here is not worth marking the tables failed.
            _logger.LogWarning(ex, "Could not count the rows of the tables in database {Database}", database.Name);
            return;
        }

        database.Tables = database.Tables
            .Select(t => counts.TryGetValue(t.DisplayName, out var count) ? t with { RowCount = count } : t)
            .ToList();
        OnConnectionStateChanged();
    }

    private async Task<SchemaLoadState> FetchTablesAsync(ConnectionModel connection, DatabaseModel database)
    {
        database.TablesState = SchemaLoadState.Loading;

        try
        {
            var connectionString = GetProvider(connection.Type).UpdateConnectionString(connection.ConnectionString, database.Name);
            database.Tables = await _connectionService.GetTablesAsync(connectionString, database.Name, connection.Type);
            database.TablesState = SchemaLoadState.Loaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the tables of database {Database}", database.Name);
            database.TablesState = SchemaLoadFailure(ex);
        }

        OnConnectionStateChanged();
        return database.TablesState;
    }

    private async Task<SchemaLoadState> FetchColumnsAsync(ConnectionModel connection, DatabaseModel database, TableInfo table)
    {
        var key = table.DisplayName;
        database.ColumnStates[key] = SchemaLoadState.Loading;

        try
        {
            var provider = GetProvider(connection.Type);
            var connectionString = provider.UpdateConnectionString(connection.ConnectionString, database.Name);
            var columns = await provider.GetColumnsAsync(connectionString, database.Name, table.Schema, table.Name);

            database.TableColumns[key] = columns;
            database.LoadedColumnTables.Add(key);
            database.ColumnStates.Remove(key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the columns of table {Table} in database {Database}", key, database.Name);
            ForgetColumns(database, key);
            database.ColumnStates[key] = SchemaLoadFailure(ex);
        }

        OnConnectionStateChanged();
        return database.ColumnsState(key);
    }

    // The tree has one row for the message, and errors thrown across JS interop append the JavaScript stack
    // after the first line. The full exception is still logged.
    private static SchemaLoadState SchemaLoadFailure(Exception ex)
    {
        var firstLine = ex.Message.Split('\n', 2)[0].Trim();
        return SchemaLoadState.Failed(string.IsNullOrEmpty(firstLine) ? ex.GetType().Name : firstLine);
    }

    private static void ForgetColumns(DatabaseModel database, string key)
    {
        database.TableColumns.Remove(key);
        database.LoadedColumnTables.Remove(key);
        database.ColumnStates.Remove(key);
    }

    private async Task<SchemaLoadState> FetchIndexesAsync(ConnectionModel connection, DatabaseModel database)
    {
        var provider = GetProvider(connection.Type);
        if (provider is not IDatabaseIndexProvider indexProvider)
        {
            // An engine without index metadata has none to show, which is a finished load and not a failure.
            database.IndexesState = SchemaLoadState.Loaded;
            OnConnectionStateChanged();
            return database.IndexesState;
        }

        database.IndexesState = SchemaLoadState.Loading;

        try
        {
            var connectionString = provider.UpdateConnectionString(connection.ConnectionString, database.Name);
            database.Indexes = await indexProvider.GetIndexesAsync(connectionString, database.Name);
            database.IndexesState = SchemaLoadState.Loaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the indexes of database {Database}", database.Name);
            database.IndexesState = SchemaLoadFailure(ex);
        }

        OnConnectionStateChanged();
        return database.IndexesState;
    }

    private async Task<SchemaLoadState> FetchViewsAsync(ConnectionModel connection, DatabaseModel database)
    {
        var provider = GetProvider(connection.Type);
        if (provider is not IDatabaseViewProvider viewProvider)
        {
            database.ViewsState = SchemaLoadState.Loaded;
            OnConnectionStateChanged();
            return database.ViewsState;
        }

        database.ViewsState = SchemaLoadState.Loading;

        try
        {
            var connectionString = provider.UpdateConnectionString(connection.ConnectionString, database.Name);
            database.Views = await viewProvider.GetViewsAsync(connectionString, database.Name);
            database.ViewsState = SchemaLoadState.Loaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the views of database {Database}", database.Name);
            database.ViewsState = SchemaLoadFailure(ex);
        }

        OnConnectionStateChanged();
        return database.ViewsState;
    }

    private async Task<SchemaLoadState> FetchRoutinesAsync(ConnectionModel connection, DatabaseModel database)
    {
        var provider = GetProvider(connection.Type);
        if (provider is not IDatabaseRoutineProvider routineProvider)
        {
            database.RoutinesState = SchemaLoadState.Loaded;
            OnConnectionStateChanged();
            return database.RoutinesState;
        }

        database.RoutinesState = SchemaLoadState.Loading;

        try
        {
            var connectionString = provider.UpdateConnectionString(connection.ConnectionString, database.Name);
            database.Routines = await routineProvider.GetRoutinesAsync(connectionString, database.Name);
            database.RoutinesState = SchemaLoadState.Loaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the functions of database {Database}", database.Name);
            database.RoutinesState = SchemaLoadFailure(ex);
        }

        OnConnectionStateChanged();
        return database.RoutinesState;
    }

    public async Task RemoveConnection(Guid id)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == id);
        if (connection == null) return;

        // Off the list first, so that no tab opens another transaction on it.
        Connections.Remove(connection);

        // Once the connection is gone its tabs offer no way to end them, and they would keep their locks.
        foreach (var session in _openTransactions.Values.Where(session => session.ConnectionId == id).ToList())
        {
            await AbandonTransactionAsync(session.Query,
                $"The open transaction in \"{session.Query.Name}\" was rolled back because its connection was deleted.");
        }

        await _connectionService.RemoveConnection(id);
        await ForgetPasswordAsync(connection);
        OnConnectionStateChanged();
        await _messageBus.PublishAsync(new ConnectionRemoved(id));
    }

    /// <summary>
    /// Saves the edited settings and reconnects with them. The edit is kept even when the server is
    /// unreachable, so the result only reports whether the reconnect worked.
    /// </summary>
    public async Task<ConnectionResult> UpdateConnection(Guid id, ConnectionModel updated, PasswordChoice passwordChoice)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == id);
        if (connection == null) return ConnectionResult.Failed("The connection no longer exists.");

        var previousPassword = ConnectionPasswords.GetPassword(connection.Type, connection.ConnectionString);

        // A connection waiting for its password opens in the dialog with the field blank, so a blank password there
        // means it wasn't entered, not that there is none. Treating it as none would forget where the password is
        // stored and log in without one.
        var stillWaiting = connection.UsesPassword && previousPassword == null
            && ConnectionPasswords.GetPassword(connection.Type, updated.ConnectionString) == null
            && !ConnectionStringComposer.UsesWindowsAuth(connection.Type, updated.ConnectionString);

        connection.Name = updated.Name;
        connection.ConnectionString = updated.ConnectionString;
        connection.Databases = [];

        if (stillWaiting)
            return await KeepWaitingForPasswordAsync(connection, passwordChoice);

        var result = await TestConnectionAsync(connection.ConnectionString, connection.Type);
        ApplyConnectionResult(connection, result);

        await KeepPasswordAsync(connection, passwordChoice, previousPassword);
        await _connectionService.UpdateConnection(connection);
        OnConnectionStateChanged();

        return result;
    }

    private async Task<ConnectionResult> KeepWaitingForPasswordAsync(ConnectionModel connection, PasswordChoice passwordChoice)
    {
        if (passwordChoice == PasswordChoice.DontStore && connection.PasswordStore != null)
        {
            await ForgetPasswordAsync(connection);
            connection.LastError = PasswordNotStoredReason;
        }

        connection.Active = false;
        connection.HealthStatus = ConnectionHealthStatus.NeedsPassword;
        connection.LastError ??= PasswordNotStoredReason;

        await _connectionService.UpdateConnection(connection);
        OnConnectionStateChanged();

        return ConnectionResult.Failed(connection.LastError);
    }

    /// <summary>
    /// Changes only the connection's name, so the saved connection string and the open connection stay as they are.
    /// </summary>
    public async Task RenameConnectionAsync(Guid id, string name)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == id);
        var trimmed = name.Trim();
        if (connection == null || trimmed.Length == 0 || trimmed == connection.Name) return;

        connection.Name = trimmed;
        await _connectionService.UpdateConnection(connection);
        OnConnectionStateChanged();
    }

    /// <summary>
    /// Connects a connection that is waiting for its password. The password is kept in the running connection
    /// string, so with Don't store it lasts until Aion quits. A rejected password leaves the connection waiting.
    /// </summary>
    public async Task<ConnectionResult> ConnectWithPasswordAsync(Guid id, string password, PasswordChoice passwordChoice)
    {
        var connection = Connections.FirstOrDefault(c => c.Id == id);
        if (connection == null) return ConnectionResult.Failed("The connection no longer exists.");

        var connectionString = ConnectionPasswords.WithPassword(connection.Type, connection.ConnectionString, password);
        var result = await TestConnectionAsync(connectionString, connection.Type);
        if (!result.Success)
            return result;

        var previousStore = connection.PasswordStore;
        connection.ConnectionString = connectionString;
        ApplyConnectionResult(connection, result);

        await KeepPasswordAsync(connection, passwordChoice, previousPassword: null);
        if (connection.PasswordStore != previousStore)
        {
            await _connectionService.UpdateConnection(connection);
        }

        OnConnectionStateChanged();
        return result;
    }

    /// <summary>
    /// Puts a saved connection's password back into its connection string from the store it was saved to. When
    /// there is none to read, the connection waits for one instead of trying to log in without it.
    /// </summary>
    private async Task LoadPasswordAsync(ConnectionModel connection)
    {
        if (!connection.UsesPassword || ConnectionPasswords.GetPassword(connection.Type, connection.ConnectionString) != null)
            return;

        var lookup = connection.PasswordStore is { } store
            ? await _secretStore.GetPasswordAsync(store, connection.Id)
            : SecretLookup.NotFound(PasswordNotStoredReason);

        if (lookup.IsFound)
        {
            connection.ConnectionString = ConnectionPasswords.WithPassword(connection.Type, connection.ConnectionString, lookup.Password!);
            return;
        }

        connection.Active = false;
        connection.HealthStatus = ConnectionHealthStatus.NeedsPassword;
        connection.LastError = lookup.Reason ?? PasswordNotStoredReason;
    }

    /// <summary>
    /// Stores the connection's password in the active store, or forgets any stored copy, as the user chose.
    /// A failed store never loses the connection; it is kept and the user is warned.
    /// </summary>
    private async Task KeepPasswordAsync(ConnectionModel connection, PasswordChoice choice, string? previousPassword)
    {
        var password = ConnectionPasswords.GetPassword(connection.Type, connection.ConnectionString);
        connection.UsesPassword = password != null;

        if (password == null || choice == PasswordChoice.DontStore)
        {
            await ForgetPasswordAsync(connection);
            return;
        }

        var previousStore = connection.PasswordStore;
        var alreadyStored = previousStore != null && password == previousPassword;

        // Writing it again would only cost another keychain or 1Password prompt.
        if (alreadyStored && previousStore == _secretStore.ActiveStoreName)
            return;

        var stored = await _secretStore.SavePasswordAsync(connection.Id, password, previousStore);
        if (stored.Success)
        {
            connection.PasswordStore = stored.Store;
            return;
        }

        var failure = EndSentence(stored.Store == null
            ? $"Aion couldn't store the password: {stored.Error}"
            : $"Aion couldn't store the password in {stored.Store}: {stored.Error}");

        if (alreadyStored)
        {
            // The copy it already had is still the right password, so it stays in use rather than being asked for.
            await _messageBus.PublishAsync(new AddNotification($"{failure} It stays in {previousStore}.", Severity.Warning));
            return;
        }

        // Any copy stored before holds an old password now.
        await ForgetPasswordAsync(connection);
        await _messageBus.PublishAsync(new AddNotification(failure, Severity.Warning));
    }

    private async Task ForgetPasswordAsync(ConnectionModel connection)
    {
        if (connection.PasswordStore is not { } store)
            return;

        connection.PasswordStore = null;
        await _secretStore.DeletePasswordAsync(store, connection.Id);
    }

    private static string EndSentence(string text) => text.EndsWith('.') ? text : text + ".";

    public IDatabaseProvider GetProvider(DatabaseType type) => _providerFactory.GetProvider(type);
}