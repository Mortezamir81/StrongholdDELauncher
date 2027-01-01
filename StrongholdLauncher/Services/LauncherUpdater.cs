using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
    private const int HashCacheSchemaVersion = 1;
    private const int MaxCandidateScanDepth = 3;
    private const long MaxCandidateFileBytes = 64L * 1024 * 1024;
    private static readonly HashSet<string> AllowedLauncherExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".json", ".config", ".xml"
    };
    private static readonly HashSet<string> ExcludedLauncherFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings.json", "unins000.exe", "launcher_hash_cache.json"
    };
    private static readonly HashSet<string> ExcludedSubdirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "self_update", "logs", "data", "downloads", "benchmarks", "desync_reports",
        "replays", "uicache", "uicache_nat", "modelcache", "shadercache", "meshes",
        "terrain", "interface", "maps", "materials", "fx", "particles", "castles",
        "crests", "extras", "help", "resources", "shaders", "explosions", "i18n",
        "_remaster", "_remaster_cache", "_remaster_tools", "_backup_original",
        "_hud_remaster_lab", "_upscayl_bridge", "node_modules", ".git"
    };
    private static readonly HashSet<string> KnownGameRootBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "StrongholdLegends.exe", "FFLauncher.exe", "d3d9.dll", "dragonfly.dll",
        "dxrenderer.dll", "granny2.dll", "steam_api.dll", "binkw32.dll", "Mss32.dll",
        "freetype6.dll", "GDPFile.dll", "IMorphFile.dll", "LauncherSteamLib.dll",
        "LifeStudioHeadAPI.dll", "milessound.dll", "TextureMixer.dll", "TriangLib.dll",
        "unicows.dll", "UVPupil.dll", "zlib1.dll", "stlport.5.2.dll", "stlport_vc7150.dll",
        "icudt30.dll", "icudt54.dll", "icuin30.dll", "icuin54.dll", "icuuc30.dll", "icuuc54.dll",
        "ffonlinelib.dll", "shfolder.dll"
    };

    internal sealed class LauncherHashCacheEntry
    {
        public long Size { get; set; }
        public long MtimeTicks { get; set; }
        public string Sha256 { get; set; } = string.Empty;
    }

    internal sealed class LauncherHashCacheFile
    {
        public int Version { get; set; } = HashCacheSchemaVersion;
        public string AppDir { get; set; } = string.Empty;
        public Dictionary<string, LauncherHashCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed record LauncherHashStats(
        int TotalFiles,
        int CacheHits,
        int HashedFiles,
        long HashedBytes,
        int SkippedFiles,
        long ElapsedMs);

    private readonly ApiClient _api;

    public LauncherUpdater(ApiClient api) => _api = api;

    public static string CurrentVersion
        => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    // LNCH-01: Reject insecure HTTP update URLs outside explicit localhost debug mode.
    internal static void EnsureSecureUpdateUrl(string url, bool allowInsecureLocalhost)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"Invalid update URL: {url}");
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return;
        if (allowInsecureLocalhost && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        throw new InvalidOperationException($"Insecure update URL blocked (HTTPS required): {uri.Scheme}://{uri.Host}");
    }

    internal static void ValidateDownloadedSize(long downloaded, long? expectedContentLength)
    {
        if (expectedContentLength.HasValue && downloaded != expectedContentLength.Value)
            throw new IOException($"Downloaded launcher update is incomplete ({downloaded}/{expectedContentLength.Value} bytes).");
        if (downloaded <= 0)
            throw new IOException("Downloaded launcher update package is empty.");
    }

    // LNCH-01: Hook to verify extracted self-update files against an Ed25519-signed SHA-256 manifest
    // when provided by the server (e.g. X-Update-Manifest / X-Update-Signature headers).
    internal static void VerifyExtractedFilesIfSigned(
        string extractDir,
        byte[]? manifestJsonBytes,
        string? signatureBase64,
        string publicKeyBase64)
    {
        if (manifestJsonBytes == null || string.IsNullOrWhiteSpace(signatureBase64))
            return;
        if (!ManifestSigner.VerifyUtf8(System.Text.Encoding.UTF8.GetString(manifestJsonBytes), signatureBase64, publicKeyBase64))
            throw new InvalidDataException("Launcher update manifest Ed25519 signature verification failed.");
        using var doc = JsonDocument.Parse(manifestJsonBytes);
        if (!doc.RootElement.TryGetProperty("files", out var filesEl) || filesEl.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Signed launcher update manifest is missing 'files' map.");
        foreach (var file in Directory.GetFiles(extractDir, "*.*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(extractDir, file).Replace('\\', '/');
            if (!filesEl.TryGetProperty(rel, out var expEl) || expEl.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Unsigned file '{rel}' found in launcher update package.");
            var expected = expEl.GetString() ?? string.Empty;
            var actual = Hashing.ComputeSha256Async(file).GetAwaiter().GetResult();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 mismatch for launcher update file '{rel}'.");
        }
    }

    // LNCH-02: Resilient apply_update.cmd with backup, retries (Defender locks), rollback on failure, and cleanup on success.
    internal static string BuildApplyUpdateScript(
        int pid,
        string extractDir,
        string appDir,
        string exePath,
        string stageDir,
        int maxRetries = 5,
        bool relaunch = true)
    {
        int retries = Math.Max(1, maxRetries);
        string relaunchLine = relaunch ? $"start \"\" \"{exePath}\"" : "rem relaunch disabled";
        return $"""
            @echo off
            chcp 65001 >NUL
            setlocal EnableExtensions EnableDelayedExpansion
            set "EXTRACT={extractDir}"
            set "APP={appDir}"
            set "STAGE={stageDir}"
            set "BACKUP=%STAGE%\backup"
            set /a WAITCOUNT=0
            :waitloop
            if %WAITCOUNT% GEQ 60 goto dobackup
            tasklist /FI "PID eq {pid}" 2>NUL | find /I "{pid}" >NUL
            if not errorlevel 1 (
              set /a WAITCOUNT+=1
              ping -n 2 127.0.0.1 >NUL
              goto waitloop
            )
            :dobackup
            if exist "%BACKUP%" rd /s /q "%BACKUP%" >NUL 2>&1
            mkdir "%BACKUP%" >NUL 2>&1
            for /r "%EXTRACT%" %%F in (*) do call :bkone "%%F"
            set /a TRY=0
            :copyloop
            set /a TRY+=1
            xcopy /E /Y /I "%EXTRACT%\*" "%APP%\" >NUL 2>&1
            if not errorlevel 1 goto copyok
            if %TRY% LSS {retries} (
              ping -n 3 127.0.0.1 >NUL
              goto copyloop
            )
            echo [ERR] Failed applying launcher update after {retries} attempts. Rolling back... >> "%STAGE%\update_error.log"
            if exist "%BACKUP%" xcopy /E /Y /I "%BACKUP%\*" "%APP%\" >NUL 2>&1
            {relaunchLine}
            exit /b 1
            :copyok
            if exist "%EXTRACT%" rd /s /q "%EXTRACT%" >NUL 2>&1
            if exist "%BACKUP%" rd /s /q "%BACKUP%" >NUL 2>&1
            if exist "%STAGE%\patch.zip" del /f /q "%STAGE%\patch.zip" >NUL 2>&1
            {relaunchLine}
            exit /b 0
            :bkone
            set "SRC=%~1"
            set "REL=!SRC:%EXTRACT%\=!"
            if exist "%APP%\!REL!" (
              for %%D in ("%BACKUP%\!REL!") do if not exist "%%~dpD" mkdir "%%~dpD" >NUL 2>&1
              copy /y "%APP%\!REL!" "%BACKUP%\!REL!" >NUL 2>&1
            )
            exit /b 0
            """;
    }

    public async Task<LauncherUpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return null; // fully offline: never contact the update server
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

    internal static List<(string FullPath, string RelativePath, long Size, long MtimeTicks)> EnumerateLauncherCandidateFiles(string appDir)
    {
        var results = new List<(string FullPath, string RelativePath, long Size, long MtimeTicks)>(260);
        if (string.IsNullOrWhiteSpace(appDir) || !Directory.Exists(appDir))
            return results;

        var normRoot = Path.GetFullPath(appDir).TrimEnd('\\', '/');
        bool appDirIsGameDir = File.Exists(Path.Combine(normRoot, "StrongholdLegends.exe"));

        void Walk(string dir, int depth)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { return; }

            foreach (var file in files)
            {
                try
                {
                    var name = Path.GetFileName(file);
                    if (ExcludedLauncherFiles.Contains(name)) continue;
                    if (appDirIsGameDir && KnownGameRootBinaries.Contains(name)) continue;

                    var ext = Path.GetExtension(name);
                    if (!AllowedLauncherExtensions.Contains(ext)) continue;

                    var fi = new FileInfo(file);
                    if (!fi.Exists || fi.Length < 0 || fi.Length > MaxCandidateFileBytes) continue;

                    var rel = Path.GetRelativePath(normRoot, file);
                    results.Add((file, rel, fi.Length, fi.LastWriteTimeUtc.Ticks));
                }
                catch { }
            }

            // Never recurse into game folders if the launcher was dropped directly inside a game directory.
            if (appDirIsGameDir || depth >= MaxCandidateScanDepth)
                return;

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); }
            catch { return; }

            foreach (var sub in subDirs)
            {
                try
                {
                    var subName = Path.GetFileName(sub);
                    if (ExcludedSubdirectories.Contains(subName)) continue;
                    if (File.Exists(Path.Combine(sub, "StrongholdLegends.exe")) ||
                        File.Exists(Path.Combine(sub, "unins000.dat")))
                        continue;
                    Walk(sub, depth + 1);
                }
                catch { }
            }
        }

        Walk(normRoot, 0);
        return results;
    }

    internal static bool ShouldAlwaysRehash(string relativePath)
    {
        var name = Path.GetFileName(relativePath);
        return name.StartsWith("StrongholdLegendsLauncher", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("StrongholdLauncher", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ComputeSha256Shared(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 256 * 1024);
        using var sha = SHA256.Create();
        var digest = sha.ComputeHash(fs);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    internal static async Task<(Dictionary<string, string> Hashes, LauncherHashStats Stats)> ComputeLauncherFileHashesAsync(
        string appDir,
        IProgress<LauncherUpdateProgress>? progress = null,
        CancellationToken ct = default,
        string? cachePathOverride = null)
    {
        var sw = Stopwatch.StartNew();
        var normRoot = Path.GetFullPath(appDir).TrimEnd('\\', '/');
        var cachePath = cachePathOverride ?? Path.Combine(LocalSettingsStore.AppDataDir, "launcher_hash_cache.json");

        progress?.Report(new LauncherUpdateProgress("در حال بررسی فایل‌های فعلی لانچر...", 0, null, 0, 0, true));

        var candidates = EnumerateLauncherCandidateFiles(normRoot);
        int total = candidates.Count;

        var cachedEntries = new Dictionary<string, LauncherHashCacheEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(cachePath))
            {
                var cache = JsonSerializer.Deserialize<LauncherHashCacheFile>(await File.ReadAllTextAsync(cachePath, ct).ConfigureAwait(false));
                if (cache != null &&
                    cache.Version == HashCacheSchemaVersion &&
                    string.Equals(cache.AppDir, normRoot, StringComparison.OrdinalIgnoreCase) &&
                    cache.Entries != null)
                {
                    cachedEntries = new Dictionary<string, LauncherHashCacheEntry>(cache.Entries, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch { }

        var hashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nextCache = new ConcurrentDictionary<string, LauncherHashCacheEntry>(StringComparer.OrdinalIgnoreCase);
        var toHash = new List<(string FullPath, string RelativePath, long Size, long MtimeTicks)>();
        int cacheHits = 0;
        bool cacheDirty = false;

        foreach (var item in candidates)
        {
            if (!ShouldAlwaysRehash(item.RelativePath) &&
                cachedEntries.TryGetValue(item.RelativePath, out var ce) &&
                ce.Size == item.Size &&
                ce.MtimeTicks == item.MtimeTicks &&
                ce.Sha256.Length == 64)
            {
                hashes[item.RelativePath] = ce.Sha256;
                nextCache[item.RelativePath] = ce;
                cacheHits++;
            }
            else
            {
                toHash.Add(item);
                cacheDirty = true;
            }
        }

        if (nextCache.Count + toHash.Count != cachedEntries.Count)
            cacheDirty = true;

        int done = cacheHits;
        int hashedFiles = 0;
        int skippedFiles = 0;
        long hashedBytes = 0;
        long lastReportMs = -200;

        if (total > 0)
        {
            progress?.Report(new LauncherUpdateProgress(
                $"در حال بررسی فایل‌های فعلی لانچر... ({done}/{total})",
                0, null, 0, Math.Clamp(done * 100.0 / total, 0, 100), false));
        }

        if (toHash.Count > 0)
        {
            var dop = Math.Clamp(Environment.ProcessorCount, 2, 4);
            var reportLock = new object();
            await Parallel.ForEachAsync(toHash, new ParallelOptions
            {
                MaxDegreeOfParallelism = dop,
                CancellationToken = ct
            }, (item, _) =>
            {
                try
                {
                    var sha = ComputeSha256Shared(item.FullPath);
                    hashes[item.RelativePath] = sha;
                    nextCache[item.RelativePath] = new LauncherHashCacheEntry
                    {
                        Size = item.Size,
                        MtimeTicks = item.MtimeTicks,
                        Sha256 = sha
                    };
                    Interlocked.Increment(ref hashedFiles);
                    Interlocked.Add(ref hashedBytes, item.Size);
                }
                catch
                {
                    Interlocked.Increment(ref skippedFiles);
                }

                var curDone = Interlocked.Increment(ref done);
                var nowMs = sw.ElapsedMilliseconds;
                bool shouldReport = curDone == total;
                if (!shouldReport)
                {
                    lock (reportLock)
                    {
                        if (nowMs - lastReportMs >= 100)
                        {
                            lastReportMs = nowMs;
                            shouldReport = true;
                        }
                    }
                }
                if (shouldReport && total > 0)
                {
                    progress?.Report(new LauncherUpdateProgress(
                        $"در حال بررسی فایل‌های فعلی لانچر... ({curDone}/{total})",
                        0, null, 0, Math.Clamp(curDone * 100.0 / total, 0, 100), false));
                }
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        }

        if (cacheDirty && nextCache.Count > 0)
        {
            try
            {
                var dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var cacheObj = new LauncherHashCacheFile
                {
                    Version = HashCacheSchemaVersion,
                    AppDir = normRoot,
                    Entries = new Dictionary<string, LauncherHashCacheEntry>(nextCache, StringComparer.OrdinalIgnoreCase)
                };
                var tmp = cachePath + ".tmp";
                await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(cacheObj), new UTF8Encoding(false), ct).ConfigureAwait(false);
                File.Move(tmp, cachePath, overwrite: true);
            }
            catch { }
        }

        sw.Stop();
        var stats = new LauncherHashStats(total, cacheHits, hashedFiles, hashedBytes, skippedFiles, sw.ElapsedMilliseconds);
        return (new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase), stats);
    }

    public async Task<bool> DownloadAndApplyAsync(IProgress<LauncherUpdateProgress>? progress = null, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return false; // fully offline: never contact the update server

        var appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        var (hashes, hashStats) = await ComputeLauncherFileHashesAsync(appDir, progress, ct).ConfigureAwait(false);

        TelemetryService.Instance.LogLocalOnly(
            hashStats.ElapsedMs > 15_000 ? "warning" : "info",
            "updater",
            "launcher_hash_scan",
            $"Scanned {hashStats.TotalFiles} launcher files in {hashStats.ElapsedMs}ms (hits={hashStats.CacheHits}, hashed={hashStats.HashedFiles}, mb={hashStats.HashedBytes / (1024.0 * 1024.0):F1}, skipped={hashStats.SkippedFiles})");
        if (hashStats.ElapsedMs > 15_000)
        {
            TelemetryService.Instance.ReportEvent(
                "updater", "warning", "launcher_hash_slow", "SLOW_HASH_SCAN",
                $"Launcher update hash scan took {hashStats.ElapsedMs}ms ({hashStats.TotalFiles} files, {hashStats.HashedFiles} hashed, {hashStats.HashedBytes / (1024.0 * 1024.0):F1} MB, hits={hashStats.CacheHits})");
        }

        progress?.Report(new LauncherUpdateProgress("در حال دریافت اطلاعات و حجم آپدیت از سرور...", 0, null, 0, 0, true));

#if DEBUG
        const bool allowLocalHttp = true;
#else
        const bool allowLocalHttp = false;
#endif
        var updateUrl = $"{_api.BaseUrl}/api/updates/{ProjectName}/download-diff";
        EnsureSecureUpdateUrl(updateUrl, allowLocalHttp);

        var serverSw = Stopwatch.StartNew();
        var req = new { ItemName = CoreItemName, CurrentVersion, FileHashes = hashes };
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, updateUrl)
        {
            Content = JsonContent.Create(req)
        };
        using var resp = await _api.Http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        TelemetryService.Instance.LogLocalOnly("info", "updater", "launcher_diff_response",
            $"download-diff responded HTTP {(int)resp.StatusCode} in {serverSw.ElapsedMilliseconds}ms (len={resp.Content.Headers.ContentLength?.ToString() ?? "?"})");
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

        ValidateDownloadedSize(downloaded, totalBytes);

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

        // Verify optional Ed25519-signed file manifest headers when served by backend
        byte[]? manifestBytes = null;
        string? sigB64 = null;
        if (resp.Headers.TryGetValues("X-Update-Manifest", out var mVals) &&
            resp.Headers.TryGetValues("X-Update-Signature", out var sVals))
        {
            var mB64 = mVals.FirstOrDefault();
            sigB64 = sVals.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(mB64))
                manifestBytes = Convert.FromBase64String(mB64);
        }
        VerifyExtractedFilesIfSigned(extractDir, manifestBytes, sigB64, ApiClient.EmbeddedManifestPublicKey);

        // Detached helper waits for launcher PID to exit, backs up, retries swap on locks, rolls back on failure, then restarts.
        var exePath = Environment.ProcessPath ?? Path.Combine(appDir, "StrongholdLegendsLauncher.exe");
        var pid = Environment.ProcessId;
        var cmdPath = Path.Combine(stage, "apply_update.cmd");
        var script = BuildApplyUpdateScript(pid, extractDir, appDir, exePath, stage);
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
