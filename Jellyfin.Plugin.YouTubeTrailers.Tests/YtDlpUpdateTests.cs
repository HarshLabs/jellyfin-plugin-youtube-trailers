using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.YouTubeTrailers.Services;
using NSubstitute;
using Xunit;
using Canary = Jellyfin.Plugin.YouTubeTrailers.Services.YtDlpManager.CanaryResult;

namespace Jellyfin.Plugin.YouTubeTrailers.Tests;

/// <summary>
/// The managed yt-dlp's install and update path against a stand-in for GitHub. The
/// "binaries" are shell scripts that print their version (Linux and macOS only).
/// </summary>
public class YtDlpUpdateTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    internal sealed class FakeGitHub : HttpMessageHandler
    {
        public string Latest = "2026.12.01";
        public string Asset = "yt-dlp_linux";
        public bool CorruptChecksum;
        public int Downloads;

        public static byte[] Script(string version) => Encoding.ASCII.GetBytes($"#!/bin/sh\necho {version}\n");

        private byte[] AssetBytes(string tag)
        {
            if (!Asset.EndsWith(".zip", StringComparison.Ordinal))
            {
                return Script(tag);
            }
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var exe = zip.CreateEntry(Asset[..^4]).Open()) { exe.Write(Script(tag)); }
                using (var lib = zip.CreateEntry("_internal/lib.so").Open()) { lib.Write([1, 2, 3]); }
            }
            return buffer.ToArray();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                // GitHub redirects "latest" to the tag; HttpClient reports the final address.
                response.RequestMessage = new HttpRequestMessage(HttpMethod.Head, $"https://github.com/yt-dlp/yt-dlp/releases/tag/{Latest}");
                return Task.FromResult(response);
            }
            var parts = url.Split("/releases/download/")[1].Split('/');
            var (tag, file) = (parts[0], parts[1]);
            if (file == "SHA2-256SUMS")
            {
                var hash = Convert.ToHexString(SHA256.HashData(CorruptChecksum ? [0] : AssetBytes(tag))).ToLowerInvariant();
                response.Content = new StringContent($"{new string('0', 64)}  yt-dlp.exe\n{hash}  {Asset}\n");
            }
            else if (file == Asset)
            {
                Downloads++;
                response.Content = new ByteArrayContent(AssetBytes(tag));
            }
            else
            {
                response.StatusCode = HttpStatusCode.NotFound;
            }
            return Task.FromResult(response);
        }
    }

    private static (Rig Rig, FakeGitHub GitHub, Dictionary<string, Canary> Verdicts) Setup(string now = "2026-12-10")
    {
        var rig = new Rig();
        var gitHub = new FakeGitHub();
        rig.HttpFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(gitHub, disposeHandler: false));
        rig.YtDlp.Asset = () => gitHub.Asset;
        rig.YtDlp.UtcNow = () => DateTime.Parse(now + "T12:00:00Z").ToUniversalTime();
        // The canary's verdict per version; the stand-in binary's only content is its version.
        var verdicts = new Dictionary<string, Canary>();
        rig.YtDlp.Canary = (exe, _) => Task.FromResult(
            verdicts.FirstOrDefault(v => File.ReadAllText(exe).Contains(v.Key, StringComparison.Ordinal), new("", Canary.Pass)).Value);
        return (rig, gitHub, verdicts);
    }

    private static Task<string?> Installed(Rig rig) => rig.YtDlp.InstalledVersionAsync(None);

    [Fact]
    public async Task A_first_install_is_checked_against_the_published_checksum()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, _) = Setup();
        using var _rig = rig;

        gitHub.CorruptChecksum = true;
        await rig.YtDlp.EnsureAsync(None);
        Assert.Null(await Installed(rig));

        gitHub.CorruptChecksum = false;
        await rig.YtDlp.EnsureAsync(None);
        Assert.Equal("2026.12.01", await Installed(rig));
    }

    [Fact]
    public async Task A_routine_update_waits_two_days_then_installs_and_keeps_the_previous_copy()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, _) = Setup();
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);

        gitHub.Latest = "2026.12.09";
        Assert.False((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated); // one day old
        Assert.Equal("2026.12.01", await Installed(rig));

        rig.YtDlp.UtcNow = () => new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        Assert.Equal("2026.12.09", await Installed(rig));
        Assert.Contains("2026.12.01", File.ReadAllText(Path.Combine(Path.GetDirectoryName(rig.YtDlp.ManagedPath)!, "yt-dlp.prev")));
    }

    [Fact]
    public async Task A_release_that_fails_the_canary_where_the_installed_one_passes_is_refused_once()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, verdicts) = Setup("2026-12-20");
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        verdicts["2026.12.09"] = Canary.Fail;

        Assert.False((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        Assert.Equal("2026.12.01", await Installed(rig));
        var downloads = gitHub.Downloads;
        await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None);
        Assert.Equal(downloads, gitHub.Downloads); // not fetched again every night

        gitHub.Latest = "2026.12.15"; // the fix
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        Assert.Equal("2026.12.15", await Installed(rig));
    }

    [Fact]
    public async Task When_both_fail_the_canary_the_newer_one_is_taken()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, verdicts) = Setup("2026-12-20");
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        verdicts["2026.12.01"] = Canary.Fail;
        verdicts["2026.12.09"] = Canary.Fail;

        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
    }

    [Fact]
    public async Task An_inconclusive_canary_defers_a_routine_update_but_not_a_self_heal()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, verdicts) = Setup("2026-12-20");
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        verdicts["2026.12.09"] = Canary.Inconclusive; // the network, or a bot check

        Assert.False((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        Assert.Equal("2026.12.01", await Installed(rig));
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("self-heal after repeated HTTP 403", None)).Updated);
        Assert.Equal("2026.12.09", await Installed(rig));
    }

    [Fact]
    public async Task A_bad_update_is_rolled_back_only_when_the_previous_copy_passes_in_the_same_run()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, verdicts) = Setup("2026-12-20");
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);

        // Builds start failing. First for a reason that proves nothing about the binary:
        verdicts["2026.12.09"] = Canary.Inconclusive;
        await rig.YtDlp.UpdateIfOutdatedAsync("self-heal after repeated yt-dlp resolve failures", None);
        Assert.Equal("2026.12.09", await Installed(rig));
        // Then both copies fail (YouTube changed; going back would not help):
        verdicts["2026.12.09"] = Canary.Fail;
        verdicts["2026.12.01"] = Canary.Fail;
        await rig.YtDlp.UpdateIfOutdatedAsync("self-heal after repeated yt-dlp resolve failures", None);
        Assert.Equal("2026.12.09", await Installed(rig));
        // Then only the new one fails:
        verdicts["2026.12.01"] = Canary.Pass;
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("self-heal after repeated yt-dlp resolve failures", None)).Updated);
        Assert.Equal("2026.12.01", await Installed(rig));

        // The release it moved away from is not installed again; a newer one is.
        var downloads = gitHub.Downloads;
        await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None);
        Assert.Equal(downloads, gitHub.Downloads);
        gitHub.Latest = "2026.12.15";
        verdicts.Clear();
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
    }

    [Fact]
    public async Task Nothing_calls_youtube_for_a_canary_while_lookups_are_paused()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, _) = Setup("2026-12-20");
        using var _rig = rig;
        await rig.YtDlp.EnsureAsync(None);
        gitHub.Latest = "2026.12.09";
        var canaries = 0;
        rig.YtDlp.Canary = (_, _) => { canaries++; return Task.FromResult(Canary.Pass); };
        rig.State.RecordFailure("r4290000001", FailureClass.BotCheck, "429", TimeSpan.FromMinutes(10), rateLimited: true);

        // The update is not held back (it may be the cure); it is installed without the lookup.
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        Assert.Equal(0, canaries);
    }

    [Fact]
    public async Task The_unpacked_build_for_32_bit_arm_installs_and_updates()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var (rig, gitHub, _) = Setup("2026-12-20");
        using var _rig = rig;
        gitHub.Asset = "yt-dlp_linux_armv7l.zip";

        await rig.YtDlp.EnsureAsync(None);
        Assert.Equal("2026.12.01", await Installed(rig));
        Assert.EndsWith(Path.Combine("yt-dlp-dist", "yt-dlp_linux_armv7l"), rig.YtDlp.ManagedPath);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(rig.YtDlp.ManagedPath)!, "_internal", "lib.so")));

        gitHub.Latest = "2026.12.09";
        Assert.True((await rig.YtDlp.UpdateIfOutdatedAsync("scheduled task", None)).Updated);
        Assert.Equal("2026.12.09", await Installed(rig));
        Assert.True(Directory.Exists(Path.Combine(rig.Paths.DataPath, "youtube-trailers", "yt-dlp-dist.prev")));
    }

    [Theory]
    [InlineData(true, false, Architecture.X64, false, "yt-dlp.exe")]
    [InlineData(false, true, Architecture.Arm64, false, "yt-dlp_macos")]
    [InlineData(false, false, Architecture.X64, false, "yt-dlp_linux")]
    [InlineData(false, false, Architecture.Arm64, false, "yt-dlp_linux_aarch64")]
    [InlineData(false, false, Architecture.Arm, false, "yt-dlp_linux_armv7l.zip")]
    [InlineData(false, false, Architecture.X64, true, "yt-dlp_musllinux")]
    [InlineData(false, false, Architecture.Arm64, true, "yt-dlp_musllinux_aarch64")]
    public void Each_platform_gets_the_release_file_that_exists_for_it(bool windows, bool macOs, Architecture arch, bool musl, string expected) =>
        Assert.Equal(expected, YtDlpManager.AssetName(windows, macOs, arch, musl));
}
