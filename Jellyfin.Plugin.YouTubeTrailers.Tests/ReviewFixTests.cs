using System.Runtime.InteropServices;
using Jellyfin.Plugin.YouTubeTrailers.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using Canary = Jellyfin.Plugin.YouTubeTrailers.Services.YtDlpManager.CanaryResult;

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

/// <summary>Findings of the independent review of 82e3dfd..2459be7; each test fails on 2459be7.</summary>
public class ReviewFixTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);
    private const long Mb = 1024 * 1024;

    // ── P1-1: a bot check on one video is that video's problem, as in 1.2.6.0 ──────────

    [Fact]
    public async Task One_bot_checked_video_does_not_stop_other_lookups()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        Assert.False(await rig.Resolver.StartIfNeededAsync("bot00000001", None));
        Assert.Null(rig.Resolver.PausedUntilUtc);
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        // The video itself fails fast for the usual few minutes, as it always did.
        Assert.False(await rig.Resolver.StartIfNeededAsync("bot00000001", None));
        Assert.Equal(2, rig.ResolveCalls);
    }

    [Fact]
    public async Task Three_different_bot_checked_videos_in_a_row_pause_new_lookups()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        Assert.False(await rig.Resolver.StartIfNeededAsync("bot00000001", None));
        Assert.False(await rig.Resolver.StartIfNeededAsync("bot00000002", None));
        Assert.Null(rig.Resolver.PausedUntilUtc);
        Assert.False(await rig.Resolver.StartIfNeededAsync("bot00000003", None));
        Assert.NotNull(rig.Resolver.PausedUntilUtc);

        var calls = rig.ResolveCalls;
        Assert.False(await rig.Resolver.StartIfNeededAsync("okay0000001", None));
        Assert.Equal(calls, rig.ResolveCalls);
    }

    [Fact]
    public void A_success_or_the_same_video_again_does_not_add_up_to_a_pause()
    {
        using var rig = new Rig();
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        rig.State.UtcNow = () => now;
        void Bot(string id) => rig.State.RecordFailure(id, FailureClass.BotCheck, "bot", TenMinutes);

        Bot("bot00000001"); Bot("bot00000001"); Bot("bot00000001"); // one video, three times
        Assert.False(rig.State.Pause.Paused);
        Bot("bot00000002");
        rig.State.RecordSuccess("okay0000001"); // YouTube is answering: start counting again
        Bot("bot00000003"); Bot("bot00000004");
        Assert.False(rig.State.Pause.Paused);
        now = now.AddMinutes(11); // the earlier two are too old to count
        Bot("bot00000005");
        Assert.False(rig.State.Pause.Paused);
        Bot("bot00000006"); Bot("bot00000007");
        Assert.True(rig.State.Pause.Paused);
    }

    [Fact]
    public async Task A_plain_http_429_pauses_at_once()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        Assert.False(await rig.Resolver.StartIfNeededAsync("r4290000001", None));
        Assert.NotNull(rig.Resolver.PausedUntilUtc);
    }

    [Fact]
    public async Task A_bot_check_met_only_by_the_retry_of_an_unavailable_video_does_not_count()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }

        foreach (var id in new[] { "ubot0000001", "ubot0000002", "ubot0000003", "ubot0000004" })
        {
            Assert.False(await rig.Resolver.StartIfNeededAsync(id, None));
        }
        Assert.Null(rig.Resolver.PausedUntilUtc);
        Assert.Equal(4, rig.State.Counters.Failed["Gone"]);
    }

    [Fact]
    public async Task A_pause_does_not_hold_back_a_yt_dlp_update()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, canaries) = UpdateRig();
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        foreach (var id in new[] { "bot00000001", "bot00000002", "bot00000003" })
        {
            rig.State.RecordFailure(id, FailureClass.BotCheck, "bot", TenMinutes);
        }
        Assert.True(rig.State.Pause.Paused);

        // The update may be the cure. Checksum-verified and able to run: installed, untested.
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        Assert.Equal("2026.12.09", await rig.YtDlp.InstalledVersionAsync(None));
        Assert.Equal(0, canaries());
    }

    // ── P1-2: free space ────────────────────────────────────────────────────────────

    private static string Sparse(Rig rig, string id, long megabytes, int daysOld)
    {
        var dir = rig.WriteBundle(id, writtenUtc: DateTime.UtcNow.AddDays(-daysOld));
        using (var big = File.OpenWrite(Path.Combine(dir, "seg0.m4s"))) { big.SetLength(megabytes * Mb); }
        File.SetLastWriteTimeUtc(Path.Combine(dir, "seg0.m4s"), DateTime.UtcNow.AddDays(-daysOld));
        return dir;
    }

    [Fact]
    public async Task A_nearly_full_shared_drive_does_not_stop_builds_or_drain_the_cache()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var cached = Sparse(rig, "aaaaaaaaaaa", 300, 5);
        rig.Resolver.FreeBytesProbe = () => 200 * Mb; // other software keeps the volume nearly full

        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None, "library-add"));
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000002", None));
        Assert.True(Directory.Exists(cached));

        rig.Resolver.FreeBytesProbe = () => 100 * Mb; // background waits below 150 MB, a viewer does not
        Assert.False(await rig.Resolver.StartIfNeededAsync("okay0000003", None, "library-add"));
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000004", None));
        Assert.True(Directory.Exists(cached));
    }

    [Fact]
    public async Task A_viewer_on_a_full_drive_frees_only_what_the_build_needs()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var oldest = Sparse(rig, "aaaaaaaaaaa", 100, 9);
        var older = Sparse(rig, "bbbbbbbbbbb", 100, 8);
        var newer = Sparse(rig, "ccccccccccc", 100, 7);
        long free = 20 * Mb;
        rig.Resolver.FreeBytesProbe = () => free + (Directory.Exists(oldest) ? 0 : 100 * Mb) + (Directory.Exists(older) ? 0 : 100 * Mb) + (Directory.Exists(newer) ? 0 : 100 * Mb);

        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None));

        Assert.False(Directory.Exists(oldest));
        Assert.False(Directory.Exists(older)); // 20 + 100 is still under what a build is given
        Assert.True(Directory.Exists(newer));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(null)]
    public async Task Free_space_reported_as_zero_or_unreadable_is_unknown_not_full(long? reported)
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var cached = Sparse(rig, "aaaaaaaaaaa", 100, 5);
        rig.Resolver.FreeBytesProbe = () => reported;

        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None, "library-add"));
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000002", None));
        Assert.True(Directory.Exists(cached));
        Assert.Equal("ready", rig.Resolver.Health().State);
    }

    // ── P2 ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Blocks_for_removed_videos_are_dropped_when_the_yt_dlp_in_use_changes()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
        var calls = rig.ResolveCalls;
        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
        Assert.Equal(calls, rig.ResolveCalls);

        // A pinned or system yt-dlp is replaced by the package manager: no "Updated" event, a different file.
        File.AppendAllText(rig.Config.YtDlpPath, "\n# a newer build\n");
        File.SetLastWriteTimeUtc(rig.Config.YtDlpPath, DateTime.UtcNow.AddMinutes(5));

        Assert.False(await rig.Resolver.StartIfNeededAsync("gone0000001", None));
        Assert.True(rig.ResolveCalls > calls);
    }

    [Fact]
    public async Task A_refused_yt_dlp_release_is_tried_again_when_the_installed_copy_fails_or_a_week_has_passed()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, _) = UpdateRig();
        using var _rig = rig;
        var verdicts = new Dictionary<string, Canary> { ["2026.12.09"] = Canary.Fail };
        rig.YtDlp.Canary = (exe, _) => Task.FromResult(
            verdicts.FirstOrDefault(v => File.ReadAllText(exe).Contains(v.Key, StringComparison.Ordinal), new("", Canary.Pass)).Value);
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        Assert.False((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated); // refused

        // Later the installed copy breaks too (YouTube changed): the refused release is the better bet now.
        verdicts["2026.12.01"] = Canary.Fail;
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("self-heal after repeated yt-dlp resolve failures", None)).Updated);
        Assert.Equal("2026.12.09", await rig.YtDlp.InstalledVersionAsync(None));
    }

    [Fact]
    public async Task A_refusal_expires_after_a_week()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, _) = UpdateRig();
        using var _rig = rig;
        var failing = true;
        rig.YtDlp.Canary = (exe, _) => Task.FromResult(
            failing && File.ReadAllText(exe).Contains("2026.12.09", StringComparison.Ordinal) ? Canary.Fail : Canary.Pass);
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        Assert.False((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);

        failing = false; // whatever made the lookup fail that day is over
        Assert.False((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated); // still remembered
        rig.YtDlp.UtcNow = () => new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
    }

    [Fact]
    public async Task A_folder_another_program_put_inside_a_bundle_is_left_alone_and_the_bundle_still_works()
    {
        using var rig = new Rig();
        if (!rig.UseFakeTools()) { return; }
        var dir = rig.WriteBundle("okay0000001", segments: 5, writtenUtc: DateTime.UtcNow.AddDays(-90));
        var foreign = Path.Combine(dir, "@eaDir"); // what a Synology indexer leaves
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "thumb"), "not ours");
        File.Delete(Path.Combine(dir, "seg3.m4s"));

        Assert.Equal(1, rig.Resolver.CacheStats().Count);
        Assert.True(await rig.Resolver.StartIfNeededAsync("okay0000001", None)); // rebuilt in place
        Assert.True(await Rig.Eventually(() => rig.Resolver.IsComplete("okay0000001")));
        Assert.True(File.Exists(Path.Combine(foreign, "thumb")));

        Assert.Equal(1, rig.Resolver.ClearCache());
        Assert.False(File.Exists(Path.Combine(dir, "main.m3u8")));
        Assert.True(File.Exists(Path.Combine(foreign, "thumb"))); // never deleted: we did not create it
    }

    [Fact]
    public void A_state_file_with_null_sections_does_not_break_anything()
    {
        using var rig = new Rig();
        var path = Path.Combine(rig.Paths.DataPath, "youtube-trailers", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"Marks\": null, \"Failed\": null, \"YtDlp\": null }");

        var state = new TrailerState(rig.Paths, NullLogger<TrailerState>.Instance);

        state.RecordFailure("gone0000001", FailureClass.Gone, "removed", TenMinutes);
        state.RecordSuccess("okay0000001");
        Assert.True(state.TryGetBlock("gone0000001", out _));
        Assert.Null(state.YtDlp.RejectedVersion);
    }

    [Theory]
    [InlineData("linux-musl-x64", true)]
    [InlineData("linux-musl-arm64", true)]
    [InlineData("alpine.3.20-x64", true)]
    [InlineData("linux-x64", false)]
    [InlineData("debian.13-x64", false)]
    [InlineData("ubuntu.24.04-arm64", false)]
    [InlineData("osx-arm64", false)]
    public void Musl_is_read_from_the_runtime_not_guessed_from_files(string runtimeIdentifier, bool musl) =>
        Assert.Equal(musl, YtDlpManager.IsMusl(runtimeIdentifier));

    // A stand-in GitHub and canary counter, as in YtDlpUpdateTests.
    private static (Rig Rig, YtDlpUpdateTests.FakeGitHub GitHub, Func<int> Canaries) UpdateRig()
    {
        var rig = new Rig();
        var gitHub = new YtDlpUpdateTests.FakeGitHub();
        rig.HttpFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(gitHub, disposeHandler: false));
        rig.YtDlp.Asset = () => gitHub.Asset;
        rig.YtDlp.UtcNow = () => new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var canaries = 0;
        rig.YtDlp.Canary = (_, _) => { canaries++; return Task.FromResult(Canary.Pass); };
        return (rig, gitHub, () => canaries);
    }
}
