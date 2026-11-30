using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Animarr.Web.Services;

/// <summary>
/// Background sweep that keeps every TMDB series' specials and films in their
/// place in the viewing order (<see cref="SpecialsPlacementService"/>). One
/// title per tick: refresh its episode metadata from TMDB when stale (specials'
/// air dates included), then re-place. Never-checked titles first; a finished
/// download or a re-identification clears the title's stamp so it comes round
/// again soon. Finished shows re-check weekly, airing ones daily — a new
/// episode moves "at the end" films behind it.
/// </summary>
public sealed class SpecialsBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<SpecialsBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay    = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan BusyDelay       = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleDelay       = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RescanAfter     = TimeSpan.FromDays(7);
    private static readonly TimeSpan ReleasingRescan = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(StartupDelay, ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            bool didWork = false;
            try { didWork = await ProcessOneAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "[Specials] sweep tick failed"); }

            try { await Task.Delay(didWork ? BusyDelay : IdleDelay, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var sp        = scope.ServiceProvider;
        var dbFactory = sp.GetRequiredService<IDbContextFactory<AppDbContext>>();

        var now             = DateTime.UtcNow;
        var staleCutoff     = now - RescanAfter;
        var releasingCutoff = now - ReleasingRescan;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.MediaItems.AsNoTracking()
            .Where(m => m.MediaType != MediaItemType.Movie && m.TmdbId != null)
            .Where(m => m.LastSpecialsCheckAt == null
                     || m.LastSpecialsCheckAt < staleCutoff
                     || (m.AiringStatus == "RELEASING" && m.LastSpecialsCheckAt < releasingCutoff))
            .OrderBy(m => m.LastSpecialsCheckAt == null ? 0 : 1)
            .ThenBy(m => m.LastSpecialsCheckAt)
            .FirstOrDefaultAsync(ct);
        if (item is null) return false;

        var config = sp.GetRequiredService<IAppConfigService>();
        var lang = (await config.GetAsync(Animarr.Shared.AppConfigKeys.MetadataLanguage, ct) ?? "en")
            .Trim().ToLowerInvariant();
        await EpisodeMetadataStore.GetFreshAsync(dbFactory, sp.GetRequiredService<TmdbClient>(), item, lang,
            logger, ct);

        var changed = await sp.GetRequiredService<SpecialsPlacementService>().RecomputeAsync(item.Id, ct);
        if (changed)
        {
            sp.GetRequiredService<MetadataService>().NotifyMediaItemChanged(item.FolderId);
            logger.LogInformation("[Specials] {Title}: specials placed in the viewing order", item.Title);
        }
        return true;
    }
}
