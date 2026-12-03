using System.Collections.Concurrent;
using System.Net;
using Animarr.Web.Data;
using Animarr.Web.Data.Models;
using Microsoft.EntityFrameworkCore;
using MonoTorrent;
using MonoTorrent.Client;
using SubfolderPath = Animarr.Shared.SubfolderPath;

namespace Animarr.Web.Services;

public class TorrentEngineService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TorrentEngineService> _logger;

    private ClientEngine _engine = null!;
    private readonly ConcurrentDictionary<string, TorrentManager> _managers = new();
    private readonly ConcurrentDictionary<string, TorrentLiveStats> _liveStats = new();
    /// <summary>Display name cache for torrents (magnet names before metadata arrives).</summary>
    private readonly ConcurrentDictionary<string, string> _names = new();
    /// <summary>FolderWatcherId per torrent (populated on add, available in stats).</summary>
    private readonly ConcurrentDictionary<string, Guid?> _folderWatchers = new();
    /// <summary>Per torrent: relative paths already marked IsDownloaded in DB, to avoid
    /// redundant writes. Keyed by hash then path (both case-insensitive, as the old
    /// combined "hash:relPath" key was) so the per-tick check needs no string building.</summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _markedDownloaded = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>mgr.Progress at the last completed-file scan per torrent. A file can
    /// only complete when a piece lands (Progress moves) or its priority changes
    /// (the setters drop the entry) — so seeding/stopped torrents skip the scan.</summary>
    private readonly ConcurrentDictionary<string, double> _filesScannedAtProgress = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per-torrent lock that serializes MetadataReceived and StateChanged handlers (avoids concurrent SaveChanges on the same record).</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _torrentLocks = new();

    /// <summary>Cached snapshot of TorrentConfig; reloaded on UpdateGlobalSettingsAsync (M-12).</summary>
    private TorrentConfig _cachedConfig = new();

    /// <summary>Pending IsDownloaded flags batched between timer ticks (H-4).</summary>
    private readonly ConcurrentDictionary<string, byte> _pendingDownloadedWrites = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hash of last-broadcast stats to suppress duplicate StateChanged invocations (H-8).</summary>
    private long _lastStatsHash;
    private DateTime _lastStatsPersistAt = DateTime.MinValue;

    /// <summary>Lifetime uploaded bytes per torrent: the persisted total at load
    /// plus everything sent since. MonoTorrent's Monitor.DataBytesSent is a
    /// per-session counter — persisting it as-is threw the lifetime total away on
    /// every restart. Fed by <see cref="AccumulateUploads"/> on the timer loop.</summary>
    private readonly ConcurrentDictionary<string, long> _uploadedTotal = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastBytesSent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What <see cref="PersistStatsAsync"/> last wrote per torrent, so an
    /// unchanged torrent costs no DB work. Dropped (→ re-persisted, ratio re-checked)
    /// whenever something else writes the record's State or its seed-ratio inputs.</summary>
    private readonly ConcurrentDictionary<string, (long Downloaded, long Uploaded, long TotalSize, TorrentState State)> _persisted
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Fires every 500 ms (only if values changed) and on any torrent state change.</summary>
    public event Action? StateChanged;

    /// <summary>Serializes ClientEngine.UpdateSettingsAsync calls — the DHT toggle
    /// and the Settings page build their new settings from _engine.Settings, so
    /// two in flight would drop one's change.</summary>
    private readonly SemaphoreSlim _engineSettingsGate = new(1, 1);
    /// <summary>1 while a DHT on/off switch is running.</summary>
    private int _dhtSwitching;
    /// <summary>When DHT became unneeded (no active torrent); MinValue while needed.</summary>
    private DateTime _dhtIdleSince = DateTime.MinValue;
    /// <summary>DHT stays up this long after the last torrent goes idle, so a pause →
    /// resume or a magnet's stop/start around its folder remap doesn't tear the
    /// routing table down and re-bootstrap it.</summary>
    private static readonly TimeSpan DhtIdleGrace = TimeSpan.FromMinutes(2);
    /// <summary>After a failed DHT switch (e.g. the UDP bind or a UPnP mapping
    /// throws), wait this long before trying again instead of retrying — and
    /// logging — on every 500 ms tick.</summary>
    private static readonly TimeSpan DhtRetryBackoff = TimeSpan.FromMinutes(1);
    private long _dhtRetryAfterTicks;   // Environment.TickCount64; 0 = no backoff

    public TorrentEngineService(
        IServiceScopeFactory scopeFactory,
        ILogger<TorrentEngineService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    // -------------------------------------------------------------------------
    // BackgroundService lifecycle
    // -------------------------------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var cfg = await LoadConfigAsync();
            _cachedConfig = cfg;
            await StartEngineAsync(cfg);
            await RestoreActiveTorrentsAsync(cfg);

            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { Tick(); }
                catch (Exception ex)
                {
                    // One bad tick (a StateChanged subscriber throwing, a manager
                    // mid-teardown) used to fall through to the outer catch, which
                    // logged "crashed" and ShutdownAsync'd the engine: every torrent
                    // stopped for the rest of the process while the app ran on.
                    _logger.LogWarning(ex, "Torrent engine tick failed — continuing.");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TorrentEngineService crashed");
        }
        finally
        {
            await ShutdownAsync();
        }

        void Tick()
        {
            AccumulateUploads();
            UpdateLiveStats();
            FlushPendingDownloadedWrites();
            UpdateDhtState();

            // C-2: periodic persistence so SIGKILL/OOM doesn't lose Downloaded/Uploaded counters.
            if ((DateTime.UtcNow - _lastStatsPersistAt).TotalSeconds >= 30)
            {
                _lastStatsPersistAt = DateTime.UtcNow;
                _ = Task.Run(async () =>
                {
                    try { await PersistStatsAsync(); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Periodic PersistStats failed"); }
                }, stoppingToken);
            }

            // H-8: only invoke StateChanged if values actually changed
            var newHash = ComputeStatsHash();
            if (newHash != _lastStatsHash)
            {
                _lastStatsHash = newHash;
                StateChanged?.Invoke();
            }
        }
    }

    /// <summary>Computes a fast hash over fields that affect the UI, so we skip
    /// StateChanged when nothing visible has changed (H-8).</summary>
    private long ComputeStatsHash()
    {
        unchecked
        {
            long h = 17;
            foreach (var (_, s) in _liveStats)   // lock-free, no snapshot copy (.Values locks + copies)
            {
                h = h * 31 + s.InfoHash.GetHashCode();
                h = h * 31 + (long)s.State;
                h = h * 31 + (long)(s.Progress * 1000);      // 0.1% resolution (Progress is a 0–1 fraction)
                h = h * 31 + s.DownloadRate;
                h = h * 31 + s.UploadRate;
                h = h * 31 + s.Downloaded;
                h = h * 31 + s.Seeds;
                h = h * 31 + s.Peers;
            }
            return h;
        }
    }

    /// <summary>Batches IsDownloaded writes — H-4. Called once per timer tick.</summary>
    private void FlushPendingDownloadedWrites()
    {
        if (_pendingDownloadedWrites.IsEmpty) return;
        var keys = _pendingDownloadedWrites.Keys.ToList();
        foreach (var k in keys) _pendingDownloadedWrites.TryRemove(k, out _);

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
                await using var ctx = await db.CreateDbContextAsync();

                // Group by torrent hash so we hit each record once.
                var byHash = keys
                    .Select(k => { var i = k.IndexOf(':'); return (Hash: k[..i], Path: k[(i + 1)..]); })
                    .GroupBy(p => p.Hash);

                foreach (var grp in byHash)
                {
                    var record = await ctx.TorrentRecords
                        .Include(r => r.FileSelections)
                        .FirstOrDefaultAsync(r => r.InfoHash == grp.Key);
                    if (record is null) continue;

                    foreach (var (_, path) in grp)
                    {
                        var sel = record.FileSelections.FirstOrDefault(s => s.FilePath == path);
                        if (sel is null)
                        {
                            ctx.TorrentFileSelections.Add(new TorrentFileSelection
                            {
                                Id = Guid.NewGuid(), TorrentId = record.Id,
                                FilePath = path, Priority = 1, IsDownloaded = true,
                            });
                        }
                        else if (!sel.IsDownloaded)
                        {
                            sel.IsDownloaded = true;
                        }
                    }
                }
                await ctx.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "FlushPendingDownloadedWrites failed");
            }
        });
    }

    private async Task<TorrentConfig> LoadConfigAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();

        var cfg = await ctx.TorrentConfig.FirstOrDefaultAsync(c => c.Id == 1);
        if (cfg is null)
        {
            cfg = new TorrentConfig();
            ctx.TorrentConfig.Add(cfg);
            await ctx.SaveChangesAsync();
        }
        return cfg;
    }

    private Task StartEngineAsync(TorrentConfig cfg)
    {
        Directory.CreateDirectory(cfg.CacheDirectory);

        var builder = new EngineSettingsBuilder
        {
            CacheDirectory          = cfg.CacheDirectory,
            MaximumDownloadRate     = cfg.GlobalDownloadLimit,
            MaximumUploadRate       = cfg.GlobalUploadLimit,
            MaximumConnections      = cfg.MaxConnections,
            AllowPortForwarding     = cfg.EnableUPnP,
            AllowLocalPeerDiscovery = cfg.EnableLSD,
            // Always start without DHT: MonoTorrent 3.0.2's DHT engine arms a 5 ms
            // MessageLoop timer the moment it exists, torrents or not — that was
            // nearly all of the app's idle CPU (A9-1: 2.07 s vs 0.10 s CPU per 30 s
            // in the container). UpdateDhtState switches it on (if the user has
            // DHT enabled) as soon as a torrent is active, and off again after
            // the last one has been idle for DhtIdleGrace.
            DhtEndPoint             = null,
        };
        builder.ListenEndPoints["ipv4"] = new IPEndPoint(IPAddress.Any, cfg.ListenPort);

        _engine = new ClientEngine(builder.ToSettings());
        return Task.CompletedTask;
    }

    private async Task RestoreActiveTorrentsAsync(TorrentConfig cfg)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();

        var records = await ctx.TorrentRecords
            // Load everything — Stopped, Paused and Error ones are left idle
            // below. They must still be registered: the Downloads list comes from
            // the DB, and Resume/Recheck/Remove(+files) all act on the engine's
            // manager, so an unloaded record made those buttons silent no-ops
            // (and "delete files" left the data on disk).
            .Include(r => r.FileSelections)
            .Include(r => r.FolderWatcher)
            .ToListAsync();

        foreach (var record in records)
        {
            try
            {
                var torrentSettings = BuildTorrentSettings(record.DownloadLimit, record.UploadLimit, record.SuppressRootFolder);
                TorrentManager mgr;

                if (record.MagnetLink is not null)
                {
                    mgr = await _engine.AddAsync(MagnetLink.Parse(record.MagnetLink), record.SavePath, torrentSettings);
                }
                else if (record.TorrentFilePath is not null && File.Exists(record.TorrentFilePath))
                {
                    var torrent = await Torrent.LoadAsync(record.TorrentFilePath);
                    mgr = await _engine.AddAsync(torrent, record.SavePath, torrentSettings);
                }
                else
                {
                    _logger.LogWarning("Cannot restore torrent {Name}: no magnet or file", record.Name);
                    continue;
                }

                _names[record.InfoHash] = record.Name;
                _uploadedTotal[record.InfoHash] = record.Uploaded;
                _folderWatchers[record.InfoHash] = record.FolderWatcherId;

                await ApplyFileSelectionsAsync(mgr, record.FileSelections);

                // Pre-populate so UpdateLiveStats doesn't re-mark already-downloaded files
                var marked = MarkedFor(record.InfoHash);
                foreach (var sel in record.FileSelections.Where(s => s.IsDownloaded))
                    marked.TryAdd(sel.FilePath, 0);

                SubscribeEvents(mgr, record.InfoHash);
                _managers[record.InfoHash] = mgr;

                // Re-apply root-folder remap / flatten on restore. These are
                // runtime-only in MonoTorrent (NOT persisted), so without this
                // every container restart reverts the torrent to its own folder
                // name — the custom destination ("Initial D/First Stage") is lost.
                if (!string.IsNullOrWhiteSpace(record.CustomRootFolderName))
                    await ApplyRootFolderRemapAsync(mgr, record.InfoHash, record.CustomRootFolderName);
                if (record.SkipSubfolderStructure)
                    await ApplyFlattenAsync(mgr, record.InfoHash, record.CustomRootFolderName);

                // Don't auto-start Stopped/Paused (user choice) or Error torrents
                // — an errored one is loaded but left idle so it doesn't re-error
                // in a boot loop; the user retries it via Recheck.
                if (record.State is not (TorrentRecordState.Stopped
                                      or TorrentRecordState.Paused
                                      or TorrentRecordState.Error)
                    && record.TvRemuxedAt is null)
                    await mgr.StartAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to restore torrent {Name}", record.Name);
            }
        }
    }

    private async Task ShutdownAsync()
    {
        try
        {
            await PersistStatsAsync();
            await _engine.StopAllAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during shutdown");
        }
    }

    // -------------------------------------------------------------------------
    // Event subscriptions
    // -------------------------------------------------------------------------

    private void SubscribeEvents(TorrentManager mgr, string infoHash)
    {
        // Ensure the lock exists up front, but DON'T capture it — resolve it
        // inside the callback instead. A state-change event can fire after
        // RemoveAsync has removed+disposed this torrent's semaphore (C-1); a
        // captured reference would then WaitAsync on a disposed object and
        // throw ObjectDisposedException on a background thread. Re-fetching by
        // infoHash means a removed torrent simply drops the late event.
        _torrentLocks.GetOrAdd(infoHash, _ => new SemaphoreSlim(1, 1));
        mgr.TorrentStateChanged += (_, e) =>
        {
            var oldState = e.OldState;
            Task.Run(async () =>
            {
                if (!_torrentLocks.TryGetValue(infoHash, out var sem)) return;
                try { await sem.WaitAsync(); }
                catch (ObjectDisposedException) { return; } // removed mid-flight
                try
                {
                    // When a magnet torrent transitions from Metadata state, metadata has just arrived.
                    // Run sequentially under the same lock to prevent concurrent SaveChanges on the same record.
                    if (oldState == TorrentState.Metadata)
                        await OnMetadataReceivedAsync(mgr, infoHash);

                    await OnStateChangedAsync(mgr, infoHash);
                }
                finally
                {
                    try { sem.Release(); } catch (ObjectDisposedException) { /* removed mid-flight */ }
                }
            });
        };
    }

    /// <summary>
    /// A finished torrent with files "Optimize for TV" rewrites in place
    /// (<see cref="TvRemuxService"/>, when enabled): stop it for good and queue
    /// those files. The remuxed data no longer matches the torrent's pieces —
    /// pieces span file boundaries, so even one rewritten file breaks its
    /// neighbours' too — and a seeding torrent would hand peers bad data or,
    /// after a recheck, re-download "missing" pieces over the new files.
    /// <see cref="TorrentRecord.TvRemuxedAt"/> keeps it from ever starting again.
    /// True when it took the torrent.
    /// </summary>
    private async Task<bool> HandOverForTvRemuxAsync(TorrentManager mgr, TorrentRecord record,
        IReadOnlyList<string> filePaths, AppDbContext ctx, IServiceProvider services)
    {
        var remux = services.GetRequiredService<TvRemuxService>();
        if (!await remux.IsEnabledAsync(CancellationToken.None)) return false;
        var needing = await remux.NeedingRemuxAsync(filePaths, CancellationToken.None);
        if (needing.Count == 0) return false;

        record.TvRemuxedAt = DateTime.UtcNow;
        record.State       = TorrentRecordState.Stopped;
        await ctx.SaveChangesAsync();
        _persisted.TryRemove(record.InfoHash, out _);
        await mgr.StopAsync();
        await remux.QueueFilesAsync(needing, CancellationToken.None);
        _logger.LogInformation("[TV remux] torrent {Name} finished — seeding ended, {Count} file(s) to be remuxed in place",
            record.Name, needing.Count);
        return true;
    }

    /// <summary>Whether this torrent's files were handed over to be rewritten
    /// for TV — then it must not start (see <see cref="HandOverForTvRemuxAsync"/>).</summary>
    private async Task<bool> IsTvRemuxedAsync(string infoHash)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        return await ctx.TorrentRecords.AnyAsync(r => r.InfoHash == infoHash && r.TvRemuxedAt != null);
    }

    /// <summary>Which torrents hold these files (absolute paths), for an
    /// "Optimize for TV" rewrite: <paramref name="Seeding"/> — file → the
    /// finished torrent whose seeding the rewrite must end (not handed over
    /// yet); <paramref name="Downloading"/> — files a torrent hasn't finished,
    /// which can't be rewritten yet.</summary>
    public sealed record TvRemuxHolders(
        IReadOnlyDictionary<string, (string InfoHash, string Name)> Seeding,
        IReadOnlySet<string> Downloading);

    public async Task<TvRemuxHolders> TvRemuxHoldersAsync(IEnumerable<string> paths)
    {
        var wanted      = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var seeding     = new Dictionary<string, (string InfoHash, string Name)>(StringComparer.OrdinalIgnoreCase);
        var downloading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var held = new List<(string Hash, TorrentManager Mgr, ITorrentManagerFile File, string Path)>();
        foreach (var (hash, mgr) in _managers)
        {
            if (mgr.Torrent is null) continue;     // a magnet without its metadata knows no files
            foreach (var f in mgr.Files)
            {
                if (f.Priority == Priority.DoNotDownload) continue;
                var path = wanted.Contains(f.FullPath) ? f.FullPath
                         : wanted.Contains(f.DownloadIncompleteFullPath) ? f.DownloadIncompleteFullPath
                         : null;
                if (path is not null) held.Add((hash, mgr, f, path));
            }
        }
        if (held.Count == 0) return new TvRemuxHolders(seeding, downloading);

        var hashes = held.Select(h => h.Hash).Distinct().ToList();
        Dictionary<string, (DateTime? CompletedAt, DateTime? TvRemuxedAt)> records;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();
            records = (await ctx.TorrentRecords
                    .Where(r => hashes.Contains(r.InfoHash))
                    .Select(r => new { r.InfoHash, r.CompletedAt, r.TvRemuxedAt })
                    .ToListAsync())
                .ToDictionary(r => r.InfoHash, r => (r.CompletedAt, r.TvRemuxedAt), StringComparer.OrdinalIgnoreCase);
        }

        foreach (var (hash, mgr, f, path) in held)
        {
            records.TryGetValue(hash, out var rec);
            if (rec.TvRemuxedAt is not null) continue;     // handed over: never touches its files again
            // A torrent not started this run (stopped by the user, restored
            // idle) may not have read its pieces back: its record says whether
            // it finished. A running one knows each file's pieces.
            bool done = mgr.State == TorrentState.Stopped
                ? rec.CompletedAt is not null
                : f.BitField.Length > 0 && f.BitField.TrueCount == f.BitField.Length;
            if (done) seeding[path] = (hash, _names.GetValueOrDefault(hash) ?? mgr.Torrent!.Name);
            else downloading.Add(path);
        }
        return new TvRemuxHolders(seeding, downloading);
    }

    /// <summary>An "Optimize for TV" run an admin started is about to rewrite
    /// these torrents' files: end their seeding for good first, as a finished
    /// download's hand-over does (<see cref="HandOverForTvRemuxAsync"/>).</summary>
    public async Task EndSeedingForTvRemuxAsync(IReadOnlyCollection<string> infoHashes)
    {
        if (infoHashes.Count == 0) return;
        var hashes = infoHashes.ToList();
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();
            var records = await ctx.TorrentRecords
                .Where(r => hashes.Contains(r.InfoHash) && r.TvRemuxedAt == null)
                .ToListAsync();
            foreach (var r in records)
            {
                r.TvRemuxedAt = DateTime.UtcNow;
                r.State       = TorrentRecordState.Stopped;
            }
            await ctx.SaveChangesAsync();
        }
        foreach (var hash in hashes)
        {
            _persisted.TryRemove(hash, out _);
            if (!_managers.TryGetValue(hash, out var mgr)) continue;
            if (mgr.State is not (TorrentState.Stopped or TorrentState.Stopping))
            {
                try { await mgr.StopAsync(); }
                catch (Exception ex) { _logger.LogWarning(ex, "[TV remux] couldn't stop {Hash}", hash); }
            }
            _logger.LogInformation("[TV remux] torrent {Name} — seeding ended, its files are being remuxed in place",
                _names.GetValueOrDefault(hash) ?? hash);
        }
        UpdateLiveStats();
        StateChanged?.Invoke();
    }

    private async Task OnStateChangedAsync(TorrentManager mgr, string infoHash)
    {
        // M-12: use cached config (refreshed by UpdateGlobalSettingsAsync) instead of a DB query per state change.
        var cfg = _cachedConfig;
        UpdateLiveStats();
        StateChanged?.Invoke();

        try
        {
        if (mgr.State == TorrentState.Seeding)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();

            var record = await ctx.TorrentRecords
                .Include(r => r.FolderWatcher)
                .FirstOrDefaultAsync(r => r.InfoHash == infoHash);

            if (record is null) return;

            if (record.CompletedAt is null)
            {
                record.CompletedAt = DateTime.UtcNow;
                record.State = TorrentRecordState.Seeding;
                await ctx.SaveChangesAsync();
                _persisted.TryRemove(infoHash, out _);

                // A finished download is the precise "files are fully on disk" signal
                // (unlike a FileSystemWatcher, which fires mid-download). New episodes
                // may have landed in an already-scanned title, which the segment batch
                // pass skips for 30 days (LastSegmentScanAt). Clear that gate so the
                // background pass revisits the title and fingerprints the new files —
                // covered-skip keeps it cheap (only new/uncovered episodes run).
                // Which titles received files: the linked folder, PLUS every title
                // folder holding one of the torrent's files. A torrent added into a
                // SECTION (the default, and the subfolder-picker flow) keeps the
                // section's id — which never owns a MediaItem, and TryLinkTorrentAsync
                // compares SavePath (= the section) so it never relinks — so new
                // episodes landing in an already-scanned title cleared nothing.
                var ownerIds = new HashSet<Guid>();
                if (record.FolderWatcherId is Guid fwId) ownerIds.Add(fwId);
                var filePaths = mgr.Files
                    .Where(f => f.Priority != Priority.DoNotDownload)
                    .Select(f => f.FullPath)
                    .ToList();
                if (filePaths.Count > 0)
                {
                    var titleFolders = await ctx.FolderWatchers
                        .Where(f => !f.IsSection)
                        .Select(f => new { f.Id, f.Path, f.SingleFilePath })
                        .ToListAsync();
                    foreach (var f in titleFolders)
                    {
                        var root = f.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                   + Path.DirectorySeparatorChar;
                        if (filePaths.Any(p => f.SingleFilePath is { Length: > 0 } single
                                ? string.Equals(p, single, StringComparison.OrdinalIgnoreCase)
                                : p.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                            ownerIds.Add(f.Id);
                    }
                }
                if (ownerIds.Count > 0)
                {
                    var cleared = await ctx.MediaItems
                        .Where(m => ownerIds.Contains(m.FolderId))
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(m => m.LastSegmentScanAt,   (DateTime?)null)
                            .SetProperty(m => m.LastTrickplayScanAt, (DateTime?)null)
                            // A film downloaded into a series folder: the specials
                            // sweep gives it its slot and place between episodes.
                            .SetProperty(m => m.LastSpecialsCheckAt, (DateTime?)null));
                    if (cleared > 0)
                        _logger.LogInformation("[Segments] torrent {Hash} done → cleared segment/trickplay scan gates for its title", infoHash);
                }

                // "Optimize for TV" rewrites files a TV handles badly in place,
                // right after the download: that torrent's seeding ends here.
                if (filePaths.Count > 0 && await HandOverForTvRemuxAsync(mgr, record, filePaths, ctx, scope.ServiceProvider))
                    return;
            }

            // A torrent handed over for TV remux never seeds again (restart path).
            if (record.TvRemuxedAt is not null)
            {
                await mgr.StopAsync();
                return;
            }

            // Stop seeding check
            bool ratioReached = SeedRatioReached(infoHash, mgr, record.StopSeedingRatio);

            if (record.StopAfterDownload || ratioReached || cfg.StopSeedingAfterDone)
                await mgr.StopAsync();
        }
        else if (mgr.State == TorrentState.Error)
        {
            // Capture WHY it errored — MonoTorrent exposes the reason + the
            // underlying exception on mgr.Error. Without this the UI could only
            // say "Error" with no explanation.
            var reason = mgr.Error is { } err
                ? $"{err.Reason}{(err.Exception is { } iex ? $": {iex.Message}" : "")}"
                : "Unknown error";
            _logger.LogWarning("Torrent {Hash} entered Error state: {Reason}", infoHash, reason);
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();
            var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
            if (record is not null)
            {
                record.State = TorrentRecordState.Error;
                record.ErrorMessage = reason;
                await ctx.SaveChangesAsync();
                _persisted.TryRemove(infoHash, out _);
            }
        }
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Concurrency conflict in OnStateChangedAsync for {InfoHash}; ignoring.", infoHash);
        }
    }

    private async Task OnMetadataReceivedAsync(TorrentManager mgr, string infoHash)
    {
        if (mgr.Torrent is null) return;

        _names[infoHash] = mgr.Torrent.Name;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();
            var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
            if (record is null) return;

            record.Name      = mgr.Torrent.Name;
            record.TotalSize = mgr.Torrent.Size;
            record.State     = TorrentRecordState.Downloading;
            await ctx.SaveChangesAsync();
            _persisted.TryRemove(infoHash, out _);

            var remap   = !string.IsNullOrWhiteSpace(record.CustomRootFolderName);
            var flatten = record.SkipSubfolderStructure;
            if (remap || flatten)
            {
                // MonoTorrent moves files only while the torrent is STOPPED
                // ("Cannot move files when the torrent is active"), and by now the
                // magnet has left Metadata and is starting. Every move used to throw
                // (logged per file), the download landed in the torrent's own folder,
                // and the next restart's re-apply then moved the finished files out
                // from under the title the library had registered meanwhile.
                var wasActive = mgr.State != TorrentState.Stopped;
                try
                {
                    if (wasActive) await mgr.StopAsync();

                    // Apply root folder remap for magnets (suppress handled via CreateContainingDirectory)
                    if (remap)
                        await ApplyRootFolderRemapAsync(mgr, infoHash, record.CustomRootFolderName!);

                    // Flatten subfolders for magnets: remap all file paths to the destination root before download starts
                    if (flatten)
                        await ApplyFlattenAsync(mgr, infoHash, record.CustomRootFolderName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Applying destination layout to magnet {Hash} failed", infoHash);
                }
                finally
                {
                    if (wasActive && mgr.State == TorrentState.Stopped)
                    {
                        try { await mgr.StartAsync(); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Restarting magnet {Hash} failed", infoHash); }
                    }
                }
            }
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Concurrency conflict in OnMetadataReceivedAsync for {InfoHash}; ignoring.", infoHash);
        }

        UpdateLiveStats();
        StateChanged?.Invoke();
    }

    // -------------------------------------------------------------------------
    // Live stats
    // -------------------------------------------------------------------------

    private static ConcurrentDictionary<string, byte> NewPathSet(string _) => new(StringComparer.OrdinalIgnoreCase);

    private ConcurrentDictionary<string, byte> MarkedFor(string hash) => _markedDownloaded.GetOrAdd(hash, NewPathSet);

    private void UpdateLiveStats()
    {
        foreach (var (hash, mgr) in _managers)
        {
            var progressPct = mgr.Progress;

            // Detect newly-completed files and persist IsDownloaded flag. This ran
            // over every completed file of every torrent (seeding/stopped included)
            // building a "hash:path" key each time — 2x per second, forever. Now
            // only while pieces can land, and the check allocates nothing.
            if (mgr.Torrent is not null
                && (mgr.State is TorrentState.Downloading or TorrentState.Hashing
                    || !_filesScannedAtProgress.TryGetValue(hash, out var scannedAt)
                    || scannedAt != progressPct))
            {
                var marked = MarkedFor(hash);
                foreach (var file in mgr.Files)
                {
                    if (file.Priority == Priority.DoNotDownload) continue;
                    if (file.BitField.Length == 0 || file.BitField.TrueCount < file.BitField.Length) continue;

                    if (marked.TryAdd(file.Path, 0))
                        _pendingDownloadedWrites.TryAdd($"{hash}:{file.Path}", 0);
                }
                _filesScannedAtProgress[hash] = progressPct;
            }

            // Bytes verified on disk = progress × size. NOT mgr.Monitor
            // .DataBytesReceived — that counts only THIS session's received
            // bytes, so it resets to 0 on every restart and makes an already
            // (partly) downloaded torrent read "0 B" / 0% until it fetches more.
            // progress×size survives restarts because mgr.Progress is rebuilt
            // from the on-disk bitfield by the startup hash-check.
            //
            // Progress and size are the user's share of the torrent: the files
            // not marked DoNotDownload. With part of a pack picked, the whole-
            // torrent figure stalled at e.g. 38 % once everything asked for was
            // in, and read as unfinished; PartialProgress reaches 100 %.
            var totalSize = mgr.Torrent?.Size ?? 0;
            long wantedSize = 0;
            if (mgr.Torrent is not null)
            {
                var files = mgr.Files;
                for (var i = 0; i < files.Count; i++)
                    if (files[i].Priority != Priority.DoNotDownload) wantedSize += files[i].Length;
            }
            var partOnly  = wantedSize > 0 && wantedSize < totalSize;
            var shownPct  = partOnly ? mgr.PartialProgress : progressPct;
            var shownSize = partOnly ? wantedSize : totalSize;
            var onDiskBytes = (long)Math.Round(shownSize * (shownPct / 100.0));

            _liveStats[hash] = new TorrentLiveStats(
                InfoHash:         hash,
                Name:             mgr.Torrent?.Name
                                  ?? (_names.TryGetValue(hash, out var cachedName) ? cachedName : hash[..Math.Min(8, hash.Length)]),
                SavePath:         mgr.SavePath,
                State:            mgr.State,
                Progress:         shownPct / 100.0,      // MonoTorrent reports 0–100; the UI wants a 0–1 fraction
                DownloadRate:     mgr.Monitor.DownloadRate,
                UploadRate:       mgr.Monitor.UploadRate,
                Downloaded:       onDiskBytes,
                Uploaded:         _uploadedTotal.GetValueOrDefault(hash),
                TotalSize:        shownSize,
                Seeds:            mgr.Peers.Seeds,
                Peers:            mgr.Peers.Leechs,
                DownloadLimit:    mgr.Settings.MaximumDownloadRate,
                UploadLimit:      mgr.Settings.MaximumUploadRate,
                MetadataReceived: mgr.Torrent is not null,
                FolderWatcherId:  _folderWatchers.GetValueOrDefault(hash)
            );
        }

        // Enumerating a ConcurrentDictionary is lock-free and tolerates removal;
        // .Keys would take every lock and copy (twice, plus Except + ToList).
        foreach (var (hash, _) in _liveStats)
            if (!_managers.ContainsKey(hash))
                _liveStats.TryRemove(hash, out _);
    }

    /// <summary>Run MonoTorrent's DHT only while it's useful: the user has it on
    /// AND some torrent is fetching metadata, hashing, downloading or seeding.
    /// Called from the timer loop; the actual switch (ClientEngine
    /// .UpdateSettingsAsync with a DhtEndPoint / null — it stops and disposes
    /// the old DHT engine, which ends its timer) runs off-thread, one at a time.</summary>
    private void UpdateDhtState()
    {
        var enabled = _cachedConfig.EnableDHT;
        var wanted  = enabled && AnyTorrentActive();
        var running = _engine.Settings.DhtEndPoint is not null;

        if (wanted)
            _dhtIdleSince = DateTime.MinValue;
        else if (running && enabled)
        {
            // Only idle torrents left: keep DHT through short gaps.
            if (_dhtIdleSince == DateTime.MinValue) _dhtIdleSince = DateTime.UtcNow;
            if (DateTime.UtcNow - _dhtIdleSince < DhtIdleGrace) return;
        }
        if (wanted == running) return;
        if (Environment.TickCount64 < Volatile.Read(ref _dhtRetryAfterTicks)) return;
        if (Interlocked.CompareExchange(ref _dhtSwitching, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await SetDhtAsync(wanted);
                Volatile.Write(ref _dhtRetryAfterTicks, 0);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _dhtRetryAfterTicks,
                    Environment.TickCount64 + (long)DhtRetryBackoff.TotalMilliseconds);
                _logger.LogWarning(ex, "Switching DHT {State} failed; retrying in {Backoff}",
                    wanted ? "on" : "off", DhtRetryBackoff);
            }
            finally { Volatile.Write(ref _dhtSwitching, 0); }
        });
    }

    private bool AnyTorrentActive()
    {
        foreach (var (_, mgr) in _managers)
            if (mgr.State is not (TorrentState.Stopped or TorrentState.Stopping or TorrentState.Paused
                                  or TorrentState.HashingPaused or TorrentState.Error))
                return true;
        return false;
    }

    private async Task SetDhtAsync(bool on)
    {
        await _engineSettingsGate.WaitAsync();
        try
        {
            if ((_engine.Settings.DhtEndPoint is not null) == on) return;
            await _engine.UpdateSettingsAsync(new EngineSettingsBuilder(_engine.Settings)
            {
                DhtEndPoint = on ? new IPEndPoint(IPAddress.Any, 0) : null,
            }.ToSettings());
            _logger.LogInformation(on
                ? "DHT started — a torrent is active."
                : "DHT stopped — no active torrents.");
        }
        finally { _engineSettingsGate.Release(); }
    }

    /// <summary>Fold each manager's session send counter into
    /// <see cref="_uploadedTotal"/>. Timer-loop only, so deltas aren't double
    /// counted. A counter that went backwards was reset (manager restarted) and
    /// counts from zero.</summary>
    private void AccumulateUploads()
    {
        foreach (var (hash, mgr) in _managers)
        {
            var sent  = mgr.Monitor.DataBytesSent;
            var last  = _lastBytesSent.GetValueOrDefault(hash);
            var delta = sent >= last ? sent - last : sent;
            _lastBytesSent[hash] = sent;
            if (delta > 0) _uploadedTotal.AddOrUpdate(hash, delta, (_, v) => v + delta);
        }
    }

    /// <summary>True once a seeding torrent has uploaded its ratio limit
    /// (per-torrent override, else the global setting; 0 = no limit).</summary>
    private bool SeedRatioReached(string infoHash, TorrentManager mgr, double? torrentRatio)
    {
        var ratio = torrentRatio ?? _cachedConfig.StopSeedingRatio;
        var size  = mgr.Torrent?.Size ?? 0;
        return ratio > 0 && size > 0 && _uploadedTotal.GetValueOrDefault(infoHash) >= (long)(size * ratio);
    }

    private async Task PersistStatsAsync()
    {
        // Only torrents whose counters/state moved since the last write. It used
        // to run one query per torrent every 30 s even when nothing changed — a
        // seeding-only library re-read every record twice a minute.
        var dirty = new Dictionary<string, TorrentLiveStats>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, stats) in _liveStats)
        {
            if (_persisted.TryGetValue(hash, out var last)
                && last == (stats.Downloaded, stats.Uploaded, stats.TotalSize, stats.State))
                continue;
            dirty[hash] = stats;
        }
        if (dirty.Count == 0) return;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();

        // One IN query instead of N (uses IX_TorrentRecords_InfoHash).
        var hashes  = dirty.Keys.ToList();
        var records = await ctx.TorrentRecords
            .Where(r => hashes.Contains(r.InfoHash))
            .ToListAsync();

        var ratioReached = new List<TorrentManager>();
        foreach (var record in records)
        {
            if (!dirty.TryGetValue(record.InfoHash, out var stats)) continue;
            var hash = record.InfoHash;
            // The ratio is reached while SEEDING, long after the one check at
            // completion in OnStateChangedAsync — so evaluate it here too.
            if (_managers.TryGetValue(hash, out var seeding) && seeding.State == TorrentState.Seeding
                && SeedRatioReached(hash, seeding, record.StopSeedingRatio))
                ratioReached.Add(seeding);
            record.Downloaded = stats.Downloaded;
            record.Uploaded   = stats.Uploaded;
            // The selected files' size (see UpdateLiveStats), so the list's
            // fallback progress and the dashboard's byte totals match.
            if (stats.TotalSize > 0) record.TotalSize = stats.TotalSize;
            // A Paused/Error torrent restored idle (or added paused) sits in
            // MonoTorrent's Stopped state without the user ever stopping it.
            // Writing that back flipped the record to Stopped within 30 s, the
            // next boot skipped it, and Resume/Recheck/Remove then no-op'd on a
            // torrent the engine no longer knew.
            var live = MapState(stats.State);
            if (!(live == TorrentRecordState.Stopped
                  && record.State is TorrentRecordState.Paused or TorrentRecordState.Error))
                record.State = live;
        }
        await ctx.SaveChangesAsync();

        // Remember what's on disk now — only after the save went through.
        foreach (var record in records)
            if (dirty.TryGetValue(record.InfoHash, out var saved))
                _persisted[saved.InfoHash] = (saved.Downloaded, saved.Uploaded, saved.TotalSize, saved.State);

        foreach (var mgr in ratioReached)
        {
            _logger.LogInformation("Seed ratio reached for {Name} — stopping.", mgr.Torrent?.Name);
            try { await mgr.StopAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Stopping {Name} at seed ratio failed", mgr.Torrent?.Name); }
        }
    }

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    public IReadOnlyList<TorrentLiveStats> GetAll() => [.. _liveStats.Values];

    /// <summary>
    /// Returns the set of absolute file paths currently being actively downloaded
    /// (i.e. the torrent is in Downloading or Metadata state and priority > 0).
    /// RenameService uses this to skip in-progress files.
    /// </summary>
    public HashSet<string> GetActiveDownloadFilePaths()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, mgr) in _managers)
        {
            // Only exclude files from torrents that are actively downloading
            if (mgr.State != TorrentState.Downloading && mgr.State != TorrentState.Metadata)
                continue;
            foreach (var file in mgr.Files)
            {
                if (file.Priority == Priority.DoNotDownload) continue;
                // file.Path is relative inside the save path
                var abs = System.IO.Path.Combine(mgr.SavePath, file.Path);
                result.Add(abs);
                // Also add partial file variant (MonoTorrent may use .!bt suffix)
                result.Add(abs + ".!bt");
            }
            // If metadata not yet received, block the whole save path directory
            if (mgr.Torrent is null)
                result.Add(mgr.SavePath);
        }
        return result;
    }

    /// <summary>
    /// 2.5: returns true if any non-stopped torrent has its SavePath inside (or equal to)
    /// <paramref name="folderPath"/>. Used to skip auto-folder-rename while torrents are
    /// writing into the folder.
    /// </summary>
    public bool IsSavePathActive(string folderPath)
    {
        var norm = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        foreach (var (_, mgr) in _managers)
        {
            if (mgr.State == TorrentState.Stopped || mgr.State == TorrentState.Error)
                continue;
            var save = mgr.SavePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            if (save.StartsWith(norm, StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(save, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public TorrentLiveStats? Get(string infoHash) => _liveStats.GetValueOrDefault(infoHash);

    public IList<ITorrentManagerFile>? GetFiles(string infoHash)
        => _managers.TryGetValue(infoHash, out var mgr) ? mgr.Files : null;

    /// <summary>
    /// Returns the set of absolute file paths that are not yet fully downloaded,
    /// regardless of torrent state (downloading, paused, stopped, etc.).
    /// RenameService uses this to prevent renaming incomplete files.
    /// </summary>
    public HashSet<string> GetIncompleteFilePaths()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, mgr) in _managers)
        {
            if (mgr.Torrent is null) continue;
            foreach (var file in mgr.Files)
            {
                if (file.Priority == Priority.DoNotDownload) continue;
                if (file.BitField.Length == 0 || file.BitField.TrueCount < file.BitField.Length)
                {
                    var abs = System.IO.Path.Combine(mgr.SavePath, file.Path);
                    result.Add(abs);
                    result.Add(abs + ".!bt");
                }
            }
        }
        return result;
    }

    /// <summary>
    /// After a file is renamed by the renamer, mark it DoNotDownload so MonoTorrent
    /// stops tracking it and won't try to re-download the (now missing) original path.
    /// Matches by the absolute path on disk (ITorrentManagerFile.FullPath).
    /// </summary>
    public async Task SetFileDoNotDownloadByAbsPathAsync(string originalAbsPath)
    {
        foreach (var mgr in _managers.Values)
        {
            var file = mgr.Files.FirstOrDefault(f =>
                string.Equals(f.FullPath, originalAbsPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.DownloadIncompleteFullPath, originalAbsPath, StringComparison.OrdinalIgnoreCase));
            if (file is not null)
            {
                await mgr.SetFilePriorityAsync(file, Priority.DoNotDownload);
                return;
            }
        }
    }

    /// <summary>
    /// Moves a file tracked by MonoTorrent: uses TorrentManager.MoveFileAsync so the torrent
    /// continues seeding under the new path without interruption.
    /// Returns true if the file belonged to a torrent, false if not found (caller should use File.Move).
    /// </summary>
    public async Task<bool> MoveFileAsync(string absOldPath, string absNewPath)
    {
        foreach (var (hash, mgr) in _managers)
        {
            var file = mgr.Files.FirstOrDefault(f =>
                string.Equals(f.FullPath, absOldPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.DownloadIncompleteFullPath, absOldPath, StringComparison.OrdinalIgnoreCase));
            if (file is null) continue;

            var oldRelPath = file.Path;

            // MonoTorrent moves the file on disk and updates internal path tracking
            await mgr.MoveFileAsync(file, absNewPath);

            // Derive new relative path
            var newRelPath = absNewPath.StartsWith(mgr.SavePath, StringComparison.OrdinalIgnoreCase)
                ? absNewPath[(mgr.SavePath.TrimEnd(Path.DirectorySeparatorChar, '/').Length + 1)..]
                : Path.GetFileName(absNewPath);

            // Update TorrentFileSelection.FilePath and keep _markedDownloaded in sync
            if (_markedDownloaded.TryGetValue(hash, out var marked) && marked.TryRemove(oldRelPath, out _))
                marked.TryAdd(newRelPath, 0);
            _filesScannedAtProgress.TryRemove(hash, out _);

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();
            var record = await ctx.TorrentRecords.Include(r => r.FileSelections)
                .FirstOrDefaultAsync(r => r.InfoHash == hash);
            if (record is not null)
            {
                var sel = record.FileSelections.FirstOrDefault(s => s.FilePath == oldRelPath);
                if (sel is not null) sel.FilePath = newRelPath;
                await ctx.SaveChangesAsync();
            }

            return true;
        }
        return false;
    }

    /// <summary>
    /// If any running torrent's SavePath equals <paramref name="dirPath"/>,
    /// links it to <paramref name="folderId"/> in both the live cache and the database.
    /// Called automatically when FolderWatcherService detects a new section subdirectory.
    /// </summary>
    public async Task TryLinkTorrentAsync(string dirPath, Guid folderId)
    {
        foreach (var (hash, mgr) in _managers)
        {
            if (!string.Equals(mgr.SavePath, dirPath, StringComparison.OrdinalIgnoreCase))
                continue;

            _folderWatchers[hash] = folderId;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();
            var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == hash);
            if (record is not null)
            {
                record.FolderWatcherId = folderId;
                await ctx.SaveChangesAsync();
                _logger.LogInformation("Auto-linked torrent {Hash} to folder {FolderId}", hash, folderId);
            }

            UpdateLiveStats();
            StateChanged?.Invoke();
            return; // one torrent per save path
        }
    }

    /// <summary>Returns per-file download progress 0–100. Key = normalized path.</summary>
    public Dictionary<string, double>? GetFileProgress(string infoHash)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return null;
        return mgr.Files.ToDictionary(
            f => f.Path.Replace('\\', '/'),
            f => f.BitField.Length > 0 ? f.BitField.TrueCount * 100.0 / f.BitField.Length : 0.0);
    }

    /// <summary>Parse a .torrent file and return its file list without adding to the engine.</summary>
    public static async Task<List<TorrentFileEntry>> ParseTorrentFilesAsync(byte[] data)
    {
        var torrent = await Torrent.LoadAsync(data);
        return [.. torrent.Files.Select(f => new TorrentFileEntry(f.Path, f.Length))];
    }

    /// <summary>Returns current file priorities for an active torrent. Key = file path, Value = Priority as int.</summary>
    public Dictionary<string, int>? GetFilePriorities(string infoHash)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return null;
        return mgr.Files.ToDictionary(f => f.Path, f => (int)f.Priority);
    }

    /// <summary>Set multiple file priorities atomically and persist to DB.</summary>
    public async Task SetFilePrioritiesBatchAsync(string infoHash, Dictionary<string, int> priorities)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        foreach (var (path, prio) in priorities)
        {
            var file = mgr.Files.FirstOrDefault(f => f.Path.Replace('\\', '/') == path);
            if (file is not null)
                await mgr.SetFilePriorityAsync(file, (Priority)prio);
        }
        // A file switched back on may already be complete — rescan next tick.
        _filesScannedAtProgress.TryRemove(infoHash, out _);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        var record = await ctx.TorrentRecords.Include(r => r.FileSelections)
            .FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is null) return;
        foreach (var (path, prio) in priorities)
        {
            var sel = record.FileSelections.FirstOrDefault(s => s.FilePath == path);
            if (sel is null)
                // Through the DbSet, not record.FileSelections: a new row with
                // its Guid key already set, found via the navigation, is taken
                // for an existing one (Id is ValueGeneratedOnAdd) → an UPDATE of
                // 0 rows → DbUpdateConcurrencyException, and the whole Save 500s.
                ctx.TorrentFileSelections.Add(new TorrentFileSelection { Id = Guid.NewGuid(), TorrentId = record.Id, FilePath = path, Priority = prio });
            else
                sel.Priority = prio;
        }
        await ctx.SaveChangesAsync();
    }

    /// <summary>Persist the StopAfterDownload flag for a torrent.</summary>
    public async Task SetStopAfterDownloadAsync(string infoHash, bool value)
    {
        // Called by the torrent update endpoint, which may also have changed the
        // per-torrent seed ratio — have the next persist re-check it.
        _persisted.TryRemove(infoHash, out _);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is not null) { record.StopAfterDownload = value; await ctx.SaveChangesAsync(); }
    }

    public async Task<string> AddMagnetAsync(
        string magnetUri, string savePath, Guid? folderWatcherId,
        int dlLimit, int ulLimit, bool startPaused, bool stopAfterDownload = false,
        bool flattenSubfolders = false, bool suppressRootFolder = false, string? customRootFolderName = null)
    {
        var magnetLink = MagnetLink.Parse(magnetUri);
        var infoHash = magnetLink.InfoHashes.V1OrV2.ToHex();

        if (_managers.ContainsKey(infoHash))
            throw new InvalidOperationException("Торрент уже добавлен");

        var cfg = await LoadConfigAsync();
        var torrentSettings = BuildTorrentSettings(dlLimit, ulLimit, suppressRootFolder);
        var mgr = await _engine.AddAsync(magnetLink, savePath, torrentSettings);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();

        var name = magnetLink.Name ?? infoHash[..Math.Min(8, infoHash.Length)];
        // File count is unknown until metadata arrives — the name-folder rule
        // applies to any flattened magnet.
        customRootFolderName = await AutoRootFolderAsync(
            ctx, folderWatcherId, customRootFolderName, flattenSubfolders, suppressRootFolder, magnetLink.Name, fileCount: null);
        var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is null)
        {
            record = new TorrentRecord { Id = Guid.NewGuid(), InfoHash = infoHash, AddedAt = DateTime.UtcNow };
            ctx.TorrentRecords.Add(record);
        }
        record.Name            = name;
        record.MagnetLink      = magnetUri;
        record.SavePath        = savePath;
        record.FolderWatcherId = folderWatcherId;
        record.State           = startPaused ? TorrentRecordState.Paused : TorrentRecordState.Metadata;
        record.DownloadLimit   = dlLimit;
        record.UploadLimit     = ulLimit;
        record.StopAfterDownload  = stopAfterDownload;
        record.SkipSubfolderStructure  = flattenSubfolders;
        record.SuppressRootFolder   = suppressRootFolder;
        record.CustomRootFolderName = SubfolderPath.Normalize(customRootFolderName);
        record.CompletedAt        = null;
        record.ErrorMessage       = null;
        await ctx.SaveChangesAsync();

        _names[infoHash] = name;
        _folderWatchers[infoHash] = folderWatcherId;

        SubscribeEvents(mgr, infoHash);
        _managers[infoHash] = mgr;

        if (!startPaused) await mgr.StartAsync();

        UpdateLiveStats();
        StateChanged?.Invoke();
        return infoHash;
    }

    public async Task<string> AddTorrentFileAsync(

        byte[] torrentData, string savePath, Guid? folderWatcherId,
        int dlLimit, int ulLimit, bool startPaused, bool stopAfterDownload = false,
        Dictionary<string, int>? initialPriorities = null, bool flattenSubfolders = false,
        bool suppressRootFolder = false, string? customRootFolderName = null)
    {
        var torrent = await Torrent.LoadAsync(torrentData);
        var infoHash = torrent.InfoHashes.V1OrV2.ToHex();

        if (_managers.ContainsKey(infoHash))
            throw new InvalidOperationException("Торрент уже добавлен");

        var cfg = await LoadConfigAsync();
        Directory.CreateDirectory(cfg.CacheDirectory);
        var torrentPath = Path.Combine(cfg.CacheDirectory, $"{infoHash}.torrent");
        await File.WriteAllBytesAsync(torrentPath, torrentData);

        var torrentSettings = BuildTorrentSettings(dlLimit, ulLimit, suppressRootFolder);
        var mgr = await _engine.AddAsync(torrent, savePath, torrentSettings);

        // Apply initial priorities BEFORE starting so skipped files aren't downloaded
        if (initialPriorities is not null)
        {
            foreach (var (path, prio) in initialPriorities)
            {
                var file = mgr.Files.FirstOrDefault(f => f.Path == path);
                if (file is not null)
                    await mgr.SetFilePriorityAsync(file, (Priority)prio);
            }
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();

        customRootFolderName = await AutoRootFolderAsync(
            ctx, folderWatcherId, customRootFolderName, flattenSubfolders, suppressRootFolder, torrent.Name, torrent.Files.Count);
        var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is null)
        {
            record = new TorrentRecord { Id = Guid.NewGuid(), InfoHash = infoHash, AddedAt = DateTime.UtcNow };
            ctx.TorrentRecords.Add(record);
        }
        record.Name            = torrent.Name;
        record.TorrentFilePath = torrentPath;
        record.SavePath        = savePath;
        record.FolderWatcherId = folderWatcherId;
        record.State           = startPaused ? TorrentRecordState.Paused : TorrentRecordState.Downloading;
        record.TotalSize       = torrent.Size;
        record.DownloadLimit   = dlLimit;
        record.UploadLimit     = ulLimit;
        record.StopAfterDownload  = stopAfterDownload;
        record.SkipSubfolderStructure  = flattenSubfolders;
        record.SuppressRootFolder   = suppressRootFolder;
        record.CustomRootFolderName = SubfolderPath.Normalize(customRootFolderName);
        record.CompletedAt        = null;
        record.ErrorMessage       = null;
        // Persist initial file priorities — use ExecuteDeleteAsync so EF change tracking
        // never issues individual DELETE statements that could return 0 rows on a re-add.
        if (initialPriorities is not null)
        {
            await ctx.TorrentFileSelections
                .Where(s => s.TorrentId == record.Id)
                .ExecuteDeleteAsync();
            ctx.TorrentFileSelections.AddRange(initialPriorities.Select(kvp =>
                new TorrentFileSelection { Id = Guid.NewGuid(), TorrentId = record.Id, FilePath = kvp.Key, Priority = kvp.Value }));
        }
        await ctx.SaveChangesAsync();

        _names[infoHash] = torrent.Name;
        _folderWatchers[infoHash] = folderWatcherId;

        SubscribeEvents(mgr, infoHash);
        _managers[infoHash] = mgr;

        // Apply root folder rename for .torrent files (suppress is handled by CreateContainingDirectory=false)
        if (record.CustomRootFolderName is not null)
            await ApplyRootFolderRemapAsync(mgr, infoHash, record.CustomRootFolderName);

        // Flatten subfolders: remap all file paths to the destination root before download starts
        if (flattenSubfolders)
            await ApplyFlattenAsync(mgr, infoHash, record.CustomRootFolderName);

        if (!startPaused) await mgr.StartAsync();

        UpdateLiveStats();
        StateChanged?.Invoke();
        return infoHash;
    }

    public async Task PauseAsync(string infoHash)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        await mgr.PauseAsync();
        await SetRecordStateAsync(infoHash, TorrentRecordState.Paused);
        UpdateLiveStats(); StateChanged?.Invoke();
    }

    public async Task ResumeAsync(string infoHash)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        if (await IsTvRemuxedAsync(infoHash))
        {
            _logger.LogInformation("Not resuming {Hash}: its files were remuxed for TV — its seeding is over", infoHash);
            return;
        }
        await mgr.StartAsync();
        await SetRecordStateAsync(infoHash, TorrentRecordState.Downloading);
        UpdateLiveStats(); StateChanged?.Invoke();
    }

    /// <summary>Re-verify the torrent's data against what's actually on disk
    /// (full hash check), then resume. Recovers an errored torrent and corrects
    /// stale per-file progress — MonoTorrent re-reads every piece so the file
    /// bitfields reflect reality. Clears the stored error message.</summary>
    public async Task RecheckAsync(string infoHash)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        // A recheck of rewritten files would re-download them (see HandOverForTvRemuxAsync).
        if (await IsTvRemuxedAsync(infoHash))
        {
            _logger.LogInformation("Not rechecking {Hash}: its files were remuxed for TV", infoHash);
            return;
        }
        try { if (mgr.State != TorrentState.Stopped) await mgr.StopAsync(); } catch { }

        // Clear the stale error + optimistically mark downloading; the state
        // handler settles it afterwards (or re-captures a fresh error).
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var ctx = await db.CreateDbContextAsync();
            var rec = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
            if (rec is not null)
            {
                rec.ErrorMessage = null;
                rec.State = TorrentRecordState.Downloading;
                await ctx.SaveChangesAsync();
                _persisted.TryRemove(infoHash, out _);
            }
        }

        try { await mgr.HashCheckAsync(true); }
        catch (Exception ex) { _logger.LogWarning(ex, "Recheck failed for {Hash}", infoHash); }
        UpdateLiveStats(); StateChanged?.Invoke();
    }

    public async Task StopAsync(string infoHash)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        await mgr.StopAsync();
        await SetRecordStateAsync(infoHash, TorrentRecordState.Stopped);
        UpdateLiveStats(); StateChanged?.Invoke();
    }

    public async Task RemoveAsync(string infoHash, bool deleteFiles)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        if (mgr.State != TorrentState.Stopped && mgr.State != TorrentState.Stopping)
        {
            try { await mgr.StopAsync(); } catch { /* removing anyway */ }
        }
        // BOUNDED wait — a torrent that can't reach Stopped cleanly (e.g. stuck
        // "Stopping" while hung connecting with 0 peers) must NOT hang the delete
        // forever. The old unbounded `while (Stopping)` spun indefinitely, so the
        // HTTP request never returned and the trash button looked dead. Cap it at
        // ~5s and drop it from the engine regardless of state.
        for (int i = 0; i < 50 && mgr.State == TorrentState.Stopping; i++)
            await Task.Delay(100);

        try
        {
            await _engine.RemoveAsync(mgr,
                deleteFiles ? RemoveMode.CacheDataAndDownloadedData : RemoveMode.CacheDataOnly);
        }
        catch (Exception ex)
        {
            // Never let engine cleanup block the record removal — the endpoint
            // hard-deletes the DB row after this returns.
            _logger.LogWarning(ex, "Engine RemoveAsync failed for {Hash} — continuing.", infoHash);
        }

        _managers.TryRemove(infoHash, out _);
        _liveStats.TryRemove(infoHash, out _);
        _names.TryRemove(infoHash, out _);
        _folderWatchers.TryRemove(infoHash, out _);
        _uploadedTotal.TryRemove(infoHash, out _);
        _lastBytesSent.TryRemove(infoHash, out _);
        _persisted.TryRemove(infoHash, out _);

        // C-1: dispose per-torrent semaphore so it doesn't leak across add/remove cycles.
        if (_torrentLocks.TryRemove(infoHash, out var sem))
            sem.Dispose();

        // M-1: purge _markedDownloaded entries for this torrent.
        _markedDownloaded.TryRemove(infoHash, out _);
        _filesScannedAtProgress.TryRemove(infoHash, out _);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is not null) { record.State = TorrentRecordState.Stopped; await ctx.SaveChangesAsync(); }

        StateChanged?.Invoke();
    }

    public async Task SetFilePriorityAsync(string infoHash, string filePath, int priority)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        var file = mgr.Files.FirstOrDefault(f => f.Path == filePath);
        if (file is null) return;
        await mgr.SetFilePriorityAsync(file, (Priority)priority);
        // A file switched back on may already be complete — rescan next tick.
        _filesScannedAtProgress.TryRemove(infoHash, out _);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        var record = await ctx.TorrentRecords.Include(r => r.FileSelections)
            .FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is null) return;
        var sel = record.FileSelections.FirstOrDefault(s => s.FilePath == filePath);
        if (sel is null)
            // Through the DbSet — see SetFilePrioritiesBatchAsync.
            ctx.TorrentFileSelections.Add(new TorrentFileSelection { Id = Guid.NewGuid(), TorrentId = record.Id, FilePath = filePath, Priority = priority });
        else
            sel.Priority = priority;
        await ctx.SaveChangesAsync();
    }

    public async Task SetSpeedLimitsAsync(string infoHash, int dlLimit, int ulLimit)
    {
        if (!_managers.TryGetValue(infoHash, out var mgr)) return;
        var newSettings = new TorrentSettingsBuilder(mgr.Settings)
        {
            MaximumDownloadRate = dlLimit,
            MaximumUploadRate   = ulLimit,
        }.ToSettings();
        await mgr.UpdateSettingsAsync(newSettings);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is not null) { record.DownloadLimit = dlLimit; record.UploadLimit = ulLimit; await ctx.SaveChangesAsync(); }

        UpdateLiveStats(); StateChanged?.Invoke();
    }

    public async Task UpdateGlobalSettingsAsync(TorrentConfig cfg)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        var existing = await ctx.TorrentConfig.FirstOrDefaultAsync(c => c.Id == 1);
        if (existing is null) { ctx.TorrentConfig.Add(cfg); }
        else
        {
            existing.GlobalDownloadLimit    = cfg.GlobalDownloadLimit;
            existing.GlobalUploadLimit      = cfg.GlobalUploadLimit;
            existing.MaxConnections         = cfg.MaxConnections;
            existing.EnableUPnP             = cfg.EnableUPnP;
            existing.EnableLSD              = cfg.EnableLSD;
            existing.EnableDHT              = cfg.EnableDHT;
            existing.ListenPort             = cfg.ListenPort;
            existing.StopSeedingAfterDone   = cfg.StopSeedingAfterDone;
            existing.StopSeedingRatio       = cfg.StopSeedingRatio;
        }
        await ctx.SaveChangesAsync();

        await _engineSettingsGate.WaitAsync();
        try
        {
            var builder = new EngineSettingsBuilder(_engine.Settings)
            {
                MaximumDownloadRate     = cfg.GlobalDownloadLimit,
                MaximumUploadRate       = cfg.GlobalUploadLimit,
                MaximumConnections      = cfg.MaxConnections,
                AllowPortForwarding     = cfg.EnableUPnP,
                AllowLocalPeerDiscovery = cfg.EnableLSD,
            };
            await _engine.UpdateSettingsAsync(builder.ToSettings());
        }
        finally { _engineSettingsGate.Release(); }

        // M-12: keep cached snapshot in sync. (EnableDHT now applies live: the
        // next tick's UpdateDhtState switches DHT to match.)
        _cachedConfig = cfg;
        // The global seed ratio may have changed — re-check every torrent.
        _persisted.Clear();
    }

    // -------------------------------------------------------------------------
    // Root folder remapping
    // -------------------------------------------------------------------------

    // Renames the root containing directory for .torrent files and magnets with a custom folder name.
    // Suppress (no root folder) is handled by CreateContainingDirectory=false in TorrentSettings.
    private async Task ApplyRootFolderRemapAsync(
        TorrentManager mgr, string infoHash, string customName)
    {
        if (mgr.Files.Count == 0) return;

        // customName may be nested ("Cowboy Bebop/Season 2" from the Add
        // drawer's subfolder picker). Split → platform separators; ".." and
        // friends are dropped so it can't climb out of SavePath.
        var segments = SubfolderPath.Split(customName);
        if (segments.Length == 0) return;
        var targetDir = segments.Aggregate(mgr.SavePath, Path.Combine);

        // Idempotent: already living under the custom folder (the remap re-runs on
        // every restore — this stops it doing pointless moves).
        var firstFull = mgr.Files[0].FullPath;
        if (!string.IsNullOrEmpty(firstFull) &&
            firstFull.StartsWith(targetDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return;

        // The wrapping folder we want renamed to customName. When the torrent has
        // data on disk it's ContainingDirectory's last segment; at a FRESH add
        // ContainingDirectory still equals SavePath, so fall back to the torrent's
        // NAME (MonoTorrent names the containing dir after it). The old code keyed
        // off ContainingDirectory and so no-op'd at fresh add. We can't derive the
        // wrapper from file.Path: when the .torrent has no top-level folder (files
        // at the root, e.g. episodes + RUS Sound/ RUS Subs/), MonoTorrent
        // synthesises the wrapper and file.Path carries no root segment.
        var wrapper = !string.Equals(mgr.ContainingDirectory, mgr.SavePath, StringComparison.OrdinalIgnoreCase)
            ? mgr.ContainingDirectory[mgr.SavePath.Length..]
                 .Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : (_names.TryGetValue(infoHash, out var tn) ? tn : string.Empty);
        var wrapperRel = wrapper.Replace(Path.DirectorySeparatorChar, '/');

        foreach (var file in mgr.Files)
        {
            // Strip the wrapper (when file.Path actually carries it — metadata-root
            // torrents) so we REPLACE it with customName; files MonoTorrent
            // synthesised a wrapper for keep their Path and land directly under it.
            var rel = file.Path.Replace(Path.DirectorySeparatorChar, '/');
            if (wrapperRel.Length > 0 && rel.StartsWith(wrapperRel + "/", StringComparison.OrdinalIgnoreCase))
                rel = rel[(wrapperRel.Length + 1)..];

            var newAbsPath = Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));
            var dir = Path.GetDirectoryName(newAbsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            try
            {
                await mgr.MoveFileAsync(file, newAbsPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ApplyRootFolderRemap: failed to move {File}", file.Path);
            }
        }

        _logger.LogInformation("RootFolderRemap [rename] {Hash}: \"{Root}\" -> \"{NewName}\"",
            infoHash, wrapper, customName);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static TorrentSettings BuildTorrentSettings(int dl, int ul, bool suppressRootFolder = false)
        => new TorrentSettingsBuilder { MaximumDownloadRate = dl, MaximumUploadRate = ul, CreateContainingDirectory = !suppressRootFolder }.ToSettings();

    private async Task SetRecordStateAsync(string infoHash, TorrentRecordState state)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var ctx = await db.CreateDbContextAsync();
        var record = await ctx.TorrentRecords.FirstOrDefaultAsync(r => r.InfoHash == infoHash);
        if (record is null) return;
        record.State = state;
        await ctx.SaveChangesAsync();
        _persisted.TryRemove(infoHash, out _);   // next persist re-applies the live state
    }

    private static async Task ApplyFileSelectionsAsync(TorrentManager mgr, ICollection<TorrentFileSelection> selections)
    {
        if (mgr.Files.Count == 0 || selections.Count == 0) return;
        foreach (var sel in selections)
        {
            var file = mgr.Files.FirstOrDefault(f => f.Path == sel.FilePath);
            if (file is not null)
                await mgr.SetFilePriorityAsync(file, (Priority)sel.Priority);
        }
    }

    private static TorrentRecordState MapState(TorrentState state) => state switch
    {
        TorrentState.Seeding  => TorrentRecordState.Seeding,
        TorrentState.Paused   => TorrentRecordState.Paused,
        TorrentState.Stopped  => TorrentRecordState.Stopped,
        TorrentState.Error    => TorrentRecordState.Error,
        TorrentState.Metadata => TorrentRecordState.Metadata,
        TorrentState.Hashing  => TorrentRecordState.Hashing,
        _                     => TorrentRecordState.Downloading,
    };

    /// <summary>
    /// The subfolder a new torrent goes into. A subfolder the user picked wins.
    /// Otherwise, when the files would land loose in the destination root —
    /// flattened, or with the containing folder suppressed — they get a folder
    /// named after the torrent: loose episodes in a section root are each
    /// registered as their own title. Not for a single file (one file is one
    /// title anyway) or a FlatSection destination (loose files by design).
    /// </summary>
    private static async Task<string?> AutoRootFolderAsync(
        AppDbContext ctx, Guid? folderWatcherId, string? customRootFolderName,
        bool flatten, bool suppressRoot, string? torrentName, int? fileCount)
    {
        if (SubfolderPath.Normalize(customRootFolderName) is { } chosen) return chosen;
        if (!flatten && !suppressRoot) return null;
        if (fileCount is 1) return null;
        if (folderWatcherId is Guid fid
            && await ctx.FolderWatchers.Where(f => f.Id == fid).Select(f => f.FlatSection).FirstOrDefaultAsync())
            return null;
        return SubfolderPath.FolderNameFrom(torrentName);
    }

    // Flattens into the custom root folder when one is set — it used to dump
    // everything into SavePath, silently undoing the subfolder the user chose
    // (remap runs first, then this moved the files back out of it).
    private async Task ApplyFlattenAsync(TorrentManager mgr, string infoHash, string? customRootFolderName)
    {
        if (mgr.Files.Count == 0) return;
        var destDir = SubfolderPath.Split(customRootFolderName).Aggregate(mgr.SavePath, Path.Combine);
        // Same file name in two subfolders (RUS Sound/ep01.mka + RUS Sound
        // (Studio2)/ep01.mka, Season 1/01.mkv + Season 2/01.mkv) would map both
        // torrent files onto ONE path: MonoTorrent writes both into it and those
        // pieces never verify. Leave colliding names in their subfolders.
        var colliding = mgr.Files
            .Where(f => f.Priority != Priority.DoNotDownload)
            .GroupBy(f => Path.GetFileName(f.Path), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in mgr.Files)
        {
            if (file.Priority == Priority.DoNotDownload) continue;
            if (colliding.Contains(Path.GetFileName(file.Path))) continue;
            var dest = Path.Combine(destDir, Path.GetFileName(file.Path));
            if (string.Equals(file.FullPath, dest, StringComparison.OrdinalIgnoreCase)) continue;
            try { await mgr.MoveFileAsync(file, dest); }
            catch (Exception ex) { _logger.LogWarning(ex, "ApplyFlatten: failed to remap {File}", file.Path); }
        }
        _logger.LogInformation("ApplyFlatten [{Hash}]: remapped {Count} files to {Dir}", infoHash, mgr.Files.Count, destDir);
    }
}
