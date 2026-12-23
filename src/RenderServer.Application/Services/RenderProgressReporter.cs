using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using RenderServer.Application.Abstractions;
using RenderServer.Contracts.Events;

namespace RenderServer.Application.Services;

public sealed class RenderProgressReporter : IRenderProgressReporter
{
    private readonly ConcurrentDictionary<Guid, Channel<JobLiveEventDto>> _allSubscribers = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<JobLiveEventDto>>> _jobSubscribers = new();
    private readonly ConcurrentDictionary<Guid, Queue<double>> _frameDurations = new();
    private readonly ConcurrentDictionary<Guid, AttemptProgressSnapshot> _latestAttemptProgress = new();
    private const int MaxDurationSamples = 20;

    public Task PublishAsync(JobLiveEventDto liveEvent, CancellationToken cancellationToken = default)
    {
        if (liveEvent.AttemptId.HasValue)
        {
            if (liveEvent.EventType == LiveEventTypes.Progress)
            {
                _latestAttemptProgress[liveEvent.AttemptId.Value] = new AttemptProgressSnapshot(
                    liveEvent.JobId,
                    liveEvent.AttemptId.Value,
                    liveEvent.FrameNumber,
                    liveEvent.CurrentSample,
                    liveEvent.TotalSamples,
                    liveEvent.TimestampUtc);
            }
            else if (liveEvent.EventType == LiveEventTypes.ArtifactPublished)
            {
                _latestAttemptProgress.TryRemove(liveEvent.AttemptId.Value, out _);
            }
        }
        if (_jobSubscribers.TryGetValue(liveEvent.JobId, out var subscribers))
        {
            foreach (var channel in subscribers.Values)
            {
                channel.Writer.TryWrite(liveEvent);
            }
        }

        foreach (var channel in _allSubscribers.Values)
        {
            channel.Writer.TryWrite(liveEvent);
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<JobLiveEventDto> SubscribeToJobAsync(
        Guid jobId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var subscriberId = Guid.NewGuid();
        var channel = Channel.CreateBounded<JobLiveEventDto>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        var jobDict = _jobSubscribers.GetOrAdd(jobId, _ => new ConcurrentDictionary<Guid, Channel<JobLiveEventDto>>());
        jobDict[subscriberId] = channel;

        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return ev;
            }
        }
        finally
        {
            jobDict.TryRemove(subscriberId, out _);
            if (jobDict.IsEmpty)
            {
                _jobSubscribers.TryRemove(jobId, out _);
            }
        }
    }

    public async IAsyncEnumerable<JobLiveEventDto> SubscribeToAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var subscriberId = Guid.NewGuid();
        var channel = Channel.CreateBounded<JobLiveEventDto>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _allSubscribers[subscriberId] = channel;
        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return ev;
            }
        }
        finally
        {
            _allSubscribers.TryRemove(subscriberId, out _);
        }
    }

    public void RecordFrameDuration(Guid jobId, double seconds)
    {
        if (seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return;
        }

        var queue = _frameDurations.GetOrAdd(jobId, _ => new Queue<double>());
        lock (queue)
        {
            queue.Enqueue(seconds);
            while (queue.Count > MaxDurationSamples)
            {
                queue.Dequeue();
            }
        }
    }

    public double? GetEstimatedRemainingSeconds(Guid jobId, int remainingFrames)
    {
        if (remainingFrames <= 0)
        {
            return 0;
        }

        if (!_frameDurations.TryGetValue(jobId, out var queue))
        {
            return null;
        }

        double avg;
        lock (queue)
        {
            if (queue.Count == 0)
            {
                return null;
            }

            avg = queue.Average();
        }

        return Math.Round(avg * remainingFrames, 1);
    }

    public void ClearJobMetrics(Guid jobId)
    {
        _frameDurations.TryRemove(jobId, out _);
        foreach (var kv in _latestAttemptProgress)
        {
            if (kv.Value.JobId == jobId)
            {
                _latestAttemptProgress.TryRemove(kv.Key, out _);
            }
        }
    }

    public AttemptProgressSnapshot? GetLatestAttemptProgress(Guid attemptId)
        => _latestAttemptProgress.TryGetValue(attemptId, out var snap) ? snap : null;
}

public sealed class JobValidationQueue : IJobValidationQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
    {
        SingleReader = false,
        SingleWriter = false
    });

    public ValueTask EnqueueForValidationAsync(Guid jobId, CancellationToken cancellationToken = default)
        => _channel.Writer.WriteAsync(jobId, cancellationToken);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAllAsync(cancellationToken);
}
