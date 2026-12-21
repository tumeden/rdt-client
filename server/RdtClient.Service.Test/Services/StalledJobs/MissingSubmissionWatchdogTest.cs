using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.StalledJobs;
using static RdtClient.Service.Test.Services.StalledJobs.Fixtures;

namespace RdtClient.Service.Test.Services.StalledJobs;

public partial class StalledJobWatchdogTest
{
    private void MissingSnapshots()
    {
        var empty = TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[]}""");
        _snapshot.Setup(m => m.GetSnapshot()).ReturnsAsync(empty);
        _snapshot.Setup(m => m.GetQueuedSnapshot()).ReturnsAsync(empty);
        _torrentData.Setup(m => m.TryMarkMissingSubmissionFailed(It.IsAny<Torrent>(), It.IsAny<String>(), It.IsAny<DateTimeOffset>()))
                    .ReturnsAsync((Torrent t, String error, DateTimeOffset at) =>
                    {
                        t.Completed = at;
                        t.Error = error;
                        t.RetryCount = t.TorrentRetryAttempts;
                        return true;
                    });
    }

    [Fact]
    public async Task MissingSubmission_RestartsPersistedHistory_AndRequestsEachEndpointOnlyHourly()
    {
        MissingSnapshots();
        var job = SubmittedNzb("missing");
        job.RdAdded = null;
        _local.Add(job);
        var directory = Path.Combine(Path.GetTempPath(), $"rdt-missing-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var app = new AppSettings { Database = new() { Path = Path.Combine(directory, "test.db") } };
            for (var hour = 0; hour <= 6; hour++)
            {
                // New watchdog AND file store each time: no in-memory continuity dependency.
                var store = new StalledJobStateStore(Mock.Of<ILogger<StalledJobStateStore>>(), app);
                var watchdog = CreateWatchdog(store);
                var result = await watchdog.RunOnce();
                Assert.Equal(hour == 6 ? 1 : 0, result.Failed.Count);
                Assert.Equal(StalledJobRunOutcome.NotDue, (await CreateWatchdog(store).RunOnce()).Outcome);
                _clock.Advance(TimeSpan.FromHours(1));
            }
            _snapshot.Verify(m => m.GetSnapshot(), Times.Exactly(7));
            _snapshot.Verify(m => m.GetQueuedSnapshot(), Times.Exactly(7));
            Assert.NotNull(job.Completed);
            Assert.Null(job.Retry);
            VerifyNoDeletionOrResubmission();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MissingSubmission_ContextRoundTripDuringEarlyReturn_PersistsInvalidation(Boolean backingOff, Boolean timeoutChange)
    {
        MissingSnapshots();
        var job = SubmittedNzb("missing");
        _local.Add(job);
        var directory = Path.Combine(Path.GetTempPath(), $"rdt-missing-context-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var app = new AppSettings { Database = new() { Path = Path.Combine(directory, "test.db") } };
            StalledJobStateStore Store() => new(Mock.Of<ILogger<StalledJobStateStore>>(), app);
            for (var hour = 0; hour < 6; hour++)
            {
                await CreateWatchdog(Store()).RunOnce();
                if (hour < 5) _clock.Advance(TimeSpan.FromHours(1));
            }
            var before = Store().Load();
            Assert.Equal(6, Assert.Single(before.MissingObservations).Value.ObservationCount);
            if (backingOff)
            {
                before.BackoffUntil = _clock.Now.AddHours(2);
                Store().Save(before);
            }
            _clock.Advance(TimeSpan.FromMinutes(backingOff ? 70 : 10));
            if (timeoutChange) _settings.Current.Provider.StalledNzbTimeoutHours = 7;
            else _settings.Current.Provider.ApiKey = "another-synthetic-key";
            var expected = backingOff ? StalledJobRunOutcome.BackingOff : StalledJobRunOutcome.NotDue;
            Assert.Equal(expected, (await CreateWatchdog(Store()).RunOnce()).Outcome);
            var changed = Store().Load();
            Assert.Empty(changed.MissingObservations);
            Assert.NotEqual(before.MissingProviderContext, changed.MissingProviderContext);
            Assert.Equal(before.LastRunAt, changed.LastRunAt);
            Assert.Equal(before.BackoffUntil, changed.BackoffUntil);

            // Restart and restore A within the same hour: persisted A history must not resurrect.
            _settings.Current.Provider.StalledNzbTimeoutHours = 6;
            _settings.Current.Provider.ApiKey = DummyApiKey;
            Assert.Equal(expected, (await CreateWatchdog(Store()).RunOnce()).Outcome);
            Assert.Empty(Store().Load().MissingObservations);
            Assert.Equal(before.MissingProviderContext, Store().Load().MissingProviderContext);
            _snapshot.Verify(m => m.GetSnapshot(), Times.Exactly(6));
            _snapshot.Verify(m => m.GetQueuedSnapshot(), Times.Exactly(6));

            _clock.Advance(TimeSpan.FromHours(backingOff ? 2 : 1));
            Assert.Empty((await CreateWatchdog(Store()).RunOnce()).Failed);
            Assert.Equal(_clock.Now, Assert.Single(Store().Load().MissingObservations).Value.FirstObservedAt);
            Assert.Null(job.Completed);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("backoff")]
    [InlineData("last-run")]
    [InlineData("last-snapshot")]
    [InlineData("missing-observation")]
    [InlineData("small-rollback")]
    public async Task MissingSubmission_ClockRollbackBeforeEarlyReturn_PersistsInvalidationAcrossRestart(String source)
    {
        MissingSnapshots();
        var job = SubmittedNzb("missing");
        _local.Add(job);
        var directory = Path.Combine(Path.GetTempPath(), $"rdt-missing-clock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var app = new AppSettings { Database = new() { Path = Path.Combine(directory, "test.db") } };
            StalledJobStateStore Store() => new(Mock.Of<ILogger<StalledJobStateStore>>(), app);
            for (var hour = 0; hour < 6; hour++)
            {
                Assert.Empty((await CreateWatchdog(Store()).RunOnce()).Failed);
                if (hour < 5) _clock.Advance(TimeSpan.FromHours(1));
            }
            var before = Store().Load();
            var prior = Assert.Single(before.MissingObservations).Value;
            Assert.Equal(6, prior.ObservationCount);
            // Isolate each persisted source of a later observed time. Backoff is a future deadline,
            // not an observation; it must remain intact and must not itself trigger invalidation.
            if (source is "last-snapshot" or "missing-observation") before.LastRunAt = T0.AddHours(4.5);
            if (source is "last-run" or "missing-observation") before.LastSnapshotAt = T0.AddHours(4);
            if (source is "last-run" or "last-snapshot") prior.LastObservedAt = T0.AddHours(4);
            before.BackoffUntil = T0.AddHours(5.5);
            before.Observations["processing-history"] = new() { FirstObservedAt = T0, LastObservedAt = T0.AddHours(5), ObservationCount = 6 };
            Store().Save(before);

            _clock.Now = T0.AddHours(5).AddMinutes(source == "small-rollback" ? -1 : -15);
            var expected = source is "last-snapshot" or "missing-observation" ? StalledJobRunOutcome.NotDue : StalledJobRunOutcome.BackingOff;
            Assert.Equal(expected, (await CreateWatchdog(Store()).RunOnce()).Outcome);
            var invalidated = Store().Load();
            Assert.Empty(invalidated.MissingObservations);
            Assert.Equal(before.LastRunAt, invalidated.LastRunAt);
            Assert.Equal(before.LastSnapshotAt, invalidated.LastSnapshotAt);
            Assert.Equal(before.BackoffUntil, invalidated.BackoffUntil);
            Assert.Equal(before.MissingProviderContext, invalidated.MissingProviderContext);
            var processing = Assert.Single(invalidated.Observations).Value;
            Assert.Equal(6, processing.ObservationCount);
            Assert.Equal(T0, processing.FirstObservedAt);
            Assert.Equal(T0.AddHours(5), processing.LastObservedAt);
            _snapshot.Verify(m => m.GetSnapshot(), Times.Exactly(6));
            _snapshot.Verify(m => m.GetQueuedSnapshot(), Times.Exactly(6));

            // Restart after the wall clock recovers: old absence history must not resurrect.
            _clock.Now = T0.AddHours(6);
            var result = await CreateWatchdog(Store()).RunOnce();
            Assert.Equal(StalledJobRunOutcome.Evaluated, result.Outcome);
            Assert.Empty(result.Failed);
            var observation = Assert.Single(Store().Load().MissingObservations).Value;
            Assert.Equal(1, observation.ObservationCount);
            Assert.Equal(_clock.Now, observation.FirstObservedAt);
            Assert.Equal(_clock.Now, observation.LastObservedAt);
            Assert.Null(job.Completed);
            _torrentData.Verify(m => m.TryMarkMissingSubmissionFailed(It.IsAny<Torrent>(), It.IsAny<String>(), It.IsAny<DateTimeOffset>()), Times.Never);
            VerifyNoDeletionOrResubmission();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("error", 1)]
    [InlineData("malformed", 1)]
    [InlineData("null", 1)]
    [InlineData("rate-short", 1)]
    [InlineData("rate-long", 2)]
    public async Task QueuedFailure_StillEvaluatesActiveProcessing_SharedCapAndBackoff(String failure, Int32 backoffHours)
    {
        MissingSnapshots();
        var processing = Enumerable.Range(0, 12).Select(i => SubmittedNzb($"processing-{i}")).ToList();
        var missing = SubmittedNzb("missing");
        _local.AddRange(processing);
        _local.Add(missing);
        _snapshot.Setup(m => m.GetSnapshot()).ReturnsAsync(new ProviderUsenetSnapshot(processing.Select(t => StalledJob(t.RdId!)), true));
        for (var hour = 0; hour < 6; hour++)
        {
            Assert.Empty((await CreateWatchdog().RunOnce()).Failed);
            _clock.Advance(TimeSpan.FromHours(1));
        }
        switch (failure)
        {
            case "error": _snapshot.Setup(m => m.GetQueuedSnapshot()).ThrowsAsync(new HttpRequestException("synthetic")); break;
            case "malformed": _snapshot.Setup(m => m.GetQueuedSnapshot()).ReturnsAsync(TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[{}]}""")); break;
            case "null": _snapshot.Setup(m => m.GetQueuedSnapshot()).ReturnsAsync((IReadOnlyList<ProviderUsenetJob?>?)null); break;
            default: _snapshot.Setup(m => m.GetQueuedSnapshot()).ThrowsAsync(new RateLimitException("synthetic", TimeSpan.FromMinutes(failure == "rate-short" ? 2 : 120))); break;
        }
        var result = await CreateWatchdog().RunOnce();
        Assert.Equal(failure.StartsWith("rate-") ? StalledJobRunOutcome.RateLimited : StalledJobRunOutcome.ProviderError, result.Outcome);
        Assert.Equal(10, result.Failed.Count);
        Assert.All(result.Failed, id => Assert.Contains(processing, t => t.TorrentId == id));
        Assert.Equal(2, result.Stats!.Deferred);
        Assert.Null(missing.Completed);
        Assert.Empty(_store.State.MissingObservations);
        Assert.Equal(_clock.Now, _store.State.LastSnapshotAt);
        Assert.Equal(1, _store.State.ConsecutiveFailures);
        Assert.Equal(_clock.Now.AddHours(backoffHours), _store.State.BackoffUntil);
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(StalledJobRunOutcome.NotDue, (await CreateWatchdog().RunOnce()).Outcome);
        _clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(StalledJobRunOutcome.BackingOff, (await CreateWatchdog().RunOnce()).Outcome);
        _snapshot.Verify(m => m.GetSnapshot(), Times.Exactly(7));
        _snapshot.Verify(m => m.GetQueuedSnapshot(), Times.Exactly(7));
        _torrentData.Verify(m => m.TryMarkMissingSubmissionFailed(It.IsAny<Torrent>(), It.IsAny<String>(), It.IsAny<DateTimeOffset>()), Times.Never);
        VerifyNoDeletionOrResubmission();
    }

    [Fact]
    public async Task MissingSubmission_AccountChange_RestartsOwnClock()
    {
        MissingSnapshots();
        _local.Add(SubmittedNzb("missing"));
        for (var hour = 0; hour < 6; hour++)
        {
            await CreateWatchdog().RunOnce();
            _clock.Advance(TimeSpan.FromHours(1));
        }
        _settings.Current.Provider.ApiKey = "another-synthetic-key";
        Assert.Empty((await CreateWatchdog().RunOnce()).Failed);
        var observation = Assert.Single(_store.State.MissingObservations).Value;
        Assert.Equal(_clock.Now, observation.FirstObservedAt);
        Assert.Equal(1, observation.ObservationCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingSubmission_QueuedErrorOrRateLimit_ResetsHistoryAndBacksOff(Boolean rateLimited)
    {
        MissingSnapshots();
        _local.Add(SubmittedNzb("missing"));
        var watchdog = CreateWatchdog();
        await watchdog.RunOnce();
        _clock.Advance(TimeSpan.FromHours(1));
        if (rateLimited)
        {
            _snapshot.Setup(m => m.GetQueuedSnapshot()).ThrowsAsync(new RateLimitException("synthetic", TimeSpan.FromHours(2)));
        }
        else
        {
            _snapshot.Setup(m => m.GetQueuedSnapshot()).ReturnsAsync(TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[{}]}"""));
        }
        var result = await watchdog.RunOnce();
        Assert.Equal(rateLimited ? StalledJobRunOutcome.RateLimited : StalledJobRunOutcome.ProviderError, result.Outcome);
        Assert.Empty(_store.State.MissingObservations);
        _clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(StalledJobRunOutcome.BackingOff, (await watchdog.RunOnce()).Outcome);
        _snapshot.Verify(m => m.GetQueuedSnapshot(), Times.Exactly(2));
        Assert.Null(_local[0].Completed);
    }

    [Fact]
    public async Task MissingSubmission_StaleRead_IsRejectedBeforeAtomicWrite()
    {
        MissingSnapshots();
        var job = SubmittedNzb("missing");
        _local.Add(job);
        var watchdog = CreateWatchdog();
        for (var hour = 0; hour < 6; hour++)
        {
            await watchdog.RunOnce();
            _clock.Advance(TimeSpan.FromHours(1));
        }
        var changed = SubmittedNzb("missing");
        changed.TorrentId = job.TorrentId;
        changed.RdStatus = TorrentStatus.Processing;
        _torrentData.Setup(m => m.GetById(job.TorrentId)).ReturnsAsync(changed);
        Assert.Empty((await watchdog.RunOnce()).Failed);
        _torrentData.Verify(m => m.TryMarkMissingSubmissionFailed(It.IsAny<Torrent>(), It.IsAny<String>(), It.IsAny<DateTimeOffset>()), Times.Never);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("provider")]
    [InlineData("timeout")]
    public async Task MissingSubmission_ConfigurationChange_DiscardsHistory(String change)
    {
        MissingSnapshots();
        _local.Add(SubmittedNzb("missing"));
        await CreateWatchdog().RunOnce();
        _clock.Advance(TimeSpan.FromHours(1));
        switch (change)
        {
            case "disable": _settings.Current.Provider.StalledNzbTimeoutHours = 0; break;
            case "provider": _settings.Current.Provider.Provider = Provider.RealDebrid; break;
            case "timeout": _settings.Current.Provider.StalledNzbTimeoutHours = 3; break;
        }
        await CreateWatchdog().RunOnce();
        if (change == "timeout")
        {
            Assert.Equal(_clock.Now, Assert.Single(_store.State.MissingObservations).Value.FirstObservedAt);
        }
        else
        {
            Assert.Empty(_store.State.MissingObservations);
        }
    }

    [Theory]
    [MemberData(nameof(MissingSubmissionEvaluatorTest.UnsupportedDetailsByEndpoint), MemberType = typeof(MissingSubmissionEvaluatorTest))]
    public async Task MissingSubmission_UnsupportedDetail_NeverFailsAcrossSevenHourlyPolls(String detail, Boolean queued)
    {
        MissingSnapshots();
        var job = SubmittedNzb("missing");
        _local.Add(job);
        var snapshot = TorBoxUsenetSnapshotSource.Parse($$"""{"success":true,"detail":{{detail}},"data":[]}""");
        if (queued) _snapshot.Setup(m => m.GetQueuedSnapshot()).ReturnsAsync(snapshot);
        else _snapshot.Setup(m => m.GetSnapshot()).ReturnsAsync(snapshot);
        for (var hour = 0; hour <= 6; hour++)
        {
            Assert.Empty((await CreateWatchdog().RunOnce()).Failed);
            Assert.Null(job.Completed);
            _clock.Advance(TimeSpan.FromHours(1));
        }
        Assert.Empty(_store.State.MissingObservations);
        // Incomplete queued responses retain the existing exponential provider-error backoff.
        _snapshot.Verify(m => m.GetSnapshot(), Times.Exactly(queued ? 3 : 7));
        _snapshot.Verify(m => m.GetQueuedSnapshot(), Times.Exactly(queued ? 3 : 0));
        _torrentData.Verify(m => m.TryMarkMissingSubmissionFailed(It.IsAny<Torrent>(), It.IsAny<String>(), It.IsAny<DateTimeOffset>()), Times.Never);
        VerifyNoDeletionOrResubmission();
    }

    [Fact]
    public async Task MissingSubmission_IncompleteActiveListing_DropsHistoryWithoutQueueRequest()
    {
        MissingSnapshots();
        _local.Add(SubmittedNzb("missing"));
        await CreateWatchdog().RunOnce();
        _clock.Advance(TimeSpan.FromHours(1));
        _snapshot.Setup(m => m.GetSnapshot()).ReturnsAsync(TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[{}]}"""));
        Assert.Empty((await CreateWatchdog().RunOnce()).Failed);
        Assert.Empty(_store.State.MissingObservations);
        _snapshot.Verify(m => m.GetQueuedSnapshot(), Times.Once);
    }

    [Fact]
    public async Task MissingAndProcessingPaths_ShareOverallTenActionCap()
    {
        MissingSnapshots();
        var processing = Enumerable.Range(0, 6).Select(i => SubmittedNzb($"processing-{i}")).ToList();
        _local.AddRange(processing);
        _local.AddRange(Enumerable.Range(0, 9).Select(i => SubmittedNzb($"missing-{i}")));
        var active = new ProviderUsenetSnapshot(processing.Select(t => StalledJob(t.RdId!)), true);
        _snapshot.Setup(m => m.GetSnapshot()).ReturnsAsync(active);
        var watchdog = CreateWatchdog();
        StalledJobRunResult result = null!;
        for (var hour = 0; hour <= 6; hour++)
        {
            result = await watchdog.RunOnce();
            _clock.Advance(TimeSpan.FromHours(1));
        }
        Assert.Equal(10, result.Failed.Count);
        Assert.Equal(5, result.Stats!.Deferred);
        Assert.Equal(5, _local.Count(t => t.Completed == null));
        Assert.Equal(5, (await watchdog.RunOnce()).Failed.Count);
        VerifyNoDeletionOrResubmission();
    }
}
