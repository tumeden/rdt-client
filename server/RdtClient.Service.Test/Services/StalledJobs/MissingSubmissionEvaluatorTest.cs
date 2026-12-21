using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services.StalledJobs;
using static RdtClient.Service.Test.Services.StalledJobs.Fixtures;

namespace RdtClient.Service.Test.Services.StalledJobs;

// Synthetic inputs only; no provider access.
public class MissingSubmissionEvaluatorTest
{
    private static readonly IReadOnlyList<ProviderUsenetJob?> Empty = TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[]}""")!;

    private static (StalledJobState state, IReadOnlyList<StallDecision> decisions) Observe(Torrent torrent, DateTimeOffset now,
        StalledJobState? previous = null, IReadOnlyList<ProviderUsenetJob?>? active = null, IReadOnlyList<ProviderUsenetJob?>? queued = null,
        Int32 hours = 3)
    {
        var next = new StalledJobState();
        var decisions = MissingSubmissionEvaluator.Evaluate(now, TimeSpan.FromHours(hours), [torrent], active ?? Empty, queued ?? Empty, previous ?? new(), next);
        return (next, decisions);
    }

    [Theory]
    [InlineData(false, 3, 6)]
    [InlineData(true, 6, 6)]
    [InlineData(true, 12, 12)]
    public void MissingSubmission_RequiresOwnObservedTimeout_NotAddedAge(Boolean rdAddedNull, Int32 configuredHours, Int32 requiredHours)
    {
        var job = SubmittedNzb("missing");
        job.RdAdded = rdAddedNull ? null : T0.AddYears(-1);
        job.RdStatus = TorrentStatus.Processing;
        var state = new StalledJobState();
        for (var hour = 0; hour <= requiredHours; hour++)
        {
            var result = Observe(job, T0.AddHours(hour), state, hours: configuredHours);
            state = result.state;
            if (hour < requiredHours)
            {
                Assert.Empty(result.decisions);
            }
            else
            {
                Assert.True(Assert.Single(result.decisions).IsMissing);
            }
        }
    }

    public static TheoryData<Action<Torrent>> Exclusions => new()
    {
        t => t.RdId = null,
        t => t.RdId = " ",
        t => t.RdStatus = TorrentStatus.Queued,
        t => t.RdStatus = TorrentStatus.Finished,
        t => t.RdStatus = null,
        t => t.Type = DownloadType.Torrent,
        t => t.ClientKind = Provider.RealDebrid,
        t => t.Completed = T0,
        t => t.Error = "failed",
        t => t.Retry = T0,
        t => t.RdSpeed = 1,
        t => t.RdEnded = T0,
        t => t.FilesSelected = T0,
        t => t.RdFiles = "[{}]",
        t => t.Downloads.Add(new() { DownloadId = Guid.NewGuid() })
    };

    [Theory]
    [MemberData(nameof(Exclusions))]
    public void Candidate_RejectsUnsubmittedTerminalOtherProviderAndLocalActivity(Action<Torrent> change)
    {
        var torrent = SubmittedNzb("missing");
        torrent.RdAdded = null;
        change(torrent);
        Assert.False(MissingSubmissionEvaluator.IsCandidate(torrent));
        Assert.Empty(Observe(torrent, T0).state.MissingObservations);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("[]", true)]
    [InlineData("[ ]", false)]
    [InlineData("[{}]", false)]
    [InlineData("[null]", false)]
    [InlineData("null", false)]
    [InlineData("{}", false)]
    [InlineData("malformed", false)]
    public void Candidate_OnlyCanonicalEmptyFileListOrBlankMeansNoFiles(String? files, Boolean candidate)
    {
        var job = SubmittedNzb("missing");
        job.RdFiles = files;
        Assert.Equal(candidate, MissingSubmissionEvaluator.IsCandidate(job));
        var state = new StalledJobState();
        IReadOnlyList<StallDecision> decisions = [];
        for (var hour = 0; hour <= 6; hour++)
        {
            (state, decisions) = Observe(job, T0.AddHours(hour), state);
        }
        Assert.Equal(candidate ? 1 : 0, decisions.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReappearanceInEitherList_ResetsHistory_UsesLiteralCaseInsensitiveHash(Boolean queued)
    {
        var job = SubmittedNzb("Missing");
        var previous = Observe(job, T0).state;
        var present = TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[{"hash":"mISSING","id":123}]}""")!;
        var reset = queued ? Observe(job, T0.AddHours(1), previous, queued: present) : Observe(job, T0.AddHours(1), previous, active: present);
        Assert.Empty(reset.state.MissingObservations);
        var restarted = Observe(job, T0.AddHours(2), reset.state);
        Assert.Equal(T0.AddHours(2), Assert.Single(restarted.state.MissingObservations).Value.FirstObservedAt);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(3.01)]
    public void ClockRollbackOrLongGap_RestartsObservation(Double gapHours)
    {
        var job = SubmittedNzb("missing");
        var previous = Observe(job, T0).state;
        var now = T0.AddHours(gapHours);
        var result = Observe(job, now, previous);
        Assert.Empty(result.decisions);
        Assert.Equal(now, Assert.Single(result.state.MissingObservations).Value.FirstObservedAt);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("progress")]
    [InlineData("added")]
    [InlineData("provider")]
    [InlineData("id")]
    public void LocalProviderFieldChange_RestartsObservation(String field)
    {
        var job = SubmittedNzb("missing");
        var previous = Observe(job, T0).state;
        switch (field)
        {
            case "status": job.RdStatus = TorrentStatus.Processing; break;
            case "progress": job.RdProgress = 99; break;
            case "added": job.RdAdded = null; break;
            case "provider": job.ClientKind = null; break;
            case "id": job.RdId = "replacement"; break;
        }
        var result = Observe(job, T0.AddHours(1), previous);
        Assert.Equal(T0.AddHours(1), Assert.Single(result.state.MissingObservations).Value.FirstObservedAt);
    }

    [Theory]
    [InlineData("{\"success\":false,\"data\":[]}")]
    [InlineData("{\"success\":true,\"error\":\"partial\",\"data\":[]}")]
    [InlineData("{\"success\":true,\"data\":null}")]
    [InlineData("{\"success\":true,\"data\":[null]}")]
    [InlineData("{\"success\":true,\"data\":[{}]}")]
    [InlineData("{\"success\":true,\"data\":[{\"hash\":123}]}")]
    [InlineData("{\"success\":true,\"data\":[{\"hash\":\" x \"}]}")]
    [InlineData("{\"success\":true,\"data\":[{\"hash\":\"x\"},{\"hash\":\"X\"}]}")]
    [InlineData("{\"success\":true,\"data\":[{\"hash\":\"x\",\"hash\":\"y\"}]}")]
    [InlineData("{\"success\":true,\"data\":[],\"has_more\":true}")]
    [InlineData("{\"success\":true,\"data\":[],\"total\":1001}")]
    [InlineData("{\"success\":true,\"data\":[{\"hash\":\"x\",\"progress\":\"bad\"}]}")]
    [InlineData("{\"success\":true,\"data\":[")]
    public void IncompleteListing_IsUnknown_NotAbsence(String json)
    {
        Assert.False(MissingSubmissionEvaluator.IsComplete(TorBoxUsenetSnapshotSource.Parse(json)));
        var job = SubmittedNzb("missing");
        var previous = Observe(job, T0).state;
        var incomplete = TorBoxUsenetSnapshotSource.Parse(json) ?? new ProviderUsenetSnapshot([], false);
        Assert.Empty(Observe(job, T0.AddHours(1), previous, active: incomplete).state.MissingObservations);
        Assert.Empty(Observe(job, T0.AddHours(1), previous, queued: incomplete).state.MissingObservations);
    }

    private const String FullStalled = """
        {"hash":"h1","download_state":"processing","progress":1,"active":false,"download_present":false,
         "download_finished":true,"size":123,"created_at":"2026-11-17T10:00:00Z","updated_at":"2026-11-17T11:00:00Z"}
        """;

    public static TheoryData<String> UnsupportedDetails => new()
    {
        """{"truncated":true}""",
        """{"has_more":true}""",
        """{"total":1001}""",
        "[]",
        "true",
        "false",
        "123"
    };

    public static IEnumerable<Object[]> UnsupportedDetailsByEndpoint =>
        UnsupportedDetails.Cast<Object[]>().SelectMany(row => new[] { new Object[] { row[0], false }, new Object[] { row[0], true } });

    [Theory]
    [MemberData(nameof(UnsupportedDetails))]
    public void UnsupportedDetail_CannotProveAbsence_ButPreservesProcessingRecord(String detail)
    {
        var json = $$"""{"success":true,"detail":{{detail}},"data":[{{FullStalled}}]}""";
        var snapshot = TorBoxUsenetSnapshotSource.Parse(json);

        Assert.False(MissingSubmissionEvaluator.IsComplete(snapshot));
        Assert.True(StalledJobEvaluator.IsStalledCondition(Assert.Single(snapshot!)!));
        Assert.False(MissingSubmissionEvaluator.IsComplete(TorBoxUsenetSnapshotSource.Parse(
            $$"""{"success":true,"detail":{{detail}},"data":[]}""")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"detail\":null,")]
    [InlineData("\"detail\":\"Successfully retrieved usenet downloads.\",")]
    public void SupportedDetail_RemainsComplete(String detailProperty)
    {
        Assert.True(MissingSubmissionEvaluator.IsComplete(TorBoxUsenetSnapshotSource.Parse(
            $$"""{"success":true,{{detailProperty}}"data":[]}""")));
        var snapshot = TorBoxUsenetSnapshotSource.Parse(
            $$"""{"success":true,{{detailProperty}}"data":[{{FullStalled}}]}""");
        Assert.True(MissingSubmissionEvaluator.IsComplete(snapshot));
        Assert.True(StalledJobEvaluator.IsStalledCondition(Assert.Single(snapshot!)!));
    }

    [Theory]
    [MemberData(nameof(UnsupportedDetailsByEndpoint))]
    public void UnsupportedDetail_NeverAccumulatesAbsence_AndClearsPriorHistory(String detail, Boolean queued)
    {
        var job = SubmittedNzb("missing");
        var state = Observe(job, T0.AddHours(-1)).state;
        Assert.Single(state.MissingObservations);
        var snapshot = TorBoxUsenetSnapshotSource.Parse($$"""{"success":true,"detail":{{detail}},"data":[]}""")!;
        for (var hour = 0; hour <= 6; hour++)
        {
            var result = queued
                ? Observe(job, T0.AddHours(hour), state, queued: snapshot)
                : Observe(job, T0.AddHours(hour), state, active: snapshot);
            Assert.Empty(result.decisions);
            Assert.Empty(result.state.MissingObservations);
            state = result.state;
        }
    }

    [Fact]
    public void CapReachingListing_AndUnprovenPlainList_CannotProveAbsence()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { success = true, data = Enumerable.Range(0, 1000).Select(i => new { hash = $"synthetic-{i}" }) });
        Assert.False(MissingSubmissionEvaluator.IsComplete(TorBoxUsenetSnapshotSource.Parse(json)));
        Assert.False(MissingSubmissionEvaluator.IsComplete(Array.Empty<ProviderUsenetJob?>()));
    }

    [Fact]
    public void HashMatching_DoesNotUseNumericIdOrTrimReferences()
    {
        var listing = TorBoxUsenetSnapshotSource.Parse("""{"success":true,"data":[{"hash":"other","id":123}]}""")!;
        Assert.False(MissingSubmissionEvaluator.Contains(listing, "123"));
        Assert.False(MissingSubmissionEvaluator.Contains(listing, " other "));
        Assert.True(MissingSubmissionEvaluator.Contains(listing, "OTHER"));
    }
}
