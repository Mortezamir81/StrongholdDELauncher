using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

/// <summary>
/// Centralized, thread-safe error logger and crash/telemetry uploader.
/// - Writes every real error immediately to %LocalAppData%\StrongholdLegendsLauncher\logs\errors.log (rotating at 4 MB).
/// - Persists server-bound reports atomically as individual JSON files in logs\telemetry_queue\ so crashes/offline errors are never lost.
/// - Scrubs sensitive tokens/passwords/relay keys before persisting or uploading.
/// - Batches and retries uploads in the background without ever blocking the UI or throwing.
/// </summary>
public sealed class TelemetryService : IDisposable
{
    public static TelemetryService Instance { get; } = new();

    public static string LogsDir => Path.Combine(LocalSettingsStore.AppDataDir, "logs");
    public static string ErrorLogPath => Path.Combine(LogsDir, "errors.log");
    public static string QueueDir => Path.Combine(LogsDir, "telemetry_queue");
    public static string CrashSnapshotsDir => Path.Combine(LogsDir, "crash_snapshots");
    private static string DeviceIdPath => Path.Combine(LocalSettingsStore.AppDataDir, "device.id");

    private const long MaxErrorLogBytes = 4 * 1024 * 1024;
    private const int MaxQueueFiles = 100;
    private const int MaxBatchCount = 15;
    private const int MaxBatchApproxBytes = 1_500_000;
    private const int MaxMessageLen = 2000;
    private const int MaxDetailsLen = 24_000;
    private const int MaxLogBundleLen = 175_000;
    private const int MaxSystemInfoLen = 24_000;

    private static readonly JsonSerializerOptions JsonPretty = new() { WriteIndented = false };
    private static readonly Regex BearerRx = new(@"Bearer\s+[A-Za-z0-9\-_=./+]{8,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SecretKvRx = new(@"(?i)([""']?(?:password|passwd|pwd|token|relay_key|authorization|secret)[""']?)\s*([:=])\s*(""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[^\s&,;}\]\r\n]+)", RegexOptions.Compiled);

    internal enum TelemetryBatchFailureAction
    {
        Backoff,
        DropSingle,
        IsolateBatch
    }

    internal static TelemetryBatchFailureAction ClassifyBatchFailure(int statusCode, int batchCount)
    {
        if (statusCode == 400)
            return batchCount == 1 ? TelemetryBatchFailureAction.DropSingle : TelemetryBatchFailureAction.IsolateBatch;
        return TelemetryBatchFailureAction.Backoff;
    }

    private readonly object _logLock = new();
    private readonly SemaphoreSlim _flushSignal = new(0, 1);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTime> _recentFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdownCts = new();

    private ApiClient? _api;
    private Func<string?>? _getUsername;
    private Func<string>? _getGameVersion;
    private Func<string?>? _getSystemInfo;
    private Func<bool>? _shouldPauseUploads;
    private string _deviceId = string.Empty;
    public string DeviceId => _deviceId;
    private bool _enabled = true;
    private Task? _workerTask;
    private int _consecutiveFailures;
    private DateTime _nextAllowedUploadUtc = DateTime.MinValue;
    private int _initialized;

    private TelemetryService() { }

    public void Initialize(bool uploadEnabled = true)
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
        _enabled = uploadEnabled;
        try
        {
            Directory.CreateDirectory(LogsDir);
            Directory.CreateDirectory(QueueDir);
            Directory.CreateDirectory(CrashSnapshotsDir);
            _deviceId = LoadOrCreateDeviceId();
        }
        catch { }

        if (_enabled)
            _workerTask = Task.Run(() => BackgroundUploadLoopAsync(_shutdownCts.Token));
    }

    public void Configure(
        ApiClient api,
        Func<string?> getUsername,
        Func<string> getGameVersion,
        Func<string?> getSystemInfo,
        Func<bool>? shouldPauseUploads = null)
    {
        _api = api;
        _getUsername = getUsername;
        _getGameVersion = getGameVersion;
        _getSystemInfo = getSystemInfo;
        _shouldPauseUploads = shouldPauseUploads;
        // Kick off an initial flush shortly after the API client is ready
        TriggerFlush(delayNow: false);
    }

    public void TriggerFlush(bool delayNow = true)
    {
        if (!_enabled || _api is null) return;
        if (!delayNow) _nextAllowedUploadUtc = DateTime.MinValue;
        try
        {
            if (_flushSignal.CurrentCount == 0)
                _flushSignal.Release();
        }
        catch { }
    }

    public void LogLocalOnly(string level, string source, string category, string message, Exception? ex = null)
    {
        WriteErrorLogLine(
            reportId: "-",
            severity: level,
            source: source,
            category: category,
            errorType: ex?.GetType().Name ?? level.ToUpperInvariant(),
            message: Sanitize(message),
            details: ex != null ? Sanitize(FormatException(ex)) : null,
            user: SafeGetUsername());
    }

    public string ReportException(
        Exception ex,
        string source,
        string category,
        string severity = "error",
        string? customMessage = null,
        string? extraContext = null,
        string? logBundle = null,
        bool sendToServer = true,
        bool skipIfTransientOffline = false,
        bool blockBrieflyOnFatal = false)
    {
        if (skipIfTransientOffline && IsTransientOfflineError(ex))
        {
            LogLocalOnly("warning", source, category, $"{customMessage ?? ex.Message} (offline/unreachable)", ex);
            return string.Empty;
        }

        var msg = string.IsNullOrWhiteSpace(customMessage)
            ? (string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message)
            : $"{customMessage} — {ex.Message}";

        var detailsSb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(extraContext))
        {
            detailsSb.AppendLine(extraContext.Trim());
            detailsSb.AppendLine("--- Exception ---");
        }
        detailsSb.Append(FormatException(ex));

        return ReportEvent(
            source: source,
            severity: severity,
            category: category,
            errorType: ex.GetType().Name,
            message: msg,
            details: detailsSb.ToString(),
            logBundle: logBundle,
            sendToServer: sendToServer,
            blockBrieflyOnFatal: blockBrieflyOnFatal);
    }

    public string ReportEvent(
        string source,
        string severity,
        string category,
        string errorType,
        string message,
        string? details = null,
        string? logBundle = null,
        long? exitCode = null,
        double? sessionDurationSec = null,
        bool sendToServer = true,
        bool bypassDedup = false,
        bool blockBrieflyOnFatal = false,
        DateTime? occurredUtc = null,
        string? systemInfoOverride = null)
    {
        try
        {
            var cleanSource = (source ?? "launcher").Trim().ToLowerInvariant();
            var cleanSeverity = (severity ?? "error").Trim().ToLowerInvariant();
            var cleanCategory = (category ?? "general").Trim().ToLowerInvariant();
            var cleanErrorType = Truncate(Sanitize(errorType ?? "Error"), 120);
            var cleanMessage = Truncate(Sanitize(message ?? "Unknown error"), MaxMessageLen);
            var cleanDetails = TruncateNullable(SanitizeNullable(details), MaxDetailsLen);
            var cleanLogs = TruncateNullable(SanitizeNullable(logBundle), MaxLogBundleLen);
            var fp = ComputeFingerprint(cleanSource, cleanCategory, cleanErrorType, cleanMessage);

            // Prevent tight-loop spam for non-fatal launcher errors (game crashes and fatals always record)
            var now = DateTime.UtcNow;
            var isCritical = cleanSeverity == "fatal" || cleanSource == "game" || bypassDedup;
            if (!isCritical)
            {
                if (_recentFingerprints.TryGetValue(fp, out var lastUtc) && (now - lastUtc).TotalSeconds < 60)
                    return string.Empty;
                _recentFingerprints[fp] = now;
                if (_recentFingerprints.Count > 256)
                {
                    var cutoff = now.AddMinutes(-5);
                    foreach (var kv in _recentFingerprints)
                        if (kv.Value < cutoff) _recentFingerprints.TryRemove(kv.Key, out _);
                }
            }

            var reportId = Guid.NewGuid().ToString("N");
            var username = SafeGetUsername();
            var gameVer = SafeGetGameVersion();
            var occUtc = (occurredUtc ?? now).ToUniversalTime();

            WriteErrorLogLine(reportId, cleanSeverity, cleanSource, cleanCategory, cleanErrorType, cleanMessage, cleanDetails, username, exitCode, sessionDurationSec);

            // In offline mode the report is logged locally only — never queued or uploaded.
            if (!sendToServer || !_enabled || OfflineMode.Enabled)
                return reportId;

            string? sysInfo = null;
            if (cleanSeverity == "fatal" || cleanSource == "game" || cleanCategory is "download_error" or "launcher_update_error" or "cache_error" or "av_blocked" or "launch_error" or "manifest_error")
            {
                sysInfo = TruncateNullable(SanitizeNullable(systemInfoOverride ?? SafeGetSystemInfo()), MaxSystemInfoLen);
            }

            var dto = new ErrorReportDto
            {
                ReportId = reportId,
                Source = cleanSource,
                Severity = cleanSeverity,
                Category = cleanCategory,
                ErrorType = cleanErrorType,
                Message = cleanMessage,
                Details = cleanDetails,
                LogBundle = cleanLogs,
                SystemInfo = sysInfo,
                Fingerprint = fp,
                LauncherVersion = LauncherUpdater.CurrentVersion,
                GameVersion = string.IsNullOrWhiteSpace(gameVer) ? "not_installed" : gameVer,
                ClientUsername = username,
                DeviceId = string.IsNullOrWhiteSpace(_deviceId) ? null : _deviceId,
                ExitCode = exitCode,
                SessionDurationSec = sessionDurationSec,
                OccurredUtc = occUtc.ToString("O")
            };

            SaveToQueue(dto, occUtc);

            if (blockBrieflyOnFatal && _api is not null)
                FlushBlockingForCrash(TimeSpan.FromMilliseconds(2500));
            else
                TriggerFlush(delayNow: false);

            return reportId;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool IsTransientOfflineError(Exception ex)
    {
        if (ex is AuthenticationException) return false;
        if (ex is HttpRequestException hre)
        {
            if (hre.InnerException is AuthenticationException) return false;
            if (hre.StatusCode.HasValue)
                return false;
            return true;
        }
        if (ex is TaskCanceledException or TimeoutException)
        {
            if (ex.InnerException is AuthenticationException) return false;
            return true;
        }
        if (ex.InnerException is HttpRequestException innerHre && innerHre.StatusCode is null && innerHre.InnerException is not AuthenticationException)
            return true;
        return false;
    }

    public static string ReadTailSafe(string path, int maxChars)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (len == 0) return string.Empty;
            long seek = Math.Max(0, len - Math.Max(4096, maxChars * 2L));
            fs.Position = seek;
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = sr.ReadToEnd();
            if (seek > 0)
            {
                var nl = text.IndexOf('\n');
                if (nl >= 0 && nl + 1 < text.Length) text = text[(nl + 1)..];
            }
            return text.Length > maxChars ? text[^maxChars..] : text;
        }
        catch (Exception ex)
        {
            return $"[failed to read {Path.GetFileName(path)}: {ex.Message}]";
        }
    }

    public static string BuildLauncherLogBundle(bool includeDownloadLog = false, int errorLogChars = 16_000, int downloadLogChars = 32_000)
    {
        var sb = new StringBuilder();
        var errTail = ReadTailSafe(ErrorLogPath, errorLogChars);
        if (!string.IsNullOrWhiteSpace(errTail))
        {
            sb.AppendLine("=== launcher errors.log (tail) ===");
            sb.AppendLine(errTail.TrimEnd());
        }
        if (includeDownloadLog)
        {
            var dlTail = ReadTailSafe(DownloadTelemetryLog.LogPath, downloadLogChars);
            if (!string.IsNullOrWhiteSpace(dlTail))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine("=== download.log (tail) ===");
                sb.AppendLine(dlTail.TrimEnd());
            }
        }
        return sb.ToString();
    }

    public static string Sanitize(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var s = BearerRx.Replace(input, "Bearer [REDACTED]");
        s = SecretKvRx.Replace(s, "$1$2[REDACTED]");
        return s;
    }

    private static string? SanitizeNullable(string? input)
        => string.IsNullOrWhiteSpace(input) ? null : Sanitize(input);

    private static string FormatException(Exception ex)
    {
        var sb = new StringBuilder();
        var cur = ex;
        int depth = 0;
        while (cur != null && depth < 6)
        {
            if (depth > 0) sb.AppendLine($"--- Inner Exception #{depth} ---");
            sb.AppendLine($"{cur.GetType().FullName}: {cur.Message}");
            if (!string.IsNullOrWhiteSpace(cur.StackTrace))
                sb.AppendLine(cur.StackTrace);
            cur = cur.InnerException;
            depth++;
        }
        return sb.ToString().TrimEnd();
    }

    private static string ComputeFingerprint(string source, string category, string errorType, string message)
    {
        var norm = Regex.Replace(message, @"\b0x[0-9a-fA-F]+\b", "0xX");
        norm = Regex.Replace(norm, @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", "<guid>");
        norm = Regex.Replace(norm, @"\b\d{4,}\b", "#");
        if (norm.Length > 200) norm = norm[..200];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{source}|{category}|{errorType}|{norm.ToLowerInvariant()}"));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private void WriteErrorLogLine(
        string reportId,
        string severity,
        string source,
        string category,
        string errorType,
        string message,
        string? details,
        string? user,
        long? exitCode = null,
        double? durationSec = null)
    {
        try
        {
            lock (_logLock)
            {
                Directory.CreateDirectory(LogsDir);
                if (File.Exists(ErrorLogPath) && new FileInfo(ErrorLogPath).Length > MaxErrorLogBytes)
                {
                    var prev = Path.Combine(LogsDir, "errors.prev.log");
                    File.Move(ErrorLogPath, prev, overwrite: true);
                }

                var nowUtc = DateTime.UtcNow.ToString("O");
                var shamsi = PersianDateHelper.FormatUtcToLocalShamsi(nowUtc, includeTime: true);
                var sb = new StringBuilder();
                sb.AppendLine($"[{nowUtc}] [{shamsi}] [{severity.ToUpperInvariant()}] [{source}/{category}] id={reportId} user={user ?? "guest"} ver={LauncherUpdater.CurrentVersion} type={errorType}");
                sb.AppendLine($"  Message: {message}");
                if (exitCode.HasValue)
                    sb.AppendLine($"  ExitCode: {exitCode.Value} (0x{unchecked((uint)exitCode.Value):X8}) Duration: {durationSec ?? 0:0.0}s");
                if (!string.IsNullOrWhiteSpace(details))
                {
                    foreach (var line in details.Split('\n'))
                        sb.AppendLine("  " + line.TrimEnd('\r'));
                }
                sb.AppendLine(new string('-', 72));
                File.AppendAllText(ErrorLogPath, sb.ToString(), new UTF8Encoding(false));
            }
        }
        catch { }
    }

    private void SaveToQueue(ErrorReportDto dto, DateTime occUtc)
    {
        try
        {
            Directory.CreateDirectory(QueueDir);
            EnforceQueueLimit();
            var prefix = dto.Severity == "fatal" ? "0" : (dto.Source == "game" ? "1" : "2");
            var fileName = $"{prefix}_{occUtc:yyyyMMddHHmmssfff}_{dto.ReportId}.json";
            var finalPath = Path.Combine(QueueDir, fileName);
            var tmpPath = finalPath + ".tmp";
            var json = JsonSerializer.Serialize(dto, JsonPretty);
            File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
            File.Move(tmpPath, finalPath, overwrite: true);
        }
        catch { }
    }

    private static void EnforceQueueLimit()
    {
        try
        {
            var files = Directory.GetFiles(QueueDir, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (files.Count < MaxQueueFiles) return;
            // Drop oldest lower-priority (prefix "2_") first, then "1_", preserving fatals ("0_") whenever possible
            var toDrop = files.OrderByDescending(f => Path.GetFileName(f)[0]).ThenBy(f => f, StringComparer.Ordinal)
                .Take(files.Count - MaxQueueFiles + 1);
            foreach (var f in toDrop)
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    public void FlushBlockingForCrash(TimeSpan timeout)
    {
        if (!_enabled || _api is null) return;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            Task.Run(() => FlushOnceAsync(cts.Token, ignorePause: true)).Wait(timeout);
        }
        catch { }
    }

    private async Task BackgroundUploadLoopAsync(CancellationToken ct)
    {
        // Initial gentle delay so startup UI renders instantaneously
        try { await Task.Delay(3500, ct).ConfigureAwait(false); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_api != null && DateTime.UtcNow >= _nextAllowedUploadUtc && HasPendingFiles() && !IsUploadPaused())
                {
                    await FlushOnceAsync(ct).ConfigureAwait(false);
                }

                // Wait for either a new report signal or periodic retry poll
                var waitMs = _consecutiveFailures > 0
                    ? Math.Min(600_000, (int)(30_000 * Math.Pow(2, Math.Min(_consecutiveFailures - 1, 5))))
                    : 60_000;
                await _flushSignal.WaitAsync(waitMs, ct).ConfigureAwait(false);

                // Small debounce so rapid bursts combine into a single batch request
                if (!ct.IsCancellationRequested)
                    await Task.Delay(1200, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private static bool HasPendingFiles()
    {
        try { return Directory.Exists(QueueDir) && Directory.EnumerateFiles(QueueDir, "*.json").Any(); }
        catch { return false; }
    }

    private bool IsUploadPaused()
    {
        try { return _shouldPauseUploads?.Invoke() == true; }
        catch { return false; }
    }

    public async Task FlushOnceAsync(CancellationToken ct, bool ignorePause = false)
    {
        var api = _api;
        if (api is null || !_enabled) return;
        if (!ignorePause && IsUploadPaused()) return;
        if (!await _flushGate.WaitAsync(0, ct).ConfigureAwait(false)) return;

        try
        {
            if (!Directory.Exists(QueueDir)) return;
            var allFiles = Directory.GetFiles(QueueDir, "*.json")
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
                .ToList();
            if (allFiles.Count == 0) return;

            var batchItems = new List<(string FilePath, ErrorReportDto Dto)>(MaxBatchCount);
            long approxBytes = 0;

            foreach (var file in allFiles)
            {
                if (batchItems.Count >= MaxBatchCount) break;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 2_000_000) { try { File.Delete(file); } catch { } continue; }
                    if (batchItems.Count > 0 && approxBytes + info.Length > MaxBatchApproxBytes) break;

                    var json = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
                    var dto = JsonSerializer.Deserialize<ErrorReportDto>(json);
                    if (dto is null || string.IsNullOrWhiteSpace(dto.Message))
                    {
                        try { File.Delete(file); } catch { }
                        continue;
                    }
                    batchItems.Add((file, dto));
                    approxBytes += info.Length;
                }
                catch
                {
                    // Corrupted queue file — discard so it never blocks healthy reports
                    try { File.Delete(file); } catch { }
                }
            }

            if (batchItems.Count == 0) return;

            var (ok, statusCode, body) = await api.SendErrorReportsBatchAsync(batchItems.Select(x => x.Dto).ToList(), ct).ConfigureAwait(false);
            if (ok)
            {
                _consecutiveFailures = 0;
                _nextAllowedUploadUtc = DateTime.MinValue;
                var doneSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (body?.AcceptedIds != null) foreach (var id in body.AcceptedIds) doneSet.Add(id);
                if (body?.DuplicateIds != null) foreach (var id in body.DuplicateIds) doneSet.Add(id);

                foreach (var (fp, dto) in batchItems)
                {
                    // If server returned ok=true with empty arrays, delete all sent items; otherwise delete confirmed IDs
                    if (doneSet.Count == 0 || doneSet.Contains(dto.ReportId))
                    {
                        try { File.Delete(fp); } catch { }
                    }
                }

                // If more files remain in the queue, signal immediate continuation
                if (HasPendingFiles())
                    TriggerFlush(delayNow: false);
            }
            else
            {
                var action = ClassifyBatchFailure(statusCode, batchItems.Count);
                if (action == TelemetryBatchFailureAction.DropSingle)
                {
                    // Single malformed report rejected with HTTP 400 — drop it instead of retrying forever.
                    try { File.Delete(batchItems[0].FilePath); } catch { }
                    _consecutiveFailures = 0;
                    _nextAllowedUploadUtc = DateTime.MinValue;
                    if (HasPendingFiles())
                        TriggerFlush(delayNow: false);
                }
                else if (action == TelemetryBatchFailureAction.IsolateBatch)
                {
                    // Isolate any single malformed report so valid ones still go through
                    foreach (var (fp, dto) in batchItems)
                    {
                        try
                        {
                            var (singleOk, singleCode, _) = await api.SendErrorReportsBatchAsync([dto], ct).ConfigureAwait(false);
                            if (singleOk || singleCode == 400)
                                try { File.Delete(fp); } catch { }
                        }
                        catch { break; }
                    }
                }
                else
                {
                    _consecutiveFailures++;
                    var backoffSec = Math.Min(600, 30 * (int)Math.Pow(2, Math.Min(_consecutiveFailures - 1, 5)));
                    _nextAllowedUploadUtc = DateTime.UtcNow.AddSeconds(backoffSec);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            _consecutiveFailures++;
            var backoffSec = Math.Min(600, 30 * (int)Math.Pow(2, Math.Min(_consecutiveFailures - 1, 5)));
            _nextAllowedUploadUtc = DateTime.UtcNow.AddSeconds(backoffSec);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private string? SafeGetUsername() { try { return _getUsername?.Invoke(); } catch { return null; } }
    private string SafeGetGameVersion() { try { return _getGameVersion?.Invoke() ?? "unknown"; } catch { return "unknown"; } }
    private string? SafeGetSystemInfo() { try { return _getSystemInfo?.Invoke(); } catch { return null; } }

    private static string LoadOrCreateDeviceId()
    {
        try
        {
            Directory.CreateDirectory(LocalSettingsStore.AppDataDir);
            if (File.Exists(DeviceIdPath))
            {
                var existing = File.ReadAllText(DeviceIdPath).Trim();
                if (existing.Length >= 8 && existing.Length <= 64) return existing;
            }
            var created = Guid.NewGuid().ToString("N");
            File.WriteAllText(DeviceIdPath, created, new UTF8Encoding(false));
            return created;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
    private static string? TruncateNullable(string? s, int max)
        => string.IsNullOrWhiteSpace(s) ? null : (s.Length <= max ? s : s[..max] + "\n...[truncated]");

    public void Dispose()
    {
        try { _shutdownCts.Cancel(); } catch { }
        try { _flushSignal.Dispose(); } catch { }
        try { _flushGate.Dispose(); } catch { }
        try { _shutdownCts.Dispose(); } catch { }
    }
}
