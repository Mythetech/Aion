using System.Collections.Concurrent;
using LiteDB;

namespace Aion.Core.Database.LiteDB;

/// <summary>
/// One open LiteDB transaction with a thread of its own. LiteDB ties a transaction to the thread that began it, and a
/// statement run from any other thread commits by itself.
/// </summary>
internal sealed class LiteDBTransaction
{
    private readonly BlockingCollection<Action> _work = [];
    private LiteDatabase? _database;

    private LiteDBTransaction()
    {
        new Thread(Work) { IsBackground = true, Name = "LiteDB transaction" }.Start();
    }

    public static async Task<LiteDBTransaction> BeginAsync(string connectionString)
    {
        var transaction = new LiteDBTransaction();
        try
        {
            await transaction.RunAsync(() =>
            {
                transaction._database = new LiteDatabase(connectionString);
                return transaction._database.BeginTrans();
            });
            return transaction;
        }
        catch
        {
            await transaction.EndAsync(_ => { });
            throw;
        }
    }

    public Task<T> RunAsync<T>(Func<LiteDatabase, T> statement) => RunAsync(() => statement(_database!));

    /// <summary>
    /// LiteDB rolls the whole transaction back when a statement fails. Beginning one only succeeds when none is open.
    /// </summary>
    public Task<bool> HasEndedAsync() => RunAsync(() => _database!.BeginTrans());

    /// <summary>Commits or rolls back, then closes the database and lets the thread finish.</summary>
    public async Task EndAsync(Action<LiteDatabase> end)
    {
        try
        {
            await RunAsync(() =>
            {
                using var database = _database;
                if (database != null) end(database);
                return true;
            });
        }
        finally
        {
            _work.CompleteAdding();
        }
    }

    private async Task<T> RunAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return await done.Task;
    }

    private void Work()
    {
        foreach (var work in _work.GetConsumingEnumerable()) work();
        _work.Dispose();
    }
}
