using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    private const int MaxBundleFileBytes = 1_800_000;
    private const int MaxBundleLogBytes = 1_200_000;
    private const int MaxBundleTotalBytes = 10_500_000;
    private static readonly SemaphoreSlim BenchmarkUploadGate = new(1, 1);
    private static readonly Regex SafeTokenRx = new(@"[^a-zA-Z0-9._-]", RegexOptions.Compiled);
    private static readonly Regex SummaryRunIdRx = new(@"Run\s+ID\s*:\s*([A-Za-z0-9._-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> AllowedIniSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "graphics", "ssaa", "textures", "shadows", "shadowmap", "shadowcull",
        "animation", "uicache", "skinning", "engine", "nextgen",
        "display", "modelcache", "preload", "lazytextures", "camera",
        "diagnostics", "gameplay", "native",
        "shadercache", "uiscale", "uitext", "textureswap", "persian"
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
        DateTime launchUtc,
        string? username = null)
    {
        var benchWatcher = StartBenchmarkSummaryWatcher(gameDir);
        _ = Task.Run(async () =>
        {
            try
            {
                await gameProc.WaitForExitAsync().ConfigureAwait(false);
                // Give sh2perf.asi a brief moment to flush the final summary/logs before stopping snapshot watcher.
                await Task.Delay(600).ConfigureAwait(false);
                SnapshotAllPendingSummaries(gameDir);
                DisposeWatcher(benchWatcher);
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
                    gameVersion, username).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                DisposeWatcher(benchWatcher);
            }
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
        string gameVersion,
        string? username = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (Process.GetProcessesByName("StrongholdLegends").Length > 0) return;
                SnapshotAllPendingSummaries(gameDir);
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
                    gameVersion, username).ConfigureAwait(false);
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
        string gameVersion,
        string? username = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return 0;
        var benchRoot = Path.Combine(gameDir, BenchmarksDirName);
        var pendingDir = Path.Combine(benchRoot, BenchmarksPendingSubdir);
        if (!Directory.Exists(pendingDir)) return 0;

        if (!await BenchmarkUploadGate.WaitAsync(0).ConfigureAwait(false))
            return 0;

        try
        {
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
        var sysEvents = DiagSessionService.QuerySystemGpuHealthEvents(DateTime.UtcNow.AddHours(-48));

        int uploadedCount = 0;
        foreach (var filePath in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(16))
        {
            try
            {
                var rawBytes = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
                if (rawBytes.Length == 0) continue;

                using var doc = JsonDocument.Parse(rawBytes);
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

                var runIdRaw = StrProp("run_id");
                var runToken = SanitizeToken(!string.IsNullOrWhiteSpace(runIdRaw) ? runIdRaw : Path.GetFileNameWithoutExtension(filePath), 52);
                var diagSessionId = BuildBenchmarkCaptureSessionId(runToken);
                var scenarioId = StrProp("scenario_id");
                if (string.IsNullOrWhiteSpace(scenarioId)) scenarioId = "legends_siege_v1";
                var mapName = StrProp("map_name").Trim();
                var taggedMap = string.IsNullOrEmpty(mapName) ? $"BENCH:{scenarioId}" : $"BENCH:{scenarioId}:{mapName}";
                if (taggedMap.Length > 96) taggedMap = taggedMap[..96];

                var summaryPath = FindMatchingSummaryPath(gameDir, runIdRaw);
                bool summaryAttached = !string.IsNullOrEmpty(summaryPath);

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
                        runId = runIdRaw,
                        timestampUtc = StrProp("timestamp_utc"),
                        scenarioId,
                        scenarioVersion = IntProp("scenario_version"),
                        activePlayers = IntProp("active_players"),
                        buildingsPlaced = IntProp("buildings_placed"),
                        maxZoom = IntProp("max_zoom"),
                        presentInterval = IntProp("present_interval"),
                        asiArch = StrProp("asi_arch"),
                        diagCaptureSessionId = diagSessionId,
                        summaryAttached,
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
                        gpuP50Ms = DblProp("gpu_p50_ms"),
                        gpuP95Ms = DblProp("gpu_p95_ms"),
                        gpuP99Ms = DblProp("gpu_p99_ms"),
                        gpuMaxMs = DblProp("gpu_max_ms"),
                        gpuFpsAvg = DblProp("gpu_fps_avg"),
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
                    // Drop timeline/xml/session first so score/headroom/phases/CPU+GPU profiler fit under 24KB.
                    // Full raw JSON (with timeline, summary, logs, configs & diagnostics) is uploaded separately via diag-capture.
                    var compactObj = new
                    {
                        isBenchmark = true,
                        benchmark = new
                        {
                            schemaVersion = IntProp("schema_version"),
                            runId = runIdRaw,
                            timestampUtc = StrProp("timestamp_utc"),
                            scenarioId,
                            scenarioVersion = IntProp("scenario_version"),
                            activePlayers = IntProp("active_players"),
                            buildingsPlaced = IntProp("buildings_placed"),
                            maxZoom = IntProp("max_zoom"),
                            presentInterval = IntProp("present_interval"),
                            asiArch = StrProp("asi_arch"),
                            diagCaptureSessionId = diagSessionId,
                            summaryAttached,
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
                            uncappedCpuFps = DblProp("uncapped_cpu_fps"),
                            uncappedGpuFps = DblProp("uncapped_gpu_fps"),
                            gpuAvgMs = DblProp("gpu_avg_ms"),
                            gpuP50Ms = DblProp("gpu_p50_ms"),
                            gpuP95Ms = DblProp("gpu_p95_ms"),
                            gpuP99Ms = DblProp("gpu_p99_ms"),
                            gpuMaxMs = DblProp("gpu_max_ms"),
                            gpuFpsAvg = DblProp("gpu_fps_avg"),
                            gpuFps1PctLow = DblProp("gpu_fps_1pct_low"),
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
                                runId = runIdRaw,
                                timestampUtc = StrProp("timestamp_utc"),
                                scenarioId,
                                scenarioVersion = IntProp("scenario_version"),
                                activePlayers = IntProp("active_players"),
                                buildingsPlaced = IntProp("buildings_placed"),
                                maxZoom = IntProp("max_zoom"),
                                presentInterval = IntProp("present_interval"),
                                asiArch = StrProp("asi_arch"),
                                diagCaptureSessionId = diagSessionId,
                                summaryAttached,
                                mapName,
                                integrity = StrProp("integrity"),
                                settingsHash = StrProp("settings_hash"),
                                score = IntProp("score"),
                                grade = StrProp("grade"),
                                bottleneck = StrProp("bottleneck"),
                                vsyncCapped = IntProp("vsync_capped") != 0,
                                uncappedEstFps = DblProp("uncapped_est_fps"),
                                uncappedCpuFps = DblProp("uncapped_cpu_fps"),
                                uncappedGpuFps = DblProp("uncapped_gpu_fps"),
                                gpuAvgMs = DblProp("gpu_avg_ms"),
                                gpuP50Ms = DblProp("gpu_p50_ms"),
                                gpuP95Ms = DblProp("gpu_p95_ms"),
                                gpuP99Ms = DblProp("gpu_p99_ms"),
                                gpuMaxMs = DblProp("gpu_max_ms"),
                                gpuFpsAvg = DblProp("gpu_fps_avg"),
                                gpuFps1PctLow = DblProp("gpu_fps_1pct_low"),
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
                                runId = runIdRaw,
                                scenarioId,
                                scenarioVersion = IntProp("scenario_version"),
                                diagCaptureSessionId = diagSessionId,
                                summaryAttached,
                                mapName,
                                integrity = StrProp("integrity"),
                                score = IntProp("score"),
                                grade = StrProp("grade"),
                                bottleneck = StrProp("bottleneck"),
                                vsyncCapped = IntProp("vsync_capped") != 0,
                                uncappedEstFps = DblProp("uncapped_est_fps"),
                                uncappedCpuFps = DblProp("uncapped_cpu_fps"),
                                uncappedGpuFps = DblProp("uncapped_gpu_fps"),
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
                var rawBenchVramMb = IntProp("gpu_vram_mb");
                var resolvedVramMb = ResolveBenchmarkVramMb(rawBenchVramMb, vramGpu?.DedicatedVramBytes ?? 0);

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

                var perfMarker = Path.Combine(pendingDir, $".perf_sent_{runToken}");
                var bundleMarker = Path.Combine(pendingDir, $".bundle_sent_{runToken}");

                bool perfOk = File.Exists(perfMarker);
                if (!perfOk)
                {
                    perfOk = await api.SendPerfReportAsync(payload).ConfigureAwait(false);
                    if (perfOk)
                    {
                        TryTouchMarker(perfMarker);
                        TelemetryService.Instance.LogLocalOnly("info", "game", "benchmark_uploaded",
                            $"Uploaded benchmark {Path.GetFileName(filePath)} (score={IntProp("score")}, grade={StrProp("grade")}, avg={DblProp("fps_avg"):F1} FPS, diagId={diagSessionId})");
                    }
                }

                bool bundleOk = File.Exists(bundleMarker);
                if (!bundleOk)
                {
                    var benchWriteUtc = File.GetLastWriteTimeUtc(filePath);
                    var (metaJson, bundleFiles) = await BuildBenchmarkBundleAsync(
                        gameDir, diagSessionId, runToken, rawBytes, r, summaryPath, benchWriteUtc,
                        hw, cpuTier, selectedPreset, effectivePreset, recommendation,
                        presetUserModified, autoAppliedOnce, selectedMonitorDevice, selectedRefreshRate,
                        displayMode, targetMon, diag, sysEvents, gameVersion, username, deviceId,
                        rawBenchVramMb, resolvedVramMb).ConfigureAwait(false);
                    bundleOk = await api.SendDiagCaptureAsync(metaJson, bundleFiles).ConfigureAwait(false);
                    if (bundleOk)
                    {
                        TryTouchMarker(bundleMarker);
                        TelemetryService.Instance.LogLocalOnly("info", "game", "benchmark_bundle_uploaded",
                            $"Uploaded raw benchmark bundle '{diagSessionId}' ({bundleFiles.Count} files, summary={summaryAttached})");
                    }
                    else
                    {
                        TelemetryService.Instance.LogLocalOnly("warning", "game", "benchmark_bundle_deferred",
                            $"Deferred raw benchmark bundle '{diagSessionId}' (will retry without duplicating perf row)");
                    }
                }

                if (perfOk && bundleOk)
                {
                    TryDeleteFile(perfMarker);
                    TryDeleteFile(bundleMarker);
                    MoveFileOverwrite(filePath, Path.Combine(uploadedDir, Path.GetFileName(filePath)));
                    if (!string.IsNullOrEmpty(summaryPath) &&
                        summaryPath.StartsWith(pendingDir, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(summaryPath))
                    {
                        MoveFileOverwrite(summaryPath, Path.Combine(uploadedDir, Path.GetFileName(summaryPath)));
                    }
                    ++uploadedCount;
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
        finally
        {
            BenchmarkUploadGate.Release();
        }
    }

    internal static string BuildBenchmarkCaptureSessionId(string runToken)
    {
        var clean = SanitizeToken(runToken, 54);
        if (string.IsNullOrWhiteSpace(clean)) clean = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        return clean.StartsWith("bench_", StringComparison.OrdinalIgnoreCase) ? clean : $"bench_{clean}";
    }

    internal static string? TryExtractSummaryRunId(string summaryText)
    {
        if (string.IsNullOrWhiteSpace(summaryText)) return null;
        var m = SummaryRunIdRx.Match(summaryText);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    internal static string? FindMatchingSummaryPath(string gameDir, string runId)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(runId)) return null;
        var runToken = SanitizeToken(runId, 52);
        var staged = Path.Combine(gameDir, BenchmarksDirName, BenchmarksPendingSubdir, $"{runToken}.summary.txt");
        if (File.Exists(staged)) return staged;

        var latest = Path.Combine(gameDir, BenchmarksDirName, "latest_summary.txt");
        if (!File.Exists(latest)) return null;
        try
        {
            using var fs = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var buf = new char[2048];
            int n = sr.Read(buf, 0, buf.Length);
            var head = new string(buf, 0, Math.Max(0, n));
            var foundId = TryExtractSummaryRunId(head);
            return string.Equals(foundId, runId.Trim(), StringComparison.OrdinalIgnoreCase) ? latest : null;
        }
        catch
        {
            return null;
        }
    }

    private static FileSystemWatcher? StartBenchmarkSummaryWatcher(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return null;
        try
        {
            var pendDir = Path.Combine(gameDir, BenchmarksDirName, BenchmarksPendingSubdir);
            Directory.CreateDirectory(pendDir);
            SnapshotAllPendingSummaries(gameDir);

            var fsw = new FileSystemWatcher(pendDir, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            void OnPending(object? _, FileSystemEventArgs e)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        for (int attempt = 0; attempt < 5; attempt++)
                        {
                            if (TrySnapshotSummaryForJson(gameDir, e.FullPath)) break;
                            await Task.Delay(300).ConfigureAwait(false);
                        }
                    }
                    catch { }
                });
            }
            fsw.Created += OnPending;
            fsw.Renamed += (_, e) => OnPending(null, e);
            return fsw;
        }
        catch
        {
            return null;
        }
    }

    internal static void SnapshotAllPendingSummaries(string gameDir)
    {
        try
        {
            var pendDir = Path.Combine(gameDir, BenchmarksDirName, BenchmarksPendingSubdir);
            if (!Directory.Exists(pendDir)) return;
            foreach (var f in Directory.GetFiles(pendDir, "*.json", SearchOption.TopDirectoryOnly))
                TrySnapshotSummaryForJson(gameDir, f);
        }
        catch { }
    }

    internal static bool TrySnapshotSummaryForJson(string gameDir, string jsonPath)
    {
        try
        {
            if (!File.Exists(jsonPath)) return false;
            var latest = Path.Combine(gameDir, BenchmarksDirName, "latest_summary.txt");
            if (!File.Exists(latest)) return false;

            string runId;
            using (var doc = JsonDocument.Parse(File.ReadAllBytes(jsonPath)))
            {
                if (!doc.RootElement.TryGetProperty("run_id", out var ridEl) || ridEl.ValueKind != JsonValueKind.String)
                    return false;
                runId = ridEl.GetString()?.Trim() ?? string.Empty;
            }
            if (string.IsNullOrWhiteSpace(runId)) return false;

            var runToken = SanitizeToken(runId, 52);
            var pendDir = Path.Combine(gameDir, BenchmarksDirName, BenchmarksPendingSubdir);
            var dst = Path.Combine(pendDir, $"{runToken}.summary.txt");
            if (File.Exists(dst)) return true;

            byte[] bytes;
            using (var fs = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length <= 0 || fs.Length > MaxBundleFileBytes) return false;
                bytes = new byte[fs.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = fs.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read <= 0) return false;
                if (read != bytes.Length) bytes = bytes[..read];
            }

            var head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
            var foundId = TryExtractSummaryRunId(head);
            if (!string.Equals(foundId, runId, StringComparison.OrdinalIgnoreCase))
                return false;

            var tmp = dst + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, dst, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static async Task<(string MetaJson, List<(string FileName, string ContentType, byte[] Bytes)> Files)> BuildBenchmarkBundleAsync(
        string gameDir,
        string diagSessionId,
        string runToken,
        byte[] rawBenchBytes,
        JsonElement r,
        string? summaryPath,
        DateTime benchWriteUtc,
        HardwareProfile hw,
        CpuTier cpuTier,
        GraphicsPresetId selectedPreset,
        GraphicsPresetId effectivePreset,
        GraphicsRecommendation recommendation,
        bool presetUserModified,
        bool autoAppliedOnce,
        string selectedMonitorDevice,
        int selectedRefreshRate,
        string displayMode,
        DisplayMonitorInfo? targetMon,
        SessionDiagnosticReport diag,
        IReadOnlyList<DiagSessionService.SystemHealthEvent> sysEvents,
        string gameVersion,
        string? username,
        string? deviceId,
        int rawBenchVramMb,
        int resolvedVramMb,
        string? xmlPathOverride = null)
    {
        int IntProp(string name) => r.TryGetProperty(name, out var e) && e.TryGetInt32(out var v) ? v : 0;
        double DblProp(string name) => r.TryGetProperty(name, out var e) && e.TryGetDouble(out var v) ? v : 0.0;
        string StrProp(string name) => r.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? (e.GetString() ?? string.Empty) : string.Empty;

        var files = new List<(string FileName, string ContentType, byte[] Bytes)>();
        long totalBytes = 0;

        void TryAddFile(string fileName, string contentType, byte[] bytes)
        {
            if (bytes.Length == 0 || files.Count >= 24) return;
            if (bytes.Length > MaxBundleFileBytes || totalBytes + bytes.Length > MaxBundleTotalBytes) return;
            files.Add((fileName, contentType, bytes));
            totalBytes += bytes.Length;
        }

        // 1) Raw unmodified benchmark JSON (preserves full timeline, GPU percentiles, player/building counts, etc.)
        var rawName = $"bench_{runToken}.json";
        if (rawBenchBytes.Length <= MaxBundleFileBytes)
            TryAddFile(rawName, "application/json", rawBenchBytes);
        else
            TryAddFile(rawName, "application/json", rawBenchBytes[..MaxBundleFileBytes]);

        // 2) Full matched summary text (all 14 GPU passes, topPS#1..10, topVS#1..6, 12 exe_incl, maxLock caller RVA)
        bool summaryAttached = false;
        if (!string.IsNullOrEmpty(summaryPath) && File.Exists(summaryPath))
        {
            var sumBytes = await ReadHeadTailBytesAsync(summaryPath, 500_000, headBytes: 250_000).ConfigureAwait(false);
            if (sumBytes.Length > 0)
            {
                TryAddFile($"summary_{runToken}.txt", "text/plain", sumBytes);
                summaryAttached = true;
            }
        }

        // 3) Full sanitized sh2perf.ini (ALL sections, uploaded as .txt to match server allowedExts)
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        if (File.Exists(iniPath))
        {
            try
            {
                var safeIni = DesyncUploadService.SanitizeIniText(await File.ReadAllTextAsync(iniPath).ConfigureAwait(false));
                if (!string.IsNullOrWhiteSpace(safeIni))
                {
                    var b = Encoding.UTF8.GetBytes(safeIni);
                    TryAddFile("sh2perf_ini.txt", "text/plain", b.Length > 250_000 ? b[..250_000] : b);
                }
            }
            catch { }
        }

        // 4) Full sanitized dxvk.conf (.conf is allowed directly by server)
        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (File.Exists(dxvkPath))
        {
            try
            {
                var safeDxvk = DesyncUploadService.SanitizeIniText(await File.ReadAllTextAsync(dxvkPath).ConfigureAwait(false));
                if (!string.IsNullOrWhiteSpace(safeDxvk))
                {
                    var b = Encoding.UTF8.GetBytes(safeDxvk);
                    TryAddFile("dxvk.conf", "text/plain", b.Length > 100_000 ? b[..100_000] : b);
                }
            }
            catch { }
        }

        // 5) Full graphics XML config (uploaded as .txt because .xml is outside server allowedExts)
        var xmlPath = xmlPathOverride ?? GraphicsPresetService.DefaultGraphicsXmlPath;
        if (!string.IsNullOrWhiteSpace(xmlPath) && File.Exists(xmlPath))
        {
            var xmlBytes = await ReadHeadTailBytesAsync(xmlPath, 100_000, headBytes: 100_000).ConfigureAwait(false);
            if (xmlBytes.Length > 0)
                TryAddFile("graphics_settings_xml.txt", "text/plain", xmlBytes);
        }

        // 6) Session runtime logs (head+tail preserves adapter/version/init AND benchmark-end lines)
        foreach (var (logName, cap, head) in new[]
        {
            ("sh2perf.log", MaxBundleLogBytes, 120_000),
            ("StrongholdLegends_d3d9.log", MaxBundleLogBytes, 120_000)
        })
        {
            var lp = Path.Combine(gameDir, logName);
            if (!File.Exists(lp)) continue;
            var lb = await ReadHeadTailBytesAsync(lp, cap, head).ConfigureAwait(false);
            if (lb.Length > 0)
                TryAddFile(logName, "text/plain", lb);
        }

        // 7) Fresh optional profiler dumps produced near this benchmark run (skip stale logs from old sessions)
        foreach (var (optName, cType, cap, head) in new[]
        {
            ("profile_report.txt", "text/plain", 1_000_000, 120_000),
            ("gpu_frames.csv", "text/csv", 1_200_000, 65_536),
            ("frametimes.csv", "text/csv", 1_200_000, 65_536),
            ("freeze_report.log", "text/plain", 500_000, 65_536)
        })
        {
            var op = Path.Combine(gameDir, optName);
            if (!File.Exists(op)) continue;
            try
            {
                var wt = File.GetLastWriteTimeUtc(op);
                if (wt < benchWriteUtc.AddMinutes(-20) || wt > benchWriteUtc.AddMinutes(30))
                    continue;
            }
            catch { continue; }
            var ob = await ReadHeadTailBytesAsync(op, cap, head).ConfigureAwait(false);
            if (ob.Length > 0)
                TryAddFile(optName, cType, ob);
        }

        // 8) Recent 48h Windows GPU/TDR/WHEA events
        if (sysEvents.Count > 0)
        {
            var evText = string.Join("\n\n---\n\n",
                sysEvents.Select(e => $"[{e.TimeUtc:O}] {e.Provider} ID={e.EventId} ({e.Level}): {e.Message}"));
            var evBytes = Encoding.UTF8.GetBytes(evText);
            TryAddFile("system_gpu_events.txt", "text/plain", evBytes.Length > 250_000 ? evBytes[..250_000] : evBytes);
        }

        // 9) Binary hashes to confirm exact ASI / DXVK / EXE build
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bin in new[] { "sh2perf.asi", "d3d9.dll", "dxrenderer.dll", "StrongholdLegends.exe", "dragonfly.dll" })
        {
            var h = ComputeFileSha16(Path.Combine(gameDir, bin));
            if (!string.IsNullOrEmpty(h)) hashes[bin] = h;
        }

        // 10) Build searchable anomaly tags
        var anomalies = new List<string> { "BENCHMARK_BUNDLE" };
        void AddTag(string tag)
        {
            if (!string.IsNullOrWhiteSpace(tag) && !anomalies.Contains(tag, StringComparer.OrdinalIgnoreCase))
                anomalies.Add(tag);
        }
        bool vsyncCapped = IntProp("vsync_capped") != 0;
        var bottleneck = StrProp("bottleneck").Trim();
        if (vsyncCapped) AddTag("VSYNC_CAPPED");
        if (!string.IsNullOrEmpty(bottleneck)) AddTag($"BOTTLENECK_{SanitizeToken(bottleneck, 24).ToUpperInvariant()}");
        AddTag(summaryAttached ? "SUMMARY_MATCHED" : "SUMMARY_MISSING");
        foreach (var a in diag.Anomalies) AddTag(a);
        if (sysEvents.Any(e => e.Provider.Equals("Display", StringComparison.OrdinalIgnoreCase) && e.EventId == 4101))
            AddTag("GPU_TDR_4101_RECENT");
        if (sysEvents.Any(e => e.Provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase)))
            AddTag("WHEA_HARDWARE_ERROR");
        if (sysEvents.Any(e => e.Provider.Equals("nvlddmkm", StringComparison.OrdinalIgnoreCase) ||
                               e.Provider.Equals("amdkmdag", StringComparison.OrdinalIgnoreCase) ||
                               e.Provider.Equals("igfx", StringComparison.OrdinalIgnoreCase)))
            AddTag("GPU_DRIVER_EVENT_RECENT");

        var scenarioId = StrProp("scenario_id");
        if (string.IsNullOrWhiteSpace(scenarioId)) scenarioId = "legends_siege_v1";
        var grade = StrProp("grade");
        var score = IntProp("score");
        var attachedNames = files.Select(f => f.FileName).Append("perf_diagnostics.json").ToList();

        // 11) Full structured hardware + launcher session + diagnostics snapshot (omitted from /api/telemetry/perf compactObj)
        var diagObj = new
        {
            runId = StrProp("run_id"),
            scenarioId,
            scenarioVersion = IntProp("scenario_version"),
            summaryAttached,
            rawBenchVramMb,
            resolvedVramMb,
            attachedFiles = attachedNames,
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
                isPrimaryMonitor = targetMon?.IsPrimary ?? true,
                targetMonitorIndex = targetMon?.Index ?? 1,
                targetMonitorW = targetMon?.Width ?? hw.PrimaryMonitorWidth,
                targetMonitorH = targetMon?.Height ?? hw.PrimaryMonitorHeight,
                targetMonitorHz = targetMon?.RefreshHz ?? hw.PrimaryMonitorRefreshHz
            },
            hardware = new
            {
                os = hw.OsDescription,
                cpuName = hw.CpuName,
                physCores = hw.PhysicalCores,
                logicalCores = hw.LogicalCores,
                ramGb = Math.Round(hw.TotalRamBytes / (1024.0 * 1024.0 * 1024.0), 1),
                cpuTier = cpuTier switch
                {
                    CpuTier.Avx512 => "AVX-512",
                    CpuTier.Avx2 => "AVX2",
                    _ => "SSE2"
                },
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
                    vendorId = g.VendorId,
                    deviceId = g.DeviceId,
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
                dpiAwareness = diag.DpiAwareness,
                originalsInterfaceCount = diag.OriginalsInterfaceCount,
                uiCacheFileCount = diag.UiCacheFileCount,
                uiCacheHasFastIndex = diag.UiCacheHasFastIndex,
                dxrendererHooked = diag.DxrendererHooked,
                dxrendererSha16 = diag.DxrendererSha16,
                uiScaleOn = diag.UiScaleOn,
                uiScaleFirstRectScaled = diag.UiScaleFirstRectScaled,
                uiScaleUnexpectedCode = diag.UiScaleUnexpectedCode,
                uiScaleAtlases = diag.UiScaleAtlases.Take(24).ToDictionary(k => k.Key, v => v.Value),
                d3d9Mode = diag.D3d9Mode,
                rendererBackend = diag.RendererBackend,
                dxvkVariant = diag.DxvkVariantMatched,
                d3d9DllBytes = diag.D3d9Size,
                sh2PerfAsiBytes = diag.Sh2PerfAsiSize,
                dxvkVersion = diag.DxvkVersion,
                dxvkAdapter = diag.DxvkAdapter,
                dxvkDriver = diag.DxvkDriver,
                dxvkLockBypass = diag.DxvkLockBypass,
                dxvkCacheFlags = diag.DxvkEffectiveCacheFlags,
                dxvkWarnCount = diag.DxvkWarnCount,
                dxvkErrCount = diag.DxvkErrCount,
                ssaaEnabledInLog = diag.SsaaEnabledInLog,
                ssaaVkInstCalls = diag.SsaaVkInstCalls,
                ssaaVkDevCalls = diag.SsaaVkDevCalls,
                ssaaPipesTotal = diag.SsaaPipesTotal,
                ssaaZeroCallWarning = diag.SsaaZeroCallWarning,
                forceSampleRateShadingInConf = diag.ForceSampleRateShadingInConf,
                hasDuplicateDxvkCacheKey = diag.HasDuplicateDxvkCacheKey,
                iniMissingSections = diag.IniMissingSections,
                fastPostTarget = diag.FastPostTarget,
                persianInitOk = diag.PersianInitOk,
                parsedResW = diag.ParsedResW,
                parsedResH = diag.ParsedResH,
                parsedRefreshHz = diag.ParsedRefreshHz,
                parsedMsaa = diag.ParsedMsaa,
                anomalies = diag.Anomalies
            },
            binaryHashes = hashes
        };
        TryAddFile("perf_diagnostics.json", "application/json",
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(diagObj, new JsonSerializerOptions { WriteIndented = true })));

        var reason = $"benchmark:{SanitizeToken(scenarioId, 48)}:{SanitizeToken(grade, 8)}:{score}";
        if (reason.Length > 150) reason = reason[..150];

        var metaObj = new
        {
            schema = 1,
            sessionId = diagSessionId,
            reason,
            bisectMode = "benchmark",
            username,
            deviceId,
            launcherVersion = LauncherUpdater.CurrentVersion,
            gameVersion,
            exitCode = 0,
            durationSec = Math.Round(DblProp("gameplay_sec"), 1),
            capturedUtc = DateTime.UtcNow.ToString("O"),
            rendererBackend = StrProp("renderer_backend").Length > 0 ? StrProp("renderer_backend") : diag.RendererBackend,
            dxvkVersion = diag.DxvkVersion,
            dxvkAdapter = diag.DxvkAdapter,
            dxvkDriver = diag.DxvkDriver,
            windowsDpiScalePct = diag.WindowsDpiScalePct,
            anomalies,
            hashes,
            systemGpuEventCount = sysEvents.Count,
            hasScreenshots = false,
            benchmark = new
            {
                runId = StrProp("run_id"),
                scenarioId,
                scenarioVersion = IntProp("scenario_version"),
                mapName = StrProp("map_name"),
                score,
                grade,
                bottleneck,
                vsyncCapped,
                summaryAttached,
                fpsAvg = DblProp("fps_avg"),
                uncappedEstFps = DblProp("uncapped_est_fps"),
                uncappedCpuFps = DblProp("uncapped_cpu_fps"),
                uncappedGpuFps = DblProp("uncapped_gpu_fps"),
                gpuAvgMs = DblProp("gpu_avg_ms"),
                gpuP50Ms = DblProp("gpu_p50_ms"),
                gpuP95Ms = DblProp("gpu_p95_ms"),
                gpuP99Ms = DblProp("gpu_p99_ms"),
                gpuMaxMs = DblProp("gpu_max_ms"),
                activePlayers = IntProp("active_players"),
                buildingsPlaced = IntProp("buildings_placed"),
                maxZoom = IntProp("max_zoom"),
                presentInterval = IntProp("present_interval"),
                asiArch = StrProp("asi_arch")
            }
        };

        var metaJson = JsonSerializer.Serialize(metaObj, new JsonSerializerOptions { WriteIndented = true });
        return (metaJson, files);
    }

    internal static async Task<byte[]> ReadHeadTailBytesAsync(string path, int maxBytes, int headBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (len <= 0 || maxBytes <= 0) return [];
            if (len <= maxBytes)
            {
                var buf = new byte[len];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = await fs.ReadAsync(buf.AsMemory(read, buf.Length - read)).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                return read == buf.Length ? buf : buf[..read];
            }

            int hTake = Math.Clamp(headBytes, 0, Math.Max(0, maxBytes / 2));
            var marker = Encoding.UTF8.GetBytes($"\n\n... [TRUNCATED MIDDLE: {len - maxBytes} bytes omitted] ...\n\n");
            int tTake = maxBytes - hTake - marker.Length;
            if (tTake <= 0)
            {
                hTake = Math.Min((int)len, maxBytes);
                marker = [];
                tTake = 0;
            }

            using var ms = new MemoryStream(maxBytes);
            if (hTake > 0)
            {
                var hBuf = new byte[hTake];
                int hr = 0;
                while (hr < hTake)
                {
                    int n = await fs.ReadAsync(hBuf.AsMemory(hr, hTake - hr)).ConfigureAwait(false);
                    if (n <= 0) break;
                    hr += n;
                }
                ms.Write(hBuf, 0, hr);
            }
            if (marker.Length > 0) ms.Write(marker, 0, marker.Length);
            if (tTake > 0)
            {
                fs.Seek(-tTake, SeekOrigin.End);
                var tBuf = new byte[tTake];
                int tr = 0;
                while (tr < tTake)
                {
                    int n = await fs.ReadAsync(tBuf.AsMemory(tr, tTake - tr)).ConfigureAwait(false);
                    if (n <= 0) break;
                    tr += n;
                }
                ms.Write(tBuf, 0, tr);
            }
            return ms.ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string ComputeFileSha16(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(fs))[..16].ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string SanitizeToken(string value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "run";
        var s = SafeTokenRx.Replace(value.Trim(), "_");
        return s.Length <= maxLen ? s : s[..maxLen];
    }

    private static void DisposeWatcher(FileSystemWatcher? fsw)
    {
        try { fsw?.Dispose(); } catch { }
    }

    private static void TryTouchMarker(string path)
    {
        try { File.WriteAllText(path, DateTime.UtcNow.ToString("O")); } catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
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
