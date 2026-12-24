namespace Aion.Components.Connections;

/// <summary>
/// The database session a tab's statements, edits, lookups, Commit and Rollback share. A session runs one thing at a
/// time, so each takes a turn on it, and never waits for another turn while it has one.
/// </summary>
internal sealed class TabSession
{
    private readonly SemaphoreSlim _turns = new(1, 1);
    private CancellationTokenSource _abandoned = new();

    /// <summary>Whether the tab is gone, so nothing may start on its session any more.</summary>
    public bool IsClosed { get; private set; }

    public void Close() => IsClosed = true;

    /// <exception cref="OperationCanceledException">The wait was cancelled, or the tab is closed.</exception>
    public async Task<IDisposable> TakeTurnAsync(CancellationToken cancellationToken)
    {
        await _turns.WaitAsync(cancellationToken);
        if (!IsClosed) return new Turn(_turns);

        _turns.Release();
        throw new OperationCanceledException("The tab was closed.");
    }

    /// <summary>A turn to clean up in, which a closed tab still gets. Null when the turn before it does not end in time.</summary>
    public async Task<IDisposable?> TakeLastTurnAsync(TimeSpan patience) =>
        await _turns.WaitAsync(patience) ? new Turn(_turns) : null;

    /// <summary>A cancellation for one run that <see cref="CancelRunsAsync"/> also triggers, even while it waits for its turn.</summary>
    public CancellationTokenSource StartRun(CancellationToken cancellationToken) =>
        CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abandoned.Token);

    /// <summary>Stops what is running or waiting now. What starts later is not affected.</summary>
    public Task CancelRunsAsync() => Interlocked.Exchange(ref _abandoned, new CancellationTokenSource()).CancelAsync();

    private sealed class Turn(SemaphoreSlim turns) : IDisposable
    {
        public void Dispose() => turns.Release();
    }
}
