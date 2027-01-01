using Animarr.Shared;
using Animarr.Shared.Models;

namespace Animarr.UI.Services;

/// <summary>
/// Loads everything Home shows. Lives outside the page so the PIN screen can
/// start it the moment the PIN is accepted (<see cref="WarmAsync"/>): Home then
/// opens on its content instead of a loading screen.
/// </summary>
public sealed class HomeFeedLoader(
    IAnimarrApiClient api, UserContextState user, HomeFeedCache cache, LibraryCache library)
{
    private const int DefaultHeroInterval = 30;
    private Task<bool>? _warming;

    /// <summary>Nothing but the boot screen has been on show yet. MainLayout
    /// clears it once the app has opened on a page other than Home.</summary>
    public bool FirstPage { get; set; } = true;

    /// <summary>Start loading the signed-in user's feed ahead of the navigation
    /// to Home. Completes when it is cached; never throws.</summary>
    public Task WarmAsync()
    {
        return _warming = LoadAsync();

        async Task<bool> LoadAsync()
        {
            try
            {
                var snapshot = await FetchAsync(user.Me?.User.Id, ShowsThisWeek(user.Preferences));
                cache.Store(snapshot);
                return snapshot.Complete;
            }
            catch { return false; /* Home loads it itself */ }
        }
    }

    /// <summary>Home's side of <see cref="WarmAsync"/>: waits for a warm-up
    /// still in flight. True = the cached feed is seconds old, so Home needn't
    /// refresh it behind the paint. Answers true once per warm-up.</summary>
    public Task<bool> TakeWarmAsync()
    {
        var warming = _warming;
        _warming = null;
        return warming ?? Task.FromResult(false);
    }

    private static bool ShowsThisWeek(UserPreferencesDto? prefs) =>
        HomeSections.Parse(prefs?.HomeSectionsJson).Any(e => e.Enabled && e.Key == "thisweek");

    /// <summary>The requests are independent, so they run side by side.</summary>
    public async Task<HomeFeedSnapshot> FetchAsync(Guid? userId, bool withThisWeek)
    {
        var complete = true;

        async Task<T> Safe<T>(Func<Task<T>> call, T fallback, bool required = false)
        {
            try { return await call(); }
            catch
            {
                if (required) complete = false;
                return fallback;
            }
        }

        // Continue Watching — v5 hero source of truth. At most 5 in-progress
        // titles for the current user; empty when nothing's started (Home
        // falls back to Featured).
        var continueTask = Safe(() => api.GetContinueWatchingAsync(take: 5), Array.Empty<ContinueWatchItemDto>());
        // Next Up — next episode per engaged series. Folds "new episode"
        // items into the hero and fills the rail under it.
        var nextUpTask = Safe(() => api.GetNextUpAsync(take: 12), Array.Empty<ContinueWatchItemDto>());
        // "This week" — airing events for the current week (rail collapses
        // when the week is empty).
        var calendarTask = withThisWeek
            ? Safe(() => api.GetCalendarAsync(back: 1, ahead: 7), Array.Empty<CalendarEventDto>())
            : Task.FromResult(Array.Empty<CalendarEventDto>());
        var sectionsTask = Safe(() => library.GetSectionsAsync(), Array.Empty<FolderWatcherDto>(), required: true);
        var foldersTask  = Safe(() => api.GetFoldersAsync(), Array.Empty<FolderWatcherDto>());
        var itemsTask    = Safe(() => library.FetchItemsAsync(), new List<MediaItemDto>(), required: true);
        // Carousel cadence from server config.
        var intervalTask = Safe(() => api.GetAppConfigValueAsync(AppConfigKeys.BackdropIntervalSec), (AppConfigEntryDto?)null);

        await Task.WhenAll(continueTask, nextUpTask, calendarTask,
                           sectionsTask, foldersTask, itemsTask, intervalTask);

        var weekEnd  = DateTime.Now.Date.AddDays(7);
        var thisWeek = calendarTask.Result
            .Where(e => e.AiringAtUtc.ToLocalTime().Date < weekEnd)
            .OrderBy(e => e.AiringAtUtc)
            .ToArray();

        var sections = sectionsTask.Result.OrderBy(f => f.Label).ToList();

        // Section → child-folder-id map, built right with the sections — NOT
        // in OnAfterRenderAsync (see git history: lifecycle race left the map
        // empty forever and folder pills filtered to zero).
        var childIds = LibraryFilters.MapFolders(sections, foldersTask.Result);

        var allItems = itemsTask.Result;
        // Known owner only — the boot load runs before the auth probe answers;
        // Home hands the catalog over once it knows whose it is.
        if (complete && userId is not null && userId == user.Me?.User.Id)
            allItems = library.Store(allItems, userId).Items;

        // Featured hero pool: everything with fanart, best-rated first. The
        // top-5 cut happens per folder in Home.ApplyFilter — cutting here
        // (library-wide) left most folder views without a hero.
        var featuredPool = allItems
            .Where(m => !string.IsNullOrEmpty(m.FanartPath))
            .OrderByDescending(m => m.Rating ?? 0)
            .ThenByDescending(m => m.RatingCount ?? 0)
            .ToList();

        return new HomeFeedSnapshot(
            userId, MediaUrl.Base, complete,
            continueTask.Result, nextUpTask.Result, [], thisWeek,
            sections, childIds, allItems, featuredPool,
            int.TryParse(intervalTask.Result?.Value, out var iv) ? iv : DefaultHeroInterval);
    }
}
