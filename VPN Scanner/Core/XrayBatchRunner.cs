using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace VpnScanner.Core;

public sealed class XrayBatchRunner : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _configPath;
    private readonly StringBuilder _log = new();
    private readonly object _logLock = new();

    private XrayBatchRunner(Process process, string configPath, IReadOnlyList<BatchRoute> routes)
    {
        _process = process;
        _configPath = configPath;
        Routes = routes;
    }

    public IReadOnlyList<BatchRoute> Routes { get; }
    public bool IsRunning => !_process.HasExited;

    public static async Task<XrayBatchRunner> StartAsync(
        string xrayPath,
        IReadOnlyList<ScanResult> results,
        int startupTimeoutMs,
        CancellationToken cancellationToken,
        bool httpProxy = false,
        IPAddress? resolvedServer = null,
        bool activeRouting = false)
    {
        if (results.Count == 0)
        {
            throw new ArgumentException("The Xray batch is empty.", nameof(results));
        }

        var ports = PortAllocator.ReserveAvailablePorts(results.Count);
        var routes = results.Select((result, index) => new BatchRoute(
            result,
            ports[index],
            $"in-{index}-{ports[index]}",
            $"out-{index}-{ports[index]}"))
            .ToArray();

        var tempDirectory = Path.Combine(Path.GetTempPath(), "VpnScanner");
        Directory.CreateDirectory(tempDirectory);
        var configPath = Path.Combine(tempDirectory, $"xray-test-{Guid.NewGuid():N}.json");
        var config = XrayConfigBuilder.Build(routes, httpProxy, activeRouting);
        if (resolvedServer != null)
        {
            if (routes.Length != 1) throw new ArgumentException("A resolved server is valid only for a single route.");
            var node = routes[0].Result.Node;
            var document = JsonNode.Parse(config)!;
            var outbound = document["outbounds"]![0]!;
            var server = outbound["settings"]![node.Protocol.ToLowerInvariant() is "vless" or "vmess" ? "vnext" : "servers"]![0]!;
            server["address"] = resolvedServer.ToString();
            var stream = outbound["streamSettings"];
            if (stream?["tlsSettings"] is JsonObject tls && tls["serverName"] == null)
                tls["serverName"] = node.Address;
            if (stream?["wsSettings"] is JsonObject ws && ws["host"] == null) ws["host"] = node.Address;
            if (stream?["httpupgradeSettings"] is JsonObject upgrade && upgrade["host"] == null) upgrade["host"] = node.Address;
            if (stream?["xhttpSettings"] is JsonObject xhttp && xhttp["host"] == null) xhttp["host"] = node.Address;
            if (stream?["grpcSettings"] is JsonObject grpc && string.IsNullOrWhiteSpace((string?)grpc["authority"])) grpc["authority"] = node.Address;
            config = document.ToJsonString();
        }
        await File.WriteAllTextAsync(configPath, config, cancellationToken)
            .ConfigureAwait(false);

        var startInfo = new ProcessStartInfo
        {
            FileName = xrayPath,
            Arguments = $"run -c \"{configPath}\"",
            WorkingDirectory = Path.GetDirectoryName(xrayPath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        var coreDirectory = Path.GetDirectoryName(xrayPath);
        if (!string.IsNullOrWhiteSpace(coreDirectory))
        {
            startInfo.Environment["XRAY_LOCATION_ASSET"] = coreDirectory;
            startInfo.Environment["XRAY_LOCATION_CERT"] = coreDirectory;
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        var runner = new XrayBatchRunner(process, configPath, routes);
        process.OutputDataReceived += (_, args) => runner.AppendLog(args.Data);
        process.ErrorDataReceived += (_, args) => runner.AppendLog(args.Data);

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Xray failed to start.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await runner.WaitUntilReadyAsync(startupTimeoutMs, cancellationToken, httpProxy).ConfigureAwait(false);
            return runner;
        }
        catch
        {
            await runner.DisposeAsync();
            throw;
        }
    }

    public string GetLog()
    {
        lock (_logLock)
        {
            return _log.ToString();
        }
    }

    private async Task WaitUntilReadyAsync(int timeoutMs, CancellationToken cancellationToken, bool httpProxy)
    {
        var stopwatch = Stopwatch.StartNew();
        var pendingPorts = Routes.Select(route => route.LocalPort).ToHashSet();

        // Give Xray a brief chance to parse the batch config before probing every inbound.
        await Task.Delay(40, cancellationToken).ConfigureAwait(false);

        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_process.HasExited)
            {
                throw new InvalidOperationException(
                    $"Xray exited during startup (code {_process.ExitCode}). {LastLogLine()}");
            }

            var ports = pendingPorts.ToArray();
            var readiness = await Task.WhenAll(ports.Select(async port =>
                (Port: port, Ready: await IsProxyPortReadyAsync(port, cancellationToken, httpProxy)
                    .ConfigureAwait(false)))).ConfigureAwait(false);

            foreach (var item in readiness)
            {
                if (item.Ready)
                {
                    pendingPorts.Remove(item.Port);
                }
            }

            if (pendingPorts.Count == 0)
            {
                return;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"Xray did not expose {pendingPorts.Count} of {Routes.Count} local proxy ports. {LastLogLine()}");
    }

    private static async Task<bool> IsProxyPortReadyAsync(int port, CancellationToken cancellationToken, bool httpProxy)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(250);
            await client.ConnectAsync(IPAddress.Loopback, port, attemptCts.Token).ConfigureAwait(false);
            if (httpProxy) return true;

            var stream = client.GetStream();
            var greeting = new byte[] { 0x05, 0x01, 0x00 };
            await stream.WriteAsync(greeting.AsMemory(), attemptCts.Token).ConfigureAwait(false);
            var response = new byte[2];
            var read = await stream.ReadAsync(response.AsMemory(), attemptCts.Token).ConfigureAwait(false);
            return read == 2 && response[0] == 0x05 && response[1] == 0x00;
        }
        catch
        {
            return false;
        }
    }

    private void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (_logLock)
        {
            _log.AppendLine(line);
            if (_log.Length > 32_000)
            {
                _log.Remove(0, _log.Length - 24_000);
            }
        }
    }

    private string LastLogLine()
    {
        lock (_logLock)
        {
            var lines = _log.ToString()
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.LastOrDefault() ?? string.Empty;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
        finally
        {
            _process.Dispose();
            try
            {
                File.Delete(_configPath);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
