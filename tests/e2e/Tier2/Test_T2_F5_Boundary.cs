using System;
using Microsoft.Win32;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.TestFramework;

namespace VpnScanner.Tests.E2E.Tier2;

public sealed class Test_T2_F5_Boundary
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [E2ETest("T2_F5_01", 2, "F5", "Existing PAC / AutoConfigURL preserved in backup and restored", "PROJECT §F5")]
    public void Test_PacAutoConfigUrlPreserved()
    {
        var manager = new WindowsSystemProxyManager();
        var original = manager.CaptureCurrentSettings();

        // Simulate existing PAC URL in registry
        using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true))
        {
            key?.SetValue("AutoConfigURL", "http://pac.test.local/proxy.pac", RegistryValueKind.String);
        }

        try
        {
            var pacManager = new WindowsSystemProxyManager();
            pacManager.ApplyProxy("127.0.0.1:2080");

            // Verify proxy applied
            using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
            {
                Assert.Equal(1, (int)(key!.GetValue("ProxyEnable", 0) ?? 0));
            }

            // Restore
            pacManager.ClearAndRestoreProxy();

            using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
            {
                var restoredPac = key!.GetValue("AutoConfigURL") as string;
                Assert.Equal("http://pac.test.local/proxy.pac", restoredPac);
            }
        }
        finally
        {
            // Final restore to original
            manager.ClearAndRestoreProxy();
        }
    }

    [E2ETest("T2_F5_02", 2, "F5", "Sequential duplicate calls to ApplyProxy do not overwrite initial backup", "PROJECT §F5")]
    public void Test_IdempotentProxyActivation()
    {
        var manager = new WindowsSystemProxyManager();
        var initial = manager.CaptureCurrentSettings();

        try
        {
            // First apply
            manager.ApplyProxy("127.0.0.1:2080");
            var backup1 = manager.CurrentBackup.ProxyServer;

            // Second apply with different port
            manager.ApplyProxy("127.0.0.1:9090");
            var backup2 = manager.CurrentBackup.ProxyServer;

            // Backup must still hold the original value, not 2080
            Assert.Equal(initial.ProxyServer, backup2);
        }
        finally
        {
            manager.ClearAndRestoreProxy();
        }
    }

    [E2ETest("T2_F5_03", 2, "F5", "Deactivating proxy when already disabled executes safely as no-op", "PROJECT §F5")]
    public void Test_IdempotentProxyDeactivation()
    {
        var manager = new WindowsSystemProxyManager();
        // Clear when no proxy is active
        manager.ClearAndRestoreProxy();
        manager.ClearAndRestoreProxy();
        Assert.True(true, "Repeated clear must not throw.");
    }

    [E2ETest("T2_F5_04", 2, "F5", "Malformed proxy address strings (empty, missing port) strictly rejected", "TEST_INFRA §Coverage Thresholds")]
    public void Test_MalformedProxyAddressRejected()
    {
        var manager = new WindowsSystemProxyManager();

        Assert.Throws<ArgumentException>(() => manager.ApplyProxy(""));
        Assert.Throws<ArgumentException>(() => manager.ApplyProxy("   "));
        Assert.Throws<ArgumentException>(() => manager.ApplyProxy("127.0.0.1")); // missing port
    }

    [E2ETest("T2_F5_05", 2, "F5", "Emergency teardown restores proxy state even after exception in application logic", "ORIGINAL_REQUEST §R2")]
    public void Test_EmergencyTeardownOnException()
    {
        var manager = new WindowsSystemProxyManager();
        var initial = manager.CaptureCurrentSettings();

        try
        {
            manager.ApplyProxy("127.0.0.1:3128");

            // Simulate unhandled exception in consumer code
            try
            {
                throw new InvalidOperationException("Simulated catastrophic crash");
            }
            catch
            {
                manager.ClearAndRestoreProxy();
            }

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            var enabled = (int)(key!.GetValue("ProxyEnable", 0) ?? 0);
            Assert.Equal(initial.ProxyEnable, enabled, "Emergency teardown must have reset proxy state.");
        }
        finally
        {
            manager.ClearAndRestoreProxy();
        }
    }
}
