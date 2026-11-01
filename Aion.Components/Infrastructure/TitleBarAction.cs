namespace Aion.Components.Infrastructure;

/// <summary>
/// A component rendered at the end of the title bar, for actions only one host has, like desktop updates.
/// </summary>
public sealed record TitleBarAction(Type ComponentType);
