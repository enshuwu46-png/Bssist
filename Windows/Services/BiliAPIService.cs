using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Bssist.Models;

namespace Bssist.Services;

public sealed record QrLoginSession(string Url, string QrcodeKey);
public sealed record BiliAccountInfo(string Uname, bool IsVip);

public enum AccountCheckStatus
{
    LoggedIn,
    LoggedOut,
    NetworkError
}

public sealed record AccountCheckResult(AccountCheckStatus Status, BiliAccountInfo? Account = null);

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

    private readonly HttpClient _http = WineCompat.CreateHttpClient(TimeSpan.FromSeconds(18), maxConnections: 16, allowRedirect: true, autoDecompress: true);
    private readonly HttpClient _noRedirectHttp = WineCompat.CreateHttpClient(TimeSpan.FromSeconds(12), maxConnections: 8, allowRedirect: false, autoDecompress: true);

    private static readonly Dictionary<int, string> QualityLabels = new()
    {
        [127] = "8K",
        [126] = "杜比视界",
        [125] = "HDR",
        [120] = "4K",
        [118] = "2K",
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

    public static string SanitizeRawInput(string rawInput)
    {
        if (string.IsNullOrEmpty(rawInput)) return "";
        // Strip zero-width spaces, BOM, directional marks copied from WeChat / Bilibili app / browsers
        string cleaned = Regex.Replace(rawInput, @"[\u200B-\u200F\u202A-\u202E\u2060\uFEFF]", "")
            .Replace('\u00A0', ' ')
            .Trim();

        if (cleaned.Contains("https%3A%2F%2F", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Contains("http%3A%2F%2F", StringComparison.OrdinalIgnoreCase))
        {
            try { cleaned = Uri.UnescapeDataString(cleaned); } catch { }
        }
        return cleaned;
    }

    public static string NormalizeSessdataValue(string rawValue)
    {
        string v = rawValue.Trim();
        // Fix double-encoded %252C -> %2C (often present in Bilibili crossDomain redirect URLs)
        while (v.Contains("%252C", StringComparison.OrdinalIgnoreCase))
        {
            v = v.Replace("%252C", "%2C", StringComparison.OrdinalIgnoreCase);
        }
        v = v.Replace("%252A", "%2A", StringComparison.OrdinalIgnoreCase);
        // Ensure raw commas are percent-encoded as %2C so Cookie header stays valid
        v = v.Replace(",", "%2C");
        return v;
    }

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
            if (trimmed.Contains("SESSDATA=", StringComparison.Ordinal))
            {
                var normalizedPairs = new List<string>();
                foreach (string seg in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    string s = seg.Trim();
                    if (s.StartsWith("SESSDATA=", StringComparison.Ordinal))
                    {
                        string val = NormalizeSessdataValue(s["SESSDATA=".Length..]);
                        normalizedPairs.Add($"SESSDATA={val}");
                    }
                    else
                    {
                        normalizedPairs.Add(s);
                    }
                }
                parts.Add(string.Join("; ", normalizedPairs));
            }
            else
            {
                parts.Add($"SESSDATA={NormalizeSessdataValue(trimmed)}");
            }
        }

        return string.Join("; ", parts);
    }

    public void Prewarm(string? sessdata)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                string cookieHeader = await BuildCookieHeaderAsync(sessdata);
                await WbiSigner.Shared.PrewarmAsync(cookieHeader, _http);
            }
            catch { }
        });
    }

    private async Task EnsureBuvidAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(_cachedBuvid3)) return;
        if (!forceRefresh)
        {
            string? savedB3 = DownloadManager.LoadConfig("BiliBuvid3");
            if (!string.IsNullOrEmpty(savedB3))
            {
                _cachedBuvid3 = savedB3;
                _cachedBuvid4 = DownloadManager.LoadConfig("BiliBuvid4");
                return;
            }
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/frontend/finger/spi");
            ApplyStandardBiliHeaders(req, "https://www.bilibili.com/");

            using var resp = await _http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
                if (doc.RootElement.TryGetProperty("data", out var d))
                {
                    _cachedBuvid3 = d.TryGetProperty("b_3", out var b3) ? b3.GetString() : null;
                    _cachedBuvid4 = d.TryGetProperty("b_4", out var b4) ? b4.GetString() : null;
                    if (!string.IsNullOrEmpty(_cachedBuvid3))
                    {
                        DownloadManager.SaveConfig("BiliBuvid3", _cachedBuvid3);
                        DownloadManager.SaveConfig("BiliBuvid4", _cachedBuvid4);
                    }
                }
            }
        }
        catch
        {
            // Fallback below
        }

        if (string.IsNullOrEmpty(_cachedBuvid3))
        {
            _cachedBuvid3 = $"{Guid.NewGuid():D}infoc";
        }
    }

    private static void ApplyStandardBiliHeaders(HttpRequestMessage req, string referer, string? cookieHeader = null)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", referer);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        if (!string.IsNullOrEmpty(cookieHeader))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }
    }

    private async Task<JsonDocument> SendBiliJsonAsync(string url, string referer, string? sessdata)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt == 1)
            {
                await EnsureBuvidAsync(forceRefresh: true);
            }

            string cookieHeader = await BuildCookieHeaderAsync(sessdata);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyStandardBiliHeaders(req, referer, cookieHeader);

            using var resp = await _http.SendAsync(req);
            string body = await resp.Content.ReadAsStringAsync();

            if ((int)resp.StatusCode == 412)
            {
                if (attempt == 0) continue;
                throw new InvalidOperationException("触发哔哩哔哩风控 (412)，请扫码登录后重试");
            }

            if (!resp.IsSuccessStatusCode && string.IsNullOrWhiteSpace(body))
            {
                throw new InvalidOperationException($"哔哩哔哩接口请求失败 (HTTP {(int)resp.StatusCode})");
            }

            try
            {
                return JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                if (attempt == 0) continue;
                throw new InvalidOperationException($"哔哩哔哩返回非标准响应 (HTTP {(int)resp.StatusCode})，请稍后重试");
            }
        }

        throw new InvalidOperationException("无法连接到哔哩哔哩接口");
    }

    private async Task<string> ResolveShortLinkHopByHopAsync(string shortUrl)
    {
        string current = shortUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? shortUrl
            : $"https://{shortUrl}";

        for (int hop = 0; hop < 5; hop++)
        {
            if (ExtractBvid(current) is not null || ExtractBangumiId(current) is not null || ExtractAid(current) is not null)
                return current;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                using var resp = await _noRedirectHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);

                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    Uri nextUri = loc.IsAbsoluteUri ? loc : new Uri(new Uri(current), loc);
                    current = nextUri.ToString();
                    continue;
                }

                string html = await resp.Content.ReadAsStringAsync();
                if (ExtractBvid(html) is { } htmlBv)
                    return $"https://www.bilibili.com/video/{htmlBv}";
                break;
            }
            catch
            {
                break;
            }
        }
        return current;
    }

    public static string? ExtractBvid(string text)
    {
        // First match strict case-sensitive BV1 + 9 chars (all real Bilibili BV IDs start with BV1)
        var strict = Regex.Match(text, @"BV1[0-9A-Za-z]{9}");
        if (strict.Success) return strict.Value;

        // Fallback: boundary-guarded case-insensitive bv1... (prevents false matches inside hex tokens)
        var loose = Regex.Match(text, @"(?<![0-9A-Za-z])bv1[0-9A-Za-z]{9}(?![0-9A-Za-z])", RegexOptions.IgnoreCase);
        if (loose.Success) return "BV1" + loose.Value[3..];

        // Legacy rare non-BV1 format guarded by /video/ or bvid=
        var pathBv = Regex.Match(text, @"(?:/video/|bvid=)(BV[0-9A-Za-z]{10})", RegexOptions.IgnoreCase);
        if (pathBv.Success) return "BV" + pathBv.Groups[1].Value[2..];

        return null;
    }

    public static string? ExtractAid(string text)
    {
        var m = Regex.Match(text, @"(?<![A-Za-z0-9])(?:av|aid=)(\d+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static (string Kind, long Id)? ExtractBangumiId(string text)
    {
        var m = Regex.Match(text, @"(?:bangumi/play/|/play/)(ep|ss)(\d+)", RegexOptions.IgnoreCase);
        if (m.Success && long.TryParse(m.Groups[2].Value, out long id))
            return (m.Groups[1].Value.ToLowerInvariant(), id);

        var bare = Regex.Match(text, @"^(ep|ss)(\d+)$", RegexOptions.IgnoreCase);
        if (bare.Success && long.TryParse(bare.Groups[2].Value, out long bid))
            return (bare.Groups[1].Value.ToLowerInvariant(), bid);

        return null;
    }

    public async Task<BiliVideoInfo> ResolveVideoInfoAsync(string rawInput, string? sessdata)
    {
        string working = SanitizeRawInput(rawInput);
        if (string.IsNullOrEmpty(working))
            throw new InvalidOperationException("请输入哔哩哔哩或 YouTube 视频链接");

        // Expand b23.tv / bili2233.cn short URLs via direct Location header (fast & avoids web 412)
        var shortMatch = Regex.Match(working, @"(?:https?://)?(?:b23\.tv|bili2233\.cn)/[A-Za-z0-9_-]+", RegexOptions.IgnoreCase);
        if (shortMatch.Success && ExtractBvid(working) is null && ExtractBangumiId(working) is null)
        {
            string expanded = await ResolveShortLinkHopByHopAsync(shortMatch.Value);
            if (!string.IsNullOrEmpty(expanded))
            {
                working = expanded;
            }
        }

        int pageNumber = 1;
        var pMatch = Regex.Match(working, @"[?&]p=(\d+)");
        if (pMatch.Success && int.TryParse(pMatch.Groups[1].Value, out int parsedP) && parsedP >= 1)
        {
            pageNumber = parsedP;
        }

        if (ExtractBvid(working) is { } bvid)
        {
            return await FetchVideoInfoAsync($"bvid={Uri.EscapeDataString(bvid)}", pageNumber, sessdata);
        }

        if (ExtractBangumiId(working) is { } bgm)
        {
            return await FetchBangumiInfoAsync(bgm.Kind, bgm.Id, sessdata);
        }

        if (ExtractAid(working) is { } aid)
        {
            return await FetchVideoInfoAsync($"aid={aid}", pageNumber, sessdata);
        }

        throw new InvalidOperationException("未能识别该视频链接，请确认是否为哔哩哔哩或 YouTube 视频链接");
    }

    private async Task<BiliVideoInfo> FetchVideoInfoAsync(string queryParam, int pageNumber, string? sessdata)
    {
        string url = $"https://api.bilibili.com/x/web-interface/view?{queryParam}";
        using var doc = await SendBiliJsonAsync(url, "https://www.bilibili.com/", sessdata);
        var root = doc.RootElement;

        int code = root.GetInt32Safe("code", -1);
        if (code != 0 || !root.TryGetProperty("data", out var dataObj) || dataObj.ValueKind != JsonValueKind.Object)
        {
            string msg = root.GetStringSafe("message") ?? "未找到该视频";
            throw new InvalidOperationException(msg);
        }

        string bvid = dataObj.GetStringSafe("bvid") ?? "";
        long aid = dataObj.GetInt64Safe("aid", 0);
        string title = dataObj.GetStringSafe("title") ?? bvid;
        string? pic = dataObj.GetStringSafe("pic")?.Replace("http://", "https://");
        int duration = dataObj.GetInt32Safe("duration", 0);

        string ownerName = "";
        if (dataObj.TryGetProperty("owner", out var ownerObj) && ownerObj.ValueKind == JsonValueKind.Object)
        {
            ownerName = ownerObj.GetStringSafe("name") ?? "";
        }

        var pages = new List<BiliPage>();
        if (dataObj.TryGetProperty("pages", out var pagesArr) && pagesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pagesArr.EnumerateArray())
            {
                long cid = item.GetInt64Safe("cid", 0);
                if (cid > 0)
                {
                    int page = item.GetInt32Safe("page", 1);
                    string part = item.GetStringSafe("part") ?? $"第{page}集";
                    int pDur = item.GetInt32Safe("duration", duration);
                    pages.Add(new BiliPage(cid, page, part, pDur, null, bvid));
                }
            }
        }

        if (pages.Count == 0)
        {
            long singleCid = dataObj.GetInt64Safe("cid", 0);
            if (singleCid > 0)
            {
                pages.Add(new BiliPage(singleCid, 1, title, duration, null, bvid));
            }
        }

        if (pages.Count == 0)
            throw new InvalidOperationException("该视频未包含可解析的分集 (cid)");

        int defaultIdx = Math.Clamp(pageNumber - 1, 0, Math.Max(0, pages.Count - 1));
        return new BiliVideoInfo(bvid, aid, title, pic, ownerName, duration, pages, defaultIdx, VideoPlatform.Bilibili);
    }

    private async Task<BiliVideoInfo> FetchBangumiInfoAsync(string kind, long id, string? sessdata)
    {
        string param = kind == "ep" ? $"ep_id={id}" : $"season_id={id}";
        string url = $"https://api.bilibili.com/pgc/view/web/season?{param}";
        using var doc = await SendBiliJsonAsync(url, $"https://www.bilibili.com/bangumi/play/{kind}{id}", sessdata);
        var root = doc.RootElement;

        int code = root.GetInt32Safe("code", -1);
        if (code != 0 || !root.TryGetProperty("result", out var resObj) || resObj.ValueKind != JsonValueKind.Object)
        {
            string msg = root.GetStringSafe("message") ?? "未找到该番剧";
            throw new InvalidOperationException(msg);
        }

        string title = resObj.GetStringSafe("title") ?? $"{kind}{id}";
        string? cover = resObj.GetStringSafe("cover")?.Replace("http://", "https://");

        var pages = new List<BiliPage>();
        int defaultIdx = 0;
        string primaryBvid = $"{kind}{id}";
        long primaryAid = 0;

        if (resObj.TryGetProperty("episodes", out var epsArr) && epsArr.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var ep in epsArr.EnumerateArray())
            {
                long cid = ep.GetInt64Safe("cid", 0);
                if (cid <= 0) continue;
                long epId = ep.GetInt64Safe("id", 0);
                string epBvid = ep.GetStringSafe("bvid") ?? "";
                long epAid = ep.GetInt64Safe("aid", 0);
                string epTitle = ep.GetStringSafe("title") ?? $"{idx + 1}";
                string longTitle = ep.GetStringSafe("long_title") ?? "";
                string displayPart = string.IsNullOrEmpty(longTitle) ? epTitle : $"{epTitle} {longTitle}";
                int durMs = ep.GetInt32Safe("duration", 0);
                int durSec = durMs > 10000 ? durMs / 1000 : durMs;

                if (idx == 0)
                {
                    if (!string.IsNullOrEmpty(epBvid)) primaryBvid = epBvid;
                    primaryAid = epAid;
                }
                if (kind == "ep" && epId == id)
                {
                    defaultIdx = idx;
                    if (!string.IsNullOrEmpty(epBvid)) primaryBvid = epBvid;
                    primaryAid = epAid;
                }

                pages.Add(new BiliPage(cid, idx + 1, displayPart, durSec, epId > 0 ? epId : null, string.IsNullOrEmpty(epBvid) ? null : epBvid));
                idx++;
            }
        }

        if (pages.Count == 0)
            throw new InvalidOperationException("该番剧暂无可下载分集");

        int totalDur = pages[defaultIdx].Duration;
        return new BiliVideoInfo(primaryBvid, primaryAid, title, cover, "哔哩哔哩番剧", totalDur, pages, defaultIdx, VideoPlatform.Bilibili);
    }

    public async Task<List<BiliQualityOption>> FetchQualityOptionsAsync(string bvid, long cid, string? sessdata, long? epId = null)
    {
        string cookieHeader = await BuildCookieHeaderAsync(sessdata);
        bool isGuest = string.IsNullOrWhiteSpace(sessdata);

        if (epId is > 0)
        {
            string pgcUrl = $"https://api.bilibili.com/pgc/player/web/playurl?ep_id={epId.Value}&cid={cid}&qn=127&fnver=0&fnval=4048&fourk=1";
            try
            {
                using var pgcDoc = await SendBiliJsonAsync(pgcUrl, $"https://www.bilibili.com/bangumi/play/ep{epId.Value}", sessdata);
                var pgcRoot = pgcDoc.RootElement;
                if (pgcRoot.GetInt32Safe("code", -1) == 0 &&
                    pgcRoot.TryGetProperty("result", out var pgcResult) && pgcResult.ValueKind == JsonValueKind.Object)
                {
                    var pgcOpts = ParsePlayUrlData(pgcResult, isGuest);
                    if (pgcOpts.Count > 0) return pgcOpts;
                }
            }
            catch
            {
                // Fallback to standard WBI playurl if bvid exists
            }
        }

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
        string query = string.Join("&", signed.OrderBy(k => k.Key, StringComparer.Ordinal)
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        string url = $"https://api.bilibili.com/x/player/wbi/playurl?{query}";

        using var doc = await SendBiliJsonAsync(url, $"https://www.bilibili.com/video/{bvid}", sessdata);
        var root = doc.RootElement;

        int code = root.GetInt32Safe("code", -1);
        if (code != 0 || !root.TryGetProperty("data", out var dataObj) || dataObj.ValueKind != JsonValueKind.Object)
        {
            string msg = root.GetStringSafe("message") ?? "无法获取视频流";
            throw new InvalidOperationException(msg);
        }

        var options = ParsePlayUrlData(dataObj, isGuest);
        if (options.Count == 0)
            throw new InvalidOperationException("无可用视频流");

        return options;
    }

    private static List<BiliQualityOption> ParsePlayUrlData(JsonElement dataObj, bool isGuest)
    {
        var supportedQns = new List<int>();
        if (dataObj.TryGetProperty("support_formats", out var sfArr) && sfArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var fmt in sfArr.EnumerateArray())
            {
                int q = fmt.GetInt32Safe("quality", 0);
                if (q > 0 && !supportedQns.Contains(q)) supportedQns.Add(q);
            }
        }
        else if (dataObj.TryGetProperty("accept_quality", out var aqArr) && aqArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var qEl in aqArr.EnumerateArray())
            {
                if (qEl.ValueKind == JsonValueKind.Number && qEl.TryGetInt32(out int q) && q > 0 && !supportedQns.Contains(q))
                    supportedQns.Add(q);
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
            if (first.GetStringSafe("url") is { } mp4Url && !string.IsNullOrEmpty(mp4Url))
            {
                int qn = dataObj.GetInt32Safe("quality", 64);
                string label = QualityLabels.GetValueOrDefault(qn, "高清");
                options.Add(new BiliQualityOption($"mp4-{qn}", qn, label, null, null, mp4Url, false, false));
            }
        }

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
        int id = dict.GetInt32Safe("id", 0);
        if (id <= 0) return null;

        string? baseUrl = dict.GetStringSafe("baseUrl") ?? dict.GetStringSafe("base_url");
        if (string.IsNullOrEmpty(baseUrl)) return null;

        var backups = new List<string>();
        JsonElement backupArr = default;
        if (dict.TryGetProperty("backupUrl", out var bk1) && bk1.ValueKind == JsonValueKind.Array) backupArr = bk1;
        else if (dict.TryGetProperty("backup_url", out var bk2) && bk2.ValueKind == JsonValueKind.Array) backupArr = bk2;

        if (backupArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in backupArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s && !string.IsNullOrEmpty(s))
                    backups.Add(s);
            }
        }

        string codecs = dict.GetStringSafe("codecs") ?? "";
        long bandwidth = dict.GetInt64Safe("bandwidth", 0);
        int codecid = dict.GetInt32Safe("codecid", 7);

        return new BiliDashStream(id, baseUrl, backups, codecs, bandwidth, codecid);
    }

    public async Task<AccountCheckResult> CheckAccountInfoAsync(string? sessdata)
    {
        if (string.IsNullOrWhiteSpace(sessdata))
            return new AccountCheckResult(AccountCheckStatus.LoggedOut);

        try
        {
            string cookieHeader = await BuildCookieHeaderAsync(sessdata);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/web-interface/nav");
            ApplyStandardBiliHeaders(req, "https://www.bilibili.com/", cookieHeader);

            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return new AccountCheckResult(AccountCheckStatus.NetworkError);

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            if (!doc.RootElement.TryGetProperty("data", out var d))
                return new AccountCheckResult(AccountCheckStatus.NetworkError);

            WbiSigner.Shared.IngestNavData(d);
            bool isLogin = d.GetBoolSafe("isLogin", false);
            if (!isLogin)
                return new AccountCheckResult(AccountCheckStatus.LoggedOut);

            string uname = d.GetStringSafe("uname") ?? "哔哩哔哩用户";
            bool isVip = d.GetInt32Safe("vipStatus", 0) == 1;
            return new AccountCheckResult(AccountCheckStatus.LoggedIn, new BiliAccountInfo(uname, isVip));
        }
        catch
        {
            return new AccountCheckResult(AccountCheckStatus.NetworkError);
        }
    }

    public async Task<BiliAccountInfo?> FetchAccountInfoAsync(string? sessdata)
    {
        var res = await CheckAccountInfoAsync(sessdata);
        return res.Account;
    }

    public async Task<QrLoginSession> GenerateQrCodeAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://passport.bilibili.com/x/passport-login/web/qrcode/generate");
        ApplyStandardBiliHeaders(req, "https://passport.bilibili.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://passport.bilibili.com");

        using var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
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
        ApplyStandardBiliHeaders(req, "https://passport.bilibili.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://passport.bilibili.com");

        using var resp = await _http.SendAsync(req);
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        if (!doc.RootElement.TryGetProperty("data", out var dataObj) || dataObj.ValueKind != JsonValueKind.Object)
        {
            return new QrPollResult(QrPollState.Waiting);
        }

        int code = dataObj.GetInt32Safe("code", -1);
        if (code < 0) return new QrPollResult(QrPollState.Waiting);
        if (code == 0)
        {
            WbiSigner.Shared.InvalidateCache();
            string[] keepKeys = ["SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid"];
            var cookieMap = new Dictionary<string, string>(StringComparer.Ordinal);

            // 1. Primary source: canonical Set-Cookie response headers directly from passport.bilibili.com
            if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (string header in setCookies)
                {
                    string firstSeg = header.Split(';', 2)[0].Trim();
                    var kv = firstSeg.Split('=', 2);
                    if (kv.Length == 2 && keepKeys.Contains(kv[0]))
                    {
                        string val = kv[0] == "SESSDATA" ? NormalizeSessdataValue(kv[1]) : kv[1];
                        cookieMap[kv[0]] = val;
                    }
                }
            }

            // 2. Fallback / supplement: parse data.url query params with single-level URL-decoding
            // (prevents Go url.Values double-encoding %252C from invalidating SESSDATA!)
            if (dataObj.TryGetProperty("url", out var urlProp) && urlProp.GetString() is { } redirectUrl)
            {
                int qIdx = redirectUrl.IndexOf('?');
                if (qIdx >= 0)
                {
                    string rawQuery = redirectUrl[(qIdx + 1)..];
                    foreach (string pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = pair.Split('=', 2);
                        if (kv.Length == 2 && keepKeys.Contains(kv[0]) && !cookieMap.ContainsKey(kv[0]))
                        {
                            string decoded;
                            try { decoded = Uri.UnescapeDataString(kv[1]); } catch { decoded = kv[1]; }
                            cookieMap[kv[0]] = kv[0] == "SESSDATA" ? NormalizeSessdataValue(decoded) : decoded;
                        }
                    }
                }
            }

            if (cookieMap.ContainsKey("SESSDATA"))
            {
                string cookieStr = string.Join("; ", cookieMap.Select(kv => $"{kv.Key}={kv.Value}"));
                return new QrPollResult(QrPollState.Success, cookieStr);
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
