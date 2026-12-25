using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Aion.Web.Services;

/// <summary>
/// Lets one browser tab use Aion at a time. The in-browser databases allow a single tab, and a second one would
/// save its older copies of the open queries over newer text.
/// </summary>
public class BrowserTabLock(IJSRuntime js, ILogger<BrowserTabLock> logger)
{
    private const string ModulePath = "./js/browser-tab-lock.js";
    private const string ClaimFunction = "claim";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1.5);

    /// <returns>False when Aion is open in another tab.</returns>
    public async Task<bool> TryClaimAsync()
    {
        try
        {
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", ModulePath);
            return await module.InvokeAsync<bool>(ClaimFunction, Wait.TotalMilliseconds);
        }
        catch (JSException ex)
        {
            // Opening unchecked beats never opening: the splash screen stays until this answers.
            logger.LogError(ex, "Couldn't check whether Aion is open in another tab");
            return true;
        }
    }
}
