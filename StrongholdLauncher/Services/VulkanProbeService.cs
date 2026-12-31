using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

/// <summary>
/// Probes real Vulkan loader/device capabilities via vulkan-1.dll (API version + mandatory DXVK 3.x extensions)
/// instead of only checking whether vulkan-1.dll exists on disk.
/// </summary>
public static class VulkanProbeService
{
    private const uint VkApiVersion1_0 = (1u << 22);
    private const uint VkApiVersion1_3 = (1u << 22) | (3u << 12);
    private const uint VkApiVersion1_4 = (1u << 22) | (4u << 12);
    private const int VkSuccess = 0;
    private const int VkIncomplete = 5;
    private const int VkStructureTypeApplicationInfo = 0;
    private const int VkStructureTypeInstanceCreateInfo = 1;
    private const int VkExtNameMaxLength = 256;
    private const int VkExtPropsStructSize = 260; // char extensionName[256] + uint32_t specVersion

    private const string ExtLoadStoreOpNone = "VK_KHR_load_store_op_none";
    private const string ExtMaintenance5 = "VK_KHR_maintenance5";

    private static IntPtr _vulkanLib;
    private static readonly object LoadLock = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct VkApplicationInfo
    {
        public int sType;
        public IntPtr pNext;
        public IntPtr pApplicationName;
        public uint applicationVersion;
        public IntPtr pEngineName;
        public uint engineVersion;
        public uint apiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkInstanceCreateInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public IntPtr pApplicationInfo;
        public uint enabledLayerCount;
        public IntPtr ppEnabledLayerNames;
        public uint enabledExtensionCount;
        public IntPtr ppEnabledExtensionNames;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr VkGetInstanceProcAddrDelegate(IntPtr instance, [MarshalAs(UnmanagedType.LPStr)] string name);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VkEnumerateInstanceVersionDelegate(out uint pApiVersion);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VkCreateInstanceDelegate(ref VkInstanceCreateInfo pCreateInfo, IntPtr pAllocator, out IntPtr pInstance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VkDestroyInstanceDelegate(IntPtr instance, IntPtr pAllocator);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VkEnumeratePhysicalDevicesDelegate(IntPtr instance, ref uint pPhysicalDeviceCount, IntPtr pPhysicalDevices);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VkGetPhysicalDevicePropertiesDelegate(IntPtr physicalDevice, IntPtr pProperties);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VkEnumerateDeviceExtensionPropertiesDelegate(IntPtr physicalDevice, IntPtr pLayerName, ref uint pPropertyCount, IntPtr pProperties);

    public static string FormatVulkanVersion(uint raw)
    {
        uint major = (raw >> 22) & 0x7Fu;
        uint minor = (raw >> 12) & 0x3FFu;
        uint patch = raw & 0xFFFu;
        return $"{major}.{minor}.{patch}";
    }

    public static VulkanCompatibilityReport Probe(IReadOnlyList<GpuInfo> dxgiGpus)
    {
        var hasLoader64 = LoaderExists(x86Wow64: false);
        var hasLoader32 = Environment.Is64BitOperatingSystem ? LoaderExists(x86Wow64: true) : hasLoader64;

        var devices = new List<VulkanDeviceReport>();
        uint loaderVersion = 0;
        string? probeError = null;

        var currentArchLoaderExists = IntPtr.Size == 8 ? hasLoader64 : hasLoader32;
        if (currentArchLoaderExists)
        {
            try
            {
                (loaderVersion, probeError) = EnumerateDevicesNative(devices);
            }
            catch (Exception ex)
            {
                probeError = ex.Message;
            }
        }

        var report = Evaluate(hasLoader64, hasLoader32, devices, dxgiGpus, probeError);
        if (loaderVersion > 0)
            report.LoaderVersionText = FormatVulkanVersion(loaderVersion);
        return report;
    }

    internal static VulkanCompatibilityReport Evaluate(
        bool hasLoader64,
        bool hasLoader32,
        IReadOnlyList<VulkanDeviceReport> devices,
        IReadOnlyList<GpuInfo> dxgiGpus,
        string? probeError = null)
    {
        var report = new VulkanCompatibilityReport
        {
            HasLoader64 = hasLoader64,
            HasLoader32 = hasLoader32,
            ProbeError = probeError,
            Devices = devices.ToList()
        };

        var hwDevices = devices.Where(d => d.IsHardware).ToList();
        var compatible = hwDevices
            .Where(d => d.IsDxvkCompatible)
            .OrderByDescending(d => DeviceTypeRank(d.DeviceType))
            .ThenByDescending(d => d.ApiVersionRaw)
            .ToList();

        if (!hasLoader32)
        {
            report.IsCompatible = false;
            report.HasOnlyOutdatedDriverIssue = true;
            report.StatusBadgeText = "Vulkan ✕";
            report.UserMessageFa = BuildMissingLoaderMessage(dxgiGpus, missing32BitOnly: hasLoader64);
            return report;
        }

        if (compatible.Count > 0)
        {
            var best = compatible[0];
            report.IsCompatible = true;
            report.IsDxvk24Compatible = true;
            report.BestAvailableTier = DxvkTier.V3_1;
            report.PreferredDeviceName = best.Name;
            report.PreferredDeviceApiVersion = best.ApiVersionText;
            report.StatusBadgeText = $"Vulkan {MajorMinor(best.ApiVersionRaw)} ✓";
            return report;
        }

        // If native probing couldn't run because of an unexpected loader error and found zero devices,
        // avoid falsely claiming the driver lacks Vulkan 1.3; still surface the issue clearly.
        if (hwDevices.Count == 0)
        {
            report.IsCompatible = false;
            report.HasOnlyOutdatedDriverIssue = true;
            report.StatusBadgeText = "Vulkan ✕";
            report.UserMessageFa = BuildNoDeviceMessage(dxgiGpus, probeError);
            return report;
        }

        report.IsCompatible = false;
        report.HasOnlyOutdatedDriverIssue = true;
        report.StatusBadgeText = "Vulkan ✕";

        var compat24 = hwDevices
            .Where(d => d.IsDxvk24Compatible)
            .OrderByDescending(d => DeviceTypeRank(d.DeviceType))
            .ThenByDescending(d => d.ApiVersionRaw)
            .ToList();
        if (compat24.Count > 0)
        {
            report.IsDxvk24Compatible = true;
            report.BestAvailableTier = DxvkTier.V2_4;
            report.FallbackDeviceName = compat24[0].Name;
            report.FallbackDeviceApiVersion = compat24[0].ApiVersionText;
        }

        var bestCandidate = hwDevices
            .OrderByDescending(d => DeviceTypeRank(d.DeviceType))
            .ThenByDescending(d => d.ApiVersionRaw)
            .First();
        report.PreferredDeviceName = bestCandidate.Name;
        report.PreferredDeviceApiVersion = bestCandidate.ApiVersionText;
        report.UserMessageFa = BuildIncompatibleDevicesMessage(hwDevices, dxgiGpus);
        return report;
    }

    internal static bool IsGtx750TiPreferred(VulkanCompatibilityReport? report) =>
        report != null && report.Devices.Any(device =>
            device.VendorId == 0x10DE && device.DeviceId == 0x1380 &&
            string.Equals(device.Name, report.PreferredDeviceName, StringComparison.OrdinalIgnoreCase));

    public static VulkanDeviceReport CreateDeviceReport(
        string name,
        uint vendorId,
        uint deviceId,
        uint deviceType,
        uint apiVersionRaw,
        uint driverVersionRaw,
        ISet<string> extensions)
    {
        bool supports13 = apiVersionRaw >= VkApiVersion1_3;
        bool is14OrNewer = apiVersionRaw >= VkApiVersion1_4;
        return new VulkanDeviceReport
        {
            Name = name,
            VendorId = vendorId,
            DeviceId = deviceId,
            DeviceType = MapDeviceType(deviceType),
            ApiVersionRaw = apiVersionRaw,
            ApiVersionText = FormatVulkanVersion(apiVersionRaw),
            DriverVersionRaw = driverVersionRaw,
            SupportsVulkan13 = supports13,
            HasLoadStoreOpNone = is14OrNewer || extensions.Contains(ExtLoadStoreOpNone),
            HasMaintenance5 = is14OrNewer || extensions.Contains(ExtMaintenance5)
        };
    }

    private static string BuildMissingLoaderMessage(IReadOnlyList<GpuInfo> dxgiGpus, bool missing32BitOnly)
    {
        var primary = SelectPrimaryGpuForMessage(dxgiGpus);
        var gpuHint = primary != null
            ? $"\nکارت گرافیک شناسایی‌شده: {primary.Name}" + (!string.IsNullOrWhiteSpace(primary.DriverVersion) ? $" (درایور {primary.DriverVersion})" : "")
            : string.Empty;
        var detail = missing32BitOnly
            ? "فایل سیستمی ۳۲بیتی vulkan-1.dll (در پوشه SysWOW64) یافت نشد. بازی Stronghold Legends نسخه ۳۲بیتی است و برای اجرا به درایور گرافیک با پشتیبانی Vulkan ۳۲بیتی نیاز دارد."
            : "کتابخانه سیستمی Vulkan (vulkan-1.dll) روی سیستم شما یافت نشد یا درایور کارت گرافیک به‌درستی نصب نشده است.";
        return $"{detail}{gpuHint}\n\nراه‌حل: درایور کارت گرافیک خود ({VendorAdvice(primary)}) را از سایت رسمی سازنده دانلود و نصب کنید، سپس روی «بررسی مجدد» بزنید.";
    }

    private static string BuildNoDeviceMessage(IReadOnlyList<GpuInfo> dxgiGpus, string? probeError)
    {
        var primary = SelectPrimaryGpuForMessage(dxgiGpus);
        var gpuHint = primary != null
            ? $"\nکارت گرافیک شناسایی‌شده: {primary.Name}" + (!string.IsNullOrWhiteSpace(primary.DriverVersion) ? $" (درایور {primary.DriverVersion})" : "")
            : string.Empty;
        var errLine = !string.IsNullOrWhiteSpace(probeError) ? $"\nجزئیات فنی: {probeError}" : string.Empty;
        return $"هیچ کارت گرافیک سازگار با Vulkan روی سیستم شناسایی نشد.{gpuHint}{errLine}\n\nراه‌حل: آخرین نسخه رسمی درایور کارت گرافیک ({VendorAdvice(primary)}) را نصب کنید و سیستم را یک‌بار ری‌استارت نمایید.";
    }

    private static string BuildIncompatibleDevicesMessage(IReadOnlyList<VulkanDeviceReport> hwDevices, IReadOnlyList<GpuInfo> dxgiGpus)
    {
        var sb = new StringBuilder();
        sb.AppendLine("نسخه Vulkan یا درایور کارت گرافیک شما برای موتور گرافیکی جدید بازی (DXVK v3.1.1) قدیمی است و ممکن است بازی هنگام اجرا بسته شود:");
        sb.AppendLine();

        foreach (var d in hwDevices.OrderByDescending(x => DeviceTypeRank(x.DeviceType)))
        {
            var dxgiMatch = dxgiGpus.FirstOrDefault(g =>
                g.VendorId == d.VendorId && g.DeviceId == d.DeviceId);
            var drvText = dxgiMatch != null && !string.IsNullOrWhiteSpace(dxgiMatch.DriverVersion)
                ? $" | درایور: {dxgiMatch.DriverVersion}"
                : string.Empty;

            var missing = new List<string>();
            if (!d.SupportsVulkan13) missing.Add("Vulkan 1.3");
            if (!d.HasLoadStoreOpNone) missing.Add(ExtLoadStoreOpNone);
            if (!d.HasMaintenance5) missing.Add(ExtMaintenance5);

            var reason = missing.Count > 0 ? string.Join("، ", missing) : "قابلیت‌های مورد نیاز DXVK";
            sb.AppendLine($"• {d.Name} (Vulkan {d.ApiVersionText}{drvText}) — فاقد: {reason}");
        }

        var preferred = SelectPrimaryGpuForMessage(dxgiGpus);
        sb.AppendLine();
        sb.Append($"راه‌حل: درایور کارت گرافیک اصلی خود ({VendorAdvice(preferred)}) را به آخرین نسخه رسمی آپدیت کنید (برای کارت‌های NVIDIA درایور شاخه 575 به بالا پیشنهاد می‌شود)، سپس روی «بررسی مجدد» بزنید.");
        return sb.ToString();
    }

    private static GpuInfo? SelectPrimaryGpuForMessage(IReadOnlyList<GpuInfo> dxgiGpus)
        => dxgiGpus.OrderBy(g => g.IsIntegrated ? 1 : 0).ThenByDescending(g => g.DedicatedVramBytes).FirstOrDefault();

    private static string VendorAdvice(GpuInfo? gpu) => gpu?.VendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        _ => "NVIDIA / AMD / Intel"
    };

    private static int DeviceTypeRank(string type) => type switch
    {
        "Discrete" => 3,
        "Integrated" => 2,
        "Virtual" => 1,
        _ => 0
    };

    private static string MapDeviceType(uint type) => type switch
    {
        1 => "Integrated",
        2 => "Discrete",
        3 => "Virtual",
        4 => "Cpu",
        _ => "Other"
    };

    private static string MajorMinor(uint raw)
    {
        uint major = (raw >> 22) & 0x7Fu;
        uint minor = (raw >> 12) & 0x3FFu;
        return $"{major}.{minor}";
    }

    private static bool LoaderExists(bool x86Wow64)
    {
        var dir = x86Wow64 && Environment.Is64BitOperatingSystem
            ? Environment.GetFolderPath(Environment.SpecialFolder.SystemX86)
            : Environment.GetFolderPath(Environment.SpecialFolder.System);
        return File.Exists(Path.Combine(dir, "vulkan-1.dll"));
    }

    private static IntPtr EnsureVulkanLibraryLoaded()
    {
        lock (LoadLock)
        {
            if (_vulkanLib != IntPtr.Zero) return _vulkanLib;
            var fullPath = Path.Combine(Environment.SystemDirectory, "vulkan-1.dll");
            if (NativeLibrary.TryLoad(fullPath, out var h))
            {
                _vulkanLib = h;
                return h;
            }
            if (NativeLibrary.TryLoad("vulkan-1.dll", out var h2))
            {
                _vulkanLib = h2;
                return h2;
            }
            return IntPtr.Zero;
        }
    }

    private static (uint LoaderVersion, string? Error) EnumerateDevicesNative(List<VulkanDeviceReport> output)
    {
        var lib = EnsureVulkanLibraryLoaded();
        if (lib == IntPtr.Zero)
            return (0, "Unable to load vulkan-1.dll");

        if (!NativeLibrary.TryGetExport(lib, "vkGetInstanceProcAddr", out var gipaPtr) || gipaPtr == IntPtr.Zero)
            return (0, "vkGetInstanceProcAddr export missing");

        var getProc = Marshal.GetDelegateForFunctionPointer<VkGetInstanceProcAddrDelegate>(gipaPtr);

        uint loaderVer = VkApiVersion1_0;
        var enumVerPtr = getProc(IntPtr.Zero, "vkEnumerateInstanceVersion");
        if (enumVerPtr != IntPtr.Zero)
        {
            var enumVer = Marshal.GetDelegateForFunctionPointer<VkEnumerateInstanceVersionDelegate>(enumVerPtr);
            if (enumVer(out var detectedVer) == VkSuccess && detectedVer >= VkApiVersion1_0)
                loaderVer = detectedVer;
        }

        var createInstPtr = getProc(IntPtr.Zero, "vkCreateInstance");
        if (createInstPtr == IntPtr.Zero)
            return (loaderVer, "vkCreateInstance unavailable");
        var createInst = Marshal.GetDelegateForFunctionPointer<VkCreateInstanceDelegate>(createInstPtr);

        uint reqApi = loaderVer >= VkApiVersion1_3 ? VkApiVersion1_3 : loaderVer;
        var appNamePtr = Marshal.StringToCoTaskMemUTF8("StrongholdLauncherVulkanProbe");
        IntPtr instance = IntPtr.Zero;
        try
        {
            var appInfo = new VkApplicationInfo
            {
                sType = VkStructureTypeApplicationInfo,
                pNext = IntPtr.Zero,
                pApplicationName = appNamePtr,
                applicationVersion = 1,
                pEngineName = appNamePtr,
                engineVersion = 1,
                apiVersion = reqApi
            };

            var appInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<VkApplicationInfo>());
            try
            {
                Marshal.StructureToPtr(appInfo, appInfoPtr, fDeleteOld: false);
                var createInfo = new VkInstanceCreateInfo
                {
                    sType = VkStructureTypeInstanceCreateInfo,
                    pNext = IntPtr.Zero,
                    flags = 0,
                    pApplicationInfo = appInfoPtr,
                    enabledLayerCount = 0,
                    ppEnabledLayerNames = IntPtr.Zero,
                    enabledExtensionCount = 0,
                    ppEnabledExtensionNames = IntPtr.Zero
                };

                int res = createInst(ref createInfo, IntPtr.Zero, out instance);
                if (res != VkSuccess && reqApi > VkApiVersion1_0)
                {
                    // Retry with 1.0 so older loaders still let us inspect each device's reported apiVersion.
                    appInfo.apiVersion = VkApiVersion1_0;
                    Marshal.StructureToPtr(appInfo, appInfoPtr, fDeleteOld: false);
                    res = createInst(ref createInfo, IntPtr.Zero, out instance);
                }
                if (res != VkSuccess || instance == IntPtr.Zero)
                    return (loaderVer, $"vkCreateInstance failed (VkResult={res})");
            }
            finally
            {
                Marshal.FreeHGlobal(appInfoPtr);
            }

            var enumDevsPtr = getProc(instance, "vkEnumeratePhysicalDevices");
            var getPropsPtr = getProc(instance, "vkGetPhysicalDeviceProperties");
            var enumExtsPtr = getProc(instance, "vkEnumerateDeviceExtensionProperties");
            var destroyInstPtr = getProc(instance, "vkDestroyInstance");

            try
            {
                if (enumDevsPtr == IntPtr.Zero || getPropsPtr == IntPtr.Zero)
                    return (loaderVer, "Vulkan device enumeration functions unavailable");

                var enumDevs = Marshal.GetDelegateForFunctionPointer<VkEnumeratePhysicalDevicesDelegate>(enumDevsPtr);
                var getProps = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDevicePropertiesDelegate>(getPropsPtr);
                var enumExts = enumExtsPtr != IntPtr.Zero
                    ? Marshal.GetDelegateForFunctionPointer<VkEnumerateDeviceExtensionPropertiesDelegate>(enumExtsPtr)
                    : null;

                uint count = 0;
                int devRes = enumDevs(instance, ref count, IntPtr.Zero);
                if ((devRes != VkSuccess && devRes != VkIncomplete) || count == 0)
                    return (loaderVer, devRes != VkSuccess && devRes != VkIncomplete ? $"vkEnumeratePhysicalDevices failed (VkResult={devRes})" : null);

                count = Math.Min(count, 16u);
                var devBuf = Marshal.AllocHGlobal((int)(count * IntPtr.Size));
                var propsBuf = Marshal.AllocHGlobal(1024);
                try
                {
                    devRes = enumDevs(instance, ref count, devBuf);
                    if (devRes != VkSuccess && devRes != VkIncomplete)
                        return (loaderVer, $"vkEnumeratePhysicalDevices failed (VkResult={devRes})");

                    var nameBytes = new byte[256];
                    for (uint i = 0; i < count; i++)
                    {
                        var pd = Marshal.ReadIntPtr(devBuf, (int)(i * IntPtr.Size));
                        if (pd == IntPtr.Zero) continue;

                        getProps(pd, propsBuf);
                        uint apiVer = unchecked((uint)Marshal.ReadInt32(propsBuf, 0));
                        uint drvVer = unchecked((uint)Marshal.ReadInt32(propsBuf, 4));
                        uint vendorId = unchecked((uint)Marshal.ReadInt32(propsBuf, 8));
                        uint deviceId = unchecked((uint)Marshal.ReadInt32(propsBuf, 12));
                        uint devType = unchecked((uint)Marshal.ReadInt32(propsBuf, 16));
                        Marshal.Copy(IntPtr.Add(propsBuf, 20), nameBytes, 0, nameBytes.Length);
                        int nul = Array.IndexOf(nameBytes, (byte)0);
                        var name = Encoding.UTF8.GetString(nameBytes, 0, nul >= 0 ? nul : nameBytes.Length).Trim();

                        var exts = ReadDeviceExtensions(enumExts, pd);
                        output.Add(CreateDeviceReport(name, vendorId, deviceId, devType, apiVer, drvVer, exts));
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(propsBuf);
                    Marshal.FreeHGlobal(devBuf);
                }

                return (loaderVer, null);
            }
            finally
            {
                if (destroyInstPtr != IntPtr.Zero && instance != IntPtr.Zero)
                {
                    var destroyInst = Marshal.GetDelegateForFunctionPointer<VkDestroyInstanceDelegate>(destroyInstPtr);
                    destroyInst(instance, IntPtr.Zero);
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(appNamePtr);
        }
    }

    private static HashSet<string> ReadDeviceExtensions(VkEnumerateDeviceExtensionPropertiesDelegate? enumExts, IntPtr pd)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (enumExts == null) return set;

        uint extCount = 0;
        int res = enumExts(pd, IntPtr.Zero, ref extCount, IntPtr.Zero);
        if ((res != VkSuccess && res != VkIncomplete) || extCount == 0) return set;

        extCount = Math.Min(extCount, 2048u);
        var buf = Marshal.AllocHGlobal((int)(extCount * VkExtPropsStructSize));
        try
        {
            res = enumExts(pd, IntPtr.Zero, ref extCount, buf);
            if (res != VkSuccess && res != VkIncomplete) return set;

            var nameBytes = new byte[VkExtNameMaxLength];
            for (uint i = 0; i < extCount; i++)
            {
                var entryPtr = IntPtr.Add(buf, (int)(i * VkExtPropsStructSize));
                Marshal.Copy(entryPtr, nameBytes, 0, nameBytes.Length);
                int nul = Array.IndexOf(nameBytes, (byte)0);
                if (nul > 0)
                    set.Add(Encoding.ASCII.GetString(nameBytes, 0, nul));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return set;
    }
}
