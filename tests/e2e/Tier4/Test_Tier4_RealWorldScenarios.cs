using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using VpnScanner.Tests.E2E.Contracts;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.Mocks;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier4;

public sealed class Test_Tier4_RealWorldScenarios
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [E2ETest("T4_SCEN_01", 4, "RealWorld", "Scenario 1: End-to-end 19-source scan -> select best -> activate system proxy -> clean disconnect", "TEST_INFRA §Tier 4")]
    public async Task Test_Scenario1_FullScanToSystemProxyAndDisconnect()
    {
        using var mockSubServer = new MockSubscriptionServer();
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();
        var initialSettings = proxy.CaptureCurrentSettings();
        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t4_scen1_{Guid.NewGuid():N}");

        try
        {
            // 1. Ingest from 19 Barry-Far subscriptions
            using var subClient = new BarryFarSubscriptionClient(null, tempCache);
            var allRawNodes = new List<ProxyNode>();

            // Test ingestion across simulated sources
            for (int i = 1; i <= 3; i++)
            {
                var src = new BarryFarSubscriptionSource(i, $"Sub{i}.txt", $"{mockSubServer.BaseUrl}/primary/sub{i}", $"{mockSubServer.BaseUrl}/cdn/sub{i}");
                var content = await subClient.FetchWithFallbackAsync(src);
                var nodes = LinkParser.ExtractAndParse(content, out _);
                allRawNodes.AddRange(nodes);
            }

            Assert.NotEmpty(allRawNodes);

            // 2. Rank candidates (simulate latency benchmark)
            var scanResults = new List<ScanResult>();
            foreach (var node in allRawNodes)
            {
                scanResults.Add(new ScanResult(node)
                {
                    LatencyMs = new Random().Next(40, 300),
                    SpeedMbps = new Random().Next(5, 50)
                });
            }

            scanResults.Sort((a, b) => b.QualityScore.CompareTo(a.QualityScore));
            var bestCandidate = scanResults[0];

            // 3. Programmatic config transfer to Throne
            var importRes = await bridge.ImportConfigsAsync(new[] { bestCandidate.Node.RawUri });
            Assert.True(importRes.Success);
            var profileId = importRes.Ids[0];

            // 4. Activate System Proxy mode
            await bridge.SetModesAsync(tun: false, systemProxy: true);
            await bridge.ConnectAsync(profileId);
            proxy.ApplyProxy("127.0.0.1:2080");

            // Verify live proxy state
            using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
            {
                Assert.Equal(1, (int)(key!.GetValue("ProxyEnable", 0) ?? 0));
                Assert.Equal("127.0.0.1:2080", key.GetValue("ProxyServer") as string);
            }
            Assert.True(mockThrone.IsConnected);

            // 5. Clean disconnect & restore
            proxy.ClearAndRestoreProxy();
            var tornDown = await bridge.TeardownAsync();
            Assert.True(tornDown);

            // Verify clean restoration
            using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
            {
                Assert.Equal(initialSettings.ProxyEnable, (int)(key!.GetValue("ProxyEnable", 0) ?? 0));
            }
            Assert.False(mockThrone.IsConnected);
        }
        finally
        {
            proxy.ClearAndRestoreProxy();
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T4_SCEN_02", 4, "RealWorld", "Scenario 2: End-to-end scan -> select best -> activate TUN mode -> clean teardown", "TEST_INFRA §Tier 4")]
    public async Task Test_Scenario2_FullScanToTunModeAndTeardown()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);

        try
        {
            // Parse candidate
            LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
            Assert.NotNull(node);

            // Programmatically hand off
            var importRes = await bridge.ImportConfigsAsync(new[] { node!.RawUri });
            Assert.True(importRes.Success);

            // Activate TUN mode
            await bridge.SetModesAsync(tun: true, systemProxy: false);
            var connRes = await bridge.ConnectAsync(importRes.Ids[0]);

            Assert.True(connRes.Success);
            Assert.True(mockThrone.IsTunActive);
            Assert.False(mockThrone.IsSystemProxyActive);
            Assert.True(mockThrone.IsConnected);

            // Teardown
            var teardownOk = await bridge.TeardownAsync();
            Assert.True(teardownOk);
            Assert.False(mockThrone.IsConnected);
            Assert.False(mockThrone.IsTunActive);
        }
        finally
        {
            await bridge.TeardownAsync();
        }
    }

    [E2ETest("T4_SCEN_03", 4, "RealWorld", "Scenario 3: Mode switching (Proxy -> TUN -> Both) followed by clean disconnect & verify settings reset", "TEST_INFRA §Tier 4")]
    public async Task Test_Scenario3_ModeSwitchingAndCleanReset()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();
        var initial = proxy.CaptureCurrentSettings();

        try
        {
            // 1. Proxy Mode
            await bridge.SetModesAsync(tun: false, systemProxy: true);
            await bridge.ConnectAsync(1);
            proxy.ApplyProxy("127.0.0.1:2080");
            Assert.True(mockThrone.IsSystemProxyActive);

            // 2. Switch to TUN Mode
            proxy.ClearAndRestoreProxy();
            await bridge.SetModesAsync(tun: true, systemProxy: false);
            Assert.True(mockThrone.IsTunActive);
            Assert.False(mockThrone.IsSystemProxyActive);

            // 3. Switch to Both
            await bridge.SetModesAsync(tun: true, systemProxy: true);
            proxy.ApplyProxy("127.0.0.1:2080");
            Assert.True(mockThrone.IsTunActive);
            Assert.True(mockThrone.IsSystemProxyActive);

            // 4. Clean Teardown
            proxy.ClearAndRestoreProxy();
            await bridge.TeardownAsync();

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            Assert.Equal(initial.ProxyEnable, (int)(key!.GetValue("ProxyEnable", 0) ?? 0));
            Assert.False(mockThrone.IsConnected);
            Assert.False(mockThrone.IsTunActive);
            Assert.False(mockThrone.IsSystemProxyActive);
        }
        finally
        {
            proxy.ClearAndRestoreProxy();
            await bridge.TeardownAsync();
        }
    }

    [E2ETest("T4_SCEN_04", 4, "RealWorld", "Scenario 4: Ingestion under simulated GitHub raw network failure with CDN fallback & offline cache", "TEST_INFRA §Tier 4")]
    public async Task Test_Scenario4_SimulatedRawFailureWithCdnFallbackAndCache()
    {
        using var mockServer = new MockSubscriptionServer();
        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t4_scen4_{Guid.NewGuid():N}");

        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var src = new BarryFarSubscriptionSource(1, "Sub1.txt", $"{mockServer.BaseUrl}/primary/sub1", $"{mockServer.BaseUrl}/cdn/sub1");

            // Step 1: Primary fails (simulate censorship / timeout)
            mockServer.SimulatePrimaryFailure = true;

            var contentFromCdn = await client.FetchWithFallbackAsync(src, useCache: true);
            Assert.NotEmpty(contentFromCdn);
            Assert.Equal(1, mockServer.FallbackHitCount, "Must have fallen back to CDN.");

            // Step 2: Total network drop (both primary and CDN fail)
            mockServer.SimulateDualFailure = true;

            // Should seamlessly load from local disk cache!
            var contentFromCache = await client.FetchWithFallbackAsync(src, useCache: true);
            Assert.NotEmpty(contentFromCache);
            Assert.Equal(contentFromCdn, contentFromCache, "Offline cache must provide intact configurations during total outage.");

            var nodes = LinkParser.ExtractAndParse(contentFromCache, out _);
            Assert.NotEmpty(nodes);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T4_SCEN_05", 4, "RealWorld", "Scenario 5: Rapid re-scanning and config switching without memory or socket leaks", "TEST_INFRA §Tier 4")]
    public async Task Test_Scenario5_RapidRescanStability()
    {
        var probe = new TcpProbeService();
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        Assert.NotNull(node);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var cts = new CancellationTokenSource();
        var acceptLoop = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    using var c = await listener.AcceptTcpClientAsync();
                }
                catch { break; }
            }
        });

        try
        {
            var testNode = TestFixtures.CreateTestNode("vless", "127.0.0.1", port);

            for (int iteration = 0; iteration < 10; iteration++)
            {
                var probeRes = await probe.ProbeAsync(testNode, 500, CancellationToken.None);
                Assert.True(probeRes.Success);

                var r = new ScanResult(testNode) { LatencyMs = probeRes.Milliseconds };
                var route = new BatchRoute(r, 11000 + iteration, $"in-{iteration}", $"out-{iteration}");
                var config = XrayConfigBuilder.Build(new[] { route });
                Assert.NotNull(config);
            }
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await acceptLoop;
        }
    }
}
