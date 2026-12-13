using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Bssist.Models;

namespace Bssist.Services;

public sealed class TransferProgressTracker
{
    private readonly object _lock = new();
    private readonly long _totalExpectedBytes;
    private long _completedBytes;
    private long _windowBytes;
    private long _lastReportTicks = Stopwatch.GetTimestamp();
    private double _smoothedSpeedBps;
    private readonly Action<double, double, long, long> _onUpdate;

    public TransferProgressTracker(long totalExpectedBytes, Action<double, double, long, long> onUpdate)
    {
        _totalExpectedBytes = Math.Max(1, totalExpectedBytes);
        _onUpdate = onUpdate;
    }

    public void AddCompletedBaseline(long bytes)
    {
        double fraction, speed;
        long comp, tot;
        lock (_lock)
        {
            _completedBytes += bytes;
            comp = Math.Min(_totalExpectedBytes, _completedBytes);
            tot = _totalExpectedBytes;
            fraction = Math.Clamp((double)comp / tot, 0.0, 1.0);
            speed = _smoothedSpeedBps;
        }
        _onUpdate(fraction, speed, comp, tot);
    }

    public void RollbackFailedAttempt(long bytes)
    {
        if (bytes <= 0) return;
        lock (_lock)
        {
            _completedBytes = Math.Max(0, _completedBytes - bytes);
        }
    }

    public void RecordChunk(long count)
    {
        bool shouldEmit = false;
        double fraction = 0, speed = 0;
        long comp = 0, tot = 0;

        lock (_lock)
        {
            _completedBytes += count;
            _windowBytes += count;
            long now = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(_lastReportTicks, now).TotalSeconds;
            if (elapsed >= 0.10)
            {
                double instant = _windowBytes / elapsed;
                _smoothedSpeedBps = _smoothedSpeedBps == 0 ? instant : (_smoothedSpeedBps * 0.35 + instant * 0.65);
                _lastReportTicks = now;
                _windowBytes = 0;
                comp = Math.Min(_totalExpectedBytes, _completedBytes);
                tot = _totalExpectedBytes;
                fraction = Math.Clamp((double)comp / tot, 0.0, 1.0);
                speed = _smoothedSpeedBps;
                shouldEmit = true;
            }
        }

        if (shouldEmit)
        {
            _onUpdate(fraction, speed, comp, tot);
        }
    }
}

internal sealed class HttpStatusTransferException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class DownloadManager : INotifyPropertyChanged
{
    private static readonly object ConfigLock = new();

    public static DownloadManager Shared { get; } = new();

    private const int MaxConcurrentTasks = 3;

    public ObservableCollection<DownloadTaskItem> Tasks { get; } = [];

    private string _downloadDirectory;
    public string DownloadDirectory
    {
        get => _downloadDirectory;
        set
        {
            if (_downloadDirectory != value)
            {
                _downloadDirectory = value;
                SaveConfig("DownloadDirectory", value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(DownloadDirectoryName));
            }
        }
    }

    public string DownloadDirectoryName => Path.GetFileName(DownloadDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    private readonly HttpClient _highSpeedHttp = WineCompat.CreateHttpClient(TimeSpan.FromMinutes(30), maxConnections: 32, allowRedirect: true, autoDecompress: false);
    private readonly ConcurrentDictionary<string, int> _cdnHostPenalties = new(StringComparer.OrdinalIgnoreCase);

    private DownloadManager()
    {
        string? saved = LoadConfig("DownloadDirectory");
        if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved))
        {
            _downloadDirectory = saved;
        }
        else
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string downloads = Path.Combine(userProfile, "Downloads");
            _downloadDirectory = Directory.Exists(downloads) ? downloads : userProfile;
        }
    }

    public double TotalSpeedBps =>
        Tasks.Where(t => t.State == TaskStateKind.Downloading).Sum(t => t.SpeedBps);

    public int ActiveCount =>
        Tasks.Count(t => t.IsRunning || t.State == TaskStateKind.Queued);

    public int PausedCount =>
        Tasks.Count(t => t.IsPaused);

    public void NotifyAggregateChanged()
    {
        OnPropertyChanged(nameof(TotalSpeedBps));
        OnPropertyChanged(nameof(ActiveCount));
        OnPropertyChanged(nameof(PausedCount));
    }

    public void Enqueue(BiliVideoInfo info, BiliPage page, BiliQualityOption quality)
    {
        string? pageTitle = info.Pages.Count > 1 ? $"第{page.Page}集 {page.Part}" : null;
        var item = new DownloadTaskItem(
            page.Bvid ?? info.Bvid,
            page.Cid,
            info.Title,
            pageTitle,
            info.CoverUrl,
            quality,
            DownloadDirectory,
            info.Platform,
            page.EpId
        );
        Tasks.Insert(0, item);
        ScheduleQueuedTasks();
        NotifyAggregateChanged();
    }

    public void Pause(DownloadTaskItem item)
    {
        if (!item.IsRunning && item.State != TaskStateKind.Queued) return;
        item.Cts?.Cancel();
        item.Cts = null;
        item.SpeedBps = 0;
        item.State = TaskStateKind.Paused;
        ScheduleQueuedTasks();
        NotifyAggregateChanged();
    }

    public void Resume(DownloadTaskItem item)
    {
        if (item.State != TaskStateKind.Paused) return;
        item.State = TaskStateKind.Queued;
        ScheduleQueuedTasks();
        NotifyAggregateChanged();
    }

    public void TogglePauseResume(DownloadTaskItem item)
    {
        if (item.State == TaskStateKind.Paused) Resume(item);
        else if (item.IsRunning || item.State == TaskStateKind.Queued) Pause(item);
    }

    public void PauseAll()
    {
        foreach (var item in Tasks.Where(t => t.IsRunning || t.State == TaskStateKind.Queued).ToList())
        {
            item.Cts?.Cancel();
            item.Cts = null;
            item.SpeedBps = 0;
            item.State = TaskStateKind.Paused;
        }
        NotifyAggregateChanged();
    }

    public void ResumeAll()
    {
        foreach (var item in Tasks.Where(t => t.IsPaused).ToList())
        {
            item.State = TaskStateKind.Queued;
        }
        ScheduleQueuedTasks();
        NotifyAggregateChanged();
    }

    public void Retry(DownloadTaskItem item)
    {
        item.Cts?.Cancel();
        item.Cts = null;
        if (!Directory.Exists(item.TempDirectoryPath))
        {
            item.Checkpoints.Reset();
            item.UpdateProgress(0, 0, 0, 0);
        }
        item.ErrorMessage = null;
        item.State = TaskStateKind.Queued;
        ScheduleQueuedTasks();
        NotifyAggregateChanged();
    }

    public void Remove(DownloadTaskItem item)
    {
        item.Cts?.Cancel();
        item.Cts = null;
        TryDeleteDirectory(item.TempDirectoryPath);
        Tasks.Remove(item);
        ScheduleQueuedTasks();
        NotifyAggregateChanged();
    }

    public void ClearCompleted()
    {
        foreach (var item in Tasks.Where(t => t.IsCompleted).ToList())
            Tasks.Remove(item);
        NotifyAggregateChanged();
    }

    private void ScheduleQueuedTasks()
    {
        int runningCount = Tasks.Count(t => t.Cts is not null);
        while (runningCount < MaxConcurrentTasks)
        {
            // Drain oldest queued task first (tasks are inserted at index 0)
            var next = Tasks.LastOrDefault(t => t.State == TaskStateKind.Queued && t.Cts is null);
            if (next is null) break;
            next.State = TaskStateKind.Downloading;
            LaunchTask(next);
            runningCount++;
        }
    }

    private void LaunchTask(DownloadTaskItem item)
    {
        var cts = new CancellationTokenSource();
        item.Cts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                string output = await PerformDownloadWithAutoRefreshAsync(item, ct);
                if (!ct.IsCancellationRequested)
                {
                    long finalSize = File.Exists(output) ? new FileInfo(output).Length : 0;
                    TryDeleteDirectory(item.TempDirectoryPath);
                    WineCompat.PostToUi(() =>
                    {
                        item.Cts = null;
                        item.CompletedFileSizeBytes = finalSize;
                        item.OutputFilePath = output;
                        item.SpeedBps = 0;
                        item.Progress = 1.0;
                        item.State = TaskStateKind.Completed;
                        ScheduleQueuedTasks();
                        NotifyAggregateChanged();
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // Paused or cancelled: keep temp directory for checkpoint resume
                WineCompat.PostToUi(() =>
                {
                    if (ReferenceEquals(item.Cts, cts))
                        item.Cts = null;
                    ScheduleQueuedTasks();
                    NotifyAggregateChanged();
                });
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    WineCompat.PostToUi(() =>
                    {
                        item.Cts = null;
                        item.SpeedBps = 0;
                        item.ErrorMessage = ex.Message;
                        item.State = TaskStateKind.Failed;
                        ScheduleQueuedTasks();
                        NotifyAggregateChanged();
                    });
                }
            }
        }, ct);
    }

    private async Task<string> PerformDownloadWithAutoRefreshAsync(DownloadTaskItem item, CancellationToken ct)
    {
        try
        {
            return await PerformDownloadAsync(item, ct);
        }
        catch (HttpStatusTransferException httpEx) when (httpEx.StatusCode is 403 or 410)
        {
            if (await RefreshExpiredStreamUrlsAsync(item))
            {
                return await PerformDownloadAsync(item, ct);
            }
            throw;
        }
    }

    private static async Task<bool> RefreshExpiredStreamUrlsAsync(DownloadTaskItem item)
    {
        try
        {
            var cur = item.Quality;
            if (item.IsYouTube)
            {
                var (_, opts) = await YouTubeAPIService.Shared.ResolveVideoAndQualitiesAsync(item.Bvid);
                var matched = opts.FirstOrDefault(o => o.Id == cur.Id)
                    ?? opts.FirstOrDefault(o => o.IsAudioOnly == cur.IsAudioOnly && o.Qn == cur.Qn);
                if (matched is not null)
                {
                    item.Quality = matched;
                    return true;
                }
            }
            else
            {
                string? sessdata = LoadConfig("BiliSessdata");
                var opts = await BiliAPIService.Shared.FetchQualityOptionsAsync(item.Bvid, item.Cid, sessdata, item.EpId);
                var matched = opts.FirstOrDefault(o => !o.RequiresAuth && o.Id == cur.Id)
                    ?? opts.FirstOrDefault(o => !o.RequiresAuth && o.IsAudioOnly == cur.IsAudioOnly && o.Qn == cur.Qn);
                if (matched is not null)
                {
                    item.Quality = matched;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private async Task<string> PerformDownloadAsync(DownloadTaskItem item, CancellationToken ct)
    {
        string tempDir = item.TempDirectoryPath;
        Directory.CreateDirectory(tempDir);

        string safeBaseName = SanitizeFileName(item.DisplayTitle);
        string ext = item.Quality.IsAudioOnly ? "m4a" : "mp4";
        string finalPath = GetUniqueOutputPath(item.DestinationDirectory, safeBaseName, ext);
        string bvid = item.Bvid;
        var checkpoints = item.Checkpoints;

        // Case 1: Audio-only
        if (item.Quality.IsAudioOnly && item.Quality.AudioStream is { } audioOnlyStream)
        {
            string tempAudio = Path.Combine(tempDir, "audio.m4a");
            var urls = PrioritizeCdns([audioOnlyStream.BaseUrl, .. audioOnlyStream.BackupUrls]);
            long totalSize = await ResolveStreamLengthAsync("audio", tempAudio, audioOnlyStream.ContentLength, urls, bvid, audioOnlyStream.CustomUserAgent, audioOnlyStream.CustomReferer, checkpoints, ct);

            var tracker = CreateTracker(item, totalSize);
            await DownloadParallelAsync("audio", urls, bvid, audioOnlyStream.CustomUserAgent, audioOnlyStream.CustomReferer, totalSize, tempAudio, checkpoints, tracker, ct);
            File.Move(tempAudio, finalPath, overwrite: true);
            return finalPath;
        }

        // Case 2: Direct MP4
        if (!string.IsNullOrEmpty(item.Quality.DirectMp4Url))
        {
            string tempVideo = Path.Combine(tempDir, "direct.mp4");
            string[] urls = [item.Quality.DirectMp4Url!];
            string? referer = item.IsYouTube ? "https://www.youtube.com/" : null;
            long totalSize = await ResolveStreamLengthAsync("direct", tempVideo, null, urls, bvid, null, referer, checkpoints, ct);

            var tracker = CreateTracker(item, totalSize);
            await DownloadParallelAsync("direct", urls, bvid, null, referer, totalSize, tempVideo, checkpoints, tracker, ct);
            File.Move(tempVideo, finalPath, overwrite: true);
            return finalPath;
        }

        // Case 3: DASH Video + Audio concurrent download
        var videoStream = item.Quality.VideoStream ?? throw new InvalidOperationException("缺少视频流");
        string tempVideoPath = Path.Combine(tempDir, "video.mp4");
        var videoUrls = PrioritizeCdns([videoStream.BaseUrl, .. videoStream.BackupUrls]);

        if (item.Quality.AudioStream is { } audioStream)
        {
            string tempAudioPath = Path.Combine(tempDir, "audio.m4a");
            var audioUrls = PrioritizeCdns([audioStream.BaseUrl, .. audioStream.BackupUrls]);

            var vLenTask = ResolveStreamLengthAsync("video", tempVideoPath, videoStream.ContentLength, videoUrls, bvid, videoStream.CustomUserAgent, videoStream.CustomReferer, checkpoints, ct);
            var aLenTask = ResolveStreamLengthAsync("audio", tempAudioPath, audioStream.ContentLength, audioUrls, bvid, audioStream.CustomUserAgent, audioStream.CustomReferer, checkpoints, ct);
            await Task.WhenAll(vLenTask, aLenTask);

            long videoBytes = vLenTask.Result;
            long audioBytes = aLenTask.Result;
            var tracker = CreateTracker(item, videoBytes + audioBytes);

            await Task.WhenAll(
                DownloadParallelAsync("video", videoUrls, bvid, videoStream.CustomUserAgent, videoStream.CustomReferer, videoBytes, tempVideoPath, checkpoints, tracker, ct),
                DownloadParallelAsync("audio", audioUrls, bvid, audioStream.CustomUserAgent, audioStream.CustomReferer, audioBytes, tempAudioPath, checkpoints, tracker, ct)
            );

            WineCompat.PostToUi(() =>
            {
                item.State = TaskStateKind.Muxing;
                NotifyAggregateChanged();
            });

            await Mp4BoxMuxer.MuxVideoAndAudioAsync(tempVideoPath, tempAudioPath, finalPath, ct);
            return finalPath;
        }
        else
        {
            long videoBytes = await ResolveStreamLengthAsync("video", tempVideoPath, videoStream.ContentLength, videoUrls, bvid, videoStream.CustomUserAgent, videoStream.CustomReferer, checkpoints, ct);
            var tracker = CreateTracker(item, videoBytes);
            await DownloadParallelAsync("video", videoUrls, bvid, videoStream.CustomUserAgent, videoStream.CustomReferer, videoBytes, tempVideoPath, checkpoints, tracker, ct);
            File.Move(tempVideoPath, finalPath, overwrite: true);
            return finalPath;
        }
    }

    private TransferProgressTracker CreateTracker(DownloadTaskItem item, long totalSize)
    {
        return new TransferProgressTracker(totalSize, (progress, speed, comp, tot) =>
        {
            WineCompat.PostToUi(() =>
            {
                if (item.IsPaused) return;
                item.UpdateProgress(progress, speed, comp, tot);
                NotifyAggregateChanged();
            });
        });
    }

    private List<string> PrioritizeCdns(IEnumerable<string> urls) =>
        urls.OrderBy(u => CdnScore(u) + GetCdnPenalty(u)).ToList();

    private void RecordCdnFailure(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return;
        _cdnHostPenalties.AddOrUpdate(uri.Host, 3, (_, cur) => Math.Min(24, cur + 3));
    }

    private void RecordCdnSuccess(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return;
        _cdnHostPenalties.AddOrUpdate(uri.Host, 0, (_, cur) => Math.Max(0, cur - 1));
    }

    private int GetCdnPenalty(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return 0;
        return _cdnHostPenalties.TryGetValue(uri.Host, out int p) ? p : 0;
    }

    private static int CdnScore(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return 3;
        string host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("upos-") || host.Contains("googlevideo.com")) return 0;
        if (host.Contains("mcdn.bilivideo") || host.Contains("szbdyd.com")) return 3;
        return 1;
    }

    private async Task<long> ResolveStreamLengthAsync(
        string key,
        string tempFilePath,
        long? preknownLength,
        IReadOnlyList<string> urls,
        string bvid,
        string? userAgent,
        string? referer,
        SegmentCheckpointStore checkpoints,
        CancellationToken ct)
    {
        long resolvedLength = 0;
        if (preknownLength is > 0)
        {
            resolvedLength = preknownLength.Value;
        }
        else
        {
            Exception? lastErr = null;
            foreach (string url in PrioritizeCdns(urls))
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    string effectiveReferer = referer ?? $"https://www.bilibili.com/video/{bvid}";
                    req.Headers.TryAddWithoutValidation("Referer", effectiveReferer);
                    if (Uri.TryCreate(effectiveReferer, UriKind.Absolute, out var refUri))
                    {
                        req.Headers.TryAddWithoutValidation("Origin", $"{refUri.Scheme}://{refUri.Host}");
                    }
                    req.Headers.TryAddWithoutValidation("User-Agent", userAgent ?? BiliAPIService.UserAgent);
                    req.Headers.Range = new RangeHeaderValue(0, 0);

                    using var resp = await _highSpeedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        RecordCdnFailure(url);
                        lastErr = new HttpStatusTransferException((int)resp.StatusCode, $"服务器返回 HTTP {(int)resp.StatusCode}");
                        continue;
                    }

                    RecordCdnSuccess(url);

                    if (resp.Content.Headers.ContentRange?.Length is { } total && total > 0)
                    {
                        resolvedLength = total;
                        break;
                    }
                    if (resp.Content.Headers.ContentLength is { } cl && cl > 1)
                    {
                        resolvedLength = cl;
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RecordCdnFailure(url);
                    lastErr = ex;
                }
            }

            if (resolvedLength <= 0)
            {
                throw lastErr ?? new InvalidOperationException("无法探测视频流大小");
            }
        }

        if (checkpoints.GetKnownTotalBytes(key) is { } cached && cached > 0)
        {
            long existingFileLen = File.Exists(tempFilePath) ? new FileInfo(tempFilePath).Length : 0;
            if (cached != resolvedLength || (checkpoints.HasCompletedSegments(key) && existingFileLen != cached))
            {
                checkpoints.ResetFile(key);
            }
        }

        checkpoints.SetKnownTotalBytes(key, resolvedLength);
        return resolvedLength;
    }

    private static (long SegmentSize, int MaxConcurrency) GetAdaptiveSegmentConfig(long totalBytes)
    {
        if (totalBytes < 16L * 1024 * 1024) return (1L * 1024 * 1024, 10);
        if (totalBytes < 256L * 1024 * 1024) return (2L * 1024 * 1024, 12);
        return (4L * 1024 * 1024, 16);
    }

    private async Task DownloadParallelAsync(
        string fileKey,
        IReadOnlyList<string> urls,
        string bvid,
        string? userAgent,
        string? referer,
        long totalBytes,
        string destinationPath,
        SegmentCheckpointStore checkpoints,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        using var handle = File.OpenHandle(
            destinationPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            FileOptions.RandomAccess);

        if (totalBytes > 0 && RandomAccess.GetLength(handle) != totalBytes)
        {
            RandomAccess.SetLength(handle, totalBytes);
        }

        var (segmentSize, maxConcurrency) = GetAdaptiveSegmentConfig(totalBytes);
        var pendingSegments = new ConcurrentQueue<(int Index, long Start, long End)>();
        long alreadyCompletedBytes = 0;
        long offset = 0;
        int idx = 0;

        while (offset < totalBytes)
        {
            long end = Math.Min(totalBytes - 1, offset + segmentSize - 1);
            long segLen = end - offset + 1;
            if (checkpoints.IsSegmentCompleted(fileKey, idx))
            {
                alreadyCompletedBytes += segLen;
            }
            else
            {
                pendingSegments.Enqueue((idx, offset, end));
            }
            offset = end + 1;
            idx++;
        }

        if (alreadyCompletedBytes > 0)
        {
            tracker.AddCompletedBaseline(alreadyCompletedBytes);
        }

        if (pendingSegments.IsEmpty)
        {
            return;
        }

        int workerCount = Math.Min(maxConcurrency, pendingSegments.Count);
        var workers = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(131072);
                try
                {
                    while (pendingSegments.TryDequeue(out var seg))
                    {
                        ct.ThrowIfCancellationRequested();
                        await DownloadSegmentAsync(
                            urls,
                            seg.Index,
                            bvid,
                            userAgent,
                            referer,
                            handle,
                            seg.Start,
                            seg.End,
                            buffer,
                            tracker,
                            ct);
                        checkpoints.MarkSegmentCompleted(fileKey, seg.Index);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }, ct);
        }

        await Task.WhenAll(workers);
    }

    private async Task DownloadSegmentAsync(
        IReadOnlyList<string> urls,
        int preferredIndex,
        string bvid,
        string? userAgent,
        string? referer,
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        long start,
        long end,
        byte[] buffer,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        Exception? lastErr = null;
        var ordered = PrioritizeCdns(urls);
        int count = Math.Max(1, ordered.Count);
        int maxAttempts = Math.Max(3, count * 2);
        long expectedLength = end - start + 1;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int idx = attempt == 0 ? (preferredIndex % Math.Min(count, 2)) : ((preferredIndex + attempt) % count);
            string rawUrl = ordered[idx];
            bool isYouTubeCdn = rawUrl.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase);
            string targetUrl = isYouTubeCdn ? AppendYouTubeRange(rawUrl, start, end) : rawUrl;
            long bytesWrittenInAttempt = 0;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                string effectiveReferer = referer ?? $"https://www.bilibili.com/video/{bvid}";
                req.Headers.TryAddWithoutValidation("Referer", effectiveReferer);
                if (Uri.TryCreate(effectiveReferer, UriKind.Absolute, out var refUri))
                {
                    req.Headers.TryAddWithoutValidation("Origin", $"{refUri.Scheme}://{refUri.Host}");
                }
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent ?? BiliAPIService.UserAgent);
                if (!isYouTubeCdn)
                {
                    req.Headers.Range = new RangeHeaderValue(start, end);
                }

                using var resp = await _highSpeedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpStatusTransferException((int)resp.StatusCode, $"服务器返回 HTTP {(int)resp.StatusCode}");
                }

                // Enforce 206 Partial Content for standard HTTP Range requests at non-zero offsets
                if (start > 0 && !isYouTubeCdn && resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new InvalidOperationException($"CDN 未按分片返回数据 (HTTP {(int)resp.StatusCode})");
                }

                if (resp.Content.Headers.ContentLength is { } contentLen && contentLen > 0 && contentLen != expectedLength)
                {
                    throw new InvalidOperationException($"分片响应长度异常 ({contentLen} != {expectedLength})");
                }

                using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                long writeOffset = start;

                while (true)
                {
                    int n = await netStream.ReadAsync(buffer.AsMemory(), ct);
                    if (n <= 0) break;
                    if (bytesWrittenInAttempt + n > expectedLength)
                    {
                        throw new IOException("分片数据超出预期边界");
                    }
                    RandomAccess.Write(handle, buffer.AsSpan(0, n), writeOffset);
                    writeOffset += n;
                    bytesWrittenInAttempt += n;
                    tracker.RecordChunk(n);
                }

                if (bytesWrittenInAttempt != expectedLength)
                {
                    throw new EndOfStreamException($"分片传输未完整结束 ({bytesWrittenInAttempt}/{expectedLength})");
                }

                RecordCdnSuccess(rawUrl);
                return;
            }
            catch (OperationCanceledException)
            {
                if (bytesWrittenInAttempt > 0)
                    tracker.RollbackFailedAttempt(bytesWrittenInAttempt);
                throw;
            }
            catch (Exception ex)
            {
                RecordCdnFailure(rawUrl);
                if (bytesWrittenInAttempt > 0)
                    tracker.RollbackFailedAttempt(bytesWrittenInAttempt);
                lastErr = ex;
            }

            if (attempt + 1 < maxAttempts)
            {
                try { await Task.Delay(Math.Min(800, 120 * (attempt + 1)), ct); } catch (OperationCanceledException) { throw; }
            }
        }

        throw lastErr ?? new InvalidOperationException("分片下载失败");
    }

    private static string AppendYouTubeRange(string url, long start, long end)
    {
        int qIdx = url.IndexOf('?');
        if (qIdx < 0)
            return $"{url}?range={start}-{end}";

        string basePart = url[..qIdx];
        string queryPart = url[(qIdx + 1)..];
        var filtered = queryPart
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("range=", StringComparison.OrdinalIgnoreCase));
        return $"{basePart}?{string.Join("&", filtered)}&range={start}-{end}";
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrEmpty(cleaned)) return "Bssist_视频";
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    private static string GetUniqueOutputPath(string dir, string baseName, string ext)
    {
        string candidate = Path.Combine(dir, $"{baseName}.{ext}");
        int idx = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{baseName} ({idx}).{ext}");
            idx++;
        }
        return candidate;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    // Simple persistent settings in %LocalAppData%\Bssist\config.json
    private static string ConfigFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bssist", "config.json");

    public static string? LoadConfig(string key)
    {
        lock (ConfigLock)
        {
            try
            {
                if (!File.Exists(ConfigFilePath)) return null;
                var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ConfigFilePath));
                return dict is not null && dict.TryGetValue(key, out string? v) ? v : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public static void SaveConfig(string key, string? value)
    {
        lock (ConfigLock)
        {
            try
            {
                string dir = Path.GetDirectoryName(ConfigFilePath)!;
                Directory.CreateDirectory(dir);
                Dictionary<string, string> dict = [];
                if (File.Exists(ConfigFilePath))
                {
                    dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ConfigFilePath)) ?? [];
                }
                if (string.IsNullOrEmpty(value)) dict.Remove(key);
                else dict[key] = value;
                File.WriteAllText(ConfigFilePath, System.Text.Json.JsonSerializer.Serialize(dict));
            }
            catch { }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
