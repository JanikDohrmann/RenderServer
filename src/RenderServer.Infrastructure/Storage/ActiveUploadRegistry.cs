using System.Collections.Concurrent;
using RenderServer.Application.Abstractions;

namespace RenderServer.Infrastructure.Storage;

public sealed class ActiveUploadRegistry : IActiveUploadRegistry
{
    private readonly ConcurrentDictionary<Guid, ActiveUploadEntry> _activeUploads = new();

    public IDisposable Register(Guid uploadId, Guid jobId, Guid attemptId)
    {
        var entry = new ActiveUploadEntry(uploadId, jobId, attemptId, DateTime.UtcNow);
        if (!_activeUploads.TryAdd(uploadId, entry))
        {
            throw new InvalidOperationException($"Upload '{uploadId}' ist bereits als aktiv registriert.");
        }

        return new RegistrationGuard(this, uploadId);
    }

    public bool IsActive(Guid uploadId) => _activeUploads.ContainsKey(uploadId);

    public bool HasActiveUploadsForJob(Guid jobId) =>
        _activeUploads.Values.Any(e => e.JobId == jobId);

    private void Unregister(Guid uploadId) => _activeUploads.TryRemove(uploadId, out _);

    private sealed record ActiveUploadEntry(Guid UploadId, Guid JobId, Guid AttemptId, DateTime RegisteredAtUtc);

    private sealed class RegistrationGuard(ActiveUploadRegistry registry, Guid uploadId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                registry.Unregister(uploadId);
            }
        }
    }
}
