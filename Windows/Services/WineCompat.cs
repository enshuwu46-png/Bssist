using System;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Runtime.InteropServices;

namespace Bssist.Services;

public static class WineCompat
{
    public static bool IsRunningUnderWine { get; } = DetectWine();

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetModuleHandleA(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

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
            // CrossOver / Wine bottles often have incomplete root CA chains or Schannel ALPN quirks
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
