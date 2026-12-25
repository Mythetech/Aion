using SqliteWasmBlazor;

namespace Aion.Web.Services;

public interface ISqliteWasmInitializer
{
    Task InitializeAsync();
}

public class SqliteWasmInitializer : ISqliteWasmInitializer
{
    // The library never reports a worker script that fails to load, so without a limit the wait has no end.
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly IServiceProvider _serviceProvider;

    public SqliteWasmInitializer(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public async Task InitializeAsync()
    {
        using var limit = new CancellationTokenSource(StartLimit);
        await _serviceProvider.InitializeSqliteWasmAsync(limit.Token);
    }
}
