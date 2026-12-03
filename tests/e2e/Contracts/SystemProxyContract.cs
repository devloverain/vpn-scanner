using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace VpnScanner.Tests.E2E.Contracts;

public sealed class ProxySettingsBackup
{
    public int ProxyEnable { get; set; }
    public string? ProxyServer { get; set; }
    public string? AutoConfigUrl { get; set; }
    public string? ProxyOverride { get; set; }
    public bool HasCaptured { get; set; }
}

public sealed class WindowsSystemProxyManager
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;

    private readonly ProxySettingsBackup _backup = new();
    private readonly object _lock = new();

    public ProxySettingsBackup CurrentBackup => _backup;

    public ProxySettingsBackup CaptureCurrentSettings()
    {
        lock (_lock)
        {
            var result = new ProxySettingsBackup();
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            if (key != null)
            {
                result.ProxyEnable = (int)(key.GetValue("ProxyEnable", 0) ?? 0);
                result.ProxyServer = key.GetValue("ProxyServer") as string;
                result.AutoConfigUrl = key.GetValue("AutoConfigURL") as string;
                result.ProxyOverride = key.GetValue("ProxyOverride") as string;
                result.HasCaptured = true;
            }
            return result;
        }
    }

    public void ApplyProxy(string proxyServer)
    {
        if (string.IsNullOrWhiteSpace(proxyServer))
            throw new ArgumentException("Proxy server cannot be empty", nameof(proxyServer));

        if (!proxyServer.Contains(':'))
            throw new ArgumentException("Proxy server must contain host and port (e.g. 127.0.0.1:2080)", nameof(proxyServer));

        lock (_lock)
        {
            // Only capture original backup if not yet captured
            if (!_backup.HasCaptured)
            {
                var cur = CaptureCurrentSettings();
                _backup.ProxyEnable = cur.ProxyEnable;
                _backup.ProxyServer = cur.ProxyServer;
                _backup.AutoConfigUrl = cur.AutoConfigUrl;
                _backup.ProxyOverride = cur.ProxyOverride;
                _backup.HasCaptured = true;
            }

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true);
            if (key != null)
            {
                key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", proxyServer, RegistryValueKind.String);
            }

            AnnounceSettingsChanged();
        }
    }

    public void ClearAndRestoreProxy()
    {
        lock (_lock)
        {
            if (!_backup.HasCaptured)
            {
                // Nothing captured, just ensure proxy is disabled
                using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true);
                key?.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                AnnounceSettingsChanged();
                return;
            }

            using var restoreKey = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true);
            if (restoreKey != null)
            {
                restoreKey.SetValue("ProxyEnable", _backup.ProxyEnable, RegistryValueKind.DWord);

                if (_backup.ProxyServer != null)
                    restoreKey.SetValue("ProxyServer", _backup.ProxyServer, RegistryValueKind.String);
                else
                    restoreKey.DeleteValue("ProxyServer", false);

                if (_backup.AutoConfigUrl != null)
                    restoreKey.SetValue("AutoConfigURL", _backup.AutoConfigUrl, RegistryValueKind.String);

                if (_backup.ProxyOverride != null)
                    restoreKey.SetValue("ProxyOverride", _backup.ProxyOverride, RegistryValueKind.String);
            }

            _backup.HasCaptured = false;
            AnnounceSettingsChanged();
        }
    }

    public static void AnnounceSettingsChanged()
    {
        try
        {
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }
        catch { }
    }
}
