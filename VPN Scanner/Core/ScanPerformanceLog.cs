using System.Diagnostics;
using System.IO;
using System.Text;

namespace VpnScanner.Core;

internal sealed class ScanPerformanceLog
{
    public static string DirectoryPath { get; } = Path.Combine(
        Path.GetDirectoryName(DebugLog.LogPath)!, "Performance");

    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly Stopwatch _total = Stopwatch.StartNew();
    private readonly StringBuilder _entries = new();
    private string? _stage;
    private long _stageStarted;
    private double _slowestMs = -1;
    private string? _slowestStage;

    public ScanPerformanceLog(ScannerSettings settings)
    {
        _entries.AppendLine("VPN Scanner performance report (v1)");
        _entries.AppendLine(FormattableString.Invariant(
            $"started_utc={_startedAt:O} app_version={typeof(ScannerEngine).Assembly.GetName().Version} logical_cpus={Environment.ProcessorCount}"));
        _entries.AppendLine($"settings subscription_workers={settings.SubscriptionConcurrency} tcp_workers={settings.TcpConcurrency} tcp_timeout_ms={settings.TcpTimeoutMs} batch_size={settings.BatchSize} batch_workers={settings.BatchConcurrency} http_timeout_s={settings.HttpTimeoutSeconds} latency_attempts={settings.LatencyAttempts}");
        _entries.AppendLine($"options focused={settings.FocusedScan == true} retry={settings.RetryFailedOnce && settings.FocusedScan != true} retry_limit={settings.RetryLimit} geo={settings.EnableGeoLookup} deep_limit={settings.DeepVerifyTopN} instagram={settings.TestInstagram} telegram={settings.TestTelegram} youtube={settings.TestYouTubeStream} stability={settings.EnableStabilityCheck}");
        _entries.AppendLine($"speed enabled={settings.EnableSpeedTest} limit={settings.SpeedTestTopN} workers={settings.SpeedConcurrency} download_mb={settings.SpeedTestMegabytes} streams={settings.SpeedStreamsPerConfig} upload={settings.EnableUploadTest} upload_limit={settings.UploadTestTopN} upload_mb={settings.UploadTestMegabytes}");
    }

    public void StartStage(string name, FormattableString? input = null)
    {
        _stage = name;
        _stageStarted = Stopwatch.GetTimestamp();
        if (input != null)
            _entries.AppendLine($"input {name}: {FormattableString.Invariant(input)}");
    }

    public void CompleteStage(FormattableString? output = null)
    {
        var elapsed = Stopwatch.GetElapsedTime(_stageStarted).TotalMilliseconds;
        _entries.Append(FormattableString.Invariant($"stage {_stage}: {elapsed:F1} ms"));
        if (output != null)
            _entries.Append($" | {FormattableString.Invariant(output)}");
        _entries.AppendLine();
        if (elapsed > _slowestMs)
        {
            _slowestMs = elapsed;
            _slowestStage = _stage;
        }
        _stage = null;
    }

    public async Task SaveAsync(string outcome, int? exportedCount, string? errorType)
    {
        _total.Stop();
        if (_stage != null)
        {
            _entries.AppendLine(FormattableString.Invariant(
                $"stage {_stage}: {Stopwatch.GetElapsedTime(_stageStarted).TotalMilliseconds:F1} ms | interrupted"));
        }
        if (_slowestStage != null)
            _entries.AppendLine(FormattableString.Invariant($"slowest_completed_stage={_slowestStage} ({_slowestMs:F1} ms)"));
        _entries.Append(FormattableString.Invariant($"outcome={outcome} total_ms={_total.Elapsed.TotalMilliseconds:F1}"));
        if (exportedCount.HasValue)
            _entries.Append($" exported={exportedCount.Value}");
        if (errorType != null)
            _entries.Append($" error_type={errorType}");
        _entries.AppendLine();

        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var fileName = FormattableString.Invariant($"scan-{_startedAt:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.log");
            await File.WriteAllTextAsync(Path.Combine(DirectoryPath, fileName), _entries.ToString()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write($"Performance report could not be saved: {ex.GetType().Name}");
        }
    }
}
