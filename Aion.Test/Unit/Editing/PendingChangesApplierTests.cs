using Aion.Components.Querying;
using Aion.Components.Querying.Commands;
using Aion.Components.Querying.Consumers;
using Aion.Components.Querying.Editing;
using Aion.Contracts.Queries;
using Aion.Test.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using NSubstitute;
using Shouldly;

namespace Aion.Test.Unit.Editing;

public class PendingChangesApplierTests
{
    private readonly EditingFixture _fixture = new();
    private readonly EditState _editState = new() { IsEditMode = true };
    private readonly QueryModel _tab;

    public PendingChangesApplierTests()
    {
        _tab = _fixture.CreateTab();
    }

    private PendingChangesApplier CreateSut() =>
        new(_fixture.CreateSqlBuilder(), _fixture.ConnectionState, _fixture.Bus, NullLogger<PendingChangesApplier>.Instance);

    private void Rename(int rowIndex, string newName)
    {
        var result = _fixture.CreateEditableResult();
        _editState.UpdateCell(rowIndex, "name", newName, result.Rows[rowIndex]);
    }

    [Fact]
    public async Task Update_AffectingOneRow_Succeeds()
    {
        Rename(0, "O'Brien's Hub");

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        _fixture.ExecutedSql.ShouldBe(new[] { "UPDATE \"public\".\"users\"\nSET \"name\" = 'O''Brien''s Hub'\nWHERE \"id\" = 1;" });
        _editState.HasChanges.ShouldBeFalse();
        _fixture.Notifications().ShouldContain(n => n.Severity == Severity.Success);
        _fixture.Published().OfType<RefreshQueryResults>().ShouldHaveSingleItem().ShouldBe(new RefreshQueryResults(_tab, EditingFixture.RowsSql));
    }

    [Fact]
    public async Task Update_AffectingZeroRows_FailsAndKeepsChanges()
    {
        Rename(0, "Ada Lovelace");
        _fixture.EnqueueResult(new QueryResult { RowsAffected = 0 });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        var notification = _fixture.Notifications().ShouldHaveSingleItem();
        notification.Severity.ShouldBe(Severity.Error);
        notification.Message.ShouldContain("Update of row 1 (id = 1) affected 0 rows instead of 1");
        _editState.HasChanges.ShouldBeTrue();
        _fixture.Published().OfType<RefreshQueryResults>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Update_AffectingSeveralRowsOutsideTransaction_ReportsThatRowsChanged()
    {
        Rename(0, "Ada Lovelace");
        _fixture.EnqueueResult(new QueryResult { RowsAffected = 3 });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        var notification = _fixture.Notifications().ShouldHaveSingleItem();
        notification.Severity.ShouldBe(Severity.Error);
        notification.Message.ShouldContain("affected 3 rows instead of 1");
        notification.Message.ShouldContain("outside a transaction");
    }

    [Fact]
    public async Task UnknownRowCount_IsNotTreatedAsFailure()
    {
        Rename(0, "Ada Lovelace");
        _fixture.EnqueueResult(new QueryResult { RowsAffected = null });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        _fixture.Notifications().ShouldContain(n => n.Severity == Severity.Success);
        _editState.HasChanges.ShouldBeFalse();
    }

    [Fact]
    public async Task MismatchInsideTransaction_RollsBackAndDoesNotCommit()
    {
        Rename(0, "Ada Lovelace");
        Rename(1, "Grace Hopper");
        _fixture.EnqueueResult(new QueryResult { RowsAffected = 1 });
        _fixture.EnqueueResult(new QueryResult { RowsAffected = 0 });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        await _fixture.Provider.Received(1).BeginTransactionAsync(Arg.Any<string>());
        await _fixture.Provider.Received(1).RollbackTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        await _fixture.Provider.DidNotReceive().CommitTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        await _fixture.Provider.DidNotReceive().ExecuteQueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        var notification = _fixture.Notifications().ShouldHaveSingleItem();
        notification.Message.ShouldContain("Update of row 2 (id = 2) affected 0 rows");
        notification.Message.ShouldContain("rolled back");
        _editState.HasChanges.ShouldBeTrue();
    }

    [Fact]
    public async Task StatementError_RollsBackAndReportsTheChange()
    {
        Rename(0, "Ada Lovelace");
        Rename(1, "Grace Hopper");
        _fixture.EnqueueResult(new QueryResult { Error = "value too long" });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        await _fixture.Provider.Received(1).RollbackTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        _fixture.ExecutedSql.Count.ShouldBe(1);
        _fixture.Notifications().ShouldHaveSingleItem().Message.ShouldContain("Update of row 1 (id = 1) failed: value too long");
    }

    [Fact]
    public async Task ProviderWithoutRowEditing_ExecutesNothing()
    {
        var fixture = new EditingFixture(supportsEditing: false);
        var editState = new EditState { IsEditMode = true };
        var result = fixture.CreateEditableResult();
        editState.UpdateCell(0, "name", "x", result.Rows[0]);
        var sut = new PendingChangesApplier(fixture.CreateSqlBuilder(), fixture.ConnectionState, fixture.Bus, NullLogger<PendingChangesApplier>.Instance);

        await sut.Consume(new ApplyPendingChanges(fixture.CreateTab(), editState, result));

        fixture.ExecutedSql.ShouldBeEmpty();
        fixture.Notifications().ShouldHaveSingleItem().Severity.ShouldBe(Severity.Error);
    }

    private Task ApplyAsync() => CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

    private async Task<TransactionInfo> OpenTransactionAsync()
    {
        _tab.UseTransaction = true;
        await _fixture.ConnectionState.ExecuteQueryAsync(_tab, EditingFixture.RowsSql, CancellationToken.None);
        _fixture.ExecutedSql.Clear();
        _fixture.Bus.ClearReceivedCalls();
        _fixture.Provider.ClearReceivedCalls();
        return _tab.Transaction!.Value;
    }

    [Fact]
    public async Task Success_ReloadsTheShownRows_AndNeverRunsTheEditorsText()
    {
        _tab.Query = "DELETE FROM users";
        Rename(0, "Ada Lovelace");

        await ApplyAsync();

        _fixture.Published().OfType<RunQuery>().ShouldBeEmpty();
        _fixture.Published().OfType<RefreshQueryResults>().ShouldHaveSingleItem().Sql.ShouldBe(EditingFixture.RowsSql);
    }

    [Fact]
    public async Task TabMovedToAnotherDatabase_IsNotReloaded()
    {
        _tab.DatabaseName = "other";
        Rename(0, "Ada Lovelace");

        await ApplyAsync();

        _fixture.Published().OfType<RefreshQueryResults>().ShouldBeEmpty();
        _fixture.Notifications().ShouldContain(n => n.Message.StartsWith("Run the query again"));
    }

    [Fact]
    public async Task ResultOfAStatementThatChangesData_IsNotRunAgain()
    {
        _tab.StartExecution("INSERT INTO users (name) VALUES ('x') RETURNING *");
        _tab.SetResult(new QueryResult { Columns = ["id", "name"] });
        Rename(0, "Ada Lovelace");

        await ApplyAsync();

        _fixture.Published().OfType<RefreshQueryResults>().ShouldBeEmpty();
        _fixture.Notifications().ShouldContain(n => n.Message.StartsWith("Run the query again"));
    }

    [Fact]
    public async Task OpenTransaction_TakesTheEditsIn_AndIsLeftForTheTabToCommit()
    {
        var transaction = await OpenTransactionAsync();
        Rename(0, "Ada Lovelace");

        await ApplyAsync();

        _fixture.ExecutedSql.Count.ShouldBe(3);
        _fixture.ExecutedSql[1].ShouldStartWith("UPDATE");
        await _fixture.Provider.Received(1).ExecuteInTransactionAsync(
            Arg.Any<string>(), Arg.Is<string>(sql => sql.StartsWith("UPDATE")), transaction.Id, Arg.Any<CancellationToken>());
        await _fixture.Provider.DidNotReceive().BeginTransactionAsync(Arg.Any<string>());
        await _fixture.Provider.DidNotReceive().CommitTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        _tab.Transaction!.Value.StatementCount.ShouldBe(transaction.StatementCount + 1);
        _tab.Transaction.Value.RowsChanged.ShouldBe(transaction.RowsChanged + 1);
        _tab.IsExecuting.ShouldBeFalse();
        _fixture.Notifications().ShouldHaveSingleItem().Message.ShouldContain("Commit to keep them");
        _editState.HasChanges.ShouldBeFalse();
    }

    [Fact]
    public async Task OpenTransaction_FailedEdit_UndoesOnlyTheEditsAndKeepsTheTransaction()
    {
        var transaction = await OpenTransactionAsync();
        Rename(0, "Ada Lovelace");
        Rename(1, "Grace Hopper");
        _fixture.EnqueueResult(new QueryResult { RowsAffected = 1 });
        _fixture.EnqueueResult(new QueryResult { RowsAffected = 0 });

        await ApplyAsync();

        _fixture.ExecutedSql[^1].ShouldBe("ROLLBACK TO SAVEPOINT \"aion_grid_edits\"");
        await _fixture.Provider.DidNotReceive().RollbackTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
        _tab.Transaction.ShouldBe(transaction);
        _editState.HasChanges.ShouldBeTrue();
        _fixture.Notifications().ShouldHaveSingleItem().Message.ShouldContain("the transaction is still open");
    }

    [Fact]
    public async Task OpenTransaction_EndedByTheServer_StopsShowingItAsOpen()
    {
        await OpenTransactionAsync();
        Rename(0, "Ada Lovelace");
        _fixture.EnqueueResult(new QueryResult { Error = "Conversion failed", TransactionEnded = true });

        await ApplyAsync();

        _tab.HasOpenTransaction.ShouldBeFalse();
        _fixture.ExecutedSql[^1].ShouldStartWith("UPDATE");
        _editState.HasChanges.ShouldBeTrue();
        _fixture.Notifications().ShouldContain(n => n.Severity == Severity.Error && n.Message.Contains("Conversion failed"));
    }

    [Fact]
    public async Task OpenTransactionOnAnotherDatabase_RunsNothing()
    {
        _tab.DatabaseName = "other";
        await OpenTransactionAsync();
        Rename(0, "Ada Lovelace");

        await ApplyAsync();

        _fixture.ExecutedSql.ShouldBeEmpty();
        _fixture.Notifications().ShouldHaveSingleItem().Message.ShouldContain("on another database");
    }

    [Fact]
    public async Task TabThatUsesTransactions_OpensOneForTheEdits()
    {
        _tab.UseTransaction = true;
        Rename(0, "Ada Lovelace");

        await ApplyAsync();

        _tab.HasOpenTransaction.ShouldBeTrue();
        await _fixture.Provider.DidNotReceive().ExecuteQueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _fixture.Provider.DidNotReceive().CommitTransactionAsync(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task RunStartedWhileTheEditsOpenATransaction_JoinsTheSameOne()
    {
        // Arrange
        _tab.UseTransaction = true;
        Rename(0, "Lovelace");
        var begin = new TaskCompletionSource<TransactionInfo>();
        _fixture.Provider.BeginTransactionAsync(Arg.Any<string>()).Returns(begin.Task, Task.FromResult(new TransactionInfo()));

        // Act
        var applying = ApplyAsync();
        var running = _fixture.ConnectionState.ExecuteQueryAsync(_tab, "DELETE FROM logs", CancellationToken.None);
        begin.SetResult(new TransactionInfo());
        await Task.WhenAll(applying, running);

        // Assert
        await _fixture.Provider.Received(1).BeginTransactionAsync(Arg.Any<string>());
        _fixture.ExecutedSql.Last().ShouldBe("DELETE FROM logs");
    }

    [Fact]
    public async Task RunningStatement_KeepsItsSessionToItself()
    {
        Rename(0, "Ada Lovelace");
        _tab.StartExecution("SELECT pg_sleep(60)");

        await ApplyAsync();

        _fixture.ExecutedSql.ShouldBeEmpty();
        _editState.HasChanges.ShouldBeTrue();
        _fixture.Notifications().ShouldHaveSingleItem().Severity.ShouldBe(Severity.Warning);
    }

    [Fact]
    public async Task EditMadeWhileChangesAreApplied_StaysPending()
    {
        Rename(0, "Ada Lovelace");
        _fixture.Provider.ExecuteQueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Rename(1, "Grace Hopper");
                return new QueryResult { RowsAffected = 1 };
            });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        _editState.PendingChanges.ShouldHaveSingleItem().RowIndex.ShouldBe(1);
        _fixture.Published().OfType<RefreshQueryResults>().ShouldBeEmpty();
        _fixture.Notifications().ShouldContain(n => n.Message.Contains("still pending"));
    }

    [Fact]
    public async Task ChangesAppliedWhileThePlanIsShown_DoNotRunTheStatementThatWasPlanned()
    {
        Rename(0, "Ada Lovelace");
        _tab.StartExecution("SELECT * FROM orders");
        _tab.SetResult(new QueryResult(), QueryResultKind.EstimatedPlan);
        var planned = _fixture.CreateEditableResult();
        planned.Columns = [];
        planned.Rows = [];

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, planned));

        _fixture.ExecutedSql.ShouldHaveSingleItem().ShouldStartWith("UPDATE");
        _editState.HasChanges.ShouldBeFalse();
        _fixture.Published().OfType<RefreshQueryResults>().ShouldBeEmpty();
    }

    [Fact]
    public async Task ChangeUndoneWhileItIsApplied_IsReportedAsSaved()
    {
        Rename(0, "Ada Lovelace");
        _fixture.Provider.ExecuteQueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Rename(0, "Ada");
                return new QueryResult { RowsAffected = 1 };
            });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, _fixture.CreateEditableResult()));

        _fixture.Notifications().ShouldContain(n => n.Severity == Severity.Warning && n.Message.Contains("already being saved"));
        _fixture.Published().OfType<RefreshQueryResults>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RowsKeptForALaterEdit_ShowTheValuesThatWereApplied()
    {
        Rename(0, "Ada Lovelace");
        var shown = _fixture.CreateEditableResult();
        _fixture.Provider.ExecuteQueryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Rename(1, "Grace Hopper");
                return new QueryResult { RowsAffected = 1 };
            });

        await CreateSut().Consume(new ApplyPendingChanges(_tab, _editState, shown));

        shown.Rows[0]["name"].ShouldBe("Ada Lovelace");
        shown.Rows[1]["name"].ShouldBe("Grace");
    }
}
