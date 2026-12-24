using Aion.Contracts.Queries;
using Aion.Core.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Testcontainers.MySql;

namespace Aion.Test.Integration;

public sealed class MySqlContainerFixture : IAsyncLifetime
{
    private readonly MySqlContainer _container = new MySqlBuilder()
        .WithImage("mysql:8.0")
        .WithAutoRemove(true)
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

public class MySqlTransactionTests(MySqlContainerFixture server)
    : TransactionTestBase(new MySqlProvider(NullLogger<MySqlProvider>.Instance), server.ConnectionString),
        IClassFixture<MySqlContainerFixture>
{
    protected override string DatabaseName => "test";

    [Fact]
    public async Task Deadlock_ReportsTheTransactionItRolledBack()
    {
        var first = await BeginWithTwoRowsAsync();
        var second = await Provider.BeginTransactionAsync(ConnectionString);
        await RunInAsync(first, $"UPDATE {Table} SET name = 'first' WHERE id = 1");
        await RunInAsync(second, $"UPDATE {Table} SET name = 'second' WHERE id = 2");

        var results = await Task.WhenAll(
            Task.Run(() => RunInAsync(first, $"UPDATE {Table} SET name = 'first' WHERE id = 2")),
            Task.Run(() => RunInAsync(second, $"UPDATE {Table} SET name = 'second' WHERE id = 1")));

        var victim = results.Single(result => !result.Success);
        victim.TransactionEnded.ShouldBeTrue();
        results.Single(result => result.Success).TransactionEnded.ShouldBeFalse();
        await Provider.RollbackTransactionAsync(ConnectionString, first.Id);
        await Provider.RollbackTransactionAsync(ConnectionString, second.Id);
    }

    [Fact]
    public async Task LostSession_IsReported_AndLaterStatementsDoNotRun()
    {
        var transaction = await BeginWithTwoRowsAsync();
        var session = (await RunInAsync(transaction, "SELECT CONNECTION_ID() AS id")).Rows.Single()["id"];
        await RunAsync($"KILL {session}");

        var lost = await RunInAsync(transaction, "SELECT 1");
        var later = await RunInAsync(transaction, $"DELETE FROM {Table}");

        lost.TransactionEnded.ShouldBeTrue();
        later.Error.ShouldNotBeNull();
        (await CountAsync()).ShouldBe(2);
    }
}
