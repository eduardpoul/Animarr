using Animarr.Shared;
using Animarr.Shared.Models;
using Animarr.Shared.Requests;

namespace Animarr.UI.Services;

/// <summary>
/// The catalog as last loaded, kept for the app session:
///   • Library repaints from it at once (with its scroll position, see
///     motion.js) and refreshes quietly behind;
///   • a title page opens on the card's data — poster, title, rating — before
///     its own request answers (<see cref="Find"/>);
///   • Home's feed contributes its copy of the catalog, so the first visit to
///     Library after Home paints at once too.
/// Tied to the user and server it was loaded for.
/// </summary>
public sealed class LibraryCache
{
    private readonly IAnimarrApiClient _api;
    private readonly UserContextState _user;

    private Guid? _userId;
    private string _serverBase = "";
    private List<MediaItemDto>? _items;
    private Dictionary<Guid, MediaItemDto>? _byId;
    private LibraryFilters? _filters;

    // First user the auth probe reported. A page opened directly starts its
    // requests before the probe answers — this is the session they ran under.
    private Guid? _bootUser;
    private Guid? _lastUser;

    public LibraryCache(IAnimarrApiClient api, UserContextState user)
    {
        _api  = api;
        _user = user;
        _lastUser = _bootUser = user.Me?.User.Id;
        user.OnChange += OnUserChanged;
    }

    private void OnUserChanged()
    {
        var me = _user.Me?.User.Id;
        if (me is not null) _bootUser ??= me;
        if (_items is not null) _userId ??= _bootUser;
        // Another profile may see other sections.
        if (_lastUser is not null && me != _lastUser) _sections = null;
        _lastUser = me;
    }

    private bool IsCurrent => _items is not null
        && _userId is not null && _userId == _user.Me?.User.Id
        && string.Equals(_serverBase, MediaUrl.Base, StringComparison.OrdinalIgnoreCase);

    /// <summary>De-duplicated catalog sorted by title; null before the first load.</summary>
    public List<MediaItemDto>? Items => IsCurrent ? _items : null;

    /// <summary>Chips + folder map; null until Library itself has loaded once.</summary>
    public LibraryFilters? Filters => IsCurrent ? _filters : null;

    /// <summary>A title's card data, when the catalog has it.</summary>
    public MediaItemDto? Find(Guid id)
    {
        if (!IsCurrent) return null;
        _byId ??= _items!.ToDictionary(m => m.Id);
        return _byId.GetValueOrDefault(id);
    }

    /// <summary>Keep a freshly loaded catalog. Titles that didn't change keep
    /// their old instance, so cards already on screen don't re-render. Returns
    /// the list to show, and whether anything differs from the last one.</summary>
    /// <param name="requestedBy">Who was signed in when the request went out;
    /// null = the auth probe hadn't answered yet.</param>
    public (List<MediaItemDto> Items, bool Changed) Store(
        List<MediaItemDto> items, Guid? requestedBy, LibraryFilters? filters = null)
    {
        var changed = true;
        if (IsCurrent)
        {
            var old = _items!;
            _byId ??= old.ToDictionary(m => m.Id);
            changed = items.Count != old.Count;
            for (var i = 0; i < items.Count; i++)
            {
                if (_byId.TryGetValue(items[i].Id, out var was) && SameCard(was, items[i])) items[i] = was;
                if (!changed && !ReferenceEquals(items[i], old[i])) changed = true;
            }
        }
        else _filters = null;

        _userId     = requestedBy ?? _bootUser;
        _serverBase = MediaUrl.Base;
        _items      = items;
        _byId       = null;
        if (filters is not null) _filters = filters;
        return (items, changed);
    }

    /// <summary>Apply a change made on a title's own page (favourite) to its card.</summary>
    public void Patch(Guid id, Func<MediaItemDto, MediaItemDto> change)
    {
        if (!IsCurrent) return;
        var i = _items!.FindIndex(m => m.Id == id);
        if (i < 0) return;
        _items[i] = change(_items[i]);
        _byId = null;
    }

    private Task<FolderWatcherDto[]>? _sections;
    private DateTime _sectionsAt;
    private string _sectionsBase = "";

    /// <summary>Top-level folders. The shell, Home and Library all need them
    /// within the same second of a start, so that is one request.</summary>
    public Task<FolderWatcherDto[]> GetSectionsAsync()
    {
        if (_sections is { IsFaulted: false, IsCanceled: false } recent
            && _sectionsBase == MediaUrl.Base
            && DateTime.UtcNow - _sectionsAt < TimeSpan.FromSeconds(5))
            return recent;
        _sectionsAt   = DateTime.UtcNow;
        _sectionsBase = MediaUrl.Base;
        return _sections = _api.GetSectionFoldersAsync();
    }

    /// <summary>The whole catalog in card shape, one entry per logical title.</summary>
    public async Task<List<MediaItemDto>> FetchItemsAsync() =>
        Distinct(await _api.GetMediaItemsAsync(new MediaListQuery { Take = 10000, Sort = "title", View = MediaListQuery.CardView }));

    /// <summary>Collapse by Id first (defensive), then by (title, year), so the
    /// grid never shows the same logical title twice.</summary>
    private static List<MediaItemDto> Distinct(IEnumerable<MediaItemDto> items) =>
        items.DistinctBy(m => m.Id)
             .DistinctBy(m => (m.Title?.Trim().ToLowerInvariant() ?? "", m.Year))
             .ToList();

    /// <summary>Everything a card, a filter or a title page's first paint shows.</summary>
    private static bool SameCard(MediaItemDto a, MediaItemDto b) =>
        a.Title == b.Title && a.EnglishTitle == b.EnglishTitle && a.CjkTitle == b.CjkTitle
        && a.Year == b.Year && a.MediaType == b.MediaType && a.FolderId == b.FolderId
        && a.PosterPath == b.PosterPath && a.FanartPath == b.FanartPath
        && a.LastMetadataRefreshedAt == b.LastMetadataRefreshedAt
        && a.Rating == b.Rating && a.RatingCount == b.RatingCount
        && a.EpisodeCount == b.EpisodeCount && a.Hue == b.Hue
        && a.Studio == b.Studio && a.Language == b.Language && a.Description == b.Description
        && a.LlmConfidence == b.LlmConfidence && a.IdentificationStatus == b.IdentificationStatus
        && a.IsFavorite == b.IsFavorite
        && a.Tags.AsSpan().SequenceEqual(b.Tags)
        && a.CategoryNames.AsSpan().SequenceEqual(b.CategoryNames);
}

/// <summary>What Library's chips need besides the titles.</summary>
public sealed record LibraryFilters(
    List<CategoryDto> Categories,
    List<FolderWatcherDto> Sections,
    Dictionary<Guid, HashSet<Guid>> ChildFolderIdsBySection)
{
    /// <summary>Section → the folder ids under it (itself included). Without
    /// the folder list the map is empty: the folder filter degrades to a no-op.</summary>
    public static Dictionary<Guid, HashSet<Guid>> MapFolders(
        IEnumerable<FolderWatcherDto> sections, FolderWatcherDto[]? folders)
    {
        var map = new Dictionary<Guid, HashSet<Guid>>();
        if (folders is not { Length: > 0 }) return map;
        foreach (var sec in sections)
        {
            var ids = folders.Where(f => f.ParentSectionId == sec.Id).Select(f => f.Id).ToHashSet();
            ids.Add(sec.Id);
            map[sec.Id] = ids;
        }
        return map;
    }
}
