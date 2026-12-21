using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using RdtClient.Data.Data;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Test.Helpers;
using RdtClient.Service.Test.Services.StalledJobs;
using TorBoxNET;
using Torrent = RdtClient.Data.Models.Data.Torrent;

namespace RdtClient.Service.Test.Regression;

/// <summary>
///     Status right after adding, provider deletes that are logged and retried, TorBox-queued jobs, and not trusting a
///     single missing listing. Real SQLite, TorBox stubbed (strict), no network. SYNTHETIC DATA ONLY.
/// </summary>
[Collection(StalledJobCollection.Name)]
public class ProviderSyncFixesTests : IAsyncLifetime
{
    private readonly String _directory = Path.Combine(Path.GetTempPath(), $"rdt-provider-sync-{Guid.NewGuid():N}");
    private readonly TestSettings _settings = new();
    private readonly TorrentRunnerState _runnerState = new();
    private readonly Mock<IUsenetApi> _usenetApi = new(MockBehavior.Strict);

    private Mock<TorBoxDebridClient> _torBox = null!;
    private Func<Torrent, Task<TorBoxJobRef?>> _find = t => Task.FromResult<TorBoxJobRef?>(new(t.Type, 1, false));
    private Func<TorBoxJobRef, Task> _delete = _ => Task.CompletedTask;
    private readonly List<TorBoxJobRef> _deleted = [];
    private Int32 _lookups;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _settings.Current.Provider.Provider = Provider.TorBox;
        _settings.Current.Provider.ApiKey = Fixtures.DummyApiKey;
        _settings.Current.Provider.StalledNzbTimeoutHours = 0;
        _settings.Current.Integrations.Default.DeleteOnError = 0;
        _settings.Current.DownloadClient.DownloadPath = Path.Combine(_directory, "downloads");
        _runnerState.FailedRemovals.Interval = TimeSpan.Zero;

        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, true);

        return Task.CompletedTask;
    }

    private DataContext CreateContext()
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, "rdtclient.db"), ForeignKeys = true }.ToString();

        return new(new DbContextOptionsBuilder<DataContext>().UseSqlite(connection).Options);
    }

    private (Torrents torrents, TorrentRunner runner) Create(DataContext context)
    {
        _torBox = new(Mock.Of<ILogger<TorBoxDebridClient>>(),
                      new Mock<IHttpClientFactory>(MockBehavior.Strict).Object,
                      Mock.Of<IDownloadableFileFilter>(),
                      new RateLimitCoordinator(),
                      _settings)
        {
            CallBase = true
        };

        var api = new Mock<ITorBoxNetClient>(MockBehavior.Strict);
        api.Setup(m => m.Usenet).Returns(_usenetApi.Object);
        _torBox.Protected().Setup<ITorBoxNetClient>("GetClient", ItExpr.IsAny<String>()).Returns(api.Object);

        _torBox.Setup(m => m.FindTrackedJob(It.IsAny<Torrent>())).Returns((Torrent t) =>
        {
            _lookups++;

            return _find(t);
        });

        _torBox.Setup(m => m.DeleteJob(It.IsAny<TorBoxJobRef>())).Returns(async (TorBoxJobRef job) =>
        {
            await _delete(job);
            _deleted.Add(job);
        });

        var data = new TorrentData(context);
        var downloads = new Downloads(new DownloadData(context));
        var torrents = new Torrents(Mock.Of<ILogger<Torrents>>(), data, downloads, null!, null!, null!, null!, null!, null!, null!, _torBox.Object, null!, _settings, _runnerState);
        var runner = new TorrentRunner(Mock.Of<ILogger<TorrentRunner>>(), torrents, downloads, new(null!, torrents, Mock.Of<IPremiumizeProgressTracker>()), Mock.Of<IHttpClientFactory>(), new RateLimitCoordinator(), _settings, _runnerState);

        return (torrents, runner);
    }

    private static Torrent Job(String name, String? rdId = null)
    {
        return new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = $"local-{name}",
            RdId = rdId ?? $"provider-{name}",
            RdName = name,
            Type = DownloadType.Nzb,
            ClientKind = Provider.TorBox,
            Added = DateTimeOffset.UtcNow,
            RdAdded = DateTimeOffset.UtcNow,
            RdStatus = TorrentStatus.Downloading,
            DownloadClient = RdtClient.Data.Enums.DownloadClient.Bezzad
        };
    }

    private async Task Seed(params Torrent[] rows)
    {
        await using var context = CreateContext();
        context.AddRange(rows);
        await context.SaveChangesAsync();
    }

    private async Task Delete(Torrent torrent, Boolean deleteData = true)
    {
        await using var context = CreateContext();
        await Create(context).torrents.Delete(torrent.TorrentId, deleteData, true, false);
    }

    private async Task Tick(Int32 times = 1)
    {
        await using var context = CreateContext();
        var runner = Create(context).runner;

        for (var i = 0; i < times; i++)
        {
            await runner.Tick();
        }
    }

    private PendingProviderDelete? Pending(Torrent torrent)
    {
        return _runnerState.FailedRemovals.PendingProviderDeletes.GetValueOrDefault(torrent.TorrentId);
    }

    // --- status right after adding ---

    private async Task<Torrent> SubmitNzb(UsenetInfoResult? infoRightAfterAdd)
    {
        _settings.Current.Provider.MaxParallelDownloads = 0;

        _usenetApi.Setup(m => m.AddFileAsync(It.IsAny<Byte[]>(), It.IsAny<Int32>(), It.IsAny<String>(), It.IsAny<String?>(), It.IsAny<Boolean>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(new Response<UsenetAddResult> { Data = new() { Hash = "synthetic0added0hash0000000000001" } });

        _usenetApi.Setup(m => m.GetCurrentAsync(true, It.IsAny<Int32>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(infoRightAfterAdd == null ? [] : [infoRightAfterAdd]);
        _usenetApi.Setup(m => m.GetQueuedAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await using var context = CreateContext();
        var (torrents, runner) = Create(context);
        var nzb = Encoding.UTF8.GetBytes(ExecutableFileDetectorTest.Nzb("\"Synthetic.mkv\" yEnc (1/1)"));
        var added = await torrents.AddNzbFileToDebridQueue(nzb, "Synthetic.nzb", new() { DownloadClient = RdtClient.Data.Enums.DownloadClient.Bezzad });

        await runner.Tick();

        await using var verify = CreateContext();

        return await verify.Torrents.AsNoTracking().SingleAsync(m => m.TorrentId == added.TorrentId);
    }

    [Fact]
    public async Task AfterAdding_StatusComesFromTheProviderImmediately()
    {
        var after = await SubmitNzb(new() { Hash = "synthetic0added0hash0000000000001", Name = "Synthetic", DownloadState = "downloading", Progress = 0.2, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });

        Assert.Equal(TorrentStatus.Downloading, after.RdStatus);
        Assert.Equal("downloading", after.RdStatusRaw);
        Assert.Equal(20, after.RdProgress);
    }

    [Fact]
    public async Task AfterAdding_NotListedYet_IsNotShownAsNotAdded()
    {
        var after = await SubmitNzb(null);

        Assert.Equal("synthetic0added0hash0000000000001", after.RdId);
        Assert.Equal(TorrentStatus.Processing, after.RdStatus); // not "Not Yet Added to Provider"
        Assert.NotEqual("deleted", after.RdStatusRaw);
    }

    // --- deletes: logged and retried instead of ignored ---

    [Fact]
    public async Task FailedProviderDelete_IsRetriedLater_UntilItWorks()
    {
        var job = Job("retry");
        await Seed(job);
        _delete = _ => throw new HttpRequestException("synthetic DATABASE_ERROR");

        await Delete(job);

        Assert.Equal(1, Pending(job)!.Attempts);
        _runnerState.FailedRemovals.PendingProviderDeletes[job.TorrentId] = Pending(job)! with { NextAttemptAt = DateTimeOffset.MinValue };

        _delete = _ => Task.CompletedTask;
        await Tick();

        Assert.Null(Pending(job));
        Assert.Single(_deleted);
    }

    [Fact]
    public async Task ProviderDelete_GivesUpAfterFiveAttempts_AndSaysSo()
    {
        var job = Job("hopeless");
        await Seed(job);
        _delete = _ => throw new HttpRequestException("synthetic");
        _runnerState.FailedRemovals.RetryDelay = TimeSpan.Zero;

        await Delete(job);
        await Tick(10);

        Assert.Null(Pending(job));
        Assert.Equal(FailedJobRemovalState.MaxProviderDeleteAttempts, _lookups);
    }

    [Fact]
    public async Task RateLimitedDelete_WaitsAsLongAsAsked_AndPausesOthers()
    {
        var job = Job("slow");
        await Seed(job);
        _delete = _ => throw new RateLimitException("slow down", TimeSpan.FromMinutes(20));

        await Delete(job);

        Assert.Equal(0, Pending(job)!.Attempts);
        Assert.True(Pending(job)!.NextAttemptAt > DateTimeOffset.UtcNow.AddMinutes(19));

        await Tick(5);
        Assert.Equal(1, _lookups); // nothing retried early
    }

    [Fact]
    public async Task RateLimitDuringALaterRetry_WaitsAsLongAsAsked()
    {
        var job = Job("slow-retry");
        await Seed(job);
        _delete = _ => throw new HttpRequestException("synthetic");
        await Delete(job);
        _runnerState.FailedRemovals.PendingProviderDeletes[job.TorrentId] = Pending(job)! with { NextAttemptAt = DateTimeOffset.MinValue };

        _delete = _ => throw new RateLimitException("slow down", TimeSpan.FromMinutes(20));
        await Tick();

        Assert.True(Pending(job)!.NextAttemptAt > DateTimeOffset.UtcNow.AddMinutes(19));
        Assert.True(_runnerState.FailedRemovals.NextAllowedAt > DateTimeOffset.UtcNow.AddMinutes(19));
        Assert.Equal(1, Pending(job)!.Attempts); // a rate limit is not counted as a failed attempt
    }

    [Fact]
    public async Task Delete_WaitsForTheSubmissionLock_AndRechecksOwnership()
    {
        var removed = Job("locked");
        await Seed(removed);

        await Torrents.ProviderMutationLock.WaitAsync();
        Task deletion;

        try
        {
            deletion = Delete(removed);
            await Task.Delay(300);
            Assert.Equal(0, _lookups); // nothing happens while a submission or sync holds the lock

            await Seed(Job("locked-2", removed.RdId)); // submitted meanwhile, onto the same provider job
        }
        finally
        {
            Torrents.ProviderMutationLock.Release();
        }

        await deletion;

        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task JobAddedBetweenLookupAndDelete_KeepsTheProviderJob()
    {
        var removed = Job("between");
        await Seed(removed);

        _find = async t =>
        {
            await Seed(Job("between-2", removed.RdId));

            return new(t.Type, 4, false);
        };

        await Delete(removed);

        Assert.Equal(1, _lookups);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task ProviderJobUsedByAnotherListedJob_IsNotDeleted()
    {
        var removed = Job("shared");
        var other = Job("shared-2", removed.RdId);
        await Seed(removed, other);

        await Delete(removed);

        Assert.Empty(_deleted);
        Assert.Equal(0, _lookups);
        Assert.Null(Pending(removed));
    }

    [Fact]
    public async Task PendingRetry_IsDropped_WhenAnotherJobNowUsesIt()
    {
        var job = Job("reused");
        await Seed(job);
        _delete = _ => throw new HttpRequestException("synthetic");
        await Delete(job);

        await Seed(Job("reused-2", job.RdId)); // e.g. Sonarr grabbed the same NZB again
        _runnerState.FailedRemovals.PendingProviderDeletes[job.TorrentId] = Pending(job)! with { NextAttemptAt = DateTimeOffset.MinValue };
        _delete = _ => Task.CompletedTask;

        await Tick();

        Assert.Null(Pending(job));
        Assert.Empty(_deleted);
    }

    // --- TorBox's own queue ---

    [Fact]
    public async Task JobStillInTorBoxQueue_IsDeletedFromTheQueue()
    {
        var job = Job("queued");
        await Seed(job);
        _find = t => Task.FromResult<TorBoxJobRef?>(new(t.Type, 55, true));

        await Delete(job);

        var deleted = Assert.Single(_deleted);
        Assert.True(deleted.Queued);
        Assert.Equal(55, deleted.Id);
    }

    // --- one missing listing is not trusted ---

    [Fact]
    public async Task JobNotListedOnce_IsCheckedAgain_BeforeBeingTreatedAsGone()
    {
        var job = Job("blink");
        await Seed(job);
        var listed = false;
        _find = t => Task.FromResult<TorBoxJobRef?>(listed ? new(t.Type, 9, false) : null);

        await Delete(job);
        Assert.NotNull(Pending(job)!.MissingSince);

        // It shows up again (it was moving from TorBox's queue to its job list), so it does get deleted.
        listed = true;
        _runnerState.FailedRemovals.PendingProviderDeletes[job.TorrentId] = Pending(job)! with { NextAttemptAt = DateTimeOffset.MinValue };
        await Tick();

        Assert.Null(Pending(job));
        Assert.Equal(9, Assert.Single(_deleted).Id);
    }

    [Fact]
    public async Task PendingDelete_MissThenFoundButFailedThenMiss_IsNotTreatedAsGone()
    {
        var job = Job("flicker");
        await Seed(job);
        var listed = false;
        _find = t => Task.FromResult<TorBoxJobRef?>(listed ? new(t.Type, 3, false) : null);
        _delete = _ => throw new HttpRequestException("synthetic");

        await Delete(job); // miss: starts the clock
        Assert.NotNull(Pending(job)!.MissingSince);

        listed = true; // found, but the delete fails
        _runnerState.FailedRemovals.PendingProviderDeletes[job.TorrentId] = Pending(job)! with { NextAttemptAt = DateTimeOffset.MinValue };
        await Tick();
        Assert.Null(Pending(job)!.MissingSince);

        // Long after the first miss, it is missing again: that is a new first miss, not a confirmation.
        listed = false;
        _runnerState.FailedRemovals.PendingProviderDeletes[job.TorrentId] = Pending(job)! with { NextAttemptAt = DateTimeOffset.MinValue };
        _runnerState.FailedRemovals.NextAllowedAt = DateTimeOffset.MinValue;
        await Tick();

        Assert.NotNull(Pending(job)); // still waiting for a second look
        Assert.NotNull(Pending(job)!.MissingSince);
    }

    [Fact]
    public async Task FailedCleanup_MissThenFoundButFailedThenMiss_IsNotTreatedAsGone()
    {
        var job = Job("flicker-failed");
        job.Error = "Debrid error: synthetic";
        job.Completed = DateTimeOffset.UtcNow.AddHours(-2);
        job.DeleteOnError = 30;
        await Seed(job);

        var listed = false;
        _find = t => Task.FromResult<TorBoxJobRef?>(listed ? new(t.Type, 3, false) : null);
        _delete = _ => throw new HttpRequestException("synthetic");
        _runnerState.FailedRemovals.RetryDelay = TimeSpan.FromMilliseconds(300);

        async Task<Boolean> RemoveFailed()
        {
            await using var context = CreateContext();

            return await Create(context).torrents.RemoveFailed(job.TorrentId);
        }

        Assert.False(await RemoveFailed()); // miss: starts the clock

        listed = true; // found, but the delete fails
        await Assert.ThrowsAsync<HttpRequestException>(RemoveFailed);

        await Task.Delay(500); // longer than the wait since the first miss
        listed = false;
        Assert.False(await RemoveFailed()); // a new first miss, not a confirmation

        await using var verify = CreateContext();
        Assert.True(await verify.Torrents.AnyAsync(m => m.TorrentId == job.TorrentId));
    }

    [Fact]
    public async Task FailedCleanup_OwnerGoneDuringCleanup_RemovesNothingWithoutALookup()
    {
        var failed = Job("handover");
        failed.Error = "Debrid error: synthetic";
        failed.Completed = DateTimeOffset.UtcNow.AddHours(-2);
        failed.DeleteOnError = 30;
        var owner = Job("handover-owner", failed.RdId);
        await Seed(failed, owner);

        async Task<Boolean> RemoveFailed()
        {
            await using var context = CreateContext();

            return await Create(context).torrents.RemoveFailed(failed.TorrentId);
        }

        Task<Boolean> removal;
        await Torrents.OwnershipMutationLock.WaitAsync();

        try
        {
            removal = RemoveFailed(); // first check sees the owner, so no lookup; then waits for the lock

            // Wait until the cleanup holds the provider lock (it then does a quick database read and blocks on the
            // ownership lock), instead of guessing with a fixed delay.
            var deadline = DateTime.UtcNow.AddSeconds(30);

            while (Torrents.ProviderMutationLock.CurrentCount != 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal(0, Torrents.ProviderMutationLock.CurrentCount);
            await Task.Delay(500);

            await using var context = CreateContext();
            context.Torrents.Remove(await context.Torrents.SingleAsync(m => m.TorrentId == owner.TorrentId));
            await context.SaveChangesAsync();
        }
        finally
        {
            Torrents.OwnershipMutationLock.Release();
        }

        Assert.False(await removal);
        Assert.Equal(0, _lookups);
        Assert.Empty(_deleted);

        await using (var verify = CreateContext())
        {
            Assert.True(await verify.Torrents.AnyAsync(m => m.TorrentId == failed.TorrentId));
        }

        // Next attempt looks it up and cleans up properly.
        Assert.True(await RemoveFailed());
        Assert.Equal(1, _lookups);
        Assert.Single(_deleted);
    }

    [Fact]
    public async Task JobNotListedTwice_IsTreatedAsGone()
    {
        var job = Job("gone");
        await Seed(job);
        _find = _ => Task.FromResult<TorBoxJobRef?>(null);
        _runnerState.FailedRemovals.RetryDelay = TimeSpan.Zero;

        await Delete(job);
        await Tick();

        Assert.Null(Pending(job));
        Assert.Empty(_deleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateRdData_NzbLegacyHash_IsPreservedAndAmbiguityNeverDeletesOrImports(Boolean duplicate)
    {
        _settings.Current.Provider.AutoDelete = true;
        _settings.Current.Provider.AutoImport = true;
        var legacy = Job("legacy", "cached-provider-hash");
        legacy.RdAdded = DateTimeOffset.UtcNow.AddDays(-1);
        await Seed(legacy);
        await using var context = CreateContext();
        var (torrents, _) = Create(context);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync([]);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync([]);
        var active = new List<UsenetInfoResult>
        {
            new() { Id = 42, Hash = "cached-provider-hash", Name = "provider-name", Progress = 0.25, DownloadState = "downloading", CreatedAt = DateTimeOffset.UtcNow }
        };
        if (duplicate)
        {
            active.Add(new() { Id = 43, Hash = "cached-provider-hash", Name = "same-name", DownloadState = "completed", CreatedAt = DateTimeOffset.UtcNow });
        }
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync(active);
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync([]);
        await torrents.UpdateRdData();
        await using var verify = CreateContext();
        var stored = Assert.Single(await verify.Torrents.AsNoTracking().ToListAsync());
        Assert.Equal(legacy.TorrentId, stored.TorrentId);
        Assert.Equal("cached-provider-hash", stored.RdId);
        Assert.Equal(legacy.Hash, stored.Hash);
        Assert.Equal(duplicate ? "legacy" : "provider-name", stored.RdName);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task UpdateRdData_NumericAndLegacyRowsSharingHash_PreservesBothWithoutGuessing()
    {
        _settings.Current.Provider.AutoDelete = true;
        var legacy = Job("legacy", "shared-provider-hash");
        legacy.RdAdded = DateTimeOffset.UtcNow.AddDays(-1);
        var numeric = Job("numeric", "torbox:usenet:42");
        await Seed(legacy, numeric);
        await using var context = CreateContext();
        var (torrents, _) = Create(context);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync([]);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync([]);
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync([
            new() { Id = 42, Hash = "shared-provider-hash", Name = "numeric-provider-name", Progress = 0.25, DownloadState = "downloading", CreatedAt = DateTimeOffset.UtcNow }
        ]);
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync([]);
        await torrents.UpdateRdData();
        await using var verify = CreateContext();
        var stored = await verify.Torrents.AsNoTracking().ToListAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal("shared-provider-hash", stored.Single(t => t.TorrentId == legacy.TorrentId).RdId);
        Assert.Equal("legacy", stored.Single(t => t.TorrentId == legacy.TorrentId).RdName);
        Assert.Equal(25, stored.Single(t => t.TorrentId == numeric.TorrentId).RdProgress);
    }

    [Fact]
    public async Task UpdateRdData_NzbAndTorrentOverlappingIds_UpdatesOnlyTheirOwnJobs()
    {
        var nzb = Job("numeric", "torbox:usenet:42");
        var other = Job("torrent", "42");
        other.Type = DownloadType.Torrent;
        await Seed(nzb, other);
        await using var context = CreateContext();
        var (torrents, _) = Create(context);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync([
            new() { Id = 42, Hash = "torrent-hash", Name = "torrent-provider-name", Progress = 0.75, DownloadState = "downloading", CreatedAt = DateTime.UtcNow }
        ]);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync([]);
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync([
            new() { Id = 42, Hash = "cached-hash", Name = "nzb-provider-name", Progress = 0.25, DownloadState = "downloading", CreatedAt = DateTimeOffset.UtcNow }
        ]);
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync([]);
        await torrents.UpdateRdData();
        await using var verify = CreateContext();
        var stored = await verify.Torrents.AsNoTracking().ToListAsync();
        Assert.Equal(25, stored.Single(t => t.TorrentId == nzb.TorrentId).RdProgress);
        Assert.Equal(75, stored.Single(t => t.TorrentId == other.TorrentId).RdProgress);
        Assert.Equal(nzb.Hash, stored.Single(t => t.TorrentId == nzb.TorrentId).Hash);
    }

    // --- AutoDelete never acts on a job the provider has not listed yet ---

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AutoDelete_OnlyForJobsTheProviderHasListedBefore(Boolean listedBefore, Boolean expectKept)
    {
        _settings.Current.Provider.AutoDelete = true;
        var job = Job("fresh");
        job.RdAdded = listedBefore ? DateTimeOffset.UtcNow.AddHours(-1) : null;
        job.RdStatus = TorrentStatus.Processing;
        await Seed(job);

        await using var context = CreateContext();
        var (torrents, _) = Create(context);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync([]);
        _torBox.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync([]);
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync([]);
        _torBox.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync([]);

        await torrents.UpdateRdData();

        await using var verify = CreateContext();
        Assert.Equal(expectKept, await verify.Torrents.AnyAsync(m => m.TorrentId == job.TorrentId));
    }
}

/// <summary>Real HTTP pipeline with a capturing stub; nothing leaves the process.</summary>
public class TorBoxQueueRequestTest
{
    private sealed class Handler(Func<HttpRequestMessage, String> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, String Url, String? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            return new(HttpStatusCode.OK) { Content = new StringContent(respond(request)) };
        }
    }

    private static TorBoxDebridClient Create(Handler handler)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRateLimitCoordinator, RateLimitCoordinator>();
        services.RegisterHttpClients();
        services.AddHttpClient(DiConfig.TORBOX_WATCHDOG_CLIENT).ConfigurePrimaryHttpMessageHandler(() => handler);
        var provider = services.BuildServiceProvider();

        var settings = new TestSettings();
        settings.Current.Provider.ApiKey = Fixtures.DummyApiKey;

        return new(Mock.Of<ILogger<TorBoxDebridClient>>(), provider.GetRequiredService<IHttpClientFactory>(), Mock.Of<IDownloadableFileFilter>(), provider.GetRequiredService<IRateLimitCoordinator>(), settings);
    }

    private static Torrent Nzb(String hash)
    {
        return new() { Type = DownloadType.Nzb, RdId = hash, Hash = "local" };
    }

    [Fact]
    public async Task Find_ChecksTheJobListFirst_ThenTheQueue()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("mylist")
                                      ? """{"success":true,"data":[{"id":1,"hash":"other"}]}"""
                                      : """{"success":true,"data":[{"id":7,"hash":"mine","type":"usenet"}]}""");

        var job = await Create(handler).FindTrackedJob(Nzb("MINE"));

        Assert.Equal(new TorBoxJobRef(DownloadType.Nzb, 7, true), job);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("usenet/mylist", handler.Requests[0].Url);
        Assert.Equal("https://api.torbox.app/v1/api/queued/getqueued?type=usenet&bypass_cache=true&limit=1000", handler.Requests[1].Url);
    }

    [Fact]
    public async Task Find_LegacyNzbInTheJobList_AlsoChecksQueueForAmbiguity()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("mylist")
            ? """{"success":true,"data":[{"id":3,"hash":"mine"}]}"""
            : """{"success":true,"data":[]}""");

        Assert.Equal(new TorBoxJobRef(DownloadType.Nzb, 3, false), await Create(handler).FindTrackedJob(Nzb("mine")));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Find_QueueIdsAreNeverMatchedAsJobIds()
    {
        // Torrent tracked by job id 7; a queued item that happens to have queue id 7 is a different job.
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("mylist")
                                      ? """{"success":true,"data":[]}"""
                                      : """{"success":true,"data":[{"id":7,"hash":"someone-else","type":"torrent"}]}""");

        Assert.Null(await Create(handler).FindTrackedJob(new() { Type = DownloadType.Torrent, RdId = "7", Hash = "infohash" }));
    }

    [Fact]
    public async Task Find_QueuedTorrent_TrackedByJobId_IsFoundByItsHash()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("mylist")
                                      ? """{"success":true,"data":[]}"""
                                      : """{"success":true,"data":[{"id":12,"hash":"INFOHASH","type":"torrent"}]}""");

        var job = await Create(handler).FindTrackedJob(new() { Type = DownloadType.Torrent, RdId = "99", Hash = "infohash" });

        Assert.Equal(new TorBoxJobRef(DownloadType.Torrent, 12, true), job);
        Assert.Contains("type=torrent", handler.Requests[1].Url);
    }

    [Fact]
    public async Task Find_NzbLocalHash_IsNotUsed()
    {
        // An NZB's local Hash is a hash of the NZB file, not TorBox's. A queued job that happens to match it is not ours.
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("mylist")
                                      ? """{"success":true,"data":[]}"""
                                      : """{"success":true,"data":[{"id":12,"hash":"local","type":"usenet"}]}""");

        Assert.Null(await Create(handler).FindTrackedJob(Nzb("mine")));
    }

    [Fact]
    public async Task Find_UnreadableQueue_Throws()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("mylist") ? """{"success":true,"data":[]}""" : "not json");

        await Assert.ThrowsAnyAsync<Exception>(() => Create(handler).FindTrackedJob(Nzb("mine")));
    }

    [Fact]
    public async Task DeleteQueued_UsesTheQueueDeleteCall()
    {
        var handler = new Handler(_ => """{"success":true}""");

        await Create(handler).DeleteJob(new(DownloadType.Nzb, 55, true));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.torbox.app/v1/api/queued/controlqueued", request.Url);
        Assert.Equal("""{"queued_id":55,"operation":"delete"}""", request.Body);
    }

    [Fact]
    public async Task DeleteActive_UsesTheUsenetDeleteCall()
    {
        var handler = new Handler(_ => """{"success":true}""");

        await Create(handler).DeleteJob(new(DownloadType.Nzb, 9, false));

        Assert.Equal("https://api.torbox.app/v1/api/usenet/controlusenetdownload", Assert.Single(handler.Requests).Url);
    }
}
