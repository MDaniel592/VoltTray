using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace VoltTray;

public sealed class FlyoutForm : Form
{
    public event Action? RefreshRequested;
    public event Action<bool>? AutostartToggled;
    public event Action? QuitRequested;
    public event Action? HardwareChanged;

    private List<BatteryDevice> _devices = [];
    private bool _autostart;
    private bool _refreshing;
    private bool _lightTheme = true;
    private DateTime _shownAtUtc = DateTime.MinValue;

    private RectangleF _closeRect;
    private RectangleF _toggleRect;
    private RectangleF _refreshRect;
    private RectangleF _quitRect;

    private enum HoverTarget { None, Close, Toggle, Refresh, Quit }
    private HoverTarget _hover = HoverTarget.None;

    private const int PanelWidth = 360;
    private const int Pad = 18;
    private const int CardHeight = 76;
    private const int CardGap = 10;

    public FlyoutForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        Width = PanelWidth;
        Height = 260;

        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        MouseMove += OnMouseMoveHandler;
        MouseLeave += (_, _) => { _hover = HoverTarget.None; Cursor = Cursors.Default; Invalidate(); };
        MouseClick += OnMouseClickHandler;
        Deactivate += (_, _) =>
        {
            if ((DateTime.UtcNow - _shownAtUtc).TotalMilliseconds > 250)
                Hide();
        };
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
        return true;
    }

    public void UpdateDevices(List<BatteryDevice> devices)
    {
        _devices = devices;
        _lightTheme = IsWindowsLightTheme();
        ApplyDwmStyling();
        RecalculateLayout();
        Invalidate();
    }

    public void SetAutostartState(bool enabled)
    {
        _autostart = enabled;
        Invalidate();
    }

    public void SetRefreshing(bool refreshing)
    {
        _refreshing = refreshing;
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
        PositionAboveTray();
        _shownAtUtc = DateTime.UtcNow;
        Show();
        SetForegroundWindow(Handle);
        Activate();
    }

    private void RecalculateLayout()
    {
        int cardCount = Math.Max(1, _devices.Count);
        int cardsBlock = _devices.Count == 0
            ? 68
            : cardCount * CardHeight + (cardCount - 1) * CardGap;

        // Header (36) + cards + autostart row (34) + buttons (38) + paddings
        int h = Pad + 32 + 12 + cardsBlock + 14 + 28 + 14 + 38 + Pad;
        Size = new Size(PanelWidth, h);

        _closeRect = new RectangleF(PanelWidth - Pad - 28, Pad + 1, 28, 28);

        float autoY = Pad + 32 + 12 + cardsBlock + 14;
        _toggleRect = new RectangleF(PanelWidth - Pad - 44, autoY + 3, 44, 22);

        float btnY = autoY + 28 + 14;
        float quitW = 96;
        float refW = PanelWidth - 2 * Pad - quitW - 10;
        _refreshRect = new RectangleF(Pad, btnY, refW, 38);
        _quitRect = new RectangleF(Pad + refW + 10, btnY, quitW, 38);

        if (Visible) PositionAboveTray();
    }

    private void PositionAboveTray()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int x = wa.Right - Width - 12;
        int y = wa.Bottom - Height - 12;
        Location = new Point(x, y);
    }

    private void OnMouseMoveHandler(object? sender, MouseEventArgs e)
    {
        var pt = new PointF(e.X, e.Y);
        var next = _closeRect.Contains(pt) ? HoverTarget.Close
                 : _toggleRect.Contains(pt) ? HoverTarget.Toggle
                 : _refreshRect.Contains(pt) ? HoverTarget.Refresh
                 : _quitRect.Contains(pt) ? HoverTarget.Quit
                 : HoverTarget.None;

        if (next != _hover)
        {
            _hover = next;
            Cursor = next == HoverTarget.None ? Cursors.Default : Cursors.Hand;
            Invalidate();
        }
    }

    private void OnMouseClickHandler(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var pt = new PointF(e.X, e.Y);

        if (_closeRect.Contains(pt))
        {
            Hide();
        }
        else if (_toggleRect.Contains(pt))
        {
            _autostart = !_autostart;
            Invalidate();
            AutostartToggled?.Invoke(_autostart);
        }
        else if (_refreshRect.Contains(pt) && !_refreshing)
        {
            RefreshRequested?.Invoke();
        }
        else if (_quitRect.Contains(pt))
        {
            QuitRequested?.Invoke();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        Color bg = _lightTheme ? Color.FromArgb(249, 249, 249) : Color.FromArgb(32, 32, 32);
        Color border = _lightTheme ? Color.FromArgb(220, 220, 220) : Color.FromArgb(56, 56, 56);
        Color cardBg = _lightTheme ? Color.White : Color.FromArgb(43, 43, 43);
        Color cardBorder = _lightTheme ? Color.FromArgb(229, 229, 229) : Color.FromArgb(62, 62, 62);
        Color fg = _lightTheme ? Color.FromArgb(26, 26, 26) : Color.FromArgb(243, 243, 243);
        Color sub = _lightTheme ? Color.FromArgb(95, 95, 95) : Color.FromArgb(176, 176, 176);
        Color accent = _lightTheme ? Color.FromArgb(0, 103, 192) : Color.FromArgb(96, 205, 255);
        Color accentBtn = _lightTheme ? Color.FromArgb(0, 103, 192) : Color.FromArgb(0, 120, 212);
        Color accentBtnHover = _lightTheme ? Color.FromArgb(0, 90, 158) : Color.FromArgb(26, 134, 217);
        Color track = _lightTheme ? Color.FromArgb(229, 229, 229) : Color.FromArgb(66, 66, 66);

        g.Clear(bg);
        using (var bPen = new Pen(border, 1f))
            g.DrawRectangle(bPen, 0.5f, 0.5f, Width - 1f, Height - 1f);

        // Header
        using (var titleFont = new Font("Segoe UI Semibold", 13f, FontStyle.Regular, GraphicsUnit.Point))
        using (var fgBr = new SolidBrush(fg))
            g.DrawString("VoltTray", titleFont, fgBr, Pad, Pad + 2);

        // Close button
        if (_hover == HoverTarget.Close)
        {
            using var cp = TrayIconRenderer.RoundedRect(_closeRect, 6f);
            using var hBr = new SolidBrush(_lightTheme ? Color.FromArgb(234, 234, 234) : Color.FromArgb(52, 52, 52));
            g.FillPath(hBr, cp);
        }
        using (var xPen = new Pen(_hover == HoverTarget.Close ? fg : sub, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            float cx = _closeRect.X + _closeRect.Width / 2f;
            float cy = _closeRect.Y + _closeRect.Height / 2f;
            g.DrawLine(xPen, cx - 5, cy - 5, cx + 5, cy + 5);
            g.DrawLine(xPen, cx + 5, cy - 5, cx - 5, cy + 5);
        }

        // Device cards
        float y = Pad + 32 + 12;
        if (_devices.Count == 0)
        {
            using var emptyFont = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            using var subBr = new SolidBrush(sub);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("No se detectaron dispositivos inalámbricos.\nConecta tus cascos, mando o altavoz.", emptyFont, subBr, new RectangleF(Pad, y, PanelWidth - 2 * Pad, 68), fmt);
            y += 68;
        }
        else
        {
            foreach (var dev in _devices)
            {
                DrawDeviceCard(g, new RectangleF(Pad, y, PanelWidth - 2 * Pad, CardHeight), dev, cardBg, cardBorder, fg, sub, accent, track);
                y += CardHeight + CardGap;
            }
            y -= CardGap;
        }

        // Autostart row
        float autoY = y + 14;
        using (var lblFont = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point))
        using (var stateFont = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point))
        using (var fgBr = new SolidBrush(fg))
        using (var subBr = new SolidBrush(sub))
        {
            g.DrawString("Iniciar con Windows", lblFont, fgBr, Pad + 2, autoY + 4);
            string stText = _autostart ? "Activado" : "Desactivado";
            var stSize = g.MeasureString(stText, stateFont);
            g.DrawString(stText, stateFont, subBr, _toggleRect.X - stSize.Width - 8, autoY + 5);
        }
        DrawToggle(g, _toggleRect, _autostart, accent);

        // Refresh button
        using (var refPath = TrayIconRenderer.RoundedRect(_refreshRect, 6f))
        {
            Color rBg = _refreshing ? sub : (_hover == HoverTarget.Refresh ? accentBtnHover : accentBtn);
            using var rBr = new SolidBrush(rBg);
            g.FillPath(rBr, refPath);
        }
        using (var btnFont = new Font("Segoe UI Semibold", 9.5f, FontStyle.Regular, GraphicsUnit.Point))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            string label = _refreshing ? "↻  Actualizando..." : "↻  Actualizar ahora";
            g.DrawString(label, btnFont, Brushes.White, _refreshRect, fmt);
        }

        // Quit button
        using (var qPath = TrayIconRenderer.RoundedRect(_quitRect, 6f))
        {
            Color qBg = _lightTheme
                ? (_hover == HoverTarget.Quit ? Color.FromArgb(242, 242, 242) : Color.White)
                : (_hover == HoverTarget.Quit ? Color.FromArgb(56, 56, 56) : Color.FromArgb(45, 45, 45));
            Color qBorder = _lightTheme ? Color.FromArgb(214, 214, 214) : Color.FromArgb(72, 72, 72);
            using var qBr = new SolidBrush(qBg);
            using var qPen = new Pen(qBorder, 1f);
            g.FillPath(qBr, qPath);
            g.DrawPath(qPen, qPath);
        }
        using (var btnFont = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point))
        using (var fgBr = new SolidBrush(fg))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.DrawString("⏻  Salir", btnFont, fgBr, _quitRect, fmt);
        }
    }

    private void DrawDeviceCard(
        Graphics g,
        RectangleF card,
        BatteryDevice dev,
        Color cardBg,
        Color cardBorder,
        Color fg,
        Color sub,
        Color accent,
        Color track)
    {
        using var cp = TrayIconRenderer.RoundedRect(card, 10f);
        using (var br = new SolidBrush(cardBg))
            g.FillPath(br, cp);
        using (var pen = new Pen(cardBorder, 1f))
            g.DrawPath(pen, cp);

        // Left vector icon
        Color iconColor = dev.IsActive ? accent : Color.FromArgb(130, 130, 130);
        DrawCardIcon(g, new RectangleF(card.X + 14, card.Y + 13, 24, 24), dev.Kind, iconColor);

        // Right percentage
        Color pctColor = dev.IsActive && dev.Level <= 15
            ? (_lightTheme ? Color.FromArgb(196, 43, 28) : Color.FromArgb(255, 107, 107))
            : dev.IsCharging
                ? (_lightTheme ? Color.FromArgb(16, 124, 16) : Color.FromArgb(108, 203, 95))
                : dev.IsActive ? fg : sub;

        string pctText = dev.IsCharging ? $"⚡ {dev.LevelText}" : dev.LevelText;
        using var pctFont = new Font("Segoe UI Semibold", 12f, FontStyle.Regular, GraphicsUnit.Point);
        var pctSize = g.MeasureString(pctText, pctFont);
        using (var pctBr = new SolidBrush(pctColor))
            g.DrawString(pctText, pctFont, pctBr, card.Right - pctSize.Width - 14, card.Y + 11);

        // Name & subtitle
        float textX = card.X + 48;
        float maxTextW = Math.Max(60, card.Right - pctSize.Width - 20 - textX);
        using var nameFont = new Font("Segoe UI Semibold", 9.8f, FontStyle.Regular, GraphicsUnit.Point);
        using var subFont = new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
        using var trimFmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        using (var fgBr = new SolidBrush(fg))
            g.DrawString(dev.Name, nameFont, fgBr, new RectangleF(textX, card.Y + 10, maxTextW, 20), trimFmt);
        using (var subBr = new SolidBrush(sub))
            g.DrawString(dev.Subtitle, subFont, subBr, new RectangleF(textX, card.Y + 30, maxTextW + 40, 18), trimFmt);

        // Progress bar
        var barRect = new RectangleF(card.X + 14, card.Bottom - 16, card.Width - 28, 6f);
        using var barPath = TrayIconRenderer.RoundedRect(barRect, 3f);
        using (var trBr = new SolidBrush(track))
            g.FillPath(trBr, barPath);

        if (dev.IsActive && dev.Level is int lv && lv > 0)
        {
            Color fill = dev.IsCharging ? Color.FromArgb(16, 124, 16)
                       : lv <= 15 ? Color.FromArgb(196, 43, 28)
                       : lv <= 30 ? Color.FromArgb(200, 125, 0)
                       : accent;
            float fw = Math.Max(6f, barRect.Width * (lv / 100f));
            using var flPath = TrayIconRenderer.RoundedRect(new RectangleF(barRect.X, barRect.Y, fw, barRect.Height), 3f);
            using var flBr = new SolidBrush(fill);
            g.FillPath(flBr, flPath);
        }
    }

    private static void DrawCardIcon(Graphics g, RectangleF r, DeviceKind kind, Color color)
    {
        using var pen = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var br = new SolidBrush(color);

        float x = r.X, y = r.Y;
        switch (kind)
        {
            case DeviceKind.Headset:
                g.DrawArc(pen, x + 3, y + 2, 18, 18, 180, 180);
                using (var l = TrayIconRenderer.RoundedRect(new RectangleF(x + 2, y + 11, 4.5f, 9.5f), 2f))
                    g.DrawPath(pen, l);
                using (var rt = TrayIconRenderer.RoundedRect(new RectangleF(x + 17.5f, y + 11, 4.5f, 9.5f), 2f))
                    g.DrawPath(pen, rt);
                break;

            case DeviceKind.Earbuds:
                g.DrawEllipse(pen, x + 3.5f, y + 3.5f, 6, 6);
                using (var ls = TrayIconRenderer.RoundedRect(new RectangleF(x + 6f, y + 9.5f, 2.5f, 10f), 1.2f))
                    g.DrawPath(pen, ls);
                g.DrawEllipse(pen, x + 14.5f, y + 3.5f, 6, 6);
                using (var rs = TrayIconRenderer.RoundedRect(new RectangleF(x + 15.5f, y + 9.5f, 2.5f, 10f), 1.2f))
                    g.DrawPath(pen, rs);
                break;

            case DeviceKind.Speaker:
                using (var cone = new GraphicsPath())
                {
                    cone.AddPolygon([
                        new PointF(x + 2.5f, y + 9), new PointF(x + 6.5f, y + 9),
                        new PointF(x + 12, y + 4.5f), new PointF(x + 12, y + 19.5f),
                        new PointF(x + 6.5f, y + 15), new PointF(x + 2.5f, y + 15),
                    ]);
                    g.DrawPath(pen, cone);
                }
                g.DrawArc(pen, x + 11.5f, y + 7.5f, 6, 9, -50, 100);
                g.DrawArc(pen, x + 13.5f, y + 4.5f, 8, 15, -50, 100);
                break;

            case DeviceKind.Gamepad:
                using (var gp = new GraphicsPath())
                {
                    gp.AddLine(x + 5.5f, y + 7, x + 18.5f, y + 7);
                    gp.AddBezier(x + 18.5f, y + 7, x + 21.5f, y + 7, x + 23f, y + 11.5f, x + 22.5f, y + 16.5f);
                    gp.AddBezier(x + 22.5f, y + 16.5f, x + 22.2f, y + 19f, x + 19.5f, y + 19.5f, x + 17.5f, y + 17f);
                    gp.AddLine(x + 17.5f, y + 17f, x + 16f, y + 15.2f);
                    gp.AddLine(x + 16f, y + 15.2f, x + 8f, y + 15.2f);
                    gp.AddLine(x + 8f, y + 15.2f, x + 6.5f, y + 17f);
                    gp.AddBezier(x + 6.5f, y + 17f, x + 4.5f, y + 19.5f, x + 1.8f, y + 19f, x + 1.5f, y + 16.5f);
                    gp.AddBezier(x + 1.5f, y + 16.5f, x + 1f, y + 11.5f, x + 2.5f, y + 7, x + 5.5f, y + 7);
                    g.DrawPath(pen, gp);
                }
                g.DrawLine(pen, x + 6.2f, y + 11, x + 9.4f, y + 11);
                g.DrawLine(pen, x + 7.8f, y + 9.4f, x + 7.8f, y + 12.6f);
                g.FillEllipse(br, x + 15.4f, y + 9.1f, 2.2f, 2.2f);
                g.FillEllipse(br, x + 17.2f, y + 10.9f, 2.2f, 2.2f);
                break;

            default:
                using (var bp = TrayIconRenderer.RoundedRect(new RectangleF(x + 2.5f, y + 7, 16.5f, 10), 2.5f))
                    g.DrawPath(pen, bp);
                g.FillRectangle(br, x + 20, y + 9.8f, 2.2f, 4.4f);
                break;
        }
    }

    private void DrawToggle(Graphics g, RectangleF r, bool on, Color accent)
    {
        float rad = r.Height / 2f;
        using var path = TrayIconRenderer.RoundedRect(r, rad);
        if (on)
        {
            using var br = new SolidBrush(accent);
            g.FillPath(br, path);
            using var knobBr = new SolidBrush(_lightTheme ? Color.White : Color.Black);
            float d = r.Height - 8f;
            g.FillEllipse(knobBr, r.Right - d - 4f, r.Y + 4f, d, d);
        }
        else
        {
            using var bgBr = new SolidBrush(_lightTheme ? Color.FromArgb(243, 243, 243) : Color.FromArgb(45, 45, 45));
            using var pen = new Pen(_lightTheme ? Color.FromArgb(138, 138, 138) : Color.FromArgb(154, 154, 154), 1.2f);
            g.FillPath(bgBr, path);
            g.DrawPath(pen, path);
            using var knobBr = new SolidBrush(_lightTheme ? Color.FromArgb(95, 95, 95) : Color.FromArgb(208, 208, 208));
            float d = r.Height - 8f;
            g.FillEllipse(knobBr, r.X + 4f, r.Y + 4f, d, d);
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
