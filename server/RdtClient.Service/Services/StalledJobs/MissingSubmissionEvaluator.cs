using System.Text.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Service.Services.DebridClients;

namespace RdtClient.Service.Services.StalledJobs;

/// <summary>
///     Separate from processing-stall detection: absence has no trustworthy provider timestamp.
///     Only our own continuous, complete active + queued observations may start its clock.
/// </summary>
public static class MissingSubmissionEvaluator
{
    public static readonly TimeSpan MinimumThreshold = TimeSpan.FromHours(6);

    public static Boolean IsCandidate(Torrent torrent)
    {
        return torrent.Type == DownloadType.Nzb
               && torrent.ClientKind is null or Provider.TorBox
               && !String.IsNullOrWhiteSpace(torrent.RdId)
               // Queue IDs cannot be correlated with active IDs. Absence detection remains
               // legacy-hash-only until the provider exposes a stable queue-to-active identity.
               && !TorBoxUsenetIdentity.IsReference(torrent.RdId)
               && torrent.RdStatus is TorrentStatus.Processing or TorrentStatus.Downloading
               && torrent.Completed == null
               && torrent.Error == null
               && torrent.Retry == null
               && torrent.Downloads.Count == 0
               && torrent.FilesSelected == null
               && torrent.RdEnded == null
               && torrent.RdSpeed is null or <= 0
               // TorBoxDebridClient.UpdateData serializes an empty provider file collection as exactly [].
               // Do not parse/coerce other nonblank payloads into evidence of inactivity.
               && (String.IsNullOrWhiteSpace(torrent.RdFiles) || torrent.RdFiles == "[]");
    }

    public static String Fingerprint(Torrent torrent)
    {
        // Include local provider identity/status/activity, not Added age. Any change restarts observation.
        return JsonSerializer.Serialize(new
        {
            torrent.RdId, torrent.ClientKind, torrent.RdStatus, torrent.RdStatusRaw,
            torrent.RdAdded, torrent.RdEnded, torrent.RdProgress, torrent.RdSpeed,
            torrent.RdSize, torrent.RdName, torrent.RdHost, torrent.RdSplit, torrent.RdSeeders,
            torrent.RdFiles, torrent.FilesSelected, torrent.RetryCount
        });
    }

    public static Boolean IsComplete(IReadOnlyList<ProviderUsenetJob?>? snapshot)
    {
        return snapshot is ProviderUsenetSnapshot { IsComplete: true };
    }

    public static Boolean Contains(IReadOnlyList<ProviderUsenetJob?> snapshot, String rdId)
    {
        // Literal reference/hash comparison: no trim, numeric id fallback, or local NZB Hash fallback.
        return snapshot.Any(j => String.Equals(j?.Hash, rdId, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<StallDecision> Evaluate(DateTimeOffset now,
                                                       TimeSpan threshold,
                                                       IEnumerable<Torrent> torrents,
                                                       IReadOnlyList<ProviderUsenetJob?>? active,
                                                       IReadOnlyList<ProviderUsenetJob?>? queued,
                                                       StalledJobState previous,
                                                       StalledJobState next)
    {
        next.MissingProviderContext = previous.MissingProviderContext;
        next.MissingObservations.Clear();
        var decisions = new List<StallDecision>();
        if (!IsComplete(active) || !IsComplete(queued))
        {
            return decisions;
        }

        threshold = threshold < MinimumThreshold ? MinimumThreshold : threshold;
        foreach (var torrent in torrents.Where(IsCandidate))
        {
            var rdId = torrent.RdId!;
            if (Contains(active!, rdId) || Contains(queued!, rdId))
            {
                continue;
            }

            var key = torrent.TorrentId.ToString();
            var fingerprint = Fingerprint(torrent);
            var observation = new StalledJobObservation
            {
                RdId = rdId,
                Fingerprint = fingerprint,
                FirstObservedAt = now,
                LastObservedAt = now,
                ObservationCount = 1
            };
            if (previous.MissingObservations.TryGetValue(key, out var prior)
                && prior.RdId == rdId && prior.Fingerprint == fingerprint
                && prior.ObservationCount > 0
                && prior.FirstObservedAt <= prior.LastObservedAt
                && prior.LastObservedAt <= now
                && now - prior.LastObservedAt <= StalledJobEvaluator.MaxContinuityGap)
            {
                observation.FirstObservedAt = prior.FirstObservedAt;
                observation.ObservationCount = prior.ObservationCount + 1;
            }

            next.MissingObservations[key] = observation;
            if (observation.ObservationCount >= 2 && now - observation.FirstObservedAt >= threshold)
            {
                var reason = $"Stalled at TorBox: submitted NZB hash absent from complete uncached active and queued Usenet listings "
                             + $"across {observation.ObservationCount} checks since {observation.FirstObservedAt:u}. "
                             + "Marked failed by stall watchdog. Provider job and files were not deleted by the watchdog.";
                decisions.Add(new(torrent.TorrentId, rdId, reason, observation, true));
            }
        }

        return decisions;
    }
}
