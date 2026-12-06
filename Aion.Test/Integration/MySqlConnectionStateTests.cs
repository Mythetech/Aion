using Aion.Core.Database;
using Aion.Contracts.Database;
using Microsoft.Extensions.Logging;
using Testcontainers.MySql;

namespace Aion.Test.Integration;

public class MySqlConnectionStateTests : ConnectionStateTestBase
{
    private readonly MySqlContainer _container;
    
    protected override IDatabaseProvider Provider => new MySqlProvider(LoggerFactory.Create((builder) => { }).CreateLogger<MySqlProvider>());
    protected override string ConnectionString => _container.GetConnectionString();

    public MySqlConnectionStateTests() 
    {
        _container = new MySqlBuilder()
            .WithImage("mysql:8.0")
            .WithUsername("root")
            .WithPassword("test")
            .WithEnvironment("MYSQL_ROOT_PASSWORD", "test")
            .WithPortBinding(3306, true)
            .WithAutoRemove(true)
            .Build();
    }

    public override async Task InitializeAsync()
    {
        await _container.StartAsync();
        await SetupTestDatabase();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _container.DisposeAsync();
        await base.DisposeAsyncCore();
    }
} 