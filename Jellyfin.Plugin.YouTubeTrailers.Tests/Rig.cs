using Jellyfin.Plugin.YouTubeTrailers.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

/// <summary>
/// A plugin instance and its services over a throwaway folder. The plugin keeps its
/// configuration in a static, so every test builds a fresh rig and tests never run in parallel.
/// </summary>
public sealed class Rig : IDisposable
{
    /// <param name="root">An earlier rig's folder, to act as the same server after a restart.</param>
    public Rig(string? root = null)
    {
        _ownsRoot = root is null;
        Root = root ?? Path.Combine(Path.GetTempPath(), "ytt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Paths = Substitute.For<IApplicationPaths>();
        Paths.DataPath.Returns(Path.Combine(Root, "data"));
        Paths.CachePath.Returns(Path.Combine(Root, "cache"));
        Paths.PluginConfigurationsPath.Returns(Path.Combine(Root, "config"));
        Paths.PluginsPath.Returns(Path.Combine(Root, "plugins"));
        var xml = Substitute.For<IXmlSerializer>();
        xml.DeserializeFromFile(default!, default!).ReturnsForAnyArgs(_ => throw new FileNotFoundException());
        Plugin = new Plugin(Paths, xml);
        Config.CacheDirectory = Path.Combine(Root, "trailers");
        Directory.CreateDirectory(Config.CacheDirectory);

        Encoder = Substitute.For<IMediaEncoder>();
        Encoder.EncoderPath.Returns("ffmpeg");
        HttpFactory = Substitute.For<IHttpClientFactory>();
        Library = Substitute.For<ILibraryManager>();
        State = new TrailerState(Paths, NullLogger<TrailerState>.Instance);
        YtDlp = new YtDlpManager(Paths, HttpFactory, NullLogger<YtDlpManager>.Instance, State);
        Tools = new ToolRunner(Encoder, YtDlp, NullLogger<ToolRunner>.Instance);
        Diagnostics = new TrailerDiagnostics(Tools, HttpFactory, NullLogger<TrailerDiagnostics>.Instance);
        Resolver = new TrailerResolver(NullLogger<TrailerResolver>.Instance, Paths, YtDlp, Tools, Diagnostics, State);
        Queue = new PrewarmQueue(Resolver, Library, NullLogger<PrewarmQueue>.Instance);
    }

    private readonly bool _ownsRoot;

    public string Root { get; }
    public IApplicationPaths Paths { get; }
    public Plugin Plugin { get; }
    public PluginConfiguration Config => Plugin.Configuration;
    public string CacheRoot => Config.CacheDirectory;
    public IMediaEncoder Encoder { get; }
    public IHttpClientFactory HttpFactory { get; }
    public ILibraryManager Library { get; }
    public YtDlpManager YtDlp { get; }
    public ToolRunner Tools { get; }
    public TrailerDiagnostics Diagnostics { get; }
    public TrailerState State { get; }
    public TrailerResolver Resolver { get; }
    public PrewarmQueue Queue { get; }

    /// <summary>Writes a finished bundle the way ffmpeg leaves one: playlist with ENDLIST, init, segments.</summary>
    public string WriteBundle(string videoId, int segments = 3, DateTime? writtenUtc = null, bool sidecar = true)
    {
        var dir = Path.Combine(CacheRoot, videoId);
        Directory.CreateDirectory(dir);
        var lines = new List<string>
        {
            "#EXTM3U", "#EXT-X-VERSION:7", "#EXT-X-TARGETDURATION:2", "#EXT-X-MEDIA-SEQUENCE:0",
            "#EXT-X-PLAYLIST-TYPE:EVENT", "#EXT-X-INDEPENDENT-SEGMENTS", "#EXT-X-MAP:URI=\"init.mp4\"",
        };
        File.WriteAllBytes(Path.Combine(dir, "init.mp4"), new byte[32]);
        for (var i = 0; i < segments; i++)
        {
            lines.Add("#EXTINF:2.000000,");
            lines.Add($"seg{i}.m4s");
            File.WriteAllBytes(Path.Combine(dir, $"seg{i}.m4s"), new byte[64]);
        }
        lines.Add("#EXT-X-ENDLIST");
        File.WriteAllText(Path.Combine(dir, "main.m3u8"), string.Join('\n', lines) + "\n");
        if (sidecar)
        {
            File.WriteAllText(Path.Combine(dir, "bundle.json"), "{\"VideoId\":\"" + videoId + "\"}");
        }
        if (writtenUtc is { } when)
        {
            foreach (var file in Directory.GetFiles(dir))
            {
                File.SetLastWriteTimeUtc(file, when);
            }
        }
        return dir;
    }

    /// <summary>
    /// Points the plugin at stand-ins for yt-dlp and ffmpeg (shell scripts, so these tests
    /// run on Linux and macOS only). The video id picks the behaviour: see the scripts.
    /// </summary>
    public bool UseFakeTools()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }
        var bin = Path.Combine(Root, "bin");
        Directory.CreateDirectory(bin);
        Calls = Path.Combine(bin, "calls.log");
        var ytDlp = Path.Combine(bin, "yt-dlp");
        var ffmpeg = Path.Combine(bin, "ffmpeg");
        // Kept as they are for a rig that acts as the same server after a restart: a
        // rewritten yt-dlp is a different yt-dlp, which rightly drops what was learned.
        if (!File.Exists(ytDlp)) { File.WriteAllText(ytDlp, FakeYtDlp.Replace("@CALLS@", Calls)); }
        if (!File.Exists(ffmpeg)) { File.WriteAllText(ffmpeg, FakeFfmpeg); }
        foreach (var file in new[] { ytDlp, ffmpeg })
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Config.YtDlpPath = ytDlp;
        Config.FfmpegPath = ffmpeg;
        return true;
    }

    public string Calls { get; private set; } = string.Empty;

    /// <summary>How many times the stand-in yt-dlp was asked to resolve a video.</summary>
    public int ResolveCalls => File.Exists(Calls) ? File.ReadAllLines(Calls).Count(l => l.StartsWith("resolve ", StringComparison.Ordinal)) : 0;

    public static async Task<bool> Eventually(Func<bool> condition, int seconds = 10)
    {
        for (var i = 0; i < seconds * 20; i++)
        {
            if (condition()) { return true; }
            await Task.Delay(50);
        }
        return condition();
    }

    // Prints what the real resolve prints: duration, title, live status, codecs, URLs.
    private const string FakeYtDlp = """
        #!/bin/sh
        [ "$1" = "--version" ] && { echo 2026.01.01; exit 0; }
        for a in "$@"; do last="$a"; done
        id="${last##*v=}"
        alt=no; case "$*" in *player_client=android_vr*) alt=yes;; esac
        echo "resolve $id alt=$alt" >> "@CALLS@"
        ok() { echo "$1"; echo '"A title"'; echo "\"$2\""; echo "\"$3\""; echo "\"$4\""; echo "http://fake.invalid/$id/v"; echo "http://fake.invalid/$id/a"; }
        case "$id" in
          hold*) sleep 3; ok 60 not_live avc1.640028 mp4a.40.2;;
          live*) ok 0 is_live avc1.640028 mp4a.40.2;;
          late*) [ "$alt" = yes ] && { ok 60 not_live avc1.640028 mp4a.40.2; exit 0; }; sleep 2; echo "ERROR: [youtube] $id: Video unavailable" >&2; exit 1;;
          long*) ok 36000 not_live avc1.640028 mp4a.40.2;;
          vp9o*) ok 60 not_live vp09.00.40.08 opus;;
          r429*) echo "ERROR: [youtube] $id: Unable to download webpage: HTTP Error 429: Too Many Requests" >&2; exit 1;;
          ubot*) [ "$alt" = yes ] && { echo "ERROR: [youtube] $id: Sign in to confirm you’re not a bot." >&2; exit 1; }; echo "ERROR: [youtube] $id: Video unavailable" >&2; exit 1;;
          bot0*) echo "ERROR: [youtube] $id: Sign in to confirm you’re not a bot. Use --cookies-from-browser or --cookies for the authentication." >&2; exit 1;;
          gone*) echo "ERROR: [youtube] $id: Video unavailable. This video has been removed by the uploader" >&2; exit 1;;
          retd*) [ "$alt" = yes ] && { ok 60 not_live avc1.640028 mp4a.40.2; exit 0; }; echo "ERROR: [youtube] $id: Video unavailable" >&2; exit 1;;
          extr*) [ "$alt" = yes ] && { ok 60 not_live avc1.640028 mp4a.40.2; exit 0; }; echo "ERROR: [youtube] $id: Unable to extract initial player response" >&2; exit 1;;
          *) ok 60 not_live avc1.640028 mp4a.40.2;;
        esac
        """;

    // Writes a bundle the way ffmpeg's HLS muxer does, in the working directory.
    private const string FakeFfmpeg = """
        #!/bin/sh
        case "$*" in *protocol=http*) exit 0;; *-version*) echo "ffmpeg version fake"; exit 0;; esac
        mode=ok; case "$*" in *invalid/stal*) mode=stall;; *invalid/slow*) mode=slow;; esac
        playlist() {
          { echo "#EXTM3U"; echo "#EXT-X-VERSION:7"; echo "#EXT-X-TARGETDURATION:2"; echo "#EXT-X-MEDIA-SEQUENCE:0"
            echo "#EXT-X-PLAYLIST-TYPE:EVENT"; echo "#EXT-X-INDEPENDENT-SEGMENTS"; echo '#EXT-X-MAP:URI="init.mp4"'
            n=0; while [ $n -le $1 ]; do echo "#EXTINF:2.000000,"; echo "seg$n.m4s"; n=$((n+1)); done
            [ "$2" = end ] && echo "#EXT-X-ENDLIST"; } > main.m3u8.tmp
          mv main.m3u8.tmp main.m3u8
        }
        printf init > init.mp4
        i=0
        while [ $i -lt 3 ]; do
          printf data > seg$i.m4s; playlist $i
          echo "out_time_us=$(( (i + 1) * 2000000 ))"; echo "progress=continue"
          [ "$mode" = stall ] && sleep 600
          [ "$mode" = slow ] && sleep 4
          i=$((i+1))
        done
        playlist 2 end
        echo "progress=end"
        """;

    public void Dispose()
    {
        Resolver.Shutdown();
        if (_ownsRoot)
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }
}
