using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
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
        if (dev.Level.Value < 20)
            return Color.FromArgb(248, 113, 113); // Red
        if (dev.Level.Value < 50)
            return Color.FromArgb(250, 204, 21);  // Yellow
        return Color.FromArgb(74, 222, 128);      // Green
    }

    private static Color BadgeBgColor(BatteryDevice? dev)
    {
        if (dev is null || !dev.IsActive || !dev.Level.HasValue)
            return Color.FromArgb(88, 92, 102);
        if (dev.IsCharging)
            return Color.FromArgb(2, 132, 199);
        if (dev.Level.Value < 20)
            return Color.FromArgb(204, 42, 42);
        if (dev.Level.Value < 50)
            return Color.FromArgb(202, 152, 8);
        return Color.FromArgb(22, 154, 72);
    }

    /// <summary>
    /// Crisp native OSD: pixel-centered bold colored digits with symmetric contrast halo
    /// and a clean rounded battery bar at the bottom.
    /// </summary>
    private static void DrawRivaTuner(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color fg = BrightColor(lowest);
        string text = lowest?.Level?.ToString() ?? "–";

        int barH = Math.Max(2, size / 8);
        int barGap = Math.Max(1, size / 16);
        int textAreaH = lowest?.Level is not null ? size - barH - barGap : size;

        DrawPixelCenteredText(
            g,
            text,
            fg,
            haloColor: Color.FromArgb(160, 0, 0, 0),
            target: new Rectangle(0, 0, size, textAreaH),
            maxWidth: size - 1,
            maxHeight: textAreaH - 1);

        if (lowest?.Level is int lv)
        {
            int barX = 1;
            int barW = size - 2;
            int barY = size - barH;
            float rad = barH / 2f;

            using (var trPath = RoundedRect(new RectangleF(barX, barY, barW, barH), rad))
            using (var trBr = new SolidBrush(Color.FromArgb(115, 0, 0, 0)))
                g.FillPath(trBr, trPath);

            float fillW = Math.Max(barH, barW * (Math.Clamp(lv, 5, 100) / 100f));
            using (var flPath = RoundedRect(new RectangleF(barX, barY, fillW, barH), rad))
            using (var flBr = new SolidBrush(fg))
                g.FillPath(flBr, flPath);
        }
    }

    /// <summary>
    /// High-contrast solid rounded badge with pixel-centered bold white digits.
    /// </summary>
    private static void DrawSolidBadge(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color bg = BadgeBgColor(lowest);

        using (var path = RoundedRect(new RectangleF(0.5f, 0.5f, size - 1f, size - 1f), size * 0.24f))
        using (var brush = new SolidBrush(bg))
            g.FillPath(brush, path);

        string text = lowest?.Level?.ToString() ?? "–";
        DrawPixelCenteredText(
            g,
            text,
            Color.White,
            haloColor: null,
            target: new Rectangle(0, 0, size, size),
            maxWidth: size - 3,
            maxHeight: size - 4);
    }

    /// <summary>
    /// Renders text to a scratch surface, measures its exact non-transparent ink bounding box,
    /// and blits it pixel-perfectly centered inside target (eliminating font ascent/descent drift).
    /// </summary>
    private static void DrawPixelCenteredText(
        Graphics g,
        string text,
        Color fg,
        Color? haloColor,
        Rectangle target,
        int maxWidth,
        int maxHeight)
    {
        int canvas = Math.Max(32, Math.Max(target.Width, target.Height) * 2);
        float fontPx = Math.Max(8f, maxHeight * 1.35f);

        Bitmap? bestBmp = null;
        Rectangle bestBounds = Rectangle.Empty;

        while (fontPx >= 6.5f)
        {
            var probe = new Bitmap(canvas, canvas, PixelFormat.Format32bppArgb);
            using (var pg = Graphics.FromImage(probe))
            {
                pg.SmoothingMode = SmoothingMode.AntiAlias;
                pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                pg.Clear(Color.Transparent);

                using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
                using var fmt = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                };
                using var br = new SolidBrush(fg);
                pg.DrawString(text, font, br, new RectangleF(0, 0, canvas, canvas), fmt);
            }

            var bounds = GetInkBounds(probe);
            if (!bounds.IsEmpty && bounds.Width <= maxWidth && bounds.Height <= maxHeight)
            {
                bestBmp = probe;
                bestBounds = bounds;
                break;
            }

            bestBmp?.Dispose();
            bestBmp = probe;
            bestBounds = bounds;
            fontPx -= 0.5f;
        }

        if (bestBmp is null || bestBounds.IsEmpty)
        {
            bestBmp?.Dispose();
            return;
        }

        using (bestBmp)
        {
            int dstX = target.X + (target.Width - bestBounds.Width) / 2;
            int dstY = target.Y + (target.Height - bestBounds.Height) / 2;

            if (haloColor is Color hc)
            {
                using var haloBmp = TintBitmap(bestBmp, bestBounds, hc);
                // Symmetric 4-way 1px dark halo keeps exact visual center while ensuring taskbar contrast
                g.DrawImageUnscaled(haloBmp, dstX - 1, dstY);
                g.DrawImageUnscaled(haloBmp, dstX + 1, dstY);
                g.DrawImageUnscaled(haloBmp, dstX, dstY - 1);
                g.DrawImageUnscaled(haloBmp, dstX, dstY + 1);
            }

            g.DrawImage(
                bestBmp,
                new Rectangle(dstX, dstY, bestBounds.Width, bestBounds.Height),
                bestBounds,
                GraphicsUnit.Pixel);
        }
    }

    private static Rectangle GetInkBounds(Bitmap bmp)
    {
        int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
        for (int y = 0; y < bmp.Height; y++)
        {
            for (int x = 0; x < bmp.Width; x++)
            {
                if (bmp.GetPixel(x, y).A >= 24)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }
        return maxX < minX ? Rectangle.Empty : Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    private static Bitmap TintBitmap(Bitmap src, Rectangle bounds, Color tint)
    {
        var dst = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < bounds.Height; y++)
        {
            for (int x = 0; x < bounds.Width; x++)
            {
                byte a = src.GetPixel(bounds.X + x, bounds.Y + y).A;
                if (a > 0)
                {
                    int outA = (a * tint.A) / 255;
                    dst.SetPixel(x, y, Color.FromArgb(outA, tint.R, tint.G, tint.B));
                }
            }
        }
        return dst;
    }

    /// <summary>
    /// Full-size crisp centered device icon colored by battery level.
    /// </summary>
    private static void DrawDeviceIconOnly(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color c = BrightColor(lowest);
        var kind = lowest?.Kind ?? DeviceKind.Headset;

        float pad = size * 0.10f;
        var rect = new RectangleF(pad, pad, size - 2 * pad, size - 2 * pad);
        float cx = size / 2f;
        float cy = size / 2f;
        float w = rect.Width;
        float h = rect.Height;
        float stroke = Math.Max(1.6f, size * 0.11f);

        using var pen = new Pen(c, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var br = new SolidBrush(c);

        switch (kind)
        {
            case DeviceKind.Headset:
                g.DrawArc(pen, cx - w * 0.38f, rect.Top + h * 0.08f, w * 0.76f, h * 0.76f, 180, 180);
                using (var lp = RoundedRect(new RectangleF(cx - w * 0.46f, rect.Top + h * 0.46f, w * 0.24f, h * 0.46f), 2f))
                    g.FillPath(br, lp);
                using (var rp = RoundedRect(new RectangleF(cx + w * 0.22f, rect.Top + h * 0.46f, w * 0.24f, h * 0.46f), 2f))
                    g.FillPath(br, rp);
                break;

            case DeviceKind.Gamepad:
                using (var gp = new GraphicsPath())
                {
                    float x0 = rect.Left, x1 = rect.Right;
                    float y0 = rect.Top + h * 0.18f, y1 = rect.Bottom - h * 0.18f;
                    gp.AddLine(cx - w * 0.26f, y0, cx + w * 0.26f, y0);
                    gp.AddBezier(cx + w * 0.26f, y0, x1, y0, x1 + 0.5f, y1, cx + w * 0.26f, y1);
                    gp.AddLine(cx + w * 0.26f, y1, cx + w * 0.14f, cy + h * 0.10f);
                    gp.AddLine(cx + w * 0.14f, cy + h * 0.10f, cx - w * 0.14f, cy + h * 0.10f);
                    gp.AddLine(cx - w * 0.14f, cy + h * 0.10f, cx - w * 0.26f, y1);
                    gp.AddBezier(cx - w * 0.26f, y1, x0 - 0.5f, y1, x0, y0, cx - w * 0.26f, y0);
                    gp.CloseFigure();
                    g.FillPath(br, gp);
                }
                break;

            case DeviceKind.Speaker:
                using (var cone = new GraphicsPath())
                {
                    cone.AddPolygon([
                        new PointF(rect.Left + w * 0.04f, cy - h * 0.18f),
                        new PointF(cx - w * 0.12f, cy - h * 0.18f),
                        new PointF(cx + w * 0.10f, rect.Top + h * 0.12f),
                        new PointF(cx + w * 0.10f, rect.Bottom - h * 0.12f),
                        new PointF(cx - w * 0.12f, cy + h * 0.18f),
                        new PointF(rect.Left + w * 0.04f, cy + h * 0.18f),
                    ]);
                    g.FillPath(br, cone);
                }
                g.DrawArc(pen, cx + w * 0.10f, cy - h * 0.30f, w * 0.28f, h * 0.60f, -55, 110);
                break;

            case DeviceKind.Earbuds:
                float r = w * 0.17f;
                g.FillEllipse(br, cx - w * 0.25f - r, rect.Top + h * 0.24f - r, r * 2, r * 2);
                g.FillRectangle(br, cx - w * 0.25f - r * 0.35f, rect.Top + h * 0.34f, r * 0.80f, h * 0.56f);
                g.FillEllipse(br, cx + w * 0.25f - r, rect.Top + h * 0.24f - r, r * 2, r * 2);
                g.FillRectangle(br, cx + w * 0.25f - r * 0.45f, rect.Top + h * 0.34f, r * 0.80f, h * 0.56f);
                break;

            case DeviceKind.Mouse:
                using (var mp = RoundedRect(new RectangleF(cx - w * 0.30f, cy - h * 0.46f, w * 0.60f, h * 0.92f), w * 0.30f))
                    g.DrawPath(pen, mp);
                g.DrawLine(pen, cx, cy - h * 0.26f, cx, cy - h * 0.06f);
                break;

            default:
                using (var bp = RoundedRect(new RectangleF(rect.Left + w * 0.04f, cy - h * 0.28f, w * 0.78f, h * 0.56f), 2f))
                    g.DrawPath(pen, bp);
                g.FillRectangle(br, rect.Right - w * 0.14f, cy - h * 0.12f, w * 0.12f, h * 0.24f);
                break;
        }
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
