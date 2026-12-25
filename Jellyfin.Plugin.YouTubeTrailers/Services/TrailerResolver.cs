using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailers.Services;

/// <summary>
/// Resolves a YouTube video ID to an AVPlayer-native fMP4 HLS bundle via
/// yt-dlp (URL resolution) + ffmpeg (stream-copy remux). Uses a LIVE event
/// playlist: ffmpeg writes segments incrementally and the server serves
/// segment 0 the moment it exists, so time-to-first-frame is ~resolve + one
/// segment regardless of trailer length, and googlevideo's ~1x read throttle
/// stops mattering (AVPlayer consumes at 1x while ffmpeg stays ahead).
///
/// Every build is tracked as a <see cref="TrailerJob"/> from the instant it is
/// requested — through resolve, the concurrency queue, and the remux itself —
/// so the dashboard can show live progress and cancel work, and so a failure
/// lands in the diagnostics log with the phase and tool output that explain it.
/// </summary>
public sealed class TrailerResolver
{
    // YouTube IDs are exactly 11 chars of [A-Za-z0-9_-]. Validating up front
    // is both correctness and the injection guard for the shell-out below.
    // \z, not $: $ also matches before a trailing newline.
    private static readonly Regex VideoIdPattern = new(@"^[A-Za-z0-9_-]{11}\z", RegexOptions.Compiled);
    // What a build writes into its folder that a playlist can name, or that marks the folder
    // as ours (ffmpeg's temp_file flag adds ".tmp" while writing).
    private static readonly Regex OwnFilePattern = new(
        @"^(main\.m3u8|init\.mp4|seg\d+\.m4s|bundle\.json|build\.pid)(\.tmp)?\z", RegexOptions.Compiled);
    private const string InitName = "init.mp4";
    private const string PlaylistName = "main.m3u8";
    private const string SidecarName = "bundle.json";
    // Zero-byte file whose mtime is the bundle's last-played time. A separate
    // marker (rather than touching the playlist) keeps "built" and "last used"
    // independent in both the dashboard and the pruner.
    private const string AccessMarkerName = "accessed";
    private static readonly TimeSpan TouchThrottle = TimeSpan.FromHours(1);
    private const int MaxHistory = 100;

    private readonly ILogger<TrailerResolver> _logger;
    private readonly IApplicationPaths _appPaths;
    private readonly YtDlpManager _ytDlp;
    private readonly ToolRunner _tools;
    private readonly TrailerDiagnostics _diagnostics;

    private readonly TrailerState _state;
    private readonly object _jobsSync = new();
    private readonly ConcurrentDictionary<string, TrailerJob> _jobs = new();
    // Bundles whose files were checked against their playlist in this process (see IsIntact).
    private readonly ConcurrentDictionary<string, bool> _verified = new();
    // When a segment of a bundle was last sent to a player.
    private readonly ConcurrentDictionary<string, DateTime> _lastServed = new();
    private readonly ConcurrentDictionary<string, (double Tokens, DateTime At)> _requesters = new();
    private volatile bool _stopping;
    private readonly ConcurrentDictionary<string, DateTime> _lastTouch = new();
    // Short-lived record of builds that just ended without a bundle (failed or canceled).
    // A client already blocked in WaitForPlayableAsync has no other way to learn the build
    // went away: the job is evicted from _jobs, and not every ending leaves a block behind.
    private readonly ConcurrentDictionary<string, DateTime> _recentEnds = new();
    private static readonly TimeSpan EndSignalTtl = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Videos whose primary googlevideo edge delivered no data (watchdog kill),
    /// keyed to when the one fallback-edge rebuild was scheduled. Presence of a
    /// recent entry means (a) the next build for that id rewrites its URLs to
    /// the fallback host and (b) a second watchdog kill fails for real instead
    /// of looping. Cleared on a completed build; entries age out via the TTL.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _fallbackAttempts = new();

    private static readonly TimeSpan FallbackSignalTtl = TimeSpan.FromMinutes(10);
    // Bounded ring of finished builds so the dashboard can show what just
    // happened, not only what is happening right now.
    private readonly object _historySync = new();
    private readonly LinkedList<JobHistoryEntry> _history = new();
    private const int MaxPossibleBuilds = 16;
    private readonly BuildSlots _slots = new(4);
    private int _capacity;

    public TrailerResolver(
        ILogger<TrailerResolver> logger,
        IApplicationPaths appPaths,
        YtDlpManager ytDlp,
        ToolRunner tools,
        TrailerDiagnostics diagnostics,
        TrailerState state)
    {
        _state = state;
        _logger = logger;
        _appPaths = appPaths;
        _ytDlp = ytDlp;
        _tools = tools;
        _diagnostics = diagnostics;
        ApplyConcurrency();
        // A new yt-dlp can build what the old one couldn't: drop the negative
        // cache so those trailers are retried immediately, not after its TTL.
        _ytDlp.Updated += () =>
        {
            // Every block, but not a pause: a new yt-dlp does not end a bot check.
            var cleared = _state.ClearBlocks(Enum.GetValues<FailureClass>());
            _fallbackAttempts.Clear();
            DropRescuedBundles();
            if (cleared > 0)
            {
                _logger.LogInformation("[YouTubeTrailers] yt-dlp updated — cleared {Count} failed trailer(s) for retry", cleared);
            }
        };
        if (Plugin.Instance is not null)
        {
            // Resize the build pool the moment settings are saved, so changing
            // it doesn't require a server restart.
            Plugin.Instance.ConfigurationChanged += (_, _) =>
            {
                ApplyConcurrency();
                // A proxy, cookies or a new length limit can change these answers.
                _state.ClearBlocks(FailureClass.Gone, FailureClass.Restricted, FailureClass.TooLong, FailureClass.Live, FailureClass.Codec);
            };
        }
    }

    public static bool IsValidVideoId(string videoId) => VideoIdPattern.IsMatch(videoId);

    /// <summary>ffmpeg's AVERROR_HTTP_FORBIDDEN (FFERRTAG 0xF8,'4','0','3') as a process exit code.</summary>
    private const int AvErrorHttpForbidden = -858797304;

    public int MaxConcurrentBuilds =>
        Math.Clamp(Config?.MaxConcurrentBuilds ?? 4, 1, MaxPossibleBuilds);

    /// <summary>Applies the configured concurrency to the build slots; takes effect as running builds finish.</summary>
    private void ApplyConcurrency()
    {
        var target = MaxConcurrentBuilds;
        if (Interlocked.Exchange(ref _capacity, target) != target)
        {
            _slots.SetCapacity(target);
            _logger.LogInformation("[YouTubeTrailers] Build concurrency set to {Target}", target);
        }
    }

    private static PluginConfiguration? Config => Plugin.Instance?.Configuration;

    private static TimeSpan FailureTtl =>
        TimeSpan.FromMinutes(Math.Clamp(Config?.FailureCacheMinutes ?? 10, 0, 1440));

    private string CacheRoot
    {
        get
        {
            var cfg = Config;
            return cfg is not null && !string.IsNullOrWhiteSpace(cfg.CacheDirectory)
                ? cfg.CacheDirectory
                : Path.Combine(_appPaths.CachePath, "youtube-trailers");
        }
    }

    public string BundleDir(string videoId) => Path.Combine(CacheRoot, videoId);

    public string PlaylistPath(string videoId) => Path.Combine(BundleDir(videoId), PlaylistName);

    public string FilePath(string videoId, string fileName) => Path.Combine(BundleDir(videoId), fileName);

    // ---- Cache management (config page + daily prune task) ----------------

    /// <summary>
    /// Whether a folder is one of this plugin's bundles: named by a video ID and holding at
    /// least one file a build writes. The cache directory is an admin-chosen path that may
    /// hold other things, so nothing else is ever counted, listed or touched. Every release
    /// since 1.0.0.0 used this layout; the sidecar is optional (added in 1.2.0). Things other
    /// programs leave inside a bundle (.DS_Store, Thumbs.db, a Synology @eaDir folder) do
    /// not disown it, and are never deleted: see <see cref="RemoveBundle"/>.
    /// </summary>
    internal static bool IsOwnBundle(string dir)
    {
        var id = Path.GetFileName(dir);
        if (!IsValidVideoId(id) || IsLink(dir))
        {
            return false;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                // Media and pid files are ours by name. "bundle.json" is a name other software
                // uses too, so alone it only counts when it is our sidecar for this very folder.
                if (name.StartsWith(SidecarName, StringComparison.Ordinal))
                {
                    if (name == SidecarName && IsOwnSidecar(file, id)) { return true; }
                }
                else if (OwnFilePattern.IsMatch(name))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Our sidecar for this very video. Also one cut short because the server died while
    /// writing it (as 1.2.6.0 could leave it): ours always start with the id, and a file
    /// that stops before it holds nothing of anyone's. Otherwise that trailer could never be built again.
    /// </summary>
    private static bool IsOwnSidecar(string file, string videoId)
    {
        var text = File.ReadAllText(file).Trim('\0', ' ', '\r', '\n');
        var start = $"{{\"VideoId\":\"{videoId}\"";
        return text.StartsWith(start, StringComparison.Ordinal) || start.StartsWith(text, StringComparison.Ordinal);
    }

    /// <summary>A symbolic link or junction: never followed, so nothing outside the cache directory is ever touched through one.</summary>
    private static bool IsLink(string dir)
    {
        try
        {
            // Not the ReparsePoint attribute: ordinary folders that OneDrive syncs carry it too.
            return new DirectoryInfo(dir) is { Exists: true, LinkTarget: not null };
        }
        catch
        {
            return true; // unreadable: not ours to touch
        }
    }

    /// <summary>
    /// Removes a bundle: the files a build wrote, by name, and then the folder if that left
    /// it empty. Anything else in there was put by someone else and stays. True when none
    /// of our files remain.
    /// </summary>
    private bool RemoveBundle(string dir)
    {
        _verified.TryRemove(Path.GetFileName(dir), out _);
        try
        {
            // Decided before anything is deleted: nothing in a folder that is not ours goes.
            if (!Directory.Exists(dir) || !IsOwnBundle(dir))
            {
                return true;
            }
            var left = false;
            foreach (var file in Directory.EnumerateFiles(dir).ToList())
            {
                var name = Path.GetFileName(file);
                if (OwnFilePattern.IsMatch(name) || name == AccessMarkerName)
                {
                    try { File.Delete(file); } catch { left = true; }
                }
            }
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
            return !left;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[YouTubeTrailers] delete failed for {Dir}", dir);
            return false;
        }
    }

    private IEnumerable<string> OwnBundleDirs()
    {
        var root = CacheRoot;
        return Directory.Exists(root) ? Directory.EnumerateDirectories(root).Where(IsOwnBundle) : [];
    }

    /// <summary>Total cache size in bytes and the number of cached bundles.</summary>
    public (long Bytes, int Count) CacheStats()
    {
        long bytes = 0;
        var count = 0;
        foreach (var dir in OwnBundleDirs())
        {
            count++;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try { bytes += new FileInfo(file).Length; } catch { /* racing prune */ }
                }
            }
            catch { /* racing prune */ }
        }
        return (bytes, count);
    }

    /// <summary>
    /// One row per cached bundle for the dashboard's cache browser: size,
    /// segment count, whether the remux finished, and the YouTube title from
    /// the sidecar so the list is readable without cross-referencing IDs.
    /// </summary>
    public IReadOnlyList<BundleInfo> ListBundles()
    {
        var rows = new List<BundleInfo>();
        foreach (var dir in OwnBundleDirs())
        {
            var id = Path.GetFileName(dir);
            long bytes = 0;
            var segments = 0;
            var built = DateTime.MinValue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    var fi = new FileInfo(file);
                    bytes += fi.Length;
                    // The access marker is deliberately excluded from "built":
                    // serving a trailer touches it, and letting that bump the
                    // build time would make every played trailer look freshly
                    // built in the dashboard.
                    if (fi.Name.Equals(AccessMarkerName, StringComparison.Ordinal)) continue;
                    if (fi.LastWriteTimeUtc > built) built = fi.LastWriteTimeUtc;
                    if (fi.Name.EndsWith(".m4s", StringComparison.Ordinal)) segments++;
                }
            }
            catch (IOException) { /* racing prune */ }
            catch (UnauthorizedAccessException) { /* unreadable */ }

            var sidecar = ReadSidecar(dir);
            rows.Add(new BundleInfo(
                id,
                sidecar?.Title,
                bytes,
                segments,
                IsComplete(id),
                built,
                LastUsedUtc(dir, built),
                sidecar?.DurationSeconds,
                IsBuilding(id)));
        }
        return rows;
    }

    /// <summary>Deletes one cached bundle. Refuses while a build is writing into it.</summary>
    public bool DeleteBundle(string videoId)
    {
        if (!IsValidVideoId(videoId) || IsBuilding(videoId))
        {
            return false;
        }
        var dir = BundleDir(videoId);
        return IsOwnBundle(dir) && TryDeleteDir(dir);
    }

    /// <summary>Deletes every cached bundle except those with an active build.</summary>
    public int ClearCache()
    {
        var removed = 0;
        foreach (var dir in OwnBundleDirs().ToList())
        {
            var id = Path.GetFileName(dir);
            if (IsBuilding(id))
            {
                continue;
            }
            if (TryDeleteDir(dir)) { removed++; }
        }
        return removed;
    }

    /// <summary>
    /// Evicts bundles older than <paramref name="maxAgeDays"/> (by last write),
    /// then least-recently-used bundles until under <paramref name="maxBytes"/>.
    /// 0 disables the respective limit. Skips bundles with an active build.
    /// </summary>
    public int PruneCache(int maxAgeDays, long maxBytes)
    {
        var bundles = Evictable().Select(b => (b.Dir, b.Id, LastWrite: b.LastUsed, b.Size)).ToList();

        var removed = 0;
        var nowUtc = DateTime.UtcNow;

        // 1) Age-based eviction.
        if (maxAgeDays > 0)
        {
            var cutoff = nowUtc.AddDays(-maxAgeDays);
            for (var i = bundles.Count - 1; i >= 0; i--)
            {
                if (bundles[i].LastWrite < cutoff)
                {
                    if (TryDeleteDir(bundles[i].Dir)) { removed++; }
                    bundles.RemoveAt(i);
                }
            }
        }

        // 2) Size-cap eviction, least-recently-used first.
        if (maxBytes > 0)
        {
            var total = 0L;
            foreach (var b in bundles) total += b.Size;
            if (total > maxBytes)
            {
                foreach (var b in bundles.OrderBy(b => b.LastWrite))
                {
                    if (total <= maxBytes) break;
                    if (TryDeleteDir(b.Dir)) { removed++; total -= b.Size; }
                }
            }
        }
        return removed;
    }

    /// <summary>
    /// Installed yt-dlp version for the dashboard, or a sentence explaining why
    /// the probe failed. Never returns a bare "error": a stale binary, a
    /// wrong-arch download and a slow first start all look identical under that
    /// label but need completely different fixes.
    /// </summary>
    public async Task<string> YtDlpVersionAsync(CancellationToken ct)
    {
        var ytDlp = _ytDlp.Resolve();
        if (ytDlp is null)
        {
            return "not installed";
        }
        var probe = await ToolRunner
            .ProbeVersionAsync(ytDlp, ["--version"], TimeSpan.FromSeconds(30), ct)
            .ConfigureAwait(false);
        if (!probe.Ok)
        {
            _logger.LogWarning("[YouTubeTrailers] yt-dlp version probe failed: {Detail}", probe.Detail);
        }
        return probe.Version ?? probe.Detail;
    }

    /// <summary>
    /// Records that a bundle was just played, so age/LRU eviction reflects real
    /// usage. Throttled to once an hour per bundle — a single playback is dozens
    /// of segment requests and rewriting the marker for each would be pointless
    /// disk churn.
    /// </summary>
    public void TouchAccess(string videoId)
    {
        if (!IsValidVideoId(videoId))
        {
            return;
        }
        var now = DateTime.UtcNow;
        if (_lastTouch.TryGetValue(videoId, out var previous) && now - previous < TouchThrottle)
        {
            return;
        }
        _lastTouch[videoId] = now;
        try
        {
            var dir = BundleDir(videoId);
            if (!Directory.Exists(dir))
            {
                return;
            }
            var marker = Path.Combine(dir, AccessMarkerName);
            if (File.Exists(marker))
            {
                File.SetLastWriteTimeUtc(marker, now);
            }
            else
            {
                File.WriteAllBytes(marker, []);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[YouTubeTrailers] could not record access for {VideoId}", videoId);
        }
    }

    /// <summary>Last-played time from the access marker, falling back to build time for bundles that predate it.</summary>
    private static DateTime LastUsedUtc(string dir, DateTime built)
    {
        try
        {
            var marker = new FileInfo(Path.Combine(dir, AccessMarkerName));
            if (marker.Exists && marker.LastWriteTimeUtc > built)
            {
                return marker.LastWriteTimeUtc;
            }
        }
        catch { /* unreadable — fall back */ }
        return built;
    }

    public bool IsBuilding(string videoId) =>
        _jobs.TryGetValue(videoId, out var job) && !job.IsFinished;

    private bool TryDeleteDir(string dir) => RemoveBundle(dir);

    /// <summary>A bundle is fully cached once its playlist carries EXT-X-ENDLIST and every file it names is there.</summary>
    public bool IsComplete(string videoId) => HasEndList(videoId) && IsIntact(videoId);

    private bool HasEndList(string videoId)
    {
        var path = PlaylistPath(videoId);
        if (!File.Exists(path))
        {
            return false;
        }
        try
        {
            // Playlists are tiny (a few KB); a full read + substring scan for the
            // ENDLIST marker is cheaper than seeking the tail.
            return File.ReadAllText(path).Contains("#EXT-X-ENDLIST", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Whether every file the playlist names exists and is not empty. A finished playlist
    /// alone proves nothing: an interrupted delete, a restore or a full disk can leave it
    /// behind with segments missing, and such a bundle would be served (and fail) for ever.
    /// Checked against the playlist, not a stored count, so bundles from every earlier
    /// version pass. Remembered per process once it passes; a segment that then turns out
    /// to be missing drops the memory (<see cref="ReportMissing"/>).
    /// </summary>
    private bool IsIntact(string videoId)
    {
        if (_verified.ContainsKey(videoId))
        {
            return true;
        }
        try
        {
            var dir = BundleDir(videoId);
            // One directory listing instead of a stat per segment.
            var present = new DirectoryInfo(dir).EnumerateFiles()
                .Where(f => f.Length > 0).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var raw in File.ReadLines(PlaylistPath(videoId)))
            {
                var line = raw.Trim();
                string name;
                if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                {
                    var match = Regex.Match(line, "URI=\"([^\"?]+)");
                    if (!match.Success) { continue; }
                    name = match.Groups[1].Value;
                }
                else if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }
                else
                {
                    name = line;
                }
                if (!OwnFilePattern.IsMatch(name) || !present.Contains(name))
                {
                    return false;
                }
            }
            _verified[videoId] = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Drops the bundles that were only built thanks to the retry as another YouTube client.
    /// That client can offer far less than the usual one (360p in testing), which is right
    /// while the usual path is broken and wrong to keep for a month afterwards. Called when
    /// yt-dlp is updated, the event that normally ends such a break; they are rebuilt at
    /// full quality the next time they are asked for.
    /// </summary>
    internal int DropRescuedBundles()
    {
        // While lookups are paused nothing can be rebuilt, and a playable trailer beats a
        // better one that cannot be made. Remembered (also across a restart) and done once a
        // trailer has been looked up and built normally again.
        if (_state.Pause.Paused)
        {
            _state.DropRescuedPending = true;
            return 0;
        }
        _state.DropRescuedPending = false;
        var dropped = 0;
        foreach (var dir in OwnBundleDirs().ToList())
        {
            var id = Path.GetFileName(dir);
            if (ReadSidecar(dir)?.Rescued == true && !IsBuilding(id) && !ServedWithin(id, TimeSpan.FromMinutes(10))
                && TryDeleteDir(dir))
            {
                dropped++;
            }
        }
        if (dropped > 0)
        {
            _logger.LogInformation("[YouTubeTrailers] Dropped {Count} trailer(s) built at reduced quality during a YouTube-side break; they rebuild on their next request", dropped);
        }
        return dropped;
    }

    /// <summary>A file of a finished bundle was asked for and is not there: check the bundle again on its next request.</summary>
    public void ReportMissing(string videoId) => _verified.TryRemove(videoId, out _);

    /// <summary>Notes that a player was just sent part of this bundle.</summary>
    public void TouchServed(string videoId) => _lastServed[videoId] = DateTime.UtcNow;

    private bool ServedWithin(string videoId, TimeSpan window) =>
        _lastServed.TryGetValue(videoId, out var at) && DateTime.UtcNow - at < window;

    /// <summary>True once init + first segment + playlist exist — enough for AVPlayer to start.</summary>
    public bool IsPlayable(string videoId)
    {
        var dir = BundleDir(videoId);
        return File.Exists(Path.Combine(dir, PlaylistName))
            && File.Exists(Path.Combine(dir, InitName))
            && File.Exists(Path.Combine(dir, "seg0.m4s"));
    }

    // ---- Job inspection / control (dashboard) -----------------------------

    /// <summary>Live snapshot of every build currently resolving, queued, or remuxing.</summary>
    public IReadOnlyList<JobSnapshot> ActiveJobs() =>
        _jobs.Values.Where(j => !j.IsFinished).Select(Snapshot)
            .OrderBy(j => j.Phase == "building" ? 0 : j.Phase == "resolving" ? 1 : 2)
            .ThenBy(j => j.StartedUtc)
            .ToList();

    /// <summary>Most-recently-finished builds, newest first.</summary>
    public IReadOnlyList<JobHistoryEntry> History(int limit = 25)
    {
        lock (_historySync)
        {
            return _history.Take(Math.Clamp(limit, 1, MaxHistory)).ToList();
        }
    }

    /// <summary>Video IDs currently fast-failing, with the moment they become retryable again.</summary>
    public IReadOnlyList<NegativeCacheEntry> NegativeCache() =>
        _state.ActiveBlocks()
            .Select(kv => new NegativeCacheEntry(kv.Key, kv.Value.WhenUtc, kv.Value.UntilUtc, kv.Value.Reason))
            .OrderByDescending(e => e.FailedUtc)
            .ToList();

    /// <summary>
    /// Drops every block and ends a pause, so blocked videos are retried immediately. Also
    /// clears the fallback-edge markers: an admin retry means "start over from scratch".
    /// </summary>
    public int ClearNegativeCache()
    {
        _fallbackAttempts.Clear();
        return _state.ClearBlocks();
    }

    public bool ClearNegativeCache(string videoId)
    {
        _fallbackAttempts.TryRemove(videoId, out _);
        return _state.ClearBlock(videoId);
    }

    /// <summary>
    /// What a client or the dashboard should know about the plugin's ability to deliver new
    /// trailers right now. Cheap: no process is started and no cache walk is done.
    /// </summary>
    public HealthInfo Health()
    {
        if (_state.Pause is { Paused: true } pause)
        {
            return new HealthInfo("paused", "bot_check", pause.UntilUtc);
        }
        if (!_ytDlp.HasUsable)
        {
            return new HealthInfo("degraded", "no_ytdlp", null);
        }
        if (KnownFreeBytes() < ViewerMinFreeBytes)
        {
            return new HealthInfo("degraded", "disk_full", null);
        }
        return _state.BuildsFailing
            ? new HealthInfo("degraded", "builds_failing", null)
            : new HealthInfo("ready", null, null);
    }

    public TrailerState.CounterSnapshot Counters => _state.Counters;

    /// <summary>When new lookups resume, if YouTube is challenging this server right now.</summary>
    public DateTime? PausedUntilUtc => _state.Pause is { Paused: true } pause ? pause.UntilUtc : null;

    /// <summary>
    /// Cancels an in-flight build: kills ffmpeg (or aborts the resolve), drops
    /// the partial bundle, and records the job as canceled. A previously
    /// completed bundle for the same ID is untouched — cancel only ever throws
    /// away work that was still in progress.
    /// </summary>
    public bool TryCancel(string videoId)
    {
        if (!_jobs.TryGetValue(videoId, out var job) || job.IsFinished)
        {
            return false;
        }
        job.Canceled = true;
        try { job.Cts.Cancel(); } catch (ObjectDisposedException) { /* already torn down */ }
        var process = job.Process;
        if (process is not null)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }
        _logger.LogInformation("[YouTubeTrailers] Canceled build for {VideoId}", videoId);
        return true;
    }

    public int CancelAll()
    {
        var canceled = 0;
        foreach (var id in _jobs.Keys.ToList())
        {
            if (TryCancel(id)) canceled++;
        }
        return canceled;
    }

    private JobSnapshot Snapshot(TrailerJob job)
    {
        double? percent = null;
        if (job.DurationSeconds is > 0)
        {
            var seconds = Interlocked.Read(ref job.OutTimeUs) / 1_000_000d;
            percent = Math.Clamp(seconds / job.DurationSeconds.Value * 100d, 0, 100);
        }
        var (segments, bytes) = MeasureBundle(job.VideoId);
        return new JobSnapshot(
            job.VideoId,
            job.Label,
            job.Title,
            job.Source,
            job.Phase,
            job.StartedUtc,
            job.DurationSeconds,
            percent,
            job.Speed > 0 ? job.Speed : null,
            bytes,
            segments,
            IsPlayable(job.VideoId));
    }

    /// <summary>
    /// Segment count and bytes written so far, measured on disk.
    ///
    /// ffmpeg's <c>-progress</c> reports <c>total_size=N/A</c> for the HLS muxer
    /// (it tracks the primary output IO context, and HLS writes each segment to
    /// its own file), so the bundle directory is the only honest source for
    /// "how much has been produced". out_time and speed from -progress are still
    /// accurate and drive the percentage.
    /// </summary>
    private (int Segments, long Bytes) MeasureBundle(string videoId)
    {
        try
        {
            var dir = BundleDir(videoId);
            if (!Directory.Exists(dir))
            {
                return (0, 0);
            }
            var segments = 0;
            long bytes = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                if (file.EndsWith(".m4s", StringComparison.Ordinal))
                {
                    segments++;
                }
                try { bytes += new FileInfo(file).Length; } catch { /* mid-rename */ }
            }
            return (segments, bytes);
        }
        catch
        {
            return (0, 0);
        }
    }

    private void PushHistory(JobHistoryEntry entry)
    {
        lock (_historySync)
        {
            _history.AddFirst(entry);
            while (_history.Count > MaxHistory)
            {
                _history.RemoveLast();
            }
        }
    }

    // ---- Build pipeline ---------------------------------------------------

    /// <summary>
    /// Ensures a build for the video ID is running or already complete, and returns once
    /// ffmpeg has started (true) or the build could not start (false: blocked, paused,
    /// resolve failure, refused). Does NOT wait for playable output — call
    /// <see cref="WaitForPlayableAsync"/> for that.
    ///
    /// The build belongs to no request: every caller for one video shares one job, and a
    /// caller that goes away does not stop it. <paramref name="priority"/> (default: true for
    /// source "playback") puts the job in the viewers' lane, also when it is already queued.
    /// <paramref name="requester"/> is the user asking; one who starts builds faster than a
    /// person could keeps being served, only without priority.
    /// </summary>
    public async Task<bool> StartIfNeededAsync(
        string videoId,
        CancellationToken cancellationToken,
        string source = "playback",
        string? label = null,
        bool bypassNegativeCache = false,
        bool? priority = null,
        string? requester = null)
    {
        if (!IsValidVideoId(videoId))
        {
            _logger.LogWarning("[YouTubeTrailers] Rejected invalid video ID: {VideoId}", videoId);
            return false;
        }
        // A finished bundle is served as is. One with files missing is rebuilt below, but
        // not out from under a player that is in the middle of it.
        if (HasEndList(videoId) && (IsIntact(videoId) || ServedWithin(videoId, TimeSpan.FromSeconds(30))))
        {
            return true;
        }

        var cfg = Config;
        if (cfg is null || !cfg.Enabled || _stopping)
        {
            return false;
        }

        var playback = priority ?? source == "playback";
        TrailerJob job;
        var created = false;
        lock (_jobsSync)
        {
            if (_jobs.TryGetValue(videoId, out var existing) && !existing.IsFinished)
            {
                job = existing;
            }
            else
            {
                // A different yt-dlp than last time (updated by anyone) can answer differently.
                NoteYtDlpInUse();
                // Blocks and pauses stop NEW work only, and answer at once so the client moves
                // on to its next candidate. The fallback-edge rebuild bypasses the block its
                // own triggering failure just wrote.
                if (_state.Pause.Paused || (!bypassNegativeCache && _state.TryGetBlock(videoId, out _)))
                {
                    return false;
                }
                if (requester is not null && !TakeBuildToken(requester))
                {
                    if (!playback && _slots.Waiting >= MaxWaitingForAbusers)
                    {
                        _logger.LogWarning("[YouTubeTrailers] {Requester} is requesting trailers faster than the server builds them; ignoring a prewarm", requester);
                        return false;
                    }
                    playback = false;
                }
                job = new TrailerJob(videoId, source, label, _slots.Enqueue(playback));
                _jobs[videoId] = job;
                _recentEnds.TryRemove(videoId, out _); // a fresh attempt supersedes an earlier ending
                created = true;
            }
        }

        if (created)
        {
            _ = Task.Run(() => RunJobAsync(job, cfg));
        }
        else
        {
            // Adopt a better label if this caller has one (a library-add knows the movie
            // title; a raw playback request does not), and a viewer's priority.
            job.Label ??= label;
            if (playback)
            {
                _slots.Promote(job.Ticket);
            }
        }

        try
        {
            return await job.Started.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void NoteYtDlpInUse()
    {
        string? fingerprint = null;
        try
        {
            // A stand-in copy (see YtDlpManager.Resolve) is not "a different yt-dlp": noting it
            // would drop every block now and again when the real one is back.
            if (_ytDlp.Resolve() is { } path && !_ytDlp.IsStandIn(path))
            {
                var file = new FileInfo(path);
                fingerprint = $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            }
        }
        catch { /* unreadable: no opinion */ }
        var dropped = _state.NoteYtDlp(fingerprint);
        if (dropped > 0)
        {
            _fallbackAttempts.Clear();
            _logger.LogInformation("[YouTubeTrailers] yt-dlp changed — cleared {Count} failed trailer(s) for retry", dropped);
        }
    }

    private const int MaxWaitingForAbusers = 50;
    private const double RequesterBurst = 40;
    private const double RequesterPerSecond = 0.5;

    /// <summary>
    /// A token bucket per user: 40 new builds at once, 30 a minute after that. Browsing a hero
    /// carousel as fast as the apps allow stays far below it.
    /// </summary>
    private bool TakeBuildToken(string requester)
    {
        var now = DateTime.UtcNow;
        var allowed = false;
        _requesters.AddOrUpdate(
            requester,
            _ => { allowed = true; return (RequesterBurst - 1, now); },
            (_, bucket) =>
            {
                var tokens = Math.Min(RequesterBurst, bucket.Tokens + ((now - bucket.At).TotalSeconds * RequesterPerSecond));
                allowed = tokens >= 1;
                return (allowed ? tokens - 1 : tokens, now);
            });
        return allowed;
    }

    /// <summary>One build from queue to a running ffmpeg. Holds a build slot for the resolve as well, so slots bound yt-dlp too.</summary>
    private async Task RunJobAsync(TrailerJob job, PluginConfiguration cfg)
    {
        var videoId = job.VideoId;
        var handedToMonitor = false;
        try
        {
            await _slots.WaitAsync(job.Ticket, job.Cts.Token).ConfigureAwait(false);
            // A pause that began while this build waited: no lookup, and nothing held against the video.
            if (_state.Pause.Paused)
            {
                CancelJob(job, "Not started: new lookups are paused while YouTube is challenging this server.");
                return;
            }
            if (!MakeRoom(job))
            {
                return;
            }

            job.Phase = JobPhases.Resolving;
            var afterPause = _state.DropRescuedPending; // only ever set during a pause, and that one is over
            var resolved = await _tools.ResolveVideoAsync(videoId, job.Cts.Token).ConfigureAwait(false);
            var failure = resolved.Ok ? FailureClass.Other : FailureClassifier.Classify(resolved.Stderr, resolved.TimedOut);
            job.ShowsRecovery = afterPause && resolved.Ok;
            if (!resolved.Ok && failure is FailureClass.Extractor or FailureClass.Gone && ToolRunner.CanTryAlternateClient)
            {
                if (_state.Pause.Paused)
                {
                    // Half a lookup says nothing about the video: no block, as for a queued build.
                    CancelJob(job, "Stopped: new lookups are paused while YouTube is challenging this server.");
                    return;
                }
                // What a YouTube-side change looks like, and "Video unavailable" can be one too
                // (a retired client is told the video does not exist). One more try as a
                // different YouTube client, which often still works until yt-dlp catches up.
                // A really dead link costs one extra lookup, and its block then grows.
                var retry = await _tools.ResolveVideoAsync(videoId, job.Cts.Token, alternateClient: true).ConfigureAwait(false);
                if (retry.Ok)
                {
                    _logger.LogInformation("[YouTubeTrailers] {VideoId}: resolved with the alternate YouTube client after: {Error}",
                        videoId, ToolRunner.TailLines(resolved.Stderr, 1));
                    _state.RecordRetryRecovery();
                    job.Rescued = true;
                    // Still a sign that the default path is broken.
                    _ytDlp.ReportStaleSignal("yt-dlp resolve failures");
                    resolved = retry;
                }
                else if (failure == FailureClass.Extractor
                    && FailureClassifier.Classify(retry.Stderr, retry.TimedOut) == FailureClass.BotCheck)
                {
                    // The retry ran into a challenge. For a video that was "unavailable" the
                    // first answer stands: a second, unusual request being challenged says
                    // little about this server.
                    resolved = retry;
                    failure = FailureClass.BotCheck;
                }
            }
            if (!resolved.Ok)
            {
                var reason = resolved.TimedOut
                    ? "yt-dlp timed out (30s) — this server can't reach YouTube, or a configured proxy is unreachable."
                    : resolved.Urls.Length == 0
                        ? "yt-dlp resolved no stream URLs (video unavailable/geo-blocked, or no format matched the selector)."
                        : $"yt-dlp returned {resolved.Urls.Length} URLs; expected 1 or 2.";
                FailJob(job, JobPhases.Resolving, reason, resolved.Exit,
                    ToolRunner.TailLines(resolved.Stderr), resolved.Command, failure,
                    rateLimited: failure == FailureClass.BotCheck && FailureClassifier.IsRateLimit(resolved.Stderr));
                // A stale yt-dlp fails in many shapes, so unrecognised failures, "video
                // unavailable" and bot checks count too, as they always did (an outdated
                // client is one thing YouTube challenges); a region block or a dead network
                // do not. A false alarm costs one version check an hour.
                if (failure is FailureClass.Extractor or FailureClass.Other or FailureClass.Gone or FailureClass.BotCheck)
                {
                    _ytDlp.ReportStaleSignal("yt-dlp resolve failures");
                }
                return;
            }

            job.Title = resolved.Title;
            job.DurationSeconds = resolved.DurationSeconds;
            if (Refusal(resolved, cfg) is { } refusal)
            {
                FailJob(job, JobPhases.Resolving, refusal.Reason, null, string.Empty, resolved.Command, refusal.Class);
                return;
            }

            handedToMonitor = await StartRemuxAsync(job, resolved, cfg).ConfigureAwait(false);
            job.Started.TrySetResult(handedToMonitor);
        }
        catch (OperationCanceledException)
        {
            CancelJob(job, job.Canceled ? "Canceled by an administrator." : "Canceled before the build started.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[YouTubeTrailers] build failed to start for {VideoId}", videoId);
            FailJob(job, job.Phase, ex.Message, null, string.Empty, string.Empty, FailureClass.Other);
        }
        finally
        {
            job.Started.TrySetResult(false);
            if (!handedToMonitor)
            {
                _slots.Release(job.Ticket);
                try { job.Cts.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>Why a resolved video is not built, if it is not: live, too long, or in codecs Apple players can't take from a stream copy.</summary>
    internal static (FailureClass Class, string Reason)? Refusal(ToolRunner.ResolvedVideo resolved, PluginConfiguration cfg)
    {
        if (resolved.LiveStatus is "is_live" or "is_upcoming" or "post_live")
        {
            return (FailureClass.Live, "This is a live stream or a premiere that has not finished processing, not a trailer file.");
        }
        var limit = Math.Max(0, cfg.MaxDurationMinutes) * 60;
        if (limit > 0 && resolved.DurationSeconds > limit)
        {
            return (FailureClass.TooLong,
                $"The video is {resolved.DurationSeconds.Value / 60:0} minutes long; the limit is {cfg.MaxDurationMinutes} (Maximum trailer length).");
        }
        // Only where the plugin chose the formats. An admin who wrote a selector asking for
        // other codecs gets what they asked for, as before.
        if (cfg.QualityPreset?.Trim().Equals("custom", StringComparison.OrdinalIgnoreCase) == true
            && !string.IsNullOrWhiteSpace(cfg.FormatSelector))
        {
            return null;
        }
        string[] unplayable = ["vp9", "vp09", "vp8", "av01", "opus", "vorbis"];
        foreach (var codec in new[] { resolved.VideoCodec, resolved.AudioCodec })
        {
            if (codec is not null && unplayable.Any(u => codec.StartsWith(u, StringComparison.OrdinalIgnoreCase)))
            {
                return (FailureClass.Codec,
                    $"YouTube offered this video only as {codec}, which Apple players can't play from a stream copy. If a custom format selector is set, make it prefer avc1 + mp4a.");
            }
        }
        return null;
    }

    // Low on purpose. The cache often shares a volume that other software keeps nearly full
    // for its own reasons; that must neither stop trailers nor make this plugin throw away
    // its cache. These only keep a build from running a drive to zero.
    private const long BackgroundMinFreeBytes = 150L * 1024 * 1024;
    private const long ViewerMinFreeBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Checks the cache drive before a build. Background work is put off under 150 MB free.
    /// A trailer someone is opening is built down to 50 MB; below that, the least recently
    /// used bundles are dropped until a trailer's worth of room exists, and no more. A drive
    /// that reports nothing, or zero (some network and overlay file systems do), is unknown,
    /// not full.
    /// </summary>
    private bool MakeRoom(TrailerJob job)
    {
        var free = KnownFreeBytes();
        if (free is null || free >= BackgroundMinFreeBytes)
        {
            return true;
        }
        if (job.Ticket.Playback)
        {
            if (free >= ViewerMinFreeBytes)
            {
                return true;
            }
            Evict(BackgroundMinFreeBytes - free.Value, job.VideoId);
            free = KnownFreeBytes();
            if (free is null || free >= ViewerMinFreeBytes)
            {
                return true;
            }
        }
        FailJob(job, JobPhases.Queued,
            $"Only {free.Value / (1024 * 1024)} MB free on the cache drive; not starting a build.",
            null, string.Empty, string.Empty, FailureClass.DiskFull);
        return false;
    }

    private long? KnownFreeBytes() => FreeBytes() is > 0 and var free ? free : null;

    /// <summary>Runs just before ffmpeg is started; lets a test act in that instant.</summary>
    internal Action<string>? BeforeStartHook { get; set; }

    /// <summary>Stands in for the drive query in tests.</summary>
    internal Func<long?>? FreeBytesProbe { get; set; }

    /// <summary>Free space on the cache drive, or null when it can't be read (then nothing is refused).</summary>
    public long? FreeBytes()
    {
        if (FreeBytesProbe is not null)
        {
            return FreeBytesProbe();
        }
        try
        {
            var root = CacheRoot;
            Directory.CreateDirectory(root);
            return new DriveInfo(Path.GetFullPath(root)).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Bundles that may be dropped now, least recently used first: not building, not sent to a player in the last ten minutes.</summary>
    private List<(string Dir, string Id, DateTime LastUsed, long Size)> Evictable()
    {
        var bundles = new List<(string Dir, string Id, DateTime LastUsed, long Size)>();
        foreach (var dir in OwnBundleDirs().ToList())
        {
            var id = Path.GetFileName(dir);
            if (IsBuilding(id) || ServedWithin(id, TimeSpan.FromMinutes(10)))
            {
                continue;
            }
            long size = 0;
            var built = DateTime.MinValue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var fi = new FileInfo(file);
                    size += fi.Length;
                    // Evict on last USE, not last build: the access marker is excluded from
                    // "built" and then preferred when it is newer.
                    if (fi.Name.Equals(AccessMarkerName, StringComparison.Ordinal)) continue;
                    if (fi.LastWriteTimeUtc > built) built = fi.LastWriteTimeUtc;
                }
            }
            catch { /* racing */ }
            bundles.Add((dir, id, LastUsedUtc(dir, built), size));
        }
        bundles.Sort((a, b) => a.LastUsed.CompareTo(b.LastUsed));
        return bundles;
    }

    private int Evict(long bytesToFree, string? keep = null)
    {
        var removed = 0;
        foreach (var b in Evictable())
        {
            if (bytesToFree <= 0) break;
            if (b.Id == keep) continue;
            if (TryDeleteDir(b.Dir)) { removed++; bytesToFree -= b.Size; }
        }
        return removed;
    }

    private static long CapBytes => (long)Math.Max(0, Config?.MaxCacheGigabytes ?? 0) * 1024 * 1024 * 1024;

    private (DateTime At, bool Near) _nearCap;

    /// <summary>
    /// Whether the cache is within a tenth of its size limit. The library sweep stops there,
    /// so it never evicts trailers only to fetch them again the next night. New media is
    /// still cached at the limit: the newest trailer simply replaces the least recently
    /// used one. Remembered for half a minute; it walks the cache.
    /// </summary>
    public bool CacheNearCap()
    {
        var cap = CapBytes;
        if (cap <= 0)
        {
            return false;
        }
        var memo = _nearCap;
        if (DateTime.UtcNow - memo.At < TimeSpan.FromSeconds(30))
        {
            return memo.Near;
        }
        var near = CacheStats().Bytes >= cap * 0.9;
        _nearCap = (DateTime.UtcNow, near);
        return near;
    }

    /// <summary>Keeps the cache under its size limit as it grows, not only at the nightly prune.</summary>
    private void EnforceCap(string justBuilt)
    {
        var cap = CapBytes;
        if (cap <= 0)
        {
            return;
        }
        var over = CacheStats().Bytes - cap;
        if (over > 0)
        {
            var removed = Evict(over, justBuilt);
            _logger.LogInformation("[YouTubeTrailers] Cache over its {Cap} GB limit: dropped {Removed} least recently used trailer(s)",
                Config?.MaxCacheGigabytes, removed);
        }
    }

    /// <summary>Waits until the bundle is playable (init+seg0+playlist) or the job dies.</summary>
    public async Task<bool> WaitForPlayableAsync(string videoId, CancellationToken cancellationToken)
    {
        var timeoutMs = Math.Clamp(Config?.ResolveTimeoutSeconds ?? 60, 10, 300) * 1000;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (IsPlayable(videoId))
            {
                return true;
            }
            if (_jobs.TryGetValue(videoId, out var job) && job.Failed)
            {
                return false;
            }
            // The monitor sets job.Failed then immediately EVICTS the job from
            // _jobs (so a retry starts fresh), so the check above is easily missed
            // — the client would then wait out the full timeout even though the
            // build (or the watchdog kill) already failed. The negative-cache
            // entry is written at the same instant and survives eviction, so treat
            // it as the authoritative "this build failed" signal. (This is what
            // makes the watchdog's kill actually reach the client.)
            if (_state.TryGetBlock(videoId, out _))
            {
                return false;
            }
            // A build that ended without leaving a block (canceled, or failed in a class
            // that has none) must reach the client immediately too.
            if (_recentEnds.TryGetValue(videoId, out var endedAt))
            {
                if (DateTime.UtcNow - endedAt < EndSignalTtl)
                {
                    return false;
                }
                _recentEnds.TryRemove(videoId, out _);
            }
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
        return IsPlayable(videoId);
    }

    /// <summary>
    /// Waits (bounded) until the bundle is fully remuxed (ENDLIST) or the job
    /// dies. Used by the full-screen client path so AVKit loads a finite VOD
    /// playlist (a real scrubber) instead of the live-stream UI. On timeout the
    /// caller falls back to the still-live playlist, so a slow remux never blocks
    /// playback for long.
    /// </summary>
    public async Task<bool> WaitForCompleteAsync(string videoId, CancellationToken cancellationToken)
    {
        // Full-screen (?complete=1) grace: serve the finite VOD playlist if the
        // remux is already done (warm/prewarmed → real scrubber, zero wait),
        // otherwise start live almost immediately. Kept tiny so it never adds
        // meaningful startup latency.
        var capMs = Math.Clamp(Config?.CompleteWaitSeconds ?? 3, 0, 60) * 1000;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < capMs)
        {
            if (IsComplete(videoId))
            {
                return true;
            }
            if (_jobs.TryGetValue(videoId, out var job) && job.Failed)
            {
                return false;
            }
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
        return IsComplete(videoId);
    }

    /// <summary>
    /// Waits (bounded) until a still-building trailer is safe to start from the
    /// beginning: playing it can't overtake the build before the end
    /// (<see cref="IsSafeToStart"/>). Returns true when finished or safe; false when the
    /// wait ran out, the job died, or the job is gone (the caller serves what exists).
    /// </summary>
    public async Task<bool> WaitForSafeStartAsync(string videoId, int? requestedSeconds, CancellationToken cancellationToken)
    {
        var capMs = Math.Clamp(requestedSeconds ?? Config?.SafeStartWaitSeconds ?? 15, 0, 60) * 1000;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (IsComplete(videoId))
            {
                return true;
            }
            if (!_jobs.TryGetValue(videoId, out var job) || job.Failed || job.IsFinished)
            {
                return IsComplete(videoId);
            }
            var built = Interlocked.Read(ref job.OutTimeUs) / 1_000_000d;
            var elapsed = job.BuildStartedUtc is { } started ? (DateTime.UtcNow - started).TotalSeconds : 0;
            if (IsSafeToStart(built, job.DurationSeconds, elapsed))
            {
                _logger.LogInformation("[YouTubeTrailers] Safe to start {VideoId} after {Waited}ms (built {Built:F1}s of {Duration}s in {Elapsed:F1}s)",
                    videoId, sw.ElapsedMilliseconds, built, job.DurationSeconds?.ToString("F1", CultureInfo.InvariantCulture) ?? "?", elapsed);
                return true;
            }
            if (sw.ElapsedMilliseconds >= capMs)
            {
                _logger.LogInformation("[YouTubeTrailers] Not yet safe to start {VideoId} after {Waited}ms (built {Built:F1}s of {Duration}s in {Elapsed:F1}s); serving the live playlist",
                    videoId, sw.ElapsedMilliseconds, built, job.DurationSeconds?.ToString("F1", CultureInfo.InvariantCulture) ?? "?", elapsed);
                return false;
            }
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether playback from 0 at real-time speed stays at least a margin behind a build
    /// that has <paramref name="built"/> of <paramref name="duration"/> seconds after
    /// <paramref name="elapsed"/> seconds. The build rate is the average so far, discounted
    /// for jitter. A build at least as fast as playback only needs the margin built; a
    /// slower one must finish before playback reaches its last margin. Unknown length:
    /// only a build clearly faster than real time is safe.
    /// </summary>
    internal static bool IsSafeToStart(double built, double? duration, double elapsed)
    {
        const double margin = 4, discount = 0.85, settle = 3;
        if (elapsed < settle || built < margin)
        {
            return false;
        }
        var rate = built / elapsed * discount;
        if (duration is not > 0)
        {
            return rate >= 1.2;
        }
        if (built >= duration.Value - 0.5 || rate >= 1)
        {
            return true;
        }
        // Gap between the build and playback shrinks at (1 - rate): the build must
        // reach the end while playback is still a margin short of it.
        return (duration.Value - built) / rate <= duration.Value - margin;
    }

    /// <summary>
    /// A still-live (EVENT) playlist starts players at its live edge, skipping the
    /// trailer's opening seconds. EXT-X-START pins the start to the beginning (RFC 8216
    /// §4.3.5.2). Finished playlists are VOD and already start at 0.
    /// </summary>
    public static string PinStartToBeginning(string playlist)
    {
        if (playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal)
            || playlist.Contains("#EXT-X-START", StringComparison.Ordinal)
            || !playlist.StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            return playlist;
        }
        var newline = playlist.IndexOf('\n');
        return newline < 0
            ? playlist + "\n#EXT-X-START:TIME-OFFSET=0,PRECISE=YES\n"
            : playlist.Insert(newline + 1, "#EXT-X-START:TIME-OFFSET=0,PRECISE=YES\n");
    }

    /// <summary>
    /// Once the bundle is finished (ENDLIST present), marks the playlist VOD
    /// instead of EVENT so AVKit renders a normal seek bar rather than the
    /// live-stream UI (red "LIVE" badge + wall-clock). No-op while still live.
    /// </summary>
    public static string FinalizePlaylistType(string playlist)
    {
        if (!playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
        {
            return playlist;
        }
        return playlist.Replace(
            "#EXT-X-PLAYLIST-TYPE:EVENT", "#EXT-X-PLAYLIST-TYPE:VOD", StringComparison.Ordinal);
    }

    /// <summary>
    /// Waits for a specific segment/init file to appear while its job is still
    /// producing output — covers AVPlayer requesting segN before ffmpeg has
    /// written it. Returns false if the job dies or the wait times out.
    /// </summary>
    public async Task<bool> WaitForFileAsync(string videoId, string fileName, CancellationToken cancellationToken)
    {
        var path = FilePath(videoId, fileName);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 20_000)
        {
            if (File.Exists(path))
            {
                return true;
            }
            // If the job is gone/complete and the file still isn't here, it never will be.
            var jobActive = _jobs.TryGetValue(videoId, out var job) && !job.Failed && !job.IsFinished;
            if (!jobActive)
            {
                return File.Exists(path);
            }
            await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        }
        return File.Exists(path);
    }

    /// <summary>
    /// Spawns ffmpeg writing a live event-playlist HLS bundle into the video's
    /// dir and returns as soon as the process is running; the job's RunTask
    /// completes when ffmpeg exits. The bundle is built in place; IsComplete
    /// (ENDLIST) is the authoritative "fully cached" signal.
    /// </summary>
    private async Task<bool> StartRemuxAsync(
        TrailerJob job, ToolRunner.ResolvedVideo resolved, PluginConfiguration cfg)
    {
        var videoId = job.VideoId;
        var urls = resolved.Urls;

        // A recent watchdog kill flagged this video's primary CDN edge as dead
        // (see the fallback comment in the build monitor). Rewrite THIS build's
        // freshly resolved URLs to googlevideo's advertised fallback host —
        // fresh signature and expiry, different edge cluster, DNS-verified
        // before ffmpeg ever sees it.
        if (RecentFallbackAttempt(videoId))
        {
            var originals = urls;
            if (await RewriteToFallbackHostAsync(urls).ConfigureAwait(false) is { } fallbackUrls)
            {
                urls = fallbackUrls;
                // Log the hosts that actually CHANGED — an operator confirms
                // the feature by this line, so it must never name a host that
                // is still the primary.
                var swapped = fallbackUrls
                    .Where((u, idx) => !string.Equals(u, originals[idx], StringComparison.Ordinal))
                    .Select(u => new Uri(u).Host)
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                _logger.LogInformation("[YouTubeTrailers] {VideoId}: building via fallback CDN edge {Hosts}",
                    videoId, string.Join(", ", swapped));
            }
            else
            {
                _logger.LogWarning(
                    "[YouTubeTrailers] {VideoId}: no resolvable fallback CDN host — building via the primary edge",
                    videoId);
            }
        }

        var ffmpeg = _tools.ResolveFfmpeg();
        if (ffmpeg is null)
        {
            FailJob(job, JobPhases.Building,
                $"No usable ffmpeg (configured='{cfg.FfmpegPath}', Jellyfin encoder='{_tools.EncoderPath}').",
                null, string.Empty, string.Empty, FailureClass.Other);
            return false;
        }

        var dir = BundleDir(videoId);
        // Wipe any stale/partial bundle from a previous crashed run, start clean. Never a
        // folder that merely shares the name: the cache directory may hold other things.
        // A build only ever writes its own file names, so a folder holding someone else's
        // leftovers (@eaDir, .DS_Store) can be built into. Not through a link, and not over a
        // bundle.json that is not ours.
        if (Directory.Exists(dir) && !IsOwnBundle(dir)
            && (IsLink(dir) || File.Exists(Path.Combine(dir, SidecarName))))
        {
            FailJob(job, JobPhases.Building,
                $"The cache directory already has a folder named {videoId} that this plugin did not create; leaving it alone.",
                null, string.Empty, string.Empty, FailureClass.Other);
            return false;
        }
        // Our files only: another program's folder inside the bundle stays where it is.
        RemoveBundle(dir);
        Directory.CreateDirectory(dir);

        WriteSidecar(dir, new BundleSidecar(videoId, job.Title, job.DurationSeconds, DateTime.UtcNow, job.Label, job.Source, job.Rescued));

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = dir,
        };
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        // Machine-readable progress on stdout (out_time_us / total_size / speed)
        // is what drives the dashboard's live percentage. -nostats suppresses the
        // human stats line so stderr stays pure error output for the failure log.
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add("-progress");
        psi.ArgumentList.Add("pipe:1");
        psi.ArgumentList.Add("-y");
        var ranged = await SupportsRangedRequestsAsync(ffmpeg).ConfigureAwait(false);
        foreach (var url in urls)
        {
            // YouTube throttles one long request to about playback speed (a 135 s
            // trailer took 72 s to fetch, so builds ran at ~0.8x and playback caught
            // up); byte-range requests are served at full speed (the same trailer in
            // 3 s), which is what yt-dlp's own --http-chunk-size does. Only where this
            // ffmpeg's http protocol has the options (FFmpeg 7.1+).
            if (ranged)
            {
                psi.ArgumentList.Add("-request_size");
                psi.ArgumentList.Add("10485760");
                psi.ArgumentList.Add("-multiple_requests");
                psi.ArgumentList.Add("1");
            }
            // Resilience for servers with a flaky/slow path to googlevideo
            // (connection timeouts surface as ffmpeg ETIMEDOUT, e.g. -138 on
            // Windows): reconnect on network errors and mid-stream drops instead
            // of failing the whole build. These are input options — must precede
            // the matching -i. Harmless on a healthy network (no reconnects fire).
            psi.ArgumentList.Add("-reconnect");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_on_network_error");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_streamed");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_delay_max");
            psi.ArgumentList.Add("5");
            // Optional bandwidth cap, expressed as a multiple of realtime. This
            // belongs on ffmpeg, not yt-dlp: ffmpeg performs the actual download
            // (yt-dlp only resolves the URL), so yt-dlp's --limit-rate would have
            // no effect at all. Refuse anything below 1x — the build would then
            // fall behind playback and the no-segment watchdog would kill it.
            if (cfg.BuildSpeedLimit >= 1)
            {
                psi.ArgumentList.Add("-readrate");
                psi.ArgumentList.Add(cfg.BuildSpeedLimit.ToString("0.##", CultureInfo.InvariantCulture));
            }
            // Proxy the ACTUAL fetch too (not just yt-dlp's resolution) — without
            // this, geo-blocked content resolves through the proxy but ffmpeg
            // still fetches direct and gets blocked.
            if (!string.IsNullOrWhiteSpace(cfg.Proxy))
            {
                psi.ArgumentList.Add("-http_proxy");
                psi.ArgumentList.Add(cfg.Proxy);
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(url);
        }
        if (urls.Length == 2)
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("1:a:0");
        }
        else
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0");
        }
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("hls");
        // 2s target (keyframe-bound with -c copy, so real segments track the
        // GOP): halves time-to-seg0 — the WaitForPlayableAsync gate — and lets
        // AVPlayer fill its startup buffer in finer increments, cutting ~2s off
        // a cold start versus 4s segments. The extra segment count is trivial.
        psi.ArgumentList.Add("-hls_time");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("-hls_playlist_type");
        psi.ArgumentList.Add("event");
        psi.ArgumentList.Add("-hls_segment_type");
        psi.ArgumentList.Add("fmp4");
        psi.ArgumentList.Add("-hls_fmp4_init_filename");
        psi.ArgumentList.Add(InitName);
        psi.ArgumentList.Add("-hls_segment_filename");
        psi.ArgumentList.Add("seg%d.m4s");
        // temp_file: ffmpeg writes seg.tmp then renames, so a partial segment is
        // never visible to a concurrent segment request.
        psi.ArgumentList.Add("-hls_flags");
        psi.ArgumentList.Add("independent_segments+temp_file");
        psi.ArgumentList.Add(PlaylistName);

        // Belt-and-suspenders proxy: some ffmpeg builds (notably Jellyfin's
        // Windows 7.x with schannel) ignore the -http_proxy *option* for HTTPS
        // but DO honor the proxy environment variables — set both casings so the
        // fetch is reliably routed regardless of build.
        if (!string.IsNullOrWhiteSpace(cfg.Proxy))
        {
            psi.Environment["http_proxy"] = cfg.Proxy;
            psi.Environment["https_proxy"] = cfg.Proxy;
            psi.Environment["HTTP_PROXY"] = cfg.Proxy;
            psi.Environment["HTTPS_PROXY"] = cfg.Proxy;
        }

        var command = ToolRunner.Describe(psi);
        job.Command = command;
        if (cfg.VerboseLogging)
        {
            _logger.LogInformation("[YouTubeTrailers] remux command for {VideoId}: {Command}", videoId, command);
        }

        job.Phase = JobPhases.Building;
        job.BuildStartedUtc = DateTime.UtcNow;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderr = new System.Text.StringBuilder();
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
        // -progress emits repeating key=value blocks; we only care about three
        // keys. Reading this stream is also mandatory now that stdout carries
        // data — an unread pipe would eventually block ffmpeg.
        process.OutputDataReceived += (_, e) => ApplyProgressLine(job, e.Data);
        job.Process = process;
        // Canceled, or the server is stopping, while this build waited or resolved: no ffmpeg.
        job.Cts.Token.ThrowIfCancellationRequested();
        BeforeStartHook?.Invoke(job.VideoId);
        // Before the start: the first progress line can arrive at once, and it re-arms a timer.
        ArmWatchdogs(job, process);

        try
        {
            process.Start();
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
        }
        catch (Exception ex)
        {
            job.DisposeWatchdogs();
            FailJob(job, JobPhases.Building, $"Failed to start ffmpeg: {ex.Message}", null, string.Empty, command, FailureClass.Other);
            return false;
        }

        WritePidFile(dir, process);
        // A cancel (or the server stopping) can land between the check above and the start;
        // nothing else would stop this ffmpeg then. The monitor below records it and frees the slot.
        if (job.Canceled || _stopping)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }

        // Monitor exit asynchronously — records the outcome and releases the slot.
        job.RunTask = Task.Run(async () =>
        {
            var scheduleFallbackRebuild = false;
            var completed = false;
            try
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
                var elapsedMs = (long)(DateTime.UtcNow - job.StartedUtc).TotalMilliseconds;

                if (job.Canceled)
                {
                    // A canceled build leaves a half-written bundle that would
                    // otherwise look like a legitimate partial cache entry.
                    TryDeleteDir(BundleDir(videoId));
                    CancelJob(job, job.Error ?? "Canceled by an administrator.");
                }
                else if (process.ExitCode != 0 || !IsComplete(videoId))
                {
                    var tail = ToolRunner.TailLines(stderr.ToString());
                    var reason = job.Stopped switch
                    {
                        StopReason.NoFirstSegment =>
                            $"No first segment within {NoSegmentTimeoutSeconds}s — build killed. The CDN edge accepted the "
                            + "connection but never delivered data.",
                        StopReason.Stalled =>
                            $"No new data for {StallTimeoutSeconds}s — build stopped. The source went quiet part-way through.",
                        StopReason.TooSlow =>
                            $"Still not finished after {elapsedMs / 60000} minutes — build stopped.",
                        _ => null,
                    } ?? (process.ExitCode != 0
                            ? $"ffmpeg exited {process.ExitCode} after {elapsedMs} ms."
                            : "ffmpeg exited 0 but the bundle is incomplete — the remux stopped early.");

                    // Dead-edge self-heal: one rebuild through googlevideo's
                    // advertised fallback cluster (see RewriteToFallbackHostAsync).
                    // Eligible whenever the build produced NOTHING playable —
                    // the watchdog kill (edge accepts TCP, sends no data) and a
                    // fast nonzero exit (edge refuses / 403s immediately) are
                    // the same network condition at different speeds, and the
                    // rebuild's fresh yt-dlp resolve renews signatures, which
                    // also heals stale-URL 403s.
                    //
                    // The job is FAILED FIRST, unconditionally: FailJob records
                    // the history row, the diagnostics entry (with the ffmpeg
                    // stderr evidence), and the negative-cache mark, so waiting
                    // clients fast-fail instead of parking, repeat requests
                    // 404 in microseconds while the rebuild runs, and the
                    // dashboard tells the truth. A successful rebuild clears
                    // the negative cache on completion. The rebuild itself is
                    // spawned from the finally block AFTER this job's eviction,
                    // so its re-entry can never race the corpse.
                    scheduleFallbackRebuild = !job.Canceled
                        && !IsPlayable(videoId)
                        && HasFallbackCandidate(urls)
                        && !RecentFallbackAttempt(videoId);
                    if (scheduleFallbackRebuild)
                    {
                        _fallbackAttempts[videoId] = DateTime.UtcNow;
                        reason += " Retrying once via the fallback CDN edge.";
                        _logger.LogWarning(
                            "[YouTubeTrailers] {VideoId}: build produced nothing playable — retrying once via the fallback edge",
                            videoId);
                    }
                    var refused = stderr.ToString().Contains("403 Forbidden", StringComparison.OrdinalIgnoreCase)
                        || process.ExitCode == AvErrorHttpForbidden;
                    FailJob(job, JobPhases.Building, reason, process.ExitCode, tail, command,
                        job.Stopped != StopReason.None ? FailureClass.Network
                        : refused ? FailureClass.Extractor
                        : FailureClassifier.Classify(tail) is FailureClass.Network ? FailureClass.Network : FailureClass.Other);
                    // googlevideo refusing the URLs yt-dlp resolved is the
                    // classic stale-yt-dlp symptom. Windows reports ffmpeg's
                    // AVERROR_HTTP_FORBIDDEN as the full exit code; POSIX
                    // truncates it, so stderr is the portable signal.
                    if (job.Stopped == StopReason.None && refused)
                    {
                        _ytDlp.ReportStaleSignal("HTTP 403 from YouTube");
                    }
                }
                else
                {
                    _state.RecordSuccess(videoId); // also clears any earlier block
                    _fallbackAttempts.TryRemove(videoId, out _);
                    job.Phase = JobPhases.Completed;
                    job.EndedUtc = DateTime.UtcNow;
                    var final = MeasureBundle(videoId);
                    PushHistory(new JobHistoryEntry(
                        videoId, job.Label, job.Title, job.Source, "completed",
                        job.StartedUtc, job.EndedUtc.Value, elapsedMs,
                        final.Bytes, final.Segments, null, null, null));
                    _logger.LogInformation(
                        "[YouTubeTrailers] Completed bundle for {VideoId} in {Ms}ms ({Mode})",
                        videoId, elapsedMs, urls.Length == 2 ? "adaptive" : "muxed");
                    completed = true;
                }
            }
            catch (Exception ex)
            {
                FailJob(job, JobPhases.Building, $"Build monitor failed: {ex.Message}", null, string.Empty, command, FailureClass.Other);
            }
            finally
            {
                job.DisposeWatchdogs();
                try { File.Delete(Path.Combine(dir, PidFileName)); } catch { /* gone with the folder */ }
                _slots.Release(job.Ticket);
                try { process.Dispose(); } catch { /* ignore */ }
                job.Process = null;
                try { job.Cts.Dispose(); } catch { /* ignore */ }
                // Evict ourselves so _jobs only ever holds in-flight builds.
                // KeyValuePair overload removes only if THIS job is still mapped
                // (a newer rebuild for the same id is left intact). Removing a
                // failed job is what lets the next request retry from scratch.
                _jobs.TryRemove(new KeyValuePair<string, TrailerJob>(videoId, job));

                // Fallback-edge rebuild, spawned strictly AFTER eviction so the
                // re-entry registers a fresh job (visible to the dashboard and
                // CancelAll from birth) instead of joining this one's corpse.
                // Bypasses the negative cache we just wrote — that entry exists
                // for WAITERS; the rebuild is the sanctioned retry.
                if (completed)
                {
                    // After the slot is free: this walks the cache.
                    if (job.ShowsRecovery) { _ = Task.Run(DropRescuedBundles); }
                    try { EnforceCap(videoId); }
                    catch (Exception ex) { _logger.LogDebug(ex, "[YouTubeTrailers] cache limit check failed"); }
                }
                if (scheduleFallbackRebuild && Config?.Enabled == true && !_state.Pause.Paused)
                {
                    var viewer = job.Ticket.Playback;
                    _ = Task.Run(() => StartIfNeededAsync(
                        videoId, CancellationToken.None, "fallback-edge",
                        job.Label ?? job.Title, bypassNegativeCache: true, priority: viewer));
                }
            }
        });

        _logger.LogInformation("[YouTubeTrailers] Started remux for {VideoId} ({Mode}) — {Label}",
            videoId, urls.Length == 2 ? "adaptive" : "muxed", job.Label ?? job.Title ?? "unlabelled");
        return true;
    }

    /// <summary>
    /// If no first segment appears within the configured window, the build is
    /// killed and negative-cached. A dead CDN edge makes ffmpeg's -reconnect
    /// retry forever, producing no segment and never exiting on its own — so the
    /// playable-wait would otherwise burn the full ResolveTimeoutSeconds.
    /// Killing early lets the client's fallback chain reach the next trailer fast.
    /// </summary>
    private static int NoSegmentTimeoutSeconds =>
        Math.Clamp(Config?.NoSegmentTimeoutSeconds ?? 20, 5, 120);

    private static int StallTimeoutSeconds =>
        Math.Clamp(Config?.StallTimeoutSeconds ?? 30, 10, 600);

    /// <summary>
    /// Three one-shot timers per build, none of them a poll:
    ///  * no first segment within the configured window (as before);
    ///  * no new data for <see cref="StallTimeoutSeconds"/> once data has flowed. Re-armed by
    ///    every progress line that moves forward, so a slow build is never stopped for being
    ///    slow, only one whose source has gone quiet (ffmpeg's reconnect would wait for ever);
    ///  * a ceiling far beyond any honest build: an hour, or six times the video's length.
    /// </summary>
    private void ArmWatchdogs(TrailerJob job, Process process)
    {
        void Stop(StopReason reason, string message)
        {
            try
            {
                if (job.Canceled || job.Stopped != StopReason.None || process.HasExited
                    || (reason == StopReason.NoFirstSegment && IsPlayable(job.VideoId)))
                {
                    return;
                }
                job.Stopped = reason;
                _logger.LogWarning("[YouTubeTrailers] {Message} for {VideoId} — stopping the build", message, job.VideoId);
                process.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
        }

        var stall = StallTimeoutSeconds;
        var ceiling = TimeSpan.FromSeconds(Math.Max(3600, (job.DurationSeconds ?? 0) * 6));
        job.StallMs = stall * 1000;
        job.FirstSegmentTimer = new Timer(
            _ => Stop(StopReason.NoFirstSegment, $"No segment within {NoSegmentTimeoutSeconds}s"),
            null, TimeSpan.FromSeconds(NoSegmentTimeoutSeconds), Timeout.InfiniteTimeSpan);
        job.StallTimer = new Timer(
            _ => Stop(StopReason.Stalled, $"No new data for {stall}s"), null, Timeout.Infinite, Timeout.Infinite);
        job.CeilingTimer = new Timer(
            _ => Stop(StopReason.TooSlow, $"Not finished after {ceiling.TotalMinutes:0} minutes"),
            null, ceiling, Timeout.InfiniteTimeSpan);
    }

    private const string PidFileName = "build.pid";

    /// <summary>
    /// Notes which ffmpeg is writing into a bundle and which server started it (process id and
    /// start time of each), so a later start can stop the ffmpeg if that server died first,
    /// and leave it alone if that server is another one, still running, sharing this cache.
    /// </summary>
    private static void WritePidFile(string dir, Process process)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            File.WriteAllText(Path.Combine(dir, PidFileName), string.Join('\n',
                process.Id.ToString(CultureInfo.InvariantCulture),
                process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                self.Id.ToString(CultureInfo.InvariantCulture),
                self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)));
        }
        catch { /* best effort */ }
    }

    /// <summary>The process with this id, if it is running and started when recorded (an id alone can be reused).</summary>
    private static Process? Find(string pidText, string startTicksText)
    {
        if (!int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
            || !long.TryParse(startTicksText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var startTicks))
        {
            return null;
        }
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            if (!process.HasExited && Math.Abs(process.StartTime.ToUniversalTime().Ticks - startTicks) < TimeSpan.TicksPerSecond * 2)
            {
                return process;
            }
        }
        catch { /* no such process, or not ours to inspect */ }
        process?.Dispose();
        return null;
    }

    /// <summary>
    /// Stops every build. Called when the server stops or restarts: Jellyfin restarts inside
    /// the same process, so ffmpeg children would otherwise live on under a new instance
    /// that does not know them.
    /// </summary>
    public void Shutdown()
    {
        _stopping = true;
        foreach (var id in _jobs.Keys.ToList())
        {
            TryCancel(id);
        }
        _state.Flush();
    }

    /// <summary>
    /// Start-up cleanup after a crash or a hard kill: stops ffmpeg processes an earlier
    /// server left writing into the cache, and removes the unfinished bundles they (or a
    /// clean shutdown) left behind. A pid alone can be reused by an unrelated process, so
    /// the recorded start time and the process name must match too.
    /// </summary>
    public void ReapStrays()
    {
        foreach (var dir in OwnBundleDirs().ToList())
        {
            var id = Path.GetFileName(dir);
            try
            {
                if (IsBuilding(id))
                {
                    continue;
                }
                var pidFile = Path.Combine(dir, PidFileName);
                if (File.Exists(pidFile))
                {
                    var parts = File.ReadAllText(pidFile).Split('\n');
                    // The server that started the build, when recorded. If it is another
                    // process and still running, the bundle is its business entirely.
                    if (parts.Length >= 4 && Find(parts[2], parts[3]) is { } owner)
                    {
                        using (owner)
                        {
                            if (owner.Id != Environment.ProcessId)
                            {
                                continue;
                            }
                        }
                    }
                    if (parts.Length >= 2 && Find(parts[0], parts[1]) is { } stray)
                    {
                        using (stray)
                        {
                            if (stray.ProcessName.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.LogWarning("[YouTubeTrailers] Stopping a leftover ffmpeg (pid {Pid}) from an earlier server run", stray.Id);
                                stray.Kill(entireProcessTree: true);
                                stray.WaitForExit(5000);
                            }
                        }
                    }
                }
                // Process ids say nothing across containers, so an unfinished bundle is only
                // removed once nothing has written to it for a while. A leftover that stays
                // is harmless: the next request for that trailer starts it afresh. Nobody asked
                // for this deletion, so common file names alone are not enough here.
                var sidecar = Path.Combine(dir, SidecarName);
                if (!File.Exists(pidFile) && !(File.Exists(sidecar) && IsOwnSidecar(sidecar, id)))
                {
                    continue;
                }
                lock (_jobsSync)
                {
                    if (!_jobs.ContainsKey(id) && !HasEndList(id) && !WrittenWithin(dir, TimeSpan.FromMinutes(2)))
                    {
                        RemoveBundle(dir);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[YouTubeTrailers] start-up cleanup skipped {Dir}", dir);
            }
        }
    }

    private static bool WrittenWithin(string dir, TimeSpan window)
    {
        var cutoff = DateTime.UtcNow - window;
        return new DirectoryInfo(dir).EnumerateFiles().Any(f => f.LastWriteTimeUtc > cutoff);
    }

    /// <summary>
    /// Consumes one line of ffmpeg's <c>-progress</c> stream. Only three keys
    /// matter: how far into the source we are, how much we've written, and how
    /// fast relative to realtime (a speed well under 1x on a stream copy means
    /// the CDN is throttling, which is exactly what an admin wants to see).
    /// </summary>
    private static void ApplyProgressLine(TrailerJob job, string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }
        var eq = line.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0)
        {
            return;
        }
        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim();
        switch (key)
        {
            // out_time_us and out_time_ms are BOTH microseconds in ffmpeg's
            // progress output (a long-standing naming bug); either is fine.
            case "out_time_us":
            case "out_time_ms":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                {
                    if (us > Interlocked.Exchange(ref job.OutTimeUs, us))
                    {
                        // Data is flowing: push the stall deadline out.
                        try { job.StallTimer?.Change(job.StallMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
                    }
                }
                break;
            case "frame":
                // Video frames written. out_time can run ahead with the faster of the two
                // inputs, so either one moving forward counts as data flowing.
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames)
                    && frames > Interlocked.Exchange(ref job.Frames, frames))
                {
                    try { job.StallTimer?.Change(job.StallMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
                }
                break;
            case "total_size":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) && size >= 0)
                {
                    Interlocked.Exchange(ref job.TotalBytes, size);
                }
                break;
            case "speed":
                var trimmed = value.TrimEnd('x');
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed))
                {
                    job.Speed = speed;
                }
                break;
        }
    }

    // ---- Terminal-state helpers ------------------------------------------

    private void FailJob(
        TrailerJob job, string phase, string reason, int? exitCode, string stderrTail, string command, FailureClass failureClass,
        bool rateLimited = false)
    {
        job.Failed = true;
        job.Phase = JobPhases.Failed;
        job.Error = reason;
        job.EndedUtc = DateTime.UtcNow;
        var elapsedMs = (long)(job.EndedUtc.Value - job.StartedUtc).TotalMilliseconds;

        _recentEnds[job.VideoId] = job.EndedUtc.Value;
        _state.RecordFailure(job.VideoId, failureClass, reason, FailureTtl, rateLimited);
        _diagnostics.RecordFailure(new TrailerFailure(
            job.VideoId, job.Label, phase, job.EndedUtc.Value, exitCode, reason, stderrTail, command, elapsedMs,
            failureClass.ToString()));
        var measured = MeasureBundle(job.VideoId);
        PushHistory(new JobHistoryEntry(
            job.VideoId, job.Label, job.Title, job.Source, "failed",
            job.StartedUtc, job.EndedUtc.Value, elapsedMs,
            measured.Bytes, measured.Segments, reason, stderrTail, command));

        // Jobs that die before ffmpeg starts never reach the exit monitor, so
        // evict here too; the monitor's own removal is a no-op in that case.
        _jobs.TryRemove(new KeyValuePair<string, TrailerJob>(job.VideoId, job));
        job.Started.TrySetResult(false);
    }

    private void CancelJob(TrailerJob job, string reason)
    {
        _recentEnds[job.VideoId] = DateTime.UtcNow;
        job.Canceled = true;
        job.Phase = JobPhases.Canceled;
        job.Error = reason;
        job.EndedUtc ??= DateTime.UtcNow;
        var elapsedMs = (long)(job.EndedUtc.Value - job.StartedUtc).TotalMilliseconds;
        var measured = MeasureBundle(job.VideoId);
        PushHistory(new JobHistoryEntry(
            job.VideoId, job.Label, job.Title, job.Source, "canceled",
            job.StartedUtc, job.EndedUtc.Value, elapsedMs,
            measured.Bytes, measured.Segments, reason, null, null));
        // A cancel is an explicit admin decision, not evidence the video is bad
        // — deliberately no block, so the next request retries.
        _jobs.TryRemove(new KeyValuePair<string, TrailerJob>(job.VideoId, job));
        job.Started.TrySetResult(false);
    }

    // ---- Bundle sidecar ---------------------------------------------------

    private void WriteSidecar(string dir, BundleSidecar sidecar)
    {
        try
        {
            // Whole or not at all, also when the server dies right here.
            var path = Path.Combine(dir, SidecarName);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(sidecar));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[YouTubeTrailers] could not write bundle sidecar in {Dir}", dir);
        }
    }

    private static BundleSidecar? ReadSidecar(string dir)
    {
        try
        {
            var path = Path.Combine(dir, SidecarName);
            return File.Exists(path) ? JsonSerializer.Deserialize<BundleSidecar>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    private bool RecentFallbackAttempt(string videoId)
    {
        if (!_fallbackAttempts.TryGetValue(videoId, out var when))
        {
            return false;
        }
        if (DateTime.UtcNow - when >= FallbackSignalTtl)
        {
            // Self-pruning: expired entries are dead weight (one per
            // ever-killed video for the process lifetime otherwise).
            _fallbackAttempts.TryRemove(new KeyValuePair<string, DateTime>(videoId, when));
            return false;
        }
        return true;
    }

    private static readonly ConcurrentDictionary<string, bool> RangedRequestSupport = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether this ffmpeg's http protocol accepts <c>-request_size</c> (byte-range
    /// requests), asked once per ffmpeg path from <c>-h protocol=http</c>. An ffmpeg
    /// without it would refuse the option and fail every build, so unknown means no.
    /// </summary>
    private async Task<bool> SupportsRangedRequestsAsync(string ffmpeg)
    {
        if (RangedRequestSupport.TryGetValue(ffmpeg, out var known))
        {
            return known;
        }
        try
        {
            var probe = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            probe.ArgumentList.Add("-hide_banner");
            probe.ArgumentList.Add("-h");
            probe.ArgumentList.Add("protocol=http");
            // The whole probe is bounded, reading included, and killed when it runs over: it
            // sits on a build's path. A probe that did not answer is asked again next time.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (_, output, error) = await ToolRunner.RunAsync(probe, timeout.Token).ConfigureAwait(false);
            var supported = output.Contains("request_size", StringComparison.Ordinal)
                || error.Contains("request_size", StringComparison.Ordinal);
            RangedRequestSupport[ffmpeg] = supported;
            _logger.LogInformation("[YouTubeTrailers] ffmpeg ranged requests {State} ({Path})", supported ? "enabled" : "unavailable", ffmpeg);
            return supported;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[YouTubeTrailers] Could not probe ffmpeg http options ({Path}): {Error}", ffmpeg, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Structural pre-check for the build monitor: true when at least one URL
    /// carries a distinct fallback cluster in its <c>mn=</c> parameter. Cheap
    /// and synchronous — the DNS-verified rewrite happens later, in
    /// <see cref="RewriteToFallbackHostAsync"/>.
    /// </summary>
    internal static bool HasFallbackCandidate(string[] urls)
    {
        foreach (var url in urls)
        {
            if (ParseGoogleVideoHost(url) is { } parsed && parsed.FallbackSn is not null)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Rewrites googlevideo URLs to their fallback CDN cluster (the second
    /// entry of the <c>mn=</c> parameter). The URL signature does not cover
    /// the host — that is how yt-dlp's own downloader legally rotates hosts on
    /// connection failure — so the swap is a pure transport change.
    ///
    /// Host construction is verified, not guessed: the prefix NUMBER differs
    /// per cluster (reusing the primary's produced <c>rr11---sn-hp57kn6y</c>,
    /// which does not exist in DNS — observed live). Candidates are the URL's
    /// own <c>fvip=</c> number, then host #1 (present on every cluster), and
    /// each candidate is DNS-resolved server-side BEFORE ffmpeg ever sees it.
    /// Returns null when no candidate resolves — callers then keep the primary
    /// and fail normally instead of burning the one retry on a phantom host.
    /// </summary>
    /// <remarks>
    /// All-or-nothing across the URL set, deliberately: rewriting only the
    /// video stream while the audio stream stays on a dead primary produces a
    /// mixed-cluster build that fails anyway — with a harder-to-read failure.
    /// If any URL that HAS a fallback candidate cannot get a resolvable host,
    /// the whole rewrite is abandoned and the build proceeds (and fails) on
    /// the primary, which the caller logs.
    /// </remarks>
    internal static async Task<string[]?> RewriteToFallbackHostAsync(string[] urls)
    {
        var result = new string[urls.Length];
        var changed = false;
        // Both streams of an adaptive build almost always share host and
        // cluster — memoize probes so identical candidates hit DNS once.
        var probeCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < urls.Length; i++)
        {
            result[i] = urls[i];
            if (ParseGoogleVideoHost(urls[i]) is not { } parsed || parsed.FallbackSn is null)
            {
                continue;
            }

            string? newHost = null;
            foreach (var number in parsed.PrefixCandidates)
            {
                var candidate = parsed.PrefixLetters + number + "---" + parsed.FallbackSn + ".googlevideo.com";
                if (!probeCache.TryGetValue(candidate, out var resolves))
                {
                    resolves = await HostResolvesAsync(candidate).ConfigureAwait(false);
                    probeCache[candidate] = resolves;
                }
                if (resolves)
                {
                    newHost = candidate;
                    break;
                }
            }
            if (newHost is null)
            {
                return null;
            }

            // Plain string swap of the host, NOT UriBuilder: rebuilding the
            // URI could re-encode the signed query and invalidate `sig`.
            result[i] = urls[i].Replace("://" + parsed.Host, "://" + newHost, StringComparison.OrdinalIgnoreCase);
            changed = true;
        }
        return changed ? result : null;
    }

    private readonly record struct GoogleVideoHostParts(
        string Host, string PrefixLetters, string? FallbackSn, string[] PrefixCandidates);

    /// <summary>
    /// Parses a googlevideo URL into the pieces the fallback rewrite needs.
    /// Host shape: <c>{letters}{number}---{sn-cluster}.googlevideo.com</c>
    /// (e.g. <c>rr11---sn-bvvbaxivnuxqjvhj5nu-hp56</c>). Returns null for
    /// anything that is not a well-formed googlevideo host.
    /// </summary>
    private static GoogleVideoHostParts? ParseGoogleVideoHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var sep = uri.Host.IndexOf("---", StringComparison.Ordinal);
        if (sep <= 0)
        {
            return null;
        }
        var prefix = uri.Host[..sep];
        var letterCount = 0;
        while (letterCount < prefix.Length && char.IsAsciiLetter(prefix[letterCount]))
        {
            letterCount++;
        }
        if (letterCount == 0)
        {
            return null;
        }
        var primarySn = uri.Host[(sep + 3)..uri.Host.IndexOf(".googlevideo.com", StringComparison.OrdinalIgnoreCase)];

        string? mn = null;
        string? fvip = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&'))
        {
            if (pair.StartsWith("mn=", StringComparison.Ordinal))
            {
                mn = Uri.UnescapeDataString(pair[3..]);
            }
            else if (pair.StartsWith("fvip=", StringComparison.Ordinal))
            {
                fvip = pair[5..];
            }
        }

        string? fallbackSn = null;
        if (mn is not null)
        {
            var hosts = mn.Split(',');
            if (hosts.Length >= 2 && !string.IsNullOrEmpty(hosts[1])
                && !string.Equals(hosts[1], primarySn, StringComparison.OrdinalIgnoreCase))
            {
                fallbackSn = hosts[1];
            }
        }

        var candidates = fvip is not null && fvip != "1" && fvip.Length <= 3
            ? new[] { fvip, "1" }
            : new[] { "1" };
        return new GoogleVideoHostParts(uri.Host, prefix[..letterCount], fallbackSn, candidates);
    }

    /// <summary>Bounded DNS probe — a host that does not resolve within 3s is treated as nonexistent.</summary>
    private static async Task<bool> HostResolvesAsync(string host)
    {
        try
        {
            // Real cancellation, not WhenAny-and-abandon: the timer dies with
            // the scope on fast success, and a timed-out lookup is cancelled
            // instead of left running with an unobserved exception.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var addresses = await System.Net.Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Rewrites init/segment URIs in a served playlist to carry the caller's auth token.</summary>
    public static string InjectAuth(string playlist, string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return playlist;
        }
        // `ApiKey` is read unconditionally by every supported server (10.8 -> 12);
        // legacy `api_key` is rejected on Jellyfin 12 once EnableLegacyAuthorization
        // is off, which the 12 upgrade migration forces. Segment requests carrying
        // the legacy name would 401 there and AVPlayer surfaces it as -1013.
        playlist = playlist.Replace($"URI=\"{InitName}\"", $"URI=\"{InitName}?ApiKey={token}\"", StringComparison.Ordinal);
        playlist = Regex.Replace(playlist, @"(?m)^(seg\d+\.m4s)$", $"$1?ApiKey={token}");
        return playlist;
    }

    /// <summary>Why the plugin itself stopped a build.</summary>
    public enum StopReason { None, NoFirstSegment, Stalled, TooSlow }

    /// <summary>Phase constants — also the strings the dashboard renders as badges.</summary>
    public static class JobPhases
    {
        public const string Resolving = "resolving";
        public const string Queued = "queued";
        public const string Building = "building";
        public const string Completed = "completed";
        public const string Failed = "failed";
        public const string Canceled = "canceled";
    }

    /// <summary>Mutable live state for one in-flight build.</summary>
    public sealed class TrailerJob
    {
        internal TrailerJob(string videoId, string source, string? label, BuildSlots.Ticket ticket)
        {
            Ticket = ticket;
            VideoId = videoId;
            Source = source;
            Label = label;
            StartedUtc = DateTime.UtcNow;
            RunTask = Task.CompletedTask;
            Cts = new CancellationTokenSource();
        }

        public string VideoId { get; }
        public string Source { get; }
        public DateTime StartedUtc { get; }
        public CancellationTokenSource Cts { get; }

        public string? Label { get; set; }
        public string? Title { get; set; }
        public double? DurationSeconds { get; set; }
        public string? Command { get; set; }
        public string? Error { get; set; }
        public DateTime? BuildStartedUtc { get; set; }
        public DateTime? EndedUtc { get; set; }
        public Process? Process { get; set; }
        public Task RunTask { get; set; }

        public volatile string Phase = JobPhases.Resolving;
        public volatile bool Failed;
        public volatile bool Canceled;
        public volatile StopReason Stopped;

        /// <summary>Resolved by the retry as another YouTube client, which may only offer a low resolution.</summary>
        public bool Rescued { get; set; }
        /// <summary>Looked up the normal way after a pause: if it also builds, reduced-quality bundles can go.</summary>
        public bool ShowsRecovery { get; set; }

        internal BuildSlots.Ticket Ticket { get; }

        /// <summary>Completes when ffmpeg has started (true) or the build ended before that (false).</summary>
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Timer? FirstSegmentTimer;
        internal Timer? StallTimer;
        internal Timer? CeilingTimer;
        internal int StallMs;

        internal void DisposeWatchdogs()
        {
            FirstSegmentTimer?.Dispose();
            StallTimer?.Dispose();
            CeilingTimer?.Dispose();
        }

        // Written by the progress reader thread, read by the dashboard poll —
        // Interlocked because long isn't atomic on 32-bit runtimes.
        public long OutTimeUs;
        public long Frames;
        public long TotalBytes;
        public double Speed;

        public bool IsFinished =>
            Phase is JobPhases.Completed or JobPhases.Failed or JobPhases.Canceled;
    }
}

/// <summary>ready, paused (YouTube is challenging this server) or degraded, with a reason code.</summary>
public sealed record HealthInfo(string State, string? Reason, DateTime? RetryAfterUtc);

/// <summary>Serializable view of a live build for the dashboard.</summary>
public sealed record JobSnapshot(
    string VideoId,
    string? Label,
    string? Title,
    string Source,
    string Phase,
    DateTime StartedUtc,
    double? DurationSeconds,
    double? Percent,
    double? Speed,
    long Bytes,
    int Segments,
    bool Playable);

/// <summary>A finished build, kept in a bounded ring for the "recent activity" list.</summary>
public sealed record JobHistoryEntry(
    string VideoId,
    string? Label,
    string? Title,
    string Source,
    string Outcome,
    DateTime StartedUtc,
    DateTime EndedUtc,
    long ElapsedMs,
    long Bytes,
    int Segments,
    string? Error,
    string? StderrTail,
    string? Command);

/// <summary>One cached bundle on disk.</summary>
public sealed record BundleInfo(
    string VideoId,
    string? Title,
    long Bytes,
    int Segments,
    bool Complete,
    DateTime LastWriteUtc,
    DateTime LastUsedUtc,
    double? DurationSeconds,
    bool Building);

/// <summary>A video that is fast-failing until its negative-cache entry expires.</summary>
public sealed record NegativeCacheEntry(string VideoId, DateTime FailedUtc, DateTime RetryAfterUtc, string Reason);

/// <summary>On-disk metadata written next to a bundle so titles survive a restart.</summary>
public sealed record BundleSidecar(
    string VideoId, string? Title, double? DurationSeconds, DateTime BuiltUtc, string? Label, string? Source,
    bool Rescued = false);
