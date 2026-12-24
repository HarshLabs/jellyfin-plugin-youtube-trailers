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
    public Rig()
    {
        Root = Path.Combine(Path.GetTempPath(), "ytt-tests-" + Guid.NewGuid().ToString("N"));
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
        YtDlp = new YtDlpManager(Paths, HttpFactory, NullLogger<YtDlpManager>.Instance);
        Tools = new ToolRunner(Encoder, YtDlp, NullLogger<ToolRunner>.Instance);
        Diagnostics = new TrailerDiagnostics(Tools, HttpFactory, NullLogger<TrailerDiagnostics>.Instance);
        Resolver = new TrailerResolver(NullLogger<TrailerResolver>.Instance, Paths, YtDlp, Tools, Diagnostics);
        Queue = new PrewarmQueue(Resolver, Library, NullLogger<PrewarmQueue>.Instance);
    }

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

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
    }
}
