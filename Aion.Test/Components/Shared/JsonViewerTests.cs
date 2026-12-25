using Aion.Components.Shared;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using Mythetech.Framework.Components.Buttons;
using Mythetech.Framework.Infrastructure.Guards;
using NSubstitute;
using Shouldly;

namespace Aion.Test.Components.Shared;

public class JsonViewerTests : AionBunitContext
{
    private const string Json = "{\"id\":1,\"tags\":[\"a\"]}";

    public JsonViewerTests()
    {
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton(Substitute.For<IJsGuardService>());
    }

    [Theory]
    [InlineData("pretty")]
    [InlineData("raw")]
    public void TreeAndRawViews_CopyTheJsonAsItCame(string viewMode)
    {
        // Arrange & Act
        var cut = Render<JsonViewer>(p => p
            .Add(x => x.Json, Json)
            .Add(x => x.ViewMode, viewMode));

        // Assert
        cut.FindComponent<MtCopyButton>().Instance.Text.ShouldBe(Json);
    }

    [Fact]
    public void FormattedView_CopiesTheIndentedJsonItShows()
    {
        // Arrange & Act
        var cut = Render<JsonViewer>(p => p
            .Add(x => x.Json, Json)
            .Add(x => x.ViewMode, "formatted"));

        // Assert
        cut.FindComponent<MtCopyButton>().Instance.Text.ShouldBe(
            "{\n  \"id\": 1,\n  \"tags\": [\n    \"a\"\n  ]\n}".ReplaceLineEndings());
    }

    [Fact]
    public void Body_WrapsTheViewSoItScrollsUnderTheToolbar()
    {
        // Arrange & Act
        var cut = Render<JsonViewer>(p => p
            .Add(x => x.Json, Json)
            .Add(x => x.ViewMode, "raw"));

        // Assert
        cut.Find(".json-viewer > .json-viewer-body pre").ShouldNotBeNull();
    }

    [Fact]
    public void FormattedViews_ShownTogether_EachGetTheirOwnEditor()
    {
        // Arrange
        var guard = Substitute.For<IJsGuardService>();
        guard.IsReady("monaco").Returns(true);
        guard.WaitForReadyAsync(Arg.Any<Microsoft.JSInterop.IJSRuntime>(), "monaco", Arg.Any<TimeSpan?>()).Returns(true);
        Services.AddSingleton(guard);

        // Act
        var panel = Render<JsonViewer>(p => p.Add(x => x.Json, Json).Add(x => x.ViewMode, "formatted"));
        var dialog = Render<JsonViewer>(p => p.Add(x => x.Json, Json).Add(x => x.ViewMode, "formatted"));

        // Assert
        var panelEditor = panel.FindComponent<BlazorMonaco.Editor.StandaloneCodeEditor>().Instance.Id;
        var dialogEditor = dialog.FindComponent<BlazorMonaco.Editor.StandaloneCodeEditor>().Instance.Id;
        panelEditor.ShouldNotBe(dialogEditor);
    }

    [Theory]
    [InlineData("{1,2,3}", "pretty")]
    [InlineData("{1,2,3}", "formatted")]
    [InlineData("{1,2,3}", "raw")]
    [InlineData("""{"a": 1, "a": 2}""", "pretty")]
    [InlineData("""{"a": "1", "a": "2"}""", "pretty")]
    public void TextTheViewerCannotReadAsJson_IsShownAsItIs(string text, string viewMode)
    {
        // Arrange & Act
        var cut = Render<JsonViewer>(p => p
            .Add(x => x.Json, text)
            .Add(x => x.ViewMode, viewMode));

        // Assert
        cut.Find(".json-viewer-body pre").TextContent.ShouldContain(text);
        cut.FindComponent<MtCopyButton>().Instance.Text.ShouldBe(text);
    }

    [Fact]
    public async Task ValueThatChangesBetweenTextAndJson_ShowsEachAsItIs()
    {
        var cut = Render<JsonViewer>(p => p.Add(x => x.Json, "{a,b}"));
        cut.Find(".json-viewer-body pre").TextContent.ShouldContain("{a,b}");

        await cut.InvokeAsync(() => cut.Render(p => p.Add(x => x.Json, Json)));
        cut.FindAll(".json-viewer-body pre").ShouldBeEmpty();

        await cut.InvokeAsync(() => cut.Render(p => p.Add(x => x.Json, "{c}")));
        cut.Find(".json-viewer-body pre").TextContent.ShouldContain("{c}");
    }
}
