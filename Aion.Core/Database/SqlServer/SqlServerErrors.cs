using Aion.Contracts.Queries;
using Microsoft.Data.SqlClient;

namespace Aion.Core.Database.SqlServer;

public static class SqlServerErrors
{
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
