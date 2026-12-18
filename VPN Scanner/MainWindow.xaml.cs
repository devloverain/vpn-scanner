using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Forms = System.Windows.Forms;
using VpnScanner.Controls;
using VpnScanner.Core;

namespace VpnScanner;

public sealed class GitHubSourceItem : INotifyPropertyChanged
{
    public string Name { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string PrimaryUrl { get; init; } = string.Empty;
    public string? FallbackUrl { get; init; }

    private bool _isEnabled = true;
    public bool IsEnabled
    {
        get => _isEnabled;
        set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(ToggleLabel)); } }
    }

    private string _status = "Ready";
    public string Status
    {
        get => _status;
        set { if (_status != value) { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); } }
    }

    public string ProtocolChip
    {
        get
        {
            var text = Category ?? string.Empty;
            if (text.Contains("Hysteria", StringComparison.OrdinalIgnoreCase)) return "Hysteria2 / HY2";
            if (text.Contains("VLESS", StringComparison.OrdinalIgnoreCase)) return "VLESS";
            if (text.Contains("Trojan", StringComparison.OrdinalIgnoreCase)) return "Trojan";
            if (text.Contains("Shadowsocks", StringComparison.OrdinalIgnoreCase)) return "Shadowsocks";
            return "Text Config";
        }
    }

    public string UrlHost
    {
        get
        {
            if (Uri.TryCreate(PrimaryUrl, UriKind.Absolute, out var uri)) return uri.Host;
            return string.IsNullOrWhiteSpace(PrimaryUrl) ? "local source" : PrimaryUrl;
        }
    }

    public string ToggleLabel => IsEnabled ? "Included in scan" : "Skipped";
    public string StatusText => Status;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<GitHubSourceItem> _githubSources = [];
    private ICollectionView? _sourcesView;
    private string _sourceFilter = "All";
    private bool _changingSources = true;
    private string SourcesPath => Path.Combine(Path.GetDirectoryName(_settingsPath)!, "sources.json");
    private string SavedScanPath => Path.Combine(Path.GetDirectoryName(_settingsPath)!, "last-scan.json");
    private sealed record SourcePreferences(bool IncludeBuiltIn, List<SubscriptionSource> Sources);
    private sealed record SavedScanSnapshot(DateTimeOffset SavedAtUtc, List<SavedScanRoute> Routes);
    private sealed record SavedScanRoute(
        string RawUri, int? TcpMs, int? LatencyMs, int SuccessfulRequests, int AttemptedRequests,
        string Status, string FailureReason, string ExitIp, string Country, string CountryCode,
        string City, DateTimeOffset? GeoCheckedAtUtc, string CountryHistory, double? SpeedMbps,
        bool? YouTubeReady, double? YouTubeStreamMbps, int? YouTubeTtfbMs,
        bool? TelegramReady, double? TelegramSpeedMbps, bool? InstagramReady,
        string ConnectionStability, int LatencyJitterMs, double PacketLossPercent, int RecommendationRank);
    private ObservableCollection<ScanResult> _results = [];
    private ICollectionView? _resultsView;
    private string? _lastConnectionError;
    private CancellationTokenSource? _scanCts;
    private ScannerEngine? _scanEngine;
    private sealed record ConnectionCountry(string Code, string Name, ImageSource? Flag, int Count);
    private sealed record ConnectionRoute(ScanResult Result, string Label);
    private readonly Dictionary<string, List<ScanResult>> _routesByCountry = new(StringComparer.OrdinalIgnoreCase);
    private bool _syncingCountry;
    private bool _connecting;
    private bool _allowClose;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayConnectItem;
    private Forms.ToolStripMenuItem? _trayDisconnectItem;
    private string? _selectedCountryCode;
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VpnScanner",
        "config.json");
    private string _activePillFilter = "Working";

    private sealed class DarkTrayColorTable : Forms.ProfessionalColorTable
    {
        public override System.Drawing.Color ToolStripDropDownBackground => System.Drawing.Color.FromArgb(20, 25, 27);
        public override System.Drawing.Color MenuItemSelected => System.Drawing.Color.FromArgb(42, 54, 45);
        public override System.Drawing.Color MenuItemBorder => System.Drawing.Color.FromArgb(83, 112, 71);
        public override System.Drawing.Color MenuItemSelectedGradientBegin => System.Drawing.Color.FromArgb(42, 54, 45);
        public override System.Drawing.Color MenuItemSelectedGradientEnd => System.Drawing.Color.FromArgb(42, 54, 45);
        public override System.Drawing.Color MenuItemPressedGradientBegin => System.Drawing.Color.FromArgb(34, 44, 37);
        public override System.Drawing.Color MenuItemPressedGradientMiddle => System.Drawing.Color.FromArgb(34, 44, 37);
        public override System.Drawing.Color MenuItemPressedGradientEnd => System.Drawing.Color.FromArgb(34, 44, 37);
        public override System.Drawing.Color ImageMarginGradientBegin => System.Drawing.Color.FromArgb(20, 25, 27);
        public override System.Drawing.Color ImageMarginGradientMiddle => System.Drawing.Color.FromArgb(20, 25, 27);
        public override System.Drawing.Color ImageMarginGradientEnd => System.Drawing.Color.FromArgb(20, 25, 27);
        public override System.Drawing.Color SeparatorDark => System.Drawing.Color.FromArgb(54, 63, 59);
        public override System.Drawing.Color SeparatorLight => System.Drawing.Color.FromArgb(54, 63, 59);
        public override System.Drawing.Color MenuBorder => System.Drawing.Color.FromArgb(54, 63, 59);
        public override System.Drawing.Color ToolStripBorder => System.Drawing.Color.FromArgb(54, 63, 59);
    }

    private sealed class DarkTrayRenderer : Forms.ToolStripProfessionalRenderer
    {
        private static readonly System.Drawing.Color Background = System.Drawing.Color.FromArgb(20, 25, 27);
        private static readonly System.Drawing.Color Foreground = System.Drawing.Color.FromArgb(237, 242, 238);
        private static readonly System.Drawing.Color DisabledForeground = System.Drawing.Color.FromArgb(122, 132, 127);
        private static readonly System.Drawing.Color Hover = System.Drawing.Color.FromArgb(42, 54, 45);

        public DarkTrayRenderer() : base(new DarkTrayColorTable()) { }

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            using var brush = new System.Drawing.SolidBrush(Background);
            e.Graphics.FillRectangle(brush, e.ToolStrip.ClientRectangle);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            var color = e.Item.Selected && e.Item.Enabled ? Hover : Background;
            using var brush = new System.Drawing.SolidBrush(color);
            e.Graphics.FillRectangle(brush, new System.Drawing.Rectangle(System.Drawing.Point.Empty, e.Item.Size));
            if (e.Item.Selected && e.Item.Enabled)
            {
                using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(83, 112, 71));
                e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, e.Item.Width - 1), Math.Max(0, e.Item.Height - 1));
            }
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Foreground : DisabledForeground;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            var y = e.Item.Height / 2;
            using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(54, 63, 59));
            e.Graphics.DrawLine(pen, 8, y, Math.Max(8, e.Item.Width - 8), y);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(54, 63, 59));
            e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, e.ToolStrip.Width - 1), Math.Max(0, e.ToolStrip.Height - 1));
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        InitializeTrayIcon();
        CoreBridge.Instance.SessionLost += (failedSession, message) => Dispatcher.BeginInvoke(() => _ = HandleSessionLostAsync(failedSession, message));
        CoreBridge.Instance.RoutingFaulted += message => Dispatcher.BeginInvoke(() =>
        {
            ExitCountryGlobe.SetConnectedCountry(null);
            var session = CoreBridge.Instance.CurrentSession;
            var mode = session.TunEnabled ? "TUN" : "Windows proxy";
            var node = session.Node != null ? new ScanResult(session.Node) : null;
            ReportConnectionError(mode, node, message, showDialog: false);
            UpdateConnectionButton();
            UpdateTrayMenu();
        });
        ExitCountryGlobe.CountryPicked += code => SelectConnectionCountry(code, center: false);
        Loaded += MainWindow_Loaded;

        XrayPathBox.Text = ScannerSettings.BundledXrayPath;
        OutputPathBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "VpnScanner",
            "worked.txt");

        LoadGitHubDefaults();
        _sourcesView = CollectionViewSource.GetDefaultView(_githubSources);
        _sourcesView.Filter = SourceFilterPredicate;
        GitHubSourcesList.ItemsSource = _sourcesView;
        UpdateSourceSummary();
        SetResults([]);
        LoadSettings();
        LoadSourcePreferences();
        _changingSources = false;
        UpdateGitHubBadge();
    }

    private void LoadGitHubDefaults()
    {
        var defaults = SubscriptionService.GetBarryFarDefaultSources()
            .Select(source => new SubscriptionSource(source.Name, source.PrimaryUrl,
                source.FallbackUrl, true, source.CustomCacheFileName, source.Category));
        SetSourceItems(defaults);
    }

    private void SetSourceItems(IEnumerable<SubscriptionSource> sources)
    {
        foreach (var item in _githubSources) item.PropertyChanged -= SourceItemChanged;
        _githubSources.Clear();
        foreach (var source in sources)
        {
            AddSourceItem(source);
        }
        UpdateGitHubBadge();
    }

    private void AddSourceItem(SubscriptionSource source)
    {
        var item = new GitHubSourceItem
        {
            Name = source.Name,
            Category = string.IsNullOrWhiteSpace(source.Category) ? "GitHub Text" : source.Category,
            PrimaryUrl = source.PrimaryUrl,
            FallbackUrl = source.FallbackUrl,
            IsEnabled = source.Enabled
        };
        item.PropertyChanged += SourceItemChanged;
        _githubSources.Add(item);
    }

    private void SourceItemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_changingSources || args.PropertyName != nameof(GitHubSourceItem.IsEnabled)) return;
        SaveSourcePreferences();
        Dispatcher.BeginInvoke(UpdateGitHubBadge);
    }

    private List<SubscriptionSource> SelectedSourcePreferences() => _githubSources
        .Select(item => new SubscriptionSource(item.Name, item.PrimaryUrl, item.FallbackUrl, item.IsEnabled, null, item.Category))
        .ToList();

    private void LoadSourcePreferences()
    {
        try
        {
            if (!File.Exists(SourcesPath)) return;
            var saved = JsonSerializer.Deserialize<SourcePreferences>(File.ReadAllText(SourcesPath));
            if (saved?.Sources is not { Count: > 0 }) return;
            UseGitHubDefaultsCheck.IsChecked = saved.IncludeBuiltIn;

            // Upgrade the previous untouched built-in selection (Sub5–Sub10) to all feeds.
            // Keep any source selection that differs from that exact legacy default.
            var defaults = SubscriptionService.GetBarryFarDefaultSources();
            var oldDefaultEnabled = new HashSet<string>(
                defaults.Where((_, index) => index is >= 4 and <= 9).Select(source => source.PrimaryUrl),
                StringComparer.OrdinalIgnoreCase);
            var savedByUrl = saved.Sources
                .GroupBy(source => source.PrimaryUrl, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
            var isOldDefault = saved.IncludeBuiltIn && savedByUrl.Count == defaults.Count &&
                defaults.All(source => savedByUrl.TryGetValue(source.PrimaryUrl, out var preference) &&
                    preference.Enabled == oldDefaultEnabled.Contains(source.PrimaryUrl));
            if (isOldDefault)
            {
                SetSourceItems(defaults.Select(source => new SubscriptionSource(source.Name, source.PrimaryUrl,
                    source.FallbackUrl, true, source.CustomCacheFileName, source.Category)));
                return;
            }

            SetSourceItems(saved.Sources);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DebugLog.Write($"Could not load source preferences: {ex.GetType().Name}");
        }
    }

    private void SaveSourcePreferences()
    {
        if (_changingSources) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SourcesPath)!);
            var temporary = SourcesPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new SourcePreferences(UseGitHubDefaultsCheck.IsChecked == true, SelectedSourcePreferences())));
            File.Move(temporary, SourcesPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write($"Could not save source preferences: {ex.GetType().Name}");
        }
    }

    private void SourceGateChanged(object sender, RoutedEventArgs e) => SaveSourcePreferences();

    private void UpdateGitHubBadge()
    {
        int active = _githubSources.Count(s => s.IsEnabled);
        GitHubCountBadge.Text = $"GitHub ({active})";
        UpdateSourceSummary();
    }

    private void UpdateSourceSummary()
    {
        int active = _githubSources.Count(s => s.IsEnabled);
        SourceSelectedCountText.Text = $"{active} source{(active == 1 ? "" : "s")} selected";
        SourcesSubtitleText.Text = $"{active} of {_githubSources.Count} feeds active • Raw + CDN fallback";
        _sourcesView?.Refresh();
    }

    private bool SourceFilterPredicate(object obj)
    {
        if (obj is not GitHubSourceItem item) return false;

        if (_sourceFilter == "Enabled" && !item.IsEnabled) return false;
        if (_sourceFilter == "VLESS" && !item.Category.Contains("VLESS", StringComparison.OrdinalIgnoreCase)) return false;
        if (_sourceFilter == "Trojan" && !item.Category.Contains("Trojan", StringComparison.OrdinalIgnoreCase)) return false;
        if (_sourceFilter == "Hysteria2" &&
            !item.Category.Contains("Hysteria", StringComparison.OrdinalIgnoreCase) &&
            !item.Category.Contains("HY2", StringComparison.OrdinalIgnoreCase) &&
            !item.Category.Contains("Quic", StringComparison.OrdinalIgnoreCase)) return false;

        var query = SourceSearchBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(query))
        {
            return item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Status.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.PrimaryUrl.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ProtocolChip.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private void SourceSearchBox_TextChanged(object sender, TextChangedEventArgs e) => _sourcesView?.Refresh();

    private void SourceFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        _sourceFilter = button.Name switch
        {
            nameof(SourceFilterEnabled) => "Enabled",
            nameof(SourceFilterVless) => "VLESS",
            nameof(SourceFilterTrojan) => "Trojan",
            nameof(SourceFilterHy2) => "Hysteria2",
            _ => "All"
        };

        foreach (var pill in new[] { SourceFilterAll, SourceFilterEnabled, SourceFilterVless, SourceFilterTrojan, SourceFilterHy2 })
            pill.Tag = pill == button ? "Active" : null;

        _sourcesView?.Refresh();
    }

    private static void AnimateIn(UIElement element, double fromY = 8, int durationMs = 190)
    {
        element.Opacity = 0;
        if (element.RenderTransform is not TranslateTransform)
            element.RenderTransform = new TranslateTransform(0, fromY);
        else
            ((TranslateTransform)element.RenderTransform).Y = fromY;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(OpacityProperty, fade);
        element.RenderTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadSavedScanSnapshot();
        AnimateIn(TotalConfigsCard, 7, 230);
        AnimateIn(WorkingConfigsCard, 7, 260);
        AnimateIn(CountriesCard, 7, 290);
        AnimateIn(AveragePingCard, 7, 320);
        AnimateIn(ResultsCard, 5, 260);
    }

    private void ResultsRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is DataGridRow row && !row.Tag?.Equals("Animated") == true)
        {
            row.Tag = "Animated";
            AnimateIn(row, 4, 150);
        }
    }

    private void ToggleConfigsButton_MouseEnter(object sender, MouseEventArgs e)
    {
        ToggleConfigsButton.Opacity = 0.86;
    }

    private void ToggleConfigsButton_MouseLeave(object sender, MouseEventArgs e)
    {
        ToggleConfigsButton.Opacity = 1;
    }

    private void ToggleConfigComposer_Click(object sender, RoutedEventArgs e)
    {
        bool shouldOpen = ConfigComposer.Visibility != Visibility.Visible;
        if (shouldOpen)
        {
            ConfigComposer.Visibility = Visibility.Visible;
            AnimateIn(ConfigComposer, 10, 210);
            ToggleConfigsButtonText.Text = "Close";
            CustomConfigsBox.Focus();
        }
        else
        {
            ConfigComposer.Visibility = Visibility.Collapsed;
            ToggleConfigsButtonText.Text = "Add configs";
        }
    }

    private void ShowSources_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarVisible(true);
        MainView.Visibility = Visibility.Collapsed;
        ConnectionsView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        LogsView.Visibility = Visibility.Collapsed;
        SourcesView.Visibility = Visibility.Visible;
        ConfigComposer.Visibility = Visibility.Collapsed;
        ToggleConfigsButtonText.Text = "Add configs";
        TopSourcesBtn.Tag = "Active";
        DashboardNavBtn.Tag = SettingsNavBtn.Tag = ConnectionsNavBtn.Tag = LogsNavBtn.Tag = null;
        AnimateIn(SourcesView);
    }

    private void ShowSettings_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarVisible(true);
        MainView.Visibility = Visibility.Collapsed;
        ConnectionsView.Visibility = Visibility.Collapsed;
        SourcesView.Visibility = Visibility.Collapsed;
        LogsView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        ConfigComposer.Visibility = Visibility.Collapsed;
        ToggleConfigsButtonText.Text = "Add configs";
        TopSourcesBtn.Tag = null;
        DashboardNavBtn.Tag = null;
        SettingsNavBtn.Tag = "Active";
        ConnectionsNavBtn.Tag = null;
        LogsNavBtn.Tag = null;
        AnimateIn(SettingsView);
    }

    private void BackToMain_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarVisible(true);
        SourcesView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        ConnectionsView.Visibility = Visibility.Collapsed;
        LogsView.Visibility = Visibility.Collapsed;
        MainView.Visibility = Visibility.Visible;
        TopSourcesBtn.Tag = null;
        SettingsNavBtn.Tag = null;
        ConnectionsNavBtn.Tag = null;
        LogsNavBtn.Tag = null;
        DashboardNavBtn.Tag = "Active";
        AnimateIn(MainView);
    }

    private void AddGitHubUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = NewGitHubUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            DarkDialog.Show(this, "Invalid URL", "Please enter a valid raw .txt subscription URL.", DarkDialogKind.Warning);
            return;
        }

        var name = Path.GetFileName(new Uri(url).LocalPath);
        if (string.IsNullOrWhiteSpace(name)) name = $"GitHub-{_githubSources.Count + 1}";

        AddSourceItem(new SubscriptionSource(name, url, category: "Custom GitHub"));
        NewGitHubUrlBox.Clear();
        UpdateGitHubBadge();
        SaveSourcePreferences();
    }

    private void SelectAllSources_Click(object sender, RoutedEventArgs e)
    {
        ChangeSourceSelection(_ => true);
    }

    private void SelectNoneSources_Click(object sender, RoutedEventArgs e)
    {
        ChangeSourceSelection(_ => false);
    }

    private void ResetSources_Click(object sender, RoutedEventArgs e)
    {
        LoadGitHubDefaults();
        UseGitHubDefaultsCheck.IsChecked = true;
        SaveSourcePreferences();
        UpdateGitHubBadge();
    }

    private void OnlySource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GitHubSourceItem current })
            ChangeSourceSelection(item => ReferenceEquals(item, current), enableBuiltIn: true);
    }

    private void ChangeSourceSelection(Func<GitHubSourceItem, bool> predicate, bool enableBuiltIn = false)
    {
        _changingSources = true;
        try
        {
            foreach (var source in _githubSources) source.IsEnabled = predicate(source);
            if (enableBuiltIn) UseGitHubDefaultsCheck.IsChecked = true;
        }
        finally { _changingSources = false; }
        SaveSourcePreferences();
        UpdateGitHubBadge();
    }

    private void ImportCustomFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Text & Config Files (*.txt;*.conf)|*.txt;*.conf|All Files (*.*)|*.*",
            Title = "Import Custom Text Configs"
        };
        if (dlg.ShowDialog() == true)
        {
            var content = File.ReadAllText(dlg.FileName);
            if (!string.IsNullOrWhiteSpace(CustomConfigsBox.Text))
            {
                CustomConfigsBox.AppendText(Environment.NewLine);
            }
            CustomConfigsBox.AppendText(content.Trim());
            CustomFileLabel.Text = Path.GetFileName(dlg.FileName);
        }
    }

    private ScannerSettings BuildSettings(string? inlineCustomTempFile)
    {
        bool speed = EnableSpeedCheck.IsChecked == true;
        bool geo = EnableGeoCheck.IsChecked == true;
        bool social = EnableSocialCheck.IsChecked == true;

        var settings = new ScannerSettings
        {
            XrayPath = ScannerSettings.ResolveXrayPath(XrayPathBox.Text),
            OutputFile = OutputPathBox.Text.Trim(),
            Filters = BuildConfiguredFilterRules(),
            UseBarryFarDefaults = UseGitHubDefaultsCheck.IsChecked == true,
            TcpConcurrency = int.TryParse(TcpConcBox.Text, out var tc) ? Math.Clamp(tc, 16, 1024) : 256,
            EnableSpeedTest = speed,
            EnableGeoLookup = geo,
            TestTelegram = social,
            FocusedScan = true,
            TestYouTubeStream = EnableYouTubeCheck.IsChecked == true,
            TestInstagram = social,
            EnableStabilityCheck = social,
            FilterBadScores = false,
            MinimumQualityScore = 0,
            CustomSubscriptionSources = SelectedSourcePreferences()
        };

        var customUrls = new List<string>();
        foreach (var line in CustomConfigsBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                customUrls.Add(line);
            }
        }
        if (!string.IsNullOrWhiteSpace(inlineCustomTempFile))
        {
            customUrls.Add(inlineCustomTempFile);
        }
        settings.SubscriptionUrls = customUrls;
        return settings;
    }

    private string BuildConfiguredFilterRules()
    {
        var protocols = new List<string>();
        if (ProtocolVlessCheck.IsChecked == true) protocols.Add("vless");
        if (ProtocolVmessCheck.IsChecked == true) protocols.Add("vmess");
        if (ProtocolTrojanCheck.IsChecked == true) protocols.Add("trojan");
        if (ProtocolShadowsocksCheck.IsChecked == true) protocols.Add("shadowsocks");
        if (ProtocolHysteriaCheck.IsChecked == true) protocols.Add("hysteria2");

        var rules = new List<string> { $"protocol={(protocols.Count == 0 ? "__none__" : string.Join(',', protocols))}" };
        var additional = RemoveProtocolFilterRules(FiltersBox.Text).Trim();
        if (additional.Length > 0) rules.Add(additional);
        return string.Join(Environment.NewLine, rules);
    }

    private static HashSet<string>? ReadProtocolFilter(string? filterText)
    {
        foreach (var line in (filterText ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOf('=');
            if (separator < 0) separator = line.IndexOf(':');
            if (separator <= 0) continue;
            var key = line[..separator].Trim();
            if (!key.Equals("protocol", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("scheme", StringComparison.OrdinalIgnoreCase)) continue;
            return line[(separator + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        return null;
    }

    private static string RemoveProtocolFilterRules(string? filterText)
    {
        var retained = new List<string>();
        foreach (var line in (filterText ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOf('=');
            if (separator < 0) separator = line.IndexOf(':');
            if (separator > 0)
            {
                var key = line[..separator].Trim();
                if (key.Equals("protocol", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("scheme", StringComparison.OrdinalIgnoreCase)) continue;
            }
            retained.Add(line);
        }
        return string.Join(Environment.NewLine, retained);
    }

    private async void StartScan_Click(object sender, RoutedEventArgs e)
    {
        if (_scanCts != null) return;

        string? tempCustomFile = null;
        var rawLines = CustomConfigsBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        !l.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (rawLines.Count > 0)
        {
            tempCustomFile = Path.Combine(Path.GetTempPath(), $"vpnscanner_custom_{Guid.NewGuid():N}.txt");
            await File.WriteAllLinesAsync(tempCustomFile, rawLines);
        }

        var settings = BuildSettings(tempCustomFile);
        SaveSettings(settings);

        ConfigComposer.Visibility = Visibility.Collapsed;
        ToggleConfigsButtonText.Text = "Add configs";
        BackToMain_Click(sender, e);
        ScanAllButton.Visibility = Visibility.Collapsed;
        CancelScanButton.Visibility = Visibility.Visible;
        ScanProgressBar.Value = 5;
        PipelinePctText.Text = "5%";
        PipelinePhaseText.Text = "Fetching configs...";

        _scanEngine?.Dispose();
        var engine = _scanEngine = new ScannerEngine();

        engine.ResultsCreated += list => Dispatcher.Invoke(() => SetResults(list));

        engine.ProgressChanged += prog => Dispatcher.Invoke(() =>
        {
            PipelinePhaseText.Text = prog.Message;
            if (prog.Total > 0)
            {
                double pct = Math.Clamp((double)prog.Completed / prog.Total * 100.0, 0, 100);
                ScanProgressBar.Value = pct;
                PipelinePctText.Text = $"{pct:F0}%";
            }
            _resultsView?.Refresh();
            UpdateDashboardMetrics();
        });

        await RunScanAsync(engine, settings, tempCustomFile);
    }

    private async void ScanMore_Click(object sender, RoutedEventArgs e)
    {
        if (_scanCts == null && _scanEngine is { CanScanMore: true } engine)
            await RunScanAsync(engine, settings: null, tempCustomFile: null);
    }

    private async Task RunScanAsync(ScannerEngine engine, ScannerSettings? settings, string? tempCustomFile)
    {
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        ScanAllButton.Visibility = ScanMoreButton.Visibility = RetestSavedButton.Visibility = Visibility.Collapsed;
        CancelScanButton.Visibility = Visibility.Visible;
        RefreshLocationsButton.IsEnabled = false;
        try
        {
            var worked = await Task.Run(() => settings == null ? engine.ScanMoreAsync(token) : engine.ScanAsync(settings, token));
            ScanProgressBar.Value = 100;
            PipelinePctText.Text = "100%";
            PipelinePhaseText.Text = engine.CanScanMore
                ? $"Paused — {worked.Count:N0} recommended. Choose Scan more to continue."
                : $"Done — {worked.Count:N0} recommended.";
            UpdateServerDisplayNames();
            PillAllWorking.Content = $"Working ({_results.Count(result => result.FunctionalPassed)})";
            _resultsView?.Refresh();
            UpdateDashboardMetrics();
            RefreshConnectionCountries();
            await SaveScanSnapshotAsync();
            if (MainView.IsVisible) ShowConnections();
        }
        catch (OperationCanceledException)
        {
            var working = _results.Where(result => result.FunctionalPassed).ToList();
            PipelinePhaseText.Text = $"Scan stopped — kept {working.Count:N0} working configs.";
            _resultsView?.Refresh();
            UpdateDashboardMetrics();
            RefreshConnectionCountries();
            try
            {
                var outputPath = settings?.OutputFile ?? OutputPathBox.Text.Trim();
                if (!string.IsNullOrWhiteSpace(outputPath))
                    await ScannerEngine.SavePartialResultsAsync(outputPath, _results.ToList());
            }
            catch (Exception ex) { Debug.WriteLine($"Unable to export partial scan: {ex.Message}"); }
            await SaveScanSnapshotAsync();
            if (working.Count > 0 && MainView.IsVisible) ShowConnections();
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Scan failed", ex);
            PipelinePhaseText.Text = $"Error: {ex.Message}";
            DarkDialog.Show(this, "Scan Failed", ex.Message, DarkDialogKind.Error);
        }
        finally
        {
            if (tempCustomFile != null && File.Exists(tempCustomFile))
            {
                try { File.Delete(tempCustomFile); } catch { }
            }
            _scanCts.Dispose();
            _scanCts = null;
            CancelScanButton.Visibility = Visibility.Collapsed;
            ScanAllButton.Visibility = Visibility.Visible;
            ScanMoreButton.Visibility = engine.CanScanMore ? Visibility.Visible : Visibility.Collapsed;
            RetestSavedButton.Visibility = _results.Any(result => result.IsXraySupported) ? Visibility.Visible : Visibility.Collapsed;
            RefreshLocationsButton.IsEnabled = _results.Any(result => result.FunctionalPassed && result.IsXraySupported);
        }
    }

    private async void RetestSaved_Click(object sender, RoutedEventArgs e)
    {
        if (_scanCts != null) return;
        var candidates = _results.Where(result => result.IsXraySupported).ToList();
        if (candidates.Count == 0)
        {
            BottomStatusText.Text = "No saved or scanned configs are available to re-test.";
            return;
        }

        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        ScanAllButton.Visibility = Visibility.Collapsed;
        ScanMoreButton.Visibility = Visibility.Collapsed;
        RetestSavedButton.Visibility = Visibility.Collapsed;
        CancelScanButton.Visibility = Visibility.Visible;
        RefreshLocationsButton.IsEnabled = false;
        PipelinePhaseText.Text = $"Quick re-testing {candidates.Count:N0} configs...";
        var engine = _scanEngine ??= new ScannerEngine();
        engine.ProgressChanged += OnLocationRefreshProgress;
        try
        {
            var settings = BuildSettings(null);
            var working = await Task.Run(() => engine.RetestExistingAsync(candidates, settings, token));
            UpdateServerDisplayNames();
            _resultsView?.Refresh();
            UpdateDashboardMetrics();
            RefreshConnectionCountries();
            await SaveScanSnapshotAsync();
            PipelinePhaseText.Text = $"Quick re-test complete: {working.Count:N0} of {candidates.Count:N0} configs still working.";
        }
        catch (OperationCanceledException)
        {
            _resultsView?.Refresh();
            UpdateDashboardMetrics();
            RefreshConnectionCountries();
            await SaveScanSnapshotAsync();
            PipelinePhaseText.Text = "Quick re-test stopped; completed results were kept.";
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Quick re-test failed", ex);
            PipelinePhaseText.Text = $"Quick re-test failed: {ex.Message}";
        }
        finally
        {
            engine.ProgressChanged -= OnLocationRefreshProgress;
            _scanCts.Dispose();
            _scanCts = null;
            CancelScanButton.Visibility = Visibility.Collapsed;
            ScanAllButton.Visibility = Visibility.Visible;
            ScanMoreButton.Visibility = engine.CanScanMore ? Visibility.Visible : Visibility.Collapsed;
            RetestSavedButton.Visibility = _results.Any(result => result.IsXraySupported) ? Visibility.Visible : Visibility.Collapsed;
            RefreshLocationsButton.IsEnabled = _results.Any(result => result.FunctionalPassed && result.IsXraySupported);
        }
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        PipelinePhaseText.Text = "Stopping...";
    }

    private async void RefreshLocations_Click(object sender, RoutedEventArgs e)
    {
        if (_scanCts != null) return;
        var working = _results.Where(result => result.FunctionalPassed && result.IsXraySupported).ToList();
        if (working.Count == 0)
        {
            BottomStatusText.Text = "No working routes are available to refresh.";
            return;
        }

        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        RefreshLocationsButton.IsEnabled = false;
        CancelScanButton.Visibility = Visibility.Visible;
        PipelinePhaseText.Text = $"Refreshing locations for {working.Count:N0} working configs...";
        var engine = _scanEngine ??= new ScannerEngine();
        engine.ProgressChanged += OnLocationRefreshProgress;
        try
        {
            var settings = BuildSettings(null);
            settings.EnableGeoLookup = true;
            settings.SpeedConcurrency = Math.Clamp(settings.SpeedConcurrency, 1, 12);
            await Task.Run(() => engine.RefreshLocationsAsync(working, settings, token));
            RefreshConnectionCountries();
            UpdateDashboardMetrics();
            await SaveScanSnapshotAsync();
            PipelinePhaseText.Text = $"Locations refreshed for {working.Count:N0} working configs.";
        }
        catch (OperationCanceledException)
        {
            RefreshConnectionCountries();
            await SaveScanSnapshotAsync();
            PipelinePhaseText.Text = "Location refresh stopped; completed results were kept.";
        }
        catch (Exception ex)
        {
            PipelinePhaseText.Text = $"Location refresh failed: {ex.Message}";
        }
        finally
        {
            engine.ProgressChanged -= OnLocationRefreshProgress;
            _scanCts.Dispose();
            _scanCts = null;
            CancelScanButton.Visibility = Visibility.Collapsed;
            RefreshLocationsButton.IsEnabled = _results.Any(result => result.FunctionalPassed && result.IsXraySupported);
        }
    }

    private void OnLocationRefreshProgress(ScanProgress progress) => Dispatcher.Invoke(() =>
    {
        PipelinePhaseText.Text = progress.Message;
        if (progress.Total > 0)
        {
            ScanProgressBar.Value = Math.Clamp((double)progress.Completed / progress.Total * 100, 0, 100);
            PipelinePctText.Text = $"{ScanProgressBar.Value:F0}%";
        }
    });

    private void SetResults(IEnumerable<ScanResult> items)
    {
        TotalConfigsTrace.Reset();
        WorkingConfigsTrace.Reset();
        CountryCountTrace.Reset();
        AverageLatencyTrace.Reset();
        _results = new ObservableCollection<ScanResult>(items);
        UpdateServerDisplayNames();
        _resultsView = CollectionViewSource.GetDefaultView(_results);
        _resultsView.Filter = FilterPredicate;
        _resultsView.SortDescriptions.Add(new SortDescription(nameof(ScanResult.RecommendationRank), ListSortDirection.Ascending));
        _resultsView.SortDescriptions.Add(new SortDescription(nameof(ScanResult.LatencySortValue), ListSortDirection.Ascending));
        ResultsGrid.ItemsSource = _resultsView;
        UpdateDashboardMetrics();
        UpdateTrayMenu();
        _selectedCountryCode = null;
        RefreshConnectionCountries();
        RefreshLocationsButton.IsEnabled = _results.Any(result => result.FunctionalPassed && result.IsXraySupported);
        RetestSavedButton.Visibility = _scanCts == null && _results.Any(result => result.IsXraySupported)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void LoadSavedScanSnapshot()
    {
        try
        {
            if (!File.Exists(SavedScanPath)) return;
            var snapshot = JsonSerializer.Deserialize<SavedScanSnapshot>(File.ReadAllText(SavedScanPath));
            if (snapshot == null || DateTimeOffset.UtcNow - snapshot.SavedAtUtc > TimeSpan.FromDays(7))
            {
                File.Delete(SavedScanPath);
                return;
            }

            var restored = new List<ScanResult>();
            foreach (var route in snapshot.Routes)
            {
                if (!LinkParser.TryParse(route.RawUri, out var node, out _) || node == null) continue;
                var result = new ScanResult(node)
                {
                    TcpMs = route.TcpMs,
                    LatencyMs = route.LatencyMs,
                    SuccessfulRequests = route.SuccessfulRequests,
                    AttemptedRequests = route.AttemptedRequests,
                    Status = "Saved • previously verified",
                    FailureReason = route.FailureReason,
                    ExitIp = route.ExitIp,
                    Country = route.Country,
                    CountryCode = route.CountryCode,
                    City = route.City,
                    GeoCheckedAtUtc = route.GeoCheckedAtUtc,
                    CountryHistory = route.CountryHistory,
                    SpeedMbps = route.SpeedMbps,
                    YouTubeReady = route.YouTubeReady,
                    YouTubeStreamMbps = route.YouTubeStreamMbps,
                    YouTubeTtfbMs = route.YouTubeTtfbMs,
                    TelegramReady = route.TelegramReady,
                    TelegramSpeedMbps = route.TelegramSpeedMbps,
                    InstagramReady = route.InstagramReady,
                    ConnectionStability = route.ConnectionStability,
                    LatencyJitterMs = route.LatencyJitterMs,
                    PacketLossPercent = route.PacketLossPercent,
                    RecommendationRank = route.RecommendationRank
                };
                restored.Add(result);
            }
            if (restored.Count > 0)
            {
                SetResults(restored);
                BottomStatusText.Text = $"Loaded {restored.Count:N0} saved working configs; saved scans expire after one week.";
            }
        }
        catch (Exception ex) { Debug.WriteLine($"Unable to load saved scan: {ex.Message}"); }
    }

    private async Task SaveScanSnapshotAsync()
    {
        var routes = _results.Where(result => result.FunctionalPassed && result.IsXraySupported)
            .Select(result => new SavedScanRoute(
                result.Node.RawUri, result.TcpMs, result.LatencyMs, result.SuccessfulRequests,
                result.AttemptedRequests, result.Status, result.FailureReason, result.ExitIp,
                result.Country, result.CountryCode, result.City, result.GeoCheckedAtUtc,
                result.CountryHistory, result.SpeedMbps, result.YouTubeReady,
                result.YouTubeStreamMbps, result.YouTubeTtfbMs, result.TelegramReady,
                result.TelegramSpeedMbps, result.InstagramReady, result.ConnectionStability,
                result.LatencyJitterMs, result.PacketLossPercent, result.RecommendationRank))
            .ToList();
        if (routes.Count == 0) return;

        var directory = Path.GetDirectoryName(SavedScanPath)!;
        Directory.CreateDirectory(directory);
        var temporary = SavedScanPath + ".tmp";
        var json = JsonSerializer.Serialize(new SavedScanSnapshot(DateTimeOffset.UtcNow, routes), new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(temporary, json);
        File.Move(temporary, SavedScanPath, overwrite: true);
    }

    private void UpdateServerDisplayNames()
    {
        var ordered = _results
            .OrderBy(result => result.RecommendationRank)
            .ThenBy(result => result.LatencySortValue)
            .ThenBy(result => result.Node.Address, StringComparer.OrdinalIgnoreCase)
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
            ordered[index].SetServerDisplayOrder(index + 1);
    }

    private void UpdateDashboardMetrics()
    {
        TotalConfigsText.Text = _results.Count.ToString("N0");
        var working = 0;
        var recommended = 0;
        var youtubeChecked = 0;
        var youtubeReady = 0;
        double totalLatency = 0;
        var countries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in _results)
        {
            if (!result.FunctionalPassed) continue;
            working++;
            totalLatency += result.LatencyMs.GetValueOrDefault();
            if (!string.IsNullOrWhiteSpace(result.CountryCode)) countries.Add(result.CountryCode);
            if (result.RecommendationRank != int.MaxValue) recommended++;
            if (result.YouTubeReady.HasValue) youtubeChecked++;
            if (result.YouTubeReady == true) youtubeReady++;
        }
        var averageLatency = working == 0 ? 0 : totalLatency / working;
        WorkingConfigsText.Text = working.ToString("N0");
        CountryCountText.Text = countries.Count.ToString("N0");
        AverageLatencyText.Text = working == 0 ? "—" : $"{averageLatency:F0} ms";
        PillAllWorking.Content = $"Working ({working:N0})";
        RecommendedValueText.Text = $"{recommended:N0} / 10";
        RecommendationGauge.Value = recommended * 10d;
        YouTubeValueText.Text = youtubeChecked == 0 ? "—" : $"{youtubeReady:N0} / {youtubeChecked:N0}";
        YouTubeDetailText.Text = youtubeChecked == 0 ? "Awaiting tests" : "Reachable / tested";
        YouTubeGauge.Value = youtubeChecked == 0 ? 0 : youtubeReady * 100d / youtubeChecked;
        if (_results.Count > 0)
        {
            TotalConfigsTrace.AddSample(_results.Count);
            WorkingConfigsTrace.AddSample(working);
            CountryCountTrace.AddSample(countries.Count);
        }
        if (working > 0) AverageLatencyTrace.AddSample(averageLatency);
    }

    private bool FilterPredicate(object obj)
    {
        if (obj is not ScanResult r) return false;

        if (_activePillFilter == "Working" && !r.FunctionalPassed) return false;
        if (_activePillFilter == "Vless" && (!r.FunctionalPassed || !r.Node.Protocol.Equals("vless", StringComparison.OrdinalIgnoreCase))) return false;
        if (_activePillFilter == "Trojan" && (!r.FunctionalPassed || !r.Node.Protocol.Equals("trojan", StringComparison.OrdinalIgnoreCase))) return false;
        if (_activePillFilter == "Hy2" && (!r.FunctionalPassed || (!r.Node.Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase) && !r.Node.Protocol.Equals("hy2", StringComparison.OrdinalIgnoreCase)))) return false;

        var query = SearchBox.Text.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            return r.Node.Remark.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   r.Node.Address.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   r.Node.Protocol.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   r.ExitIp.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   r.Country.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   r.CountryCode.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   r.City.Contains(query, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private void PillFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        foreach (var p in new[] { PillAllWorking, PillAllScanned, PillVless, PillTrojan, PillHy2 })
        {
            p.Tag = null;
        }
        btn.Tag = "Active";

        _activePillFilter = btn == PillAllScanned ? "All"
            : btn == PillVless ? "Vless"
            : btn == PillTrojan ? "Trojan"
            : btn == PillHy2 ? "Hy2"
            : "Working";

        _resultsView?.Refresh();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _resultsView?.Refresh();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Maximize_Click(sender, e);
        }
        else if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaxBtn.Content = WindowState == WindowState.Maximized ? "❐" : "□";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is ScanResult r && !CoreBridge.Instance.IsRoutingActive)
        {
            BottomStatusText.Text = $"Selected: {r.Node.Remark} ({r.Node.Protocol.ToUpperInvariant()} • {r.LatencyDisplay})";
        }
    }

    private void ShowConnections_Click(object sender, RoutedEventArgs e)
    {
        ExitCountryGlobe.ResetDefaultView();
        ShowConnections();
    }

    private void ShowConnections()
    {
        SetSidebarVisible(false);
        MainView.Visibility = SettingsView.Visibility = SourcesView.Visibility = LogsView.Visibility = Visibility.Collapsed;
        ConnectionsView.Visibility = Visibility.Visible;
        DashboardNavBtn.Tag = SettingsNavBtn.Tag = TopSourcesBtn.Tag = LogsNavBtn.Tag = null;
        ConnectionsNavBtn.Tag = "Active";
        AnimateIn(ConnectionsView);
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e) => SetSidebarVisible(Sidebar.Visibility != Visibility.Visible);

    private void SetSidebarVisible(bool visible)
    {
        Sidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = new GridLength(visible ? 184 : 0);
    }

    private void RefreshConnectionCountries()
    {
        _routesByCountry.Clear();
        foreach (var result in _results.Where(item => item.FunctionalPassed && item.IsXraySupported))
        {
            var code = WorldMap.Countries.ContainsKey(result.CountryCode) ? result.CountryCode.ToUpperInvariant() : "";
            if (!_routesByCountry.TryGetValue(code, out var routes)) _routesByCountry[code] = routes = [];
            routes.Add(result);
        }
        var available = _routesByCountry.Select(group =>
        {
            WorldMap.Countries.TryGetValue(group.Key, out var country);
            return new ConnectionCountry(group.Key, country?.Name ?? "Unknown exit country", country?.Flag, group.Value.Count);
        }).OrderBy(country => country.Code.Length == 0).ThenBy(country => country.Name).ToList();
        _syncingCountry = true;
        try { CountryRouteList.ItemsSource = available; }
        finally { _syncingCountry = false; }
        var mapped = available.Where(country => country.Code.Length > 0).ToDictionary(country => country.Code, country => country.Count);
        var current = _selectedCountryCode;
        var best = _routesByCountry.Values.SelectMany(routes => routes)
            .OrderBy(result => result.RecommendationRank)
            .ThenBy(result => result.LatencySortValue).FirstOrDefault();
        ExitCountryGlobe.SetRoutes(mapped);
        CountriesHint.Text = available.Count == 0
            ? "Run a scan to find verified routes."
            : $"Verified exits in {mapped.Count:N0} {(mapped.Count == 1 ? "country" : "countries")}.";
        if (current != null) SelectConnectionCountry(current, center: false);
        else if (best != null) SelectRoute(best, showView: false, center: false);
        else SelectConnectionCountry(null, center: false);
    }

    private void CountryRouteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCountry && CountryRouteList.SelectedItem is ConnectionCountry country)
            SelectConnectionCountry(country.Code, center: true);
    }

    private void SelectConnectionCountry(string? code, bool center, ScanResult? preferred = null)
    {
        _selectedCountryCode = code;
        WorldMap.Countries.TryGetValue(code ?? "", out var country);
        _syncingCountry = true;
        try
        {
            CountryRouteList.SelectedItem = CountryRouteList.Items.OfType<ConnectionCountry>().FirstOrDefault(item => item.Code == code);
        }
        finally { _syncingCountry = false; }
        ExitCountryGlobe.SelectCountry(country?.Code, center);
        SelectedCountryFlag.Source = country?.Flag;
        SelectedCountryFlag.Visibility = country == null ? Visibility.Collapsed : Visibility.Visible;
        SelectedCountryText.Text = country?.Name ?? (code == "" ? "Unknown exit country" : "Select a country");
        SelectedCountryDetail.Text = "No verified routes here.";
        var routes = new List<ConnectionRoute>();
        if (code != null && _routesByCountry.TryGetValue(code, out var verified))
        {
            SelectedCountryDetail.Text = $"{verified.Count:N0} verified {(verified.Count == 1 ? "route" : "routes")}";
            var routeNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            routes = verified.OrderBy(result => result.RecommendationRank)
                .ThenByDescending(result => result.SpeedMbps ?? 0)
                .ThenBy(result => result.LatencySortValue)
                .Select(result =>
                {
                    var place = string.IsNullOrWhiteSpace(result.City) ? country?.Name ?? "Unknown exit" : result.City;
                    var number = routeNames.GetValueOrDefault(place) + 1;
                    routeNames[place] = number;
                    return new ConnectionRoute(result, $"{place} {number} · {result.LatencyDisplay}");
                })
                .ToList();
        }
        else if (code == null) SelectedCountryDetail.Text = "Choose a marker or a country.";
        CountryRoutesBox.ItemsSource = routes;
        CountryRoutesBox.IsEnabled = routes.Count > 0;
        CountryRoutesBox.SelectedItem = routes.FirstOrDefault(route => ReferenceEquals(route.Result, preferred)) ?? routes.FirstOrDefault();
        UpdateConnectionButton();
    }

    private void CountryRoutesBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateConnectionButton();

    private void UpdateConnectionButton()
    {
        if (ConnectCountryButton == null) return;
        var connected = CoreBridge.Instance.IsRoutingActive;
        ConnectCountryButtonText.Text = connected ? "Disconnect" : "Connect";
        ConnectCountryButton.Style = (Style)FindResource(connected ? "DangerButtonStyle" : "PrimaryButtonStyle");
        ConnectCountryButton.IsEnabled = !_connecting && (connected || CountryRoutesBox.SelectedItem is ConnectionRoute);
        ConnectionModeSelector.IsEnabled = !connected && !_connecting;
    }

    private void SelectRoute(ScanResult result, bool showView = true, bool center = true)
    {
        if (showView)
        {
            RefreshConnectionCountries();
            ShowConnections();
        }
        var code = WorldMap.Countries.ContainsKey(result.CountryCode) ? result.CountryCode.ToUpperInvariant() : "";
        SelectConnectionCountry(code, center, result);
    }

    private void ConnectRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ScanResult row)
        {
            ResultsGrid.SelectedItem = row;
            SelectRoute(row);
        }
    }

    private void ConnectSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is ScanResult selected)
        {
            SelectRoute(selected);
        }
    }

    private async void ConnectCountry_Click(object sender, RoutedEventArgs e)
    {
        if (CoreBridge.Instance.IsRoutingActive)
        {
            if (_connecting) return;
            _connecting = true;
            UpdateConnectionButton();
            try { await DisconnectRoutingAsync(); }
            catch (Exception ex) { BottomStatusText.Text = $"Disconnect failed: {ex.Message}"; }
            finally
            {
                _connecting = false;
                UpdateConnectionButton();
            }
            return;
        }

        if (_connecting || CountryRoutesBox.SelectedItem is not ConnectionRoute route) return;
        _connecting = true;
        UpdateConnectionButton();
        try { await ConnectNodeAsync(route.Result); }
        catch (Exception ex)
        {
            var mode = TunModeRadio.IsChecked == true ? "TUN" : "Windows proxy";
            ReportConnectionError(mode, route.Result, ex.Message, ex);
        }
        finally
        {
            _connecting = false;
            UpdateConnectionButton();
        }
    }

    private async Task ConnectNodeAsync(ScanResult selected)
    {
        var tun = TunModeRadio.IsChecked == true;
        var mode = tun ? "TUN" : "Windows proxy";
        ClearConnectionError();
        BottomStatusText.Text = $"Connecting to {selected.Node.Remark} ({mode})...";
        var session = await CoreBridge.Instance.RouteNodeAsync(selected.Node, enableTun: tun, enableSystemProxy: !tun,
            xrayPath: ScannerSettings.ResolveXrayPath(XrayPathBox.Text));

        if (session.State == RoutingState.Active)
        {
            ClearConnectionError();
            ExitCountryGlobe.SetConnectedCountry(selected.CountryCode);
            BottomStatusDot.Fill = (Brush)FindResource("EmeraldBrush");
            BottomStatusText.Text = $"Connected ({mode}): {selected.Node.Remark} • detected exit: {FormatScannedLocation(selected)} • checking active route…";
            UpdateConnectionButton();
            UpdateTrayMenu();
            _ = UpdateActiveExitStatusAsync(selected);
        }
        else
        {
            UpdateTrayMenu();
            ReportConnectionError(mode, selected, session.StatusDescription);
        }
    }

    private async Task HandleSessionLostAsync(RoutingSessionInfo failedSession, string message)
    {
        var mode = failedSession.TunEnabled ? "TUN" : "Windows proxy";
        ExitCountryGlobe.SetConnectedCountry(null);
        UpdateConnectionButton();
        UpdateTrayMenu();

        if (_connecting || _allowClose)
        {
            return;
        }

        // Demote the failed route so it is not chosen again.
        ScanResult? failedItem = null;
        if (failedSession.Node != null)
        {
            failedItem = _results.FirstOrDefault(r =>
                string.Equals(r.Node.DedupKey, failedSession.Node.DedupKey, StringComparison.OrdinalIgnoreCase));
            if (failedItem != null)
            {
                failedItem.LatencyMs = null;
                failedItem.SuccessfulRequests = 0;
                failedItem.Status = "Disconnected • failed";
                failedItem.FailureReason = message;
            }
        }

        // Select up to 3 fallback candidates: same country first, then highest quality overall.
        var preferredCountry = failedItem?.CountryCode;
        var candidates = _results
            .Where(r => r.FunctionalPassed && r.IsXraySupported &&
                        (failedSession.Node == null || !string.Equals(r.Node.DedupKey, failedSession.Node.DedupKey, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(r => !string.IsNullOrWhiteSpace(preferredCountry) &&
                                    string.Equals(r.CountryCode, preferredCountry, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.QualityScore)
            .ThenByDescending(r => r.SpeedMbps ?? 0)
            .ThenBy(r => r.LatencyMs ?? int.MaxValue)
            .Take(3)
            .ToList();

        if (candidates.Count == 0)
        {
            var node = failedSession.Node != null ? new ScanResult(failedSession.Node) : null;
            ReportConnectionError(mode, node, message, showDialog: false);
            return;
        }

        _connecting = true;
        UpdateConnectionButton();
        try
        {
            var xrayPath = ScannerSettings.ResolveXrayPath(XrayPathBox.Text);
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                BottomStatusDot.Fill = (Brush)FindResource("SkyBrush");
                BottomStatusText.Text = $"Route dropped — auto-switching to fallback {i + 1}/{candidates.Count}: {candidate.Node.Remark} ({mode})...";
                DebugLog.Write($"Auto-failover attempt {i + 1}/{candidates.Count} to {candidate.Node.Address}:{candidate.Node.Port}");

                var session = await CoreBridge.Instance.RouteNodeAsync(
                    candidate.Node,
                    enableTun: failedSession.TunEnabled,
                    enableSystemProxy: failedSession.SystemProxyEnabled,
                    xrayPath: xrayPath);

                if (session.State == RoutingState.Active)
                {
                    ClearConnectionError();
                    ExitCountryGlobe.SetConnectedCountry(candidate.CountryCode);
                    BottomStatusDot.Fill = (Brush)FindResource("EmeraldBrush");
                    BottomStatusText.Text = $"Auto-switched ({mode}): {candidate.Node.Remark} • exit: {FormatScannedLocation(candidate)}";
                    UpdateConnectionButton();
                    UpdateTrayMenu();
                    _ = UpdateActiveExitStatusAsync(candidate);
                    return;
                }

                candidate.LatencyMs = null;
                candidate.SuccessfulRequests = 0;
                candidate.Status = "Failover failed";
                candidate.FailureReason = session.StatusDescription;
            }

            var failedNode = failedSession.Node != null ? new ScanResult(failedSession.Node) : null;
            ReportConnectionError(mode, failedNode, $"{message} Auto-failover tried {candidates.Count} backup routes without success.", showDialog: false);
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Auto-failover failed", ex);
            var failedNode = failedSession.Node != null ? new ScanResult(failedSession.Node) : null;
            ReportConnectionError(mode, failedNode, $"{message} Failover error: {ex.Message}", showDialog: false);
        }
        finally
        {
            _connecting = false;
            UpdateConnectionButton();
            UpdateTrayMenu();
            _resultsView?.Refresh();
            RefreshConnectionCountries();
        }
    }

    private void ClearConnectionError()
    {
        _lastConnectionError = null;
        CopyErrorButton.Visibility = Visibility.Collapsed;
        CopyErrorButton.Content = "Copy error";
    }

    private void ReportConnectionError(string mode, ScanResult? selected, string message, Exception? ex = null, bool showDialog = true)
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "unknown";
        var nodeInfo = selected != null
            ? $"{selected.Node.Remark} ({selected.Node.Protocol} {selected.Node.Address}:{selected.Node.Port})"
            : "N/A";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"VPN Scanner v{version}");
        sb.AppendLine($"Time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Mode: {mode}");
        sb.AppendLine($"Node: {nodeInfo}");
        sb.AppendLine($"Error: {message}");
        if (ex != null)
        {
            sb.AppendLine();
            sb.AppendLine($"Details: {ex}");
        }

        _lastConnectionError = sb.ToString().TrimEnd();
        BottomStatusDot.Fill = (Brush)FindResource("RoseBrush");
        BottomStatusText.Text = message.StartsWith("Connection failed", StringComparison.OrdinalIgnoreCase)
            ? message
            : $"Connection failed: {message}";
        CopyErrorButton.Content = "Copy error";
        CopyErrorButton.Visibility = Visibility.Visible;

        if (showDialog)
        {
            DarkDialog.Show(this, "Connection failed", _lastConnectionError, DarkDialogKind.Error);
        }
    }

    private void CopyConnectionError_Click(object sender, RoutedEventArgs e)
    {
        var text = string.IsNullOrWhiteSpace(_lastConnectionError) ? BottomStatusText.Text : _lastConnectionError;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
            CopyErrorButton.Content = "Copied!";
        }
        catch { }
    }

    private async Task UpdateActiveExitStatusAsync(ScanResult selected)
    {
        try
        {
            var actualExit = await CoreBridge.Instance.LookupConnectedExitAsync();
            if (!CoreBridge.Instance.IsRoutingActive) return;
            if (actualExit.Success)
            {
                ExitCountryGlobe.SetConnectedCountry(string.IsNullOrWhiteSpace(actualExit.CountryCode) ? selected.CountryCode : actualExit.CountryCode);
                var actualLocation = string.IsNullOrWhiteSpace(actualExit.Country)
                    ? actualExit.ExitIp
                    : $"{actualExit.Country} ({actualExit.ExitIp})";
                var scannedCountry = selected.Country;
                var mismatch = !string.IsNullOrWhiteSpace(scannedCountry) &&
                    !scannedCountry.Equals(actualExit.Country, StringComparison.OrdinalIgnoreCase);
                BottomStatusText.Text = mismatch
                    ? $"Connected, but exit mismatch: scan saw {FormatScannedLocation(selected)}; active route reports {actualLocation}."
                    : $"Connected ({(CoreBridge.Instance.CurrentSession.TunEnabled ? "TUN" : "Windows proxy")}): {selected.Node.Remark} • active exit: {actualLocation}";
            }
            else
            {
                BottomStatusText.Text = $"Connected ({(CoreBridge.Instance.CurrentSession.TunEnabled ? "TUN" : "Windows proxy")}): {selected.Node.Remark} • scan detected {FormatScannedLocation(selected)}; active exit check unavailable.";
            }
        }
        catch (Exception ex)
        {
            if (CoreBridge.Instance.IsRoutingActive)
                BottomStatusText.Text = $"Connected ({(CoreBridge.Instance.CurrentSession.TunEnabled ? "TUN" : "Windows proxy")}): {selected.Node.Remark} • active exit check unavailable ({ex.GetType().Name}).";
        }
    }

    private static string FormatScannedLocation(ScanResult result)
    {
        var country = string.IsNullOrWhiteSpace(result.Country) ? result.CountryCode : result.Country;
        if (string.IsNullOrWhiteSpace(country)) return "unknown country";
        return string.IsNullOrWhiteSpace(result.ExitIp) ? country : $"{country} ({result.ExitIp})";
    }

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        _trayConnectItem = new Forms.ToolStripMenuItem("Connect to selected route", null, TrayConnect_Click);
        _trayDisconnectItem = new Forms.ToolStripMenuItem("Disconnect VPN", null, TrayDisconnect_Click);
        menu.Items.Add(_trayConnectItem);
        menu.Items.Add(_trayDisconnectItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Open VPN Scanner", null, (_, _) => RestoreFromTray()));
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit and disconnect", null, TrayExit_Click));
        menu.BackColor = System.Drawing.Color.FromArgb(20, 25, 27);
        menu.ForeColor = System.Drawing.Color.FromArgb(237, 242, 238);
        menu.ShowImageMargin = false;
        menu.Padding = new Forms.Padding(5);
        menu.Renderer = new DarkTrayRenderer();
        foreach (Forms.ToolStripItem item in menu.Items)
        {
            item.BackColor = System.Drawing.Color.FromArgb(20, 25, 27);
            item.ForeColor = System.Drawing.Color.FromArgb(237, 242, 238);
        }
        menu.Opening += (_, _) => UpdateTrayMenu();

        var executablePath = Environment.ProcessPath;
        var icon = !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath)
            ? System.Drawing.Icon.ExtractAssociatedIcon(executablePath)
            : null;
        _trayIcon = new Forms.NotifyIcon
        {
            Text = "VPN Scanner",
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        UpdateTrayMenu();
    }

    private ScanResult? GetTrayConnectRoute()
    {
        if (ResultsGrid.SelectedItem is ScanResult selected && selected.FunctionalPassed) return selected;
        if (CountryRoutesBox.SelectedItem is ConnectionRoute route) return route.Result;
        return _results.FirstOrDefault(result => result.FunctionalPassed);
    }

    private void UpdateTrayMenu()
    {
        if (_trayConnectItem == null || _trayDisconnectItem == null) return;
        var connected = CoreBridge.Instance.IsRoutingActive;
        _trayConnectItem.Enabled = !_connecting && !connected && GetTrayConnectRoute() != null;
        _trayDisconnectItem.Enabled = connected;
    }

    private async void TrayConnect_Click(object? sender, EventArgs e)
    {
        var route = GetTrayConnectRoute();
        if (route == null || _connecting) return;
        _connecting = true;
        UpdateTrayMenu();
        try
        {
            await ConnectNodeAsync(route);
        }
        catch (Exception ex)
        {
            var mode = TunModeRadio.IsChecked == true ? "TUN" : "Windows proxy";
            ReportConnectionError(mode, route, ex.Message, ex, showDialog: IsVisible);
        }
        finally
        {
            _connecting = false;
            UpdateTrayMenu();
        }
    }

    private async void TrayDisconnect_Click(object? sender, EventArgs e)
    {
        try
        {
            await DisconnectRoutingAsync();
        }
        catch (Exception ex)
        {
            BottomStatusText.Text = $"Disconnect failed: {ex.Message}";
        }
    }

    private async Task DisconnectRoutingAsync()
    {
        if (!await CoreBridge.Instance.StopRoutingAsync())
        {
            var session = CoreBridge.Instance.CurrentSession;
            ReportConnectionError(session.TunEnabled ? "TUN" : "Windows proxy", null, session.StatusDescription, showDialog: false);
            UpdateConnectionButton();
            UpdateTrayMenu();
            return;
        }
        ClearConnectionError();
        ExitCountryGlobe.SetConnectedCountry(null);
        BottomStatusDot.Fill = (Brush)FindResource("AccentBrush");
        BottomStatusText.Text = "Disconnected — Windows System Proxy restored.";
        UpdateConnectionButton();
        UpdateTrayMenu();
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async void TrayExit_Click(object? sender, EventArgs e)
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
        await CoreBridge.Instance.StopRoutingAsync();
        _allowClose = true;
        Close();
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is ScanResult r)
        {
            Clipboard.SetText(r.Node.RawUri);
        }
    }

    private void OpenPerformanceLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ScanPerformanceLog.DirectoryPath);
            Process.Start(new ProcessStartInfo(ScanPerformanceLog.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            DarkDialog.Show(this, "Could not open performance logs", ex.Message, DarkDialogKind.Warning);
        }
    }

    private void ShowLogs_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarVisible(true);
        MainView.Visibility = ConnectionsView.Visibility = SourcesView.Visibility = SettingsView.Visibility = Visibility.Collapsed;
        LogsView.Visibility = Visibility.Visible;
        DashboardNavBtn.Tag = ConnectionsNavBtn.Tag = TopSourcesBtn.Tag = SettingsNavBtn.Tag = null;
        LogsNavBtn.Tag = "Active";
        LoadFullLogs();
        AnimateIn(LogsView);
    }

    private void LoadFullLogs()
    {
        LogsPathText.Text = $"Log file: {DebugLog.LogPath}";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"VPN Scanner v{typeof(MainWindow).Assembly.GetName().Version}");
        sb.AppendLine($"OS: {Environment.OSVersion} | x64: {Environment.Is64BitOperatingSystem} | Admin: {CoreBridge.IsRunningAsAdmin()}");
        sb.AppendLine($"Xray: {File.Exists(ScannerSettings.BundledXrayPath)} ({ScannerSettings.BundledXrayPath})");
        sb.AppendLine($"TUN Core: {CoreBridge.IsWintunDriverAvailable()} (sing-box + wintun)");
        sb.AppendLine($"Proxy Active: {SystemProxyManager.Instance.IsProxyApplied} ({SystemProxyManager.Instance.ActiveProxyServer ?? "none"})");
        sb.AppendLine(new string('-', 72));
        sb.AppendLine(DebugLog.ReadAll());
        FullLogsBox.Text = sb.ToString();
        FullLogsBox.ScrollToEnd();
    }

    private void RefreshLogs_Click(object sender, RoutedEventArgs e) => LoadFullLogs();

    private void CopyLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(FullLogsBox.Text);
            BottomStatusText.Text = "Full diagnostic logs copied to clipboard.";
            DarkDialog.Show(this, "Logs copied", "Full diagnostic logs have been copied to your clipboard.", DarkDialogKind.Success);
        }
        catch (Exception ex)
        {
            DarkDialog.Show(this, "Copy failed", ex.Message, DarkDialogKind.Error);
        }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        DebugLog.Clear();
        LoadFullLogs();
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(DebugLog.LogDirectory);
            Process.Start(new ProcessStartInfo(DebugLog.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            DarkDialog.Show(this, "Could not open logs folder", ex.Message, DarkDialogKind.Warning);
        }
    }

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = OutputPathBox.Text.Trim();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : dir) { UseShellExecute = true });
        }
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings(BuildSettings(null));
        BackToMain_Click(sender, e);
    }

    private void SaveSettings(ScannerSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_settingsPath, json);
        }
        catch { }
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var s = JsonSerializer.Deserialize<ScannerSettings>(File.ReadAllText(_settingsPath));
            if (s == null) return;
            XrayPathBox.Text = ScannerSettings.ResolveXrayPath(s.XrayPath);
            if (!string.IsNullOrWhiteSpace(s.OutputFile)) OutputPathBox.Text = s.OutputFile;
            // The former built-in default silently excluded all transports except gRPC and WS.
            // Migrate that exact default while preserving any custom filter the user configured.
            var protocolFilter = ReadProtocolFilter(s.Filters);
            ProtocolVlessCheck.IsChecked = protocolFilter == null || protocolFilter.Contains("vless");
            ProtocolVmessCheck.IsChecked = protocolFilter?.Contains("vmess") == true;
            ProtocolTrojanCheck.IsChecked = protocolFilter?.Contains("trojan") == true;
            ProtocolShadowsocksCheck.IsChecked = protocolFilter?.Overlaps(["ss", "shadowsocks"]) == true;
            ProtocolHysteriaCheck.IsChecked = protocolFilter?.Overlaps(["hy2", "hysteria2"]) == true;
            FiltersBox.Text = string.Equals(RemoveProtocolFilterRules(s.Filters).Trim(), "type=grpc,ws", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : RemoveProtocolFilterRules(s.Filters);
            TcpConcBox.Text = s.TcpConcurrency.ToString();
            UseGitHubDefaultsCheck.IsChecked = s.UseBarryFarDefaults;
            if (s.CustomSubscriptionSources is { Count: > 0 } legacySources)
            {
                var isLegacyDefault = legacySources.Count == _githubSources.Count && legacySources.All(source => source.Enabled)
                    && legacySources.All(source => _githubSources.Any(item => item.PrimaryUrl == source.PrimaryUrl));
                if (!isLegacyDefault) SetSourceItems(legacySources);
            }
            EnableSpeedCheck.IsChecked = s.EnableSpeedTest;
            EnableGeoCheck.IsChecked = s.FocusedScan.HasValue ? s.EnableGeoLookup : true;
            EnableYouTubeCheck.IsChecked = s.FocusedScan.HasValue ? s.TestYouTubeStream : true;
            EnableSocialCheck.IsChecked = s.TestTelegram;
        }
        catch { }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            _trayIcon?.ShowBalloonTip(2500, "VPN Scanner", "The app is still running. Right-click the tray icon to disconnect or exit.", Forms.ToolTipIcon.Info);
            return;
        }

        _scanCts?.Cancel();
        if (_scanCts == null) _scanEngine?.Dispose();
        _trayIcon?.Dispose();
        CoreBridge.Instance.Dispose();
    }

    #region Taskbar-Aware Maximize (WM_GETMINMAXINFO)

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg == WM_GETMINMAXINFO)
        {
            WmGetMinMaxInfo(hwnd, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        IntPtr monitor = MonitorFromWindow(hwnd, 2);
        if (monitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref mi))
            {
                RECT rcWork = mi.rcWork;
                RECT rcMonitor = mi.rcMonitor;
                mmi.ptMaxPosition.X = Math.Abs(rcWork.Left - rcMonitor.Left);
                mmi.ptMaxPosition.Y = Math.Abs(rcWork.Top - rcMonitor.Top);
                mmi.ptMaxSize.X = Math.Abs(rcWork.Right - rcWork.Left);
                mmi.ptMaxSize.Y = Math.Abs(rcWork.Bottom - rcWork.Top);
            }
        }
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    #endregion
}


