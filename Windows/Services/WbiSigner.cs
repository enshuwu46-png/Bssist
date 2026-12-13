using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Bssist.Services;

public sealed class WbiSigner
{
    public static WbiSigner Shared { get; } = new();

    private static readonly int[] MixinKeyEncTab =
    [
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
        27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
        37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
        22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52
    ];

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private string? _cachedMixinKey;
    private DateTime _lastFetchTime = DateTime.MinValue;

    public void InvalidateCache()
    {
        _cachedMixinKey = null;
        _lastFetchTime = DateTime.MinValue;
    }

    public async Task PrewarmAsync(string cookieHeader, HttpClient httpClient)
    {
        _ = await GetMixinKeyAsync(cookieHeader, httpClient);
    }

    public void IngestNavData(JsonElement dataObj)
    {
        try
        {
            if (!dataObj.TryGetProperty("wbi_img", out var wbiImg) || wbiImg.ValueKind != JsonValueKind.Object)
                return;
            string imgUrl = wbiImg.TryGetProperty("img_url", out var iProp) ? (iProp.GetString() ?? "") : "";
            string subUrl = wbiImg.TryGetProperty("sub_url", out var sProp) ? (sProp.GetString() ?? "") : "";
            if (string.IsNullOrEmpty(imgUrl) || string.IsNullOrEmpty(subUrl)) return;

            string imgKey = Path.GetFileNameWithoutExtension(new Uri(imgUrl).AbsolutePath);
            string subKey = Path.GetFileNameWithoutExtension(new Uri(subUrl).AbsolutePath);
            string rawKey = imgKey + subKey;
            if (rawKey.Length < 64) return;

            var sb = new StringBuilder(32);
            for (int i = 0; i < 32; i++)
                sb.Append(rawKey[MixinKeyEncTab[i]]);

            _cachedMixinKey = sb.ToString();
            _lastFetchTime = DateTime.UtcNow;
        }
        catch { }
    }

    public async Task<Dictionary<string, string>> SignAsync(
        Dictionary<string, string> parameters,
        string cookieHeader,
        HttpClient httpClient)
    {
        string? mixinKey = await GetMixinKeyAsync(cookieHeader, httpClient);
        if (string.IsNullOrEmpty(mixinKey))
        {
            return new Dictionary<string, string>(parameters);
        }

        var signed = new Dictionary<string, string>(parameters)
        {
            ["wts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()
        };

        var parts = signed.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(key =>
        {
            string rawVal = signed[key];
            string filtered = new string(rawVal.Where(c => !"!'()*".Contains(c)).ToArray());
            return $"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(filtered)}";
        });

        string query = string.Join("&", parts);
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(query + mixinKey));
        signed["w_rid"] = Convert.ToHexString(hash).ToLowerInvariant();
        return signed;
    }

    private async Task<string?> GetMixinKeyAsync(string cookieHeader, HttpClient httpClient)
    {
        if (!string.IsNullOrEmpty(_cachedMixinKey) &&
            (DateTime.UtcNow - _lastFetchTime).TotalMinutes < 30)
        {
            return _cachedMixinKey;
        }

        await _mutex.WaitAsync();
        try
        {
            if (!string.IsNullOrEmpty(_cachedMixinKey) &&
                (DateTime.UtcNow - _lastFetchTime).TotalMinutes < 30)
            {
                return _cachedMixinKey;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/web-interface/nav");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com");
            req.Headers.TryAddWithoutValidation("User-Agent", BiliAPIService.UserAgent);
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }

            using var resp = await httpClient.SendAsync(req);
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            if (!doc.RootElement.TryGetProperty("data", out var dataObj))
            {
                return null;
            }

            IngestNavData(dataObj);
            return _cachedMixinKey;
        }
        catch
        {
            return null;
        }
        finally
        {
            _mutex.Release();
        }
    }
}
