using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

namespace VpnScanner.Tests.E2E.Tier3;

public sealed class Test_Tier3_Combinations
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [E2ETest("T3_COMB_01", 3, "CrossFeature", "Multi-source Ingestion (F1) + Protocol Parsing & Deduplication (F2)", "TEST_INFRA §Tier 3")]
    public async Task Test_IngestAndDeduplicatePipeline()
    {
        using var mockServer = new MockSubscriptionServer();
        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t3_01_{Guid.NewGuid():N}");
        try
        {
            using var client = new BarryFarSubscriptionClient(null, tempCache);
            var src1 = new BarryFarSubscriptionSource(1, "Sub1.txt", $"{mockServer.BaseUrl}/primary/sub1", $"{mockServer.BaseUrl}/cdn/sub1");
            var src2 = new BarryFarSubscriptionSource(2, "Sub2.txt", $"{mockServer.BaseUrl}/primary/sub2", $"{mockServer.BaseUrl}/cdn/sub2");

            var c1 = await client.FetchWithFallbackAsync(src1, useCache: false);
            var c2 = await client.FetchWithFallbackAsync(src2, useCache: false);

            var combined = $"{c1}\n{c2}";
            var nodes = LinkParser.ExtractAndParse(combined, out var invalidCount);

            // Since both mock sources return the same 4 canonical configs, dedup must yield exactly 4 unique nodes
            Assert.Equal(4, nodes.Count, "Deduplication must eliminate identical nodes across multiple subscriptions.");
            Assert.Equal(0, invalidCount);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    [E2ETest("T3_COMB_02", 3, "CrossFeature", "Protocol Parsing (F2) + TCP Prefilter (F3) + Xray Config Generation (F3)", "TEST_INFRA §Tier 3")]
    public async Task Test_ParseFilterAndBuildConfigPipeline()
    {
        // Start a responsive loopback TCP listener
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = Task.Run(async () =>
        {
            try { using var c = await listener.AcceptTcpClientAsync(); } catch { }
        });

        try
        {
            var rawLink = $"vless://a1b2c3d4-e5f6-7a8b-9c0d-1e2f3a4b5c6d@127.0.0.1:{port}?security=tls&sni=test.com#LiveNode";
            var parsed = LinkParser.TryParse(rawLink, out var node, out _);
            Assert.True(parsed);

            var probe = new TcpProbeService();
            var probeRes = await probe.ProbeAsync(node!, 1000, CancellationToken.None);
            Assert.True(probeRes.Success);

            var scanRes = new ScanResult(node!) { LatencyMs = probeRes.Milliseconds };
            var route = new BatchRoute(scanRes, 10810, "in-10810", "out-10810");

            var configJson = XrayConfigBuilder.Build(new[] { route });
            Assert.NotNull(configJson);
            Assert.Contains("10810", configJson);
        }
        finally
        {
            listener.Stop();
            await acceptTask;
        }
    }

    [E2ETest("T3_COMB_03", 3, "CrossFeature", "Scanning Quality Ranking (F3) + Zero-Copy REST Config Export (F4)", "TEST_INFRA §Tier 3")]
    public async Task Test_RankingAndConfigExportPipeline()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);

        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var n1, out _);
        LinkParser.TryParse(TestFixtures.ValidTrojan, out var n2, out _);

        var rFast = new ScanResult(n1!) { LatencyMs = 40, SpeedMbps = 50.0 };
        var rSlow = new ScanResult(n2!) { LatencyMs = 400, SpeedMbps = 2.0 };

        var candidates = new List<ScanResult> { rSlow, rFast };
        candidates.Sort((a, b) => b.QualityScore.CompareTo(a.QualityScore));

        // Top candidate is rFast
        var top = candidates[0];
        Assert.Equal(rFast, top);

        var importRes = await bridge.ImportConfigsAsync(new[] { top.Node.RawUri });
        Assert.True(importRes.Success);
        Assert.Equal(1, importRes.Count);
        Assert.Equal(1, mockThrone.ReceivedImports.Count);
    }

    [E2ETest("T3_COMB_04", 3, "CrossFeature", "Config Import (F4) + Windows System Proxy Mode Activation (F5)", "TEST_INFRA §Tier 3")]
    public async Task Test_ImportAndProxyModeActivationPipeline()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();

        try
        {
            // Import config
            var importRes = await bridge.ImportConfigsAsync(new[] { TestFixtures.ValidVlessReality });
            Assert.True(importRes.Success);

            // Set mode and connect
            await bridge.SetModesAsync(tun: false, systemProxy: true);
            await bridge.ConnectAsync(importRes.Ids[0]);

            // Apply proxy
            proxy.ApplyProxy("127.0.0.1:2080");

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            Assert.Equal(1, (int)(key!.GetValue("ProxyEnable", 0) ?? 0));
            Assert.True(mockThrone.IsConnected);
            Assert.True(mockThrone.IsSystemProxyActive);
        }
        finally
        {
            proxy.ClearAndRestoreProxy();
            await bridge.TeardownAsync();
        }
    }

    [E2ETest("T3_COMB_05", 3, "CrossFeature", "Config Import (F4) + Windows TUN Mode Activation (F6)", "TEST_INFRA §Tier 3")]
    public async Task Test_ImportAndTunModeActivationPipeline()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);

        try
        {
            var importRes = await bridge.ImportConfigsAsync(new[] { TestFixtures.ValidVlessReality });
            Assert.True(importRes.Success);

            await bridge.SetModesAsync(tun: true, systemProxy: false);
            await bridge.ConnectAsync(importRes.Ids[0]);

            Assert.True(mockThrone.IsConnected);
            Assert.True(mockThrone.IsTunActive);
            Assert.False(mockThrone.IsSystemProxyActive);
        }
        finally
        {
            await bridge.TeardownAsync();
        }
    }

    [E2ETest("T3_COMB_06", 3, "CrossFeature", "Active System Proxy (F5) -> Dynamic Switch to TUN Mode (F6)", "TEST_INFRA §Tier 3")]
    public async Task Test_DynamicProxyToTunSwitchingPipeline()
    {
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();
        var initial = proxy.CaptureCurrentSettings();

        try
        {
            // Step 1: Connect with System Proxy
            await bridge.SetModesAsync(tun: false, systemProxy: true);
            await bridge.ConnectAsync(1);
            proxy.ApplyProxy("127.0.0.1:2080");

            Assert.True(mockThrone.IsSystemProxyActive);

            // Step 2: Switch to TUN mode (must clear system proxy first)
            proxy.ClearAndRestoreProxy();
            await bridge.SetModesAsync(tun: true, systemProxy: false);

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            Assert.Equal(initial.ProxyEnable, (int)(key!.GetValue("ProxyEnable", 0) ?? 0), "Proxy should be restored");
            Assert.True(mockThrone.IsTunActive);
            Assert.False(mockThrone.IsSystemProxyActive);
        }
        finally
        {
            proxy.ClearAndRestoreProxy();
            await bridge.TeardownAsync();
        }
    }

    [E2ETest("T3_COMB_07", 3, "CrossFeature", "Complete End-to-End Pipeline: Ingest -> Parse -> Scan -> Export -> Route -> Teardown", "ORIGINAL_REQUEST §R1-R4")]
    public async Task Test_CompleteIntegratedPipeline()
    {
        using var mockSubServer = new MockSubscriptionServer();
        using var mockThrone = new MockThroneServer();
        using var bridge = new ThroneBridgeClient(mockThrone.BaseUrl);
        var proxy = new WindowsSystemProxyManager();
        var tempCache = Path.Combine(Path.GetTempPath(), $"topol_t3_07_{Guid.NewGuid():N}");

        try
        {
            // 1. Ingest
            using var subClient = new BarryFarSubscriptionClient(null, tempCache);
            var src = new BarryFarSubscriptionSource(1, "Sub1.txt", $"{mockSubServer.BaseUrl}/primary/sub1", $"{mockSubServer.BaseUrl}/cdn/sub1");
            var content = await subClient.FetchWithFallbackAsync(src);

            // 2. Parse & Dedup
            var nodes = LinkParser.ExtractAndParse(content, out _);
            Assert.NotEmpty(nodes);

            // 3. Scan & Rank (simulate best candidate)
            var bestNode = nodes[0];
            var scanResult = new ScanResult(bestNode) { LatencyMs = 50, SpeedMbps = 30.0 };

            // 4. Export to Throne
            var importRes = await bridge.ImportConfigsAsync(new[] { scanResult.Node.RawUri });
            Assert.True(importRes.Success);

            // 5. Activate Routing
            await bridge.SetModesAsync(tun: false, systemProxy: true);
            await bridge.ConnectAsync(importRes.Ids[0]);
            proxy.ApplyProxy("127.0.0.1:2080");

            Assert.True(mockThrone.IsConnected);

            // 6. Clean Teardown
            proxy.ClearAndRestoreProxy();
            var tornDown = await bridge.TeardownAsync();
            Assert.True(tornDown);
            Assert.False(mockThrone.IsConnected);
        }
        finally
        {
            proxy.ClearAndRestoreProxy();
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }
}
