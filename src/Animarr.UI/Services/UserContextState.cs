using Animarr.Shared;
using Animarr.Shared.Models;
using Animarr.Shared.Requests;

namespace Animarr.UI.Services;

/// <summary>
/// Per-circuit (Server) / per-process (WASM) cache of the current user identity
/// + preferences. MainLayout calls <see cref="LoadAsync"/> on boot; Login /
/// Setup screens call it again after a successful POST so the topbar/sidebar
/// re-render with the new identity. Components subscribe to <see cref="OnChange"/>
/// to react to login/logout/role changes.
///
/// Holds:
///   • <see cref="AuthStatus"/> — anonymous + setup probe
///   • <see cref="Me"/> — the MeDto (null while anonymous)
///   • <see cref="Preferences"/> — UserPreferencesDto (null while anonymous)
///
/// Concurrency: not thread-safe — Blazor circuits are single-threaded and the
/// WASM client runs on a single .NET thread, so cross-thread access doesn't
/// happen in normal flow.
/// </summary>
public sealed class UserContextState
{
    private readonly IAnimarrApiClient _api;

    public UserContextState(IAnimarrApiClient api) { _api = api; }

    public AuthStatusDto?       AuthStatus  { get; private set; }
    public MeDto?               Me          { get; private set; }
    public UserPreferencesDto?  Preferences { get; private set; }

    public event Action? OnChange;

    /// <summary>True once <see cref="LoadAsync"/> has finished (success or 401).
    /// Components gate their first paint on this so they don't flash unauthenticated
    /// chrome before the cookie probe completes.</summary>
    public bool Loaded { get; private set; }

    public bool IsAuthenticated => Me is not null;

    private DateTime _meAt;

    /// <summary>Identity + preferences were read moments ago (a sign-in or a
    /// profile switch just did it) — the shell mounting next needn't ask again.</summary>
    public bool JustRefreshed => Loaded && AuthStatus is not null && Me is not null && Preferences is not null
        && DateTime.UtcNow - _meAt < TimeSpan.FromSeconds(10);

    public bool Can(Func<PermissionsDto, bool> selector) =>
        Me is not null && selector(Me.Permissions);

    /// <summary>Boot probe — calls <c>/api/auth/status</c> (anonymous-safe),
    /// then if authenticated fetches <c>/api/me</c> + <c>/api/me/preferences</c>.
    /// When the request is anonymous, <see cref="Me"/> stays null and the
    /// router redirects to /welcome (or /setup if SetupRequired).</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        // All three requests go out at once — this was three serial round trips
        // on the boot path before the shell could paint. /me and
        // /me/preferences are speculative: on an anonymous boot they 401 and
        // their results are simply dropped below (faults observed, never
        // thrown).
        var statusTask = _api.GetAuthStatusAsync(ct);
        var meTask     = _api.GetMeAsync(ct);
        var prefsTask  = _api.GetMyPreferencesAsync(ct);
        ObserveFaults(meTask);
        ObserveFaults(prefsTask);
        try
        {
            AuthStatus = await statusTask;
            if (AuthStatus.Authenticated)
            {
                Me = await meTask;
                if (Me is not null)
                {
                    try { Preferences = await prefsTask; }
                    catch { Preferences = null; }
                }
            }
            else
            {
                Me = null;
                Preferences = null;
            }
        }
        catch
        {
            // Server unreachable — keep state empty so the SPA falls back to
            // the welcome route. Loaded=true means the boot probe finished
            // (success or failure) so spinners can stop.
        }
        Loaded = true;
        _meAt = DateTime.UtcNow;
        OnChange?.Invoke();
    }

    /// <summary>Apply a freshly-returned User from /auth/login or /auth/setup,
    /// then re-fetch the full /me payload to pick up permissions + folder scope.</summary>
    public async Task RefreshMeAsync(CancellationToken ct = default)
    {
        // /me and /me/preferences side by side (were serial).
        var meTask    = _api.GetMeAsync(ct);
        var prefsTask = _api.GetMyPreferencesAsync(ct);
        ObserveFaults(prefsTask);
        try
        {
            Me = await meTask;
            if (Me is not null)
            {
                try { Preferences = await prefsTask; }
                catch { Preferences = null; }
                AuthStatus = AuthStatus is null
                    ? new AuthStatusDto(false, true)
                    : new AuthStatusDto(AuthStatus.SetupRequired, true, AuthStatus.UserCount);
                _meAt = DateTime.UtcNow;
            }
        }
        catch { }
        OnChange?.Invoke();
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        try { await _api.LogoutAsync(ct); } catch { }
        Me = null;
        Preferences = null;
        if (AuthStatus is not null)
            AuthStatus = new AuthStatusDto(AuthStatus.SetupRequired, false, AuthStatus.UserCount);
        OnChange?.Invoke();
    }

    /// <summary>Replace Preferences with the result of a PATCH — bubbles to all
    /// subscribers so accent/backdrop/audio updates propagate without an
    /// extra GET round-trip.</summary>
    public void SetPreferences(UserPreferencesDto prefs)
    {
        Preferences = prefs;
        OnChange?.Invoke();
    }

    /// <summary>Mark a speculative request's exception as observed — its
    /// result may legitimately go unused (e.g. /me on an anonymous boot).</summary>
    private static void ObserveFaults(Task task) =>
        task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
