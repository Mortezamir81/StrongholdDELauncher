using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

/// <summary>
/// Automatically watches &lt;gameDir&gt;\desync_reports\pending\*.json (written atomically by sh2perf.asi)
/// and uploads every peer's desync forensic bundle to the existing /api/telemetry/diag-capture endpoint
/// with zero user interaction — both live mid-match (no need to wait for game exit) and on launcher startup.
/// </summary>
public static class DesyncUploadService
{
    public const string RootDirName = "desync_reports";
    public const string PendingSubdir = "pending";
    public const string UploadedSubdir = "uploaded";
    private const int MaxUploadedHistory = 20;
    private const int MaxReportFileBytes = 1_800_000; // safely below server 2 MB per-file cap
    private const int MaxLogTailBytes = 250_000;

    private static readonly SemaphoreSlim ScanGate = new(1, 1);
    private static readonly ConcurrentDictionary<string, DateTime> RetryAfterUtc = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex SafeIdRx = new(@"[^a-zA-Z0-9._-]", RegexOptions.Compiled);
    private static readonly Regex SecretIniKeyRx = new(
        @"^\s*(relay_key|password|passwd|pwd|token|secret|authorization|auth_token|api_key)\s*=",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly object WatchLock = new();
    private static FileSystemWatcher? _watcher;
    private static CancellationTokenSource? _watchCts;
    private static string? _watchedGameDir;

    public static string GetPendingDir(string gameDir) => Path.Combine(gameDir, RootDirName, PendingSubdir);
    public static string GetUploadedDir(string gameDir) => Path.Combine(gameDir, RootDirName, UploadedSubdir);

    /// <summary>
    /// Starts a zero-CPU background watcher tied to a running StrongholdLegends.exe process.
    /// Automatically uploads any report written mid-match, runs a final flush after exit, and disposes cleanly.
    /// </summary>
    public static void StartWatchingForProcess(
        Process proc,
        ApiClient? api,
        string gameDir,
        HardwareProfile? hw,
        string gameVersion,
        string? username,
        string? deviceId)
    {
        if (api == null || string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;

        var pendDir = GetPendingDir(gameDir);
        try { Directory.CreateDirectory(pendDir); } catch { return; }

        // Snapshot PID & start time synchronously because GameCrashMonitorService disposes the shared Process on exit.
        int? pid = null;
        DateTime? procStartUtc = null;
        try
        {
            pid = proc.Id;
            try { procStartUtc = proc.StartTime.ToUniversalTime(); } catch { }
        }
        catch { }

        StopActiveWatcher();

        var cts = new CancellationTokenSource();
        FileSystemWatcher? fsw = null;
        try
        {
            fsw = new FileSystemWatcher(pendDir, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            void Kick()
            {
                if (cts.IsCancellationRequested) return;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(350, cts.Token).ConfigureAwait(false);
                        await UploadPendingAsync(api, gameDir, hw, gameVersion, username, deviceId, cts.Token).ConfigureAwait(false);
                    }
                    catch { }
                });
            }
            fsw.Created += (_, _) => Kick();
            fsw.Renamed += (_, _) => Kick();
        }
        catch { }

        lock (WatchLock)
        {
            _watcher = fsw;
            _watchCts = cts;
            _watchedGameDir = gameDir;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Flush anything already waiting before gameplay begins
                await UploadPendingAsync(api, gameDir, hw, gameVersion, username, deviceId, cts.Token).ConfigureAwait(false);

                // Periodic low-frequency retry/fallback poll while game runs
                while (pid.HasValue && IsProcessAlive(pid.Value, procStartUtc) && !cts.IsCancellationRequested)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    if (cts.IsCancellationRequested) break;
                    await UploadPendingAsync(api, gameDir, hw, gameVersion, username, deviceId, CancellationToken.None).ConfigureAwait(false);
                }

                // Final post-exit sweep after writer threads flush
                await Task.Delay(1200).ConfigureAwait(false);
                await UploadPendingAsync(api, gameDir, hw, gameVersion, username, deviceId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "game", "desync_watch_error", "Desync watcher failed", ex);
            }
            finally
            {
                lock (WatchLock)
                {
                    if (ReferenceEquals(_watchCts, cts))
                        StopActiveWatcherLocked();
                }
            }
        });
    }

    public static void StopActiveWatcher()
    {
        lock (WatchLock) { StopActiveWatcherLocked(); }
    }

    private static bool IsProcessAlive(int pid, DateTime? startUtc)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            if (startUtc.HasValue)
            {
                try
                {
                    if (Math.Abs((p.StartTime.ToUniversalTime() - startUtc.Value).TotalSeconds) > 2)
                        return false; // PID was reused after the game exited
                }
                catch { }
            }
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch { return false; }
    }

    private static void StopActiveWatcherLocked()
    {
        try { _watchCts?.Cancel(); } catch { }
        try { _watcher?.Dispose(); } catch { }
        try { _watchCts?.Dispose(); } catch { }
        _watcher = null;
        _watchCts = null;
        _watchedGameDir = null;
    }

    /// <summary>
    /// Uploads any pending desync bundles left on disk (e.g. from offline play or earlier closed sessions).
    /// </summary>
    public static void TryUploadPendingOnStartup(
        ApiClient? api,
        string? gameDir,
        HardwareProfile? hw,
        string gameVersion,
        string? username,
        string? deviceId)
    {
        if (api == null || string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await UploadPendingAsync(api, gameDir, hw, gameVersion, username, deviceId, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public static async Task<int> UploadPendingAsync(
        ApiClient? api,
        string gameDir,
        HardwareProfile? hw,
        string gameVersion,
        string? username,
        string? deviceId,
        CancellationToken ct = default)
    {
        if (api == null || string.IsNullOrWhiteSpace(gameDir)) return 0;
        var pendDir = GetPendingDir(gameDir);
        if (!Directory.Exists(pendDir)) return 0;

        if (!await ScanGate.WaitAsync(0, ct).ConfigureAwait(false))
            return 0;

        int uploadedCount = 0;
        try
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(pendDir, "*.json")
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .Take(10)
                    .ToArray();
            }
            catch { return 0; }

            var nowUtc = DateTime.UtcNow;
            foreach (var path in files)
            {
                if (ct.IsCancellationRequested) break;
                if (RetryAfterUtc.TryGetValue(path, out var nextTry) && nowUtc < nextTry)
                    continue;

                byte[] reportBytes;
                try
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.Length <= 0) continue;
                    if (fi.Length > MaxReportFileBytes)
                    {
                        reportBytes = await ReadTailBytesAsync(path, MaxReportFileBytes, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        reportBytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // File might still be finishing rename/flush; retry briefly
                    RetryAfterUtc[path] = nowUtc.AddSeconds(5);
                    continue;
                }

                var rawJson = Encoding.UTF8.GetString(reportBytes);
                var parsed = ParseDesyncSummary(rawJson, Path.GetFileNameWithoutExtension(path), gameDir, hw, gameVersion, username, deviceId);
                var uploadFiles = new List<(string FileName, string ContentType, byte[] Bytes)>
                {
                    ("desync_report.json", "application/json", reportBytes)
                };

                // Attach sh2perf.log tail for timeline context
                var logPath = Path.Combine(gameDir, "sh2perf.log");
                if (File.Exists(logPath))
                {
                    var logBytes = await ReadTailBytesAsync(logPath, MaxLogTailBytes, ct).ConfigureAwait(false);
                    if (logBytes.Length > 0)
                        uploadFiles.Add(("sh2perf.log", "text/plain", logBytes));
                }

                // Attach sanitized sh2perf.ini as .txt (matches server allowedExts without backend redeploy)
                var iniPath = Path.Combine(gameDir, "sh2perf.ini");
                if (File.Exists(iniPath))
                {
                    try
                    {
                        var rawIni = await File.ReadAllTextAsync(iniPath, ct).ConfigureAwait(false);
                        var safeIni = SanitizeIniText(rawIni);
                        if (!string.IsNullOrWhiteSpace(safeIni))
                            uploadFiles.Add(("sh2perf_ini.txt", "text/plain", Encoding.UTF8.GetBytes(safeIni)));
                    }
                    catch { }
                }

                bool ok = await api.SendDiagCaptureAsync(parsed.MetaJson, uploadFiles, ct).ConfigureAwait(false);
                if (ok)
                {
                    RetryAfterUtc.TryRemove(path, out _);
                    MoveToUploaded(gameDir, path);
                    uploadedCount++;

                    // Emit one compact searchable pointer event in the Errors feed so admins spot every desync immediately
                    TelemetryService.Instance.ReportEvent(
                        source: "game",
                        severity: "warning",
                        category: "mp_desync",
                        errorType: parsed.ErrorType,
                        message: parsed.PointerMessage,
                        details: parsed.SummaryDetails,
                        logBundle: null,
                        sessionDurationSec: null,
                        sendToServer: true,
                        bypassDedup: true);

                    TelemetryService.Instance.LogLocalOnly("info", "game", "desync_auto_uploaded",
                        $"Auto-uploaded MP desync bundle '{parsed.SessionId}' ({Path.GetFileName(path)}, {reportBytes.Length}B)");
                }
                else
                {
                    RetryAfterUtc[path] = nowUtc.AddSeconds(30);
                    TelemetryService.Instance.LogLocalOnly("warning", "game", "desync_upload_deferred",
                        $"Deferred MP desync upload for '{Path.GetFileName(path)}' (will retry)");
                }
            }
        }
        finally
        {
            ScanGate.Release();
        }
        return uploadedCount;
    }

    internal sealed record ParsedDesyncUpload(
        string SessionId,
        string Reason,
        string ErrorType,
        string PointerMessage,
        string SummaryDetails,
        string MetaJson,
        List<string> Anomalies);

    internal static ParsedDesyncUpload ParseDesyncSummary(
        string rawJson,
        string fallbackStem,
        string gameDir,
        HardwareProfile? hw,
        string gameVersion,
        string? username,
        string? deviceId)
    {
        string corrId = SanitizeToken(fallbackStem, 56);
        string trigger = "unknown";
        string primaryStage = "unknown";
        string diffFields = "";
        string kind = "desync";
        string asiHash = "";
        string exeHash = "";
        string dfHash = "";
        string d3d9Hash = "";
        string saveHash = "";
        string saveName = "";
        string arch = "";
        string cpuBrand = hw?.CpuName ?? "";
        string mpMode = "";
        long engineTick = 0;
        long firstTick = 0;
        long postLoadTick = 0;
        bool hasLoadSnap = false;
        bool simParActive = false;
        bool isHost = false;
        var anomalies = new List<string> { "MP_DESYNC" };

        void AddAnomaly(string tag)
        {
            if (!string.IsNullOrWhiteSpace(tag) && !anomalies.Contains(tag, StringComparer.OrdinalIgnoreCase))
                anomalies.Add(tag);
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var r = doc.RootElement;

            string GetStr(JsonElement obj, string name)
                => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
                    ? (e.GetString() ?? string.Empty).Trim()
                    : string.Empty;
            long GetLong(JsonElement obj, string name)
                => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var e) && e.TryGetInt64(out var v) ? v : 0;
            bool GetBool(JsonElement obj, string name)
                => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.True;

            var c = GetStr(r, "correlationId");
            if (!string.IsNullOrWhiteSpace(c)) corrId = SanitizeToken(c, 56);

            kind = GetStr(r, "kind");
            if (string.IsNullOrWhiteSpace(kind)) kind = "desync";
            if (kind.Equals("peer_detail_followup", StringComparison.OrdinalIgnoreCase))
                AddAnomaly("PEER_DETAIL_FOLLOWUP");

            trigger = GetStr(r, "trigger");
            if (string.IsNullOrWhiteSpace(trigger)) trigger = kind;
            engineTick = GetLong(r, "engineTick");

            if (r.TryGetProperty("firstDivergence", out var fd) && fd.ValueKind == JsonValueKind.Object)
            {
                primaryStage = GetStr(fd, "primaryStage");
                diffFields = GetStr(fd, "diffFields");
                firstTick = GetLong(fd, "tick");
            }
            if (string.IsNullOrWhiteSpace(primaryStage))
                primaryStage = GetStr(r, "firstFields");
            if (string.IsNullOrWhiteSpace(primaryStage))
                primaryStage = "engine_checksum_only";

            AddAnomaly($"STAGE_{SanitizeToken(primaryStage, 32).ToUpperInvariant()}");

            foreach (var f in diffFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                switch (f.ToLowerInvariant())
                {
                    case "asi_build": AddAnomaly("ASI_BUILD_MISMATCH"); break;
                    case "save_hash": AddAnomaly("SAVE_HASH_MISMATCH"); break;
                    case "fpu_cw": AddAnomaly("FPU_CW_MISMATCH"); break;
                    case "mxcsr": AddAnomaly("MXCSR_MISMATCH"); break;
                    case "rules": AddAnomaly("RULES_MISMATCH"); break;
                    case "chores": AddAnomaly("CHORE_DIVERGENCE"); break;
                    case "players": AddAnomaly("PLAYERS_DIVERGENCE"); break;
                    case "actors": AddAnomaly("ACTORS_DIVERGENCE"); break;
                    case "sim_parallel_cfg": AddAnomaly("SIM_PAR_CFG_MISMATCH"); break;
                }
            }

            if (r.TryGetProperty("identity", out var idObj) && idObj.ValueKind == JsonValueKind.Object)
                isHost = GetBool(idObj, "isHost");
            if (r.TryGetProperty("build", out var bObj) && bObj.ValueKind == JsonValueKind.Object)
            {
                arch = GetStr(bObj, "arch");
                asiHash = GetStr(bObj, "asi");
                exeHash = GetStr(bObj, "exe");
                dfHash = GetStr(bObj, "dragonfly");
                d3d9Hash = GetStr(bObj, "d3d9");
            }
            if (r.TryGetProperty("cpu", out var cpuObj) && cpuObj.ValueKind == JsonValueKind.Object)
            {
                var cb = GetStr(cpuObj, "brand");
                if (!string.IsNullOrWhiteSpace(cb)) cpuBrand = cb;
            }
            if (r.TryGetProperty("config", out var cfgObj) && cfgObj.ValueKind == JsonValueKind.Object)
            {
                mpMode = GetStr(cfgObj, "mpMode");
                simParActive = GetBool(cfgObj, "simParActive");
                if (simParActive) AddAnomaly("SIM_PARALLEL_ACTIVE");
            }
            if (r.TryGetProperty("save", out var svObj) && svObj.ValueKind == JsonValueKind.Object)
            {
                saveName = GetStr(svObj, "name");
                saveHash = GetStr(svObj, "hash");
                postLoadTick = GetLong(svObj, "postLoadTick");
            }
            if (r.TryGetProperty("loadSnapshot", out var lsObj) && lsObj.ValueKind == JsonValueKind.Object)
            {
                hasLoadSnap = true;
                if (engineTick >= postLoadTick && (engineTick - postLoadTick) <= 1200)
                    AddAnomaly("POST_LOAD_DESYNC");
            }
        }
        catch
        {
            AddAnomaly("DESYNC_JSON_PARSE_PARTIAL");
        }

        var diag = string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)
            ? null
            : GameDiagnosticsService.AnalyzeGameDir(gameDir, checkSessionLogs: false);

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(asiHash)) hashes["sh2perf.asi"] = asiHash;
        if (!string.IsNullOrWhiteSpace(exeHash)) hashes["StrongholdLegends.exe"] = exeHash;
        if (!string.IsNullOrWhiteSpace(dfHash)) hashes["dragonfly.dll"] = dfHash;
        if (!string.IsNullOrWhiteSpace(d3d9Hash)) hashes["d3d9.dll"] = d3d9Hash;
        if (!string.IsNullOrWhiteSpace(saveHash)) hashes["save"] = saveHash;

        var reason = $"mp_desync:{SanitizeToken(trigger, 48)}:{SanitizeToken(primaryStage, 40)}";
        if (reason.Length > 150) reason = reason[..150];

        var metaObj = new
        {
            schema = 1,
            sessionId = corrId,
            reason,
            bisectMode = "mp_desync",
            username,
            deviceId,
            launcherVersion = LauncherUpdater.CurrentVersion,
            gameVersion,
            exitCode = 0,
            durationSec = 0.0,
            capturedUtc = DateTime.UtcNow.ToString("O"),
            rendererBackend = diag?.RendererBackend ?? "unknown",
            dxvkVersion = diag?.DxvkVersion ?? "",
            dxvkAdapter = diag?.DxvkAdapter ?? "",
            dxvkDriver = diag?.DxvkDriver ?? "",
            windowsDpiScalePct = diag?.WindowsDpiScalePct ?? 100,
            anomalies,
            hashes,
            systemGpuEventCount = 0,
            hasScreenshots = false,
            desync = new
            {
                correlationId = corrId,
                kind,
                role = isHost ? "host" : "client",
                trigger,
                engineTick,
                firstTick,
                primaryStage,
                diffFields,
                arch,
                cpuBrand,
                mpMode,
                simParActive,
                hasLoadSnap,
                saveName,
                saveHash
            }
        };
        var metaJson = JsonSerializer.Serialize(metaObj, new JsonSerializerOptions { WriteIndented = true });
        var errType = $"DESYNC_{SanitizeToken(primaryStage, 40).ToUpperInvariant()}";
        var ptrMsg = $"MP desync [{corrId}] role={(isHost ? "host" : "cli")} tick={engineTick} first={primaryStage}@{firstTick} arch={arch} asi={asiHash} save={saveHash} trigger={trigger}";
        var details =
            $"CorrelationId: {corrId}\nRole: {(isHost ? "host" : "client")}\nTrigger: {trigger}\n" +
            $"EngineTick: {engineTick}\nFirstTick: {firstTick}\nPrimaryStage: {primaryStage}\nDiffFields: {diffFields}\n" +
            $"Arch: {arch} | CPU: {cpuBrand}\nASI: {asiHash} | EXE: {exeHash} | DF: {dfHash}\n" +
            $"MPMode: {mpMode} | SimParallelActive: {simParActive}\nSave: {saveName} ({saveHash})\n" +
            $"Anomalies: {string.Join(", ", anomalies)}";

        return new ParsedDesyncUpload(corrId, reason, errType, ptrMsg, details, metaJson, anomalies);
    }

    internal static string SanitizeIniText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (var line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            if (SecretIniKeyRx.IsMatch(line))
            {
                var eq = line.IndexOf('=');
                if (eq > 0) sb.AppendLine($"{line[..eq]}=<redacted>");
                continue;
            }
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static string SanitizeToken(string value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "desync";
        var s = SafeIdRx.Replace(value.Trim(), "_");
        return s.Length <= maxLen ? s : s[..maxLen];
    }

    private static void MoveToUploaded(string gameDir, string pendingPath)
    {
        try
        {
            var upDir = GetUploadedDir(gameDir);
            Directory.CreateDirectory(upDir);
            var dest = Path.Combine(upDir, Path.GetFileName(pendingPath));
            File.Move(pendingPath, dest, overwrite: true);

            var old = Directory.GetFiles(upDir, "*.json")
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .Skip(MaxUploadedHistory);
            foreach (var f in old)
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    private static async Task<byte[]> ReadTailBytesAsync(string path, int maxBytes, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int take = (int)Math.Min(fs.Length, maxBytes);
            if (take <= 0) return [];
            if (fs.Length > maxBytes) fs.Seek(-take, SeekOrigin.End);
            var buf = new byte[take];
            int read = 0;
            while (read < take)
            {
                int n = await fs.ReadAsync(buf.AsMemory(read, take - read), ct).ConfigureAwait(false);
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
}
