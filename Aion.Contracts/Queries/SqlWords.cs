namespace Aion.Contracts.Queries;

/// <summary>
/// Splits SQL into its bare words and statement terminators, leaving out comments and the contents of quotes, so a
/// keyword in a text value or a comment is never mistaken for a statement.
/// </summary>
internal static class SqlWords
{
    public const string Terminator = ";";

    // Stands for a quoted name or text, whose contents are never a keyword.
    public const string Quoted = "'";

    public sealed record Syntax(bool NestedComments = false, bool Brackets = false, bool Backticks = false,
        bool DollarQuotes = false, bool EscapeStrings = false, bool BackslashEscapes = false, bool MySqlComments = false)
    {
        public static readonly Syntax SqlServer = new(NestedComments: true, Brackets: true);
        public static readonly Syntax PostgreSql = new(NestedComments: true, DollarQuotes: true, EscapeStrings: true);
        public static readonly Syntax Sqlite = new(Brackets: true, Backticks: true);
        public static readonly Syntax MySql = new(Backticks: true, BackslashEscapes: true, MySqlComments: true);
        public static readonly Syntax LiteDb = new(BackslashEscapes: true);
    }

    public static IReadOnlyList<string> Read(string sql, Syntax syntax)
    {
        var words = new List<string>();
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (StartsLineComment(sql, i, syntax))
            {
                var newline = sql.IndexOfAny(['\n', '\r'], i);
                i = newline < 0 ? sql.Length : newline + 1;
            }
            else if (syntax.MySqlComments && string.CompareOrdinal(sql, i, "/*!", 0, 3) == 0)
            {
                // The server runs what is inside, so its words count like any others.
                i += 3;
            }
            else if (c == '/' && At(sql, i + 1) == '*')
            {
                i = SkipComment(sql, i, syntax.NestedComments);
            }
            else if (c is '\'' or '"' || c == '`' && syntax.Backticks || c == '[' && syntax.Brackets)
            {
                i = SkipQuoted(sql, i, c == '[' ? ']' : c, syntax.BackslashEscapes && c != '`');
                words.Add(Quoted);
            }
            else if (c == '$' && syntax.DollarQuotes && DollarTag(sql, i) is { } tag)
            {
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + tag.Length;
                words.Add(Quoted);
            }
            else if (c == ';')
            {
                words.Add(Terminator);
                i++;
            }
            else if (IsWordChar(c))
            {
                var start = i;
                while (i < sql.Length && IsWordChar(sql[i]) && !StartsLineComment(sql, i, syntax)) i++;

                var word = sql[start..i].ToUpperInvariant();
                if (word == "E" && syntax.EscapeStrings && At(sql, i) == '\'')
                {
                    i = SkipQuoted(sql, i, '\'', backslashEscapes: true);
                    word = Quoted;
                }

                words.Add(word);
            }
            else
            {
                i++;
            }
        }

        return words;
    }

    // MySQL reads 1--1 as arithmetic, and # as a comment even inside a word.
    private static bool StartsLineComment(string sql, int index, Syntax syntax) =>
        sql[index] == '-' && At(sql, index + 1) == '-' && (!syntax.MySqlComments || At(sql, index + 2) <= ' ')
        || syntax.MySqlComments && sql[index] == '#';

    private static char At(string sql, int index) => index < sql.Length ? sql[index] : '\0';

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$';

    private static int SkipQuoted(string sql, int open, char close, bool backslashEscapes)
    {
        for (var i = open + 1; i < sql.Length; i++)
        {
            if (backslashEscapes && sql[i] == '\\')
            {
                i++;
            }
            else if (sql[i] == close)
            {
                if (At(sql, i + 1) != close) return i + 1;
                i++;
            }
        }

        return sql.Length;
    }

    private static int SkipComment(string sql, int start, bool nested)
    {
        var depth = 1;
        for (var i = start + 2; i < sql.Length; i++)
        {
            if (sql[i] == '*' && At(sql, i + 1) == '/')
            {
                i++;
                if (--depth == 0) return i + 1;
            }
            else if (nested && sql[i] == '/' && At(sql, i + 1) == '*')
            {
                i++;
                depth++;
            }
        }

        return sql.Length;
    }

    private static string? DollarTag(string sql, int start)
    {
        var end = start + 1;
        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;

        return At(sql, end) == '$' && !char.IsDigit(At(sql, start + 1)) ? sql[start..(end + 1)] : null;
    }
}
