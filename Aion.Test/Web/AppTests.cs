using Aion.Components.Connections;
using Aion.Components.Connections.Services;
using Aion.Components.History;
using Aion.Components.Querying;
using Aion.Contracts.Connections;
using Aion.Contracts.Database;
using Aion.Test.TestDoubles;
using Aion.Web;
using Aion.Web.Layout;
using Aion.Web.Services;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Mythetech.Framework.Infrastructure.MessageBus;
using NSubstitute;
using Shouldly;
using WebApp = Aion.Web.App;

namespace Aion.Test.Web;

public class AppTests : AionBunitContext
{
    private readonly JsModuleFake _js = new();
    private readonly IConnectionService _connections = Substitute.For<IConnectionService>();

    public AppTests()
    {
        var bus = Substitute.For<IMessageBus>();
        var factory = Substitute.For<IDatabaseProviderFactory>();
        Services.AddSingleton(new BrowserTabLock(_js.Runtime, NullLogger<BrowserTabLock>.Instance));
        Services.AddSingleton(Substitute.For<IConnectionHealthMonitor>());
        Services.AddSingleton(new StorageRestoreService(
            new IndexedDbStorageService(_js.Runtime),
            new ConnectionState(_connections, factory, bus, NullLogger<ConnectionState>.Instance, new ConnectionSecretStoreFake()),
            new QueryState(bus, Substitute.For<IQuerySaveService>()),
            new HistoryState(Substitute.For<IQueryHistoryStore>(), NullLogger<HistoryState>.Instance),
            factory,
            Substitute.For<ISqliteWasmInitializer>(),
            NullLogger<StorageRestoreService>.Instance));
        ComponentFactories.AddStub<Routes>();
        ComponentFactories.AddStub<AlreadyOpenPage>();
    }

    private void LockIsFree(bool free) =>
        _js.Module.InvokeAsync<bool>("claim", Arg.Any<object?[]?>()).Returns(_ => new ValueTask<bool>(free));

    [Fact]
    public async Task InASecondTab_SaysSo_AndTouchesNoSavedData()
    {
        LockIsFree(false);

        var cut = Render<WebApp>();

        cut.FindComponents<Stub<AlreadyOpenPage>>().ShouldHaveSingleItem();
        cut.FindComponents<Stub<Routes>>().ShouldBeEmpty();
        await _connections.DidNotReceive().InitializeAsync();
    }

    [Fact]
    public async Task InTheOnlyTab_RestoresAndShowsTheApp()
    {
        LockIsFree(true);

        var cut = Render<WebApp>();

        cut.FindComponents<Stub<Routes>>().ShouldHaveSingleItem();
        await _connections.Received(1).InitializeAsync();
    }

    [Fact]
    public void WhenTheLockCannotBeChecked_ShowsTheApp()
    {
        _js.Module.InvokeAsync<bool>("claim", Arg.Any<object?[]?>())
            .Returns(_ => ValueTask.FromException<bool>(new Microsoft.JSInterop.JSException("import failed")));

        var cut = Render<WebApp>();

        cut.FindComponents<Stub<Routes>>().ShouldHaveSingleItem();
    }
}
