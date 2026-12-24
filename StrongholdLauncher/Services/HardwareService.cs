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
        var profile = new HardwareProfile
        {
            CpuName = ReadCpuName(),
            LogicalCores = Environment.ProcessorCount,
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
        profile.VulkanAvailable = CheckDllExistsInSystem("vulkan-1.dll", x86Wow64: false);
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
        sb.AppendLine($"CPU: {p.CpuName} ({p.LogicalCores} threads)");
        sb.AppendLine($"SIMD: SSE2={p.SupportsSse2} AVX={p.SupportsAvx} AVX2={p.SupportsAvx2} AVX-512={p.SupportsAvx512} (Best={p.DetectedBestCpuTier})");
        sb.AppendLine($"RAM: {p.TotalRamBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB");
        sb.AppendLine($"Vulkan: {p.VulkanAvailable} | VC++2010x86: {p.HasVc2010X86} | d3dx9_41: {p.HasD3dx9_41} | d3dx9_43: {p.HasD3dx9_43}");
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
                        var vName = desc.VendorId switch
                        {
                            0x10DE => "NVIDIA",
                            0x1002 => "AMD",
                            0x8086 => "Intel",
                            _ => $"0x{desc.VendorId:X4}"
                        };
                        var drv = drivers.TryGetValue(desc.Description.Trim(), out var d) ? d : "";
                        list.Add(new GpuInfo
                        {
                            Name = desc.Description.Trim(),
                            Vendor = vName,
                            VendorId = desc.VendorId,
                            DeviceId = desc.DeviceId,
                            DedicatedVramBytes = (long)desc.DedicatedVideoMemory,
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
