using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace OmlTerminal.App;

/// <summary>Dark / Light / Match-Windows appearance. The app's surfaces are a handful of shared brush objects declared once in
/// App.xaml and referenced everywhere, so switching theme just recolours those objects in place: every view updates live, with no
/// restart and no per-view code. Terminal and output panes deliberately stay dark in both themes (like Windows Terminal).</summary>
public static class ThemeManager
{
    public const string Dark = "Dark", Light = "Light", System = "System";

    public static string Mode { get; private set; } = Dark;
    public static bool IsLight { get; private set; }
    public static ElementTheme Element => IsLight ? ElementTheme.Light : ElementTheme.Dark;
    /// <summary>Raised after the palette and effective theme changed (always on the UI thread).</summary>
    public static event Action? Changed;

    private static readonly UISettings Ui = new();
    private static bool _hooked;

    // key -> (dark, light), ARGB hex. Names describe the role; both themes keep the same hierarchy (app < panel < card).
    private static readonly (string Key, string Dark, string Light)[] Solids =
    [
        ("TerminalBackgroundBrush", "#000000", "#05070C"),
        ("AppBackgroundBrush", "#000000", "#EDF0F5"),
        ("PanelBrush", "#0A0A0A", "#F6F8FB"),
        ("CardBrush", "#111111", "#FFFFFF"),
        ("CardHoverBrush", "#1C1C1C", "#E8EFF9"),
        ("HairlineBrush", "#262626", "#D3DBE7"),
        ("StatusBarBrush", "#000000", "#E3E8F0"),
        ("ToolbarBrush", "#050505", "#F9FAFC"),
        ("InputSurfaceBrush", "#0A0A0A", "#FFFFFF"),
        ("ToolbarLabelBrush", "#C8C8C8", "#334155"),
        ("OmlOrangeBrush", "#F97316", "#EA580C"),
        ("OmlSkyBrush", "#38BDF8", "#0369A1"),
        ("OmlVioletBrush", "#A78BFA", "#6D28D9"),
        ("OmlMintBrush", "#34D399", "#047857"),
        ("OmlRoseBrush", "#FB7185", "#BE123C"),
        ("OmlAmberBrush", "#FBBF24", "#B45309"),
        ("OmlOrangeSubtleBrush", "#26F97316", "#1AEA580C"),
        ("OmlOrangeBorderBrush", "#66F97316", "#66EA580C"),
        ("OmlOrangeBorderSubtleBrush", "#55F97316", "#55EA580C"),
        ("BadgeBackgroundBrush", "#2038BDF8", "#1A0369A1"),
        ("BadgeBorderBrush", "#5538BDF8", "#550369A1"),
        ("StatusConnectedBrush", "#22C55E", "#15803D"),
        ("StatusConnectingBrush", "#F59E0B", "#B45309"),
        ("StatusErrorBrush", "#EF4444", "#DC2626"),
        ("StatusIdleBrush", "#64748B", "#64748B"),
        ("TabViewItemHeaderBackgroundSelected", "#111111", "#FFFFFF"),
        ("TabViewItemHeaderBackgroundPointerOver", "#1C1C1C", "#E8EFF9"),
        ("TabViewItemHeaderForeground", "#9A9A9A", "#5B6B84"),
        ("TabViewItemHeaderForegroundSelected", "#F5F5F5", "#0F172A"),
        ("TabViewItemHeaderForegroundPointerOver", "#F5F5F5", "#0F172A"),
        ("ListViewItemBackgroundPointerOver", "#161616", "#E8EFF9"),
        ("ListViewItemBackgroundSelected", "#1E1E1E", "#DCE8F7"),
        ("ListViewItemBackgroundSelectedPointerOver", "#262626", "#D0E0F4"),
    ];

    // key -> gradient stop colours (dark, light), in stop order.
    private static readonly (string Key, string[] Dark, string[] Light)[] Gradients =
    [
        ("BrandGradientBrush", ["#F97316", "#FB923C", "#38BDF8", "#7DD3FC"], ["#EA580C", "#F97316", "#0284C7", "#0369A1"]),
        ("GlowBorderBrush", ["#6638BDF8", "#33A78BFA", "#55F97316"], ["#660284C7", "#336D28D9", "#55EA580C"]),
        ("HeaderGlowBrush", ["#0038BDF8", "#8838BDF8", "#88A78BFA", "#00F97316"], ["#000284C7", "#880284C7", "#886D28D9", "#00EA580C"]),
    ];

    private static readonly (string Key, string Dark, string Light)[] Accents =
    [
        ("SystemAccentColor", "#38BDF8", "#0284C7"),
        ("SystemAccentColorLight1", "#7DD3FC", "#0EA5E9"),
        ("SystemAccentColorLight2", "#BAE6FD", "#38BDF8"),
        ("SystemAccentColorLight3", "#E0F2FE", "#7DD3FC"),
        ("SystemAccentColorDark1", "#0EA5E9", "#0369A1"),
        ("SystemAccentColorDark2", "#0284C7", "#075985"),
        ("SystemAccentColorDark3", "#0369A1", "#0C4A6E"),
    ];

    public static string Normalize(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch { "light" => Light, "system" or "windows" => System, _ => Dark };

    /// <summary>Decides the effective theme from the saved mode. Call before the XAML resources load (App constructor).</summary>
    public static void Prepare(string? mode)
    {
        Mode = Normalize(mode);
        IsLight = Resolve();
    }

    /// <summary>Recolours the shared brushes for the current theme. Call once after App.xaml loaded, and whenever the theme changes.</summary>
    public static void ApplyPalette(ResourceDictionary? resources = null)
    {
        var res = resources ?? Application.Current.Resources;
        foreach (var (key, d, l) in Solids)
        {
            if (res.TryGetValue(key, out var o) && o is SolidColorBrush b) b.Color = Parse(IsLight ? l : d);
        }
        foreach (var (key, d, l) in Gradients)
            if (res.TryGetValue(key, out var o) && o is GradientBrush g)
            {
                var stops = IsLight ? l : d;
                for (int i = 0; i < g.GradientStops.Count && i < stops.Length; i++) g.GradientStops[i].Color = Parse(stops[i]);
            }
        foreach (var (key, d, l) in Accents) res[key] = Parse(IsLight ? l : d);
        if (res.TryGetValue("TabViewSelectedItemBorderBrush", out var t) && t is GradientBrush tg && tg.GradientStops.Count > 1)
            tg.GradientStops[1].Color = Parse(IsLight ? "#0284C7" : "#38BDF8");
    }

    /// <summary>Changes the mode at runtime and re-applies everything.</summary>
    public static void SetMode(string? mode)
    {
        Mode = Normalize(mode);
        Refresh();
    }

    /// <summary>Hooks Windows' own light/dark setting so "Match Windows" follows it live.</summary>
    public static void WatchSystem(Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        if (_hooked) return;
        _hooked = true;
        Ui.ColorValuesChanged += (_, _) => dispatcher.TryEnqueue(() => { if (Mode == System) Refresh(); });
    }

    private static void Refresh()
    {
        IsLight = Resolve();
        ApplyPalette();
        Changed?.Invoke();
    }

    private static bool Resolve() => Mode switch
    {
        Light => true,
        System => IsSystemLight(),
        _ => false,
    };

    private static bool IsSystemLight()
    {
        try { var c = Ui.GetColorValue(UIColorType.Background); return c.R + c.G + c.B > 384; }
        catch { return false; }
    }

    private static Color Parse(string hex)
    {
        hex = hex.TrimStart('#');
        byte a = 255; int o = 0;
        if (hex.Length == 8) { a = Convert.ToByte(hex[..2], 16); o = 2; }
        return Color.FromArgb(a, Convert.ToByte(hex.Substring(o, 2), 16), Convert.ToByte(hex.Substring(o + 2, 2), 16), Convert.ToByte(hex.Substring(o + 4, 2), 16));
    }
}
