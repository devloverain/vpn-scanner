using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace VpnScanner.Core;

/// <summary>
/// Represents a single subscription source with dual-endpoint resilience and local caching.
/// </summary>
public sealed class SubscriptionSource
{
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string PrimaryUrl { get; set; } = string.Empty;
    public string? FallbackUrl { get; set; }
    public bool Enabled { get; set; } = true;
    public string? CustomCacheFileName { get; set; }

    public SubscriptionSource() { }

    public SubscriptionSource(
        string name,
        string primaryUrl,
        string? fallbackUrl = null,
        bool enabled = true,
        string? cacheFileName = null,
        string category = "")
    {
        Name = name;
        PrimaryUrl = primaryUrl;
        FallbackUrl = fallbackUrl;
        Enabled = enabled;
        CustomCacheFileName = cacheFileName;
        Category = category;
    }

    /// <summary>
    /// Generates a sanitized local cache file name (e.g. Sub1.txt).
    /// </summary>
    public string GetSafeCacheFileName()
    {
        if (!string.IsNullOrWhiteSpace(CustomCacheFileName))
        {
            return CustomCacheFileName;
        }

        var uriOrName = !string.IsNullOrWhiteSpace(PrimaryUrl) ? PrimaryUrl : Name;
        try
        {
            if (Uri.TryCreate(uriOrName, UriKind.Absolute, out var uri))
            {
                var fileName = Path.GetFileName(uri.LocalPath);
                if (fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    return fileName;
                }
            }
        }
        catch
        {
            // fallback to regex sanitization
        }

        var safe = Regex.Replace(Name, @"[^a-zA-Z0-9_\-\.]", "_");
        return string.IsNullOrWhiteSpace(safe) ? "subscription.txt" : $"{safe}.txt";
    }
}

/// <summary>
/// Result of an individual subscription source download attempt.
/// </summary>
public sealed class SubscriptionFetchResult
{
    public required SubscriptionSource Source { get; init; }
    public required bool Success { get; init; }
    public string Content { get; init; } = string.Empty;
    public string EndpointUsed { get; init; } = "None"; // "Primary", "Fallback", "LocalCache", "LocalFile"
    public bool FromCache { get; init; }
    public string? ErrorMessage { get; init; }
    public TimeSpan Elapsed { get; init; }
    public int ConfigsFound { get; set; }
}

/// <summary>
/// Progress reporting payload for multi-subscription downloads.
/// </summary>
public sealed class SubscriptionDownloadProgress
{
    public int CompletedSources { get; init; }
    public int TotalSources { get; init; }
    public int SuccessfulSources { get; init; }
    public int FailedSources { get; init; }
    public string CurrentSourceName { get; init; } = string.Empty;
    public string CurrentItemStatus { get; init; } = string.Empty;
    public int TotalNodesParsedSoFar { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// High-throughput, dual-endpoint resilient subscription downloading and caching service.
/// </summary>
public sealed class SubscriptionService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _cacheDirectory;

    public string CacheDirectory => _cacheDirectory;

    public SubscriptionService(string? cacheDirectory = null)
    {
        _cacheDirectory = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VpnScanner",
            "subscriptions");
        EnsureCacheDirectoryExists();

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("VpnScanner/1.0");
    }

    private void EnsureCacheDirectoryExists()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                Directory.CreateDirectory(_cacheDirectory);
            }
        }
        catch
        {
            // Fallback to MyDocuments if AppContext.BaseDirectory is read-only
            try
            {
                var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VpnScanner", "subscriptions");
                Directory.CreateDirectory(fallback);
            }
            catch
            {
                // Ignore directory creation error in restricted sandbox
            }
        }
    }

    /// <summary>
    /// Generates all 19 Barry-Far subscriptions (Sub1.txt to Sub19.txt) with dual GitHub raw + jsDelivr CDN endpoints.
    /// </summary>
    public static IReadOnlyList<SubscriptionSource> GetBarryFarDefaultSources()
    {
        var categories = new[]
        {
            "Hysteria2 & Shadowsocks",
            "Shadowsocks Dedicated",
            "Shadowsocks & Trojan",
            "Trojan Dedicated",
            "VLESS & Trojan",
            "VLESS Batch 1",
            "VLESS Batch 2",
            "VLESS Batch 3",
            "VLESS Batch 4",
            "VLESS Batch 5",
            "VLESS Batch 6",
            "VLESS Batch 7",
            "VLESS Batch 8",
            "VLESS Batch 9",
            "VLESS Batch 10",
            "VLESS Batch 11",
            "VMess & VLESS",
            "Mixed Protocols (All)",
            "Mixed Protocols (Compact)"
        };

        var sources = new List<SubscriptionSource>(19);
        for (int i = 1; i <= 19; i++)
        {
            var cat = (i - 1 < categories.Length) ? categories[i - 1] : "Mixed";
            sources.Add(new SubscriptionSource(
                name: $"Sub {i}",
                primaryUrl: $"https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Sub{i}.txt",
                fallbackUrl: $"https://cdn.jsdelivr.net/gh/barry-far/V2ray-Config@main/Sub{i}.txt",
                enabled: true,
                cacheFileName: $"Sub{i}.txt",
                category: cat
            ));
        }
        return sources;
    }

    /// <summary>
    /// Downloads all specified sources concurrently with controlled concurrency, error isolation, and progress reporting.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionFetchResult>> DownloadAllAsync(
        IReadOnlyList<SubscriptionSource> sources,
        IProgress<SubscriptionDownloadProgress>? progress = null,
        int maxConcurrency = 6,
        CancellationToken cancellationToken = default)
    {
        if (sources.Count == 0)
        {
            return Array.Empty<SubscriptionFetchResult>();
        }

        var results = new SubscriptionFetchResult[sources.Count];
        int completed = 0;
        int successful = 0;
        int failed = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxConcurrency, 1, 16),
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, sources.Count),
            parallelOptions,
            async (index, ct) =>
            {
                var source = sources[index];
                SubscriptionFetchResult result;
                try
                {
                    result = await DownloadSourceAsync(source, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Error isolation: an exception in one source does NOT abort others
                    result = new SubscriptionFetchResult
                    {
                        Source = source,
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }

                results[index] = result;

                var done = Interlocked.Increment(ref completed);
                if (result.Success)
                {
                    Interlocked.Increment(ref successful);
                }
                else
                {
                    Interlocked.Increment(ref failed);
                }

                var statusPill = result.Success
                    ? (result.FromCache ? "Loaded (Cache)" : $"Loaded ({result.EndpointUsed})")
                    : "Failed";

                progress?.Report(new SubscriptionDownloadProgress
                {
                    CompletedSources = done,
                    TotalSources = sources.Count,
                    SuccessfulSources = Volatile.Read(ref successful),
                    FailedSources = Volatile.Read(ref failed),
                    CurrentSourceName = source.Name,
                    CurrentItemStatus = statusPill,
                    Message = $"{source.Name}: {statusPill}"
                });
            }).ConfigureAwait(false);

        return results;
    }

    /// <summary>
    /// Executes the 3-tier resilience cascade: Primary URL -> Fallback URL -> Local Disk Cache.
    /// </summary>
    public async Task<SubscriptionFetchResult> DownloadSourceAsync(
        SubscriptionSource source,
        CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var cacheFilePath = Path.Combine(_cacheDirectory, source.GetSafeCacheFileName());

        // Tier 0: Direct local file path
        if (File.Exists(source.PrimaryUrl))
        {
            var content = await File.ReadAllTextAsync(source.PrimaryUrl, cancellationToken).ConfigureAwait(false);
            return new SubscriptionFetchResult
            {
                Source = source,
                Success = true,
                Content = content,
                EndpointUsed = "LocalFile",
                FromCache = false,
                Elapsed = sw.Elapsed
            };
        }

        string? primaryError = null;
        string? fallbackError = null;

        // Tier 1: Try Primary Endpoint (e.g. GitHub raw)
        if (!string.IsNullOrWhiteSpace(source.PrimaryUrl) && Uri.TryCreate(source.PrimaryUrl, UriKind.Absolute, out _))
        {
            try
            {
                var content = await FetchUrlContentAsync(source.PrimaryUrl, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    await TrySaveToCacheAsync(cacheFilePath, content, cancellationToken).ConfigureAwait(false);
                    return new SubscriptionFetchResult
                    {
                        Source = source,
                        Success = true,
                        Content = content,
                        EndpointUsed = "Primary",
                        FromCache = false,
                        Elapsed = sw.Elapsed
                    };
                }
            }
            catch (Exception ex)
            {
                primaryError = ex.Message;
            }
        }

        // Tier 2: Try Fallback Endpoint (e.g. jsDelivr CDN)
        if (!string.IsNullOrWhiteSpace(source.FallbackUrl) && Uri.TryCreate(source.FallbackUrl, UriKind.Absolute, out _))
        {
            try
            {
                var content = await FetchUrlContentAsync(source.FallbackUrl, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    await TrySaveToCacheAsync(cacheFilePath, content, cancellationToken).ConfigureAwait(false);
                    return new SubscriptionFetchResult
                    {
                        Source = source,
                        Success = true,
                        Content = content,
                        EndpointUsed = "Fallback",
                        FromCache = false,
                        Elapsed = sw.Elapsed
                    };
                }
            }
            catch (Exception ex)
            {
                fallbackError = ex.Message;
            }
        }

        // Tier 3: Try Local Disk Cache
        if (File.Exists(cacheFilePath))
        {
            try
            {
                var cachedContent = await File.ReadAllTextAsync(cacheFilePath, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(cachedContent))
                {
                    return new SubscriptionFetchResult
                    {
                        Source = source,
                        Success = true,
                        Content = cachedContent,
                        EndpointUsed = "LocalCache",
                        FromCache = true,
                        ErrorMessage = $"Online fetch failed ({primaryError ?? fallbackError}). Using local disk cache.",
                        Elapsed = sw.Elapsed
                    };
                }
            }
            catch
            {
                // Cache read failed, proceed to failure result
            }
        }

        // All 3 tiers failed
        return new SubscriptionFetchResult
        {
            Source = source,
            Success = false,
            EndpointUsed = "None",
            ErrorMessage = $"All endpoints failed. Primary: [{primaryError}]; Fallback: [{fallbackError}]; No valid disk cache.",
            Elapsed = sw.Elapsed
        };
    }

    private async Task<string> FetchUrlContentAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task TrySaveToCacheAsync(string path, string content, CancellationToken cancellationToken)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir != null && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            await File.WriteAllTextAsync(path, content, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Non-critical cache write error shouldn't crash pipeline
        }
    }

    /// <summary>
    /// Backwards compatibility method for single URL or local file path.
    /// </summary>
    public async Task<string> DownloadAsync(string urlOrPath, CancellationToken cancellationToken)
    {
        var source = new SubscriptionSource("Custom", urlOrPath);
        var result = await DownloadSourceAsync(source, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException($"Failed to download subscription: {result.ErrorMessage}");
        }
        return result.Content;
    }

    public void Dispose() => _httpClient.Dispose();
}
