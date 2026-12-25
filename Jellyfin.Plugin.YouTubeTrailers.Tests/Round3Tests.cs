using System.Diagnostics;
using Jellyfin.Plugin.YouTubeTrailers.Services;
using NSubstitute;
using Xunit;
using Canary = Jellyfin.Plugin.YouTubeTrailers.Services.YtDlpManager.CanaryResult;

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

/// <summary>Findings of the second outside review (of 33c2987); each test fails on that commit.</summary>
public class Round3Tests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);
    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-90);

    // 1 ── ownership ────────────────────────────────────────────────────────────────

    [Fact]
    public void A_foreign_folder_with_its_own_bundle_json_is_not_ours()
    {
        using var rig = new Rig();
        var foreign = Path.Combine(rig.CacheRoot, "application"); // eleven id characters
        Directory.CreateDirectory(foreign);
        var theirs = Path.Combine(foreign, "bundle.json");
        File.WriteAllText(theirs, "{ \"name\": \"their app\", \"VideoId\": \"something\" }");
        File.SetLastWriteTimeUtc(theirs, Old);
        File.WriteAllText(theirs + ".lock", string.Empty); // nor do files named after it make it ours
        File.WriteAllText(theirs + ".tmp", string.Empty);
        // Ours, the moment a build starts: only the sidecar, naming this folder.
        var ours = Path.Combine(rig.CacheRoot, "aaaaaaaaaaa");
        Directory.CreateDirectory(ours);
        File.WriteAllText(Path.Combine(ours, "bundle.json"), "{\"VideoId\":\"aaaaaaaaaaa\"}");
        File.SetLastWriteTimeUtc(Path.Combine(ours, "bundle.json"), Old);

        Assert.Equal(1, rig.Resolver.CacheStats().Count);
        rig.Resolver.ReapStrays();
        rig.Resolver.PruneCache(30, 0);
        rig.Resolver.ClearCache();

        Assert.True(File.Exists(theirs));
        Assert.False(File.Exists(Path.Combine(ours, "bundle.json")));
    }

    [Fact]
    public void A_linked_folder_in_the_cache_is_never_followed()
    {
        if (OperatingSystem.IsWindows()) { return; } // creating links needs a privilege there
        using var rig = new Rig();
        var elsewhere = Path.Combine(rig.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var theirs = Path.Combine(elsewhere, "main.m3u8");
        File.WriteAllText(theirs, "#EXTM3U\n#EXT-X-ENDLIST\n");
        File.SetLastWriteTimeUtc(theirs, Old);
        Directory.CreateSymbolicLink(Path.Combine(rig.CacheRoot, "linkedvid01"), elsewhere);

        rig.Resolver.ReapStrays();
        rig.Resolver.PruneCache(30, 0);
        rig.Resolver.ClearCache();

        Assert.True(File.Exists(theirs));
        Assert.Equal(0, rig.Resolver.CacheStats().Count);
    }

    // 6 ── a folder that only holds someone else's leftovers can be built into again ──

    [Fact]
    public async Task A_trailer_can_be_rebuilt_after_a_clear_left_only_a_foreign_folder()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var dir = rig.WriteBundle("okay0000001");
        Directory.CreateDirectory(Path.Combine(dir, "@eaDir"));
        File.WriteAllText(Path.Combine(dir, "@eaDir", "thumb"), "not ours");
        File.WriteAllText(Path.Combine(dir, ".DS_Store"), "not ours");

        Assert.Equal(1, rig.Resolver.ClearCache());
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("okay0000001")));
        Assert.True(File.Exists(Path.Combine(dir, "@eaDir", "thumb")));
    }

    // 2 ── two servers sharing one cache ─────────────────────────────────────────────

    [Fact]
    public async Task Another_live_server_s_build_is_left_alone_and_reaped_once_that_server_is_gone()
    {
        if (!OperatingSystem.IsLinux()) { return; } // the stand-in ffmpeg is a script; see the other reaper test
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var dir = Path.Combine(rig.CacheRoot, "aaaaaaaaaaa");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "main.m3u8"), "#EXTM3U\n#EXTINF:2.0,\nseg0.m4s\n");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "main.m3u8"), Old);
        var build = Process.Start(new ProcessStartInfo(rig.Config.FfmpegPath) { ArgumentList = { "-i", "http://fake.invalid/stal/v" }, WorkingDirectory = rig.Root })!;
        var otherServer = Process.Start(new ProcessStartInfo("sleep") { ArgumentList = { "60" } })!;
        await Task.Delay(300);
        File.WriteAllText(Path.Combine(dir, "build.pid"),
            $"{build.Id}\n{build.StartTime.ToUniversalTime().Ticks}\n{otherServer.Id}\n{otherServer.StartTime.ToUniversalTime().Ticks}");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "build.pid"), Old);

        rig.Resolver.ReapStrays();
        Assert.False(build.HasExited);
        Assert.True(Directory.Exists(dir));

        otherServer.Kill();
        otherServer.WaitForExit();
        rig.Resolver.ReapStrays();
        Assert.True(await Rig.Eventually(() => build.HasExited));
        Assert.False(File.Exists(Path.Combine(dir, "main.m3u8")));
    }

    [Fact]
    public void An_unfinished_bundle_that_is_still_being_written_is_not_deleted_at_start()
    {
        using var rig = new Rig();
        // No pid file we can read (another container's process ids mean nothing here).
        var live = Path.Combine(rig.CacheRoot, "aaaaaaaaaaa");
        Directory.CreateDirectory(live);
        File.WriteAllText(Path.Combine(live, "main.m3u8"), "#EXTM3U\n#EXTINF:2.0,\nseg0.m4s\n"); // written just now
        var dead = Path.Combine(rig.CacheRoot, "bbbbbbbbbbb");
        Directory.CreateDirectory(dead);
        File.WriteAllText(Path.Combine(dead, "main.m3u8"), "#EXTM3U\n#EXTINF:2.0,\nseg0.m4s\n");
        File.WriteAllText(Path.Combine(dead, "bundle.json"), "{\"VideoId\":\"bbbbbbbbbbb\"}");
        foreach (var file in Directory.GetFiles(dead)) { File.SetLastWriteTimeUtc(file, Old); }
        // Nothing but common file names: another program's folder can look like this.
        var unsure = Path.Combine(rig.CacheRoot, "concert2025");
        Directory.CreateDirectory(unsure);
        File.WriteAllText(Path.Combine(unsure, "init.mp4"), "theirs");
        File.SetLastWriteTimeUtc(Path.Combine(unsure, "init.mp4"), Old);

        rig.Resolver.ReapStrays();

        Assert.True(File.Exists(Path.Combine(unsure, "init.mp4")));

        Assert.True(File.Exists(Path.Combine(live, "main.m3u8")));
        Assert.False(File.Exists(Path.Combine(dead, "main.m3u8")));
    }

    // 3 + 4 + 13 ── yt-dlp is never missing ─────────────────────────────────────────

    [Fact]
    public async Task When_the_managed_yt_dlp_is_missing_the_previous_copy_is_used_and_put_back()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub) = UpdateRig();
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        rig.State.RecordFailure("gone0000001", FailureClass.Gone, "removed", TenMinutes);

        File.Delete(rig.YtDlp.ManagedPath); // a crash between the two renames of an update leaves exactly this

        Assert.NotNull(rig.YtDlp.Resolve());
        Assert.Equal("2026.12.01", await rig.YtDlp.InstalledVersionAsync(None));
        var downloads = gitHub.Downloads;
        await rig.YtDlp.EnsureAsync(None); // start-up repair: no download needed
        Assert.True(File.Exists(rig.YtDlp.ManagedPath));
        Assert.Equal(downloads, gitHub.Downloads);
    }

    [Fact]
    public async Task On_32_bit_arm_the_single_file_yt_dlp_of_1_2_6_0_keeps_working_until_the_new_build_is_in()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub) = UpdateRig();
        using var _rig = rig;
        gitHub.Asset = "yt-dlp_linux_armv7l.zip";
        var legacy = Path.Combine(rig.Paths.DataPath, "youtube-trailers", "yt-dlp");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllBytes(legacy, YtDlpUpdateTests.FakeGitHub.Script("2025.01.15"));
        File.SetUnixFileMode(legacy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.Equal(legacy, rig.YtDlp.Resolve());
        Assert.Equal("2025.01.15", await rig.YtDlp.InstalledVersionAsync(None));

        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("server start", None)).Updated);
        Assert.Equal("2026.12.01", await rig.YtDlp.InstalledVersionAsync(None));
        Assert.EndsWith("yt-dlp_linux_armv7l", rig.YtDlp.Resolve());
    }

    // 5 ── a failing candidate is not promoted on a guess ───────────────────────────

    [Theory]
    [InlineData("scheduled task")]
    [InlineData("self-heal after repeated yt-dlp resolve failures")]
    public async Task A_candidate_that_fails_the_canary_is_not_installed_when_the_installed_copy_could_not_be_tested(string reason)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub) = UpdateRig();
        using var _rig = rig;
        var verdicts = new Dictionary<string, Canary> { ["2026.12.09"] = Canary.Fail, ["2026.12.01"] = Canary.Inconclusive };
        rig.YtDlp.Canary = (exe, _) => Task.FromResult(
            verdicts.FirstOrDefault(v => File.ReadAllText(exe).Contains(v.Key, StringComparison.Ordinal), new("", Canary.Pass)).Value);
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";

        Assert.False((await rig.YtDlp.UpdateIfOutdatedAsync(reason, None)).Updated);
        Assert.Equal("2026.12.01", await rig.YtDlp.InstalledVersionAsync(None));

        verdicts.Clear(); // later both can be tested and pass: nothing was held against the release
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync(reason, None)).Updated);
    }

    // 7 ── the ffmpeg capability probe cannot hold a build ──────────────────────────

    [Fact]
    public async Task A_hanging_ffmpeg_capability_probe_is_cut_short_and_asked_again_later()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var probes = Path.Combine(rig.Root, "probes.log");
        var real = rig.Config.FfmpegPath;
        var hanging = Path.Combine(rig.Root, "bin", "ffmpeg-slowprobe");
        File.WriteAllText(hanging, $"#!/bin/sh\ncase \"$*\" in *protocol=http*) echo probe >> \"{probes}\"; sleep 60;; esac\nexec \"{real}\" \"$@\"\n");
        File.SetUnixFileMode(hanging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        rig.Config.FfmpegPath = hanging;

        var clock = Stopwatch.StartNew();
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"start took {clock.Elapsed}");
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000002", None));
        Assert.Equal(2, File.ReadAllLines(probes).Length); // a timeout is not an answer to remember
    }

    // 8 ── cancel in the instant before ffmpeg starts ───────────────────────────────

    [Fact]
    public async Task A_build_canceled_just_before_ffmpeg_starts_leaves_nothing_running_and_frees_its_slot()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.MaxConcurrentBuilds = 1;
        rig.Plugin.UpdateConfiguration(rig.Config);
        rig.Resolver.BeforeStartHook = id => { if (id == "stal0000001") { rig.Resolver.TryCancel(id); } };

        await rig.Resolver.StartIfNeededAsync("stal0000001", None, "prewarm");

        Assert.True(await Rig.Eventually(() => rig.Resolver.ActiveJobs().Count == 0));
        Assert.Equal("canceled", rig.Resolver.History().First(h => h.VideoId == "stal0000001").Outcome);
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None, "prewarm")); // the slot is free
        Assert.False(File.Exists(Path.Combine(rig.CacheRoot, "stal0000001", "build.pid")));
    }

    // 9 ── a pause also stops what was already queued ───────────────────────────────

    [Fact]
    public async Task Builds_queued_before_a_pause_end_without_a_lookup_and_without_blaming_the_video()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.MaxConcurrentBuilds = 1;
        rig.Plugin.UpdateConfiguration(rig.Config);
        var first = rig.Resolver.StartIfNeededAsync("hold0000001", None, "prewarm"); // holds the slot for 3 s
        var queued = new[] { "okay0000001", "okay0000002" }.Select(id => rig.Resolver.StartIfNeededAsync(id, None, "prewarm")).ToList();
        await Task.Delay(500);

        rig.State.RecordFailure("r4290000001", FailureClass.BotCheck, "429", TenMinutes, rateLimited: true);

        Assert.All(await Task.WhenAll(queued), Assert.False);
        await first;
        Assert.Equal(1, rig.ResolveCalls);
        Assert.DoesNotContain(rig.Resolver.NegativeCache(), b => b.VideoId.StartsWith("okay", StringComparison.Ordinal));
    }

    // 10 ── playable beats better quality ───────────────────────────────────────────

    [Fact]
    public async Task Rescued_bundles_are_kept_while_lookups_are_paused_and_dropped_afterwards()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        Assert.True(await rig.Resolver.StartIfNeededAsync("extr0000001", None));
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("extr0000001")));
        Assert.True(await rig.Resolver.StartIfNeededAsync("slow0000001", None)); // looked up before the pause, still building
        rig.State.RecordFailure("r4290000001", FailureClass.BotCheck, "429", TenMinutes, rateLimited: true);

        Assert.Equal(0, rig.Resolver.DropRescuedBundles()); // could not be rebuilt now
        Assert.True(rig.Resolver.IsComplete("extr0000001"));

        rig.Resolver.ClearNegativeCache(); // the pause is over, but nothing shows yet that YouTube answers
        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("slow0000001"), 20)); // says nothing about now either
        await Task.Delay(500);
        Assert.True(rig.Resolver.IsComplete("extr0000001"));

        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None)); // a normal build works again
        Assert.True(await Rig.Eventually(() => !rig.Resolver.IsComplete("extr0000001")));
    }

    [Fact]
    public async Task A_retry_skipped_because_of_a_pause_is_not_held_against_the_video()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var build = rig.Resolver.StartIfNeededAsync("late0000001", None); // "unavailable" after 2 s; the other client would work
        await Task.Delay(500);
        rig.State.RecordFailure("r4290000001", FailureClass.BotCheck, "429", TenMinutes, rateLimited: true);

        Assert.False(await build);
        Assert.Equal(1, rig.ResolveCalls);
        Assert.DoesNotContain(rig.Resolver.NegativeCache(), b => b.VideoId == "late0000001");
    }

    // A server that dies while the sidecar is being written leaves it cut short or empty.
    [Theory]
    [InlineData("{\"VideoId\":\"okay0000001\",\"Tit", true)]
    [InlineData("{\"VideoId\":\"okay", true)]
    [InlineData("", true)]
    [InlineData("\0\0\0\0", true)]
    [InlineData("{ \"name\": \"their app\" }", false)]
    [InlineData("{ \"name\": \"their ap", false)]
    public async Task A_trailer_can_be_rebuilt_over_its_own_unfinished_sidecar_only(string left, bool rebuilt)
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var dir = Path.Combine(rig.CacheRoot, "okay0000001");
        Directory.CreateDirectory(dir);
        var sidecar = Path.Combine(dir, "bundle.json");
        File.WriteAllText(sidecar, left);

        Assert.Equal(rebuilt, await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        if (rebuilt) { Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("okay0000001"))); }
        else { Assert.Equal(left, File.ReadAllText(sidecar)); }
    }

    // 11 ── "remember failures: 0" means retry on every request, for every kind ─────

    [Fact]
    public async Task With_failure_memory_off_every_request_looks_the_video_up_again()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.FailureCacheMinutes = 0;

        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
        var calls = rig.ResolveCalls;
        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
        Assert.True(rig.ResolveCalls > calls);
        Assert.False(await rig.Resolver.StartIfNeededAsync("long0000001", None));
        calls = rig.ResolveCalls;
        Assert.False(await rig.Resolver.StartIfNeededAsync("long0000001", None));
        Assert.True(rig.ResolveCalls > calls);
    }

    // 12 ── an admin's own format choice is respected ───────────────────────────────

    [Fact]
    public async Task A_custom_format_selector_is_not_second_guessed_on_codecs()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        rig.Config.QualityPreset = "custom";
        rig.Config.FormatSelector = "bestvideo[vcodec^=vp09]+bestaudio[acodec=opus]";

        Assert.True(await rig.Resolver.StartIfNeededAsync("vp9o0000001", None));

        rig.Config.FormatSelector = string.Empty; // custom but blank falls back to the default selector: checked again
        Assert.False(await rig.Resolver.StartIfNeededAsync("vp9o0000002", None));
    }

    // 16 ── the page does not report "no JavaScript runtime" before it has looked ───

    [Fact]
    public void Nothing_is_said_about_a_javascript_runtime_until_the_probe_has_answered()
    {
        using var rig = new Rig();
        Assert.DoesNotContain(rig.Tools.Notes(), n => n.Contains("JavaScript", StringComparison.Ordinal));
    }

    private static (Rig Rig, YtDlpUpdateTests.FakeGitHub GitHub) UpdateRig()
    {
        var rig = new Rig();
        var gitHub = new YtDlpUpdateTests.FakeGitHub();
        rig.HttpFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(gitHub, disposeHandler: false));
        rig.YtDlp.Asset = () => gitHub.Asset;
        rig.YtDlp.UtcNow = () => new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        rig.YtDlp.Canary = (_, _) => Task.FromResult(Canary.Pass);
        return (rig, gitHub);
    }
}
