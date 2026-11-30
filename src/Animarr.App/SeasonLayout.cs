using System.Text.RegularExpressions;
using Animarr.Shared.Models;

namespace Animarr.App;

/// <summary>
/// What a season's episode list shows in the native detail pages (TV and
/// phone): which numbers, and which specials / films sit between them in the
/// viewing order (<see cref="Animarr.Shared.WatchOrder"/>), as the web page does.
/// </summary>
internal static partial class SeasonLayout
{
    /// <summary>Episode numbers of a season's list: 1..N for a regular season;
    /// for specials the numbers on disk (films TMDB doesn't list sit on slots
    /// ≥ 1000, so never a 1..N run).</summary>
    public static List<int> Numbers(IReadOnlyList<MediaFileDto> files, int season, int metaCount)
    {
        if (season == 0)
            return files.Where(f => f.Season == 0 && f.Episode is > 0)
                        .Select(f => f.Episode!.Value).Distinct().Order().ToList();
        var maxFile = files.Where(f => (f.Season ?? 1) == season).Select(f => f.Episode ?? 0).DefaultIfEmpty(0).Max();
        var count = Math.Max(Math.Max(metaCount, maxFile), 1);
        return Enumerable.Range(1, count).ToList();
    }

    /// <summary>Specials / films placed inside a regular season's list, keyed by
    /// the episode number they follow (0 = before the first card). Anchors past
    /// the list's end, and "at the end" films on the last season, go after its
    /// last card.</summary>
    public static ILookup<int, MediaFileDto> PlacedIn(IReadOnlyList<MediaFileDto> files, int season,
        int lastEpisode, bool lastSeason)
    {
        if (season <= 0) return Enumerable.Empty<MediaFileDto>().ToLookup(_ => 0);
        var placed = files.Where(f => f.Season == 0 && f.Episode is not null && f.Special is { InOrder: true })
                          .GroupBy(f => f.Episode).Select(g => g.First())
                          .OrderBy(f => f.Episode)
                          .ToList();
        var keyed = new List<(int Key, MediaFileDto File)>();
        foreach (var f in placed.Where(f => !f.Special!.AtEnd && f.Special.AfterSeason == season))
        {
            var after = f.Special!.AfterEpisode!.Value;
            keyed.Add((after < 1 ? 0 : Math.Min(after, lastEpisode), f));
        }
        if (lastSeason)
            foreach (var f in placed.Where(f => f.Special!.AtEnd))
                keyed.Add((lastEpisode, f));
        return keyed.ToLookup(k => k.Key, k => k.File);
    }

    /// <summary>The last regular season of a title (where "at the end" films go).</summary>
    public static int LastRegularSeason(IEnumerable<int> metaSeasons, IReadOnlyList<MediaFileDto> files)
        => Math.Max(metaSeasons.Where(n => n > 0).DefaultIfEmpty(0).Max(),
                    files.Where(f => f.Season is not 0 && f.Episode is not null).Select(f => f.Season ?? 1).DefaultIfEmpty(0).Max());

    public static bool IsFilm(MediaFileDto f) => f.Season == 0 && f.Special?.IsMovie == true;

    /// <summary>"Фильм" / "SP 03".</summary>
    public static string Label(MediaFileDto f)
        => IsFilm(f)
            ? TvL.T("episode.movie", "Фильм", "Movie")
            : TvL.F("episode.special_short_fmt", "SP {0:00}", "SP {0:00}", f.Episode ?? 0);

    /// <summary>A special's display title: AniList's / the release name for a
    /// film, else "Спецвыпуск N".</summary>
    public static string Title(MediaFileDto f)
    {
        if (f.Special?.Title is { Length: > 0 } t) return t;
        if (IsFilm(f))
        {
            var stem = Path.GetFileNameWithoutExtension(f.FileName);
            stem = BracketRegex().Replace(stem, " ");
            stem = SpacesRegex().Replace(stem, " ").Trim(' ', '-', '.', '_');
            return stem.Length > 0 ? stem : f.FileName;
        }
        return TvL.F("detail.special_fmt", "Спецвыпуск {0}", "Special {0}", f.Episode ?? 0);
    }

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)")]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacesRegex();
}
