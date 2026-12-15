using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace VoltTray;

public enum TrayIconStyle
{
    RivaTuner,
    SolidBadge,
    DeviceIcon,
}

public static class TrayIconRenderer
{
    public static (Icon Icon, IntPtr Handle) Render(IReadOnlyList<BatteryDevice> devices, TrayIconStyle style)
    {
        // Render at the EXACT native tray icon pixel size (16x16 at 100% DPI, 20x20 at 125%, 24x24 at 150%)
        // so Windows does NOT blur it with downscaling.
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            switch (style)
            {
                case TrayIconStyle.SolidBadge:
                    DrawSolidBadge(g, size, devices);
                    break;
                case TrayIconStyle.DeviceIcon:
                    DrawDeviceIconOnly(g, size, devices);
                    break;
                default:
                    DrawRivaTuner(g, size, devices);
                    break;
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        return (Icon.FromHandle(hIcon), hIcon);
    }

    public static string BuildTooltip(IReadOnlyList<BatteryDevice> devices)
    {
        if (devices.Count == 0)
            return "VoltTray — Sin dispositivos activos";

        var parts = new List<string>(devices.Count);
        foreach (var d in devices)
        {
            string shortName = d.Name
                .Replace("Wireless Gaming Headset", "", StringComparison.OrdinalIgnoreCase)
                .Replace("Wireless", "", StringComparison.OrdinalIgnoreCase)
                .Trim();
            if (string.IsNullOrEmpty(shortName)) shortName = d.Name;

            parts.Add(d.IsActive && d.Level.HasValue
                ? $"{shortName}: {d.Level.Value}%{(d.IsCharging ? " ⚡" : "")}"
                : $"{shortName}: Off");
        }

        string text = string.Join(" | ", parts);
        return text.Length > 63 ? text[..62] + "…" : text;
    }

    private static BatteryDevice? GetLowestActive(IReadOnlyList<BatteryDevice> devices) =>
        devices
            .Where(d => d.IsActive && d.Level.HasValue)
            .OrderBy(d => d.Level!.Value)
            .FirstOrDefault();

    private static Color BrightColor(BatteryDevice? dev)
    {
        if (dev is null || !dev.IsActive || !dev.Level.HasValue)
            return Color.FromArgb(165, 175, 190);
        if (dev.IsCharging)
            return Color.FromArgb(56, 189, 248); // Sky blue
        if (dev.Level.Value <= 15)
            return Color.FromArgb(255, 72, 72);  // Red
        if (dev.Level.Value <= 40)
            return Color.FromArgb(255, 170, 28); // Orange
        return Color.FromArgb(46, 232, 114);     // Green
    }

    private static Color BadgeBgColor(BatteryDevice? dev)
    {
        if (dev is null || !dev.IsActive || !dev.Level.HasValue)
            return Color.FromArgb(110, 110, 110);
        if (dev.IsCharging)
            return Color.FromArgb(0, 112, 192);
        if (dev.Level.Value <= 15)
            return Color.FromArgb(196, 43, 28);
        if (dev.Level.Value <= 40)
            return Color.FromArgb(202, 130, 0);
        return Color.FromArgb(16, 124, 16);
    }

    /// <summary>
    /// RivaTuner-style crisp native 16x16 OSD:
    /// Transparent background, BIG bold colored digits filling the full icon,
    /// subtle 1px dark shadow for legibility, and a crisp 2px battery bar at the bottom.
    /// </summary>
    private static void DrawRivaTuner(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color fg = BrightColor(lowest);
        string text = lowest?.Level?.ToString() ?? "–";

        float fontPx = FitFontSize(g, text, size + 1, size * 0.84f);
        using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };

        var textRect = new RectangleF(0, -1, size, size - 2);
        // Subtle 1px dark shadow for crisp contrast on any taskbar
        using (var shadowBr = new SolidBrush(Color.FromArgb(190, 0, 0, 0)))
            g.DrawString(text, font, shadowBr, new RectangleF(1, 0, size, size - 2), fmt);
        using (var fgBr = new SolidBrush(fg))
            g.DrawString(text, font, fgBr, textRect, fmt);

        // Clean 2px battery progress line at the very bottom
        if (lowest?.Level is int lv)
        {
            int barH = Math.Max(2, size / 8);
            int barY = size - barH;
            int fillW = Math.Max(2, (int)Math.Round(size * (Math.Clamp(lv, 5, 100) / 100.0)));
            using var trBr = new SolidBrush(Color.FromArgb(95, 0, 0, 0));
            g.FillRectangle(trBr, 0, barY, size, barH);
            using var flBr = new SolidBrush(fg);
            g.FillRectangle(flBr, 0, barY, fillW, barH);
        }
    }

    /// <summary>
    /// High-contrast solid rounded badge with BIG white digits (exact readability of xboxbatterylevelwindows).
    /// </summary>
    private static void DrawSolidBadge(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color bg = BadgeBgColor(lowest);

        using (var path = RoundedRect(new RectangleF(0, 0, size - 1, size - 1), size / 4f))
        using (var brush = new SolidBrush(bg))
            g.FillPath(brush, path);

        string text = lowest?.Level?.ToString() ?? "–";
        float fontPx = FitFontSize(g, text, size - 1, size * 0.82f);
        using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };
        g.DrawString(text, font, Brushes.White, new RectangleF(0, 0, size, size + 1), fmt);
    }

    /// <summary>
    /// Full-size crisp 16x16 device icon colored by battery level.
    /// </summary>
    private static void DrawDeviceIconOnly(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color c = BrightColor(lowest);
        var kind = lowest?.Kind ?? DeviceKind.Headset;

        float pad = size * 0.08f;
        var rect = new RectangleF(pad, pad, size - 2 * pad, size - 2 * pad);
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float w = rect.Width;
        float h = rect.Height;
        float stroke = Math.Max(1.8f, size * 0.12f);

        using var pen = new Pen(c, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var br = new SolidBrush(c);

        switch (kind)
        {
            case DeviceKind.Headset:
                g.DrawArc(pen, cx - w * 0.40f, rect.Top + h * 0.06f, w * 0.80f, h * 0.80f, 180, 180);
                using (var lp = RoundedRect(new RectangleF(rect.Left, rect.Top + h * 0.46f, w * 0.24f, h * 0.48f), 2f))
                    g.FillPath(br, lp);
                using (var rp = RoundedRect(new RectangleF(rect.Right - w * 0.24f, rect.Top + h * 0.46f, w * 0.24f, h * 0.48f), 2f))
                    g.FillPath(br, rp);
                break;

            case DeviceKind.Gamepad:
                using (var gp = new GraphicsPath())
                {
                    float x0 = rect.Left, x1 = rect.Right;
                    float y0 = rect.Top + h * 0.20f, y1 = rect.Bottom - h * 0.14f;
                    gp.AddLine(cx - w * 0.28f, y0, cx + w * 0.28f, y0);
                    gp.AddBezier(cx + w * 0.28f, y0, x1, y0, x1 + 1, y1, cx + w * 0.28f, y1);
                    gp.AddLine(cx + w * 0.28f, y1, cx + w * 0.14f, cy + h * 0.12f);
                    gp.AddLine(cx + w * 0.14f, cy + h * 0.12f, cx - w * 0.14f, cy + h * 0.12f);
                    gp.AddLine(cx - w * 0.14f, cy + h * 0.12f, cx - w * 0.28f, y1);
                    gp.AddBezier(cx - w * 0.28f, y1, x0 - 1, y1, x0, y0, cx - w * 0.28f, y0);
                    gp.CloseFigure();
                    g.FillPath(br, gp);
                }
                break;

            case DeviceKind.Speaker:
                using (var cone = new GraphicsPath())
                {
                    cone.AddPolygon([
                        new PointF(rect.Left, cy - h * 0.20f),
                        new PointF(cx - w * 0.12f, cy - h * 0.20f),
                        new PointF(cx + w * 0.10f, rect.Top + h * 0.10f),
                        new PointF(cx + w * 0.10f, rect.Bottom - h * 0.10f),
                        new PointF(cx - w * 0.12f, cy + h * 0.20f),
                        new PointF(rect.Left, cy + h * 0.20f),
                    ]);
                    g.FillPath(br, cone);
                }
                g.DrawArc(pen, cx + w * 0.08f, cy - h * 0.34f, w * 0.32f, h * 0.68f, -55, 110);
                break;

            case DeviceKind.Earbuds:
                float r = w * 0.18f;
                g.FillEllipse(br, cx - w * 0.26f - r, rect.Top + h * 0.26f - r, r * 2, r * 2);
                g.FillRectangle(br, cx - w * 0.26f - r * 0.35f, rect.Top + h * 0.36f, r * 0.85f, h * 0.56f);
                g.FillEllipse(br, cx + w * 0.26f - r, rect.Top + h * 0.26f - r, r * 2, r * 2);
                g.FillRectangle(br, cx + w * 0.26f - r * 0.50f, rect.Top + h * 0.36f, r * 0.85f, h * 0.56f);
                break;

            default:
                using (var bp = RoundedRect(new RectangleF(rect.Left, cy - h * 0.28f, w * 0.84f, h * 0.56f), 2f))
                    g.DrawPath(pen, bp);
                g.FillRectangle(br, rect.Right - w * 0.12f, cy - h * 0.12f, w * 0.12f, h * 0.24f);
                break;
        }
    }

    private static float FitFontSize(Graphics g, string text, float maxWidth, float startPx)
    {
        float px = startPx;
        while (px > 7f)
        {
            using var f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
            var m = g.MeasureString(text, f, PointF.Empty, StringFormat.GenericTypographic);
            if (m.Width <= maxWidth)
                return px;
            px -= 0.5f;
        }
        return px;
    }

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);
}
