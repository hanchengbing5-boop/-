using System.Drawing;
using System.ComponentModel;
using System.Runtime.InteropServices;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Tray;

internal sealed class DynamicIconRenderer
{
    public static Color BadgeColor(ConnectionType connection) => connection switch
    {
        ConnectionType.Wireless24G => Color.FromArgb(34, 197, 94),
        ConnectionType.Bluetooth => Color.FromArgb(59, 130, 246),
        ConnectionType.Usb => Color.FromArgb(56, 189, 248),
        ConnectionType.Analog => Color.FromArgb(168, 85, 247),
        _ => Color.Transparent
    };



    public nint Create(DeviceKind kind, ConnectionType connection, int? battery, Color ink, int size, bool offline = false)
    {
        byte[] pixels = Rasterize(kind, connection, offline ? null : battery, ink, size, offline);
        var header = new Win32.BitmapInfo { Size = 40, Width = size, Height = -size, Planes = 1, Bits = 32 };
        nint colorBitmap = Win32.CreateDIBSection(0, ref header, 0, out nint bits, 0, 0);
        nint mask = 0;
        try
        {
            if (colorBitmap == 0) throw new Win32Exception();
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            mask = Win32.CreateBitmap(size, size, 1, 1, new byte[((size + 15) / 16) * 2 * size]);
            if (mask == 0) throw new Win32Exception();
            var info = new Win32.IconInfo { IsIcon = 1, Color = colorBitmap, Mask = mask };
            nint icon = Win32.CreateIconIndirect(ref info);
            return icon != 0 ? icon : throw new Win32Exception();
        }
        finally
        {
            if (mask != 0) Win32.DeleteObject(mask);
            if (colorBitmap != 0) Win32.DeleteObject(colorBitmap);
        }
    }

    internal readonly record struct Segment(double X1, double Y1, double X2, double Y2);

    // Flattened outlines in a 19-by-19 design grid, shared with the WPF device header.
    internal static readonly IReadOnlyDictionary<DeviceKind, Segment[]> Outlines = new Dictionary<DeviceKind, Segment[]>
    {
        [DeviceKind.Hub] =
        [
            new(3, 3, 8, 3),
            new(8, 3, 8, 8),
            new(8, 8, 3, 8),
            new(3, 8, 3, 3),
            new(11, 3, 16, 3),
            new(16, 3, 16, 8),
            new(16, 8, 11, 8),
            new(11, 8, 11, 3),
            new(3, 11, 8, 11),
            new(8, 11, 8, 16),
            new(8, 16, 3, 16),
            new(3, 16, 3, 11),
            new(11, 11, 16, 11),
            new(16, 11, 16, 16),
            new(16, 16, 11, 16),
            new(11, 16, 11, 11),
        ],
        [DeviceKind.Mouse] =
        [
            new(9.5, 2, 8.259, 2.092),
            new(8.259, 2.092, 7.164, 2.359),
            new(7.164, 2.359, 6.222, 2.791),
            new(6.222, 2.791, 5.438, 3.375),
            new(5.438, 3.375, 4.817, 4.1),
            new(4.817, 4.1, 4.367, 4.953),
            new(4.367, 4.953, 4.093, 5.924),
            new(4.093, 5.924, 4, 7),
            new(4, 7, 4, 12),
            new(4, 12, 4.109, 13.22),
            new(4.109, 13.22, 4.423, 14.258),
            new(4.423, 14.258, 4.923, 15.12),
            new(4.923, 15.12, 5.588, 15.813),
            new(5.588, 15.813, 6.397, 16.341),
            new(6.397, 16.341, 7.333, 16.711),
            new(7.333, 16.711, 8.374, 16.929),
            new(8.374, 16.929, 9.5, 17),
            new(9.5, 17, 10.626, 16.929),
            new(10.626, 16.929, 11.667, 16.711),
            new(11.667, 16.711, 12.603, 16.341),
            new(12.603, 16.341, 13.413, 15.813),
            new(13.413, 15.813, 14.077, 15.12),
            new(14.077, 15.12, 14.577, 14.258),
            new(14.577, 14.258, 14.891, 13.22),
            new(14.891, 13.22, 15, 12),
            new(15, 12, 15, 7),
            new(15, 7, 14.907, 5.924),
            new(14.907, 5.924, 14.633, 4.953),
            new(14.633, 4.953, 14.183, 4.1),
            new(14.183, 4.1, 13.563, 3.375),
            new(13.563, 3.375, 12.778, 2.791),
            new(12.778, 2.791, 11.836, 2.359),
            new(11.836, 2.359, 10.741, 2.092),
            new(10.741, 2.092, 9.5, 2),
            new(9.5, 2, 9.5, 7.5),
        ],
        [DeviceKind.PhoneAudio] =
        [
            new(5, 2, 14, 2), new(14, 2, 14, 17), new(14, 17, 5, 17), new(5, 17, 5, 2),
            new(8, 14.5, 11, 14.5),
        ],
        [DeviceKind.Audio] =
        [
            new(2.5, 11, 2.5, 8.5),
            new(2.5, 8.5, 2.642, 7.089),
            new(2.642, 7.089, 3.05, 5.775),
            new(3.05, 5.775, 3.695, 4.586),
            new(3.695, 4.586, 4.55, 3.55),
            new(4.55, 3.55, 5.586, 2.695),
            new(5.586, 2.695, 6.775, 2.05),
            new(6.775, 2.05, 8.089, 1.642),
            new(8.089, 1.642, 9.5, 1.5),
            new(9.5, 1.5, 10.911, 1.642),
            new(10.911, 1.642, 12.225, 2.05),
            new(12.225, 2.05, 13.414, 2.695),
            new(13.414, 2.695, 14.45, 3.55),
            new(14.45, 3.55, 15.305, 4.586),
            new(15.305, 4.586, 15.95, 5.775),
            new(15.95, 5.775, 16.358, 7.089),
            new(16.358, 7.089, 16.5, 8.5),
            new(16.5, 8.5, 16.5, 11),
            new(2.5, 10, 6, 10),
            new(6, 10, 6, 16),
            new(6, 16, 4.5, 16),
            new(4.5, 16, 3.625, 15.875),
            new(3.625, 15.875, 3, 15.5),
            new(3, 15.5, 2.625, 14.875),
            new(2.625, 14.875, 2.5, 14),
            new(2.5, 14, 2.5, 10),
            new(16.5, 10, 13, 10),
            new(13, 10, 13, 16),
            new(13, 16, 14.5, 16),
            new(14.5, 16, 15.375, 15.875),
            new(15.375, 15.875, 16, 15.5),
            new(16, 15.5, 16.375, 14.875),
            new(16.375, 14.875, 16.5, 14),
            new(16.5, 14, 16.5, 10),
        ],
        [DeviceKind.Keyboard] =
        [
            new(2, 5, 17, 5),
            new(17, 5, 17, 14.5),
            new(17, 14.5, 2, 14.5),
            new(2, 14.5, 2, 5),
            new(5, 8, 6, 8),
            new(8.8, 8, 9.8, 8),
            new(12.5, 8, 13.5, 8),
            new(5, 11.2, 6, 11.2),
            new(8.7, 11.2, 13.5, 11.2),
        ],
        [DeviceKind.Gamepad] =
        [
            new(5, 6, 14, 6),
            new(14, 6, 14.719, 6.109),
            new(14.719, 6.109, 15.375, 6.438),
            new(15.375, 6.438, 15.969, 6.984),
            new(15.969, 6.984, 16.5, 7.75),
            new(16.5, 7.75, 16.969, 8.734),
            new(16.969, 8.734, 17.375, 9.938),
            new(17.375, 9.938, 17.719, 11.359),
            new(17.719, 11.359, 18, 13),
            new(18, 13, 17.953, 13.797),
            new(17.953, 13.797, 17.813, 14.438),
            new(17.813, 14.438, 17.578, 14.922),
            new(17.578, 14.922, 17.25, 15.25),
            new(17.25, 15.25, 16.828, 15.422),
            new(16.828, 15.422, 16.313, 15.438),
            new(16.313, 15.438, 15.703, 15.297),
            new(15.703, 15.297, 15, 15),
            new(15, 15, 12, 12.5),
            new(12, 12.5, 7, 12.5),
            new(7, 12.5, 4, 15),
            new(4, 15, 3.297, 15.297),
            new(3.297, 15.297, 2.688, 15.438),
            new(2.688, 15.438, 2.172, 15.422),
            new(2.172, 15.422, 1.75, 15.25),
            new(1.75, 15.25, 1.422, 14.922),
            new(1.422, 14.922, 1.188, 14.438),
            new(1.188, 14.438, 1.047, 13.797),
            new(1.047, 13.797, 1, 13),
            new(1, 13, 1.281, 11.359),
            new(1.281, 11.359, 1.625, 9.938),
            new(1.625, 9.938, 2.031, 8.734),
            new(2.031, 8.734, 2.5, 7.75),
            new(2.5, 7.75, 3.031, 6.984),
            new(3.031, 6.984, 3.625, 6.438),
            new(3.625, 6.438, 4.281, 6.109),
            new(4.281, 6.109, 5, 6),
            new(4, 9.5, 8, 9.5),
            new(6, 7.5, 6, 11.5),
            new(13, 9.5, 13.1, 9.5),
            new(15.5, 8, 15.6, 8),
        ],
        [DeviceKind.Bluetooth] =
        [
            new(5.5, 5.8, 13.5, 12.5),
            new(13.5, 12.5, 9.5, 16.5),
            new(9.5, 16.5, 9.5, 2.5),
            new(9.5, 2.5, 13.5, 6.5),
            new(13.5, 6.5, 5.5, 13.2),
        ],
        [DeviceKind.Usb] =
        [
            new(4.5, 7, 14.5, 7),
            new(14.5, 7, 14.5, 15),
            new(14.5, 15, 14.438, 15.438),
            new(14.438, 15.438, 14.25, 15.75),
            new(14.25, 15.75, 13.938, 15.938),
            new(13.938, 15.938, 13.5, 16),
            new(13.5, 16, 5.5, 16),
            new(5.5, 16, 5.063, 15.938),
            new(5.063, 15.938, 4.75, 15.75),
            new(4.75, 15.75, 4.563, 15.438),
            new(4.563, 15.438, 4.5, 15),
            new(4.5, 15, 4.5, 7),
            new(6.5, 7, 6.5, 2.5),
            new(6.5, 2.5, 12.5, 2.5),
            new(12.5, 2.5, 12.5, 7),
            new(8.4, 4.8, 8.5, 4.8),
            new(10.5, 4.8, 10.6, 4.8),
        ],
        [DeviceKind.Storage] =
        [
            new(4.5, 7, 14.5, 7),
            new(14.5, 7, 14.5, 15),
            new(14.5, 15, 14.438, 15.438),
            new(14.438, 15.438, 14.25, 15.75),
            new(14.25, 15.75, 13.938, 15.938),
            new(13.938, 15.938, 13.5, 16),
            new(13.5, 16, 5.5, 16),
            new(5.5, 16, 5.063, 15.938),
            new(5.063, 15.938, 4.75, 15.75),
            new(4.75, 15.75, 4.563, 15.438),
            new(4.563, 15.438, 4.5, 15),
            new(4.5, 15, 4.5, 7),
            new(6.5, 7, 6.5, 2.5),
            new(6.5, 2.5, 12.5, 2.5),
            new(12.5, 2.5, 12.5, 7),
            new(8.4, 4.8, 8.5, 4.8),
            new(10.5, 4.8, 10.6, 4.8),
        ],
    };

    // Write the paths directly into the HICON's premultiplied BGRA pixels.
    private static byte[] Rasterize(DeviceKind kind, ConnectionType connection, int? battery, Color ink, int size, bool offline = false)
    {
        int body = size - (battery.HasValue ? 3 : 0);
        double scale = body / 19d, inset = (size - body) / 2d;
        double stroke = Math.Max(1.3, size * .094) / 2;
        var coverage = new double[size * body];
        foreach (var segment in Outlines[kind])
        {
            double ax = segment.X1 * scale + inset, ay = segment.Y1 * scale;
            double bx = segment.X2 * scale + inset, by = segment.Y2 * scale;
            double dx = bx - ax, dy = by - ay, lengthSquared = dx * dx + dy * dy;
            int left = Math.Max(0, (int)Math.Floor(Math.Min(ax, bx) - stroke));
            int right = Math.Min(size, (int)Math.Ceiling(Math.Max(ax, bx) + stroke));
            int top = Math.Max(0, (int)Math.Floor(Math.Min(ay, by) - stroke));
            int bottom = Math.Min(body, (int)Math.Ceiling(Math.Max(ay, by) + stroke));
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    double px = x + .5 - ax, py = y + .5 - ay;
                    double t = lengthSquared == 0 ? 0 : Math.Clamp((px * dx + py * dy) / lengthSquared, 0, 1);
                    double ox = px - dx * t, oy = py - dy * t;
                    double alpha = Math.Clamp(stroke + .5 - Math.Sqrt(ox * ox + oy * oy), 0, 1);
                    int offset = y * size + x;
                    coverage[offset] = Math.Max(coverage[offset], alpha);
                }
        }

        byte[] pixels = new byte[size * size * 4];
        double radius = Math.Max(1.65, size * .105), centerX = size - radius - .25, centerY = body - radius - .3;
        Color badge = offline ? Color.FromArgb(180, 148, 163, 184) : BadgeColor(connection);
        double inkScale = offline ? 0.42 : 1.0;
        for (int y = 0; y < body; y++)
            for (int x = 0; x < size; x++)
            {
                double alpha = coverage[y * size + x];
                if (badge.A != 0)
                {
                    double dx = x + .5 - centerX, dy = y + .5 - centerY;
                    double distance = Math.Sqrt(dx * dx + dy * dy);
                    double fill = Math.Clamp(radius + .5 - distance, 0, 1);
                    if (fill > 0)
                    {
                        PutPixel(pixels, size, x, y, badge, fill);
                        continue;
                    }
                    alpha *= Math.Clamp(distance - radius - .5, 0, 1);
                }
                PutPixel(pixels, size, x, y, ink, alpha * inkScale);
            }

        if (battery is int level)
        {
            Color color = level <= 20 ? Color.IndianRed : level <= 40 ? Color.DarkOrange : Color.LimeGreen;
            int width = (int)Math.Round((size - 4) * Math.Clamp(level, 0, 100) / 100d);
            for (int y = size - 2; y < size; y++)
                for (int x = 2; x < size - 2; x++)
                {
                    bool filled = x - 2 < width;
                    PutPixel(pixels, size, x, y, filled ? color : ink, filled ? 1 : .25);
                }
        }

        return pixels;
    }

    private static void PutPixel(byte[] pixels, int size, int x, int y, Color color, double coverage)
    {
        double opacity = coverage * color.A / 255d;
        int offset = (y * size + x) * 4;
        pixels[offset] = (byte)Math.Round(color.B * opacity);
        pixels[offset + 1] = (byte)Math.Round(color.G * opacity);
        pixels[offset + 2] = (byte)Math.Round(color.R * opacity);
        pixels[offset + 3] = (byte)Math.Round(255 * opacity);
    }
}
