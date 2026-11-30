using System.IO.Enumeration;
using System.Text.Json;
using System.Text.RegularExpressions;
using Animarr.Shared.Models;
using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Animarr.Web.Services;

/// <summary>
/// Server-side equivalent of the episode-to-file mapping that the original
/// MediaDetail.razor did inline. Hands the API the same answer the Razor
/// page used to compute locally — file paths bucketed by (season, episode)
/// when a pattern matches, plus unmatched leftovers so the user can pick.
///
/// Lighter than the original (no LLM fallback, no fuzzy season-name
/// matching against TMDB) — those refinements stay in the Razor server
/// page until the API surface grows. Pattern-based extraction covers the
/// 95% case.
/// </summary>
public sealed partial class MediaFileResolver
{
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts", ".m2ts",
    };
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> VideoExtsBySpan =
        VideoExts.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Animarr's media-adjacent asset dir.</summary>
    private static bool IsAssetDir(ReadOnlySpan<char> name)
        => name.Equals(".animarr", StringComparison.OrdinalIgnoreCase);

    /// <summary>Exactly the traversal <c>Directory.EnumerateFiles(path, "*",
    /// SearchOption.AllDirectories)</c> performs (hidden/system entries
    /// included, an inaccessible sub-directory throws).</summary>
    private static readonly EnumerationOptions TreeWalk = new()
    {
        RecurseSubdirectories = true,
        MatchType             = MatchType.Win32,
        AttributesToSkip      = 0,
        IgnoreInaccessible    = false,
    };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IPatternMatchService _patterns;
    private readonly MediaFileResolveCache _cache;

    public MediaFileResolver(
        IDbContextFactory<AppDbContext> dbFactory, IPatternMatchService patterns, MediaFileResolveCache cache)
    {
        _dbFactory = dbFactory;
        _patterns  = patterns;
        _cache     = cache;
    }

    public async Task<MediaFileDto[]> ResolveAsync(Guid mediaItemId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var inputs = await LoadInputsAsync(db, [mediaItemId], ct);
        return inputs.TryGetValue(mediaItemId, out var input) ? Resolve(input) : Array.Empty<MediaFileDto>();
    }

    /// <summary>
    /// Everything a resolve reads from the database, for any number of items in
    /// four queries (items + folders, global patterns, folder-local patterns,
    /// overrides) instead of four per item. Callers resolving a batch — Home's
    /// next-up, the calendar — load once and call <see cref="Resolve"/> per item.
    /// Unknown ids are simply absent. Read-only (no tracking), so it can share
    /// the caller's context.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, Inputs>> LoadInputsAsync(
        AppDbContext db, IReadOnlyCollection<Guid> mediaItemIds, CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, Inputs>();
        if (mediaItemIds.Count == 0) return result;
        var ids = mediaItemIds.Distinct().ToList();

        var items = await db.MediaItems.AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .Select(m => new
            {
                m.Id, m.MediaType, m.SeasonsJson, m.SeasonOffsetsJson, m.SpecialsJson,
                m.FolderId, FolderPath = m.Folder.Path, m.Folder.SingleFilePath,
            })
            .ToListAsync(ct);

        // Flat-section single-file rows need nothing else; folder-backed items
        // get their pattern set and (non-movies) their stored overrides.
        var dirItems = items.Where(i => string.IsNullOrEmpty(i.SingleFilePath)).ToList();
        List<RenamePattern> globalPatterns = [];
        ILookup<Guid, RenamePattern> localPatterns = Enumerable.Empty<RenamePattern>().ToLookup(p => p.FolderId!.Value);
        ILookup<Guid, EpisodeFileMapping> mappings = Enumerable.Empty<EpisodeFileMapping>().ToLookup(m => m.MediaItemId);
        if (dirItems.Count > 0)
        {
            globalPatterns = await db.RenamePatterns.AsNoTracking()
                .Where(p => p.Scope == PatternScope.Global)
                .ToListAsync(ct);

            var folderIds = dirItems.Select(i => i.FolderId).Distinct().ToList();
            localPatterns = (await db.RenamePatterns.AsNoTracking()
                    .Where(p => p.FolderId != null && folderIds.Contains(p.FolderId.Value))
                    .ToListAsync(ct))
                .ToLookup(p => p.FolderId!.Value);

            // Movies never bucket by episode, so they skip the overrides.
            var seriesIds = dirItems.Where(i => i.MediaType != MediaItemType.Movie).Select(i => i.Id).ToList();
            if (seriesIds.Count > 0)
                mappings = (await db.EpisodeFileMappings.AsNoTracking()
                        .Where(m => seriesIds.Contains(m.MediaItemId))
                        .ToListAsync(ct))
                    .ToLookup(m => m.MediaItemId);
        }

        foreach (var i in items)
        {
            // Trust the MediaItem's classification (set by TMDB/LLM at identify
            // time) over the folder's FolderType. Older installs have a bunch of
            // Series-typed MediaItems sitting in FolderType=Movie folders because
            // the auto-classifier guessed wrong from filenames like "7.mkv" —
            // Death's Game in the user's library is the canonical example. The
            // old code took FolderType as ground truth and force-nulled
            // season/episode for those, hiding all episodes from MediaDetail.
            bool isMovie = i.MediaType == MediaItemType.Movie;

            if (!string.IsNullOrEmpty(i.SingleFilePath))
            {
                result[i.Id] = new Inputs(i.Id, i.FolderPath, i.SingleFilePath, isMovie,
                    i.SeasonsJson, i.SeasonOffsetsJson, null, [], NoOverrides);
                continue;
            }

            // Effective pattern set: globals minus folder-excluded + folder-local.
            var folderPatterns = localPatterns[i.FolderId];
            var excludedIds = folderPatterns
                .Where(p => p.IsExcluded && p.GlobalPatternId.HasValue)
                .Select(p => p.GlobalPatternId!.Value)
                .ToHashSet();

            var effectivePatterns = globalPatterns
                .Where(p => !excludedIds.Contains(p.Id))
                .Concat(folderPatterns.Where(p => !p.IsExcluded))
                .Where(p => p.ApplicableTo is null ||
                           (isMovie ? p.ApplicableTo == FolderType.Movie : p.ApplicableTo != FolderType.Movie))
                .OrderBy(p => p.Priority)
                .ToList();

            // Overlay: stored overrides (manual corrections + LLM verdicts) for
            // this item, keyed by absolute path — see EpisodeFileMapping.
            var overrides = isMovie
                ? NoOverrides
                : mappings[i.Id].ToDictionary(m => m.FilePath);

            result[i.Id] = new Inputs(i.Id, i.FolderPath, null, isMovie,
                i.SeasonsJson, i.SeasonOffsetsJson, isMovie ? null : i.SpecialsJson, effectivePatterns, overrides);
        }
        return result;
    }

    private static readonly IReadOnlyDictionary<string, EpisodeFileMapping> NoOverrides =
        new Dictionary<string, EpisodeFileMapping>();

    /// <summary>
    /// What one resolve reads from the database. Doubles as the cache key's
    /// content: a cached result is reused only while every field here still
    /// compares equal, so any write to the item, its folder, the patterns or
    /// the overrides — from whatever code path — shows up on the next read.
    /// </summary>
    public sealed class Inputs
    {
        internal Inputs(Guid mediaItemId, string folderPath, string? singleFilePath, bool isMovie,
            string? seasonsJson, string? seasonOffsetsJson, string? specialsJson,
            IReadOnlyList<RenamePattern> patterns, IReadOnlyDictionary<string, EpisodeFileMapping> overrides)
        {
            MediaItemId       = mediaItemId;
            FolderPath        = folderPath;
            SingleFilePath    = singleFilePath;
            IsMovie           = isMovie;
            SeasonsJson       = seasonsJson;
            SeasonOffsetsJson = seasonOffsetsJson;
            SpecialsJson      = specialsJson;
            Patterns          = patterns;
            Overrides         = overrides;
        }

        internal Guid MediaItemId { get; }
        internal string FolderPath { get; }
        internal string? SingleFilePath { get; }
        internal bool IsMovie { get; }
        internal string? SeasonsJson { get; }
        internal string? SeasonOffsetsJson { get; }
        /// <summary>MediaItem.SpecialsJson — Season-0 places in the viewing order.</summary>
        internal string? SpecialsJson { get; }
        /// <summary>Effective rename patterns, Priority-ordered.</summary>
        internal IReadOnlyList<RenamePattern> Patterns { get; }
        internal IReadOnlyDictionary<string, EpisodeFileMapping> Overrides { get; }

        /// <summary>True when a resolve of <paramref name="other"/> must produce
        /// the same result as one of this (given an unchanged disk).</summary>
        internal bool SameAs(Inputs other)
        {
            if (MediaItemId != other.MediaItemId || IsMovie != other.IsMovie
                || !string.Equals(FolderPath, other.FolderPath, StringComparison.Ordinal)
                || !string.Equals(SingleFilePath, other.SingleFilePath, StringComparison.Ordinal)
                || !string.Equals(SeasonsJson, other.SeasonsJson, StringComparison.Ordinal)
                || !string.Equals(SeasonOffsetsJson, other.SeasonOffsetsJson, StringComparison.Ordinal)
                || !string.Equals(SpecialsJson, other.SpecialsJson, StringComparison.Ordinal)
                || Patterns.Count != other.Patterns.Count
                || Overrides.Count != other.Overrides.Count)
                return false;

            // Parsing reads only the pattern text, in this order.
            for (int i = 0; i < Patterns.Count; i++)
                if (!string.Equals(Patterns[i].Pattern, other.Patterns[i].Pattern, StringComparison.Ordinal)
                    || Patterns[i].Priority != other.Patterns[i].Priority)
                    return false;

            foreach (var (path, ov) in Overrides)
                if (!other.Overrides.TryGetValue(path, out var o)
                    || ov.Season != o.Season || ov.Episode != o.Episode
                    || !string.Equals(ov.Source, o.Source, StringComparison.Ordinal))
                    return false;
            return true;
        }
    }

    /// <summary>
    /// Resolve one item from loaded <see cref="Inputs"/>: walk its folder and
    /// parse every video. The result is cached per item (see
    /// <see cref="MediaFileResolveCache"/>) and reused while the inputs and the
    /// folder tree are unchanged — MediaDetail, next-up, the calendar and every
    /// episode thumbnail used to repeat the full walk + parse. Throws whatever
    /// the directory walk throws.
    /// </summary>
    public MediaFileDto[] Resolve(Inputs input)
    {
        // Flat-section single-file rows store one absolute path directly.
        if (!string.IsNullOrEmpty(input.SingleFilePath))
        {
            if (!File.Exists(input.SingleFilePath)) return Array.Empty<MediaFileDto>();
            var fi = new FileInfo(input.SingleFilePath);
            return new[] { new MediaFileDto(fi.FullName, fi.Name, null, null, fi.Length) };
        }

        if (_cache.TryGet(input, out var cached)) return cached;

        if (string.IsNullOrEmpty(input.FolderPath) || !Directory.Exists(input.FolderPath))
            return Array.Empty<MediaFileDto>();

        var (files, directories) = ResolveFromDisk(input);
        _cache.Store(input, files, directories);
        // Callers get their own array; the cached one is never handed out.
        return (MediaFileDto[])files.Clone();
    }

    private (MediaFileDto[] Files, List<(string Path, DateTime LastWriteUtc)> Directories) ResolveFromDisk(Inputs input)
    {
        var folderPath        = input.FolderPath;
        bool isMovie          = input.IsMovie;
        var effectivePatterns = input.Patterns;
        var overrides         = input.Overrides;

        // For Series with ≤ 1 declared season, fall back to season=1 when
        // patterns extract an episode but no season. Typical k-drama /
        // single-cour release layout: title-named parent folder + bare
        // numeric filenames, no "Season 1" anywhere on disk.
        int declaredSeasons = CountSeasonsInJson(input.SeasonsJson);
        bool defaultToSeasonOne = !isMovie && declaredSeasons <= 1;

        // Per-season absolute offsets (donghua: TMDB one season, disk multi).
        // diskSeason → offset, so AbsoluteEpisode = offset + episode. Empty when
        // not applicable. See SeasonOffsetResolver / MediaItem.SeasonOffsetsJson.
        var seasonOffsets = ParseSeasonOffsets(input.SeasonOffsetsJson);

        // TMDB season structure (number → episode count), for distributing a
        // flat absolute-numbered disk into seasons. See AbsoluteToSeasonEpisode.
        var seasonStructure = ParseSeasonList(input.SeasonsJson);

        // Season-0 places in the viewing order (specials and films between
        // episodes). Null = never computed. See SpecialsPlacementService.
        var specials = isMovie ? null : SpecialsData.Parse(input.SpecialsJson);

        // Every directory of the tree with its last-write time, each read BEFORE
        // that directory is listed — the cache's proof that the listing it holds
        // is still current (adding/removing/renaming an entry bumps the mtime of
        // the directory containing it).
        var directories = new List<(string Path, DateTime LastWriteUtc)>
        {
            (folderPath, Directory.GetLastWriteTimeUtc(folderPath)),
        };

        // ── Pass 1: deterministic (season, episode) per file ──────────────────
        var raw = new List<(string FilePath, string FileName, int? Season, int? Episode, long Size, bool SeasonFromPath)>();
        // The path-season is a pure function of the directory, so it's computed
        // once per directory rather than once per file.
        var seasonByDir = new Dictionary<string, int?>(StringComparer.Ordinal);
        // Same walk as Directory.EnumerateFiles, but the size comes from the
        // enumeration entry instead of a second stat per file (on Windows the
        // directory listing already carries it), and non-video entries are
        // dropped before a path string is even built. Directories are yielded
        // too (for the stamps above); a directory entry comes out of its
        // parent's listing, before the walk descends into it.
        // The title's own asset dir (.animarr: trickplay, theme music, the
        // "optimize for TV" copies) holds derived videos, not episodes.
        var walk = new FileSystemEnumerable<(string Path, bool IsDirectory, long Size)>(
            folderPath,
            static (ref FileSystemEntry e) => (e.ToSpecifiedFullPath(), e.IsDirectory, e.IsDirectory ? 0 : e.Length),
            TreeWalk)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry e) =>
                e.IsDirectory ? !IsAssetDir(e.FileName) : VideoExtsBySpan.Contains(Path.GetExtension(e.FileName)),
            ShouldRecursePredicate = static (ref FileSystemEntry e) => !IsAssetDir(e.FileName),
        };
        foreach (var (filePath, isDirectory, size) in walk)
        {
            if (isDirectory)
            {
                directories.Add((filePath, Directory.GetLastWriteTimeUtc(filePath)));
                continue;
            }

            var fileName = Path.GetFileName(filePath);
            var parse    = _patterns.ParseFileName(fileName, effectivePatterns);
            var fileDir  = Path.GetDirectoryName(filePath) ?? folderPath;

            // Two different claims, deliberately kept apart. A season baked into
            // the FILE NAME by a release tag ("[TV-4] - 01") labels that one file.
            // A season read from the PATH ("Season 4/…") says the DISK is laid out
            // per-season. Only the latter may veto absolute-numbering distribution
            // below: conflating them let a single tagged weekly release switch off
            // the distribution for an entire flat library, collapsing it into S1.
            int? seasonFromName = parse.Season;
            int? seasonFromPath = null;
            if (seasonFromName is null && !seasonByDir.TryGetValue(fileDir, out seasonFromPath))
                seasonByDir[fileDir] = seasonFromPath = _patterns.DetectSeasonFromPath(fileDir, folderPath);
            int? season  = seasonFromName ?? seasonFromPath;
            int? episode = parse.IsMatched ? parse.Episode : null;

            // Bare-numeric filename fallback: `7.mkv`, `08.mkv`, `ep12.mkv`.
            if (episode is null)
                episode = TryParseBareNumericEpisode(fileName);

            // Season fallback for single-season series.
            if (episode is not null && season is null && defaultToSeasonOne)
                season = 1;

            // A film released inside a series run, sitting next to the episodes
            // with no number in its name ("… Movie … [1080p].mkv"): it is a
            // special, so it belongs in season 0 — where SpecialsPlacementService
            // gives it its slot and its place between episodes.
            if (!isMovie && episode is null && SpecialFiles.IsMovieName(fileName))
                season = 0;

            // Movies have no season/episode bucket — leave both null.
            if (isMovie) { season = null; episode = null; }

            // Season 0 (Specials) never counted as a numbered season folder, and
            // still doesn't — matching the old `Season is null or 0` test.
            raw.Add((filePath, fileName, season, episode, size, seasonFromPath is > 0));
        }

        // Absolute-numbering distribution applies ONLY to a genuinely FLAT disk —
        // no "Season N" folder (no file resolved to a season ≥ 1) — whose files
        // run straight past season 1. That separates a flat absolute release
        // (Stellar Transformation: 50 files numbered 1..50 → S1-S4) from a
        // season-foldered disk with a few stray un-parsed files, which must NOT
        // be redistributed.
        int s1Count = seasonStructure.Count > 0 ? seasonStructure[0].Count : 0;
        int maxFlatEp = raw.Where(r => r.Season is null && r.Episode is > 0)
                           .Select(r => r.Episode!.Value).DefaultIfEmpty(0).Max();
        // A multi-season show whose files all sit loose in one folder — the disk
        // is numbered absolutely, whatever any individual filename claims.
        bool flatDisk = !isMovie
            && seasonStructure.Count > 1
            && raw.All(r => !r.SeasonFromPath);      // no numbered season folders
        bool applyAbsolute = flatDisk
            && maxFlatEp > s1Count;                  // genuinely spans past S1

        // ── Pass 2: distribution → overrides → absolute number → DTO ──────────
        var results = new List<MediaFileDto>(raw.Count);
        foreach (var (filePath, fileName, season0, episode0, size, _) in raw)
        {
            int? season = season0, episode = episode0;
            string? source = null;
            int? absoluteEp = null;

            // Map a flat absolute number into the TMDB seasons (abs 13 → S2E1
            // when S1 has 12). Numbers within S1 just belong to season 1.
            if (applyAbsolute && season is null && episode is > 0)
            {
                var (s, e) = AbsoluteToSeasonEpisode(episode.Value, seasonStructure);
                if (s > 1)
                {
                    absoluteEp = episode;   // the bare number IS the TMDB absolute episode
                    season  = s;
                    episode = e;
                    source  = "absolute";
                }
                else
                {
                    season = 1;
                }
            }

            // Overlay a stored override (manual / LLM) — a null field keeps the
            // deterministic value, so a partial correction composes cleanly.
            if (!isMovie && overrides.TryGetValue(filePath, out var ov))
            {
                if (ov.Season.HasValue)  season  = ov.Season;
                if (ov.Episode.HasValue) episode = ov.Episode;
                source = ov.Source;
            }

            // Season-offset absolute number (the donghua case: TMDB one season,
            // disk split) — only when not already set by the distribution above.
            if (absoluteEp is null && season is not null && episode is not null &&
                seasonOffsets.TryGetValue(season.Value, out var off))
                absoluteEp = off + episode.Value;

            // No stored offsets, but we know (season, episode) and the disk is
            // flat-absolute: the TMDB season structure gives the same answer.
            // S4E01 with seasons [26,26,26,…] → absolute 79, which is what lines
            // a freshly-tagged weekly release up with the 78 bare-numbered files
            // already sitting next to it.
            if (absoluteEp is null && flatDisk && season is > 0 && episode is > 0)
                absoluteEp = SeasonEpisodeToAbsolute(season.Value, episode.Value, seasonStructure);

            SpecialInfoDto? special = !isMovie && season == 0
                ? SpecialInfoFor(filePath, fileName, folderPath, episode, specials, seasonOffsets)
                : null;

            results.Add(new MediaFileDto(filePath, fileName, season, episode, size, source, absoluteEp, special));
        }

        // Sort: by season → episode → filename so the catalog renders in a
        // predictable order regardless of how the OS returned directory entries.
        var sorted = results
            .OrderBy(f => f.Season ?? int.MaxValue)
            .ThenBy(f => f.Episode ?? int.MaxValue)
            .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (sorted, directories);
    }

    /// <summary>
    /// A Season-0 file's place in the viewing order, from its SpecialsJson entry.
    /// The place applies unless the user hid it, or — for a place found by date
    /// rather than set by hand — specials are switched off for the title or the
    /// file is a disc extra (NCOP, PV, …), whose disk number has nothing to do
    /// with TMDB's specials list.
    /// </summary>
    private static SpecialInfoDto SpecialInfoFor(string filePath, string fileName, string folderPath, int? episode,
        SpecialsData? specials, Dictionary<int, int> seasonOffsets)
    {
        var entry = episode is int e ? specials?.Find(e) : null;
        bool isFilm = SpecialFiles.IsMovieName(fileName) || entry is { Movie: true };
        if (entry is null) return new SpecialInfoDto(null, null, false, isFilm, TitleOff: specials?.Off == true);

        bool manual = entry.Src == SpecialsData.SrcManual;
        bool place  = entry.HasPlace && !entry.Hidden
                   && (manual || (!specials!.Off && !SpecialFiles.IsExtra(filePath, folderPath)));
        int? afterS = null, afterE = null;
        if (place && !entry.Tail)
            (afterS, afterE) = TmdbToDiskAnchor(entry.AfterS!.Value, entry.AfterE!.Value, seasonOffsets);
        return new SpecialInfoDto(afterS, afterE, place && entry.Tail, isFilm,
            entry.Title, entry.Src, entry.Hidden, specials!.Off);
    }

    /// <summary>Anchors computed from air dates use TMDB numbering. Where TMDB
    /// keeps the run as one season but the disk splits it (SeasonOffsetsJson
    /// {"3":106}), TMDB S1E110 is disk S3E4 — the episode the viewing order
    /// actually sees. A hand-set anchor is in disk numbering already and never
    /// carries a season-1 number past the first offset, so this leaves it be.</summary>
    private static (int Season, int Episode) TmdbToDiskAnchor(int season, int episode, Dictionary<int, int> seasonOffsets)
    {
        if (season != 1 || seasonOffsets.Count == 0) return (season, episode);
        int diskSeason = 1, offset = 0;
        foreach (var (s, off) in seasonOffsets.OrderBy(kv => kv.Value))
            if (off < episode && off >= offset) { diskSeason = s; offset = off; }
        return (diskSeason, episode - offset);
    }

    /// <summary>Counts top-level entries in MediaItem.SeasonsJson (a JSON array
    /// of SeasonMeta objects). Returns 0 on null/empty/malformed input — callers
    /// should treat that as "no season metadata" and apply the single-season
    /// default. Cheap one-shot parse; we only need the array length.</summary>
    private static int CountSeasonsInJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                return doc.RootElement.GetArrayLength();
        }
        catch { /* malformed — treat as zero */ }
        return 0;
    }

    /// <summary>Parse MediaItem.SeasonOffsetsJson (a JSON object {"3":106,…})
    /// into a diskSeason→offset map. Returns an empty map on null/malformed
    /// input. Keys are season numbers as strings; values are absolute offsets.</summary>
    internal static Dictionary<int, int> ParseSeasonOffsets(string? json)
    {
        var map = new Dictionary<int, int>();
        if (string.IsNullOrWhiteSpace(json)) return map;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (int.TryParse(p.Name, out var s) && p.Value.TryGetInt32(out var off))
                        map[s] = off;
        }
        catch { /* malformed — treat as no offsets */ }
        return map;
    }

    /// <summary>Parse MediaItem.SeasonsJson (TMDB season list) into ordered
    /// (number, episodeCount) pairs. Case-insensitive — stored casing varies.</summary>
    private static List<(int Number, int Count)> ParseSeasonList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var list = JsonSerializer.Deserialize<List<SeasonListEntry>>(json, SeasonListOpts);
            return list?.Select(s => (s.Number, s.EpisodeCount)).OrderBy(x => x.Number).ToList() ?? [];
        }
        catch { return []; }
    }

    private sealed record SeasonListEntry(int Number, int EpisodeCount);
    private static readonly JsonSerializerOptions SeasonListOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Map an absolute episode number to (season, episode) using the
    /// cumulative TMDB season episode counts: abs 13 with seasons [12,12,…] →
    /// (2, 1). Numbers past the last known season stay in the last season.</summary>
    private static (int Season, int Episode) AbsoluteToSeasonEpisode(
        int abs, List<(int Number, int Count)> seasons)
    {
        int cum = 0;
        foreach (var (number, count) in seasons)
        {
            if (abs <= cum + count) return (number, abs - cum);
            cum += count;
        }
        var last = seasons[^1];
        return (last.Number, abs - (cum - last.Count));
    }

    /// <summary>Inverse of <see cref="AbsoluteToSeasonEpisode"/>: (season 4,
    /// episode 1) with seasons [26,26,26,1] → absolute 79. Specials (season 0)
    /// are skipped rather than counted — they carry no absolute number and would
    /// otherwise shift every real season. Returns null when the season isn't in
    /// the known structure, so a bogus release tag can't invent a number.</summary>
    private static int? SeasonEpisodeToAbsolute(
        int season, int episode, List<(int Number, int Count)> seasons)
    {
        int cum = 0;
        foreach (var (number, count) in seasons)
        {
            if (number <= 0) continue;
            if (number == season) return cum + episode;
            cum += count;
        }
        return null;
    }

    /// <summary>Last-resort episode extraction for filenames that no rename
    /// pattern caught: a name whose stem is purely digits, or "e"/"ep" + digits.
    /// Examples: "7.mkv" → 7, "08.mkv" → 8, "ep12.mp4" → 12. Returns null for
    /// anything fancier (so we don't accidentally pull "2160" out of
    /// "Title.2160p.mkv" — that's still the pattern set's job).</summary>
    private static int? TryParseBareNumericEpisode(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var m = BareNumericEpisodeRegex().Match(stem);
        return m.Success && int.TryParse(m.Groups[1].ValueSpan, out var n) ? n : null;
    }

    [GeneratedRegex(@"^(?:ep?)?(\d{1,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex BareNumericEpisodeRegex();
}
