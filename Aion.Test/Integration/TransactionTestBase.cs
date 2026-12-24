using Aion.Contracts.Database;
using Aion.Contracts.Queries;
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
    protected string Table { get; } = $"t{Guid.NewGuid():N}";

    protected async Task<TransactionInfo> BeginWithTwoRowsAsync()
    {
        await RunAsync($"CREATE TABLE {Table} (id int NOT NULL PRIMARY KEY, name varchar(50))");
        await RunAsync($"INSERT INTO {Table} (id, name) VALUES (1, 'one'), (2, 'two')");
        return await Provider.BeginTransactionAsync(ConnectionString);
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
}
