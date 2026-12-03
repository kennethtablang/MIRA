using System.Globalization;
using Microsoft.Maui.Graphics;

namespace Mira.Mobile.Hud;

/// <summary>Rectangle with its top-left and bottom-right corners cut off: the HUD panel outline.</summary>
public sealed class ChamferShape : IShape
{
    public double Cut { get; set; } = 14;

    public PathF PathForBounds(Rect bounds)
    {
        var c = (float)Math.Min(Cut, Math.Min(bounds.Width, bounds.Height) / 3);
        float l = (float)bounds.Left, t = (float)bounds.Top, r = (float)bounds.Right, b = (float)bounds.Bottom;
        var path = new PathF();
        path.MoveTo(l + c, t);
        path.LineTo(r, t);
        path.LineTo(r, b - c);
        path.LineTo(r - c, b);
        path.LineTo(l, b);
        path.LineTo(l, t + c);
        path.Close();
        return path;
    }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value.ToString(value >= 100 || unit == 0 ? "0" : "0.0", CultureInfo.CurrentCulture)} {units[unit]}";
    }

    public static string Ago(DateTime? utc)
    {
        if (utc is not { } t)
        {
            return "never";
        }

        var span = DateTime.UtcNow - t.ToUniversalTime();
        return span.TotalSeconds < 45 ? "just now"
            : span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes} min ago"
            : span.TotalHours < 24 ? $"{(int)span.TotalHours} h ago"
            : span.TotalDays < 7 ? $"{(int)span.TotalDays} d ago"
            : t.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }
}
