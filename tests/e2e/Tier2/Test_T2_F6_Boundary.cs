using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;

namespace VpnScanner.Tests.E2E.Tier2;

public sealed class Test_T2_F6_Boundary
{
    [E2ETest("T2_F6_01", 2, "F6", "Rapid sequential TUN mode toggles execute cleanly without state desync", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_RapidTunToggle()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        for (int i = 0; i < 5; i++)
        {
            var resOn = await client.SetModesAsync(tun: true, systemProxy: false);
            Assert.True(resOn.Tun);

            var resOff = await client.SetModesAsync(tun: false, systemProxy: false);
            Assert.False(resOff.Tun);
        }

        Assert.Equal(10, mockThrone.ReceivedModes.Count);
        Assert.False(mockThrone.IsTunActive);
    }

    [E2ETest("T2_F6_02", 2, "F6", "Direct mode transition from TUN mode to System Proxy mode executed smoothly", "PROJECT §Interface Contracts")]
    public async Task Test_ModeSwitchingTransition()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        // First activate TUN
        await client.SetModesAsync(tun: true, systemProxy: false);
        Assert.True(mockThrone.IsTunActive);
        Assert.False(mockThrone.IsSystemProxyActive);

        // Switch to System Proxy mode
        await client.SetModesAsync(tun: false, systemProxy: true);
        Assert.False(mockThrone.IsTunActive);
        Assert.True(mockThrone.IsSystemProxyActive);
    }

    [E2ETest("T2_F6_03", 2, "F6", "Simultaneous activation of both TUN and System Proxy mode supported per contract", "PROJECT §Interface Contracts")]
    public async Task Test_SimultaneousTunAndProxyMode()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var modeRes = await client.SetModesAsync(tun: true, systemProxy: true);
        Assert.True(modeRes.Success);
        Assert.True(modeRes.Tun);
        Assert.True(modeRes.SystemProxy);
        Assert.True(mockThrone.IsTunActive);
        Assert.True(mockThrone.IsSystemProxyActive);
    }

    [E2ETest("T2_F6_04", 2, "F6", "Corrupted or non-PE Wintun DLL fails verification with descriptive error", "PROJECT §F6")]
    public void Test_CorruptedWintunDllVerification()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"fake_wintun_{Guid.NewGuid():N}.dll");
        File.WriteAllText(tempFile, "NOT A PE FILE CONTENT HEADER");

        try
        {
            var valid = TunRoutingContract.VerifyWintunDriver(tempFile, out var error);
            Assert.False(valid);
            Assert.Contains("missing MZ header", error);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [E2ETest("T2_F6_05", 2, "F6", "Teardown sequence sets both TUN and System Proxy to disabled", "ORIGINAL_REQUEST §R2")]
    public async Task Test_TeardownSetsAllModesDisabled()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        await client.SetModesAsync(tun: true, systemProxy: true);
        await client.ConnectAsync(99);

        var tornDown = await client.TeardownAsync();
        Assert.True(tornDown);
        Assert.False(mockThrone.IsConnected);
        Assert.False(mockThrone.IsTunActive);
        Assert.False(mockThrone.IsSystemProxyActive);
    }
}
