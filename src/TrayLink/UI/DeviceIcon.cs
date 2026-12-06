using System.Windows;
using System.Windows.Media;
using TrayLink.Core.Models;
using TrayLink.Tray;

namespace TrayLink.UI;

internal static class DeviceIcon
{
    public static Brush Badge(ConnectionType connection)
    {
        var color = DynamicIconRenderer.BadgeColor(connection);
        return new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
    }

    public static Geometry Shape(DeviceKind kind)
    {
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            Point? previous = null;
            foreach (var line in DynamicIconRenderer.Outlines[kind])
            {
                var start = new Point(line.X1, line.Y1);
                var end = new Point(line.X2, line.Y2);
                if (previous != start) path.BeginFigure(start, isFilled: false, isClosed: false);
                path.LineTo(end, isStroked: true, isSmoothJoin: true);
                previous = end;
            }
        }
        shape.Freeze();
        return shape;
    }
}
