using System.Threading.Channels;
using Aion.Components.Connections;
using Mythetech.Framework.Infrastructure.MessageBus;
using Aion.Components.Querying.Commands;
using Aion.Contracts.Connections;
using Aion.Contracts.Queries;
using Aion.Components.Querying.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aion.Components.Querying;

/// <summary>
/// The open query tabs. Tabs are a workspace that outlives the app: every change is written through
/// <see cref="IQuerySaveService"/> once edits pause, and a tab shows as unsaved until its text is in storage.
/// </summary>
public class QueryState : IConsumer<QueryChanged>
{
    public static readonly TimeSpan DefaultAutoSaveDelay = TimeSpan.FromSeconds(1);

    private readonly IMessageBus _messageBus;
    private readonly IQuerySaveService _saveService;
    private readonly ILogger<QueryState> _logger;
    private readonly TimeSpan _autoSaveDelay;

    // Edits arrive faster than storage should be written, so they only signal this channel and the save
    // loop writes once they pause. One pending signal is enough because each save covers every tab.
    private readonly Channel<bool> _saveRequests = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _autoSaving;
    private int _changes;
    private int _savedChanges;

    public event Action? StateChanged;

    public event Func<Task>? ActiveQueryTextChanged;

    /// <summary>Raised for a change that storage should also get.</summary>
    protected void OnStateChanged()
    {
        RequestSave();
        StateChanged?.Invoke();
    }

    /// <summary>Raised for a change that only affects what is on screen, such as the active tab.</summary>
    private void OnViewChanged() => StateChanged?.Invoke();

    public List<QueryModel> Queries { get; private set; } = [new() { Name = "Query1" }];

    public QueryModel? Active { get; private set; }

    private Task? _initialization;

    /// <param name="autoSaveDelay">How long edits must pause before tabs are written; defaults to <see cref="DefaultAutoSaveDelay"/>.</param>
    public QueryState(IMessageBus messageBus, IQuerySaveService saveService, ILogger<QueryState>? logger = null, TimeSpan? autoSaveDelay = null)
    {
        _messageBus = messageBus;
        _saveService = saveService;
        _logger = logger ?? NullLogger<QueryState>.Instance;
        _autoSaveDelay = autoSaveDelay ?? DefaultAutoSaveDelay;
    }

    /// <summary>
    /// Loads the saved tabs. The editor and the web app's storage restore both call this; every caller waits
    /// for the same load, so the editor can't start showing the default tab while the saved ones arrive.
    /// </summary>
    public Task InitializeAsync() => _initialization ??= LoadSavedTabsAsync();

    /// <summary>Whether the saved tabs couldn't be read, so the default tab is shown instead.</summary>
    public bool FailedToLoad { get; private set; }

    private async Task LoadSavedTabsAsync()
    {
        IEnumerable<QueryModel>? queries = null;
        try
        {
            queries = await _saveService.LoadQueriesAsync();
        }
        catch (Exception ex)
        {
            // The app stays usable with the default tab; the saved tabs stay in storage for the next start.
            _logger.LogError(ex, "Failed to load the saved query tabs");
            FailedToLoad = true;
        }

        if (queries?.Count() >= 1)
        {
            Queries = [..queries];
            NormalizeOrder();
            foreach (var q in Queries)
            {
                q.SavedQuery = q.Query;
            }
        }

        SetActive(Queries.First());
        OnViewChanged();
        _loaded.TrySetResult();
    }

    private QueryModel AddQueryInternal(QueryModel query)
    {
        query.Order = Queries.Count;
        Queries.Add(query);
        SetActive(query);
        OnStateChanged();

        return query;
    }

    public QueryModel AddQuery(string? name = "Untitled")
    {
        var query = new QueryModel
        {
            Name = name,
            SavedQuery = "",
        };

        return AddQueryInternal(query);
    }

    public QueryModel Clone(QueryModel query)
    {
        var clone = query.Clone(true);

        return AddQueryInternal(clone);
    }

    // Closing a tab takes it out of the list before its saved copy is deleted, here and in the Close methods
    // below, so a save that runs while the delete is in flight never writes the closed tab back.
    public async Task Remove(QueryModel query)
    {
        Queries.RemoveAll(x => x.Id == query.Id);

        if (Active == null || Active?.Id == query.Id)
        {
            var newActive = Queries?.FirstOrDefault();
            if (newActive != null)
            {
                SetActive(newActive);
            }
            else
            {
                AddQuery();
            }
        }

        OnStateChanged();

        // Last, because it can wait on the closed tab's transaction, which must not stay on screen meanwhile.
        await _messageBus.PublishAsync(new DeleteQuery(query));
    }

    public void SetActive(QueryModel query)
    {
        Active = Queries.FirstOrDefault(x => x.Id.Equals(query?.Id));

        if (Active == null) return;

        OnViewChanged();
    }

    /// <param name="executedFrom">
    /// Where the run text started in the tab's SQL when only a selection was run, so the error's
    /// position can be moved from the selection into the whole text.
    /// </param>
    /// <param name="sourceText">
    /// The tab's whole text when the run started. Edits made while the statement ran are not what the
    /// error's position refers to.
    /// </param>
    public void SetResult(QueryModel query, QueryResult result, (int Line, int Column)? executedFrom = null, string? sourceText = null)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));

        if (q == null) return;

        if (executedFrom is var (line, column) && result.ErrorDetail is { } error)
        {
            result.ErrorDetail = error.ShiftedTo(line, column);
        }

        q.Result = result;
        q.ResultSourceText = sourceText ?? q.Query;

        OnViewChanged();
    }

    public void UpdateQueryConnection(QueryModel query, ConnectionModel connection)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null) return;

        q.ConnectionId = connection.Id;
        q.DatabaseName = DefaultDatabase.For(connection);

        OnStateChanged();
    }

    /// <summary>Points the tab at one database on a connection, such as a database picked from another connection.</summary>
    public void UpdateQueryConnection(QueryModel query, ConnectionModel connection, string databaseName)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null) return;

        q.ConnectionId = connection.Id;
        q.DatabaseName = databaseName;

        OnStateChanged();
    }

    /// <summary>
    /// Whether the tab's runs start a transaction. Left alone while one is open: every run joins the open
    /// transaction anyway, and only Commit or Rollback ends it.
    /// </summary>
    public void SetUseTransaction(QueryModel query, bool useTransaction)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null || q.HasOpenTransaction) return;

        q.UseTransaction = useTransaction;

        OnStateChanged();
    }

    public void SetIncludeEstimatedPlan(QueryModel query, bool include)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null) return;

        q.IncludeEstimatedPlan = include;

        OnStateChanged();
    }

    public void SetIncludeActualPlan(QueryModel query, bool include)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null) return;

        q.IncludeActualPlan = include;

        OnStateChanged();
    }

    public void UpdateQueryDatabase(QueryModel query, string databaseName)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null) return;

        q.DatabaseName = databaseName;

        OnStateChanged();
    }

    /// <summary>
    /// Replaces a tab's text from outside the editor, such as formatting, and has the editor show it.
    /// </summary>
    public async Task UpdateQueryText(QueryModel query, string queryText)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null) return;

        q.Query = queryText;

        OnStateChanged();

        if (IsActive(query))
        {
            await ActiveQueryTextChanged?.Invoke()!;
        }
    }

    /// <summary>
    /// Records text typed into the editor. The editor already shows it, so it is not asked to reload,
    /// and <see cref="StateChanged"/> is raised only when the tab's unsaved mark appears or goes away,
    /// so typing doesn't re-render the page on every key.
    /// </summary>
    public void EditQueryText(QueryModel query, string text)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query.Id));
        if (q == null || q.Query == text) return;

        var wasDirty = q.IsDirty;
        q.Query = text;
        RequestSave();

        if (q.IsDirty != wasDirty)
        {
            OnViewChanged();
        }
    }

    public void RenameActiveQuery(string name) => RenameQuery(Active, name);

    public void RenameQuery(QueryModel? query, string name)
    {
        var q = Queries.FirstOrDefault(x => x.Id.Equals(query?.Id));
        if (q == null) return;

        q.Name = name;

        OnStateChanged();
    }

    public void ReorderQuery(Guid queryId, int newIndex)
    {
        var query = Queries.FirstOrDefault(q => q.Id == queryId);
        if (query == null) return;

        Queries.Remove(query);
        Queries.Insert(Math.Clamp(newIndex, 0, Queries.Count), query);
        NormalizeOrder();
        OnStateChanged();
    }

    public async Task CloseOthers(QueryModel query)
    {
        var toRemove = Queries.Where(q => q.Id != query.Id).ToList();
        Queries.RemoveAll(q => q.Id != query.Id);

        SetActive(query);
        NormalizeOrder();
        OnStateChanged();

        foreach (var q in toRemove)
        {
            await _messageBus.PublishAsync(new DeleteQuery(q));
        }
    }

    public async Task CloseAllTabs()
    {
        var toRemove = Queries.ToList();
        Queries.Clear();
        AddQuery();

        foreach (var q in toRemove)
        {
            await _messageBus.PublishAsync(new DeleteQuery(q));
        }
    }

    public async Task CloseToRight(QueryModel query)
    {
        var toRemove = Queries.Where(q => q.Order > query.Order).ToList();
        Queries.RemoveAll(toRemove.Contains);

        if (Active != null && !Queries.Contains(Active))
        {
            SetActive(query);
        }

        NormalizeOrder();
        OnStateChanged();

        foreach (var q in toRemove)
        {
            await _messageBus.PublishAsync(new DeleteQuery(q));
        }
    }

    public void DetachConnection(Guid connectionId)
    {
        var attached = Queries.Where(q => q.ConnectionId == connectionId).ToList();
        if (attached.Count == 0) return;

        foreach (var query in attached)
        {
            query.ConnectionId = null;
            query.DatabaseName = null;
        }

        OnStateChanged();
    }

    /// <summary>
    /// Writes the tab to storage now, as Save Query and Run do, and clears its unsaved mark.
    /// </summary>
    public async Task SaveAsync(QueryModel query)
    {
        var q = Queries.FirstOrDefault(x => x.Id == query.Id);
        if (q == null) return;

        await SaveTabAsync(q);
        OnViewChanged();
    }

    /// <summary>
    /// Writes every open tab to storage now and clears their unsaved marks.
    /// </summary>
    public async Task SaveAllAsync()
    {
        foreach (var query in Queries.ToList())
        {
            await SaveTabAsync(query);
        }

        OnViewChanged();
    }

    private async Task SaveTabAsync(QueryModel query)
    {
        // Captured before the write starts: text typed while it is in flight isn't in storage yet.
        var text = query.Query;
        await _saveService.SaveQueryAsync(query);
        query.SavedQuery = text;
    }

    private void RequestSave()
    {
        _changes++;
        _saveRequests.Writer.TryWrite(true);
    }

    /// <summary>
    /// Writes the open tabs when they have changes storage doesn't have yet, for an app that is about to close.
    /// Gives up after <paramref name="limit"/>, so storage that never answers can't keep the app open.
    /// </summary>
    public async Task SaveBeforeClosingAsync(TimeSpan limit)
    {
        // Until the saved tabs are loaded, the only tab is the default one, which must not be added to them.
        if (!_loaded.Task.IsCompleted || _savedChanges == _changes) return;

        try
        {
            await SaveOpenTabsAsync().WaitAsync(limit);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "The query tabs were not saved within {Limit} of closing", limit);
        }
    }

    /// <summary>
    /// Writes the open tabs each time edits pause, until cancelled. <see cref="QueryAutoSaver"/> runs it
    /// for the app's lifetime so the tabs are only ever read and written on the UI dispatcher.
    /// </summary>
    public async Task SaveWhenEditsPauseAsync(CancellationToken cancellationToken)
    {
        if (_autoSaving) throw new InvalidOperationException("The query tabs are already being saved automatically.");
        _autoSaving = true;

        try
        {
            // Nothing is written until the saved tabs are loaded, so a save can never replace them with
            // the default tab.
            await _loaded.Task.WaitAsync(cancellationToken);

            var requests = _saveRequests.Reader;
            while (await requests.WaitToReadAsync(cancellationToken))
            {
                // Keep waiting while changes keep arriving so a burst of typing is written once.
                while (requests.TryRead(out _))
                {
                    await Task.Delay(_autoSaveDelay, cancellationToken);
                }

                await SaveOpenTabsAsync();
            }
        }
        finally
        {
            _autoSaving = false;
        }
    }

    private async Task SaveOpenTabsAsync()
    {
        var changes = _changes;
        var allSaved = true;
        var markCleared = false;
        foreach (var query in Queries.ToList())
        {
            // A tab closed while earlier tabs were being written must not be written back after its delete.
            if (!Queries.Contains(query)) continue;

            var wasDirty = query.IsDirty;
            try
            {
                await SaveTabAsync(query);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to save query tab {QueryId}", query.Id);
                allSaved = false;
            }

            markCleared |= wasDirty && !query.IsDirty;
        }

        if (allSaved) _savedChanges = Math.Max(_savedChanges, changes);

        // Most saves follow a change that was already announced; announcing them again would re-render
        // every view, such as the results grid, for nothing on screen.
        if (markCleared)
        {
            OnViewChanged();
        }
    }

    private void NormalizeOrder()
    {
        for (int i = 0; i < Queries.Count; i++)
        {
            Queries[i].Order = i;
        }
    }

    private bool IsActive(QueryModel query)
    {
        return Active?.Id.Equals(query.Id) ?? false;
    }

    public Task Consume(QueryChanged message)
    {
        OnStateChanged();
        return Task.CompletedTask;
    }
}
