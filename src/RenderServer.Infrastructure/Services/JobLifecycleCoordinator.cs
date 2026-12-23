using System.Collections.Concurrent;
using RenderServer.Application.Abstractions;

namespace RenderServer.Infrastructure.Services;

/// <summary>
/// Singleton mutual-exclusion coordinator for lifecycle operations (cleanup, retry, deletion)
/// and per-job scene mutations (uploads and legacy package migrations).
/// </summary>
public sealed class JobLifecycleCoordinator : IJobLifecycleCoordinator, IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _jobSceneLocks = new();

    public async Task<IDisposable> AcquireExclusiveLockAsync(CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        return new Releaser(_semaphore);
    }

    public async Task<IDisposable> AcquireJobSceneLockAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var jobLock = _jobSceneLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await jobLock.WaitAsync(cancellationToken);
        return new Releaser(jobLock);
    }

    public void Dispose()
    {
        _semaphore.Dispose();
        foreach (var sem in _jobSceneLocks.Values)
        {
            sem.Dispose();
        }
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
