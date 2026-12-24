using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeTrailers.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailers.Api;

[ApiController]
[Authorize]
[Route("Trailers")]
public sealed class TrailerHlsController : ControllerBase
{
    private static readonly string PluginVersion =
        typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static readonly string[] Features = ["hls", "prewarm", "complete-vod", "health-state"];

    /// <summary>
    /// Capability probe payload returned by <see cref="Health"/>.
    /// The JSON names are pinned lowercase to match what this endpoint has
    /// always emitted — Jellyfin serializes .NET property names verbatim, so
    /// without these attributes moving from an anonymous type to a record would
    /// silently rename every field and break existing clients.
    /// </summary>
    public sealed record HealthResponse(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("plugin")] string Plugin,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("features")] string[] Features,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("reason")] string? Reason,
        [property: JsonPropertyName("retryAfter")] DateTime? RetryAfterUtc);

    private readonly TrailerResolver _resolver;
    private readonly ILogger<TrailerHlsController> _logger;

    public TrailerHlsController(TrailerResolver resolver, ILogger<TrailerHlsController> logger)
    {
        _resolver = resolver;
        _logger = logger;
    }

    /// <summary>
    /// Cheap liveness probe so clients can detect plugin availability without
    /// triggering a resolve+remux. Returns 200 + a small JSON body when enabled.
    /// </summary>
    [HttpGet("health")]
    [HttpHead("health")]
    public IActionResult Health()
    {
        _logger.LogDebug("[YouTubeTrailers] health {Method} from UA='{UA}'",
            Request.Method, Request.Headers.UserAgent.ToString());
        if (Plugin.Instance is null || !Plugin.Instance.Configuration.Enabled)
        {
            return NotFound();
        }
        // Report the real assembly version, not a literal — clients use this for
        // capability negotiation and a hardcoded string goes stale silently.
        // `Features` lets a client detect optional behaviour without version
        // sniffing. Read from our OWN assembly rather than BasePlugin.Version,
        // whose signature differs across Jellyfin major versions.
        //
        // Always 200 while the plugin is enabled, and "status" stays "ready": the shipped
        // apps take any 200 as "the plugin is here" and cache that, and cached trailers do
        // still play. What a newer client can act on is "state": ready, paused (YouTube is
        // challenging this server; new trailers answer 404 at once until retryAfter) or
        // degraded (reason: no_ytdlp, disk_full, builds_failing).
        var health = _resolver.Health();
        return Ok(new HealthResponse("ready", "YouTubeTrailers", PluginVersion, Features,
            health.State, health.Reason, health.RetryAfterUtc));
    }

    /// <summary>
    /// Returns an AVPlayer-native fMP4 HLS (live event) playlist for a YouTube
    /// video ID. On a cache miss it starts the resolve+remux job and returns as
    /// soon as the first segment is ready; AVPlayer reloads the event playlist
    /// to pick up later segments until EXT-X-ENDLIST appears.
    /// </summary>
    [HttpGet("{videoId}/main.m3u8")]
    [HttpHead("{videoId}/main.m3u8")]
    [Produces("application/vnd.apple.mpegurl")]
    public async Task<IActionResult> GetPlaylist(
        [FromRoute] string videoId, [FromQuery(Name = "complete")] string? completeParam, [FromQuery] int? startWait, CancellationToken cancellationToken)
    {
        // Debug: a player reloads a still-building playlist every few seconds.
        _logger.LogDebug("[YouTubeTrailers] main.m3u8 {Method} for {VideoId} | UA='{UA}'",
            Request.Method, videoId, Request.Headers.UserAgent.ToString());
        // "true" is what the apps send; "1" is what the documentation used to say.
        var complete = completeParam == "1" || (bool.TryParse(completeParam, out var parsed) && parsed);
        if (Plugin.Instance is null || !Plugin.Instance.Configuration.Enabled)
        {
            return NotFound();
        }
        if (!TrailerResolver.IsValidVideoId(videoId))
        {
            return NotFound();
        }

        if (!await _resolver.StartIfNeededAsync(videoId, cancellationToken, requester: Requester()).ConfigureAwait(false))
        {
            return NotFound();
        }
        if (!await _resolver.WaitForPlayableAsync(videoId, cancellationToken).ConfigureAwait(false))
        {
            return NotFound();
        }

        // Full-screen clients pass ?complete=1 to get a finite VOD playlist (real
        // scrubber) instead of AVKit's live UI. Wait (bounded) for the remux to
        // finish; on timeout fall through and serve the still-live playlist so a
        // slow trailer still plays (it just shows the live UI as before).
        // Still building after the grace: hold the live playlist until playback from the
        // start can't overtake the build (or the wait ends), so the player never starts
        // a trailer it will have to pause.
        // HEAD is an availability check (clients probe before choosing a source): it never
        // waits for completion or a safe start, only the playable bundle above.
        if (complete && !HttpMethods.IsHead(Request.Method)
            && !await _resolver.WaitForCompleteAsync(videoId, cancellationToken).ConfigureAwait(false))
        {
            await _resolver.WaitForSafeStartAsync(videoId, startWait, cancellationToken).ConfigureAwait(false);
        }

        // Serving the playlist is the one unambiguous "this trailer was played"
        // signal, so it's where usage is recorded for age/LRU eviction. Segment
        // requests would be dozens of touches for the same play.
        _resolver.TouchAccess(videoId);

        var playlist = await System.IO.File.ReadAllTextAsync(_resolver.PlaylistPath(videoId), cancellationToken)
            .ConfigureAwait(false);
        playlist = TrailerResolver.FinalizePlaylistType(playlist);
        playlist = TrailerResolver.StableTargetDuration(playlist);
        playlist = TrailerResolver.PinStartToBeginning(playlist);
        playlist = TrailerResolver.InjectAuth(playlist, ExtractToken(Request));

        Response.Headers["Cache-Control"] = "no-store, max-age=0";
        return Content(playlist, "application/vnd.apple.mpegurl");
    }

    /// <summary>
    /// Serves an fMP4 init segment or media segment with HTTP range support.
    /// Waits briefly for a not-yet-written segment while its remux job is live.
    /// </summary>
    [HttpGet("{videoId}/{file:regex(^(init\\.mp4|seg\\d+\\.m4s)$)}")]
    [HttpHead("{videoId}/{file:regex(^(init\\.mp4|seg\\d+\\.m4s)$)}")]
    public async Task<IActionResult> GetSegment(
        [FromRoute] string videoId, [FromRoute] string file, CancellationToken cancellationToken)
    {
        // Debug-level: a single trailer is 20-40 segment GETs; keep it off the
        // default Info log to avoid spam, but available when diagnosing.
        _logger.LogDebug("[YouTubeTrailers] segment {Method} {File} for {VideoId} Range='{Range}'",
            Request.Method, file, videoId,
            string.IsNullOrEmpty(Request.Headers.Range.ToString()) ? "-" : Request.Headers.Range.ToString());
        if (Plugin.Instance is null || !Plugin.Instance.Configuration.Enabled)
        {
            return NotFound();
        }
        if (!TrailerResolver.IsValidVideoId(videoId))
        {
            return NotFound();
        }

        var path = _resolver.FilePath(videoId, file);
        if (!System.IO.File.Exists(path))
        {
            // ffmpeg may not have written this segment yet — wait while the job runs.
            if (!await _resolver.WaitForFileAsync(videoId, file, cancellationToken).ConfigureAwait(false))
            {
                // A finished bundle with a file missing: have it checked on its next request.
                _resolver.ReportMissing(videoId);
                return NotFound();
            }
        }
        _resolver.TouchServed(videoId);

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return File(stream, "video/mp4", enableRangeProcessing: true);
    }

    /// <summary>
    /// Fire-and-forget warm-up: starts the resolve+remux job and returns 202
    /// immediately. Both the hero carousel and Top Shelf call this when they
    /// pre-cache a video ID so the trailer is a warm hit by the time it plays.
    /// </summary>
    [HttpPost("{videoId}/prewarm")]
    public IActionResult Prewarm([FromRoute] string videoId)
    {
        if (Plugin.Instance is null || !Plugin.Instance.Configuration.Enabled)
        {
            return NotFound();
        }
        if (!TrailerResolver.IsValidVideoId(videoId))
        {
            return BadRequest();
        }

        // Detached from the request lifetime — must not be cancelled when the
        // POST returns. Errors are logged inside the resolver.
        var requester = Requester();
        _ = Task.Run(() => _resolver.StartIfNeededAsync(videoId, CancellationToken.None, "prewarm", requester: requester));
        return Accepted();
    }

    /// <summary>The signed-in user, for the per-user build limit.</summary>
    private string Requester() =>
        User.FindFirst("Jellyfin-UserId")?.Value
        ?? HttpContext.Connection.RemoteIpAddress?.ToString()
        ?? "unknown";

    private static string ExtractToken(HttpRequest request)
    {
        // `ApiKey` is what Jellyfin 12 clients send (legacy `api_key` is rejected
        // there once EnableLegacyAuthorization is off — which the 12 upgrade
        // migration forces). Older clients still send `api_key`; accept both.
        if (request.Query.TryGetValue("ApiKey", out var q) && !string.IsNullOrEmpty(q))
        {
            return q!;
        }
        if (request.Query.TryGetValue("api_key", out var legacy) && !string.IsNullOrEmpty(legacy))
        {
            return legacy!;
        }
        if (request.Headers.TryGetValue("X-Emby-Token", out var h) && !string.IsNullOrEmpty(h))
        {
            return h!;
        }
        return string.Empty;
    }
}
