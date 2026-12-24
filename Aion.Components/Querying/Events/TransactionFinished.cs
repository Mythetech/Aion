using Aion.Contracts.Queries;

namespace Aion.Components.Querying.Events;

public record TransactionFinished(Guid ConnectionId, Guid QueryId, TransactionInfo Transaction, bool IsCommitted)
{
    /// <summary>A statement ended the transaction itself, by a commit as easily as a rollback.</summary>
    public bool IsOutcomeUnknown { get; init; }
}
