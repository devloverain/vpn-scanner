using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VpnScanner.Tests.E2E.Mocks;

public sealed class MockSubscriptionServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public bool SimulatePrimaryFailure { get; set; }
    public bool SimulateDualFailure { get; set; }
    public bool SimulateRedirect { get; set; }
    public bool SimulateEmptyResponse { get; set; }
    public bool SimulateMassivePayload { get; set; }

    public int PrimaryHitCount { get; private set; }
    public int FallbackHitCount { get; private set; }

    public MockSubscriptionServer()
    {
        _listener = new HttpListener();
        var rnd = new Random().Next(30001, 45000);
        for (int attempts = 0; attempts < 10; attempts++)
        {
            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{rnd}/");
                _listener.Start();
                Port = rnd;
                break;
            }
            catch
            {
                rnd++;
            }
        }

        StartListening();
    }

    private void StartListening()
    {
        Task.Run(async () =>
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
            var path = req.Url?.AbsolutePath ?? string.Empty;

            if (SimulateDualFailure)
            {
                res.StatusCode = 503;
                WriteText(res, "Service Unavailable");
                return;
            }

            if (path.StartsWith("/primary/", StringComparison.OrdinalIgnoreCase))
            {
                PrimaryHitCount++;
                if (SimulatePrimaryFailure)
                {
                    res.StatusCode = 500;
                    WriteText(res, "Internal Server Error");
                    return;
                }
            }
            else if (path.StartsWith("/cdn/", StringComparison.OrdinalIgnoreCase))
            {
                FallbackHitCount++;
            }

            if (SimulateRedirect && path.EndsWith("/redirect"))
            {
                res.StatusCode = 302;
                res.RedirectLocation = $"{BaseUrl}/primary/target";
                res.Close();
                return;
            }

            if (SimulateEmptyResponse)
            {
                res.StatusCode = 200;
                WriteText(res, "");
                return;
            }

            if (SimulateMassivePayload)
            {
                res.StatusCode = 200;
                var sb = new StringBuilder();
                sb.AppendLine("#profile-title: Massive Test");
                for (int i = 0; i < 10000; i++)
                {
                    sb.AppendLine($"vless://00000000-0000-0000-0000-00000000{i:D4}@10.0.0.1:{10000 + i % 1000}?security=tls&sni=test.com#Node_{i}");
                }
                WriteText(res, sb.ToString());
                return;
            }

            // Normal response with sample configurations
            res.StatusCode = 200;
            var normalBody = @"#profile-title: base64:8J+GkyBHaXQ6YmFycnktZmFyIHwgU3ViMSDwn5Sl
#profile-update-interval: 1
#subscription-userinfo: upload=29; download=12; total=10737418240000000; expire=2546249531
#support-url: https://github.com/barry-far/V2ray-config
vless://00000000-0000-0000-0000-000000000001@1.2.3.4:443?security=reality&sni=example.com&fp=chrome&pbk=abcdef123456#SampleVless
vmess://eyJhZGQiOiIxLjIuMy41IiwicG9ydCI6NDQzLCJpZCI6IjAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAwMiIsIm5ldCI6IndzIiwidGxzIjoidGxzIiwicHMiOiJTYW1wbGVWbWVzcyJ9
trojan://password123@1.2.3.6:443?security=tls&sni=trojan.example.com#SampleTrojan
ss://YWVzLTI1Ni1nY206cGFzc3dvcmRAMS4yLjMuNzo0NDM=#SampleShadowsocks
";
            WriteText(res, normalBody);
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

    private static void WriteText(HttpListenerResponse res, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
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
