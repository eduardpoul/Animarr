using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Animarr.Web.Services;

// ffmpeg argv construction per plan (TS stream-copy / VAAPI re-encode / fMP4 copy).
public sealed partial class HlsSessionService
{
    // ─── ffmpeg argv ─────────────────────────────────────────────────────────

    /// <summary>Build the ffmpeg command line for a session/restart. The plan
    /// determines container (TS vs fMP4), encoding (stream-copy vs VAAPI), and
    /// audio handling (passthrough vs AAC re-encode + itsoffset).</summary>
    private static List<string> BuildFfmpegArgs(
        string fullPath, double seekSec, string sessionDir, string mediaPlaylist,
        string masterPlaylistName, ProbeInfo? probe, HlsPlan plan,
        int startNumber = 0, bool reuseInit = false,
        int targetHeight = 0,
        double audioOffsetSec = 0.04,
        // Audio stream index inside the source (0 = first). Threaded through
        // to each Build*Args branch which substitutes it in the `-map` arg.
        // When externalAudioPath is set, this is the index WITHIN the external
        // file instead (almost always 0 — dub files carry a single stream).
        int audioTrackIndex = 0,
        // External sideload audio file. When non-null, every plan takes it as a
        // SECOND ffmpeg input and maps its audio (`-map 1:a:{audioTrackIndex}`)
        // — re-encoded to browser-safe AAC — instead of the source's own audio.
        // The video pipeline (TS copy / fMP4 / re-encode) is unchanged.
        string? externalAudioPath = null,
        // Output bitrate cap in Mbps (0 = none) — the effective one
        // (EffectiveBitrateCap). A ceiling on RateFor's ladder for the output
        // height, computed once here for whichever re-encode builder runs.
        int maxBitrate = 0,
        // HDR → SDR tone mapping for the re-encode plans (None = SDR source or
        // off). Chosen once per session by ToneMapperFor.
        HdrToneMapper toneMapper = HdrToneMapper.None,
        // What to do with the mapped audio (AudioPolicy; chosen once per
        // session). null = the historical AAC stereo transcode.
        AudioDecision? audio = null,
        // Dolby Vision treatment of the fMP4 copy (DolbyVision.For).
        DoviHandling dovi = DoviHandling.None,
        // What the GPU re-encodes write (ChooseVideoTarget).
        VideoTarget target = VideoTarget.H264,
        // Subtitle drawn into the picture (null = none).
        SubtitleBurn? burn = null,
        // Key-frame-exact copy run (task 6.2): the segment muxer with these
        // cut times and this CSV list instead of the HLS muxer. null = HLS muxer.
        (string Times, string ListPath)? keyframeRun = null,
        // Video only (audio renditions, task 6.3: each audio track is its own
        // playlist and ffmpeg run, HlsSessionService.Renditions.cs).
        bool videoOnly = false)
    {
        var args = new List<string>();
        var audioArgs = (audio ?? new AudioDecision(false, "aac", 2, "192k")).Args().ToArray();
        // An external dub shorter than the video (a TV cut on a BD source, a
        // few seconds missing at the end) left the rest of the stream with no
        // audio packets at all, and the player stalled forever at the dub's
        // end (MSE buffers only where every track has data). The dub is always
        // transcoded here, so pad it with silence to the video's end, and
        // -shortest stops the output with the video (a longer dub no longer
        // runs on past it either). whole_dur keeps the pad finite on its own.
        bool padExternal = externalAudioPath is not null && !videoOnly && audio is not { Copy: true };
        if (padExternal)
            audioArgs = WithPad(audioArgs, probe is { DurationSec: > 0 } p ? Math.Max(1, p.DurationSec - seekSec + 1) : null);
        var videoCodec = probe?.VideoCodec;
        // NVDEC and VAAPI have no H.264 High10 decoder: hand Hi10P to the GPU
        // re-encoders as a non-hw-decodable input so it takes their software-
        // decode + upload path (as legacy codecs do) instead of failing in
        // -hwaccel init.
        // A burn-in decodes in software too: libass / overlay draw on
        // system-memory frames, and burning at the source size before any
        // scaling keeps bitmap subtitles where their canvas puts them.
        var hwDecodeCodec = burn is not null || (probe?.Is10Bit == true
            && string.Equals(videoCodec, "h264", StringComparison.OrdinalIgnoreCase))
            ? null : videoCodec;
        // The exact stream the probe picked as the video (never a cover
        // picture in front of it); "0:V:0?" when there was no probe.
        var videoMap = probe?.VideoMap ?? "0:V:0?";
        // Interlaced source: every re-encode deinterlaces (Deinterlacer).
        bool deint = probe?.Interlaced == true;
        // Re-encode bitrate from the OUTPUT height: the downscale target, else
        // the source's own height (see RateFor).
        var rate = RateFor(targetHeight > 0 ? targetHeight : probe?.Height ?? 0, maxBitrate, probe);

        // PTS positioning rules (applies to fMP4 paths; TS doesn't need
        // -copyts because PCR carries absolute time inside each segment):
        //   • Initial run (startNumber=0): default rebase-to-0 is correct.
        //   • Restart (startNumber=K): we need output PTS to start at
        //     K*segDur or fMP4's TFDT box claims time 0 while the playlist
        //     says seg-K starts at K*6s, and hls.js drops the segment as a
        //     duplicate/discontinuity. -copyts is the only flag the HLS
        //     muxer actually respects for this.

        switch (plan)
        {
            case HlsPlan.TsStreamCopy:
                BuildTsStreamCopyArgs(args, fullPath, seekSec, audioArgs, startNumber, audioTrackIndex,
                    externalAudioPath, audioOffsetSec, videoMap, videoOnly);
                if (H264AspectFix(probe) is { } sarFix) args.AddRange(["-bsf:v", sarFix]);
                break;
            case HlsPlan.Fmp4VaapiReencode:
                BuildFmp4VaapiArgs(args, fullPath, seekSec, audioOffsetSec, startNumber, targetHeight, audioTrackIndex,
                    externalAudioPath, rate, hwDecodeCodec, toneMapper, videoMap, audioArgs, target, deint, burn, videoOnly);
                if (target == VideoTarget.Hevc10Hdr) args.AddRange(HdrOutputTags(probe));
                break;
            case HlsPlan.Fmp4NvencReencode:
                BuildFmp4NvencArgs(args, fullPath, seekSec, audioOffsetSec, startNumber, targetHeight, audioTrackIndex,
                    externalAudioPath, rate, hwDecodeCodec, toneMapper, videoMap, audioArgs, target, deint, burn, videoOnly);
                if (target == VideoTarget.Hevc10Hdr) args.AddRange(HdrOutputTags(probe));
                break;
            case HlsPlan.Fmp4StreamCopy:
                // A key-frame copy of the file's own audio shifts it in place
                // (setts below) — its segment files keep absolute timestamps, so
                // the shift survives; the HLS muxer's fMP4 rebased each track and
                // needed the second -itsoffset input.
                BuildFmp4StreamCopyArgs(args, fullPath, seekSec, startNumber, videoCodec,
                    keyframeRun is not null && externalAudioPath is null ? 0 : audioOffsetSec, audioTrackIndex,
                    externalAudioPath, videoMap, audioArgs, dovi, videoOnly);
                break;
            case HlsPlan.Fmp4SoftwareReencode:
                BuildFmp4SoftwareArgs(args, fullPath, seekSec, audioOffsetSec, startNumber,
                    targetHeight, audioTrackIndex, externalAudioPath, rate, toneMapper, videoMap, audioArgs, deint, burn, videoOnly);
                break;
        }

        // The audio offset of a single-input copy (the file's own audio): shift
        // the audio packets — or, for a negative offset, the video ones the other
        // way, so no timestamp goes below the start (the TS muxer re-based a
        // segment whose first audio went negative) — instead of reading the file
        // a second time with -itsoffset. Every packet keeps its place in its own
        // stream; only the A/V relation moves.
        bool singleInputCopy = !videoOnly && externalAudioPath is null
            && (plan == HlsPlan.TsStreamCopy || (plan == HlsPlan.Fmp4StreamCopy && keyframeRun is not null));
        if (singleInputCopy && Math.Abs(audioOffsetSec) >= 0.0005)
            args.AddRange(audioOffsetSec > 0 ? ["-bsf:a", ShiftFilter(audioOffsetSec)] : ["-bsf:v", ShiftFilter(-audioOffsetSec)]);
        MergeBitstreamFilters(args);
        if (padExternal) args.Add("-shortest");

        if (keyframeRun is { } kr)
        {
            args.AddRange(KeyframeMuxerArgs(plan, sessionDir, startNumber, kr.Times, kr.ListPath));
            return args;
        }

        // ── HLS muxer options ────────────────────────────────────────────
        args.AddRange(new[]
        {
            "-f", "hls",
            "-hls_time", SegmentDurationSec.ToString("F1", CultureInfo.InvariantCulture),
            "-hls_segment_type", plan == HlsPlan.TsStreamCopy ? "mpegts" : "fmp4",
            // ffmpeg's own playlist is a scratch file we ignore, except in the
            // probe-less fallback where the player reads it — keep it VOD-typed
            // there. NB: vod forces hls_list_size to 0, so ffmpeg never deletes
            // segments (the old `-hls_list_size 50` + `delete_segments` pair was
            // inert — measured: every segment stayed on disk). Disk usage is
            // bounded app-side instead: played segments are pruned and ffmpeg
            // is paused while far enough ahead (HlsSessionService.Throttle.cs);
            // a scrub back past the pruned window goes through the seek-restart.
            "-hls_playlist_type", "vod",
        });
        if (startNumber > 0)
        {
            args.Add("-start_number");
            args.Add(startNumber.ToString(CultureInfo.InvariantCulture));
        }
        var segExt = SegmentExtension(plan);
        args.AddRange(new[]
        {
            // temp_file: segments are written as *.tmp and renamed when complete,
            // so "seg-N exists" means "seg-N is finished" — the segment endpoint,
            // the produced-top walk and the pruner all rely on that.
            "-hls_flags", "temp_file",
            "-hls_segment_filename", FfmpegOutputPath(Path.Combine(sessionDir, $"seg-%05d.{segExt}")),
        });
        // fMP4 needs an init segment carrying decoder config; MPEG-TS is
        // self-bootstrapping (PAT/PMT/SPS in every segment).
        if (plan != HlsPlan.TsStreamCopy)
        {
            // For a restart, init.mp4 already exists from the original run.
            // Writing it again creates a race window where the file briefly
            // disappears (temp_file rename) and any concurrent fetch sees a
            // 0-byte response. Use a per-run sentinel filename to avoid
            // stomping the working init.
            // The name stays RELATIVE: hlsenc joins it onto the directory of the
            // media playlist path below (an absolute init name would be appended
            // to that directory verbatim).
            var initName = reuseInit ? "_init_restart.mp4" : "init.mp4";
            args.AddRange(new[] { "-hls_fmp4_init_filename", initName });
        }
        args.AddRange(new[]
        {
            "-master_pl_name", masterPlaylistName,
            FfmpegOutputPath(mediaPlaylist),
        });
        return args;
    }

    /// <summary>
    /// Key frame on every segment boundary of a re-encode, so the HLS muxer can
    /// cut exactly where the playlist says a segment starts. ffmpeg evaluates
    /// <c>t</c> RELATIVE to the first frame it encodes (fftools' ref_pts —
    /// measured on BtbN N-124716 and jellyfin-ffmpeg 8.1.3: <c>-ss 41</c> +
    /// <c>-copyts</c> gives key frames at 41, 45, 49 …; an absolute
    /// <c>gte(t,40+4*n)</c> fired nothing until 80 s), and hlsenc measures its
    /// cuts from the run's first packet too. Both therefore line up with the
    /// announced grid as long as the run STARTS on a segment boundary — which
    /// is why StartAsync and the seek-restart seek re-encodes to
    /// <c>SegmentLayout.Start(K)</c> = K*4, not to the resume point (B18: a
    /// resume at 41 s cut at 41/45/49 under a playlist saying 40/44/48).
    /// </summary>
    private static readonly string ForceKeyFramesExpr =
        $"expr:gte(t,n_forced*{SegmentDurationSec.ToString("F1", CultureInfo.InvariantCulture)})";

    /// <summary>
    /// Anamorphic H.264 whose pixel aspect lives only in the container (a
    /// Matroska DisplayWidth of 853 over a 720×480 picture, the SPS saying 1:1
    /// or nothing): MPEG-TS has no container field for it — the SPS VUI is the
    /// only place hls.js and ExoPlayer read it from — so the TS copy showed a
    /// 3:2 picture squashed from 16:9. h264_metadata rewrites the SPS with the
    /// container's ratio while copying (no re-encode; measured: 1:1 → 32:27,
    /// DAR 16:9). Chosen over routing these files to the fMP4 copy, which
    /// carries the ratio in its pasp box by itself but would trade the TS
    /// plan's PCR-based A/V sync for the fMP4 copy's B-frame offset guess.
    /// The MP4 outputs (fMP4 copy, /api/video) and the re-encodes keep the
    /// container ratio already. null = square / unknown — no filter.
    /// </summary>
    private static string? H264AspectFix(ProbeInfo? probe)
    {
        var parts = (probe?.SampleAspectRatio ?? "").Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var den)
            || num <= 0 || den <= 0 || num == den)
            return null;
        return $"h264_metadata=sample_aspect_ratio={num}/{den}";
    }

    /// <summary>
    /// Deinterlacers for the re-encodes of an interlaced source (6.4). One
    /// output frame per frame (send_frame: 25i → 25p — cheap, and what the
    /// encoders' rate ladder assumes), parity from the stream, and only frames
    /// flagged interlaced are touched (deint=interlaced / auto=1), so a mostly
    /// progressive file with interlaced inserts isn't softened throughout.
    /// bwdif / bwdif_cuda / deinterlace_vaapi are in both the dev BtbN build
    /// and jellyfin-ffmpeg 8.1.3. Telecined film (IVTC) is not handled here.
    /// </summary>
    private static class Deinterlacer
    {
        public const string Cpu   = "bwdif=mode=send_frame:parity=auto:deint=interlaced";
        public const string Cuda  = "bwdif_cuda=mode=send_frame:parity=auto:deint=interlaced";
        public const string Vaapi = "deinterlace_vaapi=rate=frame:auto=1";
    }

    /// <summary>
    /// The video mapping + filters of a re-encode: deinterlace first (on the
    /// woven fields nothing else should touch), then the burned-in subtitle
    /// (at the source size, before scaling / tone mapping), then the plan's
    /// own chain <paramref name="vf"/>. A text / ASS burn is one more -vf step
    /// (libass via the ass filter); a bitmap burn overlays the source's
    /// 0:s:N stream (ffmpeg turns it into a video stream — sub2video), which
    /// needs a -filter_complex graph and an output label instead of -vf.
    /// </summary>
    private static string[] VideoGraph(string videoMap, string? deinterlacer, SubtitleBurn? burn, string vf,
        double seekSec = 0, bool videoOnly = false)
    {
        if (burn is { Image: true })
        {
            var input = "[" + videoMap.TrimEnd('?') + "]";
            var pre = deinterlacer is null ? input : $"{input}{deinterlacer}[deint];[deint]";
            // A seeked run reads the subtitles from their own input (#2,
            // AddBurnInput); from the top they come with the video (#0). An
            // external file is always its own input.
            var own = seekSec > 0 || burn.ExternalPath is not null;
            var subs = (own ? videoOnly ? "1" : "2" : "0") + ":s:" + burn.Index.ToString(CultureInfo.InvariantCulture);
            var graph = $"{pre}[{subs}]overlay=eof_action=pass,{vf}[vout]";
            return ["-filter_complex", graph, "-map", "[vout]"];
        }
        var chain = new List<string>();
        if (deinterlacer is not null) chain.Add(deinterlacer);
        if (burn is { AssPath: { } ass })
            chain.Add("ass=filename=" + FilterPath(ass) + (burn.FontsDir is { } fd ? ":fontsdir=" + FilterPath(fd) : ""));
        chain.Add(vf);
        return ["-map", videoMap, "-vf", string.Join(',', chain)];
    }

    /// <summary>How far before a seeked run's start a bitmap burn-in reads
    /// its subtitle stream (see AddBurnInput).</summary>
    private const double BurnSubtitleLookbackSec = 30;

    /// <summary>
    /// A bitmap burn-in on a seeked run gets the subtitles from a third input
    /// that starts <see cref="BurnSubtitleLookbackSec"/> earlier: the input
    /// seek skips every subtitle event that began before the seek point, so a
    /// resume or scrub into a line already on screen showed nothing until the
    /// next one (measured: a PGS event 7–11 s, seek to 9 s → no subtitle).
    /// With -copyts both inputs keep source time and overlay matches them up.
    /// A text burn needs none — libass reads the whole .ass itself.
    /// </summary>
    private static void AddBurnInput(List<string> args, string fullPath, double seekSec, SubtitleBurn? burn)
    {
        if (burn is not { Image: true } || (seekSec <= 0 && burn.ExternalPath is null)) return;
        var from = Math.Max(0, seekSec - BurnSubtitleLookbackSec);
        if (from > 0) args.AddRange(["-ss", from.ToString("F3", CultureInfo.InvariantCulture)]);
        // .idx opens through the vobsub demuxer, which reads the .sub beside it.
        args.AddRange(["-i", burn.ExternalPath ?? fullPath]);
    }

    /// <summary>
    /// A file path as a filter option value inside a filter graph. Two parsers
    /// read it: the graph level (quotes protect , ; [ ]) and the filter's own
    /// option level (backslash escapes ':' — a drive letter — and quotes).
    /// Forward slashes only (Windows ffmpeg takes them), escaped for the option
    /// level, then single-quoted for the graph level.
    /// </summary>
    private static string FilterPath(string path)
    {
        var opt = path.Replace('\\', '/').Replace(":", "\\:").Replace("'", "\\'");
        return "'" + opt.Replace("'", "'\\''") + "'";
    }

    /// <summary>
    /// Transcode audio args with silence appended (<c>apad</c>, up to
    /// <paramref name="wholeDurSec"/> of output when given): joined onto the
    /// -af chain (the downmix), else a chain of its own.
    /// </summary>
    private static string[] WithPad(string[] audioArgs, double? wholeDurSec)
    {
        var pad = wholeDurSec is double w ? "apad=whole_dur=" + w.ToString("F3", CultureInfo.InvariantCulture) : "apad";
        var list = audioArgs.ToList();
        var af = list.IndexOf("-af");
        if (af >= 0 && af + 1 < list.Count) list[af + 1] += "," + pad;
        else
        {
            var ca = list.IndexOf("-c:a");
            list.InsertRange(ca >= 0 ? ca + 2 : list.Count, ["-af", pad]);
        }
        return list.ToArray();
    }

    /// <summary>setts bitstream filter delaying a stream by <paramref name="sec"/> (&gt; 0).</summary>
    private static string ShiftFilter(double sec)
    {
        var s = sec.ToString("0.000###", CultureInfo.InvariantCulture);
        return $"setts=pts=PTS+{s}/TB:dts=DTS+{s}/TB";
    }

    /// <summary>
    /// One -bsf:v / -bsf:a per stream: ffmpeg keeps only the last of repeated
    /// options, so the SAR fix, the RPU strip, the DTS core extract and the
    /// sync shift each set on their own would have silently replaced one
    /// another — joined into one chain here, in the order they were added.
    /// </summary>
    private static void MergeBitstreamFilters(List<string> args)
    {
        foreach (var opt in new[] { "-bsf:v", "-bsf:a" })
        {
            var values = new List<string>();
            int first = -1;
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (args[i] != opt) continue;
                if (first < 0) first = i;
                values.Add(args[i + 1]);
            }
            if (values.Count < 2) continue;
            for (int i = args.Count - 2; i > first; i--)
                if (args[i] == opt) args.RemoveRange(i, 2);
            args[first + 1] = string.Join(',', values);
        }
    }

    /// <summary>The historical audio leg: AAC stereo 192k.</summary>
    private static readonly string[] DefaultAudioArgs = ["-c:a", "aac", "-ac", "2", "-b:a", "192k"];

    /// <summary>
    /// An output path in the form ffmpeg's HLS muxer can split. hlsenc finds
    /// the directory the init segment goes into with <c>strrchr(path, '/')</c>
    /// — forward slash only — so on Windows a <c>C:\…\_ffmpeg.m3u8</c> had "no
    /// directory", <c>init.mp4</c> landed in the server's working directory,
    /// and every fMP4 plan failed to start. Windows ffmpeg takes '/' as a
    /// separator everywhere, so outputs are normalised to it. Linux is left
    /// alone: there '\' is a legal file-name character, not a separator.
    /// </summary>
    private static string FfmpegOutputPath(string path)
        => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    /// <summary>argv as one copy-pasteable line for the Debug log.</summary>
    private static string FormatArgv(IEnumerable<string> args)
        => "ffmpeg " + string.Join(' ', args.Select(a =>
            a.Length > 0 && a.IndexOfAny([' ', '"', '\'', '(', ')', ',', ';']) < 0
                ? a
                : "\"" + a.Replace("\"", "\\\"") + "\""));

    /// <summary>The last lines ffmpeg wrote to stderr (it runs with
    /// <c>-loglevel warning</c>, so this is the warnings/errors). Kept per run
    /// so a run that dies before its first segment can be explained in the log
    /// and in the start error instead of a bare exit code.</summary>
    private sealed class StderrTail(int capacity = 30)
    {
        private readonly Queue<string> _lines = new();

        public void Add(string line)
        {
            lock (_lines)
            {
                if (_lines.Count == capacity) _lines.Dequeue();
                _lines.Enqueue(line);
            }
        }

        public string Text { get { lock (_lines) return string.Join('\n', _lines); } }

        /// <summary>Last non-blank line, trimmed to a size fit for an error message.</summary>
        public string? LastLine
        {
            get
            {
                string? last;
                lock (_lines) last = _lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l));
                if (last is null) return null;
                last = last.Trim();
                return last.Length <= 300 ? last : last[..300] + "…";
            }
        }
    }

    /// <summary>
    /// Start one ffmpeg run for a session and drain its stderr (at Warning, so
    /// encoder problems show up in <c>docker logs</c>; an undrained pipe would
    /// block ffmpeg). Returns the process and the drain task, which completes
    /// once ffmpeg closed stderr — i.e. after its last line was read.
    ///
    /// stdout is not redirected: nobody reads it, and redirecting stdout
    /// without draining it fills the 64 KB pipe and BLOCKS ffmpeg mid-segment
    /// once anything prints there (some libavformat versions put a banner on
    /// stdout even with -hide_banner).
    ///
    /// WorkingDirectory = the session dir: every output path we pass is
    /// absolute, so this only matters for anything ffmpeg derives relative to
    /// its CWD — which then stays inside the session dir (deleted with the
    /// session) instead of littering the server's content root, as init.mp4 did
    /// on Windows. Removing that dir while ffmpeg runs would fail on Windows
    /// (a process's CWD is locked), but every teardown path kills ffmpeg and
    /// waits for it before deleting.
    /// </summary>
    private (Process Proc, Task Drain) LaunchFfmpeg(List<string> args, string sessionDir, string token,
        int? restartSegment, StderrTail? tail)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = "ffmpeg",
            RedirectStandardOutput = false,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            WorkingDirectory       = sessionDir,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HLS {Token}{Run}: {Argv}", token,
                restartSegment is int r ? $" +seg{r}" : "", FormatArgv(args));

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        var drain = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync()) is not null)
                {
                    tail?.Add(line);
                    if (restartSegment is int seg)
                        _logger.LogWarning("[hls {Token} +seg{Seg}] {Line}", token, seg, line);
                    else
                        _logger.LogWarning("[hls {Token}] {Line}", token, line);
                }
            }
            catch { /* process exited */ }
            try { await proc.WaitForExitAsync(); } catch { }
            if (restartSegment is null)
                _logger.LogInformation("HLS session {Token} ffmpeg exited (code {Code})", token,
                    SafeExitCode(proc));
        });
        return (proc, drain);
    }

    /// <summary>Exit code, or -1 when the process is gone/disposed (a session
    /// stopped meanwhile disposes its Process).</summary>
    private static int SafeExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode : -1; }
        catch { return -1; }
    }

    /// <summary>MPEG-TS HLS with stream-copy video and audio passthrough where
    /// possible. This is the Jellyfin/Emby/Plex Direct Stream path — works for
    /// every H.264 file (the most common case by far) with zero GPU usage and
    /// rock-solid A/V sync because the PCR field in each TS packet carries
    /// absolute clock-time the player can chase. Audio gets AAC re-encoded
    /// when the source codec isn't browser-friendly (DTS, TrueHD, etc.).</summary>
    private static void BuildTsStreamCopyArgs(List<string> args, string fullPath, double seekSec,
        string[] audioArgs, int startNumber, int audioTrackIndex,
        string? externalAudioPath = null, double audioOffsetSec = 0.0, string videoMap = "0:V:0?",
        bool videoOnly = false)
    {
        bool ext = !videoOnly && externalAudioPath is not null;

        // Input #0 — source. Video always; its own audio too unless an external
        // dub replaces it.
        if (seekSec > 0)
        {
            args.Add("-ss");
            args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
        }
        args.AddRange(new[] { "-hide_banner", "-loglevel", "warning", "-i", fullPath });

        // Input #1 — external dub audio (a second input), sync-shifted via
        // -itsoffset exactly like the fMP4 paths. The TS path is normally
        // single-input, so this is only wired in when a dub is selected.
        if (ext)
        {
            if (seekSec > 0)
            {
                args.Add("-ss");
                args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
            }
            args.Add("-itsoffset");
            args.Add(audioOffsetSec.ToString("F3", CultureInfo.InvariantCulture));
            args.Add("-i");
            args.Add(externalAudioPath!);
        }

        // -copyts so the output PCR carries the SOURCE position (= K*segDur
        // for a seg-K restart) instead of being rebased to 0. Without this,
        // a resume/scrub-restart writes seg-K with PCR=0 while the playlist
        // claims seg-K is at K*6s timeline — hls.js sees the mismatch and
        // either drops the segment or stalls. Only needed when startNumber>0
        // (we're not starting from seg-0); for fresh playback PCR=0 is
        // already correct.
        if (startNumber > 0)
        {
            args.Add("-copyts");
        }
        args.AddRange(new[]
        {
            "-map", videoMap,     // the probed main video, never a cover picture
            "-c:v", "copy",
        });
        if (!videoOnly) args.AddRange(["-map", ext ? $"1:a:{audioTrackIndex}?" : $"0:a:{audioTrackIndex}?"]);
        // Audio as AudioPolicy decided for the mapped track: copied when the
        // client decodes it and the TS demuxer it uses takes it (hls.js: AAC
        // only — MP3 is dropped by its CODECS check; a native player also MP3 /
        // AC-3 / E-AC-3 / DTS), else transcoded. An external dub is always
        // transcoded.
        args.AddRange(videoOnly ? ["-an"] : audioArgs);
    }

    /// <summary>fMP4 HLS with VAAPI re-encode to H.264 + B-frames disabled.
    /// Used for HEVC 8-bit on hosts with /dev/dri available. Combined with
    /// -itsoffset audio-sync compensation this is our pixel-perfect path.</summary>
    private static void BuildFmp4VaapiArgs(List<string> args, string fullPath, double seekSec,
        double audioOffsetSec, int startNumber, int targetHeight, int audioTrackIndex,
        string? externalAudioPath, EncodeRate rate, string? videoCodec = null,
        HdrToneMapper toneMapper = HdrToneMapper.None, string videoMap = "0:V:0?", string[]? audioArgs = null,
        VideoTarget target = VideoTarget.H264, bool deinterlace = false, SubtitleBurn? burn = null,
        bool videoOnly = false)
    {
        // Re-encoding the video stream eliminates the B-frame display reorder
        // that puts the first reorderable frame ~83ms past the segment
        // boundary in stream-copy output. With -bf 0 + IDR-per-segment GOP we
        // get genuinely byte-aligned A/V at every segment edge.
        //
        // We additionally nudge audio later by `audioOffsetSec` (default 40ms,
        // overrideable per-client via the calibration result the browser
        // computes once on first play). Humans tolerate audio behind the
        // picture (~125ms threshold) much better than ahead (~45ms), so we
        // always err on the late side. Implementation: a second ffmpeg input
        // with -itsoffset — the only PTS-shift mechanism the HLS fMP4 muxer
        // respects (filter-graph adelay/aresample get re-aligned away).
        //
        // Decode side: only H.264/HEVC go through the VAAPI DECODER. Legacy
        // codecs (mpeg4/XviD, MPEG-2, VC-1 …) are decoded in software — cheap —
        // and the frames are hwupload'ed so the ENCODE still runs on the GPU.
        var vc = (videoCodec ?? "").ToLowerInvariant();
        bool hwDecode = vc is "h264" or "hevc";
        bool placebo = toneMapper == HdrToneMapper.Libplacebo;
        if (placebo)
        {
            // libplacebo needs a Vulkan device next to the VAAPI one. Derived
            // from it (vulkan=vk@va) so the final hwupload can derive its way
            // back to VAAPI for the encoder; the filter device is Vulkan.
            args.AddRange(new[]
            {
                "-init_hw_device", "vaapi=va:/dev/dri/renderD128",
                "-init_hw_device", "vulkan=vk@va",
                "-filter_hw_device", "vk",
            });
        }
        else
        {
            args.Add("-vaapi_device");
            args.Add("/dev/dri/renderD128");
        }
        if (hwDecode)
        {
            args.Add("-hwaccel"); args.Add("vaapi");
            if (placebo) { args.Add("-hwaccel_device"); args.Add("va"); }
            args.Add("-hwaccel_output_format"); args.Add("vaapi");
        }

        // Input #0 — video (GPU-decoded).
        if (seekSec > 0)
        {
            args.Add("-ss");
            args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
        }
        args.AddRange(new[] { "-hide_banner", "-loglevel", "warning", "-i", fullPath });

        // Input #1 — audio only, sync-offset baked in via -itsoffset. Software
        // demuxes audio so we don't fight VAAPI's audio path. When an external
        // dub is selected this input points at THAT file instead of the source
        // (its audio is mapped below); the same -ss/-itsoffset apply.
        if (!videoOnly)
        {
            if (seekSec > 0)
            {
                args.Add("-ss");
                args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
            }
            args.Add("-itsoffset");
            args.Add(audioOffsetSec.ToString("F3", CultureInfo.InvariantCulture));
            args.Add("-i");
            args.Add(externalAudioPath ?? fullPath);
        }
        AddBurnInput(args, fullPath, seekSec, burn);

        if (startNumber > 0)
        {
            args.Add("-copyts");
        }
        var size = targetHeight > 0 ? $"w=-2:h={targetHeight}:" : "";
        bool main10 = target != VideoTarget.H264;
        string vf = main10
            // HEVC Main10 out (hevc_vaapi -profile main10): p010 surfaces all
            // the way, no tone mapping — GPU-decoded frames are scaled on the
            // GPU; software-decoded ones (Hi10P: no VAAPI High10 decoder) are
            // uploaded as p010 first.
            ? hwDecode
                ? $"scale_vaapi={size}format=p010"
                : "format=p010le,hwupload" + (targetHeight > 0 ? $",scale_vaapi=w=-2:h={targetHeight}" : "")
            : (hwDecode, toneMapper) switch
        {
            // HDR on the GPU path. Downscale FIRST on the VAAPI surfaces (cheap
            // fixed-function), then download the p010 frames for tone mapping:
            // Vega/Raven can't map VAAPI surfaces into Vulkan zero-copy
            // (VK_ERROR_INVALID_DRM_FORMAT_MODIFIER_PLANE_LAYOUT_EXT), and
            // letting libplacebo scale at 4K made it 0.5× realtime vs 1.4×.
            (true, HdrToneMapper.Libplacebo) =>
                $"scale_vaapi={size}format=p010,hwdownload,format=p010,hwupload,"
                + $"{HdrToneMap.LibplaceboFilter},hwdownload,format=nv12,hwupload=derive_device=vaapi",
            (true, HdrToneMapper.Tonemapx) =>
                $"scale_vaapi={size}format=p010,hwdownload,format=p010,{HdrToneMap.TonemapxFilter},hwupload",
            // SDR (or tone mapping off). Always convert the surface to nv12 —
            // h264_vaapi only takes 8-bit, and a 10-bit HEVC source decodes
            // to p010 surfaces (the old no-downscale `format=nv12|vaapi` chain
            // handed p010 straight to the encoder and failed).
            (true, _) => $"scale_vaapi={size}format=nv12",
            // Software-decoded HDR (e.g. 10-bit AV1 / VP9 without a GPU decoder).
            (false, HdrToneMapper.Libplacebo) =>
                $"hwupload,{HdrToneMap.LibplaceboScaled(targetHeight)},hwdownload,format=nv12,hwupload=derive_device=vaapi",
            (false, HdrToneMapper.Tonemapx) =>
                (targetHeight > 0 ? $"scale=-2:{targetHeight}," : "") + $"{HdrToneMap.TonemapxFilter},hwupload",
            // Software-decoded frames: upload first, then scale ON the GPU.
            _ => "format=nv12,hwupload" + (targetHeight > 0 ? $",scale_vaapi=w=-2:h={targetHeight}" : ""),
        };
        // Deinterlace first, where the frames are: on the VAAPI surfaces for
        // GPU-decoded input, with the CPU bwdif before the upload otherwise.
        args.AddRange(VideoGraph(videoMap,
            deinterlace ? (hwDecode ? Deinterlacer.Vaapi : Deinterlacer.Cpu) : null, burn, vf, seekSec, videoOnly));
        args.AddRange(new[]
        {
            "-c:v", main10 ? "hevc_vaapi" : "h264_vaapi",
            "-profile:v", main10 ? "main10" : "main",
            "-bf",     "0",
            "-b:v",    rate.V,
            "-maxrate",rate.Max,
            "-bufsize",rate.Buf,
            "-force_key_frames", ForceKeyFramesExpr,
        });
        if (main10) args.AddRange(new[] { "-tag:v", "hvc1" });   // Chrome/Edge refuse hev1 in fMP4
        args.AddRange(videoOnly ? ["-an"] : audioArgs ?? DefaultAudioArgs);
        if (!videoOnly) args.AddRange(["-map", $"1:a:{audioTrackIndex}?"]);
        if (!main10 && toneMapper != HdrToneMapper.None) args.AddRange(HdrToneMap.Bt709OutputTags);
    }

    /// <summary>fMP4 HLS with NVIDIA NVENC re-encode to H.264 + B-frames
    /// disabled. Used when NVENC is available (any RTX / GTX 10-series+).
    /// Unlike VAAPI on Vega, NVENC can decode AND encode HEVC Main10 →
    /// this plan is the preferred re-encode path for HDR/DV content on
    /// NVIDIA hosts. -bf 0 still applied so B-frame reorder doesn't
    /// reintroduce the fMP4 TFDT sync wobble.</summary>
    private static void BuildFmp4NvencArgs(List<string> args, string fullPath, double seekSec,
        double audioOffsetSec, int startNumber, int targetHeight, int audioTrackIndex,
        string? externalAudioPath, EncodeRate rate, string? videoCodec = null,
        HdrToneMapper toneMapper = HdrToneMapper.None, string videoMap = "0:V:0?", string[]? audioArgs = null,
        VideoTarget target = VideoTarget.H264, bool deinterlace = false, SubtitleBurn? burn = null,
        bool videoOnly = false)
    {
        // CUDA-backed decode + NVENC encode. `-hwaccel_output_format cuda`
        // keeps frames on the GPU between decode and encode, avoiding a
        // CPU↔GPU bounce. Legacy codecs NVDEC can't decode (mpeg4/XviD, VC-1 …)
        // are decoded in software; h264_nvenc happily encodes system-memory
        // frames, so the expensive half still runs on the GPU.
        var vc = (videoCodec ?? "").ToLowerInvariant();
        bool hwDecode = vc is "h264" or "hevc";
        if (hwDecode)
        {
            args.Add("-hwaccel"); args.Add("cuda");
            args.Add("-hwaccel_output_format"); args.Add("cuda");
        }

        // Input #0 — video, GPU-decoded.
        if (seekSec > 0)
        {
            args.Add("-ss");
            args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
        }
        args.AddRange(new[] { "-hide_banner", "-loglevel", "warning", "-i", fullPath });

        // Input #1 — audio with -itsoffset (same trick as VAAPI/SW paths).
        // Points at the external dub file when one is selected.
        if (!videoOnly)
        {
            if (seekSec > 0)
            {
                args.Add("-ss");
                args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
            }
            args.Add("-itsoffset");
            args.Add(audioOffsetSec.ToString("F3", CultureInfo.InvariantCulture));
            args.Add("-i");
            args.Add(externalAudioPath ?? fullPath);
        }
        AddBurnInput(args, fullPath, seekSec, burn);

        if (startNumber > 0)
        {
            args.Add("-copyts");
        }
        // Optional scale: on-GPU via scale_cuda for GPU-decoded frames;
        // plain CPU scale for software-decoded legacy codecs (NVENC takes
        // system-memory nv12/yuv420p frames directly).
        var size = targetHeight > 0 ? $"w=-2:h={targetHeight}:" : "";
        bool main10 = target != VideoTarget.H264;
        var vf = main10
            // HEVC Main10 out: p010 frames, no tone mapping — on the GPU for
            // NVDEC-decoded input, system-memory p010le for software-decoded
            // input (Hi10P: NVDEC has no H.264 High10 decoder).
            ? hwDecode
                ? $"scale_cuda={size}format=p010"
                : (targetHeight > 0 ? $"scale=-2:{targetHeight}," : "") + "format=p010le"
            : (hwDecode, toneMapper) switch
        {
            // HDR: scale on the GPU in 10-bit, then tone-map — on the GPU with
            // tonemap_cuda, or downloaded to the CPU tonemapx (NVENC takes
            // system-memory nv12 directly).
            (true, HdrToneMapper.TonemapCuda) => $"scale_cuda={size}format=p010,{HdrToneMap.TonemapCudaFilter}",
            (true, HdrToneMapper.Tonemapx)    => $"scale_cuda={size}format=p010,hwdownload,format=p010,{HdrToneMap.TonemapxFilter}",
            (true, _)                         => $"scale_cuda={size}format=nv12",
            (false, HdrToneMapper.None)       => (targetHeight > 0 ? $"scale=-2:{targetHeight}," : "") + "format=nv12",
            // Software-decoded HDR: CPU tone mapping (tonemap_cuda would need an upload first).
            (false, _)                        => (targetHeight > 0 ? $"scale=-2:{targetHeight}," : "") + HdrToneMap.TonemapxFilter,
        };
        // Deinterlace first: bwdif_cuda on NVDEC frames, the CPU bwdif otherwise.
        args.AddRange(VideoGraph(videoMap,
            deinterlace ? (hwDecode ? Deinterlacer.Cuda : Deinterlacer.Cpu) : null, burn, vf, seekSec, videoOnly));
        args.AddRange(new[]
        {
            "-c:v", main10 ? "hevc_nvenc" : "h264_nvenc",
            "-preset", "p4",          // p1=fastest, p7=highest quality; p4 is balanced
            "-tune", "hq",
            "-profile:v", main10 ? "main10" : "main",
            "-bf",     "0",           // no B-frames → tight A/V sync per segment
            // A forced key frame must be an IDR: NVENC makes it a plain I frame
            // by default, which isn't flagged as a key frame, so the HLS muxer
            // never cut there — measured: 10.4 s segments (NVENC's 250-frame
            // GOP) behind a playlist announcing 4 s ones, i.e. seg-1 held
            // 10.4–20.8 s while the player placed it at 4 s.
            "-forced-idr", "1",
            "-b:v",    rate.V,
            "-maxrate",rate.Max,
            "-bufsize",rate.Buf,
            "-force_key_frames", ForceKeyFramesExpr,
        });
        if (main10) args.AddRange(new[] { "-tag:v", "hvc1" });   // Chrome/Edge refuse hev1 in fMP4
        args.AddRange(videoOnly ? ["-an"] : audioArgs ?? DefaultAudioArgs);
        if (!videoOnly) args.AddRange(["-map", $"1:a:{audioTrackIndex}?"]);
        if (!main10 && toneMapper != HdrToneMapper.None) args.AddRange(HdrToneMap.Bt709OutputTags);
    }

    /// <summary>fMP4 HLS via SOFTWARE libx264 re-encode + optional downscale.
    /// The CPU fallback for the quality-ladder when no GPU encoder is present.
    /// Software-decodes the source (so it handles any codec incl. HEVC 10-bit),
    /// scales with the CPU `scale` filter, and encodes H.264 8-bit (yuv420p) at
    /// the ladder bitrate. -bf 0 + IDR-per-segment matches the GPU paths' A/V
    /// sync. veryfast preset to give the best shot at real-time on a CPU; if the
    /// box still can't keep up, that's on the operator (don't pick a lower rung
    /// than the source). HDR is flattened to SDR (no tonemap) — fine for a
    /// downscaled rung on a small screen.</summary>
    private static void BuildFmp4SoftwareArgs(List<string> args, string fullPath, double seekSec,
        double audioOffsetSec, int startNumber, int targetHeight, int audioTrackIndex,
        string? externalAudioPath, EncodeRate rate, HdrToneMapper toneMapper = HdrToneMapper.None,
        string videoMap = "0:V:0?", string[]? audioArgs = null, bool deinterlace = false, SubtitleBurn? burn = null,
        bool videoOnly = false)
    {
        // Input #0 — video (software decode).
        if (seekSec > 0)
        {
            args.Add("-ss");
            args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
        }
        args.AddRange(new[] { "-hide_banner", "-loglevel", "warning", "-i", fullPath });

        // Input #1 — audio with -itsoffset (same A/V-sync trick as the GPU paths).
        // Points at the external dub file when one is selected.
        if (!videoOnly)
        {
            if (seekSec > 0)
            {
                args.Add("-ss");
                args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
            }
            args.Add("-itsoffset");
            args.Add(audioOffsetSec.ToString("F3", CultureInfo.InvariantCulture));
            args.Add("-i");
            args.Add(externalAudioPath ?? fullPath);
        }
        AddBurnInput(args, fullPath, seekSec, burn);

        if (startNumber > 0)
        {
            args.Add("-copyts");
        }
        var vf = targetHeight > 0 ? $"scale=-2:{targetHeight}" : "scale=trunc(iw/2)*2:trunc(ih/2)*2";
        // HDR: CPU tone mapping after the (cheaper, smaller) downscale.
        if (toneMapper != HdrToneMapper.None) vf += "," + HdrToneMap.TonemapxFilter;
        args.AddRange(VideoGraph(videoMap, deinterlace ? Deinterlacer.Cpu : null, burn, vf, seekSec, videoOnly));
        args.AddRange(new[]
        {
            "-c:v", "libx264",
            "-preset", "veryfast",
            "-profile:v", "main",
            "-pix_fmt", "yuv420p",    // 10-bit/HDR source → 8-bit SDR H.264
            "-bf",     "0",
            "-b:v",    rate.V,
            "-maxrate",rate.Max,
            "-bufsize",rate.Buf,
            "-force_key_frames", ForceKeyFramesExpr,
        });
        args.AddRange(videoOnly ? ["-an"] : audioArgs ?? DefaultAudioArgs);
        if (!videoOnly) args.AddRange(["-map", $"1:a:{audioTrackIndex}?"]);
        if (toneMapper != HdrToneMapper.None) args.AddRange(HdrToneMap.Bt709OutputTags);
    }

    /// <summary>fMP4 HLS with full stream-copy. Used for 10-bit HEVC HDR / DV
    /// where Vega 11 can't encode Main10. B-frames stay in the bitstream
    /// → first decoded sample's TFDT in fMP4 is the IDR's decode time but
    /// its display time is later, so audio reaches the user ~50ms before
    /// video. Compensate by shifting audio via -itsoffset on a separate
    /// input — same trick the VAAPI path uses. Without this knob the user
    /// has to rely on DLNA cast / mpv to avoid the wobble.</summary>
    private static void BuildFmp4StreamCopyArgs(List<string> args, string fullPath, double seekSec,
        int startNumber, string? videoCodec, double audioOffsetSec, int audioTrackIndex,
        string? externalAudioPath = null, string videoMap = "0:V:0?", string[]? audioArgs = null,
        DoviHandling dovi = DoviHandling.None, bool videoOnly = false)
    {
        // A second input is needed either to shift the source's own audio
        // (-itsoffset) OR to pull audio from an external dub file. The external
        // case forces dual-input regardless of offset.
        bool ext          = externalAudioPath is not null;
        bool useDualInput = !videoOnly && (audioOffsetSec != 0.0 || ext);

        // Input #0 — video (and audio when not using a second input)
        if (seekSec > 0)
        {
            args.Add("-ss");
            args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
        }
        args.AddRange(new[] { "-hide_banner", "-loglevel", "warning", "-i", fullPath });

        // Input #1 — audio with -itsoffset. The source file itself for a pure
        // sync nudge, or the external dub file when one is selected.
        if (useDualInput)
        {
            if (seekSec > 0)
            {
                args.Add("-ss");
                args.Add(seekSec.ToString("F3", CultureInfo.InvariantCulture));
            }
            args.Add("-itsoffset");
            args.Add(audioOffsetSec.ToString("F3", CultureInfo.InvariantCulture));
            args.Add("-i");
            args.Add(externalAudioPath ?? fullPath);
        }
        if (startNumber > 0)
        {
            args.Add("-copyts");
        }
        args.AddRange(new[]
        {
            "-map", videoMap,     // the probed main video, never a cover picture
            "-c:v", "copy",
        });
        if (!videoOnly) args.AddRange(["-map", useDualInput ? $"1:a:{audioTrackIndex}?" : $"0:a:{audioTrackIndex}?"]);
        args.AddRange(videoOnly ? ["-an"] : audioArgs ?? DefaultAudioArgs);
        // hvc1 tag for HEVC (Chrome / Edge refuse hev1 in fMP4), plus the Dolby
        // Vision treatment: dvh1 + dvcC for a DV client, the RPU strip for P7.
        args.AddRange(DolbyVision.CopyVideoArgs(dovi, videoCodec));
    }

}
