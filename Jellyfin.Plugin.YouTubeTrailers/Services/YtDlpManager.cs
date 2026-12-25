using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailers.Services;

/// <summary>
/// Manages a plugin-owned copy of the official yt-dlp standalone binary so the
/// plugin works out of the box — no manual install, no Python. Downloads the
/// correct build for the server's OS/arch from yt-dlp's GitHub releases and
/// keeps it under the plugin's data folder. The configured <c>YtDlpPath</c>
/// (if it points at a real file) always wins, so admins can pin a system yt-dlp.
///
/// This is a program from the internet that runs as the server, replaced without anyone
/// looking, so an update is taken carefully:
///  * the download must match the SHA-256 the release publishes for it (catches a broken
///    or mismatched download; it is not proof of who published the release);
///  * a routine update waits until a release is two days old, the window in which a bad
///    release is usually noticed and withdrawn; a self-heal or the admin's button does not wait;
///  * before it replaces a working copy it must pass a canary (a real lookup of one
///    well-known video). If it fails where the installed copy passes, it is refused;
///  * the copy it replaces is kept, and put back if the new one then fails the canary while
///    the old one still passes. A canary that fails for the network, a bot check or the video
///    itself proves nothing and changes nothing;
///  * while lookups are paused for a bot check the canary cannot run, and the update may
///    be the cure: a release that passes the checksum and starts is then installed untested.
/// </summary>
public sealed class YtDlpManager
{
    private readonly IApplicationPaths _appPaths;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<YtDlpManager> _logger;
    private readonly TrailerState _state;
    private readonly SemaphoreSlim _downloadLock = new(1, 1);

    /// <summary>What a canary lookup proved about a yt-dlp binary.</summary>
    public enum CanaryResult
    {
        /// <summary>It resolved the video.</summary>
        Pass,
        /// <summary>It reached YouTube and could not make sense of the answer.</summary>
        Fail,
        /// <summary>Network trouble, a bot check, or the video itself: says nothing about the binary.</summary>
        Inconclusive,
    }

    private enum UpdateKind { Routine, SelfHeal, Manual }

    /// <summary>Runs the canary lookup with the given binary. Set by <see cref="ToolRunner"/>, which owns yt-dlp's arguments.</summary>
    public Func<string, CancellationToken, Task<CanaryResult>>? Canary { get; set; }

    /// <summary>Clock, replaceable in tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Release asset name, replaceable in tests (which have no real armv7 or musl machine).</summary>
    internal Func<string> Asset { get; set; } = () => AssetName(
        OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), RuntimeInformation.OSArchitecture,
        IsMusl(RuntimeInformation.RuntimeIdentifier));

    // Self-heal: failures that point at a stale yt-dlp (see ReportStaleSignal).
    private readonly object _staleSync = new();
    private readonly List<DateTime> _staleSignals = new();
    private DateTime _lastAutoUpdateUtc = DateTime.MinValue;
    private const int StaleSignalThreshold = 3;
    private static readonly TimeSpan StaleSignalWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AutoUpdateCooldown = TimeSpan.FromHours(1);

    /// <summary>
    /// Raised after a new managed yt-dlp is installed (task, self-heal, or the
    /// dashboard button), so dependants can drop state that the old binary
    /// caused — e.g. negative-cache entries for trailers it failed to build.
    /// </summary>
    public event Action? Updated;

    /// <summary>Whether a .NET runtime identifier names a musl system.</summary>
    /// <remarks>
    /// Microsoft's builds report "linux-musl-x64"; a runtime built by Alpine itself reports
    /// "alpine.3.x-x64". Read from the runtime the server is running on, not from loader
    /// files, which a glibc system can also have.
    /// </remarks>
    internal static bool IsMusl(string runtimeIdentifier) =>
        runtimeIdentifier.Contains("musl", StringComparison.OrdinalIgnoreCase)
        || runtimeIdentifier.StartsWith("alpine", StringComparison.OrdinalIgnoreCase);

    public YtDlpManager(IApplicationPaths appPaths, IHttpClientFactory httpClientFactory, ILogger<YtDlpManager> logger, TrailerState state)
    {
        _state = state;
        _appPaths = appPaths;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private string BinDir => Path.Combine(_appPaths.DataPath, "youtube-trailers");

    // Most platforms get one self-contained file. 32-bit ARM only has an unpacked build
    // (a folder: the program plus its libraries), published as a zip.
    private bool Zipped => Asset().EndsWith(".zip", StringComparison.Ordinal);

    /// <summary>The installed copy ("") or a sibling of it (".new" while staging, ".prev" for the one it replaced).</summary>
    private string Unit(string suffix) => Zipped
        ? Path.Combine(BinDir, "yt-dlp-dist" + suffix)
        : Path.Combine(BinDir, "yt-dlp" + suffix + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));

    private string Exe(string unit) => Zipped ? Path.Combine(unit, Asset()[..^4]) : unit;

    /// <summary>Path to the plugin-managed yt-dlp binary (may not exist yet).</summary>
    public string ManagedPath => Exe(Unit(string.Empty));

    /// <summary>
    /// The yt-dlp executable to use, in priority order: a configured path that
    /// actually exists, else the managed binary if downloaded, else null.
    /// </summary>
    public string? Resolve()
    {
        var configured = Plugin.Instance?.Configuration.YtDlpPath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }
        if (File.Exists(ManagedPath))
        {
            return ManagedPath;
        }
        // The server must never be without a yt-dlp. The managed copy is absent for an instant
        // during every update (between two renames), and for good if the server dies right
        // there: the copy it was replacing is still on disk. On 32-bit ARM the single file
        // that 1.2.6.0 installed keeps serving until the unpacked build is in place.
        foreach (var standIn in StandIns())
        {
            if (File.Exists(standIn))
            {
                return standIn;
            }
        }
        return null;
    }

    private IEnumerable<string> StandIns()
    {
        yield return Exe(Unit(".prev"));
        if (Zipped)
        {
            yield return Path.Combine(BinDir, "yt-dlp");
        }
    }

    /// <summary>Whether a resolved path is a stand-in for the managed copy rather than the copy in use by choice.</summary>
    public bool IsStandIn(string path) => path != ManagedPath && StandIns().Contains(path);

    public bool HasUsable => Resolve() is not null;

    /// <summary>True when the configured path resolves (admin pinned a system yt-dlp).</summary>
    public bool UsingConfigured
    {
        get
        {
            var configured = Plugin.Instance?.Configuration.YtDlpPath;
            return !string.IsNullOrWhiteSpace(configured) && File.Exists(configured);
        }
    }

    /// <summary>The GitHub release asset for a platform (names as of yt-dlp 2026.12; see its README, "Release files").</summary>
    internal static string AssetName(bool windows, bool macOs, Architecture architecture, bool musl)
    {
        if (windows)
        {
            return "yt-dlp.exe";
        }
        if (macOs)
        {
            return "yt-dlp_macos";
        }
        return (architecture, musl) switch
        {
            (Architecture.Arm64, true) => "yt-dlp_musllinux_aarch64",
            (Architecture.Arm64, false) => "yt-dlp_linux_aarch64",
            // No single-file build exists for 32-bit ARM any more, only the unpacked one.
            (Architecture.Arm, _) => "yt-dlp_linux_armv7l.zip",
            (_, true) => "yt-dlp_musllinux",
            _ => "yt-dlp_linux",
        };
    }

    /// <summary>Downloads and installs the latest managed yt-dlp now (the admin's button). Skips the wait and the canary.</summary>
    public Task<(bool Ok, string Message)> DownloadAsync(CancellationToken ct) => InstallAsync(null, UpdateKind.Manual, ct);

    private async Task<(bool Ok, string Message)> InstallAsync(string? tag, UpdateKind kind, CancellationToken ct)
    {
        if (UsingConfigured)
        {
            return (true, "Using the configured yt-dlp path; managed download skipped.");
        }

        await _downloadLock.WaitAsync(ct).ConfigureAwait(false);
        var staged = Unit(".new");
        var download = Path.Combine(BinDir, "yt-dlp.download");
        try
        {
            tag ??= await LatestVersionAsync(ct).ConfigureAwait(false);
            if (tag is null)
            {
                return (false, "Couldn't reach GitHub to find the latest yt-dlp.");
            }
            Directory.CreateDirectory(BinDir);
            DeleteUnit(staged);
            var asset = Asset();
            // The asset and its checksum from the SAME release, by tag ("latest" could move between the two requests).
            var baseUrl = $"https://github.com/yt-dlp/yt-dlp/releases/download/{tag}/";
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(5);

            string actual;
            using (var resp = await client.GetAsync(baseUrl + asset, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = new FileStream(download, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
                fs.Position = 0;
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
            }
            var sums = await client.GetStringAsync(baseUrl + "SHA2-256SUMS", ct).ConfigureAwait(false);
            var expected = sums.Split('\n')
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(parts => parts.Length == 2 && parts[1].Trim().TrimStart('*') == asset)?[0];
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("[YouTubeTrailers] yt-dlp {Tag} ({Asset}) does not match its published SHA-256; not installing it", tag, asset);
                return (false, $"The download of {asset} {tag} does not match its published checksum; keeping the installed yt-dlp.");
            }

            if (Zipped)
            {
                ZipFile.ExtractToDirectory(download, staged);
            }
            else
            {
                File.Move(download, staged, overwrite: true);
            }
            var stagedExe = Exe(staged);
            if (!OperatingSystem.IsWindows())
            {
                // Make it executable (rwxr-xr-x).
                File.SetUnixFileMode(stagedExe,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            // Validate the download actually RUNS on this system BEFORE it replaces anything
            // (a wrong-libc or wrong-arch build downloads fine and then won't start).
            var version = await RunVersionAsync(stagedExe, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(version))
            {
                _logger.LogError(
                    "[YouTubeTrailers] Managed yt-dlp ({Asset}) downloaded but won't run on this system. "
                    + "Install yt-dlp via your package manager and set its path in the plugin config.", asset);
                return (false, $"{asset} downloaded but won't run here. Install yt-dlp via your package manager and set its path.");
            }

            var replacing = File.Exists(ManagedPath);
            if (_state.Pause.Paused && replacing && kind != UpdateKind.Manual)
            {
                _logger.LogInformation("[YouTubeTrailers] Lookups are paused, so yt-dlp {Tag} is installed without a test lookup", tag);
            }
            else if (replacing && kind != UpdateKind.Manual && Canary is not null)
            {
                var fresh = await RunCanaryAsync(stagedExe, ct).ConfigureAwait(false);
                var installed = fresh == CanaryResult.Fail
                    ? await RunCanaryAsync(ManagedPath, ct).ConfigureAwait(false)
                    : CanaryResult.Pass;
                if (fresh == CanaryResult.Fail && installed == CanaryResult.Inconclusive)
                {
                    // The candidate demonstrably failed; nothing was shown about the installed
                    // copy. That is no reason to swap, whatever started this update (a
                    // self-heal comes round again within the hour). Not a refusal either.
                    _logger.LogInformation("[YouTubeTrailers] yt-dlp {Tag} failed its test lookup and the installed copy could not be tested; will try again later", tag);
                    return (false, $"yt-dlp {tag} failed its test lookup and the installed copy could not be tested; will try again later.");
                }
                if (fresh == CanaryResult.Fail && installed == CanaryResult.Pass)
                {
                    _state.YtDlp.RejectedVersion = tag;
                    _state.YtDlp.RejectedUtc = UtcNow();
                    _state.Touch();
                    _logger.LogWarning(
                        "[YouTubeTrailers] yt-dlp {Tag} failed a test lookup that the installed version passes; keeping the installed one", tag);
                    return (false, $"yt-dlp {tag} failed a test lookup that the installed version passes; keeping the installed one.");
                }
                if (fresh == CanaryResult.Pass)
                {
                    _logger.LogInformation("[YouTubeTrailers] yt-dlp {Tag} passed its test lookup", tag);
                }
                if (fresh == CanaryResult.Inconclusive && kind == UpdateKind.Routine)
                {
                    _logger.LogInformation("[YouTubeTrailers] Couldn't test yt-dlp {Tag} against YouTube right now; will try again later", tag);
                    return (false, $"Couldn't test yt-dlp {tag} against YouTube right now; will try again later.");
                }
            }

            await PromoteAsync(staged, replacing, ct).ConfigureAwait(false);
            _state.YtDlp.PromotedUtc = UtcNow();
            _state.YtDlp.RejectedVersion = null;
            if (kind == UpdateKind.Manual)
            {
                _state.YtDlp.RolledBackFrom = null;
            }
            _state.Touch();
            _logger.LogInformation("[YouTubeTrailers] Installed managed yt-dlp ({Asset}) {Version} → {Path}", asset, version, ManagedPath);
            try { Updated?.Invoke(); }
            catch (Exception ex) { _logger.LogWarning(ex, "[YouTubeTrailers] yt-dlp Updated handler failed"); }
            return (true, $"Installed {asset} ({version}).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[YouTubeTrailers] yt-dlp download failed");
            return (false, ex.Message);
        }
        finally
        {
            try { File.Delete(download); } catch { /* ignore */ }
            DeleteUnit(staged);
            _downloadLock.Release();
        }
    }

    private async Task<CanaryResult> RunCanaryAsync(string exe, CancellationToken ct)
    {
        // During a bot check nothing may call YouTube, and the answer would prove nothing.
        if (Canary is null || _state.Pause.Paused)
        {
            return CanaryResult.Inconclusive;
        }
        try
        {
            return await Canary(exe, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CanaryResult.Inconclusive;
        }
    }

    /// <summary>
    /// Puts the staged copy in place and keeps the one it replaces as ".prev". Renames, not
    /// overwrites: Windows lets a running program be renamed but not replaced, so an update
    /// can land while a lookup is in flight. Retried briefly for the same reason.
    /// </summary>
    private async Task PromoteAsync(string staged, bool replacing, CancellationToken ct)
    {
        var current = Unit(string.Empty);
        var previous = Unit(".prev");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (replacing && Exists(current))
                {
                    DeleteUnit(previous);
                    Move(current, previous);
                }
                try
                {
                    Move(staged, current);
                }
                catch when (replacing && !Exists(current) && Exists(previous))
                {
                    Move(previous, current); // never leave the server without a yt-dlp
                    throw;
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Goes back to the previous yt-dlp when the installed one fails the canary and the
    /// previous one passes it, in the same run. Called when builds keep failing and no newer
    /// release exists. Any other combination (both pass, both fail, network, bot check)
    /// changes nothing.
    /// </summary>
    private async Task<bool> TryRollbackAsync(string installed, CancellationToken ct)
    {
        var previousExe = Exe(Unit(".prev"));
        if (UsingConfigured || !File.Exists(previousExe)
            || UtcNow() - _state.YtDlp.PromotedUtc > TimeSpan.FromDays(7))
        {
            return false;
        }
        await _downloadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await RunCanaryAsync(ManagedPath, ct).ConfigureAwait(false) != CanaryResult.Fail
                || await RunCanaryAsync(previousExe, ct).ConfigureAwait(false) != CanaryResult.Pass)
            {
                return false;
            }
            var bad = Unit(".bad");
            DeleteUnit(bad);
            Move(Unit(string.Empty), bad);
            try
            {
                Move(Unit(".prev"), Unit(string.Empty));
            }
            catch
            {
                Move(bad, Unit(string.Empty)); // never leave the server without a yt-dlp
                throw;
            }
            DeleteUnit(bad);
            _state.YtDlp.RolledBackFrom = installed;
            _state.Touch();
            _logger.LogWarning(
                "[YouTubeTrailers] yt-dlp {Installed} fails a test lookup that the previous version passes; went back to the previous version",
                installed);
            try { Updated?.Invoke(); }
            catch (Exception ex) { _logger.LogWarning(ex, "[YouTubeTrailers] yt-dlp Updated handler failed"); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "[YouTubeTrailers] could not go back to the previous yt-dlp");
            return false;
        }
        finally
        {
            _downloadLock.Release();
        }
    }

    private static bool Exists(string unit) => File.Exists(unit) || Directory.Exists(unit);

    private static void Move(string from, string to)
    {
        if (Directory.Exists(from)) { Directory.Move(from, to); } else { File.Move(from, to, overwrite: true); }
    }

    private static void DeleteUnit(string unit)
    {
        try
        {
            if (Directory.Exists(unit)) { Directory.Delete(unit, recursive: true); }
            else if (File.Exists(unit)) { File.Delete(unit); }
        }
        catch { /* best effort */ }
    }

    /// <summary>The version of the yt-dlp in use (configured or managed), or null.</summary>
    public async Task<string?> InstalledVersionAsync(CancellationToken ct)
    {
        var path = Resolve();
        return path is null ? null : await RunVersionAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The latest stable yt-dlp release tag (e.g. "2026.08.19"), read from the
    /// redirect GitHub serves for /releases/latest — no API token or rate limit.
    /// Null when GitHub can't be reached.
    /// </summary>
    public async Task<string?> LatestVersionAsync(CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);
            using var request = new HttpRequestMessage(HttpMethod.Head, "https://github.com/yt-dlp/yt-dlp/releases/latest");
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            var path = response.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
            const string marker = "/releases/tag/";
            var index = path.LastIndexOf(marker, StringComparison.Ordinal);
            var tag = index < 0 ? string.Empty : path[(index + marker.Length)..].Trim('/');
            return tag.Length > 0 ? tag : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[YouTubeTrailers] Couldn't check the latest yt-dlp version");
            return null;
        }
    }

    /// <summary>
    /// Updates the managed yt-dlp when a newer stable release exists. YouTube
    /// changes regularly break older yt-dlp builds (stream URLs start returning
    /// HTTP 403, or extraction fails), so an install that is never refreshed
    /// eventually fails every trailer. No-op when management is off or an
    /// admin pinned their own yt-dlp path.
    /// </summary>
    public async Task<(bool Updated, string Message)> UpdateIfOutdatedAsync(string reason, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null || !cfg.ManageYtDlp)
        {
            return (false, "yt-dlp auto-management is off.");
        }
        if (UsingConfigured)
        {
            return (false, "Using the configured yt-dlp path; not updating it.");
        }

        var kind = reason.StartsWith("self-heal", StringComparison.Ordinal) ? UpdateKind.SelfHeal : UpdateKind.Routine;
        var installed = await InstalledVersionAsync(ct).ConfigureAwait(false);
        var latest = await LatestVersionAsync(ct).ConfigureAwait(false);
        if (latest is null)
        {
            return (false, "Couldn't reach GitHub to check for a newer yt-dlp.");
        }
        if (string.Equals(installed, latest, StringComparison.Ordinal))
        {
            if (kind == UpdateKind.SelfHeal && await TryRollbackAsync(latest, ct).ConfigureAwait(false))
            {
                return (true, $"yt-dlp {latest} was failing; went back to the previous version.");
            }
            _logger.LogInformation("[YouTubeTrailers] yt-dlp {Version} is up to date ({Reason})", installed, reason);
            return (false, $"yt-dlp {installed} is up to date.");
        }
        // A refusal holds for routine updates and for a week. When builds are failing (self-heal)
        // the release is tested again: the installed copy may no longer pass either.
        if ((kind == UpdateKind.Routine && _state.IsRejected(latest, UtcNow())) || latest == _state.YtDlp.RolledBackFrom)
        {
            return (false, $"yt-dlp {latest} failed its test lookup here; staying on {installed} until a newer release.");
        }
        // Releases are named by date. Give a new one two days before taking it unattended;
        // a copy that is failing (self-heal) or missing does not wait.
        if (kind == UpdateKind.Routine && !_state.Pause.Paused && installed is not null && latest.Length >= 10
            && DateTime.TryParseExact(latest[..10], "yyyy.MM.dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var released)
            && UtcNow() - released < TimeSpan.FromDays(2))
        {
            _logger.LogInformation("[YouTubeTrailers] yt-dlp {Latest} is out; installing it once it is two days old ({Reason})", latest, reason);
            return (false, $"yt-dlp {latest} is out; it will be installed once it is two days old.");
        }

        _logger.LogInformation(
            "[YouTubeTrailers] Updating yt-dlp {Installed} → {Latest} ({Reason})",
            installed ?? "(none)", latest, reason);
        var result = await InstallAsync(latest, installed is null ? UpdateKind.Manual : kind, ct).ConfigureAwait(false);
        return (result.Ok, result.Message);
    }

    /// <summary>
    /// Records a failure whose signature points at a stale yt-dlp (googlevideo
    /// HTTP 403 on the stream URLs it resolved, or yt-dlp failing to resolve).
    /// Several within a few minutes trigger one update check — throttled to
    /// once an hour, and it only downloads when a newer release exists, so a
    /// genuinely blocked network or unavailable videos never loop.
    /// </summary>
    public void ReportStaleSignal(string signal)
    {
        var now = DateTime.UtcNow;
        lock (_staleSync)
        {
            _staleSignals.RemoveAll(t => now - t > StaleSignalWindow);
            _staleSignals.Add(now);
            if (_staleSignals.Count < StaleSignalThreshold || now - _lastAutoUpdateUtc < AutoUpdateCooldown)
            {
                return;
            }
            _lastAutoUpdateUtc = now;
            _staleSignals.Clear();
        }

        _logger.LogWarning(
            "[YouTubeTrailers] {Count}+ builds failed with {Signal} within {Minutes} min — checking for a newer yt-dlp",
            StaleSignalThreshold, signal, (int)StaleSignalWindow.TotalMinutes);
        _ = Task.Run(async () =>
        {
            try
            {
                await UpdateIfOutdatedAsync($"self-heal after repeated {signal}", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[YouTubeTrailers] yt-dlp self-heal update failed");
            }
        });
    }

    /// <summary>Runs the binary with <c>--version</c>; returns the version string or null if it won't run.</summary>
    private static async Task<string?> RunVersionAsync(string path, CancellationToken ct)
    {
        // A file that was just written can refuse to start for a moment ("text file busy")
        // when another thread is launching a process at that instant: the child briefly
        // holds every open file. Three tries, a third of a second apart, before believing it.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("--version");
                using var process = Process.Start(psi);
                if (process is null)
                {
                    return null;
                }
                var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var output = (await stdoutTask.ConfigureAwait(false)).Trim();
                return process.ExitCode == 0 && output.Length > 0 ? output : null;
            }
            catch (System.ComponentModel.Win32Exception) when (attempt < 3)
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Ensures a usable yt-dlp exists when auto-management is on — downloads the
    /// managed binary if nothing is available yet. No-op when a configured or
    /// managed binary is already present, or management is disabled.
    /// </summary>
    public async Task EnsureAsync(CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null || !cfg.ManageYtDlp)
        {
            return;
        }
        // Start-up repair: an update that died between its two renames left the previous copy
        // and nothing in place. Put it back; the update check that follows does the rest.
        if (!UsingConfigured && !File.Exists(ManagedPath) && Exists(Unit(".prev")))
        {
            await _downloadLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!File.Exists(ManagedPath) && Exists(Unit(".prev")))
                {
                    Move(Unit(".prev"), Unit(string.Empty));
                    _logger.LogWarning("[YouTubeTrailers] The managed yt-dlp was missing; restored the previous copy");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "[YouTubeTrailers] could not restore the previous yt-dlp");
            }
            finally
            {
                _downloadLock.Release();
            }
        }
        if (HasUsable)
        {
            return;
        }
        _logger.LogInformation("[YouTubeTrailers] No yt-dlp found — downloading managed binary…");
        await InstallAsync(null, UpdateKind.Manual, ct).ConfigureAwait(false);
    }
}
