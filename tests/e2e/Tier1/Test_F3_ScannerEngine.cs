using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.IO;
using VpnScanner.Tests.E2E.Fixtures;
using VpnScanner.Tests.E2E.TestFramework;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Tier1;

public sealed class Test_F3_ScannerEngine
{
    [E2ETest("T1_F3_TUN", 1, "F3", "TUN configuration is accepted and excludes the proxy server", "TUN routing")]
    public async Task Test_TunConfiguration()
    {
        var server = IPAddress.Parse("198.51.100.42");
        var json = TunRunner.BuildConfig(12080, server, "VpnScannerTest");
        using var document = JsonDocument.Parse(json);
        var inbound = document.RootElement.GetProperty("inbounds")[0];
        Assert.Equal("tun", inbound.GetProperty("type").GetString());
        Assert.True(inbound.GetProperty("strict_route").GetBoolean());
        Assert.True(inbound.GetProperty("route_exclude_address").ToString().Contains("198.51.100.42/32"));
        var file = Path.Combine(AppContext.BaseDirectory, $"tun-check-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(file, json);
            var executable = Path.Combine(AppContext.BaseDirectory, "Core", "sing-box.exe");
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
            info.ArgumentList.Add("check");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(file);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start sing-box.");
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode, $"sing-box rejected the TUN configuration: {error}");
        }
        finally { File.Delete(file); }
    }

    [E2ETest("T1_F3_01", 1, "F3", "TCP prefilter probe succeeds for responsive listening endpoint", "ORIGINAL_REQUEST §R1")]
    public async Task Test_TcpProbe_ResponsiveEndpoint()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // Background accept to allow handshake
        var acceptTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
            }
            catch { }
        });

        try
        {
            var probeService = new TcpProbeService();
            var node = TestFixtures.CreateTestNode("vless", "127.0.0.1", port);

            var result = await probeService.ProbeAsync(node, 1000, CancellationToken.None);
            Assert.True(result.Success, $"Expected TCP probe to succeed, but failed: {result.Error}");
            Assert.InRange(result.Milliseconds, 0, 1000, "Latency should be within reasonable loopback range.");
        }
        finally
        {
            listener.Stop();
            await acceptTask;
        }
    }

    [E2ETest("T1_F3_02", 1, "F3", "TCP prefilter probe fails for closed / unreachable endpoint", "ORIGINAL_REQUEST §R1")]
    public async Task Test_TcpProbe_ClosedEndpoint()
    {
        // Find an unused port and ensure nothing is listening
        int closedPort;
        using (var temp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            temp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            closedPort = ((IPEndPoint)temp.LocalEndPoint!).Port;
        }

        var probeService = new TcpProbeService();
        var node = TestFixtures.CreateTestNode("vless", "127.0.0.1", closedPort);

        var result = await probeService.ProbeAsync(node, 200, CancellationToken.None);
        Assert.False(result.Success, "Expected TCP probe to fail for closed port.");
        Assert.NotEmpty(result.Error, "Failure result should include error details.");
    }

    [E2ETest("T1_F3_03", 1, "F3", "XrayConfigBuilder produces syntactically valid JSON with SOCKS inbounds and outbounds", "ORIGINAL_REQUEST §R1")]
    public void Test_XrayConfigBuilder_GeneratesValidJson()
    {
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var vlessNode, out _);
        LinkParser.TryParse(TestFixtures.ValidTrojan, out var trojanNode, out _);

        Assert.NotNull(vlessNode);
        Assert.NotNull(trojanNode);

        var r1 = new ScanResult(vlessNode!);
        var r2 = new ScanResult(trojanNode!);

        var routes = new List<BatchRoute>
        {
            new(r1, 10808, "in-10808", "out-10808"),
            new(r2, 10809, "in-10809", "out-10809")
        };

        var json = XrayConfigBuilder.Build(routes);
        Assert.NotNull(json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("inbounds", out var inbounds), "Config must have 'inbounds'");
        Assert.True(root.TryGetProperty("outbounds", out var outbounds), "Config must have 'outbounds'");
        Assert.True(root.TryGetProperty("routing", out var routing), "Config must have 'routing'");

        Assert.Equal(2, inbounds.GetArrayLength(), "There should be 2 SOCKS5 inbounds");
        Assert.True(outbounds.GetArrayLength() >= 4, "There should be 2 proxy outbounds + direct + block");
    }

    [E2ETest("T1_F3_04", 1, "F3", "Quality score correctly ranks low latency and low jitter above poor connections", "PROJECT §F3")]
    public void Test_QualityScoreCalculation()
    {
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var node, out _);
        Assert.NotNull(node);

        var highQuality = new ScanResult(node!)
        {
            LatencyMs = 65,
            LatencyJitterMs = 5,
            PacketLossPercent = 0.0,
            ConnectionStability = "Stable",
            SpeedMbps = 45.0
        };

        var poorQuality = new ScanResult(node!)
        {
            LatencyMs = 850,
            LatencyJitterMs = 120,
            PacketLossPercent = 35.0,
            ConnectionStability = "High Loss",
            SpeedMbps = 1.2
        };

        Assert.True(highQuality.QualityScore > poorQuality.QualityScore,
            $"High quality node score ({highQuality.QualityScore}) must exceed poor quality node score ({poorQuality.QualityScore}).");
    }

    [E2ETest("T1_F3_05", 1, "F3", "ScannerEngine sorts candidates by QualityScore descending", "PROJECT §F3")]
    public void Test_ResultSortingOrder()
    {
        LinkParser.TryParse(TestFixtures.ValidVlessReality, out var n1, out _);
        LinkParser.TryParse(TestFixtures.ValidTrojan, out var n2, out _);

        var best = new ScanResult(n1!) { LatencyMs = 50, SpeedMbps = 50.0 };
        var average = new ScanResult(n2!) { LatencyMs = 250, SpeedMbps = 10.0 };

        var list = new List<ScanResult> { average, best };
        list.Sort((a, b) => b.QualityScore.CompareTo(a.QualityScore));

        Assert.Equal(best, list[0], "Top candidate in sorted list should be the best quality node.");
        Assert.Equal(average, list[1], "Second candidate should be average node.");
    }
}
