using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace VpnScanner.Core;

public sealed class ScannerEngine : IDisposable
{
    private readonly SubscriptionService _subscriptionService = new();
    private readonly TcpProbeService _tcpProbeService = new();
    private readonly HttpProbeService _httpProbeService = new();
    private long _lastProgressTick;
    private FocusedScanState? _focused;

    private const int ShortlistSize = 50;
    private const int RecommendationCount = 10;
    private const int FocusedRunCandidateLimit = 2000;
    private static readonly TimeSpan QuickVerifyTimeLimit = TimeSpan.FromMinutes(3);

    private sealed class FocusedScanState(ScannerSettings settings, List<ScanResult> results, List<ScanResult> candidates)
    {
        public ScannerSettings Settings { get; } = settings;
        public List<ScanResult> Results { get; } = results;
        public List<ScanResult> Candidates { get; } = candidates;
        public HashSet<ScanResult> Attempted { get; } = [];
        public List<ScanResult> QuickVerified { get; } = [];
        public HashSet<ScanResult> Reviewed { get; } = [];
        public HashSet<ScanResult> Qualified { get; } = [];
    }

    public bool CanScanMore => _focused is { } state &&
        (state.Attempted.Count < state.Candidates.Count || state.QuickVerified.Any(result => !state.Reviewed.Contains(result)));

    public event Action<IReadOnlyList<ScanResult>>? ResultsCreated;
    public event Action<ScanProgress>? ProgressChanged;
    public event Action<SubscriptionDownloadProgress>? SubscriptionProgressChanged;

    public async Task<IReadOnlyList<ScanResult>> ScanAsync(
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        _focused = null;
        return await RunLoggedAsync(settings, resume: false, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ScanResult>> ScanMoreAsync(CancellationToken cancellationToken)
        => _focused is { } state && CanScanMore
            ? RunLoggedAsync(state.Settings, resume: true, cancellationToken)
            : throw new InvalidOperationException("No untested configurations remain.");

    public Task RefreshLocationsAsync(
        IReadOnlyList<ScanResult> results,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        var candidates = results.Where(result => result.FunctionalPassed && result.IsXraySupported).ToList();
        foreach (var result in candidates) result.GeoCheckedAtUtc = null;
        return candidates.Count == 0
            ? Task.CompletedTask
            : RunGeoPhaseAsync(candidates, settings, cancellationToken);
    }

    public async Task<IReadOnlyList<ScanResult>> RetestExistingAsync(
        IReadOnlyList<ScanResult> existingResults,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        if (existingResults.Count == 0) return [];
        if (string.IsNullOrWhiteSpace(settings.XrayPath) || !File.Exists(settings.XrayPath))
            throw new FileNotFoundException("xray.exe was not found. Select the Xray executable first.", settings.XrayPath);

        _tcpProbeService.ClearCache();
        var candidates = existingResults.Where(r => r.Node.IsXraySupported).ToList();
        if (candidates.Count == 0) return [];

        foreach (var item in candidates)
        {
            item.Status = "Re-testing";
            item.FailureReason = string.Empty;
            item.TcpMs = null;
            item.LatencyMs = null;
            item.SuccessfulRequests = 0;
            item.AttemptedRequests = 0;
        }

        await RunTcpPhaseAsync(candidates, settings, cancellationToken).ConfigureAwait(false);
        var tcpPassed = candidates.Where(r => r.TcpPassed).ToList();
        if (tcpPassed.Count == 0) return [];

        var verifySettings = CloneSettings(settings);
        verifySettings.LatencyAttempts = 3;
        verifySettings.MinimumSuccessfulRequests = 2;
        verifySettings.HttpTimeoutSeconds = Math.Min(5, settings.HttpTimeoutSeconds);
        await RunFunctionalPhaseAsync(tcpPassed, verifySettings, "Quick Re-test", cancellationToken).ConfigureAwait(false);

        var worked = tcpPassed.Where(r => r.FunctionalPassed).ToList();
        if (settings.EnableGeoLookup && worked.Count > 0)
        {
            var missingGeo = worked.Where(r => string.IsNullOrWhiteSpace(r.CountryCode)).ToList();
            if (missingGeo.Count > 0)
            {
                await RunGeoPhaseAsync(missingGeo, settings, cancellationToken).ConfigureAwait(false);
            }
        }

        var ordered = SortWorked(worked).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].RecommendationRank = i < RecommendationCount ? i + 1 : int.MaxValue;
        }

        if (!string.IsNullOrWhiteSpace(settings.OutputFile))
        {
            await ResultWriter.WriteAsync(settings.OutputFile, ordered, existingResults, cancellationToken).ConfigureAwait(false);
        }

        Report("Completed", ordered.Count, candidates.Count, ordered.Count,
            $"Quick re-test complete: {ordered.Count:N0}/{candidates.Count:N0} configs still working.");
        return ordered;
    }

    public static Task SavePartialResultsAsync(
        string outputFile,
        IReadOnlyList<ScanResult> results,
        CancellationToken cancellationToken = default)
    {
        var working = SortWorked(results.Where(result => result.FunctionalPassed)).ToList();
        return ResultWriter.WriteAsync(outputFile, working, results, cancellationToken);
    }

    private async Task<IReadOnlyList<ScanResult>> RunLoggedAsync(
        ScannerSettings settings, bool resume, CancellationToken cancellationToken)
    {
        var performance = new ScanPerformanceLog(settings);
        var outcome = "completed";
        int? exportedCount = null;
        string? errorType = null;
        try
        {
            var worked = resume
                ? await RunFocusedScanAsync(_focused!, performance, cancellationToken).ConfigureAwait(false)
                : await ScanCoreAsync(settings, performance, cancellationToken).ConfigureAwait(false);
            exportedCount = worked.Count;
            return worked;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception ex)
        {
            outcome = "failed";
            errorType = ex.GetType().Name;
            throw;
        }
        finally
        {
            await performance.SaveAsync(outcome, exportedCount, errorType).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<ScanResult>> ScanCoreAsync(
        ScannerSettings settings,
        ScanPerformanceLog performance,
        CancellationToken cancellationToken)
    {
        performance.StartStage("Setup");
        settings.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        _tcpProbeService.ClearCache();

        var sources = settings.GetEffectiveSources();
        performance.CompleteStage();
        performance.StartStage("Download", $"sources={sources.Count}");
        Report("Download", 0, sources.Count, 0, $"Downloading {sources.Count} subscription sources in parallel...");

        var progressReporter = new Progress<SubscriptionDownloadProgress>(p =>
        {
            SubscriptionProgressChanged?.Invoke(p);
            Report("Download", p.CompletedSources, p.TotalSources, 0,
                $"Subscriptions: {p.CompletedSources}/{p.TotalSources} ({p.SuccessfulSources} ok, {p.FailedSources} err) - {p.CurrentSourceName}");
        });

        var fetchResults = await _subscriptionService.DownloadAllAsync(
            sources,
            progressReporter,
            maxConcurrency: settings.SubscriptionConcurrency,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        var successfulResults = fetchResults.Where(r => r.Success && !string.IsNullOrWhiteSpace(r.Content)).ToList();
        performance.CompleteStage($"loaded={successfulResults.Count} cached={successfulResults.Count(r => r.FromCache)} unavailable={fetchResults.Count - successfulResults.Count}");
        if (successfulResults.Count == 0)
        {
            var summary = string.Join("; ", fetchResults.Take(3).Select(r => $"{r.Source.Name}: {r.ErrorMessage}"));
            throw new InvalidOperationException($"Failed to load any subscription sources. Errors: {summary}");
        }

        performance.StartStage("Parse and filter");
        var contents = successfulResults.Select(r => r.Content).ToList();
        var nodes = LinkParser.ExtractAndParseMulti(contents, out var invalidCount, out var duplicateCount);

        var filteredNodes = NodeFilter.Apply(nodes, settings.Filters);
        performance.CompleteStage($"unique={nodes.Count} duplicates={duplicateCount} invalid={invalidCount} selected={filteredNodes.Count}");
        if (filteredNodes.Count == 0)
        {
            throw new InvalidOperationException(nodes.Count > 0 
                ? $"Loaded {nodes.Count:N0} unique configs (from {successfulResults.Count} sources), but none matched the filter rules."
                : "No valid configurations were found in any downloaded subscription text.");
        }

        performance.StartStage("Prepare results");
        var results = filteredNodes.Select(node => new ScanResult(node)).ToList();
        ResultsCreated?.Invoke(results);
        Report("Parse", nodes.Count, nodes.Count, 0,
            $"Loaded {nodes.Count:N0} unique configs ({duplicateCount:N0} duplicates merged across {successfulResults.Count} sources; skipped {invalidCount:N0} malformed).");

        performance.CompleteStage();
        performance.StartStage("TCP reachability", $"candidates={results.Count}");
        await RunTcpPhaseAsync(results, settings, cancellationToken).ConfigureAwait(false);
        var tcpPassed = results.Where(result => result.TcpPassed).ToList();
        performance.CompleteStage($"passed={tcpPassed.Count}");
        if (tcpPassed.Count == 0)
        {
            performance.StartStage("Export");
            await ResultWriter.WriteAsync(settings.OutputFile, [], results, cancellationToken)
                .ConfigureAwait(false);
            performance.CompleteStage($"exported={0}");
            return [];
        }

        var xrayCandidates = tcpPassed
            .Where(r => r.Node.Protocol is "vless" or "vmess" or "trojan" or "ss" or "shadowsocks")
            .ToList();

        if (settings.FocusedScan == true)
        {
            foreach (var result in tcpPassed.Where(result => !result.Node.IsXraySupported))
                result.Status = "Reachable only • not tested by Xray";
            _focused = new FocusedScanState(settings, results, xrayCandidates
                .OrderBy(result => result.TcpMs ?? int.MaxValue).ToList());
            return await RunFocusedScanAsync(_focused, performance, cancellationToken).ConfigureAwait(false);
        }

        // Mark Hysteria2 nodes as TCP-verified and ready for NetCore
        foreach (var nonXray in tcpPassed.Where(r => r.Node.Protocol is "hysteria2" or "hy2"))
        {
            nonXray.Status = "Working (Hysteria2)";
            nonXray.SuccessfulRequests = 1;
            nonXray.AttemptedRequests = 1;
            nonXray.LatencyMs = Math.Max(1, nonXray.TcpMs ?? 1); // Floor at 1ms so FunctionalPassed is true
        }

        if (xrayCandidates.Count > 0)
        {
            // Phase 1: lightweight Quick Verify on every Xray-compatible TCP candidate.
            var quickSettings = CloneSettings(settings);
            quickSettings.LatencyAttempts = 2;
            quickSettings.MinimumSuccessfulRequests = 1;
            quickSettings.HttpTimeoutSeconds = Math.Min(5, settings.HttpTimeoutSeconds);
            quickSettings.TestInstagram = false;
            quickSettings.TestTelegram = false;
            quickSettings.TestYouTubeStream = false;
            quickSettings.EnableStabilityCheck = false;
            quickSettings.EnableGeoLookup = false;
            quickSettings.EnableSpeedTest = false;
            quickSettings.EnableUploadTest = false;
            performance.StartStage("Quick Verify", $"candidates={xrayCandidates.Count}");
            await RunFunctionalPhaseAsync(xrayCandidates, quickSettings, "Quick Verify", cancellationToken)
                .ConfigureAwait(false);
            performance.CompleteStage($"passed={xrayCandidates.Count(result => result.FunctionalPassed)}");
        }

        if (settings.RetryFailedOnce && settings.RetryLimit > 0)
        {
            var retryCandidates = tcpPassed
                .Where(result => !result.FunctionalPassed && result.Node.Protocol is not ("hysteria2" or "hy2"))
                .OrderBy(result => result.Node.ProtocolRank)
                .ThenBy(result => result.TcpMs ?? int.MaxValue)
                .Take(settings.RetryLimit)
                .ToList();

            if (retryCandidates.Count > 0)
            {
                foreach (var result in retryCandidates)
                {
                    result.Status = "Retry queued";
                    result.FailureReason = string.Empty;
                }

                var retrySettings = CloneSettings(settings);
                retrySettings.BatchSize = Math.Max(4, Math.Min(16, settings.BatchSize / 4));
                retrySettings.BatchConcurrency = Math.Max(2, Math.Min(settings.BatchConcurrency, 4));
                retrySettings.LatencyAttempts = 2;
                retrySettings.MinimumSuccessfulRequests = 1;
                retrySettings.HttpTimeoutSeconds = Math.Min(5, settings.HttpTimeoutSeconds);
                retrySettings.TestInstagram = false;
                retrySettings.TestTelegram = false;
                retrySettings.TestYouTubeStream = false;
                retrySettings.EnableStabilityCheck = false;
                performance.StartStage("Retry", $"candidates={retryCandidates.Count}");
                await RunFunctionalPhaseAsync(retryCandidates, retrySettings, "Retry", cancellationToken)
                    .ConfigureAwait(false);
                performance.CompleteStage($"passed={retryCandidates.Count(result => result.FunctionalPassed)}");
            }
        }

        var quickPassed = results.Where(result => result.FunctionalPassed && result.Node.IsXraySupported).ToList();
        if (settings.EnableGeoLookup && quickPassed.Count > 0)
        {
            performance.StartStage("GeoIP", $"candidates={quickPassed.Count}");
            await RunGeoPhaseAsync(quickPassed, settings, cancellationToken).ConfigureAwait(false);
            performance.CompleteStage();
        }

        // Phase 2: retain country diversity, then run expensive service checks only on this shortlist.
        var deepCandidates = SelectDeepVerifyCandidates(quickPassed, settings);
        if (deepCandidates.Count > 0)
        {
            var deepSettings = CloneSettings(settings);
            deepSettings.LatencyAttempts = Math.Max(3, settings.LatencyAttempts);
            performance.StartStage("Deep Verify", $"candidates={deepCandidates.Count}");
            await RunFunctionalPhaseAsync(deepCandidates, deepSettings, "Deep Verify", cancellationToken)
                .ConfigureAwait(false);
            performance.CompleteStage($"passed={deepCandidates.Count(result => result.FunctionalPassed)}");
        }

        var worked = results.Where(result => result.FunctionalPassed).ToList();
        if (settings.EnableSpeedTest && worked.Count > 0)
        {
            await RunSpeedPhaseAsync(worked, settings, performance, cancellationToken).ConfigureAwait(false);
        }

        performance.StartStage("Rank and export", $"working={worked.Count}");
        var finalWorked = worked;
        if (settings.FilterBadScores)
        {
            finalWorked = worked.Where(result => result.QualityScore >= settings.MinimumQualityScore).ToList();
            if (finalWorked.Count == 0 && worked.Count > 0)
            {
                finalWorked = worked.OrderByDescending(r => r.QualityScore).Take(Math.Min(10, worked.Count)).ToList();
            }
        }

        var orderedWorked = SortWorked(finalWorked).ToList();
        await ResultWriter.WriteAsync(settings.OutputFile, orderedWorked, results, cancellationToken)
            .ConfigureAwait(false);
        performance.CompleteStage($"exported={orderedWorked.Count}");

        Report("Completed", orderedWorked.Count, orderedWorked.Count, orderedWorked.Count,
            $"Finished. Saved {orderedWorked.Count:N0} top-quality configs to {settings.OutputFile}");
        return orderedWorked;
    }

    private async Task<IReadOnlyList<ScanResult>> RunFocusedScanAsync(
        FocusedScanState state, ScanPerformanceLog performance, CancellationToken cancellationToken)
    {
        var settings = state.Settings;
        var attemptsAtStart = state.Attempted.Count;
        var reviewedAtStart = state.Reviewed.Count;
        var quick = CloneSettings(settings);
        quick.HttpTimeoutSeconds = Math.Min(3, settings.HttpTimeoutSeconds);
        quick.LatencyAttempts = 1;
        quick.MinimumSuccessfulRequests = 1;
        quick.TestInstagram = quick.TestTelegram = quick.TestYouTubeStream = quick.EnableStabilityCheck = false;

        while (CanScanMore && state.Attempted.Count - attemptsAtStart < FocusedRunCandidateLimit &&
               state.Reviewed.Count - reviewedAtStart < ShortlistSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingBudget = FocusedRunCandidateLimit - (state.Attempted.Count - attemptsAtStart);
            var pending = state.Candidates.Where(result => !state.Attempted.Contains(result)).Take(remainingBudget).ToList();
            var unreviewed = state.QuickVerified.Count - state.Reviewed.Count;
            if (unreviewed < ShortlistSize && pending.Count > 0)
            {
                performance.StartStage("Quick Verify", $"untested={pending.Count} collected={unreviewed} target={ShortlistSize}");
                using var shortlistStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                shortlistStop.CancelAfter(QuickVerifyTimeLimit);
                var shortlistLock = new object();
                try
                {
                    await RunFunctionalPhaseAsync(pending, quick, "Quick Verify", shortlistStop.Token, result =>
                    {
                        bool full;
                        lock (shortlistLock)
                        {
                            state.Attempted.Add(result);
                            if (result.FunctionalPassed) state.QuickVerified.Add(result);
                            full = state.QuickVerified.Count - state.Reviewed.Count >= ShortlistSize;
                        }
                        if (full) shortlistStop.Cancel();
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && shortlistStop.IsCancellationRequested) { }
                finally
                {
                    foreach (var result in pending.Where(result => !state.Attempted.Contains(result)))
                    {
                        result.LatencyMs = null;
                        result.SuccessfulRequests = 0;
                        result.AttemptedRequests = 0;
                        if (result.TcpPassed) result.Status = "Waiting • scan more";
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                performance.CompleteStage($"checked={pending.Count(result => state.Attempted.Contains(result))} collected={state.QuickVerified.Count - state.Reviewed.Count}");
            }

            var shortlist = state.QuickVerified.Where(result => !state.Reviewed.Contains(result))
                .Take(ShortlistSize - (state.Reviewed.Count - reviewedAtStart))
                .ToList();
            if (shortlist.Count == 0) break;

            var deep = CloneSettings(settings);
            deep.LatencyAttempts = 3;
            deep.MinimumSuccessfulRequests = 2;
            deep.HttpTimeoutSeconds = Math.Min(5, settings.HttpTimeoutSeconds);
            performance.StartStage("Deep Verify", $"candidates={shortlist.Count}");
            await RunFunctionalPhaseAsync(shortlist, deep, "Deep Verify", cancellationToken).ConfigureAwait(false);
            var verified = shortlist.Where(result => result.FunctionalPassed).ToList();
            performance.CompleteStage($"passed={verified.Count} youtube_access={verified.Count(result => result.YouTubeReady == true)}");

            if (settings.EnableGeoLookup && verified.Count > 0)
            {
                performance.StartStage("GeoIP", $"candidates={verified.Count}");
                await RunGeoPhaseAsync(verified, settings, cancellationToken).ConfigureAwait(false);
                performance.CompleteStage($"located={verified.Count(result => !string.IsNullOrWhiteSpace(result.CountryCode))}/{verified.Count}");
            }

            var speedCandidates = verified
                .Where(result => !settings.TestYouTubeStream || result.YouTubeReady == true).ToList();
            if ((settings.EnableSpeedTest || settings.TestYouTubeStream) && speedCandidates.Count > 0)
            {
                var speed = CloneSettings(settings);
                speed.SpeedTestTopN = ShortlistSize;
                speed.SpeedTestUrl = "https://speed.cloudflare.com/__down?bytes=1048576";
                speed.SpeedTestMegabytes = 1;
                speed.SpeedStreamsPerConfig = 1;
                speed.SpeedConcurrency = Math.Min(4, settings.SpeedConcurrency);
                speed.SpeedTestBudgetSeconds = 5;
                await RunSpeedPhaseAsync(speedCandidates, speed, performance, cancellationToken).ConfigureAwait(false);
            }

            foreach (var result in shortlist)
            {
                state.Reviewed.Add(result);
                var serviceChecksPassed = result.FunctionalPassed &&
                    (!settings.TestYouTubeStream || (result.YouTubeReady == true && result.SpeedMbps >= settings.YouTubeMinimumMbps));
                var countryConfirmed = !settings.EnableGeoLookup || !string.IsNullOrWhiteSpace(result.CountryCode);
                if (serviceChecksPassed && countryConfirmed)
                {
                    state.Qualified.Add(result);
                    result.Status = "Recommended";
                }
                else if (serviceChecksPassed && settings.EnableGeoLookup)
                {
                    result.Status = "Working • country unknown";
                }
                else if (result.FunctionalPassed && settings.TestYouTubeStream)
                {
                    result.Status = result.YouTubeReady != true ? "Working • YouTube unavailable" :
                        result.SpeedMbps.HasValue ? "Working • slow download" : "Working • speed unverified";
                }
            }
            break;
        }

        var rankedQualified = state.Qualified
            .OrderByDescending(result => result.SpeedMbps ?? 0)
            .ThenBy(result => result.YouTubeTtfbMs ?? int.MaxValue)
            .ThenByDescending(result => result.QualityScore)
            .ToList();

        // Country lookup must happen before recommendation selection so the final list
        // can represent multiple exits instead of choosing all top results from one country.
        if (settings.EnableGeoLookup)
        {
            var geoCandidates = rankedQualified.Where(result => !result.GeoCheckedAtUtc.HasValue).ToList();
            if (geoCandidates.Count > 0)
            {
                performance.StartStage("GeoIP", $"candidates={geoCandidates.Count}");
                await RunGeoPhaseAsync(geoCandidates, settings, cancellationToken).ConfigureAwait(false);
                performance.CompleteStage($"located={geoCandidates.Count(result => !string.IsNullOrWhiteSpace(result.CountryCode))}");
            }
        }

        var best = SelectCountryDiverse(rankedQualified, RecommendationCount);
        foreach (var result in state.Qualified)
        {
            result.RecommendationRank = int.MaxValue;
            result.Status = "Verified";
        }
        for (var index = 0; index < best.Count; index++)
        {
            best[index].RecommendationRank = index + 1;
            best[index].Status = $"Recommended #{index + 1}";
        }

        performance.StartStage("Export", $"qualified={state.Qualified.Count} untested={state.Candidates.Count - state.Attempted.Count}");
        await ResultWriter.WriteAsync(settings.OutputFile, best, state.Results, cancellationToken).ConfigureAwait(false);
        performance.CompleteStage($"exported={best.Count}");
        return best;
    }

    private static List<ScanResult> SelectCountryDiverse(IReadOnlyList<ScanResult> ranked, int limit)
    {
        var selected = new List<ScanResult>(Math.Min(limit, ranked.Count));
        var selectedResults = new HashSet<ScanResult>();
        var countries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var result in ranked)
        {
            if (string.IsNullOrWhiteSpace(result.CountryCode) || !countries.Add(result.CountryCode)) continue;
            selected.Add(result);
            selectedResults.Add(result);
            if (selected.Count >= limit) return selected;
        }

        foreach (var result in ranked)
        {
            if (!selectedResults.Add(result)) continue;
            selected.Add(result);
            if (selected.Count >= limit) break;
        }

        return selected;
    }

    public async Task<IReadOnlyList<ScanResult>> ValidateUploadsAsync(
        IReadOnlyList<ScanResult> candidateResults,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        if (candidateResults.Count == 0)
        {
            return [];
        }

        settings.Validate();
        ResultsCreated?.Invoke(candidateResults);

        Report("Upload Validation", 0, candidateResults.Count, 0,
            $"Starting upload speed validation for {candidateResults.Count:N0} candidate servers...");

        var completed = 0;
        var worked = candidateResults
            .Where(r => r.Node.Protocol is not ("hysteria2" or "hy2"))
            .ToList();
        var batchSize = Math.Max(1, Math.Min(settings.BatchSize, Math.Max(4, settings.SpeedConcurrency * 2)));
        var batches = BuildBalancedBatches(worked, batchSize);

        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var result in batch)
            {
                result.Status = "Upload validation queued";
            }

            try
            {
                await using var runner = await XrayBatchRunner.StartAsync(
                    settings.XrayPath,
                    batch,
                    settings.CoreStartupTimeoutMs,
                    cancellationToken).ConfigureAwait(false);

                await Parallel.ForEachAsync(
                    runner.Routes,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = settings.SpeedConcurrency,
                        CancellationToken = cancellationToken
                    },
                    async (route, token) =>
                    {
                        route.Result.Status = "Upload testing";
                        var uploadProbe = await _httpProbeService.MeasureUploadSpeedAsync(
                            route.LocalPort,
                            settings,
                            token).ConfigureAwait(false);

                        if (uploadProbe.Success)
                        {
                            route.Result.UploadSpeedMbps = Math.Round(uploadProbe.Mbps, 2);
                            route.Result.VpnCategory = uploadProbe.Mbps >= settings.TunnelThresholdMbps
                                ? "Tunneled"
                                : "Normal";
                            route.Result.Status = $"Working ({route.Result.VpnCategory})";
                        }
                        else
                        {
                            route.Result.UploadSpeedMbps = null;
                            route.Result.VpnCategory = "Untested";
                            route.Result.Status = "Upload test failed";
                            if (string.IsNullOrWhiteSpace(route.Result.FailureReason))
                            {
                                route.Result.FailureReason = $"Upload test: {uploadProbe.Error}";
                            }
                        }
                    }).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                foreach (var result in batch)
                {
                    if (string.IsNullOrWhiteSpace(result.FailureReason))
                    {
                        result.FailureReason = $"Batch startup error: {ex.Message}";
                    }
                    result.Status = "Error";
                }
            }

            completed += batch.Count;
            var tunneledCount = worked.Count(r => r.VpnCategory == "Tunneled");
            var normalCount = worked.Count(r => r.VpnCategory == "Normal");

            Report("Upload Validation", completed, worked.Count, worked.Count(r => r.UploadSpeedMbps.HasValue),
                $"Validated {completed:N0}/{worked.Count:N0} | Tunneled: {tunneledCount:N0} | Normal: {normalCount:N0}");
        }

        var orderedWorked = SortWorked(worked).ToList();
        await ResultWriter.WriteAsync(settings.OutputFile, orderedWorked, candidateResults, cancellationToken)
            .ConfigureAwait(false);

        var finalTunneled = orderedWorked.Count(r => r.VpnCategory == "Tunneled");
        var finalNormal = orderedWorked.Count(r => r.VpnCategory == "Normal");

        Report("Completed", orderedWorked.Count, orderedWorked.Count, orderedWorked.Count,
            $"Finished upload validation. Tunneled: {finalTunneled:N0} (saved to _tunneled.txt) | Normal: {finalNormal:N0} (saved to _normal.txt)");

        return orderedWorked;
    }

    private async Task RunTcpPhaseAsync(
        IReadOnlyList<ScanResult> results,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        var completed = 0;
        var passed = 0;

        await Parallel.ForEachAsync(
            results,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = settings.TcpConcurrency,
                CancellationToken = cancellationToken
            },
            async (result, token) =>
            {
                result.Status = "TCP testing";
                var probe = await _tcpProbeService.ProbeAsync(result.Node, settings.TcpTimeoutMs, token)
                    .ConfigureAwait(false);

                if (probe.Success)
                {
                    result.TcpMs = probe.Milliseconds;
                    result.Status = "TCP passed";
                    Interlocked.Increment(ref passed);
                }
                else
                {
                    result.TcpMs = null;
                    result.Status = "TCP failed";
                    result.FailureReason = probe.Error;
                }

                var done = Interlocked.Increment(ref completed);
                Report("TCP prefilter", done, results.Count, Volatile.Read(ref passed),
                    $"TCP passed: {Volatile.Read(ref passed):N0} / {done:N0}");
            }).ConfigureAwait(false);
    }

    private async Task RunFunctionalPhaseAsync(
        IReadOnlyList<ScanResult> candidates,
        ScannerSettings settings,
        string phaseName,
        CancellationToken cancellationToken,
        Action<ScanResult>? onResult = null)
    {
        var batches = BuildBalancedBatches(candidates, settings.BatchSize);
        var completed = 0;
        var worked = 0;

        void OnCompleted(ScanResult result)
        {
            var done = Interlocked.Increment(ref completed);
            if (result.FunctionalPassed)
            {
                Interlocked.Increment(ref worked);
            }
            onResult?.Invoke(result);
            Report(phaseName, done, candidates.Count, Volatile.Read(ref worked),
                $"Working: {Volatile.Read(ref worked):N0} / {done:N0}");
        }

        await Parallel.ForEachAsync(
            batches,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = settings.BatchConcurrency,
                CancellationToken = cancellationToken
            },
            async (batch, token) =>
            {
                await TestFunctionalBatchWithFallbackAsync(
                    batch,
                    settings,
                    phaseName,
                    depth: 0,
                    OnCompleted,
                    token).ConfigureAwait(false);
            }).ConfigureAwait(false);
    }


    private static List<List<ScanResult>> BuildBalancedBatches(
        IReadOnlyList<ScanResult> candidates,
        int batchSize)
    {
        // Interleave configs that share an endpoint. Large subscriptions often contain many
        // variants for one server; testing them all at the same instant can trigger server or
        // NAT connection limits and create false negatives.
        var endpointQueues = candidates
            .GroupBy(
                result => $"{result.Node.Address}:{result.Node.Port}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => new Queue<ScanResult>(group))
            .ToList();

        var balanced = new List<ScanResult>(candidates.Count);
        var remaining = candidates.Count;
        while (remaining > 0)
        {
            foreach (var queue in endpointQueues)
            {
                if (queue.Count == 0)
                {
                    continue;
                }

                balanced.Add(queue.Dequeue());
                remaining--;
            }
        }

        return balanced
            .Chunk(batchSize)
            .Select(chunk => chunk.ToList())
            .ToList();
    }

    private async Task TestFunctionalBatchWithFallbackAsync(
        IReadOnlyList<ScanResult> batch,
        ScannerSettings settings,
        string phaseName,
        int depth,
        Action<ScanResult> completed,
        CancellationToken cancellationToken)
    {
        foreach (var result in batch)
        {
            result.Status = $"{phaseName}: starting core";
        }

        try
        {
            await using var runner = await XrayBatchRunner.StartAsync(
                settings.XrayPath,
                batch,
                settings.CoreStartupTimeoutMs,
                cancellationToken).ConfigureAwait(false);

            await Parallel.ForEachAsync(
                runner.Routes,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(settings.BatchSize / 4, 8, 32),
                    CancellationToken = cancellationToken
                },
                async (route, token) =>
                {
                    await TestFunctionalRouteAsync(
                        route,
                        settings,
                        phaseName,
                        token,
                        () => completed(route.Result)).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when ((ex is InvalidOperationException or TimeoutException) && batch.Count > 1 && depth < 8)
        {
            var midpoint = batch.Count / 2;
            var left = batch.Take(midpoint).ToList();
            var right = batch.Skip(midpoint).ToList();
            if (depth < 2)
            {
                await Task.WhenAll(
                    TestFunctionalBatchWithFallbackAsync(
                        left, settings, phaseName, depth + 1, completed, cancellationToken),
                    TestFunctionalBatchWithFallbackAsync(
                        right, settings, phaseName, depth + 1, completed, cancellationToken))
                    .ConfigureAwait(false);
            }
            else
            {
                await TestFunctionalBatchWithFallbackAsync(
                    left, settings, phaseName, depth + 1, completed, cancellationToken).ConfigureAwait(false);
                await TestFunctionalBatchWithFallbackAsync(
                    right, settings, phaseName, depth + 1, completed, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            foreach (var result in batch)
            {
                result.Status = "Core error";
                result.FailureReason = ex.Message;
                completed(result);
            }
        }
    }

    private async Task TestFunctionalRouteAsync(
        BatchRoute route,
        ScannerSettings settings,
        string phaseName,
        CancellationToken cancellationToken,
        Action completed)
    {
        var result = route.Result;
        try
        {
            result.Status = $"{phaseName}: HTTP + quality test";
            var probe = await _httpProbeService.MeasureFunctionalAsync(
                route.LocalPort,
                settings,
                cancellationToken).ConfigureAwait(false);

            result.AttemptedRequests = probe.AttemptedRequests;
            result.SuccessfulRequests = probe.SuccessfulRequests;
            result.LatencyMs = probe.Success ? probe.LatencyMs : null;
            result.LatencyJitterMs = probe.LatencyJitterMs;
            result.PacketLossPercent = probe.PacketLossPercent;
            result.ConnectionStability = probe.ConnectionStability;
            result.InstagramReady = probe.InstagramReady;
            result.TelegramReady = probe.TelegramReady;
            result.TelegramSpeedMbps = probe.TelegramSpeedMbps;
            result.TelegramUploadMbps = probe.TelegramUploadMbps;
            result.YouTubeReady = probe.YouTubeReady;
            result.YouTubeStreamMbps = probe.YouTubeStreamMbps;
            result.YouTubeTtfbMs = probe.YouTubeTtfbMs;

            if (!probe.Success)
            {
                result.Status = "Not working";
                result.FailureReason = probe.Error;
                return;
            }

            var tags = new List<string> { "Working" };
            if (result.TelegramReady == true) tags.Add("Telegram");
            if (result.YouTubeReady == true) tags.Add("YouTube");
            if (result.InstagramReady == true) tags.Add("Instagram");

            result.Status = string.Join(" + ", tags);
            result.FailureReason = string.Empty;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Status = "Not working";
            result.FailureReason = ex.Message;
            result.LatencyMs = null;
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested) completed();
        }
    }

    private async Task RunSpeedPhaseAsync(
        IReadOnlyList<ScanResult> worked,
        ScannerSettings settings,
        ScanPerformanceLog performance,
        CancellationToken cancellationToken)
    {
        var selected = worked
            .Where(result => result.Node.IsXraySupported)
            .OrderByDescending(result => result.QualityScore)
            .ThenBy(result => result.LatencyMs ?? int.MaxValue)
            .Take(settings.SpeedTestTopN)
            .ToList();
        var uploadCandidates = selected.Take(settings.UploadTestTopN).ToHashSet();

        if (selected.Count == 0)
        {
            return;
        }

        performance.StartStage("Speed tests", $"download_candidates={selected.Count} upload_candidates={(settings.EnableUploadTest ? uploadCandidates.Count : 0)}");
        var completed = 0;
        var batchSize = Math.Max(1, Math.Min(settings.BatchSize, Math.Max(4, settings.SpeedConcurrency * 2)));
        var batches = BuildBalancedBatches(selected, batchSize);

        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var result in batch)
            {
                result.Status = "Speed test queued";
            }

            try
            {
                await using var runner = await XrayBatchRunner.StartAsync(
                    settings.XrayPath,
                    batch,
                    settings.CoreStartupTimeoutMs,
                    cancellationToken).ConfigureAwait(false);

                await Parallel.ForEachAsync(
                    runner.Routes,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = settings.SpeedConcurrency,
                        CancellationToken = cancellationToken
                    },
                    async (route, token) =>
                    {
                        route.Result.Status = "Speed testing";
                        var probe = await _httpProbeService.MeasureSpeedAsync(
                            route.LocalPort,
                            settings,
                            token).ConfigureAwait(false);

                        if (probe.Success)
                        {
                            route.Result.SpeedMbps = Math.Round(probe.Mbps, 2);
                        }
                        else
                        {
                            route.Result.SpeedMbps = null;
                            if (string.IsNullOrWhiteSpace(route.Result.FailureReason))
                            {
                                route.Result.FailureReason = $"Speed test: {probe.Error}";
                            }
                        }

                        if (settings.EnableUploadTest && uploadCandidates.Contains(route.Result))
                        {
                            route.Result.Status = "Upload testing";
                            var uploadProbe = await _httpProbeService.MeasureUploadSpeedAsync(
                                route.LocalPort,
                                settings,
                                token).ConfigureAwait(false);

                            if (uploadProbe.Success)
                            {
                                route.Result.UploadSpeedMbps = Math.Round(uploadProbe.Mbps, 2);
                                route.Result.VpnCategory = uploadProbe.Mbps >= settings.TunnelThresholdMbps
                                    ? "Tunneled"
                                    : "Normal";
                            }
                            else
                            {
                                route.Result.UploadSpeedMbps = null;
                                route.Result.VpnCategory = "Untested";
                                if (string.IsNullOrWhiteSpace(route.Result.FailureReason))
                                {
                                    route.Result.FailureReason = $"Upload test: {uploadProbe.Error}";
                                }
                            }
                        }
                    }).ConfigureAwait(false);

                foreach (var route in runner.Routes)
                {
                    route.Result.Status = route.Result.InstagramReady == true
                        ? "Working + Instagram"
                        : "Working";

                    var done = Interlocked.Increment(ref completed);
                    Report("Speed test", done, selected.Count, worked.Count,
                        $"Speed-tested {done:N0}/{selected.Count:N0} working configs");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                foreach (var result in batch)
                {
                    result.Status = result.InstagramReady == true ? "Working + Instagram" : "Working";
                    result.FailureReason = string.IsNullOrWhiteSpace(result.FailureReason)
                        ? $"Speed core error: {ex.Message}"
                        : result.FailureReason;
                    var done = Interlocked.Increment(ref completed);
                }
            }
        }
        performance.CompleteStage($"downloads_measured={selected.Count(result => result.SpeedMbps.HasValue)} uploads_measured={selected.Count(result => result.UploadSpeedMbps.HasValue)}");
    }

    private async Task RunGeoPhaseAsync(
        IReadOnlyList<ScanResult> candidates,
        ScannerSettings settings,
        CancellationToken cancellationToken)
    {
        var batches = BuildBalancedBatches(candidates, Math.Max(1, Math.Min(settings.BatchSize, 64)));
        var completed = 0;
        Report("Exit IP / GeoIP", 0, candidates.Count, candidates.Count,
            $"Checking actual VPN exit IP and country for {candidates.Count:N0} deep-verified configs...");

        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var runner = await XrayBatchRunner.StartAsync(
                    settings.XrayPath, batch, settings.CoreStartupTimeoutMs, cancellationToken).ConfigureAwait(false);

                await Parallel.ForEachAsync(runner.Routes,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(settings.SpeedConcurrency * 2, 2, 24), CancellationToken = cancellationToken },
                    async (route, token) =>
                    {
                        var result = route.Result;
                        var geo = await _httpProbeService.LookupGeoAsync(
                            route.LocalPort, result.Address, settings, token).ConfigureAwait(false);
                        var checkedAt = DateTimeOffset.UtcNow;
                        result.GeoCheckedAtUtc = checkedAt;
                        if (!string.IsNullOrWhiteSpace(geo.ExitIp)) result.ExitIp = geo.ExitIp;
                        if (geo.Success)
                        {
                            result.Country = geo.Country;
                            result.CountryCode = geo.CountryCode;
                            result.City = geo.City;
                            AppendCountryObservation(result, geo.ExitIp, geo.CountryCode, checkedAt);
                        }
                        var done = Interlocked.Increment(ref completed);
                        Report("Exit IP / GeoIP", done, candidates.Count, done,
                            $"Exit locations checked: {done:N0}/{candidates.Count:N0}");
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                foreach (var result in batch)
                {
                    if (string.IsNullOrWhiteSpace(result.FailureReason)) result.FailureReason = $"Exit GeoIP: {ex.Message}";
                    Interlocked.Increment(ref completed);
                }
            }
        }

        await SaveGeoHistoryAsync(candidates, settings.OutputFile, cancellationToken).ConfigureAwait(false);
    }

    private static List<ScanResult> SelectDeepVerifyCandidates(
        IReadOnlyList<ScanResult> candidates, ScannerSettings settings)
    {
        var ordered = candidates.OrderByDescending(r => r.QualityScore)
            .ThenBy(r => r.LatencyMs ?? int.MaxValue).ToList();
        var selected = new List<ScanResult>();
        var countryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var result in ordered)
        {
            var country = string.IsNullOrWhiteSpace(result.CountryCode) ? "UNKNOWN" : result.CountryCode;
            var count = countryCounts.GetValueOrDefault(country);
            if (country != "UNKNOWN" && settings.DeepVerifyPerCountry > 0 && count >= settings.DeepVerifyPerCountry) continue;
            selected.Add(result);
            countryCounts[country] = count + 1;
            if (selected.Count >= settings.DeepVerifyTopN) break;
        }

        // If country data is unavailable, do not silently discard most working nodes.
        if (selected.Count == 0) selected.AddRange(ordered.Take(settings.DeepVerifyTopN));
        foreach (var result in ordered.Except(selected)) result.Status = "Quick verified • Deep test skipped";
        return selected;
    }

    private static void AppendCountryObservation(ScanResult result, string exitIp, string countryCode, DateTimeOffset observedAt)
    {
        var observation = $"{observedAt:O}|{exitIp}|{countryCode}";
        var entries = result.CountryHistory.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!entries.Any(e => e.EndsWith($"|{exitIp}|{countryCode}", StringComparison.OrdinalIgnoreCase)))
            entries.Add(observation);
        result.CountryHistory = string.Join(';', entries.TakeLast(20));
    }

    private static async Task SaveGeoHistoryAsync(
        IReadOnlyList<ScanResult> candidates, string outputFile, CancellationToken cancellationToken)
    {
        var outputDir = Path.GetDirectoryName(Path.GetFullPath(outputFile));
        var fallbackDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VpnScanner");
        var path = Path.Combine(string.IsNullOrWhiteSpace(outputDir) ? fallbackDir : outputDir, "geo-history.json");
        Dictionary<string, List<string>> history;
        try
        {
            history = File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) ?? new()
                : new();
        }
        catch { history = new(); }

        foreach (var result in candidates.Where(r => !string.IsNullOrWhiteSpace(r.ExitIp)))
        {
            var key = result.Node.DedupKey;
            if (!history.TryGetValue(key, out var entries)) history[key] = entries = new List<string>();
            var entry = $"{result.GeoCheckedAtUtc:O}|{result.ExitIp}|{result.CountryCode}|{result.Country}";
            if (entries.Count == 0 || entries[^1] != entry) entries.Add(entry);
            if (entries.Count > 30) entries.RemoveRange(0, entries.Count - 30);
            result.CountryHistory = string.Join(';', entries.Select(item =>
            {
                var fields = item.Split('|');
                return fields.Length >= 3 ? string.Join('|', fields.Take(3)) : item;
            }));
        }

        var json = JsonSerializer.Serialize(history, new JsonSerializerOptions { WriteIndented = true });
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(path, json, new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteException($"SaveGeoHistoryAsync failed at {path}, falling back to LocalAppData", ex);
            try
            {
                Directory.CreateDirectory(fallbackDir);
                var fallbackPath = Path.Combine(fallbackDir, "geo-history.json");
                await File.WriteAllTextAsync(fallbackPath, json, new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception fallbackEx)
            {
                DebugLog.WriteException("SaveGeoHistoryAsync fallback failed", fallbackEx);
            }
        }
    }

    private static IEnumerable<ScanResult> SortWorked(IEnumerable<ScanResult> worked)
        => worked
            .OrderByDescending(result => result.QualityScore)
            .ThenBy(result => result.StabilitySortRank)
            .ThenByDescending(result => result.YouTubeReady == true)
            .ThenByDescending(result => result.TelegramReady == true)
            .ThenByDescending(result => result.InstagramReady == true)
            .ThenByDescending(result => result.SpeedMbps ?? -1)
            .ThenBy(result => result.LatencyMs ?? int.MaxValue)
            .ThenBy(result => result.TcpMs ?? int.MaxValue)
            .ThenBy(result => result.Node.ProtocolRank)
            .ThenBy(result => result.Node.Address, StringComparer.OrdinalIgnoreCase);

    private static ScannerSettings CloneSettings(ScannerSettings source)
        => new()
        {
            SubscriptionUrl = source.SubscriptionUrl,
            Filters = source.Filters,
            XrayPath = source.XrayPath,
            OutputFile = source.OutputFile,
            TcpConcurrency = source.TcpConcurrency,
            TcpTimeoutMs = source.TcpTimeoutMs,
            BatchSize = source.BatchSize,
            BatchConcurrency = source.BatchConcurrency,
            CoreStartupTimeoutMs = source.CoreStartupTimeoutMs,
            RetryFailedOnce = false,
            RetryLimit = source.RetryLimit,
            LatencyUrl = source.LatencyUrl,
            HttpTimeoutSeconds = source.HttpTimeoutSeconds,
            LatencyAttempts = source.LatencyAttempts,
            MinimumSuccessfulRequests = source.MinimumSuccessfulRequests,
            TestInstagram = source.TestInstagram,
            InstagramUrl = source.InstagramUrl,
            TestTelegram = source.TestTelegram,
            TelegramDownloadUrl = source.TelegramDownloadUrl,
            TelegramUploadUrl = source.TelegramUploadUrl,
            TestYouTubeStream = source.TestYouTubeStream,
            YouTubeStreamUrl = source.YouTubeStreamUrl,
            YouTubeThumbnailUrl = source.YouTubeThumbnailUrl,
            EnableStabilityCheck = source.EnableStabilityCheck,
            MaxAllowedJitterMs = source.MaxAllowedJitterMs,
            FilterBadScores = source.FilterBadScores,
            MinimumQualityScore = source.MinimumQualityScore,
            EnableSpeedTest = source.EnableSpeedTest,
            SpeedTestUrl = source.SpeedTestUrl,
            SpeedTestTopN = source.SpeedTestTopN,
            SpeedTestMegabytes = source.SpeedTestMegabytes,
            SpeedConcurrency = source.SpeedConcurrency,
            SpeedStreamsPerConfig = source.SpeedStreamsPerConfig,
            EnableGeoLookup = source.EnableGeoLookup,
            GeoLookupMode = source.GeoLookupMode,
            DeepVerifyTopN = source.DeepVerifyTopN,
            DeepVerifyPerCountry = source.DeepVerifyPerCountry,
            UploadTestTopN = source.UploadTestTopN
        };

    private void Report(string phase, int completed, int total, int worked, string message)
    {
        // Hundreds of concurrent probes can otherwise enqueue thousands of WPF dispatcher
        // updates per second. Limit UI progress notifications to roughly 10 Hz, while always
        // delivering the final state of a phase.
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastProgressTick);
        var force = total <= 1 || completed >= total;

        if (!force && now - previous < 100)
        {
            return;
        }

        if (!force && Interlocked.CompareExchange(ref _lastProgressTick, now, previous) != previous)
        {
            return;
        }

        if (force)
        {
            Interlocked.Exchange(ref _lastProgressTick, now);
        }

        ProgressChanged?.Invoke(new ScanProgress(phase, completed, total, worked, message));
    }

    public void Dispose() => _subscriptionService.Dispose();
}

public static class ResultWriter
{
    public static async Task WriteAsync(
        string outputFile,
        IReadOnlyList<ScanResult> worked,
        IReadOnlyList<ScanResult> allResults,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(outputFile);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var txt = FormatNodesText(worked);
        await File.WriteAllTextAsync(fullPath, txt, new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        var speedPath = Path.Combine(
            directory ?? AppContext.BaseDirectory,
            $"{Path.GetFileNameWithoutExtension(fullPath)}.speed.txt");

        await File.WriteAllTextAsync(speedPath, txt, new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        var tunneledWorked = worked.Where(r => r.VpnCategory == "Tunneled").ToList();
        var tunneledPath = Path.Combine(
            directory ?? AppContext.BaseDirectory,
            $"{Path.GetFileNameWithoutExtension(fullPath)}_tunneled.txt");
        await File.WriteAllTextAsync(tunneledPath, FormatNodesText(tunneledWorked), new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        var normalWorked = worked.Where(r => r.VpnCategory == "Normal").ToList();
        var normalPath = Path.Combine(
            directory ?? AppContext.BaseDirectory,
            $"{Path.GetFileNameWithoutExtension(fullPath)}_normal.txt");
        await File.WriteAllTextAsync(normalPath, FormatNodesText(normalWorked), new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        var csvPath = Path.Combine(
            directory ?? AppContext.BaseDirectory,
            $"{Path.GetFileNameWithoutExtension(fullPath)}.csv");
        var csv = new StringBuilder();
        csv.AppendLine("Rank,Protocol,Network,Security,Address,Port,Country,City,TcpMs,LatencyMs,Stability,JitterMs,PacketLoss,SuccessRate,InstagramReady,TelegramReady,TelegramDownMbps,TelegramUpMbps,YouTubeReady,YouTubeStreamMbps,YouTubeTtfbMs,SpeedMbps,UploadMbps,VpnCategory,QualityScore,Remark,Uri");
        for (var index = 0; index < worked.Count; index++)
        {
            var result = worked[index];
            csv.Append(index + 1).Append(',')
                .Append(EscapeCsv(result.Protocol)).Append(',')
                .Append(EscapeCsv(result.Network)).Append(',')
                .Append(EscapeCsv(result.Security)).Append(',')
                .Append(EscapeCsv(result.Address)).Append(',')
                .Append(result.Port).Append(',')
                .Append(EscapeCsv(result.CountryCode)).Append(',')
                .Append(EscapeCsv(result.City)).Append(',')
                .Append(result.TcpMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(result.LatencyMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(EscapeCsv(result.ConnectionStability)).Append(',')
                .Append(result.LatencyJitterMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(result.PacketLossPercent.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
                .Append(EscapeCsv(result.SuccessRate)).Append(',')
                .Append(result.InstagramReady?.ToString() ?? string.Empty).Append(',')
                .Append(result.TelegramReady?.ToString() ?? string.Empty).Append(',')
                .Append(result.TelegramSpeedMbps?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(result.TelegramUploadMbps?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(result.YouTubeReady?.ToString() ?? string.Empty).Append(',')
                .Append(result.YouTubeStreamMbps?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(result.YouTubeTtfbMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(result.SpeedMbps?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(result.UploadSpeedMbps?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(EscapeCsv(result.VpnCategory)).Append(',')
                .Append(result.QualityScore).Append(',')
                .Append(EscapeCsv(result.Remark)).Append(',')
                .Append(EscapeCsv(result.Node.RawUri))
                .AppendLine();
        }
        await File.WriteAllTextAsync(csvPath, csv.ToString(), new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        var summaryPath = Path.Combine(
            directory ?? AppContext.BaseDirectory,
            $"{Path.GetFileNameWithoutExtension(fullPath)}.summary.json");
        var summary = new
        {
            generatedAtUtc = DateTimeOffset.UtcNow,
            total = allResults.Count,
            tcpPassed = allResults.Count(result => result.TcpPassed),
            worked = worked.Count,
            stableCount = worked.Count(result => result.ConnectionStability == "Stable"),
            tunneledCount = worked.Count(result => result.VpnCategory == "Tunneled"),
            normalVpnCount = worked.Count(result => result.VpnCategory == "Normal"),
            instagramReady = worked.Count(result => result.InstagramReady == true),
            telegramReady = worked.Count(result => result.TelegramReady == true),
            youTubeReady = worked.Count(result => result.YouTubeReady == true),
            speedTested = worked.Count(result => result.SpeedMbps.HasValue),
            uploadTested = worked.Count(result => result.UploadSpeedMbps.HasValue),
            averageQualityScore = worked.Count > 0 ? Math.Round(worked.Average(result => result.QualityScore), 1) : 0,
            byProtocol = worked.GroupBy(result => result.Protocol)
                .ToDictionary(group => group.Key, group => group.Count()),
            byCountry = worked.Where(result => !string.IsNullOrWhiteSpace(result.CountryCode))
                .GroupBy(result => result.CountryCode)
                .ToDictionary(group => group.Key, group => group.Count())
        };
        var summaryJson = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(summaryPath, summaryJson, new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);
    }

    private static string FormatNodesText(IReadOnlyList<ScanResult> list)
    {
        var txt = string.Join(Environment.NewLine, list.Select(result =>
        {
            var newRemark = BuildStructuredName(result);
            var rawUri = result.Node.RawUri;
            var hashIndex = rawUri.IndexOf('#');
            var baseUri = hashIndex >= 0 ? rawUri[..hashIndex] : rawUri;
            return $"{baseUri}#{Uri.EscapeDataString(newRemark)}";
        }));
        if (txt.Length > 0)
        {
            txt += Environment.NewLine;
        }
        return txt;
    }

    /// <summary>
    /// Builds a "Country | City | Download Speed | Upload Speed | Tag | Rating" name,
    /// e.g. "Germany | Frankfurt | Down: 45.2 Mbps | Up: 3.8 Mbps | [Tunneled] | ⭐87".
    /// </summary>
    private static string BuildStructuredName(ScanResult result)
    {
        var countryPart = string.IsNullOrWhiteSpace(result.Country) ? "Unknown" : result.Country.Trim();
        var cityPart = string.IsNullOrWhiteSpace(result.City) ? "Unknown" : result.City.Trim();
        var downPart = result.SpeedMbps.HasValue
            ? $"Down: {result.SpeedMbps.Value.ToString("0.0", CultureInfo.InvariantCulture)} Mbps"
            : "Down: 0.0 Mbps";
        var upPart = result.UploadSpeedMbps.HasValue
            ? $"Up: {result.UploadSpeedMbps.Value.ToString("0.0", CultureInfo.InvariantCulture)} Mbps"
            : null;
        var categoryPart = result.VpnCategory != "Untested" ? $"[{result.VpnCategory}]" : null;
        var scorePart = $"⭐{result.QualityScore}";

        var parts = new List<string> { countryPart, cityPart, downPart };
        if (upPart != null) parts.Add(upPart);
        if (categoryPart != null) parts.Add(categoryPart);
        parts.Add(scorePart);

        return string.Join(" | ", parts);
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }
}
