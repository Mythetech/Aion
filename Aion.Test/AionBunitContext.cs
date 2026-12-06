using Bunit;
using Xunit;

namespace Aion.Test;

// xUnit v2 only disposes test classes synchronously, and MudBlazor's services can only be disposed asynchronously.
public abstract class AionBunitContext : BunitContext, IAsyncLifetime
{
    public virtual Task InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
}
