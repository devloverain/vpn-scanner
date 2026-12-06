using System;
using System.IO;
using Microsoft.Win32;
using VpnScanner.Core;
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

    [E2ETest("T1_F5_06", 1, "F5", "Recover stale proxy from persisted backup after simulated crash", "BUGFIX §ProxyRecovery")]
    public void Test_RecoverStaleProxyFromPersistedBackup()
    {
        var tempBackup = Path.Combine(Path.GetTempPath(), $"vpnscanner-proxy-test-{Guid.NewGuid():N}.json");
        var baseline = new SystemProxyManager(tempBackup).CaptureCurrentSettings();

        try
        {
            var crashedSession = new SystemProxyManager(tempBackup);
            crashedSession.ApplyProxy("127.0.0.1:45678");
            Assert.True(File.Exists(tempBackup), "Backup file must be persisted on disk while proxy is active.");

            var recoveredSession = new SystemProxyManager(tempBackup);
            var recovered = recoveredSession.RecoverStaleProxyIfNeeded();
            Assert.True(recovered, "Startup recovery should restore stale proxy from persisted backup.");
            Assert.False(File.Exists(tempBackup), "Persisted backup file should be deleted after recovery.");

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            Assert.NotNull(key);
            Assert.Equal(baseline.ProxyEnable, (int)(key!.GetValue("ProxyEnable", 0) ?? 0));
            Assert.Equal(baseline.ProxyServer, key.GetValue("ProxyServer") as string);
        }
        finally
        {
            if (File.Exists(tempBackup)) File.Delete(tempBackup);
            new SystemProxyManager(tempBackup).ClearAndRestoreProxy();
        }
    }

    [E2ETest("T1_F5_07", 1, "F5", "Recover orphaned dead loopback proxy when no backup file exists", "BUGFIX §ProxyRecovery")]
    public void Test_RecoverOrphanedDeadLoopbackProxyWithoutBackupFile()
    {
        var tempBackup = Path.Combine(Path.GetTempPath(), $"vpnscanner-proxy-nobackup-{Guid.NewGuid():N}.json");
        var mgr = new SystemProxyManager(tempBackup);
        var original = mgr.CaptureCurrentSettings();

        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true))
            {
                Assert.NotNull(key);
                key!.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", "127.0.0.1:45679", RegistryValueKind.String);
            }

            var recovered = mgr.RecoverStaleProxyIfNeeded();
            Assert.True(recovered, "Startup recovery should clear orphaned dead loopback proxy.");

            using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
            {
                Assert.NotNull(key);
                Assert.Equal(0, (int)(key!.GetValue("ProxyEnable", 0) ?? 0));
            }
        }
        finally
        {
            using var restoreKey = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true);
            if (restoreKey != null)
            {
                restoreKey.SetValue("ProxyEnable", original.ProxyEnable, RegistryValueKind.DWord);
                if (original.ProxyServer != null)
                    restoreKey.SetValue("ProxyServer", original.ProxyServer, RegistryValueKind.String);
                else
                    restoreKey.DeleteValue("ProxyServer", false);
            }
            SystemProxyManager.AnnounceSettingsChanged();
        }
    }
}
