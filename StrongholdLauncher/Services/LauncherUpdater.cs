using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using StrongholdLauncher.Core.Security;

namespace StrongholdLauncher.Services;

public sealed record LauncherUpdateInfo(string LatestVersion, List<string> ReleaseNotes, bool HasUpdate, bool IsMandatory = false);

public sealed record LauncherUpdateProgress(
    string StageText,
    long BytesDownloaded,
    long? TotalBytes,
    double BytesPerSecond,
    double Percent,
    bool IsIndeterminate);

/// <summary>
/// Connects directly to H:\Projects\AppUpdaterApi for self-updating the launcher itself.
/// </summary>
public sealed class LauncherUpdater
{
    private const string ProjectName = "strongholdlauncher";
    private const string CoreItemName = "Launcher Core";
    private readonly ApiClient _api;

    public LauncherUpdater(ApiClient api) => _api = api;

    public static string CurrentVersion
        => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public async Task<LauncherUpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            var payload = new { CurrentVersions = new Dictionary<string, string> { [CoreItemName] = CurrentVersion } };
            using var resp = await _api.Http.PostAsJsonAsync($"{_api.BaseUrl}/api/updates/{ProjectName}/check", payload, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode >= 500)
                    TelemetryService.Instance.ReportEvent("updater", "warning", "update_check_http_error", $"HTTP_{(int)resp.StatusCode}", $"Launcher update check returned HTTP {(int)resp.StatusCode}");
                return null;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("core", out var core)) return null;
            var latest = core.GetProperty("latestVersion").GetString() ?? CurrentVersion;
            var notes = new List<string>();
            if (core.TryGetProperty("releaseNotes", out var rn) && rn.ValueKind == JsonValueKind.Array)
                foreach (var n in rn.EnumerateArray())
                    if (n.GetString() is string s) notes.Add(s);
            bool hasUpd = Version.TryParse(latest, out var lv) && Version.TryParse(CurrentVersion, out var cv) && lv > cv;
            bool isMandatory = core.TryGetProperty("isMandatory", out var im) && im.ValueKind == JsonValueKind.True;
            if (!isMandatory && core.TryGetProperty("minSupportedVersion", out var mv) && mv.ValueKind == JsonValueKind.String &&
                Version.TryParse(mv.GetString(), out var minVer) && Version.TryParse(CurrentVersion, out var curVer) && curVer < minVer)
            {
                isMandatory = true;
            }
            return new LauncherUpdateInfo(latest, notes, hasUpd, hasUpd && isMandatory);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "updater", "update_check_error", "warning", "Launcher update check failed", skipIfTransientOffline: true);
            return null;
        }
    }

    public async Task<bool> DownloadAndApplyAsync(IProgress<LauncherUpdateProgress>? progress = null, CancellationToken ct = default)
    {
        progress?.Report(new LauncherUpdateProgress("در حال بررسی فایل‌های فعلی لانچر...", 0, null, 0, 0, true));

        var appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(appDir, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            if (ext.Equals(".log", StringComparison.OrdinalIgnoreCase) || ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            var rel = Path.GetRelativePath(appDir, file);
            hashes[rel] = await Hashing.ComputeSha256Async(file, ct).ConfigureAwait(false);
        }

        progress?.Report(new LauncherUpdateProgress("در حال دریافت اطلاعات و حجم آپدیت از سرور...", 0, null, 0, 0, true));

        var req = new { ItemName = CoreItemName, CurrentVersion, FileHashes = hashes };
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_api.BaseUrl}/api/updates/{ProjectName}/download-diff")
        {
            Content = JsonContent.Create(req)
        };
        using var resp = await _api.Http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NoContent) return false;
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength;
        if (totalBytes is <= 0) totalBytes = null;

        var stage = Path.Combine(LocalSettingsStore.AppDataDir, "self_update");
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);
        var zipPath = Path.Combine(stage, "patch.zip");

        progress?.Report(new LauncherUpdateProgress("در حال دانلود آپدیت لانچر...", 0, totalBytes, 0, 0, totalBytes is null));

        var sw = Stopwatch.StartNew();
        long downloaded = 0;
        long lastReportMs = -100;
        long lastBytesSample = 0;
        long lastTimeSampleMs = 0;
        double smoothSpeed = 0;

        await using (var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var fs = File.Create(zipPath))
        {
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await net.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;
                await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                downloaded += read;

                var nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 80)
                {
                    var dtMs = Math.Max(1, nowMs - lastTimeSampleMs);
                    var instSpeed = (downloaded - lastBytesSample) * 1000.0 / dtMs;
                    smoothSpeed = smoothSpeed <= 0 ? instSpeed : (smoothSpeed * 0.65 + instSpeed * 0.35);
                    lastBytesSample = downloaded;
                    lastTimeSampleMs = nowMs;
                    lastReportMs = nowMs;

                    var pct = totalBytes.HasValue
                        ? Math.Clamp(downloaded * 100.0 / totalBytes.Value, 0, 100)
                        : 0;
                    progress?.Report(new LauncherUpdateProgress("در حال دانلود آپدیت لانچر...", downloaded, totalBytes, smoothSpeed, pct, !totalBytes.HasValue));
                }
            }
        }

        var finalTotal = totalBytes ?? downloaded;
        var avgSpeed = sw.Elapsed.TotalSeconds > 0.05 ? downloaded / sw.Elapsed.TotalSeconds : smoothSpeed;
        progress?.Report(new LauncherUpdateProgress("در حال استخراج و آماده‌سازی نصب...", downloaded, finalTotal, avgSpeed, 100, false));

        var extractDir = Path.Combine(stage, "files");
        Directory.CreateDirectory(extractDir);
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var dest = PathSafety.ResolveUnderRoot(extractDir, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }

        // Detached helper waits for launcher PID to exit, swaps files safely, then restarts the launcher.
        var exePath = Environment.ProcessPath ?? Path.Combine(appDir, "StrongholdLegendsLauncher.exe");
        var pid = Environment.ProcessId;
        var cmdPath = Path.Combine(stage, "apply_update.cmd");
        var script = $"""
            @echo off
            chcp 65001 >NUL
            setlocal
            :waitloop
            tasklist /FI "PID eq {pid}" 2>NUL | find /I "{pid}" >NUL
            if not errorlevel 1 (
              ping -n 2 127.0.0.1 >NUL
              goto waitloop
            )
            xcopy /E /Y /I "{extractDir}\*" "{appDir}\" >NUL
            if errorlevel 1 exit /b 1
            start "" "{exePath}"
            exit /b 0
            """;
        File.WriteAllText(cmdPath, script, new System.Text.UTF8Encoding(false));
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{cmdPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        return true;
    }
}
