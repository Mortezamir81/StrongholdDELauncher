using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

/// <summary>
/// Watches StrongholdLegends.exe launched by the launcher AND scans on startup for any unreported
/// game crashes/faults/DXVK errors that occurred while the launcher was closed (or launched directly).
/// Snapshots logs into logs\crash_snapshots\ so sh2perf.log overwrites on relaunch never destroy evidence.
/// </summary>
public sealed class GameCrashMonitorService
{
    private const int MaxSnapshots = 10;
    private static readonly string StatePath = Path.Combine(TelemetryService.LogsDir, "game_watch_state.json");
    private static readonly object StateLock = new();
    private static readonly Regex DxvkErrRx = new(
        @"^\s*err:\s+|VK_ERROR_(DEVICE_LOST|OUT_OF_DEVICE_MEMORY|OUT_OF_HOST_MEMORY)|warn:\s+DXVK:\s+No adapters found|A Vulkan 1\.\d capable setup is required",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DxvkNoAdapterRx = new(
        @"warn:\s+DXVK:\s+No adapters found|A Vulkan 1\.\d capable setup is required",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Sh2CrashRx = new(@"^CRASH\?", RegexOptions.Compiled);

    public event Action<string, bool, string>? NativeRendererFallbackSuggested;
    public event Action<string, string>? SafeModeFallbackSuggested;

    internal static bool DetectAmdVlkShadowCrash(string? eventLogText, string? sh2LogText, out string detail)
    {
        detail = string.Empty;
        bool hasAmdVlk =
            (!string.IsNullOrEmpty(eventLogText) && eventLogText.Contains("amdvlk32.dll", StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(sh2LogText) && sh2LogText.Contains("amdvlk32.dll", StringComparison.OrdinalIgnoreCase));
        if (!hasAmdVlk) return false;
        bool hasShadowTrigger = !string.IsNullOrEmpty(sh2LogText) && (
            sh2LogText.Contains("ssshadow: first active frame!", StringComparison.OrdinalIgnoreCase) ||
            sh2LogText.Contains("lastStage=ss_", StringComparison.OrdinalIgnoreCase) ||
            sh2LogText.Contains("RESZ", StringComparison.OrdinalIgnoreCase));
        if (!hasShadowTrigger) return false;
        detail = "Detected amdvlk32.dll crash immediately after RemasterShadows/RESZ activation.";
        return true;
    }

    private sealed class WatchState
    {
        public DateTime LastSh2PerfWriteUtc { get; set; }
        public string LastSh2PerfHash { get; set; } = string.Empty;
        public DateTime LastSh2PerfP2WriteUtc { get; set; }
        public string LastSh2PerfP2Hash { get; set; } = string.Empty;
        public DateTime LastD3d9WriteUtc { get; set; }
        public string LastD3d9Hash { get; set; } = string.Empty;
        public DateTime LastFreezeWriteUtc { get; set; }
        public long LastFreezeLength { get; set; }
        public long LastEventLogRecordId { get; set; }
        public DateTime InitializedUtc { get; set; }
        public string LastBaselineKey { get; set; } = string.Empty;
        public string LastDiagAnomalyKey { get; set; } = string.Empty;
    }

    private sealed record FileSnap(bool Exists, DateTime LastWriteUtc, long Length, string Hash);

    public static string DescribeExitCode(int exitCode)
    {
        var hex = unchecked((uint)exitCode);
        return hex switch
        {
            0x00000000 => "CLEAN_EXIT",
            0xC0000005 => "ACCESS_VIOLATION",
            0xC0000409 => "STACK_BUFFER_OVERRUN",
            0xC00000FD => "STACK_OVERFLOW",
            0xC0000374 => "HEAP_CORRUPTION",
            0x40000015 => "FATAL_APP_EXIT",
            0xE06D7363 => "UNHANDLED_CPP_EXCEPTION",
            0xC000001D => "ILLEGAL_INSTRUCTION",
            0xC0000006 => "IN_PAGE_ERROR",
            0xC0000094 => "INTEGER_DIVIDE_BY_ZERO",
            0xC0000135 => "DLL_NOT_FOUND",
            0xC0000139 => "ENTRYPOINT_NOT_FOUND",
            0xC000007B => "INVALID_IMAGE_FORMAT",
            0xC0000142 => "DLL_INIT_FAILED",
            0x80000003 => "BREAKPOINT",
            0x00000001 => "TERMINATED_OR_EXIT_1",
            _ => $"EXIT_0x{hex:X8}"
        };
    }

    public void MonitorGameProcess(
        Process proc,
        string gameDir,
        string gameVersion,
        DateTime launchUtc,
        HardwareProfile? hw = null,
        Func<CancellationToken, Task<ApiClient.DiagnosticsPolicyDto?>>? fetchPolicy = null,
        string? username = null,
        ApiClient? api = null,
        DiagSessionContext? diagCtx = null)
    {
        var preFreezeLen = GetFileLengthSafe(Path.Combine(gameDir, "freeze_report.log"));
        int procId = 0;
        try { procId = proc.Id; } catch { }
        _ = Task.Run(async () =>
        {
            try
            {
                await proc.WaitForExitAsync().ConfigureAwait(false);
                var durationSec = Math.Max(0, (DateTime.UtcNow - launchUtc).TotalSeconds);
                int exitCode;
                try { exitCode = proc.ExitCode; } catch { exitCode = 0; }
                TelemetryService.Instance.LogLocalOnly("info", "game", "game_exit_detected",
                    $"Game exit observed: pid={procId} exitCode={exitCode} dur={durationSec:0.0}s diagArmed={diagCtx?.Armed == true}");
                PowerModeService.RestorePreviousMode(onlyIfGameNotRunning: true);

                // Give OS / DXVK / sh2perf.asi / WER a moment to flush log files and event logs
                await Task.Delay(700).ConfigureAwait(false);

                await AnalyzeAndReportSessionAsync(gameDir, gameVersion, launchUtc, exitCode, durationSec, preFreezeLen, hw, fetchPolicy, username, api, diagCtx).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "game", "monitor_error", "Game process monitor failed", ex);
            }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        });
    }

    public void MonitorGameByNameFallback(
        string gameDir,
        string gameVersion,
        DateTime launchUtc,
        HardwareProfile? hw = null,
        Func<CancellationToken, Task<ApiClient.DiagnosticsPolicyDto?>>? fetchPolicy = null,
        string? username = null,
        ApiClient? api = null,
        DiagSessionContext? diagCtx = null)
    {
        var preFreezeLen = GetFileLengthSafe(Path.Combine(gameDir, "freeze_report.log"));
        _ = Task.Run(async () =>
        {
            try
            {
                bool sawRunning = false;
                for (int i = 0; i < 20; i++)
                {
                    if (IsGameRunning()) { sawRunning = true; break; }
                    await Task.Delay(750).ConfigureAwait(false);
                }
                while (IsGameRunning())
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                }
                var durationSec = Math.Max(0, (DateTime.UtcNow - launchUtc).TotalSeconds);
                TelemetryService.Instance.LogLocalOnly("info", "game", "game_exit_detected_fallback",
                    $"Game exit observed via name fallback: sawRunning={sawRunning} dur={durationSec:0.0}s diagArmed={diagCtx?.Armed == true}");
                PowerModeService.RestorePreviousMode(onlyIfGameNotRunning: true);
                await Task.Delay(700).ConfigureAwait(false);
                await AnalyzeAndReportSessionAsync(gameDir, gameVersion, launchUtc, exitCode: 0, durationSec, preFreezeLen, hw, fetchPolicy, username, api, diagCtx).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "game", "monitor_fallback_error", "Game fallback process monitor failed", ex);
            }
        });
    }

    public Task ScanUnreportedGameCrashesAsync(string gameDir, string gameVersion)
    {
        return Task.Run(() =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;
                // Don't inspect active logs while the game is running
                if (IsGameRunning()) return;

                var state = LoadState();
                var isFirstInit = state.InitializedUtc == DateTime.MinValue;
                var fallbackSinceUtc = DateTime.UtcNow.AddHours(-48);
                if (isFirstInit)
                {
                    state.InitializedUtc = DateTime.UtcNow;
                }

                // 1) Check Windows Application Event Log for StrongholdLegends.exe crashes / hangs
                var (events, maxRecordId) = QueryWindowsCrashEvents(
                    sinceUtc: isFirstInit ? fallbackSinceUtc : DateTime.UtcNow.AddDays(-14),
                    afterRecordId: state.LastEventLogRecordId);

                if (maxRecordId > state.LastEventLogRecordId)
                    state.LastEventLogRecordId = maxRecordId;

                var sh2Path = Path.Combine(gameDir, "sh2perf.log");
                var sh2P2Path = Path.Combine(gameDir, "sh2perf_p2.log");
                var d3d9Path = Path.Combine(gameDir, "StrongholdLegends_d3d9.log");
                var freezePath = Path.Combine(gameDir, "freeze_report.log");

                var sh2Snap = TakeSnapshot(sh2Path);
                var sh2P2Snap = TakeSnapshot(sh2P2Path);
                var d3d9Snap = TakeSnapshot(d3d9Path);

                bool sh2Changed = sh2Snap.Exists &&
                    (sh2Snap.LastWriteUtc > (isFirstInit ? fallbackSinceUtc : state.LastSh2PerfWriteUtc) ||
                     (!isFirstInit && !string.IsNullOrEmpty(sh2Snap.Hash) && sh2Snap.Hash != state.LastSh2PerfHash));

                bool sh2P2Changed = sh2P2Snap.Exists &&
                    (sh2P2Snap.LastWriteUtc > (isFirstInit ? fallbackSinceUtc : state.LastSh2PerfP2WriteUtc) ||
                     (!isFirstInit && !string.IsNullOrEmpty(sh2P2Snap.Hash) && sh2P2Snap.Hash != state.LastSh2PerfP2Hash));

                bool d3d9Changed = d3d9Snap.Exists &&
                    (d3d9Snap.LastWriteUtc > (isFirstInit ? fallbackSinceUtc : state.LastD3d9WriteUtc) ||
                     (!isFirstInit && !string.IsNullOrEmpty(d3d9Snap.Hash) && d3d9Snap.Hash != state.LastD3d9Hash));

                bool sh2HasCrash = sh2Changed && FileContainsRegex(sh2Path, Sh2CrashRx);
                bool sh2P2HasCrash = sh2P2Changed && FileContainsRegex(sh2P2Path, Sh2CrashRx);
                var d3d9Analysis = d3d9Changed ? AnalyzeDxvkLogFile(d3d9Path) : (HasError: false, NoAdapter: false, DeviceLost: false, Detail: (string?)null);
                bool d3d9HasErr = d3d9Analysis.HasError;

                // Always report newly discovered Windows Event Log crashes/hangs
                if (events.Count > 0)
                {
                    var latest = events.OrderByDescending(e => e.TimeUtc).First();
                    var isHang = latest.EventId == 1002;
                    // Avoid attaching logs from a later clean run that overwrote sh2perf.log after the Event Log crash.
                    var maxLogTimeUtc = latest.TimeUtc.AddMinutes(2);
                    bool sh2Matches = sh2Changed && sh2Snap.LastWriteUtc <= maxLogTimeUtc;
                    bool sh2P2Matches = sh2P2Changed && sh2P2Snap.LastWriteUtc <= maxLogTimeUtc;
                    bool d3d9Matches = d3d9Changed && d3d9Snap.LastWriteUtc <= maxLogTimeUtc;
                    var d3d9MatchAnalysis = d3d9Matches ? d3d9Analysis : (HasError: false, NoAdapter: false, DeviceLost: false, Detail: (string?)null);
                    var note = ((sh2Changed && !sh2Matches) || (sh2P2Changed && !sh2P2Matches) || (d3d9Changed && !d3d9Matches))
                        ? "\nNote: Newer log files in gameDir were skipped because they were written after this Event Log crash."
                        : string.Empty;
                    var startupDiag = GameDiagnosticsService.AnalyzeGameDir(gameDir, checkSessionLogs: sh2Matches || d3d9Matches);
                    var rendererTag = startupDiag.RendererBackend;
                    var bundle = BuildLogBundle(
                        summary: $"Renderer: {rendererTag} (mode={startupDiag.D3d9Mode}, dxvk={startupDiag.DxvkVersion}, variant={startupDiag.DxvkVariantMatched})\n" +
                                 $"Detected offline Windows Event Log {(isHang ? "Application Hang (1002)" : "Application Error (1000)")} for StrongholdLegends.exe\n" +
                                 $"Events Found: {events.Count}\nLatest Event Time (UTC): {latest.TimeUtc:O}{note}" +
                                 (d3d9MatchAnalysis.NoAdapter ? "\nDXVK: No compatible Vulkan adapter found." : string.Empty),
                        eventLogText: string.Join("\n\n---\n\n", events.Select(e => e.Text)),
                        sh2Path: sh2Matches ? sh2Path : null,
                        sh2P2Path: sh2P2Matches ? sh2P2Path : null,
                        d3d9Path: d3d9Matches ? d3d9Path : null,
                        freezePath: null,
                        freezeStartOffset: 0);

                    SaveCrashSnapshot(gameDir, sh2Matches ? sh2Path : null, d3d9Matches ? d3d9Path : null, null, sh2P2Matches ? sh2P2Path : null);
                    var evtCat = d3d9MatchAnalysis.NoAdapter ? "game_dxvk_error" : (isHang ? "game_hang" : "game_crash");
                    var evtType = d3d9MatchAnalysis.NoAdapter ? "DXVK_NO_ADAPTER" : (isHang ? "APP_HANG_1002" : "APP_CRASH_1000");
                    var evtMsg = (d3d9MatchAnalysis.NoAdapter
                        ? $"StrongholdLegends.exe failed because DXVK found no compatible Vulkan adapter.{FormatDetailSuffix(d3d9MatchAnalysis.Detail)}"
                        : (isHang
                            ? "StrongholdLegends.exe stopped responding (Windows Event 1002)."
                            : $"StrongholdLegends.exe crashed ({ExtractFaultModule(latest.Text)}).")) + $" [renderer={rendererTag}]";
                    TelemetryService.Instance.ReportEvent(
                        source: "game",
                        severity: "fatal",
                        category: evtCat,
                        errorType: evtType,
                        message: evtMsg,
                        details: latest.Text,
                        logBundle: bundle,
                        occurredUtc: latest.TimeUtc);
                }
                else if (sh2HasCrash || sh2P2HasCrash || d3d9HasErr)
                {
                    var startupDiag = GameDiagnosticsService.AnalyzeGameDir(gameDir);
                    var rendererTag = startupDiag.RendererBackend;
                    var bundle = BuildLogBundle(
                        summary: $"Renderer: {rendererTag} (mode={startupDiag.D3d9Mode}, dxvk={startupDiag.DxvkVersion}, variant={startupDiag.DxvkVariantMatched})\n" +
                                 "Detected unreported game log issue on launcher startup.",
                        eventLogText: null,
                        sh2Path: sh2HasCrash ? sh2Path : null,
                        sh2P2Path: sh2P2HasCrash ? sh2P2Path : null,
                        d3d9Path: d3d9HasErr ? d3d9Path : null,
                        freezePath: null,
                        freezeStartOffset: 0);

                    SaveCrashSnapshot(gameDir, sh2HasCrash ? sh2Path : null, d3d9HasErr ? d3d9Path : null, null, sh2P2HasCrash ? sh2P2Path : null);

                    var sev = d3d9HasErr ? "error" : "warning";
                    var cat = d3d9HasErr ? "game_dxvk_error" : "game_fault";
                    var etype = d3d9Analysis.NoAdapter ? "DXVK_NO_ADAPTER" : (d3d9HasErr ? "DXVK_ERROR" : "SH2PERF_FAULT");
                    var summaryMsg = (d3d9Analysis.NoAdapter
                        ? $"StrongholdLegends DXVK found no compatible Vulkan adapter in StrongholdLegends_d3d9.log.{FormatDetailSuffix(d3d9Analysis.Detail)}"
                        : (d3d9HasErr
                            ? "StrongholdLegends DXVK reported rendering/Vulkan error(s) in StrongholdLegends_d3d9.log."
                            : "sh2perf.log recorded a first-chance exception (CRASH?); verify if the game crashed.")) + $" [renderer={rendererTag}]";

                    var refTime = sh2HasCrash ? sh2Snap.LastWriteUtc : (sh2P2HasCrash ? sh2P2Snap.LastWriteUtc : d3d9Snap.LastWriteUtc);
                    TelemetryService.Instance.ReportEvent(
                        source: "game",
                        severity: sev,
                        category: cat,
                        errorType: etype,
                        message: summaryMsg,
                        logBundle: bundle,
                        occurredUtc: refTime);
                }

                // Update watermarks so we never report the same files again
                if (sh2Snap.Exists) { state.LastSh2PerfWriteUtc = sh2Snap.LastWriteUtc; state.LastSh2PerfHash = sh2Snap.Hash; }
                if (sh2P2Snap.Exists) { state.LastSh2PerfP2WriteUtc = sh2P2Snap.LastWriteUtc; state.LastSh2PerfP2Hash = sh2P2Snap.Hash; }
                if (d3d9Snap.Exists) { state.LastD3d9WriteUtc = d3d9Snap.LastWriteUtc; state.LastD3d9Hash = d3d9Snap.Hash; }
                var frLen = GetFileLengthSafe(freezePath);
                if (frLen > 0) { state.LastFreezeLength = frLen; state.LastFreezeWriteUtc = File.GetLastWriteTimeUtc(freezePath); }
                SaveState(state);
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "game", "startup_scan_error", "Failed to scan unreported game crashes", ex);
            }
        });
    }

    private async Task AnalyzeAndReportSessionAsync(
        string gameDir, string gameVersion, DateTime launchUtc, int exitCode, double durationSec, long preFreezeLen,
        HardwareProfile? hw, Func<CancellationToken, Task<ApiClient.DiagnosticsPolicyDto?>>? fetchPolicy, string? username,
        ApiClient? api = null, DiagSessionContext? diagCtx = null)
    {
        var sh2Path = Path.Combine(gameDir, "sh2perf.log");
        var sh2P2Path = Path.Combine(gameDir, "sh2perf_p2.log");
        var d3d9Path = Path.Combine(gameDir, "StrongholdLegends_d3d9.log");
        var freezePath = Path.Combine(gameDir, "freeze_report.log");

        var since = launchUtc.AddSeconds(-2);
        var sh2Snap = TakeSnapshot(sh2Path);
        var sh2P2Snap = TakeSnapshot(sh2P2Path);
        var d3d9Snap = TakeSnapshot(d3d9Path);
        var freezeExists = File.Exists(freezePath);
        var freezeLen = GetFileLengthSafe(freezePath);
        var freezeUpdated = freezeExists && freezeLen > preFreezeLen && File.GetLastWriteTimeUtc(freezePath) >= since;

        var sh2Updated = sh2Snap.Exists && sh2Snap.LastWriteUtc >= since;
        var sh2P2Updated = sh2P2Snap.Exists && sh2P2Snap.LastWriteUtc >= since;
        var d3d9Updated = d3d9Snap.Exists && d3d9Snap.LastWriteUtc >= since;

        var sh2HasCrash = sh2Updated && FileContainsRegex(sh2Path, Sh2CrashRx);
        var sh2P2HasCrash = sh2P2Updated && FileContainsRegex(sh2P2Path, Sh2CrashRx);
        var d3d9Analysis = d3d9Updated ? AnalyzeDxvkLogFile(d3d9Path) : (HasError: false, NoAdapter: false, DeviceLost: false, Detail: (string?)null);
        var d3d9HasErr = d3d9Analysis.HasError;

        bool gtxDeviceLost = d3d9Analysis.DeviceLost && VulkanProbeService.IsGtx750TiPreferred(hw?.VulkanReport);
        if (d3d9Analysis.NoAdapter || gtxDeviceLost)
        {
            try { NativeRendererFallbackSuggested?.Invoke(gameDir, !d3d9Analysis.NoAdapter, d3d9Analysis.Detail ?? string.Empty); }
            catch { }
        }

        bool forensicArmed = diagCtx?.Armed == true;
        if (forensicArmed || File.Exists(Path.Combine(gameDir, DiagSessionService.CaptureDirName, DiagSessionService.ReportFileName)))
        {
            await DiagSessionService.FinalizeAndUploadAsync(
                api, gameDir, hw, gameVersion, username, TelemetryService.Instance.DeviceId,
                durationSec, exitCode, diagCtx ?? new DiagSessionContext()).ConfigureAwait(false);
        }

        // Always flush any pending MP desync reports right after exit (covers fallback launches too)
        if (api != null)
        {
            try
            {
                await DesyncUploadService.UploadPendingAsync(
                    api, gameDir, hw, gameVersion, username, TelemetryService.Instance.DeviceId).ConfigureAwait(false);
            }
            catch { }
        }

        var (events, maxRecId) = QueryWindowsCrashEvents(launchUtc.AddSeconds(-5), 0);

        bool abnormalExit = exitCode != 0;
        uint uExit = unchecked((uint)exitCode);
        bool isCrashNtStatus = abnormalExit && (uExit >= 0x40000000u || exitCode < 0);
        bool hasEventCrash = events.Count > 0;
        bool shouldReport = abnormalExit || hasEventCrash || sh2HasCrash || sh2P2HasCrash || d3d9HasErr;

        if (!shouldReport)
        {
            // Clean exit: strictly after game exits (and only if no other StrongholdLegends.exe instance is running),
            // check dashboard Diagnostics Policy and silent anomaly detection. Zero network impact during gameplay/MP!
            if (!forensicArmed && !IsGameRunning())
                await TryReportSessionDiagnosticsAsync(gameDir, gameVersion, durationSec, sh2Updated, d3d9Updated, hw, fetchPolicy, username).ConfigureAwait(false);
            UpdateWatermarks(sh2Snap, sh2P2Snap, d3d9Snap, freezePath, freezeLen, maxRecId);
            return;
        }

        string severity;
        string category;
        string errorType;
        string message;

        if (d3d9Analysis.NoAdapter)
        {
            severity = "fatal";
            category = "game_dxvk_error";
            errorType = "DXVK_NO_ADAPTER";
            message = $"StrongholdLegends.exe exited because DXVK found no compatible Vulkan adapter (0x{uExit:X8}) after {durationSec:0.0}s.{FormatDetailSuffix(d3d9Analysis.Detail)}";
        }
        else if (isCrashNtStatus || hasEventCrash)
        {
            var isHang = events.Any(e => e.EventId == 1002);
            severity = "fatal";
            category = isHang ? "game_hang" : "game_crash";
            errorType = isCrashNtStatus ? DescribeExitCode(exitCode) : (isHang ? "APP_HANG_1002" : "APP_CRASH_1000");
            var modHint = hasEventCrash ? $" [{ExtractFaultModule(events[0].Text)}]" : ExtractFirstCrashLine(sh2HasCrash ? sh2Path : (sh2P2HasCrash ? sh2P2Path : null));
            message = $"StrongholdLegends.exe exited abnormally with {errorType} (0x{uExit:X8}) after {durationSec:0.0}s.{modHint}";
        }
        else if (abnormalExit)
        {
            severity = (sh2HasCrash || d3d9HasErr) ? "error" : "warning";
            category = "game_crash";
            errorType = DescribeExitCode(exitCode);
            message = $"StrongholdLegends.exe exited with non-zero code {exitCode} (0x{uExit:X8}) after {durationSec:0.0}s.";
        }
        else if (d3d9HasErr)
        {
            severity = "error";
            category = "game_dxvk_error";
            errorType = "DXVK_ERROR";
            message = $"StrongholdLegends DXVK logged error(s) during session ({durationSec:0.0}s).";
        }
        else
        {
            severity = "warning";
            category = "game_fault";
            errorType = "SH2PERF_FAULT";
            var hint = ExtractFirstCrashLine(sh2HasCrash ? sh2Path : sh2P2Path);
            message = $"sh2perf.log recorded a first-chance fault during session ({durationSec:0.0}s; exit code 0).{hint}";
        }

        var eventText = events.Count > 0 ? string.Join("\n\n---\n\n", events.Select(e => e.Text)) : null;
        if (sh2HasCrash || hasEventCrash)
        {
            var sh2FullText = sh2Updated ? ReadFromOffsetSafe(sh2Path, 0, 200_000) : null;
            if (DetectAmdVlkShadowCrash(eventText, sh2FullText, out var amdDetail))
            {
                try { SafeModeFallbackSuggested?.Invoke("AMDVLK_SHADOW_CRASH", amdDetail); } catch { }
            }
        }
        var sessDiag = GameDiagnosticsService.AnalyzeGameDir(gameDir, checkSessionLogs: sh2Updated || d3d9Updated);
        var sessRenderer = sessDiag.RendererBackend;
        message = $"{message} [renderer={sessRenderer}]";

        var summary = $"Game Version: {gameVersion}\n" +
                      $"Renderer: {sessRenderer} (mode={sessDiag.D3d9Mode}, dxvk={sessDiag.DxvkVersion}, variant={sessDiag.DxvkVariantMatched})\n" +
                      $"Session Start (UTC): {launchUtc:O}\n" +
                      $"Session Duration: {durationSec:0.0}s\n" +
                      $"Exit Code: {exitCode} (0x{uExit:X8} — {DescribeExitCode(exitCode)})\n" +
                      $"Flags: sh2Crash={sh2HasCrash} sh2P2Crash={sh2P2HasCrash} d3d9Err={d3d9HasErr} freezeUpdated={freezeUpdated} winEvents={events.Count}";

        var bundle = BuildLogBundle(
            summary: summary,
            eventLogText: eventText,
            sh2Path: sh2Updated ? sh2Path : null,
            sh2P2Path: sh2P2Updated ? sh2P2Path : null,
            d3d9Path: d3d9Updated ? d3d9Path : null,
            freezePath: freezeUpdated ? freezePath : null,
            freezeStartOffset: preFreezeLen);

        if (!string.IsNullOrEmpty(sh2P2Path) && File.Exists(sh2P2Path))
        {
            SaveCrashSnapshot(gameDir, sh2Updated ? sh2Path : null, d3d9Updated ? d3d9Path : null, freezeUpdated ? freezePath : null, sh2P2Updated ? sh2P2Path : null);
        }
        else
        {
            SaveCrashSnapshot(gameDir, sh2Updated ? sh2Path : null, d3d9Updated ? d3d9Path : null, freezeUpdated ? freezePath : null, null);
        }

        TelemetryService.Instance.ReportEvent(
            source: "game",
            severity: severity,
            category: category,
            errorType: errorType,
            message: message,
            details: eventText,
            logBundle: bundle,
            exitCode: exitCode,
            sessionDurationSec: durationSec,
            bypassDedup: true);

        UpdateWatermarks(sh2Snap, sh2P2Snap, d3d9Snap, freezePath, freezeLen, maxRecId);
    }

    internal static (bool Upload, bool TargetedByPolicy, string Reason) EvaluatePolicyUpload(
        ApiClient.DiagnosticsPolicyDto? policy, string? username, string? deviceId, SessionDiagnosticReport report)
    {
        var eff = policy ?? new ApiClient.DiagnosticsPolicyDto { CollectAll = false, AutoAnomalies = true };
        bool targeted = eff.CollectAll ||
            (!string.IsNullOrWhiteSpace(username) && eff.CollectUsers.Any(u => string.Equals(u.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase))) ||
            (!string.IsNullOrWhiteSpace(deviceId) && eff.CollectDevices.Any(d => string.Equals(d.Trim(), deviceId.Trim(), StringComparison.OrdinalIgnoreCase)));

        if (targeted) return (true, true, eff.CollectAll ? "policy_all" : "policy_targeted");
        if (eff.AutoAnomalies && report.Anomalies.Count > 0) return (true, false, "auto_anomaly");
        return (false, false, "skipped");
    }

    private static async Task TryReportSessionDiagnosticsAsync(
        string gameDir, string gameVersion, double durationSec, bool sh2Updated, bool d3d9Updated,
        HardwareProfile? hw, Func<CancellationToken, Task<ApiClient.DiagnosticsPolicyDto?>>? fetchPolicy, string? username)
    {
        if (!sh2Updated && !d3d9Updated) return;
        try
        {
            ApiClient.DiagnosticsPolicyDto? policy = null;
            if (fetchPolicy != null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { policy = await fetchPolicy(cts.Token).ConfigureAwait(false); } catch { }
            }

            var report = GameDiagnosticsService.AnalyzeGameDir(gameDir);
            var (shouldUpload, targetedByPolicy, reason) = EvaluatePolicyUpload(policy, username, TelemetryService.Instance.DeviceId, report);
            if (!shouldUpload) return;

            // Re-check right before queuing in case user launched another match while policy fetch ran
            if (IsGameRunning()) return;

            var verKey = $"{LauncherUpdater.CurrentVersion}|{gameVersion}";
            if (targetedByPolicy)
            {
                var bundle = GameDiagnosticsService.BuildFullBundle(
                    gameDir, hw, gameVersion, LauncherUpdater.CurrentVersion,
                    reason: $"{reason} (duration={durationSec:0.0}s)",
                    report: report);
                TelemetryService.Instance.ReportEvent(
                    source: "game",
                    severity: report.Anomalies.Count > 0 ? "warning" : "info",
                    category: "game_diagnostics_policy",
                    errorType: report.Anomalies.Count > 0 ? $"POLICY_{report.Anomalies[0]}" : "POLICY_SESSION_LOG",
                    message: (report.Anomalies.Count > 0
                        ? $"Policy session log captured with anomalies: {report.AnomalySignature} (dur={durationSec:0.0}s)."
                        : $"Policy session log captured after game exit (dur={durationSec:0.0}s).") + $" [renderer={report.RendererBackend}]",
                    logBundle: bundle,
                    sessionDurationSec: durationSec,
                    bypassDedup: true);
                return;
            }

            var state = LoadState();
            var anomalyKey = $"{verKey}|{report.AnomalySignature}";
            if (string.Equals(state.LastDiagAnomalyKey, anomalyKey, StringComparison.Ordinal)) return;

            var first = report.Anomalies[0];
            var aBundle = GameDiagnosticsService.BuildFullBundle(
                gameDir, hw, gameVersion, LauncherUpdater.CurrentVersion,
                reason: $"auto_anomaly:{report.AnomalySignature} (duration={durationSec:0.0}s)",
                report: report);
            TelemetryService.Instance.ReportEvent(
                source: "game",
                severity: "warning",
                category: "game_diagnostics",
                errorType: $"DIAG_{first}",
                message: $"Session diagnostics flagged anomaly: {report.AnomalySignature} (dur={durationSec:0.0}s) [renderer={report.RendererBackend}].",
                logBundle: aBundle,
                sessionDurationSec: durationSec,
                bypassDedup: true);
            state.LastDiagAnomalyKey = anomalyKey;
            SaveState(state);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "game", "diag_upload_error", "Session diagnostic capture failed", ex);
        }
    }

    private static string BuildLogBundle(
        string summary,
        string? eventLogText,
        string? sh2Path,
        string? sh2P2Path,
        string? d3d9Path,
        string? freezePath,
        long freezeStartOffset)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Game Session Summary ===");
        sb.AppendLine(summary);

        if (!string.IsNullOrWhiteSpace(eventLogText))
        {
            sb.AppendLine();
            sb.AppendLine("=== Windows Application Event Log ===");
            sb.AppendLine(eventLogText.TrimEnd());
        }

        if (!string.IsNullOrEmpty(sh2Path) && File.Exists(sh2Path))
        {
            sb.AppendLine();
            sb.AppendLine("=== sh2perf.log ===");
            sb.AppendLine(ExtractSmartLog(sh2Path, Sh2CrashRx, headLines: 30, tailLines: 100, contextBefore: 8, contextAfter: 25, maxChars: 60_000));
        }

        if (!string.IsNullOrEmpty(sh2P2Path) && File.Exists(sh2P2Path))
        {
            sb.AppendLine();
            sb.AppendLine("=== sh2perf_p2.log ===");
            sb.AppendLine(ExtractSmartLog(sh2P2Path, Sh2CrashRx, headLines: 20, tailLines: 60, contextBefore: 5, contextAfter: 20, maxChars: 24_000));
        }

        if (!string.IsNullOrEmpty(d3d9Path) && File.Exists(d3d9Path))
        {
            sb.AppendLine();
            sb.AppendLine("=== StrongholdLegends_d3d9.log ===");
            sb.AppendLine(ExtractSmartLog(d3d9Path, DxvkErrRx, headLines: 20, tailLines: 60, contextBefore: 2, contextAfter: 4, maxChars: 36_000));
        }

        if (!string.IsNullOrEmpty(freezePath) && File.Exists(freezePath))
        {
            var newFreeze = ReadFromOffsetSafe(freezePath, freezeStartOffset, 20_000);
            if (!string.IsNullOrWhiteSpace(newFreeze))
            {
                sb.AppendLine();
                sb.AppendLine("=== freeze_report.log (new entries) ===");
                sb.AppendLine(newFreeze.TrimEnd());
            }
        }

        var errTail = TelemetryService.ReadTailSafe(TelemetryService.ErrorLogPath, 10_000);
        if (!string.IsNullOrWhiteSpace(errTail))
        {
            sb.AppendLine();
            sb.AppendLine("=== launcher errors.log (tail) ===");
            sb.AppendLine(errTail.TrimEnd());
        }

        return sb.ToString();
    }

    private static string ExtractSmartLog(
        string path, Regex highlightRx,
        int headLines, int tailLines, int contextBefore, int contextAfter, int maxChars)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var lines = new List<string>();
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                lines.Add(line);
                if (lines.Count > 25_000) { lines.RemoveAt(0); } // safeguard against gigantic logs
            }

            if (lines.Count == 0) return "[empty log]";

            var keep = new SortedSet<int>();
            for (int i = 0; i < Math.Min(headLines, lines.Count); i++) keep.Add(i);
            for (int i = Math.Max(0, lines.Count - tailLines); i < lines.Count; i++) keep.Add(i);

            for (int i = 0; i < lines.Count; i++)
            {
                if (highlightRx.IsMatch(lines[i]))
                {
                    int start = Math.Max(0, i - contextBefore);
                    int end = Math.Min(lines.Count - 1, i + contextAfter);
                    for (int k = start; k <= end; k++) keep.Add(k);
                }
            }

            var sb = new StringBuilder();
            int prev = -2;
            foreach (var idx in keep)
            {
                if (idx > prev + 1 && prev >= 0) sb.AppendLine($"... ({idx - prev - 1} lines omitted) ...");
                sb.AppendLine(lines[idx]);
                prev = idx;
                if (sb.Length > maxChars) { sb.AppendLine("...[truncated]"); break; }
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"[read error: {ex.Message}]";
        }
    }

    private static string ExtractFirstCrashLine(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return string.Empty;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (Sh2CrashRx.IsMatch(line))
                    return " " + line.Trim();
            }
        }
        catch { }
        return string.Empty;
    }

    private static string ExtractFaultModule(string eventText)
    {
        var m = Regex.Match(eventText, @"(?:Faulting module name|نام ماژول معیوب)\s*:\s*([^\r\n,]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : "unknown module";
    }

    internal static (bool HasError, bool NoAdapter, bool DeviceLost, string? Detail) AnalyzeDxvkLogText(string logText)
    {
        if (string.IsNullOrWhiteSpace(logText))
            return (false, false, false, null);

        bool hasErr = false;
        bool noAdapter = false;
        bool deviceLost = false;
        var reasons = new List<string>();
        string? lastDevice = null;

        foreach (var raw in logText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("info:", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("Found device:", StringComparison.OrdinalIgnoreCase))
            {
                var idx = line.IndexOf("Found device:", StringComparison.OrdinalIgnoreCase);
                lastDevice = line[(idx + "Found device:".Length)..].Trim();
                continue;
            }

            if (line.Contains("Skipping:", StringComparison.OrdinalIgnoreCase))
            {
                var idx = line.IndexOf("Skipping:", StringComparison.OrdinalIgnoreCase);
                var skipReason = line[(idx + "Skipping:".Length)..].Trim();
                var entry = !string.IsNullOrWhiteSpace(lastDevice) ? $"{lastDevice}: {skipReason}" : skipReason;
                if (reasons.Count < 4 && !reasons.Contains(entry, StringComparer.OrdinalIgnoreCase))
                    reasons.Add(entry);
                continue;
            }

            if (DxvkNoAdapterRx.IsMatch(line))
            {
                hasErr = true;
                noAdapter = true;
            }
            else if (DxvkErrRx.IsMatch(line))
            {
                hasErr = true;
                deviceLost |= line.Contains("VK_ERROR_DEVICE_LOST", StringComparison.OrdinalIgnoreCase);
            }
        }

        // Only report skip reasons when DXVK actually failed to find ANY usable adapter
        // (on healthy hybrid laptops an older iGPU may be skipped while the dGPU succeeds).
        string? detail = noAdapter
            ? (reasons.Count > 0 ? string.Join(" | ", reasons) : "DXVK reported no compatible Vulkan 1.3 adapter.")
            : null;
        return (hasErr, noAdapter, deviceLost, detail);
    }

    private static (bool HasError, bool NoAdapter, bool DeviceLost, string? Detail) AnalyzeDxvkLogFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return AnalyzeDxvkLogText(sr.ReadToEnd());
        }
        catch
        {
            return (false, false, false, null);
        }
    }

    private static string FormatDetailSuffix(string? detail)
        => string.IsNullOrWhiteSpace(detail) ? string.Empty : $" [{detail}]";

    private static bool FileContainsRegex(string path, Regex rx)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (rx.IsMatch(line)) return true;
            }
        }
        catch { }
        return false;
    }

    private static string ReadFromOffsetSafe(string path, long startOffset, int maxChars)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (startOffset > 0 && startOffset < fs.Length) fs.Position = startOffset;
            else if (fs.Length > maxChars * 2L) fs.Position = fs.Length - maxChars * 2L;
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = sr.ReadToEnd();
            return text.Length > maxChars ? text[^maxChars..] : text;
        }
        catch { return string.Empty; }
    }

    private static void SaveCrashSnapshot(string gameDir, string? sh2Path, string? d3d9Path, string? freezePath, string? sh2P2Path = null)
    {
        try
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            var dir = Path.Combine(TelemetryService.CrashSnapshotsDir, $"crash_{stamp}");
            Directory.CreateDirectory(dir);
            foreach (var src in new[] { sh2Path, sh2P2Path, d3d9Path, freezePath })
            {
                if (!string.IsNullOrEmpty(src) && File.Exists(src))
                {
                    try
                    {
                        var dst = Path.Combine(dir, Path.GetFileName(src));
                        using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var outFs = File.Create(dst);
                        inFs.CopyTo(outFs);
                    }
                    catch { }
                }
            }

            // Keep only the most recent snapshots
            var dirs = Directory.GetDirectories(TelemetryService.CrashSnapshotsDir, "crash_*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Skip(MaxSnapshots);
            foreach (var old in dirs)
                try { Directory.Delete(old, true); } catch { }
        }
        catch { }
    }

    private sealed record WinCrashEvent(long RecordId, int EventId, DateTime TimeUtc, string Text);

    private static (List<WinCrashEvent> Events, long MaxRecordId) QueryWindowsCrashEvents(DateTime sinceUtc, long afterRecordId)
    {
        var results = new List<WinCrashEvent>();
        long maxRec = afterRecordId;
        try
        {
            var msAgo = (long)Math.Clamp((DateTime.UtcNow - sinceUtc).TotalMilliseconds, 60_000, 14.0 * 86400 * 1000);
            var queryStr = $"*[System[(EventID=1000 or EventID=1002) and (Provider[@Name='Application Error'] or Provider[@Name='Application Hang']) and TimeCreated[timediff(@SystemTime) <= {msAgo}]]]";
            var query = new EventLogQuery("Application", PathType.LogName, queryStr) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            int checkedCount = 0;
            EventRecord? rec;
            while ((rec = reader.ReadEvent()) != null && checkedCount < 80)
            {
                checkedCount++;
                using (rec)
                {
                    var recId = rec.RecordId ?? 0;
                    if (afterRecordId > 0 && recId <= afterRecordId) break;
                    if (recId > maxRec) maxRec = recId;

                    string? desc = null;
                    try { desc = rec.FormatDescription(); } catch { }
                    if (string.IsNullOrWhiteSpace(desc))
                        desc = string.Join(" | ", rec.Properties.Select(p => p.Value?.ToString() ?? ""));

                    if (!desc.Contains("StrongholdLegends.exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var timeUtc = rec.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow;
                    if (timeUtc < sinceUtc) continue;

                    results.Add(new WinCrashEvent(recId, rec.Id, timeUtc, $"[EventID={rec.Id} RecordId={recId} TimeUtc={timeUtc:O}]\n{desc}"));
                    if (results.Count >= 5) break;
                }
            }
        }
        catch
        {
            // Event Log service may be disabled/restricted on some PCs — ignore silently
        }
        return (results, maxRec);
    }

    public static bool IsGameRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("StrongholdLegends");
            var running = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return running;
        }
        catch { return false; }
    }

    private static FileSnap TakeSnapshot(string path)
    {
        try
        {
            if (!File.Exists(path)) return new FileSnap(false, DateTime.MinValue, 0, string.Empty);
            var fi = new FileInfo(path);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexString(SHA256.HashData(fs))[..16].ToLowerInvariant();
            return new FileSnap(true, fi.LastWriteTimeUtc, fi.Length, hash);
        }
        catch
        {
            return new FileSnap(false, DateTime.MinValue, 0, string.Empty);
        }
    }

    private static long GetFileLengthSafe(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; } catch { return 0; }
    }

    private static void UpdateWatermarks(FileSnap sh2, FileSnap sh2P2, FileSnap d3d9, string freezePath, long freezeLen, long maxEventRecId)
    {
        var state = LoadState();
        if (state.InitializedUtc == DateTime.MinValue) state.InitializedUtc = DateTime.UtcNow;
        if (sh2.Exists) { state.LastSh2PerfWriteUtc = sh2.LastWriteUtc; state.LastSh2PerfHash = sh2.Hash; }
        if (sh2P2.Exists) { state.LastSh2PerfP2WriteUtc = sh2P2.LastWriteUtc; state.LastSh2PerfP2Hash = sh2P2.Hash; }
        if (d3d9.Exists) { state.LastD3d9WriteUtc = d3d9.LastWriteUtc; state.LastD3d9Hash = d3d9.Hash; }
        if (freezeLen > 0 && File.Exists(freezePath))
        {
            state.LastFreezeLength = freezeLen;
            state.LastFreezeWriteUtc = File.GetLastWriteTimeUtc(freezePath);
        }
        if (maxEventRecId > state.LastEventLogRecordId) state.LastEventLogRecordId = maxEventRecId;
        SaveState(state);
    }

    private static WatchState LoadState()
    {
        lock (StateLock)
        {
            try
            {
                if (File.Exists(StatePath))
                {
                    var s = JsonSerializer.Deserialize<WatchState>(File.ReadAllText(StatePath));
                    if (s != null) return s;
                }
            }
            catch { }
            return new WatchState();
        }
    }

    private static void SaveState(WatchState state)
    {
        lock (StateLock)
        {
            try
            {
                Directory.CreateDirectory(TelemetryService.LogsDir);
                var tmp = StatePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state), new UTF8Encoding(false));
                File.Move(tmp, StatePath, overwrite: true);
            }
            catch { }
        }
    }
}
