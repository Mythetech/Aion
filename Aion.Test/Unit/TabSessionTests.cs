using Aion.Components.Connections;
using Aion.Components.Connections.Consumers;
using Aion.Components.Querying;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Editing;
using Aion.Contracts.Queries;
using Aion.Test.TestDoubles;
using NSubstitute;
using Shouldly;

namespace Aion.Test.Unit;

/// <summary>
/// A tab's statements, edits, lookups, Commit and Rollback share one database session, so they take turns on it.
/// </summary>
public class TabSessionTests
{
    private static readonly EditableQueryTarget Users = new(null, "users", null, "users");

    private readonly EditingFixture _fixture = new();
    private readonly QueryModel _tab;

    public TabSessionTests()
    {
        _tab = _fixture.CreateTab();
        _tab.UseTransaction = true;
    }

    private ConnectionState State => _fixture.ConnectionState;

    private Task<QueryResult> RunAsync() => State.ExecuteQueryAsync(_tab, "DELETE FROM logs", CancellationToken.None);

    private void StatementsReturn(Func<CancellationToken, Task<QueryResult>> run) =>
        _fixture.Provider.ExecuteInTransactionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => run(call.ArgAt<CancellationToken>(3)));

    [Fact]
    public async Task Commit_WaitsForATableLookupOnTheSameSession()
    {
        // Arrange
        await RunAsync();
        var lookup = new TaskCompletionSource<QueryResult>();
        StatementsReturn(_ => lookup.Task);

        // Act
        var looking = State.FindTableAsync(_tab, Users);
        var committing = State.CommitTransactionAsync(_tab);

        // Assert
        await _fixture.Provider.DidNotReceive().CommitTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        lookup.SetResult(new QueryResult());
        await looking;
        (await committing).ShouldBeTrue();
    }

    [Fact]
    public async Task ClosingATab_StopsItsStatementBeforeRollingBack()
    {
        // Arrange
        await RunAsync();
        var stopped = new TaskCompletionSource<QueryResult>();
        var cancelled = new TaskCompletionSource();
        StatementsReturn(token =>
        {
            token.Register(() => cancelled.SetResult());
            return stopped.Task;
        });
        var running = RunAsync();

        // Act
        var closing = new TransactionFinalizer(State).Consume(new DeleteQuery(_tab));

        // Assert
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await _fixture.Provider.DidNotReceive().RollbackTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        stopped.SetException(new OperationCanceledException());
        await Task.WhenAll(running, closing);
        await _fixture.Provider.Received(1).RollbackTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        _tab.HasOpenTransaction.ShouldBeFalse();
    }

    [Fact]
    public async Task ClosingATab_AlsoStopsTheRunThatWaitsBehindItsEdits()
    {
        // Arrange
        await RunAsync();
        var stopped = new TaskCompletionSource<QueryResult>();
        StatementsReturn(token =>
        {
            token.Register(() => stopped.TrySetCanceled());
            return token.CanBeCanceled ? stopped.Task : Task.FromResult(new QueryResult());
        });
        var editing = State.ExecuteEditsInTransactionAsync(_tab, _tab.ConnectionId, _tab.DatabaseName, ["UPDATE users SET name = 'x'"], (_, _) => null);
        var waiting = State.ExecuteQueryAsync(_tab, "DELETE FROM users", CancellationToken.None);

        // Act
        await new TransactionFinalizer(State).Consume(new DeleteQuery(_tab));

        // Assert
        (await editing).Failure.ShouldNotBeNull();
        (await waiting).Cancelled.ShouldBeTrue();
        _tab.ExecutedSql.ShouldBe("DELETE FROM users");
        _tab.HasOpenTransaction.ShouldBeFalse();
        await _fixture.Provider.DidNotReceive().ExecuteInTransactionAsync(
            Arg.Any<string>(), "DELETE FROM users", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ClosingATab_WhileItsTransactionStarts_RollsItBack()
    {
        // Arrange
        var begin = new TaskCompletionSource<TransactionInfo>();
        _fixture.Provider.BeginTransactionAsync(Arg.Any<string>()).Returns(begin.Task);
        var transaction = new TransactionInfo();
        var running = RunAsync();

        // Act
        var closing = new TransactionFinalizer(State).Consume(new DeleteQuery(_tab));
        begin.SetResult(transaction);
        await Task.WhenAll(running, closing);

        // Assert
        await _fixture.Provider.Received(1).RollbackTransactionAsync(Arg.Any<string>(), transaction.Id);
        _tab.HasOpenTransaction.ShouldBeFalse();
    }

    [Fact]
    public async Task DeletingAConnection_WhileATransactionStarts_RollsItBackAndRunsNothing()
    {
        // Arrange
        var begin = new TaskCompletionSource<TransactionInfo>();
        _fixture.Provider.BeginTransactionAsync(Arg.Any<string>()).Returns(begin.Task);
        var transaction = new TransactionInfo();
        var running = RunAsync();

        // Act
        var deleting = State.RemoveConnection(_fixture.Connection.Id);
        begin.SetResult(transaction);
        await Task.WhenAll(running, deleting);

        // Assert
        await _fixture.Provider.Received(1).RollbackTransactionAsync(Arg.Any<string>(), transaction.Id);
        _tab.HasOpenTransaction.ShouldBeFalse();
        _fixture.ExecutedSql.ShouldBeEmpty();
    }

    [Fact]
    public async Task StatementThatEndsTheTransactionWithoutAnError_IsNotReportedAsRolledBack()
    {
        // Arrange
        await RunAsync();
        StatementsReturn(_ => Task.FromResult(new QueryResult { TransactionEnded = true }));

        // Act
        await RunAsync();

        // Assert
        _tab.HasOpenTransaction.ShouldBeFalse();
        _fixture.Notifications().Last().Message.ShouldContain("Check your data to see whether its changes were kept.");
    }

    [Fact]
    public async Task RunThatArrivesAfterItsTabClosed_OpensNoTransaction()
    {
        await new TransactionFinalizer(State).Consume(new DeleteQuery(_tab));

        var late = await RunAsync();

        late.Success.ShouldBeFalse();
        await _fixture.Provider.DidNotReceive().BeginTransactionAsync(Arg.Any<string>());
        _tab.HasOpenTransaction.ShouldBeFalse();
    }

    [Fact]
    public async Task ClosingATab_ThatStoppedUsingTransactionsWhileOneStarted_StillRollsItBack()
    {
        // Arrange
        var begin = new TaskCompletionSource<TransactionInfo>();
        _fixture.Provider.BeginTransactionAsync(Arg.Any<string>()).Returns(begin.Task);
        var transaction = new TransactionInfo();
        var running = RunAsync();
        _tab.UseTransaction = false;

        // Act
        var closing = new TransactionFinalizer(State).Consume(new DeleteQuery(_tab));
        begin.SetResult(transaction);
        await Task.WhenAll(running, closing);

        // Assert
        await _fixture.Provider.Received(1).RollbackTransactionAsync(Arg.Any<string>(), transaction.Id);
        _fixture.ExecutedSql.ShouldBeEmpty();
    }

    [Fact]
    public async Task ClosingATab_WhoseDriverIgnoresTheCancel_StillRollsBack()
    {
        // Arrange
        await RunAsync();
        var stuck = new TaskCompletionSource<QueryResult>();
        StatementsReturn(_ => stuck.Task);
        var running = RunAsync();

        // Act
        await new TransactionFinalizer(State).Consume(new DeleteQuery(_tab)).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        await _fixture.Provider.Received(1).RollbackTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        _tab.HasOpenTransaction.ShouldBeFalse();
        stuck.SetResult(new QueryResult());
        await running;
        _tab.HasOpenTransaction.ShouldBeFalse();
    }

    [Fact]
    public async Task Commit_WhileAStatementRuns_IsRefused_SoItsChangesAreNotSavedUnseen()
    {
        // Arrange
        await RunAsync();
        var statement = new TaskCompletionSource<QueryResult>();
        StatementsReturn(_ => statement.Task);
        var running = RunAsync();

        // Act
        var committed = await State.CommitTransactionAsync(_tab).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        committed.ShouldBeFalse();
        statement.SetResult(new QueryResult());
        await running;
        await _fixture.Provider.DidNotReceive().CommitTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        _tab.HasOpenTransaction.ShouldBeTrue();
    }
}
