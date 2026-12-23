using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using RenderServer.Application.Options;

namespace RenderServer.Web.Security;

public sealed class LoginRateLimiter(IOptions<SecurityOptions> options)
{
    private readonly SecurityOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, AttemptState> _states = new(StringComparer.OrdinalIgnoreCase);

    public (bool IsLockedOut, TimeSpan? RetryAfter) CheckLockout(string clientKey)
    {
        if (!_states.TryGetValue(clientKey, out var state))
        {
            return (false, null);
        }

        lock (state)
        {
            var now = DateTime.UtcNow;
            if (state.LockedUntilUtc.HasValue && state.LockedUntilUtc.Value > now)
            {
                return (true, state.LockedUntilUtc.Value - now);
            }

            if (state.LockedUntilUtc.HasValue && state.LockedUntilUtc.Value <= now)
            {
                state.FailedCount = 0;
                state.LockedUntilUtc = null;
            }

            return (false, null);
        }
    }

    public void RecordFailure(string clientKey)
    {
        var state = _states.GetOrAdd(clientKey, _ => new AttemptState());
        lock (state)
        {
            state.FailedCount++;
            if (state.FailedCount >= Math.Max(1, _options.MaxFailedLoginAttempts))
            {
                state.LockedUntilUtc = DateTime.UtcNow.AddMinutes(Math.Max(1, _options.LockoutMinutes));
            }
        }
    }

    public void RecordSuccess(string clientKey)
    {
        _states.TryRemove(clientKey, out _);
    }

    private sealed class AttemptState
    {
        public int FailedCount { get; set; }
        public DateTime? LockedUntilUtc { get; set; }
    }
}
