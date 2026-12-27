using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

/// <summary>
/// Uploads the passive zero-overhead gameplay histogram summary (<gameDir>\perf_summary.json)
/// written by sh2perf.asi plus a full sanitized snapshot of graphics/DXVK/XML/display settings
/// after a game session exits (or on next launcher startup if closed while playing).
/// Never runs during gameplay and never mutates game settings.
/// </summary>
public static class PerfTelemetryService
{
    public const string SummaryFileName = "perf_summary.json";

    private static readonly HashSet<string> AllowedIniSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "graphics", "ssaa", "textures", "shadows", "shadowmap", "shadowcull",
        "animation", "uicache", "skinning", "engine", "nextgen",
        "display", "modelcache", "preload", "lazytextures", "camera",
        "diagnostics", "gameplay", "native"
    };

    private static readonly HashSet<string> AllowedAiKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "difficulty"
    };

    private static readonly HashSet<string> AllowedMultiplayerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "gamespeed", "unitlimit", "difficulty", "siegecampanywhere"
    };

    public static void ClearStaleBeforeLaunch(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return;
        try
        {
            if (Process.GetProcessesByName("StrongholdLegends").Length > 0) return;
            var path = Path.Combine(gameDir, SummaryFileName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public static void MonitorAndUploadAsync(
        Process gameProc,
        ApiClient api,
        string gameDir,
        HardwareProfile hw,
        CpuTier cpuTier,
        GraphicsPresetId selectedPreset,
        GraphicsPresetId effectivePreset,
        GraphicsRecommendation recommendation,
        bool presetUserModified,
        bool autoAppliedOnce,
        string selectedMonitorDevice,
        int selectedRefreshRate,
        string gameVersion,
        DateTime launchUtc)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await gameProc.WaitForExitAsync().ConfigureAwait(false);
                await Task.Delay(600).ConfigureAwait(false);
                await TryUploadAsync(
                    api, gameDir, hw, cpuTier,
                    selectedPreset, effectivePreset, recommendation,
                    presetUserModified, autoAppliedOnce,
                    selectedMonitorDevice, selectedRefreshRate,
                    gameVersion, minWriteUtc: launchUtc.AddSeconds(-2)).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public static void TryUploadPendingOnStartup(
        ApiClient api,
        string gameDir,
        HardwareProfile hw,
        CpuTier cpuTier,
        GraphicsPresetId selectedPreset,
        GraphicsPresetId effectivePreset,
        GraphicsRecommendation recommendation,
        bool presetUserModified,
        bool autoAppliedOnce,
        string selectedMonitorDevice,
        int selectedRefreshRate,
        string gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (Process.GetProcessesByName("StrongholdLegends").Length > 0) return;
                await TryUploadAsync(
                    api, gameDir, hw, cpuTier,
                    selectedPreset, effectivePreset, recommendation,
                    presetUserModified, autoAppliedOnce,
                    selectedMonitorDevice, selectedRefreshRate,
                    gameVersion, minWriteUtc: null).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private static async Task TryUploadAsync(
        ApiClient api,
        string gameDir,
        HardwareProfile hw,
        CpuTier cpuTier,
        GraphicsPresetId selectedPreset,
        GraphicsPresetId effectivePreset,
        GraphicsRecommendation recommendation,
        bool presetUserModified,
        bool autoAppliedOnce,
        string selectedMonitorDevice,
        int selectedRefreshRate,
        string gameVersion,
        DateTime? minWriteUtc)
    {
        var path = Path.Combine(gameDir, SummaryFileName);
        if (!File.Exists(path)) return;

        if (minWriteUtc.HasValue && File.GetLastWriteTimeUtc(path) < minWriteUtc.Value)
            return;

        string json;
        try { json = await File.ReadAllTextAsync(path).ConfigureAwait(false); }
        catch { return; }

        if (string.IsNullOrWhiteSpace(json)) return;

        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return;

        int IntProp(string name) => r.TryGetProperty(name, out var e) && e.TryGetInt32(out var v) ? v : 0;
        double DblProp(string name) => r.TryGetProperty(name, out var e) && e.TryGetDouble(out var v) ? v : 0.0;
        string StrProp(string name) => r.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? (e.GetString() ?? string.Empty) : string.Empty;

        int sampleFrames = IntProp("sample_frames");
        double gameplaySec = DblProp("gameplay_sec");
        if (sampleFrames < 100 || gameplaySec < 5.0)
        {
            try { File.Delete(path); } catch { }
            return;
        }

        var gpu = GraphicsPresetService.SelectBestGpu(hw);
        string? deviceId = null;
        try
        {
            var devPath = Path.Combine(LocalSettingsStore.AppDataDir, "device.id");
            if (File.Exists(devPath))
            {
                var raw = (await File.ReadAllTextAsync(devPath).ConfigureAwait(false)).Trim();
                if (raw.Length >= 4 && raw.Length <= 64) deviceId = raw;
            }
        }
        catch { }

        string? frameHistJson = null;
        if (r.TryGetProperty("hist16", out var hEl) && hEl.ValueKind == JsonValueKind.Array)
            frameHistJson = hEl.GetRawText();

        var isBorderless = IntProp("is_borderless") != 0;
        var displayMode = StrProp("display_mode");
        if (string.IsNullOrWhiteSpace(displayMode))
            displayMode = isBorderless ? "borderless" : "fullscreen";

        var mapName = StrProp("map_name").Trim();
        if (string.Equals(mapName, "(none)", StringComparison.OrdinalIgnoreCase))
            mapName = string.Empty;

        var targetMon = ResolveTargetMonitor(hw, selectedMonitorDevice);
        var sh2perfSnap = ReadSanitizedIni(Path.Combine(gameDir, "sh2perf.ini"));
        var dxvkSnap = ReadSanitizedDxvk(Path.Combine(gameDir, "dxvk.conf"));
        var xmlSnap = ReadSanitizedGraphicsXml(GraphicsPresetService.DefaultGraphicsXmlPath);
        var diag = GameDiagnosticsService.AnalyzeGameDir(gameDir);

        int resW = IntProp("res_w");
        int resH = IntProp("res_h");
        int refreshHz = IntProp("refresh_hz");
        if (resW <= 0 && diag.ParsedResW > 0) resW = diag.ParsedResW;
        if (resH <= 0 && diag.ParsedResH > 0) resH = diag.ParsedResH;
        if (refreshHz <= 0 && diag.ParsedRefreshHz > 0) refreshHz = diag.ParsedRefreshHz;

        // Prefer live INI ss_mode/shadow_res when present so manual edits are reflected accurately
        int ssMode = IntProp("ss_mode");
        int shadowRes = IntProp("shadow_res");
        if (sh2perfSnap.TryGetValue("graphics", out var gfxSec) && gfxSec.TryGetValue("ss_mode", out var ssStr) && int.TryParse(ssStr, out var ssVal))
            ssMode = ssVal;
        if (sh2perfSnap.TryGetValue("shadows", out var smSec) && smSec.TryGetValue("resolution", out var srStr) && int.TryParse(srStr, out var srVal))
            shadowRes = srVal;
        else if (sh2perfSnap.TryGetValue("shadowmap", out var smSec2) && smSec2.TryGetValue("resolution", out var srStr2) && int.TryParse(srStr2, out var srVal2))
            shadowRes = srVal2;

        var configObj = new
        {
            sh2perf = sh2perfSnap,
            dxvk = dxvkSnap,
            xml = xmlSnap,
            session = new
            {
                selectedPreset = selectedPreset.ToString(),
                effectivePreset = effectivePreset.ToString(),
                recommendedPreset = recommendation.Preset.ToString(),
                autoGpuScore = recommendation.GpuScore,
                autoCpuScore = recommendation.CpuScore,
                userModified = presetUserModified,
                autoAppliedOnce,
                requestedMonitor = selectedMonitorDevice,
                requestedRefreshHz = selectedRefreshRate,
                displayMode,
                d3d9Mode = diag.D3d9Mode,
                rendererBackend = diag.RendererBackend,
                dxvkVariant = diag.DxvkVariantMatched,
                isPrimaryMonitor = targetMon?.IsPrimary ?? true,
                targetMonitorIndex = targetMon?.Index ?? 1,
                targetMonitorW = targetMon?.Width ?? hw.PrimaryMonitorWidth,
                targetMonitorH = targetMon?.Height ?? hw.PrimaryMonitorHeight,
                targetMonitorHz = targetMon?.RefreshHz ?? hw.PrimaryMonitorRefreshHz
            },
            hardware = new
            {
                os = hw.OsDescription,
                vulkanAvailable = hw.VulkanAvailable,
                hasVc2010X86 = hw.HasVc2010X86,
                hasD3dx9_41 = hw.HasD3dx9_41,
                hasD3dx9_43 = hw.HasD3dx9_43,
                supportsAvx2 = hw.SupportsAvx2,
                supportsAvx512 = hw.SupportsAvx512,
                gpus = hw.Gpus.Select(g => new
                {
                    name = g.Name,
                    vendor = g.Vendor,
                    vramMb = (int)Math.Round(g.DedicatedVramBytes / (1024.0 * 1024.0)),
                    driver = g.DriverVersion,
                    isIntegrated = g.IsIntegrated,
                    isPrimary = g.IsPrimary
                }).ToList(),
                monitors = hw.Monitors.Select(m => new
                {
                    index = m.Index,
                    isPrimary = m.IsPrimary,
                    width = m.Width,
                    height = m.Height,
                    refreshHz = m.RefreshHz,
                    friendly = m.FriendlyName
                }).ToList()
            },
            diagnostics = new
            {
                hasNonAsciiPath = diag.HasNonAsciiPath,
                ansiCodePage = diag.AnsiCodePage,
                windowsDpiScalePct = diag.WindowsDpiScalePct,
                originalsInterfaceCount = diag.OriginalsInterfaceCount,
                uiCacheFileCount = diag.UiCacheFileCount,
                dxrendererHooked = diag.DxrendererHooked,
                uiScaleOn = diag.UiScaleOn,
                uiScaleFirstRectScaled = diag.UiScaleFirstRectScaled,
                uiScaleUnexpectedCode = diag.UiScaleUnexpectedCode,
                uiScaleAtlases = diag.UiScaleAtlases.Take(16).ToDictionary(k => k.Key, v => v.Value),
                d3d9Mode = diag.D3d9Mode,
                rendererBackend = diag.RendererBackend,
                dxvkVariant = diag.DxvkVariantMatched,
                d3d9DllBytes = diag.D3d9Size,
                dxvkVersion = diag.DxvkVersion,
                dxvkAdapter = diag.DxvkAdapter,
                dxvkDriver = diag.DxvkDriver,
                dxvkLockBypass = diag.DxvkLockBypass,
                dxvkCacheFlags = diag.DxvkEffectiveCacheFlags,
                dxvkWarnCount = diag.DxvkWarnCount,
                dxvkErrCount = diag.DxvkErrCount,
                fastPostTarget = diag.FastPostTarget,
                persianInitOk = diag.PersianInitOk,
                anomalies = diag.Anomalies
            }
        };

        var configJson = JsonSerializer.Serialize(configObj);
        if (configJson.Length > 24_000) configJson = configJson[..24_000];

        var payload = new
        {
            deviceId,
            gpuName = gpu?.Name ?? "Unknown GPU",
            gpuVendorId = (long)(gpu?.VendorId ?? 0),
            gpuDeviceId = (long)(gpu?.DeviceId ?? 0),
            vramMb = gpu != null ? (int)Math.Round(gpu.DedicatedVramBytes / (1024.0 * 1024.0)) : 0,
            gpuDriver = string.IsNullOrWhiteSpace(gpu?.DriverVersion) ? null : gpu!.DriverVersion.Trim(),
            cpuName = hw.CpuName ?? "Unknown CPU",
            physCores = hw.PhysicalCores,
            logicalCores = hw.LogicalCores,
            ramGb = Math.Round(hw.TotalRamBytes / (1024.0 * 1024.0 * 1024.0), 1),
            cpuTier = cpuTier switch
            {
                CpuTier.Avx512 => "AVX-512",
                CpuTier.Avx2 => "AVX2",
                _ => "SSE2"
            },
            osDesc = string.IsNullOrWhiteSpace(hw.OsDescription) ? null : hw.OsDescription.Trim(),
            monitorCount = hw.Monitors.Count,
            isPrimaryMonitor = targetMon?.IsPrimary ?? true,
            resW,
            resH,
            refreshHz,
            isBorderless,
            displayMode,
            preset = effectivePreset.ToString(),
            presetSelected = selectedPreset.ToString(),
            recommendedPreset = recommendation.Preset.ToString(),
            autoGpuScore = recommendation.GpuScore,
            autoCpuScore = recommendation.CpuScore,
            presetUserModified,
            msaa = IntProp("msaa"),
            ssMode,
            shadowRes,
            mapName = string.IsNullOrEmpty(mapName) ? null : mapName,
            isMp = IntProp("is_mp") != 0,
            mapSwitches = IntProp("map_switches"),
            avgUnits = DblProp("avg_units"),
            maxUnits = IntProp("max_units"),
            gameVersion = string.IsNullOrWhiteSpace(gameVersion) ? "unknown" : gameVersion,
            launcherVersion = LauncherUpdater.CurrentVersion,
            gameplaySec,
            sampleFrames,
            fpsAvg = DblProp("fps_avg"),
            fps1PctLow = DblProp("fps_1pct_low"),
            fps01PctLow = DblProp("fps_01pct_low"),
            worst1sFps = DblProp("worst_1s_fps"),
            frameP50Ms = DblProp("frame_p50_ms"),
            frameP95Ms = DblProp("frame_p95_ms"),
            frameP99Ms = DblProp("frame_p99_ms"),
            peakFrameMs = DblProp("peak_frame_ms"),
            workAvgMs = DblProp("work_avg_ms"),
            workP50Ms = DblProp("work_p50_ms"),
            workP95Ms = DblProp("work_p95_ms"),
            workP99Ms = DblProp("work_p99_ms"),
            slow16Ms = IntProp("slow_16ms"),
            slow33Ms = IntProp("slow_33ms"),
            slow50Ms = IntProp("slow_50ms"),
            frameHistJson,
            configJson
        };

        var ok = await api.SendPerfReportAsync(payload).ConfigureAwait(false);
        if (ok)
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static DisplayMonitorInfo? ResolveTargetMonitor(HardwareProfile hw, string selectedDevice)
    {
        if (hw.Monitors.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(selectedDevice))
        {
            var match = hw.Monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, selectedDevice.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return hw.Monitors.FirstOrDefault(m => m.IsPrimary) ?? hw.Monitors[0];
    }

    private static Dictionary<string, Dictionary<string, string>> ReadSanitizedIni(string path)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;
        try
        {
            string? curSec = null;
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    var name = line[1..^1].Trim();
                    curSec = (AllowedIniSections.Contains(name) ||
                              name.Equals("multiplayer", StringComparison.OrdinalIgnoreCase) ||
                              name.Equals("ai", StringComparison.OrdinalIgnoreCase))
                        ? name.ToLowerInvariant()
                        : null;
                    continue;
                }
                if (curSec == null) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim().ToLowerInvariant();
                var val = line[(eq + 1)..].Trim();
                // Strip inline comment safely for numeric/flag values
                var semi = val.IndexOf(';');
                if (semi >= 0) val = val[..semi].Trim();
                if (curSec == "multiplayer" && !AllowedMultiplayerKeys.Contains(key)) continue;
                if (curSec == "ai" && !AllowedAiKeys.Contains(key)) continue;
                if (val.Contains(":\\", StringComparison.Ordinal)) continue;
                if (val.Length > 120) val = val[..120];
                if (!result.TryGetValue(curSec, out var dict))
                {
                    dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    result[curSec] = dict;
                }
                dict[key] = val;
            }
        }
        catch { }
        return result;
    }

    private static Dictionary<string, string> ReadSanitizedDxvk(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;
        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();
                if (key.Length > 80 || val.Length > 120) continue;
                result[key] = val;
                if (result.Count >= 64) break;
            }
        }
        catch { }
        return result;
    }

    private static Dictionary<string, Dictionary<string, string>> ReadSanitizedGraphicsXml(string path)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;
        try
        {
            var doc = XDocument.Load(path);
            if (doc.Root == null) return result;
            foreach (var el in doc.Root.Elements())
            {
                var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in el.Attributes())
                    attrs[a.Name.LocalName] = a.Value.Length > 64 ? a.Value[..64] : a.Value;
                if (attrs.Count > 0)
                    result[el.Name.LocalName] = attrs;
            }
        }
        catch { }
        return result;
    }
}
