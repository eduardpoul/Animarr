using Animarr.Shared;
using Animarr.Shared.Realtime;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;

namespace Animarr.UI.Services;

/// <summary>
/// The identification hub, one connection for the whole shell. MainLayout opens
/// it; whoever shows something from it (the AI popup, the needs-review chip)
/// subscribes here — they used to open a connection each.
/// Handlers run on the hub's context: marshal with InvokeAsync.
/// </summary>
public sealed class IdentificationFeed(ServerAddressProvider address, NavigationManager nav)
{
    public event Action? QueueChanged;
    public event Action<int>? NeedsReviewCountChanged;

    /// <summary>Connect to the current server. The caller owns the connection
    /// and disposes it with itself.</summary>
    public async Task<IAsyncDisposable> ConnectAsync()
    {
        var hub = AnimarrHub.Build(address.HubUri(nav.Uri, ApiRoutes.HubIdentification));
        hub.On<IdentificationProgressEnvelope>(IdentificationHubMethods.QueueChanged,
            _ => QueueChanged?.Invoke());
        hub.On<NeedsReviewCountEnvelope>(IdentificationHubMethods.NeedsReviewCountChanged,
            env => NeedsReviewCountChanged?.Invoke(env.Count));
        try { await hub.StartAsync(); } catch { /* hub unavailable — REST still feeds both */ }
        return hub;
    }
}
