using Aion.Components.Connections;
using Aion.Components.History;
using Aion.Components.Querying;
using Aion.Contracts.Database;
using Microsoft.Extensions.Logging;

namespace Aion.Web.Services;

public class StorageRestoreService
{
    private readonly IndexedDbStorageService _storage;
    private readonly ConnectionState _connectionState;
    private readonly QueryState _queryState;
    private readonly HistoryState _historyState;
    private readonly IDatabaseProviderFactory _providerFactory;
    private readonly ISqliteWasmInitializer _sqliteInitializer;
    private readonly ILogger<StorageRestoreService> _logger;

    private Task? _restore;

    public StorageRestoreService(
        IndexedDbStorageService storage,
        ConnectionState connectionState,
        QueryState queryState,
        HistoryState historyState,
        IDatabaseProviderFactory providerFactory,
        ISqliteWasmInitializer sqliteInitializer,
        ILogger<StorageRestoreService> logger)
    {
        _storage = storage;
        _connectionState = connectionState;
        _queryState = queryState;
        _historyState = historyState;
        _providerFactory = providerFactory;
        _sqliteInitializer = sqliteInitializer;
        _logger = logger;
    }

    /// <summary>What couldn't be restored, for the user, or null when everything was.</summary>
    public string? Problem { get; private set; }

    public bool LoadedConnections { get; private set; }

    public bool HasRestoredData => _connectionState.Connections.Count > 0;

    // App and WebLayout both wait on the restore, so every caller shares one run instead of reloading
    // connections a second time while the first load is still in flight.
    public Task RestoreAsync() => _restore ??= RestoreCoreAsync();

    private async Task RestoreCoreAsync()
    {
        // Each step runs even when an earlier one fails, so one broken engine never hides the rest of the user's data.
        var sqliteStarted = await TryAsync(_sqliteInitializer.InitializeAsync, "start SQLite");
        await TryAsync(OpenDatabasesAsync, "open the stored databases");
        LoadedConnections = await TryAsync(_connectionState.InitializeAsync, "load connections");
        var loadedQueries = await TryAsync(_queryState.InitializeAsync, "load queries") && !_queryState.FailedToLoad;

        Problem = (LoadedConnections && loadedQueries, sqliteStarted) switch
        {
            (false, _) => "Some of your saved data couldn't be loaded. Reload the page to try again.",
            (_, false) => "SQLite couldn't start, so SQLite databases can't be opened. Reload the page to try again.",
            _ => null
        };

        await _historyState.InitializeAsync();
    }

    private async Task OpenDatabasesAsync()
    {
        foreach (var meta in await _storage.LoadDatabaseMetasAsync())
        {
            await TryAsync(
                () => _providerFactory.GetProvider(meta.Type) is IManagedDatabaseProvider managed ? managed.EnsureDatabaseAsync(meta.Name) : Task.CompletedTask,
                $"open {meta.Name}");
        }
    }

    private async Task<bool> TryAsync(Func<Task> step, string description)
    {
        try
        {
            await step();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Restoring saved data failed to {Step}", description);
            return false;
        }
    }
}
