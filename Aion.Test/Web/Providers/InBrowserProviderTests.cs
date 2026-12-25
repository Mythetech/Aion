using System.Text.Json;
using Aion.Contracts.Database;
using Aion.Contracts.Database.Dialects;
using Aion.Contracts.Queries;
using Aion.Test.TestDoubles;
using Aion.Web.Providers;
using Microsoft.JSInterop;
using NSubstitute;
using Shouldly;
using SqliteWasmBlazor;

namespace Aion.Test.Web.Providers;

public class InBrowserProviderTests
{
    private readonly JsModuleFake _js = new();

    [Fact]
    public async Task PGlite_GetDatabasesAsync_ListsOnlyTheConnectionsOwnDatabase()
    {
        var provider = new PGliteProvider(_js.Runtime);
        await provider.EnsureDatabaseAsync("sales");
        await provider.EnsureDatabaseAsync("inventory");

        var databases = await provider.GetDatabasesAsync("pglite://sales");

        databases.ShouldBe(["sales"]);
    }

    [Fact]
    public async Task PGlite_GetDatabasesAsync_ListsTheDatabaseBeforeItIsOpened()
    {
        var provider = new PGliteProvider(_js.Runtime);

        var databases = await provider.GetDatabasesAsync("pglite://sales");

        databases.ShouldBe(["sales"]);
    }

    [Theory]
    [InlineData("aion")]
    [InlineData("storage")]
    [InlineData("a")]
    public async Task PGlite_DeleteDatabaseAsync_DestroysExactlyTheNamedDatabase(string name)
    {
        var provider = new PGliteProvider(_js.Runtime);

        await provider.DeleteDatabaseAsync(name);

        var destroyCalls = _js.CallsTo("destroy");
        destroyCalls.Count.ShouldBe(1);
        destroyCalls[0].ShouldBe([name]);
    }

    private void RunReturns(string json)
    {
        _js.Module.InvokeAsync<JsonElement>("run", Arg.Any<object?[]?>())
            .Returns(_ => new ValueTask<JsonElement>(JsonDocument.Parse(json).RootElement.Clone()));
    }

    [Fact]
    public async Task PGlite_ExecuteQueryAsync_FailedStatement_KeepsTheEngineCodeAndMessage()
    {
        // Arrange
        RunReturns("""
            {"error": {"message": "column \"categry_id\" does not exist", "code": "42703", "position": "33", "detail": null, "hint": null}}
            """);
        var provider = new PGliteProvider(_js.Runtime);

        // Act
        var result = await provider.ExecuteQueryAsync("pglite://shop", "SELECT name FROM products WHERE categry_id = 2", CancellationToken.None);

        // Assert
        result.Success.ShouldBeFalse();
        result.Error.ShouldBe("42703: column \"categry_id\" does not exist");
        result.ErrorDetail.ShouldNotBeNull();
        result.ErrorDetail.Code.ShouldBe("SQLSTATE 42703");
        result.ErrorDetail.Kind.ShouldBe(QueryErrorKind.UnknownColumn);
        result.ErrorDetail.Token.ShouldBe("categry_id");
        result.ErrorDetail.Line.ShouldBe(1);
        result.ErrorDetail.Column.ShouldBe(33);
        result.ErrorDetail.EndColumn.ShouldBe(43);
    }

    [Fact]
    public async Task PGlite_ExecuteQueryAsync_FailedStatement_KeepsDetailAndHintInTheRawText()
    {
        // Arrange
        RunReturns("""
            {"error": {"message": "duplicate key value violates unique constraint \"products_pkey\"", "code": "23505", "detail": "Key (id)=(1) already exists.", "hint": "Pick another id."}}
            """);
        var provider = new PGliteProvider(_js.Runtime);

        // Act
        var result = await provider.ExecuteQueryAsync("pglite://shop", "INSERT INTO products (id) VALUES (1)", CancellationToken.None);

        // Assert
        result.Error.ShouldBe("23505: duplicate key value violates unique constraint \"products_pkey\"\n\nDETAIL: Key (id)=(1) already exists.\nHINT: Pick another id.");
        result.ErrorDetail!.Title.ShouldBe("Duplicate key value violates unique constraint \"products_pkey\"");
    }

    [Fact]
    public async Task PGlite_ExecuteQueryAsync_SuccessfulStatement_ReadsRows()
    {
        // Arrange
        RunReturns("""
            {"columns": ["id"], "types": [23], "rows": [[1]], "affectedRows": 0, "error": null}
            """);
        var provider = new PGliteProvider(_js.Runtime);

        // Act
        var result = await provider.ExecuteQueryAsync("pglite://shop", "SELECT id FROM products", CancellationToken.None);

        // Assert
        result.Success.ShouldBeTrue();
        result.Rows.Single()["id"].ShouldBe(1L);
    }

    [Fact]
    public async Task PGlite_ExecuteQueryAsync_NamesEachColumnsTypeFromItsTypeId()
    {
        // Arrange
        RunReturns("""
            {"columns": ["id", "price", "mood"], "types": [23, 701, 91234], "rows": [[1, 2.5, "ok"]], "affectedRows": 0, "error": null}
            """);
        var provider = new PGliteProvider(_js.Runtime);

        // Act
        var result = await provider.ExecuteQueryAsync("pglite://shop", "SELECT id, price, mood FROM products", CancellationToken.None);

        // Assert
        result.ColumnTypes.ShouldBe(["integer", "double precision", null]);
    }

    [Fact]
    public async Task PGlite_ExecuteQueryAsync_RepeatedColumnNames_KeepEachValue()
    {
        // Arrange
        RunReturns("""
            {"columns": ["id", "id"], "types": [23, 23], "rows": [[1, 2]], "affectedRows": 0, "error": null}
            """);
        var provider = new PGliteProvider(_js.Runtime);

        // Act
        var result = await provider.ExecuteQueryAsync("pglite://shop", "SELECT a.id, b.id FROM a, b", CancellationToken.None);

        // Assert
        result.ColumnNames.ShouldBe(["id", "id"]);
        result.Rows.Single()["id"].ShouldBe(1L);
        result.Rows.Single()["id_2"].ShouldBe(2L);
    }

    [Fact]
    public async Task PGlite_ExecuteQueryAsync_ArraysAndObjects_KeepTheirJsonText()
    {
        // Arrange
        RunReturns("""
            {"columns": ["tags", "extra"], "types": [1009, 91234], "rows": [[["a", "b"], {"k": 1}]], "affectedRows": 0, "error": null}
            """);
        var provider = new PGliteProvider(_js.Runtime);

        // Act
        var result = await provider.ExecuteQueryAsync("pglite://shop", "SELECT tags, extra FROM t", CancellationToken.None);

        // Assert
        result.Success.ShouldBeTrue();
        result.Rows.Single()["tags"].ShouldBe("""["a", "b"]""");
        result.Rows.Single()["extra"].ShouldBe("""{"k": 1}""");
    }

    private readonly List<string> _catalogQueries = [];

    // Answers each catalog query with the JSON the PGlite interop would return for it.
    private void CatalogReturns(Func<string, string> jsonFor)
    {
        // Catalog reads go through the overload that takes a cancellation token, so the arguments are third.
        _js.Module.InvokeAsync<JsonElement>("query", Arg.Any<CancellationToken>(), Arg.Any<object?[]?>())
            .Returns(call =>
            {
                var sql = (string)call.ArgAt<object?[]>(2)[1]!;
                _catalogQueries.Add(sql);
                return new ValueTask<JsonElement>(JsonDocument.Parse(jsonFor(sql)).RootElement.Clone());
            });
    }

    [Fact]
    public async Task PGlite_GetTablesAsync_CountsEveryTableExactlyInOneQuery()
    {
        // Arrange
        CatalogReturns(sql => sql.Contains("pg_tables")
            ? """{"rows": [{"schemaname": "public", "tablename": "odd\"name"}, {"schemaname": "public", "tablename": "products"}]}"""
            : """{"rows": [{"i": 0, "n": 0}, {"i": 1, "n": 15}]}""");
        var provider = new PGliteProvider(_js.Runtime);

        // Act
        var tables = await provider.GetTablesAsync("pglite://shop", "shop");

        // Assert
        tables.Select(t => (t.DisplayName, t.RowCount)).ShouldBe(
        [
            ("public.odd\"name", TableRowCount.Exact(0)),
            ("public.products", TableRowCount.Exact(15))
        ]);
        var countQuery = _catalogQueries.Where(sql => sql.Contains("count(*)")).ShouldHaveSingleItem();
        countQuery.ShouldContain("FROM \"public\".\"odd\"\"name\"");
    }

    [Fact]
    public async Task PGlite_GetTablesAsync_WithoutTables_DoesNotCount()
    {
        CatalogReturns(_ => """{"rows": []}""");
        var provider = new PGliteProvider(_js.Runtime);

        var tables = await provider.GetTablesAsync("pglite://shop", "shop");

        tables.ShouldBeEmpty();
        _catalogQueries.ShouldNotContain(sql => sql.Contains("count(*)"));
    }

    [Fact]
    public async Task PGlite_GetViewsAsync_ListsUserViewsBySchema()
    {
        CatalogReturns(_ => """{"rows": [{"table_schema": "public", "table_name": "active_customers"}, {"table_schema": "sales", "table_name": "big_orders"}]}""");
        var provider = new PGliteProvider(_js.Runtime);

        var views = await provider.GetViewsAsync("pglite://shop", "shop");

        views.ShouldBe([new TableInfo("public", "active_customers"), new TableInfo("sales", "big_orders")]);
        _catalogQueries.ShouldHaveSingleItem().ShouldContain("information_schema.views");
    }

    [Fact]
    public async Task PGlite_GetColumnsAsync_KeepsTheUdtNameOfArraysAndUserDefinedTypes()
    {
        CatalogReturns(sql => sql.Contains("information_schema.columns")
            ? """
              {"rows": [
                {"column_name": "tags", "data_type": "ARRAY", "udt_name": "_int4", "is_nullable": true, "column_default": null, "character_maximum_length": null, "is_primary_key": false, "is_identity": false},
                {"column_name": "mood", "data_type": "USER-DEFINED", "udt_name": "mood", "is_nullable": true, "column_default": null, "character_maximum_length": null, "is_primary_key": false, "is_identity": false}
              ]}
              """
            : """{"rows": []}""");
        var provider = new PGliteProvider(_js.Runtime);

        var columns = await provider.GetColumnsAsync("pglite://shop", "shop", "public", "moods");

        columns.Select(c => c.UdtName).ShouldBe(["_int4", "mood"]);
    }

    [Fact]
    public async Task PGlite_GetColumnsAsync_ReadsGeneratedColumnsAndDeclaredPrecision()
    {
        CatalogReturns(sql => sql.Contains("information_schema.columns")
            ? """
              {"rows": [
                {"column_name": "price", "data_type": "numeric", "udt_name": "numeric", "is_nullable": true, "column_default": null, "character_maximum_length": null, "numeric_precision": 10, "numeric_scale": 2, "is_primary_key": false, "is_identity": false, "is_generated": false},
                {"column_name": "total", "data_type": "numeric", "udt_name": "numeric", "is_nullable": true, "column_default": null, "character_maximum_length": null, "numeric_precision": null, "numeric_scale": null, "is_primary_key": false, "is_identity": false, "is_generated": true}
              ]}
              """
            : """{"rows": []}""");
        var provider = new PGliteProvider(_js.Runtime);

        var columns = await provider.GetColumnsAsync("pglite://shop", "shop", "public", "orders");

        columns.Select(c => (c.Name, c.NumericPrecision, c.NumericScale, c.IsGenerated)).ShouldBe(
        [
            ("price", (int?)10, (int?)2, false),
            ("total", null, null, true)
        ]);
        var columnsQuery = _catalogQueries.First(sql => sql.Contains("information_schema.columns"));
        columnsQuery.ShouldContain("is_generated");
        columnsQuery.ShouldContain("numeric_precision");
        columnsQuery.ShouldContain("numeric_scale");
    }

    [Theory]
    [InlineData("public", "it's", "'public'", "'it''s'")]
    [InlineData("public", "odd\"name", "'public'", "'odd\"name'")]
    [InlineData("my'schema", "back\\slash", "'my''schema'", "E'back\\\\slash'")]
    public async Task PGlite_ColumnAndForeignKeyQueries_QuoteNamesAsStringLiterals(string schema, string table, string schemaLiteral, string tableLiteral)
    {
        CatalogReturns(_ => """{"rows": []}""");
        var provider = new PGliteProvider(_js.Runtime);

        await provider.GetColumnsAsync("pglite://shop", "shop", schema, table);

        _catalogQueries.Count.ShouldBe(2);
        _catalogQueries.ShouldAllBe(sql => sql.Contains($"= {tableLiteral}") && sql.Contains($"= {schemaLiteral}"));
    }

    [Fact]
    public async Task PGlite_GetColumnsAsync_ReadsTheCatalogWithTheStatementsTheServerProviderRuns()
    {
        // The server's integration tests run these statements against real PostgreSQL, which PGlite is.
        CatalogReturns(_ => """{"rows": []}""");
        var provider = new PGliteProvider(_js.Runtime);

        await provider.GetColumnsAsync("pglite://shop", "shop", "tstransit", "message_data");

        _catalogQueries.ShouldBe(
        [
            PostgreSqlCatalogSql.Columns("'tstransit'", "'message_data'"),
            PostgreSqlCatalogSql.ForeignKeys("'tstransit'", "'message_data'")
        ]);
    }

    [Fact]
    public async Task SqliteWasm_GetDatabasesAsync_ListsOnlyTheConnectionsOwnDatabase()
    {
        var provider = new SqliteWasmProvider(Substitute.For<ISqliteWasmDatabaseService>());
        await provider.EnsureDatabaseAsync("sales");
        await provider.EnsureDatabaseAsync("inventory");

        var databases = await provider.GetDatabasesAsync("Data Source=sales;Mode=Memory;Cache=Shared");

        databases.ShouldBe(["sales"]);
    }

    [Fact]
    public async Task SqliteWasm_GetDatabasesAsync_WithoutDataSource_ListsNothing()
    {
        var provider = new SqliteWasmProvider(Substitute.For<ISqliteWasmDatabaseService>());

        var databases = await provider.GetDatabasesAsync("Mode=Memory");

        databases.ShouldNotBeNull();
        databases.ShouldBeEmpty();
    }

    [Fact]
    public async Task SqliteWasm_DeleteDatabaseAsync_DeletesOnlyThatDatabaseFile()
    {
        var databaseService = Substitute.For<ISqliteWasmDatabaseService>();
        var provider = new SqliteWasmProvider(databaseService);

        await provider.DeleteDatabaseAsync("sales");

        await databaseService.Received(1).DeleteDatabaseAsync("sales.db", Arg.Any<CancellationToken>());
        await databaseService.DidNotReceive().DeleteDatabaseAsync(Arg.Is<string>(n => n != "sales.db"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("COMMIT")]
    [InlineData("rollback;")]
    public async Task PGlite_TypedTransactionEnd_NeverReachesTheSession(string sql)
    {
        RunReturns("""{"columns": [], "types": [], "rows": [], "affectedRows": 0, "error": null}""");
        var provider = new PGliteProvider(_js.Runtime);
        var transaction = await provider.BeginTransactionAsync("pglite://shop");

        var result = await provider.ExecuteInTransactionAsync("pglite://shop", sql, transaction.Id, CancellationToken.None);

        result.Error.ShouldNotBeNull().ShouldContain("Commit and Rollback buttons");
        result.TransactionEnded.ShouldBeFalse();
    }

    [Fact]
    public async Task PGlite_ExecuteQueryAsync_Bytea_ComesBackAsBytes()
    {
        RunReturns("""
            {"columns": ["data", "note"], "types": [17, 25], "rows": [["\\x48656c6c6f", "\\x48"], ["\\x", null]], "affectedRows": 0, "error": null}
            """);
        var provider = new PGliteProvider(_js.Runtime);

        var result = await provider.ExecuteQueryAsync("pglite://shop", "SELECT data, note FROM files", CancellationToken.None);

        result.Rows[0]["data"].ShouldBeOfType<byte[]>().ShouldBe("Hello"u8.ToArray());
        result.Rows[0]["note"].ShouldBe(@"\x48");
        result.Rows[1]["data"].ShouldBeOfType<byte[]>().ShouldBeEmpty();
    }

    [Fact]
    public void SqliteNumbersReturnedAsText_BecomeNumbersAgain()
    {
        var result = new QueryResult { Rows = [new() { ["id"] = "300", ["change"] = "-5", ["price"] = "1000", ["small"] = 7L, ["none"] = null! }] };
        foreach (var (name, type) in new[] { ("id", "INTEGER"), ("change", "INTEGER"), ("price", "REAL"), ("small", "INTEGER"), ("none", "INTEGER") })
            result.AddColumn(name, type);

        SqliteWasmNumbers.Restore(result);

        result.Rows[0].ShouldBe(new Dictionary<string, object> { ["id"] = 300L, ["change"] = -5L, ["price"] = 1000d, ["small"] = 7L, ["none"] = null! });
    }

    [Fact]
    public void SqliteText_StaysText()
    {
        var result = new QueryResult { Rows = [new() { ["code"] = "300", ["mixed"] = "007" }] };
        result.AddColumn("code", "TEXT");
        result.AddColumn("mixed", "INTEGER");

        SqliteWasmNumbers.Restore(result);

        result.Rows[0].ShouldBe(new Dictionary<string, object> { ["code"] = "300", ["mixed"] = "007" });
    }

    [Fact]
    public void SqliteNumbersInAColumnTheLibraryCallsText_BecomeNumbersAgain()
    {
        var result = new QueryResult { Rows = [new() { ["price"] = 12.5 }, new() { ["price"] = "500" }, new() { ["price"] = "n/a" }] };
        result.AddColumn("price", "TEXT");

        SqliteWasmNumbers.Restore(result);

        result.Rows.Select(row => row["price"]).ShouldBe([12.5, 500L, "n/a"]);
    }

    [Fact]
    public void SqliteIntegersReturnedAsDoubles_BecomeIntegersAgain()
    {
        var result = new QueryResult { Rows = [new() { ["at"] = 1734998400123456d, ["odd"] = 1.5 }] };
        result.AddColumn("at", "INTEGER");
        result.AddColumn("odd", "INTEGER");

        SqliteWasmNumbers.Restore(result);

        result.Rows[0].ShouldBe(new Dictionary<string, object> { ["at"] = 1734998400123456L, ["odd"] = 1.5 });
    }

    [Theory]
    [InlineData("SELECT * FROM t", false)]
    [InlineData("-- update later\nSELECT * FROM t", false)]
    [InlineData("WITH a AS (SELECT 1) SELECT * FROM a", false)]
    [InlineData("PRAGMA table_info(t)", false)]
    [InlineData("SELECT replace(name, 'delete', '') FROM t", false)]
    [InlineData("SELECT 1; DELETE FROM t", true)]
    [InlineData("update t set x = 1", true)]
    [InlineData("WITH a AS (SELECT 1) DELETE FROM t", true)]
    [InlineData("REPLACE INTO t VALUES (1)", true)]
    [InlineData("DROP TABLE t", true)]
    public void SqliteStatementsThatMayStillChangeDataOnceCancelled_AreRecognized(string sql, bool expected) =>
        SqliteStatements.MayChangeData(sql).ShouldBe(expected);
}
