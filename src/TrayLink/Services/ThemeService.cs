using Microsoft.Win32;
using System.Windows.Media;

namespace TrayLink.Services;

internal sealed class ThemeService
{
    public bool Light { get; private set; }
    public ThemeService() => Refresh();

    public void Refresh() => Light = Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "SystemUsesLightTheme", 0) is 1;

    public Color Ink => Light ? Color.FromRgb(31, 31, 31) : Colors.White;
    public Color Surface => Light ? Color.FromRgb(248, 249, 252) : Color.FromRgb(31, 32, 38);
    public Color Card => Light ? Colors.White : Color.FromRgb(42, 44, 52);
    public Color Border => Light ? Color.FromRgb(222, 225, 233) : Color.FromRgb(65, 68, 80);
    public Color Secondary => Light ? Color.FromRgb(80, 85, 99) : Color.FromRgb(183, 188, 204);
}
