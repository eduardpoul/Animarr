using Animarr.Shared;
using Animarr.Shared.Models;
using Animarr.Shared.Requests;
using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Animarr.Web.Mapping;
using Animarr.Web.Services;
using Animarr.Web.Services.Auth;
using Animarr.Web.Services.Segments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using SharedEnums = Animarr.Shared;
using EfModels    = Animarr.Web.Data.Models;

namespace Animarr.Web.Endpoints;

/// <summary>
/// REST surface for the media catalog — list, edit, refresh, resolve
/// candidate matches, plus continue-watching hints for MediaDetail.
///
/// Catalog list endpoint applies filtering by tag/folder/type/search at
/// SQL level and returns lean projections that the catalog grid renders
/// without further server round-trips.
/// </summary>
using Animarr.Web.Services.Auth;

internal static class MediaEndpoints
{
    // Debounce for the lazy per-episode chromaprint fallback (see MediaSegments
    // GET): keys are "{itemId}|{season}|{episode}" we've already kicked a heavy
    // detect for this process, so repeat opens of a genuinely segment-less episode
    // don't re-decode its audio every time. Cleared on restart (cheap to redo).
    private static readonly ConcurrentDictionary<string, byte> _lazyHeavyTried = new();

    // Library curation — editing/deleting titles, re-identifying, picking art or
    // theme URLs (server-side fetches), manual episode/segment overrides. The
    // built-in view-only User role must not reach these; SystemSettings is the
    // admin bit ("Access Server Settings"). One constant so a looser choice
    // (e.g. UploadContent) stays a one-line change.
    private const string CuratePolicy = AuthConstants.Policies.SystemSettings;

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(ApiRoutes.Media, async (
            string? tag,
            string? search,
            SharedEnums.MediaItemType? type,
            Guid? folderId,
            string? category,
            Guid? categoryId,
            int? skip,
            int? take,
            string? sort,
            string? view,
            IDbContextFactory<AppDbContext> dbFactory,
            Animarr.Web.Services.Auth.IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // Read-only: rows are mapped to DTOs and dropped, so skip change
            // tracking (and its identity-map bookkeeping) for the whole library.
            var q = db.MediaItems.AsNoTracking();

            // v4 per-user filter — if the caller's role has a folder allowlist,
            // hide every MediaItem whose FolderId isn't in it. Built-in roles
            // (Master, User) leave FoldersJson empty → no filter.
            var me = await userCtx.GetCurrentUserAsync(ct);
            q = q.ApplyRoleFolderFilter(me?.Role);

            if (type is not null)
            {
                // Compare entity-enum to entity-enum. The old `(int)m.MediaType
                // == (int)type.Value` cast across two different MediaItemType
                // enums (entity vs Shared) — EF Core 10 fails to sanitise the
                // parameter for the Shared enum → 500 on every ?type= filter.
                var mt = (EfModels.MediaItemType)(int)type.Value;
                q = q.Where(m => m.MediaType == mt);
            }
            if (folderId is not null)
                q = q.Where(m => m.FolderId == folderId.Value);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = $"%{search}%";
                q = q.Where(m =>
                    EF.Functions.Like(m.Title, s) ||
                    (m.OriginalTitle != null && EF.Functions.Like(m.OriginalTitle, s)) ||
                    (m.EnglishTitle  != null && EF.Functions.Like(m.EnglishTitle,  s)));
            }
            if (!string.IsNullOrWhiteSpace(tag))
            {
                q = q.Where(m => m.Tags.Any(t => t.MediaTag.Name == tag));
            }
            if (categoryId is not null)
            {
                q = q.Where(m => m.Categories.Any(c => c.CategoryId == categoryId.Value));
            }
            else if (!string.IsNullOrWhiteSpace(category))
            {
                q = q.Where(m => m.Categories.Any(c => c.Category!.Name == category));
            }

            q = sort switch
            {
                "title"  => q.OrderBy(m => m.Title),
                "rating" => q.OrderByDescending(m => m.Rating ?? 0),
                "year"   => q.OrderByDescending(m => m.Year ?? 0),
                _        => q.OrderByDescending(m => m.CreatedAt),
            };

            if (skip is not null) q = q.Skip(skip.Value);
            if (take is not null) q = q.Take(take.Value);

            // Per-user IsFavorite — one query for the whole list, then
            // O(1) HashSet lookups during projection.
            HashSet<Guid>? favIds = null;
            if (userCtx.CurrentUserId is Guid uid)
            {
                favIds = (await db.UserFavorites
                    .Where(f => f.UserId == uid)
                    .Select(f => f.MediaItemId)
                    .ToListAsync(ct)).ToHashSet();
            }

            // ?view=card — the slim shape the list screens ask for (see
            // MediaListQuery.View / MediaMappings.CardRow). Projected in SQL,
            // so the heavy JSON/text columns are never read.
            if (string.Equals(view, MediaListQuery.CardView, StringComparison.OrdinalIgnoreCase))
            {
                var cards = await q.Select(MediaMappings.CardRow).AsSplitQuery().ToListAsync(ct);
                return Results.Ok(cards.Select(c => c.ToCardDto(favIds)).ToArray());
            }

            // Default: the full DTO — what every client before ?view= gets.
            // Split query: both collection Includes in one statement made
            // SQLite join tags × categories onto the wide MediaItems rows.
            var rows = await q
                .Include(m => m.Tags)
                .Include(m => m.Categories).ThenInclude(c => c.Category)
                .AsSplitQuery()
                .ToListAsync(ct);
            return Results.Ok(rows.Select(r => r.ToDto(favIds)).ToArray());
        });

        app.MapGet(ApiRoutes.MediaById, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // Folder-restricted roles get a 404 for titles outside their scope,
            // same as the catalog list hides them.
            var me = await userCtx.GetCurrentUserAsync(ct);
            var row = await db.MediaItems
                .Include(m => m.Tags)
                .Include(m => m.Categories).ThenInclude(c => c.Category)
                .ApplyRoleFolderFilter(me?.Role)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (row is null) return Results.NotFound();
            HashSet<Guid>? favIds = null;
            if (userCtx.CurrentUserId is Guid uid)
            {
                var isFav = await db.UserFavorites
                    .AnyAsync(f => f.UserId == uid && f.MediaItemId == id, ct);
                if (isFav) favIds = new HashSet<Guid> { id };
            }
            return Results.Ok(row.ToDto(favIds));
        });

        app.MapPut(ApiRoutes.MediaById, async (
            Guid id,
            UpdateMediaItemRequest request,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.MediaItems
                .Include(m => m.Tags)
                .Include(m => m.Categories).ThenInclude(c => c.Category)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();

            if (request.Title         is { } title)  entity.Title         = title;
            if (request.OriginalTitle is not null)   entity.OriginalTitle = request.OriginalTitle;
            if (request.CjkTitle      is not null)   entity.CjkTitle      = request.CjkTitle;
            if (request.EnglishTitle  is not null)   entity.EnglishTitle  = request.EnglishTitle;
            if (request.Year          is not null)   entity.Year          = request.Year;
            if (request.MediaType     is { } mt)     entity.MediaType     = (EfModels.MediaItemType)(int)mt;
            if (request.Description   is not null)   entity.Description   = request.Description;
            if (request.Tagline       is not null)   entity.Tagline       = request.Tagline;
            if (request.Genres        is not null)   entity.GenresJson    = MediaMappings.SerialiseStrings(request.Genres);
            if (request.Tags          is not null)   entity.TagsJson      = MediaMappings.SerialiseStrings(request.Tags);
            if (request.Status        is not null)   entity.Status        = request.Status;
            if (request.ContentRating is not null)   entity.ContentRating = request.ContentRating;
            if (request.Runtime       is not null)   entity.Runtime       = request.Runtime;
            if (request.Language      is not null)   entity.Language      = request.Language;
            if (request.Studio        is not null)   entity.Studio        = request.Studio;
            if (request.SeasonLabel   is not null)   entity.SeasonLabel   = request.SeasonLabel;
            if (request.Hue           is not null)   entity.Hue           = request.Hue;
            if (request.PosterPath    is not null)   entity.PosterPath    = request.PosterPath;
            if (request.FanartPath    is not null)   entity.FanartPath    = request.FanartPath;
            if (request.LogoPath      is not null)   entity.LogoPath      = request.LogoPath;
            entity.LastMetadataRefreshedAt = DateTime.UtcNow;

            // Replace tag associations atomically — easier than diffing.
            if (request.TagIds is not null)
            {
                entity.Tags.Clear();
                foreach (var tagId in request.TagIds.Distinct())
                {
                    entity.Tags.Add(new MediaItemTag { MediaTagId = tagId, MediaItemId = entity.Id });
                }
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(entity.ToDto());
        }).RequireAuthorization(CuratePolicy);

        app.MapDelete(ApiRoutes.MediaById, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();
            db.MediaItems.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(CuratePolicy);

        app.MapGet(ApiRoutes.MediaCandidates, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var entity = await db.MediaItems
                .Include(m => m.Tags)
                .Include(m => m.Categories).ThenInclude(c => c.Category)
                .ApplyRoleFolderFilter(me?.Role)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();
            return Results.Ok(entity.ToDto().Candidates);
        });

        // The metadata service's ApplyManualAsync needs the *folder* id, so
        // we look up MediaItem first to find the folder, then forward.
        app.MapPost(ApiRoutes.MediaResolve, async (
            Guid id,
            ResolveCandidateRequest request,
            IDbContextFactory<AppDbContext> dbFactory,
            MetadataService metadata,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.MediaItems
                .Include(m => m.Tags)
                .Include(m => m.Categories).ThenInclude(c => c.Category)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();

            try
            {
                await metadata.ApplyManualAsync(entity.FolderId, request.Source, request.ExternalId, ct);
            }
            catch (MetadataApplyException ex)
            {
                // A malformed / unknown ID: 422 with a code the drawer localizes
                // (it used to escape as a 500 with a misleading message).
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Metadata could not be applied",
                    extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
            }

            // ApplyManualAsync updates the row via its own DbContext; reload
            // from a fresh context so we return the new state.
            await using var fresh = await dbFactory.CreateDbContextAsync(ct);
            var updated = await fresh.MediaItems
                .Include(m => m.Tags)
                .Include(m => m.Categories).ThenInclude(c => c.Category)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            return updated is null ? Results.NoContent() : Results.Ok(updated.ToDto());
        }).RequireAuthorization(CuratePolicy);

        // "Refresh" routes through the identification queue with ForceRefresh=true
        // so we benefit from the same retry / log handling as auto-identify.
        app.MapPost(ApiRoutes.MediaRefresh, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();

            db.IdentificationQueues.Add(new IdentificationQueue
            {
                Id           = Guid.NewGuid(),
                FolderId     = entity.FolderId,
                Status       = EfModels.IdentificationQueueStatus.Queued,
                ForceRefresh = true,
                QueuedAt     = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
            IdentificationQueueProcessorService.Wake();
            return Results.Accepted();
        }).RequireAuthorization(CuratePolicy);

        // Poster / backdrop alternatives — projects the TMDB-image set fetched
        // by MetadataService into the candidate list the EditMetadataDrawer
        // renders. Each row is an ImageCandidateDto (Url + Width + Height) so
        // the picker can render a "1280x720" badge next to each thumbnail.
        app.MapGet(ApiRoutes.MediaPosterAlts, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            MetadataService metadata,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();
            var (posters, _, _) = await metadata.GetAvailableImagesAsync(entity.FolderId, ct);
            return Results.Ok(posters.ToArray());
        });
        app.MapGet(ApiRoutes.MediaBackdropAlts, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            MetadataService metadata,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();
            var (_, backdrops, _) = await metadata.GetAvailableImagesAsync(entity.FolderId, ct);
            return Results.Ok(backdrops.ToArray());
        });

        // Apply chosen poster / backdrop / logo. Downloads the image from the
        // candidate URL via TmdbClient.DownloadImageAsync, writes it to the
        // folder's MetaDir, and updates MediaItem.PosterPath / FanartPath /
        // LogoPath. Was missing on the API surface — the EditMetadataDrawer
        // POST got back a 400 with no body, surfacing as
        // "net_http_message_not_success_statuscode_reason" on the client.
        app.MapPost(ApiRoutes.MediaApplyImage, async (
            Guid id,
            ApplyImageRequest request,
            IDbContextFactory<AppDbContext> dbFactory,
            MetadataService metadata,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.ImageType) ||
                string.IsNullOrWhiteSpace(request.Url))
                return Results.BadRequest(new { error = "ImageType and Url are required." });
            if (request.ImageType is not ("poster" or "fanart" or "logo"))
                return Results.BadRequest(new { error = $"Unknown ImageType '{request.ImageType}'. Use poster, fanart, or logo." });

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();

            try
            {
                await metadata.ApplySelectedImageAsync(entity.FolderId, request.ImageType, request.Url, ct);
                return Results.NoContent();
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization(CuratePolicy);

        // ── Theme music ────────────────────────────────────────────────────────
        // Serves the cached anime OP/ED theme for the detail page's soft autoplay.
        // Lazy: on a cache miss for an anime-like item it fetches from AnimeThemes
        // on the fly (first hit is slow, then cached next to the media in .animarr/),
        // which backfills the existing library without a full re-identify. 404 when
        // the title has no theme. Range-enabled for seeking. Cookie or session
        // media token (the MAUI <audio> element loads cross-origin and carries
        // ?mt=, like /api/image). The file path comes from the DB (not the
        // client) so there's no path-injection; role folders apply (404).
        app.MapGet(ApiRoutes.MediaTheme, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            MetadataService metadata,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var item = await db.MediaItems.AsNoTracking().ApplyRoleFolderFilter(me?.Role)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (item is null) return Results.NotFound();

            var path = item.ThemePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                path = await metadata.EnsureThemeMusicAsync(id, ct);   // lazy backfill

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return Results.NotFound();

            var mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".ogg" or ".oga" => "audio/ogg",
                ".mp3"           => "audio/mpeg",
                ".m4a" or ".aac" => "audio/mp4",
                ".webm"          => "audio/webm",
                ".opus"          => "audio/opus",
                _                => "application/octet-stream",
            };
            return Results.File(path, mime, enableRangeProcessing: true);
        })
        .WithName("GetMediaTheme")
        .RequireAuthorization(MediaAuth.Policies.MediaSession);

        // Re-fetch the theme from AnimeThemes (Edit Metadata → THEME MUSIC → Rescan).
        // Forces a fresh lookup and bypasses the global enabled-gate (explicit action).
        app.MapPost(ApiRoutes.MediaThemeRefresh, async (
            Guid id, MetadataService metadata, CancellationToken ct) =>
        {
            var path = await metadata.RefreshThemeMusicAsync(id, ct);
            return path is null
                ? Results.NotFound(new { error = "No theme found for this title on AnimeThemes." })
                : Results.NoContent();
        }).RequireAuthorization(CuratePolicy);

        // Manual override (THEME MUSIC → Add): download a user-supplied direct audio URL.
        app.MapPost(ApiRoutes.MediaThemeManual, async (
            Guid id, string? url, MetadataService metadata, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(url))
                return Results.BadRequest(new { error = "A 'url' query parameter is required." });
            var path = await metadata.SetThemeFromUrlAsync(id, url, ct);
            return path is null
                ? Results.BadRequest(new { error = "Couldn't download audio from that URL." })
                : Results.NoContent();
        }).RequireAuthorization(CuratePolicy);

        app.MapGet(ApiRoutes.MediaBackdropList, async (
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var paths = await db.MediaItems
                .ApplyRoleFolderFilter(me?.Role)
                .Where(m => m.FanartPath != null)
                .OrderByDescending(m => m.Popularity ?? 0)
                .Take(20)
                .Select(m => m.FanartPath!)
                .ToListAsync(ct);
            return Results.Ok(paths.ToArray());
        });

        app.MapGet(ApiRoutes.MediaNeedsReview, async (
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var rows = await db.MediaItems
                .ApplyRoleFolderFilter(me?.Role)
                .Include(m => m.Tags)
                .Include(m => m.Categories).ThenInclude(c => c.Category)
                .Where(m => (int)m.IdentificationStatus == (int)SharedEnums.IdentificationStatus.NeedsReview)
                .OrderByDescending(m => m.CreatedAt)
                .ToListAsync(ct);
            return Results.Ok(rows.Select(r => r.ToDto()).ToArray());
        });

        // Count-only twin of the list above for the NavPane chip, which used
        // to download every NeedsReview DTO (candidates included) just to read
        // .Length. Same role folder filter + predicate, so it always matches
        // the list (and the hub's NeedsReviewCountChanged push).
        app.MapGet(ApiRoutes.MediaNeedsReviewCount, async (
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var count = await db.MediaItems
                .ApplyRoleFolderFilter(me?.Role)
                .CountAsync(m => (int)m.IdentificationStatus == (int)SharedEnums.IdentificationStatus.NeedsReview, ct);
            return Results.Ok(count);
        });

        // File enumeration — surfaces the (season, episode) → file mapping the
        // Razor MediaDetail page computes locally. WASM/MAUI consumers use this
        // to drive the per-episode Play CTA without filesystem access.
        app.MapGet(ApiRoutes.MediaFiles, async (
            Guid id,
            MediaFileResolver resolver,
            SeasonOffsetResolver seasonResolver,
            SpecialsPlacementService specials,
            MetadataService metadata,
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            if (!await db.MediaItems.IsVisibleAsync(me?.Role, id, ct)) return Results.NotFound();
            var files = await resolver.ResolveAsync(id, ct);
            // A season folder that arrived after identification: re-split the
            // seasons now (offsets feed the resolver), and tell open pages.
            if (await seasonResolver.RefreshForFilesAsync(id, files, ct) is Guid folderId)
            {
                files = await resolver.ResolveAsync(id, ct);
                metadata.NotifyMediaItemChanged(folderId);
            }
            // A film just downloaded into the series folder: give it its slot and
            // its place between episodes now rather than on the next sweep.
            try
            {
                if (await specials.RefreshForFilesAsync(id, files, ct))
                    files = await resolver.ResolveAsync(id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                loggerFactory.CreateLogger("SpecialsPlacement").LogWarning(ex, "Specials placement failed for {Id}", id);
            }
            return Results.Ok(files);
        });

        // The user's own placement of a special / film in the viewing order:
        // watch after SxEy, at the end, out of the order, back to automatic, or
        // the title-wide "specials in the viewing order" switch.
        app.MapPut(ApiRoutes.MediaSpecials, async (
            Guid id,
            SpecialPlacementRequest req,
            SpecialsPlacementService specials,
            MetadataService metadata,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (!await specials.SetPlacementAsync(id, req, ct)) return Results.BadRequest();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var folderId = await db.MediaItems.Where(m => m.Id == id).Select(m => (Guid?)m.FolderId).FirstOrDefaultAsync(ct);
            if (folderId is Guid fid) metadata.NotifyMediaItemChanged(fid);
            return Results.NoContent();
        }).RequireAuthorization(CuratePolicy);

        // Tier 2 — manual (season, episode) override for one file. Upserts a
        // "manual" row the resolver overlays on top of its deterministic parse;
        // manual is never clobbered by re-scans. Null season/episode keeps the
        // deterministic value for that field.
        app.MapPut(ApiRoutes.MediaFileMapping, async (
            Guid id,
            EpisodeMappingRequest req,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FilePath))
                return Results.BadRequest("FilePath is required.");

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (!await db.MediaItems.AnyAsync(m => m.Id == id, ct))
                return Results.NotFound();

            var row = await db.EpisodeFileMappings
                .FirstOrDefaultAsync(m => m.MediaItemId == id && m.FilePath == req.FilePath, ct);
            if (row is null)
            {
                row = new EfModels.EpisodeFileMapping { MediaItemId = id, FilePath = req.FilePath };
                db.EpisodeFileMappings.Add(row);
            }
            row.Season     = req.Season;
            row.Episode    = req.Episode;
            row.Source     = EfModels.MappingSource.Manual;
            row.Confidence = 1.0;
            row.UpdatedAt  = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(CuratePolicy);

        // Clear a stored override (?path=…) — reverts that file to the
        // deterministic parse. No-op if no row exists.
        app.MapDelete(ApiRoutes.MediaFileMapping, async (
            Guid id,
            string path,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await db.EpisodeFileMappings
                .Where(m => m.MediaItemId == id && m.FilePath == path)
                .ExecuteDeleteAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(CuratePolicy);

        // Tier 1 — ask the LLM to place files the deterministic parser left
        // unmatched. Stores Source="llm" overrides; returns the count placed
        // (0 when the LLM is disabled or unreachable — never an error).
        app.MapPost(ApiRoutes.MediaResolveEpisodes, async (
            Guid id,
            EpisodeLlmResolver llmResolver,
            CancellationToken ct) =>
        {
            var placed = await llmResolver.ResolveAsync(id, ct);
            return Results.Ok(placed);
        }).RequireAuthorization(CuratePolicy);

        // Compute per-season absolute offsets from TMDB air-date gaps (donghua:
        // TMDB one season, disk split). Stores MediaItem.SeasonOffsetsJson;
        // returns the diskSeason→offset map ({} when not applicable).
        app.MapPost(ApiRoutes.MediaResolveSeasons, async (
            Guid id,
            SeasonOffsetResolver seasonResolver,
            CancellationToken ct) =>
        {
            var offsets = await seasonResolver.ResolveAsync(id, ct);
            return Results.Ok(offsets ?? new Dictionary<int, int>());
        }).RequireAuthorization(CuratePolicy);

        // Continue-watching hint for the MediaDetail hero CTA. Resolution order:
        //   1) Resume the most-recently-touched in-progress episode/movie.
        //   2) Series/anime with no in-progress row → the next UNWATCHED episode
        //      on disk after the highest watched one (so "watched 1..228, only
        //      229 left" yields "Continue · EP 229", not "Play first episode").
        //   3) Nothing watched → play first; everything watched → rewatch.
        // User-scoped: only the current user's watch state counts.
        app.MapGet(ApiRoutes.MediaContinue, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            MediaFileResolver resolver,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var entity = await db.MediaItems.ApplyRoleFolderFilter(me?.Role).FirstOrDefaultAsync(m => m.Id == id, ct);
            if (entity is null) return Results.NotFound();

            var uid = userCtx.CurrentUserId;
            var states = await db.WatchStates
                .Where(w => w.MediaItemId == id && (uid == null || w.UserId == uid))
                .OrderByDescending(w => w.LastSeenAt)
                .ToListAsync(ct);

            // 1) Resume an in-progress row (mid-episode / mid-movie).
            var resume = states.FirstOrDefault(w => !w.IsWatched && w.ProgressMs is > 0);
            if (resume is not null)
            {
                var label = resume.Episode is null ? "Continue" : $"Continue · EP {resume.Episode:D2}";
                return Results.Ok(new ContinueWatchDto(
                    Kind: "continue", Label: label, MediaItemId: id,
                    Season: resume.Season, Episode: resume.Episode, FilePath: resume.FilePath,
                    ProgressMs: resume.ProgressMs, RuntimeMs: resume.RuntimeMs,
                    IsMovie: resume.Season == 0 && resume.Episode is int rsp
                             && (await resolver.ResolveAsync(id, ct))
                                .Any(f => f.Season == 0 && f.Episode == rsp && f.Special?.IsMovie == true)));
            }

            var watchedAny = states.Any(w => w.IsWatched);

            // Movies have no episode layout: watched → rewatch, else → play.
            if (entity.MediaType == EfModels.MediaItemType.Movie)
            {
                return Results.Ok(new ContinueWatchDto(
                    Kind: watchedAny ? "rewatch" : "first",
                    Label: watchedAny ? "Rewatch from start" : "Play movie",
                    MediaItemId: id, Season: null, Episode: null, FilePath: null,
                    ProgressMs: null, RuntimeMs: null));
            }

            // 2) Series/anime — find the next unwatched episode on disk.
            var watchedKeys = states
                .Where(w => w.IsWatched && w.Episode != null)
                .Select(w => (Season: w.Season ?? 1, Episode: w.Episode!.Value))
                .ToHashSet();

            MediaFileDto[] files;
            try { files = await resolver.ResolveAsync(id, ct); }
            catch { files = Array.Empty<MediaFileDto>(); }
            // The viewing order: regular episodes, with specials and films that
            // have a place slotted in between (WatchOrder). Specials without a
            // place live on the Specials tab — never where a show starts, but
            // still the last resort when they are all there is.
            var order = WatchOrder.Build(files);
            var regularFirst = order
                .Concat(files.Where(f => !WatchOrder.InOrder(f))
                             .Select(WatchOrder.KeyOf).OfType<(int Season, int Episode)>()
                             .Distinct()
                             .OrderBy(k => k.Season).ThenBy(k => k.Episode))
                .Distinct()
                .ToList();

            (int Season, int Episode)? target = null;
            if (regularFirst.Count > 0)
            {
                if (watchedKeys.Count > 0)
                {
                    // First episode after the furthest watched one (in viewing
                    // order) that's unwatched…
                    var maxIdx = watchedKeys.Select(k => WatchOrder.IndexOf(order, k)).DefaultIfEmpty(-1).Max();
                    if (maxIdx >= 0)
                        target = order.Skip(maxIdx + 1)
                            .Where(k => !watchedKeys.Contains(k))
                            .Select(k => ((int Season, int Episode)?)k)
                            .FirstOrDefault();
                    // …else the earliest unwatched gap (skipped middle episodes).
                    target ??= regularFirst
                        .Where(k => !watchedKeys.Contains(k))
                        .Select(k => ((int Season, int Episode)?)k)
                        .FirstOrDefault();
                }
                else
                {
                    // Nothing watched yet → first on-disk episode.
                    target = regularFirst[0];
                }
            }

            if (target is { } t)
            {
                var file = files.FirstOrDefault(f => (f.Season ?? 1) == t.Season && f.Episode == t.Episode);
                var firstEver = watchedKeys.Count == 0;
                var what = t.Season == 0
                    ? (file?.Special?.IsMovie == true ? "Movie" : $"SP {t.Episode:D2}")
                    : $"EP {t.Episode:D2}";
                return Results.Ok(new ContinueWatchDto(
                    Kind:       firstEver ? "first" : "next",
                    Label:      firstEver ? "Play first episode" : $"Continue · {what}",
                    MediaItemId: id,
                    Season:     t.Season,
                    Episode:    t.Episode,
                    FilePath:   file?.FilePath,
                    ProgressMs: null,
                    RuntimeMs:  null,
                    IsMovie:    t.Season == 0 && file?.Special?.IsMovie == true));
            }

            // 3) No unwatched episode on disk: rewatch if anything was watched,
            //    else a bare "play first" (no files resolved yet). A rewatch
            //    names the run's first episode — with no coordinates the client
            //    played whatever file sorted first (often a special) and logged
            //    its progress under a series-level (null, null) row.
            if (watchedAny && regularFirst.Count > 0)
            {
                var start = regularFirst[0];
                var startFile = files.FirstOrDefault(f => (f.Season ?? 1) == start.Season && f.Episode == start.Episode);
                return Results.Ok(new ContinueWatchDto(
                    Kind: "rewatch", Label: "Play again from start", MediaItemId: id,
                    Season: start.Season, Episode: start.Episode, FilePath: startFile?.FilePath,
                    ProgressMs: null, RuntimeMs: null));
            }
            return Results.Ok(new ContinueWatchDto(
                Kind:       watchedAny ? "rewatch" : "first",
                Label:      watchedAny ? "Play again from start" : "Play first episode",
                MediaItemId: id, Season: null, Episode: null, FilePath: null,
                ProgressMs: null, RuntimeMs: null));
        });

        // Per-episode thumbnail. Order: cache → TMDB episode still → ffmpeg frame
        // from the local video → the show's own art (so the card is never broken).
        // Lazy (the EpisodeCard <img loading="lazy">) + cached under the folder's
        // image-cache, so a 200-episode donghua stops repeating one season poster.
        app.MapGet(ApiRoutes.MediaEpisodeThumb, async (
            Guid id, int season, int episode,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            MediaFileResolver resolver,
            TmdbClient tmdb,
            MediaCachePaths cachePaths,
            Microsoft.Extensions.Caching.Memory.IMemoryCache memCache,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var item = await db.MediaItems.ApplyRoleFolderFilter(me?.Role)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (item is null) return Results.NotFound();

            // A found thumb never changes for its URL (the cache file is keyed by
            // season/episode and kept), but the URL carries no version stamp — so
            // a day, not immutable. private: role folders make it per-user.
            IResult Thumb(string path)
            {
                http.Response.Headers.CacheControl = "private, max-age=86400";
                return Results.File(path, "image/jpeg", enableRangeProcessing: true);
            }

            static bool Ok(string p) => File.Exists(p) && new FileInfo(p).Length > 0;
            var cache = Path.Combine(cachePaths.ForFolder(item.FolderId), $"ep-s{season}e{episode}.jpg");
            if (Ok(cache))
                return Thumb(cache);

            // Per-item cached: a season grid's first open no longer re-walks and
            // re-parses the whole folder for every card.
            var files = await resolver.ResolveAsync(id, ct);
            var f = files.FirstOrDefault(x => (x.Season ?? 1) == season && x.Episode == episode);

            // This card fell back to the show's art recently for the same file
            // (no still, no frame) — skip straight to that instead of repeating
            // the TMDB lookup and the ffmpeg spawn on every view.
            // A miss is only remembered when this pass actually established it:
            // not on a TMDB hiccup, not when the client went away mid-grab, and
            // not again on a known miss (re-Remembering would slide the TTL on
            // every view and pin the fallback for as long as someone browses).
            var knownMiss  = EpisodeThumbMisses.IsKnown(memCache, id, season, episode, f?.FilePath);
            var definitive = true;
            if (!knownMiss)
            {
                // 1) TMDB episode still. For donghua absolute/re-split layouts the
                //    matching TMDB episode is the absolute one (single TMDB season).
                //    One (cached) season lookup serves every card of the grid.
                if (item.TmdbId is int tmdbId && tmdbId > 0)
                {
                    var tmdbSeason = f?.AbsoluteEpisode is not null ? 1 : season;
                    var tmdbEp     = f?.AbsoluteEpisode ?? episode;
                    try
                    {
                        var stills = await TmdbSeasonStills.GetAsync(memCache, tmdb, tmdbId, tmdbSeason, ct);
                        string? still = null;
                        stills?.TryGetValue(tmdbEp, out still);
                        if (!string.IsNullOrEmpty(still)
                            && await tmdb.DownloadImageAsync(TmdbClient.StillUrl(still!), cache, ct)
                            && Ok(cache))
                            return Thumb(cache);
                    }
                    catch { definitive = false; /* network/TMDB hiccup — fall through to ffmpeg */ }
                }

                // 2) ffmpeg frame from the on-disk video.
                if (f?.FilePath is string fp && File.Exists(fp)
                    && await GrabVideoFrameAsync(fp, cache, ct) && Ok(cache))
                    return Thumb(cache);
                ct.ThrowIfCancellationRequested();
            }

            // 3) Last resort: the show's own art, so the card is never broken.
            //    Not written as this episode's thumb (a still or a frame may turn
            //    up later): remembered for a while instead, and served with
            //    no-cache so the client picks up the real thumb once there is one.
            var fallback = item.FanartPath ?? item.PosterPath;
            if (!string.IsNullOrEmpty(fallback) && File.Exists(fallback))
            {
                if (!knownMiss && definitive)
                    EpisodeThumbMisses.Remember(memCache, id, season, episode, f?.FilePath);
                http.Response.Headers.CacheControl = "private, no-cache";
                return Results.File(fallback, "image/jpeg", enableRangeProcessing: true);
            }

            return Results.NotFound();
        })
        // Cookie or session media token, like the other visual endpoints: the
        // path is derived server-side from (id, season, episode), never taken raw
        // from the client; the native TV Image.Source loader / MAUI <img> can't
        // attach the cookie, so they append ?mt=. Role folders apply (404).
        .RequireAuthorization(MediaAuth.Policies.MediaSession);

        // ── Per-episode metadata (detailed-list view) ────────────────────────
        // Lazy-fetch + cache TMDB episode texts (title / synopsis / air date /
        // rating / runtime) for a title, mirroring the episode-thumb endpoint's
        // lazy pattern. Rows are keyed by TMDB (season, episode); the client maps
        // disk files to them via AbsoluteEpisode. Re-fetched when the metadata
        // language changes or the title is re-identified/-localized.
        app.MapGet(ApiRoutes.MediaEpisodes, async (
            Guid id,
            IDbContextFactory<AppDbContext> dbFactory,
            TmdbClient tmdb,
            SpecialsPlacementService specials,
            MetadataService metadata,
            IAppConfigService config,
            ILoggerFactory loggerFactory,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var item = await db.MediaItems.AsNoTracking().ApplyRoleFolderFilter(me?.Role)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (item is null) return Results.NotFound();
            // No TMDB id → no episode list to localize. The UI falls back to
            // "Episode N" titles, so an empty array is the right answer.
            if (item.TmdbId is not int tmdbId || tmdbId <= 0)
                return Results.Ok(Array.Empty<EpisodeMetaDto>());

            var lang = (await config.GetAsync(Animarr.Shared.AppConfigKeys.MetadataLanguage, ct) ?? "en")
                .Trim().ToLowerInvariant();

            var (cached, refreshed) = await EpisodeMetadataStore.GetFreshAsync(
                dbFactory, tmdb, item, lang, loggerFactory.CreateLogger("EpisodeMetadataFetcher"), ct);

            // Fresh air dates (specials included) can move specials and films in
            // the viewing order: re-place them now, and tell an open page.
            if (refreshed)
            {
                try
                {
                    if (await specials.RecomputeAsync(id, ct))
                        metadata.NotifyMediaItemChanged(item.FolderId);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    loggerFactory.CreateLogger("SpecialsPlacement").LogWarning(ex, "Specials placement failed for {Id}", id);
                }
            }

            var dtos = cached
                .OrderBy(e => e.Season).ThenBy(e => e.Episode)
                .Select(e => new EpisodeMetaDto(e.Season, e.Episode, e.Title, e.Overview, e.AirDate, e.Rating, e.RuntimeMin))
                .ToList();

            // A run TMDB keeps as one season but the disk splits (SeasonOffsetsJson
            // {"2":12}): files reach their rows through AbsoluteEpisode, but an
            // episode not on disk yet has no file — disk S2E3 showed "Episode 3".
            // Also list those rows under the disk's numbering (S2E3 = TMDB S1E15).
            var offsets = MediaFileResolver.ParseSeasonOffsets(item.SeasonOffsetsJson);
            if (offsets.Count > 0)
            {
                var have = dtos.Select(d => (d.Season, d.Episode)).ToHashSet();
                var s1 = dtos.Where(d => d.Season == 1).ToDictionary(d => d.Episode);
                var bounds = offsets.OrderBy(kv => kv.Key).ToList();
                for (int i = 0; i < bounds.Count; i++)
                {
                    var (season, offset) = (bounds[i].Key, bounds[i].Value);
                    int end = i + 1 < bounds.Count ? bounds[i + 1].Value : int.MaxValue;
                    foreach (var (abs, row) in s1.Where(kv => kv.Key > offset && kv.Key <= end))
                        if (have.Add((season, abs - offset)))
                            dtos.Add(row with { Season = season, Episode = abs - offset });
                }
            }
            return Results.Ok(dtos.OrderBy(e => e.Season).ThenBy(e => e.Episode).ToArray());
        });

        // ── Skip intro / credits segments ────────────────────────────────────
        // GET with ?season=&episode= returns one episode's segments and lazily
        // detects them via the cheap providers (AniSkip) on a first-watch miss,
        // so the player gets times immediately. Without params it returns every
        // segment already known for the item (no detection). Cookie or session
        // media token, like the other playback endpoints the player calls.
        app.MapGet(ApiRoutes.MediaSegments, async (
            Guid id,
            int? season,
            int? episode,
            IDbContextFactory<AppDbContext> dbFactory,
            MediaFileResolver resolver,
            SegmentDetectionService detector,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            var item = await db.MediaItems.AsNoTracking().ApplyRoleFolderFilter(me?.Role)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
            if (item is null) return Results.NotFound();

            if (season is int s && episode is int e)
            {
                var have = await db.EpisodeSegments.AsNoTracking()
                    .Where(x => x.MediaItemId == id && x.Season == s && x.Episode == e)
                    .ToListAsync(ct);

                bool missingIntro   = !have.Any(x => x.Kind == SegmentKind.Intro);
                bool missingCredits = !have.Any(x => x.Kind == SegmentKind.Credits);

                // Lazy detect on a miss using cheap providers only (AniSkip via
                // the AniList MAL-id bridge + chapters). Gated on EITHER kind
                // being missing — not just "nothing at all" — so an episode that
                // already has an intro but no credits (or vice versa) still gets
                // a retry instead of being stuck on the fallback below forever.
                // Best-effort — the player falls back to 95% if nothing pans out.
                MediaFileDto[]? files = null;
                if (missingIntro || missingCredits)
                {
                    try
                    {
                        files = await resolver.ResolveAsync(id, ct);
                        var fp = files.FirstOrDefault(f => (f.Season ?? 1) == s && f.Episode == e)?.FilePath;
                        if (!string.IsNullOrEmpty(fp))
                        {
                            if (await detector.DetectForEpisodeAsync(item, s, e, fp!, cheapOnly: true, ct))
                            {
                                have = await db.EpisodeSegments.AsNoTracking()
                                    .Where(x => x.MediaItemId == id && x.Season == s && x.Episode == e)
                                    .ToListAsync(ct);
                                missingIntro   = !have.Any(x => x.Kind == SegmentKind.Intro);
                                missingCredits = !have.Any(x => x.Kind == SegmentKind.Credits);
                            }

                            // Cheap providers still leave something missing. The heavy
                            // chromaprint provider can still detect it (e.g. donghua,
                            // which aren't on AniList, or an episode chromaprint simply
                            // missed on its last pass), but it decodes minutes of audio
                            // — too slow to run inline, and far too heavy to start the
                            // moment Play is pressed (up to 8 ffmpeg decodes, GBs of
                            // reads racing the player's first segments). The batch pass
                            // would do it, except it skips already-scanned titles
                            // (LastSegmentScanAt), so a newly-added episode — or a
                            // stubborn miss — never gets another shot. Queue THIS
                            // episode for the background pass, which runs it at low
                            // priority once nobody is watching; debounced once per
                            // process so repeat opens of a genuinely segment-less
                            // episode don't re-decode it; it'll be ready on a later open.
                            if ((missingIntro || missingCredits) && _lazyHeavyTried.TryAdd($"{id}|{s}|{e}", 0))
                            {
                                var peers = files
                                    .Where(f => (f.Season ?? 1) == s && f.Episode != null && !string.IsNullOrEmpty(f.FilePath))
                                    .Select(f => (f.Episode!.Value, f.FilePath!)).Distinct().ToList();
                                if (!SegmentDetectionQueue.TryEnqueue(new SegmentDetectionQueue.Request(item, s, e, fp!, peers)))
                                    _lazyHeavyTried.TryRemove($"{id}|{s}|{e}", out _);   // queue full — a later open retries
                            }
                        }
                    }
                    catch { /* best-effort lazy detection */ }
                }

                // Smart credits fallback: this episode has no detected credits →
                // guess a trigger time instead of the player's blunt 95%-of-runtime
                // fallback. See ComputeCreditsFallbackAsync for why this is a
                // distance-from-the-end estimate, not an absolute-time median.
                double? creditsFallback = null;
                if (missingCredits)
                {
                    try
                    {
                        files ??= await resolver.ResolveAsync(id, ct);
                        creditsFallback = await ComputeCreditsFallbackAsync(db, files, id, s, e, ct);
                    }
                    catch { /* best-effort — player falls back to 95% */ }
                }
                return Results.Ok(ToSegmentsDto(s, e, have, creditsFallback));
            }

            var all = await db.EpisodeSegments.AsNoTracking()
                .Where(x => x.MediaItemId == id)
                .ToListAsync(ct);
            var dtos = all
                .GroupBy(x => (x.Season, x.Episode))
                .OrderBy(g => g.Key.Season).ThenBy(g => g.Key.Episode)
                .Select(g => ToSegmentsDto(g.Key.Season, g.Key.Episode, g.ToList()))
                .ToArray();
            return Results.Ok(dtos);
        })
        .RequireAuthorization(MediaAuth.Policies.MediaSession);

        // Manual override — Source=Manual, never clobbered by detection. Null
        // start/end clears that kind's override.
        app.MapPut(ApiRoutes.MediaSegments, async (
            Guid id,
            SegmentOverrideRequest req,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            SegmentKind? kind = req.Kind?.ToLowerInvariant() switch
            {
                "intro"   => SegmentKind.Intro,
                "credits" => SegmentKind.Credits,
                "recap"   => SegmentKind.Recap,
                _         => null,
            };
            if (kind is null) return Results.BadRequest(new { error = "Kind must be intro, credits or recap." });

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            if (!await db.MediaItems.AnyAsync(m => m.Id == id, ct)) return Results.NotFound();

            var row = await db.EpisodeSegments.FirstOrDefaultAsync(
                x => x.MediaItemId == id && x.Season == req.Season && x.Episode == req.Episode && x.Kind == kind.Value, ct);

            if (req.StartSec is null || req.EndSec is null)
            {
                if (row is not null) { db.EpisodeSegments.Remove(row); await db.SaveChangesAsync(ct); }
                return Results.NoContent();
            }
            if (req.EndSec <= req.StartSec)
                return Results.BadRequest(new { error = "EndSec must be greater than StartSec." });

            if (row is null)
            {
                row = new EfModels.EpisodeSegment
                {
                    MediaItemId = id, Season = req.Season, Episode = req.Episode, Kind = kind.Value,
                };
                db.EpisodeSegments.Add(row);
            }
            row.StartSec      = req.StartSec.Value;
            row.EndSec        = req.EndSec.Value;
            row.Source        = SegmentSource.Manual;
            row.DetectedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(CuratePolicy);

        // ── Trickplay (seek-preview sprites) ─────────────────────────────────
        // Manifest for one episode (?season=&episode=) or the movie file (no
        // params). 204 when the background pass hasn't generated a sprite yet —
        // the player just shows no preview bubble. Never generates inline: a
        // sprite costs seconds of ffmpeg, far too slow for a player-start call.
        // Cookie or session media token, like the other playback endpoints;
        // role folders apply (204 for a title the caller can't see). The sprite
        // URL is relative — clients append their own ?mt= when they need one.
        app.MapGet(ApiRoutes.MediaTrickplay, async (
            Guid id,
            int? season,
            int? episode,
            IDbContextFactory<AppDbContext> dbFactory,
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var me = await userCtx.GetCurrentUserAsync(ct);
            if (!await db.MediaItems.IsVisibleAsync(me?.Role, id, ct)) return Results.NoContent();
            var q = db.TrickplayAssets.AsNoTracking().Where(a => a.MediaItemId == id);
            // Seasonless disk layouts store Season=null but the player asks with
            // season=1 — same ??1 convention as the segments endpoint.
            q = episode is int e
                ? q.Where(a => (a.Season ?? 1) == (season ?? 1) && a.Episode == e)
                : q.Where(a => a.Episode == null);
            var rows = await q.ToListAsync(ct);
            var row = rows.FirstOrDefault(r => File.Exists(r.SpritePath));
            if (row is null) return Results.NoContent();

            var spriteUrl = $"/api/image?path={Uri.EscapeDataString(row.SpritePath)}&t={row.GeneratedAtUtc.Ticks}";
            return Results.Ok(new TrickplayDto(
                spriteUrl, row.IntervalSec, row.TileWidth, row.TileHeight,
                row.Cols, row.Rows, row.Count));
        })
        .RequireAuthorization(MediaAuth.Policies.MediaSession);

        // Skip-intro/credits scan progress for the Settings indicator.
        app.MapGet(ApiRoutes.SegmentsStatus, async (
            IDbContextFactory<AppDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var total = await db.MediaItems.CountAsync(
                m => m.IdentificationStatus == EfModels.IdentificationStatus.Identified
                  || m.IdentificationStatus == EfModels.IdentificationStatus.Manual, ct);
            var scanned = await db.MediaItems.CountAsync(
                m => (m.IdentificationStatus == EfModels.IdentificationStatus.Identified
                   || m.IdentificationStatus == EfModels.IdentificationStatus.Manual)
                  && m.LastSegmentScanAt != null, ct);
            var withSegs = await db.EpisodeSegments.Select(s => s.MediaItemId).Distinct().CountAsync(ct);
            return Results.Ok(new SegmentScanStatusDto(total, scanned, withSegs));
        });

        // Reset scan flags → background pass reprocesses every title. Existing
        // detected segments stay (precedence lets a better source overwrite).
        app.MapPost(ApiRoutes.SegmentsRescan, async (
            IDbContextFactory<AppDbContext> dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await db.MediaItems.ExecuteUpdateAsync(
                s => s.SetProperty(m => m.LastSegmentScanAt, (DateTime?)null), ct);
            return Results.Accepted();
        }).RequireAuthorization(CuratePolicy);

        return app;
    }

    /// <summary>Collapse the per-(season,episode) segment rows into the flat DTO
    /// the player consumes.</summary>
    private static EpisodeSegmentsDto ToSegmentsDto(int season, int episode, List<EfModels.EpisodeSegment> segs,
        double? creditsStartFallback = null)
    {
        EfModels.EpisodeSegment? Pick(SegmentKind k) => segs.FirstOrDefault(x => x.Kind == k);
        var intro   = Pick(SegmentKind.Intro);
        var credits = Pick(SegmentKind.Credits);
        var recap   = Pick(SegmentKind.Recap);
        // No detected credits → use the fallback the caller passed (see
        // ComputeCreditsFallbackAsync), so the next-episode card still lands
        // near the ending instead of at the player's blunt 95%-of-runtime guess.
        return new EpisodeSegmentsDto(
            season, episode,
            intro?.StartSec,   intro?.EndSec,
            credits?.StartSec ?? creditsStartFallback, credits?.EndSec,
            recap?.StartSec,   recap?.EndSec);
    }

    /// <summary>Best-effort "next episode" trigger time for an episode whose own
    /// credits haven't been detected. A season-wide median of OTHER episodes'
    /// absolute credits-start time goes badly wrong whenever this episode's
    /// runtime deviates from theirs — e.g. a double-length special: neighbours'
    /// credits sit ~18 min into their own ~20 min episodes, nowhere near where a
    /// 35-min episode's ending actually falls, because episode CONTENT length
    /// varies a lot (that's the whole point of it being a different episode).
    ///
    /// What IS stable across episodes is the distance from the ending song to
    /// the very end of the file — the same ending theme (+ trailing stinger)
    /// takes roughly the same time regardless of how much story precedes it. So:
    /// take the nearest-numbered episodes with a detected credits row (closest
    /// cour-mates are the best analogue, since the ending theme itself can
    /// change between cours — same reasoning as the chromaprint nearest-peer
    /// fix), compute how far each one's credits sit from ITS OWN file end, and
    /// apply the median of that gap to this episode's own probed duration.
    ///
    /// ffprobe's duration read is a header parse (unlike chromaprint's audio
    /// decode), so probing a handful of files live is cheap — no caching needed.
    /// Clamped to never fire before 60% of this episode's own runtime, as a
    /// backstop against a thin or unusually-shaped sample.</summary>
    private static async Task<double?> ComputeCreditsFallbackAsync(
        AppDbContext db, MediaFileDto[] files, Guid mediaItemId, int season, int episode, CancellationToken ct)
    {
        var ownPath = files.FirstOrDefault(f => (f.Season ?? 1) == season && f.Episode == episode)?.FilePath;
        if (string.IsNullOrEmpty(ownPath)) return null;
        var ownDuration = await MediaProbe.GetDurationAsync(ownPath, ct);
        if (ownDuration <= 0) return null;

        var neighbours = await db.EpisodeSegments.AsNoTracking()
            .Where(x => x.MediaItemId == mediaItemId && x.Season == season
                     && x.Kind == SegmentKind.Credits && x.Episode != episode)
            .Select(x => new { x.Episode, x.StartSec })
            .ToListAsync(ct);
        if (neighbours.Count == 0) return null;

        var gaps = new List<double>();
        foreach (var n in neighbours.OrderBy(n => Math.Abs(n.Episode - episode)))
        {
            var path = files.FirstOrDefault(f => (f.Season ?? 1) == season && f.Episode == n.Episode)?.FilePath;
            if (string.IsNullOrEmpty(path)) continue;
            var dur = await MediaProbe.GetDurationAsync(path, ct);
            if (dur > n.StartSec) gaps.Add(dur - n.StartSec);
            if (gaps.Count >= 3) break;   // 3 nearest is enough for a stable median
        }
        if (gaps.Count == 0) return null;

        gaps.Sort();
        var guess = ownDuration - gaps[gaps.Count / 2];

        var floor = ownDuration * 0.6;
        return guess < floor ? floor : guess;
    }

    // Cap concurrent ffmpeg frame-grabs: opening a season fires a burst of lazy
    // <img> loads, and each cache miss would otherwise spawn its own encoder.
    private static readonly SemaphoreSlim _frameGrabGate = new(3);

    /// <summary>Best-effort: grab one ~480px-wide jpeg frame from <paramref name="file"/>
    /// into <paramref name="outPath"/>. Seeks 90s in (past the OP); retries near
    /// the start for very short clips.
    ///
    /// Both pipes are drained (ffmpeg's ~4 KB banner+stats on an unread stderr
    /// filled the Windows pipe buffer and hung the grab with its gate slot
    /// held), the frame is written to a temp file and moved into place only on
    /// a clean exit (the thumb endpoint serves any non-empty file at outPath,
    /// so a partial JPEG would stick), and a cancelled or stuck run is killed
    /// before the gate slot is released.</summary>
    private static async Task<bool> GrabVideoFrameAsync(string file, string outPath, CancellationToken ct)
    {
        await _frameGrabGate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            foreach (var ss in new[] { "90", "3" })
            {
                var tmp = $"{outPath}.{Guid.NewGuid():N}.tmp.jpg";
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "ffmpeg",
                        RedirectStandardError  = true,
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow  = true,
                    };
                    // -threads 2 (not auto = cores): with 3 gate slots a season's
                    // burst of thumbs otherwise spawns 3 × cores decoder threads;
                    // 2 rather than 1 because reaching the 90 s mark decodes up to
                    // a GOP of (possibly 4K HEVC) frames.
                    foreach (var a in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
                                              "-threads", "2", "-ss", ss, "-i", file,
                                              "-frames:v", "1", "-vf", "scale=480:-1",
                                              "-q:v", "4", "-y", tmp })
                        psi.ArgumentList.Add(a);

                    using var p = System.Diagnostics.Process.Start(psi);
                    if (p is null) continue;
                    var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
                    var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    try
                    {
                        await p.WaitForExitAsync(timeout.Token);
                        await Task.WhenAll(stdout, stderr);
                    }
                    catch (OperationCanceledException)
                    {
                        try { p.Kill(entireProcessTree: true); } catch { }
                        try { await p.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                        if (ct.IsCancellationRequested) return false;
                        continue;   // stuck on this offset — try the next one
                    }
                    if (p.ExitCode != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) continue;

                    try { File.Move(tmp, outPath, overwrite: true); }
                    catch (IOException) when (File.Exists(outPath) && new FileInfo(outPath).Length > 0)
                    {
                        // A concurrent grab of the same episode won and its file is
                        // being served (Windows won't replace an open file) — use it.
                    }
                    return true;
                }
                catch { /* try the next seek offset */ }
                finally
                {
                    try { File.Delete(tmp); } catch { /* absent after a successful move */ }
                }
            }
            return false;
        }
        finally { _frameGrabGate.Release(); }
    }
}
