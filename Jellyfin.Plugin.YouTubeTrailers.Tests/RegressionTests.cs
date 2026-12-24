using Jellyfin.Plugin.YouTubeTrailers.Services;
using Xunit;

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

/// <summary>Behaviour of 1.2.6.0 that must not change; all of these pass on 82e3dfd.</summary>
public class RegressionTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://m.youtube.com/watch?feature=share&v=dQw4w9WgXcQ&t=3", "dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?si=abc", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("  dQw4w9WgXcQ  ", "dQw4w9WgXcQ")]
    [InlineData("https://vimeo.com/123456789", null)]
    [InlineData("https://www.youtube.com/playlist?list=PLxxxxxxxxxxxxxxxx", null)]
    [InlineData("", null)]
    public void Trailer_links_resolve_to_their_video_id(string link, string? expected) =>
        Assert.Equal(expected, YouTubeLink.ExtractId(link));

    private const string Live =
        "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:EVENT\n"
        + "#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:2.000000,\nseg0.m4s\n#EXTINF:2.000000,\nseg1.m4s\n";

    [Fact]
    public void Segment_uris_carry_the_callers_token()
    {
        var signed = TrailerResolver.InjectAuth(Live, "abc123");
        Assert.Contains("URI=\"init.mp4?ApiKey=abc123\"", signed);
        Assert.Contains("\nseg0.m4s?ApiKey=abc123\n", signed);
        Assert.Contains("\nseg1.m4s?ApiKey=abc123\n", signed);
        Assert.Equal(Live, TrailerResolver.InjectAuth(Live, string.Empty));
    }

    [Fact]
    public void A_finished_playlist_is_served_as_vod_and_a_live_one_starts_at_zero()
    {
        var done = Live + "#EXT-X-ENDLIST\n";
        Assert.Contains("#EXT-X-PLAYLIST-TYPE:VOD", TrailerResolver.FinalizePlaylistType(done));
        Assert.Contains("#EXT-X-PLAYLIST-TYPE:EVENT", TrailerResolver.FinalizePlaylistType(Live));
        Assert.StartsWith("#EXTM3U\n#EXT-X-START:TIME-OFFSET=0,PRECISE=YES\n", TrailerResolver.PinStartToBeginning(Live));
        Assert.Equal(done, TrailerResolver.PinStartToBeginning(done));
    }

    [Theory]
    [InlineData(1, 120.0, 1, false)]   // too early to judge
    [InlineData(30, 120.0, 5, true)]   // far faster than playback
    [InlineData(8, 120.0, 10, false)]  // 0.8x: playback would catch up
    [InlineData(100, 120.0, 100, true)] // 0.85x, but close enough to the end
    [InlineData(10, null, 5, true)]    // unknown length, clearly faster than real time
    [InlineData(5, null, 5, false)]
    public void Safe_start_only_when_playback_cannot_overtake_the_build(double built, double? duration, double elapsed, bool safe) =>
        Assert.Equal(safe, TrailerResolver.IsSafeToStart(built, duration, elapsed));

    [Fact]
    public void Presets_pin_h264_and_aac()
    {
        Assert.Equal("bestvideo[height<=1080][vcodec^=avc1]+bestaudio[acodec^=mp4a]/best[ext=mp4]/best",
            ToolRunner.FormatSelectorFor(new PluginConfiguration()));
        Assert.Contains("height<=720", ToolRunner.FormatSelectorFor(new PluginConfiguration { QualityPreset = "720p" }));
        Assert.Equal("x", ToolRunner.FormatSelectorFor(new PluginConfiguration { QualityPreset = "custom", FormatSelector = "x" }));
    }

    [Fact]
    public void Extra_arguments_split_on_spaces_and_keep_quoted_values_whole() =>
        Assert.Equal(new[] { "--cookies", "/a b/c.txt", "--x" }, ToolRunner.SplitArgs("--cookies \"/a b/c.txt\"  --x"));

    [Fact]
    public void A_fallback_host_is_only_offered_for_googlevideo_urls_that_name_one()
    {
        Assert.True(TrailerResolver.HasFallbackCandidate(
            ["https://rr3---sn-aaaa.googlevideo.com/videoplayback?mn=sn-aaaa,sn-bbbb&fvip=2"]));
        Assert.False(TrailerResolver.HasFallbackCandidate(
            ["https://rr3---sn-aaaa.googlevideo.com/videoplayback?mn=sn-aaaa"]));
        Assert.False(TrailerResolver.HasFallbackCandidate(["https://example.invalid/v?mn=a,b"]));
    }
}
