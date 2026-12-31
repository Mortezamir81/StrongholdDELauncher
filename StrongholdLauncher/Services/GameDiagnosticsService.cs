using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

public sealed class SessionDiagnosticReport
{
    public bool HasSh2PerfLog { get; set; }
    public bool HasD3d9Log { get; set; }
    public bool HasNonAsciiPath { get; set; }
    public int AnsiCodePage { get; set; }
    public int OriginalsInterfaceCount { get; set; }
    public int UiCacheFileCount { get; set; }
    public bool UiCacheHasFastIndex { get; set; }
    public long DxrendererSize { get; set; }
    public string DxrendererSha16 { get; set; } = string.Empty;
    public long D3d9Size { get; set; }
    public long Sh2PerfAsiSize { get; set; }
    public string GpuPreferenceReg { get; set; } = string.Empty;
    public int WindowsDpiScalePct { get; set; } = 100;

    public bool DxrendererHooked { get; set; }
    public bool UiScaleOn { get; set; }
    public bool UiScaleUnexpectedCode { get; set; }
    public bool UiScaleFirstRectScaled { get; set; }
    public Dictionary<string, string> UiScaleAtlases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string DxvkVersion { get; set; } = string.Empty;
    public string DxvkAdapter { get; set; } = string.Empty;
    public string DxvkDriver { get; set; } = string.Empty;
    public string DxvkLockBypass { get; set; } = string.Empty;
    public string D3d9Mode { get; set; } = "unknown";
    public string DxvkVariantMatched { get; set; } = string.Empty;
    public string RendererBackend { get; set; } = "unknown";
    public List<string> DxvkEffectiveCacheFlags { get; set; } = [];
    public int DxvkWarnCount { get; set; }
    public int DxvkErrCount { get; set; }
    public bool SsaaEnabledInLog { get; set; }
    public int SsaaVkInstCalls { get; set; } = -1;
    public int SsaaVkDevCalls { get; set; } = -1;
    public int SsaaPipesTotal { get; set; } = -1;
    public bool SsaaZeroCallWarning { get; set; }
    public bool ForceSampleRateShadingInConf { get; set; }
    public bool HasDuplicateDxvkCacheKey { get; set; }
    public List<string> IniMissingSections { get; set; } = [];

    public string FastPostTarget { get; set; } = string.Empty;
    public string DpiAwareness { get; set; } = string.Empty;
    public bool PersianInitOk { get; set; }
    public int ParsedResW { get; set; }
    public int ParsedResH { get; set; }
    public int ParsedRefreshHz { get; set; }
    public int ParsedMsaa { get; set; }

    public List<string> Anomalies { get; set; } = [];
    public string AnomalySignature => Anomalies.Count == 0
        ? string.Empty
        : string.Join(",", Anomalies.OrderBy(a => a, StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Collects zero-effort, privacy-safe game session diagnostics (sh2perf.log, DXVK log,
/// GraphicsSettings.xml, dxvk.conf, sanitized sh2perf.ini, path encoding &amp; file integrity checks)
/// so issues like broken UI scaling or GPU driver mismatches are captured automatically without
/// asking players to manually hunt for log files.
/// </summary>
public static class GameDiagnosticsService
{
    private static readonly Regex UiScaleAtlasRx = new(
        @"^ui scale:\s+interface\\([^\s]+\.(?:png|jpg|tga|bmp))\s+(\d+x)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DisplayModeRx = new(
        @"mode=(\d+)x(\d+).*?(?:finalHz=(\d+)|Hz=(\d+))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FastPostTargetRx = new(
        @"fastpost:\s+1x post/HUD target\s+(\d+)x(\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Sh2HighlightRx = new(
        @"ui scale:|ui scale diag:|dxrenderer|display:|fastpost:|dxvk|persian:|path:|env:|d3d9 mode:|ini:|ssshadow:|ssaa:|amdvlk|lastStage=|CRASH\?|error|warn|unexpected|not hooked|missing|FAILED",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SsaaHookRx = new(
        @"ssaa:\s+Vulkan selective sample-shading hook installed\s+\(iat=\d+\s+vkInst=(\d+)\s+vkDev=(\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SsaaSummaryRx = new(
        @"ssaa:\s+summary\s+getInst=(\d+)\s+getDev=(\d+)\s+mods=(\d+)\s+total_pipes=(\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex D3dDiagAdapterRx = new(
        @"desc=""([^""]+)""\s+drv=""([^""]+)"".*?\bver=([^\s]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] RequiredCoreIniSections =
    [
        "modelcache", "lazytextures", "diagnostics", "preload", "uicache", "uiscale", "uitext", "engine"
    ];

    private static readonly Regex DxvkHighlightRx = new(
        @"^\s*(err|warn):|Skipping:|Found device:|Driver\s*:|DXVK:|cachedWriteOnlyBuffers|cachedDynamicBuffers|presentInterval|forceSampleRateShading|dpiAware",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UsersSegmentRx = new(
        @"(\\Users\\)([^\\]+)(\\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> SafeIniSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "graphics", "ssaa", "textures", "shadows", "shadowmap", "shadowcull",
        "animation", "uicache", "skinning", "engine", "nextgen", "display",
        "modelcache", "preload", "lazytextures", "camera", "diagnostics",
        "gameplay", "uiscale", "uitext", "persian", "launcher", "ai", "native"
    };

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    public static bool PathHasNonAscii(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var ch in path)
            if (ch > 127) return true;
        return false;
    }

    public static string RedactPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "(empty)";
        var redacted = UsersSegmentRx.Replace(path, "$1<user>$3");
        var tag = PathHasNonAscii(path) ? " [NON_ASCII]" : string.Empty;
        return redacted + tag;
    }

    public static int GetWindowsDpiScalePercent()
    {
        try
        {
            uint dpi = GetDpiForSystem();
            if (dpi >= 72 && dpi <= 480)
                return (int)Math.Round(dpi * 100.0 / 96.0);
        }
        catch { }
        return 100;
    }

    public static SessionDiagnosticReport AnalyzeGameDir(string gameDir, bool checkSessionLogs = true)
    {
        var sh2Path = Path.Combine(gameDir, "sh2perf.log");
        var d3d9Path = Path.Combine(gameDir, "StrongholdLegends_d3d9.log");
        string? sh2Text = checkSessionLogs ? ReadTextSafe(sh2Path, 160_000) : null;
        string? d3d9Text = checkSessionLogs ? ReadTextSafe(d3d9Path, 160_000) : null;

        var rep = AnalyzeLogTexts(sh2Text, d3d9Text, gameDir);
        rep.AnsiCodePage = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        rep.WindowsDpiScalePct = GetWindowsDpiScalePercent();

        var iniText = ReadTextSafe(Path.Combine(gameDir, "sh2perf.ini"), 64_000);
        var confText = ReadTextSafe(Path.Combine(gameDir, "dxvk.conf"), 32_000);
        AnalyzeConfigTexts(rep, iniText, confText);

        try
        {
            var origUi = Path.Combine(gameDir, "_remaster", "originals", "interface");
            rep.OriginalsInterfaceCount = Directory.Exists(origUi)
                ? Directory.EnumerateFiles(origUi, "*", SearchOption.AllDirectories).Count()
                : 0;
        }
        catch { }

        try
        {
            var uiCache = Path.Combine(gameDir, "uicache");
            if (Directory.Exists(uiCache))
            {
                rep.UiCacheFileCount = Directory.EnumerateFiles(uiCache, "*.dds").Count();
                rep.UiCacheHasFastIndex = File.Exists(Path.Combine(uiCache, "fastindex.dat"));
            }
        }
        catch { }

        try
        {
            var dxr = Path.Combine(gameDir, "dxrenderer.dll");
            if (File.Exists(dxr))
            {
                rep.DxrendererSize = new FileInfo(dxr).Length;
                using var fs = new FileStream(dxr, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                rep.DxrendererSha16 = Convert.ToHexString(SHA256.HashData(fs))[..16].ToLowerInvariant();
            }
            var d3d9 = Path.Combine(gameDir, "d3d9.dll");
            if (File.Exists(d3d9))
            {
                rep.D3d9Size = new FileInfo(d3d9).Length;
                rep.DxvkVariantMatched = MatchDxvkBundleVariant(gameDir, d3d9);
            }
            if (rep.D3d9Mode == "unknown" || rep.D3d9Mode == "dxvk")
            {
                if (rep.D3d9Size == 0)
                    rep.D3d9Mode = checkSessionLogs && rep.HasSh2PerfLog ? "native" : "missing";
                else if (rep.DxvkVariantMatched == "d3d9_v2.bin" || rep.DxvkVersion.Contains("v2.", StringComparison.OrdinalIgnoreCase) || rep.DxvkLockBypass == "v2.4.1")
                    rep.D3d9Mode = "dxvk_v2";
                else if (rep.DxvkVariantMatched == "d3d9_v3.bin" || rep.DxvkVersion.Contains("v3.", StringComparison.OrdinalIgnoreCase) || rep.DxvkLockBypass == "v3.1.1")
                    rep.D3d9Mode = "dxvk_v3";
                else
                    rep.D3d9Mode = "dxvk";
            }
            if (rep.D3d9Size == 0 && (rep.D3d9Mode == "native" || File.Exists(Path.Combine(gameDir, "_remaster", "dxvk", "d3d9_active_backup.bin"))))
            {
                if (rep.D3d9Mode == "missing" || rep.D3d9Mode == "unknown")
                    rep.D3d9Mode = "native";
                rep.DxvkVariantMatched = "none (native)";
            }
            rep.RendererBackend = ResolveRendererBackend(rep);
            var asi = Path.Combine(gameDir, "sh2perf.asi");
            if (File.Exists(asi)) rep.Sh2PerfAsiSize = new FileInfo(asi).Length;
        }
        catch { }

        try
        {
            var exe = Path.Combine(gameDir, "StrongholdLegends.exe");
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            var val = key?.GetValue(exe) as string;
            if (!string.IsNullOrWhiteSpace(val)) rep.GpuPreferenceReg = val;
        }
        catch { }

        if (checkSessionLogs && rep.HasSh2PerfLog && rep.OriginalsInterfaceCount < 50 && !rep.Anomalies.Contains("ORIGINALS_MISSING"))
            rep.Anomalies.Add("ORIGINALS_MISSING");

        return rep;
    }

    internal static string ResolveRendererBackend(SessionDiagnosticReport rep)
    {
        if (rep.D3d9Mode == "native" || (rep.D3d9Size == 0 && rep.DxvkVariantMatched == "none (native)"))
            return "native_d3d9";
        if (rep.DxvkVariantMatched == "d3d9_v3.bin" || rep.DxvkLockBypass == "v3.1.1" || rep.DxvkVersion.StartsWith("v3.1", StringComparison.OrdinalIgnoreCase))
            return "dxvk_3.1.1";
        if (rep.DxvkVariantMatched == "d3d9_v2.bin" || rep.DxvkLockBypass == "v2.4.1" || rep.DxvkVersion.StartsWith("v2.4", StringComparison.OrdinalIgnoreCase))
            return "dxvk_2.4.1";
        if (rep.D3d9Mode == "dxvk_v3") return "dxvk_v3";
        if (rep.D3d9Mode == "dxvk_v2") return "dxvk_v2";
        if (rep.D3d9Size > 0) return string.IsNullOrWhiteSpace(rep.DxvkVersion) ? "dxvk_custom" : $"dxvk_{rep.DxvkVersion.Trim()}";
        return "unknown";
    }

    private static string MatchDxvkBundleVariant(string gameDir, string d3d9Path)
    {
        try
        {
            var d3d9Hash = ComputeSha256Hex(d3d9Path);
            if (string.IsNullOrEmpty(d3d9Hash)) return string.Empty;
            var v3 = Path.Combine(gameDir, "_remaster", "dxvk", "d3d9_v3.bin");
            if (File.Exists(v3) && string.Equals(d3d9Hash, ComputeSha256Hex(v3), StringComparison.Ordinal))
                return "d3d9_v3.bin";
            var v2 = Path.Combine(gameDir, "_remaster", "dxvk", "d3d9_v2.bin");
            if (File.Exists(v2) && string.Equals(d3d9Hash, ComputeSha256Hex(v2), StringComparison.Ordinal))
                return "d3d9_v2.bin";
            return "custom";
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    internal static string FormatAdapterWithDriver(string adapter, string driver)
    {
        if (string.IsNullOrWhiteSpace(adapter)) return string.IsNullOrWhiteSpace(driver) ? "" : driver;
        if (string.IsNullOrWhiteSpace(driver)) return adapter;
        var suffix = $"({driver.Trim()})";
        return adapter.TrimEnd().EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? adapter.Trim()
            : $"{adapter.Trim()} {suffix}";
    }

    internal static void AnalyzeConfigTexts(SessionDiagnosticReport rep, string? iniText, string? dxvkConfText)
    {
        if (!string.IsNullOrWhiteSpace(iniText))
        {
            var foundSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in iniText.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
                    foundSections.Add(line[1..^1].Trim());
            }
            rep.IniMissingSections.Clear();
            foreach (var req in RequiredCoreIniSections)
                if (!foundSections.Contains(req))
                    rep.IniMissingSections.Add(req);
            if (rep.IniMissingSections.Count > 0 && !rep.Anomalies.Contains("INI_MISSING_CORE_SECTIONS"))
                rep.Anomalies.Add("INI_MISSING_CORE_SECTIONS");
        }

        if (!string.IsNullOrWhiteSpace(dxvkConfText))
        {
            int activeCacheLines = 0;
            foreach (var raw in dxvkConfText.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (Regex.IsMatch(line, @"^d3d9\.(?:cachedDynamicBuffers|cachedWriteOnlyBuffers)\s*=", RegexOptions.IgnoreCase))
                    activeCacheLines++;
                if (Regex.IsMatch(line, @"^d3d9\.forceSampleRateShading\s*=\s*true\b", RegexOptions.IgnoreCase))
                    rep.ForceSampleRateShadingInConf = true;
            }
            if (activeCacheLines > 1)
            {
                rep.HasDuplicateDxvkCacheKey = true;
                if (!rep.Anomalies.Contains("DXVK_DUPLICATE_CACHE_KEY"))
                    rep.Anomalies.Add("DXVK_DUPLICATE_CACHE_KEY");
            }
        }

        if (rep.ForceSampleRateShadingInConf && rep.SsaaEnabledInLog &&
            (rep.SsaaZeroCallWarning || (rep.SsaaVkInstCalls == 0 && rep.SsaaVkDevCalls == 0)) &&
            !rep.Anomalies.Contains("SSAA_VK_HOOK_MISSED"))
        {
            rep.Anomalies.Add("SSAA_VK_HOOK_MISSED");
        }
    }

    internal static SessionDiagnosticReport AnalyzeLogTexts(string? sh2Text, string? d3d9Text, string? gameDir = null)
    {
        var rep = new SessionDiagnosticReport
        {
            HasSh2PerfLog = !string.IsNullOrWhiteSpace(sh2Text),
            HasD3d9Log = !string.IsNullOrWhiteSpace(d3d9Text),
            HasNonAsciiPath = PathHasNonAscii(gameDir)
        };

        if (rep.HasNonAsciiPath)
            rep.Anomalies.Add("NON_ASCII_PATH");

        if (!string.IsNullOrWhiteSpace(sh2Text))
        {
            foreach (var raw in sh2Text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("dxrenderer.dll texture loads:", StringComparison.OrdinalIgnoreCase))
                    rep.DxrendererHooked = line.Contains(": hooked", StringComparison.OrdinalIgnoreCase);
                else if (line.StartsWith("ui scale: on", StringComparison.OrdinalIgnoreCase))
                    rep.UiScaleOn = true;
                else if (line.Contains("unexpected dxrenderer.dll code", StringComparison.OrdinalIgnoreCase))
                    rep.UiScaleUnexpectedCode = true;
                else if (line.StartsWith("ui scale: first rectangle scaled", StringComparison.OrdinalIgnoreCase))
                    rep.UiScaleFirstRectScaled = true;
                else if (line.StartsWith("persian: init ok", StringComparison.OrdinalIgnoreCase))
                    rep.PersianInitOk = true;
                else if (line.StartsWith("d3d9 mode:", StringComparison.OrdinalIgnoreCase))
                {
                    if (line.Contains("native", StringComparison.OrdinalIgnoreCase)) rep.D3d9Mode = "native";
                    else if (line.Contains("dxvk", StringComparison.OrdinalIgnoreCase) && rep.D3d9Mode == "unknown") rep.D3d9Mode = "dxvk";
                }
                else if (line.StartsWith("ssaa:", StringComparison.OrdinalIgnoreCase))
                {
                    rep.SsaaEnabledInLog = true;
                    if (line.Contains("WARNING - Vulkan hooks saw 0 calls", StringComparison.OrdinalIgnoreCase))
                        rep.SsaaZeroCallWarning = true;
                    var hm = SsaaHookRx.Match(line);
                    if (hm.Success)
                    {
                        if (int.TryParse(hm.Groups[1].Value, out var vi)) rep.SsaaVkInstCalls = vi;
                        if (int.TryParse(hm.Groups[2].Value, out var vd)) rep.SsaaVkDevCalls = vd;
                    }
                    var sm = SsaaSummaryRx.Match(line);
                    if (sm.Success)
                    {
                        if (int.TryParse(sm.Groups[1].Value, out var gi) && gi > 0) rep.SsaaVkInstCalls = Math.Max(rep.SsaaVkInstCalls, gi);
                        if (int.TryParse(sm.Groups[2].Value, out var gd) && gd > 0) rep.SsaaVkDevCalls = Math.Max(rep.SsaaVkDevCalls, gd);
                        if (int.TryParse(sm.Groups[4].Value, out var tp)) rep.SsaaPipesTotal = tp;
                    }
                }
                else if (line.StartsWith("display: PerMonitorV2", StringComparison.OrdinalIgnoreCase))
                    rep.DpiAwareness = line;
                else if (line.StartsWith("dxvk lock bypass: verified", StringComparison.OrdinalIgnoreCase))
                    rep.DxvkLockBypass = line.Contains("v2.4.1", StringComparison.OrdinalIgnoreCase) ? "v2.4.1"
                        : (line.Contains("v3.1.1", StringComparison.OrdinalIgnoreCase) ? "v3.1.1" : "verified");
                else if (line.StartsWith("d3d_diag adapter[0]:", StringComparison.OrdinalIgnoreCase))
                {
                    var adm = D3dDiagAdapterRx.Match(line);
                    if (adm.Success)
                    {
                        if (string.IsNullOrEmpty(rep.DxvkAdapter)) rep.DxvkAdapter = adm.Groups[1].Value.Trim();
                        if (string.IsNullOrEmpty(rep.DxvkDriver)) rep.DxvkDriver = $"{adm.Groups[2].Value.Trim()} {adm.Groups[3].Value.Trim()}";
                    }
                }
                else if (line.StartsWith("fastpost: 1x post/HUD target", StringComparison.OrdinalIgnoreCase))
                {
                    var fm = FastPostTargetRx.Match(line);
                    if (fm.Success)
                    {
                        rep.FastPostTarget = $"{fm.Groups[1].Value}x{fm.Groups[2].Value}";
                        if (rep.ParsedResW == 0 && int.TryParse(fm.Groups[1].Value, out var fw)) rep.ParsedResW = fw;
                        if (rep.ParsedResH == 0 && int.TryParse(fm.Groups[2].Value, out var fh)) rep.ParsedResH = fh;
                    }
                }
                else if (line.StartsWith("display: primary ", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("display: borderless secondary ", StringComparison.OrdinalIgnoreCase))
                {
                    var dm = DisplayModeRx.Match(line);
                    if (dm.Success)
                    {
                        if (int.TryParse(dm.Groups[1].Value, out var w)) rep.ParsedResW = w;
                        if (int.TryParse(dm.Groups[2].Value, out var h)) rep.ParsedResH = h;
                        var hzStr = dm.Groups[3].Success ? dm.Groups[3].Value : dm.Groups[4].Value;
                        if (int.TryParse(hzStr, out var hz) && hz > 0) rep.ParsedRefreshHz = hz;
                    }
                }

                var am = UiScaleAtlasRx.Match(line);
                if (am.Success)
                    rep.UiScaleAtlases[am.Groups[1].Value] = am.Groups[2].Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(d3d9Text))
        {
            string? pendingDevice = null;
            bool hasCachedWriteOnly = false;
            bool hasCachedDynamic = false;
            foreach (var raw in d3d9Text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                if (string.IsNullOrEmpty(rep.DxvkVersion) && line.StartsWith("info:", StringComparison.OrdinalIgnoreCase) && line.Contains("DXVK: v", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = line.IndexOf("DXVK:", StringComparison.OrdinalIgnoreCase);
                    rep.DxvkVersion = line[(idx + 5)..].Trim();
                }
                else if (line.StartsWith("info:", StringComparison.OrdinalIgnoreCase) && line.Contains("Device :", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = line.IndexOf("Device :", StringComparison.OrdinalIgnoreCase);
                    rep.DxvkAdapter = line[(idx + 8)..].Trim();
                }
                else if (string.IsNullOrEmpty(rep.DxvkAdapter) && line.StartsWith("info:", StringComparison.OrdinalIgnoreCase) && line.Contains("Found device:", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = line.IndexOf("Found device:", StringComparison.OrdinalIgnoreCase);
                    rep.DxvkAdapter = line[(idx + "Found device:".Length)..].Trim();
                }
                else if (line.StartsWith("info:", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(line, @"\bDriver\s*:", RegexOptions.IgnoreCase))
                {
                    var dm = Regex.Match(line, @"\bDriver\s*:\s*(.+)$", RegexOptions.IgnoreCase);
                    if (dm.Success)
                    {
                        var drv = dm.Groups[1].Value.Trim();
                        if (!string.IsNullOrEmpty(rep.DxvkAdapter) && string.IsNullOrEmpty(rep.DxvkDriver))
                            rep.DxvkDriver = drv;
                        else
                            pendingDevice = drv;
                    }
                }
                else if (line.Contains("d3d9.cachedWriteOnlyBuffers = True", StringComparison.OrdinalIgnoreCase))
                    hasCachedWriteOnly = true;
                else if (line.Contains("d3d9.cachedDynamicBuffers = True", StringComparison.OrdinalIgnoreCase))
                    hasCachedDynamic = true;
                else if (line.Contains("d3d9.forceSampleRateShading = True", StringComparison.OrdinalIgnoreCase))
                    rep.ForceSampleRateShadingInConf = true;
                else if (line.StartsWith("err:", StringComparison.OrdinalIgnoreCase))
                    rep.DxvkErrCount++;
                else if (line.StartsWith("warn:", StringComparison.OrdinalIgnoreCase))
                    rep.DxvkWarnCount++;
            }
            if (string.IsNullOrEmpty(rep.DxvkDriver) && !string.IsNullOrEmpty(pendingDevice))
                rep.DxvkDriver = pendingDevice;
            if (hasCachedWriteOnly) rep.DxvkEffectiveCacheFlags.Add("cachedWriteOnlyBuffers");
            if (hasCachedDynamic) rep.DxvkEffectiveCacheFlags.Add("cachedDynamicBuffers");
        }

        if (rep.HasSh2PerfLog)
        {
            if (!rep.DxrendererHooked) rep.Anomalies.Add("DXRENDERER_NOT_HOOKED");
            if (rep.UiScaleUnexpectedCode) rep.Anomalies.Add("UISCALE_UNEXPECTED_DXRENDERER");
            else if (!rep.UiScaleOn) rep.Anomalies.Add("UISCALE_OFF");
            else if (rep.UiScaleAtlases.Count == 0) rep.Anomalies.Add("UISCALE_NO_ATLAS_SCALED");
            else if (!rep.UiScaleFirstRectScaled) rep.Anomalies.Add("UISCALE_NO_RECT_SCALED");
        }

        if (rep.DxvkEffectiveCacheFlags.Count >= 2)
            rep.Anomalies.Add("DXVK_DUAL_CACHE_FLAGS");

        if (rep.HasD3d9Log)
        {
            var (_, noAdapter, _, _) = GameCrashMonitorService.AnalyzeDxvkLogText(d3d9Text!);
            if (noAdapter) rep.Anomalies.Add("DXVK_NO_ADAPTER");
        }

        if (rep.ForceSampleRateShadingInConf && rep.SsaaEnabledInLog &&
            (rep.SsaaZeroCallWarning || (rep.SsaaVkInstCalls == 0 && rep.SsaaVkDevCalls == 0)) &&
            !rep.Anomalies.Contains("SSAA_VK_HOOK_MISSED"))
        {
            rep.Anomalies.Add("SSAA_VK_HOOK_MISSED");
        }

        rep.RendererBackend = ResolveRendererBackend(rep);
        return rep;
    }

    public static string BuildFullBundle(
        string gameDir,
        HardwareProfile? hw,
        string gameVersion,
        string launcherVersion,
        string reason,
        SessionDiagnosticReport? report = null)
    {
        report ??= AnalyzeGameDir(gameDir);
        var sb = new StringBuilder(32_000);
        sb.AppendLine("=== Stronghold Legends Diagnostic Bundle ===");
        sb.AppendLine($"Reason: {reason}");
        sb.AppendLine($"CapturedUtc: {DateTime.UtcNow:O}");
        sb.AppendLine($"LauncherVersion: {launcherVersion} | GameVersion: {(string.IsNullOrWhiteSpace(gameVersion) ? "unknown" : gameVersion)}");
        sb.AppendLine($"GameDir: {RedactPath(gameDir)}");
        sb.AppendLine($"HasNonAsciiPath: {report.HasNonAsciiPath} | AnsiCodePage: {report.AnsiCodePage} | WindowsDpiScale: {report.WindowsDpiScalePct}%");
        sb.AppendLine($"OriginalsInterfaceFiles: {report.OriginalsInterfaceCount} | UiCacheDds: {report.UiCacheFileCount} | FastIndex: {report.UiCacheHasFastIndex}");
        sb.AppendLine($"Files: dxrenderer.dll={report.DxrendererSize}B (sha16={report.DxrendererSha16}) | d3d9.dll={report.D3d9Size}B (mode={report.D3d9Mode}) | sh2perf.asi={report.Sh2PerfAsiSize}B");
        sb.AppendLine($"Renderer: {report.RendererBackend} (d3d9Mode={report.D3d9Mode} | variant={(string.IsNullOrEmpty(report.DxvkVariantMatched) ? "unknown" : report.DxvkVariantMatched)})");
        sb.AppendLine($"GpuPreferenceReg: {(string.IsNullOrEmpty(report.GpuPreferenceReg) ? "(unset)" : report.GpuPreferenceReg)}");
        sb.AppendLine($"DxrendererHooked: {report.DxrendererHooked} | UiScaleOn: {report.UiScaleOn} | UiScaleFirstRect: {report.UiScaleFirstRectScaled} | UnexpectedCode: {report.UiScaleUnexpectedCode}");
        sb.AppendLine($"UiScaleAtlases ({report.UiScaleAtlases.Count}): {string.Join(", ", report.UiScaleAtlases.Take(20).Select(kv => $"{kv.Key}={kv.Value}"))}");
        sb.AppendLine($"DXVK: {report.DxvkVersion} | Adapter: {FormatAdapterWithDriver(report.DxvkAdapter, report.DxvkDriver)} | LockBypass: {report.DxvkLockBypass} | Err={report.DxvkErrCount} Warn={report.DxvkWarnCount}");
        sb.AppendLine($"DXVK CacheFlags: {string.Join(", ", report.DxvkEffectiveCacheFlags)} | DuplicateCacheKey: {report.HasDuplicateDxvkCacheKey} | ForceSRS: {report.ForceSampleRateShadingInConf}");
        sb.AppendLine($"SsaaHook: enabled={report.SsaaEnabledInLog} vkInst={report.SsaaVkInstCalls} vkDev={report.SsaaVkDevCalls} pipes={report.SsaaPipesTotal} zeroWarn={report.SsaaZeroCallWarning}");
        if (report.IniMissingSections.Count > 0)
            sb.AppendLine($"IniMissingCoreSections: {string.Join(", ", report.IniMissingSections)}");
        sb.AppendLine($"FastPost: {report.FastPostTarget} | PersianInitOk: {report.PersianInitOk} | ParsedDisplay: {report.ParsedResW}x{report.ParsedResH}@{report.ParsedRefreshHz}Hz");
        sb.AppendLine($"Anomalies: {(report.Anomalies.Count == 0 ? "(none)" : report.AnomalySignature)}");
        if (hw != null)
        {
            sb.AppendLine($"OS: {hw.OsDescription} | RAM: {hw.TotalRamBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB | CPU: {hw.CpuName} ({hw.PhysicalCores}C/{hw.LogicalCores}T, {hw.DetectedBestCpuTier})");
            sb.AppendLine($"GPUs: {string.Join(" | ", hw.Gpus.Select(g => $"{g.Name} ({g.VramDisplay}, drv={g.DriverVersion}, iGPU={g.IsIntegrated})"))}");
            sb.AppendLine($"Monitors: {string.Join(" | ", hw.Monitors.Select(m => $"{m.Width}x{m.Height}@{m.RefreshHz}Hz primary={m.IsPrimary}"))}");
        }

        AppendSanitizedIni(sb, Path.Combine(gameDir, "sh2perf.ini"));
        AppendFileSection(sb, "dxvk.conf", Path.Combine(gameDir, "dxvk.conf"), 6_000);
        AppendFileSection(sb, "StrongholdLegends.GraphicsSettings.xml", GraphicsPresetService.DefaultGraphicsXmlPath, 4_000);
        AppendFileSection(sb, "perf_summary.json", Path.Combine(gameDir, PerfTelemetryService.SummaryFileName), 4_000);
        AppendSmartLog(sb, "sh2perf.log", Path.Combine(gameDir, "sh2perf.log"), Sh2HighlightRx, 55, 55, 42_000);
        AppendSmartLog(sb, "sh2perf_p2.log", Path.Combine(gameDir, "sh2perf_p2.log"), Sh2HighlightRx, 25, 40, 18_000);
        AppendSmartLog(sb, "StrongholdLegends_d3d9.log", Path.Combine(gameDir, "StrongholdLegends_d3d9.log"), DxvkHighlightRx, 35, 35, 30_000);
        AppendFileTailSection(sb, "freeze_report.log (tail)", Path.Combine(gameDir, "freeze_report.log"), 12_000);
        AppendFileSection(sb, "diag_capture/forensic_report.json", Path.Combine(gameDir, DiagSessionService.CaptureDirName, DiagSessionService.ReportFileName), 24_000);

        var errTail = TelemetryService.ReadTailSafe(TelemetryService.ErrorLogPath, 8_000);
        if (!string.IsNullOrWhiteSpace(errTail))
        {
            sb.AppendLine();
            sb.AppendLine("=== launcher errors.log (tail) ===");
            sb.AppendLine(errTail.TrimEnd());
        }

        return sb.ToString();
    }

    private static void AppendSanitizedIni(StringBuilder sb, string iniPath)
    {
        if (!File.Exists(iniPath)) return;
        try
        {
            sb.AppendLine();
            sb.AppendLine("=== sh2perf.ini (sanitized) ===");
            string? curSec = null;
            foreach (var raw in File.ReadLines(iniPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(';')) continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    var name = line[1..^1].Trim();
                    curSec = SafeIniSections.Contains(name) ? name : null;
                    if (curSec != null) sb.AppendLine($"[{curSec}]");
                    continue;
                }
                if (curSec == null) continue;
                if (line.Contains(":\\", StringComparison.Ordinal)) continue;
                sb.AppendLine(line);
                if (sb.Length > 150_000) break;
            }
        }
        catch { }
    }

    private static void AppendFileTailSection(StringBuilder sb, string title, string path, int maxChars)
    {
        var text = TelemetryService.ReadTailSafe(path, maxChars);
        if (string.IsNullOrWhiteSpace(text)) return;
        sb.AppendLine();
        sb.AppendLine($"=== {title} ===");
        sb.AppendLine(text.TrimEnd());
    }

    private static void AppendFileSection(StringBuilder sb, string title, string path, int maxChars)
    {
        var text = ReadTextSafe(path, maxChars);
        if (string.IsNullOrWhiteSpace(text)) return;
        sb.AppendLine();
        sb.AppendLine($"=== {title} ===");
        sb.AppendLine(text.TrimEnd());
    }

    private static void AppendSmartLog(
        StringBuilder sb, string title, string path, Regex highlightRx,
        int headLines, int tailLines, int maxChars)
    {
        if (!File.Exists(path)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var lines = new List<string>();
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                lines.Add(line);
                if (lines.Count > 25_000) lines.RemoveAt(0);
            }
            if (lines.Count == 0) return;

            var keep = new SortedSet<int>();
            for (int i = 0; i < Math.Min(headLines, lines.Count); i++) keep.Add(i);
            for (int i = Math.Max(0, lines.Count - tailLines); i < lines.Count; i++) keep.Add(i);
            for (int i = 0; i < lines.Count; i++)
                if (highlightRx.IsMatch(lines[i])) keep.Add(i);

            sb.AppendLine();
            sb.AppendLine($"=== {title} ({lines.Count} lines) ===");
            int startLen = sb.Length;
            int prev = -2;
            foreach (var idx in keep)
            {
                if (idx > prev + 1 && prev >= 0) sb.AppendLine($"... ({idx - prev - 1} lines omitted) ...");
                sb.AppendLine(lines[idx]);
                prev = idx;
                if (sb.Length - startLen > maxChars) { sb.AppendLine("...[truncated]"); break; }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine($"=== {title} (read error: {ex.Message}) ===");
        }
    }

    private static string? ReadTextSafe(string path, int maxChars)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buf = new char[maxChars];
            int read = sr.ReadBlock(buf, 0, buf.Length);
            if (read <= 0) return null;
            var s = new string(buf, 0, read);
            return sr.EndOfStream ? s : s + "\n...[truncated]";
        }
        catch
        {
            return null;
        }
    }
}
