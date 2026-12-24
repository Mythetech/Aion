namespace Aion.Components.Querying.Commands;

/// <summary>
/// Loads a tab's rows with exactly this SQL. Unlike <see cref="RunQuery"/> it never runs the editor's text or selection,
/// which may hold something the user has not asked to run.
/// </summary>
public record RefreshQueryResults(QueryModel Query, string Sql);
