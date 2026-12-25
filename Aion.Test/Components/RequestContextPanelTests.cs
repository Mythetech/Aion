using Aion.Components;
using Aion.Components.Connections;
using Aion.Components.Querying;
using Aion.Components.RequestContextPanel;
using Aion.Components.Shared;
using Aion.Test.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using Mythetech.Framework.Infrastructure.Guards;
using Mythetech.Framework.Infrastructure.MessageBus;
using NSubstitute;
using Shouldly;
using ContextPanel = Aion.Components.RequestContextPanel.RequestContextPanel;

namespace Aion.Test.Components;

public class RequestContextPanelTests : AionBunitContext
{
    public RequestContextPanelTests()
    {
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        JSInterop.Mode = JSRuntimeMode.Loose;

        var bus = Substitute.For<IMessageBus>();
        Services.AddSingleton(bus);
        Services.AddSingleton(new GlobalAppState());
        Services.AddSingleton(new QueryState(bus, Substitute.For<IQuerySaveService>()));
        Services.AddSingleton(new EditingFixture().ConnectionState);
        Services.AddSingleton(Substitute.For<IJsGuardService>());
    }

    [Theory]
    [InlineData("{a,b}")]
    [InlineData("{not json}")]
    public void TextInBracesThatIsNotJson_IsShownAsItIs(string text)
    {
        var cut = Render<ContextPanel>(p => p.Add(x => x.Request, new SidePanelRequest
        {
            View = SidePanelRequest.JsonView,
            JsonDetail = new QueryResponseJsonDetail("Posts", "tags", text)
        }));

        cut.FindComponent<JsonViewer>().Instance.Json.ShouldBe(text);
    }
}
