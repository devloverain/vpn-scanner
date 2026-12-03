using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using VpnScanner.Core;

namespace VpnScanner.Tests.Adversarial;

internal static class FocusedScanSmoke
{
    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("vpn-scanner-focused-");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var target = new HttpListener();
        var httpPort = AllocatePort();
        target.Prefixes.Add($"http://127.0.0.1:{httpPort}/");
        target.Start();
        var responses = RespondAsync(target, cancellation.Token);
        var xray = new ScannerSettings().XrayPath;
        var proxyPort = AllocatePort();
        var ids = Enumerable.Range(0, 65).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var rejectedIds = Enumerable.Range(0, 70).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var serverConfigPath = Path.Combine(folder.FullName, "server.json");
        var input = Path.Combine(folder.FullName, "input.txt");
        await File.WriteAllTextAsync(input, string.Join('\n', rejectedIds.Concat(ids).Select(id => $"vless://{id}@127.0.0.1:{proxyPort}")));
        await File.WriteAllTextAsync(serverConfigPath, JsonSerializer.Serialize(new
        {
            inbounds = new[] { new { listen = "127.0.0.1", port = proxyPort, protocol = "vless",
                settings = new { decryption = "none", clients = ids.Select(id => new { id }) } } },
            outbounds = new[] { new { protocol = "freedom" } }
        }));
        var info = new ProcessStartInfo(xray) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "run", "-c", serverConfigPath }) info.ArgumentList.Add(arg);
        using var server = Process.Start(info) ?? throw new InvalidOperationException("Could not start local Xray.");
        try
        {
            using (var tcp = new TcpClient())
            {
                while (!tcp.Connected)
                {
                    try { await tcp.ConnectAsync(IPAddress.Loopback, proxyPort, cancellation.Token); }
                    catch (SocketException) { await Task.Delay(50, cancellation.Token); }
                }
            }

            var settings = new ScannerSettings
            {
                UseBarryFarDefaults = false, SubscriptionUrl = input, Filters = "",
                XrayPath = xray, OutputFile = Path.Combine(folder.FullName, "worked.txt"),
                LatencyUrl = $"http://127.0.0.1:{httpPort}/", FocusedScan = true, EnableGeoLookup = false,
                BatchSize = 16, BatchConcurrency = 2
            };
            using var engine = new ScannerEngine();
            IReadOnlyList<ScanResult> rows = [];
            engine.ResultsCreated += value => rows = value;
            var first = await engine.ScanAsync(settings, cancellation.Token);
            if (first.Count != 10 || !engine.CanScanMore || rows.Count(result => result.AttemptedRequests >= 2) != 50)
                throw new Exception($"Expected 50 detailed tests, 10 recommendations and remaining candidates. Got {rows.Count(result => result.AttemptedRequests >= 2)} detailed and {first.Count} recommended.");
            if (rows.Count(result => rejectedIds.Contains(result.Node.Id) && !result.FunctionalPassed && result.Status != "Waiting • scan more") <= 50)
                throw new Exception($"Expected the scan to continue past 50 failing configs to find working routes; statuses: {string.Join(", ", rows.GroupBy(result => result.Status).Select(group => $"{group.Key}={group.Count()}"))}.");

            var resumed = await engine.ScanMoreAsync(cancellation.Token);
            if (resumed.Count != 10 || engine.CanScanMore || rows.Count(result => result.AttemptedRequests >= 2) != 65)
                throw new Exception("Expected resume to review the remaining 15 and keep the best 10.");

            await using var runner = await XrayBatchRunner.StartAsync(xray, [resumed[0]], 6000, cancellation.Token, httpProxy: true);
            using var handler = new HttpClientHandler { Proxy = new WebProxy("127.0.0.1", runner.Routes[0].LocalPort) };
            using var client = new HttpClient(handler);
            using var response = await client.GetAsync(settings.LatencyUrl, cancellation.Token);
            if (response.StatusCode != HttpStatusCode.NoContent) throw new Exception("Browser HTTP proxy did not route traffic.");
            Console.WriteLine("[PASS] Focused scan 50/10, resume, and browser HTTP proxy.");
        }
        finally
        {
            await cancellation.CancelAsync();
            await responses;
            if (!server.HasExited) server.Kill();
            await server.WaitForExitAsync();
            foreach (var file in folder.EnumerateFiles()) file.Delete();
            folder.Delete();
        }
    }

    private static int AllocatePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task RespondAsync(HttpListener listener, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var context = await listener.GetContextAsync().WaitAsync(token);
                context.Response.StatusCode = 204;
                context.Response.Close();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
