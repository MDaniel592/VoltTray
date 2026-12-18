using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace VoltTray;

public sealed class FlyoutForm : Form
{
    public event Action? HardwareChanged;
    public event Action<Point>? PositionSaved;

    private List<BatteryDevice> _devices = [];
    private bool _lightTheme;
    private bool _hasCustomPosition;
    private Point _savedPosition;
    private bool _hoverClose;
    private RectangleF _closeRect;

    private const int PanelWidth = 316;
    private const int PadX = 18;
    private const int PadY = 8;
    private const int CompactRowHeight = 62;
    private const int DetailedRowHeight = 76;

    public FlyoutForm(Point? savedPosition = null, bool alwaysOnTop = true)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = alwaysOnTop;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        Width = PanelWidth;
        Height = 76;

        if (savedPosition is Point sp)
        {
            _hasCustomPosition = true;
            _savedPosition = sp;
        }

        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
                Hide();
        };
        MouseDown += OnDragMouseDown;
        MouseMove += OnHoverMouseMove;
        MouseLeave += (_, _) =>
        {
            if (_hoverClose)
            {
                _hoverClose = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        };
    }

    private void OnHoverMouseMove(object? sender, MouseEventArgs e)
    {
        bool over = _closeRect.Contains(e.X, e.Y);
        if (over != _hoverClose)
        {
            _hoverClose = over;
            Cursor = over ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    private void OnDragMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_closeRect.Contains(e.X, e.Y))
        {
            _hoverClose = false;
            Cursor = Cursors.Default;
            Hide();
            return;
        }

        ReleaseCapture();
        SendMessage(Handle, 0x00A1 /* WM_NCLBUTTONDOWN */, 0x0002 /* HTCAPTION */, 0);

        _hasCustomPosition = true;
        _savedPosition = Location;
        PositionSaved?.Invoke(Location);
    }

    public void ResetPosition()
    {
        _hasCustomPosition = false;
        PositionAboveTray();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_DEVICECHANGE = 0x0219;
        if (m.Msg == WM_DEVICECHANGE)
            HardwareChanged?.Invoke();
        base.WndProc(ref m);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDwmStyling();
    }

    private void ApplyDwmStyling()
    {
        try
        {
            int cornerPref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33, ref cornerPref, sizeof(int));
            int darkMode = _lightTheme ? 0 : 1;
            DwmSetWindowAttribute(Handle, 20, ref darkMode, sizeof(int));
        }
        catch { /* Pre-Windows 11 */ }
    }

    private static bool IsWindowsLightTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (k?.GetValue("AppsUseLightTheme") is int v)
                return v != 0;
        }
        catch { }
        return false;
    }

    public void UpdateDevices(List<BatteryDevice> devices)
    {
        _devices = devices;
        _lightTheme = IsWindowsLightTheme();
        ApplyDwmStyling();
        RecalculateLayout();
        Invalidate();
    }

    public void ToggleVisible()
    {
        if (Visible)
        {
            Hide();
            return;
        }
        _lightTheme = IsWindowsLightTheme();
        ApplyDwmStyling();
        RecalculateLayout();
        ApplyWindowPosition();
        Show();
        SetForegroundWindow(Handle);
        Activate();
    }

    private static string? GetRowStatusText(BatteryDevice dev) => dev.Status switch
    {
        DeviceStatus.Off => "Apagado o en reposo",
        DeviceStatus.Charging => "Cargando",
        DeviceStatus.Full => "Carga completa",
        DeviceStatus.Connected when !dev.Level.HasValue => "Sin sensor de batería",
        DeviceStatus.Connected => dev.EstimateText,
        _ => null,
    };

    private static int GetRowHeight(BatteryDevice dev) =>
        GetRowStatusText(dev) is null ? CompactRowHeight : DetailedRowHeight;

    private void RecalculateLayout()
    {
        int totalH = _devices.Count == 0
            ? 68
            : PadY * 2 + _devices.Sum(GetRowHeight);

        Size = new Size(PanelWidth, totalH);
        _closeRect = new RectangleF(PanelWidth - 22f, 5f, 17f, 17f);
        if (Visible && !_hasCustomPosition)
            PositionAboveTray();
    }

    private void ApplyWindowPosition()
    {
        if (_hasCustomPosition)
        {
            Location = ClampToVisibleScreen(_savedPosition);
        }
        else
        {
            PositionAboveTray();
        }
    }

    private Point ClampToVisibleScreen(Point pt)
    {
        var wa = Screen.FromPoint(pt).WorkingArea;
        int x = Math.Clamp(pt.X, wa.Left, Math.Max(wa.Left, wa.Right - Width));
        int y = Math.Clamp(pt.Y, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
        return new Point(x, y);
    }

    private void PositionAboveTray()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int x = wa.Right - Width - 12;
        int y = wa.Bottom - Height - 12;
        Location = new Point(x, y);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        Color bg = _lightTheme ? Color.FromArgb(250, 250, 252) : Color.FromArgb(24, 25, 29);
        Color border = _lightTheme ? Color.FromArgb(220, 222, 228) : Color.FromArgb(48, 51, 59);
        Color divider = _lightTheme ? Color.FromArgb(232, 234, 240) : Color.FromArgb(40, 43, 50);
        Color fg = _lightTheme ? Color.FromArgb(24, 25, 29) : Color.FromArgb(242, 244, 248);
        Color sub = _lightTheme ? Color.FromArgb(115, 118, 128) : Color.FromArgb(128, 133, 145);
        Color iconActive = _lightTheme ? Color.FromArgb(52, 56, 66) : Color.FromArgb(218, 222, 230);
        Color iconMuted = _lightTheme ? Color.FromArgb(150, 154, 164) : Color.FromArgb(148, 152, 162);
        Color track = _lightTheme ? Color.FromArgb(224, 226, 232) : Color.FromArgb(58, 61, 69);

        g.Clear(bg);
        using (var bPen = new Pen(border, 1f))
            g.DrawRectangle(bPen, 0.5f, 0.5f, Width - 1f, Height - 1f);

        // Subtle close 'x' in top-right corner
        Color closeColor = _hoverClose
            ? (_lightTheme ? Color.FromArgb(190, 24, 25, 29) : Color.FromArgb(215, 242, 244, 248))
            : (_lightTheme ? Color.FromArgb(70, 24, 25, 29) : Color.FromArgb(72, 220, 224, 232));
        using (var xPen = new Pen(closeColor, 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            float cx = _closeRect.X + _closeRect.Width / 2f;
            float cy = _closeRect.Y + _closeRect.Height / 2f;
            const float half = 3.2f;
            g.DrawLine(xPen, cx - half, cy - half, cx + half, cy + half);
            g.DrawLine(xPen, cx + half, cy - half, cx - half, cy + half);
        }

        if (_devices.Count == 0)
        {
            using var emptyFont = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            using var subBr = new SolidBrush(sub);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("Sin dispositivos inalámbricos activos", emptyFont, subBr, new RectangleF(PadX, 0, Width - PadX * 2, Height), fmt);
            return;
        }

        float y = PadY;
        using var divPen = new Pen(divider, 1f);

        for (int i = 0; i < _devices.Count; i++)
        {
            var dev = _devices[i];
            int rowH = GetRowHeight(dev);
            DrawDeviceRow(g, new RectangleF(0, y, Width, rowH), dev, fg, sub, dev.IsActive ? iconActive : iconMuted, track);
            y += rowH;

            if (i < _devices.Count - 1)
                g.DrawLine(divPen, PadX, y, Width - PadX, y);
        }
    }

    private Color GetLevelColor(BatteryDevice dev)
    {
        if (!dev.IsActive || !dev.Level.HasValue)
            return _lightTheme ? Color.FromArgb(145, 150, 160) : Color.FromArgb(110, 115, 126);
        if (dev.IsCharging)
            return _lightTheme ? Color.FromArgb(2, 132, 199) : Color.FromArgb(56, 189, 248);
        if (dev.Level.Value < 20)
            return _lightTheme ? Color.FromArgb(220, 38, 38) : Color.FromArgb(248, 113, 113);
        if (dev.Level.Value < 50)
            return _lightTheme ? Color.FromArgb(202, 138, 4) : Color.FromArgb(250, 204, 21);
        return _lightTheme ? Color.FromArgb(22, 163, 74) : Color.FromArgb(74, 222, 128);
    }

    private void DrawDeviceRow(
        Graphics g,
        RectangleF row,
        BatteryDevice dev,
        Color fg,
        Color sub,
        Color iconColor,
        Color track)
    {
        string? statusText = GetRowStatusText(dev);
        Color accent = GetLevelColor(dev);

        // Left icon (vertically centered)
        float iconSize = 22f;
        float iconY = row.Y + (row.Height - iconSize) / 2f;
        DrawDeviceIcon(g, new RectangleF(PadX, iconY, iconSize, iconSize), dev.Kind, iconColor);

        // Right percentage or dash (vertically centered)
        float rightColX = Width - PadX;
        float pctColWidth = 68f;
        if (dev.IsActive && dev.Level is int level)
        {
            string pctText = dev.IsCharging ? $"⚡{level}%" : $"{level}%";
            using var pctFont = new Font("Segoe UI Semibold", 14.5f, FontStyle.Regular, GraphicsUnit.Point);
            using var pctBr = new SolidBrush(accent);
            using var pctFmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            g.DrawString(pctText, pctFont, pctBr, new RectangleF(rightColX - pctColWidth - 8, row.Y, pctColWidth + 8, row.Height), pctFmt);
        }
        else
        {
            float cy = row.Y + row.Height / 2f;
            using var dashPen = new Pen(accent, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(dashPen, rightColX - 20f, cy, rightColX - 2f, cy);
        }

        // Center column: name + pill bar (+ optional status text)
        float textX = PadX + iconSize + 14f;
        float barW = Width - textX - pctColWidth - PadX - 8f;
        float blockH = statusText is null ? 32f : 48f;
        float topY = row.Y + (row.Height - blockH) / 2f;

        using (var nameFont = new Font("Segoe UI Semibold", 10.5f, FontStyle.Regular, GraphicsUnit.Point))
        using (var fgBr = new SolidBrush(fg))
        using (var trimFmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            g.DrawString(dev.Name, nameFont, fgBr, new RectangleF(textX, topY, barW, 20f), trimFmt);

        // Progress bar
        var barRect = new RectangleF(textX, topY + 25f, barW, 6f);
        using (var barPath = TrayIconRenderer.RoundedRect(barRect, 3f))
        using (var trBr = new SolidBrush(track))
            g.FillPath(trBr, barPath);

        if (dev.IsActive && dev.Level is int lv && lv > 0)
        {
            float fw = Math.Max(6f, barRect.Width * (lv / 100f));
            using var flPath = TrayIconRenderer.RoundedRect(new RectangleF(barRect.X, barRect.Y, fw, barRect.Height), 3f);
            using var flBr = new SolidBrush(accent);
            g.FillPath(flBr, flPath);
        }

        // Optional status line (Off / Charging / Full)
        if (statusText is not null)
        {
            using var subFont = new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
            using var subBr = new SolidBrush(dev.IsCharging ? accent : sub);
            using var trimFmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(statusText, subFont, subBr, new RectangleF(textX, topY + 34f, barW, 16f), trimFmt);
        }
    }

    private static void DrawDeviceIcon(Graphics g, RectangleF r, DeviceKind kind, Color color)
    {
        using var pen = new Pen(color, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var br = new SolidBrush(color);

        float x = r.X, y = r.Y;
        switch (kind)
        {
            case DeviceKind.Headset:
                g.DrawArc(pen, x + 2.5f, y + 2.35f, 17, 17, 180, 180);
                using (var l = TrayIconRenderer.RoundedRect(new RectangleF(x + 1.5f, y + 10.85f, 4.2f, 8.8f), 1.8f))
                    g.DrawPath(pen, l);
                using (var rt = TrayIconRenderer.RoundedRect(new RectangleF(x + 16.3f, y + 10.85f, 4.2f, 8.8f), 1.8f))
                    g.DrawPath(pen, rt);
                break;

            case DeviceKind.Earbuds:
                g.DrawEllipse(pen, x + 3f, y + 3f, 5.5f, 5.5f);
                using (var ls = TrayIconRenderer.RoundedRect(new RectangleF(x + 5.2f, y + 8.5f, 2.3f, 9.5f), 1.1f))
                    g.DrawPath(pen, ls);
                g.DrawEllipse(pen, x + 13.5f, y + 3f, 5.5f, 5.5f);
                using (var rs = TrayIconRenderer.RoundedRect(new RectangleF(x + 14.5f, y + 8.5f, 2.3f, 9.5f), 1.1f))
                    g.DrawPath(pen, rs);
                break;

            case DeviceKind.Speaker:
                using (var cone = new GraphicsPath())
                {
                    cone.AddPolygon([
                        new PointF(x + 2f, y + 8.5f), new PointF(x + 6f, y + 8.5f),
                        new PointF(x + 11f, y + 4f), new PointF(x + 11f, y + 18f),
                        new PointF(x + 6f, y + 13.5f), new PointF(x + 2f, y + 13.5f),
                    ]);
                    g.DrawPath(pen, cone);
                }
                g.DrawArc(pen, x + 10.5f, y + 7f, 5.5f, 8f, -50, 100);
                g.DrawArc(pen, x + 12.5f, y + 4f, 7.5f, 14f, -50, 100);
                break;

            case DeviceKind.Gamepad:
                using (var gp = new GraphicsPath())
                {
                    gp.AddLine(x + 5f, y + 6.5f, x + 17f, y + 6.5f);
                    gp.AddBezier(x + 17f, y + 6.5f, x + 20f, y + 6.5f, x + 21.2f, y + 10.8f, x + 20.8f, y + 15.2f);
                    gp.AddBezier(x + 20.8f, y + 15.2f, x + 20.5f, y + 17.6f, x + 18f, y + 18f, x + 16.2f, y + 15.8f);
                    gp.AddLine(x + 16.2f, y + 15.8f, x + 14.8f, y + 14f);
                    gp.AddLine(x + 14.8f, y + 14f, x + 7.2f, y + 14f);
                    gp.AddLine(x + 7.2f, y + 14f, x + 5.8f, y + 15.8f);
                    gp.AddBezier(x + 5.8f, y + 15.8f, x + 4f, y + 18f, x + 1.5f, y + 17.6f, x + 1.2f, y + 15.2f);
                    gp.AddBezier(x + 1.2f, y + 15.2f, x + 0.8f, y + 10.8f, x + 2f, y + 6.5f, x + 5f, y + 6.5f);
                    g.DrawPath(pen, gp);
                }
                g.DrawLine(pen, x + 5.6f, y + 10.2f, x + 8.6f, y + 10.2f);
                g.DrawLine(pen, x + 7.1f, y + 8.7f, x + 7.1f, y + 11.7f);
                g.FillEllipse(br, x + 14.2f, y + 8.4f, 2f, 2f);
                g.FillEllipse(br, x + 15.8f, y + 10.1f, 2f, 2f);
                break;

            case DeviceKind.Mouse:
                using (var mp = TrayIconRenderer.RoundedRect(new RectangleF(x + 4.8f, y + 2f, 12.4f, 18f), 6.2f))
                    g.DrawPath(pen, mp);
                g.DrawLine(pen, x + 11f, y + 5.4f, x + 11f, y + 9.2f);
                break;

            default:
                using (var bp = TrayIconRenderer.RoundedRect(new RectangleF(x + 2f, y + 6.5f, 15.5f, 9f), 2.2f))
                    g.DrawPath(pen, bp);
                g.FillRectangle(br, x + 18.5f, y + 9f, 2f, 4f);
                break;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
}
