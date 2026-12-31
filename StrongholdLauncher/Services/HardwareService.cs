using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Microsoft.Win32;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

/// <summary>
/// Detects CPU SIMD tier (AVX-512 / AVX2 / SSE2), GPUs via DXGI (Win 7+ safe, no WMI hang),
/// RAM, Vulkan availability, and DirectX/VC++ redistributables.
/// </summary>
public sealed class HardwareService
{
    public HardwareProfile Detect()
    {
        var monitors = EnumerateMonitors();
        var primaryMon = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
        var (monW, monH, monHz) = primaryMon != null
            ? (primaryMon.Width, primaryMon.Height, primaryMon.RefreshHz)
            : ReadPrimaryDisplayMode();
        var physCores = ReadPhysicalCoreCount();
        var profile = new HardwareProfile
        {
            CpuName = ReadCpuName(),
            PhysicalCores = physCores > 0 ? physCores : Math.Max(1, Environment.ProcessorCount / 2),
            LogicalCores = Environment.ProcessorCount,
            PrimaryMonitorWidth = monW,
            PrimaryMonitorHeight = monH,
            PrimaryMonitorRefreshHz = monHz,
            Monitors = monitors,
            SupportsSse2 = Sse2.IsSupported,
            SupportsAvx = Avx.IsSupported,
            SupportsAvx2 = Avx2.IsSupported,
            SupportsAvx512 = Avx512F.IsSupported,
            TotalRamBytes = ReadTotalRam(),
            OsDescription = RuntimeInformation.OSDescription,
        };

        profile.DetectedBestCpuTier = profile.SupportsAvx512
            ? CpuTier.Avx512
            : profile.SupportsAvx2
                ? CpuTier.Avx2
                : CpuTier.Sse2;

        profile.Gpus = EnumerateGpusDxgi();
        var vkReport = VulkanProbeService.Probe(profile.Gpus);
        profile.VulkanReport = vkReport;
        profile.HasVulkan64Loader = vkReport.HasLoader64;
        profile.HasVulkan32Loader = vkReport.HasLoader32;
        profile.VulkanAvailable = vkReport.IsCompatible;
        profile.HasVc2010X86 = CheckDllExistsInSystem("msvcr100.dll", x86Wow64: true);
        profile.HasD3dx9_41 = CheckDllExistsInSystem("d3dx9_41.dll", x86Wow64: true);
        profile.HasD3dx9_43 = CheckDllExistsInSystem("d3dx9_43.dll", x86Wow64: true);
        return profile;
    }

    public CpuTier ResolveEffectiveTier(CpuTier selected, HardwareProfile profile)
    {
        if (selected == CpuTier.Auto) return profile.DetectedBestCpuTier;
        if (selected == CpuTier.Avx512 && !profile.SupportsAvx512) return profile.DetectedBestCpuTier;
        if (selected == CpuTier.Avx2 && !profile.SupportsAvx2) return CpuTier.Sse2;
        return selected;
    }

    public string BuildDiagnosticReport(HardwareProfile p, string gameDir, string gameVersion, string launcherVersion)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Launcher Version: {launcherVersion}");
        sb.AppendLine($"Game Version: {gameVersion}");
        sb.AppendLine($"OS: {p.OsDescription}");
        sb.AppendLine($"CPU: {p.CpuName} ({p.PhysicalCores} cores / {p.LogicalCores} threads)");
        sb.AppendLine($"Display: {p.PrimaryMonitorWidth}x{p.PrimaryMonitorHeight} @ {p.PrimaryMonitorRefreshHz}Hz");
        sb.AppendLine($"SIMD: SSE2={p.SupportsSse2} AVX={p.SupportsAvx} AVX2={p.SupportsAvx2} AVX-512={p.SupportsAvx512} (Best={p.DetectedBestCpuTier})");
        sb.AppendLine($"RAM: {p.TotalRamBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB");
        sb.AppendLine($"Vulkan: {p.VulkanAvailable} (Loader64={p.HasVulkan64Loader}, Loader32={p.HasVulkan32Loader}) | VC++2010x86: {p.HasVc2010X86} | d3dx9_41: {p.HasD3dx9_41} | d3dx9_43: {p.HasD3dx9_43}");
        if (p.VulkanReport != null)
        {
            sb.AppendLine($"Vulkan Tier: Best={p.VulkanReport.BestAvailableTier} | V2.4Ok={p.VulkanReport.IsDxvk24Compatible} | V3.1Ok={p.VulkanReport.IsCompatible}");
            if (!string.IsNullOrWhiteSpace(p.VulkanReport.LoaderVersionText))
                sb.AppendLine($"Vulkan Loader: {p.VulkanReport.LoaderVersionText}");
            if (!string.IsNullOrWhiteSpace(p.VulkanReport.ProbeError))
                sb.AppendLine($"Vulkan Probe Error: {p.VulkanReport.ProbeError}");
            foreach (var vd in p.VulkanReport.Devices)
                sb.AppendLine($"Vulkan Device: {vd.Name} ({vd.DeviceType}, API={vd.ApiVersionText}, LoadStoreOpNone={vd.HasLoadStoreOpNone}, Maintenance5={vd.HasMaintenance5}, V2.4Ok={vd.IsDxvk24Compatible}, Compatible={vd.IsDxvkCompatible})");
        }
        foreach (var g in p.Gpus)
            sb.AppendLine($"GPU: {g.Name} ({g.Vendor}, VRAM={g.VramDisplay}, VendorId=0x{g.VendorId:X4}, Driver={g.DriverVersion})");

        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            AppendLogTail(sb, "sh2perf.log", Path.Combine(gameDir, "sh2perf.log"), 80);
            AppendLogTail(sb, "StrongholdLegends_d3d9.log", Path.Combine(gameDir, "StrongholdLegends_d3d9.log"), 40);
        }
        AppendLogTail(sb, "launcher errors.log", TelemetryService.ErrorLogPath, 40);

        var text = sb.ToString();
        return text.Length > 60000 ? text[^60000..] : text;
    }

    private static void AppendLogTail(StringBuilder sb, string label, string path, int linesCount)
    {
        if (!File.Exists(path)) return;
        sb.AppendLine($"--- {label} (tail) ---");
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var ring = new Queue<string>(linesCount + 1);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (ring.Count >= linesCount) ring.Dequeue();
                ring.Enqueue(line);
            }
            foreach (var l in ring)
                sb.AppendLine(l);
        }
        catch (Exception ex) { sb.AppendLine($"[log read error: {ex.Message}]"); }
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "نامشخص";
        }
        catch { return "نامشخص"; }
    }

    internal static string[] GetMissingLegacyDirectX(string gameDir, string? executableDir = null) =>
        new[] { "d3dx9_41.dll", "d3dx9_43.dll" }
            .Where(dll => !CheckDllExistsInSystem(dll, x86Wow64: true)
                && (string.IsNullOrWhiteSpace(gameDir) || !File.Exists(Path.Combine(gameDir, dll)))
                && (string.IsNullOrWhiteSpace(executableDir) || !File.Exists(Path.Combine(executableDir, dll))))
            .ToArray();

    private static bool CheckDllExistsInSystem(string dllName, bool x86Wow64)
    {
        var dir = x86Wow64 && Environment.Is64BitOperatingSystem
            ? Environment.GetFolderPath(Environment.SpecialFolder.SystemX86)
            : Environment.GetFolderPath(Environment.SpecialFolder.System);
        return File.Exists(Path.Combine(dir, dllName));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private static long ReadTotalRam()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref ms) ? (long)ms.ullTotalPhys : 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint returnLength);

    private static int ReadPhysicalCoreCount()
    {
        try
        {
            uint len = 0;
            GetLogicalProcessorInformation(IntPtr.Zero, ref len);
            if (len == 0 || len > 262144) return 0;
            var buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformation(buf, ref len)) return 0;
                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION: 32 bytes on x64, 24 bytes on x86; Relationship is at offset sizeof(nuint)
                int entrySize = IntPtr.Size == 8 ? 32 : 24;
                int relOffset = IntPtr.Size;
                int count = (int)(len / (uint)entrySize);
                int cores = 0;
                for (int i = 0; i < count; i++)
                {
                    if (Marshal.ReadInt32(buf, i * entrySize + relOffset) == 0) // RelationProcessorCore
                        cores++;
                }
                return cores;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return 0; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    private static (int w, int h, int hz) ReadPrimaryDisplayMode()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(null, -1 /* ENUM_CURRENT_SETTINGS */, ref dm) && dm.dmPelsWidth >= 640 && dm.dmPelsHeight >= 480)
                return (dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency > 0 ? dm.dmDisplayFrequency : 60);
        }
        catch { }
        return (1920, 1080, 60);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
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

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    public static List<DisplayMonitorInfo> EnumerateMonitors()
    {
        var list = new List<DisplayMonitorInfo>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
                if (!GetMonitorInfoW(hMon, ref mi)) return true;

                var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                int w = Math.Max(640, mi.rcMonitor.right - mi.rcMonitor.left);
                int h = Math.Max(480, mi.rcMonitor.bottom - mi.rcMonitor.top);
                int hz = 60;
                if (EnumDisplaySettingsW(mi.szDevice, -1 /* ENUM_CURRENT_SETTINGS */, ref dm) && dm.dmPelsWidth >= 640 && dm.dmPelsHeight >= 480)
                {
                    w = dm.dmPelsWidth;
                    h = dm.dmPelsHeight;
                    if (dm.dmDisplayFrequency > 0) hz = dm.dmDisplayFrequency;
                }

                var rates = new HashSet<int> { hz };
                var mode = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                for (int i = 0; EnumDisplaySettingsW(mi.szDevice, i, ref mode); i++)
                {
                    if (mode.dmPelsWidth == w && mode.dmPelsHeight == h && mode.dmDisplayFrequency >= 30 && mode.dmDisplayFrequency <= 500)
                        rates.Add(mode.dmDisplayFrequency);
                }

                var friendly = string.Empty;
                try
                {
                    var dd = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
                    if (EnumDisplayDevicesW(mi.szDevice, 0, ref dd, 0) && !string.IsNullOrWhiteSpace(dd.DeviceString))
                    {
                        var ds = dd.DeviceString.Trim();
                        if (!ds.Equals("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase) &&
                            !ds.Equals("Generic Non-PnP Monitor", StringComparison.OrdinalIgnoreCase))
                            friendly = ds;
                    }
                }
                catch { }

                list.Add(new DisplayMonitorInfo
                {
                    DeviceName = mi.szDevice,
                    FriendlyName = friendly,
                    IsPrimary = (mi.dwFlags & 1) != 0,
                    Width = w,
                    Height = h,
                    RefreshHz = hz,
                    BoundsX = mi.rcMonitor.left,
                    BoundsY = mi.rcMonitor.top,
                    SupportedRefreshRates = rates.OrderByDescending(r => r).ToList()
                });
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        // Keep primary first, then left-to-right by desktop coordinate
        var ordered = list
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.BoundsX)
            .ThenBy(m => m.BoundsY)
            .ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Index = i + 1;
        return ordered;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr obj);

    private static List<GpuInfo> EnumerateGpusDxgi()
    {
        var list = new List<GpuInfo>();
        var seen = new HashSet<(uint VendorId, uint DeviceId, long Vram, string Name)>();
        var drivers = ReadGpuDriverVersions();
        IntPtr factory = IntPtr.Zero;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref iid, out factory) < 0 || factory == IntPtr.Zero)
                return list;

            var fVt = Marshal.ReadIntPtr(factory);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(Marshal.ReadIntPtr(fVt, 12 * IntPtr.Size));

            for (uint i = 0; i < 8; i++)
            {
                if (enumAdapters1(factory, i, out var adapter) < 0 || adapter == IntPtr.Zero)
                    break;
                try
                {
                    var aVt = Marshal.ReadIntPtr(adapter);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(Marshal.ReadIntPtr(aVt, 10 * IntPtr.Size));
                    if (getDesc1(adapter, out var desc) >= 0)
                    {
                        // Skip Microsoft Basic Render Driver (DXGI_ADAPTER_FLAG_SOFTWARE = 2)
                        if ((desc.Flags & 2) != 0) continue;
                        var gpuName = desc.Description.Trim();
                        var vram = (long)desc.DedicatedVideoMemory;
                        // Deduplicate indirect/virtual display adapters that alias the same physical GPU
                        if (!seen.Add((desc.VendorId, desc.DeviceId, vram, gpuName.ToUpperInvariant())))
                            continue;
                        var vName = desc.VendorId switch
                        {
                            0x10DE => "NVIDIA",
                            0x1002 => "AMD",
                            0x8086 => "Intel",
                            _ => $"0x{desc.VendorId:X4}"
                        };
                        var drv = drivers.TryGetValue(gpuName, out var d) ? d : "";
                        list.Add(new GpuInfo
                        {
                            Name = gpuName,
                            Vendor = vName,
                            VendorId = desc.VendorId,
                            DeviceId = desc.DeviceId,
                            DedicatedVramBytes = vram,
                            SharedSystemMemoryBytes = (long)desc.SharedSystemMemory,
                            DriverVersion = drv,
                            IsPrimary = list.Count == 0
                        });
                    }
                }
                finally
                {
                    var aVt = Marshal.ReadIntPtr(adapter);
                    var rel = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(Marshal.ReadIntPtr(aVt, 2 * IntPtr.Size));
                    rel(adapter);
                }
            }
        }
        catch (Exception ex) { TelemetryService.Instance.LogLocalOnly("warning", "launcher", "dxgi_enum_error", "DXGI GPU enumeration failed", ex); }
        finally
        {
            if (factory != IntPtr.Zero)
            {
                var fVt = Marshal.ReadIntPtr(factory);
                var rel = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(Marshal.ReadIntPtr(fVt, 2 * IntPtr.Size));
                rel(factory);
            }
        }
        return list;
    }

    private static Dictionary<string, string> ReadGpuDriverVersions()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root == null) return map;
            foreach (var sub in root.GetSubKeyNames())
            {
                if (sub.Length != 4) continue;
                using var k = root.OpenSubKey(sub);
                var desc = k?.GetValue("DriverDesc") as string;
                var ver = k?.GetValue("DriverVersion") as string;
                if (!string.IsNullOrWhiteSpace(desc) && !string.IsNullOrWhiteSpace(ver))
                    map[desc.Trim()] = ver.Trim();
            }
        }
        catch (Exception ex) { TelemetryService.Instance.LogLocalOnly("warning", "launcher", "dxgi_enum_error", "DXGI GPU enumeration failed", ex); }
        return map;
    }
}
