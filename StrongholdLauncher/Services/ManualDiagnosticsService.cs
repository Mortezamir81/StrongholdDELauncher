using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

public enum ManualDiagOutcome
{
    Success,
    Partial,
    Failed
}

public sealed record ManualDiagResult(
    ManualDiagOutcome Outcome,
    string SessionId,
    long? CaptureId,
    int SavedFiles,
    int ExpectedFiles,
    long RawBytes,
    long CompressedZipBytes,
    string? LocalZipPath,
    int BenchmarkCount,
    int PendingBenchmarkCount,
    int SummaryCount,
    int DesyncCount,
    string? ErrorMessage);

public sealed record ManualDiagBundle(
    string SessionId,
    string MetaJson,
    List<(string FileName, string ContentType, byte[] Bytes)> Files,
    long RawBytes,
    int BenchmarkCount,
    int PendingBenchmarkCount,
    int SummaryCount,
    int DesyncCount);

/// <summary>
/// Builds and uploads a comprehensive, privacy-scrubbed diagnostic package containing
/// every benchmark (pending, latest, uploaded &amp; root), summaries, game logs, profiler CSVs,
/// sanitized configs, desync reports, launcher logs, Windows GPU/crash events, binary hashes,
/// and directory inventories. Always archives a local compressed ZIP and verifies the server's
/// actual receipt ({ ok, id, files }) so the UI never falsely claims success.
/// </summary>
public static class ManualDiagnosticsService
{
    private const int MaxFileBytes = 1_850_000;      // safely below server 2 MB per-file cap
    private const int MaxTotalBytes = 11_000_000;    // safely below server 12 MB total cap
    private const int MaxFileCount = 24;             // safely below server 25 files cap
    private const int MaxLocalZipArchives = 5;
    private static readonly Regex SafeIdRx = new(@"[^a-zA-Z0-9._-]", RegexOptions.Compiled);

    public static string LocalExportsDir => Path.Combine(TelemetryService.LogsDir, "diag_exports");

    public static async Task<ManualDiagResult> CollectAndUploadAsync(
        ApiClient? api,
        string? gameDir,
        HardwareProfile? hw,
        LauncherSettings settings,
        CpuTier cpuTier,
        GraphicsPresetId effectivePreset,
        GraphicsRecommendation? recommendation,
        string gameVersion,
        string? username,
        string? deviceId,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        statusProgress?.Report("در حال جمع‌آوری بنچمارک‌ها، لاگ‌ها و تنظیمات...");
        var bundle = await Task.Run(() => BuildBundleAsync(
            gameDir ?? string.Empty, hw, settings, cpuTier, effectivePreset, recommendation,
            gameVersion, username, deviceId, api?.BaseUrl ?? string.Empty), ct).ConfigureAwait(false);

        statusProgress?.Report("در حال فشرده‌سازی بسته عیب‌یابی (ZIP)...");
        var (zipPath, zipBytes) = await Task.Run(() => SaveLocalCompressedZip(bundle, username), ct).ConfigureAwait(false);

        if (api == null)
        {
            return new ManualDiagResult(
                ManualDiagOutcome.Failed, bundle.SessionId, null, 0, bundle.Files.Count,
                bundle.RawBytes, zipBytes, zipPath, bundle.BenchmarkCount, bundle.PendingBenchmarkCount,
                bundle.SummaryCount, bundle.DesyncCount,
                "اتصال به سرور در دسترس نیست.");
        }

        statusProgress?.Report($"در حال ارسال {bundle.Files.Count} فایل ({FormatBytesCompact(bundle.RawBytes)} خام / {FormatBytesCompact(zipBytes)} فشرده)...");
        var upload = await api.SendDiagCaptureDetailedAsync(bundle.MetaJson, bundle.Files, timeoutSeconds: 90, ct).ConfigureAwait(false);

        if (!upload.Ok)
        {
            return new ManualDiagResult(
                ManualDiagOutcome.Failed, bundle.SessionId, upload.CaptureId, upload.SavedFiles, upload.ExpectedFiles,
                bundle.RawBytes, zipBytes, zipPath, bundle.BenchmarkCount, bundle.PendingBenchmarkCount,
                bundle.SummaryCount, bundle.DesyncCount,
                upload.ErrorMessage ?? "ارسال بسته به سرور ناموفق بود.");
        }

        var outcome = upload.SavedFiles < upload.ExpectedFiles
            ? ManualDiagOutcome.Partial
            : ManualDiagOutcome.Success;
        string? partialMsg = outcome == ManualDiagOutcome.Partial
            ? $"فقط {upload.SavedFiles} از {upload.ExpectedFiles} فایل روی سرور ثبت شد (شناسه #{upload.CaptureId})."
            : null;

        TelemetryService.Instance.LogLocalOnly(
            outcome == ManualDiagOutcome.Success ? "info" : "warning",
            "launcher",
            "manual_diag_bundle_uploaded",
            $"Manual diag '{bundle.SessionId}' -> #{upload.CaptureId} saved={upload.SavedFiles}/{upload.ExpectedFiles} raw={bundle.RawBytes}B zip={zipBytes}B bench={bundle.BenchmarkCount} pending={bundle.PendingBenchmarkCount}");

        return new ManualDiagResult(
            outcome, bundle.SessionId, upload.CaptureId, upload.SavedFiles, upload.ExpectedFiles,
            bundle.RawBytes, zipBytes, zipPath, bundle.BenchmarkCount, bundle.PendingBenchmarkCount,
            bundle.SummaryCount, bundle.DesyncCount, partialMsg);
    }

    internal static async Task<ManualDiagBundle> BuildBundleAsync(
        string gameDir,
        HardwareProfile? hw,
        LauncherSettings? settings,
        CpuTier cpuTier,
        GraphicsPresetId effectivePreset,
        GraphicsRecommendation? recommendation,
        string gameVersion,
        string? username,
        string? deviceId,
        string serverBaseUrl,
        string? xmlPathOverride = null,
        string? launcherLogsDirOverride = null,
        string? downloadLogPathOverride = null,
        bool includeSystemEventLogs = true)
    {
        var nowUtc = DateTime.UtcNow;
        var rand4 = Guid.NewGuid().ToString("N")[..4];
        var sessionId = $"manual_{nowUtc:yyyyMMdd_HHmmss}_{rand4}";
        bool hasGameDir = !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir);

        var files = new List<(string FileName, string ContentType, byte[] Bytes)>();
        var manifest = new List<object>();
        var skipped = new List<string>();
        long totalBytes = 0;

        bool TryAdd(string name, string contentType, byte[] bytes, long originalLen = -1, bool truncated = false)
        {
            if (bytes.Length == 0)
            {
                skipped.Add($"{name}:empty");
                return false;
            }
            if (files.Count >= MaxFileCount)
            {
                skipped.Add($"{name}:file_limit");
                return false;
            }
            if (bytes.Length > MaxFileBytes)
            {
                skipped.Add($"{name}:exceeds_file_cap({bytes.Length})");
                return false;
            }
            if (totalBytes + bytes.Length > MaxTotalBytes)
            {
                skipped.Add($"{name}:exceeds_total_cap({bytes.Length})");
                return false;
            }
            files.Add((name, contentType, bytes));
            totalBytes += bytes.Length;
            manifest.Add(new
            {
                name,
                rawBytes = originalLen >= 0 ? originalLen : bytes.Length,
                packedBytes = bytes.Length,
                truncated
            });
            return true;
        }

        // Reserve space conceptually by collecting critical JSONs first, then building full_diagnostics.json at the very end
        // while keeping ~320 KB reserved so full_diagnostics.json ALWAYS fits.
        const int reservedForDiagJson = 320_000;
        bool TryAddWithReserve(string name, string contentType, byte[] bytes, long originalLen = -1, bool truncated = false)
        {
            if (totalBytes + bytes.Length > MaxTotalBytes - reservedForDiagJson)
            {
                skipped.Add($"{name}:reserved_for_diag_json");
                return false;
            }
            return TryAdd(name, contentType, bytes, originalLen, truncated);
        }

        // 1) Collect ALL benchmarks (pending first, then latest/root/uploaded deduplicated newest-first)
        var pendingBenchFiles = new List<string>();
        var pendingInvalidFiles = new List<string>();
        var uploadedBenchFiles = new List<string>();
        var rootBenchFiles = new List<string>();
        var perfMarkers = new List<string>();
        var bundleMarkers = new List<string>();

        if (hasGameDir)
        {
            var benchRoot = Path.Combine(gameDir, PerfTelemetryService.BenchmarksDirName);
            var pendDir = Path.Combine(benchRoot, PerfTelemetryService.BenchmarksPendingSubdir);
            var upDir = Path.Combine(benchRoot, PerfTelemetryService.BenchmarksUploadedSubdir);

            if (Directory.Exists(pendDir))
            {
                try
                {
                    foreach (var f in Directory.GetFiles(pendDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        var nm = Path.GetFileName(f);
                        if (nm.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) pendingBenchFiles.Add(f);
                        else if (nm.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase)) pendingInvalidFiles.Add(nm);
                        else if (nm.StartsWith(".perf_sent_", StringComparison.OrdinalIgnoreCase)) perfMarkers.Add(nm);
                        else if (nm.StartsWith(".bundle_sent_", StringComparison.OrdinalIgnoreCase)) bundleMarkers.Add(nm);
                    }
                }
                catch { }
            }
            if (Directory.Exists(upDir))
            {
                try
                {
                    uploadedBenchFiles.AddRange(Directory.GetFiles(upDir, "*.json", SearchOption.TopDirectoryOnly));
                }
                catch { }
            }
            if (Directory.Exists(benchRoot))
            {
                try
                {
                    rootBenchFiles.AddRange(Directory.GetFiles(benchRoot, "*.json", SearchOption.TopDirectoryOnly));
                }
                catch { }
            }
        }

        var pendingPack = PackJsonCollection(pendingBenchFiles, "pending", maxBytes: 1_750_000, deduplicateByRunId: false);
        if (pendingPack.Bytes.Length > 0)
            TryAddWithReserve("benchmarks_pending.json", "application/json", pendingPack.Bytes, pendingPack.RawBytes, pendingPack.Truncated);

        var archiveSources = new List<(string Path, string Label)>();
        foreach (var f in rootBenchFiles) archiveSources.Add((f, "root"));
        foreach (var f in uploadedBenchFiles) archiveSources.Add((f, "uploaded"));
        var orderedArchive = archiveSources
            .OrderByDescending(x => SafeLastWriteUtc(x.Path))
            .ToList();

        var seenRunIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var part1 = PackJsonCollectionSplit(orderedArchive, seenRunIds, maxBytes: 1_750_000, startIndex: 0, out int nextIdx);
        if (part1.Bytes.Length > 0)
            TryAddWithReserve("benchmarks_archive_1.json", "application/json", part1.Bytes, part1.RawBytes, part1.Truncated);

        int uniquePackedBenchmarks = pendingPack.PackedCount + part1.PackedCount;

        // 2) Summaries (latest_summary.txt + staged pending *.summary.txt + recent uploaded *.summary.txt)
        int summaryCount = 0;
        if (hasGameDir)
        {
            var sumBytes = PackBenchmarkSummaries(gameDir, maxBytes: 1_400_000, out summaryCount, out bool sumTrunc, out long sumRaw);
            if (sumBytes.Length > 0)
                TryAddWithReserve("benchmarks_summaries.txt", "text/plain", sumBytes, sumRaw, sumTrunc);
        }

        // 3) Configs & passive perf_summary.json (ALL sections, scrubbed!)
        if (hasGameDir)
        {
            var iniPath = Path.Combine(gameDir, "sh2perf.ini");
            if (File.Exists(iniPath))
            {
                try
                {
                    var raw = await File.ReadAllTextAsync(iniPath).ConfigureAwait(false);
                    var clean = DesyncUploadService.SanitizeIniText(raw);
                    var b = Encoding.UTF8.GetBytes(clean);
                    var trunc = b.Length > 250_000;
                    TryAddWithReserve("sh2perf_ini.txt", "text/plain", trunc ? b[..250_000] : b, b.Length, trunc);
                }
                catch (Exception ex) { skipped.Add($"sh2perf_ini.txt:{ex.GetType().Name}"); }
            }

            var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
            if (File.Exists(dxvkPath))
            {
                try
                {
                    var raw = await File.ReadAllTextAsync(dxvkPath).ConfigureAwait(false);
                    var clean = DesyncUploadService.SanitizeIniText(raw);
                    var b = Encoding.UTF8.GetBytes(clean);
                    var trunc = b.Length > 100_000;
                    TryAddWithReserve("dxvk.conf", "text/plain", trunc ? b[..100_000] : b, b.Length, trunc);
                }
                catch (Exception ex) { skipped.Add($"dxvk.conf:{ex.GetType().Name}"); }
            }

            var perfSumPath = Path.Combine(gameDir, PerfTelemetryService.SummaryFileName);
            if (File.Exists(perfSumPath))
            {
                var rawLen = SafeFileLength(perfSumPath);
                var b = await PerfTelemetryService.ReadHeadTailBytesAsync(perfSumPath, 400_000, headBytes: 120_000).ConfigureAwait(false);
                if (b.Length > 0) TryAddWithReserve("perf_summary.json", "application/json", b, rawLen, rawLen > 400_000);
            }
        }

        var xmlPath = xmlPathOverride ?? GraphicsPresetService.DefaultGraphicsXmlPath;
        if (!string.IsNullOrWhiteSpace(xmlPath) && File.Exists(xmlPath))
        {
            var rawLen = SafeFileLength(xmlPath);
            var b = await PerfTelemetryService.ReadHeadTailBytesAsync(xmlPath, 100_000, headBytes: 100_000).ConfigureAwait(false);
            if (b.Length > 0) TryAddWithReserve("graphics_settings_xml.txt", "text/plain", b, rawLen, rawLen > 100_000);
        }

        // 4) Launcher's own logs (scrubbed!)
        var launcherLogsBytes = BuildLauncherLogsBytes(launcherLogsDirOverride, downloadLogPathOverride, maxBytes: 500_000, out long llRaw, out bool llTrunc);
        if (launcherLogsBytes.Length > 0)
            TryAddWithReserve("launcher_logs.txt", "text/plain", launcherLogsBytes, llRaw, llTrunc);

        // 5) Game runtime logs & profiler outputs (head+tail preserves startup headers & final lines!)
        if (hasGameDir)
        {
            foreach (var (fileName, contentType, cap, head) in new[]
            {
                ("sh2perf.log", "text/plain", 1_100_000, 120_000),
                ("StrongholdLegends_d3d9.log", "text/plain", 900_000, 120_000),
                ("freeze_report.log", "text/plain", 350_000, 65_536),
                ("profile_report.txt", "text/plain", 650_000, 120_000),
                ("gpu_frames.csv", "text/csv", 600_000, 65_536),
                ("frametimes.csv", "text/csv", 600_000, 65_536),
                ("sh2perf_p2.log", "text/plain", 300_000, 65_536),
                ("sh2perf_p3.log", "text/plain", 300_000, 65_536)
            })
            {
                var p = Path.Combine(gameDir, fileName);
                if (!File.Exists(p)) continue;
                var rawLen = SafeFileLength(p);
                var b = await PerfTelemetryService.ReadHeadTailBytesAsync(p, cap, head).ConfigureAwait(false);
                if (b.Length > 0)
                    TryAddWithReserve(fileName, contentType, b, rawLen, rawLen > cap);
            }
        }

        // 6) Desync reports (pending + recent uploaded)
        int desyncCount = 0;
        if (hasGameDir)
        {
            var desyncFiles = new List<(string Path, string Label)>();
            var dp = DesyncUploadService.GetPendingDir(gameDir);
            var du = DesyncUploadService.GetUploadedDir(gameDir);
            if (Directory.Exists(dp))
                try { foreach (var f in Directory.GetFiles(dp, "*.json")) desyncFiles.Add((f, "pending")); } catch { }
            if (Directory.Exists(du))
                try { foreach (var f in Directory.GetFiles(du, "*.json")) desyncFiles.Add((f, "uploaded")); } catch { }
            if (desyncFiles.Count > 0)
            {
                var orderedDesync = desyncFiles.OrderByDescending(x => SafeLastWriteUtc(x.Path)).ToList();
                var dSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dPack = PackJsonCollectionSplit(orderedDesync, dSeen, maxBytes: 550_000, startIndex: 0, out _);
                desyncCount = dPack.PackedCount;
                if (dPack.Bytes.Length > 0)
                    TryAddWithReserve("desync_reports.json", "application/json", dPack.Bytes, dPack.RawBytes, dPack.Truncated);
            }
        }

        // 7) Windows GPU/TDR/WHEA & Application crash events
        var sysEvents = includeSystemEventLogs
            ? DiagSessionService.QuerySystemGpuHealthEvents(nowUtc.AddHours(-48))
            : [];
        if (sysEvents.Count > 0)
        {
            var evText = string.Join("\n\n---\n\n",
                sysEvents.Select(e => $"[{e.TimeUtc:O}] {e.Provider} ID={e.EventId} ({e.Level}): {e.Message}"));
            var evBytes = Encoding.UTF8.GetBytes(evText);
            var trunc = evBytes.Length > 200_000;
            TryAddWithReserve("system_gpu_events.txt", "text/plain", trunc ? evBytes[..200_000] : evBytes, evBytes.Length, trunc);
        }

        if (includeSystemEventLogs)
        {
            var crashText = QueryRecentAppCrashesText(nowUtc.AddDays(-7));
            if (!string.IsNullOrWhiteSpace(crashText))
            {
                var cb = Encoding.UTF8.GetBytes(crashText);
                var trunc = cb.Length > 200_000;
                TryAddWithReserve("windows_crash_events.txt", "text/plain", trunc ? cb[..200_000] : cb, cb.Length, trunc);
            }
        }

        // 8) Second archive part if plenty of budget remains and older benchmarks exist
        if (nextIdx < orderedArchive.Count && totalBytes < MaxTotalBytes - reservedForDiagJson - 200_000)
        {
            var avail = Math.Min(1_500_000, (int)(MaxTotalBytes - reservedForDiagJson - totalBytes));
            if (avail > 64_000)
            {
                var part2 = PackJsonCollectionSplit(orderedArchive, seenRunIds, maxBytes: avail, startIndex: nextIdx, out _);
                if (part2.Bytes.Length > 0)
                {
                    TryAddWithReserve("benchmarks_archive_2.json", "application/json", part2.Bytes, part2.RawBytes, part2.Truncated);
                    uniquePackedBenchmarks += part2.PackedCount;
                }
            }
        }

        // 9) Full diagnostics report, directory inventory & binary hashes (always fits thanks to reservedForDiagJson!)
        var diag = hasGameDir
            ? GameDiagnosticsService.AnalyzeGameDir(gameDir)
            : new SessionDiagnosticReport();

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (hasGameDir)
        {
            foreach (var bin in new[] { "sh2perf.asi", "d3d9.dll", "dxrenderer.dll", "StrongholdLegends.exe", "dragonfly.dll" })
            {
                var h = ComputeFileSha16(Path.Combine(gameDir, bin));
                if (!string.IsNullOrEmpty(h)) hashes[bin] = h;
            }
        }
        var appDir = AppContext.BaseDirectory;
        foreach (var bin in new[] { "StrongholdLegendsLauncher.dll", "StrongholdLegendsLauncher.exe" })
        {
            var h = ComputeFileSha16(Path.Combine(appDir, bin));
            if (!string.IsNullOrEmpty(h)) hashes[bin] = h;
        }

        var inventory = new
        {
            gameRoot = hasGameDir ? ListDirEntries(gameDir, maxEntries: 120, exts: [".log", ".csv", ".json", ".ini", ".conf", ".asi", ".dll", ".exe", ".xml", ".dat"]) : [],
            benchmarksRoot = hasGameDir ? ListDirEntries(Path.Combine(gameDir, "benchmarks"), maxEntries: 100) : [],
            benchmarksPending = hasGameDir ? ListDirEntries(Path.Combine(gameDir, "benchmarks", "pending"), maxEntries: 100) : [],
            benchmarksUploaded = hasGameDir ? ListDirEntries(Path.Combine(gameDir, "benchmarks", "uploaded"), maxEntries: 100) : [],
            desyncPending = hasGameDir ? ListDirEntries(DesyncUploadService.GetPendingDir(gameDir), maxEntries: 60) : [],
            desyncUploaded = hasGameDir ? ListDirEntries(DesyncUploadService.GetUploadedDir(gameDir), maxEntries: 60) : []
        };

        var diagPayload = new
        {
            schema = 1,
            sessionId,
            capturedUtc = nowUtc.ToString("O"),
            username,
            deviceId,
            launcherVersion = LauncherUpdater.CurrentVersion,
            gameVersion,
            serverBaseUrl,
            gameDir,
            appDir,
            appDirIsSafeExclusion = DefenderExclusionService.IsSafeDedicatedExclusionDir(appDir),
            hasGameDir,
            benchmarkStats = new
            {
                pendingCount = pendingBenchFiles.Count,
                pendingInvalidCount = pendingInvalidFiles.Count,
                pendingInvalidFiles,
                perfMarkers,
                bundleMarkers,
                uploadedCount = uploadedBenchFiles.Count,
                rootBenchCount = rootBenchFiles.Count,
                uniquePackedCount = uniquePackedBenchmarks,
                summaryCount,
                desyncCount
            },
            launcherSettings = settings == null ? null : new
            {
                selectedPreset = settings.SelectedGraphicsPreset.ToString(),
                effectivePreset = effectivePreset.ToString(),
                recommendedPreset = recommendation?.Preset.ToString(),
                autoGpuScore = recommendation?.GpuScore,
                autoCpuScore = recommendation?.CpuScore,
                selectedCpuTier = settings.SelectedCpuTier.ToString(),
                useNativeD3d9Fallback = settings.UseNativeD3d9Fallback,
                forceSafeShadowsOff = settings.ForceSafeShadowsOff,
                dxvkConfigMigrationVersion = settings.DxvkConfigMigrationVersion,
                selectedMonitorDevice = settings.SelectedMonitorDevice,
                selectedRefreshRate = settings.SelectedRefreshRate,
                graphicsUserModified = settings.GraphicsUserModified,
                graphicsAutoAppliedOnce = settings.GraphicsAutoAppliedOnce,
                maxConcurrentDownloads = settings.MaxConcurrentDownloads,
                bandwidthLimitBytesPerSec = settings.BandwidthLimitBytesPerSec,
                needsGameVerify = settings.NeedsGameVerify,
                installedGameVersion = settings.InstalledGameVersion
            },
            hardware = hw == null ? null : new
            {
                os = hw.OsDescription,
                cpuName = hw.CpuName,
                physCores = hw.PhysicalCores,
                logicalCores = hw.LogicalCores,
                ramGb = Math.Round(hw.TotalRamBytes / (1024.0 * 1024.0 * 1024.0), 1),
                cpuTier = cpuTier switch { CpuTier.Avx512 => "AVX-512", CpuTier.Avx2 => "AVX2", _ => "SSE2" },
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
            binaryHashes = hashes,
            directoryInventory = inventory,
            attachedFilesManifest = manifest,
            skippedOrMissing = skipped
        };
        var diagBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(diagPayload, new JsonSerializerOptions { WriteIndented = true }));
        if (diagBytes.Length > MaxFileBytes)
            diagBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(diagPayload));
        if (diagBytes.Length <= MaxFileBytes)
            TryAdd("full_diagnostics.json", "application/json", diagBytes);

        // 10) Build concise searchable meta.json
        var anomalies = new List<string> { "MANUAL_DIAGNOSTICS" };
        void AddTag(string tag)
        {
            if (!string.IsNullOrWhiteSpace(tag) && anomalies.Count < 32 && !anomalies.Contains(tag, StringComparer.OrdinalIgnoreCase))
                anomalies.Add(tag);
        }
        if (uniquePackedBenchmarks > 0) AddTag("HAS_BENCHMARKS");
        if (pendingBenchFiles.Count > 0) AddTag("HAS_PENDING_BENCHMARKS");
        if (pendingInvalidFiles.Count > 0) AddTag("HAS_INVALID_BENCHMARKS");
        if (desyncCount > 0) AddTag("HAS_DESYNC");
        foreach (var a in diag.Anomalies) AddTag(a);
        if (sysEvents.Any(e => e.Provider.Equals("Display", StringComparison.OrdinalIgnoreCase) && e.EventId == 4101))
            AddTag("GPU_TDR_4101_RECENT");
        if (sysEvents.Any(e => e.Provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase)))
            AddTag("WHEA_HARDWARE_ERROR");

        var reason = $"manual_diag:bench={uniquePackedBenchmarks}:pend={pendingBenchFiles.Count}:files={files.Count}";
        if (reason.Length > 150) reason = reason[..150];

        var metaObj = new
        {
            schema = 1,
            sessionId,
            reason,
            bisectMode = "manual_diag",
            username,
            deviceId,
            launcherVersion = LauncherUpdater.CurrentVersion,
            gameVersion,
            exitCode = 0,
            durationSec = 0.0,
            capturedUtc = nowUtc.ToString("O"),
            rendererBackend = diag.RendererBackend,
            dxvkVersion = diag.DxvkVersion,
            dxvkAdapter = diag.DxvkAdapter,
            dxvkDriver = diag.DxvkDriver,
            windowsDpiScalePct = diag.WindowsDpiScalePct,
            anomalies,
            hashes,
            systemGpuEventCount = sysEvents.Count,
            hasScreenshots = false,
            manual = new
            {
                totalRawBytes = totalBytes,
                fileCount = files.Count,
                benchmarkCount = uniquePackedBenchmarks,
                pendingBenchmarkCount = pendingBenchFiles.Count,
                pendingInvalidCount = pendingInvalidFiles.Count,
                summaryCount,
                desyncCount
            }
        };
        var metaJson = JsonSerializer.Serialize(metaObj, new JsonSerializerOptions { WriteIndented = true });

        return new ManualDiagBundle(
            sessionId, metaJson, files, totalBytes,
            uniquePackedBenchmarks, pendingBenchFiles.Count, summaryCount, desyncCount);
    }

    internal static (string? ZipPath, long ZipBytes) SaveLocalCompressedZip(ManualDiagBundle bundle, string? username)
    {
        try
        {
            Directory.CreateDirectory(LocalExportsDir);
            var safeUser = SafeIdRx.Replace(string.IsNullOrWhiteSpace(username) ? "guest" : username.Trim(), "_");
            if (safeUser.Length > 24) safeUser = safeUser[..24];
            var zipName = $"diag_{safeUser}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.zip";
            var zipPath = Path.Combine(LocalExportsDir, zipName);

            using (var fs = File.Create(zipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                void WriteEntry(string name, byte[] data)
                {
                    var entry = zip.CreateEntry(name, CompressionLevel.SmallestSize);
                    using var es = entry.Open();
                    es.Write(data, 0, data.Length);
                }
                WriteEntry("meta.json", Encoding.UTF8.GetBytes(bundle.MetaJson));
                foreach (var (name, _, bytes) in bundle.Files)
                    WriteEntry(name, bytes);
            }

            var len = new FileInfo(zipPath).Length;
            try
            {
                foreach (var old in Directory.GetFiles(LocalExportsDir, "diag_*.zip")
                             .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                             .Skip(MaxLocalZipArchives))
                {
                    try { File.Delete(old); } catch { }
                }
            }
            catch { }
            return (zipPath, len);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "launcher", "manual_diag_zip_error", "Failed creating local diagnostic ZIP", ex);
            return (null, 0);
        }
    }

    public static string FormatBytesCompact(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    private sealed record PackResult(byte[] Bytes, int PackedCount, long RawBytes, bool Truncated);

    private static PackResult PackJsonCollection(IEnumerable<string> paths, string label, int maxBytes, bool deduplicateByRunId)
    {
        var items = paths.OrderByDescending(SafeLastWriteUtc).Select(p => (p, label)).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return PackJsonCollectionSplit(items, deduplicateByRunId ? seen : null, maxBytes, 0, out _);
    }

    private static PackResult PackJsonCollectionSplit(
        List<(string Path, string Label)> orderedItems,
        HashSet<string>? seenRunIds,
        int maxBytes,
        int startIndex,
        out int nextIndex)
    {
        nextIndex = startIndex;
        if (startIndex >= orderedItems.Count)
            return new PackResult([], 0, 0, false);

        using var ms = new MemoryStream();
        using var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false });
        writer.WriteStartObject();
        writer.WriteNumber("totalAvailable", orderedItems.Count);
        writer.WriteNumber("startIndex", startIndex);
        writer.WriteStartArray("items");

        int packed = 0;
        long rawTotal = 0;
        bool truncated = false;

        int i = startIndex;
        for (; i < orderedItems.Count; i++)
        {
            var (path, label) = orderedItems[i];
            byte[] raw;
            try { raw = ReadFileShared(path, 500_000); }
            catch { continue; }
            if (raw.Length == 0) continue;

            string? runId = null;
            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("run_id", out var ridEl) &&
                    ridEl.ValueKind == JsonValueKind.String)
                {
                    runId = ridEl.GetString()?.Trim();
                }
            }
            catch
            {
                doc?.Dispose();
                doc = null;
            }

            if (seenRunIds != null && !string.IsNullOrWhiteSpace(runId) && !seenRunIds.Add(runId))
            {
                doc?.Dispose();
                continue;
            }

            writer.Flush();
            long estSize = ms.Length + raw.Length + 256;
            if (packed > 0 && estSize > maxBytes)
            {
                doc?.Dispose();
                truncated = true;
                break;
            }
            if (packed == 0 && estSize > maxBytes)
            {
                doc?.Dispose();
                truncated = true;
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("source", label);
            writer.WriteString("file", Path.GetFileName(path));
            writer.WriteString("mtimeUtc", SafeLastWriteUtc(path).ToString("O"));
            writer.WriteNumber("size", raw.Length);
            if (doc != null)
            {
                writer.WritePropertyName("data");
                doc.RootElement.WriteTo(writer);
                doc.Dispose();
            }
            else
            {
                writer.WriteString("rawText", Encoding.UTF8.GetString(raw));
            }
            writer.WriteEndObject();
            packed++;
            rawTotal += raw.Length;
        }

        nextIndex = i;
        writer.WriteEndArray();
        writer.WriteNumber("packedCount", packed);
        writer.WriteBoolean("truncated", truncated);
        writer.WriteEndObject();
        writer.Flush();

        return packed == 0 ? new PackResult([], 0, 0, truncated) : new PackResult(ms.ToArray(), packed, rawTotal, truncated);
    }

    private static byte[] PackBenchmarkSummaries(string gameDir, int maxBytes, out int count, out bool truncated, out long rawTotal)
    {
        count = 0;
        truncated = false;
        rawTotal = 0;
        var benchRoot = Path.Combine(gameDir, PerfTelemetryService.BenchmarksDirName);
        if (!Directory.Exists(benchRoot)) return [];

        var candidates = new List<(string Path, string Label)>();
        var latest = Path.Combine(benchRoot, "latest_summary.txt");
        if (File.Exists(latest)) candidates.Add((latest, "latest_summary.txt"));

        var pendDir = Path.Combine(benchRoot, PerfTelemetryService.BenchmarksPendingSubdir);
        if (Directory.Exists(pendDir))
            try { foreach (var f in Directory.GetFiles(pendDir, "*.summary.txt")) candidates.Add((f, "pending/" + Path.GetFileName(f))); } catch { }

        var upDir = Path.Combine(benchRoot, PerfTelemetryService.BenchmarksUploadedSubdir);
        if (Directory.Exists(upDir))
            try { foreach (var f in Directory.GetFiles(upDir, "*.summary.txt")) candidates.Add((f, "uploaded/" + Path.GetFileName(f))); } catch { }

        if (candidates.Count == 0) return [];

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        foreach (var (path, label) in candidates.OrderByDescending(c => SafeLastWriteUtc(c.Path)))
        {
            string text;
            try
            {
                var bytes = ReadFileShared(path, 300_000);
                if (bytes.Length == 0) continue;
                text = Encoding.UTF8.GetString(bytes);
            }
            catch { continue; }

            var runId = PerfTelemetryService.TryExtractSummaryRunId(text);
            if (!string.IsNullOrWhiteSpace(runId) && !seenIds.Add(runId))
                continue;

            var block = $"================ {label} (mtime={SafeLastWriteUtc(path):O}) ================\n{text.TrimEnd()}\n\n";
            if (sb.Length + block.Length > maxBytes)
            {
                truncated = true;
                if (count > 0) break;
                sb.Append(block.AsSpan(0, Math.Min(block.Length, maxBytes - 64)));
                sb.Append("\n...[truncated]\n");
                count++;
                rawTotal += block.Length;
                break;
            }
            sb.Append(block);
            count++;
            rawTotal += block.Length;
        }

        return count == 0 ? [] : Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildLauncherLogsBytes(string? logsDirOverride, string? downloadLogOverride, int maxBytes, out long rawTotal, out bool truncated)
    {
        rawTotal = 0;
        truncated = false;
        var logsDir = logsDirOverride ?? TelemetryService.LogsDir;
        var dlPath = downloadLogOverride ?? DownloadTelemetryLog.LogPath;
        var sources = new (string Label, string Path, int Cap)[]
        {
            ("launcher errors.log", Path.Combine(logsDir, "errors.log"), 220_000),
            ("launcher errors.prev.log", Path.Combine(logsDir, "errors.prev.log"), 100_000),
            ("launcher download.log", dlPath, 160_000)
        };

        var sb = new StringBuilder();
        foreach (var (label, path, cap) in sources)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            var len = SafeFileLength(path);
            rawTotal += len;
            var bytes = PerfTelemetryService.ReadHeadTailBytesAsync(path, cap, headBytes: 32_768).GetAwaiter().GetResult();
            if (bytes.Length == 0) continue;
            if (len > cap) truncated = true;
            var text = TelemetryService.Sanitize(Encoding.UTF8.GetString(bytes));
            sb.AppendLine($"=== {label} (size={len}) ===");
            sb.AppendLine(text.TrimEnd());
            sb.AppendLine();
        }
        if (sb.Length == 0) return [];
        var outBytes = Encoding.UTF8.GetBytes(sb.ToString());
        if (outBytes.Length > maxBytes)
        {
            truncated = true;
            return outBytes[^maxBytes..];
        }
        return outBytes;
    }

    private static string QueryRecentAppCrashesText(DateTime sinceUtc)
    {
        try
        {
            var sinceStr = sinceUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var xpath = $"*[System[Provider[@Name='Application Error' or @Name='.NET Runtime'] and TimeCreated[@SystemTime>='{sinceStr}']]]";
            var query = new EventLogQuery("Application", PathType.LogName, xpath) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var sb = new StringBuilder();
            int kept = 0;
            for (int i = 0; i < 40 && kept < 12; i++)
            {
                using var ev = reader.ReadEvent();
                if (ev == null) break;
                string msg;
                try { msg = ev.FormatDescription() ?? string.Empty; } catch { continue; }
                if (!msg.Contains("Stronghold", StringComparison.OrdinalIgnoreCase) &&
                    !msg.Contains("sh2perf", StringComparison.OrdinalIgnoreCase) &&
                    !msg.Contains("d3d9", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (msg.Length > 1500) msg = msg[..1500];
                sb.AppendLine($"[{ev.TimeCreated?.ToUniversalTime():O}] {ev.ProviderName} ID={ev.Id}: {msg.Trim()}");
                sb.AppendLine("---");
                kept++;
            }
            return sb.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static List<object> ListDirEntries(string dir, int maxEntries, string[]? exts = null)
    {
        var list = new List<object>();
        if (!Directory.Exists(dir)) return list;
        try
        {
            var files = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly);
            if (exts != null && exts.Length > 0)
                files = files.Where(f => exts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
            foreach (var f in files.OrderByDescending(SafeLastWriteUtc).Take(maxEntries))
            {
                try
                {
                    var fi = new FileInfo(f);
                    list.Add(new { name = fi.Name, size = fi.Length, mtimeUtc = fi.LastWriteTimeUtc.ToString("O") });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static byte[] ReadFileShared(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int take = (int)Math.Min(fs.Length, maxBytes);
        if (take <= 0) return [];
        var buf = new byte[take];
        int read = 0;
        while (read < take)
        {
            int n = fs.Read(buf, read, take - read);
            if (n <= 0) break;
            read += n;
        }
        return read == buf.Length ? buf : buf[..read];
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static DateTime SafeLastWriteUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); } catch { return DateTime.MinValue; }
    }

    private static string ComputeFileSha16(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(fs))[..16].ToLowerInvariant();
        }
        catch { return string.Empty; }
    }
}
