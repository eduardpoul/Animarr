using System.Text;
using System.Text.RegularExpressions;

namespace Animarr.Web.Services;

/// <summary>
/// File-name rules for Season-0 files inside a series: which ones are films,
/// which ones are disc extras that must never join the viewing order, and how
/// to turn a release name into a searchable title.
/// </summary>
public static partial class SpecialFiles
{
    /// <summary>A film released inside a series run: "… Movie …", "Gekijouban",
    /// "Juchang Ban", 剧场版 / 劇場版, "Фильм".</summary>
    [GeneratedRegex(@"(?i)(?:\bmovie\b|\bfilm\b|\bgekij(?:ou|ō|o)ban\b|\bjuchang\s*ban\b|фильм|剧场版|劇場版|电影版|電影版)")]
    private static partial Regex MovieNameRegex();

    /// <summary>Disc extras: creditless openings/endings, PVs, CMs, trailers,
    /// menus. Their number on disk has nothing to do with TMDB's specials list.</summary>
    [GeneratedRegex(@"(?i)(?:\bNC[ _-]?(?:OP|ED)\b|\bNC(?:OP|ED)\d*|\b(?:OP|ED)[ _-]?\d+\b|\bPV[ _-]?\d*\b|\bCM[ _-]?\d*\b|\btrailers?\b|\bteasers?\b|\bpreviews?\b|\bmenus?\b|\bcreditless\b)")]
    private static partial Regex ExtraNameRegex();

    [GeneratedRegex(@"(?i)^(?:extras?|ncop|nced|ncs|pvs?|cms?|bonus|trailers?|menus?|featurettes?|interviews?)$")]
    private static partial Regex ExtraFolderRegex();

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|【[^】]*】|（[^）]*）")]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"(?i)\b(?:\d{3,4}p|4k|uhd|web-?dl|web-?rip|bd-?rip|bd-?remux|blu-?ray|hdtv|hevc|avc|x26[45]|h\.?26[45]|aac|flac|ac3|opus|hdr10?|dv|10bit|8bit|multi|dub|sub)\b")]
    private static partial Regex QualityRegex();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex TokenRegex();

    /// <summary>True when the file name says it is a film.</summary>
    public static bool IsMovieName(string? name) => !string.IsNullOrEmpty(name) && MovieNameRegex().IsMatch(name);

    /// <summary>True when the file is a disc extra: its own name says so, or a
    /// folder between it and the title folder is an Extras/NCOP/PV/… folder.</summary>
    public static bool IsExtra(string filePath, string? titleFolder)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        if (ExtraNameRegex().IsMatch(name)) return true;

        var root = titleFolder?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dir = Path.GetDirectoryName(filePath);
        for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
        {
            var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (root is not null && string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase)) break;
            if (ExtraFolderRegex().IsMatch(Path.GetFileName(trimmed))) return true;
            dir = Path.GetDirectoryName(trimmed);
        }
        return false;
    }

    /// <summary>A release file name reduced to a searchable title:
    /// "[Anistar.org] Doupo Cangqiong Movie Shuang Di Zhi Zhan - Movie [1080p].mkv"
    /// → "Doupo Cangqiong Movie Shuang Di Zhi Zhan".</summary>
    public static string CleanTitle(string fileName)
    {
        var s = Path.GetFileNameWithoutExtension(fileName);
        s = BracketRegex().Replace(s, " ");
        // Dotted / underscored release names have no spaces at all.
        if (!s.Contains(' ')) s = s.Replace('.', ' ').Replace('_', ' ');
        s = s.Replace('：', ':').Replace('_', ' ');
        s = QualityRegex().Replace(s, " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        // A trailing " - Movie" / " - Film" label repeats what the title already says.
        s = Regex.Replace(s, @"(?i)\s*-\s*(?:the\s+)?(?:movie|film)\s*$", "");
        return s.Trim(' ', '-', ':', '.');
    }

    /// <summary>Share of <paramref name="query"/>'s words found in the best of
    /// <paramref name="names"/> (0..1). Case- and punctuation-insensitive.</summary>
    public static double TitleOverlap(string query, IEnumerable<string?> names)
    {
        var q = Tokens(query);
        if (q.Count == 0) return 0;
        double best = 0;
        foreach (var n in names)
        {
            if (string.IsNullOrWhiteSpace(n)) continue;
            var t = Tokens(n);
            if (t.Count == 0) continue;
            best = Math.Max(best, (double)q.Count(t.Contains) / q.Count);
        }
        return best;
    }

    private static HashSet<string> Tokens(string s)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in TokenRegex().Matches(s.Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
            set.Add(m.Value);
        return set;
    }
}
