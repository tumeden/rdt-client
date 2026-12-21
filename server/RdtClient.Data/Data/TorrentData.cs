using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;

namespace RdtClient.Data.Data;

public class TorrentData(DataContext dataContext, ILogger<TorrentData>? logger = null) : ITorrentData
{
    public async Task<IList<Torrent>> Get()
    {
        var torrents = await BuildTorrentQuery(false)
                             .OrderBy(m => m.Priority ?? 9999)
                             .ToListAsync();

        return torrents.OrderBy(m => m.Priority ?? 9999)
                       .ThenBy(m => m.Added)
                       .ToList();
    }

    public async Task<Torrent?> GetById(Guid torrentId)
    {
        var dbTorrent = await BuildTorrentQuery(true)
            .FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return null;
        }

        foreach (var file in dbTorrent.Downloads)
        {
            file.Torrent = null;
        }

        return dbTorrent;
    }

    public async Task<Torrent?> GetByHash(String hash)
    {
        hash = hash.ToLower();

        var dbTorrent = await BuildTorrentQuery(false)
            .FirstOrDefaultAsync(m => m.Hash == hash);

        if (dbTorrent == null)
        {
            return null;
        }

        foreach (var file in dbTorrent.Downloads)
        {
            file.Torrent = null;
        }

        return dbTorrent;
    }

    public async Task<String?> GetPayloadContent(Guid torrentId)
    {
        return await dataContext.TorrentPayloads
                                .AsNoTracking()
                                .Where(m => m.TorrentId == torrentId)
                                .Select(m => m.Content)
                                .FirstOrDefaultAsync();
    }

    public async Task<Torrent> Add(String? rdId,
                                   String hash,
                                   String? fileOrMagnetContents,
                                   Boolean isFile,
                                   DownloadType downloadType,
                                   DownloadClient downloadClient,
                                   Torrent torrent)
    {
        var newTorrent = new Torrent
        {
            TorrentId = Guid.NewGuid(),
            Added = DateTimeOffset.UtcNow,
            RdId = rdId,
            Hash = hash.ToLower(),
            Category = torrent.Category,
            HostDownloadAction = torrent.HostDownloadAction,
            FinishedActionDelay = torrent.FinishedActionDelay,
            DownloadAction = torrent.DownloadAction,
            FinishedAction = torrent.FinishedAction,
            DownloadMinSize = torrent.DownloadMinSize,
            IncludeRegex = torrent.IncludeRegex,
            ExcludeRegex = torrent.ExcludeRegex,
            DownloadManualFiles = torrent.DownloadManualFiles,
            DownloadClient = downloadClient,
            LocalPathOptions = torrent.LocalPathOptions,
            Type = downloadType,
            IsFile = isFile,
            Priority = torrent.Priority,
            TorrentRetryAttempts = torrent.TorrentRetryAttempts,
            DownloadRetryAttempts = torrent.DownloadRetryAttempts,
            DeleteOnError = torrent.DeleteOnError,
            Lifetime = torrent.Lifetime,
            RdStatus = torrent.RdStatus,
            RdName = torrent.RdName,
            Payload = String.IsNullOrWhiteSpace(fileOrMagnetContents)
                ? null
                : new()
                {
                    Content = fileOrMagnetContents
                }
        };

        await dataContext.Torrents.AddAsync(newTorrent);

        await dataContext.SaveChangesAsync();

        return newTorrent;
    }

    public async Task UpdateLocalPathPlan(Guid torrentId, String plan)
    {
        var torrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId)
                      ?? throw new InvalidOperationException("Cannot assign a local path to a deleted torrent.");

        torrent.LocalPathPlan = plan;
        await dataContext.SaveChangesAsync();
    }

    public async Task UseLegacyLocalPaths(Guid torrentId)
    {
        var torrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId)
                      ?? throw new InvalidOperationException("Cannot update a deleted torrent.");

        if (torrent.LocalPathPlan != null)
        {
            throw new InvalidOperationException("An assigned local path cannot be discarded.");
        }

        torrent.LocalPathOptions = 0;
        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRdData(Torrent torrent)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.ClientKind = torrent.ClientKind;
        dbTorrent.RdName = torrent.RdName;
        dbTorrent.RdSize = torrent.RdSize;
        dbTorrent.RdHost = torrent.RdHost;
        dbTorrent.RdSplit = torrent.RdSplit;
        dbTorrent.RdProgress = torrent.RdProgress;
        dbTorrent.RdStatus = torrent.RdStatus;
        dbTorrent.RdStatusRaw = torrent.RdStatusRaw;
        dbTorrent.RdAdded = torrent.RdAdded;
        dbTorrent.RdEnded = torrent.RdEnded;
        dbTorrent.RdSpeed = torrent.RdSpeed;
        dbTorrent.RdSeeders = torrent.RdSeeders;
        dbTorrent.RdFiles = torrent.RdFiles;
        dbTorrent.ClientKind = torrent.ClientKind;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRdId(Torrent torrent, String rdId)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.RdId = rdId;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateHash(Torrent torrent, String hash)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Hash = hash.ToLower();

        await dataContext.SaveChangesAsync();
    }

    public async Task Update(Torrent torrent)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrent.TorrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.DownloadClient = torrent.DownloadClient;
        dbTorrent.HostDownloadAction = torrent.HostDownloadAction;
        dbTorrent.Category = torrent.Category;
        dbTorrent.Priority = torrent.Priority;
        dbTorrent.DownloadRetryAttempts = torrent.DownloadRetryAttempts;
        dbTorrent.TorrentRetryAttempts = torrent.TorrentRetryAttempts;
        dbTorrent.DeleteOnError = torrent.DeleteOnError;
        dbTorrent.Lifetime = torrent.Lifetime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateCategory(Guid torrentId, String? category)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Category = category;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateComplete(Guid torrentId, String? error, DateTimeOffset? datetime, Boolean retry)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        if (String.IsNullOrWhiteSpace(error))
        {
            var downloads = await dataContext.Downloads.AsNoTracking().Where(m => m.TorrentId == torrentId).ToListAsync();
            var downloadWithErrors = downloads.Where(m => !String.IsNullOrWhiteSpace(m.Error)).ToList();

            if (downloadWithErrors.Count > 0)
            {
                error = $"{downloadWithErrors.Count}/{downloads.Count} downloads failed with errors";
            }
        }

        // A direct download re-added by a retry waits for links that nothing sends again (the indexer bridge only sends
        // them on grab), and its parts already went through every mirror. Fail it right away so the *arr can move on.
        if (!String.IsNullOrWhiteSpace(error) && retry && dbTorrent.Type != DownloadType.Ddl)
        {
            if (dbTorrent.RetryCount < dbTorrent.TorrentRetryAttempts)
            {
                dbTorrent.RetryCount += 1;
                dbTorrent.Retry = DateTime.UtcNow;
            }
        }

        dbTorrent.Completed = datetime;
        dbTorrent.Error = error;

        await dataContext.SaveChangesAsync();
    }

    public async Task<Boolean> TryMarkStalledFailed(Guid torrentId, String expectedRdId, String error, DateTimeOffset completed)
    {
        // One UPDATE ... WHERE statement: the guards and the write cannot be interleaved by the scheduler,
        // ProviderUpdater, API edits or download creation (SQLite executes a single statement atomically).
        var rows = await dataContext.Torrents
                                    .Where(m => m.TorrentId == torrentId
                                                && m.RdId == expectedRdId
                                                && m.RdAdded != null
                                                && m.Type == DownloadType.Nzb
                                                && m.Completed == null
                                                && m.Error == null
                                                && m.Retry == null
                                                && (m.RdStatus == TorrentStatus.Processing || m.RdStatus == TorrentStatus.Downloading)
                                                && !dataContext.Downloads.Any(d => d.TorrentId == torrentId))
                                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Completed, completed)
                                                              .SetProperty(m => m.Error, error)
                                                              .SetProperty(m => m.RetryCount, m => m.TorrentRetryAttempts));

        return rows == 1;
    }

    public async Task<Boolean> TryMarkMissingSubmissionFailed(Torrent expected, String error, DateTimeOffset completed)
    {
        if (String.IsNullOrWhiteSpace(expected.RdId)
            || expected.RdStatus is not (TorrentStatus.Processing or TorrentStatus.Downloading)
            || expected.ClientKind is not (null or Provider.TorBox))
        {
            return false;
        }

        // The same safe terminal state as processing-stall expiry. Unlike that path, RdAdded may be null.
        // Compare the exact observed local provider fields as well as all terminal/activity guards in ONE UPDATE.
        var rows = await dataContext.Torrents
                                    .Where(m => m.TorrentId == expected.TorrentId
                                                && m.RdId == expected.RdId
                                                && m.ClientKind == expected.ClientKind
                                                && m.RdStatus == expected.RdStatus
                                                && m.RdStatusRaw == expected.RdStatusRaw
                                                && m.RdAdded == expected.RdAdded
                                                && m.RdProgress == expected.RdProgress
                                                && m.RdSize == expected.RdSize
                                                && m.RdName == expected.RdName
                                                && m.RdHost == expected.RdHost
                                                && m.RdSplit == expected.RdSplit
                                                && m.RdSeeders == expected.RdSeeders
                                                && m.RdSpeed == expected.RdSpeed
                                                && (m.RdSpeed == null || m.RdSpeed <= 0)
                                                && m.RdEnded == null
                                                && m.FilesSelected == null
                                                && m.RdFiles == expected.RdFiles
                                                && (m.RdFiles == null || m.RdFiles.Trim() == "" || m.RdFiles == "[]")
                                                && m.RetryCount == expected.RetryCount
                                                && m.Type == DownloadType.Nzb
                                                && m.Completed == null
                                                && m.Error == null
                                                && m.Retry == null
                                                && !dataContext.Downloads.Any(d => d.TorrentId == expected.TorrentId))
                                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Completed, completed)
                                                              .SetProperty(m => m.Error, error)
                                                              .SetProperty(m => m.RetryCount, m => m.TorrentRetryAttempts));
        return rows == 1;
    }

    public async Task UpdateFilesSelected(Guid torrentId, DateTimeOffset datetime)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.FilesSelected = datetime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateDdlFallbackLinks(Guid torrentId, String? links)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.DdlFallbackLinks = links;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdatePriority(Guid torrentId, Int32? priority)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Priority = priority;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateRetry(Guid torrentId, DateTimeOffset? dateTime, Int32 retryCount)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.RetryCount = retryCount;
        dbTorrent.Retry = dateTime;

        await dataContext.SaveChangesAsync();
    }

    public async Task UpdateError(Guid torrentId, String error)
    {
        var dbTorrent = await dataContext.Torrents.FirstOrDefaultAsync(m => m.TorrentId == torrentId);

        if (dbTorrent == null)
        {
            return;
        }

        dbTorrent.Error = error;

        await dataContext.SaveChangesAsync();
    }

    public async Task Delete(Guid torrentId)
    {
        await using var transaction = await dataContext.Database.BeginTransactionAsync();

        await dataContext.Downloads
                         .Where(m => m.TorrentId == torrentId)
                         .ExecuteDeleteAsync();

        await dataContext.TorrentPayloads
                         .Where(m => m.TorrentId == torrentId)
                         .ExecuteDeleteAsync();

        var deletedTorrents = await dataContext.Torrents
                                               .Where(m => m.TorrentId == torrentId)
                                               .ExecuteDeleteAsync();

        await transaction.CommitAsync();

        if (deletedTorrents == 0)
        {
            logger?.LogDebug("Skipped torrent graph deletion because the torrent was not found. TorrentId: {torrentId}", torrentId);
        }
    }

    public async Task<Boolean> TryDeleteFailed(Torrent expected, Func<Boolean> stillWanted)
    {
        var expectedOpen = expected.Downloads.Count(m => m.Completed == null);

        // The transaction takes SQLite's write lock up front, so the check and the deletes below cannot be interleaved.
        await using var transaction = await dataContext.Database.BeginTransactionAsync();

        var unchanged = await dataContext.Torrents
                                         .Where(m => m.TorrentId == expected.TorrentId
                                                     && m.Error != null
                                                     && m.Retry == null
                                                     && m.Completed == expected.Completed
                                                     && m.RdId == expected.RdId
                                                     && m.RdName == expected.RdName
                                                     && m.Category == expected.Category
                                                     && m.DeleteOnError == expected.DeleteOnError
                                                     && dataContext.Downloads.Count(d => d.TorrentId == expected.TorrentId) == expected.Downloads.Count
                                                     && dataContext.Downloads.Count(d => d.TorrentId == expected.TorrentId && d.Completed == null) == expectedOpen)
                                         .ExecuteUpdateAsync(s => s.SetProperty(m => m.RetryCount, m => m.RetryCount));

        if (unchanged != 1)
        {
            return false;
        }

        await dataContext.Downloads.Where(m => m.TorrentId == expected.TorrentId).ExecuteDeleteAsync();
        await dataContext.TorrentPayloads.Where(m => m.TorrentId == expected.TorrentId).ExecuteDeleteAsync();
        await dataContext.Torrents.Where(m => m.TorrentId == expected.TorrentId).ExecuteDeleteAsync();

        // Last look at the settings. Returning without a commit rolls everything above back.
        if (!stillWanted())
        {
            return false;
        }

        await transaction.CommitAsync();

        return true;
    }

    private IQueryable<Torrent> BuildTorrentQuery(Boolean includePayload)
    {
        var query = dataContext.Torrents
                               .AsNoTracking()
                               .AsSplitQuery()
                               .Include(m => m.Downloads)
                               .AsQueryable();

        if (includePayload)
        {
            query = query.Include(m => m.Payload);
        }

        return query;
    }
}
