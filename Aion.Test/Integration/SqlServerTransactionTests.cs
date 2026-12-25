using Aion.Core.Database.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Testcontainers.MsSql;

namespace Aion.Test.Integration;

public sealed class SqlServerContainerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder()
        .WithImage("mcr.microsoft.com/mssql/server:2022-latest")
        .WithPassword("Strong_Password_123!")
        .WithEnvironment("ACCEPT_EULA", "Y")
        .WithAutoRemove(true)
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await SqlServerReadiness.WaitForLoginAsync(new SqlServerProvider(NullLogger<SqlServerProvider>.Instance), ConnectionString);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

public class SqlServerTransactionTests(SqlServerContainerFixture server)
    : TransactionTestBase(new SqlServerProvider(NullLogger<SqlServerProvider>.Instance), server.ConnectionString),
        IClassFixture<SqlServerContainerFixture>
{
    protected override string DatabaseName => "master";
    protected override string StatementThatRunsForAMinute => "WAITFOR DELAY '00:01:00'";

    [Fact]
    public async Task ErrorThatEndsTheTransaction_IsReported_AndLaterStatementsDoNotRun()
    {
        var transaction = await BeginWithTwoRowsAsync();
        await RunInAsync(transaction, $"DELETE FROM {Table} WHERE id = 1");

        var failed = await RunInAsync(transaction, $"SELECT * FROM {Table} WHERE name = 2");
        var later = await RunInAsync(transaction, $"DELETE FROM {Table}");

        failed.Error.ShouldNotBeNull().ShouldContain("rolled back the whole transaction");
        failed.TransactionEnded.ShouldBeTrue();
        later.Error.ShouldNotBeNull();
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task ProcedureThatRollsBack_IsReported_AndLaterStatementsDoNotRun()
    {
        var transaction = await BeginWithTwoRowsAsync();
        await RunAsync($"EXEC('CREATE PROCEDURE p_{Table} AS ROLLBACK TRANSACTION')");

        var ended = await RunInAsync(transaction, $"EXEC p_{Table}");
        var later = await RunInAsync(transaction, $"DELETE FROM {Table}");

        ended.TransactionEnded.ShouldBeTrue();
        later.Error.ShouldNotBeNull();
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task DynamicSqlThatCommits_IsReported_AndLaterStatementsDoNotRun()
    {
        var transaction = await BeginWithTwoRowsAsync();

        var ended = await RunInAsync(transaction, "EXEC('COM' + 'MIT')");
        var later = await RunInAsync(transaction, $"DELETE FROM {Table}");

        ended.TransactionEnded.ShouldBeTrue();
        later.Error.ShouldNotBeNull();
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task CancelledStatementThatEndsTheTransaction_IsReported()
    {
        var transaction = await BeginWithTwoRowsAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var cancelled = await Provider.ExecuteInTransactionAsync(ConnectionString,
            "SET XACT_ABORT ON; WAITFOR DELAY '00:00:30'", transaction.Id, cancellation.Token);

        cancelled.TransactionEnded.ShouldBeTrue($"Error: {cancelled.Error ?? "none"}, Cancelled: {cancelled.Cancelled}");
        cancelled.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task SessionKilledWhileRowsAreRead_IsReported_AndLaterStatementsDoNotRun()
    {
        var transaction = await BeginWithTwoRowsAsync();
        var session = (await RunInAsync(transaction, "SELECT @@SPID AS id")).Rows.Single()["id"];
        var reading = RunInAsync(transaction, "SELECT TOP 5000000 a.name FROM sys.all_objects a CROSS JOIN sys.all_objects b");
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        await RunAsync($"KILL {session}");
        var killed = await reading;
        var later = await RunInAsync(transaction, $"DELETE FROM {Table}");

        killed.TransactionEnded.ShouldBeTrue($"Error: {killed.Error ?? "none"}");
        later.Error.ShouldNotBeNull();
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task NestedTransactionThatCommits_LeavesTheOuterOneOpen()
    {
        var transaction = await BeginWithTwoRowsAsync();

        var nested = await RunInAsync(transaction, $"BEGIN TRAN; DELETE FROM {Table} WHERE id = 1; COMMIT TRAN;");

        nested.Error.ShouldBeNull();
        nested.TransactionEnded.ShouldBeFalse();
        await Provider.RollbackTransactionAsync(ConnectionString, transaction.Id);
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public Task NestedTransactionLeftOpen_IsRefused() =>
        AssertRefusedAsync($"BEGIN TRAN DELETE FROM {Table} WHERE id = 1", "nested transaction");

    [Fact]
    public async Task NestedTransactionLeftOpenByDynamicSql_CommitNeverReportsLostWorkAsSaved()
    {
        var transaction = await BeginWithTwoRowsAsync();
        await RunInAsync(transaction, "EXEC('BEGIN TRAN')");
        await RunInAsync(transaction, $"DELETE FROM {Table} WHERE id = 1");

        await Provider.CommitTransactionAsync(ConnectionString, transaction.Id);

        (await CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task CommitWhileAStatementIsRunning_FailsAndLeavesTheTransactionToCommitLater()
    {
        var transaction = await BeginWithTwoRowsAsync();
        await RunInAsync(transaction, $"DELETE FROM {Table} WHERE id = 1");
        var running = RunInAsync(transaction, "WAITFOR DELAY '00:00:02'");

        await Should.ThrowAsync<InvalidOperationException>(() => Provider.CommitTransactionAsync(ConnectionString, transaction.Id));

        (await running).Error.ShouldBeNull();
        await Provider.CommitTransactionAsync(ConnectionString, transaction.Id);
        (await CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Savepoints_KeepWorking()
    {
        var transaction = await BeginWithTwoRowsAsync();

        (await RunInAsync(transaction, "SAVE TRAN before_delete")).Error.ShouldBeNull();
        (await RunInAsync(transaction, $"DELETE FROM {Table}")).Error.ShouldBeNull();
        (await RunInAsync(transaction, "ROLLBACK TRAN before_delete")).Error.ShouldBeNull();

        await Provider.CommitTransactionAsync(ConnectionString, transaction.Id);
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task CommitAfterTheServerEndedTheTransaction_FailsInsteadOfReportingSuccess()
    {
        var transaction = await BeginWithTwoRowsAsync();
        await RunInAsync(transaction, $"SELECT * FROM {Table} WHERE name = 2");

        await Should.ThrowAsync<InvalidOperationException>(() => Provider.CommitTransactionAsync(ConnectionString, transaction.Id));
    }
}
