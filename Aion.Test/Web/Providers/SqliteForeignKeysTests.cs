using Aion.Web.Providers;
using Shouldly;

namespace Aion.Test.Web.Providers;

/// <summary>
/// The rows mirror what PRAGMA foreign_key_list returns in the in-browser SQLite build.
/// </summary>
public class SqliteForeignKeysTests
{
    private static readonly SqliteTableInfoRow[] Customers =
        [new("name", "TEXT", false, null, 0, 0), new("id", "INTEGER", false, null, 1, 0)];

    private static readonly SqliteTableInfoRow[] Stock =
        [new("sku", "TEXT", true, null, 2, 0), new("warehouse", "INTEGER", true, null, 1, 0)];

    [Fact]
    public void ReferenceWithoutAColumn_PointsAtTheOtherTablesPrimaryKey()
    {
        var keys = SqliteForeignKeys.Resolve("orders", [new(0, "customers", "customer_id", null)], Tables(("customers", Customers)));

        var key = keys.ShouldHaveSingleItem();
        (key.ColumnName, key.ReferencedTable, key.ReferencedColumn).ShouldBe(("customer_id", "customers", "id"));
    }

    [Fact]
    public void CompositeReferenceWithoutColumns_FollowsThePrimaryKeysOwnOrder()
    {
        var keys = SqliteForeignKeys.Resolve("picks",
            [new(0, "stock", "from_warehouse", null), new(1, "stock", "item", null)], Tables(("stock", Stock)));

        keys.Select(k => (k.ColumnName, k.ReferencedColumn)).ShouldBe([("from_warehouse", "warehouse"), ("item", "sku")]);
    }

    [Fact]
    public void NamedColumn_IsKept()
    {
        var keys = SqliteForeignKeys.Resolve("orders", [new(0, "customers", "customer_name", "name")], Tables(("customers", Customers)));

        keys.ShouldHaveSingleItem().ReferencedColumn.ShouldBe("name");
    }

    [Fact]
    public void ReferenceToATableWithoutAPrimaryKey_IsLeftOut()
    {
        SqliteTableInfoRow[] noKey = [new("name", "TEXT", false, null, 0, 0)];

        var keys = SqliteForeignKeys.Resolve("orders", [new(0, "customers", "customer_id", null)], Tables(("customers", noKey)));

        keys.ShouldBeEmpty();
    }

    [Fact]
    public void ReferenceToAMissingTable_IsLeftOut()
    {
        var keys = SqliteForeignKeys.Resolve("orders", [new(0, "customers", "customer_id", null)], Tables());

        keys.ShouldBeEmpty();
    }

    private static Dictionary<string, IReadOnlyList<SqliteTableInfoRow>> Tables(
        params (string Name, SqliteTableInfoRow[] Columns)[] tables) =>
        tables.ToDictionary(t => t.Name, t => (IReadOnlyList<SqliteTableInfoRow>)t.Columns);
}
