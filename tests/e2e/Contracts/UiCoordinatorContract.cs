using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VpnScanner.Core;

namespace VpnScanner.Tests.E2E.Contracts;

public enum UiConnectionState
{
    Disconnected,
    Scanning,
    Connecting,
    Connected,
    Disconnecting,
    Error
}

public sealed class UiCoordinatorController : IDisposable
{
    private readonly ThroneBridgeClient _throneBridge;
    private readonly WindowsSystemProxyManager _systemProxy;
    private readonly CancellationTokenSource _cts = new();

    public UiConnectionState State { get; private set; } = UiConnectionState.Disconnected;
    public bool SystemProxyEnabled { get; set; }
    public bool TunEnabled { get; set; }
    public ProxyNode? SelectedNode { get; private set; }
    public List<ProxyNode> CandidateNodes { get; } = new();
    public string? LastError { get; private set; }
    public int ActiveProfileId { get; private set; }

    public UiCoordinatorController(ThroneBridgeClient throneBridge, WindowsSystemProxyManager systemProxy)
    {
        _throneBridge = throneBridge;
        _systemProxy = systemProxy;
    }

    public void SelectNode(ProxyNode? node)
    {
        SelectedNode = node;
    }

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        if (SelectedNode == null)
        {
            LastError = "No configuration selected for connection.";
            return false;
        }

        if (!SystemProxyEnabled && !TunEnabled)
        {
            LastError = "Neither System Proxy nor TUN mode is selected.";
            return false;
        }

        State = UiConnectionState.Connecting;

        try
        {
            // 1. Programmatically transfer config to Throne
            var importRes = await _throneBridge.ImportConfigsAsync(new[] { SelectedNode.RawUri }, ct).ConfigureAwait(false);
            if (!importRes.Success || importRes.Ids.Count == 0)
            {
                LastError = $"Throne import failed: {importRes.Error}";
                State = UiConnectionState.Error;
                return false;
            }

            ActiveProfileId = importRes.Ids[0];

            // 2. Set routing modes
            await _throneBridge.SetModesAsync(TunEnabled, SystemProxyEnabled, ct).ConfigureAwait(false);

            // 3. Connect profile
            var connRes = await _throneBridge.ConnectAsync(ActiveProfileId, ct).ConfigureAwait(false);
            if (!connRes.Success)
            {
                LastError = "Throne connection failed.";
                State = UiConnectionState.Error;
                return false;
            }

            // 4. If system proxy enabled, apply WinINet proxy
            if (SystemProxyEnabled)
            {
                _systemProxy.ApplyProxy("127.0.0.1:2080");
            }

            State = UiConnectionState.Connected;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = UiConnectionState.Error;
            return false;
        }
    }

    public async Task<bool> DisconnectAsync(CancellationToken ct = default)
    {
        State = UiConnectionState.Disconnecting;

        try
        {
            // 1. Clear system proxy if it was enabled
            if (SystemProxyEnabled)
            {
                _systemProxy.ClearAndRestoreProxy();
            }

            // 2. Teardown Throne connection and modes
            await _throneBridge.TeardownAsync(ct).ConfigureAwait(false);

            State = UiConnectionState.Disconnected;
            ActiveProfileId = 0;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = UiConnectionState.Error;
            return false;
        }
    }

    public void OnWindowClosing()
    {
        if (State == UiConnectionState.Connected || State == UiConnectionState.Connecting)
        {
            try
            {
                _systemProxy.ClearAndRestoreProxy();
                _throneBridge.TeardownAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        OnWindowClosing();
        _cts.Dispose();
    }
}
