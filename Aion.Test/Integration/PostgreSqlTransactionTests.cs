using Aion.Core.Database;
using Shouldly;
using Testcontainers.PostgreSql;

namespace Aion.Test.Integration;

public sealed class PostgreSqlContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:latest")
        .WithAutoRemove(true)
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

public class PostgreSqlTransactionTests(PostgreSqlContainerFixture server)
    : TransactionTestBase(new PostgreSqlProvider(), server.ConnectionString), IClassFixture<PostgreSqlContainerFixture>
{
    protected override string DatabaseName => "postgres";
    protected override string StatementThatRunsForAMinute => "SELECT pg_sleep(60)";

    [Theory]
    [InlineData("END")]
    [InlineData("ABORT")]
    [InlineData("COMMIT AND CHAIN")]
    [InlineData("PREPARE TRANSACTION 'later'")]
    public Task OtherStatementsThatEndTheTransaction_AreRefused(string sql) => AssertRefusedAsync(sql);

    [Fact]
    public async Task LostSession_IsReported_AndLaterStatementsDoNotRun()
    {
        var transaction = await BeginWithTwoRowsAsync();

        var lost = await RunInAsync(transaction, "SELECT pg_terminate_backend(pg_backend_pid())");
        var later = await RunInAsync(transaction, $"DELETE FROM {Table}");

        lost.TransactionEnded.ShouldBeTrue();
        later.Error.ShouldNotBeNull();
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task Savepoints_KeepWorking()
    {
        var transaction = await BeginWithTwoRowsAsync();

        (await RunInAsync(transaction, "SAVEPOINT before_delete")).Error.ShouldBeNull();
        (await RunInAsync(transaction, $"DELETE FROM {Table}")).Error.ShouldBeNull();
        (await RunInAsync(transaction, "ROLLBACK TO SAVEPOINT before_delete")).Error.ShouldBeNull();

        await Provider.CommitTransactionAsync(ConnectionString, transaction.Id);
        (await CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task FunctionBodyThatContainsCommit_Runs()
    {
        var transaction = await BeginWithTwoRowsAsync();

        var quoted = await RunInAsync(transaction, $"CREATE FUNCTION g_{Table}() RETURNS void LANGUAGE plpgsql AS $body$ BEGIN PERFORM 1; COMMIT; END; $body$");

        quoted.Error.ShouldBeNull();
        await Provider.RollbackTransactionAsync(ConnectionString, transaction.Id);
    }
}
