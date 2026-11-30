using System.Globalization;
using System.Text.Json;

namespace Animarr.Web.Services;

/// <summary>
/// <c>MediaItem.SpecialsJson</c>: a title's Season-0 specials (films included)
/// and where each one sits in the viewing order. One entry per Season-0
/// episode number — TMDB's specials list, plus slots ≥ <see cref="FirstOwnSlot"/>
/// for films TMDB doesn't list (placed by their AniList release date).
/// </summary>
public sealed class SpecialsData
{
    /// <summary>Season-0 numbers from here on are Animarr's own slots for films
    /// TMDB doesn't list — far above any TMDB specials number, so a special TMDB
    /// adds later never collides with one.</summary>
    public const int FirstOwnSlot = 1000;

    public const string SrcTmdb    = "tmdb";
    public const string SrcAniList = "anilist";
    public const string SrcManual  = "manual";

    /// <summary>The user switched "specials in the viewing order" off for this
    /// title: only manually placed specials stay in it.</summary>
    public bool Off { get; set; }

    public List<SpecialEntry> Items { get; set; } = [];

    public SpecialEntry? Find(int episode) => Items.FirstOrDefault(i => i.E == episode);

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
    };

    public static SpecialsData? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<SpecialsData>(json, Json); }
        catch (JsonException) { return null; }
    }

    public string Serialize()
    {
        Items.Sort((a, b) => a.E.CompareTo(b.E));
        return JsonSerializer.Serialize(this, Json);
    }

    /// <summary>Where a special released on <paramref name="date"/> goes: right
    /// after the last regular episode that aired on or before it. Released after
    /// every regular episode we know of → at the end. Before the first one →
    /// ahead of it (episode 0 of the first season sorts before episode 1).</summary>
    public static (int? Season, int? Episode, bool Tail) AnchorFor(
        DateOnly date, IReadOnlyList<(DateOnly Date, int Season, int Episode)> regular)
    {
        if (regular.Count == 0) return (null, null, false);
        if (!regular.Any(r => r.Date > date)) return (null, null, true);
        var before = regular.Where(r => r.Date <= date)
                            .OrderBy(r => r.Season).ThenBy(r => r.Episode)
                            .LastOrDefault();
        if (before.Season > 0) return (before.Season, before.Episode, false);
        var first = regular.OrderBy(r => r.Season).ThenBy(r => r.Episode).First();
        return (first.Season, 0, false);
    }

    public static DateOnly? ParseDate(string? s)
        => DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}

/// <summary>One Season-0 episode. Short property names keep the stored JSON small.</summary>
public sealed class SpecialEntry
{
    /// <summary>Season-0 episode number.</summary>
    public int E { get; set; }
    /// <summary>Release date, yyyy-MM-dd (TMDB air date or AniList start date).</summary>
    public string? Air { get; set; }
    /// <summary>Runtime in minutes, when known.</summary>
    public int? Min { get; set; }
    /// <summary>Feature-length (≥ 60 min, or "movie" in the title).</summary>
    public bool Movie { get; set; }
    /// <summary>Title for a slot TMDB doesn't list (AniList).</summary>
    public string? Title { get; set; }
    /// <summary>AniList id of an own-slot film, so a re-run recognises it.</summary>
    public int? AniListId { get; set; }

    /// <summary>Watched right after this regular episode…</summary>
    public int? AfterS { get; set; }
    public int? AfterE { get; set; }
    /// <summary>…or after every regular episode.</summary>
    public bool Tail { get; set; }

    /// <summary>Where the place came from: tmdb / anilist (by date) or manual.</summary>
    public string Src { get; set; } = SpecialsData.SrcTmdb;
    /// <summary>The user took this special out of the viewing order.</summary>
    public bool Hidden { get; set; }

    public bool HasPlace => Tail || (AfterS is not null && AfterE is not null);
}
