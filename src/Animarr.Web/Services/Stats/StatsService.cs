using System.Text.Json;
using Animarr.Shared.Models;
using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Animarr.Web.Services.Stats;

/// <summary>
/// Builds the personal stats dashboard for one user. Two data sources:
/// WatchStates answer "what" (watched episodes/titles, by genre/studio/type,
/// estimated minutes), the WatchEvents journal answers "when" (heatmap,
/// streaks, monthly hours). Everything is scoped to the requesting user.
/// </summary>
public sealed class StatsService(IDbContextFactory<AppDbContext> dbFactory)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private const int HeatmapDays = 182;   // ~26 weeks — a half-year wall
    /// <summary>Week-after-week window — the heatmap's 26 weeks.</summary>
    private const int WeeklyWindow   = 26;
    /// <summary>A week counts for a title from this much watching.</summary>
    private const long WeekMinSeconds = 300;
    private const int WeeklyMinWeeks = 3;
    private const int WeeklyTake     = 6;

    /// <param name="viewerTz">The viewer's zone — "today" for the streaks.
    /// Day buckets were already filed in it by WatchEventRecorder.</param>
    public async Task<StatsDto> BuildAsync(Guid userId, TimeZoneInfo? viewerTz = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // ── "what" — the user's watched episodes, then their titles ─────────
        // Two narrow reads instead of one row per watched episode joined to
        // the wide MediaItems row (whose late-added columns sit in overflow
        // pages): (title, played runtime) per watched episode — same filter,
        // so the same rows in the same order as before — then each title's
        // display columns once.
        var watched = await db.WatchStates.AsNoTracking()
            .Where(w => w.UserId == userId && w.IsWatched)
            .Select(w => new { w.MediaItemId, w.RuntimeMs })
            .ToListAsync(ct);

        var titleIds = watched.Select(w => w.MediaItemId).Distinct().ToList();
        var titles = await db.MediaItems.AsNoTracking()
            .Where(m => titleIds.Contains(m.Id))
            .Select(m => new TitleRow(
                m.Id, m.MediaType, m.Runtime, m.Studio,
                m.GenresLocalizedJson, m.GenresJson, m.Title, m.EnglishTitle,
                m.OriginalTitle, m.CjkTitle, m.PosterPath))
            .ToDictionaryAsync(m => m.Id, ct);

        // Per-title rollup: episodes watched + estimated minutes. First-seen
        // order is kept — the rankings below are stable sorts, so it decides
        // ties exactly as before.
        var byTitle = watched
            .Where(w => titles.ContainsKey(w.MediaItemId))
            .GroupBy(w => w.MediaItemId)
            .Select(g =>
            {
                var row = titles[g.Key];
                return new TitleAgg(
                    row, Episodes: g.Count(), Minutes: g.Sum(w => MinutesOf(w.RuntimeMs, row)));
            })
            .ToList();

        var summaryEpisodes = byTitle.Sum(t => t.Episodes);
        var summaryTitles   = byTitle.Count;
        var totalMinutes    = byTitle.Sum(t => t.Minutes);

        // Top genres — by minutes, tie by titles. Grouped by the canonical
        // (English) genre: a title not re-localized yet carries only "Drama",
        // which used to stand as its own bar next to "драма". Each canonical
        // genre shows the localized label most titles give it (the two lists
        // are index-aligned), else the English one.
        var genreAcc   = new Dictionary<string, (int Titles, long Minutes)>(StringComparer.OrdinalIgnoreCase);
        var genreNames = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in byTitle)
        {
            var (canon, local) = GenreLists(t.Row);
            for (var i = 0; i < canon.Length; i++)
            {
                var g = canon[i];
                var cur = genreAcc.GetValueOrDefault(g);
                genreAcc[g] = (cur.Titles + 1, cur.Minutes + t.Minutes);
                if (local.Length == canon.Length && !string.IsNullOrWhiteSpace(local[i]))
                {
                    if (!genreNames.TryGetValue(g, out var names))
                        genreNames[g] = names = new(StringComparer.Ordinal);
                    names[local[i]] = names.GetValueOrDefault(local[i]) + 1;
                }
            }
        }
        string GenreLabel(string canon) => Capitalize(
            genreNames.TryGetValue(canon, out var names) && names.Count > 0
                ? names.MaxBy(kv => kv.Value).Key
                : canon);
        var topGenres = genreAcc
            .OrderByDescending(kv => kv.Value.Minutes).ThenByDescending(kv => kv.Value.Titles)
            .Take(12)
            .Select(kv => new StatBar(GenreLabel(kv.Key), kv.Value.Titles, kv.Value.Minutes))
            .ToList();

        // Top studios — by minutes.
        var topStudios = byTitle
            .Where(t => !string.IsNullOrWhiteSpace(t.Row.Studio))
            .GroupBy(t => t.Row.Studio!.Trim())
            .Select(g => new StatBar(g.Key, g.Count(), g.Sum(t => t.Minutes)))
            .OrderByDescending(s => s.Minutes).ThenByDescending(s => s.Titles)
            .Take(10)
            .ToList();

        // By media type.
        var byType = byTitle
            .GroupBy(t => TypeKey(t.Row.MediaType))
            .Select(g => new TypeSlice(g.Key, g.Count(), g.Sum(t => t.Episodes), g.Sum(t => t.Minutes)))
            .OrderByDescending(s => s.Minutes)
            .ToList();

        // Most-watched titles.
        var topTitles = byTitle
            .OrderByDescending(t => t.Minutes).ThenByDescending(t => t.Episodes)
            .Take(10)
            .Select(t => new TopTitleStat(
                t.Row.Id, DisplayTitle(t.Row),
                PosterUrlOf(t.Row),
                t.Episodes, t.Minutes))
            .ToList();

        // ── "when" — WatchEvents journal ────────────────────────────────────
        // Summed per stored day bucket in SQL, straight off the covering
        // (UserId, Date, SecondsWatched, …) index — the journal has one row
        // per episode per day and grows without bound. Days/months are then
        // rolled up from those sums exactly as from the raw rows.
        var days = await db.WatchEvents.AsNoTracking()
            .Where(e => e.UserId == userId)
            .GroupBy(e => e.Date)
            .Select(g => new { Date = g.Key, Seconds = g.Sum(e => e.SecondsWatched), Events = g.Count() })
            .ToListAsync(ct);

        var perDay = days
            .GroupBy(d => d.Date.Date)
            .ToDictionary(g => g.Key, g => g.Sum(d => d.Seconds) / 60);

        var heatmap = perDay
            .OrderBy(kv => kv.Key)
            .Select(kv => new HeatCell(kv.Key.ToString("yyyy-MM-dd"), kv.Value))
            .ToList();

        var byMonth = days
            .GroupBy(d => new DateTime(d.Date.Year, d.Date.Month, 1))
            .OrderBy(g => g.Key)
            .Select(g => new MonthStat(
                g.Key.ToString("yyyy-MM"), g.Sum(d => d.Seconds) / 60, g.Sum(d => d.Events)))
            .ToList();

        var today = RequestTimeZone.LocalDay(DateTime.UtcNow, viewerTz ?? TimeZoneInfo.Local);
        var (current, longest) = Streaks(perDay.Keys, today);

        var summary = new StatsSummary(
            summaryEpisodes, summaryTitles, totalMinutes,
            ActiveDays: perDay.Count, current, longest);

        var weekly = await WeeklyAsync(db, userId, today, titles, ct);

        return new StatsDto(summary, topGenres, topStudios, byType, topTitles, heatmap, byMonth, weekly);
    }

    /// <summary>Week after week: the series the user came back to in many of
    /// the last <see cref="WeeklyWindow"/> weeks — the weekly release they
    /// follow, or a long show worked through week by week. Ongoing runs first
    /// (watched this or last week, ≥ 2 weeks in a row), then by active weeks.
    /// Films are left out: three sittings of one film aren't a habit.</summary>
    private static async Task<List<WeeklyTitleStat>> WeeklyAsync(
        AppDbContext db, Guid userId, DateTime today, Dictionary<Guid, TitleRow> titles, CancellationToken ct)
    {
        var thisMonday  = today.Date.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var windowStart = thisMonday.AddDays(-7 * (WeeklyWindow - 1));
        var rows = await db.WatchEvents.AsNoTracking()
            .Where(e => e.UserId == userId && e.Date >= windowStart && e.SecondsWatched > 0)
            .Select(e => new { e.MediaItemId, e.Date, e.Season, e.Episode, e.SecondsWatched })
            .ToListAsync(ct);
        if (rows.Count == 0) return [];

        var candidates = new List<(Guid Id, bool[] Weeks, int Active, int Current, int Longest, int PerWeek, int Day)>();
        foreach (var g in rows.GroupBy(r => r.MediaItemId))
        {
            var seconds  = new long[WeeklyWindow];
            var episodes = new HashSet<(int Week, int? S, int? E)>();
            var days     = new HashSet<DateTime>();
            foreach (var r in g)
            {
                var w = (int)((r.Date.Date - windowStart).TotalDays / 7);
                if (w is < 0 or >= WeeklyWindow) continue;
                seconds[w] += r.SecondsWatched;
                episodes.Add((w, r.Season, r.Episode));
                days.Add(r.Date.Date);
            }
            var weeks  = seconds.Select(x => x >= WeekMinSeconds).ToArray();
            var active = weeks.Count(x => x);
            if (active < WeeklyMinWeeks) continue;

            // This week's episode may still be ahead: a run ending last week
            // is still current.
            var anchor  = weeks[^1] ? WeeklyWindow - 1 : weeks[^2] ? WeeklyWindow - 2 : -1;
            var current = 0;
            for (var i = anchor; i >= 0 && weeks[i]; i--) current++;
            int longest = 0, run = 0;
            foreach (var on in weeks) { run = on ? run + 1 : 0; longest = Math.Max(longest, run); }

            var perWeek = (int)Math.Max(1, Math.Round(
                episodes.Count(e => weeks[e.Week]) / (double)active, MidpointRounding.AwayFromZero));

            // Usual day: one weekday holds ≥ 40 % of the active days (and 3+).
            var byDow = days.GroupBy(d => ((int)d.DayOfWeek + 6) % 7)
                .Select(x => (Dow: x.Key, N: x.Count()))
                .OrderByDescending(x => x.N).FirstOrDefault();
            var day = byDow.N >= 3 && byDow.N >= days.Count * 0.4 ? byDow.Dow : -1;

            candidates.Add((g.Key, weeks, active, current, longest, perWeek, day));
        }
        if (candidates.Count == 0) return [];

        // Titles with journal time but no episode marked watched yet aren't in
        // the "what" rows — fetch their display columns.
        var missing = candidates.Select(c => c.Id).Where(id => !titles.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var extra = await db.MediaItems.AsNoTracking()
                .Where(m => missing.Contains(m.Id))
                .Select(m => new TitleRow(
                    m.Id, m.MediaType, m.Runtime, m.Studio,
                    m.GenresLocalizedJson, m.GenresJson, m.Title, m.EnglishTitle,
                    m.OriginalTitle, m.CjkTitle, m.PosterPath))
                .ToListAsync(ct);
            titles = new Dictionary<Guid, TitleRow>(titles);
            foreach (var m in extra) titles[m.Id] = m;
        }

        return candidates
            .Where(c => titles.TryGetValue(c.Id, out var row) && row.MediaType != MediaItemType.Movie)
            .OrderByDescending(c => c.Current >= 2)
            .ThenByDescending(c => c.Active)
            .ThenByDescending(c => c.Current)
            .Take(WeeklyTake)
            .Select(c =>
            {
                var row = titles[c.Id];
                return new WeeklyTitleStat(
                    c.Id, DisplayTitle(row), PosterUrlOf(row),
                    c.Weeks, c.Active, c.Current, c.Longest, c.PerWeek, c.Day);
            })
            .ToList();
    }

    // ── helpers ────────────────────────────────────────────────────────────

    /// <summary>Estimated minutes for one watched episode: the actually-played
    /// runtime where playback recorded it, else the title's metadata runtime,
    /// else a per-type default so id-poor donghua still count.</summary>
    private static long MinutesOf(long? runtimeMs, TitleRow r) =>
        runtimeMs is > 0 ? runtimeMs.Value / 60000
        : r.Runtime is > 0 ? r.Runtime.Value
        : r.MediaType == MediaItemType.Movie ? 100 : 24;

    /// <summary>A title's canonical (English) genres and their index-aligned
    /// localized labels (empty when not localized). A title with only a
    /// localized list uses it as the canonical one too.</summary>
    private static (string[] Canon, string[] Local) GenreLists(TitleRow r)
    {
        var canon = ParseGenres(r.GenresJson);
        var local = ParseGenres(r.GenresLocalizedJson);
        return canon.Length > 0 ? (canon, local) : (local, []);
    }

    private static string[] ParseGenres(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return (JsonSerializer.Deserialize<string[]>(json, JsonOpts) ?? []).Where(g => !string.IsNullOrWhiteSpace(g)).ToArray(); }
        catch { return []; }
    }

    /// <summary>TMDB's Russian film genres come lower-case ("драма") while TV
    /// ones are capitalized ("Боевик и Приключения") — even them out.</summary>
    private static string Capitalize(string s)
        => s.Length > 0 && char.IsLower(s[0]) ? char.ToUpperInvariant(s[0]) + s[1..] : s;

    private static string? PosterUrlOf(TitleRow r)
        => string.IsNullOrEmpty(r.PosterPath) ? null : $"/api/image?path={Uri.EscapeDataString(r.PosterPath)}";

    private static string TypeKey(MediaItemType t) => t switch
    {
        MediaItemType.Anime       => "anime",
        MediaItemType.Movie       => "movie",
        MediaItemType.Multserials => "cartoon",
        _                         => "series",
    };

    /// <summary>Display title — the human-readable name, avoiding a raw CJK
    /// original when a Latin title exists (mirrors MediaTitles.DisplayTitle
    /// without pulling the whole entity).</summary>
    private static string DisplayTitle(TitleRow r)
    {
        if (!string.IsNullOrWhiteSpace(r.Title) && !IsMostlyCjk(r.Title)) return r.Title;
        if (!string.IsNullOrWhiteSpace(r.EnglishTitle)) return r.EnglishTitle!;
        if (!string.IsNullOrWhiteSpace(r.Title)) return r.Title;
        return r.OriginalTitle ?? r.CjkTitle ?? "—";
    }

    private static bool IsMostlyCjk(string s)
    {
        int cjk = 0, letters = 0;
        foreach (var c in s)
        {
            if (!char.IsLetter(c)) continue;
            letters++;
            if (c is (>= '぀' and <= 'ヿ') or (>= '㐀' and <= '鿿')
                  or (>= '가' and <= '힯')) cjk++;
        }
        return letters > 0 && cjk * 2 > letters;
    }

    /// <summary>Current streak (consecutive active days ending today or
    /// yesterday) and the longest run ever, from the set of active days.</summary>
    private static (int Current, int Longest) Streaks(IEnumerable<DateTime> days, DateTime today)
    {
        var set = days.Select(d => d.Date).ToHashSet();
        if (set.Count == 0) return (0, 0);

        int longest = 0;
        foreach (var d in set)
        {
            if (set.Contains(d.AddDays(-1))) continue;   // not a run start
            int len = 1;
            var n = d.AddDays(1);
            while (set.Contains(n)) { len++; n = n.AddDays(1); }
            longest = Math.Max(longest, len);
        }

        // Current: walk back from today; allow it to have started yesterday.
        var anchor = set.Contains(today) ? today : set.Contains(today.AddDays(-1)) ? today.AddDays(-1) : (DateTime?)null;
        int current = 0;
        if (anchor is DateTime a)
        {
            current = 1;
            var p = a.AddDays(-1);
            while (set.Contains(p)) { current++; p = p.AddDays(-1); }
        }
        return (current, longest);
    }

    private sealed record TitleRow(
        Guid Id, MediaItemType MediaType, int? Runtime, string? Studio,
        string? GenresLocalizedJson, string? GenresJson,
        string Title, string? EnglishTitle, string? OriginalTitle, string? CjkTitle, string? PosterPath);

    private sealed record TitleAgg(TitleRow Row, int Episodes, long Minutes);
}
