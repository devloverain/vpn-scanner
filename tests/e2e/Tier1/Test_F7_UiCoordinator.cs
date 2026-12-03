using System;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier1;

public sealed class Test_F7_UiCoordinator
{
    [E2ETest("T1_F7_01", 1, "F7", "Verify UI controller initializes in safe disconnected state", "ORIGINAL_REQUEST §R1")]
    public void Test_InitialStateIsDisconnected()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);

        Assert.Equal(UiConnectionState.Disconnected, coordinator.State);
        Assert.False(coordinator.SystemProxyEnabled);
        Assert.False(coordinator.TunEnabled);
        Assert.Null(coordinator.SelectedNode);
        Assert.Equal(0, coordinator.ActiveProfileId);
    }

    [E2ETest("T1_F7_02", 1, "F7", "Selection of proxy node updates candidate state", "PROJECT §F8")]
    public void Test_SelectProxyNodeUpdatesState()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        Assert.NotNull(node);

        coordinator.SelectNode(node);
        Assert.NotNull(coordinator.SelectedNode);
        Assert.Equal("vless", coordinator.SelectedNode!.Protocol);
        Assert.Equal("198.51.100.1", coordinator.SelectedNode.Address);
    }

    [E2ETest("T1_F7_03", 1, "F7", "Connecting with system proxy mode toggles state to Connected", "ORIGINAL_REQUEST §R2")]
    public async Task Test_ConnectWithSystemProxyMode()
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
            var connected = await coordinator.ConnectAsync();
            Assert.True(connected);
            Assert.Equal(UiConnectionState.Connected, coordinator.State);
            Assert.True(coordinator.ActiveProfileId > 0);
            Assert.True(mockThrone.IsConnected);
            Assert.True(mockThrone.IsSystemProxyActive);
        }
        finally
        {
            await coordinator.DisconnectAsync();
        }
    }

    [E2ETest("T1_F7_04", 1, "F7", "Disconnect command cleanly transitions controller state to Disconnected", "ORIGINAL_REQUEST §R2")]
    public async Task Test_DisconnectTransitionsState()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        coordinator.SelectNode(node);
        coordinator.SystemProxyEnabled = true;

        await coordinator.ConnectAsync();
        Assert.Equal(UiConnectionState.Connected, coordinator.State);

        var disconnected = await coordinator.DisconnectAsync();
        Assert.True(disconnected);
        Assert.Equal(UiConnectionState.Disconnected, coordinator.State);
        Assert.Equal(0, coordinator.ActiveProfileId);
        Assert.False(mockThrone.IsConnected);
    }

    [E2ETest("T1_F7_05", 1, "F7", "Query live bridge status to confirm synchronization", "PROJECT §F8")]
    public async Task Test_LiveBridgeSynchronization()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        using var coordinator = new UiCoordinatorController(bridge, proxy);
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        coordinator.SelectNode(node);
        coordinator.TunEnabled = true;

        await coordinator.ConnectAsync();
        var isAlive = await bridge.IsAliveAsync();
        Assert.True(isAlive);

        await coordinator.DisconnectAsync();
    }
}
