namespace Animarr.Shared.Requests;

/// <summary>
/// PUT body for <c>/api/media/{id}/specials</c> — the user's own say on where a
/// special (or a film inside a series) sits in the viewing order.
///
/// Name the special by its Season-0 <see cref="Episode"/>, or by
/// <see cref="FilePath"/> for a film file that has no Season-0 number yet (the
/// server gives it one). Then exactly one of: "watch after"
/// (<see cref="AfterSeason"/> + <see cref="AfterEpisode"/>), <see cref="AtEnd"/>,
/// <see cref="Hidden"/> (out of the order), or <see cref="Reset"/> (back to the
/// automatic place from the release date).
///
/// With neither episode nor file, <see cref="Enabled"/> switches specials in
/// the viewing order on/off for the whole title.
/// </summary>
public sealed record SpecialPlacementRequest(
    int?    Episode      = null,
    string? FilePath     = null,
    int?    AfterSeason  = null,
    int?    AfterEpisode = null,
    bool    AtEnd        = false,
    bool    Hidden       = false,
    bool    Reset        = false,
    bool?   Enabled      = null);
