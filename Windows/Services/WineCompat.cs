using System;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace Bssist.Services;

public static class WineCompat
{
    public static bool IsRunningUnderWine { get; } = DetectWine();

    private static SynchronizationContext? _uiSyncContext;

    public static void RegisterUiContext(SynchronizationContext? ctx)
    {
        _uiSyncContext = ctx;
    }

    public static void PostToUi(Action action)
    {
        var ctx = _uiSyncContext;
        if (ctx is not null)
        {
            ctx.Post(_ =>
            {
                try { action(); } catch { }
            }, null);
        }
        else
        {
            try { action(); } catch { }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetModuleHandleA(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    // Direct Win32 Clipboard APIs (bypasses Wine OLE IDataObject TYMED_NULL bug)
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    private const uint CF_UNICODETEXT = 13;

    public static string? TryReadClipboardText()
    {
        // Try direct Win32 CF_UNICODETEXT first (100% reliable in CrossOver / Wine & native Windows)
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                    break;

                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        IntPtr handle = GetClipboardData(CF_UNICODETEXT);
                        if (handle != IntPtr.Zero)
                        {
                            IntPtr locked = GlobalLock(handle);
                            if (locked != IntPtr.Zero)
                            {
                                try
                                {
                                    string? text = Marshal.PtrToStringUni(locked);
                                    if (!string.IsNullOrEmpty(text))
                                        return text;
                                }
                                finally
                                {
                                    GlobalUnlock(handle);
                                }
                            }
                        }
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
            }
            catch
            {
                // Retry briefly if clipboard is momentarily locked
            }
            Thread.Sleep(15);
        }

        try
        {
            if (System.Windows.Forms.Clipboard.ContainsText())
                return System.Windows.Forms.Clipboard.GetText();
        }
        catch
        {
            // Ignore
        }

        return null;
    }

    private static bool DetectWine()
    {
        try
        {
            IntPtr ntdll = GetModuleHandleA("ntdll.dll");
            if (ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero)
            {
                return true;
            }
        }
        catch
        {
            // Ignore
        }

        return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WINEPREFIX")) ||
               !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CX_BOTTLE"));
    }

    public static HttpClient CreateHttpClient(TimeSpan timeout, int maxConnections = 32, bool allowRedirect = true, bool autoDecompress = true)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowRedirect,
            UseCookies = false,
            MaxConnectionsPerServer = maxConnections,
            EnableMultipleHttp2Connections = !IsRunningUnderWine,
            AutomaticDecompression = autoDecompress ? DecompressionMethods.All : DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };

        if (IsRunningUnderWine)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            };
        }

        var client = new HttpClient(handler)
        {
            Timeout = timeout
        };

        if (IsRunningUnderWine)
        {
            client.DefaultRequestVersion = HttpVersion.Version11;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }

        return client;
    }
}

public static class JsonSafeExtensions
{
    public static long GetInt64Safe(this JsonElement obj, string propName, long defaultValue = 0)
    {
        if (!obj.TryGetProperty(propName, out var p)) return defaultValue;
        return p.ValueKind switch
        {
            JsonValueKind.Number => p.TryGetInt64(out long l) ? l : (p.TryGetDouble(out double d) ? (long)d : defaultValue),
            JsonValueKind.String => long.TryParse(p.GetString(), out long sl) ? sl : (double.TryParse(p.GetString(), out double sd) ? (long)sd : defaultValue),
            _ => defaultValue
        };
    }

    public static int GetInt32Safe(this JsonElement obj, string propName, int defaultValue = 0)
    {
        long val = obj.GetInt64Safe(propName, defaultValue);
        if (val > int.MaxValue) return int.MaxValue;
        if (val < int.MinValue) return int.MinValue;
        return (int)val;
    }

    public static string? GetStringSafe(this JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    public static bool GetBoolSafe(this JsonElement obj, string propName, bool defaultValue = false)
    {
        if (!obj.TryGetProperty(propName, out var p)) return defaultValue;
        return p.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => p.GetInt64SafeValue() != 0,
            JsonValueKind.String => bool.TryParse(p.GetString(), out bool b) ? b : defaultValue,
            _ => defaultValue
        };
    }

    private static long GetInt64SafeValue(this JsonElement p) =>
        p.TryGetInt64(out long l) ? l : 0;
}
