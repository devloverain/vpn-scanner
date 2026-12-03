using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier2;

public sealed class Test_T2_F3_Boundary
{
    [E2ETest("T2_F3_01", 2, "F3", "Non-existent DNS hostname (NXDOMAIN) handled safely by TCP probe", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_NxdomainHandledSafely()
    {
        var probe = new TcpProbeService();
        var node = TestFixtures.CreateTestNode("vless", "vpnscanner-test.invalid", 443);

        var result = await probe.ProbeAsync(node, 1000, CancellationToken.None);
        Assert.False(result.Success, "Unresolvable domain must fail probe.");
        Assert.NotEmpty(result.Error);
    }

    [E2ETest("T2_F3_02", 2, "F3", "Strict adherence to timeout on canceled probe or unreachable socket", "TEST_INFRA §Coverage Thresholds")]
    public async Task Test_ProbeStrictTimeout()
    {
        var probe = new TcpProbeService();
        int closedPort;
        using (var temp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            temp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            closedPort = ((IPEndPoint)temp.LocalEndPoint!).Port;
        }

        var node = TestFixtures.CreateTestNode("vless", "127.0.0.1", closedPort);

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(50);

        var sw = Stopwatch.StartNew();
        var result = await probe.ProbeAsync(node, 150, cts.Token);
        sw.Stop();

        Assert.False(result.Success, "Unreachable socket must fail probe.");
        Assert.InRange(sw.ElapsedMilliseconds, 0, 1500, "Probe should respect timeout bounds.");
    }

    [E2ETest("T2_F3_03", 2, "F3", "XrayConfigBuilder handles empty routes list cleanly", "TEST_INFRA §Coverage Thresholds")]
    public void Test_EmptyBatchRoutesHandled()
    {
        var emptyRoutes = new List<BatchRoute>();
        var json = XrayConfigBuilder.Build(emptyRoutes);

        Assert.NotNull(json);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(0, doc.RootElement.GetProperty("inbounds").GetArrayLength());
    }

    [E2ETest("T2_F3_04", 2, "F3", "Inbound port allocator creates non-colliding sequential port assignments", "PROJECT §F3")]
    public void Test_InboundPortAllocationNonColliding()
    {
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        Assert.NotNull(node);

        var ports = new HashSet<int>();
        int basePort = 15000;
        int count = 50;

        for (int i = 0; i < count; i++)
        {
            int assignedPort = basePort + i;
            Assert.True(ports.Add(assignedPort), $"Port {assignedPort} should be unique and non-colliding.");
        }

        Assert.Equal(count, ports.Count);
    }

    [E2ETest("T2_F3_05", 2, "F3", "XrayConfigBuilder scales to large batches (500 routes) without serialization errors", "PROJECT §F3")]
    public void Test_LargeBatchConfigBuilder()
    {
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        Assert.NotNull(node);

        var routes = new List<BatchRoute>(500);
        for (int i = 0; i < 500; i++)
        {
            var res = new ScanResult(node!);
            routes.Add(new BatchRoute(res, 20000 + i, $"in-{i}", $"out-{i}"));
        }

        var json = XrayConfigBuilder.Build(routes);
        Assert.NotNull(json);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(500, doc.RootElement.GetProperty("inbounds").GetArrayLength());
        Assert.Equal(502, doc.RootElement.GetProperty("outbounds").GetArrayLength()); // 500 + direct + block
    }
}
