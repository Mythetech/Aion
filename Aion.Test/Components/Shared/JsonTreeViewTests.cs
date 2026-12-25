using System.Text.RegularExpressions;
using Aion.Components.Shared.JsonTreeView;
using Bunit;
using Microsoft.AspNetCore.Components;
using MudBlazor.Services;
using Shouldly;

namespace Aion.Test.Components.Shared;

public class JsonTreeViewTests : AionBunitContext
{
    public JsonTreeViewTests()
    {
        Services.AddMudServices(x => x.PopoverOptions.CheckForPopoverProvider = false);
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private IRenderedComponent<JsonTreeView> Render(string json) =>
        Render<JsonTreeView>(p => p.Add(x => x.Json, json));

    // Each row's key and value text, leaving out the icon, whose text is a Material Symbols ligature.
    private static List<string> Rows(IRenderedComponent<IComponent> cut) =>
        cut.FindAll(".mud-treeview-item-content")
            .Select(row => string.Join(" ", row.QuerySelectorAll(".mud-typography, .mud-chip")
                .Select(part => Regex.Replace(part.TextContent, @"\s+", " ").Trim())))
            .ToList();

    [Fact]
    public void AnArray_IsOneItemWithAChildPerElement()
    {
        var cut = Render("""{"tags": ["a", "b", "c"]}""");

        Rows(cut).ShouldBe(["tags Array 3", "0 a", "1 b", "2 c"]);
    }

    [Fact]
    public void ArrayElements_OfEveryKind_AreShown()
    {
        var cut = Render("""{"values": [42, true, null, {"name": "x"}, [7]]}""");

        Rows(cut).ShouldBe(["values Array 5", "0 42", "1 true", "2 Null", "3 Object 1", "name x", "4 Array 1", "0 7"]);
    }

    [Theory]
    [InlineData("2026-03-04T10:30:00Z")]
    [InlineData("2026-03-04")]
    [InlineData("1.2")]
    public void TextThatLooksLikeADate_IsShownAsItIs(string text)
    {
        var cut = Render($$"""{"value": "{{text}}"}""");

        Rows(cut).ShouldBe([$"value {text}"]);
    }
}
