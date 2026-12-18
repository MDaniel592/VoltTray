using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace VoltTray;

public static partial class BatteryBackends
{
    private const ushort CorsairVid = 0x1B1C;
    private const ushort CorsairUsagePage = 0xFF42;
    private const ushort RazerVid = 0x1532;
    private const int RazerReportLen = 91;

    public static async Task<List<BatteryDevice>> PollAllAsync()
    {
        var corsairDevices = await Task.Run(ReadCorsairHid);
        var razerDevices = await Task.Run(ReadRazerHid);
        var btMap = await Task.Run(ReadWindowsBluetoothBatteries);
        var gattMap = await ReadBleGattAsync();

        foreach (var (mac, gdev) in gattMap)
        {
            if (!btMap.ContainsKey(mac) || gdev.IsActive)
                btMap[mac] = gdev;
        }

        var btDevices = btMap.Values.ToList();
        bool hasActiveBtGamepad = btDevices.Any(d => d.Kind == DeviceKind.Gamepad && d.IsActive);
        var xinputDevices = ReadXInputControllers(hasActiveBtGamepad);

        var all = new List<BatteryDevice>(corsairDevices.Count + razerDevices.Count + btDevices.Count + xinputDevices.Count);
        all.AddRange(corsairDevices);
        all.AddRange(razerDevices);
        all.AddRange(btDevices);
        all.AddRange(xinputDevices);

        all.Sort((a, b) =>
        {
            int act = (a.IsActive ? 0 : 1).CompareTo(b.IsActive ? 0 : 1);
            if (act != 0) return act;
            int k = a.Kind.CompareTo(b.Kind);
            if (k != 0) return k;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return all;
    }

    // ==================== 1. Corsair Bragi HID (Universal) ====================

    private static List<BatteryDevice> ReadCorsairHid()
    {
        var resultsByName = new Dictionary<string, BatteryDevice>(StringComparer.OrdinalIgnoreCase);
        HidD_GetHidGuid(out Guid hidGuid);

        IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return [];

        var candidatesByPid = new Dictionary<ushort, List<(string Path, ushort Usage, string Product)>>();
        var inferredKindByPid = new Dictionary<ushort, DeviceKind>();
        try
        {
            var ifaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint idx = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, idx, ref ifaceData); idx++)
            {
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize == 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, detailBuf, reqSize, out _, IntPtr.Zero))
                        continue;

                    string path = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4)) ?? string.Empty;
                    if (string.IsNullOrEmpty(path)) continue;

                    using var handle = CreateFile(
                        path,
                        0,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);
                    if (handle.IsInvalid) continue;

                    var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                    if (!HidD_GetAttributes(handle, ref attrs) || attrs.VendorID != CorsairVid)
                        continue;

                    if (!HidD_GetPreparsedData(handle, out IntPtr preparsed))
                        continue;

                    try
                    {
                        if (HidP_GetCaps(preparsed, out HIDP_CAPS caps) != HIDP_STATUS_SUCCESS)
                            continue;

                        // Infer device kind from any HID collection on this PID
                        var hidKind = InferKindFromHidUsage(caps.UsagePage, caps.Usage);
                        if (hidKind != DeviceKind.Other && !inferredKindByPid.ContainsKey(attrs.ProductID))
                            inferredKindByPid[attrs.ProductID] = hidKind;

                        if (caps.UsagePage != CorsairUsagePage)
                            continue;

                        var prodBuf = new byte[256];
                        string prod = HidD_GetProductString(handle, prodBuf, (uint)prodBuf.Length)
                            ? Encoding.Unicode.GetString(prodBuf).TrimEnd('\0').Trim()
                            : string.Empty;

                        if (!candidatesByPid.TryGetValue(attrs.ProductID, out var list))
                        {
                            list = [];
                            candidatesByPid[attrs.ProductID] = list;
                        }
                        list.Add((path, caps.Usage, prod));
                    }
                    finally
                    {
                        HidD_FreePreparsedData(preparsed);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        foreach (var (pid, list) in candidatesByPid)
        {
            list.Sort((a, b) => (a.Usage == 1 ? 0 : 1).CompareTo(b.Usage == 1 ? 0 : 1));
            string rawProd = list[0].Product;
            string name = CleanHidProductName(rawProd, $"Corsair ({pid:X4})");

            var kind = BatteryDevice.ClassifyKind(name);
            if (kind == DeviceKind.Other && inferredKindByPid.TryGetValue(pid, out var inferred))
                kind = inferred;

            bool likelyWireless = rawProd.Contains("wireless", StringComparison.OrdinalIgnoreCase)
                || rawProd.Contains("dongle", StringComparison.OrdinalIgnoreCase)
                || rawProd.Contains("receiver", StringComparison.OrdinalIgnoreCase);
            byte[] targets = likelyWireless ? [0x09, 0x08] : [0x08, 0x09];

            BatteryDevice? found = null;
            foreach (var item in list)
            {
                using var rwHandle = CreateFile(
                    item.Path,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero);
                if (rwHandle.IsInvalid) continue;

                foreach (byte target in targets)
                {
                    var (rawBat, responded) = BragiGetProp(rwHandle, target, 0x0F);
                    if (!responded) continue;

                    string conn = target == 0x09 ? "Receptor USB" : "Cable USB";
                    if (rawBat is null || rawBat > 1000)
                    {
                        found ??= new BatteryDevice($"corsair_{pid:x4}", name, kind, DeviceStatus.Off, null, conn);
                        continue;
                    }

                    int pct = Math.Clamp((int)((rawBat.Value + 5) / 10), 0, 100);
                    var (rawChg, _) = BragiGetProp(rwHandle, target, 0x10);
                    var status = rawChg switch
                    {
                        1 => DeviceStatus.Charging,
                        3 => DeviceStatus.Full,
                        _ => DeviceStatus.Connected,
                    };

                    found = new BatteryDevice($"corsair_{pid:x4}", name, kind, status, pct, conn);
                    break;
                }

                if (found?.IsActive == true)
                    break;
            }

            if (found is not null)
            {
                if (!resultsByName.TryGetValue(found.Name, out var existing) || (found.IsActive && !existing.IsActive))
                    resultsByName[found.Name] = found;
            }
        }

        return resultsByName.Values.ToList();
    }

    private static (uint? Value, bool Responded) BragiGetProp(SafeFileHandle handle, byte target, byte prop)
    {
        byte source = (byte)(target - 0x08);
        var outBuf = new byte[64];
        outBuf[0] = 0x02;
        outBuf[1] = target;
        outBuf[2] = 0x02;
        outBuf[3] = prop;

        if (!WriteOverlapped(handle, outBuf, 250))
            return (null, false);

        var inBuf = new byte[64];
        for (int attempt = 0; attempt < 6; attempt++)
        {
            int n = ReadOverlapped(handle, inBuf, 220);
            if (n < 8) break;
            if ((inBuf[0] == 0x01 || inBuf[0] == 0x02) && inBuf[1] == source && inBuf[2] == 0x02)
            {
                if (inBuf[3] == 0x00)
                {
                    uint val = BitConverter.ToUInt32(inBuf, 4);
                    return (val, true);
                }
                return (null, true);
            }
        }
        return (null, false);
    }

    private static bool WriteOverlapped(SafeFileHandle handle, byte[] buffer, int timeoutMs)
    {
        using var ev = new ManualResetEvent(false);
        var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
        bool ok = WriteFile(handle, buffer, (uint)buffer.Length, out _, ref ov);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_IO_PENDING) return false;
            if (!ev.WaitOne(timeoutMs))
            {
                CancelIoEx(handle, ref ov);
                return false;
            }
            return GetOverlappedResult(handle, ref ov, out uint written, false) && written > 0;
        }
        return true;
    }

    private static int ReadOverlapped(SafeFileHandle handle, byte[] buffer, int timeoutMs)
    {
        using var ev = new ManualResetEvent(false);
        var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
        bool ok = ReadFile(handle, buffer, (uint)buffer.Length, out uint read, ref ov);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_IO_PENDING) return 0;
            if (!ev.WaitOne(timeoutMs))
            {
                CancelIoEx(handle, ref ov);
                return 0;
            }
            return GetOverlappedResult(handle, ref ov, out read, false) ? (int)read : 0;
        }
        return (int)read;
    }

    // ==================== 1b. Razer HID (Universal) ====================

    private static List<BatteryDevice> ReadRazerHid()
    {
        var resultsByName = new Dictionary<string, BatteryDevice>(StringComparer.OrdinalIgnoreCase);
        HidD_GetHidGuid(out Guid hidGuid);

        IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return [];

        var candidatesByPid = new Dictionary<ushort, List<(string Path, ushort UsagePage, ushort Usage, string Product)>>();
        try
        {
            var ifaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint idx = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, idx, ref ifaceData); idx++)
            {
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize == 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, detailBuf, reqSize, out _, IntPtr.Zero))
                        continue;

                    string path = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4)) ?? string.Empty;
                    if (string.IsNullOrEmpty(path)) continue;

                    using var handle = CreateFile(
                        path,
                        0,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);
                    if (handle.IsInvalid) continue;

                    var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                    if (!HidD_GetAttributes(handle, ref attrs) || attrs.VendorID != RazerVid)
                        continue;

                    if (!HidD_GetPreparsedData(handle, out IntPtr preparsed))
                        continue;

                    try
                    {
                        if (HidP_GetCaps(preparsed, out HIDP_CAPS caps) != HIDP_STATUS_SUCCESS)
                            continue;
                        if (caps.FeatureReportByteLength != RazerReportLen)
                            continue;

                        var prodBuf = new byte[256];
                        string prod = HidD_GetProductString(handle, prodBuf, (uint)prodBuf.Length)
                            ? Encoding.Unicode.GetString(prodBuf).TrimEnd('\0').Trim()
                            : string.Empty;

                        if (!candidatesByPid.TryGetValue(attrs.ProductID, out var list))
                        {
                            list = [];
                            candidatesByPid[attrs.ProductID] = list;
                        }
                        list.Add((path, caps.UsagePage, caps.Usage, prod));
                    }
                    finally
                    {
                        HidD_FreePreparsedData(preparsed);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        byte[] txCandidates = [0x1F, 0x3F];
        foreach (var (pid, list) in candidatesByPid)
        {
            string rawProd = list[0].Product;
            string name = CleanHidProductName(rawProd, $"Razer ({pid:X4})");
            var kind = BatteryDevice.ClassifyKind(name);
            if (kind == DeviceKind.Other)
                kind = InferKindFromHidUsage(list[0].UsagePage, list[0].Usage);

            bool isWireless = rawProd.Contains("dongle", StringComparison.OrdinalIgnoreCase)
                || rawProd.Contains("receiver", StringComparison.OrdinalIgnoreCase)
                || rawProd.Contains("wireless", StringComparison.OrdinalIgnoreCase);
            string conn = isWireless ? "Receptor USB" : "Cable USB";

            BatteryDevice? found = null;
            bool notSupported = false;

            foreach (var item in list)
            {
                using var handle = CreateFile(
                    item.Path,
                    0,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);
                if (handle.IsInvalid) continue;

                foreach (byte tx in txCandidates)
                {
                    var batResp = RazerQueryFeature(handle, tx, 0x07, 0x80, 0x02);
                    if (batResp is null) continue;

                    byte statusByte = batResp[1];
                    if (statusByte == 0x05)
                    {
                        notSupported = true;
                        break;
                    }
                    if (statusByte == 0x04)
                    {
                        found ??= new BatteryDevice($"razer_{pid:x4}", name, kind, DeviceStatus.Off, null, conn);
                        continue;
                    }
                    if (statusByte != 0x02 || batResp[7] != 0x07 || batResp[8] != 0x80)
                        continue;

                    byte rawBat = batResp[10];
                    var chgResp = RazerQueryFeature(handle, tx, 0x07, 0x84, 0x02);
                    bool isCharging = chgResp is not null
                        && chgResp[1] == 0x02
                        && chgResp[7] == 0x07
                        && chgResp[8] == 0x84
                        && chgResp[10] != 0;

                    if (rawBat == 0 && !isCharging)
                    {
                        found = new BatteryDevice($"razer_{pid:x4}", name, kind, DeviceStatus.Off, null, conn);
                    }
                    else
                    {
                        int pct = Math.Clamp((int)Math.Round(rawBat * 100.0 / 255.0), 0, 100);
                        var status = isCharging
                            ? (pct >= 100 ? DeviceStatus.Full : DeviceStatus.Charging)
                            : DeviceStatus.Connected;
                        found = new BatteryDevice($"razer_{pid:x4}", name, kind, status, pct, conn);
                    }
                    break;
                }

                if (found is not null || notSupported)
                    break;
            }

            if (notSupported || found is null) continue;

            if (!resultsByName.TryGetValue(found.Name, out var existing) || (found.IsActive && !existing.IsActive))
                resultsByName[found.Name] = found;
        }

        return resultsByName.Values.ToList();
    }

    private static DeviceKind InferKindFromHidUsage(ushort usagePage, ushort usage)
    {
        if (usagePage == 0x0001 && usage == 0x0002) return DeviceKind.Mouse;
        if (usagePage == 0x0001 && usage is 0x0004 or 0x0005) return DeviceKind.Gamepad;
        if (usagePage == 0x000B) return DeviceKind.Headset; // Telephony / Headset
        return DeviceKind.Other;
    }

    private static string CleanHidProductName(string product, string fallback)
    {
        if (string.IsNullOrWhiteSpace(product))
            return fallback;
        string cleaned = product
            .Replace(" Wireless Gaming Headset", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" Wireless Dongle", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" USB Receiver", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" Receiver", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" Dongle", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();
        return string.IsNullOrEmpty(cleaned) ? product : cleaned;
    }

    private static byte[]? RazerQueryFeature(SafeFileHandle handle, byte txId, byte cmdClass, byte cmdId, byte dataSize)
    {
        var req = new byte[RazerReportLen];
        req[0] = 0x00;     // Report ID
        req[1] = 0x00;     // Status (new command)
        req[2] = txId;     // Transaction ID
        req[6] = dataSize; // Data size
        req[7] = cmdClass; // Command class
        req[8] = cmdId;    // Command ID

        byte crc = 0;
        for (int i = 3; i <= 88; i++)
            crc ^= req[i];
        req[89] = crc;

        if (!HidD_SetFeature(handle, req, (uint)req.Length))
            return null;

        var resp = new byte[RazerReportLen];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Thread.Sleep(attempt == 0 ? 45 : 35);
            Array.Clear(resp);
            resp[0] = 0x00;
            if (!HidD_GetFeature(handle, resp, (uint)resp.Length))
                return null;
            if (resp[1] != 0x01) // 0x01 = busy, retry
                return resp;
        }
        return resp;
    }

    // ==================== 2. Windows PnP Bluetooth Battery (Classic HFP + BLE) ====================

    private static readonly DEVPROPKEY DEVPKEY_BT_BATTERY = new(new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);
    private static readonly DEVPROPKEY DEVPKEY_IS_CONNECTED = new(new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), 15);
    private static readonly DEVPROPKEY DEVPKEY_FRIENDLY_NAME = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    [GeneratedRegex(@"(?:DEV_|&)([0-9A-Fa-f]{12})(?:\\|$|_)", RegexOptions.IgnoreCase)]
    private static partial Regex BtMacRegex();

    [GeneratedRegex(@"\s*(?:Hands-Free\s*AG\s*Audio|Hands-Free\s*AG|Hands-Free|Avrcp\s*Transport|Stereo)$", RegexOptions.IgnoreCase)]
    private static partial Regex HfpSuffixRegex();

    private static Dictionary<string, BatteryDevice> ReadWindowsBluetoothBatteries()
    {
        var results = new Dictionary<string, BatteryDevice>(StringComparer.OrdinalIgnoreCase);

        if (CM_Get_Device_ID_List_SizeW(out uint bufLen, null, 0) != 0 || bufLen == 0)
            return results;

        var buf = new char[bufLen];
        if (CM_Get_Device_ID_ListW(null, buf, bufLen, 0) != 0)
            return results;

        var allIds = new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (string devId in allIds)
        {
            if (!devId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) &&
                !devId.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase))
                continue;

            // CM_LOCATE_DEVNODE_PHANTOM = 1
            if (CM_Locate_DevNodeW(out uint devInst, devId, 1) != 0)
                continue;

            var batBuf = new byte[4];
            uint batSize = 4;
            if (CM_Get_DevNode_PropertyW(devInst, in DEVPKEY_BT_BATTERY, out _, batBuf, ref batSize, 0) != 0)
                continue;

            int level = batBuf[0];
            if (level > 100) continue;

            var connBuf = new byte[4];
            uint connSize = 4;
            bool isConnected = CM_Get_DevNode_PropertyW(devInst, in DEVPKEY_IS_CONNECTED, out _, connBuf, ref connSize, 0) == 0
                && connBuf[0] != 0;

            var nameBuf = new byte[512];
            uint nameSize = (uint)nameBuf.Length;
            string rawName = CM_Get_DevNode_PropertyW(devInst, in DEVPKEY_FRIENDLY_NAME, out _, nameBuf, ref nameSize, 0) == 0 && nameSize >= 2
                ? Encoding.Unicode.GetString(nameBuf, 0, (int)nameSize).TrimEnd('\0')
                : devId;

            string name = HfpSuffixRegex().Replace(rawName.Trim(), string.Empty).Trim();
            if (string.IsNullOrEmpty(name)) name = rawName.Trim();

            var kind = BatteryDevice.ClassifyKind(name);
            var macMatch = BtMacRegex().Match(devId);
            string mac = macMatch.Success ? macMatch.Groups[1].Value.ToLowerInvariant() : devId.ToLowerInvariant();
            bool isBle = devId.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase);

            var dev = new BatteryDevice(
                Id: $"bt_{mac}",
                Name: name,
                Kind: kind,
                Status: isConnected ? DeviceStatus.Connected : DeviceStatus.Off,
                Level: isConnected ? level : null,
                Connection: isBle ? "Bluetooth LE" : "Bluetooth");

            if (!results.TryGetValue(mac, out var existing) || (dev.IsActive && !existing.IsActive))
                results[mac] = dev;
        }

        return results;
    }

    // ==================== 3. WinRT BLE GATT Battery Service (0x180F / 0x2A19) ====================

    [GeneratedRegex(@"([0-9a-f]{2}(?::[0-9a-f]{2}){5})$", RegexOptions.IgnoreCase)]
    private static partial Regex WinRtMacRegex();

    private static async Task<Dictionary<string, BatteryDevice>> ReadBleGattAsync()
    {
        var results = new Dictionary<string, BatteryDevice>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var infos = await WithTimeout(
                DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)),
                5000);
            if (infos is null) return results;

            foreach (var info in infos)
            {
                string name = (info.Name ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(name)) continue;

                var kind = BatteryDevice.ClassifyKind(name);
                var macMatch = WinRtMacRegex().Match(info.Id);
                string mac = macMatch.Success
                    ? macMatch.Groups[1].Value.Replace(":", string.Empty).ToLowerInvariant()
                    : info.Id.ToLowerInvariant();

                BluetoothLEDevice? ble = null;
                try
                {
                    ble = await WithTimeout(BluetoothLEDevice.FromIdAsync(info.Id), 4000);
                    if (ble is null) continue;

                    if (ble.ConnectionStatus != BluetoothConnectionStatus.Connected)
                    {
                        if (kind is DeviceKind.Gamepad or DeviceKind.Headset or DeviceKind.Earbuds or DeviceKind.Speaker or DeviceKind.Mouse)
                        {
                            results[mac] = new BatteryDevice($"bt_{mac}", name, kind, DeviceStatus.Off, null, "Bluetooth LE");
                        }
                        continue;
                    }

                    var sr = await WithTimeout(
                        ble.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached),
                        4000);
                    if (sr is null || sr.Status != GattCommunicationStatus.Success || sr.Services.Count == 0)
                        continue;

                    using var svc = sr.Services[0];
                    var cr = await WithTimeout(
                        svc.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached),
                        4000);
                    if (cr is null || cr.Status != GattCommunicationStatus.Success || cr.Characteristics.Count == 0)
                        continue;

                    var ch = cr.Characteristics[0];
                    var rr = await WithTimeout(ch.ReadValueAsync(BluetoothCacheMode.Uncached), 4000);
                    if (rr is not null && rr.Status == GattCommunicationStatus.Success && rr.Value is { Length: > 0 })
                    {
                        using var reader = DataReader.FromBuffer(rr.Value);
                        int lvl = Math.Clamp((int)reader.ReadByte(), 0, 100);
                        results[mac] = new BatteryDevice($"bt_{mac}", name, kind, DeviceStatus.Connected, lvl, "Bluetooth LE");
                    }
                }
                catch
                {
                    // Ignore transient BLE errors
                }
                finally
                {
                    ble?.Dispose();
                }
            }
        }
        catch
        {
            // Ignore Bluetooth radio unavailable
        }

        return results;
    }

    private static async Task<T?> WithTimeout<T>(IAsyncOperation<T> op, int ms)
    {
        var task = op.AsTask();
        var done = await Task.WhenAny(task, Task.Delay(ms));
        if (done != task) return default;
        return await task;
    }

    // ==================== 4. XInput Fallback (USB / Xbox Wireless Adapter) ====================

    private static List<BatteryDevice> ReadXInputControllers(bool hasActiveBtGamepad)
    {
        var results = new List<BatteryDevice>();
        if (hasActiveBtGamepad) return results;

        for (uint i = 0; i < 4; i++)
        {
            try
            {
                if (XInputGetBatteryInformation(i, 0, out var info) != 0 || info.BatteryType == 0)
                    continue;

                string name = i == 0 ? "Mando Xbox" : $"Mando Xbox #{i + 1}";
                if (info.BatteryType == 1)
                {
                    results.Add(new BatteryDevice($"xinput_{i}", name, DeviceKind.Gamepad, DeviceStatus.Charging, 100, "Cable USB"));
                }
                else
                {
                    int pct = info.BatteryLevel switch
                    {
                        0 => 5,
                        1 => 25,
                        2 => 65,
                        3 => 100,
                        _ => 50,
                    };
                    results.Add(new BatteryDevice($"xinput_{i}", name, DeviceKind.Gamepad, DeviceStatus.Connected, pct, "Receptor Xbox"));
                }
            }
            catch
            {
                break;
            }
        }

        return results;
    }

    // ==================== Win32 P/Invoke ====================

    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x01;
    private const uint FILE_SHARE_WRITE = 0x02;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int ERROR_IO_PENDING = 997;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY(Guid fmtid, uint pid)
    {
        public Guid FmtId = fmtid;
        public uint Pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_BATTERY_INFORMATION
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetProductString(SafeFileHandle hidDeviceObject, byte[] buffer, uint bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, [Out] byte[] reportBuffer, uint reportBufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle hFile, ref NativeOverlapped lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle hFile, ref NativeOverlapped lpOverlapped);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(uint dnDevInst, in DEVPROPKEY propertyKey, out uint propertyType, [Out] byte[] propertyBuffer, ref uint propertyBufferSize, uint ulFlags);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XINPUT_BATTERY_INFORMATION pBatteryInformation);
}
