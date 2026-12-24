using Aion.Components.Connections;
using Aion.Components.Querying;
using Aion.Test.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Shouldly;

namespace Aion.Test.Components.Connections;

public class DeleteConnectionDialogTests : AionBunitContext
{
    private readonly EditingFixture _fixture = new();

    public DeleteConnectionDialogTests()
    {
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton(_fixture.ConnectionState);
    }

    private async Task<IRenderedComponent<MudDialogProvider>> OpenAsync()
    {
        var provider = Render<MudDialogProvider>();
        var parameters = new DialogParameters<DeleteConnectionDialog>
        {
            { d => d.ConnectionName, _fixture.Connection.Name },
            { d => d.ConnectionId, _fixture.Connection.Id }
        };
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<DeleteConnectionDialog>("Delete", parameters));
        return provider;
    }

    [Fact]
    public async Task OpenTransaction_IsMentionedBeforeDeleting()
    {
        var tab = _fixture.CreateTab();
        tab.UseTransaction = true;
        await _fixture.ConnectionState.ExecuteQueryAsync(tab, EditingFixture.RowsSql, CancellationToken.None);

        var dialog = await OpenAsync();

        dialog.Find(".mud-alert").TextContent.ShouldContain("rolled back");
    }

    [Fact]
    public async Task NoOpenTransaction_ShowsNoWarning()
    {
        var dialog = await OpenAsync();

        dialog.FindAll(".mud-alert").ShouldBeEmpty();
    }
}
