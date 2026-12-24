namespace Aion.Core.Database;

/// <summary>What a tab is told when its transaction ends without the Commit or Rollback button.</summary>
internal static class EndedTransactionText
{
    public const string BeforeStatement =
        "This transaction had already ended on the server, so the statement was not run.";

    public const string ByStatement =
        "This statement ended the transaction. Check your data to see whether its changes were kept.";

    public const string Cancelled =
        "Query cancelled. The server also rolled back the whole transaction, so none of its changes were kept.";

    public static string RolledBack(string engine) =>
        $"{engine} rolled back the whole transaction, so none of its changes were kept.";
}
