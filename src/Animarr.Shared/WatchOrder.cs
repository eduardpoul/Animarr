using Animarr.Shared.Models;

namespace Animarr.Shared;

/// <summary>
/// The viewing order of a series' on-disk episodes — the one rule every "what
/// comes next / what came before" decision goes through (Next-Up, Continue,
/// the players' Next/Prev and auto-advance, "mark previous as watched"), on
/// the server, in the web UI and in the app alike.
///
/// Regular episodes (season ≥ 1) run in (season, episode) order. A Season-0
/// special whose <see cref="SpecialInfoDto"/> carries a place is slotted in
/// right after its anchor episode — e.g. a donghua film that happens between
/// episodes 150 and 151 — or after everything when it is <c>AtEnd</c>. Several
/// specials on one spot keep their Season-0 number order. The anchor need not
/// be on disk itself: the special lands where that episode would be.
///
/// Not in the order: Season-0 files without a place (they live on the Specials
/// tab only) and files with no episode number. A file's missing season counts
/// as season 1, matching the episode grid.
/// </summary>
public static class WatchOrder
{
    /// <summary>Lexicographic sort key: anchor season, anchor episode, then
    /// 0 for the regular episode itself / 1 for specials placed after it, then
    /// the special's own number.</summary>
    private readonly record struct SortKey(int A, int B, int Kind, int N) : IComparable<SortKey>
    {
        public int CompareTo(SortKey o)
        {
            int c = A.CompareTo(o.A);
            if (c != 0) return c;
            c = B.CompareTo(o.B);
            if (c != 0) return c;
            c = Kind.CompareTo(o.Kind);
            return c != 0 ? c : N.CompareTo(o.N);
        }
    }

    /// <summary>The (season, episode) a file plays as; null when it has no
    /// episode number.</summary>
    public static (int Season, int Episode)? KeyOf(MediaFileDto f)
        => f.Episode is int e ? (f.Season ?? 1, e) : null;

    /// <summary>True when the file takes part in the viewing order.</summary>
    public static bool InOrder(MediaFileDto f)
    {
        if (f.Episode is null) return false;
        var s = f.Season ?? 1;
        if (s >= 1) return true;
        return s == 0 && f.Special is { InOrder: true };
    }

    private static SortKey? SortKeyOf(MediaFileDto f)
    {
        if (!InOrder(f)) return null;
        var s = f.Season ?? 1;
        var e = f.Episode!.Value;
        if (s >= 1) return new SortKey(s, e, 0, 0);
        var sp = f.Special!;
        return sp.AtEnd
            ? new SortKey(int.MaxValue, int.MaxValue, 1, e)
            : new SortKey(sp.AfterSeason!.Value, sp.AfterEpisode!.Value, 1, e);
    }

    /// <summary>On-disk episodes in viewing order, one entry per (season, episode).</summary>
    public static List<(int Season, int Episode)> Build(IEnumerable<MediaFileDto> files)
    {
        var seen = new HashSet<(int, int)>();
        var keyed = new List<(SortKey Sort, (int Season, int Episode) Key)>();
        foreach (var f in files)
        {
            if (SortKeyOf(f) is not { } sk) continue;
            var key = KeyOf(f)!.Value;
            if (seen.Add(key)) keyed.Add((sk, key));
        }
        keyed.Sort((x, y) => x.Sort.CompareTo(y.Sort));
        return keyed.ConvertAll(k => k.Key);
    }

    /// <summary>On-disk files in viewing order — the first file of each
    /// (season, episode), for players that step through a file list.</summary>
    public static List<MediaFileDto> OrderFiles(IEnumerable<MediaFileDto> files)
    {
        var list = files as IReadOnlyList<MediaFileDto> ?? files.ToList();
        var byKey = new Dictionary<(int, int), MediaFileDto>();
        foreach (var f in list)
            if (KeyOf(f) is { } k) byKey.TryAdd(k, f);
        return Build(list).ConvertAll(k => byKey[k]);
    }

    /// <summary>Position of <paramref name="key"/> in <paramref name="order"/>, or -1.</summary>
    public static int IndexOf(IReadOnlyList<(int Season, int Episode)> order, (int Season, int Episode) key)
    {
        for (int i = 0; i < order.Count; i++)
            if (order[i] == key) return i;
        return -1;
    }

    /// <summary>True when <paramref name="a"/> is watched before <paramref name="b"/>.
    /// False when either is outside the order.</summary>
    public static bool IsBefore(IReadOnlyList<(int Season, int Episode)> order,
        (int Season, int Episode) a, (int Season, int Episode) b)
    {
        int ia = IndexOf(order, a), ib = IndexOf(order, b);
        return ia >= 0 && ib >= 0 && ia < ib;
    }

    /// <summary>The on-disk episode watched right after (season, episode).
    /// <paramref name="skip"/> drops candidates (hide-fillers). A special that
    /// is not in the order steps through its own season instead, as on the
    /// Specials tab. Null at the end, or when <paramref name="episode"/> is null.</summary>
    public static (int Season, int Episode)? Next(IEnumerable<MediaFileDto> files, int? season, int? episode,
        Func<(int Season, int Episode), bool>? skip = null)
        => Step(files, season, episode, +1, skip);

    /// <summary>The on-disk episode watched right before (season, episode). Mirror of <see cref="Next"/>.</summary>
    public static (int Season, int Episode)? Previous(IEnumerable<MediaFileDto> files, int? season, int? episode,
        Func<(int Season, int Episode), bool>? skip = null)
        => Step(files, season, episode, -1, skip);

    private static (int Season, int Episode)? Step(IEnumerable<MediaFileDto> files, int? season, int? episode,
        int delta, Func<(int Season, int Episode), bool>? skip)
    {
        if (episode is null) return null;
        var list = files as IReadOnlyList<MediaFileDto> ?? files.ToList();
        var cur = (Season: season ?? 1, Episode: episode.Value);
        var order = Build(list);
        int idx = IndexOf(order, cur);

        if (idx < 0)
        {
            // Not in the order. A regular episode that isn't on disk still has a
            // place: start from where it would sit.
            if (cur.Season >= 1)
            {
                var sk = new SortKey(cur.Season, cur.Episode, 0, 0);
                var byKey = list.Where(InOrder)
                                .GroupBy(f => KeyOf(f)!.Value)
                                .ToDictionary(g => g.Key, g => SortKeyOf(g.First())!.Value);
                idx = delta > 0
                    ? order.FindIndex(k => byKey[k].CompareTo(sk) > 0) - 1
                    : order.FindIndex(k => byKey[k].CompareTo(sk) > 0);
                if (delta > 0 && idx < -1) idx = order.Count - 1;   // nothing after it
                if (delta < 0 && idx < 0) idx = order.Count;        // everything is before it
            }
            else
            {
                // An unplaced special: walk its own season by number.
                var sameSeason = list.Where(f => f.Episode is not null && (f.Season ?? 1) == cur.Season)
                                     .Select(f => (Season: cur.Season, Episode: f.Episode!.Value))
                                     .Distinct()
                                     .OrderBy(k => k.Episode)
                                     .ToList();
                var cand = delta > 0
                    ? sameSeason.Where(k => k.Episode > cur.Episode)
                    : sameSeason.Where(k => k.Episode < cur.Episode).Reverse();
                foreach (var k in cand)
                    if (skip is null || !skip(k)) return k;
                return null;
            }
        }

        for (int i = idx + delta; i >= 0 && i < order.Count; i += delta)
            if (skip is null || !skip(order[i])) return order[i];
        return null;
    }
}
