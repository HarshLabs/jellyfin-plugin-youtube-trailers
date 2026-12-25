using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailers.Services;

/// <summary>
/// Shared plumbing for shelling out to yt-dlp and ffmpeg: binary resolution,
/// argument assembly (proxy + admin extra args), process execution, and
/// human-readable command rendering for the diagnostics UI.
///
/// Exists as its own service so <see cref="TrailerResolver"/> (which builds
/// trailers) and <see cref="TrailerDiagnostics"/> (which explains why a build
/// failed) can share it without depending on each other — the diagnose path
/// must be able to run the exact same commands the build path runs, otherwise
/// it isn't diagnosing the real thing.
/// </summary>
public sealed class ToolRunner
{
    private readonly IMediaEncoder _mediaEncoder;
    private readonly YtDlpManager _ytDlp;
    private readonly ILogger<ToolRunner> _logger;

    private static readonly System.Text.RegularExpressions.Regex UserInfoPattern = new(
        @"(?<=://)[^/@\s]+@", System.Text.RegularExpressions.RegexOptions.Compiled);

    public ToolRunner(IMediaEncoder mediaEncoder, YtDlpManager ytDlp, ILogger<ToolRunner> logger)
    {
        _mediaEncoder = mediaEncoder;
        _ytDlp = ytDlp;
        _logger = logger;
        _ytDlp.Canary = RunCanaryAsync;
    }

    /// <summary>
    /// The video the canary looks up: "Me at the zoo", the first video on YouTube. Public,
    /// 19 seconds, and as permanent as anything there.
    /// </summary>
    internal const string CanaryVideoId = "jNQXAC9IVRw";

    /// <summary>
    /// One real lookup with the given yt-dlp binary and the plugin's own settings. Only an
    /// answer that reached YouTube and could not be understood counts against the binary;
    /// a network error, a bot check or anything about the video itself is inconclusive.
    /// </summary>
    private async Task<YtDlpManager.CanaryResult> RunCanaryAsync(string exe, CancellationToken ct)
    {
        var psi = YtDlpPsiFor(exe, "-f", FormatSelectorFor(Plugin.Instance?.Configuration), "--print", "%(urls)s",
            $"https://www.youtube.com/watch?v={CanaryVideoId}");
        var (exit, stdout, stderr, timedOut) = await RunWithTimeoutAsync(psi, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (exit == 0 && stdout.Contains("http", StringComparison.OrdinalIgnoreCase))
        {
            return YtDlpManager.CanaryResult.Pass;
        }
        var failure = FailureClassifier.Classify(stderr, timedOut);
        _logger.LogInformation("[YouTubeTrailers] yt-dlp test lookup with {Exe}: {Class} — {Error}",
            Path.GetFileName(exe), failure, TailLines(stderr, 1));
        return failure is FailureClass.Extractor or FailureClass.Other
            ? YtDlpManager.CanaryResult.Fail
            : YtDlpManager.CanaryResult.Inconclusive;
    }

    // ── JavaScript runtime ─────────────────────────────────────────────────

    private readonly object _jsSync = new();
    private Task<JsRuntime>? _jsProbe;
    private DateTime _jsProbedUtc;

    /// <summary>A JavaScript runtime yt-dlp can use for YouTube. <c>Name</c> is deno, node or null.</summary>
    public sealed record JsRuntime(string? Name, string? Version);

    /// <summary>
    /// Which JavaScript runtime is installed, looked up at most every six hours and never on
    /// a request's path: callers get the last answer (none, until the first probe finishes).
    ///
    /// yt-dlp needs one for YouTube's full set of clients; without it it falls back to a
    /// limited mode it calls deprecated. It uses deno by itself when deno is on the PATH.
    /// Node.js (22 or newer) must be named with --js-runtimes, which the retry after an
    /// extractor-class failure does when only node is found (see <see cref="ResolveVideoAsync"/>).
    /// The plugin never downloads a runtime.
    /// </summary>
    public JsRuntime DetectedJsRuntime()
    {
        Task<JsRuntime> probe;
        lock (_jsSync)
        {
            if (_jsProbe is null || (_jsProbe.IsCompleted && DateTime.UtcNow - _jsProbedUtc > TimeSpan.FromHours(6)))
            {
                _jsProbedUtc = DateTime.UtcNow;
                _jsProbe = Task.Run(ProbeJsRuntimeAsync);
            }
            probe = _jsProbe;
        }
        return probe.IsCompletedSuccessfully ? probe.Result : new JsRuntime(null, null);
    }

    /// <summary>False until the first probe has an answer; nothing should be claimed before that.</summary>
    private bool JsRuntimeKnown
    {
        get { lock (_jsSync) { return _jsProbe is { IsCompletedSuccessfully: true }; } }
    }

    private static async Task<JsRuntime> ProbeJsRuntimeAsync()
    {
        var deno = await ProbeVersionAsync("deno", ["--version"], TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        if (deno.Ok)
        {
            return new JsRuntime("deno", deno.Version);
        }
        var node = await ProbeVersionAsync("node", ["--version"], TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        // "v22.17.0": yt-dlp supports Node.js 22 and newer.
        if (node.Ok && int.TryParse(node.Version!.TrimStart('v').Split('.')[0], out var major) && major >= 22)
        {
            return new JsRuntime("node", node.Version);
        }
        return new JsRuntime(null, null);
    }

    private static readonly string[] YtDlpConfigFiles =
    [
        "/etc/yt-dlp.conf", "/etc/yt-dlp/config", "/etc/yt-dlp/config.txt",
    ];

    /// <summary>The yt-dlp configuration files this server would make yt-dlp read (its documented user and system locations).</summary>
    internal static IEnumerable<string> YtDlpConfigFilesInUse()
    {
        var candidates = new List<string>(YtDlpConfigFiles);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config) && !string.IsNullOrEmpty(home))
        {
            config = Path.Combine(home, ".config");
        }
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        foreach (var root in new[] { config, appData })
        {
            if (!string.IsNullOrEmpty(root))
            {
                candidates.Add(Path.Combine(root, "yt-dlp.conf"));
                candidates.Add(Path.Combine(root, "yt-dlp", "config"));
                candidates.Add(Path.Combine(root, "yt-dlp", "config.txt"));
            }
        }
        if (!string.IsNullOrEmpty(home))
        {
            candidates.Add(Path.Combine(home, "yt-dlp.conf"));
            candidates.Add(Path.Combine(home, "yt-dlp.conf.txt"));
            candidates.Add(Path.Combine(home, ".yt-dlp", "config"));
            candidates.Add(Path.Combine(home, ".yt-dlp", "config.txt"));
        }
        return candidates.Where(File.Exists);
    }

    /// <summary>Things about this server's setup the admin should know, for the plugin's page. Plain sentences.</summary>
    public IReadOnlyList<string> Notes()
    {
        var notes = new List<string>();
        var cfg = Plugin.Instance?.Configuration;
        var js = DetectedJsRuntime();
        if (JsRuntimeKnown) notes.Add(js.Name switch
        {
            "deno" => $"JavaScript runtime for yt-dlp: {js.Version}.",
            "node" => $"JavaScript runtime found: Node.js {js.Version}. It is used when a lookup fails the way a YouTube change does and is tried again; using it for every lookup would make every new trailer slower to start. yt-dlp uses deno by itself if you install that instead.",
            _ => "No JavaScript runtime (deno, or Node.js 22+) was found on this server. yt-dlp works without one today, in a limited mode it calls deprecated; installing deno where Jellyfin runs (inside the container, for Docker) keeps trailers working if YouTube drops that mode.",
        });
        foreach (var file in YtDlpConfigFilesInUse())
        {
            notes.Add($"yt-dlp also reads the configuration file {file} on this server; its options apply to every lookup the plugin makes.");
        }
        if (cfg?.Proxy?.TrimStart().StartsWith("socks", StringComparison.OrdinalIgnoreCase) == true)
        {
            notes.Add("The proxy is a SOCKS proxy. yt-dlp uses it, but ffmpeg cannot, so the video itself is downloaded without the proxy; use an HTTP proxy to cover both.");
        }
        return notes;
    }

    public string? ResolveYtDlp() => _ytDlp.Resolve();

    /// <summary>
    /// Resolves a usable ffmpeg. Jellyfin's EncoderPath is often the bare name
    /// "ffmpeg" (resolved via PATH at launch), which File.Exists can't validate
    /// — so prefer absolute candidates that exist, falling back to a bare name
    /// (Process resolves it via PATH) only as a last resort.
    /// </summary>
    public string? ResolveFfmpeg()
    {
        var configured = Plugin.Instance?.Configuration.FfmpegPath;
        string?[] candidates =
        {
            string.IsNullOrWhiteSpace(configured) ? null : configured,
            _mediaEncoder.EncoderPath,
            "/opt/homebrew/bin/ffmpeg",
            "/usr/local/bin/ffmpeg",
            "/usr/bin/ffmpeg",
        };
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && c.Contains('/') && File.Exists(c))
            {
                return c;
            }
        }
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                return c;
            }
        }
        return null;
    }

    /// <summary>The raw EncoderPath Jellyfin reports, for the diagnostics view.</summary>
    public string EncoderPath => _mediaEncoder.EncoderPath ?? string.Empty;

    /// <summary>
    /// Builds a yt-dlp invocation carrying the plugin's standard flags plus the
    /// admin's configured proxy and extra arguments, so every caller (resolve,
    /// probe, diagnose) hits YouTube with an identical configuration.
    /// </summary>
    public ProcessStartInfo? YtDlpPsi(params string[] extraArgs)
    {
        var path = ResolveYtDlp();
        return path is null ? null : YtDlpPsiFor(path, extraArgs);
    }

    /// <summary>The same invocation with a specific binary (the canary tests a staged or previous copy).</summary>
    public ProcessStartInfo YtDlpPsiFor(string path, params string[] extraArgs)
    {
        var cfg = Plugin.Instance?.Configuration;
        var psi = new ProcessStartInfo
        {
            FileName = path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--no-playlist");
        if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.Proxy))
        {
            psi.ArgumentList.Add("--proxy");
            psi.ArgumentList.Add(cfg.Proxy);
        }
        // Cookies: a file wins over a browser profile, because the file is the
        // option that actually works on headless servers and in containers.
        if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.CookiesFile))
        {
            psi.ArgumentList.Add("--cookies");
            psi.ArgumentList.Add(cfg.CookiesFile);
        }
        else if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.CookiesFromBrowser))
        {
            psi.ArgumentList.Add("--cookies-from-browser");
            psi.ArgumentList.Add(cfg.CookiesFromBrowser);
        }
        // Admin free-form args go last so they can override anything above.
        foreach (var arg in SplitArgs(cfg?.YtDlpArguments))
        {
            psi.ArgumentList.Add(arg);
        }
        foreach (var arg in extraArgs)
        {
            psi.ArgumentList.Add(arg);
        }
        return psi;
    }

    /// <summary>
    /// Splits a configured argument string into individual args, honoring simple
    /// double-quotes so values with spaces (e.g. a cookies path) stay intact.
    /// </summary>
    public static IEnumerable<string> SplitArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
        {
            yield break;
        }
        var sb = new StringBuilder();
        var inQuotes = false;
        foreach (var c in args)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
            }
            else
            {
                sb.Append(c);
            }
        }
        if (sb.Length > 0) { yield return sb.ToString(); }
    }

    /// <summary>
    /// Renders a command line for the admin UI / verbose log. Signed googlevideo
    /// URLs are truncated: they're 1-2 KB of query string, they leak the
    /// server's IP binding, and the host + itag is the only part that helps
    /// when reading a failure.
    /// </summary>
    public static string Describe(ProcessStartInfo psi)
    {
        var parts = new List<string> { Quote(Path.GetFileName(psi.FileName)) };
        foreach (var a in psi.ArgumentList)
        {
            parts.Add(Quote(Shorten(a)));
        }
        return string.Join(' ', parts);

        static string Quote(string s) => s.Contains(' ', StringComparison.Ordinal) ? $"\"{s}\"" : s;

        static string Shorten(string a)
        {
            // A proxy URL may carry a user name and password; this text reaches the
            // failure log, the server log and the admin API.
            a = UserInfoPattern.Replace(a, "***@");
            if (a.Length <= 120 || !a.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return a;
            }
            var q = a.IndexOf('?', StringComparison.Ordinal);
            var head = q > 0 ? a[..q] : a[..120];
            return head + "?…(" + a.Length + " chars)";
        }
    }

    /// <summary>Runs a process to completion, capturing stdout/stderr. Kills the tree on cancellation.</summary>
    public static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(
        ProcessStartInfo psi, CancellationToken ct)
    {
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw;
        }
        return (process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Runs a process with a wall-clock cap, returning a timeout marker instead of throwing.</summary>
    public async Task<(int Exit, string Stdout, string Stderr, bool TimedOut)> RunWithTimeoutAsync(
        ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct)
    {
        if (Plugin.Instance?.Configuration.VerboseLogging == true)
        {
            _logger.LogInformation("[YouTubeTrailers] exec: {Command}", Describe(psi));
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var (exit, stdout, stderr) = await RunAsync(psi, cts.Token).ConfigureAwait(false);
            return (exit, stdout, stderr, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (-1, string.Empty, $"timed out after {timeout.TotalSeconds:0}s", true);
        }
    }

    /// <summary>
    /// Result of asking yt-dlp to resolve a video: the direct media URL(s) for
    /// the configured format selector plus the metadata the UI needs (title for
    /// labelling a job, duration so ffmpeg progress can be turned into a
    /// percentage). Carries the failure detail too, so callers can record a
    /// useful diagnostic instead of a bare "returned no URLs".
    /// </summary>
    public sealed record ResolvedVideo(
        string[] Urls,
        double? DurationSeconds,
        string? Title,
        int Exit,
        string Stderr,
        string Command,
        bool TimedOut)
    {
        public bool Ok => Urls.Length is 1 or 2;

        /// <summary>yt-dlp's live_status: not_live, was_live, is_live, is_upcoming, post_live; null when unknown.</summary>
        public string? LiveStatus { get; init; }

        public string? VideoCodec { get; init; }

        public string? AudioCodec { get; init; }
    }

    /// <summary>
    /// The YouTube client used for the one retry after an extractor-class failure. yt-dlp's
    /// defaults are tv_samsung and visionos (yt_dlp/extractor/youtube/_video.py); android_vr
    /// is a different code path that needs no JavaScript runtime.
    /// </summary>
    internal const string AlternateClientArg = "youtube:player_client=android_vr";

    /// <summary>False when the admin already chose a client in the extra arguments; theirs is not overridden.</summary>
    public static bool CanTryAlternateClient =>
        Plugin.Instance?.Configuration.YtDlpArguments?.Contains("player_client", StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>
    /// Runs the production resolve: the admin's format selector, plus title and
    /// duration in the same invocation (one yt-dlp round trip, not three).
    /// Output is parsed positionally-but-defensively — any line that looks like
    /// a URL is a media URL, everything else fills the metadata slots in the
    /// order the --print flags were given.
    /// </summary>
    /// <summary>
    /// Turns the friendly quality preset into a yt-dlp format selector.
    ///
    /// Every preset pins <c>avc1</c> video + <c>mp4a</c> audio deliberately: those
    /// are what Apple hardware decodes and, crucially, what can be stream-copied
    /// into fMP4 without re-encoding. Allowing VP9/AV1/Opus here would silently
    /// turn a ~0-CPU remux into a full transcode. Each preset still falls back
    /// through <c>best[ext=mp4]</c> to <c>best</c> so an oddly-encoded video
    /// still produces something rather than failing outright.
    /// </summary>
    public static string FormatSelectorFor(PluginConfiguration? cfg)
    {
        var preset = (cfg?.QualityPreset ?? "1080p").Trim().ToLowerInvariant();
        if (preset == "custom")
        {
            return string.IsNullOrWhiteSpace(cfg?.FormatSelector)
                ? HeightCappedSelector(1080)
                : cfg!.FormatSelector;
        }
        return preset switch
        {
            "best" => "bestvideo[vcodec^=avc1]+bestaudio[acodec^=mp4a]/best[ext=mp4]/best",
            "720p" => HeightCappedSelector(720),
            "480p" => HeightCappedSelector(480),
            _ => HeightCappedSelector(1080),
        };
    }

    private static string HeightCappedSelector(int height) =>
        $"bestvideo[height<={height}][vcodec^=avc1]+bestaudio[acodec^=mp4a]/best[ext=mp4]/best";

    public async Task<ResolvedVideo> ResolveVideoAsync(string videoId, CancellationToken ct, bool alternateClient = false)
    {
        var cfg = Plugin.Instance?.Configuration;
        var selector = FormatSelectorFor(cfg);

        var args = new List<string>
        {
            "-f", selector,
            "--print", "%(duration)j",
            "--print", "%(title)j",
            "--print", "%(live_status)j",
            "--print", "%(vcodec)j",
            "--print", "%(acodec)j",
            "--print", "%(urls)s",
        };
        if (alternateClient)
        {
            args.Add("--extractor-args");
            args.Add(AlternateClientArg);
            // yt-dlp finds deno by itself; Node.js has to be named. Only here, on the retry:
            // measured on a 4-core server, a lookup with Node.js took 12.4 s against 6.0 to
            // 6.8 s without (yt-dlp then asks two YouTube clients and solves their JavaScript
            // challenges), so naming it on every lookup would make every cold trailer slower.
            if (DetectedJsRuntime().Name == "node"
                && cfg?.YtDlpArguments?.Contains("js-runtimes", StringComparison.OrdinalIgnoreCase) != true)
            {
                args.Add("--js-runtimes");
                args.Add("node");
            }
        }
        args.Add($"https://www.youtube.com/watch?v={videoId}");
        var psi = YtDlpPsi(args.ToArray());
        if (psi is null)
        {
            return new ResolvedVideo([], null, null, -1,
                "no usable yt-dlp (configured path missing and managed binary not installed)",
                "yt-dlp (not found)", false);
        }

        var command = Describe(psi);
        var (exit, stdout, stderr, timedOut) =
            await RunWithTimeoutAsync(psi, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);

        var urls = new List<string>();
        var meta = new List<string>();
        foreach (var raw in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                urls.Add(line);
            }
            else
            {
                meta.Add(line);
            }
        }

        double? duration = meta.Count > 0 ? ParseJsonNumber(meta[0]) : null;
        string? title = meta.Count > 1 ? ParseJsonString(meta[1]) : null;
        return new ResolvedVideo(urls.ToArray(), duration, title, exit, stderr, command, timedOut)
        {
            LiveStatus = meta.Count > 2 ? ParseJsonString(meta[2]) : null,
            VideoCodec = meta.Count > 3 ? ParseJsonString(meta[3]) : null,
            AudioCodec = meta.Count > 4 ? ParseJsonString(meta[4]) : null,
        };
    }

    /// <summary>Parses a <c>%(field)j</c> value as a number; yt-dlp emits bare <c>null</c> / <c>NA</c> for missing fields.</summary>
    public static double? ParseJsonNumber(string s)
    {
        s = s.Trim().Trim('"');
        if (s.Length == 0 || s is "null" or "NA" or "none")
        {
            return null;
        }
        return double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>Parses a <c>%(field)j</c> value as a string, unwrapping the JSON quoting/escapes.</summary>
    public static string? ParseJsonString(string s)
    {
        s = s.Trim();
        if (s.Length == 0 || s is "null" or "NA" or "none")
        {
            return null;
        }
        if (s.StartsWith('"'))
        {
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<string>(s);
            }
            catch (System.Text.Json.JsonException)
            {
                // Fall through to the raw value — a malformed line is still
                // better shown than swallowed.
            }
        }
        return s;
    }

    /// <summary>
    /// Result of asking a binary for its version. <see cref="Version"/> is null
    /// when the probe didn't produce one; <see cref="Detail"/> always says why
    /// in words an admin can act on.
    /// </summary>
    public sealed record VersionProbe(string? Version, string Detail)
    {
        public bool Ok => Version is not null;
    }

    /// <summary>
    /// Runs <c>&lt;binary&gt; --version</c> (or equivalent) and returns the first
    /// output line.
    ///
    /// Explicitly does NOT collapse every failure into "error": a missing file,
    /// a wrong-architecture binary, a slow first start, and a non-zero exit all
    /// need different fixes, and "error" in the dashboard sent an admin looking
    /// at the wrong thing. The timeout is generous because self-extracting
    /// standalone builds (yt-dlp's PyInstaller binaries) unpack on first run and
    /// can take several seconds on a cold cache.
    /// </summary>
    public static async Task<VersionProbe> ProbeVersionAsync(
        string exe, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        if (exe.Contains(Path.DirectorySeparatorChar) && !File.Exists(exe))
        {
            return new VersionProbe(null, $"{exe} does not exist.");
        }
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var (exit, stdout, stderr) = await RunAsync(psi, cts.Token).ConfigureAwait(false);
            var first = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

            if (exit == 0 && first is not null)
            {
                return new VersionProbe(first, first);
            }
            if (exit != 0)
            {
                var tail = TailLines(stderr, 5);
                return new VersionProbe(null,
                    $"exited {exit}" + (tail.Length > 0 ? $": {tail}" : " with no error output."));
            }
            return new VersionProbe(null, "exited 0 but printed nothing.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new VersionProbe(null,
                $"did not respond within {timeout.TotalSeconds:0}s. Self-extracting builds are slow on their "
                + "first run; try again, and check that the server can write to its temp directory.");
        }
        catch (Exception ex)
        {
            // The interesting case: the OS refused to launch it at all (wrong
            // architecture, missing loader, quarantined, not executable).
            return new VersionProbe(null, $"could not be launched — {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Keeps the last <paramref name="maxLines"/> lines of a tool's stderr — enough to explain a failure without storing megabytes.</summary>
    public static string TailLines(string text, int maxLines = 20)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Trim().Length > 0)
            .ToList();
        return lines.Count <= maxLines
            ? string.Join('\n', lines)
            : string.Join('\n', lines.Skip(lines.Count - maxLines));
    }
}
