using System.Collections.Concurrent;
using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Animarr.Web.Services;

/// <summary>
/// The cached TMDB per-episode metadata of a title (<see cref="EpisodeMetadata"/>):
/// read it, and re-pull it from TMDB when stale. Shared by the lazy
/// <c>/api/media/{id}/episodes</c> endpoint and the specials placement pass, so
/// both agree on "stale" and never refresh the same title at the same time (a
/// concurrent delete + insert on the (item, season, episode) key trips SQLite's
/// unique index).
/// </summary>
public static class EpisodeMetadataStore
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    /// <summary>Stale when never fetched, written by an older fetch-logic
    /// version, fetched in a different language, or the title was
    /// re-identified / re-localized after these rows were written.</summary>
    public static bool IsStale(IReadOnlyCollection<EpisodeMetadata> cached, MediaItem item, string lang)
        => cached.Count == 0
        || cached.Any(e => e.Version != EpisodeMetadataFetcher.CurrentVersion)
        || cached.Any(e => !string.Equals(e.Language, lang, StringComparison.OrdinalIgnoreCase))
        || (item.LastMetadataRefreshedAt is DateTime t && cached.Max(e => e.FetchedAtUtc) < t);

    /// <summary>The title's rows, re-pulled from TMDB first when stale. Returns
    /// (rows, refreshed). A TMDB outage keeps the cached rows: an empty fetch
    /// never wipes good data.</summary>
    public static async Task<(List<EpisodeMetadata> Rows, bool Refreshed)> GetFreshAsync(
        IDbContextFactory<AppDbContext> dbFactory, TmdbClient tmdb, MediaItem item, string lang,
        ILogger? logger, CancellationToken ct)
    {
        if (item.TmdbId is not int tmdbId || tmdbId <= 0) return ([], false);

        var gate = Locks.GetOrAdd(item.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // Untracked: the common path only reads. A stale refresh below still
            // works — RemoveRange attaches the detached rows as Deleted.
            var cached = await db.EpisodeMetadata.AsNoTracking()
                .Where(e => e.MediaItemId == item.Id)
                .ToListAsync(ct);
            if (!IsStale(cached, item, lang)) return (cached, false);

            var fresh = await EpisodeMetadataFetcher.FetchAsync(tmdb, item, lang, ct, logger);
            if (fresh.Count == 0) return (cached, false);

            // Delete the old rows in a separate SaveChanges before inserting: on
            // SQLite, a delete+insert sharing the unique key in one batch can trip
            // the index.
            if (cached.Count > 0)
            {
                db.EpisodeMetadata.RemoveRange(cached);
                await db.SaveChangesAsync(ct);
            }
            db.EpisodeMetadata.AddRange(fresh);
            await db.SaveChangesAsync(ct);
            return (fresh, true);
        }
        finally
        {
            gate.Release();
        }
    }
}
