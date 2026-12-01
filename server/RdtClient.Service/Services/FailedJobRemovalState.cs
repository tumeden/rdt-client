using System.Collections.Concurrent;
using RdtClient.Data.Models.Data;

namespace RdtClient.Service.Services;

/// <summary>
///     Pacing of the automatic removal of failed jobs, and of provider deletes that have to be tried again.
///     In memory only. Failed jobs still to remove are simply what is still in the list; provider deletes still to retry
///     are logged when they first fail, so a restart loses nothing that is not in the log.
/// </summary>
public class FailedJobRemovalState
{
    public const Int32 MaxProviderDeleteAttempts = 5;

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _missingSince = new();
    private readonly ConcurrentDictionary<Guid, (Int32 Failures, DateTimeOffset Until)> _postponed = new();

    /// <summary>Wait between two removals or provider delete retries (at most three provider requests each).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>First wait after a failure. Doubles per failure, up to <see cref="MaxRetryDelay" />.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Nothing is removed or retried before this time.</summary>
    public DateTimeOffset NextAllowedAt { get; set; } = DateTimeOffset.MinValue;

    /// <summary>Provider jobs of removed jobs whose delete has to be tried again.</summary>
    public ConcurrentDictionary<Guid, PendingProviderDelete> PendingProviderDeletes { get; } = new();

    public TimeSpan Backoff(Int32 failures)
    {
        var delay = RetryDelay * Math.Pow(2, Math.Min(Math.Max(failures, 1) - 1, 10));

        return delay < MaxRetryDelay ? delay : MaxRetryDelay;
    }

    public Boolean IsAllowed(Guid torrentId, DateTimeOffset now)
    {
        return !_postponed.TryGetValue(torrentId, out var postponed) || postponed.Until <= now;
    }

    public DateTimeOffset Fail(Guid torrentId, DateTimeOffset now)
    {
        var failures = (_postponed.TryGetValue(torrentId, out var postponed) ? postponed.Failures : 0) + 1;
        var until = now + Backoff(failures);

        _postponed[torrentId] = (failures, until);

        return until;
    }

    public void Postpone(Guid torrentId, DateTimeOffset now)
    {
        var failures = _postponed.TryGetValue(torrentId, out var postponed) ? postponed.Failures : 0;
        _postponed[torrentId] = (failures, now + RetryDelay);
    }

    /// <summary>
    ///     True only when the provider has not listed the job on two lookups at least <see cref="RetryDelay" /> apart.
    ///     The first miss just starts the clock.
    /// </summary>
    public Boolean ConfirmMissing(Guid torrentId, DateTimeOffset now)
    {
        var since = _missingSince.GetOrAdd(torrentId, now);

        return now - since >= RetryDelay;
    }

    public void ClearMissing(Guid torrentId)
    {
        _missingSince.TryRemove(torrentId, out _);
    }

    public void Forget(Guid torrentId)
    {
        _postponed.TryRemove(torrentId, out _);
        _missingSince.TryRemove(torrentId, out _);
    }

    public void Clear()
    {
        NextAllowedAt = DateTimeOffset.MinValue;
        _postponed.Clear();
        _missingSince.Clear();
        PendingProviderDeletes.Clear();
    }
}

public sealed record PendingProviderDelete(Torrent Torrent, Int32 Attempts, DateTimeOffset NextAttemptAt, DateTimeOffset? MissingSince);
