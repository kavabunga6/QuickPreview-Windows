using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Color = System.Windows.Media.Color;

namespace QuickPreview;

internal sealed class ThemeService : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;

    private bool _isLightTheme;

    public void Start()
    {
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        ApplyTheme();
    }

    public void RegisterWindow(Window window)
    {
        window.SourceInitialized += (_, _) => ApplyNativeWindowTheme(window);
    }

    private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (System.Windows.Application.Current is not { } application)
            return;

        application.Dispatcher.BeginInvoke(new Action(ApplyTheme));
    }

    private void ApplyTheme()
    {
        _isLightTheme = ReadIsLightTheme();
        var resources = System.Windows.Application.Current.Resources;
        var palette = _isLightTheme ? LightPalette : DarkPalette;

        foreach (var (key, value) in palette)
            resources[key] = CreateBrush(value);

        // Keep the content opaque while the outer rounded edge carries alpha.
        var surfaceColor = palette["WindowBackgroundBrush"];
        resources["WindowSurfaceBrush"] = CreateBrush(Color.FromRgb(surfaceColor.R, surfaceColor.G, surfaceColor.B));

        var accent = ReadAccentColor();
        resources["AccentBrush"] = CreateBrush(accent);
        resources["AccentSoftBrush"] = CreateBrush(Color.FromArgb(_isLightTheme ? (byte)34 : (byte)52,
            accent.R, accent.G, accent.B));
        resources["AccentTextBrush"] = CreateBrush(GetContrastingTextColor(accent));
        resources["FocusRingBrush"] = CreateBrush(Color.FromArgb(224, accent.R, accent.G, accent.B));

        foreach (Window window in System.Windows.Application.Current.Windows)
            ApplyNativeWindowTheme(window);
    }

    private static bool ReadIsLightTheme()
    {
        var testOverride = Environment.GetEnvironmentVariable("QUICKPREVIEW_TEST_THEME");
        if (string.Equals(testOverride, "light", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(testOverride, "dark", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is not int value || value != 0;
        }
        catch
        {
            return false;
        }
    }

    private static Color ReadAccentColor()
    {
        var color = SystemParameters.WindowGlassColor;
        if (color.A == 0 || Math.Abs(color.R - color.G) < 8 && Math.Abs(color.G - color.B) < 8)
            return Color.FromRgb(0, 103, 192);
        return Color.FromRgb(color.R, color.G, color.B);
    }

    private static Color GetContrastingTextColor(Color color)
    {
        // Compare contrast ratios in linear sRGB, including mid-tone Windows accents.
        static double Linear(byte channel)
        {
            var c = channel / 255d;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        var luminance = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        return (luminance + 0.05) / 0.05 > 1.05 / (luminance + 0.05) ? Colors.Black : Colors.White;
    }

    private void ApplyNativeWindowTheme(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;

        var useDarkMode = _isLightTheme ? 0 : 1;
        if (DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref useDarkMode, sizeof(int)) != 0)
            _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkModeBefore20H1, ref useDarkMode, sizeof(int));

        var roundedCorners = 2;
        _ = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref roundedCorners, sizeof(int));

        var borderColor = ToColorRef((_isLightTheme ? LightPalette : DarkPalette)["CardBorderBrush"]);
        _ = DwmSetWindowAttribute(handle, DwmBorderColor, ref borderColor, sizeof(int));
    }

    private static int ToColorRef(Color color) => color.R | color.G << 8 | color.B << 16;

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static readonly Dictionary<string, Color> DarkPalette = new()
    {
        ["WindowBackgroundBrush"] = Color.FromArgb(249, 25, 26, 29),
        ["HeaderBackgroundBrush"] = Color.FromArgb(247, 31, 32, 36),
        ["ToolbarBackgroundBrush"] = Color.FromArgb(245, 29, 30, 34),
        ["PreviewBackgroundBrush"] = Color.FromRgb(20, 21, 24),
        ["ImageBackgroundBrush"] = Color.FromRgb(13, 14, 16),
        ["CardBackgroundBrush"] = Color.FromRgb(36, 37, 41),
        ["ElevatedSurfaceBrush"] = Color.FromRgb(42, 43, 48),
        ["PlayerBarBrush"] = Color.FromArgb(240, 43, 44, 49),
        ["CardBorderBrush"] = Color.FromRgb(59, 61, 67),
        ["SeparatorBrush"] = Color.FromRgb(52, 54, 59),
        ["TextPrimaryBrush"] = Color.FromRgb(245, 245, 247),
        ["TextSecondaryBrush"] = Color.FromRgb(166, 168, 174),
        ["TextTertiaryBrush"] = Color.FromRgb(116, 119, 126),
        ["ControlFillBrush"] = Color.FromRgb(48, 49, 54),
        ["ControlHoverBrush"] = Color.FromRgb(58, 59, 65),
        ["ControlPressedBrush"] = Color.FromRgb(69, 70, 76),
        ["ControlStrokeBrush"] = Color.FromRgb(72, 74, 80),
        ["TrackBrush"] = Color.FromRgb(93, 96, 103)
    };

    private static readonly Dictionary<string, Color> LightPalette = new()
    {
        ["WindowBackgroundBrush"] = Color.FromArgb(252, 248, 248, 250),
        ["HeaderBackgroundBrush"] = Color.FromArgb(250, 246, 246, 248),
        ["ToolbarBackgroundBrush"] = Color.FromArgb(249, 245, 245, 247),
        ["PreviewBackgroundBrush"] = Color.FromRgb(237, 238, 241),
        ["ImageBackgroundBrush"] = Color.FromRgb(229, 231, 234),
        ["CardBackgroundBrush"] = Color.FromRgb(255, 255, 255),
        ["ElevatedSurfaceBrush"] = Color.FromRgb(250, 250, 252),
        ["PlayerBarBrush"] = Color.FromArgb(246, 246, 247, 249),
        ["CardBorderBrush"] = Color.FromRgb(210, 212, 217),
        ["SeparatorBrush"] = Color.FromRgb(221, 222, 226),
        ["TextPrimaryBrush"] = Color.FromRgb(30, 30, 32),
        ["TextSecondaryBrush"] = Color.FromRgb(101, 103, 110),
        ["TextTertiaryBrush"] = Color.FromRgb(133, 135, 142),
        ["ControlFillBrush"] = Color.FromRgb(233, 234, 237),
        ["ControlHoverBrush"] = Color.FromRgb(221, 222, 226),
        ["ControlPressedBrush"] = Color.FromRgb(210, 212, 217),
        ["ControlStrokeBrush"] = Color.FromRgb(205, 207, 212),
        ["TrackBrush"] = Color.FromRgb(181, 184, 191)
    };

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int valueSize);
}
