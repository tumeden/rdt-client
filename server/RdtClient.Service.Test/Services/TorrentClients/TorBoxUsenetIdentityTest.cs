using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;
using RdtClient.Service.Services.StalledJobs;
using RdtClient.Service.Services.TorBoxCleanup;
using TorBoxNET;

namespace RdtClient.Service.Test.Services.TorrentClients;

public class TorBoxUsenetIdentityTest
{
    private sealed class Handler : HttpMessageHandler
    {
        public String Json { get; set; } = """{"success":true,"data":[]}""";
        public List<(String Url, String Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath.Contains("getqueued") ? """{"success":true,"data":[]}""" : Json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Client(Handler handler, TestSettings settings) : TorBoxDebridClient(
        NullLogger<TorBoxDebridClient>.Instance, Factory(handler),
        Mock.Of<IDownloadableFileFilter>(f => f.IsDownloadable(It.IsAny<Torrent>(), It.IsAny<String>(), It.IsAny<Int64>()) == true),
        new RateLimitCoordinator(), settings)
    {
        public List<UsenetInfoResult> Active { get; set; } = [];
        public List<UsenetInfoResult> Queued { get; set; } = [];
        protected override Task<IEnumerable<TorrentInfoResult>?> GetCurrentTorrents() => Task.FromResult<IEnumerable<TorrentInfoResult>?>([
            new() { Id = 42, Hash = "torrent-hash", CreatedAt = DateTime.UtcNow }]);
        protected override Task<IEnumerable<TorrentInfoResult>?> GetQueuedTorrents() => Task.FromResult<IEnumerable<TorrentInfoResult>?>([]);
        protected override Task<IEnumerable<UsenetInfoResult>?> GetCurrentUsenet() => Task.FromResult<IEnumerable<UsenetInfoResult>?>(Active);
        protected override Task<IEnumerable<UsenetInfoResult>?> GetQueuedUsenet() => Task.FromResult<IEnumerable<UsenetInfoResult>?>(Queued);
    }

    private static IHttpClientFactory Factory(Handler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<String>())).Returns(new HttpClient(handler));
        return factory.Object;
    }

    private static TestSettings Settings()
    {
        var settings = new TestSettings();
        settings.Current.Provider.ApiKey = "synthetic-api-key";
        settings.Current.Provider.PreferZippedDownloads = false;
        return settings;
    }

    private static UsenetInfoResult Job(Int64 id, String hash = "cached-hash") => new()
    {
        Id = id, Hash = hash, Name = "same-name", DownloadState = "downloading", Progress = 0.25,
        CreatedAt = DateTimeOffset.UtcNow, Files = []
    };

    [Theory]
    [InlineData(true, 42, "torbox:usenet:42")]
    [InlineData(false, 42, "torbox:usenet:42")]
    [InlineData(true, null, "provider-hash")]
    [InlineData(false, 0, "provider-hash")]
    [InlineData(true, -1, "provider-hash")]
    public async Task Add_NumericAndLegacyResponses_PreserveSubmissionIdentity(Boolean file, Int32? id, String expected)
    {
        var handler = new Handler { Json = JsonConvert.SerializeObject(new { success = true, data = new { usenetdownload_id = id, hash = "provider-hash" } }) };
        var client = new Client(handler, Settings());
        var result = file ? await client.AddNzbFile(Encoding.UTF8.GetBytes("unchanged-nzb-content"), "release.nzb") : await client.AddNzbLink("https://example.invalid/release.nzb");
        Assert.Equal(expected, result);
        if (file)
        {
            Assert.Contains("unchanged-nzb-content", Assert.Single(handler.Requests).Body);
        }
    }

    [Fact]
    public async Task Add_NumericIdWithoutHash_TracksJobAndMissingIdentityFails()
    {
        var handler = new Handler { Json = """{"success":true,"data":{"usenetdownload_id":42}}""" };
        var client = new Client(handler, Settings());
        Assert.Equal("torbox:usenet:42", await client.AddNzbLink("https://example.invalid/release.nzb"));
        handler.Json = """{"success":true,"data":{}}""";
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.AddNzbLink("https://example.invalid/release.nzb"));
    }

    [Fact]
    public async Task FindTrackedJob_HashPresentInActiveAndQueue_RefusesDeletion()
    {
        var handler = new Handler { Json = """{"success":true}""" };
        var mock = new Mock<TorBoxDebridClient>(NullLogger<TorBoxDebridClient>.Instance, Factory(handler), Mock.Of<IDownloadableFileFilter>(), new RateLimitCoordinator(), Settings()) { CallBase = true };
        mock.Setup(c => c.GetUsenetMyListJson()).ReturnsAsync("""{"success":true,"data":[{"id":42,"hash":"shared"}]}""");
        mock.Setup(c => c.GetQueuedListJson(DownloadType.Nzb)).ReturnsAsync("""{"success":true,"data":[{"id":43,"hash":"shared"}]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => mock.Object.Delete(new() { Type = DownloadType.Nzb, RdId = "shared" }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetDownloads_SameHashAndOverlappingTorrentId_KeepDistinctJobIdsAndHashes()
    {
        var client = new Client(new Handler(), Settings()) { Active = [Job(42), Job(43)], Queued = [Job(42, "queued-hash")] };
        var jobs = await client.GetDownloads();
        Assert.Equal(4, jobs.Select(j => j.Id).Distinct().Count());
        Assert.Equal("cached-hash", Assert.Single(jobs, j => j.Id == "torbox:usenet:42").Hash);
        Assert.Equal("cached-hash", Assert.Single(jobs, j => j.Id == "torbox:usenet:43").Hash);
        Assert.Contains(jobs, j => j.Id == "torbox:usenet:queued:queued-hash");
        var torrent = new Torrent { Type = DownloadType.Nzb, RdId = "torbox:usenet:43", Hash = "public-local-hash" };
        await client.UpdateData(torrent, null);
        Assert.Equal(25, torrent.RdProgress);
        Assert.Equal("public-local-hash", torrent.Hash);
        Assert.Equal("torbox:usenet:43", torrent.RdId);
    }

    [Theory]
    [InlineData("torbox:usenet:42", false)]
    [InlineData("legacy-hash", false)]
    [InlineData("torbox:usenet:queued:legacy-hash", true)]
    public async Task Delete_ActiveAndQueuedReferences_UseCorrectNumericEndpoint(String reference, Boolean queued)
    {
        var handler = new Handler();
        var client = new Client(handler, Settings());
        if (reference != "torbox:usenet:42")
        {
            handler.Json = queued ? """{"success":true,"data":[]}""" : """{"success":true,"data":[{"id":42,"hash":"legacy-hash"}]}""";
            // Queue resolution uses explicit active and queued snapshots below.
        }
        if (queued)
        {
            var mock = new Mock<TorBoxDebridClient>(NullLogger<TorBoxDebridClient>.Instance, Factory(handler), Mock.Of<IDownloadableFileFilter>(), new RateLimitCoordinator(), Settings()) { CallBase = true };
            mock.Setup(c => c.GetUsenetMyListJson()).ReturnsAsync("""{"success":true,"data":[]}""");
            mock.Setup(c => c.GetQueuedListJson(DownloadType.Nzb)).ReturnsAsync("""{"success":true,"data":[{"id":42,"hash":"legacy-hash"}]}""");
            handler.Json = """{"success":true}""";
            await mock.Object.Delete(new() { Type = DownloadType.Nzb, RdId = reference });
        }
        else
        {
            await client.Delete(new() { Type = DownloadType.Nzb, RdId = reference });
        }
        var request = handler.Requests.Last();
        Assert.Contains(queued ? "queued/controlqueued" : "usenet/controlusenetdownload", request.Url);
        Assert.Contains(queued ? "\"queued_id\":42" : "\"usenet_id\":42", request.Body);
        Assert.DoesNotContain("\"hash\"", request.Body);
    }

    [Fact]
    public async Task FindTrackedJob_NumericIdOverlapsQueueId_DoesNotMatchQueue()
    {
        var handler = new Handler { Json = """{"success":true,"data":[]}""" };
        var mock = new Mock<TorBoxDebridClient>(NullLogger<TorBoxDebridClient>.Instance, Factory(handler), Mock.Of<IDownloadableFileFilter>(), new RateLimitCoordinator(), Settings()) { CallBase = true };
        mock.Setup(c => c.GetQueuedListJson(DownloadType.Nzb)).ReturnsAsync("""{"success":true,"data":[{"id":42,"hash":"someone-else"}]}""");
        Assert.Null(await mock.Object.FindTrackedJob(new() { Type = DownloadType.Nzb, RdId = "torbox:usenet:42", Hash = "someone-else" }));
    }

    [Fact]
    public async Task GetDownloadInfos_LegacyHashWithMultipleJobs_DoesNotGuess()
    {
        var handler = new Handler { Json = """{"success":true,"data":[{"id":42,"hash":"shared"},{"id":43,"hash":"shared"}]}""" };
        var client = new Client(handler, Settings());
        Assert.Null(await client.GetDownloadInfos(new() { Type = DownloadType.Nzb, RdId = "shared" }));
    }

    [Fact]
    public async Task UpdateData_QueuedReferencePromotedToActive_ResolvesOnlyByProviderHash()
    {
        var handler = new Handler { Json = """{"success":true,"data":[{"id":99,"hash":"queued-hash"}]}""" };
        var client = new Client(handler, Settings()) { Queued = [Job(42, "queued-hash")] };
        var torrent = new Torrent { Type = DownloadType.Nzb, RdId = "torbox:usenet:queued:queued-hash", Hash = "local-public-hash" };
        client.Queued[0].DownloadState = "queued";
        await client.UpdateData(torrent, null);
        Assert.Equal(TorrentStatus.Processing, torrent.RdStatus);
        client.Queued.Clear();
        client.Active.Add(Job(99, "queued-hash"));
        await client.UpdateData(torrent, null);
        Assert.Equal(TorrentStatus.Downloading, torrent.RdStatus);
        Assert.Equal("torbox:usenet:queued:queued-hash", torrent.RdId);
        Assert.Equal("local-public-hash", torrent.Hash);
        torrent.RdFiles = JsonConvert.SerializeObject(new[] { new DebridClientFile { Id = 7, Path = "release.mkv", Bytes = 100 } });
        Assert.Equal("https://torbox.app/fakedl/99/7", Assert.Single((await client.GetDownloadInfos(torrent))!).RestrictedLink);
    }

    [Fact]
    public async Task GetDownloadInfos_NumericReference_DoesNotResolveByCachedHash()
    {
        var handler = new Handler();
        var client = new Client(handler, Settings()) { Active = [Job(42), Job(43)] };
        var torrent = new Torrent { Type = DownloadType.Nzb, RdId = "torbox:usenet:43", RdFiles = JsonConvert.SerializeObject(new[] { new DebridClientFile { Id = 7, Path = "release.mkv", Bytes = 100 } }) };
        var links = await client.GetDownloadInfos(torrent);
        Assert.Equal("https://torbox.app/fakedl/43/7", Assert.Single(links!).RestrictedLink);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task FindTrackedJob_DuplicateHash_UsesNumericIdButRejectsLegacyAmbiguity()
    {
        var handler = new Handler { Json = """{"success":true,"data":[{"id":42,"hash":"shared"},{"id":43,"hash":"shared"}]}""" };
        var client = new Client(handler, Settings());
        var job = await client.FindTrackedJob(new() { Type = DownloadType.Nzb, RdId = "torbox:usenet:43" });
        Assert.Equal(43, job!.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.FindTrackedJob(new() { Type = DownloadType.Nzb, RdId = "shared" }));
    }

    [Fact]
    public void WatchdogsAndCleanup_NumericIdentity_DoNotConfuseCachedHashesOrTypes()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new Torrent { TorrentId = Guid.NewGuid(), Type = DownloadType.Nzb, ClientKind = Provider.TorBox, RdId = "torbox:usenet:43", Hash = "public-local-hash", RdAdded = now.AddDays(-2), RdStatus = TorrentStatus.Processing };
        var snapshot = TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[{"id":42,"hash":"shared","download_state":"downloading"},{"id":43,"hash":"shared","download_state":"processing","progress":1,"active":false,"download_present":false,"download_finished":true}]}""")!;
        var result = StalledJobEvaluator.Evaluate(now, TimeSpan.FromHours(6), [torrent], snapshot, new());
        Assert.Single(result.State.Observations);
        Assert.False(MissingSubmissionEvaluator.IsCandidate(torrent));
        var known = TorBoxOrphanEvaluator.KnownIds([torrent]);
        Assert.True(TorBoxOrphanEvaluator.IsKnown(new() { Type = DownloadType.Nzb, Id = 43, Hash = "shared" }, known));
        Assert.False(TorBoxOrphanEvaluator.IsKnown(new() { Type = DownloadType.Torrent, Id = 43, Hash = "other" }, known));
    }
}
