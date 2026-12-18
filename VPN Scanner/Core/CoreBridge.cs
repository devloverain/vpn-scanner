using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VpnScanner.Core;

public sealed class BridgeImportResult
{
    public bool Success { get; set; }
    public int Count { get; set; }
    public List<int> Ids { get; set; } = new();
    public string? Error { get; set; }
}

public sealed class BridgeModeResult
{
    public bool Success { get; set; }
    public bool Tun { get; set; }
    public bool SystemProxy { get; set; }
    public string? Error { get; set; }
}

public sealed class BridgeConnectionResult
{
    public bool Success { get; set; }
    public bool Connected { get; set; }
    public int Profile { get; set; }
    public string? Error { get; set; }
}

public enum RoutingState
{
    Inactive,
    Connecting,
    Active,
    Disconnecting,
    Error
}

public sealed class RoutingSessionInfo
{
    public RoutingState State { get; set; } = RoutingState.Inactive;
    public ProxyNode? Node { get; set; }
    public bool TunEnabled { get; set; }
    public bool SystemProxyEnabled { get; set; }
    public int ProfileId { get; set; }
    public bool UsingBridgeApi { get; set; }
    public string? LocalProxyEndpoint { get; set; }
    public string Remark => Node?.Remark ?? string.Empty;
    public string StatusDescription { get; set; } = "Inactive";
}

/// <summary>
/// Bridge and Process Coordinator between VpnScanner and NetCore.
/// Supports NetCore Remote REST API (http://127.0.0.1:9095) for zero-copy config transfer,
/// TUN mode activation, Windows System Proxy management, and clean teardown.
/// The scanner uses its own local routing processes for Connect.
/// </summary>
public sealed class CoreBridge : IDisposable
{
    private static readonly Lazy<CoreBridge> _lazyInstance = new(() => new CoreBridge());
    public static CoreBridge Instance => _lazyInstance.Value;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _routingGate = new(1);

    private XrayBatchRunner? _localProxy;
    private TunRunner? _localTun;
    private CancellationTokenSource? _watchdogCts;
    private bool _isDisposed;

    public string BaseUrl { get; }
    public RoutingSessionInfo CurrentSession { get; private set; } = new();
    public bool IsRoutingActive => CurrentSession.State == RoutingState.Active;
    public event Action<string>? RoutingFaulted;
    public event Action<RoutingSessionInfo, string>? SessionLost;

    public CoreBridge(string baseUrl = "http://127.0.0.1:9095", HttpClient? httpClient = null)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(6)
            };
            _ownsHttpClient = true;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { StopRoutingSync(); } catch { }
        };
    }

    #region REST API Client

    /// <summary>
    /// Checks if NetCore Remote REST API is responsive.
    /// </summary>
    public async Task<bool> IsBridgeApiAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _httpClient.GetAsync($"{BaseUrl}/v1/status", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Zero-copy config transfer: imports one or more share link URIs into NetCore.
    /// Payload conforms to PROJECT.md: {"as": "profiles", "text": "...", "wait": true}
    /// </summary>
    public async Task<BridgeImportResult> ImportProfilesAsync(IEnumerable<string> shareLinks, CancellationToken ct = default)
    {
        var text = string.Join("\n", shareLinks);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new BridgeImportResult { Success = false, Error = "No share links provided for import." };
        }

        var payload = new
        {
            @as = "profiles",
            text = text,
            wait = true
        };

        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _httpClient.PostAsync($"{BaseUrl}/v1/import", content, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return new BridgeImportResult { Success = false, Error = $"HTTP {(int)resp.StatusCode}: {body}" };
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var result = new BridgeImportResult
            {
                Success = root.TryGetProperty("success", out var sp) && sp.GetBoolean(),
                Count = root.TryGetProperty("count", out var cp) ? cp.GetInt32() : 0
            };

            if (root.TryGetProperty("ids", out var idsProp) && idsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in idsProp.EnumerateArray())
                {
                    result.Ids.Add(elem.GetInt32());
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            return new BridgeImportResult { Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Sets NetCore routing modes (TUN and/or System Proxy).
    /// </summary>
    public async Task<BridgeModeResult> SetModesAsync(bool tun, bool systemProxy, CancellationToken ct = default)
    {
        var payload = new { tun, system_proxy = systemProxy };
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, $"{BaseUrl}/v1/modes") { Content = content };
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return new BridgeModeResult { Success = false, Error = $"HTTP {(int)resp.StatusCode}: {body}" };
            }

            using var doc = JsonDocument.Parse(body);
            return new BridgeModeResult
            {
                Success = doc.RootElement.TryGetProperty("success", out var sp) && sp.GetBoolean(),
                Tun = doc.RootElement.TryGetProperty("tun", out var tp) && tp.GetBoolean(),
                SystemProxy = doc.RootElement.TryGetProperty("system_proxy", out var smp) && smp.GetBoolean()
            };
        }
        catch (Exception ex)
        {
            return new BridgeModeResult { Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Directs NetCore to connect to a specific profile.
    /// </summary>
    public async Task<BridgeConnectionResult> ConnectProfileAsync(int profileId, CancellationToken ct = default)
    {
        var payload = new { profile = profileId, wait = true };
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, $"{BaseUrl}/v1/connection") { Content = content };
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return new BridgeConnectionResult { Success = false, Error = $"HTTP {(int)resp.StatusCode}: {body}" };
            }

            using var doc = JsonDocument.Parse(body);
            return new BridgeConnectionResult
            {
                Success = doc.RootElement.TryGetProperty("success", out var sp) && sp.GetBoolean(),
                Connected = doc.RootElement.TryGetProperty("connected", out var cp) && cp.GetBoolean(),
                Profile = doc.RootElement.TryGetProperty("profile", out var pp) ? pp.GetInt32() : profileId
            };
        }
        catch (Exception ex)
        {
            return new BridgeConnectionResult { Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Disconnects active NetCore connection.
    /// </summary>
    public async Task<bool> DisconnectAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{BaseUrl}/v1/connection");
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("success", out var sp) && sp.GetBoolean();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Clean teardown: disconnects profile and resets modes to disabled.
    /// </summary>
    public async Task<bool> TeardownAsync(CancellationToken ct = default)
    {
        var disc = await DisconnectAsync(ct).ConfigureAwait(false);
        var modes = await SetModesAsync(false, false, ct).ConfigureAwait(false);
        return disc && !modes.Tun && !modes.SystemProxy;
    }

    /// <summary>
    /// Queries NetCore status endpoint.
    /// </summary>
    public async Task<string> GetStatusAsync(CancellationToken ct = default)
    {
        using var resp = await _httpClient.GetAsync($"{BaseUrl}/v1/status", ct).ConfigureAwait(false);
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    #endregion

    #region Process & Driver Coordination

    /// <summary>
    /// Locates NetCore.exe or NetCoreCore.exe in standard build / sibling directories.
    /// </summary>
    public static string? LocateNetCoreExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "NetCore.exe"),
            Path.Combine(baseDir, "NetCoreCore.exe"),
            Path.Combine(baseDir, "..", "..", "..", "..", "NetCore-dev", "build", "Release", "NetCore.exe"),
            Path.Combine(baseDir, "..", "..", "..", "..", "NetCore-dev", "NetCore-dev", "build", "Release", "NetCore.exe"),
            Path.Combine(baseDir, "..", "..", "..", "..", "bin", "NetCore.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NetCore", "NetCore.exe")
        };

        foreach (var c in candidates)
        {
            try
            {
                var full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
            catch { }
        }

        return null;
    }

    /// <summary>
    /// Launches NetCore with a given configuration file.
    /// </summary>
    public static Process? LaunchNetCoreWithConfig(string configPath)
    {
        var exe = LocateNetCoreExecutable();
        if (exe == null) return null;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"\"{configPath}\"",
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
        };

        return Process.Start(psi);
    }

    /// <summary>
    /// Checks if Wintun driver is present on the system.
    /// </summary>
    public static bool IsWintunDriverAvailable()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wintun.dll"),
            Path.Combine(Environment.SystemDirectory, "wintun.dll"),
            Path.Combine(AppContext.BaseDirectory, "Core", "wintun.dll")
        };

        return candidates.Any(File.Exists);
    }

    /// <summary>
    /// Checks if current process is running with Windows Administrator privileges (required for Wintun).
    /// </summary>
    public static bool IsRunningAsAdmin()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    #endregion

    #region Unified Routing Orchestration

    /// <summary>
    /// High-level Unified Routing Orchestrator: routes network traffic through the selected node.
    /// Starts a local proxy core and configures the selected Windows routing mode.
    /// </summary>
    public async Task<RoutingSessionInfo> RouteNodeAsync(
        ProxyNode node,
        bool enableTun,
        bool enableSystemProxy,
        CancellationToken ct = default,
        string? xrayPath = null)
    {
        await _routingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsRoutingActive) return CurrentSession;
            return await StartRoutingAsync(node, enableTun, enableSystemProxy,
                xrayPath ?? ScannerSettings.BundledXrayPath, ct).ConfigureAwait(false);
        }
        finally { _routingGate.Release(); }
    }

    private async Task<RoutingSessionInfo> StartRoutingAsync(
        ProxyNode node, bool enableTun, bool enableSystemProxy, string xrayPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (!enableTun && !enableSystemProxy)
        {
            return new RoutingSessionInfo
            {
                State = RoutingState.Error,
                Node = node,
                StatusDescription = "Neither TUN mode nor System Proxy is enabled. Select at least one routing mode."
            };
        }

        lock (_lock)
        {
            CurrentSession = new RoutingSessionInfo
            {
                State = RoutingState.Connecting,
                Node = node,
                TunEnabled = enableTun,
                SystemProxyEnabled = enableSystemProxy,
                StatusDescription = "Connecting..."
            };
        }

        if (enableTun)
        {
            var tunStage = "Preparing TUN mode";
            try
            {
                DebugLog.Write($"RouteNodeAsync(TUN): connecting to {node.Protocol} {node.Address}:{node.Port} ({node.Remark})");
                if (enableSystemProxy) throw new InvalidOperationException("Choose either TUN or system proxy mode.");
                if (!IsRunningAsAdmin()) throw new InvalidOperationException("TUN mode requires administrator rights. Exit VPN Scanner and run it as administrator.");
                tunStage = "Resolving server address";
                var addresses = IPAddress.TryParse(node.Address, out var literal)
                    ? new[] { literal }
                    : await Dns.GetHostAddressesAsync(node.Address, ct).ConfigureAwait(false);
                var serverAddress = addresses.FirstOrDefault(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    ?? addresses.FirstOrDefault()
                    ?? throw new InvalidOperationException("Could not resolve the selected server.");
                StopLocalProxyCore();
                tunStage = "Starting local Xray proxy";
                _localProxy = await XrayBatchRunner.StartAsync(xrayPath,
                    [new ScanResult(node)], 6000, ct, resolvedServer: serverAddress, activeRouting: true).ConfigureAwait(false);
                var socksPort = _localProxy.Routes[0].LocalPort;
                tunStage = "Verifying proxy route before starting TUN";
                await VerifyProxyHttpsAsync(new WebProxy($"socks5://127.0.0.1:{socksPort}"), ct).ConfigureAwait(false);
                tunStage = "Starting TUN adapter";
                _localTun = await TunRunner.StartAsync(socksPort, serverAddress, ct).ConfigureAwait(false);
                tunStage = "Verifying system traffic through TUN";
                await VerifyTunHttpsAsync(ct).ConfigureAwait(false);
                var startedProxy = _localProxy;
                var startedTun = _localTun;
                RoutingSessionInfo activeSession;
                lock (_lock)
                {
                    activeSession = new RoutingSessionInfo
                    {
                        State = RoutingState.Active, Node = node, TunEnabled = true,
                        LocalProxyEndpoint = $"127.0.0.1:{socksPort}",
                        StatusDescription = $"Active (TUN) - {node.Remark}"
                    };
                    CurrentSession = activeSession;
                }
                if (!startedTun.IsRunning || !startedProxy.IsRunning)
                    throw new InvalidOperationException("TUN or proxy engine stopped during startup.");
                StartWatchdog(startedProxy, startedTun, activeSession);
                return CurrentSession;
            }
            catch (Exception ex)
            {
                DebugLog.WriteException($"RouteNodeAsync(TUN) failed ({tunStage})", ex);
                var failedTun = Interlocked.Exchange(ref _localTun, null);
                if (failedTun != null)
                {
                    var tunErrors = failedTun.GetErrors();
                    if (!string.IsNullOrWhiteSpace(tunErrors))
                        DebugLog.Write($"RouteNodeAsync(TUN) sing-box output:{Environment.NewLine}{tunErrors}");
                    await failedTun.DisposeAsync().ConfigureAwait(false);
                }
                StopLocalProxyCore();
                lock (_lock)
                {
                    CurrentSession = new RoutingSessionInfo { State = RoutingState.Error, Node = node, StatusDescription = $"TUN failed ({tunStage}): {ex.Message}" };
                    return CurrentSession;
                }
            }
        }

        var stage = "Starting the local Xray proxy";
        try
        {
            StopLocalProxyCore();
            var proxy = await XrayBatchRunner.StartAsync(xrayPath,
                [new ScanResult(node)], 6000, ct, httpProxy: true, activeRouting: true).ConfigureAwait(false);
            _localProxy = proxy;
            int port = proxy.Routes[0].LocalPort;

            stage = "Testing the selected route before changing Windows settings";
            await VerifyProxyHttpsAsync(new WebProxy(new Uri($"http://127.0.0.1:{port}")), ct).ConfigureAwait(false);

            stage = "Applying and checking the Windows proxy";
            SystemProxyManager.Instance.ApplyProxy("127.0.0.1", port);
            var windowsProxy = WindowsProxyReadback.RequireManualProxy(port);
            stage = "Testing HTTPS through the configured Windows proxy";
            await VerifyProxyHttpsAsync(windowsProxy, ct).ConfigureAwait(false);
            _ = WindowsProxyReadback.RequireManualProxy(port);
            if (!proxy.IsRunning) throw new InvalidOperationException("Xray stopped during startup.");

            RoutingSessionInfo activeSession;
            lock (_lock)
            {
                activeSession = new RoutingSessionInfo
                {
                    State = RoutingState.Active, Node = node, SystemProxyEnabled = true,
                    LocalProxyEndpoint = $"127.0.0.1:{port}",
                    StatusDescription = "Windows proxy and HTTPS access verified"
                };
                CurrentSession = activeSession;
            }
            DebugLog.Write($"Windows proxy and HTTPS access verified at 127.0.0.1:{port}.");
            StartWatchdog(proxy, tun: null, activeSession);
            return CurrentSession;
        }
        catch (Exception ex)
        {
            DebugLog.WriteException(stage, ex);
            var description = $"{stage}: {ex.Message}";
            try { SystemProxyManager.Instance.ClearAndRestoreProxy(); }
            catch (Exception restoreError)
            {
                DebugLog.WriteException("Restoring Windows proxy after connection failure", restoreError);
                description += $" Previous proxy settings could not be restored: {restoreError.Message}";
            }
            StopLocalProxyCore();
            return CurrentSession = new RoutingSessionInfo { State = RoutingState.Error, Node = node, StatusDescription = description };
        }
    }

    private static async Task VerifyProxyHttpsAsync(IWebProxy proxy, CancellationToken token)
    {
        using var handler = new HttpClientHandler { UseProxy = true, Proxy = proxy, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
        using var attempts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new[] { new ScannerSettings().LatencyUrl, "https://www.cloudflare.com/cdn-cgi/trace" }
            .Select(url => CheckAsync(url)).ToList();
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending).ConfigureAwait(false);
            if (await completed.ConfigureAwait(false))
            {
                await attempts.CancelAsync().ConfigureAwait(false);
                return;
            }
            pending.Remove(completed);
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Neither HTTPS check succeeded. Try another server or check your internet connection.");

        async Task<bool> CheckAsync(string url)
        {
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, attempts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    DebugLog.Write($"Proxy HTTPS check at {new Uri(url).Host}: HTTP {(int)response.StatusCode}.");
                return response.IsSuccessStatusCode;
            }
            catch (HttpRequestException ex)
            {
                DebugLog.Write($"Proxy HTTPS check at {new Uri(url).Host}: {ex.HttpRequestError}.");
                return false;
            }
            catch (OperationCanceledException)
            {
                if (!attempts.IsCancellationRequested) DebugLog.Write($"Proxy HTTPS check at {new Uri(url).Host}: timed out.");
                return false;
            }
        }
    }

    private static async Task VerifyTunHttpsAsync(CancellationToken token)
    {
        var urls = new[] { new ScannerSettings().LatencyUrl, "https://www.cloudflare.com/cdn-cgi/trace" };
        for (int round = 1; round <= 2; round++)
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.Zero
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            using var attempts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = urls.Select(url => CheckAsync(client, url, round, attempts.Token)).ToList();
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                if (await completed.ConfigureAwait(false))
                {
                    await attempts.CancelAsync().ConfigureAwait(false);
                    return;
                }
                pending.Remove(completed);
            }
            token.ThrowIfCancellationRequested();
            if (round < 2)
                await Task.Delay(1000, token).ConfigureAwait(false);
        }

        throw new InvalidOperationException("TUN started but could not verify system traffic. Try another server or check your firewall/network settings.");

        static async Task<bool> CheckAsync(HttpClient client, string url, int round, CancellationToken ct)
        {
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    DebugLog.Write($"TUN HTTPS check (round {round}) at {new Uri(url).Host}: HTTP {(int)response.StatusCode}.");
                return response.IsSuccessStatusCode;
            }
            catch (HttpRequestException ex)
            {
                DebugLog.Write($"TUN HTTPS check (round {round}) at {new Uri(url).Host}: {ex.HttpRequestError} ({ex.Message}).");
                return false;
            }
            catch (OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                    DebugLog.Write($"TUN HTTPS check (round {round}) at {new Uri(url).Host}: timed out.");
                return false;
            }
        }
    }

    private void StartWatchdog(XrayBatchRunner proxy, TunRunner? tun, RoutingSessionInfo session)
    {
        StopWatchdog();
        var cts = new CancellationTokenSource();
        _watchdogCts = cts;
        _ = WatchActiveSessionAsync(proxy, tun, session, cts.Token);
    }

    private void StopWatchdog()
    {
        var previous = Interlocked.Exchange(ref _watchdogCts, null);
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    private async Task WatchActiveSessionAsync(
        XrayBatchRunner proxy,
        TunRunner? tun,
        RoutingSessionInfo session,
        CancellationToken ct)
    {
        var networkChanged = 0;
        void OnNetworkChanged(object? sender, EventArgs e) => Interlocked.Exchange(ref networkChanged, 1);
        void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Interlocked.Exchange(ref networkChanged, 1);

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;

        var consecutiveFailures = 0;
        var lastProbeTick = Environment.TickCount64;
        const int ProbeIntervalMs = 20_000;
        const int MaxConsecutiveFailures = 3;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

                string? faultReason = null;

                await _routingGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(_localProxy, proxy) ||
                        (tun != null && !ReferenceEquals(_localTun, tun)) ||
                        !IsRoutingActive)
                    {
                        return;
                    }

                    if (!proxy.IsRunning)
                    {
                        faultReason = tun != null
                            ? "The proxy engine (Xray) stopped unexpectedly in TUN mode."
                            : "The proxy engine stopped. The previous Windows proxy settings were restored.";
                    }
                    else if (tun != null && !tun.IsRunning)
                    {
                        faultReason = "The TUN engine stopped unexpectedly. Routing was disconnected.";
                    }
                }
                finally { _routingGate.Release(); }

                if (faultReason == null)
                {
                    var now = Environment.TickCount64;
                    var netTriggered = Interlocked.Exchange(ref networkChanged, 0) == 1;
                    if (netTriggered || now - lastProbeTick >= ProbeIntervalMs)
                    {
                        if (netTriggered)
                        {
                            // Brief grace period for Wi-Fi/Ethernet handoff before probing.
                            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                        }

                        lastProbeTick = Environment.TickCount64;
                        var port = proxy.Routes[0].LocalPort;
                        var healthy = await ProbeLocalProxyHealthAsync(port, isSocks: tun != null, ct).ConfigureAwait(false);
                        if (healthy)
                        {
                            consecutiveFailures = 0;
                        }
                        else
                        {
                            consecutiveFailures++;
                            DebugLog.Write($"Watchdog health check failed ({consecutiveFailures}/{MaxConsecutiveFailures}) on port {port}.");
                            if (consecutiveFailures >= MaxConsecutiveFailures)
                            {
                                faultReason = "The active VPN route stopped responding (3 consecutive health checks failed).";
                            }
                            else
                            {
                                // Retry sooner on failure (after 4s instead of waiting a full 20s).
                                lastProbeTick = Environment.TickCount64 - (ProbeIntervalMs - 4_000);
                            }
                        }
                    }
                }

                if (faultReason != null)
                {
                    await _routingGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    bool restored;
                    try
                    {
                        if (!ReferenceEquals(_localProxy, proxy) ||
                            (tun != null && !ReferenceEquals(_localTun, tun)) ||
                            !IsRoutingActive)
                        {
                            return;
                        }
                        restored = await StopRoutingCoreAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    finally { _routingGate.Release(); }

                    var finalMessage = restored ? faultReason : CurrentSession.StatusDescription;
                    if (SessionLost != null)
                        SessionLost.Invoke(session, finalMessage);
                    else
                        RoutingFaulted?.Invoke(finalMessage);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown/disconnect.
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        }
    }

    private static async Task<bool> ProbeLocalProxyHealthAsync(int port, bool isSocks, CancellationToken ct)
    {
        var proxyUri = isSocks ? $"socks5://127.0.0.1:{port}" : $"http://127.0.0.1:{port}";
        using var handler = new HttpClientHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(proxyUri),
            AllowAutoRedirect = false
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        var urls = new[] { "https://cp.cloudflare.com/generate_204", "https://www.google.com/generate_204" };
        foreach (var url in urls)
        {
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return false;
    }

    /// <summary>
    /// Checks the public exit seen through the active proxy endpoint, independently of scan-time GeoIP.
    /// </summary>
    public async Task<GeoLookupResult> LookupConnectedExitAsync(CancellationToken ct = default)
    {
        var endpoint = CurrentSession.LocalProxyEndpoint;
        if (!IsRoutingActive || string.IsNullOrWhiteSpace(endpoint))
            return new GeoLookupResult(false, string.Empty, string.Empty, string.Empty, "No active proxy endpoint");
        if (CurrentSession.TunEnabled && _localProxy != null)
            return await new HttpProbeService().LookupGeoAsync(_localProxy.Routes[0].LocalPort,
                CurrentSession.Node?.Address ?? string.Empty, new ScannerSettings { GeoLookupMode = GeoLookupMode.ProxyTunnel }, ct).ConfigureAwait(false);
        return await new HttpProbeService()
            .LookupGeoViaHttpProxyAsync(endpoint, perProviderTimeoutSeconds: 2, cancellationToken: ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Stops active routing, releases proxy settings, terminates spawned cores, and restores clean network state.
    /// </summary>
    public async Task<bool> StopRoutingAsync(CancellationToken ct = default)
    {
        await _routingGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await StopRoutingCoreAsync(ct).ConfigureAwait(false); }
        finally { _routingGate.Release(); }
    }

    private async Task<bool> StopRoutingCoreAsync(CancellationToken ct)
    {
        StopWatchdog();
        var wasBridge = CurrentSession.UsingBridgeApi;
        lock (_lock)
        {
            CurrentSession = new RoutingSessionInfo
            {
                State = RoutingState.Disconnecting,
                StatusDescription = "Disconnecting..."
            };
        }

        try
        {
            // 1. Cleanly restore Windows System Proxy
            SystemProxyManager.Instance.ClearAndRestoreProxy();

            // 2. Disconnect NetCore REST session if connected
            if (wasBridge)
            {
                await TeardownAsync(ct).ConfigureAwait(false);
            }

            // 3. Stop local child core process if active
            var tun = Interlocked.Exchange(ref _localTun, null);
            if (tun != null) await tun.DisposeAsync().ConfigureAwait(false);
            StopLocalProxyCore();

            lock (_lock)
            {
                CurrentSession = new RoutingSessionInfo
                {
                    State = RoutingState.Inactive,
                    StatusDescription = "Routing: Inactive (Settings Restored)"
                };
            }

            return true;
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Stopping routing", ex);
            var tun = Interlocked.Exchange(ref _localTun, null);
            if (tun != null) await tun.DisposeAsync().ConfigureAwait(false);
            StopLocalProxyCore();
            lock (_lock)
            {
                CurrentSession = new RoutingSessionInfo
                {
                    State = RoutingState.Error,
                    StatusDescription = $"Disconnection error: {ex.Message}"
                };
            }
            return false;
        }
    }

    private void StopRoutingSync()
    {
        StopWatchdog();
        try { SystemProxyManager.Instance.ClearAndRestoreProxy(); }
        catch (Exception ex) { DebugLog.WriteException("Restoring the Windows proxy during shutdown", ex); }
        var tun = Interlocked.Exchange(ref _localTun, null);
        try { tun?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        finally { StopLocalProxyCore(); }
    }

    private void StopLocalProxyCore()
    {
        var proxy = Interlocked.Exchange(ref _localProxy, null);
        if (proxy != null) proxy.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    #endregion

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        StopRoutingSync();

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
