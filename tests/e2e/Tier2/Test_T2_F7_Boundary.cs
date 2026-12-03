using System;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier2;

public sealed class Test_T2_F7_Boundary
{
    [E2ETest("T2_F7_01", 2, "F7", "Connect with null/empty selected node is rejected safely with error", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_ConnectWithNullSelectionRejected()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);
        coordinator.SelectNode(null);
        coordinator.SystemProxyEnabled = true;

        var result = await coordinator.ConnectAsync();
        Assert.False(result);
        Assert.Equal(UiConnectionState.Disconnected, coordinator.State);
        Assert.Contains("No configuration selected", coordinator.LastError!);
    }

    [E2ETest("T2_F7_02", 2, "F7", "Connect without any routing mode enabled rejected with error", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_ConnectWithoutRoutingModeRejected()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        coordinator.SelectNode(node);
        coordinator.SystemProxyEnabled = false;
        coordinator.TunEnabled = false;

        var result = await coordinator.ConnectAsync();
        Assert.False(result);
        Assert.Equal(UiConnectionState.Disconnected, coordinator.State);
        Assert.Contains("Neither System Proxy nor TUN mode", coordinator.LastError!);
    }

    [E2ETest("T2_F7_03", 2, "F7", "Rapid repeated calls to Connect maintain state consistency", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_RapidConnectDebouncing()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        coordinator.SelectNode(node);
        coordinator.SystemProxyEnabled = true;

        try
        {
            var t1 = coordinator.ConnectAsync();
            var t2 = coordinator.ConnectAsync();
            await Task.WhenAll(t1, t2);

            Assert.Equal(UiConnectionState.Connected, coordinator.State);
        }
        finally
        {
            await coordinator.DisconnectAsync();
        }
    }

    [E2ETest("T2_F7_04", 2, "F7", "UI controller transitions to Error state when Throne import fails", "PROJECT §F8")]
    public async Task Test_CoordinatorHandlesImportFailure()
    {
        using var mockThrone = new MockThroneServer();
        mockThrone.SimulateErrorOnImport = true;

        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        coordinator.SelectNode(node);
        coordinator.SystemProxyEnabled = true;

        var connected = await coordinator.ConnectAsync();
        Assert.False(connected);
        Assert.Equal(UiConnectionState.Error, coordinator.State);
        Assert.NotNull(coordinator.LastError);
    }

    [E2ETest("T2_F7_05", 2, "F7", "Window closing event triggers emergency teardown of active proxy", "ORIGINAL_REQUEST §R2")]
    public async Task Test_WindowClosingTriggersTeardown()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        var coordinator = new UiCoordinatorController(bridge, proxy);
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        coordinator.SelectNode(node);
        coordinator.SystemProxyEnabled = true;

        await coordinator.ConnectAsync();
        Assert.Equal(UiConnectionState.Connected, coordinator.State);

        // Simulate window close
        coordinator.OnWindowClosing();
        coordinator.Dispose();

        Assert.False(mockThrone.IsConnected);
    }
}
