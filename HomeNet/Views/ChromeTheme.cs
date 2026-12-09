using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HomeNet.Views
{
    public enum ChromePalette
    {
        Light,
        LightHdr,
        Dark
    }

    // Decides which chrome palette fits the system: Windows app mode (light/dark) and whether HDR is on
    // for the display the window is on. HDR makes white very bright, so light mode then uses a softer palette.
    public static class ChromeTheme
    {
        public static string SourceFor(ChromePalette palette) => palette switch
        {
            ChromePalette.Dark => "/HomeNet;component/Views/Themes/ChromeDark.xaml",
            ChromePalette.LightHdr => "/HomeNet;component/Views/Themes/ChromeLightHdr.xaml",
            _ => "/HomeNet;component/Views/Themes/ChromeLight.xaml"
        };

        public static bool IsPaletteSource(Uri? source)
        {
            string s = source?.OriginalString ?? string.Empty;
            return s.EndsWith("/Themes/ChromeLight.xaml", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith("/Themes/ChromeLightHdr.xaml", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith("/Themes/ChromeDark.xaml", StringComparison.OrdinalIgnoreCase);
        }

        public static ChromePalette Pick(IntPtr hwnd)
        {
            if (IsAppsDarkMode()) return ChromePalette.Dark;
            return IsHdrOn(hwnd) ? ChromePalette.LightHdr : ChromePalette.Light;
        }

        // Settings > Personalization > Colors > "Choose your default app mode"
        public static bool IsAppsDarkMode()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
            }
            catch
            {
                return false;
            }
        }

        // True when "Use HDR" is on for the monitor showing the window (falls back to any active monitor if it
        // can't be matched). Uses the DisplayConfig advanced colour info; returns false on any failure.
        public static bool IsHdrOn(IntPtr hwnd)
        {
            try
            {
                string? windowDevice = GetMonitorDeviceName(hwnd);

                if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0) return false;

                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return false;

                bool anyHdr = false;
                for (int i = 0; i < pathCount; i++)
                {
                    bool hdr = IsTargetHdr(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
                    anyHdr |= hdr;

                    if (windowDevice != null)
                    {
                        var sourceName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                        sourceName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                        sourceName.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>();
                        sourceName.header.adapterId = paths[i].sourceInfo.adapterId;
                        sourceName.header.id = paths[i].sourceInfo.id;

                        if (DisplayConfigGetDeviceInfo(ref sourceName) == 0 &&
                            string.Equals(sourceName.viewGdiDeviceName, windowDevice, StringComparison.OrdinalIgnoreCase))
                        {
                            return hdr;
                        }
                    }
                }

                return anyHdr;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsTargetHdr(LUID adapterId, uint targetId)
        {
            var info = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
            info.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
            info.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>();
            info.header.adapterId = adapterId;
            info.header.id = targetId;

            if (DisplayConfigGetDeviceInfo(ref info) != 0) return false;

            // bit 1 = advanced colour enabled, bit 2 = wide colour enforced (that's SDR wide gamut, not HDR)
            bool enabled = (info.value & 0x2) != 0;
            bool wideColorEnforced = (info.value & 0x4) != 0;
            return enabled && !wideColorEnforced;
        }

        private static string? GetMonitorDeviceName(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;

            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return null;

            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            return GetMonitorInfo(monitor, ref info) ? info.szDevice : null;
        }

        // ---------------- Win32 ----------------

        private const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_RATIONAL
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        // 64 bytes; the mode union isn't read here, so it's just padding
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct DISPLAYCONFIG_MODE_INFO
        {
            public uint infoType;
            public uint id;
            public LUID adapterId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public uint type;
            public uint size;
            public LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint value;
            public uint colorEncoding;
            public uint bitsPerColorChannel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);
    }
}
