using Aion.Components.Connections;
using Aion.Components.Querying;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Consumers;
using Aion.Components.Shared.Snackbar.Commands;
using Aion.Contracts.Connections;
using Aion.Contracts.Database;
using Aion.Core.Database;
using Aion.Core.Database.SqlServer;
using Aion.Test.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Mythetech.Framework.Infrastructure.MessageBus;
using NSubstitute;
using Shouldly;

namespace Aion.Test.Integration;

/// <summary>
/// Grid edits against a real server: which table they go to.
/// </summary>
public abstract class GridEditTestBase(IDatabaseProvider provider, string connectionString, string databaseName)
{
    protected string Table { get; } = $"t{Guid.NewGuid():N}";

    protected async Task RunAsync(string sql) =>
        (await provider.ExecuteQueryAsync(connectionString, sql, CancellationToken.None)).Error.ShouldBeNull();

    /// <returns>The table the tab edits after entering edit mode from the SQL, or the reason it was refused.</returns>
    protected async Task<string> EnterEditModeAsync(string sql)
    {
        var bus = Substitute.For<IMessageBus>();
        var factory = Substitute.For<IDatabaseProviderFactory>();
        factory.GetProvider(provider.DatabaseType).Returns(provider);
        var connection = new ConnectionModel
        {
            Name = "test",
            ConnectionString = connectionString,
            Type = provider.DatabaseType,
            Databases = [new DatabaseModel { Name = databaseName }]
        };
        var connections = Substitute.For<IConnectionService>();
        connections.GetTablesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DatabaseType>())
            .Returns(call => provider.GetTablesAsync(call.ArgAt<string>(0), call.ArgAt<string>(1)));
        var state = new ConnectionState(connections, factory, bus,
            NullLogger<ConnectionState>.Instance, new ConnectionSecretStoreFake()) { Connections = [connection] };
        var tabs = new QueryState(bus, Substitute.For<IQuerySaveService>());
        var tab = tabs.AddQuery("q");
        tab.ConnectionId = connection.Id;
        tab.DatabaseName = databaseName;
        tab.Query = sql;

        await new QueryEditModeEnabler(state, tabs, bus, NullLogger<QueryEditModeEnabler>.Instance).Consume(new EnableEditModeFromQuery());
        return tab.EditMetadata is { } source
            ? $"{source.SourceSchema}.{source.SourceTable}"
            : bus.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<AddNotification>().Last().Message;
    }
}

public class SqlServerGridEditTests(SqlServerContainerFixture server)
    : GridEditTestBase(new SqlServerProvider(NullLogger<SqlServerProvider>.Instance), server.ConnectionString, "master"),
        IClassFixture<SqlServerContainerFixture>
{
    private async Task CreateInArchiveAsync()
    {
        await RunAsync("IF SCHEMA_ID('archive') IS NULL EXEC('CREATE SCHEMA archive')");
        await RunAsync($"CREATE TABLE archive.{Table} (id INT PRIMARY KEY)");
    }

    [Fact]
    public async Task NameInTwoSchemas_EditsTheTableTheQueryReads()
    {
        await CreateInArchiveAsync();
        await RunAsync($"CREATE TABLE dbo.{Table} (id INT PRIMARY KEY)");

        (await EnterEditModeAsync($"SELECT * FROM {Table}")).ShouldBe($"dbo.{Table}");
        (await EnterEditModeAsync($"SELECT * FROM [archive].[{Table}]")).ShouldBe($"archive.{Table}");
    }

    [Fact]
    public async Task NameOfASynonym_IsNotEditedAsTheTableOfAnotherSchema()
    {
        await CreateInArchiveAsync();
        await RunAsync($"CREATE SYNONYM dbo.{Table} FOR sys.objects");

        (await EnterEditModeAsync($"SELECT * FROM {Table}")).ShouldContain("not found");
    }
}

public class PostgreSqlGridEditTests(PostgreSqlContainerFixture server)
    : GridEditTestBase(new PostgreSqlProvider(), server.ConnectionString, "postgres"),
        IClassFixture<PostgreSqlContainerFixture>
{
    private async Task CreateInArchiveAsync()
    {
        await RunAsync("CREATE SCHEMA IF NOT EXISTS archive");
        await RunAsync($"CREATE TABLE archive.{Table} (id INT PRIMARY KEY)");
    }

    [Fact]
    public async Task NameInTwoSchemas_EditsTheTableTheQueryReads()
    {
        await CreateInArchiveAsync();
        await RunAsync($"CREATE TABLE public.{Table} (id INT PRIMARY KEY)");

        (await EnterEditModeAsync($"SELECT * FROM {Table}")).ShouldBe($"public.{Table}");
        (await EnterEditModeAsync($"SELECT * FROM archive.{Table}")).ShouldBe($"archive.{Table}");
    }

    [Fact]
    public async Task NameOfAMaterializedView_IsNotEditedAsTheTableOfAnotherSchema()
    {
        await CreateInArchiveAsync();
        await RunAsync($"CREATE MATERIALIZED VIEW public.{Table} AS SELECT 1 AS id");

        (await EnterEditModeAsync($"SELECT * FROM {Table}")).ShouldContain("not found");
    }

    [Fact]
    public async Task NamesDifferingOnlyByCase_EditTheTableTheQueryReads()
    {
        var upper = Table.ToUpperInvariant();
        await RunAsync($"CREATE TABLE public.\"{upper}\" (id INT PRIMARY KEY)");
        await RunAsync($"CREATE TABLE public.{Table} (id INT PRIMARY KEY)");

        (await EnterEditModeAsync($"SELECT * FROM {upper}")).ShouldBe($"public.{Table}");
        (await EnterEditModeAsync($"SELECT * FROM \"{upper}\"")).ShouldBe($"public.{upper}");
    }
}
