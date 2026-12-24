using Aion.Components.Connections;
using Aion.Components.Querying;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Consumers;
using Aion.Components.Querying.Editing;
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
/// Grid edits against a real server: which table they go to, and whether the server stores the value that was typed.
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

    /// <summary>
    /// Types a value over the one cell of a new row, stores it as a grid edit does, and returns what the server then holds.
    /// </summary>
    protected async Task<object?> StoreEditAsync(string columnType, string initialSql, string typed, string readBack)
    {
        await RunAsync($"CREATE TABLE {Table} (id INT PRIMARY KEY, v {columnType})");
        await RunAsync($"INSERT INTO {Table} (id, v) VALUES (1, {initialSql})");
        var shown = await provider.ExecuteQueryAsync(connectionString, $"SELECT v FROM {Table}", CancellationToken.None);
        var rules = EditableColumn.For("v", [new ColumnInfo { Name = "v", DataType = columnType, IsNullable = true }], provider.DatabaseType);

        var value = CellEditText.Resolve(typed, shown.Rows[0]["v"], shown.ColumnType(0), rules);
        await RunAsync(await provider.Commands.GenerateUpdateScript(databaseName, "", Table, [new ColumnValue("v", value)], [new ColumnValue("id", 1)]));

        var stored = await provider.ExecuteQueryAsync(connectionString, $"SELECT {readBack} AS v FROM {Table}", CancellationToken.None);
        stored.Error.ShouldBeNull();
        return stored.Rows[0]["v"];
    }
}

public class SqlServerGridEditTests(SqlServerContainerFixture server)
    : GridEditTestBase(new SqlServerProvider(NullLogger<SqlServerProvider>.Instance), server.ConnectionString + ";Current Language=British", "master"),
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

    [Theory]
    [InlineData("'2024-12-31T08:30:00'")]
    [InlineData("NULL")]
    public async Task EditedDateTime_IsStoredAsTyped_InALanguageThatPutsTheDayFirst(string initial)
    {
        (await StoreEditAsync("datetime", initial, "2024-03-04 09:15:00", "CONVERT(varchar(30), v, 126)")).ShouldBe("2024-03-04T09:15:00");
    }
}

public class PostgreSqlGridEditTests(PostgreSqlContainerFixture server)
    : GridEditTestBase(new PostgreSqlProvider(), server.ConnectionString + ";Timezone=America/New_York", "postgres"),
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

    [Theory]
    [InlineData("'2024-12-31T08:30:00Z'")]
    [InlineData("NULL")]
    public async Task EditedTimestampWithTimeZone_IsStoredAsTyped_WhateverTheSessionTimeZone(string initial)
    {
        (await StoreEditAsync("timestamp with time zone", initial, "2024-03-04 09:15:00", "to_char(v AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS')"))
            .ShouldBe("2024-03-04 09:15:00");
    }
}

public class MySqlGridEditTests(MySqlContainerFixture server)
    : GridEditTestBase(new MySqlProvider(NullLogger<MySqlProvider>.Instance), server.ConnectionString, "test"),
        IClassFixture<MySqlContainerFixture>
{
    [Fact]
    public async Task EditedDateTime_IsStoredAsTyped() =>
        (await StoreEditAsync("datetime", "'2024-12-31 08:30:00'", "2024-03-04 09:15:00", "CAST(v AS CHAR)")).ShouldBe("2024-03-04 09:15:00");

    [Fact]
    public async Task EditedTimeOfMoreThanADay_IsStoredAsTyped() =>
        (await StoreEditAsync("time", "'26:00:00'", "1.03:00:00", "CAST(v AS CHAR)")).ShouldBe("27:00:00");
}
