namespace VoltTray;

public enum DeviceKind
{
    Headset,
    Earbuds,
    Speaker,
    Gamepad,
    Mouse,
    Other,
}

public enum DeviceStatus
{
    Connected,
    Charging,
    Full,
    Off,
}

public sealed record BatteryDevice(
    string Id,
    string Name,
    DeviceKind Kind,
    DeviceStatus Status,
    int? Level,
    string Connection)
{
    public bool IsActive =>
        Status is DeviceStatus.Connected or DeviceStatus.Charging or DeviceStatus.Full
        && Level.HasValue;

    public bool IsCharging => Status == DeviceStatus.Charging;

    public string LevelText => IsActive && Level.HasValue ? $"{Level.Value} %" : "–";

    public string StatusLabel => Status switch
    {
        DeviceStatus.Charging => "Cargando",
        DeviceStatus.Full => "Carga completa",
        DeviceStatus.Connected when !Level.HasValue => "Conectado (sin sensor de batería)",
        DeviceStatus.Connected => "En batería",
        _ => "Apagado",
    };

    public string Subtitle => string.IsNullOrWhiteSpace(Connection)
        ? StatusLabel
        : $"{StatusLabel} · {Connection}";

    public static DeviceKind ClassifyKind(string? name)
    {
        string l = (name ?? string.Empty).ToLowerInvariant();
        if (ContainsAny(l, "xbox", "controller", "gamepad", "mando", "dualsense", "dualshock", "pro controller", "joy-con"))
            return DeviceKind.Gamepad;
        if (ContainsAny(l, "mouse", "ratón", "raton", "viper", "deathadder", "basilisk", "naga", "orochi", "cobra", "superlight", "mx master", "aerox"))
            return DeviceKind.Mouse;
        if (ContainsAny(l, "airpods", "buds", "earbud", "earphone", "pods", "wf-1000", "freebuds", "linkbuds"))
            return DeviceKind.Earbuds;
        if (ContainsAny(l, "speaker", "altavoz", "soundlink", "flip", "charge ", "boombox", "echo", "homepod", "marshall", "sonos", "jbl ", "megaboom", "pill"))
            return DeviceKind.Speaker;
        if (ContainsAny(l, "headset", "headphone", "auricular", "cascos", "virtuoso", "cloud", "arctis", "kraken", "barracuda", "hs80", "void", "wh-1000", "qc35", "qc45", "quietcomfort", "momentum", "studio3", "beats"))
            return DeviceKind.Headset;
        return DeviceKind.Other;
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        foreach (var t in terms)
        {
            if (text.Contains(t, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
