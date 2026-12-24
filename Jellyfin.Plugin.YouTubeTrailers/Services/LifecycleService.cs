using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.YouTubeTrailers.Services;

/// <summary>
/// Ties builds to the server's lifetime. Jellyfin restarts by rebuilding its host inside
/// the same process, so without this an ffmpeg started before a restart keeps running
/// (and writing into the cache) under a server that no longer knows it.
/// </summary>
public sealed class LifecycleService : IHostedService
{
    private readonly TrailerResolver _resolver;

    public LifecycleService(TrailerResolver resolver) => _resolver = resolver;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Off the start-up path: it walks the cache folder.
        _ = Task.Run(_resolver.ReapStrays, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _resolver.Shutdown();
        return Task.CompletedTask;
    }
}
