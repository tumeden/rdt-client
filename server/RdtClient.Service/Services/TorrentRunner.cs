using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Aria2NET;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services.Downloaders;

namespace RdtClient.Service.Services;

public class TorrentRunner(
    ILogger<TorrentRunner> logger,
    Torrents torrents,
    Downloads downloads,
    RemoteService remoteService,
    IHttpClientFactory httpClientFactory,
    IRateLimitCoordinator coordinator,
    ISettings settings,
    ITorrentRunnerState runnerState)
{
    public static readonly ITorrentRunnerState SharedState = new TorrentRunnerState();

    private DateTimeOffset? _lastNextAllowedAt;

    public static ConcurrentDictionary<Guid, DownloadClient> ActiveDownloadClients => SharedState.ActiveDownloadClients;

    public static ConcurrentDictionary<Guid, UnpackClient> ActiveUnpackClients => SharedState.ActiveUnpackClients;

    public static Boolean IsPausedForLowDiskSpace
    {
        get => SharedState.IsPausedForLowDiskSpace;
        set => SharedState.IsPausedForLowDiskSpace = value;
    }

    public static (Int64 Speed, Int64 BytesTotal, Int64 BytesDone) GetStats(Guid downloadId)
    {
        return SharedState.GetStats(downloadId);
    }

    public async Task Initialize()
    {
        Log("Initializing TorrentRunner");

        var settingsCopy = JsonSerializer.Deserialize<DbSettings>(JsonSerializer.Serialize(settings.Current));

        if (settingsCopy != null)
        {
            settingsCopy.Provider.ApiKey = "*****";
            settingsCopy.DownloadClient.Aria2cSecret = "*****";
            settingsCopy.DownloadClient.DownloadStationPassword = "*****";

            Log(JsonSerializer.Serialize(settingsCopy));
        }

        // When starting up reset any pending downloads or unpackings so that they are restarted.
        var allTorrents = await torrents.Get();

        allTorrents = allTorrents.Where(m => m.Completed == null).ToList();

        Log($"Found {allTorrents.Count} not completed torrents");

        foreach (var torrent in allTorrents)
        {
            foreach (var download in torrent.Downloads)
            {
                if (download.DownloadQueued != null && download.DownloadStarted != null && download.DownloadFinished == null && download.Error == null)
                {
                    Log("Resetting download status", download, torrent);

                    await downloads.UpdateDownloadStarted(download.DownloadId, null);
                }

                if (download.UnpackingQueued != null && download.UnpackingStarted != null && download.UnpackingFinished == null && download.Error == null)
                {
                    Log("Resetting unpack status", download, torrent);

                    await downloads.UpdateUnpackingStarted(download.DownloadId, null);
                }
            }
        }

        Log("TorrentRunner Initialized");
    }

    public async Task Tick()
    {
        if (String.IsNullOrWhiteSpace(settings.Current.Provider.ApiKey))
        {
            Log($"No RealDebridApiKey set in settings");

            return;
        }

        var settingDownloadLimit = settings.Current.General.DownloadLimit;

        if (settingDownloadLimit < 1)
        {
            settingDownloadLimit = 1;
        }

        var settingUnpackLimit = settings.Current.General.UnpackLimit;

        if (settingUnpackLimit < 0)
        {
            settingUnpackLimit = 0;
        }

        var settingDownloadPath = settings.Current.DownloadClient.DownloadPath;

        if (String.IsNullOrWhiteSpace(settingDownloadPath))
        {
            logger.LogError("No DownloadPath set in settings");

            return;
        }

        var sw = new Stopwatch();
        sw.Start();

        var currentNextAllowedAt = coordinator.GetMaxNextAllowedAt();

        if (currentNextAllowedAt != _lastNextAllowedAt)
        {
            if (currentNextAllowedAt == null || currentNextAllowedAt <= DateTimeOffset.UtcNow)
            {
                if (_lastNextAllowedAt > DateTimeOffset.UtcNow)
                {
                    Log("Rate-limit cooldown expired, resuming dequeuing");

                    await remoteService.UpdateRateLimitStatus(new()
                    {
                        NextDequeueTime = null,
                        SecondsRemaining = 0
                    });
                }
            }

            _lastNextAllowedAt = currentNextAllowedAt;
        }

        if (!runnerState.ActiveDownloadClients.IsEmpty || !runnerState.ActiveUnpackClients.IsEmpty)
        {
            Log($"TorrentRunner Tick Start, {runnerState.ActiveDownloadClients.Count} active downloads, {runnerState.ActiveUnpackClients.Count} active unpacks");
        }

        if (runnerState.ActiveDownloadClients.Any(m => m.Value.Type == Data.Enums.DownloadClient.Aria2c))
        {
            Log("Updating Aria2 status");

            var httpClient = httpClientFactory.CreateClient();
            httpClient.Timeout = TimeSpan.FromSeconds(10);

            var aria2NetClient = new Aria2NetClient(settings.Current.DownloadClient.Aria2cUrl, settings.Current.DownloadClient.Aria2cSecret, httpClient, 1);

            var allDownloads = await aria2NetClient.TellAllAsync();

            Log($"Found {allDownloads.Count} Aria2 downloads");

            foreach (var activeDownload in runnerState.ActiveDownloadClients)
            {
                if (activeDownload.Value.Downloader is Aria2cDownloader aria2Downloader)
                {
                    await aria2Downloader.Update(allDownloads);
                }
            }

            Log("Finished updating Aria2 status");
        }

        if (runnerState.ActiveDownloadClients.Any(m => m.Value.Type == Data.Enums.DownloadClient.DownloadStation))
        {
            Log("Updating DownloadStation status");

            foreach (var activeDownload in runnerState.ActiveDownloadClients)
            {
                if (activeDownload.Value.Downloader is DownloadStationDownloader downloadStationDownloader)
                {
                    await downloadStationDownloader.Update();
                }
            }
        }

        // Check if any torrents are finished downloading to the host, remove them from the active download list.
        var completedActiveDownloads = runnerState.ActiveDownloadClients.Where(m => m.Value.Finished).ToList();

        if (completedActiveDownloads.Count > 0)
        {
            Log($"Processing {completedActiveDownloads.Count} completed downloads");

            foreach (var (downloadId, downloadClient) in completedActiveDownloads)
            {
                var download = await downloads.GetById(downloadId);

                if (download == null)
                {
                    runnerState.ActiveDownloadClients.TryRemove(downloadId, out _);

                    Log($"Download with ID {downloadId} not found! Removed from download queue");

                    continue;
                }

                Log("Processing download", download, download.Torrent);

                if (!String.IsNullOrWhiteSpace(downloadClient.Error))
                {
                    // Retry the download if an error is encountered.
                    LogError($"Download reported an error: {downloadClient.Error}", download, download.Torrent);

                    Log($"Download retry count {download.RetryCount}/{download.Torrent!.DownloadRetryAttempts}, torrent retry count {download.Torrent.RetryCount}/{download.Torrent.TorrentRetryAttempts}",
                        download,
                        download.Torrent);

                    if (download.RetryCount < download.Torrent.DownloadRetryAttempts)
                    {
                        Log($"Retrying download", download, download.Torrent);

                        await downloads.Reset(downloadId);
                        await downloads.UpdateRetryCount(downloadId, download.RetryCount + 1);
                    }
                    else
                    {
                        Log($"Not retrying download", download, download.Torrent);

                        await downloads.UpdateError(downloadId, downloadClient.Error);
                        await downloads.UpdateCompleted(downloadId, DateTimeOffset.UtcNow);
                    }
                }
                else
                {
                    Log($"Download finished successfully", download, download.Torrent);

                    await downloads.UpdateDownloadFinished(downloadId, DateTimeOffset.UtcNow);
                    await downloads.UpdateUnpackingQueued(downloadId, DateTimeOffset.UtcNow);
                }

                runnerState.ActiveDownloadClients.TryRemove(downloadId, out _);

                Log($"Removed from ActiveDownloadClients", download, download.Torrent);
            }
        }

        // Check if any torrents are finished unpacking, remove them from the active unpack list.
        var completedUnpacks = runnerState.ActiveUnpackClients.Where(m => m.Value.Finished).ToList();

        if (completedUnpacks.Count > 0)
        {
            Log($"Processing {completedUnpacks.Count} completed unpacks");

            foreach (var (downloadId, unpackClient) in completedUnpacks)
            {
                var download = await downloads.GetById(downloadId);

                if (download == null)
                {
                    runnerState.ActiveUnpackClients.TryRemove(downloadId, out _);

                    Log($"Download with ID {downloadId} not found! Removed from unpack queue");

                    continue;
                }

                if (unpackClient.Error != null)
                {
                    Log($"Unpack reported an error: {unpackClient.Error}", download, download.Torrent);

                    await downloads.UpdateError(downloadId, unpackClient.Error);
                }
                else
                {
                    Log($"Unpack finished successfully", download, download.Torrent);

                    await downloads.UpdateUnpackingFinished(downloadId, DateTimeOffset.UtcNow);
                }

                await downloads.UpdateCompleted(downloadId, DateTimeOffset.UtcNow);

                runnerState.ActiveUnpackClients.TryRemove(downloadId, out _);

                Log($"Removed from ActiveUnpackClients", download, download.Torrent);
            }
        }

        var allTorrents = await torrents.Get();
        var downloadsById = allTorrents.SelectMany(m => m.Downloads).ToDictionary(m => m.DownloadId, m => m);

        // Check for deleted torrents that are stuck in the ActiveDownloads or ActiveUnpacks
        foreach (var activeDownload in runnerState.ActiveDownloadClients)
        {
            if (!downloadsById.ContainsKey(activeDownload.Key))
            {
                await activeDownload.Value.Cancel();
                runnerState.ActiveDownloadClients.TryRemove(activeDownload.Key, out _);

                break;
            }
        }

        foreach (var activeUnpacks in runnerState.ActiveUnpackClients)
        {
            if (!downloadsById.ContainsKey(activeUnpacks.Key))
            {
                activeUnpacks.Value.Cancel();
                runnerState.ActiveUnpackClients.TryRemove(activeUnpacks.Key, out _);

                break;
            }
        }

        // Process torrent retries
        foreach (var torrent in allTorrents.Where(m => m.Retry != null))
        {
            try
            {
                Log($"Retrying torrent {torrent.RetryCount}/{torrent.TorrentRetryAttempts}", torrent);

                if (torrent.RetryCount > torrent.TorrentRetryAttempts)
                {
                    await torrents.UpdateRetry(torrent.TorrentId, null, torrent.RetryCount);
                    Log($"Torrent reach max retry count");

                    continue;
                }

                await torrents.RetryTorrent(torrent.TorrentId, torrent.RetryCount);
            }
            catch (Exception ex)
            {
                await torrents.UpdateRetry(torrent.TorrentId, null, torrent.RetryCount);
                await torrents.UpdateError(torrent.TorrentId, ex.Message);
            }
        }

        // Process torrent errors
        await RemoveFailedTorrents(allTorrents);

        // Process torrent lifetime
        foreach (var torrent in allTorrents.Where(m => m.Downloads.Count == 0 && m.Completed == null && m.Lifetime > 0))
        {
            if (torrent.Added.AddMinutes(torrent.Lifetime) > DateTime.UtcNow)
            {
                continue;
            }

            Log($"Torrent has reached its {torrent.Lifetime} minutes lifetime, marking as error", torrent);

            await torrents.UpdateRetry(torrent.TorrentId, null, torrent.TorrentRetryAttempts);
            await torrents.UpdateComplete(torrent.TorrentId, $"Torrent lifetime of {torrent.Lifetime} minutes reached", DateTimeOffset.UtcNow, false);
        }

        // Process torrents in DebridQueue
        var torrentsToAddToProvider = allTorrents.Where(m => m.Completed == null && m.Error == null && m.RdId == null && m.RdAdded == null && m.RdStatus == TorrentStatus.Queued)
                                                 .ToList();

        if (torrentsToAddToProvider.Count != 0)
        {
            var nextAllowedAt = coordinator.GetMaxNextAllowedAt();

            if (nextAllowedAt > DateTimeOffset.UtcNow)
            {
                logger.LogDebug($"Dequeuing torrents is paused until {nextAllowedAt}, {nextAllowedAt - DateTimeOffset.Now} remaining");
            }
            else
            {
                var downloadingTorrentsCount = allTorrents.Count(OccupiesProviderSlot);

                var maxParallelDownloads = settings.Current.Provider.MaxParallelDownloads;

                logger.LogDebug("Currently downloading {downloadingTorrentCount}/{maxParallelDownloads} torrents, {queuedCount} queued.",
                                downloadingTorrentsCount,
                                maxParallelDownloads,
                                torrentsToAddToProvider.Count);

                var dequeueCount = maxParallelDownloads == 0 ? torrentsToAddToProvider.Count : maxParallelDownloads - downloadingTorrentsCount;

                foreach (var torrent in torrentsToAddToProvider.Take(dequeueCount))
                {
                    try
                    {
                        await torrents.DequeueFromDebridQueue(torrent);
                    }
                    catch (RateLimitException ex)
                    {
                        await SetRateLimit(ex.RetryAfter, ex.Message);

                        break;
                    }
                    catch (Exception ex)
                    {
                        await torrents.UpdateComplete(torrent.TorrentId, $"Could not add to provider: {ex.Message}", DateTimeOffset.Now, true);
                        logger.LogWarning(ex, "Could not dequeue torrent {torrentId}", torrent.TorrentId);
                    }
                }
            }
        }

        allTorrents = await torrents.Get();

        var completeTorrents = allTorrents.Where(m => m.Completed != null);
        var torrentsToDelete = completeTorrents.Where(m => DateTimeOffset.UtcNow >= m.Completed?.AddMinutes(m.FinishedActionDelay) && m.Error == null);

        foreach (var torrent in torrentsToDelete)
        {
            if (torrent.DownloadClient == Data.Enums.DownloadClient.Symlink)
            {
                switch (torrent.FinishedAction)
                {
                    case TorrentFinishedAction.RemoveAllTorrents:
                        Log($"Force setting FinishedAction to RemoveClient as download client is Symlink and FinishedAction is RemoveAllTorrents", torrent);
                        torrent.FinishedAction = TorrentFinishedAction.RemoveClient;

                        break;
                    case TorrentFinishedAction.RemoveRealDebrid:
                        Log($"Force setting FinishedAction to TorrentFinishedAction.None as download client is Symlink and FinishedAction is RemoveRealDebrid", torrent);
                        torrent.FinishedAction = TorrentFinishedAction.None;

                        break;
                }
            }

            switch (torrent.FinishedAction)
            {
                case TorrentFinishedAction.RemoveAllTorrents:
                    Log($"Removing torrents from debrid provider and RDT-Client, no files", torrent);
                    await torrents.Delete(torrent.TorrentId, true, true, false);

                    break;
                case TorrentFinishedAction.RemoveRealDebrid:
                    Log($"Removing torrents from debrid provider, no files", torrent);
                    await torrents.Delete(torrent.TorrentId, false, true, false);

                    break;
                case TorrentFinishedAction.RemoveClient:
                    Log($"Removing torrents from client, no files", torrent);
                    await torrents.Delete(torrent.TorrentId, true, false, false);

                    break;
                case TorrentFinishedAction.None:
                    Log($"Not removing torrents or files", torrent);

                    break;
                default:
                    Log($"Invalid torrent FinishedAction {torrent.FinishedAction}", torrent);

                    break;
            }
        }

        var incompleteTorrents = allTorrents.Where(m => m.Completed == null).ToList();

        if (incompleteTorrents.Count > 0)
        {
            Log($"Processing {allTorrents.Count} torrents");
        }

        foreach (var torrent in incompleteTorrents)
        {
            try
            {
                // Check if there are any downloads that are queued and can be started.
                var queuedDownloads = torrent.Downloads
                                             .Where(m => m.Completed == null
                                                         && m.DownloadQueued != null
                                                         && m.DownloadQueued <= DateTimeOffset.UtcNow
                                                         && m.DownloadStarted == null
                                                         && m.Error == null)
                                             .OrderBy(m => m.DownloadQueued)
                                             .ToList();

                Log($"Currently {queuedDownloads.Count} queued downloads and {runnerState.ActiveDownloadClients.Count} total active downloads", torrent);

                foreach (var download in queuedDownloads)
                {
                    Log($"Processing to download", download, torrent);

                    if (runnerState.ActiveDownloadClients.Count >= settingDownloadLimit && torrent.DownloadClient != Data.Enums.DownloadClient.Symlink)
                    {
                        Log($"Not starting download because there are already the max number of downloads active", download, torrent);

                        return;
                    }

                    if (runnerState.IsPausedForLowDiskSpace && torrent.DownloadClient == Data.Enums.DownloadClient.Bezzad)
                    {
                        logger.LogInformation($"Not starting Bezzad download because of low disk space {download.ToLog()} {torrent.ToLog()}");

                        return;
                    }

                    if (runnerState.ActiveDownloadClients.ContainsKey(download.DownloadId))
                    {
                        Log($"Not starting download because this download is already active", download, torrent);

                        return;
                    }

                    try
                    {
                        if (download.Link == null)
                        {
                            Log($"Unrestricting links", download, torrent);

                            var downloadLink = await torrents.UnrestrictLink(download.DownloadId);
                            download.Link = downloadLink;

                            if (download.FileName == null)
                            {
                                var fileName = await torrents.RetrieveFileName(download.DownloadId);
                                download.FileName = fileName;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Cannot unrestrict link: {ex.Message}", ex.Message);

                        if (download.RetryCount < torrent.DownloadRetryAttempts)
                        {
                            var retryCount = download.RetryCount + 1;
                            var retryDelay = GetDownloadLinkRetryDelay(retryCount);
                            var retryAt = DateTimeOffset.UtcNow.Add(retryDelay);

                            Log($"Retrying download link generation {retryCount}/{torrent.DownloadRetryAttempts} at {retryAt:u}", download, torrent);

                            await downloads.Reset(download.DownloadId, retryAt);
                            await downloads.UpdateRetryCount(download.DownloadId, retryCount);
                        }
                        else
                        {
                            await downloads.UpdateError(download.DownloadId, ex.Message);
                            await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);
                            download.Error = ex.Message;
                            download.Completed = DateTimeOffset.UtcNow;
                        }

                        return;
                    }

                    // Last line of defence: the real file name may only be known now (after unrestricting the link).
                    if (settings.Current.General.BlockExecutableDownloads && ExecutableFileDetector.IsExecutable(download.FileName))
                    {
                        var otherDownloads = torrent.Downloads.Where(m => m.DownloadId != download.DownloadId).Select(m => m.FileName);
                        var skipOnly = settings.Current.General.ExecutableDownloadAction == ExecutableDownloadAction.SkipExecutableFiles
                                       && ExecutableFileDetector.HasOtherContent(otherDownloads);

                        if (skipOnly)
                        {
                            // Skip mode: leave this file out, keep the rest of the release. Completed without error.
                            logger.LogWarning("Skipping executable file {FileName} {Torrent}", download.FileName, torrent.ToLog());
                        }
                        else
                        {
                            var blockedError = ExecutableFileDetector.BuildError([download.FileName!]);
                            logger.LogWarning("Not downloading executable file {FileName} {Torrent}", download.FileName, torrent.ToLog());

                            await downloads.UpdateError(download.DownloadId, blockedError);
                            download.Error = blockedError;
                        }

                        await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);
                        download.Completed = DateTimeOffset.UtcNow;

                        continue;
                    }

                    Log($"Marking download as started", download, torrent);

                    download.DownloadStarted = DateTime.UtcNow;
                    await downloads.UpdateDownloadStarted(download.DownloadId, download.DownloadStarted);

                    var downloadPath = settingDownloadPath;

                    if (!String.IsNullOrWhiteSpace(torrent.Category))
                    {
                        downloadPath = Path.Combine(downloadPath, torrent.Category);
                    }

                    Log($"Setting download path to {downloadPath}", download, torrent);

                    // Start the download process
                    var downloadClient = new DownloadClient(download, torrent, downloadPath, torrent.Category);

                    if (runnerState.ActiveDownloadClients.TryAdd(download.DownloadId, downloadClient))
                    {
                        Log($"Starting download", download, torrent);

                        try
                        {
                            var remoteId = await downloadClient.Start();

                            if (String.IsNullOrWhiteSpace(remoteId))
                            {
                                throw new($"No remote ID received from download client");
                            }

                            Log($"Received ID {remoteId}", download, torrent);

                            if (download.RemoteId != remoteId)
                            {
                                await downloads.UpdateRemoteId(download.DownloadId, remoteId);
                            }

                            if (runnerState.IsPausedForLowDiskSpace && downloadClient.Type == Data.Enums.DownloadClient.Bezzad)
                            {
                                logger.LogInformation($"Pausing new Bezzad download due to low disk space {download.ToLog()} {torrent.ToLog()}");
                                await downloadClient.Pause();
                            }
                        }
                        catch (Exception ex)
                        {
                            LogError($"Unable to start download: {ex.Message}", download, torrent);

                            continue;
                        }

                        Log($"Started download", download, torrent);
                    }
                }

                // Check if there are any unpacks that are queued and can be started.
                var queuedUnpacks = torrent.Downloads
                                           .Where(m => m.Completed == null && m.UnpackingQueued != null && m.UnpackingStarted == null && m.Error == null)
                                           .OrderBy(m => m.DownloadQueued)
                                           .ToList();

                foreach (var download in queuedUnpacks)
                {
                    Log($"Starting unpack", download, torrent);

                    if (download.Link == null)
                    {
                        Log($"No download link found", download, torrent);

                        await downloads.UpdateError(download.DownloadId, "Download Link cannot be null");
                        await downloads.UpdateCompleted(download.DownloadId, DateTimeOffset.UtcNow);

                        continue;
                    }

                    // Check if the unpacking process is even needed
                    var uri = new Uri(download.Link);

                    var extension = Path.GetExtension(download.FileName);

                    if ((extension != ".rar" && extension != ".zip") ||
                        torrent.DownloadClient == Data.Enums.DownloadClient.Symlink ||
                        settingUnpackLimit == 0)
                    {
                        Log($"No need to unpack, setting it as unpacked", download, torrent);

                        download.UnpackingStarted = DateTimeOffset.UtcNow;
                        download.UnpackingFinished = DateTimeOffset.UtcNow;
                        download.Completed = DateTimeOffset.UtcNow;

                        await downloads.UpdateUnpackingStarted(download.DownloadId, download.UnpackingStarted);
                        await downloads.UpdateUnpackingFinished(download.DownloadId, download.UnpackingFinished);
                        await downloads.UpdateCompleted(download.DownloadId, download.Completed);

                        continue;
                    }

                    // Check if we have reached the download limit, if so queue the download, but don't start it.
                    if (runnerState.ActiveUnpackClients.Count >= settingUnpackLimit)
                    {
                        Log($"Not starting unpack because there are already the max number of unpacks active", download, torrent);

                        continue;
                    }

                    if (runnerState.ActiveUnpackClients.ContainsKey(download.DownloadId))
                    {
                        Log($"Not starting unpack because this download is already active", download, torrent);

                        continue;
                    }

                    download.UnpackingStarted = DateTimeOffset.UtcNow;
                    await downloads.UpdateUnpackingStarted(download.DownloadId, download.UnpackingStarted);

                    var downloadPath = settingDownloadPath;

                    if (!String.IsNullOrWhiteSpace(torrent.Category))
                    {
                        downloadPath = Path.Combine(downloadPath, torrent.Category);
                    }

                    Log($"Setting unpack path to {downloadPath}", download, torrent);

                    // Start the unpacking process
                    var unpackClient = new UnpackClient(download, downloadPath);

                    if (runnerState.ActiveUnpackClients.TryAdd(download.DownloadId, unpackClient))
                    {
                        Log($"Starting unpack", download, torrent);

                        unpackClient.Start();
                    }
                }

                Log("Processing", torrent);

                // If torrent is erroring out on the debrid side.
                if (torrent.RdStatus == TorrentStatus.Error)
                {
                    Log($"Torrent reported an error: {torrent.RdStatusRaw}", torrent);
                    Log($"Torrent retry count {torrent.RetryCount}/{torrent.TorrentRetryAttempts}", torrent);

                    Log($"Received provider error: {torrent.RdStatusRaw}, not processing further", torrent);

                    if (settings.Current.Provider.NoRetryIncompleteNzbs && torrent.Type == DownloadType.Nzb && IsIncompleteNzbFailure(torrent.RdStatusRaw))
                    {
                        // Missing articles: resubmitting the same NZB cannot succeed. Fail now, no retry.
                        logger.LogWarning("NZB cannot be completed at provider, failing without retry: {Status} {Torrent}", torrent.RdStatusRaw, torrent.ToLog());

                        await torrents.UpdateRetry(torrent.TorrentId, null, torrent.TorrentRetryAttempts);
                        await torrents.UpdateComplete(torrent.TorrentId, $"Debrid error: {torrent.RdStatusRaw}. Not retried: the NZB cannot be completed.", DateTimeOffset.UtcNow, false);

                        continue;
                    }

                    await torrents.UpdateComplete(torrent.TorrentId, $"Debrid error: {torrent.RdStatusRaw}.", DateTimeOffset.UtcNow, true);

                    continue;
                }

                // Provider-side check: once the provider lists the files, block executable payloads before anything is
                // downloaded to the host (covers magnets, NZB links and obfuscated NZBs the pre-provider check can't see).
                if (settings.Current.General.BlockExecutableDownloads && torrent.Downloads.Count == 0)
                {
                    var executables = ExecutableFileDetector.ExecutablesRequiringFailure(torrent.Files.Select(m => m.Path), settings.Current.General.ExecutableDownloadAction);

                    if (executables.Count > 0)
                    {
                        await torrents.BlockExecutableTorrent(torrent, executables);

                        continue;
                    }
                }

                // Debrid provider is waiting for file selection, select which files to download.
                if ((torrent.RdStatus == TorrentStatus.WaitingForFileSelection || torrent.RdStatus == TorrentStatus.Finished) &&
                    torrent.FilesSelected == null &&
                    torrent.Downloads.Count == 0)
                {
                    Log($"Selecting files", torrent);

                    var filesSelected = await torrents.SelectFiles(torrent.TorrentId);

                    if (filesSelected)
                    {
                        await torrents.UpdateFilesSelected(torrent.TorrentId, DateTime.UtcNow);
                    }
                }

                // Debrid provider finished downloading the torrent, process the file to host.
                if (torrent.RdStatus == TorrentStatus.Finished)
                {
                    // The files are selected but there are no downloads yet, check if debrid provider has generated links yet.
                    if (torrent.Downloads.Count == 0 && torrent.FilesSelected != null)
                    {
                        Log($"Creating downloads", torrent);

                        if (torrent.HostDownloadAction == TorrentHostDownloadAction.DownloadAll)
                        {
                            await torrents.CreateDownloads(torrent.TorrentId);
                        }
                    }
                }

                // Check if torrent is complete, or if we don't want to download any files to the host.
                if (torrent.Downloads.Count > 0 ||
                    (torrent.RdStatus == TorrentStatus.Finished && torrent.HostDownloadAction == TorrentHostDownloadAction.DownloadNone))
                {
                    var completeCount = torrent.Downloads.Count(m => m.Completed != null);

                    var completePerc = 0;

                    var totalDownloadBytes = torrent.Downloads.Sum(m => runnerState.GetStats(m.DownloadId).BytesTotal);
                    var totalDoneBytes = torrent.Downloads.Sum(m => runnerState.GetStats(m.DownloadId).BytesDone);

                    if (totalDownloadBytes > 0)
                    {
                        completePerc = (Int32) (((Double) totalDoneBytes / totalDownloadBytes) * 100);
                    }

                    if (completeCount == torrent.Downloads.Count)
                    {
                        Log($"All downloads complete, marking torrent as complete", torrent);

                        await torrents.UpdateComplete(torrent.TorrentId, null, DateTimeOffset.UtcNow, true);

                        try
                        {
                            await torrents.RunTorrentComplete(torrent.TorrentId);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex.Message, "Unable to run post process: {Message}", ex.Message);
                        }
                    }
                    else
                    {
                        Log($"Waiting for downloads to complete. {completeCount}/{torrent.Downloads.Count} complete ({completePerc}%)", torrent);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex.Message, "Torrent processing result in an unexpected exception: {Message}", ex.Message);
                await torrents.UpdateComplete(torrent.TorrentId, $"Runner error: {ex.Message}", DateTimeOffset.UtcNow, true);
            }
        }

        sw.Stop();

        if (sw.ElapsedMilliseconds > 1000)
        {
            Log($"TorrentRunner Tick End (took {sw.ElapsedMilliseconds}ms)");
        }
    }

    /// <summary>
    ///     Whether a torrent counts against Provider:MaxParallelDownloads.
    ///     Terminal torrents (Completed or Error set locally) never occupy a provider slot, even when the last
    ///     provider poll left an active-looking RdStatus (e.g. TorBox "processing" mapped to Downloading).
    /// </summary>
    /// <summary>
    ///     Provider error text meaning the NZB's articles are not available, so a resubmission of the same NZB
    ///     cannot succeed (e.g. TorBox "failed (Aborted, cannot be completed - https://sabnzbd.org/not-complete)"
    ///     or the TorBox "missing" state).
    /// </summary>
    public static Boolean IsIncompleteNzbFailure(String? rawStatus)
    {
        if (String.IsNullOrWhiteSpace(rawStatus))
        {
            return false;
        }

        var status = rawStatus.Trim();

        return status.Equals("missing", StringComparison.OrdinalIgnoreCase)
               || status.Contains("cannot be completed", StringComparison.OrdinalIgnoreCase)
               || status.Contains("sabnzbd.org/not-complete", StringComparison.OrdinalIgnoreCase)
               || status.Contains("missing articles", StringComparison.OrdinalIgnoreCase)
               || status.Contains("missing parts", StringComparison.OrdinalIgnoreCase);
    }

    public static Boolean OccupiesProviderSlot(Torrent torrent)
    {
        if (torrent.Completed != null || !String.IsNullOrWhiteSpace(torrent.Error))
        {
            return false;
        }

        return torrent.RdStatus is not (TorrentStatus.Queued or TorrentStatus.Finished or TorrentStatus.Error);
    }

    /// <summary>
    ///     Minutes after which a failed job is removed. A value set on the job itself wins; otherwise the main
    ///     "qBittorrent / *darr" setting applies, so changing that setting also covers jobs that are already listed.
    /// </summary>
    public static Int32 GetDeleteOnErrorMinutes(Torrent torrent, DbSettings settings)
    {
        return torrent.DeleteOnError > 0 ? torrent.DeleteOnError : settings.Integrations.Default.DeleteOnError;
    }

    /// <summary>
    ///     Removes at most one failed job per call, spaced out, oldest failure first. The list is only used to pick a
    ///     candidate; <see cref="Torrents.RemoveFailed" /> re-checks everything before it deletes anything.
    /// </summary>
    private async Task RemoveFailedTorrents(IList<Torrent> allTorrents)
    {
        var state = runnerState.FailedRemovals;
        var now = DateTimeOffset.UtcNow;

        if (now < state.NextAllowedAt || coordinator.GetMaxNextAllowedAt() > now)
        {
            return;
        }

        var pending = state.PendingProviderDeletes.Where(m => m.Value.NextAttemptAt <= now).OrderBy(m => m.Value.NextAttemptAt).Select(m => m.Key).FirstOrDefault();

        if (pending != Guid.Empty)
        {
            state.NextAllowedAt = now + state.Interval;

            try
            {
                await torrents.RetryProviderDelete(pending);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unable to retry a provider delete: {Message}", ex.Message);
            }

            return;
        }

        var candidate = allTorrents.Where(m => Torrents.IsFailedRemovalDue(m, settings.Current, now) && state.IsAllowed(m.TorrentId, now))
                                   .OrderBy(m => m.Completed)
                                   .FirstOrDefault();

        if (candidate == null)
        {
            return;
        }

        state.NextAllowedAt = now + state.Interval;

        try
        {
            if (await torrents.RemoveFailed(candidate.TorrentId))
            {
                state.Forget(candidate.TorrentId);
            }
            else
            {
                // Nothing was due any more, or it is busy. Let the next one go first.
                state.Postpone(candidate.TorrentId, now);
            }
        }
        catch (RateLimitException ex)
        {
            // Wait as asked, for every removal. Not the job's fault, so it keeps its place.
            var wait = ex.RetryAfter > state.RetryDelay ? ex.RetryAfter : state.RetryDelay;
            state.NextAllowedAt = DateTimeOffset.UtcNow + wait;
            logger.LogWarning("Removing failed jobs is paused for {Wait}, rate limited by the provider", wait);
        }
        catch (Exception ex)
        {
            // The job stays listed and is tried again later. Pause all removals, so an outage is not hit job by job.
            var retryAt = state.Fail(candidate.TorrentId, now);
            state.NextAllowedAt = DateTimeOffset.UtcNow + state.RetryDelay;
            logger.LogWarning("Failed job not fully removed, it stays in the list and is tried again after {RetryAt}: {Message} {Torrent}", retryAt, ex.Message, candidate.ToLog());
        }
    }

    public async Task SetRateLimit(TimeSpan retryAfter, String message)
    {
        coordinator.UpdateCooldown("General", retryAfter);
        var nextDequeueTime = coordinator.GetMaxNextAllowedAt();
        var now = DateTimeOffset.UtcNow;
        var secondsRemaining = nextDequeueTime.HasValue ? (nextDequeueTime.Value - now).TotalSeconds : 0;

        Log($"Rate-limit reached, pausing dequeuing for {retryAfter.TotalMinutes} minutes (until {nextDequeueTime}): {message}");

        _lastNextAllowedAt = nextDequeueTime;

        await remoteService.UpdateRateLimitStatus(new()
        {
            NextDequeueTime = nextDequeueTime,
            SecondsRemaining = secondsRemaining
        });
    }

    private static TimeSpan GetDownloadLinkRetryDelay(Int32 retryCount)
    {
        var seconds = retryCount switch
        {
            <= 1 => 15,
            2 => 30,
            3 => 60,
            _ => 120
        };

        return TimeSpan.FromSeconds(seconds);
    }

    private void Log(String message, Download? download, Torrent? torrent)
    {
        if (download != null)
        {
            message = $"{message} {download.ToLog()}";
        }

        if (torrent != null)
        {
            message = $"{message} {torrent.ToLog()}";
        }

        logger.LogDebug(message);
    }

    private void Log(String message, Torrent? torrent = null)
    {
        if (torrent != null)
        {
            message = $"{message} {torrent.ToLog()}";
        }

        logger.LogDebug(message);
    }

    private void LogError(String message, Download? download, Torrent? torrent)
    {
        if (download != null)
        {
            message = $"{message} {download.ToLog()}";
        }

        if (torrent != null)
        {
            message = $"{message} {torrent.ToLog()}";
        }

        logger.LogError(message);
    }
}
