using System.Diagnostics;
using Jellyfin.Plugin.YouTubeTrailers.Services;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

/// <summary>The build pipeline end to end, with shell scripts standing in for yt-dlp and ffmpeg.</summary>
public class PipelineTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task A_normal_trailer_builds_and_is_then_served_from_the_cache()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.True(await rig.Resolver.WaitForPlayableAsync("okay0000001", None));
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("okay0000001")));
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.Equal(1, rig.ResolveCalls);
        Assert.Equal(1, rig.State.Counters.Completed);
    }

    [Fact] // B2
    public async Task A_build_whose_source_goes_quiet_is_stopped_and_frees_its_slot()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.MaxConcurrentBuilds = 1;
        rig.Config.StallTimeoutSeconds = 10;
        rig.Plugin.UpdateConfiguration(rig.Config); // applies the new concurrency

        Assert.True(await rig.Resolver.StartIfNeededAsync("stal0000001", None, "prewarm"));
        var second = rig.Resolver.StartIfNeededAsync("okay0000002", None, "prewarm");

        Assert.True(await Rig.Eventually(() => rig.Resolver.ActiveJobs().All(j => j.VideoId != "stal0000001"), seconds: 20));
        Assert.True(await second);
        var ended = Assert.Single(rig.Resolver.History(), h => h.VideoId == "stal0000001");
        Assert.Equal("failed", ended.Outcome);
        Assert.Contains("No new data", ended.Error);
    }

    [Fact] // B2: slow is not stalled
    public async Task A_slow_build_that_keeps_producing_data_is_left_alone()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.StallTimeoutSeconds = 10; // the stand-in pauses 4 s between segments, 12 s in all

        Assert.True(await rig.Resolver.StartIfNeededAsync("slow0000001", None));
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("slow0000001"), seconds: 25));
    }

    [Fact] // B4: yt-dlp runs are bounded by the build slots
    public async Task Resolves_never_exceed_the_build_limit()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.MaxConcurrentBuilds = 2;
        rig.Plugin.UpdateConfiguration(rig.Config);

        var starts = Enumerable.Range(0, 8).Select(i => rig.Resolver.StartIfNeededAsync($"hold000000{i}", None, "prewarm")).ToList();
        await Task.Delay(1500); // the stand-in holds each resolve for 3 s

        Assert.Equal(2, rig.ResolveCalls);
        Assert.Equal(8, rig.Resolver.ActiveJobs().Count); // nothing dropped: the rest are queued
        Assert.All(await Task.WhenAll(starts), Assert.True);
    }

    [Fact] // B16
    public async Task Someone_opening_a_trailer_does_not_wait_behind_background_builds()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.MaxConcurrentBuilds = 1;
        rig.Plugin.UpdateConfiguration(rig.Config);

        var background = Enumerable.Range(0, 4).Select(i => rig.Resolver.StartIfNeededAsync($"hold000000{i}", None, "scheduled-task")).ToList();
        await Task.Delay(300);
        var clock = Stopwatch.StartNew();
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000009", None)); // a viewer
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"viewer waited {clock.Elapsed}");

        // And a viewer asking for a trailer that is already queued in the background moves it up.
        clock.Restart();
        Assert.True(await rig.Resolver.StartIfNeededAsync("hold0000003", None));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"promoted build waited {clock.Elapsed}");
        await Task.WhenAll(background);
    }

    [Fact] // B4
    public async Task Live_streams_overlong_videos_and_unplayable_codecs_are_refused_with_a_reason()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        foreach (var id in new[] { "live0000001", "long0000001", "vp9o0000001" })
        {
            Assert.False(await rig.Resolver.StartIfNeededAsync(id, None));
        }
        var failures = rig.Diagnostics.RecentFailures();
        Assert.Equal("Live", failures.Single(f => f.VideoId == "live0000001").Class);
        Assert.Equal("TooLong", failures.Single(f => f.VideoId == "long0000001").Class);
        Assert.Equal("Codec", failures.Single(f => f.VideoId == "vp9o0000001").Class);
        Assert.Empty(Directory.GetDirectories(rig.CacheRoot));

        rig.Config.MaxDurationMinutes = 0; // no limit
        rig.Plugin.UpdateConfiguration(rig.Config); // a settings change lifts these blocks
        Assert.True(await rig.Resolver.StartIfNeededAsync("long0000001", None));
    }

    [Fact] // B5
    public async Task A_bot_check_pauses_new_lookups_but_cached_trailers_still_play()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("okay0000001")));

        for (var i = 1; i <= 3; i++) // three different videos challenged in a row
        {
            Assert.False(await rig.Resolver.StartIfNeededAsync($"bot0000000{i}", None));
        }
        var calls = rig.ResolveCalls;
        for (var i = 4; i < 30; i++)
        {
            Assert.False(await rig.Resolver.StartIfNeededAsync($"bot000000{i:00}", None));
        }

        Assert.Equal(calls, rig.ResolveCalls); // not one more request to YouTube
        Assert.NotNull(rig.Resolver.PausedUntilUtc);
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.Equal(3, rig.Resolver.NegativeCache().Count); // only the videos that were actually looked up

        rig.Resolver.ClearNegativeCache(); // "Retry blocked videos" ends the pause
        Assert.Null(rig.Resolver.PausedUntilUtc);
    }

    [Fact] // design 4.1: what was learned survives a restart
    public async Task A_removed_video_stays_blocked_across_a_restart_and_the_block_grows()
    {
        var root = Path.Combine(Path.GetTempPath(), "ytt-tests-" + Guid.NewGuid().ToString("N"));
        using (var rig = new Rig(root))
        {
            if (!rig.UseFakeTools()) { return; }
            Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
            var block = Assert.Single(rig.Resolver.NegativeCache());
            Assert.InRange((block.RetryAfterUtc - block.FailedUtc).TotalMinutes, 59, 61);
            rig.State.Flush();
        }
        try
        {
            using var restarted = new Rig(root);
            restarted.UseFakeTools();
            File.Delete(restarted.Calls);
            Assert.False(await restarted.Resolver.StartIfNeededAsync("gone0000001", None));
            Assert.Equal(0, restarted.ResolveCalls);
            Assert.Equal(1, restarted.State.Counters.Failed["Gone"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact] // item 5: one retry as another YouTube client on an extractor-class failure
    public async Task An_extractor_failure_is_retried_once_with_another_client()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        Assert.True(await rig.Resolver.StartIfNeededAsync("extr0000001", None));
        Assert.Equal(2, rig.ResolveCalls);
        Assert.Equal(1, rig.State.Counters.RecoveredByRetry);

        // The other client may only offer a low resolution, so such a bundle is not kept past
        // the next yt-dlp update; ordinary bundles are.
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("extr0000001") && rig.Resolver.IsComplete("okay0000001")));
        Assert.Equal(1, rig.Resolver.DropRescuedBundles());
        Assert.False(rig.Resolver.IsComplete("extr0000001"));
        Assert.True(rig.Resolver.IsComplete("okay0000001"));

        rig.Config.YtDlpArguments = "--extractor-args youtube:player_client=tv"; // the admin's own choice is not overridden
        Assert.False(await rig.Resolver.StartIfNeededAsync("extr0000002", None));
        Assert.Equal(4, rig.ResolveCalls); // one lookup, no retry
    }

    [Fact] // "Video unavailable" can be a retired client, not a dead video: it gets the retry too
    public async Task An_unavailable_answer_is_retried_once_with_another_client()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        Assert.True(await rig.Resolver.StartIfNeededAsync("retd0000001", None));
        Assert.Equal(1, rig.State.Counters.RecoveredByRetry);

        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None)); // really gone: two lookups, then blocked
        Assert.Equal(4, rig.ResolveCalls);
        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
        Assert.Equal(4, rig.ResolveCalls);
    }

    [Fact] // new media is still cached when the cache is at its limit: the newest replaces the least recently used
    public async Task New_media_is_cached_at_the_size_limit()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.MaxCacheGigabytes = 1;
        var old = rig.WriteBundle("aaaaaaaaaaa", writtenUtc: DateTime.UtcNow.AddDays(-3));
        using (var big = File.OpenWrite(Path.Combine(old, "seg0.m4s"))) { big.SetLength(1L << 30); }
        File.SetLastWriteTimeUtc(Path.Combine(old, "seg0.m4s"), DateTime.UtcNow.AddDays(-3));
        Assert.True(rig.Resolver.CacheNearCap());
        var film = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Id = Guid.NewGuid(), Name = "A film",
            RemoteTrailers = [new MediaBrowser.Model.Entities.MediaUrl { Url = "https://www.youtube.com/watch?v=okay0000007" }],
        };
        rig.Library.GetItemById(film.Id).Returns(film);

        await rig.Queue.StartAsync(None);
        Assert.True(rig.Queue.EnqueueItem(film.Id, "library-add", TimeSpan.Zero));

        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("okay0000007")));
        Assert.True(await Rig.Eventually(() => !Directory.Exists(old)));
        await rig.Queue.StopAsync(None);
    }

    [Fact] // B6
    public async Task Stopping_the_server_stops_its_builds()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        Assert.True(await rig.Resolver.StartIfNeededAsync("stal0000001", None));
        var pid = int.Parse(File.ReadAllLines(Path.Combine(rig.CacheRoot, "stal0000001", "build.pid"))[0]);
        Assert.False(Process.GetProcessById(pid).HasExited);

        rig.Resolver.Shutdown();

        Assert.True(await Rig.Eventually(() => !IsRunning(pid)));
        Assert.True(await Rig.Eventually(() => !Directory.Exists(Path.Combine(rig.CacheRoot, "stal0000001"))));
    }

    [Fact] // B6: after a crash, the next start stops what was left running and clears unfinished bundles
    public async Task A_build_left_running_by_a_dead_server_is_stopped_at_the_next_start()
    {
        // Linux only: the orphan is a shell script named "ffmpeg", and only Linux reports a
        // script's own name as the process name (macOS says "sh"), which is what the reaper checks.
        if (!OperatingSystem.IsLinux()) { return; }
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var dir = Path.Combine(rig.CacheRoot, "aaaaaaaaaaa");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "main.m3u8"), "#EXTM3U\n#EXTINF:2.0,\nseg0.m4s\n");
        // Stands in for an orphaned ffmpeg: a long-lived process whose name contains "ffmpeg".
        var orphan = Process.Start(new ProcessStartInfo(rig.Config.FfmpegPath) { ArgumentList = { "-i", "http://fake.invalid/stal/v" }, WorkingDirectory = dir })!;
        await Task.Delay(300);
        File.WriteAllText(Path.Combine(dir, "build.pid"), $"{orphan.Id}\n{orphan.StartTime.ToUniversalTime().Ticks}");
        foreach (var file in Directory.GetFiles(dir))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10)); // nothing has written here for a while
        }
        var finished = rig.WriteBundle("bbbbbbbbbbb");
        // A stale pid file that now points at an unrelated process must not get that process killed.
        File.WriteAllText(Path.Combine(finished, "build.pid"), $"{Environment.ProcessId}\n123");

        rig.Resolver.ReapStrays();

        Assert.True(await Rig.Eventually(() => orphan.HasExited));
        Assert.False(Directory.Exists(dir));
        Assert.True(Directory.Exists(finished));
    }

    [Fact] // B7
    public async Task A_damaged_bundle_is_rebuilt_but_not_while_it_is_being_played()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var dir = rig.WriteBundle("okay0000001", segments: 5);
        File.Delete(Path.Combine(dir, "seg3.m4s"));

        rig.Resolver.TouchServed("okay0000001"); // a player fetched a segment a moment ago
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.Equal(0, rig.ResolveCalls);
        Assert.True(File.Exists(Path.Combine(dir, "seg4.m4s")));
    }

    [Fact] // B7
    public async Task A_damaged_bundle_nobody_is_playing_is_rebuilt()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var dir = rig.WriteBundle("okay0000001", segments: 5);
        File.Delete(Path.Combine(dir, "seg3.m4s"));

        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.Equal(1, rig.ResolveCalls);
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("okay0000001")));
    }

    [Fact] // B4/B14: the size limit holds as the cache grows, and the newest trailer is the one kept
    public async Task The_cache_limit_is_enforced_when_a_build_finishes()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.MaxCacheGigabytes = 1;
        var old = rig.WriteBundle("aaaaaaaaaaa", writtenUtc: DateTime.UtcNow.AddDays(-3));
        using (var big = File.OpenWrite(Path.Combine(old, "seg0.m4s"))) { big.SetLength(1L << 30); } // sparse: 1 GB on paper
        File.SetLastWriteTimeUtc(Path.Combine(old, "seg0.m4s"), DateTime.UtcNow.AddDays(-3));

        Assert.True(rig.Resolver.CacheNearCap());
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.True(await Rig.Eventually(() => !Directory.Exists(old)));
        Assert.True(rig.Resolver.IsComplete("okay0000001"));
    }

    private static bool IsRunning(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }
}
