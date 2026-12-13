using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Bssist.Models;

public enum VideoPlatform
{
    Bilibili,
    YouTube
}

public static class VideoPlatformExtensions
{
    public static string BadgeText(this VideoPlatform p) => p == VideoPlatform.YouTube ? "YouTube" : "哔哩哔哩";
}

public sealed record BiliPage(long Cid, int Page, string Part, int Duration, long? EpId = null, string? Bvid = null)
{
    public string DisplayLabel => $"第{Page}集";
}

public sealed record BiliVideoInfo(
    string Bvid,
    long Aid,
    string Title,
    string? CoverUrl,
    string OwnerName,
    int Duration,
    List<BiliPage> Pages,
    int DefaultPageIndex = 0,
    VideoPlatform Platform = VideoPlatform.Bilibili
);

public sealed record BiliDashStream(
    int Id,
    string BaseUrl,
    List<string> BackupUrls,
    string Codecs,
    long Bandwidth,
    int Codecid,
    long? ContentLength = null,
    string? CustomUserAgent = null,
    string? CustomReferer = null
);

public sealed record BiliQualityOption(
    string Id,
    int Qn,
    string Label,
    BiliDashStream? VideoStream,
    BiliDashStream? AudioStream,
    string? DirectMp4Url,
    bool IsAudioOnly,
    bool RequiresAuth = false
)
{
    public string DetailTooltip
    {
        get
        {
            if (RequiresAuth) return $"{Label} · 点击扫码登录解锁";
            if (IsAudioOnly && AudioStream is not null)
            {
                long kbps = Math.Max(64, AudioStream.Bandwidth / 1000);
                return $"{Label} · 约 {kbps} kbps";
            }
            if (VideoStream is not null)
            {
                string codec = VideoStream.Codecid switch
                {
                    7 => "H.264 / AVC",
                    12 => "H.265 / HEVC",
                    _ => "AV1 / VP9"
                };
                double mbps = VideoStream.Bandwidth / 1_000_000.0;
                return mbps >= 0.1 ? $"{Label} · {codec} · {mbps:F1} Mbps" : $"{Label} · {codec}";
            }
            return Label;
        }
    }
}

public enum TaskStateKind
{
    Queued,
    Downloading,
    Paused,
    Muxing,
    Completed,
    Failed
}

public sealed class SegmentCheckpointStore
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, byte>> _completed = new();
    private readonly ConcurrentDictionary<string, long> _knownLengths = new();

    public long? GetKnownTotalBytes(string key) =>
        _knownLengths.TryGetValue(key, out long val) ? val : null;

    public void SetKnownTotalBytes(string key, long bytes) =>
        _knownLengths[key] = bytes;

    public bool IsSegmentCompleted(string key, int index) =>
        _completed.TryGetValue(key, out var set) && set.ContainsKey(index);

    public void MarkSegmentCompleted(string key, int index) =>
        _completed.GetOrAdd(key, _ => new ConcurrentDictionary<int, byte>())[index] = 1;

    public bool HasCompletedSegments(string key) =>
        _completed.TryGetValue(key, out var set) && !set.IsEmpty;

    public void ResetFile(string key)
    {
        _completed.TryRemove(key, out _);
        _knownLengths.TryRemove(key, out _);
    }

    public void Reset()
    {
        _completed.Clear();
        _knownLengths.Clear();
    }
}

public sealed class DownloadTaskItem : INotifyPropertyChanged
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Bvid { get; }
    public long Cid { get; }
    public long? EpId { get; }
    public string Title { get; }
    public string? PageTitle { get; }
    public string? CoverUrl { get; }
    public BiliQualityOption Quality { get; set; }
    public string DestinationDirectory { get; }
    public VideoPlatform Platform { get; }
    public SegmentCheckpointStore Checkpoints { get; } = new();

    public CancellationTokenSource? Cts { get; set; }
    public long CompletedFileSizeBytes { get; set; }

    private TaskStateKind _state = TaskStateKind.Queued;
    private double _progress;
    private double _speedBps;
    private long _completedBytes;
    private long _totalBytes;
    private string? _outputFilePath;
    private string? _errorMessage;

    public DownloadTaskItem(
        string bvid,
        long cid,
        string title,
        string? pageTitle,
        string? coverUrl,
        BiliQualityOption quality,
        string destinationDirectory,
        VideoPlatform platform,
        long? epId = null)
    {
        Bvid = bvid;
        Cid = cid;
        EpId = epId;
        Title = title;
        PageTitle = pageTitle;
        CoverUrl = coverUrl;
        Quality = quality;
        DestinationDirectory = destinationDirectory;
        Platform = platform;
    }

    public string DisplayTitle =>
        !string.IsNullOrEmpty(PageTitle) && PageTitle != Title
            ? $"{Title} · {PageTitle}"
            : Title;

    public string TempDirectoryPath =>
        Path.Combine(Path.GetTempPath(), $"Bssist-{Id:N}");

    public bool IsYouTube => Platform == VideoPlatform.YouTube;

    public TaskStateKind State
    {
        get => _state;
        set
        {
            if (_state != value)
            {
                _state = value;
                NotifyAllUiProps();
            }
        }
    }

    public double Progress
    {
        get => _progress;
        set
        {
            if (Math.Abs(_progress - value) > 0.0005)
            {
                _progress = Math.Clamp(value, 0.0, 1.0);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(TelemetryText));
            }
        }
    }

    public double SpeedBps
    {
        get => _speedBps;
        set
        {
            if (Math.Abs(_speedBps - value) > 100)
            {
                _speedBps = Math.Max(0, value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(TelemetryText));
            }
        }
    }

    public long CompletedBytes
    {
        get => _completedBytes;
        set
        {
            if (_completedBytes != value)
            {
                _completedBytes = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TelemetryText));
            }
        }
    }

    public long TotalBytes
    {
        get => _totalBytes;
        set
        {
            if (_totalBytes != value)
            {
                _totalBytes = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TelemetryText));
            }
        }
    }

    public string? OutputFilePath
    {
        get => _outputFilePath;
        set
        {
            _outputFilePath = value;
            NotifyAllUiProps();
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            _errorMessage = value;
            NotifyAllUiProps();
        }
    }

    public double ProgressPercent => _state is TaskStateKind.Completed or TaskStateKind.Muxing ? 100.0 : _progress * 100.0;

    public bool IsRunning => _state is TaskStateKind.Downloading or TaskStateKind.Muxing;
    public bool IsPaused => _state == TaskStateKind.Paused;
    public bool CanPauseOrResume => _state is TaskStateKind.Downloading or TaskStateKind.Queued or TaskStateKind.Paused;
    public bool IsCompleted => _state == TaskStateKind.Completed;
    public bool IsFailed => _state == TaskStateKind.Failed;

    public string PauseResumeIcon => _state == TaskStateKind.Paused ? "▶" : "❚❚";
    public string PauseResumeTooltip => _state == TaskStateKind.Paused ? "继续下载" : "暂停下载";

    public string StatusSymbol => _state switch
    {
        TaskStateKind.Downloading => "●",
        TaskStateKind.Paused => "○",
        TaskStateKind.Queued => "○",
        TaskStateKind.Muxing => "◎",
        TaskStateKind.Completed => "✓",
        TaskStateKind.Failed => "!",
        _ => "○"
    };

    public string TelemetryText => _state switch
    {
        TaskStateKind.Queued => _completedBytes > 0
            ? $"排队中 · {_progress * 100:F0}%"
            : "排队中",
        TaskStateKind.Downloading => BuildDownloadingTelemetry(),
        TaskStateKind.Paused => _totalBytes > 0
            ? $"已暂停 · {FormatBytes(_completedBytes)}/{FormatBytes(_totalBytes)} · {_progress * 100:F0}%"
            : $"已暂停 · {_progress * 100:F0}%",
        TaskStateKind.Muxing => "合成中",
        TaskStateKind.Completed => CompletedFileSizeBytes > 0
            ? $"已完成 · {FormatBytes(CompletedFileSizeBytes)}"
            : "已完成",
        TaskStateKind.Failed => string.IsNullOrEmpty(_errorMessage) ? "下载失败" : _errorMessage!,
        _ => ""
    };

    private string BuildDownloadingTelemetry()
    {
        string eta = FormatEta(_totalBytes - _completedBytes, _speedBps);
        string etaSuffix = string.IsNullOrEmpty(eta) ? "" : $" · {eta}";
        if (_totalBytes > 0)
        {
            return $"{FormatBytes(_completedBytes)}/{FormatBytes(_totalBytes)} · {FormatSpeed(_speedBps)} · {_progress * 100:F0}%{etaSuffix}";
        }
        return $"{FormatSpeed(_speedBps)} · {_progress * 100:F0}%";
    }

    public static string FormatEta(long remainingBytes, double speedBps)
    {
        if (remainingBytes <= 0 || speedBps < 16384) return "";
        int secs = (int)Math.Ceiling(remainingBytes / speedBps);
        if (secs <= 0 || secs > 86400) return "";
        if (secs >= 3600)
            return $"剩余 {secs / 3600}:{(secs % 3600) / 60:D2}:{secs % 60:D2}";
        return $"剩余 {secs / 60:D2}:{secs % 60:D2}";
    }

    public void UpdateProgress(double progress, double speedBps, long completedBytes, long totalBytes)
    {
        _progress = Math.Clamp(progress, 0.0, 1.0);
        _speedBps = Math.Max(0, speedBps);
        _completedBytes = completedBytes;
        _totalBytes = totalBytes;
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(SpeedBps));
        OnPropertyChanged(nameof(TelemetryText));
    }

    private void NotifyAllUiProps()
    {
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(TelemetryText));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(CanPauseOrResume));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(PauseResumeIcon));
        OnPropertyChanged(nameof(PauseResumeTooltip));
        OnPropertyChanged(nameof(StatusSymbol));
    }

    public static string FormatSpeed(double bps)
    {
        if (bps <= 0) return "0.0 MB/s";
        double mb = bps / (1024.0 * 1024.0);
        return mb >= 1.0 ? $"{mb:F1} MB/s" : $"{bps / 1024.0:F0} KB/s";
    }

    public static string FormatBytes(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        if (mb >= 1000.0) return $"{mb / 1024.0:F2} GB";
        if (mb >= 1.0) return $"{mb:F1} MB";
        return $"{bytes / 1024.0:F0} KB";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
