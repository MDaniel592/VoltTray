using System.Text.Json;

namespace VoltTray;

/// <summary>
/// Learns each device's discharge rate (% per hour) across sessions using an
/// exponential moving average (EMA) persisted in %LocalAppData%\VoltTray\estimates.json.
/// </summary>
public sealed class BatteryEstimator
{
    private const int MinDropPercent = 2;
    private const double MinWindowMinutes = 5.0;
    private const double MaxPollGapMinutes = 5.0;
    private const double MinPlausibleRatePerHour = 0.1;  // ~1000 h full battery
    private const double MaxPlausibleRatePerHour = 60.0; // ~1.6 h full battery
    private const double MaxDisplayHours = 300.0;

    private sealed class DrainProfile
    {
        public double? DrainPctPerHour { get; set; }
        public int SampleCount { get; set; }
        public DateTime LastUpdatedUtc { get; set; }
    }

    private sealed record ActiveWindow(
        DateTime StartUtc,
        int StartLevel,
        DateTime LastSeenUtc,
        int LastLevel);

    private readonly string _storePath;
    private readonly Dictionary<string, DrainProfile> _profiles;
    private readonly Dictionary<string, ActiveWindow> _windows = new(StringComparer.OrdinalIgnoreCase);

    public BatteryEstimator()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VoltTray");
        _storePath = Path.Combine(dir, "estimates.json");
        _profiles = LoadProfiles(_storePath);
    }

    public List<BatteryDevice> UpdateAndAnnotate(List<BatteryDevice> devices)
    {
        DateTime now = DateTime.UtcNow;
        bool dirty = false;
        var annotated = new List<BatteryDevice>(devices.Count);

        foreach (var dev in devices)
        {
            if (dev.Status != DeviceStatus.Connected || !dev.Level.HasValue || dev.Id.StartsWith("xinput_", StringComparison.OrdinalIgnoreCase))
            {
                _windows.Remove(dev.Id);
                annotated.Add(dev);
                continue;
            }

            int level = dev.Level.Value;
            if (!_windows.TryGetValue(dev.Id, out var win))
            {
                _windows[dev.Id] = new ActiveWindow(now, level, now, level);
            }
            else
            {
                double gapMin = (now - win.LastSeenUtc).TotalMinutes;
                if (gapMin > MaxPollGapMinutes || level > win.LastLevel + 1)
                {
                    // System slept or device was recharged externally — start a fresh window
                    _windows[dev.Id] = new ActiveWindow(now, level, now, level);
                }
                else
                {
                    int drop = win.StartLevel - level;
                    double elapsedMin = (now - win.StartUtc).TotalMinutes;

                    if (drop >= MinDropPercent && elapsedMin >= MinWindowMinutes)
                    {
                        double rate = drop / (elapsedMin / 60.0);
                        if (rate is >= MinPlausibleRatePerHour and <= MaxPlausibleRatePerHour)
                        {
                            if (!_profiles.TryGetValue(dev.Id, out var prof))
                            {
                                prof = new DrainProfile();
                                _profiles[dev.Id] = prof;
                            }

                            if (prof.DrainPctPerHour is double prev)
                            {
                                double alpha = prof.SampleCount < 5 ? 0.35 : 0.20;
                                prof.DrainPctPerHour = prev * (1.0 - alpha) + rate * alpha;
                            }
                            else
                            {
                                prof.DrainPctPerHour = rate;
                            }

                            prof.SampleCount++;
                            prof.LastUpdatedUtc = now;
                            dirty = true;
                        }

                        // Begin next measurement window from current point
                        _windows[dev.Id] = new ActiveWindow(now, level, now, level);
                    }
                    else
                    {
                        _windows[dev.Id] = win with
                        {
                            LastSeenUtc = now,
                            LastLevel = Math.Min(win.LastLevel, level),
                        };
                    }
                }
            }

            TimeSpan? estimate = null;
            if (level > 0 && _profiles.TryGetValue(dev.Id, out var profile) && profile.DrainPctPerHour is double drainRate && drainRate > 0.05)
            {
                double hours = Math.Clamp(level / drainRate, 1.0 / 60.0, MaxDisplayHours);
                estimate = TimeSpan.FromHours(hours);
            }

            annotated.Add(estimate.HasValue ? dev with { EstimatedRemaining = estimate } : dev);
        }

        if (dirty)
            SaveProfiles(_storePath, _profiles);

        return annotated;
    }

    private static Dictionary<string, DrainProfile> LoadProfiles(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var data = JsonSerializer.Deserialize<Dictionary<string, DrainProfile>>(json);
                if (data is not null)
                    return new Dictionary<string, DrainProfile>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { }
        return new Dictionary<string, DrainProfile>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveProfiles(string path, Dictionary<string, DrainProfile> profiles)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            string json = JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }
}
