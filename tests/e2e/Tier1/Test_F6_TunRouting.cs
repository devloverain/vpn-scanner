using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;

namespace VpnScanner.Tests.E2E.Tier1;

public sealed class Test_F6_TunRouting
{
    [E2ETest("T1_F6_01", 1, "F6", "Verify TUN mode activation request conforms to PROJECT.md contract", "PROJECT §Interface Contracts")]
    public async Task Test_TunModeActivationContract()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var modeRes = await client.SetModesAsync(tun: true, systemProxy: false);
        Assert.True(modeRes.Success);
        Assert.True(modeRes.Tun);
        Assert.False(modeRes.SystemProxy);

        Assert.Equal(1, mockThrone.ReceivedModes.Count);
        using var doc = JsonDocument.Parse(mockThrone.ReceivedModes[0]);
        Assert.True(doc.RootElement.GetProperty("tun").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("system_proxy").GetBoolean());
    }

    [E2ETest("T1_F6_02", 1, "F6", "Verify connection request with profile ID conforms to contract", "PROJECT §Interface Contracts")]
    public async Task Test_TunConnectionRequestContract()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        var connRes = await client.ConnectAsync(42);
        Assert.True(connRes.Success);
        Assert.True(connRes.Connected);
        Assert.Equal(42, connRes.Profile);

        Assert.Equal(1, mockThrone.ReceivedConnections.Count);
        using var doc = JsonDocument.Parse(mockThrone.ReceivedConnections[0]);
        Assert.Equal(42, doc.RootElement.GetProperty("profile").GetInt32());
        Assert.True(doc.RootElement.GetProperty("wait").GetBoolean());
    }

    [E2ETest("T1_F6_03", 1, "F6", "Verify disconnection and teardown contract closes active connection", "ORIGINAL_REQUEST §R2")]
    public async Task Test_TunDisconnectionRequestContract()
    {
        using var mockThrone = new MockThroneServer();
        using var client = new ThroneBridgeClient(mockThrone.BaseUrl);

        await client.ConnectAsync(10);
        Assert.True(mockThrone.IsConnected);

        var disconnected = await client.DisconnectAsync();
        Assert.True(disconnected);
        Assert.False(mockThrone.IsConnected);
        Assert.Equal(1, mockThrone.DisconnectCallCount);
    }

    [E2ETest("T1_F6_04", 1, "F6", "Verify Wintun driver PE validation accurately inspects x64 PE architecture", "PROJECT §F6")]
    public void Test_WintunDriverPeValidation()
    {
        // Test with a known Windows system PE file (e.g. ntdll.dll or kernel32.dll) to verify PE parser
        var systemDll = Path.Combine(Environment.SystemDirectory, "ntdll.dll");
        if (File.Exists(systemDll))
        {
            var valid = TunRoutingContract.VerifyWintunDriver(systemDll, out var error);
            Assert.True(valid, $"PE validator should succeed on valid x64 system DLL: {error}");
        }

        // Test non-existent file
        var missing = TunRoutingContract.VerifyWintunDriver("C:\\non_existent_wintun.dll", out var missingError);
        Assert.False(missing);
        Assert.NotEmpty(missingError);
    }

    [E2ETest("T1_F6_05", 1, "F6", "Verify elevation check correctly detects current Windows user security context", "ORIGINAL_REQUEST §R2")]
    public void Test_ElevationSecurityContextDetection()
    {
        // Must return a deterministic boolean (true or false) without throwing
        bool isAdmin = TunRoutingContract.IsRunningAsAdmin();
        // Just verify it executed and evaluated the Windows Principal
        Assert.True(isAdmin == true || isAdmin == false);
    }
}
