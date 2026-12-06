using Microsoft.Win32;
using System.Windows.Media;

namespace TrayLink.Services;

internal sealed class ThemeService
{
    private uint? systemAccent;
    public bool Light { get; private set; }
    public ThemeService() => Refresh();

    // Keep this path free of WPF calls. The native message window uses it before the first UI opens.
    public bool Refresh()
    {
        bool light = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 0) is 1;
        uint? accent = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM",
            "AccentColor", null) is int value ? unchecked((uint)value) : null;
        bool changed = Light != light || systemAccent != accent;
        Light = light;
        systemAccent = accent;
        return changed;
    }

    public Color Accent => systemAccent is uint abgr
        ? Color.FromRgb((byte)abgr, (byte)(abgr >> 8), (byte)(abgr >> 16))
        : Light ? Color.FromRgb(0, 103, 192) : Color.FromRgb(96, 205, 255);

    public Color AccentForeground => ContrastForeground(Accent);
    public Color AccentHover => Blend(Accent, AccentForeground, .075);
    public Color Surface => Light ? Color.FromRgb(246, 247, 249) : Color.FromRgb(31, 32, 36);
    public Color Card => Light ? Color.FromRgb(253, 253, 254) : Color.FromRgb(40, 41, 46);
    public Color CardHover => Light ? Color.FromRgb(233, 236, 241) : Color.FromRgb(54, 56, 63);
    public Color Border => Light ? Color.FromRgb(218, 221, 228) : Color.FromRgb(62, 64, 72);
    public Color Divider => Light ? Color.FromArgb(28, 31, 39, 49) : Color.FromArgb(40, 227, 231, 242);
    public Color Ink => Light ? Color.FromRgb(30, 32, 38) : Color.FromRgb(247, 248, 252);
    public Color Secondary => Light ? Color.FromRgb(82, 88, 101) : Color.FromRgb(180, 185, 198);
    public Color Danger => Color.FromRgb(239, 68, 68);

    private static Color Blend(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    private static Color ContrastForeground(Color background)
    {
        static double Channel(byte value)
        {
            double normalized = value / 255d;
            return normalized <= .04045 ? normalized / 12.92 : Math.Pow((normalized + .055) / 1.055, 2.4);
        }

        double luminance = .2126 * Channel(background.R) + .7152 * Channel(background.G) + .0722 * Channel(background.B);
        return luminance >= .179 ? Colors.Black : Colors.White;
    }
}
