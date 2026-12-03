using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Animarr.Web.Services.Trickplay;

/// <summary>
/// Background pass that pre-generates seek-preview sprites one title at a
/// time — the same serial low-cadence shape as
/// <see cref="Segments.SegmentDetectionBackgroundService"/>.
///
/// Ordering: titles someone touched in the last week come first (their
/// scrubber benefits tonight), then the rest of the library oldest-scan
/// first. <see cref="MediaItem.LastTrickplayScanAt"/> gates re-scans; the
/// torrent-completion hook clears it so fresh episodes get sprites promptly.
///
/// Politeness: the whole tick is skipped while anyone is watching
/// (<see cref="PlaybackActivity"/>: a live HLS transcode OR a recent player
/// progress ping, so Direct Play/Stream viewers count too) — a sprite pass
/// reads every file end to end, and on an HDD that read competes with the
/// viewer's. The per-file loop parks on the same signal, and ffmpeg itself
/// starts at nice 10 / idle I/O as a second belt.
/// </summary>
public sealed class TrickplayBackgroundService(
    IDbContextFactory<AppDbContext> dbFactory,
    IServiceScopeFactory scopeFactory,
    PlaybackActivity playback,
    ILogger<TrickplayBackgroundService> logger) : BackgroundService
{
    // Staggered ~25s after the segment pass's 20s so boot work doesn't pile up.
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan BusyDelay    = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdleDelay    = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RescanAfter  = TimeSpan.FromDays(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        try { await RequeueOldFormatAsync(stoppingToken); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { logger.LogWarning(ex, "[Trickplay] old-format requeue failed"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            bool didWork = false;
            try { didWork = await ProcessOneAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "[Trickplay] background pass failed"); }

            try { await Task.Delay(didWork ? BusyDelay : IdleDelay, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Titles holding a sprite from an older sampling format (no
    /// <see cref="TrickplayService.SpriteSuffix"/> in its name) are made due
    /// now instead of at their next monthly re-scan; the usual order still puts
    /// the ones being watched first. A no-op once every sprite is regenerated;
    /// a file that keeps failing is retried once per boot.</summary>
    private async Task RequeueOldFormatAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.MediaItems
            .Where(m => m.LastTrickplayScanAt != null &&
                        db.TrickplayAssets.Any(a => a.MediaItemId == m.Id &&
                                                    !a.SpritePath.EndsWith(TrickplayService.SpriteSuffix)))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.LastTrickplayScanAt, (DateTime?)null), ct);
        if (n > 0)
            logger.LogInformation("[Trickplay] {Count} title(s) have old-format sprites → queued for regeneration", n);
    }

    private async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        // Yield fully to playback (HLS, Direct Play, Direct Stream) — retry on
        // the idle cadence.
        if (playback.IsActive) return false;

        Guid itemId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var cutoff       = DateTime.UtcNow - RescanAfter;
            var recentCutoff = DateTime.UtcNow.AddDays(-7);
            var next = await db.MediaItems
                .Where(m => (m.IdentificationStatus == IdentificationStatus.Identified ||
                             m.IdentificationStatus == IdentificationStatus.Manual) &&
                            (m.LastTrickplayScanAt == null || m.LastTrickplayScanAt < cutoff))
                // Actively-watched titles first, then never-scanned (SQLite sorts
                // NULL before values), then the stalest.
                .OrderByDescending(m => db.WatchStates.Any(w => w.MediaItemId == m.Id && w.LastSeenAt > recentCutoff))
                .ThenBy(m => m.LastTrickplayScanAt)
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync(ct);
            if (next is not Guid g) return false;
            itemId = g;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<TrickplayService>();
            await svc.GenerateForItemAsync(itemId, ct, playback.WaitForIdleAsync);
        }
        finally
        {
            // Stamp even on failure so one broken title can't wedge the queue.
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await db.MediaItems
                .Where(m => m.Id == itemId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.LastTrickplayScanAt, DateTime.UtcNow), ct);
        }
        return true;
    }
}
