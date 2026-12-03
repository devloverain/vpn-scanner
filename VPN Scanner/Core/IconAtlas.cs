using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VpnScanner.Core;

public enum AtlasIconId
{
    Dashboard = 0,
    Sources = 1,
    GitHub = 2,
    CustomFile = 3,
    Play = 4,
    Stop = 5,
    Shield = 6,
    Tun = 7,
    Speed = 8,
    Latency = 9,
    Globe = 10,
    Server = 11,
    Filter = 12,
    Search = 13,
    Upload = 14,
    Export = 15,
    Copy = 16,
    Refresh = 17,
    Check = 18,
    Warning = 19,
    Disconnect = 20,
    Key = 21,
    Settings = 22,
    Folder = 23
}

/// <summary>
/// Slices 64x64 icons from the embedded Assets/icons_atlas.png (8x3 sprite sheet).
/// </summary>
public static class IconAtlas
{
    private const int TileSize = 64;
    private const int Columns = 8;

    private static readonly Lazy<BitmapSource?> _atlasLazy = new(() =>
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/icons_atlas.png", UriKind.Absolute);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = uri;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    });

    private static readonly Dictionary<AtlasIconId, ImageSource> _cache = new();

    public static ImageSource? Get(AtlasIconId id)
    {
        if (_cache.TryGetValue(id, out var existing))
        {
            return existing;
        }

        var atlas = _atlasLazy.Value;
        if (atlas == null)
        {
            return null;
        }

        int index = (int)id;
        int col = index % Columns;
        int row = index / Columns;

        var rect = new Int32Rect(col * TileSize, row * TileSize, TileSize, TileSize);
        if (rect.X + rect.Width > atlas.PixelWidth || rect.Y + rect.Height > atlas.PixelHeight)
        {
            return null;
        }

        var cropped = new CroppedBitmap(atlas, rect);
        cropped.Freeze();
        _cache[id] = cropped;
        return cropped;
    }
}

/// <summary>
/// Attached property for binding any WPF Image directly to an AtlasIconId.
/// Example: &lt;Image core:AtlasIcon.Icon="GitHub" Width="16" Height="16" /&gt;
/// </summary>
public static class AtlasIcon
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.RegisterAttached(
            "Icon",
            typeof(AtlasIconId?),
            typeof(AtlasIcon),
            new PropertyMetadata(null, OnIconChanged));

    public static void SetIcon(DependencyObject element, AtlasIconId? value) => element.SetValue(IconProperty, value);
    public static AtlasIconId? GetIcon(DependencyObject element) => (AtlasIconId?)element.GetValue(IconProperty);

    private static void OnIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Image img && e.NewValue is AtlasIconId id)
        {
            img.Source = IconAtlas.Get(id);
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        }
    }
}
