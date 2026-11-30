using System.Collections.Concurrent;
using Animarr.Shared.Models;
using Animarr.Shared.Requests;
using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Animarr.Web.Services;

/// <summary>
/// Puts a series' specials — donghua films released mid-run above all — in
/// their place in the viewing order, and stores the result on
/// <c>MediaItem.SpecialsJson</c> (see <see cref="SpecialsData"/>), which
/// <see cref="MediaFileResolver"/> applies on the fly.
///
/// <list type="number">
/// <item>Every TMDB special (season 0) with an air date goes right after the
///   last regular episode that aired on or before it; after everything when
///   nothing aired later (a finale film).</item>
/// <item>A film file with no number in its name (the resolver files it under
///   season 0) gets its Season-0 slot: the TMDB feature-length special released
///   the same day as AniList's entry for it, or the only free one when AniList
///   has no date. A film TMDB doesn't list gets an own slot
///   (≥ <see cref="SpecialsData.FirstOwnSlot"/>) placed by its AniList date.
///   The slot is stored as an "auto" <see cref="EpisodeFileMapping"/>.</item>
/// </list>
/// The user's own placements and "hidden" flags survive every re-run, and
/// manual file mappings are never touched. Reads only stored episode metadata —
/// the caller refreshes it (see <see cref="EpisodeMetadataStore"/>).
/// </summary>
public sealed class SpecialsPlacementService(
    IDbContextFactory<AppDbContext> dbFactory,
    MediaFileResolver resolver,
    AniListClient aniList,
    ILogger<SpecialsPlacementService> logger)
{
    /// <summary>A special this long or longer counts as a film.</summary>
    public const int FilmMinutes = 60;

    /// <summary>Two dates this close name the same release (TMDB and AniList
    /// disagree by a day or two across time zones / premiere vs streaming).</summary>
    private const int SameReleaseDays = 3;

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    /// <summary>AniList answers per cleaned title (hits and misses alike), so
    /// opening a title doesn't spend AniList's small rate budget every time.</summary>
    private static readonly ConcurrentDictionary<string, (AniListClient.AniListRelease? Hit, DateTime Until)> AniListCache
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan AniListTtl = TimeSpan.FromHours(6);

    /// <summary>Titles a lazy check found nothing to do for: item → (signature
    /// of its Season-0 files, until).</summary>
    private static readonly ConcurrentDictionary<Guid, (string Files, DateTime Until)> NothingFor = new();
    private static readonly TimeSpan NothingForTtl = TimeSpan.FromHours(6);

    /// <summary>
    /// Lazy hook for <c>/api/media/{id}/files</c>: re-place right away when the
    /// title has a film file without a slot (just downloaded into the series
    /// folder), or Season-0 files but places were never computed. Cheap when
    /// there is nothing to do. Returns true when the files' answer changed.
    /// </summary>
    public async Task<bool> RefreshForFilesAsync(Guid mediaItemId, IReadOnlyList<MediaFileDto> files, CancellationToken ct = default)
    {
        var s0 = files.Where(f => f.Season == 0).ToList();
        if (s0.Count == 0) return false;
        bool unplacedFilm = s0.Any(f => f.Episode is null && f.Source is null && SpecialFiles.IsMovieName(f.FileName));
        bool neverPlaced  = s0.All(f => f.Special is null || (f.Special.Source is null && !f.Special.InOrder));
        if (!unplacedFilm && !neverPlaced) return false;

        var signature = string.Join("|", s0.Select(f => f.FilePath + "#" + f.Episode).Order(StringComparer.Ordinal));
        if (NothingFor.TryGetValue(mediaItemId, out var seen) && seen.Files == signature && seen.Until > DateTime.UtcNow)
            return false;

        var changed = await RecomputeAsync(mediaItemId, ct);
        if (changed) NothingFor.TryRemove(mediaItemId, out _);
        else NothingFor[mediaItemId] = (signature, DateTime.UtcNow + NothingForTtl);
        return changed;
    }

    /// <summary>Re-place the title's specials. Returns true when the stored
    /// places or the file slots changed.</summary>
    public async Task<bool> RecomputeAsync(Guid mediaItemId, CancellationToken ct = default)
    {
        var gate = Locks.GetOrAdd(mediaItemId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return await RecomputeLockedAsync(mediaItemId, ct); }
        finally { gate.Release(); }
    }

    private async Task<bool> RecomputeLockedAsync(Guid mediaItemId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.MediaItems.Include(m => m.Folder).FirstOrDefaultAsync(m => m.Id == mediaItemId, ct);
        if (item is null) return false;
        var now = DateTime.UtcNow;
        if (item.MediaType == MediaItemType.Movie)
        {
            item.LastSpecialsCheckAt = now;
            await db.SaveChangesAsync(ct);
            return false;
        }

        var meta = await db.EpisodeMetadata.AsNoTracking()
            .Where(e => e.MediaItemId == mediaItemId)
            .Select(e => new { e.Season, e.Episode, e.AirDate, e.RuntimeMin, e.Title })
            .ToListAsync(ct);
        var regular = RegularAirDates(meta.Select(m => (m.Season, m.Episode, m.AirDate)));

        var before = item.SpecialsJson;
        var data = SpecialsData.Parse(before) ?? new SpecialsData();

        // 1. TMDB's specials, placed by air date.
        foreach (var sp in meta.Where(m => m.Season == 0 && m.Episode > 0 && m.Episode < SpecialsData.FirstOwnSlot))
        {
            var entry = data.Find(sp.Episode);
            if (entry is null) data.Items.Add(entry = new SpecialEntry { E = sp.Episode });
            entry.Air   = sp.AirDate;
            entry.Min   = sp.RuntimeMin;
            entry.Movie = sp.RuntimeMin >= FilmMinutes || SpecialFiles.IsMovieName(sp.Title);
            entry.Title = null;   // TMDB's own title reaches the UI through /episodes
            if (entry.Src != SpecialsData.SrcManual)
            {
                entry.Src = SpecialsData.SrcTmdb;
                Place(entry, regular);
            }
        }
        // Own slots (films TMDB doesn't list) follow fresh regular air dates too.
        foreach (var entry in data.Items.Where(i => i.E >= SpecialsData.FirstOwnSlot && i.Src != SpecialsData.SrcManual))
            Place(entry, regular);

        // 2. Film files without a slot.
        int placedFiles = 0;
        var folderPath = item.Folder?.Path;
        var files = await resolver.ResolveAsync(mediaItemId, ct);
        var unplaced = files
            .Where(f => f.Season == 0 && f.Episode is null && f.Source is null
                     && SpecialFiles.IsMovieName(f.FileName)
                     && !SpecialFiles.IsExtra(f.FilePath, folderPath))
            .ToList();
        if (unplaced.Count > 0)
        {
            var occupied = files.Where(f => f.Season == 0 && f.Episode is int)
                                .Select(f => f.Episode!.Value).ToHashSet();
            var candidates = data.Items
                .Where(i => i.E < SpecialsData.FirstOwnSlot && i.Movie && !occupied.Contains(i.E))
                .OrderBy(i => i.E).ToList();

            foreach (var f in unplaced)
            {
                var title = SpecialFiles.CleanTitle(f.FileName);
                var release = await LookUpFilmAsync(title, ct);
                int? slot = null;

                if (release?.StartDate is DateOnly d)
                {
                    slot = candidates
                        .Select(c => (c.E, Date: SpecialsData.ParseDate(c.Air)))
                        .Where(x => x.Date is DateOnly cd && Math.Abs(cd.DayNumber - d.DayNumber) <= SameReleaseDays)
                        .OrderBy(x => Math.Abs(x.Date!.Value.DayNumber - d.DayNumber))
                        .Select(x => (int?)x.E)
                        .FirstOrDefault();
                    if (slot is null)
                    {
                        // TMDB doesn't list this film: an own slot, dated by AniList.
                        var own = data.Items.FirstOrDefault(i => i.E >= SpecialsData.FirstOwnSlot && i.AniListId == release.AniListId);
                        if (own is null)
                        {
                            own = new SpecialEntry { E = NextOwnSlot(data, occupied), Src = SpecialsData.SrcAniList };
                            data.Items.Add(own);
                        }
                        own.Air       = d.ToString("yyyy-MM-dd");
                        own.Movie     = true;
                        own.Title     = release.DisplayTitle ?? title;
                        own.AniListId = release.AniListId;
                        if (own.Src != SpecialsData.SrcManual) Place(own, regular);
                        slot = own.E;
                    }
                }
                else if (candidates.Count == 1 && unplaced.Count == 1)
                {
                    // No release date to go on, but exactly one feature-length
                    // TMDB special has no file yet: this is it.
                    slot = candidates[0].E;
                }

                if (slot is not int e || occupied.Contains(e)) continue;
                db.EpisodeFileMappings.Add(new EpisodeFileMapping
                {
                    MediaItemId = mediaItemId,
                    FilePath    = f.FilePath,
                    Season      = 0,
                    Episode     = e,
                    Source      = MappingSource.Auto,
                    Confidence  = 0.9,
                    UpdatedAt   = now,
                });
                occupied.Add(e);
                candidates.RemoveAll(c => c.E == e);
                placedFiles++;
                logger.LogInformation("[Specials] {Title}: film \"{File}\" → S0E{Episode}", item.Title, f.FileName, e);
            }
        }

        var json = data.Items.Count > 0 || data.Off ? data.Serialize() : null;
        bool changed = !string.Equals(json, before, StringComparison.Ordinal) || placedFiles > 0;
        item.SpecialsJson = json;
        item.LastSpecialsCheckAt = now;
        await db.SaveChangesAsync(ct);
        return changed;
    }

    /// <summary>
    /// The user's own placement for one special (PUT /api/media/{id}/specials):
    /// "watch after SxEy", "at the end", "take out of the order", "back to
    /// automatic", or the title-wide on/off switch. A film file without a
    /// Season-0 number gets an own slot first. Returns false when the title or
    /// the special can't be found.
    /// </summary>
    public async Task<bool> SetPlacementAsync(Guid mediaItemId, SpecialPlacementRequest req, CancellationToken ct = default)
    {
        var gate = Locks.GetOrAdd(mediaItemId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var item = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == mediaItemId, ct);
            if (item is null || item.MediaType == MediaItemType.Movie) return false;
            var data = SpecialsData.Parse(item.SpecialsJson) ?? new SpecialsData();

            if (req.Enabled is bool on && req.Episode is null && string.IsNullOrEmpty(req.FilePath))
            {
                data.Off = !on;
                item.SpecialsJson = data.Serialize();
                await db.SaveChangesAsync(ct);
                return true;
            }

            // Which Season-0 number this is about.
            int? episode = req.Episode;
            if (episode is null && !string.IsNullOrEmpty(req.FilePath))
            {
                var files = await resolver.ResolveAsync(mediaItemId, ct);
                var file = files.FirstOrDefault(f => string.Equals(f.FilePath, req.FilePath, StringComparison.Ordinal));
                if (file is null) return false;
                if (file.Season == 0 && file.Episode is int fe) episode = fe;
                else
                {
                    var occupied = files.Where(f => f.Season == 0 && f.Episode is int).Select(f => f.Episode!.Value).ToHashSet();
                    episode = NextOwnSlot(data, occupied);
                    var row = await db.EpisodeFileMappings
                        .FirstOrDefaultAsync(m => m.MediaItemId == mediaItemId && m.FilePath == req.FilePath, ct);
                    if (row is null) db.EpisodeFileMappings.Add(row = new EpisodeFileMapping { MediaItemId = mediaItemId, FilePath = req.FilePath! });
                    row.Season = 0;
                    row.Episode = episode;
                    row.Source = MappingSource.Manual;
                    row.Confidence = 1.0;
                    row.UpdatedAt = DateTime.UtcNow;
                    data.Items.Add(new SpecialEntry
                    {
                        E = episode.Value,
                        Movie = SpecialFiles.IsMovieName(file.FileName),
                        Title = SpecialFiles.CleanTitle(file.FileName),
                        Src = SpecialsData.SrcManual,
                    });
                }
            }
            if (episode is not int e || e <= 0) return false;

            var entry = data.Find(e);
            if (entry is null) data.Items.Add(entry = new SpecialEntry { E = e, Src = SpecialsData.SrcManual });

            if (req.Reset)
            {
                entry.Hidden = false;
                if (entry.Src == SpecialsData.SrcManual && (e < SpecialsData.FirstOwnSlot || entry.AniListId is not null))
                {
                    entry.Src = e < SpecialsData.FirstOwnSlot ? SpecialsData.SrcTmdb : SpecialsData.SrcAniList;
                    var meta = await db.EpisodeMetadata.AsNoTracking()
                        .Where(x => x.MediaItemId == mediaItemId)
                        .Select(x => new { x.Season, x.Episode, x.AirDate })
                        .ToListAsync(ct);
                    if (e < SpecialsData.FirstOwnSlot)
                        entry.Air = meta.FirstOrDefault(x => x.Season == 0 && x.Episode == e)?.AirDate ?? entry.Air;
                    Place(entry, RegularAirDates(meta.Select(x => (x.Season, x.Episode, x.AirDate))));
                }
            }
            else if (req.Hidden)
            {
                entry.Hidden = true;
            }
            else
            {
                entry.Hidden = false;
                entry.Src    = SpecialsData.SrcManual;
                entry.Tail   = req.AtEnd;
                entry.AfterS = req.AtEnd ? null : req.AfterSeason;
                entry.AfterE = req.AtEnd ? null : req.AfterEpisode;
                if (!req.AtEnd && (req.AfterSeason is null || req.AfterEpisode is null)) return false;
            }

            item.SpecialsJson = data.Serialize();
            await db.SaveChangesAsync(ct);
            return true;
        }
        finally { gate.Release(); }
    }

    private static List<(DateOnly Date, int Season, int Episode)> RegularAirDates(
        IEnumerable<(int Season, int Episode, string? AirDate)> rows)
        => rows.Where(r => r.Season >= 1)
               .Select(r => (Date: SpecialsData.ParseDate(r.AirDate), r.Season, r.Episode))
               .Where(r => r.Date is not null)
               .Select(r => (r.Date!.Value, r.Season, r.Episode))
               .ToList();

    /// <summary>Set an entry's place from its release date (no date, or no
    /// dated regular episodes → no place).</summary>
    private static void Place(SpecialEntry entry, IReadOnlyList<(DateOnly Date, int Season, int Episode)> regular)
    {
        var (s, e, tail) = SpecialsData.ParseDate(entry.Air) is DateOnly d
            ? SpecialsData.AnchorFor(d, regular)
            : (null, null, false);
        entry.AfterS = s;
        entry.AfterE = e;
        entry.Tail   = tail;
    }

    private static int NextOwnSlot(SpecialsData data, IReadOnlySet<int> occupied)
    {
        int max = Math.Max(SpecialsData.FirstOwnSlot - 1,
            data.Items.Select(i => i.E).Concat(occupied).DefaultIfEmpty(0).Max());
        return max + 1;
    }

    /// <summary>AniList's entry for a film, when it is convincingly the same
    /// film: most of the file title's words in one of its names, and a single
    /// release (films are often listed as a 1-episode ONA).</summary>
    private async Task<AniListClient.AniListRelease?> LookUpFilmAsync(string title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (AniListCache.TryGetValue(title, out var cached) && cached.Until > DateTime.UtcNow) return cached.Hit;

        var (match, definitive) = await aniList.SearchReleaseAsync(title, ct);
        var hit = match is not null
                  && SpecialFiles.TitleOverlap(title, match.Names) >= 0.6
                  && (match.Format == "MOVIE" || match.Episodes is null or <= 1)
            ? match
            : null;
        // A transient failure is not an answer: retry on the next pass.
        if (definitive) AniListCache[title] = (hit, DateTime.UtcNow + AniListTtl);
        return hit;
    }
}
