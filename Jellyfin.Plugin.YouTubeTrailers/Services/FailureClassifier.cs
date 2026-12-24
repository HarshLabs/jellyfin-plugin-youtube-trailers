using System;

namespace Jellyfin.Plugin.YouTubeTrailers.Services;

/// <summary>Why a trailer could not be built. Each class has its own retry policy (see <see cref="TrailerState"/>).</summary>
public enum FailureClass
{
    /// <summary>Unrecognised. Short retry, as before.</summary>
    Other,
    /// <summary>Timeouts, DNS, refused or stalled connections.</summary>
    Network,
    /// <summary>yt-dlp could not read YouTube's player, or YouTube refused the URLs it produced: a stale yt-dlp.</summary>
    Extractor,
    /// <summary>Removed, private, account terminated.</summary>
    Gone,
    /// <summary>Region-blocked, age-gated, members-only: needs a proxy or cookies.</summary>
    Restricted,
    /// <summary>YouTube is challenging or rate-limiting this server. Pauses every lookup, not one video.</summary>
    BotCheck,
    /// <summary>Longer than the configured limit.</summary>
    TooLong,
    /// <summary>A live stream or a premiere that has not started.</summary>
    Live,
    /// <summary>No H.264/HEVC + AAC stream to copy, so Apple players could not play the result.</summary>
    Codec,
    /// <summary>No room on the cache drive.</summary>
    DiskFull,
}

/// <summary>
/// Sorts a failure into a <see cref="FailureClass"/> from the tool's error output.
///
/// The phrases are YouTube's own playability reasons, which yt-dlp passes through
/// (yt_dlp/extractor/youtube/_video.py, where it raises "no formats"), plus yt-dlp's and
/// ffmpeg's wording for transport errors. Order matters: YouTube's rate-limit message also
/// begins "Video unavailable", and "Sign in to confirm your age" must not be read as the
/// bot check "Sign in to confirm you're not a bot".
/// </summary>
public static class FailureClassifier
{
    private static readonly string[] BotCheck =
    [
        "confirm you're not a bot", "content isn't available, try again later", "rate-limited by youtube", "captcha challenge",
        "http error 429", "too many requests",
    ];

    private static readonly string[] Restricted =
    [
        "confirm your age", "age-restricted", "inappropriate for some users",
        "available in your country", "blocked it in your country",
        "members-only", "join this channel", "music premium", "requires payment", "please sign in",
    ];

    private static readonly string[] Live =
    [
        "live event will begin", "premieres in", "this live event has ended",
    ];

    private static readonly string[] Gone =
    [
        "private video", "video unavailable", "this video is unavailable", "has been removed",
        "has been terminated", "no longer available", "account associated with this video",
    ];

    private static readonly string[] Extractor =
    [
        // What YouTube answers a client version it has retired: looks like a dead video, is a stale yt-dlp.
        "not available on this app", "watch on the latest version of youtube",
        "unable to extract", "nsig extraction failed", "signature extraction failed", "player response",
        "precondition check failed", "needs to be reloaded", "requested format is not available",
        "http error 403", "403 forbidden", "failed to extract",
    ];

    private static readonly string[] Network =
    [
        "timed out", "name resolution", "getaddrinfo", "name or service not known", "connection refused",
        "connection reset", "network is unreachable", "unable to download webpage", "unable to connect to proxy",
        "ssl", "eof occurred", "i/o error", "end of file",
    ];

    public static FailureClass Classify(string? errorOutput, bool timedOut = false)
    {
        if (timedOut)
        {
            return FailureClass.Network;
        }
        // YouTube writes a typographic apostrophe in "you’re".
        var text = (errorOutput ?? string.Empty).Replace('\u2019', '\'');
        if (Has(text, BotCheck)) { return FailureClass.BotCheck; }
        if (Has(text, Restricted)) { return FailureClass.Restricted; }
        if (Has(text, Live)) { return FailureClass.Live; }
        if (Has(text, Extractor)) { return FailureClass.Extractor; }
        if (Has(text, Gone)) { return FailureClass.Gone; }
        if (Has(text, Network)) { return FailureClass.Network; }
        return FailureClass.Other;
    }

    /// <summary>
    /// Whether the output is YouTube plainly saying this address is rate-limited (HTTP 429,
    /// or yt-dlp's "rate-limited by YouTube for up to an hour"), as opposed to the
    /// "confirm you're not a bot" prompt, which single videos also get.
    /// </summary>
    public static bool IsRateLimit(string? errorOutput) =>
        Has(errorOutput ?? string.Empty, ["http error 429", "too many requests", "rate-limited by youtube"]);

    private static bool Has(string text, string[] phrases)
    {
        foreach (var phrase in phrases)
        {
            if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
