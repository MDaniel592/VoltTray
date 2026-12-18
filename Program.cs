using System.Media;
using Microsoft.Win32;

namespace VoltTray;

internal static class Program
{
    private const string AppName = "VoltTray";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppKey = @"Software\VoltTray";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--test")
        {
            var estimator = new BatteryEstimator();
            var list = estimator.UpdateAndAnnotate(Task.Run(BatteryBackends.PollAllAsync).GetAwaiter().GetResult());
            foreach (var d in list)
                Console.WriteLine($"{d.Kind,-8} | {d.Name,-30} | {d.LevelText,5} | {d.EstimateText ?? d.Subtitle}");
            if (args.Length == 2)
            {
                File.WriteAllLines(args[1], list.Select(d => $"{d.Kind}|{d.Name}|{d.LevelText}|{d.EstimateText ?? d.Subtitle}"));
            }
            return 0;
        }

        using var mutex = new Mutex(true, "VoltTray_SingleInstance_v1", out bool isFirst);
        if (!isFirst) return 0;

        ApplicationConfiguration.Initialize();
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        bool showOnStart = args.Contains("--show", StringComparer.OrdinalIgnoreCase);
        Application.Run(new TrayAppContext(showOnStart));
        return 0;
    }

    internal static bool IsAutostartEnabled()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return !string.IsNullOrWhiteSpace(k?.GetValue(AppName) as string);
        }
        catch { return false; }
    }

    internal static void SetAutostart(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
                k.SetValue(AppName, $"\"{Environment.ProcessPath}\"");
            else
                k.DeleteValue(AppName, false);
        }
        catch { }
    }

    internal static TrayIconStyle LoadIconStyle()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(AppKey);
            if (k?.GetValue("IconStyle") is string s && Enum.TryParse<TrayIconStyle>(s, out var st))
                return st;
        }
        catch { }
        return TrayIconStyle.RivaTuner;
    }

    internal static void SaveIconStyle(TrayIconStyle style)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(AppKey);
            k.SetValue("IconStyle", style.ToString());
        }
        catch { }
    }

    internal static bool IsSoundEnabled()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(AppKey);
            if (k?.GetValue("LowBatterySound") is int v)
                return v != 0;
        }
        catch { }
        return true;
    }

    internal static void SetSoundEnabled(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(AppKey);
            k.SetValue("LowBatterySound", enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch { }
    }

    internal static bool ShowOfflineDevices()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(AppKey);
            if (k?.GetValue("ShowOffline") is int v)
                return v != 0;
        }
        catch { }
        return false;
    }

    internal static void SetShowOfflineDevices(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(AppKey);
            k.SetValue("ShowOffline", enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch { }
    }

    internal static Point? LoadWindowPosition()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(AppKey);
            if (k?.GetValue("WindowX") is int x && k.GetValue("WindowY") is int y)
                return new Point(x, y);
        }
        catch { }
        return null;
    }

    internal static void SaveWindowPosition(Point loc)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(AppKey);
            k.SetValue("WindowX", loc.X, RegistryValueKind.DWord);
            k.SetValue("WindowY", loc.Y, RegistryValueKind.DWord);
        }
        catch { }
    }

    internal static void ClearWindowPosition()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(AppKey, writable: true);
            k?.DeleteValue("WindowX", false);
            k?.DeleteValue("WindowY", false);
        }
        catch { }
    }

    internal static bool IsAlwaysOnTop()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(AppKey);
            if (k?.GetValue("AlwaysOnTop") is int v)
                return v != 0;
        }
        catch { }
        return true;
    }

    internal static void SetAlwaysOnTop(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(AppKey);
            k.SetValue("AlwaysOnTop", enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch { }
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private const int PollIntervalMs = 20_000;
    private const int LowBatteryThreshold = 15;
    private const int LowBatteryReset = 20;

    private readonly NotifyIcon _tray;
    private readonly FlyoutForm _flyout;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly System.Windows.Forms.Timer _deviceDebounce;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ToolStripMenuItem _soundItem;
    private readonly ToolStripMenuItem _offlineItem;
    private readonly ToolStripMenuItem _topMostItem;
    private readonly Dictionary<TrayIconStyle, ToolStripMenuItem> _styleItems = [];
    private readonly Dictionary<string, bool> _lowWarned = [];
    private readonly BatteryEstimator _estimator = new();

    private List<BatteryDevice> _devices = [];
    private TrayIconStyle _iconStyle;
    private bool _soundEnabled;
    private bool _showOffline;
    private IntPtr _currentHIcon = IntPtr.Zero;
    private bool _polling;
    private bool _showOnFirstPoll;

    public TrayAppContext(bool showOnStart)
    {
        _showOnFirstPoll = showOnStart;
        _iconStyle = Program.LoadIconStyle();
        _soundEnabled = Program.IsSoundEnabled();
        _showOffline = Program.ShowOfflineDevices();

        _flyout = new FlyoutForm(Program.LoadWindowPosition(), Program.IsAlwaysOnTop());
        _ = _flyout.Handle; // Ensure HWND exists to receive WM_DEVICECHANGE
        _flyout.PositionSaved += Program.SaveWindowPosition;

        _deviceDebounce = new System.Windows.Forms.Timer { Interval = 1500 };
        _deviceDebounce.Tick += (_, _) =>
        {
            _deviceDebounce.Stop();
            _ = PollAsync();
        };
        _flyout.HardwareChanged += () =>
        {
            _deviceDebounce.Stop();
            _deviceDebounce.Start();
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Mostrar / ocultar", null, (_, _) => _flyout.ToggleVisible());
        menu.Items.Add("Actualizar ahora", null, (_, _) => _ = PollAsync());
        menu.Items.Add(new ToolStripSeparator());

        var styleMenu = new ToolStripMenuItem("Estilo del icono");
        AddStyleOption(styleMenu, TrayIconStyle.RivaTuner, "Números grandes (RivaTuner)");
        AddStyleOption(styleMenu, TrayIconStyle.SolidBadge, "Pastilla de color + número");
        AddStyleOption(styleMenu, TrayIconStyle.DeviceIcon, "Solo icono de dispositivo");
        menu.Items.Add(styleMenu);

        _topMostItem = new ToolStripMenuItem("Siempre encima") { CheckOnClick = true, Checked = Program.IsAlwaysOnTop() };
        _topMostItem.Click += (_, _) =>
        {
            bool on = _topMostItem.Checked;
            Program.SetAlwaysOnTop(on);
            _flyout.TopMost = on;
        };
        menu.Items.Add(_topMostItem);
        menu.Items.Add("Restablecer posición", null, (_, _) =>
        {
            Program.ClearWindowPosition();
            _flyout.ResetPosition();
        });

        _soundItem = new ToolStripMenuItem("Sonido de alerta (≤ 15 %)") { CheckOnClick = true, Checked = _soundEnabled };
        _soundItem.Click += (_, _) =>
        {
            _soundEnabled = _soundItem.Checked;
            Program.SetSoundEnabled(_soundEnabled);
        };
        menu.Items.Add(_soundItem);

        _offlineItem = new ToolStripMenuItem("Mostrar dispositivos apagados") { CheckOnClick = true, Checked = _showOffline };
        _offlineItem.Click += (_, _) =>
        {
            _showOffline = _offlineItem.Checked;
            Program.SetShowOfflineDevices(_showOffline);
            ApplyVisibleDevices();
        };
        menu.Items.Add(_offlineItem);

        bool autoOn = Program.IsAutostartEnabled();
        _autostartItem = new ToolStripMenuItem("Iniciar con Windows") { CheckOnClick = true, Checked = autoOn };
        _autostartItem.Click += (_, _) => OnAutostartChanged(_autostartItem.Checked);
        menu.Items.Add(_autostartItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Salir", null, (_, _) => ExitThread());

        var (initIcon, initHandle) = TrayIconRenderer.Render(_devices, _iconStyle);
        _currentHIcon = initHandle;

        _tray = new NotifyIcon
        {
            Icon = initIcon,
            ContextMenuStrip = menu,
            Text = "VoltTray — Buscando...",
            Visible = true,
        };
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                _flyout.ToggleVisible();
        };

        _timer = new System.Windows.Forms.Timer { Interval = PollIntervalMs };
        _timer.Tick += (_, _) => _ = PollAsync();
        _timer.Start();

        var startTimer = new System.Windows.Forms.Timer { Interval = 150 };
        startTimer.Tick += (_, _) =>
        {
            startTimer.Stop();
            startTimer.Dispose();
            _ = PollAsync();
        };
        startTimer.Start();
    }

    private void AddStyleOption(ToolStripMenuItem parent, TrayIconStyle style, string label)
    {
        var item = new ToolStripMenuItem(label) { Checked = style == _iconStyle };
        item.Click += (_, _) =>
        {
            _iconStyle = style;
            Program.SaveIconStyle(style);
            foreach (var (k, mi) in _styleItems)
                mi.Checked = k == style;
            UpdateTrayIcon();
        };
        _styleItems[style] = item;
        parent.DropDownItems.Add(item);
    }

    private void OnAutostartChanged(bool enabled)
    {
        Program.SetAutostart(enabled);
        _autostartItem.Checked = enabled;
    }

    private async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;

        try
        {
            var rawDevices = await BatteryBackends.PollAllAsync();
            var devices = _estimator.UpdateAndAnnotate(rawDevices);
            _devices = devices;
            ApplyVisibleDevices();

            foreach (var dev in devices)
            {
                if (dev.IsActive && !dev.IsCharging && dev.Level is int lv)
                {
                    bool warned = _lowWarned.GetValueOrDefault(dev.Id, false);
                    if (lv <= LowBatteryThreshold && !warned)
                    {
                        _lowWarned[dev.Id] = true;
                        if (_soundEnabled)
                            SystemSounds.Exclamation.Play();
                        _tray.ShowBalloonTip(6000, "Batería baja", $"{dev.Name} tiene un {lv} % de batería.", ToolTipIcon.Warning);
                    }
                    else if (lv > LowBatteryReset)
                    {
                        _lowWarned[dev.Id] = false;
                    }
                }
            }

            if (_showOnFirstPoll)
            {
                _showOnFirstPoll = false;
                _flyout.ToggleVisible();
            }
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "VoltTray.log"), $"{DateTime.Now:HH:mm:ss} {ex}\n"); } catch { }
        }
        finally
        {
            _polling = false;
        }
    }

    private void ApplyVisibleDevices()
    {
        var visible = _showOffline
            ? _devices
            : _devices.Where(d => d.Status != DeviceStatus.Off).ToList();

        _flyout.UpdateDevices(visible);
        UpdateTrayIcon(visible);
        _tray.Text = TrayIconRenderer.BuildTooltip(visible);
    }

    private void UpdateTrayIcon(IReadOnlyList<BatteryDevice>? list = null)
    {
        var src = list ?? (_showOffline ? _devices : _devices.Where(d => d.Status != DeviceStatus.Off).ToList());
        var (icon, handle) = TrayIconRenderer.Render(src, _iconStyle);
        var oldIcon = _tray.Icon;
        var oldHandle = _currentHIcon;

        _tray.Icon = icon;
        _currentHIcon = handle;

        oldIcon?.Dispose();
        if (oldHandle != IntPtr.Zero)
            TrayIconRenderer.DestroyIcon(oldHandle);
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _timer.Dispose();
        _deviceDebounce.Stop();
        _deviceDebounce.Dispose();
        _flyout.Close();
        _flyout.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        if (_currentHIcon != IntPtr.Zero)
        {
            TrayIconRenderer.DestroyIcon(_currentHIcon);
            _currentHIcon = IntPtr.Zero;
        }
        base.ExitThreadCore();
    }
}
