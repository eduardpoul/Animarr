using Animarr.Shared;
using Animarr.Shared.Models;
using Animarr.Shared.Requests;
using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Animarr.Web.Services;
using Animarr.Web.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Animarr.Web.Endpoints;

/// <summary>
/// Auth flow + per-user identity surface: login/logout/setup,
/// <c>GET /api/me</c>, <c>GET|PATCH /api/me/preferences</c>, password change.
/// </summary>
internal static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // ─── Status probe (anonymous) ────────────────────────────────────
        // Bootstrap router calls this once on first load: drives /welcome
        // vs /login vs /setup vs /catalog decision.
        app.MapGet(ApiRoutes.AuthStatus, async (
            AuthService auth,
            IUserContext user,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            var setupRequired = await auth.IsSetupRequiredAsync(ct);
            // Profile count drives the native "who's watching" startup gate
            // (shown only when ≥2 profiles exist). Cheap COUNT; skipped while
            // setup is still pending (no users yet).
            int userCount = 0;
            if (!setupRequired)
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                userCount = await db.Users.CountAsync(ct);
            }
            return Results.Ok(new AuthStatusDto(
                SetupRequired: setupRequired,
                Authenticated: user.IsAuthenticated,
                UserCount: userCount));
        }).AllowAnonymous();

        // ─── First-run Setup ─────────────────────────────────────────────
        app.MapPost(ApiRoutes.AuthSetup, async (
            SetupRequest req,
            AuthService auth,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (req.Password != req.PasswordConfirm)
                return Results.BadRequest(new { error = "Passwords do not match" });

            var (ok, error, user) = await auth.CreateInitialMasterAsync(
                req.Name, req.Username, req.Email, req.Password, ct);
            if (!ok || user is null)
                return Results.BadRequest(new { error = error ?? "Setup failed" });

            // Pre-load role for the cookie claim
            await using var db = await http.RequestServices
                .GetRequiredService<IDbContextFactory<AppDbContext>>()
                .CreateDbContextAsync(ct);
            user.Role = await db.Roles.FirstAsync(r => r.Id == user.RoleId, ct);

            await auth.SignInCookieAsync(http, user);
            return Results.Ok(AuthService.ToDto(user));
        }).AllowAnonymous().RequireRateLimiting(RateLimitPolicies.Login);

        // ─── Login / Logout ──────────────────────────────────────────────
        app.MapPost(ApiRoutes.AuthLogin, async (
            LoginRequest req,
            AuthService auth,
            HttpContext http,
            CancellationToken ct) =>
        {
            var user = await auth.VerifyPasswordAsync(req.Username, req.Password, ct);
            if (user is null)
                return Results.Unauthorized();
            // ResetDevicePin = "Forgot PIN": the password just proved the
            // account, so drop its PIN on this device; the client's mandatory
            // "Set a PIN" step then asks for a new one.
            await auth.SignInCookieAsync(http, user, resetDevicePin: req.ResetDevicePin);
            return Results.Ok(AuthService.ToDto(user));
        }).AllowAnonymous().RequireRateLimiting(RateLimitPolicies.Login);

        // Sign-out = sign out of THIS device: the session ends and the profile
        // (with its PIN, and the device default if it was this profile) is
        // removed from the device, so the "Who's watching" picker no longer
        // offers it — coming back needs the password (or a TV pairing) again.
        app.MapPost(ApiRoutes.AuthLogout, async (
            AuthService auth,
            DevicePinService pins,
            IUserContext userCtx,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (userCtx.CurrentUserId is Guid uid)
            {
                try { await pins.ForgetAsync(http, uid, ct); }
                catch { /* sign-out must never fail */ }
            }
            await auth.SignOutCookieAsync(http);
            return Results.NoContent();
        }).AllowAnonymous();

        // ─── Me ──────────────────────────────────────────────────────────
        app.MapGet(ApiRoutes.Me, async (
            IUserContext userCtx,
            CancellationToken ct) =>
        {
            var u = await userCtx.GetCurrentUserAsync(ct);
            if (u is null || u.Role is null) return Results.Unauthorized();

            return Results.Ok(new MeDto(
                User: AuthService.ToDto(u),
                Permissions: new PermissionsDto(
                    u.Role.PermViewContent,
                    u.Role.PermUploadContent,
                    u.Role.PermSystemSettings,
                    u.Role.PermManageUsers),
                AllowedFolderIds: u.Role.GetAllowedFolderIds()?.ToArray()));
        }).RequireAuthorization();

        // ─── Preferences ─────────────────────────────────────────────────
        app.MapGet(ApiRoutes.MePreferences, async (
            HttpContext http,
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            IAppConfigService cfg,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var prefs = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == uid, ct);
            // Lazy-create defaults on first read.
            if (prefs is null)
            {
                prefs = NewPreferences(uid.Value, http);
                db.UserPreferences.Add(prefs);
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(ToDto(prefs, await LoudnessNormalizationAsync(cfg, ct)));
        }).RequireAuthorization();

        app.MapMethods(ApiRoutes.MePreferences, new[] { "PATCH" }, async (
            UpdatePreferencesRequest req,
            HttpContext http,
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            IAppConfigService cfg,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var prefs = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == uid, ct);
            if (prefs is null)
            {
                prefs = NewPreferences(uid.Value, http);
                db.UserPreferences.Add(prefs);
            }

            if (req.AccentHue is int hue)                 prefs.AccentHue          = Math.Clamp(hue, 0, 359);
            if (req.BackdropEnabled is bool bge)          prefs.BackdropEnabled    = bge;
            if (req.BackdropBlurPx is int blur)           prefs.BackdropBlurPx     = Math.Clamp(blur, 0, 30);
            if (req.BackdropBrightness is int br)         prefs.BackdropBrightness = Math.Clamp(br, 10, 80);
            if (req.BackdropIntervalSec is int interval)  prefs.BackdropIntervalSec= Math.Clamp(interval, 5, 600);
            if (req.TvMode is bool tv)                    prefs.TvMode             = tv;
            if (req.AudioPreferredLanguage is string apl) prefs.AudioPreferredLanguage = apl;
            if (req.SubtitlePreferredLanguage is string spl) prefs.SubtitlePreferredLanguage = spl;
            if (req.SubtitleSize is int ss)               prefs.SubtitleSize       = Math.Clamp(ss, 10, 48);
            if (req.DefaultVolume is int vol)             prefs.DefaultVolume      = Math.Clamp(vol, 0, 100);
            if (req.AudioPassthrough is bool ap)          prefs.AudioPassthrough   = ap;
            // NormalizeVolume is server-wide now (AppConfig) — a client's value is ignored.
            if (req.Language is string lang)              prefs.Language           = lang;
            if (req.Theme is string th)                   prefs.Theme              = ValidateTheme(th);
            if (req.HeroPagerStyle is string hps)         prefs.HeroPagerStyle     = ValidatePagerStyle(hps);
            if (req.ThemeMusicEnabled is bool tme)        prefs.ThemeMusicEnabled  = tme;
            if (req.ThemeMusicVolume is int tmv)          prefs.ThemeMusicVolume   = Math.Clamp(tmv, 0, 100);
            if (req.EpisodeListView is string elv)        prefs.EpisodeListView    = ValidateEpisodeListView(elv);
            // Canonicalise through the shared parser: unknown keys drop out,
            // missing known keys are appended, broken JSON falls back to null
            // (= defaults). Bounded by the parser, so no length games.
            if (req.HomeSectionsJson is string hsj)       prefs.HomeSectionsJson   = HomeSections.Normalize(hsj);
            if (req.RecsScope is string rs)               prefs.RecsScope          = rs.ToLowerInvariant() == "library" ? "library" : "everywhere";
            if (req.HideFillers is bool hfil)             prefs.HideFillers        = hfil;
            if (req.FillerOverridesJson is string foj)    prefs.FillerOverridesJson = NormalizeFillerOverrides(foj);
            prefs.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToDto(prefs, await LoudnessNormalizationAsync(cfg, ct)));
        }).RequireAuthorization();

        // ─── Edit own profile (Name / Email / AvatarHue) ───────────────
        // Self-edit surface that doesn't require the ManageUsers permission
        // (which gates /api/users/{id}). The signed-in user can patch their
        // own display fields; password changes still go through /me/password
        // with a current-password challenge, and RoleId is admin-only.
        // When Name changes we re-issue the cookie so the topbar avatar chip
        // / sidebar / DLNA "controlled by" labels pick up the new value on
        // the next request without forcing a re-login.
        app.MapMethods(ApiRoutes.MeProfile, new[] { "PATCH" }, async (
            UpdateMyProfileRequest req,
            AuthService auth,
            IUserContext userCtx,
            HttpContext http,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var u = await db.Users.Include(x => x.Role).FirstOrDefaultAsync(x => x.Id == uid, ct);
            if (u is null) return Results.Unauthorized();

            var nameChanged = false;
            if (req.Name is string n)
            {
                var trimmed = n.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    return Results.BadRequest(new { error = "Name cannot be empty" });
                if (!string.Equals(trimmed, u.Name, StringComparison.Ordinal))
                {
                    u.Name = trimmed;
                    nameChanged = true;
                }
            }
            if (req.Email is string e)
                u.Email = string.IsNullOrWhiteSpace(e) ? null : e.Trim();
            if (req.AvatarHue is int hue)
                u.AvatarHue = ((hue % 360) + 360) % 360; // normalise into [0, 359]

            await db.SaveChangesAsync(ct);

            // Re-issue cookie when the display name changed so the topbar /
            // sidebar avatar chip refresh without forcing the user to log out.
            // Cookie carries Name as a claim, so without this the chip would
            // keep showing the old value until next /api/me round-trip.
            if (nameChanged)
            {
                try
                {
                    await auth.SignOutCookieAsync(http);
                    await auth.SignInCookieAsync(http, u);
                }
                catch { /* cookie re-issue is opportunistic — UserCtx.RefreshMeAsync still picks it up */ }
            }
            return Results.Ok(AuthService.ToDto(u));
        }).RequireAuthorization();

        // ─── Change own password ────────────────────────────────────────
        app.MapPost(ApiRoutes.MePassword, async (
            ChangePasswordRequest req,
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(req.NewPassword) || req.NewPassword.Length < 6)
                return Results.BadRequest(new { error = "New password must be at least 6 characters" });
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == uid, ct);
            if (u is null) return Results.Unauthorized();
            bool ok;
            try { ok = BCrypt.Net.BCrypt.Verify(req.CurrentPassword, u.PasswordHash); }
            catch { ok = false; }
            if (!ok) return Results.BadRequest(new { error = "Current password is incorrect" });
            u.PasswordHash = AuthService.HashPassword(req.NewPassword);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization();

        // ─── Roster (any authenticated user) ─────────────────────────────
        // The switch-user picker + native "who's watching" gate need the list
        // of local profiles, and a NON-admin must be able to switch too — so
        // unlike GET /api/users (ManageUsers-only) this is readable by anyone
        // signed in. It returns a slim RosterUserDto with NO username/email —
        // just what the picker paints (name, role, avatar, PIN flag).
        // HasPin = "has a PIN on the CALLING device" — the only profiles a PIN
        // switch can reach from here. The device-scoped list the pickers use
        // is GET /api/auth/device; this full roster stays for older TV builds.
        app.MapGet(ApiRoutes.AuthRoster, async (
            IDbContextFactory<AppDbContext> dbFactory,
            DevicePinService pins,
            HttpContext http,
            CancellationToken ct) =>
        {
            var pinned = await pins.GetPinnedUserIdsAsync(http, ct);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // Materialise then project in memory (mirrors UsersEndpoints) so we
            // never lean on EF translating the role join / PIN flag.
            var rows = await db.Users
                .AsNoTracking()
                .Include(u => u.Role)
                .OrderBy(u => u.Name)
                .ToListAsync(ct);
            var roster = rows.Select(u => new RosterUserDto(
                u.Id,
                u.Name,
                u.Role?.Name ?? "",
                u.AvatarHue,
                u.AvatarPath,
                pinned.Contains(u.Id))).ToArray();
            return Results.Ok(roster);
        }).RequireAuthorization();

        // ─── Per-user favorites (v5) ─────────────────────────────────────
        // POST /api/me/favorites/{id} → star title for current user (idempotent)
        // DELETE /api/me/favorites/{id} → unstar (no-op if absent)
        // GET /api/me/favorites → array of starred media-item IDs
        app.MapPost("/api/me/favorites/{mediaItemId:guid}", async (
            Guid mediaItemId,
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // Verify the media item exists so we don't accumulate orphaned
            // favorites pointing at deleted catalog rows.
            var exists = await db.MediaItems.AnyAsync(m => m.Id == mediaItemId, ct);
            if (!exists) return Results.NotFound();
            var fav = await db.UserFavorites
                .FirstOrDefaultAsync(f => f.UserId == uid && f.MediaItemId == mediaItemId, ct);
            if (fav is null)
            {
                db.UserFavorites.Add(new Animarr.Web.Data.Models.UserFavorite
                {
                    UserId      = uid.Value,
                    MediaItemId = mediaItemId,
                    CreatedAt   = DateTime.UtcNow,
                });
                await db.SaveChangesAsync(ct);
            }
            return Results.NoContent();
        }).RequireAuthorization();

        app.MapDelete("/api/me/favorites/{mediaItemId:guid}", async (
            Guid mediaItemId,
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var fav = await db.UserFavorites
                .FirstOrDefaultAsync(f => f.UserId == uid && f.MediaItemId == mediaItemId, ct);
            if (fav is not null)
            {
                db.UserFavorites.Remove(fav);
                await db.SaveChangesAsync(ct);
            }
            return Results.NoContent();
        }).RequireAuthorization();

        app.MapGet(ApiRoutes.MeFavorites, async (
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var ids = await db.UserFavorites
                .Where(f => f.UserId == uid)
                .OrderByDescending(f => f.CreatedAt)
                .Select(f => f.MediaItemId)
                .ToArrayAsync(ct);
            return Results.Ok(ids);
        }).RequireAuthorization();

        // ─── Continue Watching (v5) ──────────────────────────────────────
        // GET /api/me/continue?take=N → at most N most-recent in-progress
        // titles for the current user. "In progress" means there's at least
        // one WatchState row for that media item where:
        //   • progress > 5% (so an accidental tap doesn't bury the list)
        //   • progress < 95% (already-finished episodes drop off)
        //   • IsWatched = false (toggled-watched titles drop off)
        // The newest row per media item wins so a series doesn't appear
        // 12 times in the hero.
        app.MapGet(ApiRoutes.MeContinue, async (
            int? take,
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            var limit = Math.Clamp(take ?? 8, 1, 24);

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // EF can't ORDER+GROUP cleanly here, so we do the dedup in memory
            // after a single pass. Small dataset (the user's recent plays) —
            // O(N) post-processing is fine.
            var rows = await db.WatchStates
                .AsNoTracking()
                .Where(w => w.UserId == uid && !w.IsWatched && w.ProgressMs.HasValue && w.RuntimeMs.HasValue && w.RuntimeMs > 0)
                .OrderByDescending(w => w.LastSeenAt)
                .Take(200) // safety cap
                .ToListAsync(ct);

            // Dedup by MediaItemId, keep newest LastSeenAt.
            var byItem = rows
                .GroupBy(w => w.MediaItemId)
                .Select(g => g.OrderByDescending(w => w.LastSeenAt).First())
                .Where(w =>
                {
                    var pct = (double)w.ProgressMs!.Value / w.RuntimeMs!.Value;
                    return pct >= 0.05 && pct < 0.95;
                })
                .Take(limit)
                .ToList();

            var mediaIds = byItem.Select(w => w.MediaItemId).ToList();
            var me = await userCtx.GetCurrentUserAsync(ct);
            var titles = await db.MediaItems
                .AsNoTracking()
                .ApplyRoleFolderFilter(me?.Role)
                .Where(m => mediaIds.Contains(m.Id))
                .Select(m => new {
                    m.Id, m.Title, m.PosterPath, m.FanartPath, m.Year,
                })
                .ToListAsync(ct);
            var titleMap = titles.ToDictionary(t => t.Id);

            var result = byItem
                .Where(w => titleMap.ContainsKey(w.MediaItemId))
                .Select(w =>
                {
                    var t = titleMap[w.MediaItemId];
                    var pct = (double)w.ProgressMs!.Value / w.RuntimeMs!.Value;
                    return new ContinueWatchItemDto(
                        MediaItemId: w.MediaItemId,
                        Title:       t.Title,
                        PosterPath:  t.PosterPath,
                        FanartPath:  t.FanartPath,
                        Year:        t.Year,
                        Season:      w.Season,
                        Episode:     w.Episode,
                        ProgressMs:  w.ProgressMs,
                        RuntimeMs:   w.RuntimeMs,
                        Progress:    Math.Clamp(pct, 0, 1),
                        LastSeenAt:  w.LastSeenAt ?? DateTime.UtcNow);
                })
                .ToArray();

            return Results.Ok(result);
        }).RequireAuthorization();

        // ─── Next Up (v5) ────────────────────────────────────────────────
        // GET /api/me/next-up?take=N → the next episode to watch per series the
        // user is engaged with (has ≥1 watched episode). "Next" = first on-disk
        // episode AFTER the user's highest watched one that is itself unwatched,
        // rolling across season boundaries. Covers BOTH "continue to the next
        // episode" and "you finished the run, a fresh episode just dropped".
        //
        // The latter is flagged IsNew (the next-up is the on-disk finale with
        // everything before it watched) so the Home hero can badge it as a "New
        // episode" update. Without per-file add timestamps this is a heuristic,
        // but it cleanly separates a mid-binge next-up from a freshly-landed one.
        app.MapGet(ApiRoutes.MeNextUp, async (
            int? take,
            IUserContext userCtx,
            IDbContextFactory<AppDbContext> dbFactory,
            MediaFileResolver resolver,
            CancellationToken ct) =>
        {
            var uid = userCtx.CurrentUserId;
            if (uid is null) return Results.Unauthorized();
            var limit = Math.Clamp(take ?? 12, 1, 24);

            await using var db = await dbFactory.CreateDbContextAsync(ct);

            // Engaged series, newest activity first. Cap the candidate pool —
            // each survivor triggers an on-disk file enumeration below, so we
            // don't want to walk the whole library on a Home load.
            const int candidateCap = 30;
            var rows = await db.WatchStates
                .AsNoTracking()
                .Where(w => w.UserId == uid && w.Episode != null)
                .Select(w => new { w.MediaItemId, w.Season, w.Episode, w.IsWatched, w.ProgressMs, w.RuntimeMs, w.LastSeenAt })
                .ToListAsync(ct);

            var engaged = rows
                .GroupBy(w => w.MediaItemId)
                .Where(g => g.Any(w => w.IsWatched))
                .Select(g => new
                {
                    MediaItemId = g.Key,
                    LastSeenAt  = g.Max(w => w.LastSeenAt) ?? DateTime.MinValue,
                    Watched     = g.Where(w => w.IsWatched)
                                   .Select(w => (Season: w.Season ?? 1, Episode: w.Episode!.Value))
                                   .ToHashSet(),
                })
                .OrderByDescending(x => x.LastSeenAt)
                .Take(candidateCap)
                .ToList();

            // Everything the resolver reads from the DB, for all candidates in one
            // batch (4 queries, not 4 per series — this endpoint used to run ~123
            // per Home load); the per-series disk walk + parse is then served from
            // the resolver's cache while the folder is unchanged. A failed load
            // skips every candidate, as a per-series failure skips that one.
            IReadOnlyDictionary<Guid, MediaFileResolver.Inputs> inputs;
            try { inputs = await resolver.LoadInputsAsync(db, engaged.Select(e => e.MediaItemId).ToList(), ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { inputs = new Dictionary<Guid, MediaFileResolver.Inputs>(); }

            var hits = new List<(Guid Id, int Season, int Episode, bool IsNew, DateTime LastSeenAt, bool IsMovie)>();
            foreach (var e in engaged)
            {
                MediaFileDto[] files;
                try
                {
                    files = inputs.TryGetValue(e.MediaItemId, out var input)
                        ? resolver.Resolve(input)
                        : Array.Empty<MediaFileDto>();
                }
                catch { continue; }

                // The viewing order (WatchOrder): regular episodes with specials
                // and films slotted in where they belong.
                var onDisk = WatchOrder.Build(files);
                if (onDisk.Count == 0) continue;

                // The furthest watched episode in that order. Watching only
                // unplaced specials says nothing about where the run stands.
                var maxIdx = e.Watched.Select(k => WatchOrder.IndexOf(onDisk, k)).DefaultIfEmpty(-1).Max();
                if (maxIdx < 0) continue;

                // First episode after it that's still unwatched.
                (int Season, int Episode)? next = null;
                int nextIdx = -1;
                for (int i = maxIdx + 1; i < onDisk.Count; i++)
                    if (!e.Watched.Contains(onDisk[i])) { next = onDisk[i]; nextIdx = i; break; }
                if (next is null) continue;

                // IsNew = caught up (everything before next-up watched) AND
                // next-up is the on-disk finale → a fresh episode landed.
                var caughtUp = onDisk.Take(nextIdx).All(k => e.Watched.Contains(k));
                var isNew = caughtUp && nextIdx == onDisk.Count - 1;

                var isFilm = next.Value.Season == 0
                    && files.Any(f => f.Season == 0 && f.Episode == next.Value.Episode && f.Special?.IsMovie == true);
                hits.Add((e.MediaItemId, next.Value.Season, next.Value.Episode, isNew, e.LastSeenAt, isFilm));
            }

            var ordered = hits.OrderByDescending(h => h.LastSeenAt).Take(limit).ToList();
            var ids = ordered.Select(h => h.Id).ToList();
            var me = await userCtx.GetCurrentUserAsync(ct);
            var titles = await db.MediaItems
                .AsNoTracking()
                .ApplyRoleFolderFilter(me?.Role)
                .Where(m => ids.Contains(m.Id))
                .Select(m => new { m.Id, m.Title, m.PosterPath, m.FanartPath, m.Year })
                .ToListAsync(ct);
            var titleMap = titles.ToDictionary(t => t.Id);

            var result = ordered
                .Where(h => titleMap.ContainsKey(h.Id))
                .Select(h =>
                {
                    var t = titleMap[h.Id];
                    // Carry the next-up episode's own watch progress, if any —
                    // so a "next" episode the user already started (e.g. 30s in,
                    // below the 5% continue-feed cut-off) still shows the hero
                    // progress bar. Any real progress also means it's no longer a
                    // pristine "new episode" → drop the IsNew badge.
                    var prog = rows.FirstOrDefault(w =>
                        w.MediaItemId == h.Id && (w.Season ?? 1) == h.Season && w.Episode == h.Episode);
                    long? pMs = prog?.ProgressMs;
                    long? rMs = prog?.RuntimeMs;
                    var pct = (pMs is > 0 && rMs is > 0)
                        ? Math.Clamp((double)pMs.Value / rMs.Value, 0, 1)
                        : 0;
                    var started = pMs is > 0;
                    return new ContinueWatchItemDto(
                        MediaItemId: h.Id,
                        Title:       t.Title,
                        PosterPath:  t.PosterPath,
                        FanartPath:  t.FanartPath,
                        Year:        t.Year,
                        Season:      h.Season,
                        Episode:     h.Episode,
                        ProgressMs:  pMs,
                        RuntimeMs:   rMs,
                        Progress:    pct,
                        LastSeenAt:  h.LastSeenAt,
                        IsNew:       h.IsNew && !started,
                        IsMovie:     h.IsMovie);
                })
                .ToArray();

            return Results.Ok(result);
        }).RequireAuthorization();

        return app;
    }

    /// <summary>Interface languages with a pack (LocalizationService.SupportedLanguages).</summary>
    private static readonly string[] UiLanguages = ["en", "ru", "uk", "de", "es"];

    /// <summary>First preferences row of a user. The language starts as the
    /// client's own (Accept-Language) — the one the sign-in screens were just
    /// shown in — instead of switching everybody to English after sign-in.</summary>
    private static UserPreferences NewPreferences(Guid userId, HttpContext http)
    {
        var language = http.Request.GetTypedHeaders().AcceptLanguage
            .OrderByDescending(l => l.Quality ?? 1)
            .Select(l => l.Value.ToString().Split('-')[0].ToLowerInvariant())
            .FirstOrDefault(l => UiLanguages.Contains(l));
        return new UserPreferences { UserId = userId, Language = language ?? "en" };
    }

    /// <summary>The server-wide loudness levelling switch, reported to every
    /// profile as <see cref="UserPreferencesDto.NormalizeVolume"/>.</summary>
    private static async Task<bool> LoudnessNormalizationAsync(IAppConfigService cfg, CancellationToken ct)
        => string.Equals(await cfg.GetAsync(Animarr.Shared.AppConfigKeys.LoudnessNormalization, ct), "true", StringComparison.OrdinalIgnoreCase);

    private static UserPreferencesDto ToDto(UserPreferences p, bool normalizeVolume) => new(
        p.AccentHue,
        p.BackdropEnabled,
        p.BackdropBlurPx,
        p.BackdropBrightness,
        p.BackdropIntervalSec,
        p.TvMode,
        p.AudioPreferredLanguage,
        p.SubtitlePreferredLanguage,
        p.SubtitleSize,
        p.DefaultVolume,
        p.AudioPassthrough,
        normalizeVolume,
        p.Language,
        ValidateTheme(p.Theme),
        p.HeroPagerStyle,
        p.ThemeMusicEnabled,
        p.ThemeMusicVolume,
        p.EpisodeListView,
        p.HomeSectionsJson,
        p.RecsScope,
        p.HideFillers,
        p.FillerOverridesJson);

    /// <summary>Canonicalise the per-title filler override map: keep only valid
    /// GUID keys with bool values, re-serialise compactly, null when empty.
    /// Guards the JSON column against client-sent garbage and unbounded growth.</summary>
    private static string? NormalizeFillerOverrides(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var raw = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, bool>>(json);
            if (raw is null || raw.Count == 0) return null;
            var clean = raw
                .Where(kv => Guid.TryParse(kv.Key, out _))
                .Take(2000)   // sanity cap; a real single-user library never approaches this
                .ToDictionary(kv => kv.Key, kv => kv.Value);
            return clean.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(clean);
        }
        catch { return null; }
    }

    // Fluent 2 redesign: exactly two themes, "dark" and "light" (the
    // <html data-theme> keys in Styles/tokens.css). The v5 personality slugs
    // still stored in older rows / sent by stale clients collapse onto them:
    // the paper-white "ink-and-paper" → light, everything else → dark.
    private static string ValidateTheme(string? t)
        => string.Equals(t, "light", StringComparison.OrdinalIgnoreCase)
        || string.Equals(t, "ink-and-paper", StringComparison.OrdinalIgnoreCase)
            ? "light"
            : "dark";

    private static readonly HashSet<string> ValidPagerStyles = new(StringComparer.OrdinalIgnoreCase) { "f", "g", "h" };
    private static string ValidatePagerStyle(string s)
        => ValidPagerStyles.Contains(s) ? s.ToLowerInvariant() : "g";

    // Episode-list layout on the detail page — "grid" (poster cards) or "list"
    // (detailed rows). Unknown values fall back to "grid" so a stale client
    // can't write a layout the page doesn't render.
    private static readonly HashSet<string> ValidEpisodeViews = new(StringComparer.OrdinalIgnoreCase) { "grid", "list" };
    private static string ValidateEpisodeListView(string s)
        => ValidEpisodeViews.Contains(s) ? s.ToLowerInvariant() : "grid";
}
