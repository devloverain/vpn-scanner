using System;
using Microsoft.Win32;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.TestFramework;

namespace VpnScanner.Tests.E2E.Tier1;

public sealed class Test_F5_SystemProxy
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [E2ETest("T1_F5_01", 1, "F5", "Capture current Windows system proxy settings before modification", "ORIGINAL_REQUEST §R2")]
    public void Test_CaptureCurrentProxySettings()
    {
        var manager = new WindowsSystemProxyManager();
        var backup = manager.CaptureCurrentSettings();

        Assert.NotNull(backup);
        Assert.True(backup.HasCaptured);
        Assert.InRange(backup.ProxyEnable, 0, 1, "ProxyEnable must be 0 or 1.");
    }

    [E2ETest("T1_F5_02", 1, "F5", "Apply local proxy address to Windows system proxy", "ORIGINAL_REQUEST §R2")]
    public void Test_ApplySystemProxy()
    {
        var manager = new WindowsSystemProxyManager();
        var original = manager.CaptureCurrentSettings();

        try
        {
            manager.ApplyProxy("127.0.0.1:2080");

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            Assert.NotNull(key);
            var enabled = (int)(key!.GetValue("ProxyEnable", 0) ?? 0);
            var server = key.GetValue("ProxyServer") as string;

            Assert.Equal(1, enabled, "ProxyEnable should be 1 after application.");
            Assert.Equal("127.0.0.1:2080", server, "ProxyServer should match applied endpoint.");
        }
        finally
        {
            manager.ClearAndRestoreProxy();
        }
    }

    [E2ETest("T1_F5_03", 1, "F5", "Verify active proxy settings reflect in Windows Registry", "PROJECT §F5")]
    public void Test_VerifyActiveProxyRegistryKeys()
    {
        var manager = new WindowsSystemProxyManager();
        try
        {
            manager.ApplyProxy("127.0.0.1:10808");
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            Assert.NotNull(key);

            var server = key!.GetValue("ProxyServer") as string;
            Assert.Equal("127.0.0.1:10808", server);
        }
        finally
        {
            manager.ClearAndRestoreProxy();
        }
    }

    [E2ETest("T1_F5_04", 1, "F5", "Restore original system proxy settings with 100% fidelity", "ORIGINAL_REQUEST §R2")]
    public void Test_RestoreOriginalProxySettingsFidelity()
    {
        var manager = new WindowsSystemProxyManager();
        var original = manager.CaptureCurrentSettings();

        // Apply new proxy
        manager.ApplyProxy("127.0.0.1:9999");

        // Clear and restore
        manager.ClearAndRestoreProxy();

        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
        Assert.NotNull(key);

        var restoredEnabled = (int)(key!.GetValue("ProxyEnable", 0) ?? 0);
        var restoredServer = key.GetValue("ProxyServer") as string;
        var restoredPac = key.GetValue("AutoConfigURL") as string;

        Assert.Equal(original.ProxyEnable, restoredEnabled, "Restored ProxyEnable must match original.");
        Assert.Equal(original.ProxyServer, restoredServer, "Restored ProxyServer must match original.");
        Assert.Equal(original.AutoConfigUrl, restoredPac, "Restored AutoConfigURL must match original.");
    }

    [E2ETest("T1_F5_05", 1, "F5", "Broadcast WinINet change notification without exception", "PROJECT §F5")]
    public void Test_BroadcastWinInetChangeNotification()
    {
        // Must execute cleanly without unhandled Win32 exceptions
        WindowsSystemProxyManager.AnnounceSettingsChanged();
        Assert.True(true, "WinINet change announcement executed without error.");
    }
}
