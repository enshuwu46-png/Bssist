using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Bssist.Models;

namespace Bssist.Services;

public sealed class YouTubeAPIService
{
    public static YouTubeAPIService Shared { get; } = new();

    private const string IosUserAgent = "com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X;)";
    private const string VrUserAgent = "com.google.android.apps.youtube.vr.oculus/1.62.27 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip";

    private readonly HttpClient _http = WineCompat.CreateHttpClient(TimeSpan.FromSeconds(14), maxConnections: 16, allowRedirect: true, autoDecompress: true);

    public bool IsYouTubeInput(string rawInput)
    {
        string trimmed = BiliAPIService.SanitizeRawInput(rawInput);
        string lower = trimmed.ToLowerInvariant();
        if (lower.Contains("youtube.com") || lower.Contains("youtu.be") || lower.Contains("youtube-nocookie.com"))
        {
            return ExtractVideoId(trimmed) is not null;
        }
        if (!lower.StartsWith("bv") && !lower.StartsWith("av") &&
            !lower.StartsWith("ep") && !lower.StartsWith("ss") &&
            !lower.Contains("bilibili.com") && !lower.Contains("b23.tv") && !lower.Contains("bili2233.cn") &&
            Regex.IsMatch(trimmed, @"^[A-Za-z0-9_-]{11}$"))
        {
            return true;
        }
        return false;
    }

    public string? ExtractVideoId(string text)
    {
        string trimmed = BiliAPIService.SanitizeRawInput(text);
        string[] patterns =
        [
            @"(?:[?&]v=|youtu\.be/|/shorts/|/embed/|/live/|/v/)([A-Za-z0-9_-]{11})",
            @"^([A-Za-z0-9_-]{11})$"
        ];

        foreach (string p in patterns)
        {
            var m = Regex.Match(trimmed, p);
            if (m.Success) return m.Groups[1].Value;
        }
        return null;
    }

    public async Task<(BiliVideoInfo Info, List<BiliQualityOption> Options)> ResolveVideoAndQualitiesAsync(string rawInput)
    {
        string? videoId = ExtractVideoId(rawInput);
        if (string.IsNullOrEmpty(videoId))
            throw new InvalidOperationException("无效的 YouTube 链接或视频 ID");

        var iosTask = FetchInnerTubeAsync(videoId, isIos: true);
        var vrTask = FetchInnerTubeAsync(videoId, isIos: false);

        using var iosDoc = await iosTask;
        using var vrDoc = await vrTask;

        var parsed = ParseInnerTubeResponses(videoId, iosDoc?.RootElement, vrDoc?.RootElement);
        if (parsed is not null)
        {
            return parsed.Value;
        }

        var ytdlp = await ResolveWithYtDlpAsync(videoId);
        if (ytdlp is not null)
        {
            return ytdlp.Value;
        }

        throw new InvalidOperationException("无法解析该 YouTube 视频");
    }

    private async Task<JsonDocument?> FetchInnerTubeAsync(string videoId, bool isIos)
    {
        try
        {
            object clientObj = isIos
                ? new
                {
                    clientName = "IOS",
                    clientVersion = "20.10.4",
                    deviceMake = "Apple",
                    deviceModel = "iPhone16,2",
                    osName = "iPhone",
                    osVersion = "18.3.2.22D82",
                    hl = "zh-CN",
                    gl = "US"
                }
                : new
                {
                    clientName = "ANDROID_VR",
                    clientVersion = "1.62.27",
                    deviceMake = "Oculus",
                    deviceModel = "Quest 3",
                    androidSdkVersion = 32,
                    osName = "Android",
                    osVersion = "12L",
                    hl = "zh-CN",
                    gl = "US"
                };

            var payload = new
            {
                videoId,
                context = new { client = clientObj },
                contentCheckOk = true,
                racyCheckOk = true
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("User-Agent", isIos ? IosUserAgent : VrUserAgent);
            req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");

            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        }
        catch
        {
            return null;
        }
    }

    private (BiliVideoInfo, List<BiliQualityOption>)? ParseInnerTubeResponses(
        string videoId,
        JsonElement? primary,
        JsonElement? secondary)
    {
        JsonElement? details = null;
        if (primary is { } p && p.TryGetProperty("videoDetails", out var pd)) details = pd;
        else if (secondary is { } s && s.TryGetProperty("videoDetails", out var sd)) details = sd;
        if (details is not { } det) return null;

        string title = det.TryGetProperty("title", out var tProp) ? (tProp.GetString() ?? videoId) : videoId;
        string author = det.TryGetProperty("author", out var aProp) ? (aProp.GetString() ?? "YouTube") : "YouTube";
        int lengthSeconds = det.TryGetProperty("lengthSeconds", out var lProp) && int.TryParse(lProp.GetString(), out int ls) ? ls : 0;
        string coverUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

        var rawFormats = new List<(JsonElement Fmt, string UserAgent)>();
        CollectFormats(primary, IosUserAgent, rawFormats);
        CollectFormats(secondary, VrUserAgent, rawFormats);

        if (rawFormats.Count == 0) return null;

        bool hasFfmpeg = Mp4BoxMuxer.FindFfmpegExecutable() is not null;
        var audioCandidates = new List<BiliDashStream>();
        var videoByTier = new Dictionary<int, (string Label, List<BiliDashStream> Candidates)>();
        var progressiveMp4 = new List<(int Qn, string Label, string Url)>();

        foreach (var (fmt, ua) in rawFormats)
        {
            if (!fmt.TryGetProperty("url", out var uProp) || uProp.GetString() is not { } streamUrl || string.IsNullOrEmpty(streamUrl))
                continue;
            if (!fmt.TryGetProperty("mimeType", out var mProp) || mProp.GetString() is not { } mimeType)
                continue;

            int itag = fmt.TryGetProperty("itag", out var iProp) ? iProp.GetInt32() : 0;
            int bitrate = fmt.TryGetProperty("bitrate", out var bProp) ? bProp.GetInt32()
                : (fmt.TryGetProperty("averageBitrate", out var abProp) ? abProp.GetInt32() : 0);
            long? contentLength = fmt.TryGetProperty("contentLength", out var clProp) && long.TryParse(clProp.GetString(), out long cl) ? cl : null;
            bool isMp4 = mimeType.Contains("mp4", StringComparison.OrdinalIgnoreCase);

            if (mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                if (isMp4 || hasFfmpeg)
                {
                    int codecid = isMp4 ? 7 : 13;
                    audioCandidates.Add(new BiliDashStream(
                        itag,
                        streamUrl,
                        [],
                        mimeType,
                        bitrate + (isMp4 ? 1_000_000 : 0),
                        codecid,
                        contentLength,
                        ua,
                        "https://www.youtube.com/"
                    ));
                }
            }
            else if (mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            {
                int height = fmt.TryGetProperty("height", out var hProp) ? hProp.GetInt32() : 0;
                int fps = fmt.TryGetProperty("fps", out var fProp) ? fProp.GetInt32() : 30;
                string qLabelRaw = fmt.TryGetProperty("qualityLabel", out var qlProp) ? (qlProp.GetString() ?? "") : "";
                bool isHdr = qLabelRaw.Contains("HDR", StringComparison.OrdinalIgnoreCase);

                bool isProgressive = mimeType.Contains("mp4a", StringComparison.OrdinalIgnoreCase);
                if (isProgressive && isMp4 && height > 0)
                {
                    var (pQn, pLabel) = MapYouTubeTier(height, fps, isHdr);
                    progressiveMp4.Add((pQn, pLabel, streamUrl));
                    continue;
                }

                if (height <= 0) continue;
                int codecid = isMp4 && mimeType.Contains("avc1", StringComparison.OrdinalIgnoreCase)
                    ? 7
                    : (isMp4 && (mimeType.Contains("hvc1", StringComparison.OrdinalIgnoreCase) || mimeType.Contains("hev1", StringComparison.OrdinalIgnoreCase))
                        ? 12
                        : 13);

                // Pure C# Mp4BoxMuxer handles ALL video/mp4 containers (AVC, HEVC, AV1) natively; only WebM needs ffmpeg
                if (!isMp4 && !hasFfmpeg) continue;

                var (qn, label) = MapYouTubeTier(height, fps, isHdr);
                var stream = new BiliDashStream(
                    qn,
                    streamUrl,
                    [],
                    mimeType,
                    bitrate,
                    codecid,
                    contentLength,
                    ua,
                    "https://www.youtube.com/"
                );

                if (!videoByTier.TryGetValue(qn, out var entry))
                {
                    entry = (label, []);
                    videoByTier[qn] = entry;
                }
                entry.Candidates.Add(stream);
            }
        }

        var bestAudio = audioCandidates.OrderByDescending(a => a.Bandwidth).FirstOrDefault();
        var options = new List<BiliQualityOption>();

        foreach (int qn in videoByTier.Keys.OrderByDescending(k => k))
        {
            var entry = videoByTier[qn];
            if (entry.Candidates.Count == 0) continue;
            var chosen = entry.Candidates
                .OrderBy(c => c.Codecid)
                .ThenByDescending(c => c.Bandwidth)
                .First();

            options.Add(new BiliQualityOption(
                $"yt-dash-{qn}",
                qn,
                entry.Label,
                chosen,
                bestAudio,
                null,
                false,
                false
            ));
        }

        if (options.Count == 0)
        {
            foreach (var prog in progressiveMp4.OrderByDescending(p => p.Qn))
            {
                options.Add(new BiliQualityOption(
                    $"yt-mp4-{prog.Qn}",
                    prog.Qn,
                    prog.Label,
                    null,
                    null,
                    prog.Url,
                    false,
                    false
                ));
            }
        }

        if (bestAudio is not null)
        {
            options.Add(new BiliQualityOption(
                "yt-audio",
                0,
                "仅音频",
                null,
                bestAudio,
                null,
                true,
                false
            ));
        }

        if (options.Count == 0) return null;

        var page = new BiliPage(1, 1, title, lengthSeconds);
        var info = new BiliVideoInfo(videoId, 0, title, coverUrl, author, lengthSeconds, [page], 0, VideoPlatform.YouTube);
        return (info, options);
    }

    private static void CollectFormats(JsonElement? root, string ua, List<(JsonElement, string)> target)
    {
        if (root is not { } r || !r.TryGetProperty("streamingData", out var sd)) return;
        if (sd.TryGetProperty("adaptiveFormats", out var af) && af.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in af.EnumerateArray()) target.Add((item, ua));
        }
        if (sd.TryGetProperty("formats", out var pf) && pf.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pf.EnumerateArray()) target.Add((item, ua));
        }
    }

    private static (int Qn, string Label) MapYouTubeTier(int height, int fps, bool isHdr)
    {
        if (height >= 4320) return (127, "8K");
        if (height >= 2160 && isHdr) return (125, "HDR");
        if (height >= 2160) return (120, "4K");
        if (height >= 1440) return (118, "2K");
        if (height >= 1080 && fps > 30) return (116, "1080P60");
        if (height >= 1080) return (80, "1080P");
        if (height >= 720 && fps > 30) return (74, "720P60");
        if (height >= 720) return (64, "720P");
        if (height >= 480) return (32, "480P");
        return (16, "360P");
    }

    private async Task<(BiliVideoInfo, List<BiliQualityOption>)?> ResolveWithYtDlpAsync(string videoId)
    {
        string? exe = FindExecutable("yt-dlp.exe");
        if (exe is null) return null;

        return await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo(exe, $"-J --no-playlist https://www.youtube.com/watch?v={videoId}")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using var proc = Process.Start(psi);
                if (proc is null) return null;
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(20000);
                if (proc.ExitCode != 0 || string.IsNullOrEmpty(output)) return null;

                using var doc = JsonDocument.Parse(output);
                var root = doc.RootElement;
                if (!root.TryGetProperty("formats", out var formatsArr) || formatsArr.ValueKind != JsonValueKind.Array)
                    return null;

                string title = root.TryGetProperty("title", out var t) ? (t.GetString() ?? videoId) : videoId;
                string uploader = root.TryGetProperty("uploader", out var u) ? (u.GetString() ?? "YouTube") : "YouTube";
                int dur = root.TryGetProperty("duration", out var d) && d.TryGetInt32(out int di) ? di : 0;

                var fakeAdaptive = new List<object>();
                foreach (var f in formatsArr.EnumerateArray())
                {
                    if (!f.TryGetProperty("url", out var uProp) || uProp.GetString() is not { } url) continue;
                    string ext = f.TryGetProperty("ext", out var eProp) ? (eProp.GetString() ?? "mp4") : "mp4";
                    string vcodec = f.TryGetProperty("vcodec", out var vcProp) ? (vcProp.GetString() ?? "none") : "none";
                    string acodec = f.TryGetProperty("acodec", out var acProp) ? (acProp.GetString() ?? "none") : "none";
                    int h = f.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out int hi) ? hi : 0;
                    int fps = f.TryGetProperty("fps", out var fProp) && fProp.TryGetDouble(out double fd) ? (int)fd : 30;
                    int bitrate = f.TryGetProperty("tbr", out var bProp) && bProp.TryGetDouble(out double bd) ? (int)(bd * 1000) : 0;

                    string mime;
                    if (vcodec != "none" && acodec == "none") mime = $"video/{ext}; codecs=\"{vcodec}\"";
                    else if (acodec != "none" && vcodec == "none") mime = $"audio/{ext}; codecs=\"{acodec}\"";
                    else continue;

                    fakeAdaptive.Add(new { url, mimeType = mime, height = h, fps, bitrate });
                }

                string wrappedJson = JsonSerializer.Serialize(new
                {
                    videoDetails = new { title, author = uploader, lengthSeconds = dur.ToString() },
                    streamingData = new { adaptiveFormats = fakeAdaptive }
                });
                using var wrappedDoc = JsonDocument.Parse(wrappedJson);
                return ParseInnerTubeResponses(videoId, wrappedDoc.RootElement, null);
            }
            catch
            {
                return null;
            }
        });
    }

    private static string? FindExecutable(string exeName)
    {
        string localPath = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(localPath)) return localPath;

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }
}
