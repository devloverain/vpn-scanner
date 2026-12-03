using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VpnScanner.Tests.E2E.Mocks;

public sealed class MockThroneServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenTask;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public List<string> ReceivedImports { get; } = new();
    public List<string> ReceivedModes { get; } = new();
    public List<string> ReceivedConnections { get; } = new();
    public int DisconnectCallCount { get; private set; }

    public bool SimulateErrorOnImport { get; set; }
    public int ErrorStatusCode { get; set; } = 400;

    public bool IsTunActive { get; private set; }
    public bool IsSystemProxyActive { get; private set; }
    public bool IsConnected { get; private set; }
    public int ActiveProfileId { get; private set; }

    public MockThroneServer(int preferredPort = 9095)
    {
        _listener = new HttpListener();
        int port = preferredPort;

        for (int attempts = 0; attempts < 10; attempts++)
        {
            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                _listener.Start();
                Port = port;
                break;
            }
            catch (HttpListenerException)
            {
                port++;
            }
        }

        if (!_listener.IsListening)
        {
            // fallback to random dynamic port
            var rnd = new Random().Next(10000, 30000);
            _listener.Prefixes.Clear();
            _listener.Prefixes.Add($"http://127.0.0.1:{rnd}/");
            _listener.Start();
            Port = rnd;
        }

        StartListening();
    }

    private void StartListening()
    {
        _listenTask = Task.Run(async () =>
        {
            while (!_cts.Token.IsCancellationRequested && _listener.IsListening)
            {
                try
                {
                    var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleRequest(ctx));
                }
                catch
                {
                    break;
                }
            }
        }, _cts.Token);
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var res = ctx.Response;
            var path = req.Url?.AbsolutePath.ToLowerInvariant() ?? string.Empty;
            var method = req.HttpMethod.ToUpperInvariant();

            res.Headers.Add("Content-Type", "application/json");

            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            var body = reader.ReadToEnd();

            if (path == "/v1/import" && method == "POST")
            {
                if (SimulateErrorOnImport)
                {
                    res.StatusCode = ErrorStatusCode;
                    WriteJson(res, new { success = false, error = "Simulated Import Error" });
                    return;
                }

                lock (ReceivedImports)
                {
                    ReceivedImports.Add(body);
                }

                int count = 1;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("text", out var textProp))
                    {
                        var lines = textProp.GetString()?.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                        count = Math.Max(1, lines?.Length ?? 1);
                    }
                }
                catch { }

                var ids = new List<int>();
                for (int i = 1; i <= count; i++) ids.Add(i);

                res.StatusCode = 200;
                WriteJson(res, new { success = true, count, ids });
                return;
            }

            if (path == "/v1/modes" && method == "PUT")
            {
                lock (ReceivedModes)
                {
                    ReceivedModes.Add(body);
                }

                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("tun", out var tunProp))
                        IsTunActive = tunProp.GetBoolean();
                    if (doc.RootElement.TryGetProperty("system_proxy", out var spProp))
                        IsSystemProxyActive = spProp.GetBoolean();
                }
                catch { }

                res.StatusCode = 200;
                WriteJson(res, new { success = true, tun = IsTunActive, system_proxy = IsSystemProxyActive });
                return;
            }

            if (path == "/v1/connection" && method == "PUT")
            {
                lock (ReceivedConnections)
                {
                    ReceivedConnections.Add(body);
                }

                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("profile", out var profProp))
                        ActiveProfileId = profProp.GetInt32();
                }
                catch { }

                IsConnected = true;
                res.StatusCode = 200;
                WriteJson(res, new { success = true, connected = true, profile = ActiveProfileId });
                return;
            }

            if (path == "/v1/connection" && method == "DELETE")
            {
                DisconnectCallCount++;
                IsConnected = false;
                res.StatusCode = 200;
                WriteJson(res, new { success = true, connected = false });
                return;
            }

            if (path == "/v1/status" && method == "GET")
            {
                res.StatusCode = 200;
                WriteJson(res, new
                {
                    status = "running",
                    connected = IsConnected,
                    tun = IsTunActive,
                    system_proxy = IsSystemProxyActive,
                    active_profile = ActiveProfileId
                });
                return;
            }

            res.StatusCode = 404;
            WriteJson(res, new { error = "Not found" });
        }
        catch
        {
            try
            {
                ctx.Response.StatusCode = 500;
                ctx.Response.Close();
            }
            catch { }
        }
    }

    private static void WriteJson(HttpListenerResponse res, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        res.ContentLength64 = bytes.Length;
        res.OutputStream.Write(bytes, 0, bytes.Length);
        res.OutputStream.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            if (_listener.IsListening)
                _listener.Stop();
            _listener.Close();
        }
        catch { }
        _cts.Dispose();
    }
}
