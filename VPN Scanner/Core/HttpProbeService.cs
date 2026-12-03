using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace VpnScanner.Core;

public sealed class HttpProbeService
{
    private const string FreeGeoUrl = "https://free.freeipapi.com/api/v1/json";
    private static readonly (string Name, string Url)[] GeoProviders =
    [
        ("FreeIPAPI", FreeGeoUrl),
        ("IPWhoIS", "https://ipwho.is/"),
        ("IP-API", "http://ip-api.com/json/?fields=status,country,countryCode,city,query,message")
    ];
    private static readonly string[] ExitIpUrls =
    [
        "https://api.ipify.org?format=json",
        "https://checkip.amazonaws.com/",
        "https://ifconfig.me/ip"
    ];
    private static readonly ConcurrentDictionary<string, DateTimeOffset> GeoProviderCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (GeoLookupResult Result, DateTimeOffset CachedAt)> GeoCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan GeoCacheLifetime = TimeSpan.FromHours(12);
    /// <summary>
    /// Tests real HTTP connectivity through the candidate SOCKS route.
    /// The decision is made as soon as the configured pass/fail result can no longer change.
    /// Instagram probing begins after the first successful HTTP response and overlaps any
    /// remaining validation request, avoiding an extra serial wait for healthy routes.
    /// </summary>
    public async Task<FunctionalProbeResult> MeasureFunctionalAsync(
        int socksPort,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        var maxDurationSeconds = Math.Max(15, settings.HttpTimeoutSeconds * 2);
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(TimeSpan.FromSeconds(maxDurationSeconds));
        var timeoutToken = overallCts.Token;

        try
        {
            var successful = 0;
            var attempted = 0;
            var latencies = new List<int>(settings.LatencyAttempts);
            var errors = new List<string>();

            Task<bool>? instagramTask = null;
            Task<(bool Ready, double? DownloadMbps, double? UploadMbps)>? telegramTask = null;
            Task<(bool Ready, double? StreamMbps, int? TtfbMs)>? youtubeTask = null;

            using var client = CreateClient(socksPort, settings.HttpTimeoutSeconds);

            for (var attempt = 0; attempt < settings.LatencyAttempts; attempt++)
            {
                timeoutToken.ThrowIfCancellationRequested();

                var outcome = await SendLatencyAttemptAsync(
                    client,
                    settings.LatencyUrl,
                    timeoutToken).ConfigureAwait(false);

                attempted++;
                if (outcome.Success)
                {
                    successful++;
                    latencies.Add(outcome.LatencyMs);

                    // Start service probes after the route proves basic HTTP connectivity.
                    // Tasks overlap remaining latency validation attempts.
                    if (settings.TestInstagram && instagramTask is null)
                    {
                        instagramTask = TestInstagramAsync(socksPort, settings, timeoutToken);
                    }
                    if (settings.TestTelegram && telegramTask is null)
                    {
                        telegramTask = TestTelegramAsync(socksPort, settings, timeoutToken);
                    }
                    if (settings.TestYouTubeStream && youtubeTask is null)
                    {
                        youtubeTask = TestYouTubeStreamAsync(socksPort, settings, timeoutToken);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(outcome.Error))
                {
                    errors.Add(outcome.Error);
                }

                var remainingAttempts = settings.LatencyAttempts - attempted;

                if (successful >= settings.MinimumSuccessfulRequests
                    || successful + remainingAttempts < settings.MinimumSuccessfulRequests)
                {
                    break;
                }

                if (remainingAttempts > 0)
                {
                    await Task.Delay(20, timeoutToken).ConfigureAwait(false);
                }
            }

            var passed = successful >= settings.MinimumSuccessfulRequests;

            var jitterMs = 0;
            if (latencies.Count > 1)
            {
                var avg = latencies.Average();
                var sumOfSquares = latencies.Sum(d => Math.Pow(d - avg, 2));
                jitterMs = (int)Math.Round(Math.Sqrt(sumOfSquares / latencies.Count));
            }

            var packetLossPercent = attempted > 0
                ? Math.Round((attempted - successful) * 100.0 / attempted, 1)
                : 0.0;

            var stability = "Stable";
            if (packetLossPercent >= 25.0)
            {
                stability = "High Loss";
            }
            else if (jitterMs > settings.MaxAllowedJitterMs || packetLossPercent > 0)
            {
                stability = "Unstable";
            }

            if (passed && settings.EnableStabilityCheck)
            {
                if (jitterMs > settings.MaxAllowedJitterMs || packetLossPercent > 15.0)
                {
                    passed = false;
                    errors.Add($"Unstable connection (Jitter: {jitterMs} ms > {settings.MaxAllowedJitterMs} ms, Loss: {packetLossPercent}%)");
                }
            }

            bool? instagramReady = null;
            bool? telegramReady = null;
            double? telegramSpeedMbps = null;
            double? telegramUploadMbps = null;
            bool? youTubeReady = null;
            double? youTubeStreamMbps = null;
            int? youTubeTtfbMs = null;

            if (passed)
            {
                if (settings.TestInstagram)
                {
                    instagramTask ??= TestInstagramAsync(socksPort, settings, timeoutToken);
                    instagramReady = await instagramTask.ConfigureAwait(false);
                }

                if (settings.TestTelegram)
                {
                    telegramTask ??= TestTelegramAsync(socksPort, settings, timeoutToken);
                    var tgRes = await telegramTask.ConfigureAwait(false);
                    telegramReady = tgRes.Ready;
                    telegramSpeedMbps = tgRes.DownloadMbps;
                    telegramUploadMbps = tgRes.UploadMbps;
                }

                if (settings.TestYouTubeStream)
                {
                    youtubeTask ??= TestYouTubeStreamAsync(socksPort, settings, timeoutToken);
                    var ytRes = await youtubeTask.ConfigureAwait(false);
                    youTubeReady = ytRes.Ready;
                    youTubeStreamMbps = ytRes.StreamMbps;
                    youTubeTtfbMs = ytRes.TtfbMs;
                }
            }

            return new FunctionalProbeResult(
                passed,
                latencies.Count > 0 ? latencies.Min() : -1,
                successful,
                attempted,
                jitterMs,
                packetLossPercent,
                stability,
                instagramReady,
                telegramReady,
                telegramSpeedMbps,
                telegramUploadMbps,
                youTubeReady,
                youTubeStreamMbps,
                youTubeTtfbMs,
                passed ? string.Empty : string.Join(" | ", errors.Take(2)));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new FunctionalProbeResult(
                false,
                -1,
                0,
                0,
                0,
                100.0,
                "Untested",
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                "Functional test timed out");
        }
    }

    private static async Task<(bool Success, int LatencyMs, string Error)> SendLatencyAttemptAsync(
        HttpClient client,
        string latencyUrl,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AddCacheBuster(latencyUrl));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124 Safari/537.36");

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if ((int)response.StatusCode is >= 200 and < 400)
            {
                return (true, Math.Max(1, (int)stopwatch.ElapsedMilliseconds), string.Empty);
            }

            return (false, -1, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is (HttpRequestException or TaskCanceledException or IOException))
        {
            stopwatch.Stop();
            return (false, -1, ex.Message);
        }
    }

    public async Task<bool> TestInstagramAsync(
        int socksPort,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.TestInstagram)
        {
            return false;
        }

        using var client = CreateClient(socksPort, settings.HttpTimeoutSeconds);
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.InstagramUrl);
        request.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124 Safari/537.36");
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.8");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        try
        {
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            var code = (int)response.StatusCode;
            return code is >= 200 and < 400;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Ready, double? DownloadMbps, double? UploadMbps)> TestTelegramAsync(
        int socksPort,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.TestTelegram)
        {
            return (false, null, null);
        }

        try
        {
            using var client = CreateClient(socksPort, Math.Min(settings.HttpTimeoutSeconds, 10));

            // 1. Download probe
            using var downReq = new HttpRequestMessage(HttpMethod.Get, AddCacheBuster(settings.TelegramDownloadUrl));
            downReq.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124 Safari/537.36");
            downReq.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

            var sw = Stopwatch.StartNew();
            using var downResp = await client.SendAsync(downReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!downResp.IsSuccessStatusCode)
            {
                return (false, null, null);
            }

            await using var stream = await downResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[32 * 1024];
            long bytesRead = 0;
            while (bytesRead < 512 * 1024)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0) break;
                bytesRead += read;
            }
            sw.Stop();

            double? downMbps = null;
            if (bytesRead > 0 && sw.Elapsed.TotalSeconds > 0)
            {
                downMbps = Math.Round(bytesRead * 8d / sw.Elapsed.TotalSeconds / 1_000_000d, 2);
            }

            // 2. Upload probe
            double? upMbps = null;
            try
            {
                var upPayload = new byte[64 * 1024];
                using var upContent = new ByteArrayContent(upPayload);
                upContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var upReq = new HttpRequestMessage(HttpMethod.Post, AddCacheBuster(settings.TelegramUploadUrl)) { Content = upContent };
                upReq.Headers.UserAgent.ParseAdd("VpnScanner-TelegramUpload/1.0");

                var upSw = Stopwatch.StartNew();
                using var upResp = await client.SendAsync(upReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                upSw.Stop();
                if (upSw.Elapsed.TotalSeconds > 0)
                {
                    upMbps = Math.Round(upPayload.Length * 8d / upSw.Elapsed.TotalSeconds / 1_000_000d, 2);
                }
            }
            catch { }

            return (true, downMbps, upMbps);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, null, null);
        }
    }

    public async Task<(bool Ready, double? StreamMbps, int? TtfbMs)> TestYouTubeStreamAsync(
        int socksPort,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.TestYouTubeStream)
        {
            return (false, null, null);
        }

        try
        {
            var timeout = Math.Min(settings.HttpTimeoutSeconds, 5);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(timeout));
            using var client = CreateClient(socksPort, timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, AddCacheBuster(settings.YouTubeStreamUrl));
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124 Safari/537.36");
            req.Headers.Accept.ParseAdd("*/*");

            var sw = Stopwatch.StartNew();
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            var ttfbMs = (int)sw.ElapsedMilliseconds;

            var code = (int)resp.StatusCode;
            if (code != 204)
            {
                return (false, null, ttfbMs);
            }

            using var thumbnail = await client.GetAsync(settings.YouTubeThumbnailUrl, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (!thumbnail.IsSuccessStatusCode || thumbnail.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
                return (false, null, ttfbMs);
            await using var stream = await thumbnail.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            return (await stream.ReadAsync(new byte[512], budget.Token).ConfigureAwait(false) > 0, null, ttfbMs);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, null, null);
        }
    }

    public async Task<SpeedProbeResult> MeasureSpeedAsync(
        int socksPort,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        var maxDurationSeconds = settings.SpeedTestBudgetSeconds ?? Math.Max(25, settings.HttpTimeoutSeconds * 3);
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(TimeSpan.FromSeconds(maxDurationSeconds));
        var timeoutToken = overallCts.Token;

        try
        {
            var streamCount = Math.Max(1, settings.SpeedStreamsPerConfig);
            var totalTargetBytes = (long)settings.SpeedTestMegabytes * 1024L * 1024L;
            var bytesPerStream = Math.Max(1, totalTargetBytes / streamCount);

            using var client = CreateClient(socksPort, Math.Max(settings.HttpTimeoutSeconds, 30));
            var stopwatch = Stopwatch.StartNew();

            var tasks = Enumerable.Range(0, streamCount)
                .Select(index => DownloadBytesAsync(
                    client,
                    AddCacheBuster(settings.SpeedTestUrl, index),
                    bytesPerStream,
                    timeoutToken))
                .ToArray();

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            stopwatch.Stop();

            var totalBytes = results.Sum();
            if (totalBytes <= 0 || stopwatch.Elapsed.TotalSeconds <= 0)
            {
                return new SpeedProbeResult(false, 0, totalBytes, "No speed-test data was received.");
            }

            if (totalBytes < totalTargetBytes * 0.75)
            {
                return new SpeedProbeResult(false, 0, totalBytes,
                    $"The test endpoint returned only {totalBytes:N0} of {totalTargetBytes:N0} requested bytes.");
            }

            var mbps = totalBytes * 8d / stopwatch.Elapsed.TotalSeconds / 1_000_000d;
            return new SpeedProbeResult(true, mbps, totalBytes, string.Empty);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SpeedProbeResult(false, 0, 0, "Speed test timed out");
        }
        catch (Exception ex) when (!timeoutToken.IsCancellationRequested
            && ex is (HttpRequestException or TaskCanceledException or IOException))
        {
            return new SpeedProbeResult(false, 0, 0, ex.Message);
        }
    }

    private static async Task<long> DownloadBytesAsync(
        HttpClient client,
        string url,
        long targetBytes,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.UserAgent.ParseAdd("VpnScanner-SpeedTest/1.0");

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[128 * 1024];
        long total = 0;

        while (total < targetBytes)
        {
            var remaining = (int)Math.Min(buffer.Length, targetBytes - total);
            var read = await stream.ReadAsync(buffer.AsMemory(0, remaining), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            total += read;
        }

        return total;
    }

    private static readonly byte[] UploadPayloadBuffer = new byte[10 * 1024 * 1024];

    public async Task<UploadProbeResult> MeasureUploadSpeedAsync(
        int socksPort,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.EnableUploadTest)
        {
            return new UploadProbeResult(false, 0, 0, "Upload test disabled.");
        }

        var maxDurationSeconds = Math.Max(25, settings.HttpTimeoutSeconds * 3);
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(TimeSpan.FromSeconds(maxDurationSeconds));
        var timeoutToken = overallCts.Token;

        try
        {
            var targetBytes = (long)settings.UploadTestMegabytes * 1024L * 1024L;
            using var client = CreateClient(socksPort, Math.Max(settings.HttpTimeoutSeconds, 30));
            var stopwatch = Stopwatch.StartNew();

            var bytesSent = await UploadBytesAsync(
                client,
                AddCacheBuster(settings.UploadTestUrl),
                targetBytes,
                timeoutToken).ConfigureAwait(false);

            stopwatch.Stop();

            if (bytesSent <= 0 || stopwatch.Elapsed.TotalSeconds <= 0)
            {
                return new UploadProbeResult(false, 0, bytesSent, "No upload speed data was sent.");
            }

            var mbps = bytesSent * 8d / stopwatch.Elapsed.TotalSeconds / 1_000_000d;
            return new UploadProbeResult(true, mbps, bytesSent, string.Empty);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new UploadProbeResult(false, 0, 0, "Upload test timed out");
        }
        catch (Exception ex) when (!timeoutToken.IsCancellationRequested
            && ex is (HttpRequestException or TaskCanceledException or IOException))
        {
            return new UploadProbeResult(false, 0, 0, ex.Message);
        }
    }

    private static async Task<long> UploadBytesAsync(
        HttpClient client,
        string url,
        long targetBytes,
        CancellationToken cancellationToken)
    {
        var sendLength = (int)Math.Min(targetBytes, UploadPayloadBuffer.Length);
        using var content = new ByteArrayContent(UploadPayloadBuffer, 0, sendLength);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = content
        };
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.UserAgent.ParseAdd("VpnScanner-UploadSpeedTest/1.0");

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        return sendLength;
    }

    /// <summary>
    /// Resolves country/city using proxy SOCKS tunnel, direct system VPN connection, or Auto fallback based on settings.
    /// </summary>
    public async Task<GeoLookupResult> LookupGeoAsync(
        int socksPort,
        string targetAddress,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        if (settings.GeoLookupMode == GeoLookupMode.SystemVpn || socksPort <= 0)
        {
            // SystemVpn reports the machine's current public egress, not the configured server IP.
            return await LookupGeoDirectAsync(settings, cancellationToken).ConfigureAwait(false);
        }

        // Per-node scans must resolve through that node's own SOCKS tunnel. Never fall back
        // to the machine's direct IP here: doing so would assign the wrong country to a node.
        return await LookupGeoViaTunnelAsync(socksPort, settings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks the active local HTTP proxy using the same country-provider fallback chain as scans.
    /// </summary>
    public async Task<GeoLookupResult> LookupGeoViaHttpProxyAsync(
        string proxyEndpoint,
        int perProviderTimeoutSeconds = 2,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://{proxyEndpoint}"),
                UseProxy = true
            };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("VpnScanner/1.0");
            return await LookupGeoWithObservedExitAsync(client, perProviderTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new GeoLookupResult(false, string.Empty, string.Empty, string.Empty, "Country lookup timed out");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new GeoLookupResult(false, string.Empty, string.Empty, string.Empty, ex.GetType().Name);
        }
    }

    private async Task<GeoLookupResult> LookupGeoViaTunnelAsync(
        int socksPort,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        var timeoutSec = Math.Clamp(Math.Min(3, settings.HttpTimeoutSeconds), 1, 3);

        try
        {
            using var client = CreateClient(socksPort, timeoutSec);
            return await LookupGeoWithObservedExitAsync(client, timeoutSec, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new GeoLookupResult(false, string.Empty, string.Empty, string.Empty, ex.Message);
        }
    }

    private static async Task<GeoLookupResult> LookupGeoDirectAsync(
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {

        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VpnScanner/1.0");
        var timeoutSec = Math.Clamp(Math.Min(3, settings.HttpTimeoutSeconds), 1, 3);
        return await LookupGeoFromProvidersAsync(client, GeoProviders, timeoutSec, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<GeoLookupResult> LookupGeoFromProvidersAsync(
        HttpClient client,
        IReadOnlyList<(string Name, string Url)> providers,
        int perProviderTimeoutSeconds,
        CancellationToken cancellationToken,
        string? expectedIp = null)
    {
        string? observedIp = expectedIp;
        foreach (var provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GeoProviderCooldowns.TryGetValue(provider.Name, out var retryAt) && retryAt > DateTimeOffset.UtcNow)
                continue;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(perProviderTimeoutSeconds));
                using var response = await client.GetAsync(provider.Url, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
                if ((int)response.StatusCode == 429)
                {
                    RecordProviderCooldown(provider.Name, response, wasRateLimited: true);
                    continue;
                }
                if (!response.IsSuccessStatusCode) continue;
                RecordProviderCooldown(provider.Name, response, wasRateLimited: false);

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                var root = document.RootElement;
                var exitIp = GetFirstString(root, "ipAddress", "ip", "query");
                if (!string.IsNullOrWhiteSpace(exitIp)) observedIp = exitIp;
                if (expectedIp != null && !SameIpAddress(exitIp, expectedIp)) continue;

                var success = provider.Name switch
                {
                    "IPWhoIS" => root.TryGetProperty("success", out var whoSuccess) && whoSuccess.ValueKind == JsonValueKind.True,
                    "IP-API" => string.Equals(GetFirstString(root, "status"), "success", StringComparison.OrdinalIgnoreCase),
                    _ => true
                };
                if (!success) continue;

                var country = provider.Name switch
                {
                    "IPWhoIS" => GetFirstString(root, "country"),
                    "IP-API" => GetFirstString(root, "country"),
                    _ => GetFirstString(root, "countryName", "country")
                };
                if (string.IsNullOrWhiteSpace(country)) continue;

                var countryCode = provider.Name switch
                {
                    "IPWhoIS" => GetFirstString(root, "country_code"),
                    "IP-API" => GetFirstString(root, "countryCode"),
                    _ => GetFirstString(root, "countryCode", "country_code")
                } ?? string.Empty;
                var city = GetFirstString(root, "cityName", "city") ?? string.Empty;
                return new GeoLookupResult(true, country, countryCode, city, string.Empty, expectedIp ?? exitIp ?? string.Empty);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            catch (JsonException) { }
            catch (InvalidOperationException) { }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        }

        return new GeoLookupResult(false, string.Empty, string.Empty, string.Empty,
            "All country providers failed or timed out", observedIp ?? string.Empty);
    }

    private static async Task<GeoLookupResult> LookupGeoWithObservedExitAsync(
        HttpClient tunnelClient,
        int perProviderTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        var exitIp = await LookupExitIpAsync(tunnelClient, perProviderTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (exitIp == null)
            return await LookupGeoFromProvidersAsync(tunnelClient, GeoProviders, perProviderTimeoutSeconds, cancellationToken).ConfigureAwait(false);

        if (GeoCache.TryGetValue(exitIp, out var cached))
        {
            if (DateTimeOffset.UtcNow - cached.CachedAt < GeoCacheLifetime)
                return cached.Result with { ExitIp = exitIp };
            GeoCache.TryRemove(exitIp, out _);
        }

        using (var directHandler = new HttpClientHandler { UseProxy = true })
        using (var directClient = new HttpClient(directHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            directClient.DefaultRequestHeaders.UserAgent.ParseAdd("VpnScanner/1.0");
            var directLookup = await LookupGeoFromProvidersAsync(
                directClient, BuildGeoProvidersForIp(exitIp), perProviderTimeoutSeconds, cancellationToken, exitIp).ConfigureAwait(false);
            if (directLookup.Success)
            {
                GeoCache[exitIp] = (directLookup, DateTimeOffset.UtcNow);
                return directLookup;
            }
        }

        // Some machines can only reach GeoIP providers through the selected route.
        // Query the observed IP explicitly and reject responses for any other address.
        var tunneledLookup = await LookupGeoFromProvidersAsync(
            tunnelClient, BuildGeoProvidersForIp(exitIp), perProviderTimeoutSeconds, cancellationToken, exitIp).ConfigureAwait(false);
        if (tunneledLookup.Success)
        {
            GeoCache[exitIp] = (tunneledLookup, DateTimeOffset.UtcNow);
            return tunneledLookup;
        }
        return new GeoLookupResult(false, string.Empty, string.Empty, string.Empty,
            "Exit IP was confirmed, but country providers could not locate it", exitIp);
    }

    private static async Task<string?> LookupExitIpAsync(
        HttpClient client,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        foreach (var url in ExitIpUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;

                var body = (await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false)).Trim();
                string? candidate = body;
                try
                {
                    using var document = JsonDocument.Parse(body);
                    candidate = GetFirstString(document.RootElement, "ip");
                }
                catch (JsonException) { }

                if (IPAddress.TryParse(candidate, out var address))
                    return address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        }
        return null;
    }

    private static (string Name, string Url)[] BuildGeoProvidersForIp(string ip)
    {
        var escapedIp = Uri.EscapeDataString(ip);
        return
        [
            ("FreeIPAPI", $"{FreeGeoUrl}/{escapedIp}"),
            ("IPWhoIS", $"https://ipwho.is/{escapedIp}"),
            ("IP-API", $"http://ip-api.com/json/{escapedIp}?fields=status,country,countryCode,city,query,message")
        ];
    }

    private static bool SameIpAddress(string? returnedIp, string expectedIp)
    {
        if (!IPAddress.TryParse(returnedIp, out var returned) || !IPAddress.TryParse(expectedIp, out var expected)) return false;
        if (returned.IsIPv4MappedToIPv6) returned = returned.MapToIPv4();
        if (expected.IsIPv4MappedToIPv6) expected = expected.MapToIPv4();
        return returned.Equals(expected);
    }

    private static void RecordProviderCooldown(string providerName, HttpResponseMessage response, bool wasRateLimited)
    {
        var ttlSeconds = 0;
        var rateRemaining = 1;
        if (response.Headers.TryGetValues("X-Ttl", out var ttlValues))
            int.TryParse(ttlValues.FirstOrDefault(), out ttlSeconds);
        if (response.Headers.TryGetValues("X-Rl", out var remainingValues))
            int.TryParse(remainingValues.FirstOrDefault(), out rateRemaining);

        var limited = wasRateLimited || (providerName == "IP-API" && rateRemaining == 0);
        if (!limited) return;

        var delay = response.Headers.RetryAfter?.Delta;
        if (delay == null && response.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
            delay = retryDate - DateTimeOffset.UtcNow;
        if (delay == null && ttlSeconds > 0)
            delay = TimeSpan.FromSeconds(ttlSeconds);
        delay ??= TimeSpan.FromSeconds(providerName == "FreeIPAPI" ? 10 : 60);
        GeoProviderCooldowns[providerName] = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Max(1, delay.Value.TotalSeconds));
    }

    private static string CleanAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return string.Empty;
        var addr = address.Trim();
        if (IPAddress.TryParse(addr, out var ip))
        {
            return ip.ToString();
        }
        var colonIndex = addr.LastIndexOf(':');
        if (colonIndex > 0 && !addr.Contains(']'))
        {
            addr = addr.Substring(0, colonIndex);
        }
        return addr;
    }

    private static string? GetFirstString(JsonElement root, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }
        return null;
    }

    private static HttpClient CreateClient(int socksPort, int timeoutSeconds)
    {
        var proxy = new WebProxy(new Uri($"socks5://127.0.0.1:{socksPort}"));
        var handler = new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(Math.Min(timeoutSeconds, 8)),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = 16
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds)
        };
    }

    private static string AddCacheBuster(string url, int salt = 0)
    {
        var separator = url.Contains('?') ? '&' : '?';
        return $"{url}{separator}vpnscanner={Guid.NewGuid():N}{salt}";
    }
}
