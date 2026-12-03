using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace VpnScanner.Core;

public enum GeoLookupMode
{
    Auto,
    SystemVpn,
    ProxyTunnel
}

public sealed class ScannerSettings
{
    public string SubscriptionUrl { get; set; } = string.Empty;
    public bool UseBarryFarDefaults { get; set; } = true;
    public List<SubscriptionSource> CustomSubscriptionSources { get; set; } = [];
    public List<string> SubscriptionUrls { get; set; } = [];
    public int SubscriptionConcurrency { get; set; } = 6;
    public int SubscriptionTimeoutSeconds { get; set; } = 20;
    public bool CacheSubscriptionsLocally { get; set; } = true;

    internal static string BundledXrayPath => Path.Combine(AppContext.BaseDirectory, "Core", "xray.exe");
    public string XrayPath { get; set; } = BundledXrayPath;

    internal static string ResolveXrayPath(string? configuredPath)
    {
        var path = configuredPath?.Trim() ?? string.Empty;
        if (File.Exists(path)) return Path.GetFullPath(path);
        return File.Exists(BundledXrayPath) || path.Length == 0 ? BundledXrayPath : path;
    }
    public string OutputFile { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VpnScanner", "worked.txt");
    // Default to VLESS; the Settings checkboxes add other protocols explicitly.
    public string Filters { get; set; } = "protocol=vless";

    public int TcpConcurrency { get; set; } = 256;
    public int TcpTimeoutMs { get; set; } = 2500;
    public int BatchSize { get; set; } = 128;
    public int BatchConcurrency { get; set; } = 4;
    public int CoreStartupTimeoutMs { get; set; } = 6000;
    public bool RetryFailedOnce { get; set; } = true;
    public bool? FocusedScan { get; set; }
    public int RetryLimit { get; set; } = 500;

    public string LatencyUrl { get; set; } = "https://www.google.com/generate_204";
    public int HttpTimeoutSeconds { get; set; } = 9;
    public int LatencyAttempts { get; set; } = 7;
    public int MinimumSuccessfulRequests { get; set; } = 5;

    public bool TestInstagram { get; set; } = false;
    public string InstagramUrl { get; set; } = "https://www.instagram.com/";

    public bool TestTelegram { get; set; } = false;
    public string TelegramDownloadUrl { get; set; } = "https://telegram.org/js/telegram-widget.js";
    public string TelegramUploadUrl { get; set; } = "https://telegram.org/";

    public bool TestYouTubeStream { get; set; } = false;
    public string YouTubeStreamUrl { get; set; } = "https://www.youtube.com/generate_204";
    public string YouTubeThumbnailUrl { get; set; } = "https://i.ytimg.com/vi/aqz-KE-bpKQ/hqdefault.jpg";
    public double YouTubeMinimumMbps { get; set; } = 5;

    public bool EnableStabilityCheck { get; set; } = false;
    public int MaxAllowedJitterMs { get; set; } = 400;

    public bool FilterBadScores { get; set; } = false;
    public int MinimumQualityScore { get; set; } = 0;

    public bool EnableSpeedTest { get; set; } = false;
    public string SpeedTestUrl { get; set; } = "https://wowshop.bot/speedtest.mkv";
    public int SpeedTestTopN { get; set; } = 20;
    public int SpeedTestMegabytes { get; set; } = 6;
    public int SpeedConcurrency { get; set; } = 8;
    public int SpeedStreamsPerConfig { get; set; } = 2;
    internal int? SpeedTestBudgetSeconds { get; set; }

    public bool EnableUploadTest { get; set; } = false;
    public string UploadTestUrl { get; set; } = "https://speed.cloudflare.com/__up";
    public int UploadTestMegabytes { get; set; } = 3;
    public double TunnelThresholdMbps { get; set; } = 2.0;

    public bool EnableGeoLookup { get; set; } = true;
    public GeoLookupMode GeoLookupMode { get; set; } = GeoLookupMode.ProxyTunnel;
    public int DeepVerifyTopN { get; set; } = 50;
    public int DeepVerifyPerCountry { get; set; } = 2;
    public int UploadTestTopN { get; set; } = 10;

    public IReadOnlyList<SubscriptionSource> GetEffectiveSources()
    {
        var sources = new List<SubscriptionSource>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddSource(SubscriptionSource source)
        {
            if (source == null || !source.Enabled) return;
            if (string.IsNullOrWhiteSpace(source.PrimaryUrl)) return;

            var trimmed = source.PrimaryUrl.Trim();
            if (seenUrls.Add(trimmed))
            {
                sources.Add(source);
            }
        }

        var defaultSources = SubscriptionService.GetBarryFarDefaultSources();
        var defaultUrls = new HashSet<string>(
            defaultSources.Select(s => s.PrimaryUrl.Trim()),
            StringComparer.OrdinalIgnoreCase);

        bool hasConfiguredBarryFar = CustomSubscriptionSources != null &&
            CustomSubscriptionSources.Any(s => !string.IsNullOrWhiteSpace(s.PrimaryUrl) && defaultUrls.Contains(s.PrimaryUrl.Trim()));

        if (hasConfiguredBarryFar)
        {
            // CustomSubscriptionSources already contains the Barry-Far source entries (configured by UI or caller).
            // Process CustomSubscriptionSources directly to respect enabled/disabled flags and custom URLs.
            // Do NOT add defaultSources again to prevent 38-source duplication.
            if (CustomSubscriptionSources != null)
            {
                foreach (var s in CustomSubscriptionSources)
                {
                    if (!UseBarryFarDefaults && !string.IsNullOrWhiteSpace(s.PrimaryUrl) && defaultUrls.Contains(s.PrimaryUrl.Trim()))
                    {
                        continue;
                    }

                    TryAddSource(s);
                }
            }
        }
        else
        {
            // CustomSubscriptionSources does not contain configured Barry-Far entries.
            // If UseBarryFarDefaults is enabled, add default Barry-Far sources.
            if (UseBarryFarDefaults)
            {
                foreach (var s in defaultSources)
                {
                    TryAddSource(s);
                }
            }

            // Append any additional custom sources from CustomSubscriptionSources
            if (CustomSubscriptionSources != null)
            {
                foreach (var s in CustomSubscriptionSources)
                {
                    TryAddSource(s);
                }
            }
        }

        // Append any URLs in SubscriptionUrls
        if (SubscriptionUrls != null)
        {
            int idx = 1;
            foreach (var url in SubscriptionUrls)
            {
                if (!string.IsNullOrWhiteSpace(url))
                {
                    var trimmed = url.Trim();
                    if (!seenUrls.Contains(trimmed))
                    {
                        var name = Path.GetFileName(trimmed) is { Length: > 0 } fn ? fn : $"Custom {idx++}";
                        TryAddSource(new SubscriptionSource(name, trimmed));
                    }
                }
            }
        }

        // Append any URLs/file paths in SubscriptionUrl
        if (!string.IsNullOrWhiteSpace(SubscriptionUrl))
        {
            var items = SubscriptionUrl.Split(new[] { '\r', '\n', ';', ',' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var item in items)
            {
                var trimmed = item.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !seenUrls.Contains(trimmed))
                {
                    var name = Path.GetFileName(trimmed) is { Length: > 0 } fn ? fn : trimmed;
                    TryAddSource(new SubscriptionSource(name, trimmed));
                }
            }
        }

        return sources;
    }

    public void Validate()
    {
        var effectiveSources = GetEffectiveSources();
        if (effectiveSources.Count == 0)
        {
            throw new InvalidOperationException("No subscription sources configured. Enable Barry-Far subscriptions or enter a valid URL/file.");
        }

        if (string.IsNullOrWhiteSpace(XrayPath) || !File.Exists(XrayPath))
        {
            throw new FileNotFoundException("xray.exe was not found. Select the Xray executable first.", XrayPath);
        }

        if (string.IsNullOrWhiteSpace(OutputFile))
        {
            throw new InvalidOperationException("Choose an output file.");
        }

        if (!Uri.TryCreate(LatencyUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Latency test URL is invalid.");
        }

        if (TestInstagram && !Uri.TryCreate(InstagramUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Instagram test URL is invalid.");
        }

        if (TestTelegram && !Uri.TryCreate(TelegramDownloadUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Telegram download test URL is invalid.");
        }

        if (TestYouTubeStream && !Uri.TryCreate(YouTubeStreamUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("YouTube stream test URL is invalid.");
        }

        if (EnableSpeedTest && !Uri.TryCreate(SpeedTestUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Speed-test URL is invalid.");
        }

        if (EnableUploadTest && !Uri.TryCreate(UploadTestUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Upload-test URL is invalid.");
        }

        TcpConcurrency = Math.Clamp(TcpConcurrency, 1, 1024);
        TcpTimeoutMs = Math.Clamp(TcpTimeoutMs, 500, 30_000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        BatchConcurrency = Math.Clamp(BatchConcurrency, 1, 12);
        RetryLimit = Math.Clamp(RetryLimit, 0, 5000);
        CoreStartupTimeoutMs = Math.Clamp(CoreStartupTimeoutMs, 1000, 30_000);
        HttpTimeoutSeconds = Math.Clamp(HttpTimeoutSeconds, 2, 60);
        LatencyAttempts = Math.Clamp(LatencyAttempts, 1, 10);
        MinimumSuccessfulRequests = Math.Clamp(MinimumSuccessfulRequests, 1, LatencyAttempts);
        MaxAllowedJitterMs = Math.Clamp(MaxAllowedJitterMs, 50, 5000);
        MinimumQualityScore = Math.Clamp(MinimumQualityScore, 0, 100);
        SpeedTestTopN = Math.Clamp(SpeedTestTopN, 1, 2000);
        SpeedTestMegabytes = Math.Clamp(SpeedTestMegabytes, 1, 500);
        SpeedConcurrency = Math.Clamp(SpeedConcurrency, 1, 64);
        SpeedStreamsPerConfig = Math.Clamp(SpeedStreamsPerConfig, 1, 8);
        UploadTestMegabytes = Math.Clamp(UploadTestMegabytes, 1, 100);
        TunnelThresholdMbps = Math.Clamp(TunnelThresholdMbps, 0.1, 100.0);
        DeepVerifyTopN = Math.Clamp(DeepVerifyTopN, 1, 2000);
        DeepVerifyPerCountry = Math.Clamp(DeepVerifyPerCountry, 0, 20);
        UploadTestTopN = Math.Clamp(UploadTestTopN, 1, 500);
    }
}

public sealed class ProxyNode
{
    public required string Protocol { get; init; } // "vless", "vmess", "trojan", "ss"
    public required string RawUri { get; init; }
    public required string Address { get; init; }
    public required int Port { get; init; }
    public required string Id { get; init; } // Password or UUID

    public string Encryption { get; init; } = "none";
    public string Flow { get; init; } = string.Empty;
    public string Network { get; init; } = "raw"; // tcp/raw, ws, grpc, httpupgrade, xhttp
    public string Security { get; init; } = "none"; // tls, reality, none
    public string Sni { get; init; } = string.Empty;
    public string Fingerprint { get; init; } = "chrome";
    public string PublicKey { get; init; } = string.Empty;
    public string ShortId { get; init; } = string.Empty;
    public string SpiderX { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public string Path { get; init; } = "/";
    public string ServiceName { get; init; } = string.Empty;
    public string Authority { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public string Alpn { get; init; } = string.Empty;
    public string HeaderType { get; init; } = "none";
    public bool AllowInsecure { get; init; }
    public string Remark { get; init; } = string.Empty;
    public required string DedupKey { get; init; }
    
    // VMess specific
    public int AlterId { get; init; } = 0;

    public int ProtocolRank
    {
        get
        {
            var protoLower = Protocol.ToLowerInvariant();
            var protocolRank = protoLower switch
            {
                "vless" => 0,
                "vmess" => 1,
                "trojan" => 2,
                "shadowsocks" => 3,
                "ss" => 3,
                "hysteria2" => 4,
                "hy2" => 4,
                _ => 5
            };

            var netLower = Network.ToLowerInvariant();
            var transportRank = netLower switch
            {
                "grpc" => 0,
                "ws" => 1,
                _ when Security.Equals("reality", StringComparison.OrdinalIgnoreCase) => 2,
                "raw" => 3,
                "tcp" => 3,
                "httpupgrade" => 4,
                "xhttp" => 5,
                _ => 6
            };

            // Transport preference is the primary sort key: gRPC, WS, Reality, TCP/RAW.
            // Protocol type only breaks ties inside the same transport class.
            return (transportRank * 10) + protocolRank;
        }
    }

    public string ProtocolClass
    {
        get
        {
            var protoLower = Protocol.ToLowerInvariant();
            if (protoLower is "hysteria2" or "hy2") return "Hysteria2";

            var netLower = Network.ToLowerInvariant();
            if (netLower == "grpc") return "gRPC";
            if (netLower == "ws") return "WebSocket";
            if (Security.ToLowerInvariant() == "reality") return "Reality";
            if (netLower is "tcp" or "raw") return "TCP/RAW";
            return Network;
        }
    }

    public bool IsXraySupported =>
        Protocol.Equals("vless", StringComparison.OrdinalIgnoreCase) ||
        Protocol.Equals("vmess", StringComparison.OrdinalIgnoreCase) ||
        Protocol.Equals("trojan", StringComparison.OrdinalIgnoreCase) ||
        Protocol.Equals("shadowsocks", StringComparison.OrdinalIgnoreCase) ||
        Protocol.Equals("ss", StringComparison.OrdinalIgnoreCase);
}

public sealed class ScanResult : INotifyPropertyChanged
{
    private int _serverDisplayOrder;
    private string _status = "Queued";
    private string _failureReason = string.Empty;
    private int? _tcpMs;
    private int? _latencyMs;
    private int _successfulRequests;
    private int _attemptedRequests;
    private bool? _instagramReady;
    private bool? _telegramReady;
    private double? _telegramSpeedMbps;
    private double? _telegramUploadMbps;
    private bool? _youTubeReady;
    private double? _youTubeStreamMbps;
    private int? _youTubeTtfbMs;
    private int _latencyJitterMs;
    private double _packetLossPercent;
    private string _connectionStability = "Untested";
    private double? _speedMbps;
    private double? _uploadSpeedMbps;
    private string _vpnCategory = "Untested";
    private string _exitIp = string.Empty;
    private string _country = string.Empty;
    private string _countryCode = string.Empty;
    private string _city = string.Empty;
    private DateTimeOffset? _geoCheckedAtUtc;
    private string _countryHistory = string.Empty;

    public ScanResult(ProxyNode node)
    {
        Node = node;
    }

    public ProxyNode Node { get; }
    public string ServerDisplayName => _serverDisplayOrder > 0 ? $"Server {_serverDisplayOrder}" : "Server";

    internal void SetServerDisplayOrder(int order)
    {
        if (_serverDisplayOrder == order) return;
        _serverDisplayOrder = order;
        OnPropertyChanged(nameof(ServerDisplayName));
    }

    public string Protocol => Node.Protocol.ToUpperInvariant();
    public string Address => Node.Address;
    public int Port => Node.Port;
    public string Network => Node.Network;
    public string Security => Node.Security;
    public string ProtocolClass => Node.ProtocolClass;
    public int ProtocolRank => Node.ProtocolRank;
    public string Remark => Node.Remark;
    public bool IsXraySupported => Node.IsXraySupported;

    public string Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
            {
                NotifyStatusProperties();
            }
        }
    }

    public string FailureReason
    {
        get => _failureReason;
        set => SetField(ref _failureReason, value);
    }

    public int? TcpMs
    {
        get => _tcpMs;
        set
        {
            if (SetField(ref _tcpMs, value))
            {
                OnPropertyChanged(nameof(TcpDisplay));
                OnPropertyChanged(nameof(TcpQuality));
                OnPropertyChanged(nameof(TcpSortValue));
                OnPropertyChanged(nameof(TcpPassed));
            }
        }
    }

    public int? LatencyMs
    {
        get => _latencyMs;
        set
        {
            if (SetField(ref _latencyMs, value))
            {
                OnPropertyChanged(nameof(LatencyDisplay));
                OnPropertyChanged(nameof(LatencyQuality));
                OnPropertyChanged(nameof(LatencySortValue));
                OnPropertyChanged(nameof(FunctionalPassed));
                OnPropertyChanged(nameof(IsWorking));
                OnPropertyChanged(nameof(SortStateRank));
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    public int SuccessfulRequests
    {
        get => _successfulRequests;
        set
        {
            if (SetField(ref _successfulRequests, value))
            {
                OnPropertyChanged(nameof(SuccessRate));
                OnPropertyChanged(nameof(FunctionalPassed));
                OnPropertyChanged(nameof(IsWorking));
                OnPropertyChanged(nameof(SortStateRank));
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    public int AttemptedRequests
    {
        get => _attemptedRequests;
        set
        {
            if (SetField(ref _attemptedRequests, value))
            {
                OnPropertyChanged(nameof(SuccessRate));
            }
        }
    }

    public string SuccessRate => AttemptedRequests <= 0
        ? "—"
        : $"{SuccessfulRequests}/{AttemptedRequests}";

    public bool? InstagramReady
    {
        get => _instagramReady;
        set
        {
            if (SetField(ref _instagramReady, value))
            {
                OnPropertyChanged(nameof(InstagramDisplay));
                OnPropertyChanged(nameof(InstagramSortRank));
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    public string InstagramDisplay => InstagramReady switch
    {
        true => "Ready",
        false => "Blocked",
        null => "Not tested"
    };

    public bool? TelegramReady
    {
        get => _telegramReady;
        set
        {
            if (SetField(ref _telegramReady, value))
            {
                OnPropertyChanged(nameof(TelegramDisplay));
                OnPropertyChanged(nameof(TelegramSortRank));
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    public double? TelegramSpeedMbps
    {
        get => _telegramSpeedMbps;
        set
        {
            if (SetField(ref _telegramSpeedMbps, value))
            {
                OnPropertyChanged(nameof(TelegramDisplay));
                OnPropertyChanged(nameof(QualityScore));
            }
        }
    }

    public double? TelegramUploadMbps
    {
        get => _telegramUploadMbps;
        set
        {
            if (SetField(ref _telegramUploadMbps, value))
            {
                OnPropertyChanged(nameof(TelegramDisplay));
                OnPropertyChanged(nameof(QualityScore));
            }
        }
    }

    public string TelegramDisplay
    {
        get
        {
            if (TelegramReady == false) return "Blocked";
            if (TelegramReady == true)
            {
                var parts = new List<string>();
                if (TelegramSpeedMbps.HasValue) parts.Add($"{TelegramSpeedMbps.Value:0.0}M↓");
                if (TelegramUploadMbps.HasValue) parts.Add($"{TelegramUploadMbps.Value:0.0}M↑");
                return parts.Count > 0 ? $"Ready ({string.Join(" ", parts)})" : "Ready";
            }
            return "—";
        }
    }

    public int TelegramSortRank => TelegramReady switch
    {
        true => 0,
        null => 1,
        false => 2
    };

    public bool? YouTubeReady
    {
        get => _youTubeReady;
        set
        {
            if (SetField(ref _youTubeReady, value))
            {
                OnPropertyChanged(nameof(YouTubeDisplay));
                OnPropertyChanged(nameof(YouTubeSortRank));
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    public double? YouTubeStreamMbps
    {
        get => _youTubeStreamMbps;
        set
        {
            if (SetField(ref _youTubeStreamMbps, value))
            {
                OnPropertyChanged(nameof(YouTubeDisplay));
                OnPropertyChanged(nameof(QualityScore));
            }
        }
    }

    public int? YouTubeTtfbMs
    {
        get => _youTubeTtfbMs;
        set
        {
            if (SetField(ref _youTubeTtfbMs, value))
            {
                OnPropertyChanged(nameof(YouTubeDisplay));
            }
        }
    }

    public string YouTubeDisplay
    {
        get
        {
            if (YouTubeReady == false) return "Not verified";
            if (YouTubeReady == true)
            {
                if (YouTubeStreamMbps.HasValue)
                {
                    var ttfb = YouTubeTtfbMs.HasValue ? $" {YouTubeTtfbMs.Value}ms" : "";
                    return $"Ready ({YouTubeStreamMbps.Value:0.0} Mbps{ttfb})";
                }
                return "Ready";
            }
            return "—";
        }
    }

    public int YouTubeSortRank => YouTubeReady switch
    {
        true => 0,
        null => 1,
        false => 2
    };

    public int LatencyJitterMs
    {
        get => _latencyJitterMs;
        set
        {
            if (SetField(ref _latencyJitterMs, value))
            {
                OnPropertyChanged(nameof(StabilityDisplay));
                OnPropertyChanged(nameof(QualityScore));
            }
        }
    }

    public double PacketLossPercent
    {
        get => _packetLossPercent;
        set
        {
            if (SetField(ref _packetLossPercent, value))
            {
                OnPropertyChanged(nameof(StabilityDisplay));
                OnPropertyChanged(nameof(QualityScore));
            }
        }
    }

    public string ConnectionStability
    {
        get => _connectionStability;
        set
        {
            if (SetField(ref _connectionStability, value))
            {
                OnPropertyChanged(nameof(StabilityDisplay));
                OnPropertyChanged(nameof(StabilitySortRank));
            }
        }
    }

    public string StabilityDisplay
    {
        get
        {
            if (ConnectionStability is "Untested" or "") return "—";
            if (PacketLossPercent > 0) return $"{ConnectionStability} ({PacketLossPercent:0}% loss)";
            if (LatencyJitterMs > 0) return $"{ConnectionStability} (Jitter {LatencyJitterMs}ms)";
            return ConnectionStability;
        }
    }

    public int StabilitySortRank => ConnectionStability switch
    {
        "Stable" => 0,
        "Unstable" => 1,
        "High Loss" => 2,
        _ => 3
    };

    public double? SpeedMbps
    {
        get => _speedMbps;
        set
        {
            if (SetField(ref _speedMbps, value))
            {
                OnPropertyChanged(nameof(SpeedDisplay));
                OnPropertyChanged(nameof(SpeedQuality));
                OnPropertyChanged(nameof(SpeedSortValue));
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    public double? UploadSpeedMbps
    {
        get => _uploadSpeedMbps;
        set
        {
            if (SetField(ref _uploadSpeedMbps, value))
            {
                OnPropertyChanged(nameof(UploadSpeedDisplay));
                OnPropertyChanged(nameof(UploadDisplay));
                OnPropertyChanged(nameof(UploadQuality));
                OnPropertyChanged(nameof(UploadSortValue));
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    public string VpnCategory
    {
        get => _vpnCategory;
        set
        {
            if (SetField(ref _vpnCategory, value))
            {
                OnPropertyChanged(nameof(UploadQuality));
            }
        }
    }

    public string ExitIp
    {
        get => _exitIp;
        set => SetField(ref _exitIp, value);
    }

    public string Country
    {
        get => _country;
        set
        {
            if (SetField(ref _country, value))
            {
                OnPropertyChanged(nameof(LocationDisplay));
            }
        }
    }

    public string CountryCode
    {
        get => _countryCode;
        set
        {
            if (SetField(ref _countryCode, value))
            {
                OnPropertyChanged(nameof(LocationDisplay));
            }
        }
    }

    public string City
    {
        get => _city;
        set
        {
            if (SetField(ref _city, value))
            {
                OnPropertyChanged(nameof(LocationDisplay));
            }
        }
    }

    public DateTimeOffset? GeoCheckedAtUtc
    {
        get => _geoCheckedAtUtc;
        set => SetField(ref _geoCheckedAtUtc, value);
    }

    public string CountryHistory
    {
        get => _countryHistory;
        set
        {
            if (SetField(ref _countryHistory, value)) OnPropertyChanged(nameof(CountryRotationDisplay));
        }
    }

    public string CountryRotationDisplay
    {
        get
        {
            var countries = CountryHistory.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Split('|').ElementAtOrDefault(2) ?? string.Empty)
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return countries.Count > 1 ? $"Rotating: {string.Join(" → ", countries)}" : countries.Count == 1 ? "One observation" : "No history";
        }
    }

    public string ExitIpDisplay => string.IsNullOrWhiteSpace(ExitIp) ? "—" : ExitIp;

    /// <summary>
    /// "CountryCode - City" for display, or a placeholder when the geo lookup hasn't
    /// completed yet (or failed / was disabled).
    /// </summary>
    public string LocationDisplay
    {
        get
        {
            var hasCountry = !string.IsNullOrWhiteSpace(CountryCode);
            var hasCity = !string.IsNullOrWhiteSpace(City);
            if (!hasCountry && !hasCity)
            {
                return "—";
            }
            return $"{(hasCountry ? CountryCode : "??")} - {(hasCity ? City : "Unknown")}";
        }
    }

    public string StatusKind
    {
        get
        {
            if (Status.StartsWith("Working", StringComparison.OrdinalIgnoreCase)) return "Working";
            if (Status.Contains("error", StringComparison.OrdinalIgnoreCase)) return "Error";
            if (Status.Contains("retry", StringComparison.OrdinalIgnoreCase)) return "Retry";
            if (Status.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || Status.Contains("not working", StringComparison.OrdinalIgnoreCase)) return "Failed";
            if (Status.Contains("testing", StringComparison.OrdinalIgnoreCase)
                || Status.Contains("starting", StringComparison.OrdinalIgnoreCase)
                || Status.Contains("queued", StringComparison.OrdinalIgnoreCase) && Status.Contains("speed", StringComparison.OrdinalIgnoreCase)) return "Testing";
            if (Status.Contains("passed", StringComparison.OrdinalIgnoreCase)) return "Passed";
            return "Queued";
        }
    }

    public int SortStateRank => StatusKind switch
    {
        "Working" => 0,
        "Passed" => 1,
        "Testing" => 2,
        "Retry" => 3,
        "Queued" => 4,
        "Failed" => 5,
        "Error" => 6,
        _ => 7
    };

    public int InstagramSortRank => InstagramReady switch
    {
        true => 0,
        null => 1,
        false => 2
    };

    public int TcpSortValue => TcpMs ?? int.MaxValue;
    public int LatencySortValue => LatencyMs ?? int.MaxValue;
    public int RecommendationRank { get; set; } = int.MaxValue;
    public double SpeedSortValue => SpeedMbps ?? -1d;
    public double UploadSortValue => UploadSpeedMbps ?? -1d;

    public string TcpDisplay => TcpMs.HasValue
        ? $"{TcpMs.Value} ms"
        : Status.Contains("TCP failed", StringComparison.OrdinalIgnoreCase) ? "Failed" : "—";

    public string LatencyDisplay => LatencyMs.HasValue
        ? $"{LatencyMs.Value} ms"
        : StatusKind is "Failed" or "Error" ? "Failed" : "—";

    public string SpeedDisplay => SpeedMbps.HasValue
        ? SpeedMbps.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
        : "—";

    public string UploadSpeedDisplay => UploadSpeedMbps.HasValue
        ? UploadSpeedMbps.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
        : "—";

    public string UploadDisplay => UploadSpeedDisplay;

    public string UploadQuality => VpnCategory switch
    {
        "Tunneled" => "Excellent",
        "Normal" => "Fair",
        _ => "Untested"
    };



    private int? _storedQualityScore;
    public int? StoredQualityScore
    {
        get => _storedQualityScore;
        set
        {
            if (SetField(ref _storedQualityScore, value))
            {
                OnPropertyChanged(nameof(QualityScore));
                OnPropertyChanged(nameof(QualityGrade));
            }
        }
    }

    /// <summary>
    /// Overall 0-100 quality score combining latency (25 pts), download speed (20 pts),
    /// stability/jitter (15 pts), HTTP success rate (10 pts), Instagram reachability (10 pts),
    /// Telegram reachability & speed (10 pts), and YouTube video streaming rate (10 pts).
    /// If no live tests were run in the current session (e.g. file loaded), falls back to StoredQualityScore.
    /// </summary>
    public int QualityScore
    {
        get
        {
            if (LatencyMs is null && AttemptedRequests == 0 && SpeedMbps is null && StoredQualityScore.HasValue)
            {
                return StoredQualityScore.Value;
            }

            double score = 0;

            if (LatencyMs is > 0)
            {
                score += LatencyMs switch
                {
                    <= 80 => 25,
                    <= 150 => 20,
                    <= 250 => 12,
                    <= 400 => 5,
                    _ => 0
                };
            }

            if (SpeedMbps is > 0)
            {
                score += SpeedMbps switch
                {
                    >= 50 => 20,
                    >= 25 => 15,
                    >= 10 => 10,
                    >= 3 => 4,
                    _ => 0
                };
            }

            if (ConnectionStability == "Stable")
            {
                if (LatencyJitterMs <= 50) score += 15;
                else if (LatencyJitterMs <= 120) score += 10;
                else score += 5;
            }
            else if (ConnectionStability == "Unstable")
            {
                score += 2;
            }

            if (AttemptedRequests > 0)
            {
                score += (double)SuccessfulRequests / AttemptedRequests * 10;
            }

            if (InstagramReady == true)
            {
                score += 10;
            }

            if (TelegramReady == true)
            {
                score += 5;
                if ((TelegramSpeedMbps ?? 0) >= 4.0 || (TelegramUploadMbps ?? 0) >= 1.5)
                {
                    score += 5;
                }
            }

            if (YouTubeReady == true)
            {
                score += 5;
                if ((YouTubeStreamMbps ?? 0) >= 8.0 && (YouTubeTtfbMs ?? 9999) < 800)
                {
                    score += 5;
                }
            }

            return (int)Math.Round(Math.Clamp(score, 0, 100));
        }
    }

    public string QualityGrade => QualityScore switch
    {
        >= 85 => "Excellent",
        >= 65 => "Good",
        >= 40 => "Fair",
        > 0 => "Poor",
        _ => "Untested"
    };

    public string TcpQuality => GetPingQuality(TcpMs, excellent: 80, good: 150, fair: 250,
        failed: Status.Contains("TCP failed", StringComparison.OrdinalIgnoreCase));

    public string LatencyQuality => GetPingQuality(LatencyMs, excellent: 150, good: 300, fair: 600,
        failed: StatusKind is "Failed" or "Error");

    public string SpeedQuality => SpeedMbps switch
    {
        >= 50 => "Excellent",
        >= 20 => "Good",
        >= 5 => "Fair",
        > 0 => "Poor",
        _ => "Untested"
    };

    public bool TcpPassed => TcpMs is >= 0;
    public bool FunctionalPassed => LatencyMs is > 0 && SuccessfulRequests > 0;
    public bool IsWorking => FunctionalPassed || StatusKind == "Working";

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string GetPingQuality(int? value, int excellent, int good, int fair, bool failed)
    {
        if (!value.HasValue)
        {
            return failed ? "Failed" : "Untested";
        }
        if (value.Value <= excellent) return "Excellent";
        if (value.Value <= good) return "Good";
        if (value.Value <= fair) return "Fair";
        return "Poor";
    }

    private void NotifyStatusProperties()
    {
        OnPropertyChanged(nameof(StatusKind));
        OnPropertyChanged(nameof(SortStateRank));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(TcpDisplay));
        OnPropertyChanged(nameof(TcpQuality));
        OnPropertyChanged(nameof(LatencyDisplay));
        OnPropertyChanged(nameof(LatencyQuality));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed record ScanProgress(
    string Phase,
    int Completed,
    int Total,
    int Worked,
    string Message);

public sealed record TcpProbeResult(bool Success, int Milliseconds, string Error);

public sealed record FunctionalProbeResult(
    bool Success,
    int LatencyMs,
    int SuccessfulRequests,
    int AttemptedRequests,
    int LatencyJitterMs,
    double PacketLossPercent,
    string ConnectionStability,
    bool? InstagramReady,
    bool? TelegramReady,
    double? TelegramSpeedMbps,
    double? TelegramUploadMbps,
    bool? YouTubeReady,
    double? YouTubeStreamMbps,
    int? YouTubeTtfbMs,
    string Error);

public sealed record SpeedProbeResult(bool Success, double Mbps, long Bytes, string Error);

public sealed record UploadProbeResult(bool Success, double Mbps, long Bytes, string Error);

public sealed record GeoLookupResult(bool Success, string Country, string CountryCode, string City, string Error, string ExitIp = "");

public sealed record BatchRoute(ScanResult Result, int LocalPort, string InboundTag, string OutboundTag);
