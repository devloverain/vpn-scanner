using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VpnScanner.Tests.E2E.Contracts;

public sealed class ImportResult
{
    public bool Success { get; set; }
    public int Count { get; set; }
    public List<int> Ids { get; set; } = new();
    public string? Error { get; set; }
}

public sealed class ModeResult
{
    public bool Success { get; set; }
    public bool Tun { get; set; }
    public bool SystemProxy { get; set; }
}

public sealed class ConnectionResult
{
    public bool Success { get; set; }
    public bool Connected { get; set; }
    public int Profile { get; set; }
}

public sealed class ThroneBridgeClient : IDisposable
{
    private readonly HttpClient _httpClient;
    public string BaseUrl { get; }

    public ThroneBridgeClient(string baseUrl = "http://127.0.0.1:9095", HttpClient? httpClient = null)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task<ImportResult> ImportConfigsAsync(IEnumerable<string> shareLinks, CancellationToken ct = default)
    {
        var text = string.Join("\n", shareLinks);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Share links collection cannot be empty.", nameof(shareLinks));
        }

        var payload = new
        {
            @as = "profiles",
            text = text,
            wait = true
        };

        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _httpClient.PostAsync($"{BaseUrl}/v1/import", content, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            return new ImportResult { Success = false, Error = $"HTTP {(int)resp.StatusCode}: {body}" };
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var result = new ImportResult
        {
            Success = root.GetProperty("success").GetBoolean(),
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

    public async Task<ModeResult> SetModesAsync(bool tun, bool systemProxy, CancellationToken ct = default)
    {
        var payload = new { tun, system_proxy = systemProxy };
        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var req = new HttpRequestMessage(HttpMethod.Put, $"{BaseUrl}/v1/modes") { Content = content };
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to set modes: HTTP {(int)resp.StatusCode} - {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return new ModeResult
        {
            Success = doc.RootElement.GetProperty("success").GetBoolean(),
            Tun = doc.RootElement.TryGetProperty("tun", out var tp) && tp.GetBoolean(),
            SystemProxy = doc.RootElement.TryGetProperty("system_proxy", out var sp) && sp.GetBoolean()
        };
    }

    public async Task<ConnectionResult> ConnectAsync(int profileId, CancellationToken ct = default)
    {
        var payload = new { profile = profileId, wait = true };
        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var req = new HttpRequestMessage(HttpMethod.Put, $"{BaseUrl}/v1/connection") { Content = content };
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to connect: HTTP {(int)resp.StatusCode} - {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return new ConnectionResult
        {
            Success = doc.RootElement.GetProperty("success").GetBoolean(),
            Connected = doc.RootElement.TryGetProperty("connected", out var cp) && cp.GetBoolean(),
            Profile = doc.RootElement.TryGetProperty("profile", out var pp) ? pp.GetInt32() : profileId
        };
    }

    public async Task<bool> DisconnectAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"{BaseUrl}/v1/connection");
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return false;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("success").GetBoolean();
    }

    public async Task<bool> TeardownAsync(CancellationToken ct = default)
    {
        var disconnected = await DisconnectAsync(ct).ConfigureAwait(false);
        var modes = await SetModesAsync(false, false, ct).ConfigureAwait(false);
        return disconnected && !modes.Tun && !modes.SystemProxy;
    }

    public async Task<bool> IsAliveAsync(CancellationToken ct = default)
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

    public void Dispose()
    {
        // Don't dispose injected client
    }
}
