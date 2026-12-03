using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace VpnScanner.Tests.E2E.Contracts;

public sealed record BarryFarSubscriptionSource(int Index, string Name, string PrimaryUrl, string FallbackUrl);

public sealed class BarryFarSubscriptionClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _cacheDirectory;

    public static IReadOnlyList<BarryFarSubscriptionSource> DefaultSources { get; } = CreateDefaultSources();

    public BarryFarSubscriptionClient(HttpClient? httpClient = null, string? cacheDirectory = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _cacheDirectory = cacheDirectory ?? Path.Combine(Path.GetTempPath(), "VpnScannerTestCache");
        if (!Directory.Exists(_cacheDirectory))
        {
            Directory.CreateDirectory(_cacheDirectory);
        }
    }

    public static List<BarryFarSubscriptionSource> CreateDefaultSources()
    {
        var list = new List<BarryFarSubscriptionSource>(19);
        for (int i = 1; i <= 19; i++)
        {
            list.Add(new BarryFarSubscriptionSource(
                i,
                $"Sub{i}.txt",
                $"https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Sub{i}.txt",
                $"https://cdn.jsdelivr.net/gh/barry-far/V2ray-Config@main/Sub{i}.txt"
            ));
        }
        return list;
    }

    public async Task<string> FetchWithFallbackAsync(
        BarryFarSubscriptionSource source,
        bool useCache = true,
        CancellationToken cancellationToken = default)
    {
        var cacheFile = Path.Combine(_cacheDirectory, $"{source.Name}.cache");

        if (useCache && File.Exists(cacheFile))
        {
            var fileInfo = new FileInfo(cacheFile);
            if (fileInfo.Length > 0 && DateTime.UtcNow - fileInfo.LastWriteTimeUtc < TimeSpan.FromHours(1))
            {
                return await File.ReadAllTextAsync(cacheFile, cancellationToken).ConfigureAwait(false);
            }
        }

        // Try primary
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, source.PrimaryUrl);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var content = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (useCache && !string.IsNullOrWhiteSpace(content))
                {
                    await File.WriteAllTextAsync(cacheFile, content, cancellationToken).ConfigureAwait(false);
                }
                return content;
            }
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            // Primary failed, continue to fallback
        }

        // Try fallback CDN
        using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, source.FallbackUrl);
        using var fallbackResp = await _httpClient.SendAsync(fallbackReq, cancellationToken).ConfigureAwait(false);
        fallbackResp.EnsureSuccessStatusCode();

        var fallbackContent = await fallbackResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (useCache && !string.IsNullOrWhiteSpace(fallbackContent))
        {
            await File.WriteAllTextAsync(cacheFile, fallbackContent, cancellationToken).ConfigureAwait(false);
        }
        return fallbackContent;
    }

    public void ClearCache()
    {
        if (Directory.Exists(_cacheDirectory))
        {
            try
            {
                Directory.Delete(_cacheDirectory, true);
                Directory.CreateDirectory(_cacheDirectory);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        // Don't dispose injected client
    }
}
