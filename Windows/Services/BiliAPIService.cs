using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Bssist.Models;

namespace Bssist.Services;

public sealed record QrLoginSession(string Url, string QrcodeKey);
public sealed record BiliAccountInfo(string Uname, bool IsVip);

public enum QrPollState
{
    Waiting,
    Scanned,
    Expired,
    Success
}

public sealed record QrPollResult(QrPollState State, string? Cookie = null);

public sealed class BiliAPIService
{
    public static BiliAPIService Shared { get; } = new();
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(18)
    };

    private static readonly Dictionary<int, string> QualityLabels = new()
    {
        [127] = "8K",
        [126] = "杜比视界",
        [125] = "HDR",
        [120] = "4K",
        [116] = "1080P60",
        [112] = "1080P+",
        [80] = "1080P",
        [74] = "720P60",
        [64] = "720P",
        [32] = "480P",
        [16] = "360P"
    };

    private string? _cachedBuvid3;
    private string? _cachedBuvid4;

    public async Task<string> BuildCookieHeaderAsync(string? sessdata)
    {
        await EnsureBuvidAsync();

        var parts = new List<string>
        {
            "CURRENT_FNVAL=4048",
            "CURRENT_QUALITY=127"
        };

        if (!string.IsNullOrEmpty(_cachedBuvid3))
            parts.Add($"buvid3={_cachedBuvid3}");
        if (!string.IsNullOrEmpty(_cachedBuvid4))
            parts.Add($"buvid4={_cachedBuvid4}");

        string trimmed = sessdata?.Trim() ?? "";
        if (!string.IsNullOrEmpty(trimmed))
        {
            if (trimmed.Contains("SESSDATA="))
            {
                parts.Add(trimmed);
            }
            else
            {
                string encoded = trimmed.Replace(",", "%2C");
                parts.Add($"SESSDATA={encoded}");
            }
        }

        return string.Join("; ", parts);
    }

    private async Task EnsureBuvidAsync()
    {
        if (!string.IsNullOrEmpty(_cachedBuvid3)) return;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/frontend/finger/spi");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com");

            using var resp = await _http.SendAsync(req);
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            if (doc.RootElement.TryGetProperty("data", out var d))
            {
                _cachedBuvid3 = d.TryGetProperty("b_3", out var b3) ? b3.GetString() : null;
                _cachedBuvid4 = d.TryGetProperty("b_4", out var b4) ? b4.GetString() : null;
            }
        }
        catch
        {
            // Fallback
        }

        if (string.IsNullOrEmpty(_cachedBuvid3))
        {
            _cachedBuvid3 = $"{Guid.NewGuid():D}infoc";
        }
    }

    public async Task<BiliVideoInfo> ResolveVideoInfoAsync(string rawInput, string? sessdata)
    {
        string working = rawInput.Trim();
        if (string.IsNullOrEmpty(working))
            throw new InvalidOperationException("无效的视频链接或 BV 号");

        var shortMatch = Regex.Match(working, @"https?://b23\.tv/[A-Za-z0-9_-]+");
        if (shortMatch.Success)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, shortMatch.Value);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                if (resp.RequestMessage?.RequestUri is not null)
                {
                    working = resp.RequestMessage.RequestUri.ToString();
                }
            }
            catch
            {
                // Ignore redirect failure and try matching directly
            }
        }

        int pageNumber = 1;
        var pMatch = Regex.Match(working, @"[?&]p=(\d+)");
        if (pMatch.Success && int.TryParse(pMatch.Groups[1].Value, out int parsedP) && parsedP >= 1)
        {
            pageNumber = parsedP;
        }

        var bvMatch = Regex.Match(working, @"BV[0-9A-Za-z]{10}", RegexOptions.IgnoreCase);
        if (bvMatch.Success)
        {
            string bvid = "BV" + bvMatch.Value[2..];
            return await FetchVideoInfoAsync($"bvid={Uri.EscapeDataString(bvid)}", pageNumber, sessdata);
        }

        var avMatch = Regex.Match(working, @"(?:av|aid=)(\d+)", RegexOptions.IgnoreCase);
        if (avMatch.Success)
        {
            return await FetchVideoInfoAsync($"aid={avMatch.Groups[1].Value}", pageNumber, sessdata);
        }

        throw new InvalidOperationException("无效的视频链接或 BV 号");
    }

    private async Task<BiliVideoInfo> FetchVideoInfoAsync(string queryParam, int pageNumber, string? sessdata)
    {
        string url = $"https://api.bilibili.com/x/web-interface/view?{queryParam}";
        string cookieHeader = await BuildCookieHeaderAsync(sessdata);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

        using var resp = await _http.SendAsync(req);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var root = doc.RootElement;

        int code = root.TryGetProperty("code", out var cProp) ? cProp.GetInt32() : -1;
        if (code != 0 || !root.TryGetProperty("data", out var dataObj))
        {
            string msg = root.TryGetProperty("message", out var mProp) ? (mProp.GetString() ?? "未找到该视频") : "未找到该视频";
            throw new InvalidOperationException(msg);
        }

        string bvid = dataObj.TryGetProperty("bvid", out var bvProp) ? (bvProp.GetString() ?? "") : "";
        long aid = dataObj.TryGetProperty("aid", out var aidProp) ? aidProp.GetInt64() : 0;
        string title = dataObj.TryGetProperty("title", out var tProp) ? (tProp.GetString() ?? bvid) : bvid;
        string? pic = dataObj.TryGetProperty("pic", out var picProp) ? picProp.GetString()?.Replace("http://", "https://") : null;
        int duration = dataObj.TryGetProperty("duration", out var durProp) ? durProp.GetInt32() : 0;

        string ownerName = "";
        if (dataObj.TryGetProperty("owner", out var ownerObj) && ownerObj.TryGetProperty("name", out var nameProp))
        {
            ownerName = nameProp.GetString() ?? "";
        }

        var pages = new List<BiliPage>();
        if (dataObj.TryGetProperty("pages", out var pagesArr) && pagesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pagesArr.EnumerateArray())
            {
                if (item.TryGetProperty("cid", out var cidProp))
                {
                    int cid = cidProp.GetInt32();
                    int page = item.TryGetProperty("page", out var pgProp) ? pgProp.GetInt32() : 1;
                    string part = item.TryGetProperty("part", out var ptProp) ? (ptProp.GetString() ?? $"第{page}集") : $"第{page}集";
                    int pDur = item.TryGetProperty("duration", out var dProp) ? dProp.GetInt32() : duration;
                    pages.Add(new BiliPage(cid, page, part, pDur));
                }
            }
        }

        if (pages.Count == 0 && dataObj.TryGetProperty("cid", out var singleCid))
        {
            pages.Add(new BiliPage(singleCid.GetInt32(), 1, title, duration));
        }

        int defaultIdx = Math.Clamp(pageNumber - 1, 0, Math.Max(0, pages.Count - 1));
        return new BiliVideoInfo(bvid, aid, title, pic, ownerName, duration, pages, defaultIdx, VideoPlatform.Bilibili);
    }

    public async Task<List<BiliQualityOption>> FetchQualityOptionsAsync(string bvid, int cid, string? sessdata)
    {
        string cookieHeader = await BuildCookieHeaderAsync(sessdata);
        bool isGuest = string.IsNullOrWhiteSpace(sessdata);

        var rawParams = new Dictionary<string, string>
        {
            ["bvid"] = bvid,
            ["cid"] = cid.ToString(),
            ["qn"] = "127",
            ["fnver"] = "0",
            ["fnval"] = "4048",
            ["fourk"] = "1",
            ["voice_balance"] = "1",
            ["gaia_source"] = "pre-load",
            ["isGaiaAvoided"] = "true",
            ["web_location"] = "1315873"
        };

        if (isGuest)
        {
            rawParams["try_look"] = "1";
        }

        var signed = await WbiSigner.Shared.SignAsync(rawParams, cookieHeader, _http);
        string query = string.Join("&", signed.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        string url = $"https://api.bilibili.com/x/player/wbi/playurl?{query}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", $"https://www.bilibili.com/video/{bvid}");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

        using var resp = await _http.SendAsync(req);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var root = doc.RootElement;

        int code = root.TryGetProperty("code", out var cProp) ? cProp.GetInt32() : -1;
        if (code != 0 || !root.TryGetProperty("data", out var dataObj))
        {
            string msg = root.TryGetProperty("message", out var mProp) ? (mProp.GetString() ?? "无法获取视频流") : "无法获取视频流";
            throw new InvalidOperationException(msg);
        }

        var supportedQns = new List<int>();
        if (dataObj.TryGetProperty("support_formats", out var sfArr) && sfArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var fmt in sfArr.EnumerateArray())
            {
                if (fmt.TryGetProperty("quality", out var qProp))
                {
                    int q = qProp.GetInt32();
                    if (!supportedQns.Contains(q)) supportedQns.Add(q);
                }
            }
        }

        var options = new List<BiliQualityOption>();
        var unlockedQns = new HashSet<int>();

        if (dataObj.TryGetProperty("dash", out var dashObj) && dashObj.ValueKind == JsonValueKind.Object)
        {
            var bestAudio = ParseBestAudioStream(dashObj);
            var groupedByQn = new Dictionary<int, List<BiliDashStream>>();

            if (dashObj.TryGetProperty("video", out var vArr) && vArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in vArr.EnumerateArray())
                {
                    var stream = ParseDashItem(v);
                    if (stream is null) continue;
                    if (!groupedByQn.TryGetValue(stream.Id, out var list))
                    {
                        list = [];
                        groupedByQn[stream.Id] = list;
                    }
                    list.Add(stream);
                }
            }

            var allQns = supportedQns.Union(groupedByQn.Keys).OrderByDescending(q => q);
            foreach (int qn in allQns)
            {
                string label = QualityLabels.GetValueOrDefault(qn, $"{qn}P");
                if (groupedByQn.TryGetValue(qn, out var candidates) && candidates.Count > 0)
                {
                    var chosen = candidates
                        .OrderBy(s => CodecPriority(s.Codecid))
                        .ThenByDescending(s => s.Bandwidth)
                        .First();

                    unlockedQns.Add(qn);
                    options.Add(new BiliQualityOption(
                        $"dash-{qn}",
                        qn,
                        label,
                        chosen,
                        bestAudio,
                        null,
                        false,
                        false
                    ));
                }
                else if (isGuest)
                {
                    options.Add(new BiliQualityOption(
                        $"locked-{qn}",
                        qn,
                        label,
                        null,
                        null,
                        null,
                        false,
                        true
                    ));
                }
            }

            if (bestAudio is not null)
            {
                options.Add(new BiliQualityOption(
                    "audio-only",
                    0,
                    "仅音频",
                    null,
                    bestAudio,
                    null,
                    true,
                    false
                ));
            }
        }

        if (unlockedQns.Count == 0 &&
            dataObj.TryGetProperty("durl", out var durls) &&
            durls.ValueKind == JsonValueKind.Array &&
            durls.GetArrayLength() > 0)
        {
            var first = durls[0];
            if (first.TryGetProperty("url", out var uProp) && uProp.GetString() is { } mp4Url)
            {
                int qn = dataObj.TryGetProperty("quality", out var qProp) ? qProp.GetInt32() : 64;
                string label = QualityLabels.GetValueOrDefault(qn, "高清");
                options.Add(new BiliQualityOption($"mp4-{qn}", qn, label, null, null, mp4Url, false, false));
            }
        }

        if (options.Count == 0)
            throw new InvalidOperationException("无可用视频流");

        return options;
    }

    private static int CodecPriority(int codecid) => codecid switch
    {
        7 => 0,  // AVC / H.264
        12 => 1, // HEVC / H.265
        _ => 2   // AV1
    };

    private static BiliDashStream? ParseBestAudioStream(JsonElement dashObj)
    {
        var candidates = new List<BiliDashStream>();

        if (dashObj.TryGetProperty("dolby", out var dolbyObj) &&
            dolbyObj.ValueKind == JsonValueKind.Object &&
            dolbyObj.TryGetProperty("audio", out var dolbyArr) &&
            dolbyArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in dolbyArr.EnumerateArray())
                if (ParseDashItem(a) is { } s) candidates.Add(s);
        }

        if (dashObj.TryGetProperty("flac", out var flacObj) &&
            flacObj.ValueKind == JsonValueKind.Object &&
            flacObj.TryGetProperty("audio", out var flacAudio) &&
            flacAudio.ValueKind == JsonValueKind.Object)
        {
            if (ParseDashItem(flacAudio) is { } s) candidates.Add(s);
        }

        if (dashObj.TryGetProperty("audio", out var audioArr) &&
            audioArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in audioArr.EnumerateArray())
                if (ParseDashItem(a) is { } s) candidates.Add(s);
        }

        return candidates.OrderByDescending(s => s.Bandwidth).FirstOrDefault();
    }

    private static BiliDashStream? ParseDashItem(JsonElement dict)
    {
        if (!dict.TryGetProperty("id", out var idProp)) return null;
        int id = idProp.GetInt32();

        string? baseUrl = null;
        if (dict.TryGetProperty("baseUrl", out var bu1)) baseUrl = bu1.GetString();
        else if (dict.TryGetProperty("base_url", out var bu2)) baseUrl = bu2.GetString();
        if (string.IsNullOrEmpty(baseUrl)) return null;

        var backups = new List<string>();
        JsonElement backupArr = default;
        if (dict.TryGetProperty("backupUrl", out var bk1) && bk1.ValueKind == JsonValueKind.Array) backupArr = bk1;
        else if (dict.TryGetProperty("backup_url", out var bk2) && bk2.ValueKind == JsonValueKind.Array) backupArr = bk2;

        if (backupArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in backupArr.EnumerateArray())
            {
                if (item.GetString() is { } s && !string.IsNullOrEmpty(s))
                    backups.Add(s);
            }
        }

        string codecs = dict.TryGetProperty("codecs", out var cProp) ? (cProp.GetString() ?? "") : "";
        int bandwidth = dict.TryGetProperty("bandwidth", out var bwProp) ? bwProp.GetInt32() : 0;
        int codecid = dict.TryGetProperty("codecid", out var cidProp) ? cidProp.GetInt32() : 7;

        return new BiliDashStream(id, baseUrl, backups, codecs, bandwidth, codecid);
    }

    public async Task<BiliAccountInfo?> FetchAccountInfoAsync(string? sessdata)
    {
        if (string.IsNullOrWhiteSpace(sessdata)) return null;

        try
        {
            string cookieHeader = await BuildCookieHeaderAsync(sessdata);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/web-interface/nav");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

            using var resp = await _http.SendAsync(req);
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            if (!doc.RootElement.TryGetProperty("data", out var d)) return null;
            bool isLogin = d.TryGetProperty("isLogin", out var lProp) && lProp.GetBoolean();
            if (!isLogin) return null;

            string uname = d.TryGetProperty("uname", out var uProp) ? (uProp.GetString() ?? "哔哩哔哩用户") : "哔哩哔哩用户";
            bool isVip = d.TryGetProperty("vipStatus", out var vProp) && vProp.GetInt32() == 1;
            return new BiliAccountInfo(uname, isVip);
        }
        catch
        {
            return null;
        }
    }

    public async Task<QrLoginSession> GenerateQrCodeAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://passport.bilibili.com/x/passport-login/web/qrcode/generate");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var resp = await _http.SendAsync(req);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var data = doc.RootElement.GetProperty("data");
        return new QrLoginSession(
            data.GetProperty("url").GetString() ?? "",
            data.GetProperty("qrcode_key").GetString() ?? ""
        );
    }

    public async Task<QrPollResult> PollQrCodeAsync(string qrcodeKey)
    {
        string url = $"https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key={Uri.EscapeDataString(qrcodeKey)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        using var resp = await _http.SendAsync(req);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        if (!doc.RootElement.TryGetProperty("data", out var dataObj) ||
            !dataObj.TryGetProperty("code", out var codeProp))
        {
            return new QrPollResult(QrPollState.Waiting);
        }

        int code = codeProp.GetInt32();
        if (code == 0)
        {
            WbiSigner.Shared.InvalidateCache();
            if (dataObj.TryGetProperty("url", out var urlProp) && urlProp.GetString() is { } redirectUrl)
            {
                int qIdx = redirectUrl.IndexOf('?');
                if (qIdx >= 0)
                {
                    string rawQuery = redirectUrl[(qIdx + 1)..];
                    string[] keepKeys = ["SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid"];
                    var cookiePairs = new List<string>();
                    foreach (string pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = pair.Split('=', 2);
                        if (kv.Length == 2 && keepKeys.Contains(kv[0]))
                        {
                            cookiePairs.Add($"{kv[0]}={kv[1]}");
                        }
                    }
                    if (cookiePairs.Count > 0)
                    {
                        return new QrPollResult(QrPollState.Success, string.Join("; ", cookiePairs));
                    }
                }
            }
            return new QrPollResult(QrPollState.Waiting);
        }

        return code switch
        {
            86090 => new QrPollResult(QrPollState.Scanned),
            86038 => new QrPollResult(QrPollState.Expired),
            _ => new QrPollResult(QrPollState.Waiting)
        };
    }
}
