using Aion.Core.Database.SqlServer;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Aion.Test.Unit.Database;

public class SqlServerErrorsTests
{
    [Fact]
    public async Task ConnectionThatCannotBeReached_CountsAsLost()
    {
        await using var connection = new SqlConnection("Server=tcp:127.0.0.1,1;User Id=sa;Password=x;Connect Timeout=5;ConnectRetryCount=0;Pooling=false");

        var error = await Should.ThrowAsync<SqlException>(() => connection.OpenAsync());

        SqlServerErrors.LostConnection(error).ShouldBeTrue();
    }

    [Fact]
    public void OtherErrors_DoNotCountAsALostConnection()
    {
        SqlServerErrors.LostConnection(new InvalidOperationException("busy")).ShouldBeFalse();
    }
}
