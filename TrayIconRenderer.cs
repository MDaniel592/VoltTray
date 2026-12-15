using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace VoltTray;

public enum TrayIconStyle
{
    RivaTuner,
    Overlay,
    DualBars,
    DualRing,
}

public static class TrayIconRenderer
{
    public static (Icon Icon, IntPtr Handle) Render(IReadOnlyList<BatteryDevice> devices, TrayIconStyle style)
    {
        int size = Math.Max(32, SystemInformation.SmallIconSize.Width * 2);
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            switch (style)
            {
                case TrayIconStyle.Overlay:
                    DrawOverlay(g, size, devices);
                    break;
                case TrayIconStyle.DualBars:
                    DrawDualBars(g, size, devices);
                    break;
                case TrayIconStyle.DualRing:
                    DrawDualRing(g, size, devices);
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
            return "VoltTray — Sin dispositivos";

        var parts = new List<string>(devices.Count);
        foreach (var d in devices)
        {
            string shortName = d.Name
                .Replace("Wireless Gaming Headset", "", StringComparison.OrdinalIgnoreCase)
                .Replace("Wireless", "", StringComparison.OrdinalIgnoreCase)
                .Trim();
            if (string.IsNullOrEmpty(shortName)) shortName = d.Name;

            if (d.IsActive && d.Level.HasValue)
                parts.Add($"{shortName}: {d.Level.Value}%{(d.IsCharging ? " ⚡" : "")}");
            else if (d.Status == DeviceStatus.Connected)
                parts.Add($"{shortName}: Conectado");
            else
                parts.Add($"{shortName}: Off");
        }

        string text = string.Join(" | ", parts);
        return text.Length > 63 ? text[..62] + "…" : text;
    }

    private static Color LevelColor(BatteryDevice? dev)
    {
        if (dev is null || !dev.IsActive || !dev.Level.HasValue)
            return Color.FromArgb(148, 163, 184);
        if (dev.IsCharging)
            return Color.FromArgb(56, 189, 248);
        if (dev.Level.Value <= 15)
            return Color.FromArgb(255, 68, 68);
        if (dev.Level.Value <= 40)
            return Color.FromArgb(255, 165, 26);
        return Color.FromArgb(34, 229, 104);
    }

    private static BatteryDevice? GetLowestActive(IReadOnlyList<BatteryDevice> devices) =>
        devices
            .Where(d => d.IsActive && d.Level.HasValue)
            .OrderBy(d => d.Level!.Value)
            .FirstOrDefault();

    /// <summary>
    /// Borderless RivaTuner-style OSD icon:
    /// Transparent background, crisp tiny device glyph on top, bold luminous colored number,
    /// and a razor-thin battery bar underline at the bottom.
    /// </summary>
    private static void DrawRivaTuner(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color accent = LevelColor(lowest);

        if (lowest is null || !lowest.Level.HasValue)
        {
            DrawOutlinedText(g, "–", size * 0.64f, new RectangleF(0, 0, size, size), Color.FromArgb(160, 168, 180));
            return;
        }

        // Top: subtle crisp miniature device icon (with dark drop shadow for light/dark taskbars)
        var glyphShadow = new RectangleF(size * 0.22f + 1f, size * 0.03f + 1f, size * 0.56f, size * 0.30f);
        var glyphRect = new RectangleF(size * 0.22f, size * 0.03f, size * 0.56f, size * 0.30f);
        DrawMiniGlyph(g, glyphShadow, lowest.Kind, Color.FromArgb(140, 0, 0, 0));
        DrawMiniGlyph(g, glyphRect, lowest.Kind, Color.FromArgb(235, 245, 255));

        // Middle: bold RivaTuner-style numeric percentage
        string text = lowest.Level.Value.ToString();
        float fontPx = size * (text.Length >= 3 ? 0.44f : 0.54f);
        var textRect = new RectangleF(-1f, size * 0.30f, size + 2f, size * 0.56f);
        DrawOutlinedText(g, text, fontPx, textRect, accent);

        // Bottom: sleek 3px battery bar underline
        float barH = Math.Max(2.5f, size * 0.09f);
        float barY = size - barH - 1f;
        float barW = size - 4f;
        var trackRect = new RectangleF(2f, barY, barW, barH);
        using (var trPath = RoundedRect(trackRect, barH / 2f))
        using (var trBr = new SolidBrush(Color.FromArgb(110, 20, 24, 30)))
            g.FillPath(trBr, trPath);

        float fillW = Math.Max(barH, barW * (Math.Clamp(lowest.Level.Value, 5, 100) / 100f));
        var fillRect = new RectangleF(2f, barY, fillW, barH);
        using (var flPath = RoundedRect(fillRect, barH / 2f))
        using (var flBr = new SolidBrush(accent))
            g.FillPath(flBr, flPath);
    }

    /// <summary>
    /// Borderless silhouette + bold percentage overlaid on top (transparent background).
    /// </summary>
    private static void DrawOverlay(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var lowest = GetLowestActive(devices);
        Color accent = LevelColor(lowest);

        if (lowest is null || !lowest.Level.HasValue)
        {
            DrawMiniGlyph(g, new RectangleF(size * 0.08f, size * 0.08f, size * 0.84f, size * 0.84f), DeviceKind.Headset, Color.FromArgb(130, 140, 155));
            return;
        }

        // Full-size silhouette softly tinted in accent color
        var silhouetteColor = Color.FromArgb(190, accent.R, accent.G, accent.B);
        var fullRect = new RectangleF(size * 0.05f, size * 0.04f, size * 0.90f, size * 0.72f);
        DrawMiniGlyph(g, fullRect, lowest.Kind, silhouetteColor);

        // Bold white number stamped across the lower/center with crisp dark halo
        string text = lowest.Level.Value.ToString();
        float fontPx = size * (text.Length >= 3 ? 0.44f : 0.56f);
        var textRect = new RectangleF(-1f, size * 0.36f, size + 2f, size * 0.62f);
        DrawOutlinedText(g, text, fontPx, textRect, Color.White, haloWidth: Math.Max(2.5f, size * 0.09f));
    }

    private static void DrawOutlinedText(Graphics g, string text, float fontPx, RectangleF rect, Color fillColor, float haloWidth = 0f)
    {
        using var family = new FontFamily("Segoe UI");
        using var path = new GraphicsPath();
        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };
        path.AddString(text, family, (int)FontStyle.Bold, fontPx, rect, fmt);

        float stroke = haloWidth > 0 ? haloWidth : Math.Max(1.8f, fontPx * 0.12f);
        using var outlinePen = new Pen(Color.FromArgb(200, 10, 12, 16), stroke) { LineJoin = LineJoin.Round };
        g.DrawPath(outlinePen, path);

        using var br = new SolidBrush(fillColor);
        g.FillPath(br, path);
    }

    private static void DrawMiniGlyph(Graphics g, RectangleF rect, DeviceKind kind, Color color)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float w = rect.Width;
        float h = rect.Height;
        float stroke = Math.Max(1.8f, h * 0.16f);

        using var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);

        switch (kind)
        {
            case DeviceKind.Headset:
                g.DrawArc(pen, cx - w * 0.34f, rect.Top + h * 0.08f, w * 0.68f, h * 0.78f, 180, 180);
                float ew = w * 0.18f, eh = h * 0.46f, ey = rect.Top + h * 0.44f;
                using (var lp = RoundedRect(new RectangleF(cx - w * 0.39f, ey, ew, eh), ew * 0.4f))
                    g.FillPath(brush, lp);
                using (var rp = RoundedRect(new RectangleF(cx + w * 0.21f, ey, ew, eh), ew * 0.4f))
                    g.FillPath(brush, rp);
                break;

            case DeviceKind.Earbuds:
                float br = h * 0.23f, sw = w * 0.12f, sh = h * 0.48f;
                g.FillEllipse(brush, cx - w * 0.20f - br, rect.Top + h * 0.32f - br * 0.88f, br * 2, br * 1.76f);
                using (var ls = RoundedRect(new RectangleF(cx - w * 0.22f, rect.Top + h * 0.42f, sw, sh), sw * 0.4f))
                    g.FillPath(brush, ls);
                g.FillEllipse(brush, cx + w * 0.20f - br, rect.Top + h * 0.32f - br * 0.88f, br * 2, br * 1.76f);
                using (var rs = RoundedRect(new RectangleF(cx + w * 0.10f, rect.Top + h * 0.42f, sw, sh), sw * 0.4f))
                    g.FillPath(brush, rs);
                break;

            case DeviceKind.Speaker:
                using (var cone = new GraphicsPath())
                {
                    cone.AddPolygon([
                        new PointF(cx - w * 0.36f, cy - h * 0.20f),
                        new PointF(cx - w * 0.16f, cy - h * 0.20f),
                        new PointF(cx + w * 0.06f, cy - h * 0.42f),
                        new PointF(cx + w * 0.06f, cy + h * 0.42f),
                        new PointF(cx - w * 0.16f, cy + h * 0.20f),
                        new PointF(cx - w * 0.36f, cy + h * 0.20f),
                    ]);
                    g.FillPath(brush, cone);
                }
                g.DrawArc(pen, cx + w * 0.02f, cy - h * 0.30f, w * 0.24f, h * 0.60f, -55, 110);
                g.DrawArc(pen, cx + w * 0.12f, cy - h * 0.42f, w * 0.28f, h * 0.84f, -55, 110);
                break;

            case DeviceKind.Gamepad:
                using (var gp = new GraphicsPath())
                {
                    float x0 = cx - w * 0.40f, x1 = cx + w * 0.40f;
                    float y0 = rect.Top + h * 0.16f, y1 = rect.Bottom - h * 0.08f;
                    gp.AddLine(cx - w * 0.24f, y0, cx + w * 0.24f, y0);
                    gp.AddBezier(cx + w * 0.24f, y0, x1, y0, x1 + w * 0.04f, y1, cx + w * 0.24f, y1);
                    gp.AddLine(cx + w * 0.24f, y1, cx + w * 0.14f, cy + h * 0.14f);
                    gp.AddLine(cx + w * 0.14f, cy + h * 0.14f, cx - w * 0.14f, cy + h * 0.14f);
                    gp.AddLine(cx - w * 0.14f, cy + h * 0.14f, cx - w * 0.24f, y1);
                    gp.AddBezier(cx - w * 0.24f, y1, x0 - w * 0.04f, y1, x0, y0, cx - w * 0.24f, y0);
                    gp.CloseFigure();
                    g.FillPath(brush, gp);
                }
                break;

            default:
                var body = new RectangleF(cx - w * 0.34f, cy - h * 0.26f, w * 0.62f, h * 0.52f);
                using (var bp = RoundedRect(body, 2f))
                    g.DrawPath(pen, bp);
                g.FillRectangle(brush, body.Right + 1.5f, cy - h * 0.12f, w * 0.10f, h * 0.24f);
                break;
        }
    }

    private static (BatteryDevice? First, BatteryDevice? Second) PickPair(IReadOnlyList<BatteryDevice> devices)
    {
        var active = devices.Where(d => d.IsActive).ToList();
        if (active.Count >= 2) return (active[0], active[1]);
        if (active.Count == 1) return (active[0], devices.FirstOrDefault(d => d.Id != active[0].Id));
        if (devices.Count >= 2) return (devices[0], devices[1]);
        if (devices.Count == 1) return (devices[0], null);
        return (null, null);
    }

    private static void DrawDualBars(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var (d1, d2) = PickPair(devices);
        float padX = size * 0.16f, gap = size * 0.16f;
        float barW = (size - 2 * padX - gap) / 2f;
        float topY = size * 0.14f, botY = size * 0.88f, barH = botY - topY;
        float rad = barW * 0.28f;

        foreach (var (x, dev) in new[] { (padX, d1), (padX + barW + gap, d2) })
        {
            var track = new RectangleF(x, topY, barW, barH);
            using var trackPath = RoundedRect(track, rad);
            using (var trBr = new SolidBrush(Color.FromArgb(140, 30, 35, 44)))
                g.FillPath(trBr, trackPath);
            using (var trPen = new Pen(Color.FromArgb(160, 120, 130, 148), 1.2f))
                g.DrawPath(trPen, trackPath);

            if (dev is not null && dev.IsActive && dev.Level.HasValue)
            {
                float pct = Math.Clamp(dev.Level.Value / 100f, 0.08f, 1f);
                float fh = barH * pct;
                var state = g.Save();
                g.SetClip(trackPath);
                using var flBr = new SolidBrush(LevelColor(dev));
                g.FillRectangle(flBr, x, botY - fh, barW, fh);
                g.Restore(state);
            }
        }
    }

    private static void DrawDualRing(Graphics g, int size, IReadOnlyList<BatteryDevice> devices)
    {
        var (d1, d2) = PickPair(devices);
        foreach (var (inset, width, dev) in new[] { (size * 0.10f, size * 0.12f, d1), (size * 0.29f, size * 0.12f, d2) })
        {
            var r = new RectangleF(inset, inset, size - 2 * inset, size - 2 * inset);
            using (var trPen = new Pen(Color.FromArgb(90, 120, 130, 148), width))
                g.DrawEllipse(trPen, r);

            if (dev is not null && dev.IsActive && dev.Level.HasValue)
            {
                float sweep = Math.Clamp(dev.Level.Value, 8, 100) / 100f * 360f;
                using var arcPen = new Pen(LevelColor(dev), width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(arcPen, r, -90f, sweep);
            }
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
