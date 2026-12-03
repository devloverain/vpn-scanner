using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace VpnScanner.Core;

public sealed class TcpProbeService
{
    private readonly ConcurrentDictionary<string, Lazy<Task<TcpProbeResult>>> _endpointCache =
        new(StringComparer.OrdinalIgnoreCase);

    public void ClearCache()
    {
        _endpointCache.Clear();
    }

    public Task<TcpProbeResult> ProbeAsync(ProxyNode node, int timeoutMs, CancellationToken cancellationToken)
    {
        var endpointKey = $"{node.Address}:{node.Port}";
        var lazy = _endpointCache.GetOrAdd(
            endpointKey,
            _ => new Lazy<Task<TcpProbeResult>>(
                () => ProbeEndpointAsync(node.Address, node.Port, timeoutMs, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));

        return lazy.Value;
    }

    private static async Task<TcpProbeResult> ProbeEndpointAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out var directIp))
            {
                addresses = new[] { directIp };
            }
            else
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                dnsCts.CancelAfter(timeoutMs);
                addresses = await Dns.GetHostAddressesAsync(host, dnsCts.Token).ConfigureAwait(false);
            }

            if (addresses.Length == 0)
            {
                return new TcpProbeResult(false, -1, "DNS returned no addresses.");
            }

            Exception? lastError = null;
            foreach (var address in addresses.Take(3))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var client = new TcpClient(address.AddressFamily);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(timeoutMs);
                var stopwatch = Stopwatch.StartNew();

                try
                {
                    await client.ConnectAsync(address, port, connectCts.Token).ConfigureAwait(false);
                    stopwatch.Stop();
                    return new TcpProbeResult(true, (int)stopwatch.ElapsedMilliseconds, string.Empty);
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    lastError = ex;
                }
            }

            return new TcpProbeResult(false, -1, lastError?.Message ?? "TCP connection failed.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new TcpProbeResult(false, -1, "TCP timeout.");
        }
        catch (Exception ex)
        {
            return new TcpProbeResult(false, -1, ex.Message);
        }
    }
}

public static class PortAllocator
{
    public static IReadOnlyList<int> ReserveAvailablePorts(int count)
    {
        var listeners = new List<TcpListener>(count);
        var ports = new List<int>(count);

        try
        {
            for (var index = 0; index < count; index++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                listeners.Add(listener);
                ports.Add(((IPEndPoint)listener.LocalEndpoint).Port);
            }
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }

        return ports;
    }
}
