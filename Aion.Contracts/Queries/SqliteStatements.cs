namespace Aion.Contracts.Queries;

/// <summary>
/// What a SQLite script does, judged by its bare words so comments, names and text don't count.
/// </summary>
public static class SqliteStatements
{
    public static bool MayChangeData(string query)
    {
        var words = SqlWords.Read(query, SqlWords.Syntax.Sqlite);
        return words.Where((word, i) => word switch
        {
            "INSERT" or "UPDATE" or "DELETE" or "CREATE" or "ALTER" or "DROP" or "VACUUM" or "REINDEX" => true,
            // Without INTO it is the replace() function.
            "REPLACE" => i + 1 < words.Count && words[i + 1] == "INTO",
            _ => false
        }).Any();
    }
}
