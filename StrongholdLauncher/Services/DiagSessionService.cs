using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

public sealed class DiagSessionContext
{
    public bool Armed { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string BisectMode { get; init; } = "none";
    public bool AppliedCompatDxvkConf { get; init; }
    public bool EnableGpuProbe { get; init; }
    public bool EnableFunctionTimes { get; init; }
    public bool EnableDeepProfile { get; init; }
    public bool EnableFrametimes { get; init; }
    public bool EnableFreezeWatch { get; init; }
    public ApiClient.DiagnosticsPolicyDto? Policy { get; init; }
}

/// <summary>
/// Manages zero-overhead one-shot remote forensic diagnostic sessions:
/// - Queries diagnostics-policy BEFORE launch (short timeout so launch never hangs).
/// - When targeted, writes temporary diag_session.json (and optional temporary dxvk.conf backup/override)
///   without touching the user's sh2perf.ini.
/// - After exit, restores dxvk.conf, deletes diag_session.json, converts BMP captures to compact JPEGs,
///   builds a flicker diff heatmap, gathers System Event Log GPU/TDR/WHEA health events, hashes critical
///   and implicated asset files, archives locally, and uploads via multipart endpoint (with text fallback).
/// </summary>
public static class DiagSessionService
{
    public const string SessionFileName = "diag_session.json";
    public const string CaptureDirName = "diag_capture";
    public const string ReportFileName = "forensic_report.json";
    public const string DxvkBackupName = "dxvk.conf.diag_bak";
    private const int MaxLocalArchives = 10;
    private static readonly SemaphoreSlim FinalizeGate = new(1, 1);

    private static readonly string ArchiveRoot = Path.Combine(TelemetryService.LogsDir, "diag_captures");
    private static readonly Regex ProbeTexPathRx = new(
        @"(?:top|under):([^\s\|]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static void CleanupStaleOnStartup(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;
        try
        {
            if (Process.GetProcessesByName("StrongholdLegends").Length > 0) return;
            RestoreDxvkBackup(gameDir);
            // Keep diag_session.json if a finished forensic_report.json is waiting for startup recovery upload.
            var reportPath = Path.Combine(gameDir, CaptureDirName, ReportFileName);
            if (!File.Exists(reportPath))
            {
                var sessPath = Path.Combine(gameDir, SessionFileName);
                if (File.Exists(sessPath)) File.Delete(sessPath);
            }
        }
        catch { }
    }

    internal static DiagSessionContext LoadPendingContext(string gameDir)
    {
        string sid = string.Empty, reason = "startup_recovery", bisect = "none";
        bool gpuProbe = false, fnTimes = false, deepProf = false, ftCsv = false, fwWatch = false;
        void ReadFrom(string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var r = doc.RootElement;
                if (string.IsNullOrWhiteSpace(sid) && r.TryGetProperty("session_id", out var s) && s.ValueKind == JsonValueKind.String)
                    sid = s.GetString()?.Trim() ?? string.Empty;
                if ((string.IsNullOrWhiteSpace(reason) || reason == "startup_recovery") &&
                    r.TryGetProperty("reason", out var rs) && rs.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(rs.GetString()))
                    reason = rs.GetString()!.Trim();
                if ((string.IsNullOrWhiteSpace(bisect) || bisect == "none") &&
                    r.TryGetProperty("bisect_mode", out var bm) && bm.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(bm.GetString()))
                    bisect = bm.GetString()!.Trim().ToLowerInvariant();
                if (r.TryGetProperty("enable_gpuprobe", out var eg) && eg.ValueKind == JsonValueKind.True) gpuProbe = true;
                if (r.TryGetProperty("enable_functiontimes", out var ef) && ef.ValueKind == JsonValueKind.True) fnTimes = true;
                if (r.TryGetProperty("enable_deepprofile", out var ed) && ed.ValueKind == JsonValueKind.True) deepProf = true;
                if (r.TryGetProperty("enable_frametimes", out var et) && et.ValueKind == JsonValueKind.True) ftCsv = true;
                if (r.TryGetProperty("enable_freezewatch", out var ew) && ew.ValueKind == JsonValueKind.True) fwWatch = true;
            }
            catch { }
        }
        ReadFrom(Path.Combine(gameDir, SessionFileName));
        ReadFrom(Path.Combine(gameDir, CaptureDirName, ReportFileName));
        return new DiagSessionContext
        {
            Armed = true,
            SessionId = sid,
            Reason = reason,
            BisectMode = bisect,
            EnableGpuProbe = gpuProbe,
            EnableFunctionTimes = fnTimes,
            EnableDeepProfile = deepProf,
            EnableFrametimes = ftCsv,
            EnableFreezeWatch = fwWatch
        };
    }

    public static async Task<bool> TryRecoverPendingOnStartupAsync(
        ApiClient? api,
        string? gameDir,
        HardwareProfile? hw,
        string gameVersion,
        string? username,
        string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return false;
        try
        {
            if (Process.GetProcessesByName("StrongholdLegends").Length > 0) return false;
            var reportPath = Path.Combine(gameDir, CaptureDirName, ReportFileName);
            if (!File.Exists(reportPath)) return false;

            var ctx = LoadPendingContext(gameDir);
            TelemetryService.Instance.LogLocalOnly("info", "game", "forensic_startup_recovery",
                $"Recovering pending forensic capture session='{ctx.SessionId}' bisect='{ctx.BisectMode}'");
            return await FinalizeAndUploadAsync(
                api, gameDir, hw, gameVersion, username, deviceId,
                durationSec: 0, exitCode: 0, ctx).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_recovery_error",
                "Failed to recover pending forensic capture on startup", ex);
            return false;
        }
    }

    public static bool IsPolicyTargeted(ApiClient.DiagnosticsPolicyDto? policy, string? username, string? deviceId)
    {
        if (policy == null) return false;
        if (policy.CollectAll) return true;
        if (!string.IsNullOrWhiteSpace(username) &&
            policy.CollectUsers.Any(u => string.Equals(u.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase)))
            return true;
        if (!string.IsNullOrWhiteSpace(deviceId) &&
            policy.CollectDevices.Any(d => string.Equals(d.Trim(), deviceId.Trim(), StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public static async Task<DiagSessionContext> PrepareBeforeLaunchAsync(
        ApiClient api,
        string gameDir,
        string? username,
        string? deviceId)
    {
        var empty = new DiagSessionContext();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return empty;

        ApiClient.DiagnosticsPolicyDto? policy = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
            policy = await api.GetDiagnosticsPolicyAsync(username, deviceId, cts.Token).ConfigureAwait(false);
        }
        catch { }

        return PrepareFromPolicy(gameDir, policy, username, deviceId);
    }

    internal static DiagSessionContext PrepareFromPolicy(
        string gameDir,
        ApiClient.DiagnosticsPolicyDto? policy,
        string? username,
        string? deviceId)
    {
        CleanupStaleFilesOnly(gameDir);
        if (!IsPolicyTargeted(policy, username, deviceId))
            return new DiagSessionContext { Policy = policy };

        var sessionId = string.IsNullOrWhiteSpace(policy!.DiagSessionId)
            ? $"diag_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}"
            : policy.DiagSessionId.Trim();
        var reason = string.IsNullOrWhiteSpace(policy.Reason) ? "policy_targeted" : policy.Reason.Trim();
        var bisectMode = string.IsNullOrWhiteSpace(policy.BisectMode) ? "none" : policy.BisectMode.Trim().ToLowerInvariant();

        bool gpuProbe = policy.EnableGpuProbe ?? false;
        bool fnTimes = policy.EnableFunctionTimes ?? false;
        bool deepProf = policy.EnableDeepProfile ?? false;
        bool ftCsv = policy.EnableFrametimes ?? false;
        bool fwWatch = policy.EnableFreezeWatch ?? false;

        // Clear stale profiler outputs from previous runs only for profilers armed in this session.
        void DeleteStale(string fileName)
        {
            try { var p = Path.Combine(gameDir, fileName); if (File.Exists(p)) File.Delete(p); } catch { }
        }
        if (gpuProbe) DeleteStale("gpu_frames.csv");
        if (deepProf) DeleteStale("profile_report.txt");
        if (ftCsv) DeleteStale("frametimes.csv");
        if (fwWatch) DeleteStale("freeze_report.log");

        var cfg = new
        {
            session_id = sessionId,
            reason,
            bisect_mode = bisectMode,
            force_d3d_diag = policy.ForceD3dDiag ?? true,
            capture_screenshots = policy.CaptureScreenshots ?? true,
            auto_bisect = policy.AutoBisect ?? true,
            black_screen_detect = policy.BlackScreenDetect ?? true,
            flicker_detect = policy.FlickerDetect ?? true,
            enable_gpuprobe = gpuProbe,
            enable_functiontimes = fnTimes,
            enable_deepprofile = deepProf,
            enable_frametimes = ftCsv,
            enable_freezewatch = fwWatch
        };

        try
        {
            var sessPath = Path.Combine(gameDir, SessionFileName);
            File.WriteAllText(sessPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch
        {
            return new DiagSessionContext { Policy = policy };
        }

        bool compatApplied = false;
        if (bisectMode == "compat_dxvk")
            compatApplied = ApplyTemporaryCompatDxvkConf(gameDir);

        return new DiagSessionContext
        {
            Armed = true,
            SessionId = sessionId,
            Reason = reason,
            BisectMode = bisectMode,
            AppliedCompatDxvkConf = compatApplied,
            EnableGpuProbe = gpuProbe,
            EnableFunctionTimes = fnTimes,
            EnableDeepProfile = deepProf,
            EnableFrametimes = ftCsv,
            EnableFreezeWatch = fwWatch,
            Policy = policy
        };
    }

    private static void CleanupStaleFilesOnly(string gameDir)
    {
        try
        {
            RestoreDxvkBackup(gameDir);
            var sessPath = Path.Combine(gameDir, SessionFileName);
            if (File.Exists(sessPath)) File.Delete(sessPath);
        }
        catch { }
    }

    internal static bool ApplyTemporaryCompatDxvkConf(string gameDir)
    {
        try
        {
            var confPath = Path.Combine(gameDir, "dxvk.conf");
            var bakPath = Path.Combine(gameDir, DxvkBackupName);
            if (!File.Exists(confPath)) return false;
            if (!File.Exists(bakPath))
                File.Copy(confPath, bakPath, overwrite: false);

            var orig = File.ReadAllText(confPath);
            var updated = BuildCompatDxvkConf(orig);
            File.WriteAllText(confPath, updated, new UTF8Encoding(false));
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildCompatDxvkConf(string content)
    {
        var eol = content.Contains("\r\n") ? "\r\n" : "\n";
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        var outLines = new List<string>(lines.Count + 2);
        bool sawSrs = false, sawRaw = false;
        foreach (var line in lines)
        {
            var trim = line.Trim();
            if (Regex.IsMatch(trim, @"^d3d9\.customVendorId\s*=", RegexOptions.IgnoreCase))
            {
                outLines.Add("# [diag compat] " + line);
                continue;
            }
            if (Regex.IsMatch(trim, @"^d3d9\.forceSampleRateShading\s*=", RegexOptions.IgnoreCase))
            {
                outLines.Add("d3d9.forceSampleRateShading = False");
                sawSrs = true;
                continue;
            }
            if (Regex.IsMatch(trim, @"^dxvk\.useRawSsbo\s*=", RegexOptions.IgnoreCase))
            {
                outLines.Add("dxvk.useRawSsbo = False");
                sawRaw = true;
                continue;
            }
            outLines.Add(line);
        }
        if (!sawSrs) outLines.Add("d3d9.forceSampleRateShading = False");
        if (!sawRaw) outLines.Add("dxvk.useRawSsbo = False");
        return string.Join(eol, outLines);
    }

    internal static void RestoreDxvkBackup(string gameDir)
    {
        try
        {
            var confPath = Path.Combine(gameDir, "dxvk.conf");
            var bakPath = Path.Combine(gameDir, DxvkBackupName);
            if (File.Exists(bakPath))
            {
                File.Move(bakPath, confPath, overwrite: true);
            }
        }
        catch { }
    }

    public static async Task<bool> FinalizeAndUploadAsync(
        ApiClient? api,
        string gameDir,
        HardwareProfile? hw,
        string gameVersion,
        string? username,
        string? deviceId,
        double durationSec,
        int exitCode,
        DiagSessionContext ctx)
    {
        await FinalizeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var capDir = Path.Combine(gameDir, CaptureDirName);
            var reportPath = Path.Combine(capDir, ReportFileName);
            if (!ctx.Armed && !File.Exists(reportPath))
            {
                RestoreDxvkBackup(gameDir);
                return false;
            }
            if (string.IsNullOrWhiteSpace(ctx.SessionId) && (File.Exists(Path.Combine(gameDir, SessionFileName)) || File.Exists(reportPath)))
            {
                var recovered = LoadPendingContext(gameDir);
                ctx = new DiagSessionContext
                {
                    Armed = true,
                    SessionId = recovered.SessionId,
                    Reason = string.IsNullOrWhiteSpace(ctx.Reason) ? recovered.Reason : ctx.Reason,
                    BisectMode = ctx.BisectMode == "none" ? recovered.BisectMode : ctx.BisectMode,
                    AppliedCompatDxvkConf = ctx.AppliedCompatDxvkConf,
                    EnableGpuProbe = ctx.EnableGpuProbe || recovered.EnableGpuProbe,
                    EnableFunctionTimes = ctx.EnableFunctionTimes || recovered.EnableFunctionTimes,
                    EnableDeepProfile = ctx.EnableDeepProfile || recovered.EnableDeepProfile,
                    EnableFrametimes = ctx.EnableFrametimes || recovered.EnableFrametimes,
                    EnableFreezeWatch = ctx.EnableFreezeWatch || recovered.EnableFreezeWatch,
                    Policy = ctx.Policy
                };
            }

            RestoreDxvkBackup(gameDir);
            try
            {
                var sessPath = Path.Combine(gameDir, SessionFileName);
                if (File.Exists(sessPath)) File.Delete(sessPath);
            }
            catch { }

            string? forensicJson = File.Exists(reportPath) ? await File.ReadAllTextAsync(reportPath).ConfigureAwait(false) : null;
            var sysEvents = QuerySystemGpuHealthEvents(DateTime.UtcNow.AddHours(-48));
            var anomalies = ExtractForensicAnomalies(forensicJson, sysEvents);
            var hashes = ComputeImplicatedHashes(gameDir, forensicJson);

            var files = new List<(string FileName, string ContentType, byte[] Bytes)>();
            if (!string.IsNullOrWhiteSpace(forensicJson))
                files.Add((ReportFileName, "application/json", Encoding.UTF8.GetBytes(forensicJson)));

            // Convert captured BMP frames -> compact JPEG + generate diff heatmap for glitch pairs
            if (Directory.Exists(capDir))
            {
                for (int gi = 1; gi <= 3; gi++)
                {
                    var pA = Path.Combine(capDir, $"glitch_{gi}_a.bmp");
                    var pB = Path.Combine(capDir, $"glitch_{gi}_b.bmp");
                    if (File.Exists(pA) && File.Exists(pB))
                    {
                        var heatJpg = TryBuildDiffHeatmapJpeg(pA, pB);
                        if (heatJpg != null)
                            files.Add(($"glitch_{gi}_diff.jpg", "image/jpeg", heatJpg));
                    }
                }

                foreach (var bmp in Directory.EnumerateFiles(capDir, "*.bmp"))
                {
                    var jpg = TryConvertBmpToJpeg(bmp, quality: 80);
                    if (jpg != null)
                        files.Add((Path.ChangeExtension(Path.GetFileName(bmp), ".jpg"), "image/jpeg", jpg));
                }

                foreach (var txt in Directory.EnumerateFiles(capDir, "*.txt"))
                {
                    var bytes = await ReadBytesCappedAsync(txt, 180_000).ConfigureAwait(false);
                    if (bytes.Length > 0)
                        files.Add((Path.GetFileName(txt), "text/plain", bytes));
                }
            }

            if (sysEvents.Count > 0)
            {
                var evText = string.Join("\n\n---\n\n", sysEvents.Select(e => $"[{e.TimeUtc:O}] {e.Provider} ID={e.EventId} ({e.Level}): {e.Message}"));
                files.Add(("system_gpu_events.txt", "text/plain", Encoding.UTF8.GetBytes(evText)));
            }

            int sh2LogCap = (ctx.EnableGpuProbe || ctx.EnableFunctionTimes) ? 450_000 : 250_000;
            foreach (var extra in new[] { "sh2perf.log", "StrongholdLegends_d3d9.log", "dxvk.conf", "freeze_report.log" })
            {
                var ep = Path.Combine(gameDir, extra);
                if (!File.Exists(ep)) continue;
                var cap = extra == "sh2perf.log" ? sh2LogCap : 250_000;
                var bytes = await ReadBytesCappedAsync(ep, cap).ConfigureAwait(false);
                if (bytes.Length > 0)
                    files.Add((extra, "text/plain", bytes));
            }

            async Task AttachIfEnabledAsync(bool enabled, string fileName, string contentType, int maxBytes)
            {
                if (!enabled) return;
                var ep = Path.Combine(gameDir, fileName);
                if (!File.Exists(ep)) return;
                var bytes = await ReadBytesCappedAsync(ep, maxBytes).ConfigureAwait(false);
                if (bytes.Length > 0)
                    files.Add((fileName, contentType, bytes));
            }
            await AttachIfEnabledAsync(ctx.EnableDeepProfile, "profile_report.txt", "text/plain", 250_000).ConfigureAwait(false);
            await AttachIfEnabledAsync(ctx.EnableGpuProbe, "gpu_frames.csv", "text/csv", 250_000).ConfigureAwait(false);
            await AttachIfEnabledAsync(ctx.EnableFrametimes, "frametimes.csv", "text/csv", 300_000).ConfigureAwait(false);

            var diagRep = GameDiagnosticsService.AnalyzeGameDir(gameDir);
            foreach (var a in diagRep.Anomalies)
                if (!anomalies.Contains(a, StringComparer.OrdinalIgnoreCase))
                    anomalies.Add(a);

            var metaObj = new
            {
                schema = 1,
                sessionId = ctx.SessionId,
                reason = ctx.Reason,
                bisectMode = ctx.BisectMode,
                username,
                deviceId,
                launcherVersion = LauncherUpdater.CurrentVersion,
                gameVersion,
                exitCode,
                durationSec = Math.Round(durationSec, 1),
                capturedUtc = DateTime.UtcNow.ToString("O"),
                rendererBackend = diagRep.RendererBackend,
                dxvkVersion = diagRep.DxvkVersion,
                dxvkAdapter = diagRep.DxvkAdapter,
                dxvkDriver = diagRep.DxvkDriver,
                windowsDpiScalePct = diagRep.WindowsDpiScalePct,
                anomalies,
                hashes,
                systemGpuEventCount = sysEvents.Count,
                hasScreenshots = files.Any(f => f.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)),
                perfFlags = new
                {
                    gpuprobe = ctx.EnableGpuProbe,
                    functiontimes = ctx.EnableFunctionTimes,
                    deepprofile = ctx.EnableDeepProfile,
                    frametimes = ctx.EnableFrametimes,
                    freezewatch = ctx.EnableFreezeWatch
                }
            };
            var metaJson = JsonSerializer.Serialize(metaObj, new JsonSerializerOptions { WriteIndented = true });

            // Always save a local backup archive (capped)
            SaveLocalArchive(ctx.SessionId, metaJson, files);

            bool uploadedMultipart = false;
            if (api != null)
            {
                uploadedMultipart = await api.SendDiagCaptureAsync(metaJson, files).ConfigureAwait(false);
            }

            // Always emit a concise text report via existing error/telemetry pipeline if multipart endpoint is unavailable
            if (!uploadedMultipart)
            {
                var bundleSb = new StringBuilder(32_000);
                bundleSb.AppendLine(GameDiagnosticsService.BuildFullBundle(
                    gameDir, hw, gameVersion, LauncherUpdater.CurrentVersion,
                    reason: $"forensic_session:{ctx.SessionId} bisect={ctx.BisectMode} (dur={durationSec:0.0}s)",
                    report: diagRep));
                bundleSb.AppendLine();
                bundleSb.AppendLine("=== FORENSIC META ===");
                bundleSb.AppendLine(metaJson);
                if (!string.IsNullOrWhiteSpace(forensicJson))
                {
                    bundleSb.AppendLine();
                    bundleSb.AppendLine("=== forensic_report.json ===");
                    bundleSb.AppendLine(forensicJson.Length > 45_000 ? forensicJson[..45_000] + "\n...[truncated]" : forensicJson);
                }
                if (sysEvents.Count > 0)
                {
                    bundleSb.AppendLine();
                    bundleSb.AppendLine("=== SYSTEM GPU/TDR/WHEA EVENTS (48h) ===");
                    foreach (var e in sysEvents.Take(12))
                        bundleSb.AppendLine($"[{e.TimeUtc:O}] {e.Provider} ID={e.EventId}: {e.Message}");
                }
                var rtFile = files.FirstOrDefault(f => f.FileName.EndsWith("_rtprobe.txt", StringComparison.OrdinalIgnoreCase));
                if (rtFile.Bytes is { Length: > 0 })
                {
                    bundleSb.AppendLine();
                    bundleSb.AppendLine($"=== {rtFile.FileName} ===");
                    var rtText = Encoding.UTF8.GetString(rtFile.Bytes);
                    bundleSb.AppendLine(rtText.Length > 18_000 ? rtText[..18_000] + "\n...[truncated]" : rtText);
                }

                var sev = anomalies.Any(a => a is "BLACK_SCREEN_DETECTED" or "VISUAL_FLICKER_DETECTED" or "GPU_TDR_4101_RECENT" or "WHEA_HARDWARE_ERROR")
                    ? "warning"
                    : "info";
                TelemetryService.Instance.ReportEvent(
                    source: "game",
                    severity: sev,
                    category: "game_forensic_session",
                    errorType: anomalies.Count > 0 ? $"FORENSIC_{anomalies[0]}" : "FORENSIC_SESSION_OK",
                    message: $"Forensic session '{ctx.SessionId}' captured ({files.Count} files, anomalies: {(anomalies.Count == 0 ? "none" : string.Join(",", anomalies))}). [renderer={diagRep.RendererBackend}]",
                    logBundle: bundleSb.ToString(),
                    exitCode: exitCode,
                    sessionDurationSec: durationSec,
                    bypassDedup: true);
            }

            // Cleanup raw BMPs and session-armed profiler dumps after conversion & archival
            if (Directory.Exists(capDir))
            {
                try { Directory.Delete(capDir, recursive: true); } catch { }
            }
            void CleanupArmed(bool enabled, string fileName)
            {
                if (!enabled) return;
                try { var p = Path.Combine(gameDir, fileName); if (File.Exists(p)) File.Delete(p); } catch { }
            }
            CleanupArmed(ctx.EnableDeepProfile, "profile_report.txt");
            CleanupArmed(ctx.EnableGpuProbe, "gpu_frames.csv");
            CleanupArmed(ctx.EnableFrametimes, "frametimes.csv");
            TelemetryService.Instance.LogLocalOnly("info", "game", "forensic_finalize_done",
                $"Finalized forensic session '{ctx.SessionId}': files={files.Count} uploadedMultipart={uploadedMultipart} anomalies={(anomalies.Count == 0 ? "none" : string.Join(",", anomalies))}");
            return uploadedMultipart;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_finalize_error", "Failed to finalize forensic capture", ex);
            return false;
        }
        finally
        {
            FinalizeGate.Release();
        }
    }

    public sealed record SystemHealthEvent(DateTime TimeUtc, string Provider, int EventId, string Level, string Message);

    public static List<SystemHealthEvent> QuerySystemGpuHealthEvents(DateTime sinceUtc)
    {
        var results = new List<SystemHealthEvent>();
        try
        {
            var sinceStr = sinceUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var xpath =
                $"*[System[((Provider[@Name='Display' and EventID=4101]) or " +
                $"Provider[@Name='nvlddmkm'] or Provider[@Name='amdkmdag'] or Provider[@Name='igfx'] or " +
                $"Provider[@Name='Microsoft-Windows-WHEA-Logger']) and " +
                $"TimeCreated[@SystemTime>='{sinceStr}']]]";

            var query = new EventLogQuery("System", PathType.LogName, xpath) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            for (int i = 0; i < 20; i++)
            {
                using var ev = reader.ReadEvent();
                if (ev == null) break;
                var msg = string.Empty;
                try { msg = ev.FormatDescription() ?? string.Empty; } catch { }
                if (msg.Length > 500) msg = msg[..500];
                results.Add(new SystemHealthEvent(
                    ev.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow,
                    ev.ProviderName ?? "unknown",
                    ev.Id,
                    ev.LevelDisplayName ?? "info",
                    msg.Replace('\r', ' ').Replace('\n', ' ').Trim()));
            }
        }
        catch { }
        return results;
    }

    internal static List<string> ExtractForensicAnomalies(string? forensicJson, IReadOnlyList<SystemHealthEvent> sysEvents)
    {
        var list = new List<string>();
        void Add(string tag)
        {
            if (!list.Contains(tag, StringComparer.OrdinalIgnoreCase)) list.Add(tag);
        }

        if (sysEvents.Any(e => e.Provider.Equals("Display", StringComparison.OrdinalIgnoreCase) && e.EventId == 4101))
            Add("GPU_TDR_4101_RECENT");
        if (sysEvents.Any(e => e.Provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase)))
            Add("WHEA_HARDWARE_ERROR");
        if (sysEvents.Any(e => e.Provider.Equals("nvlddmkm", StringComparison.OrdinalIgnoreCase) ||
                               e.Provider.Equals("amdkmdag", StringComparison.OrdinalIgnoreCase) ||
                               e.Provider.Equals("igfx", StringComparison.OrdinalIgnoreCase)))
            Add("GPU_DRIVER_EVENT_RECENT");

        if (string.IsNullOrWhiteSpace(forensicJson)) return list;
        try
        {
            using var doc = JsonDocument.Parse(forensicJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("black_screens", out var blacks) && blacks.ValueKind == JsonValueKind.Array && blacks.GetArrayLength() > 0)
                Add("BLACK_SCREEN_DETECTED");
            if (root.TryGetProperty("glitches", out var glitches) && glitches.ValueKind == JsonValueKind.Array && glitches.GetArrayLength() > 0)
                Add("VISUAL_FLICKER_DETECTED");

            if (root.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object)
            {
                if (env.TryGetProperty("dpi_set_ok", out var dpiOk) && dpiOk.ValueKind == JsonValueKind.False)
                    Add("DPI_AWARENESS_FAILED");
                if (env.TryGetProperty("dxvk_conf_mismatch", out var mm) && mm.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(mm.GetString()))
                    Add("DXVK_CONF_V2_MISMATCH");
            }

            if (root.TryGetProperty("counters", out var cnt) && cnt.ValueKind == JsonValueKind.Object)
            {
                if (cnt.TryGetProperty("cross_thread_while_bypass", out var cwb) && cwb.TryGetInt64(out var cwbVal) && cwbVal > 0)
                    Add("CROSS_THREAD_WITH_LOCK_BYPASS");
                if (cnt.TryGetProperty("nan_vsconst", out var nan) && nan.TryGetInt64(out var nanVal) && nanVal > 0)
                    Add("NAN_VSCONST_DETECTED");
                if (cnt.TryGetProperty("hr_errors", out var hre) && hre.TryGetInt64(out var hreVal) && hreVal > 0)
                    Add("D3D_HRESULT_ERRORS");
            }

            if (root.TryGetProperty("ui", out var ui) && ui.ValueKind == JsonValueKind.Object)
            {
                if (ui.TryGetProperty("fallback_matches", out var fb) && fb.TryGetInt64(out var fbVal) && fbVal > 0)
                    Add("UI_FALLBACK_MATCH_USED");
                if (ui.TryGetProperty("table_full", out var tf) && tf.ValueKind == JsonValueKind.True)
                    Add("UI_SCALE_TABLE_FULL");
                if (ui.TryGetProperty("clicks", out var clicks) && clicks.ValueKind == JsonValueKind.Array && HasClickMismatch(clicks))
                    Add("UI_CLICK_MISMATCH");
            }

            if (root.TryGetProperty("events", out var evs) && evs.ValueKind == JsonValueKind.Array)
            {
                foreach (var ev in evs.EnumerateArray())
                {
                    if (!ev.TryGetProperty("tag", out var t)) continue;
                    var tag = t.GetString() ?? "";
                    if (tag == "ss_mask_fallback_savedrt") Add("SS_MASK_SAVEDRT_FALLBACK");
                    else if (tag is "fastpost_target_fail" or "fastpost_quad_fallback") Add("FASTPOST_FAILED");
                }
            }
        }
        catch { }
        return list;
    }

    internal static bool HasClickMismatch(JsonElement clicks)
    {
        foreach (var c in clicks.EnumerateArray())
        {
            if (!c.TryGetProperty("client", out var cl) || !c.TryGetProperty("raw", out var raw)) continue;
            if (cl.GetArrayLength() < 2 || raw.GetArrayLength() < 2) continue;
            int dx = Math.Abs(cl[0].GetInt32() - raw[0].GetInt32());
            int dy = Math.Abs(cl[1].GetInt32() - raw[1].GetInt32());
            if (dx > 8 || dy > 8) return true;
        }
        return false;
    }

    internal static Dictionary<string, string> ComputeImplicatedHashes(string gameDir, string? forensicJson)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void HashRel(string rel)
        {
            if (string.IsNullOrWhiteSpace(rel) || map.Count >= 24) return;
            var clean = rel.Replace('/', '\\').TrimStart('\\');
            if (clean.Contains("..")) return;
            var full = Path.Combine(gameDir, clean);
            if (!File.Exists(full)) return;
            try
            {
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                map[clean] = Convert.ToHexString(SHA256.HashData(fs))[..16].ToLowerInvariant();
            }
            catch { }
        }

        HashRel("d3d9.dll");
        HashRel("dxrenderer.dll");
        HashRel("sh2perf.asi");

        if (!string.IsNullOrWhiteSpace(forensicJson))
        {
            foreach (Match m in ProbeTexPathRx.Matches(forensicJson))
            {
                foreach (var part in m.Groups[1].Value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    HashRel(part);
            }
        }
        return map;
    }

    internal static byte[]? TryConvertBmpToJpeg(string bmpPath, int quality = 80)
    {
        try
        {
            using var fs = File.OpenRead(bmpPath);
            var dec = new BmpBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) return null;
            var enc = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 40, 95) };
            enc.Frames.Add(BitmapFrame.Create(dec.Frames[0]));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    internal static byte[]? TryBuildDiffHeatmapJpeg(string bmpPathA, string bmpPathB)
    {
        try
        {
            BitmapSource LoadBgr(string p)
            {
                using var fs = File.OpenRead(p);
                var dec = new BmpBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var src = dec.Frames[0];
                return src.Format == PixelFormats.Bgr24
                    ? src
                    : new FormatConvertedBitmap(src, PixelFormats.Bgr24, null, 0);
            }

            var a = LoadBgr(bmpPathA);
            var b = LoadBgr(bmpPathB);
            if (a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight || a.PixelWidth <= 0) return null;
            int w = a.PixelWidth, h = a.PixelHeight, stride = (w * 3 + 3) & ~3;
            var bufA = new byte[stride * h];
            var bufB = new byte[stride * h];
            a.CopyPixels(bufA, stride, 0);
            b.CopyPixels(bufB, stride, 0);
            var heat = BuildDiffHeatmapBgr24(bufA, bufB, w, h, stride);
            var bs = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, heat, stride);
            var enc = new JpegBitmapEncoder { QualityLevel = 82 };
            enc.Frames.Add(BitmapFrame.Create(bs));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    internal static byte[] BuildDiffHeatmapBgr24(byte[] bufA, byte[] bufB, int w, int h, int stride)
    {
        var outBuf = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 3;
                int db = Math.Abs(bufA[i] - bufB[i]);
                int dg = Math.Abs(bufA[i + 1] - bufB[i + 1]);
                int dr = Math.Abs(bufA[i + 2] - bufB[i + 2]);
                int d = Math.Max(dr, Math.Max(dg, db));
                if (d >= 30)
                {
                    // Vivid magenta/red overlay for high-delta flickering pixels
                    int intensity = Math.Min(255, d * 2);
                    outBuf[i] = (byte)Math.Min(255, intensity / 2);     // B
                    outBuf[i + 1] = 0;                                   // G
                    outBuf[i + 2] = (byte)intensity;                     // R
                }
                else
                {
                    // Dim grayscale context of frame A
                    int lum = (bufA[i + 2] * 77 + bufA[i + 1] * 150 + bufA[i] * 29) >> 10;
                    outBuf[i] = (byte)lum;
                    outBuf[i + 1] = (byte)lum;
                    outBuf[i + 2] = (byte)lum;
                }
            }
        }
        return outBuf;
    }

    private static async Task<byte[]> ReadBytesCappedAsync(string path, int maxBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int take = (int)Math.Min(fs.Length, maxBytes);
            if (fs.Length > maxBytes) fs.Seek(-take, SeekOrigin.End);
            var buf = new byte[take];
            int read = 0;
            while (read < take)
            {
                int n = await fs.ReadAsync(buf.AsMemory(read, take - read)).ConfigureAwait(false);
                if (n <= 0) break;
                read += n;
            }
            return read == buf.Length ? buf : buf[..read];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveLocalArchive(string sessionId, string metaJson, IReadOnlyList<(string FileName, string ContentType, byte[] Bytes)> files)
    {
        try
        {
            Directory.CreateDirectory(ArchiveRoot);
            var safeId = Regex.Replace(string.IsNullOrWhiteSpace(sessionId) ? "diag" : sessionId, @"[^a-zA-Z0-9_\-]", "_");
            var dir = Path.Combine(ArchiveRoot, $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{safeId}");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "meta.json"), metaJson, new UTF8Encoding(false));
            foreach (var (name, _, bytes) in files)
                File.WriteAllBytes(Path.Combine(dir, Path.GetFileName(name)), bytes);

            var old = Directory.GetDirectories(ArchiveRoot).OrderByDescending(d => d).Skip(MaxLocalArchives);
            foreach (var d in old)
                try { Directory.Delete(d, recursive: true); } catch { }
        }
        catch { }
    }
}
