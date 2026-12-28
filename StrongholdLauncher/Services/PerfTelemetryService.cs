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
    public const string BenchmarksDirName = "benchmarks";
    public const string BenchmarksPendingSubdir = "pending";
    public const string BenchmarksUploadedSubdir = "uploaded";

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
                await TryUploadPendingBenchmarksAsync(
                    api, gameDir, hw, cpuTier,
                    selectedPreset, effectivePreset, recommendation,
                    presetUserModified, autoAppliedOnce,
                    selectedMonitorDevice, selectedRefreshRate,
                    gameVersion).ConfigureAwait(false);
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
                await TryUploadPendingBenchmarksAsync(
                    api, gameDir, hw, cpuTier,
                    selectedPreset, effectivePreset, recommendation,
                    presetUserModified, autoAppliedOnce,
                    selectedMonitorDevice, selectedRefreshRate,
                    gameVersion).ConfigureAwait(false);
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

    /// <summary>
    /// Uploads any pending benchmark JSON files written by sh2perf.asi under
    /// <gameDir>\benchmarks\pending\*.json to the existing /api/telemetry/perf endpoint
    /// (with full score/grade/phases/timeline embedded inside configJson and tagged mapName)
    /// and moves successfully uploaded files to <gameDir>\benchmarks\uploaded\.
    /// </summary>
    internal static int ResolveBenchmarkVramMb(int benchVramMb, long launcherDedicatedVramBytes)
    {
        var launcherMb = launcherDedicatedVramBytes > 0
            ? (int)Math.Round(launcherDedicatedVramBytes / (1024.0 * 1024.0))
            : 0;
        // 32-bit StrongholdLegends.exe clamps DXGI_ADAPTER_DESC1.DedicatedVideoMemory to ~3072 MB;
        // always prefer the 64-bit launcher reading when available.
        return launcherMb > 0 ? launcherMb : Math.Max(0, benchVramMb);
    }

    public static async Task<int> TryUploadPendingBenchmarksAsync(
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
        if (string.IsNullOrWhiteSpace(gameDir)) return 0;
        var benchRoot = Path.Combine(gameDir, BenchmarksDirName);
        var pendingDir = Path.Combine(benchRoot, BenchmarksPendingSubdir);
        if (!Directory.Exists(pendingDir)) return 0;

        string[] files;
        try { files = Directory.GetFiles(pendingDir, "*.json", SearchOption.TopDirectoryOnly); }
        catch { return 0; }
        if (files.Length == 0) return 0;

        var uploadedDir = Path.Combine(benchRoot, BenchmarksUploadedSubdir);
        try { Directory.CreateDirectory(uploadedDir); } catch { }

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

        var targetMon = ResolveTargetMonitor(hw, selectedMonitorDevice);
        var sh2perfSnap = ReadSanitizedIni(Path.Combine(gameDir, "sh2perf.ini"));
        var dxvkSnap = ReadSanitizedDxvk(Path.Combine(gameDir, "dxvk.conf"));
        var xmlSnap = ReadSanitizedGraphicsXml(GraphicsPresetService.DefaultGraphicsXmlPath);
        var diag = GameDiagnosticsService.AnalyzeGameDir(gameDir);

        int uploadedCount = 0;
        foreach (var filePath in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(16))
        {
            try
            {
                var json = await File.ReadAllTextAsync(filePath).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json)) continue;

                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) continue;

                int IntProp(string name) => r.TryGetProperty(name, out var e) && e.TryGetInt32(out var v) ? v : 0;
                double DblProp(string name) => r.TryGetProperty(name, out var e) && e.TryGetDouble(out var v) ? v : 0.0;
                string StrProp(string name) => r.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? (e.GetString() ?? string.Empty) : string.Empty;

                int sampleFrames = IntProp("sample_frames");
                double gameplaySec = DblProp("gameplay_sec");
                if (sampleFrames < 60 || gameplaySec < 5.0)
                {
                    // Corrupted or aborted run — move out of pending queue cleanly
                    MoveFileOverwrite(filePath, Path.Combine(uploadedDir, Path.GetFileName(filePath) + ".invalid"));
                    continue;
                }

                var scenarioId = StrProp("scenario_id");
                if (string.IsNullOrWhiteSpace(scenarioId)) scenarioId = "legends_siege_v1";
                var mapName = StrProp("map_name").Trim();
                var taggedMap = string.IsNullOrEmpty(mapName) ? $"BENCH:{scenarioId}" : $"BENCH:{scenarioId}:{mapName}";
                if (taggedMap.Length > 96) taggedMap = taggedMap[..96];

                string? frameHistJson = null;
                if (r.TryGetProperty("hist16", out var hEl) && hEl.ValueKind == JsonValueKind.Array)
                    frameHistJson = hEl.GetRawText();

                var isBorderless = IntProp("is_borderless") != 0;
                var displayMode = StrProp("display_mode");
                if (string.IsNullOrWhiteSpace(displayMode))
                    displayMode = isBorderless ? "borderless" : "fullscreen";

                var configObj = new
                {
                    isBenchmark = true,
                    benchmark = new
                    {
                        schemaVersion = IntProp("schema_version"),
                        runId = StrProp("run_id"),
                        timestampUtc = StrProp("timestamp_utc"),
                        scenarioId,
                        scenarioVersion = IntProp("scenario_version"),
                        mapName,
                        integrity = StrProp("integrity"),
                        settingsHash = StrProp("settings_hash"),
                        score = IntProp("score"),
                        grade = StrProp("grade"),
                        bottleneck = StrProp("bottleneck"),
                        loadTimeMs = DblProp("load_time_ms"),
                        spawnedUnits = IntProp("spawned_units"),
                        fpsMin = DblProp("fps_min"),
                        fpsMax = DblProp("fps_max"),
                        vsyncCapped = IntProp("vsync_capped") != 0,
                        uncappedEstFps = DblProp("uncapped_est_fps"),
                        uncappedCpuFps = DblProp("uncapped_cpu_fps"),
                        uncappedGpuFps = DblProp("uncapped_gpu_fps"),
                        gpuAvgMs = DblProp("gpu_avg_ms"),
                        gpuP95Ms = DblProp("gpu_p95_ms"),
                        gpuP99Ms = DblProp("gpu_p99_ms"),
                        gpuMaxMs = DblProp("gpu_max_ms"),
                        gpuFps1PctLow = DblProp("gpu_fps_1pct_low"),
                        frameAvgMs = DblProp("frame_avg_ms"),
                        frameP999Ms = DblProp("frame_p999_ms"),
                        frameStdDevMs = DblProp("frame_stddev_ms"),
                        frameJitterPct = DblProp("frame_jitter_pct"),
                        rendererBackend = StrProp("renderer_backend"),
                        features = r.TryGetProperty("features", out var featEl) ? featEl.Clone() : default(JsonElement?),
                        phases = r.TryGetProperty("phases", out var phEl) ? phEl.Clone() : default(JsonElement?),
                        profiler = r.TryGetProperty("profiler", out var profEl) ? profEl.Clone() : default(JsonElement?),
                        timeline = r.TryGetProperty("timeline", out var tlEl) ? tlEl.Clone() : default(JsonElement?)
                    },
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
                        rendererBackend = StrProp("renderer_backend").Length > 0 ? StrProp("renderer_backend") : diag.RendererBackend,
                        dxvkVariant = diag.DxvkVariantMatched,
                        isPrimaryMonitor = targetMon?.IsPrimary ?? true
                    }
                };

                var configJson = JsonSerializer.Serialize(configObj);
                if (configJson.Length > 24_000)
                {
                    // Drop timeline first so score/phases/CPU+GPU profiler always fit cleanly under 24KB
                    var compactObj = new
                    {
                        isBenchmark = true,
                        benchmark = new
                        {
                            schemaVersion = IntProp("schema_version"),
                            runId = StrProp("run_id"),
                            timestampUtc = StrProp("timestamp_utc"),
                            scenarioId,
                            scenarioVersion = IntProp("scenario_version"),
                            mapName,
                            integrity = StrProp("integrity"),
                            settingsHash = StrProp("settings_hash"),
                            score = IntProp("score"),
                            grade = StrProp("grade"),
                            bottleneck = StrProp("bottleneck"),
                            loadTimeMs = DblProp("load_time_ms"),
                            spawnedUnits = IntProp("spawned_units"),
                            vsyncCapped = IntProp("vsync_capped") != 0,
                            uncappedEstFps = DblProp("uncapped_est_fps"),
                            gpuAvgMs = DblProp("gpu_avg_ms"),
                            gpuP99Ms = DblProp("gpu_p99_ms"),
                            fpsMin = DblProp("fps_min"),
                            fpsMax = DblProp("fps_max"),
                            frameAvgMs = DblProp("frame_avg_ms"),
                            frameP999Ms = DblProp("frame_p999_ms"),
                            frameStdDevMs = DblProp("frame_stddev_ms"),
                            frameJitterPct = DblProp("frame_jitter_pct"),
                            rendererBackend = StrProp("renderer_backend"),
                            features = r.TryGetProperty("features", out var featEl2) ? featEl2.Clone() : default(JsonElement?),
                            phases = r.TryGetProperty("phases", out var phEl2) ? phEl2.Clone() : default(JsonElement?),
                            profiler = r.TryGetProperty("profiler", out var profEl2) ? profEl2.Clone() : default(JsonElement?)
                        },
                        sh2perf = sh2perfSnap,
                        dxvk = dxvkSnap
                    };
                    configJson = JsonSerializer.Serialize(compactObj);
                    if (configJson.Length > 24_000)
                    {
                        // Next fallback: drop sh2perf/dxvk INI snapshots so the full CPU+GPU profiler still fits under 24KB
                        var profilerOnlyObj = new
                        {
                            isBenchmark = true,
                            benchmark = new
                            {
                                schemaVersion = IntProp("schema_version"),
                                runId = StrProp("run_id"),
                                timestampUtc = StrProp("timestamp_utc"),
                                scenarioId,
                                scenarioVersion = IntProp("scenario_version"),
                                mapName,
                                integrity = StrProp("integrity"),
                                settingsHash = StrProp("settings_hash"),
                                score = IntProp("score"),
                                grade = StrProp("grade"),
                                bottleneck = StrProp("bottleneck"),
                                vsyncCapped = IntProp("vsync_capped") != 0,
                                uncappedEstFps = DblProp("uncapped_est_fps"),
                                gpuAvgMs = DblProp("gpu_avg_ms"),
                                gpuP99Ms = DblProp("gpu_p99_ms"),
                                spawnedUnits = IntProp("spawned_units"),
                                rendererBackend = StrProp("renderer_backend"),
                                features = r.TryGetProperty("features", out var featElP) ? featElP.Clone() : default(JsonElement?),
                                phases = r.TryGetProperty("phases", out var phElP) ? phElP.Clone() : default(JsonElement?),
                                profiler = r.TryGetProperty("profiler", out var profElP) ? profElP.Clone() : default(JsonElement?)
                            }
                        };
                        configJson = JsonSerializer.Serialize(profilerOnlyObj);
                    }
                    if (configJson.Length > 24_000)
                    {
                        // Final fallback: drop verbose hotspot stacks/X-Ray if still above 24KB
                        var minimalObj = new
                        {
                            isBenchmark = true,
                            benchmark = new
                            {
                                schemaVersion = IntProp("schema_version"),
                                runId = StrProp("run_id"),
                                scenarioId,
                                scenarioVersion = IntProp("scenario_version"),
                                mapName,
                                integrity = StrProp("integrity"),
                                score = IntProp("score"),
                                grade = StrProp("grade"),
                                bottleneck = StrProp("bottleneck"),
                                vsyncCapped = IntProp("vsync_capped") != 0,
                                uncappedEstFps = DblProp("uncapped_est_fps"),
                                gpuAvgMs = DblProp("gpu_avg_ms"),
                                gpuP99Ms = DblProp("gpu_p99_ms"),
                                spawnedUnits = IntProp("spawned_units"),
                                phases = r.TryGetProperty("phases", out var phEl3) ? phEl3.Clone() : default(JsonElement?)
                            }
                        };
                        configJson = JsonSerializer.Serialize(minimalObj);
                        if (configJson.Length > 24_000) configJson = configJson[..24_000];
                    }
                }

                var benchVendor = IntProp("gpu_vendor_id");
                var benchDevice = IntProp("gpu_device_id");
                var vramGpu = (benchVendor != 0 && benchDevice != 0
                    ? hw.Gpus.FirstOrDefault(g => (int)g.VendorId == benchVendor && (int)g.DeviceId == benchDevice)
                    : null) ?? gpu;
                var resolvedVramMb = ResolveBenchmarkVramMb(IntProp("gpu_vram_mb"), vramGpu?.DedicatedVramBytes ?? 0);

                var payload = new
                {
                    deviceId,
                    gpuName = !string.IsNullOrWhiteSpace(StrProp("gpu_name")) ? StrProp("gpu_name") : (gpu?.Name ?? "Unknown GPU"),
                    gpuVendorId = (long)(benchVendor != 0 ? benchVendor : (int)(gpu?.VendorId ?? 0)),
                    gpuDeviceId = (long)(benchDevice != 0 ? benchDevice : (int)(gpu?.DeviceId ?? 0)),
                    vramMb = resolvedVramMb,
                    gpuDriver = string.IsNullOrWhiteSpace(gpu?.DriverVersion) ? null : gpu!.DriverVersion.Trim(),
                    cpuName = !string.IsNullOrWhiteSpace(StrProp("cpu_name")) ? StrProp("cpu_name") : (hw.CpuName ?? "Unknown CPU"),
                    physCores = IntProp("phys_cores") > 0 ? IntProp("phys_cores") : hw.PhysicalCores,
                    logicalCores = IntProp("logical_cores") > 0 ? IntProp("logical_cores") : hw.LogicalCores,
                    ramGb = DblProp("ram_gb") > 0.0 ? Math.Round(DblProp("ram_gb"), 1) : Math.Round(hw.TotalRamBytes / (1024.0 * 1024.0 * 1024.0), 1),
                    cpuTier = !string.IsNullOrWhiteSpace(StrProp("asi_arch")) ? StrProp("asi_arch") : cpuTier switch
                    {
                        CpuTier.Avx512 => "AVX-512",
                        CpuTier.Avx2 => "AVX2",
                        _ => "SSE2"
                    },
                    osDesc = !string.IsNullOrWhiteSpace(StrProp("os_desc")) ? StrProp("os_desc") : (string.IsNullOrWhiteSpace(hw.OsDescription) ? null : hw.OsDescription.Trim()),
                    monitorCount = hw.Monitors.Count,
                    isPrimaryMonitor = targetMon?.IsPrimary ?? true,
                    resW = IntProp("res_w"),
                    resH = IntProp("res_h"),
                    refreshHz = IntProp("refresh_hz"),
                    isBorderless,
                    displayMode,
                    preset = effectivePreset.ToString(),
                    presetSelected = selectedPreset.ToString(),
                    recommendedPreset = recommendation.Preset.ToString(),
                    autoGpuScore = recommendation.GpuScore,
                    autoCpuScore = recommendation.CpuScore,
                    presetUserModified,
                    msaa = IntProp("msaa"),
                    ssMode = IntProp("ss_mode"),
                    shadowRes = IntProp("shadow_res"),
                    mapName = taggedMap,
                    isMp = false,
                    mapSwitches = 0,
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
                    MoveFileOverwrite(filePath, Path.Combine(uploadedDir, Path.GetFileName(filePath)));
                    ++uploadedCount;
                    TelemetryService.Instance.LogLocalOnly("info", "game", "benchmark_uploaded",
                        $"Uploaded benchmark {Path.GetFileName(filePath)} (score={IntProp("score")}, grade={StrProp("grade")}, avg={DblProp("fps_avg"):F1} FPS)");
                }
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "game", "benchmark_upload_error",
                    $"Failed uploading benchmark '{Path.GetFileName(filePath)}'", ex);
            }
        }
        return uploadedCount;
    }

    private static void MoveFileOverwrite(string src, string dst)
    {
        try
        {
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(src, dst);
        }
        catch { }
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
