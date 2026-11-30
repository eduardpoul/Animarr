namespace Animarr.Shared.Models;

/// <summary>
/// One video file on disk that belongs to a <see cref="MediaItemDto"/>.
/// Maps server-side file enumeration + pattern parsing into a flat list
/// the client can render directly.
///
/// Season + Episode are nullable because the server can't always parse
/// them — movies live in a flat folder, and unmatched series files still
/// surface so the user can pick one manually.
///
/// <see cref="Source"/> tells the client WHERE the (season, episode) came
/// from: null = derived deterministically from the filename on the fly;
/// "manual" = a user correction stored in the DB; "llm" = an AI verdict.
/// Lets the UI badge AI/manual rows and offer "reset to auto".
///
/// <see cref="AbsoluteEpisode"/> is the TMDB single-season (absolute) episode
/// number for donghua/anime where TMDB lists the whole run as one season but
/// the disk is split (e.g. disk S3E1 → AbsoluteEpisode 107). Null when no
/// per-season offset applies. The disk Season/Episode stay as-is for grouping;
/// AbsoluteEpisode is what the UI uses to pull the correct TMDB episode metadata.
///
/// <see cref="Special"/> is set on Season-0 files (specials and films that sit
/// inside a series): where the special belongs in the viewing order and how to
/// label it. Null on every other file. See <see cref="Animarr.Shared.WatchOrder"/>.
/// </summary>
public sealed record MediaFileDto(
    string FilePath,
    string FileName,
    int? Season,
    int? Episode,
    long SizeBytes,
    string? Source = null,
    int? AbsoluteEpisode = null,
    SpecialInfoDto? Special = null);

/// <summary>
/// A Season-0 file's place in the viewing order. A special is watched right
/// after regular episode (<see cref="AfterSeason"/>, <see cref="AfterEpisode"/>),
/// or after every regular episode when <see cref="AtEnd"/> is set. With neither
/// set (no air date, or the user took it out of the order) it lives only on the
/// Specials tab.
/// </summary>
/// <param name="IsMovie">A feature-length special — labelled "Movie", not "Special N".</param>
/// <param name="Title">Display title when TMDB has none (AniList / cleaned file name).</param>
/// <param name="Source">Where the place came from: "tmdb" (air date), "anilist" (release date) or "manual".</param>
/// <param name="Hidden">The user took this special out of the order.</param>
/// <param name="TitleOff">Specials in the viewing order are switched off for the
/// whole title (only hand-placed ones stay in it).</param>
public sealed record SpecialInfoDto(
    int? AfterSeason,
    int? AfterEpisode,
    bool AtEnd,
    bool IsMovie,
    string? Title = null,
    string? Source = null,
    bool Hidden = false,
    bool TitleOff = false)
{
    /// <summary>True when the special takes part in the viewing order.</summary>
    public bool InOrder => AtEnd || (AfterSeason is not null && AfterEpisode is not null);
}
