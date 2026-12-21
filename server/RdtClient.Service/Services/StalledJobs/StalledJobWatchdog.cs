using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Services.StalledJobs;

public enum StalledJobRunOutcome
{
    Disabled,
    Overlapping,
    NotDue,
    BackingOff,
    NoCandidates,
    ProviderError,
    RateLimited,
    Evaluated
}

public sealed record StalledJobRunResult(StalledJobRunOutcome Outcome, IReadOnlyList<Guid> Failed, StalledJobEvaluationStats? Stats = null);

/// <summary>
///     One watchdog run: at most one shared TorBox Usenet snapshot request, evaluation, then narrow per-job
///     "mark failed" mutations through the same data path the built-in lifetime expiry uses.
///     Never deletes provider jobs, torrents or files, never schedules a retry/resubmission.
/// </summary>
public class StalledJobWatchdog(
    ILogger<StalledJobWatchdog> logger,
    ITorrentData torrentData,
    IUsenetSnapshotSource snapshotSource,
    IStalledJobStateStore stateStore,
    IRateLimitCoordinator coordinator,
    ISettings settings,
    ITorrentRunnerState runnerState,
    TimeProvider timeProvider)
{
    public const String TorBoxRateLimitKey = "api.torbox.app";

    private static readonly SemaphoreSlim RunLock = new(1, 1);

    public async Task<StalledJobRunResult> RunOnce(Boolean force = false)
    {
        var threshold = StalledJobEvaluator.GetThreshold(settings.Current.Provider.StalledNzbTimeoutHours);

        if (settings.Current.Provider.Provider != Provider.TorBox || threshold == null || String.IsNullOrWhiteSpace(settings.Current.Provider.ApiKey))
        {
            // A disabled/non-TorBox interval breaks missing-submission continuity, even if re-enabled soon.
            if (await RunLock.WaitAsync(0))
            {
                try
                {
                    var disabledState = stateStore.Load();
                    if (disabledState.MissingObservations.Count > 0)
                    {
                        disabledState.MissingObservations.Clear();
                        disabledState.MissingProviderContext = null;
                        stateStore.Save(disabledState);
                    }
                }
                finally
                {
                    RunLock.Release();
                }
            }
            return new(StalledJobRunOutcome.Disabled, []);
        }

        if (!await RunLock.WaitAsync(0))
        {
            logger.LogDebug("Stall watchdog run skipped: previous run still in progress");

            return new(StalledJobRunOutcome.Overlapping, []);
        }

        try
        {
            return await RunLocked(threshold.Value, force);
        }
        finally
        {
            RunLock.Release();
        }
    }

    private String MissingProviderContext()
    {
        // Store only a digest, never an API credential. Include enablement/timeout in continuity identity.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{settings.Current.Provider.Provider}|{settings.Current.Provider.ApiKey}|{settings.Current.Provider.StalledNzbTimeoutHours}")));
    }

    private async Task<StalledJobRunResult> RunLocked(TimeSpan threshold, Boolean force)
    {
        var now = timeProvider.GetUtcNow();
        var state = stateStore.Load();
        // Do not persist credentials. An account/configuration change invalidates absence history.
        var context = MissingProviderContext();
        if (state.MissingProviderContext != context)
        {
            state.MissingObservations.Clear();
            state.MissingProviderContext = context;
            // Persist invalidation even when cadence/backoff prevents a provider request below.
            stateStore.Save(state);
        }

        // Absence relies entirely on our own clock. Persist any observed rollback before cadence or
        // backoff can return, so recovery/restart cannot revive pre-rollback missing history. BackoffUntil
        // is a deadline, not an observation. Leave processing-stall history and its skew tolerance alone.
        if (state.MissingObservations.Count > 0
            && (state.LastRunAt > now || state.LastSnapshotAt > now
                || state.MissingObservations.Values.Any(o => o.FirstObservedAt > now || o.LastObservedAt > now)))
        {
            state.MissingObservations.Clear();
            stateStore.Save(state);
        }

        // Hourly cadence, enforced from persisted state so restarts cannot cause bursts or catch-up runs.
        if (!force && state.LastRunAt is { } lastRun && lastRun <= now && now - lastRun < StalledJobEvaluator.EvaluationInterval - TimeSpan.FromMinutes(1))
        {
            return new(StalledJobRunOutcome.NotDue, []);
        }

        if (state.BackoffUntil is { } backoffUntil && backoffUntil > now)
        {
            logger.LogDebug("Stall watchdog backing off until {BackoffUntil}", backoffUntil);

            return new(StalledJobRunOutcome.BackingOff, []);
        }

        var cooldown = coordinator.GetNextAllowedAt(TorBoxRateLimitKey);

        if (cooldown is { } cooldownUntil && cooldownUntil > now)
        {
            state.BackoffUntil = cooldownUntil;
            stateStore.Save(state);

            return new(StalledJobRunOutcome.BackingOff, []);
        }

        state.LastRunAt = now;

        var localTorrents = await torrentData.Get();

        if (!localTorrents.Any(t => StalledJobEvaluator.IsCandidate(t) || MissingSubmissionEvaluator.IsCandidate(t)))
        {
            // Nothing submitted and idle at the provider: no provider request is needed at all.
            state.Observations.Clear();
            state.MissingObservations.Clear();
            state.LastSnapshotAt = null;
            state.ConsecutiveFailures = 0;
            state.BackoffUntil = null;
            stateStore.Save(state);

            return new(StalledJobRunOutcome.NoCandidates, []);
        }

        // Persist the attempt before contacting TorBox, so a crash or restart during the request cannot allow
        // another check within the hour.
        stateStore.Save(state);

        IReadOnlyList<ProviderUsenetJob?>? snapshot;
        IReadOnlyList<ProviderUsenetJob?>? queued = null;

        try
        {
            snapshot = await snapshotSource.GetSnapshot();
        }
        catch (RateLimitException ex)
        {
            RecordRateLimit(state, now, ex);
            return new(StalledJobRunOutcome.RateLimited, []);
        }
        catch (Exception ex)
        {
            RecordProviderFailure(state, now, ex.Message);

            return new(StalledJobRunOutcome.ProviderError, []);
        }

        if (snapshot == null)
        {
            RecordProviderFailure(state, now, "empty/unreadable response");

            return new(StalledJobRunOutcome.ProviderError, []);
        }

        var outcome = StalledJobRunOutcome.Evaluated;
        if (MissingSubmissionEvaluator.IsComplete(snapshot)
            && localTorrents.Any(t => MissingSubmissionEvaluator.IsCandidate(t) && !MissingSubmissionEvaluator.Contains(snapshot!, t.RdId!)))
        {
            // One shared request at most, only when active absence could matter. Queued failures invalidate
            // missing evidence, but must not discard a successful active snapshot for processing-stall checks.
            try
            {
                queued = await snapshotSource.GetQueuedSnapshot();
                if (!MissingSubmissionEvaluator.IsComplete(queued))
                {
                    RecordProviderFailure(state, now, "incomplete/unreadable queued listing");
                    outcome = StalledJobRunOutcome.ProviderError;
                }
            }
            catch (RateLimitException ex)
            {
                RecordRateLimit(state, now, ex);
                outcome = StalledJobRunOutcome.RateLimited;
            }
            catch (Exception ex)
            {
                RecordProviderFailure(state, now, ex.Message);
                outcome = StalledJobRunOutcome.ProviderError;
            }
        }

        var evaluation = StalledJobEvaluator.Evaluate(now, threshold, localTorrents, snapshot, state);
        var newState = evaluation.State;
        var missingDecisions = MissingSubmissionEvaluator.Evaluate(now, threshold, localTorrents, snapshot, queued, state, newState);
        var combined = evaluation.ToFail.Concat(missingDecisions).OrderBy(d => d.Observation.FirstObservedAt).ToList();
        var decisions = combined.Take(StalledJobEvaluator.MaxFailuresPerRun).ToList();
        evaluation = evaluation with
        {
            Stats = evaluation.Stats with { Deferred = evaluation.Stats.Deferred + combined.Count - decisions.Count }
        };
        if (outcome == StalledJobRunOutcome.Evaluated)
        {
            newState.ConsecutiveFailures = 0;
            newState.BackoffUntil = null;
        }

        if (evaluation.Stats.ContinuityReset != null)
        {
            logger.LogInformation("Stall watchdog: observation history reset ({Reason}); no jobs will be failed this run", evaluation.Stats.ContinuityReset);
        }

        if (evaluation.Stats.MalformedProviderEntries > 0 || evaluation.Stats.Ambiguous > 0)
        {
            logger.LogWarning("Stall watchdog: ignored {Malformed} malformed and {Ambiguous} ambiguous TorBox Usenet entries",
                              evaluation.Stats.MalformedProviderEntries,
                              evaluation.Stats.Ambiguous);
        }

        // Persist observations before mutating so a crash mid-run cannot lose stall history.
        stateStore.Save(newState);

        var failed = new List<Guid>();

        foreach (var decision in decisions)
        {
            if (decision.IsMissing && MissingProviderContext() != context)
            {
                newState.MissingObservations.Clear();
                continue;
            }
            if (await TryMarkFailed(decision, now, context))
            {
                failed.Add(decision.TorrentId);
            }

            newState.Observations.Remove(decision.TorrentId.ToString());
            newState.MissingObservations.Remove(decision.TorrentId.ToString());
        }

        if (evaluation.Stats.Deferred > 0)
        {
            logger.LogWarning("Stall watchdog: {Deferred} further stalled jobs deferred to the next run (per-run cap {Cap})",
                              evaluation.Stats.Deferred,
                              StalledJobEvaluator.MaxFailuresPerRun);
        }

        stateStore.Save(newState);

        return new(outcome, failed, evaluation.Stats);
    }

    private void RecordRateLimit(StalledJobState state, DateTimeOffset now, RateLimitException ex)
    {
        var wait = ex.RetryAfter > StalledJobEvaluator.EvaluationInterval ? ex.RetryAfter : StalledJobEvaluator.EvaluationInterval;
        state.ConsecutiveFailures++;
        state.MissingObservations.Clear();
        state.BackoffUntil = now + wait;
        stateStore.Save(state);

        logger.LogWarning("Stall watchdog: TorBox rate limit (retry after {RetryAfter}); missing-submission history cleared, next attempt after {BackoffUntil}", ex.RetryAfter, state.BackoffUntil);
    }

    private void RecordProviderFailure(StalledJobState state, DateTimeOffset now, String message)
    {
        state.ConsecutiveFailures++;
        state.MissingObservations.Clear();

        // 1h, 2h, 4h, 8h, capped at 12h. Processing-stall observations retain their existing continuity rules.
        var hours = Math.Min(12, Math.Pow(2, Math.Min(state.ConsecutiveFailures - 1, 4)));
        state.BackoffUntil = now + TimeSpan.FromHours(hours);
        stateStore.Save(state);

        logger.LogWarning("Stall watchdog: TorBox snapshot failed ({Message}); missing-submission history cleared, next attempt after {BackoffUntil}", message, state.BackoffUntil);
    }

    private async Task<Boolean> TryMarkFailed(StallDecision decision, DateTimeOffset now, String context)
    {
        // Re-read local state immediately before mutating (database only, no provider request).
        var current = await torrentData.GetById(decision.TorrentId);

        if (current == null || current.RdId != decision.RdId
            || (decision.IsMissing
                ? MissingProviderContext() != context || !MissingSubmissionEvaluator.IsCandidate(current)
                  || MissingSubmissionEvaluator.Fingerprint(current) != decision.Observation.Fingerprint
                : !StalledJobEvaluator.IsCandidate(current)))
        {
            logger.LogInformation("Stall watchdog: skipped {TorrentId}, local state changed since evaluation", decision.TorrentId);

            return false;
        }

        if (current.Downloads.Any(m => runnerState.ActiveDownloadClients.ContainsKey(m.DownloadId) || runnerState.ActiveUnpackClients.ContainsKey(m.DownloadId)))
        {
            logger.LogInformation("Stall watchdog: skipped {TorrentId}, local download activity present", decision.TorrentId);

            return false;
        }

        // Same terminal state as the built-in lifetime expiry (retries exhausted, Completed + Error, no Retry),
        // but written with one conditional UPDATE that re-applies every guard atomically. If a download, retry,
        // or status change landed after the read above, nothing is written. DeleteOnError is the owner's own removal policy:
        // it does not stop the job from being failed, and TorrentRunner applies it later as for any other error.
        var marked = decision.IsMissing
            ? await torrentData.TryMarkMissingSubmissionFailed(current, decision.Reason, now)
            : await torrentData.TryMarkStalledFailed(current.TorrentId, decision.RdId, decision.Reason, now);
        if (!marked)
        {
            logger.LogInformation("Stall watchdog: skipped {TorrentId}, local state changed before the failure write", decision.TorrentId);

            return false;
        }

        logger.LogWarning("Stall watchdog: marked {TorrentName} ({TorrentId}, hash {RdId}) as failed: {Reason}",
                          current.RdName,
                          current.TorrentId,
                          current.RdId,
                          decision.Reason);

        return true;
    }
}
