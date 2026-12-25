using Aion.Contracts.Queries;
using Microsoft.Data.SqlClient;

namespace Aion.Core.Database.SqlServer;

public static class SqlServerErrors
{
    private const byte LostConnectionSeverity = 20;

    // SqlClient can raise this error before it marks the connection as closed, so the connection's state can't be relied on yet.
    public static bool LostConnection(Exception exception) =>
        exception is SqlException { Class: >= LostConnectionSeverity };

    public static QueryError ToQueryError(Exception exception, string sql, string? rawOverride = null)
    {
        var raw = rawOverride ?? exception.Message;
        if (exception is not SqlException sqlServer)
        {
            return QueryErrorNormalizer.Normalize(raw, sql);
        }

        return QueryErrorNormalizer.Normalize(raw, sql, new EngineErrorDetails
        {
            Code = $"Msg {sqlServer.Number}",
            Line = sqlServer.LineNumber > 0 ? sqlServer.LineNumber : null
        });
    }
}
