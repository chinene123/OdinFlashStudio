using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OdinFlashStudio.Core
{
    public sealed class UsbDeviceNodeInfo
    {
        public string InstanceId { get; set; } = "";
        public string Vid { get; set; } = "";
        public string Pid { get; set; } = "";
        public string UsbSerialOrToken { get; set; } = "";
        public bool HasRealUsbSerial { get; set; }
        public string FriendlyName { get; set; } = "";
        public string DeviceDesc { get; set; } = "";
        public string LocationInfo { get; set; } = "";
        public string LocationPath { get; set; } = "";
        public string HubPortLabel { get; set; } = "";
        public string ComPort { get; set; } = "";
        public bool IsOdinDownloadMode { get; set; }
    }

    public sealed class RememberedPhoneIdentity
    {
        public string Serial { get; set; } = "";
        public string Model { get; set; } = "";
        public string Product { get; set; } = "";
        public string DeviceCodename { get; set; } = "";
        public DateTime LastSeenUtc { get; set; }
    }

    /// <summary>
    /// Quét cực nhanh (&lt; 5ms) cây USB PnP qua CfgMgr32.dll:
    /// 1) Phân biệt chính xác cổng Samsung Download Mode thật (PID_685D / PID_6601 / PID_68C3) với cổng Modem Android thường (PID_6860).
    /// 2) Ánh xạ vị trí cổng USB vật lý (LocationPaths / Hub &amp; Port) để nhớ đúng Serial &amp; Model của máy vừa bấm `adb reboot download`.
    /// </summary>
    public sealed class UsbTopologyScanner
    {
        private readonly ConcurrentDictionary<string, RememberedPhoneIdentity> _locationMemory =
            new(StringComparer.OrdinalIgnoreCase);

        private static string MemoryFilePath =>
            System.IO.Path.Combine(AppContext.BaseDirectory, "usb_port_memory.json");

        public UsbTopologyScanner()
        {
            LoadMemoryFromDisk();
        }

        public void RememberDeviceAtLocation(string locationPath, string serial, string model, string product, string codename)
        {
            if (string.IsNullOrWhiteSpace(locationPath) || string.IsNullOrWhiteSpace(serial))
                return;

            bool changed = !_locationMemory.TryGetValue(locationPath, out var old) ||
                           !string.Equals(old.Serial, serial, StringComparison.OrdinalIgnoreCase);

            _locationMemory[locationPath] = new RememberedPhoneIdentity
            {
                Serial = serial,
                Model = model,
                Product = product,
                DeviceCodename = codename,
                LastSeenUtc = DateTime.UtcNow
            };

            if (changed)
                SaveMemoryToDisk();
        }

        private void LoadMemoryFromDisk()
        {
            try
            {
                if (!System.IO.File.Exists(MemoryFilePath)) return;
                string json = System.IO.File.ReadAllText(MemoryFilePath);
                var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, RememberedPhoneIdentity>>(json);
                if (dict != null)
                {
                    foreach (var kv in dict)
                        _locationMemory[kv.Key] = kv.Value;
                }
            }
            catch
            {
            }
        }

        private void SaveMemoryToDisk()
        {
            try
            {
                string json = System.Text.Json.JsonSerializer.Serialize(_locationMemory);
                System.IO.File.WriteAllText(MemoryFilePath, json);
            }
            catch
            {
            }
        }

        public RememberedPhoneIdentity? TryRecallByLocation(string locationPath)
        {
            if (string.IsNullOrWhiteSpace(locationPath))
                return null;
            return _locationMemory.TryGetValue(locationPath, out var id) ? id : null;
        }

        public List<PhoneDeviceInfo> MergeAdbAndUsbDevices(
            IReadOnlyList<AdbDeviceRaw> adbDevices,
            ISet<string>? previouslySelectedKeys = null)
        {
            List<UsbDeviceNodeInfo> usbNodes = ScanPresentPhoneUsbNodes();
            var merged = new List<PhoneDeviceInfo>();

            // Index normal-mode USB nodes by Serial for O(1) join with `adb devices -l`
            var usbBySerial = new Dictionary<string, UsbDeviceNodeInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in usbNodes.Where(n => !n.IsOdinDownloadMode && n.HasRealUsbSerial))
            {
                usbBySerial.TryAdd(node.UsbSerialOrToken, node);
            }

            var usedDownloadLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Add all real Odin Download Mode USB devices (PID_685D / PID_6601 / PID_68C3)
            foreach (var dlNode in usbNodes.Where(n => n.IsOdinDownloadMode && !string.IsNullOrWhiteSpace(n.ComPort)))
            {
                if (!string.IsNullOrWhiteSpace(dlNode.LocationPath))
                    usedDownloadLocations.Add(dlNode.LocationPath);

                var remembered = TryRecallByLocation(dlNode.LocationPath);
                string resolvedSerial = remembered?.Serial
                    ?? (dlNode.HasRealUsbSerial ? dlNode.UsbSerialOrToken : $"ODIN-{dlNode.ComPort}");

                string resolvedModel = !string.IsNullOrWhiteSpace(remembered?.Model)
                    ? remembered.Model
                    : (!string.IsNullOrWhiteSpace(dlNode.FriendlyName) ? dlNode.FriendlyName : "Samsung Odin Download");

                string uniqueKey = !string.IsNullOrWhiteSpace(dlNode.LocationPath)
                    ? "LOC:" + dlNode.LocationPath
                    : "SERIAL:" + resolvedSerial;

                var info = new PhoneDeviceInfo
                {
                    UniqueKey = uniqueKey,
                    Serial = resolvedSerial,
                    Mode = DeviceConnectionMode.OdinDownload,
                    Model = resolvedModel,
                    Product = remembered?.Product ?? "",
                    DeviceCodename = remembered?.DeviceCodename ?? "",
                    DownloadComPort = dlNode.ComPort,
                    UsbLocationPath = dlNode.LocationPath,
                    UsbHubPortLabel = dlNode.HubPortLabel,
                    UsbVidPid = $"{dlNode.Vid}:{dlNode.Pid}"
                };

                if (previouslySelectedKeys != null &&
                    (previouslySelectedKeys.Contains(uniqueKey) ||
                     previouslySelectedKeys.Contains("SERIAL:" + resolvedSerial) ||
                     previouslySelectedKeys.Contains("COM:" + dlNode.ComPort)))
                {
                    info.IsSelected = true;
                }

                merged.Add(info);
            }

            // 2. Add all ADB devices (skipping stale offline ADB ghost if that physical USB port is already in Odin Download Mode)
            foreach (var adb in adbDevices)
            {
                usbBySerial.TryGetValue(adb.Serial, out var usbNode);
                string locPath = usbNode?.LocationPath ?? "";

                if (!string.IsNullOrWhiteSpace(locPath) && usedDownloadLocations.Contains(locPath))
                {
                    // Same physical port is already enumerated in Odin Download Mode! Update remembered metadata and skip duplicate row
                    RememberDeviceAtLocation(locPath, adb.Serial, adb.Model, adb.Product, adb.Device);
                    var dlMatch = merged.FirstOrDefault(m =>
                        m.IsInDownloadMode && string.Equals(m.UsbLocationPath, locPath, StringComparison.OrdinalIgnoreCase));
                    if (dlMatch != null)
                    {
                        dlMatch.Serial = adb.Serial;
                        if (!string.IsNullOrWhiteSpace(adb.Model)) dlMatch.Model = adb.Model;
                        if (!string.IsNullOrWhiteSpace(adb.Product)) dlMatch.Product = adb.Product;
                        if (!string.IsNullOrWhiteSpace(adb.Device)) dlMatch.DeviceCodename = adb.Device;
                    }
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(locPath))
                {
                    RememberDeviceAtLocation(locPath, adb.Serial, adb.Model, adb.Product, adb.Device);
                }

                DeviceConnectionMode mode = adb.State switch
                {
                    "device" => DeviceConnectionMode.AdbAndroid,
                    "recovery" => DeviceConnectionMode.AdbRecovery,
                    "sideload" => DeviceConnectionMode.AdbSideload,
                    "unauthorized" => DeviceConnectionMode.AdbUnauthorized,
                    _ => DeviceConnectionMode.AdbOffline
                };

                string uniqueKey = !string.IsNullOrWhiteSpace(locPath)
                    ? "LOC:" + locPath
                    : "SERIAL:" + adb.Serial;

                var info = new PhoneDeviceInfo
                {
                    UniqueKey = uniqueKey,
                    Serial = adb.Serial,
                    Mode = mode,
                    Model = !string.IsNullOrWhiteSpace(adb.Model) ? adb.Model : "Samsung Android",
                    Product = adb.Product,
                    DeviceCodename = adb.Device,
                    NormalModemComPort = usbNode?.ComPort ?? "",
                    UsbLocationPath = locPath,
                    UsbHubPortLabel = usbNode?.HubPortLabel ?? "",
                    UsbVidPid = usbNode != null ? $"{usbNode.Vid}:{usbNode.Pid}" : "",
                    TransportId = adb.TransportId
                };

                if (previouslySelectedKeys != null &&
                    (previouslySelectedKeys.Contains(uniqueKey) ||
                     previouslySelectedKeys.Contains("SERIAL:" + adb.Serial)))
                {
                    info.IsSelected = true;
                }

                merged.Add(info);
            }

            // Sort: Download Mode devices first (ready to flash), then by Serial
            return merged
                .OrderByDescending(d => d.IsInDownloadMode)
                .ThenBy(d => ParseComNumber(d.DownloadComPort))
                .ThenBy(d => d.Serial, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public List<UsbDeviceNodeInfo> ScanPresentPhoneUsbNodes()
        {
            var results = new List<UsbDeviceNodeInfo>();
            HashSet<string> activeKernelComs = ReadActiveKernelSerialCommPorts();

            int crSize = CM_Get_Device_ID_List_SizeW(out uint charCount, "USB", CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT);
            if (crSize != CR_SUCCESS || charCount <= 1)
                return results;

            char[] buffer = new char[charCount + 2];
            int crList = CM_Get_Device_ID_ListW("USB", buffer, (uint)buffer.Length, CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT);
            if (crList != CR_SUCCESS)
                return results;

            List<string> instanceIds = SplitMultiSz(buffer);

            foreach (string id in instanceIds)
            {
                // Match top-level USB device nodes (not child interface nodes containing &MI_, &MODEM, &ADB, &MS_COMP)
                // Example: USB\VID_04E8&PID_6860\R58MC17KYME or USB\VID_04E8&PID_685D\7&14B57426&0&2 or USB\VID_18D1&PID_4EE7\R58N134VP6A
                string[] parts = id.Split('\\');
                if (parts.Length != 3)
                    continue;

                string hwSeg = parts[1].ToUpperInvariant();
                if (!hwSeg.StartsWith("VID_", StringComparison.Ordinal))
                    continue;

                // Top-level USB device segment only has VID_xxxx&PID_yyyy (or &REV_zzzz), NOT &ADB / &MODEM / &MI_ / &MS_COMP
                if (hwSeg.Contains("&MI_") || hwSeg.Contains("&MODEM") || hwSeg.Contains("&ADB") || hwSeg.Contains("&MS_COMP"))
                    continue;

                Match mVidPid = Regex.Match(hwSeg, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})");
                if (!mVidPid.Success)
                    continue;

                string vid = mVidPid.Groups[1].Value;
                string pid = mVidPid.Groups[2].Value;

                // Filter to Samsung (04E8) and Android/Google USB Gadget (18D1 - used by Shi 2.0.0 / AOSP / TWRP)
                if (vid is not ("04E8" or "18D1"))
                    continue;

                if (CM_Locate_DevNodeW(out uint devInst, id, 0) != CR_SUCCESS)
                    continue;

                string token = parts[2];
                // Windows generates tokens with '&' like "7&14B57426&0&2" when USB iSerialNumber == 0
                bool hasRealSerial = !token.Contains('&');

                string friendly = GetDevNodeStringProperty(devInst, ref DEVPKEY_Device_FriendlyName);
                string desc = GetDevNodeStringProperty(devInst, ref DEVPKEY_Device_DeviceDesc);
                string locInfo = GetDevNodeStringProperty(devInst, ref DEVPKEY_Device_LocationInfo);
                string locPath = GetDevNodeFirstMultiSzProperty(devInst, ref DEVPKEY_Device_LocationPaths);

                string? rawCom = FindComPortRecursive(devInst, id);
                string validCom = (!string.IsNullOrWhiteSpace(rawCom) && activeKernelComs.Contains(rawCom))
                    ? rawCom
                    : "";

                // Determine if this is genuine Samsung Odin Download Mode:
                // - Samsung Download Mode PIDs: 685D (CDC Download Mode on modern Galaxy/A51/S9+), 6601 (Legacy Odin), 68C3
                // - Normal Android MTP+Modem+ADB is PID 6860 (or 6864 RNDIS, 6866 MIDI) -> NEVER treat 6860 as Odin Download Mode!
                bool isOdinDownload = vid == "04E8" && (
                    pid is "685D" or "6601" or "68C3" ||
                    (pid is not ("6860" or "6864" or "6866" or "6862") &&
                     !string.IsNullOrWhiteSpace(validCom) &&
                     (desc.Contains("CDC", StringComparison.OrdinalIgnoreCase) ||
                      desc.Contains("Download", StringComparison.OrdinalIgnoreCase) ||
                      friendly.Contains("CDC", StringComparison.OrdinalIgnoreCase) ||
                      friendly.Contains("Odin", StringComparison.OrdinalIgnoreCase)))
                );

                results.Add(new UsbDeviceNodeInfo
                {
                    InstanceId = id,
                    Vid = vid,
                    Pid = pid,
                    UsbSerialOrToken = token,
                    HasRealUsbSerial = hasRealSerial,
                    FriendlyName = friendly,
                    DeviceDesc = desc,
                    LocationInfo = locInfo,
                    LocationPath = locPath,
                    HubPortLabel = FormatHubPortLabel(locInfo, locPath),
                    ComPort = validCom,
                    IsOdinDownloadMode = isOdinDownload
                });
            }

            return results;
        }

        public static HashSet<string> ReadActiveKernelSerialCommPorts()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: false);
                if (key != null)
                {
                    foreach (string valName in key.GetValueNames())
                    {
                        string? port = key.GetValue(valName)?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(port))
                            set.Add(port);
                    }
                }
            }
            catch
            {
            }
            return set;
        }

        private static string? FindComPortRecursive(uint devInst, string instanceId, int depth = 0)
        {
            if (depth > 4) return null;

            string? directPort = ReadPortNameFromEnumRegistry(instanceId);
            if (!string.IsNullOrWhiteSpace(directPort))
                return directPort;

            if (CM_Get_Child(out uint childInst, devInst, 0) != CR_SUCCESS)
                return null;

            uint cur = childInst;
            while (true)
            {
                string childId = GetDeviceInstanceId(cur);
                if (!string.IsNullOrWhiteSpace(childId))
                {
                    string? found = FindComPortRecursive(cur, childId, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found))
                        return found;
                }

                if (CM_Get_Sibling(out uint nextSibling, cur, 0) != CR_SUCCESS)
                    break;
                cur = nextSibling;
            }

            return null;
        }

        private static string? ReadPortNameFromEnumRegistry(string instanceId)
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters",
                    writable: false);
                string? port = key?.GetValue("PortName")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(port) && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                    return port.ToUpperInvariant();
            }
            catch
            {
            }
            return null;
        }

        private static string FormatHubPortLabel(string locInfo, string locPath)
        {
            // Convert "Port_#0005.Hub_#0004" -> "Hub 4 • Port 5"
            if (!string.IsNullOrWhiteSpace(locInfo))
            {
                Match m = Regex.Match(locInfo, @"Port_#0*(\d+)\.Hub_#0*(\d+)", RegexOptions.IgnoreCase);
                if (m.Success)
                    return $"Hub {m.Groups[2].Value} • Port {m.Groups[1].Value}";
                return locInfo;
            }

            if (!string.IsNullOrWhiteSpace(locPath))
            {
                var matches = Regex.Matches(locPath, @"USB\((\d+)\)");
                if (matches.Count > 0)
                    return "USB " + string.Join(" → ", matches.Select(x => x.Groups[1].Value));
            }

            return "";
        }

        private static int ParseComNumber(string com)
        {
            if (string.IsNullOrWhiteSpace(com)) return int.MaxValue;
            Match m = Regex.Match(com, @"(\d+)");
            return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : int.MaxValue;
        }

        private static List<string> SplitMultiSz(char[] buffer)
        {
            var list = new List<string>();
            int start = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] == '\0')
                {
                    int len = i - start;
                    if (len <= 0)
                        break;
                    list.Add(new string(buffer, start, len));
                    start = i + 1;
                }
            }
            return list;
        }

        private static string GetDeviceInstanceId(uint devInst)
        {
            char[] buf = new char[512];
            int cr = CM_Get_Device_IDW(devInst, buf, (uint)buf.Length, 0);
            if (cr != CR_SUCCESS) return "";
            int nul = Array.IndexOf(buf, '\0');
            return nul >= 0 ? new string(buf, 0, nul) : new string(buf).TrimEnd('\0');
        }

        private static string GetDevNodeStringProperty(uint devInst, ref DEVPROPKEY key)
        {
            uint propType = 0;
            uint size = 0;
            CM_Get_DevNode_PropertyW(devInst, ref key, out propType, null, ref size, 0);
            if (size <= 2) return "";

            byte[] raw = new byte[size];
            int cr = CM_Get_DevNode_PropertyW(devInst, ref key, out propType, raw, ref size, 0);
            if (cr != CR_SUCCESS) return "";

            return System.Text.Encoding.Unicode.GetString(raw).TrimEnd('\0').Trim();
        }

        private static string GetDevNodeFirstMultiSzProperty(uint devInst, ref DEVPROPKEY key)
        {
            uint propType = 0;
            uint size = 0;
            CM_Get_DevNode_PropertyW(devInst, ref key, out propType, null, ref size, 0);
            if (size <= 2) return "";

            byte[] raw = new byte[size];
            int cr = CM_Get_DevNode_PropertyW(devInst, ref key, out propType, raw, ref size, 0);
            if (cr != CR_SUCCESS) return "";

            string full = System.Text.Encoding.Unicode.GetString(raw);
            int nul = full.IndexOf('\0');
            return (nul >= 0 ? full[..nul] : full).Trim();
        }

        #region Win32 CfgMgr32 P/Invoke

        private const int CR_SUCCESS = 0;
        private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;
        private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;

            public DEVPROPKEY(string guid, uint id)
            {
                fmtid = new Guid(guid);
                pid = id;
            }
        }

        private static DEVPROPKEY DEVPKEY_Device_DeviceDesc = new("a45c254e-df1c-4efd-8020-67d146a850e0", 2);
        private static DEVPROPKEY DEVPKEY_Device_FriendlyName = new("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
        private static DEVPROPKEY DEVPKEY_Device_LocationInfo = new("a45c254e-df1c-4efd-8020-67d146a850e0", 15);
        private static DEVPROPKEY DEVPKEY_Device_LocationPaths = new("a45c254e-df1c-4efd-8020-67d146a850e0", 37);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] Buffer, uint BufferLen, uint ulFlags);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Child(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Sibling(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_IDW(uint dnDevInst, [Out] char[] Buffer, uint BufferLen, uint ulFlags);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_DevNode_PropertyW(
            uint dnDevInst,
            ref DEVPROPKEY PropertyKey,
            out uint PropertyType,
            [Out] byte[]? PropertyBuffer,
            ref uint PropertyBufferSize,
            uint ulFlags);

        #endregion
    }
}
