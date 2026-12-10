using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace MimiWire.App;

internal enum TrayBadge { Inactive, Waiting, Active, Warning }

internal static class TrayBrand
{
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    internal static Icon Draw(TrayBadge state, bool light, bool application = false)
    {
        if (application)
        {
            var appIcon = TryLoadAppIcon();
            if (appIcon is not null) return appIcon;
        }

        var foreground = light ? Color.FromArgb(24, 25, 30) : Color.White;
        using var bitmap = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var canvas = Graphics.FromImage(bitmap);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.PixelOffsetMode = PixelOffsetMode.HighQuality;
        canvas.Clear(Color.Transparent);

        // Coordinate space: 120 x 120 scaled into 32 x 32 for sharp 16px/32px monochrome tray silhouette.
        canvas.ScaleTransform(32f / 120f, 32f / 120f);

        int alpha = state == TrayBadge.Inactive ? 168 : 255;
        var ink = Color.FromArgb(alpha, foreground);
        using var bandPen = new Pen(ink, 9.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var micPen = new Pen(ink, 7.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var wavePen = new Pen(ink, 7.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var fill = new SolidBrush(ink);

        // Headband arch shifted slightly left so right-side sound waves have clean breathing room.
        canvas.DrawBeziers(bandPen, new PointF[]
        {
            new(20, 62), new(20, 41), new(34, 27), new(51, 27),
            new(68, 27), new(82, 41), new(82, 62)
        });

        // Rounded cat ears (solid crisp silhouette for 16x16 readability).
        using var leftEar = new GraphicsPath();
        leftEar.AddBezier(24, 42, 20, 29, 21, 18, 26, 15);
        leftEar.AddBezier(26, 15, 31, 13, 39, 18, 45, 27);
        leftEar.CloseFigure();
        canvas.FillPath(fill, leftEar);

        using var rightEar = new GraphicsPath();
        rightEar.AddBezier(78, 42, 82, 29, 81, 18, 76, 15);
        rightEar.AddBezier(76, 15, 71, 13, 63, 18, 57, 27);
        rightEar.CloseFigure();
        canvas.FillPath(fill, rightEar);

        // Rounded ear cups.
        FillRoundedRect(canvas, fill, 10, 56, 20, 32, 9);
        FillRoundedRect(canvas, fill, 72, 56, 20, 32, 9);

        // Curved boom mic arm + capsule tip from right ear cup.
        canvas.DrawBezier(micPen, 80, 86, 76, 98, 66, 103, 55, 103);
        FillRoundedRect(canvas, fill, 46, 98, 16, 10, 5);

        // Right-side sound wave arcs: hidden when disconnected, 1 arc when waiting, 2 lit arcs when active!
        if (state == TrayBadge.Waiting)
        {
            using var waitPen = new Pen(Color.FromArgb(205, foreground), 7.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            canvas.DrawArc(waitPen, 76, 56, 26, 32, -46, 92);
        }
        else if (state == TrayBadge.Active)
        {
            canvas.DrawArc(wavePen, 76, 56, 26, 32, -46, 92);
            canvas.DrawArc(wavePen, 78, 48, 36, 48, -42, 84);
        }
        else if (state == TrayBadge.Warning)
        {
            using var caution = new SolidBrush(light ? Color.FromArgb(180, 96, 0) : Color.FromArgb(255, 214, 10));
            canvas.FillPolygon(caution, new PointF[] { new(102, 76), new(118, 108), new(86, 108) });
            using var detail = new Pen(light ? Color.White : Color.Black, 3.4f) { StartCap = LineCap.Round };
            canvas.DrawLine(detail, 102, 87, 102, 96);
            canvas.DrawLine(detail, 102, 102, 102, 103);
        }

        nint handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    private static Icon? TryLoadAppIcon()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
            {
                using var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted is not null) return (Icon)extracted.Clone();
            }
        }
        catch (Exception) { }
        return null;
    }

    private static void FillRoundedRect(Graphics canvas, Brush brush, float x, float y, float w, float h, float r)
    {
        float d = r * 2f;
        using var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        canvas.FillPath(brush, path);
    }
}
