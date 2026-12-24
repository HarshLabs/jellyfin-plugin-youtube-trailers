using Jellyfin.Plugin.YouTubeTrailers.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

public class FailureClassifierTests
{
    [Theory]
    // YouTube's wording, as yt-dlp prints it.
    [InlineData("ERROR: [youtube] x: Sign in to confirm you’re not a bot. Use --cookies-from-browser", FailureClass.BotCheck)]
    [InlineData("ERROR: [youtube] x: Video unavailable. This content isn't available, try again later. The current session has been rate-limited by YouTube for up to an hour.", FailureClass.BotCheck)]
    [InlineData("ERROR: unable to download video data: HTTP Error 429: Too Many Requests", FailureClass.BotCheck)]
    [InlineData("ERROR: [youtube] x: Sign in to confirm your age. This video may be inappropriate for some users.", FailureClass.Restricted)]
    [InlineData("ERROR: [youtube] x: The uploader has not made this video available in your country", FailureClass.Restricted)]
    [InlineData("ERROR: [youtube] x: Join this channel to get access to members-only content like this video", FailureClass.Restricted)]
    [InlineData("ERROR: [youtube] x: Private video. Sign in if you've been granted access to this video", FailureClass.Gone)]
    [InlineData("ERROR: [youtube] x: Video unavailable. This video has been removed by the uploader", FailureClass.Gone)]
    [InlineData("ERROR: [youtube] x: This video is no longer available because the YouTube account associated with this video has been terminated.", FailureClass.Gone)]
    [InlineData("ERROR: [youtube] x: This live event will begin in 3 hours.", FailureClass.Live)]
    [InlineData("ERROR: [youtube] x: Unable to extract initial player response", FailureClass.Extractor)]
    // What a retired client is told: reads like a dead video, is a stale yt-dlp.
    [InlineData("ERROR: [youtube] x: Video unavailable. The following content is not available on this app. Watch on the latest version of YouTube.", FailureClass.Extractor)]
    // "try again later" alone is not the rate-limit message.
    [InlineData("ERROR: [youtube] x: Something went wrong, please try again later", FailureClass.Other)]
    [InlineData("ERROR: [youtube] x: Requested format is not available. Use --list-formats", FailureClass.Extractor)]
    [InlineData("[https @ 0x55] HTTP error 403 Forbidden", FailureClass.Extractor)]
    [InlineData("ERROR: [youtube] x: Unable to download webpage: <urlopen error [Errno -3] Temporary failure in name resolution>", FailureClass.Network)]
    [InlineData("[tcp @ 0x7f] Connection to tcp://10.0.0.1:9 failed: Connection refused", FailureClass.Network)]
    [InlineData("something nobody has seen before", FailureClass.Other)]
    [InlineData("", FailureClass.Other)]
    public void Tool_output_is_sorted_into_the_right_class(string output, FailureClass expected) =>
        Assert.Equal(expected, FailureClassifier.Classify(output));

    [Fact]
    public void A_timeout_is_a_network_failure_whatever_was_printed() =>
        Assert.Equal(FailureClass.Network, FailureClassifier.Classify("Video unavailable", timedOut: true));
}

public class BuildSlotsTests
{
    [Fact]
    public async Task Background_work_shares_the_capacity_and_queues_beyond_it()
    {
        var slots = new BuildSlots(2);
        var a = slots.Enqueue(false); var b = slots.Enqueue(false); var c = slots.Enqueue(false);
        Assert.True(a.Held); Assert.True(b.Held); Assert.False(c.Held);
        Assert.Equal(1, slots.Waiting);

        slots.Release(a);
        await slots.WaitAsync(c, CancellationToken.None);
        Assert.True(c.Held);
    }

    [Fact]
    public void A_viewer_gets_a_slot_while_background_work_fills_the_capacity()
    {
        var slots = new BuildSlots(1);
        Assert.True(slots.Enqueue(false).Held);
        var queued = slots.Enqueue(false);
        Assert.False(queued.Held);

        Assert.True(slots.Enqueue(true).Held);

        slots.Promote(queued); // a viewer now wants the queued one
        Assert.True(queued.Held);
    }

    [Fact]
    public async Task Leaving_the_queue_frees_nothing_and_blocks_nobody()
    {
        var slots = new BuildSlots(1);
        var running = slots.Enqueue(false);
        var leaving = slots.Enqueue(false);
        var staying = slots.Enqueue(false);
        using var cts = new CancellationTokenSource();
        var wait = slots.WaitAsync(leaving, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);

        slots.Release(leaving); // releasing a ticket that never held a slot is harmless
        slots.Release(running);
        Assert.True(staying.Held);
    }

    [Fact]
    public void Raising_the_capacity_starts_queued_work_at_once()
    {
        var slots = new BuildSlots(1);
        slots.Enqueue(false);
        var queued = slots.Enqueue(false);
        slots.SetCapacity(2);
        Assert.True(queued.Held);
    }
}

public class TrailerStateTests
{
    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    [Fact]
    public void Repeated_removed_answers_block_for_longer_each_time_and_other_failures_keep_the_configured_time()
    {
        using var rig = new Rig();
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        rig.State.UtcNow = () => now;

        var hours = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var mark = rig.State.RecordFailure("gone0000001", FailureClass.Gone, "removed", TenMinutes);
            hours.Add((mark.UntilUtc - mark.WhenUtc).TotalHours);
            now = mark.UntilUtc.AddMinutes(1);
        }
        Assert.Equal(new[] { 1.0, 6, 24, 168, 168 }, hours);

        var other = rig.State.RecordFailure("othr0000001", FailureClass.Network, "timeout", TenMinutes);
        Assert.Equal(TenMinutes, other.UntilUtc - other.WhenUtc);
        Assert.True(rig.State.TryGetBlock("othr0000001", out _));
        now = now.AddMinutes(11);
        Assert.False(rig.State.TryGetBlock("othr0000001", out _));
    }

    [Fact]
    public void A_bot_check_pauses_for_longer_each_time_and_a_success_resets_it()
    {
        using var rig = new Rig();
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        rig.State.UtcNow = () => now;

        var minutes = new List<double>();
        for (var i = 0; i < 4; i++)
        {
            rig.State.RecordFailure("r4290000001", FailureClass.BotCheck, "429", TenMinutes, rateLimited: true);
            rig.State.RecordFailure("r4290000002", FailureClass.BotCheck, "429", TenMinutes, rateLimited: true); // same wave: no escalation
            var pause = rig.State.Pause;
            Assert.True(pause.Paused);
            minutes.Add((pause.UntilUtc - now).TotalMinutes);
            now = pause.UntilUtc.AddMinutes(1);
            Assert.False(rig.State.Pause.Paused);
        }
        Assert.Equal(new[] { 15.0, 60, 360, 360 }, minutes);

        rig.State.RecordSuccess("okay0000001");
        rig.State.RecordFailure("r4290000001", FailureClass.BotCheck, "429", TenMinutes, rateLimited: true);
        Assert.Equal(15, (rig.State.Pause.UntilUtc - now).TotalMinutes);

        // A build that was already running when the challenge came finishes: the pause stays.
        rig.State.RecordSuccess("okay0000002");
        Assert.True(rig.State.Pause.Paused);
    }

    [Fact]
    public void A_damaged_state_file_costs_only_what_was_learned()
    {
        using var rig = new Rig();
        var path = Path.Combine(rig.Paths.DataPath, "youtube-trailers", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");

        var state = new TrailerState(rig.Paths, NullLogger<TrailerState>.Instance);

        Assert.False(state.Pause.Paused);
        Assert.Empty(state.ActiveBlocks());
    }

    [Fact]
    public void Health_only_reports_failing_builds_when_the_pipeline_itself_keeps_failing()
    {
        using var rig = new Rig();
        for (var i = 0; i < 20; i++)
        {
            rig.State.RecordFailure($"gone00000{i:00}", FailureClass.Gone, "removed", TenMinutes);
        }
        Assert.False(rig.State.BuildsFailing); // a library full of dead links is not an outage

        for (var i = 0; i < 8; i++)
        {
            rig.State.RecordFailure($"extr00000{i:00}", FailureClass.Extractor, "broken", TenMinutes);
        }
        Assert.True(rig.State.BuildsFailing);
        rig.State.RecordSuccess("okay0000001");
        Assert.False(rig.State.BuildsFailing);
    }
}
