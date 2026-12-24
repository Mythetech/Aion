namespace Aion.Components.Connections;

/// <summary>
/// The database session a tab's statements, edits, lookups, Commit and Rollback share. A session runs one thing at a
/// time, so each takes a turn on it, and never waits for another turn while it has one.
/// </summary>
internal sealed class TabSession
{
    private readonly SemaphoreSlim _turns = new(1, 1);
    private CancellationTokenSource _abandoned = new();

    public async Task<IDisposable> TakeTurnAsync(CancellationToken cancellationToken)
    {
        await _turns.WaitAsync(cancellationToken);
        return new Turn(_turns);
    }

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
