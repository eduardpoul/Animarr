using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Animarr.Shared.Models;
using Animarr.Shared.Requests;

namespace Animarr.Shared;

/// <summary>
/// HttpClient-backed <see cref="IAnimarrApiClient"/> shared by every
/// non-server runtime (Animarr.Web.Client WASM, Animarr.App MAUI Hybrid).
/// Each method is a straight call into <see cref="ApiRoutes"/> with the
/// matching DTO serialised over JSON.
///
/// 404 / 204 are surfaced as <c>null</c> / no-op rather than thrown
/// exceptions so the UI doesn't have to wrap every call in try/catch.
/// Real failures (5xx, network) still throw via
/// <see cref="HttpClient.SendAsync"/>'s default error handling.
/// </summary>
public sealed class HttpAnimarrApiClient : IAnimarrApiClient
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly HttpClient _http;

    public HttpAnimarrApiClient(HttpClient http)
    {
        _http = http;
        // Tell the server which time zone this device is in (browser / phone /
        // TV OS zone) so watch-history days and "today" in the stats follow
        // the viewer. WASM reports the browser's IANA zone here.
        try
        {
            if (!_http.DefaultRequestHeaders.Contains(AnimarrHeaders.TimeZone))
                _http.DefaultRequestHeaders.TryAddWithoutValidation(AnimarrHeaders.TimeZone, TimeZoneInfo.Local.Id);
        }
        catch { /* header is a hint — never block the client on it */ }
    }

    // ─── Media catalog ────────────────────────────────────────────────────

    public async Task<MediaItemDto[]> GetMediaItemsAsync(MediaListQuery query, CancellationToken ct = default)
    {
        var url = BuildMediaListUrl(query);
        return await _http.GetFromJsonAsync<MediaItemDto[]>(url, JsonOpts, ct)
            ?? Array.Empty<MediaItemDto>();
    }

    public Task<MediaItemDto?> GetMediaItemAsync(Guid id, CancellationToken ct = default)
        => GetOrNullAsync<MediaItemDto>(ApiRoutes.MediaItem(id), ct);

    public async Task<MediaItemDto> UpdateMediaItemAsync(Guid id, UpdateMediaItemRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.MediaItem(id), request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<MediaItemDto>(JsonOpts, ct))!;
    }

    public async Task DeleteMediaItemAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.MediaItem(id), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<IdentificationCandidateDto[]> GetMediaCandidatesAsync(Guid id, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<IdentificationCandidateDto[]>(ApiRoutes.MediaItemCandidates(id), JsonOpts, ct)
            ?? Array.Empty<IdentificationCandidateDto>();

    public async Task<MediaItemDto> ResolveMediaCandidateAsync(Guid id, ResolveCandidateRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.MediaItemResolve(id), request, JsonOpts, ct);
        // 422 carries a code (id_format, not_found…) the edit drawer localizes.
        await ApiProblemException.ThrowIfFailedAsync(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<MediaItemDto>(JsonOpts, ct))!;
    }

    public async Task<MediaItemDto> RefreshMetadataAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.MediaItemRefresh(id), null, ct);
        resp.EnsureSuccessStatusCode();
        // The endpoint replies 202 Accepted without a body — the caller should
        // refetch via GetMediaItemAsync to see the updated state after the
        // background identification finishes. Return a placeholder shell.
        return new MediaItemDto { Id = id };
    }

    public async Task<ImageCandidateDto[]> GetPosterAlternativesAsync(Guid id, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<ImageCandidateDto[]>(ApiRoutes.MediaPosterAlternatives(id), JsonOpts, ct)
            ?? Array.Empty<ImageCandidateDto>();

    public async Task<ImageCandidateDto[]> GetBackdropAlternativesAsync(Guid id, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<ImageCandidateDto[]>(ApiRoutes.MediaBackdropAlternatives(id), JsonOpts, ct)
            ?? Array.Empty<ImageCandidateDto>();

    public async Task<string[]> GetBackdropRotationAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<string[]>(ApiRoutes.MediaBackdropList, JsonOpts, ct)
            ?? Array.Empty<string>();

    public async Task<MediaItemDto[]> GetNeedsReviewAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<MediaItemDto[]>(ApiRoutes.MediaNeedsReview, JsonOpts, ct)
            ?? Array.Empty<MediaItemDto>();

    public async Task<int> GetNeedsReviewCountAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(ApiRoutes.MediaNeedsReviewCount, ct);
        // A server older than the endpoint has no such route: the request
        // falls through to its SPA fallback (200 text/html) or 404s. Count
        // the full list there, as clients before the endpoint did.
        var isJson = resp.Content.Headers.ContentType?.MediaType?
            .Contains("json", StringComparison.OrdinalIgnoreCase) == true;
        if (resp.StatusCode == HttpStatusCode.NotFound || (resp.IsSuccessStatusCode && !isJson))
            return (await GetNeedsReviewAsync(ct)).Length;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<int>(JsonOpts, ct);
    }

    public Task<ContinueWatchDto?> GetContinueAsync(Guid mediaItemId, CancellationToken ct = default)
        => GetOrNullAsync<ContinueWatchDto>(ApiRoutes.MediaContinueFor(mediaItemId), ct);

    public async Task<MediaFileDto[]> GetMediaFilesAsync(Guid mediaItemId, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<MediaFileDto[]>(ApiRoutes.MediaFilesFor(mediaItemId), JsonOpts, ct)
            ?? Array.Empty<MediaFileDto>();

    public async Task<MediaProbeDto?> GetProbeAsync(string filePath, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"{ApiRoutes.Probe}?path={Uri.EscapeDataString(filePath)}", ct);
        if (!resp.IsSuccessStatusCode) return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return MediaProbeDto.Parse(doc.RootElement);
    }

    public async Task<EpisodeMetaDto[]> GetEpisodeMetadataAsync(Guid mediaItemId, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<EpisodeMetaDto[]>(ApiRoutes.MediaEpisodesFor(mediaItemId), JsonOpts, ct)
            ?? Array.Empty<EpisodeMetaDto>();

    public Task<EpisodeSegmentsDto?> GetEpisodeSegmentsAsync(Guid mediaItemId, int season, int episode, CancellationToken ct = default)
        => GetOrNullAsync<EpisodeSegmentsDto>(
            ApiRoutes.MediaSegmentsFor(mediaItemId) + $"?season={season}&episode={episode}", ct);

    public Task<TrickplayDto?> GetTrickplayAsync(Guid mediaItemId, int? season, int? episode, CancellationToken ct = default)
    {
        var url = ApiRoutes.MediaTrickplayFor(mediaItemId);
        if (episode is int e) url += $"?season={season ?? 1}&episode={e}";
        return GetOrNullAsync<TrickplayDto>(url, ct);
    }

    public async Task<RecCardDto[]> GetSimilarAsync(Guid mediaItemId, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<RecCardDto[]>(ApiRoutes.MediaSimilarFor(mediaItemId), JsonOpts, ct)
            ?? Array.Empty<RecCardDto>();

    public async Task<RecCardDto[]> GetForYouAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<RecCardDto[]>(ApiRoutes.MeForYou, JsonOpts, ct)
            ?? Array.Empty<RecCardDto>();

    public async Task DismissRecAsync(Guid? mediaItemId, int? tmdbId, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.MeRecsDismiss,
            new RecDismissRequest(mediaItemId, tmdbId), JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<WatchlistItemDto[]> GetWatchlistAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<WatchlistItemDto[]>(ApiRoutes.MeWatchlist, JsonOpts, ct)
            ?? Array.Empty<WatchlistItemDto>();

    public async Task<CalendarEventDto[]> GetCalendarAsync(int back = 14, int ahead = 60, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<CalendarEventDto[]>($"{ApiRoutes.Calendar}?back={back}&ahead={ahead}", JsonOpts, ct)
            ?? Array.Empty<CalendarEventDto>();

    public Task<FranchiseDto?> GetFranchiseAsync(Guid mediaItemId, CancellationToken ct = default)
        => GetOrNullAsync<FranchiseDto>(ApiRoutes.MediaFranchiseFor(mediaItemId), ct);

    public Task<StatsDto?> GetStatsAsync(CancellationToken ct = default)
        => GetOrNullAsync<StatsDto>(ApiRoutes.MeStats, ct);

    public async Task<WatchlistItemDto> AddWatchlistAsync(WatchlistAddRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.MeWatchlist, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<WatchlistItemDto>(JsonOpts, ct))!;
    }

    public async Task RemoveWatchlistAsync(Guid watchlistItemId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.MeWatchlistItem(watchlistItemId), ct);
        resp.EnsureSuccessStatusCode();
    }

    public Task<SegmentScanStatusDto?> GetSegmentScanStatusAsync(CancellationToken ct = default)
        => GetOrNullAsync<SegmentScanStatusDto>(ApiRoutes.SegmentsStatus, ct);

    public async Task RescanSegmentsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.SegmentsRescan, content: null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task SetEpisodeMappingAsync(Guid mediaItemId, EpisodeMappingRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.MediaFileMappingFor(mediaItemId), request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task ClearEpisodeMappingAsync(Guid mediaItemId, string filePath, CancellationToken ct = default)
    {
        var url = $"{ApiRoutes.MediaFileMappingFor(mediaItemId)}?path={Uri.EscapeDataString(filePath)}";
        using var resp = await _http.DeleteAsync(url, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task SetSpecialPlacementAsync(Guid mediaItemId, SpecialPlacementRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.MediaSpecialsFor(mediaItemId), request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<int> ResolveEpisodesWithLlmAsync(Guid mediaItemId, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.MediaResolveEpisodesFor(mediaItemId), null, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<int>(JsonOpts, ct);
    }

    public async Task<Dictionary<int, int>> ResolveSeasonOffsetsAsync(Guid mediaItemId, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.MediaResolveSeasonsFor(mediaItemId), null, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<Dictionary<int, int>>(JsonOpts, ct) ?? new();
    }

    public async Task ApplyImageAsync(Guid mediaItemId, ApplyImageRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.MediaApplyImageFor(mediaItemId), request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<FolderBrowseEntryDto[]> BrowseFolderAsync(string? path, CancellationToken ct = default)
    {
        var url = string.IsNullOrEmpty(path)
            ? ApiRoutes.FoldersBrowse
            : $"{ApiRoutes.FoldersBrowse}?path={Uri.EscapeDataString(path)}";
        return await _http.GetFromJsonAsync<FolderBrowseEntryDto[]>(url, JsonOpts, ct)
            ?? Array.Empty<FolderBrowseEntryDto>();
    }

    // ─── Folder watchers ──────────────────────────────────────────────────

    public async Task<FolderWatcherDto[]> GetFoldersAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<FolderWatcherDto[]>(ApiRoutes.Folders, JsonOpts, ct)
            ?? Array.Empty<FolderWatcherDto>();

    public Task<FolderWatcherDto?> GetFolderAsync(Guid id, CancellationToken ct = default)
        => GetOrNullAsync<FolderWatcherDto>(ApiRoutes.Folder(id), ct);

    public async Task<FolderWatcherDto> CreateFolderAsync(CreateFolderRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.Folders, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<FolderWatcherDto>(JsonOpts, ct))!;
    }

    public async Task<FolderWatcherDto> UpdateFolderAsync(Guid id, UpdateFolderRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.Folder(id), request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<FolderWatcherDto>(JsonOpts, ct))!;
    }

    public async Task DeleteFolderAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.Folder(id), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task ScanFolderAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.FolderScanFor(id), null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<FolderWatcherDto[]> GetFolderChildrenAsync(Guid id, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<FolderWatcherDto[]>(ApiRoutes.FolderChildrenFor(id), JsonOpts, ct)
            ?? Array.Empty<FolderWatcherDto>();

    public async Task<FolderWatcherDto[]> GetSectionFoldersAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<FolderWatcherDto[]>(ApiRoutes.SectionFolders, JsonOpts, ct)
            ?? Array.Empty<FolderWatcherDto>();

    // ─── Torrents ─────────────────────────────────────────────────────────

    public async Task<TorrentRecordDto[]> GetTorrentsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<TorrentRecordDto[]>(ApiRoutes.Torrents, JsonOpts, ct)
            ?? Array.Empty<TorrentRecordDto>();

    public Task<TorrentRecordDto?> GetTorrentAsync(Guid id, CancellationToken ct = default)
        => GetOrNullAsync<TorrentRecordDto>(ApiRoutes.Torrent(id), ct);

    public async Task<TorrentRecordDto> AddMagnetAsync(AddMagnetRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.TorrentAddMagnet, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<TorrentRecordDto>(JsonOpts, ct)
            ?? new TorrentRecordDto();
    }

    public async Task<TorrentRecordDto> AddTorrentFileAsync(AddTorrentFileRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.TorrentAddFile, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<TorrentRecordDto>(JsonOpts, ct)
            ?? new TorrentRecordDto();
    }

    public async Task<TorrentRecordDto> UpdateTorrentAsync(Guid id, UpdateTorrentRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.Torrent(id), request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<TorrentRecordDto>(JsonOpts, ct))!;
    }

    public async Task DeleteTorrentAsync(Guid id, bool deleteFiles, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"{ApiRoutes.Torrent(id)}?deleteFiles={deleteFiles}", ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task PauseTorrentAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.TorrentPauseFor(id), null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task ResumeTorrentAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.TorrentResumeFor(id), null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task RecheckTorrentAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.TorrentRecheckFor(id), null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<TorrentFileNodeDto> GetTorrentFileTreeAsync(Guid id, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<TorrentFileNodeDto>(ApiRoutes.TorrentFileTreeFor(id), JsonOpts, ct)
            ?? new TorrentFileNodeDto();

    public async Task UpdateTorrentFileSelectionsAsync(Guid id, UpdateFileSelectionsRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.TorrentFileSelectionsFor(id), request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<TorrentConfigDto> GetTorrentConfigAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<TorrentConfigDto>(ApiRoutes.TorrentConfig, JsonOpts, ct)
            ?? new TorrentConfigDto();

    public async Task<TorrentConfigDto> UpdateTorrentConfigAsync(TorrentConfigDto config, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.TorrentConfig, config, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<TorrentConfigDto>(JsonOpts, ct))!;
    }

    public async Task<ParsedTorrentDto?> ParseTorrentAsync(ParseTorrentRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.TorrentParse, request, JsonOpts, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ParsedTorrentDto>(JsonOpts, ct);
    }

    public async Task<int> UploadFilesToFolderAsync(Guid watcherId, IReadOnlyList<UploadFilePart> files, string? subPath = null, CancellationToken ct = default)
    {
        // multipart/form-data — each file becomes one part. The server reads
        // `files` parts and writes each to disk under the chosen watcher's
        // Path. ByteArrayContent is enough; we already have the bytes in
        // memory (Blazor InputFile streams them client-side before this).
        using var form = new System.Net.Http.MultipartFormDataContent();
        foreach (var f in files)
        {
            var part = new System.Net.Http.ByteArrayContent(f.Content);
            part.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, "files", f.FileName);
        }
        var url = ApiRoutes.FolderUpload.Replace("{watcherId}", watcherId.ToString());
        var sub = SubfolderPath.Normalize(subPath);
        if (sub is not null) url += $"?subPath={Uri.EscapeDataString(sub)}";
        using var resp = await _http.PostAsync(url, form, ct);
        resp.EnsureSuccessStatusCode();
        // Endpoint returns the count as a plain int (or { written: N }).
        var body = await resp.Content.ReadFromJsonAsync<UploadFolderResponse>(JsonOpts, ct);
        return body?.Written ?? 0;
    }

    private sealed record UploadFolderResponse(int Written);

    public async Task<DestinationFolderListDto> BrowseDestinationAsync(Guid? folderId, string? relativePath, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (folderId is Guid id) query.Add($"folderId={id}");
        var rel = SubfolderPath.Normalize(relativePath);
        if (rel is not null) query.Add($"path={Uri.EscapeDataString(rel)}");
        var url = query.Count == 0
            ? ApiRoutes.TorrentDestinationBrowse
            : $"{ApiRoutes.TorrentDestinationBrowse}?{string.Join('&', query)}";
        return await _http.GetFromJsonAsync<DestinationFolderListDto>(url, JsonOpts, ct)
            ?? new DestinationFolderListDto(string.Empty, Array.Empty<string>(), false);
    }

    // ─── Watch state ──────────────────────────────────────────────────────

    public async Task<WatchStateDto[]> GetWatchStatesAsync(Guid mediaItemId, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<WatchStateDto[]>(ApiRoutes.WatchStatesFor(mediaItemId), JsonOpts, ct)
            ?? Array.Empty<WatchStateDto>();

    public async Task<WatchStateDto> RecordProgressAsync(RecordProgressRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.WatchStateProgress, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<WatchStateDto>(JsonOpts, ct)
            ?? new WatchStateDto();
    }

    public async Task<WatchStateDto> ToggleWatchedAsync(ToggleWatchedRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.WatchStateToggle, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<WatchStateDto>(JsonOpts, ct)
            ?? new WatchStateDto();
    }

    public async Task<WatchStateDto[]> MarkBulkWatchedAsync(MarkBulkWatchedRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.WatchStateMarkBulk, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<WatchStateDto[]>(JsonOpts, ct)
            ?? Array.Empty<WatchStateDto>();
    }

    public async Task ResetProgressAsync(ResetProgressRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.WatchStateReset, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    // ─── Identification queue ────────────────────────────────────────────

    public async Task<IdentificationQueueEntryDto[]> GetIdentificationQueueAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<IdentificationQueueEntryDto[]>(ApiRoutes.IdentificationQueue, JsonOpts, ct)
            ?? Array.Empty<IdentificationQueueEntryDto>();

    public async Task EnqueueIdentificationAsync(Guid folderId, bool forceRefresh, CancellationToken ct = default)
    {
        var url = $"{ApiRoutes.IdentificationEnqueue}?folderId={folderId}&forceRefresh={forceRefresh}";
        using var resp = await _http.PostAsync(url, null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task CancelIdentificationAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.IdentificationCancelFor(id), null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task PauseIdentificationAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.IdentificationPause, null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task ResumeIdentificationAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.IdentificationResume, null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<IdentificationQueueStatusDto?> GetIdentificationStatusAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<IdentificationQueueStatusDto>(ApiRoutes.IdentificationStatus, JsonOpts, ct);

    public async Task<bool> RefreshThemeAsync(Guid mediaItemId, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.MediaThemeRefreshFor(mediaItemId), null, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> SetThemeUrlAsync(Guid mediaItemId, string url, CancellationToken ct = default)
    {
        var u = $"{ApiRoutes.MediaThemeManualFor(mediaItemId)}?url={Uri.EscapeDataString(url)}";
        using var resp = await _http.PostAsync(u, null, ct);
        return resp.IsSuccessStatusCode;
    }

    // ─── Patterns / tags ─────────────────────────────────────────────────

    public async Task<RenamePatternDto[]> GetPatternsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<RenamePatternDto[]>(ApiRoutes.Patterns, JsonOpts, ct)
            ?? Array.Empty<RenamePatternDto>();

    public async Task<RenamePatternDto> UpsertPatternAsync(Guid? id, UpsertPatternRequest request, CancellationToken ct = default)
    {
        var url = id is null ? ApiRoutes.Patterns : ApiRoutes.Pattern(id.Value);
        using var resp = id is null
            ? await _http.PostAsJsonAsync(url, request, JsonOpts, ct)
            : await _http.PutAsJsonAsync(url, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<RenamePatternDto>(JsonOpts, ct))!;
    }

    public async Task DeletePatternAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.Pattern(id), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<MediaTagDto[]> GetMediaTagsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<MediaTagDto[]>(ApiRoutes.MediaTags, JsonOpts, ct)
            ?? Array.Empty<MediaTagDto>();

    public async Task<MediaTagDto> UpsertMediaTagAsync(Guid? id, UpsertMediaTagRequest request, CancellationToken ct = default)
    {
        var url = id is null ? ApiRoutes.MediaTags : ApiRoutes.MediaTag(id.Value);
        using var resp = id is null
            ? await _http.PostAsJsonAsync(url, request, JsonOpts, ct)
            : await _http.PutAsJsonAsync(url, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<MediaTagDto>(JsonOpts, ct))!;
    }

    public async Task DeleteMediaTagAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.MediaTag(id), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task AssignTagAsync(Guid tagId, Guid mediaItemId, CancellationToken ct = default)
    {
        var url = ApiRoutes.MediaTagAssign
            .Replace("{tagId}", tagId.ToString())
            .Replace("{mediaItemId}", mediaItemId.ToString());
        using var resp = await _http.PostAsync(url, null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task UnassignTagAsync(Guid tagId, Guid mediaItemId, CancellationToken ct = default)
    {
        var url = ApiRoutes.MediaTagAssign
            .Replace("{tagId}", tagId.ToString())
            .Replace("{mediaItemId}", mediaItemId.ToString());
        using var resp = await _http.DeleteAsync(url, ct);
        resp.EnsureSuccessStatusCode();
    }

    // ─── App config + hardware ───────────────────────────────────────────

    public async Task<AppConfigEntryDto[]> GetAppConfigAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<AppConfigEntryDto[]>(ApiRoutes.AppConfig, JsonOpts, ct)
            ?? Array.Empty<AppConfigEntryDto>();

    public Task<AppConfigEntryDto?> GetAppConfigValueAsync(string key, CancellationToken ct = default)
        => GetOrNullAsync<AppConfigEntryDto>(ApiRoutes.AppConfigKey(key), ct);

    public async Task SetAppConfigValueAsync(string key, string? value, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(
            ApiRoutes.AppConfigKey(key),
            new AppConfigEntryDto(key, value),
            JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public Task<MetadataLanguageStatusDto?> GetMetadataLanguageStatusAsync(CancellationToken ct = default)
        => GetOrNullAsync<MetadataLanguageStatusDto>(ApiRoutes.MetadataLanguage, ct);

    public async Task SetMetadataLanguageAsync(string language, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(
            ApiRoutes.MetadataLanguage,
            new MetadataLanguageRequest(language),
            JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<HardwareReportDto> GetHardwareReportAsync(bool rescan, CancellationToken ct = default)
    {
        var url = rescan ? $"{ApiRoutes.HardwareInfo}?rescan=true" : ApiRoutes.HardwareInfo;
        return await _http.GetFromJsonAsync<HardwareReportDto>(url, JsonOpts, ct)
            ?? throw new InvalidOperationException("Hardware probe returned no data.");
    }

    // ─── Search ──────────────────────────────────────────────────────────

    public async Task<SearchResponse> SearchTmdbAsync(SearchRequest request, CancellationToken ct = default)
        => await PostForJsonAsync<SearchRequest, SearchResponse>(ApiRoutes.SearchTmdb, request, ct);

    public async Task<SearchResponse> SearchMalAsync(SearchRequest request, CancellationToken ct = default)
        => await PostForJsonAsync<SearchRequest, SearchResponse>(ApiRoutes.SearchMal, request, ct);

    public async Task<SearchResponse> SearchImdbAsync(SearchRequest request, CancellationToken ct = default)
        => await PostForJsonAsync<SearchRequest, SearchResponse>(ApiRoutes.SearchImdb, request, ct);

    // ─── DLNA ────────────────────────────────────────────────────────────

    public async Task<DlnaRendererDto[]> GetDlnaRenderersAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<DlnaRendererDto[]>(ApiRoutes.DlnaRenderers, JsonOpts, ct)
            ?? Array.Empty<DlnaRendererDto>();

    public async Task DlnaPlayAsync(DlnaPlayRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.DlnaPlay, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    // ─── Helpers ──────────────────────────────────────────────────────────

    private static string BuildMediaListUrl(MediaListQuery q)
    {
        var args = new List<string>();
        if (!string.IsNullOrEmpty(q.Tag))      args.Add($"tag={Uri.EscapeDataString(q.Tag)}");
        if (!string.IsNullOrEmpty(q.Search))   args.Add($"search={Uri.EscapeDataString(q.Search)}");
        if (q.Type is not null)                args.Add($"type={q.Type}");
        if (q.FolderId is not null)            args.Add($"folderId={q.FolderId}");
        if (!string.IsNullOrEmpty(q.Category)) args.Add($"category={Uri.EscapeDataString(q.Category)}");
        if (q.CategoryId is not null)          args.Add($"categoryId={q.CategoryId}");
        if (q.Skip is not null)                args.Add($"skip={q.Skip}");
        if (q.Take is not null)                args.Add($"take={q.Take}");
        if (!string.IsNullOrEmpty(q.Sort))     args.Add($"sort={Uri.EscapeDataString(q.Sort)}");
        if (!string.IsNullOrEmpty(q.View))     args.Add($"view={Uri.EscapeDataString(q.View)}");
        return args.Count == 0
            ? ApiRoutes.Media
            : $"{ApiRoutes.Media}?{string.Join('&', args)}";
    }

    private async Task<T?> GetOrNullAsync<T>(string url, CancellationToken ct) where T : class
    {
        // ResponseHeadersRead: deserialize straight off the response stream
        // instead of first buffering the whole body (GetAsync's default) —
        // one copy less of every item / franchise / stats payload.
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(JsonOpts, ct);
    }

    private async Task<TResp> PostForJsonAsync<TReq, TResp>(string url, TReq body, CancellationToken ct)
        where TResp : class
    {
        using var resp = await _http.PostAsJsonAsync(url, body, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<TResp>(JsonOpts, ct))!;
    }

    // ─── Server identity (v5 multi-server) ───────────────────────────────

    /// <summary>Shared by every server probe — the registry probes *other*
    /// servers, not this client's bound one, so it can't use <c>_http</c>. One
    /// static client instead of a throwaway HttpClient (+ handler + sockets)
    /// per probed URL; requests are absolute and the timeout is per request.</summary>
    private static readonly HttpClient ProbeClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    /// <summary>Probe an arbitrary server URL for its ServerInfoDto.
    /// 4-second timeout — a non-responding server should fall out of the
    /// discovery list quickly, not block the UI.
    /// Returns null on any failure (timeout / 4xx / non-JSON response) so the
    /// UI can show "unreachable" without try/catch noise.</summary>
    public async Task<ServerInfoDto?> GetServerInfoAsync(string baseUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;
        Uri uri;
        // Same resolution HttpClient.BaseAddress + relative route did before.
        try { uri = new Uri(new Uri(baseUrl, UriKind.Absolute), ApiRoutes.ServerInfo); }
        catch { return null; }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            return await ProbeClient.GetFromJsonAsync<ServerInfoDto>(uri, JsonOpts, timeout.Token);
        }
        catch
        {
            return null;
        }
    }

    // ─── LLM diagnostics ─────────────────────────────────────────────────

    public async Task<LlmTestResponse> TestLlmAsync(CancellationToken ct = default)
    {
        // POST with empty body — the server reads its own AppConfig to know
        // which provider to ping. The response is always a JSON body
        // (success or failure both serialise LlmTestResponse with Ok flag),
        // so we EnsureSuccessStatusCode-but-not-on-200 only on transport
        // errors. The endpoint times out internally to keep this UI-friendly.
        using var resp = await _http.PostAsync(ApiRoutes.LlmTest, content: null, ct);
        if (resp.StatusCode is HttpStatusCode.InternalServerError)
        {
            // The endpoint catches its own exceptions and returns Ok=false;
            // a 5xx response means something at the HTTP layer broke. Surface
            // that as a synthetic failure so the UI shows a readable error.
            return new LlmTestResponse(Ok: false, LatencyMs: 0, Sample: null,
                Error: $"Server returned {(int)resp.StatusCode} {resp.ReasonPhrase}");
        }
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<LlmTestResponse>(JsonOpts, ct))!;
    }

    // ─── Embedded llama.cpp provider ─────────────────────────────────────

    public async Task<LlamaCatalogResponse> GetLlamaCatalogAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<LlamaCatalogResponse>(ApiRoutes.LlmEmbeddedCatalog, JsonOpts, ct)
           ?? new LlamaCatalogResponse(Array.Empty<LlamaCatalogEntryDto>(), Array.Empty<InstalledModelDto>(), 0);

    public async Task StartLlamaDownloadAsync(StartDownloadRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.LlmEmbeddedDownload, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<DownloadProgressDto?> GetLlamaDownloadStatusAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<DownloadProgressDto>(ApiRoutes.LlmEmbeddedDownload, JsonOpts, ct);

    public async Task CancelLlamaDownloadAsync(CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.LlmEmbeddedDownload, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteLlamaModelAsync(string fileName, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.LlmEmbeddedModel(fileName), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<EmbeddedStatusDto> GetEmbeddedStatusAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<EmbeddedStatusDto>(ApiRoutes.LlmEmbeddedStatus, JsonOpts, ct))!;

    public async Task<EmbeddedStatusDto> RestartEmbeddedAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.LlmEmbeddedRestart, content: null, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<EmbeddedStatusDto>(JsonOpts, ct))!;
    }

    // ─── Auth + per-user (v4) ────────────────────────────────────────────

    public async Task<AuthStatusDto> GetAuthStatusAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<AuthStatusDto>(ApiRoutes.AuthStatus, JsonOpts, ct))!;

    public async Task<UserDto?> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.AuthLogin, request, JsonOpts, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<UserDto>(JsonOpts, ct);
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.AuthLogout, content: null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<UserDto?> SetupInitialMasterAsync(SetupRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.AuthSetup, request, JsonOpts, ct);
        if (resp.StatusCode is HttpStatusCode.BadRequest) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<UserDto>(JsonOpts, ct);
    }

    // ─── TV pairing (v5 Phase 7) ─────────────────────────────────────────

    public async Task<PairInitDto> InitPairAsync(PairInitRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.PairInit, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<PairInitDto>(JsonOpts, ct))!;
    }

    public async Task<PairPollDto> PollPairAsync(string code, CancellationToken ct = default)
    {
        var url = $"{ApiRoutes.PairPoll}?code={Uri.EscapeDataString(code)}";
        // Cookie may arrive via Set-Cookie on the same response that flips
        // status to "confirmed" — HttpClient's default cookie handling
        // (or CookieContainer in MAUI) stores it transparently.
        return (await _http.GetFromJsonAsync<PairPollDto>(url, JsonOpts, ct))
            ?? new PairPollDto("expired", null);
    }

    public async Task<bool> ConfirmPairAsync(ConfirmPairRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.PairConfirm, request, JsonOpts, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return false;
        resp.EnsureSuccessStatusCode();
        return true;
    }

    public Task<MeDto?> GetMeAsync(CancellationToken ct = default)
        => GetOrNullAsync<MeDto>(ApiRoutes.Me, ct);

    public async Task<UserPreferencesDto> GetMyPreferencesAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<UserPreferencesDto>(ApiRoutes.MePreferences, JsonOpts, ct))!;

    public async Task<UserPreferencesDto> UpdateMyPreferencesAsync(
        UpdatePreferencesRequest request, CancellationToken ct = default)
    {
        // PATCH — System.Net.Http doesn't ship a PatchAsJsonAsync extension,
        // so build the request explicitly. JsonOpts skip null fields so the
        // "leave this value alone" semantics round-trip.
        using var msg = new HttpRequestMessage(HttpMethod.Patch, ApiRoutes.MePreferences)
        {
            Content = JsonContent.Create(request, options: JsonOpts),
        };
        using var resp = await _http.SendAsync(msg, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<UserPreferencesDto>(JsonOpts, ct))!;
    }

    public async Task ChangeMyPasswordAsync(ChangePasswordRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(ApiRoutes.MePassword, request, JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<UserDto> UpdateMyProfileAsync(UpdateMyProfileRequest request, CancellationToken ct = default)
    {
        // PATCH — same pattern as UpdateMyPreferencesAsync since HttpClient
        // doesn't ship a PatchAsJsonAsync extension. JsonOpts skip null fields
        // so "leave alone" semantics survive the wire trip.
        using var msg = new HttpRequestMessage(HttpMethod.Patch, ApiRoutes.MeProfile)
        {
            Content = JsonContent.Create(request, options: JsonOpts),
        };
        using var resp = await _http.SendAsync(msg, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<UserDto>(JsonOpts, ct))!;
    }

    // ─── Per-device profiles + PINs ───────────────────────────────────────

    public async Task<DeviceStateDto> GetDeviceStateAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<DeviceStateDto>(ApiRoutes.AuthDevice, JsonOpts, ct))
           ?? new DeviceStateDto(false, null, false, null, Array.Empty<DeviceProfileDto>());

    public async Task<PinAuthResult> SwitchUserAsync(SwitchUserRequest request, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(ApiRoutes.AuthSwitchUser, request, JsonOpts, ct);
            if (resp.IsSuccessStatusCode)
                return new PinAuthResult(PinAuthStatus.Ok,
                    await resp.Content.ReadFromJsonAsync<UserDto>(JsonOpts, ct));
            return await ReadPinFailureAsync(resp, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { return new PinAuthResult(PinAuthStatus.Failed); }
    }

    public async Task<PinAuthResult> SetDevicePinAsync(SetDevicePinRequest request, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(ApiRoutes.AuthDevicePin, request, JsonOpts, ct);
            if (resp.IsSuccessStatusCode) return new PinAuthResult(PinAuthStatus.Ok);
            return await ReadPinFailureAsync(resp, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { return new PinAuthResult(PinAuthStatus.Failed); }
    }

    public async Task<DeviceStateDto?> SetDeviceDefaultAsync(SetDeviceDefaultRequest request, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsJsonAsync(ApiRoutes.AuthDeviceDefault, request, JsonOpts, ct);
        if (resp.StatusCode is HttpStatusCode.Conflict) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<DeviceStateDto>(JsonOpts, ct);
    }

    public async Task<UserDto?> EnterDeviceDefaultAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.AuthDeviceEnterDefault, content: null, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<UserDto>(JsonOpts, ct);
    }

    /// <summary>Map a non-2xx PIN response (status + <c>{ error, attemptsLeft,
    /// retryAfterSeconds }</c>) onto a <see cref="PinAuthResult"/>.</summary>
    private static async Task<PinAuthResult> ReadPinFailureAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        string? error = null;
        int? attemptsLeft = null, retryAfter = null;
        try
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(
                await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.String)
                    error = e.GetString();
                if (root.TryGetProperty("attemptsLeft", out var a) && a.TryGetInt32(out var ai)) attemptsLeft = ai;
                if (root.TryGetProperty("retryAfterSeconds", out var r) && r.TryGetInt32(out var ri)) retryAfter = ri;
            }
        }
        catch { /* empty / non-JSON body (e.g. the per-IP limiter's bare 429) */ }

        if (retryAfter is null && resp.Headers.RetryAfter?.Delta is TimeSpan d) retryAfter = (int)d.TotalSeconds;

        var status = error switch
        {
            PinErrorCodes.WrongPin  => PinAuthStatus.WrongPin,
            PinErrorCodes.Locked    => PinAuthStatus.Locked,
            PinErrorCodes.PinNotSet => PinAuthStatus.PinNotSet,
            PinErrorCodes.Invalid   => PinAuthStatus.Invalid,
            _ => resp.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => PinAuthStatus.Locked,
                HttpStatusCode.NotFound        => PinAuthStatus.NotFound,
                HttpStatusCode.Unauthorized    => PinAuthStatus.WrongPin,
                _                              => PinAuthStatus.Failed,
            },
        };
        return new PinAuthResult(status, null, attemptsLeft, retryAfter);
    }

    public async Task<RosterUserDto[]> GetRosterAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<RosterUserDto[]>(ApiRoutes.AuthRoster, JsonOpts, ct))
            ?? Array.Empty<RosterUserDto>();

    // ─── Per-user favorites + continue watching (v5) ─────────────────────

    public async Task AddFavoriteAsync(Guid mediaItemId, CancellationToken ct = default)
    {
        // POST is empty-body — server only needs the id from the route.
        using var resp = await _http.PostAsync(
            ApiRoutes.MeFavorite.Replace("{mediaItemId}", mediaItemId.ToString()),
            content: null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task RemoveFavoriteAsync(Guid mediaItemId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(
            ApiRoutes.MeFavorite.Replace("{mediaItemId}", mediaItemId.ToString()), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<Guid[]> GetFavoriteIdsAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<Guid[]>(ApiRoutes.MeFavorites, JsonOpts, ct))
            ?? Array.Empty<Guid>();

    public async Task<ContinueWatchItemDto[]> GetContinueWatchingAsync(int take = 8, CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<ContinueWatchItemDto[]>(
                $"{ApiRoutes.MeContinue}?take={take}", JsonOpts, ct))
            ?? Array.Empty<ContinueWatchItemDto>();

    public async Task<ContinueWatchItemDto[]> GetNextUpAsync(int take = 12, CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<ContinueWatchItemDto[]>(
                $"{ApiRoutes.MeNextUp}?take={take}", JsonOpts, ct))
            ?? Array.Empty<ContinueWatchItemDto>();

    // ─── User + Role admin ──────────────────────────────────────────────

    public async Task<UserDto[]> GetUsersAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<UserDto[]>(ApiRoutes.Users, JsonOpts, ct))
            ?? Array.Empty<UserDto>();

    public Task<UserDto> CreateUserAsync(CreateUserRequest request, CancellationToken ct = default)
        => PostForJsonAsync<CreateUserRequest, UserDto>(ApiRoutes.Users, request, ct);

    public async Task<UserDto> UpdateUserAsync(Guid id, UpdateUserRequest request, CancellationToken ct = default)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Patch, ApiRoutes.User(id))
        {
            Content = JsonContent.Create(request, options: JsonOpts),
        };
        using var resp = await _http.SendAsync(msg, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<UserDto>(JsonOpts, ct))!;
    }

    public async Task DeleteUserAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.User(id), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<RoleDto[]> GetRolesAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<RoleDto[]>(ApiRoutes.Roles, JsonOpts, ct))
            ?? Array.Empty<RoleDto>();

    public Task<RoleDto> CreateRoleAsync(CreateRoleRequest request, CancellationToken ct = default)
        => PostForJsonAsync<CreateRoleRequest, RoleDto>(ApiRoutes.Roles, request, ct);

    public async Task<RoleDto> UpdateRoleAsync(Guid id, UpdateRoleRequest request, CancellationToken ct = default)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Patch, ApiRoutes.Role(id))
        {
            Content = JsonContent.Create(request, options: JsonOpts),
        };
        using var resp = await _http.SendAsync(msg, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<RoleDto>(JsonOpts, ct))!;
    }

    public async Task DeleteRoleAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.Role(id), ct);
        resp.EnsureSuccessStatusCode();
    }

    // ─── Categories ──────────────────────────────────────────────────────

    public async Task<CategoryDto[]> GetCategoriesAsync(CancellationToken ct = default)
        => (await _http.GetFromJsonAsync<CategoryDto[]>(ApiRoutes.Categories, JsonOpts, ct))
            ?? Array.Empty<CategoryDto>();

    public Task<CategoryDto> CreateCategoryAsync(CreateCategoryRequest request, CancellationToken ct = default)
        => PostForJsonAsync<CreateCategoryRequest, CategoryDto>(ApiRoutes.Categories, request, ct);

    public async Task<CategoryDto> UpdateCategoryAsync(Guid id, UpdateCategoryRequest request, CancellationToken ct = default)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Patch, ApiRoutes.Category(id))
        {
            Content = JsonContent.Create(request, options: JsonOpts),
        };
        using var resp = await _http.SendAsync(msg, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<CategoryDto>(JsonOpts, ct))!;
    }

    public async Task DeleteCategoryAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.Category(id), ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task RescanCategoriesAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.CategoryRescan, content: null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task SetMediaCategoriesAsync(Guid mediaItemId, Guid[] categoryIds, CancellationToken ct = default)
    {
        var url = ApiRoutes.MediaCategories.Replace("{id}", mediaItemId.ToString());
        using var resp = await _http.PutAsJsonAsync(url,
            new SetMediaCategoriesRequest(categoryIds), JsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }

    // ─── Media tokens + external-dashboard key ───────────────────────────

    public async Task<MediaTokenDto?> GetMediaTokenAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(ApiRoutes.MediaToken, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<MediaTokenDto>(JsonOpts, ct);
    }

    public async Task<DashboardKeyDto> GetDashboardKeyAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<DashboardKeyDto>(ApiRoutes.ServerDashboardKey, JsonOpts, ct)
            ?? new DashboardKeyDto(null);

    public async Task<DashboardKeyDto> RegenerateDashboardKeyAsync(CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync(ApiRoutes.ServerDashboardKey, content: null, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<DashboardKeyDto>(JsonOpts, ct) ?? new DashboardKeyDto(null);
    }

    public async Task RevokeDashboardKeyAsync(CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(ApiRoutes.ServerDashboardKey, ct);
        resp.EnsureSuccessStatusCode();
    }
}
