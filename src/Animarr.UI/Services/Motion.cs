using Microsoft.JSInterop;

namespace Animarr.UI.Services;

/// <summary>
/// Animates a state change inside one page through motion.js: the browser
/// captures the old state, <c>change</c> renders the new one, and elements that
/// carry the same <c>view-transition-name</c> in both travel between their two
/// places. Page changes need none of this — motion.js hooks navigation itself.
/// </summary>
public sealed class Motion(IJSRuntime js)
{
    /// <param name="change">Applies the new state and calls StateHasChanged.</param>
    /// <param name="kind">Lands on <c>&lt;html data-vt&gt;</c> for motion.css.</param>
    public async Task RunAsync(Action change, string kind = "state")
    {
        // No script (or transitions are off): the change just happens.
        try { await js.InvokeVoidAsync("animarrMotion.begin", kind); } catch { }
        try { change(); }
        finally
        {
            try { await js.InvokeVoidAsync("animarrMotion.end"); } catch { }
        }
    }
}
