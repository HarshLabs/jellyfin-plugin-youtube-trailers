using System.Diagnostics;
using Jellyfin.Plugin.YouTubeTrailers.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

/// <summary>One test per defect from the 2026-12-24 review; each fails on 82e3dfd (1.2.6.0).</summary>
public class HardeningTests
{
    private static string Foreign(Rig rig, string name, DateTime writtenUtc)
    {
        var dir = Path.Combine(rig.CacheRoot, name);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "keep.txt");
        File.WriteAllText(file, "not ours");
        File.SetLastWriteTimeUtc(file, writtenUtc);
        return dir;
    }

    [Fact] // B1
    public void Prune_only_removes_our_bundles()
    {
        using var rig = new Rig();
        var old = DateTime.UtcNow.AddDays(-90);
        var photos = Foreign(rig, "FamilyPhotos", old);
        var looksLikeAnId = Foreign(rig, "backups2025", old); // 11 characters, but not our files
        var ours = rig.WriteBundle("aaaaaaaaaaa", writtenUtc: old);
        var legacy = rig.WriteBundle("bbbbbbbbbbb", writtenUtc: old, sidecar: false); // before 1.2.0: no bundle.json

        rig.Resolver.PruneCache(maxAgeDays: 30, maxBytes: 0);

        Assert.True(Directory.Exists(photos));
        Assert.True(Directory.Exists(looksLikeAnId));
        Assert.False(Directory.Exists(ours));
        Assert.False(Directory.Exists(legacy));
    }

    [Fact] // B1
    public void Clear_and_stats_only_touch_our_bundles()
    {
        using var rig = new Rig();
        var photos = Foreign(rig, "FamilyPhotos", DateTime.UtcNow);
        var looksLikeAnId = Foreign(rig, "backups2025", DateTime.UtcNow);
        var ours = rig.WriteBundle("aaaaaaaaaaa");

        Assert.Equal(1, rig.Resolver.CacheStats().Count);
        Assert.Equal(1, rig.Resolver.ClearCache());

        Assert.True(Directory.Exists(photos));
        Assert.True(Directory.Exists(looksLikeAnId));
        Assert.False(Directory.Exists(ours));
    }

    [Fact] // B7
    public async Task A_bundle_with_a_missing_segment_is_not_served_as_ready()
    {
        using var rig = new Rig();
        var dir = rig.WriteBundle("aaaaaaaaaaa", segments: 5);
        File.Delete(Path.Combine(dir, "seg3.m4s"));

        // No yt-dlp in the rig, so the rebuild this must trigger cannot succeed: "not ready" is the pass.
        Assert.False(await rig.Resolver.StartIfNeededAsync("aaaaaaaaaaa", CancellationToken.None));
    }

    [Fact] // B7, the other direction: an intact bundle from any earlier version stays ready
    public async Task An_intact_bundle_without_a_sidecar_is_served_as_is()
    {
        using var rig = new Rig();
        rig.WriteBundle("aaaaaaaaaaa", segments: 5, sidecar: false);

        Assert.True(await rig.Resolver.StartIfNeededAsync("aaaaaaaaaaa", CancellationToken.None));
    }

    [Theory] // B17
    [InlineData("abcdefghijk\n")]
    [InlineData("abcdefghij\n")]
    public void A_video_id_with_a_trailing_newline_is_invalid(string id)
    {
        Assert.False(TrailerResolver.IsValidVideoId(id));
        Assert.False(YouTubeLink.IsValidId(id));
    }

    [Fact] // B11
    public void Command_lines_shown_to_the_admin_hide_proxy_credentials()
    {
        var psi = new ProcessStartInfo { FileName = "ffmpeg" };
        foreach (var arg in new[] { "-http_proxy", "http://proxyuser:S3cretPw@10.0.0.1:3128", "-i", "http://example.invalid/v" })
        {
            psi.ArgumentList.Add(arg);
        }

        var shown = ToolRunner.Describe(psi);

        Assert.DoesNotContain("S3cretPw", shown);
        Assert.Contains("10.0.0.1:3128", shown);
    }

    [Fact] // B8
    public void The_target_duration_served_does_not_change_while_a_trailer_builds()
    {
        static string Playlist(int target) => $"#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:{target}\n#EXTINF:2.0,\nseg0.m4s\n";

        var served = new[] { 2, 3, 6, 8 }.Select(t => TrailerResolver.StableTargetDuration(Playlist(t))).ToList();

        Assert.All(served, p => Assert.Contains("#EXT-X-TARGETDURATION:10\n", p));
        Assert.Contains("#EXT-X-TARGETDURATION:12\n", TrailerResolver.StableTargetDuration(Playlist(12))); // never below a real segment
    }

    [Fact] // B23
    public void A_newly_added_series_is_queued()
    {
        using var rig = new Rig();
        rig.Config.PrewarmOnLibraryAdd = true;
        var listener = new LibraryAddListener(rig.Library, rig.Queue, NullLogger<LibraryAddListener>.Instance);
        listener.StartAsync(CancellationToken.None);

        rig.Library.ItemAdded += Raise.Event<EventHandler<ItemChangeEventArgs>>(
            rig.Library, new ItemChangeEventArgs { Item = new Series { Id = Guid.NewGuid(), Name = "A show" } });

        Assert.Equal(1, rig.Queue.PendingCount);
    }

    [Fact] // B21
    public void Episodes_are_not_queued_and_films_are()
    {
        using var rig = new Rig();
        rig.Config.PrewarmOnLibraryAdd = true;
        var listener = new LibraryAddListener(rig.Library, rig.Queue, NullLogger<LibraryAddListener>.Instance);
        listener.StartAsync(CancellationToken.None);

        rig.Library.ItemAdded += Raise.Event<EventHandler<ItemChangeEventArgs>>(
            rig.Library, new ItemChangeEventArgs { Item = new Episode { Id = Guid.NewGuid(), Name = "An episode" } });
        Assert.Equal(0, rig.Queue.PendingCount);

        rig.Library.ItemAdded += Raise.Event<EventHandler<ItemChangeEventArgs>>(
            rig.Library, new ItemChangeEventArgs { Item = new Movie { Id = Guid.NewGuid(), Name = "A film" } });
        Assert.Equal(1, rig.Queue.PendingCount);
    }
}
