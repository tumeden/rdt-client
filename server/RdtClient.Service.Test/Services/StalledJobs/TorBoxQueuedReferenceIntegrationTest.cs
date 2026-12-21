using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Services.StalledJobs;
using TorBoxNET;

namespace RdtClient.Service.Test.Services.StalledJobs;

public class TorBoxQueuedReferenceIntegrationTest
{
    [Fact]
    public async Task GetDownloads_QueuedTorrentAndNzb_KeepDistinctReferencesAndWatchdogExclusions()
    {
        const String reference = "AbCdProviderReference";
        var now = DateTimeOffset.UtcNow;
        var client = new Mock<TorBoxDebridClient>(Mock.Of<ILogger<TorBoxDebridClient>>(),
                                                 Mock.Of<IHttpClientFactory>(MockBehavior.Strict),
                                                 Mock.Of<IDownloadableFileFilter>(),
                                                 new RateLimitCoordinator(),
                                                 new TestSettings()) { CallBase = true };
        client.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetCurrentTorrents").ReturnsAsync([]);
        client.Protected().Setup<Task<IEnumerable<TorrentInfoResult>?>>("GetQueuedTorrents").ReturnsAsync([
            new() { Id = 41, Hash = reference, Name = "Synthetic torrent", DownloadState = "queued", CreatedAt = now.DateTime }
        ]);
        client.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetCurrentUsenet").ReturnsAsync([]);
        client.Protected().Setup<Task<IEnumerable<UsenetInfoResult>?>>("GetQueuedUsenet").ReturnsAsync([
            new() { Id = 42, Hash = reference, Name = "Synthetic NZB", DownloadState = "queued", CreatedAt = now.DateTime }
        ]);
        var providerJobs = await client.Object.GetDownloads();
        var queuedTorrent = Assert.Single(providerJobs, m => m.Type == DownloadType.Torrent);
        var queuedNzb = Assert.Single(providerJobs, m => m.Type == DownloadType.Nzb);
        Assert.Equal(reference.ToLowerInvariant(), queuedTorrent.Id);
        Assert.Equal(TorBoxUsenetIdentity.Queued(reference), queuedNzb.Id);

        var torrent = new Torrent { TorrentId = Guid.NewGuid(), Type = DownloadType.Torrent, RdId = queuedTorrent.Id };
        var nzb = new Torrent { TorrentId = Guid.NewGuid(), Type = DownloadType.Nzb, RdId = queuedNzb.Id, Hash = "different-local-nzb-hash" };
        // Only torrent queue entries use the new queued-control start operation.
        client.Protected().Setup<Task<Response>>("ControlQueued", 41, "start").ReturnsAsync(new Response { Success = false });
        await client.Object.UpdateData(torrent, queuedTorrent);
        await client.Object.UpdateData(nzb, queuedNzb);
        Assert.False(MissingSubmissionEvaluator.IsCandidate(torrent));
        // The SDK supplies UpdatedAt even for queued jobs; any ended timestamp conservatively excludes them.
        Assert.False(MissingSubmissionEvaluator.IsCandidate(nzb));
        Assert.NotNull(nzb.RdEnded);
        Assert.Equal(TorrentStatus.Processing, nzb.RdStatus);
        Assert.Equal(TorBoxUsenetIdentity.Queued(reference), nzb.RdId);
        Assert.Equal("[]", nzb.RdFiles);
        client.Protected().Verify("ControlQueued", Times.Once(), 41, "start");

        var empty = TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[]}""")!;
        var queued = TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[{"id":42,"hash":"AbCdProviderReference","download_state":"queued"}]}""")!;
        // A successful submission that has never appeared in a list has no provider timestamps yet.
        // Its RdId must still match the queued provider hash, not the local NZB hash or numeric queued id.
        var submitted = new Torrent
        {
            TorrentId = Guid.NewGuid(), Type = DownloadType.Nzb, RdId = reference,
            Hash = "different-local-nzb-hash", RdStatus = TorrentStatus.Processing,
            ClientKind = Provider.TorBox, RdFiles = "[]"
        };
        Assert.True(MissingSubmissionEvaluator.IsCandidate(submitted));
        var previous = new StalledJobState();
        var next = new StalledJobState();
        Assert.Empty(MissingSubmissionEvaluator.Evaluate(now, TimeSpan.FromHours(6), [submitted], empty, empty, previous, next));
        Assert.Single(next.MissingObservations);
        for (var minute = 1; minute < 360; minute++)
        {
            var observed = new StalledJobState();
            Assert.Empty(MissingSubmissionEvaluator.Evaluate(now.AddMinutes(minute), TimeSpan.FromHours(6), [submitted], empty, empty, next, observed));
            next = observed;
        }
        Assert.Single(MissingSubmissionEvaluator.Evaluate(now.AddHours(6), TimeSpan.FromHours(6), [submitted], empty, empty, next, new StalledJobState()));
        // Even an otherwise due missing observation is cleared by TorBox's queue representation.
        var reappeared = new StalledJobState();
        Assert.Empty(MissingSubmissionEvaluator.Evaluate(now.AddHours(6), TimeSpan.FromHours(6), [submitted], empty, queued, next, reappeared));
        Assert.Empty(reappeared.MissingObservations);
        Assert.True(MissingSubmissionEvaluator.Contains(queued, reference));
        Assert.False(MissingSubmissionEvaluator.Contains(queued, " " + reference));
        Assert.False(MissingSubmissionEvaluator.Contains(queued, nzb.Hash));
        Assert.False(MissingSubmissionEvaluator.Contains(queued, "42"));

        nzb.RdStatus = TorrentStatus.Queued;
        Assert.False(MissingSubmissionEvaluator.IsCandidate(nzb));
    }
}
