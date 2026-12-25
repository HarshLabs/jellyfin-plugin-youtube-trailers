using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailers.Services;

/// <summary>
/// What the plugin has learned, kept across restarts in <c>state.json</c> under its data folder:
/// which videos failed and until when they are skipped, whether lookups are paused because
/// YouTube is challenging this server, outcome counters, and yt-dlp update bookkeeping.
///
/// Retry policy by class:
///  * Gone / Restricted: 1 h, then 6 h, 24 h, 7 days as the same answer repeats. Cleared by a
///    yt-dlp update, a settings change or "Retry blocked videos".
///  * TooLong / Codec: 24 h. Live: 1 h.
///  * BotCheck: that video is skipped for the configured time, like any failure. Only when
///    three DIFFERENT videos are challenged within ten minutes with no success in between,
///    or YouTube plainly answers "rate-limited" / HTTP 429, does every new lookup pause:
///    15 min, then 1 h, then 6 h. Cached trailers keep playing; a later success resets it.
///  * everything else: the configured "remember failures" time (10 min by default), as before.
/// </summary>
public sealed class TrailerState
{
    private static readonly TimeSpan[] RepeatLadder =
        [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24), TimeSpan.FromDays(7)];

    private static readonly TimeSpan[] PauseLadder =
        [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(6)];

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private const int RecentOutcomes = 8;
    private const int BotChecksToPause = 3;
    private static readonly TimeSpan BotCheckWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RejectionLifetime = TimeSpan.FromDays(7);

    private readonly ILogger<TrailerState> _logger;
    private readonly string _path;
    private readonly object _sync = new();
    private readonly Timer _saveTimer;
    private readonly Queue<bool> _recent = new();
    // Videos that met a bot check lately and when; not persisted, a restart starts counting again.
    private readonly Dictionary<string, DateTime> _botChecks = new(StringComparer.Ordinal);
    private Data _data = new();

    public TrailerState(IApplicationPaths appPaths, ILogger<TrailerState> logger)
    {
        _logger = logger;
        _path = Path.Combine(appPaths.DataPath, "youtube-trailers", "state.json");
        _saveTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        Load();
    }

    /// <summary>Clock, replaceable in tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>The block on a video, if one is in force.</summary>
    public bool TryGetBlock(string videoId, out Mark mark)
    {
        lock (_sync)
        {
            return _data.Marks.TryGetValue(videoId, out mark!) && mark.UntilUtc > UtcNow();
        }
    }

    /// <summary>
    /// Records a failed build and returns how long the video is skipped for.
    /// <paramref name="rateLimited"/>: YouTube said outright that this address is rate-limited,
    /// which pauses new lookups at once; a bot check on single videos has to add up first.
    /// </summary>
    public Mark RecordFailure(string videoId, FailureClass failureClass, string reason, TimeSpan defaultTtl, bool rateLimited = false)
    {
        lock (_sync)
        {
            var now = UtcNow();
            _data.Marks.TryGetValue(videoId, out var previous);
            var strikes = previous is not null && previous.Class == failureClass ? previous.Strikes + 1 : 1;
            // "Remember failures: 0" is documented as "retry on every request", for every kind.
            var ttl = defaultTtl <= TimeSpan.Zero ? TimeSpan.Zero : failureClass switch
            {
                FailureClass.Gone or FailureClass.Restricted => RepeatLadder[Math.Min(strikes, RepeatLadder.Length) - 1],
                FailureClass.TooLong or FailureClass.Codec => TimeSpan.FromHours(24),
                FailureClass.Live => TimeSpan.FromHours(1),
                FailureClass.DiskFull => TimeSpan.Zero,
                _ => defaultTtl,
            };
            var mark = new Mark(failureClass, now, now + ttl, strikes, reason);
            _data.Marks[videoId] = mark;
            _data.Failed[failureClass] = _data.Failed.GetValueOrDefault(failureClass) + 1;
            // Only failures that say something about the pipeline count against its health:
            // a removed video or a full disk is not YouTube extraction breaking.
            if (failureClass is FailureClass.Other or FailureClass.Network or FailureClass.Extractor)
            {
                PushRecent(false);
            }
            var challenged = false;
            if (failureClass == FailureClass.BotCheck)
            {
                foreach (var old in _botChecks.Where(kv => now - kv.Value > BotCheckWindow).Select(kv => kv.Key).ToList())
                {
                    _botChecks.Remove(old);
                }
                _botChecks[videoId] = now;
                challenged = rateLimited || _botChecks.Count >= BotChecksToPause;
            }
            if (challenged && _data.PauseUntilUtc <= now)
            {
                _botChecks.Clear();
                // A day without a challenge starts the ladder again (so does a success, above).
                var level = now - _data.PauseUntilUtc > TimeSpan.FromHours(24) ? 0 : _data.PauseLevel;
                _data.PauseLevel = Math.Min(level + 1, PauseLadder.Length);
                _data.PauseUntilUtc = now + PauseLadder[_data.PauseLevel - 1];
                _data.PauseReason = reason;
                _logger.LogWarning(
                    "[YouTubeTrailers] YouTube is challenging or rate-limiting this server. New trailer lookups are paused until {Until:u}; cached trailers keep playing.",
                    _data.PauseUntilUtc);
            }
            Dirty();
            return mark;
        }
    }

    public void RecordSuccess(string videoId)
    {
        lock (_sync)
        {
            _data.Marks.Remove(videoId);
            _data.Completed++;
            _botChecks.Clear(); // YouTube is answering: earlier challenges were about those videos
            // A build that was already running when the challenge came says nothing about
            // it; only a success after the pause has run out starts the ladder again.
            if (_data.PauseUntilUtc <= UtcNow())
            {
                _data.PauseLevel = 0;
            }
            PushRecent(true);
            Dirty();
        }
    }

    /// <summary>A build that failed in the extractor class and then worked with another yt-dlp player client.</summary>
    public void RecordRetryRecovery()
    {
        lock (_sync)
        {
            _data.RecoveredByRetry++;
            Dirty();
        }
    }

    /// <summary>Whether lookups are paused, until when, and why.</summary>
    public (bool Paused, DateTime UntilUtc, string? Reason) Pause
    {
        get
        {
            lock (_sync)
            {
                return (_data.PauseUntilUtc > UtcNow(), _data.PauseUntilUtc, _data.PauseReason);
            }
        }
    }

    /// <summary>True when the last several builds that say anything about the pipeline all failed.</summary>
    public bool BuildsFailing
    {
        get { lock (_sync) { return _recent.Count == RecentOutcomes && _recent.All(ok => !ok); } }
    }

    public IReadOnlyList<KeyValuePair<string, Mark>> ActiveBlocks()
    {
        lock (_sync)
        {
            var now = UtcNow();
            return _data.Marks.Where(kv => kv.Value.UntilUtc > now).ToList();
        }
    }

    /// <summary>Drops blocks (all, or those of the given classes). Dropping all also ends a pause.</summary>
    public int ClearBlocks(params FailureClass[] only)
    {
        lock (_sync)
        {
            var now = UtcNow();
            var ids = _data.Marks
                .Where(kv => only.Length == 0 || only.Contains(kv.Value.Class))
                .Select(kv => kv.Key).ToList();
            var active = ids.Count(id => _data.Marks[id].UntilUtc > now);
            foreach (var id in ids) { _data.Marks.Remove(id); }
            if (only.Length == 0)
            {
                _botChecks.Clear();
                _data.PauseLevel = 0;
                _data.PauseUntilUtc = DateTime.MinValue;
                _recent.Clear();
            }
            Dirty();
            return active;
        }
    }

    public bool ClearBlock(string videoId)
    {
        lock (_sync)
        {
            var removed = _data.Marks.Remove(videoId, out var mark) && mark.UntilUtc > UtcNow();
            Dirty();
            return removed;
        }
    }

    public CounterSnapshot Counters
    {
        get
        {
            lock (_sync)
            {
                return new CounterSnapshot(_data.SinceUtc, _data.Completed, _data.RecoveredByRetry,
                    _data.Failed.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value));
            }
        }
    }

    /// <summary>
    /// Notes which yt-dlp binary is in use (path, size and modification time). When it is a
    /// different one than last time, whoever replaced it (this plugin, a package manager, the
    /// admin), every block is dropped: a different yt-dlp can answer differently, and
    /// "removed" or "restricted" answers would otherwise outlive the build that gave them
    /// by up to a week. A pause is not ended. Returns how many blocks were dropped.
    /// </summary>
    public int NoteYtDlp(string? fingerprint)
    {
        lock (_sync)
        {
            if (fingerprint is null || fingerprint == _data.YtDlpFingerprint)
            {
                return 0;
            }
            var first = _data.YtDlpFingerprint is null;
            _data.YtDlpFingerprint = fingerprint;
            var now = UtcNow();
            var dropped = first ? 0 : _data.Marks.Count(kv => kv.Value.UntilUtc > now);
            if (!first)
            {
                _data.Marks.Clear();
            }
            Dirty();
            return dropped;
        }
    }

    /// <summary>Bundles built at reduced quality are waiting to be dropped once lookups are no longer paused.</summary>
    public bool DropRescuedPending
    {
        get { lock (_sync) { return _data.DropRescuedPending; } }
        set { lock (_sync) { if (_data.DropRescuedPending != value) { _data.DropRescuedPending = value; Dirty(); } } }
    }

    /// <summary>Whether a release was refused recently enough to still be skipped by routine updates.</summary>
    public bool IsRejected(string version, DateTime nowUtc)
    {
        lock (_sync)
        {
            return version == _data.YtDlp.RejectedVersion && nowUtc - _data.YtDlp.RejectedUtc < RejectionLifetime;
        }
    }

    /// <summary>yt-dlp update bookkeeping. Call <see cref="Touch"/> after changing it.</summary>
    public YtDlpRecord YtDlp
    {
        get { lock (_sync) { return _data.YtDlp; } }
    }

    public void Touch()
    {
        lock (_sync) { Dirty(); }
    }

    /// <summary>Writes the file now (also runs a few seconds after any change, and at shutdown).</summary>
    public void Flush()
    {
        try
        {
            string json;
            lock (_sync)
            {
                // Old marks are only kept to count repeats; a month is plenty.
                var cutoff = UtcNow().AddDays(-30);
                foreach (var id in _data.Marks.Where(kv => kv.Value.UntilUtc < cutoff).Select(kv => kv.Key).ToList())
                {
                    _data.Marks.Remove(id);
                }
                json = JsonSerializer.Serialize(_data, Json);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[YouTubeTrailers] could not save {Path}", _path);
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), Json) ?? new Data();
                // A hand-edited or truncated file can carry nulls where the code expects objects.
                _data.Marks = _data.Marks is null
                    ? new Dictionary<string, Mark>(StringComparer.Ordinal)
                    : new Dictionary<string, Mark>(_data.Marks.Where(kv => kv.Value is not null), StringComparer.Ordinal);
                _data.Failed ??= [];
                _data.YtDlp ??= new YtDlpRecord();
            }
        }
        catch (Exception ex)
        {
            // A damaged file only costs what was learned; never the plugin.
            _logger.LogWarning(ex, "[YouTubeTrailers] could not read {Path}; starting with empty state", _path);
            _data = new Data();
        }
        if (_data.SinceUtc == default)
        {
            _data.SinceUtc = UtcNow();
        }
    }

    private void PushRecent(bool ok)
    {
        _recent.Enqueue(ok);
        while (_recent.Count > RecentOutcomes) { _recent.Dequeue(); }
    }

    private void Dirty() => _saveTimer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

    public sealed record Mark(FailureClass Class, DateTime WhenUtc, DateTime UntilUtc, int Strikes, string Reason);

    public sealed record CounterSnapshot(DateTime SinceUtc, long Completed, long RecoveredByRetry, IReadOnlyDictionary<string, long> Failed);

    /// <summary>What the updater remembers about the managed yt-dlp.</summary>
    public sealed class YtDlpRecord
    {
        /// <summary>
        /// A release that failed the canary while the installed one passed. Routine updates
        /// skip it for a week; a self-heal (the installed copy is failing) tries it again.
        /// </summary>
        public string? RejectedVersion { get; set; }

        public DateTime RejectedUtc { get; set; }

        /// <summary>The release a roll-back moved away from; not installed again.</summary>
        public string? RolledBackFrom { get; set; }

        public DateTime PromotedUtc { get; set; }
    }

    private sealed class Data
    {
        public Dictionary<string, Mark> Marks { get; set; } = new(StringComparer.Ordinal);
        public DateTime PauseUntilUtc { get; set; }
        public int PauseLevel { get; set; }
        public string? PauseReason { get; set; }
        public DateTime SinceUtc { get; set; }
        public long Completed { get; set; }
        public long RecoveredByRetry { get; set; }
        public Dictionary<FailureClass, long> Failed { get; set; } = [];
        public YtDlpRecord YtDlp { get; set; } = new();
        public string? YtDlpFingerprint { get; set; }
        public bool DropRescuedPending { get; set; }
    }
}
