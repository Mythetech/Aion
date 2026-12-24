using Aion.Contracts.Queries;
using Shouldly;

namespace Aion.Test.Unit.Querying;

public class TransactionStatementGuardTests
{
    [Theory]
    [InlineData("COMMIT")]
    [InlineData("update t set a = 1 commit")]
    [InlineData("ROLLBACK")]
    [InlineData("ROLLBACK TRANSACTION")]
    [InlineData("ROLLBACK TRAN\nDELETE FROM t")]
    [InlineData("BEGIN TRAN; DELETE FROM t; COMMIT; COMMIT;")]
    [InlineData("BEGIN TRANSACTION")]
    [InlineData("BEGIN DISTRIBUTED TRAN")]
    [InlineData("IF @@TRANCOUNT = 0 BEGIN TRANSACTION; UPDATE t SET a = 1; COMMIT")]
    [InlineData("IF @@TRANCOUNT = 0 BEGIN SET @started = 1; BEGIN TRAN; END; UPDATE t SET a = 1; COMMIT")]
    [InlineData("IF @a = 1 PRINT 'x' ELSE BEGIN TRAN; COMMIT")]
    [InlineData("IF EXISTS (SELECT 1 FROM t) BEGIN TRAN; COMMIT")]
    [InlineData("BEGIN TRAN; COMMIT; WHILE 1 = 1 BEGIN COMMIT END")]
    [InlineData("IF @a = 1 BEGIN BEGIN TRAN; DELETE FROM t; END")]
    [InlineData("IF @@TRANCOUNT = 0 BEGIN BEGIN TRAN END; UPDATE t SET a = 1; COMMIT")]
    [InlineData("/* a /* nested */ comment */ COMMIT")]
    [InlineData("SELECT 'it''s' COMMIT")]
    public void SqlServer_RefusesWhatEndsOrOutlivesTheTransaction(string sql) =>
        TransactionStatementGuard.ForSqlServer(sql).ShouldNotBeNull();

    [Theory]
    [InlineData("SELECT 'COMMIT', \"COMMIT\", [ROLLBACK] -- COMMIT")]
    [InlineData("SELECT /* ROLLBACK */ committed FROM t")]
    [InlineData("SAVE TRAN sp; ROLLBACK TRAN sp;")]
    [InlineData("IF 1 = 1 DELETE FROM t; BEGIN TRAN; DELETE FROM t; COMMIT")]
    [InlineData("IF OBJECT_ID('tempdb..#t') IS NOT NULL DROP TABLE #t\nBEGIN TRAN\nDELETE FROM t\nCOMMIT")]
    [InlineData("DROP TABLE IF EXISTS #t\nBEGIN TRAN\nDELETE FROM t\nCOMMIT")]
    [InlineData("SELECT CASE WHEN a = 1 THEN 2 ELSE 3 END FROM t BEGIN TRAN DELETE FROM t COMMIT")]
    [InlineData("IF @a = 1 BEGIN BEGIN TRAN; DELETE FROM t; COMMIT; END")]
    [InlineData("BEGIN BEGIN TRAN; DELETE FROM t; END; COMMIT")]
    [InlineData("ROLLBACK TRANSACTION [my savepoint]")]
    [InlineData("ROLLBACK TRANSACTION @name")]
    [InlineData("BEGIN TRY BEGIN TRAN; UPDATE t SET a = 1; COMMIT; END TRY BEGIN CATCH THROW; END CATCH")]
    [InlineData("CREATE OR ALTER PROCEDURE p AS BEGIN TRAN; IF 1 = 1 ROLLBACK ELSE COMMIT")]
    public void SqlServer_RunsEverythingElse(string sql) =>
        TransactionStatementGuard.ForSqlServer(sql).ShouldBeNull();

    [Theory]
    [InlineData("SELECT 1; COMMIT WORK")]
    [InlineData("END TRANSACTION")]
    [InlineData("ABORT")]
    [InlineData("ROLLBACK AND CHAIN")]
    [InlineData("SELECT $$;$$; ROLLBACK")]
    [InlineData(@"SELECT E'\''; COMMIT; --'")]
    [InlineData("prepare transaction 'x'")]
    public void PostgreSql_RefusesWhatEndsTheTransaction(string sql) =>
        TransactionStatementGuard.ForPostgreSql(sql).ShouldNotBeNull();

    [Theory]
    [InlineData("SELECT '; COMMIT;', \"commit\" /* ; COMMIT; */")]
    [InlineData("ROLLBACK TO before_delete")]
    [InlineData("ROLLBACK WORK TO SAVEPOINT before_delete")]
    [InlineData("DO $body$ BEGIN PERFORM 1; END; $body$")]
    [InlineData("CREATE FUNCTION f() RETURNS int BEGIN ATOMIC SELECT 1; SELECT 2; END;")]
    [InlineData("PREPARE q AS SELECT 1")]
    [InlineData("COMMENT ON TABLE t IS 'x'")]
    [InlineData("BEGIN")]
    public void PostgreSql_RunsEverythingElse(string sql) =>
        TransactionStatementGuard.ForPostgreSql(sql).ShouldBeNull();

    [Theory]
    [InlineData("COMMIT")]
    [InlineData("END")]
    [InlineData("ROLLBACK TRANSACTION")]
    [InlineData("/* /* */ COMMIT")]
    [InlineData("CREATE TRIGGER r AFTER INSERT ON t BEGIN DELETE FROM u; END; END;")]
    public void Sqlite_RefusesWhatEndsTheTransaction(string sql) =>
        TransactionStatementGuard.ForSqlite(sql).ShouldNotBeNull();

    [Theory]
    [InlineData("CREATE TEMP TRIGGER r AFTER INSERT ON t BEGIN DELETE FROM u; INSERT INTO v VALUES (1); END;")]
    [InlineData("SELECT CASE WHEN 1 THEN 2 END; SELECT `end`, [commit] FROM t")]
    [InlineData("ROLLBACK TRANSACTION TO before_delete")]
    [InlineData("RELEASE before_delete")]
    public void Sqlite_RunsEverythingElse(string sql) =>
        TransactionStatementGuard.ForSqlite(sql).ShouldBeNull();

    [Theory]
    [InlineData("COMMIT")]
    [InlineData("rollback;")]
    public void LiteDb_RefusesWhatEndsTheTransaction(string sql) =>
        TransactionStatementGuard.ForLiteDb(sql).ShouldNotBeNull();

    [Fact]
    public void LiteDb_ReadsEscapedQuotes() =>
        TransactionStatementGuard.ForLiteDb(@"SELECT 'a\'; COMMIT; ' FROM t").ShouldBeNull();
}
