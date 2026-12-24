using System.Text.RegularExpressions;
using Aion.Components.Connections;
using Aion.Components.Querying;
using Aion.Components.Querying.Editing;
using Aion.Components.Shared.Snackbar.Commands;
using Aion.Contracts.Connections;
using Aion.Contracts.Database;
using Aion.Contracts.Database.Dialects;
using Aion.Contracts.Queries;
using Aion.Contracts.Queries.Editing;
using Aion.Core.Database.PostgreSQL;
using Microsoft.Extensions.Logging.Abstractions;
using Mythetech.Framework.Infrastructure.MessageBus;
using NSubstitute;

namespace Aion.Test.TestDoubles;

/// <summary>
/// A connection backed by a substitute provider that uses an engine's real commands (PostgreSQL unless a test
/// picks another), so tests see the exact SQL that would run and control what each execution reports.
/// </summary>
public sealed class EditingFixture
{
    public const string DatabaseName = "app";

    public IMessageBus Bus { get; } = Substitute.For<IMessageBus>();
    public IDatabaseProvider Provider { get; }
    public ConnectionState ConnectionState { get; }
    public ConnectionModel Connection { get; }
    public DatabaseModel Database { get; }
    public List<string> ExecutedSql { get; } = [];

    /// <summary>
    /// The table the server reads for a name as SQL writes it. A name that is not listed does not exist.
    /// </summary>
    public Dictionary<string, TableInfo> TablesByName { get; } = new()
    {
        ["users"] = new TableInfo("public", "users"),
        ["public.users"] = new TableInfo("public", "users"),
        ["\"public\".\"users\""] = new TableInfo("public", "users")
    };

    /// <summary>Reported instead when the server can't say which table a name means.</summary>
    public string? NameLookupError { get; set; }

    private readonly Queue<QueryResult> _results = new();

    public EditingFixture(bool supportsEditing = true, IStandardDatabaseCommands? commands = null, DatabaseType engine = DatabaseType.PostgreSQL)
    {
        Provider = supportsEditing
            ? Substitute.For<IDatabaseProvider, IDatabaseRowEditingProvider, ISqlDialectProvider>()
            : Substitute.For<IDatabaseProvider>();
        Provider.Commands.Returns(commands ?? new PostgreSqlCommands());
        Provider.DatabaseType.Returns(engine);
        if (Provider is ISqlDialectProvider dialects)
        {
            dialects.Dialect.Returns(engine == DatabaseType.SQLServer ? SqlServerDialect.Instance : PostgreSqlDialect.Instance);
        }

        Provider.UpdateConnectionString(Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci => $"{ci.ArgAt<string>(0)};Database={ci.ArgAt<string>(1)}");
        Provider.BeginTransactionAsync(Arg.Any<string>()).Returns(_ => new TransactionInfo());
        Provider.ExecuteQueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Execute(ci.ArgAt<string>(1)));
        Provider.ExecuteInTransactionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Execute(ci.ArgAt<string>(1)));

        var factory = Substitute.For<IDatabaseProviderFactory>();
        factory.GetProvider(engine).Returns(Provider);

        ConnectionState = new ConnectionState(
            Substitute.For<IConnectionService>(), factory, Bus, NullLogger<ConnectionState>.Instance, new ConnectionSecretStoreFake());

        Database = new DatabaseModel { Name = DatabaseName };
        Connection = new ConnectionModel
        {
            Name = "test",
            ConnectionString = "Host=db",
            Type = engine,
            Databases = [Database]
        };
        ConnectionState.Connections = [Connection];
    }

    public static List<ColumnInfo> UserColumns() =>
    [
        new ColumnInfo { Name = "id", IsPrimaryKey = true },
        new ColumnInfo { Name = "name" }
    ];

    public PendingChangesSqlBuilder CreateSqlBuilder() => new(ConnectionState, new SqlChangeGenerator());

    public EditableQueryResult CreateEditableResult() => new()
    {
        Columns = ["id", "name"],
        Rows =
        [
            new Dictionary<string, object> { ["id"] = 1, ["name"] = "Ada" },
            new Dictionary<string, object> { ["id"] = 2, ["name"] = "Grace" }
        ],
        SourceTable = "users",
        SourceSchema = "public",
        SourceDatabase = DatabaseName,
        ConnectionId = Connection.Id,
        ColumnMetadata = UserColumns()
    };

    public const string RowsSql = "SELECT * FROM public.users";

    /// <summary>A tab showing the rows <see cref="RowsSql"/> returned.</summary>
    public QueryModel CreateTab()
    {
        var tab = new QueryModel { Name = "Users", Query = RowsSql, ConnectionId = Connection.Id, DatabaseName = DatabaseName };
        tab.StartExecution();
        tab.SetResult(new QueryResult { Columns = ["id", "name"] });
        return tab;
    }

    /// <summary>
    /// Queues what the next execution reports; executions beyond the queue report one affected row.
    /// </summary>
    public void EnqueueResult(QueryResult result) => _results.Enqueue(result);

    public List<object> Published() => Bus.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(IMessageBus.PublishAsync))
        .Select(c => c.GetArguments()[0]!)
        .ToList();

    public List<AddNotification> Notifications() => Published().OfType<AddNotification>().ToList();

    private QueryResult Execute(string sql)
    {
        if (sql.Contains("to_regclass(")) return LookUpTable(sql);

        ExecutedSql.Add(sql);
        if (sql.Contains("SAVEPOINT") || sql.StartsWith("SAVE TRAN") || sql.StartsWith("ROLLBACK TRAN")) return new QueryResult();

        return _results.Count > 0 ? _results.Dequeue() : new QueryResult { RowsAffected = 1 };
    }

    private QueryResult LookUpTable(string sql)
    {
        if (NameLookupError != null) return new QueryResult { Error = NameLookupError };

        var name = Regex.Match(sql, @"to_regclass\('(.*?)'\)").Groups[1].Value;
        return TablesByName.TryGetValue(name, out var table)
            ? new QueryResult { Rows = [new Dictionary<string, object> { ["schema_name"] = table.Schema, ["table_name"] = table.Name }] }
            : new QueryResult();
    }
}
