using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace VpnScanner.Core;

internal static class WindowsProxyReadback
{
    [StructLayout(LayoutKind.Sequential)]
    private struct InternetExplorerProxyConfig
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool AutoDetect;
        public IntPtr AutoConfigUrl;
        public IntPtr Proxy;
        public IntPtr ProxyBypass;
    }

    [DllImport("winhttp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(out InternetExplorerProxyConfig config);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr pointer);

    public static IWebProxy RequireManualProxy(int expectedPort)
    {
        if (!WinHttpGetIEProxyConfigForCurrentUser(out var config))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not read the proxy for the active connection.");

        try
        {
            var proxy = Marshal.PtrToStringUni(config.Proxy);
            var bypass = (Marshal.PtrToStringUni(config.ProxyBypass) ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var localBypass = SystemProxyManager.LocalProxyBypass.Split(';');
            if (config.AutoDetect || !string.IsNullOrEmpty(Marshal.PtrToStringUni(config.AutoConfigUrl)) ||
                !MatchesEndpoint(proxy, expectedPort) ||
                bypass.Any(entry => !localBypass.Contains(entry, StringComparer.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    "Windows did not select VPN Scanner's proxy. Check Settings > Network & internet > Proxy, or use TUN if another app or policy controls the proxy.");
            }

            return new WebProxy(new Uri($"http://127.0.0.1:{expectedPort}"));
        }
        finally
        {
            if (config.AutoConfigUrl != IntPtr.Zero) GlobalFree(config.AutoConfigUrl);
            if (config.Proxy != IntPtr.Zero) GlobalFree(config.Proxy);
            if (config.ProxyBypass != IntPtr.Zero) GlobalFree(config.ProxyBypass);
        }
    }

    private static bool MatchesEndpoint(string? proxy, int expectedPort)
    {
        var expected = $"127.0.0.1:{expectedPort}";
        if (string.Equals(proxy?.Trim(), expected, StringComparison.OrdinalIgnoreCase)) return true;

        var entries = (proxy ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return entries.Length == 2 &&
            entries.Contains($"http={expected}", StringComparer.OrdinalIgnoreCase) &&
            entries.Contains($"https={expected}", StringComparer.OrdinalIgnoreCase);
    }
}
