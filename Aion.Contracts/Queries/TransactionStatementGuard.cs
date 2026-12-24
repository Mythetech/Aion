namespace Aion.Contracts.Queries;

/// <summary>
/// Finds statements typed into a tab that would end its open transaction themselves. The drivers don't tell Aion
/// when that happens, so the tab would keep showing an open transaction while every later statement commits.
/// </summary>
public static class TransactionStatementGuard
{
    public const string UnfinishedNestedTransactionMessage =
        "This starts a nested transaction and never commits it, so the Commit button would no longer save this tab's changes. " +
        "Remove BEGIN TRANSACTION, or add the COMMIT that goes with it.";

    // Reserved words that can follow ROLLBACK TRANSACTION as the next statement, so they are never a savepoint's name.
    private static readonly HashSet<string> TransactSqlStatementKeywords =
    [
        "ALTER", "BACKUP", "BEGIN", "BREAK", "BULK", "CHECKPOINT", "CLOSE", "COMMIT", "CONTINUE", "CREATE", "DBCC", "DEALLOCATE",
        "DECLARE", "DELETE", "DENY", "DROP", "ELSE", "END", "EXEC", "EXECUTE", "FETCH", "GO", "GOTO", "GRANT", "IF", "INSERT", "KILL",
        "MERGE", "OPEN", "PRINT", "RAISERROR", "READTEXT", "RECONFIGURE", "RESTORE", "RETURN", "REVERT", "REVOKE", "ROLLBACK", "SAVE",
        "SELECT", "SET", "SHUTDOWN", "THROW", "TRUNCATE", "UPDATE", "UPDATETEXT", "USE", "WAITFOR", "WHILE", "WITH", "WRITETEXT"
    ];

    /// <summary>
    /// SQL Server needs no semicolons between statements, so COMMIT and ROLLBACK, which are reserved words, count
    /// wherever they appear. A nested BEGIN TRANSACTION with its own COMMIT leaves the outer transaction open and runs.
    /// </summary>
    public static string? ForSqlServer(string query)
    {
        var words = SqlWords.Read(query, SqlWords.Syntax.SqlServer);
        if (DefinesModule(words)) return null;

        // How many BEGIN TRANSACTIONs still want their COMMIT, for the script and for each block inside it.
        var blocks = new Stack<Block>([new Block(BlockKind.Plain)]);
        var underCondition = false;
        var neverCommitted = 0;

        for (var i = 0; i < words.Count; i++)
        {
            switch (words[i])
            {
                case "BEGIN" when StartsTransaction(words, i):
                    // One that may be skipped can't be counted on to take a COMMIT outside its condition.
                    if (underCondition) neverCommitted++;
                    else blocks.Peek().Open++;
                    underCondition = false;
                    break;
                case "BEGIN":
                    blocks.Push(new Block(underCondition || WordAt(words, i + 1) == "CATCH" ? BlockKind.Conditional : BlockKind.Plain));
                    underCondition = false;
                    break;
                case "CASE":
                    blocks.Push(new Block(BlockKind.Case));
                    break;
                case "END" when blocks.Count > 1:
                    var ended = blocks.Pop();
                    if (ended.Kind == BlockKind.Conditional) neverCommitted += ended.Open;
                    else blocks.Peek().Open += ended.Open;
                    break;
                case "COMMIT":
                    if (blocks.FirstOrDefault(block => block.Open > 0) is not { } started) return Refusal("COMMIT");
                    started.Open--;
                    underCondition = false;
                    break;
                case "ROLLBACK" when !NamesSavepoint(words, i):
                    return Refusal("ROLLBACK");
                case "IF" when !IsIfExistsClause(words, i):
                case "WHILE":
                case "ELSE" when blocks.Peek().Kind != BlockKind.Case:
                    underCondition = true;
                    break;
                // The one statement a condition covers. SELECT and WITH can also be part of the condition itself.
                case { } word when word == SqlWords.Terminator
                                   || word is not ("SELECT" or "WITH" or "IF" or "ELSE" or "END") && TransactSqlStatementKeywords.Contains(word):
                    underCondition = false;
                    break;
            }
        }

        return neverCommitted + blocks.Sum(block => block.Open) > 0 ? UnfinishedNestedTransactionMessage : null;
    }

    private enum BlockKind
    {
        Plain,
        Conditional,
        Case
    }

    private sealed class Block(BlockKind kind)
    {
        public BlockKind Kind { get; } = kind;
        public int Open { get; set; }
    }

    private static bool StartsTransaction(IReadOnlyList<string> words, int begin) =>
        IsTransactionWord(WordAt(words, begin + 1))
        || WordAt(words, begin + 1) == "DISTRIBUTED" && IsTransactionWord(WordAt(words, begin + 2));

    // DROP TABLE IF EXISTS, where nothing depends on the IF. IF EXISTS as a condition goes on with a query.
    private static bool IsIfExistsClause(IReadOnlyList<string> words, int index) =>
        WordAt(words, index + 1) == "EXISTS" && WordAt(words, index + 2) is not ("SELECT" or "WITH");

    public static string? ForPostgreSql(string query) => ForStatements(SqlWords.Read(query, SqlWords.Syntax.PostgreSql));

    /// <summary>
    /// The statements of a MySQL script, as their bare words. A server can be set to treat a backslash in text as an
    /// escape or not, which decides where the text ends, so the caller gets to check both readings.
    /// </summary>
    public static IEnumerable<IReadOnlyList<string>> ReadMySqlStatements(string query, bool backslashEscapes)
    {
        var words = SqlWords.Read(query, SqlWords.Syntax.MySql with { BackslashEscapes = backslashEscapes });
        for (var start = 0; start < words.Count;)
        {
            var end = start;
            while (end < words.Count && words[end] != SqlWords.Terminator) end++;
            if (end > start) yield return words.Skip(start).Take(end - start).ToList();
            start = end + 1;
        }
    }

    public static string? ForSqlite(string query) => ForStatements(SqlWords.Read(query, SqlWords.Syntax.Sqlite));

    public static string? ForLiteDb(string query) => ForStatements(SqlWords.Read(query, SqlWords.Syntax.LiteDb));

    private static string? ForStatements(IReadOnlyList<string> words)
    {
        var insideBody = false;
        for (var start = 0; start < words.Count;)
        {
            var end = start;
            while (end < words.Count && words[end] != SqlWords.Terminator) end++;

            var statement = words.Skip(start).Take(end - start).ToList();
            start = end + 1;
            if (statement.Count == 0) continue;

            if (statement[0] == "END" && insideBody)
            {
                insideBody = false;
                continue;
            }

            if (EndsTransaction(statement)) return Refusal(statement[0]);
            insideBody |= OpensBody(statement);
        }

        return null;
    }

    private static bool EndsTransaction(List<string> statement) => statement[0] switch
    {
        "COMMIT" or "END" or "ABORT" => true,
        "ROLLBACK" => !statement.Take(3).Contains("TO"),
        "PREPARE" => WordAt(statement, 1) == "TRANSACTION",
        // LiteDB reopens the whole file for this and drops the transaction without an error.
        "REBUILD" => true,
        _ => false
    };

    /// <summary>
    /// A SQLite trigger and a PostgreSQL BEGIN ATOMIC function hold statements of their own and close with END.
    /// </summary>
    private static bool OpensBody(List<string> statement)
    {
        if (statement[0] != "CREATE") return false;

        var begin = statement.IndexOf("BEGIN");
        return begin > 0 && (statement.Take(4).Contains("TRIGGER") || WordAt(statement, begin + 1) == "ATOMIC");
    }

    // CREATE PROCEDURE and the like take the rest of the batch as their body, which only runs when they are called.
    private static bool DefinesModule(IReadOnlyList<string> words) =>
        WordAt(words, 0) is "CREATE" or "ALTER"
        && words.Skip(1).SkipWhile(word => word is "OR" or "ALTER").FirstOrDefault() is "PROC" or "PROCEDURE" or "FUNCTION" or "TRIGGER";

    private static bool NamesSavepoint(IReadOnlyList<string> words, int rollback) =>
        IsTransactionWord(WordAt(words, rollback + 1))
        && WordAt(words, rollback + 2) is { } name
        && name != SqlWords.Terminator
        && !TransactSqlStatementKeywords.Contains(name);

    private static bool IsTransactionWord(string? word) => word is "TRAN" or "TRANSACTION";

    private static string? WordAt(IReadOnlyList<string> words, int index) => index < words.Count ? words[index] : null;

    private static string Refusal(string keyword) =>
        $"Use the Commit and Rollback buttons to end the transaction. Running {keyword} directly would end it without Aion knowing.";
}
