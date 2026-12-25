using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wiremote.Platform;

/// <summary>Monitors through the Win32 display API; names come from WMI.</summary>
internal sealed class WindowsDisplays : IDisplays
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public POINTL dmPosition;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, IntPtr lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    private const uint CDS_SET_PRIMARY = 0x00000010;

    private const uint DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int ENUM_REGISTRY_SETTINGS = -2;
    private const uint DM_POSITION = 0x00000020;
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_NORESET = 0x10000000;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);

    public IReadOnlyList<DisplayInfo> Get() => GetDisplays();

    private Dictionary<string, string>? _cachedWmiNames = null;
    private readonly object _wmiCacheLock = new object();

    private List<DisplayInfo> GetDisplays(bool allowRefresh = true)
    {
        var displays = new List<DisplayInfo>();
        var seenHwIds = new Dictionary<string, DisplayInfo>(StringComparer.OrdinalIgnoreCase);
        
        if (_cachedWmiNames == null)
        {
            lock (_wmiCacheLock)
            {
                if (_cachedWmiNames == null)
                {
                    var tempCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        using var searcher = new System.Management.ManagementObjectSearcher("root\\WMI", "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID");
                        using var collection = searcher.Get();
                        foreach (System.Management.ManagementObject mo in collection)
                        {
                            using (mo)
                            {
                                string instanceName = (string)mo["InstanceName"];
                                ushort[] nameData = (ushort[])mo["UserFriendlyName"];
                                string friendlyName = "";
                                foreach (ushort c in nameData)
                                {
                                    if (c == 0) break;
                                    friendlyName += (char)c;
                                }
                                
                                string key = instanceName.Replace('\\', '#');
                                int lastUnderscore = key.LastIndexOf('_');
                                if (lastUnderscore > 0) key = key.Substring(0, lastUnderscore);
                                
                                tempCache[key] = friendlyName;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("DISPLAY", $"WMI cache error: {ex.Message}");
                    }
                    _cachedWmiNames = tempCache;
                }
            }
        }
        
        var wmiNames = _cachedWmiNames;
        bool cacheMiss = false;

        uint i = 0;
        DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
        dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));

        while (EnumDisplayDevices(null, i, ref dd, 0))
        {
            if ((dd.StateFlags & 0x00000008) == 0) // DISPLAY_DEVICE_MIRRORING_DRIVER
            {
                bool isActive = (dd.StateFlags & 0x00000001) != 0; // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP
                bool isPrimary = (dd.StateFlags & 0x00000004) != 0; // DISPLAY_DEVICE_PRIMARY_DEVICE
                
                if (isActive)
                {
                    uint j = 0;

                    DEVMODE currentMode = new DEVMODE();
                    currentMode.dmSize = (ushort)Marshal.SizeOf(currentMode);
                    int x = 0, y = 0, width = 0, height = 0;
                    if (EnumDisplaySettings(dd.DeviceName, ENUM_CURRENT_SETTINGS, ref currentMode))
                    {
                        x = currentMode.dmPosition.x;
                        y = currentMode.dmPosition.y;
                        width = (int)currentMode.dmPelsWidth;
                        height = (int)currentMode.dmPelsHeight;
                    }

                    while (true)
                    {
                        DISPLAY_DEVICE monitor = new DISPLAY_DEVICE();
                        monitor.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                        bool hasMonitor = EnumDisplayDevices(dd.DeviceName, j, ref monitor, 0);
                        if (!hasMonitor) break;

                        if ((monitor.StateFlags & 0x00000003) == 0) // Not attached and not active
                        {
                            j++;
                            continue;
                        }

                        DISPLAY_DEVICE monitorInterface = new DISPLAY_DEVICE();
                        monitorInterface.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                        if (EnumDisplayDevices(dd.DeviceName, j, ref monitorInterface, 1))
                        {
                            if (!string.IsNullOrEmpty(monitorInterface.DeviceID))
                            {
                                monitor = monitorInterface;
                            }
                        }

                        string displayName = monitor.DeviceString;
                        string devId = monitor.DeviceID;
                        string? hwId = null;
                        
                        if (!string.IsNullOrWhiteSpace(devId) && devId.StartsWith(@"\\?\"))
                        {
                            string[] parts = devId.Substring(4).Split('#');
                            if (parts.Length >= 3)
                            {
                                hwId = $"{parts[0]}#{parts[1]}#{parts[2]}";
                                if (wmiNames.ContainsKey(hwId) && !string.IsNullOrWhiteSpace(wmiNames[hwId]))
                                    displayName = wmiNames[hwId];
                                else
                                    cacheMiss = true;
                            }
                        }
                        
                        if (string.IsNullOrWhiteSpace(displayName))
                            displayName = dd.DeviceString;

                        var info = new DisplayInfo
                        {
                            Id = dd.DeviceName,
                            Name = displayName,
                            IsActive = true,
                            IsPrimary = isPrimary,
                            X = x,
                            Y = y
                        };

                        if (hwId != null)
                        {
                            if (!seenHwIds.ContainsKey(hwId))
                            {
                                seenHwIds[hwId] = info;
                                displays.Add(info);
                            }
                        }
                        else
                        {
                            displays.Add(info);
                        }
                        
                        j++;
                    }
                }
            }
            
            i++;
            dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
        }

        if (cacheMiss && allowRefresh)
        {
            lock (_wmiCacheLock) { _cachedWmiNames = null; }
            return GetDisplays(false);
        }

        var activeHwIds = seenHwIds.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in wmiNames)
        {
            if (!activeHwIds.Contains(kvp.Key))
            {
                displays.Add(new DisplayInfo
                {
                    Id = "DISABLED_" + kvp.Key,
                    Name = kvp.Value + " (Disabled)",
                    IsActive = false,
                    IsPrimary = false,
                    X = 0,
                    Y = 0
                });
            }
        }

        return displays;
    }

    private List<string> GetInactiveAdaptersForHwId(string targetHwId)
    {
        var list = new List<string>();
        var fallbackList = new List<string>();

        uint i = 0;
        DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
        dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));

        while (EnumDisplayDevices(null, i, ref dd, 0))
        {
            if ((dd.StateFlags & 0x00000008) == 0 && (dd.StateFlags & 0x00000001) == 0)
            {
                fallbackList.Add(dd.DeviceName);

                DISPLAY_DEVICE monitor = new DISPLAY_DEVICE();
                monitor.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                bool hasMonitor = EnumDisplayDevices(dd.DeviceName, 0, ref monitor, 1);
                if (!hasMonitor)
                {
                    monitor = new DISPLAY_DEVICE();
                    monitor.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                    hasMonitor = EnumDisplayDevices(dd.DeviceName, 0, ref monitor, 0);
                }

                if (hasMonitor && !string.IsNullOrWhiteSpace(monitor.DeviceID) && monitor.DeviceID.StartsWith(@"\\?\"))
                {
                    string[] parts = monitor.DeviceID.Substring(4).Split('#');
                    if (parts.Length >= 3)
                    {
                        string hwId = $"{parts[0]}#{parts[1]}#{parts[2]}";
                        if (string.Equals(hwId, targetHwId, StringComparison.OrdinalIgnoreCase))
                        {
                            list.Add(dd.DeviceName);
                        }
                    }
                }
            }
            i++;
            dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
        }

        return list.Count > 0 ? list : fallbackList;
    }

    private bool TryEnableAdapter(string deviceName)
    {
        DEVMODE devMode = new DEVMODE();
        devMode.dmSize = (ushort)Marshal.SizeOf(devMode);

        if (!EnumDisplaySettings(deviceName, ENUM_REGISTRY_SETTINGS, ref devMode)) return false;
        
        if (devMode.dmPelsWidth == 0 || devMode.dmPelsHeight == 0)
        {
            DEVMODE maxMode = new DEVMODE();
            maxMode.dmSize = (ushort)Marshal.SizeOf(maxMode);
            int modeNum = 0;
            uint maxWidth = 0;
            while (EnumDisplaySettings(deviceName, modeNum, ref maxMode))
            {
                if (maxMode.dmPelsWidth > maxWidth)
                {
                    maxWidth = maxMode.dmPelsWidth;
                    devMode = maxMode;
                }
                modeNum++;
            }
            if (devMode.dmPelsWidth == 0) return false;
        }

        var displays = GetDisplays();
        var primary = displays.FirstOrDefault(d => d.IsPrimary);
        if (primary != null && primary.Id != deviceName)
        {
            DEVMODE primaryMode = new DEVMODE();
            primaryMode.dmSize = (ushort)Marshal.SizeOf(primaryMode);
            if (EnumDisplaySettings(primary.Id, ENUM_CURRENT_SETTINGS, ref primaryMode))
            {
                if (devMode.dmPosition.x == primaryMode.dmPosition.x && devMode.dmPosition.y == primaryMode.dmPosition.y)
                {
                    devMode.dmPosition.x = primaryMode.dmPosition.x + (int)primaryMode.dmPelsWidth;
                    devMode.dmPosition.y = primaryMode.dmPosition.y;
                }
            }
        }

        devMode.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
        int ret = ChangeDisplaySettingsEx(deviceName, ref devMode, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
        return ret == 0;
    }

    private bool TryDisableAdapter(string deviceName)
    {
        DEVMODE devMode = new DEVMODE();
        devMode.dmSize = (ushort)Marshal.SizeOf(devMode);
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref devMode)) return false;
        devMode.dmPelsWidth = 0;
        devMode.dmPelsHeight = 0;
        devMode.dmPosition.x = 0;
        devMode.dmPosition.y = 0;
        devMode.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
        int ret = ChangeDisplaySettingsEx(deviceName, ref devMode, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
        return ret == 0;
    }

    public void SetActive(string deviceName, bool enable)
    {
        if (deviceName.StartsWith("DISABLED_") && enable)
        {
            string hwId = deviceName.Substring("DISABLED_".Length);
            var inactiveAdapters = GetInactiveAdaptersForHwId(hwId);
            
            foreach (var adapter in inactiveAdapters)
            {
                if (TryEnableAdapter(adapter))
                {
                    ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
                    return;
                }
            }
            return;
        }

        if (!deviceName.StartsWith("DISABLED_"))
        {
            bool success = enable ? TryEnableAdapter(deviceName) : TryDisableAdapter(deviceName);
            if (success)
            {
                ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            }
        }
    }
    
    public void SetPrimary(string deviceName)
    {
        var displays = GetDisplays();
        var currentPrimary = displays.FirstOrDefault(d => d.IsPrimary);
        if (currentPrimary != null && currentPrimary.Id != deviceName)
        {
            DEVMODE targetMode = new DEVMODE();
            targetMode.dmSize = (ushort)Marshal.SizeOf(targetMode);
            if (EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref targetMode))
            {
                int offsetX = targetMode.dmPosition.x;
                int offsetY = targetMode.dmPosition.y;

                targetMode.dmPosition.x = 0;
                targetMode.dmPosition.y = 0;
                targetMode.dmFields = DM_POSITION;
                ChangeDisplaySettingsEx(deviceName, ref targetMode, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET | CDS_SET_PRIMARY, IntPtr.Zero);

                DEVMODE oldMode = new DEVMODE();
                oldMode.dmSize = (ushort)Marshal.SizeOf(oldMode);
                if (EnumDisplaySettings(currentPrimary.Id, ENUM_CURRENT_SETTINGS, ref oldMode))
                {
                    oldMode.dmPosition.x -= offsetX;
                    oldMode.dmPosition.y -= offsetY;
                    oldMode.dmFields = DM_POSITION;
                    ChangeDisplaySettingsEx(currentPrimary.Id, ref oldMode, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
                }
            }
            ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        }
    }

    public void SetMode(string mode)
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "DisplaySwitch.exe"), [mode == "clone" ? "/clone" : "/extend"]) { UseShellExecute = false });
        p?.WaitForExit(5000);
    }

    /// <summary>Broadcasts "monitor power: off". The timeout keeps one hung window from blocking it.</summary>
    public void TurnOff() => SendMessageTimeoutW(0xFFFF, 0x0112, 0xF170, 2, 0x0002, 500, out _);
}
