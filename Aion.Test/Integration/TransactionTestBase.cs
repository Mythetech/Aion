using Aion.Components.Connections;
using Aion.Components.Querying;
using Aion.Contracts.Connections;
using Aion.Contracts.Database;
using Aion.Contracts.Queries;
using Aion.Test.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Mythetech.Framework.Infrastructure.MessageBus;
using NSubstitute;
using Shouldly;

namespace Aion.Test.Integration;

/// <summary>
/// What a tab's transaction must do on every server, whatever is run inside it: it is either open, or the tab is
/// told that it is not, and nothing run in it commits behind the tab's back.
/// </summary>
public abstract class TransactionTestBase(IDatabaseProvider provider, string connectionString)
{
    protected IDatabaseProvider Provider { get; } = provider;
    protected string ConnectionString { get; } = connectionString;
    protected abstract string DatabaseName { get; }
    protected abstract string StatementThatRunsForAMinute { get; }
    protected string Table { get; } = $"t{Guid.NewGuid():N}";

    protected async Task<TransactionInfo> BeginWithTwoRowsAsync()
    {
        await CreateTableWithTwoRowsAsync();
        return await Provider.BeginTransactionAsync(ConnectionString);
    }

    private async Task CreateTableWithTwoRowsAsync()
    {
        await RunAsync($"CREATE TABLE {Table} (id int NOT NULL PRIMARY KEY, name varchar(50))");
        await RunAsync($"INSERT INTO {Table} (id, name) VALUES (1, 'one'), (2, 'two')");
    }

    protected async Task<QueryResult> RunAsync(string sql)
    {
        var result = await Provider.ExecuteQueryAsync(ConnectionString, sql, CancellationToken.None);
        result.Error.ShouldBeNull(sql);
        return result;
    }

    protected Task<QueryResult> RunInAsync(TransactionInfo transaction, string sql) =>
        Provider.ExecuteInTransactionAsync(ConnectionString, sql, transaction.Id, CancellationToken.None);

    protected async Task<int> CountAsync() =>
        Convert.ToInt32((await RunAsync($"SELECT COUNT(*) AS n FROM {Table}")).Rows.Single()["n"]);

    protected async Task AssertRefusedAsync(string sql, string reason = "Commit and Rollback buttons")
    {
        var transaction = await BeginWithTwoRowsAsync();
        (await RunInAsync(transaction, $"INSERT INTO {Table} (id, name) VALUES (3, 'three')")).Error.ShouldBeNull();

        var refused = await RunInAsync(transaction, sql);

        refused.Error.ShouldNotBeNull().ShouldContain(reason);
        refused.TransactionEnded.ShouldBeFalse();
        (await RunInAsync(transaction, $"DELETE FROM {Table}")).RowsAffected.ShouldBe(3);
        await Provider.RollbackTransactionAsync(ConnectionString, transaction.Id);
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public Task TypedCommit_IsRefusedAndTheTransactionStaysOpen() => AssertRefusedAsync("COMMIT");

    [Fact]
    public Task TypedRollback_IsRefusedAndTheTransactionStaysOpen() => AssertRefusedAsync("/* undo */ rollback;");

    [Fact]
    public Task TypedCommitBeforeAnotherStatement_RunsNeither() => AssertRefusedAsync($"COMMIT; DELETE FROM {Table} WHERE id = 1;");

    [Fact]
    public async Task CommitInATextValue_Runs()
    {
        var transaction = await BeginWithTwoRowsAsync();

        var result = await RunInAsync(transaction, $"UPDATE {Table} SET name = 'commit rollback' WHERE id = 1 -- commit");

        result.Error.ShouldBeNull();
        await Provider.CommitTransactionAsync(ConnectionString, transaction.Id);
        (await RunAsync($"SELECT name FROM {Table} WHERE id = 1")).Rows.Single()["name"].ShouldBe("commit rollback");
    }

    [Fact]
    public async Task DuplicateKey_DoesNotReportTheTransactionAsEnded()
    {
        var transaction = await BeginWithTwoRowsAsync();

        var failed = await RunInAsync(transaction, $"INSERT INTO {Table} (id, name) VALUES (1, 'again')");

        failed.Error.ShouldNotBeNull();
        failed.TransactionEnded.ShouldBeFalse();
        await Provider.RollbackTransactionAsync(ConnectionString, transaction.Id);
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task GridEdits_JoinTheOpenTransaction_AndAFailedOneUndoesOnlyTheEdits()
    {
        // Arrange
        await CreateTableWithTwoRowsAsync();
        var (state, tab) = OpenTab();
        (await state.ExecuteQueryAsync(tab, $"INSERT INTO {Table} (id, name) VALUES (3, 'typed')", CancellationToken.None)).Error.ShouldBeNull();

        // Act
        var (_, kept) = await state.ExecuteEditsInTransactionAsync(tab, tab.ConnectionId, DatabaseName, [$"UPDATE {Table} SET name = 'edited; &amp; kept' WHERE id = 1"], (_, result) => result.Error);
        var (_, failed) = await state.ExecuteEditsInTransactionAsync(tab, tab.ConnectionId, DatabaseName,
            [$"DELETE FROM {Table} WHERE id = 1", $"INSERT INTO {Table} (id, name) VALUES (2, 'again')"], (_, result) => result.Error);

        // Assert
        kept.ShouldBeNull();
        failed.ShouldNotBeNull().ShouldEndWith("None of the changes were kept, and the transaction is still open.");
        (await state.CommitTransactionAsync(tab)).ShouldBeTrue();
        (await RunAsync($"SELECT name FROM {Table} ORDER BY id")).Rows.Select(row => row["name"]).ShouldBe(["edited; &amp; kept", "two", "typed"]);
    }

    [Fact]
    public async Task DeletingTheConnection_RollsBackItsTransactionAndFreesItsLocks()
    {
        // Arrange
        await CreateTableWithTwoRowsAsync();
        var (state, tab) = OpenTab();
        (await state.ExecuteQueryAsync(tab, $"DELETE FROM {Table} WHERE id = 1", CancellationToken.None)).Error.ShouldBeNull();

        // Act
        await state.RemoveConnection(tab.ConnectionId!.Value);

        // Assert
        tab.HasOpenTransaction.ShouldBeFalse();
        using var lockTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var update = await Provider.ExecuteQueryAsync(ConnectionString, $"UPDATE {Table} SET name = 'free' WHERE id = 1", lockTimeout.Token);
        update.Error.ShouldBeNull();
        update.RowsAffected.ShouldBe(1);
    }

    [Fact]
    public async Task ClosingATab_StopsItsLongStatementAndFreesItsLocks()
    {
        // Arrange
        await CreateTableWithTwoRowsAsync();
        var (state, tab) = OpenTab();
        (await state.ExecuteQueryAsync(tab, $"DELETE FROM {Table} WHERE id = 1", CancellationToken.None)).Error.ShouldBeNull();
        var running = state.ExecuteQueryAsync(tab, StatementThatRunsForAMinute, CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(1));

        // Act
        await state.CloseTabAsync(tab, "closed");
        await running.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        (await CountAsync()).ShouldBe(2);
    }

    private (ConnectionState State, QueryModel Tab) OpenTab()
    {
        var factory = Substitute.For<IDatabaseProviderFactory>();
        factory.GetProvider(Provider.DatabaseType).Returns(Provider);
        var connection = new ConnectionModel { Name = "test", ConnectionString = ConnectionString, Type = Provider.DatabaseType };
        var state = new ConnectionState(Substitute.For<IConnectionService>(), factory, Substitute.For<IMessageBus>(),
            NullLogger<ConnectionState>.Instance, new ConnectionSecretStoreFake()) { Connections = [connection] };
        return (state, new QueryModel { ConnectionId = connection.Id, DatabaseName = DatabaseName, UseTransaction = true });
    }
}
