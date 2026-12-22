using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Core.Security;
using ZstdSharp;

namespace StrongholdLauncher.Services;

public sealed class DownloadProgressReport
{
    public string Phase { get; set; } = string.Empty;
    public string CurrentFile { get; set; } = string.Empty;
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public double BytesPerSecond { get; set; }
    public TimeSpan? Eta { get; set; }
    public int FilesDone { get; set; }
    public int TotalFiles { get; set; }
    public bool IsByteProgress { get; set; } = true;
    public double Percent => TotalBytes > 0 ? Math.Clamp(BytesDownloaded * 100.0 / TotalBytes, 0, 100) : 0;
}

public sealed class BlockedFileException : Exception
{
    public string FilePath { get; }
    public BlockedFileException(string filePath, string message, Exception? inner = null)
        : base(message, inner) => FilePath = filePath;
}

/// <summary>
/// High-throughput, SHA-deduplicated, resumable (HTTP Range + .part files for large objects,
/// zero-temp in-memory fast path for small objects), Zstd-compressed, SHA-256 verified downloader.
/// </summary>
public sealed class DownloadEngine
{
    private const int ErrorVirusInfected = unchecked((int)0x800700E1);
    private const int ErrorVirusDeleted = unchecked((int)0x800700E2);
    private const long SmallFileThresholdBytes = 512 * 1024; // <= 512 KB: download + decompress + hash in memory!

    private readonly ApiClient _api;
    private static readonly JsonSerializerOptions JsonCompact = new() { WriteIndented = false };
    private static readonly object StateFileLock = new();

    public DownloadEngine(ApiClient api) => _api = api;

    public static string GetStatePath(string installDir)
        => Path.Combine(installDir, ".launcher_staging", "download-state.json");

    public static DownloadResumeState? LoadResumeState(string installDir)
    {
        try
        {
            var p = GetStatePath(installDir);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<DownloadResumeState>(File.ReadAllText(p));
        }
        catch { return null; }
    }

    public async Task<List<ManifestFile>> VerifyAndGetMissingFilesAsync(
        string installDir,
        GameManifest manifest,
        IProgress<DownloadProgressReport>? progress,
        CancellationToken ct)
    {
        var missing = new ConcurrentBag<ManifestFile>();
        var preserveSet = new HashSet<string>(manifest.PreserveIfExists ?? [], StringComparer.OrdinalIgnoreCase);
        int checkedCount = 0;
        var lastTick = 0L;
        var total = manifest.Files.Count;

        await Parallel.ForEachAsync(
            manifest.Files,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (mf, token) =>
            {
                var targetPath = PathSafety.ResolveUnderRoot(installDir, mf.Path);
                var nowTicks = Environment.TickCount64;
                var prevTicks = Interlocked.Read(ref lastTick);
                var done = Interlocked.Increment(ref checkedCount);
                if (progress != null && (nowTicks - prevTicks >= 100 || done == total) &&
                    Interlocked.CompareExchange(ref lastTick, nowTicks, prevTicks) == prevTicks)
                {
                    progress.Report(new DownloadProgressReport
                    {
                        Phase = "در حال بررسی سلامت فایل‌ها...",
                        CurrentFile = mf.Path,
                        FilesDone = done,
                        TotalFiles = total,
                        BytesDownloaded = done,
                        TotalBytes = Math.Max(1, total),
                        IsByteProgress = false
                    });
                }

                if (preserveSet.Contains(mf.Path) && File.Exists(targetPath))
                    return;

                try
                {
                    if (!File.Exists(targetPath))
                    {
                        missing.Add(mf);
                        return;
                    }
                    var fi = new FileInfo(targetPath);
                    if (fi.Length != mf.Size)
                    {
                        missing.Add(mf);
                        return;
                    }
                    var hash = await Hashing.ComputeSha256Async(targetPath, token).ConfigureAwait(false);
                    if (!string.Equals(hash, mf.Sha256, StringComparison.OrdinalIgnoreCase))
                        missing.Add(mf);
                }
                catch (Exception ex) when (IsAvBlockException(ex))
                {
                    throw new BlockedFileException(targetPath, $"فایل '{mf.Path}' توسط آنتی‌ویروس یا سیستم امنیتی بلاک شده است.", ex);
                }
            }).ConfigureAwait(false);

        return missing.ToList();
    }

    public async Task DownloadAndApplyAsync(
        string gameId,
        string installDir,
        GameManifest manifest,
        List<ManifestFile> toDownload,
        int maxConcurrency,
        long bandwidthLimitBps,
        IProgress<DownloadProgressReport> progress,
        Action<string>? onAntivirusBlocked,
        CancellationToken ct)
    {
        Directory.CreateDirectory(installDir);
        var stagingDir = Path.Combine(installDir, ".launcher_staging");
        Directory.CreateDirectory(stagingDir);

        var state = new DownloadResumeState
        {
            TargetVersion = manifest.Version,
            InstallDir = installDir,
            CompletedPaths = [],
            PartialBytes = new(StringComparer.OrdinalIgnoreCase),
            UpdatedUtc = DateTime.UtcNow.ToString("O")
        };

        // Compute totals across the FULL manifest so resuming continues seamlessly from e.g. 41.0% (1.24 / 3.02 GB)
        // instead of resetting back to 0% over only the remaining delta!
        var allUniqueBytes = manifest.Files
            .GroupBy(mf => mf.Sha256.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .Sum(g => g.First().CompressedSize > 0 ? g.First().CompressedSize : g.First().Size);

        var groups = toDownload
            .GroupBy(mf => mf.Sha256.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Sha: g.Key, Representative: g.First(), Targets: g.ToList(), ObjLen: g.First().CompressedSize > 0 ? g.First().CompressedSize : g.First().Size))
            .OrderByDescending(g => g.ObjLen)
            .ToList();

        var remainingCompressed = groups.Sum(g => g.ObjLen);
        var totalCompressed = Math.Max(allUniqueBytes, remainingCompressed);
        var alreadyDoneBytes = Math.Max(0, totalCompressed - remainingCompressed);
        var totalFiles = manifest.Files.Count;
        int filesDone = Math.Max(0, totalFiles - toDownload.Count);
        long bytesDownloaded = alreadyDoneBytes;

        // Account for already-downloaded .part bytes (large files only) for accurate resume progress
        foreach (var grp in groups)
        {
            var partPath = Path.Combine(stagingDir, grp.Sha + ".zst.part");
            if (File.Exists(partPath))
            {
                var len = new FileInfo(partPath).Length;
                bytesDownloaded += Math.Min(len, grp.ObjLen);
            }
        }

        void SyncResumeMetrics()
        {
            var curBytes = Math.Min(Interlocked.Read(ref bytesDownloaded), totalCompressed);
            state.SavedDownloadedBytes = curBytes;
            state.SavedTotalBytes = totalCompressed;
            state.SavedFilesDone = Volatile.Read(ref filesDone);
            state.SavedTotalFiles = totalFiles;
            state.SavedPercent = totalCompressed > 0 ? Math.Clamp(curBytes * 100.0 / totalCompressed, 0, 100) : 0;
            state.UpdatedUtc = DateTime.UtcNow.ToString("O");
        }

        SyncResumeMetrics();
        SaveState(installDir, state);

        var ensuredDirs = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        void EnsureParentDir(string filePath)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && ensuredDirs.TryAdd(dir, 1))
                Directory.CreateDirectory(dir);
        }

        var reportLock = new object();
        var lastReportTick = Environment.TickCount64;
        var lastReportBytes = bytesDownloaded;
        var lastStateSaveTick = Environment.TickCount64;
        double emaSpeed = 0;

        void ReportProgress(string currentFile, long delta, bool force = false)
        {
            var totalNow = delta != 0 ? Interlocked.Add(ref bytesDownloaded, delta) : Interlocked.Read(ref bytesDownloaded);
            var nowTick = Environment.TickCount64;
            DownloadProgressReport? report = null;
            bool shouldSaveState = false;

            lock (reportLock)
            {
                var dtMs = nowTick - lastReportTick;
                if (force || dtMs >= 120)
                {
                    if (dtMs >= 250 || force)
                    {
                        var dtSec = Math.Max(0.1, dtMs / 1000.0);
                        var inst = Math.Max(0, totalNow - lastReportBytes) / dtSec;
                        emaSpeed = emaSpeed <= 0 ? inst : emaSpeed * 0.65 + inst * 0.35;
                        lastReportBytes = totalNow;
                        lastReportTick = nowTick;
                    }
                    var rem = Math.Max(0, totalCompressed - totalNow);
                    TimeSpan? eta = emaSpeed > 1024 ? TimeSpan.FromSeconds(rem / emaSpeed) : null;
                    report = new DownloadProgressReport
                    {
                        Phase = "در حال دانلود فایل‌های بازی...",
                        CurrentFile = currentFile,
                        BytesDownloaded = Math.Min(totalNow, totalCompressed),
                        TotalBytes = totalCompressed,
                        BytesPerSecond = emaSpeed,
                        Eta = eta,
                        FilesDone = Volatile.Read(ref filesDone),
                        TotalFiles = totalFiles
                    };
                }

                if (nowTick - lastStateSaveTick >= 3000)
                {
                    lastStateSaveTick = nowTick;
                    shouldSaveState = true;
                }
            }

            if (report != null && !ct.IsCancellationRequested) progress.Report(report);
            if (shouldSaveState && !ct.IsCancellationRequested)
            {
                SyncResumeMetrics();
                SaveState(installDir, state);
            }
        }

        // Push initial resumed progress immediately before workers start transferring
        ReportProgress(groups.FirstOrDefault().Representative?.Path ?? string.Empty, 0, force: true);

        // Clamp concurrency cleanly (1..16); default 8 saturates HTTP/1.1 keep-alive without thrashing
        var workers = Math.Clamp(maxConcurrency, 1, 16);

        try
        {
            await Parallel.ForEachAsync(
                groups,
                new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
                async (grp, token) =>
                {
                    var rep = grp.Representative;
                    var primaryTarget = PathSafety.ResolveUnderRoot(installDir, rep.Path);
                    EnsureParentDir(primaryTarget);

                    if (!PathSafety.IsSafeSha256Hex(grp.Sha))
                        throw new InvalidOperationException($"هش نامعتبر در مانیفست برای '{rep.Path}'.");

                    bool useSmallFastPath = grp.ObjLen > 0 && grp.ObjLen <= SmallFileThresholdBytes && bandwidthLimitBps <= 0;
                    if (useSmallFastPath)
                    {
                        await DownloadSmallGroupInMemoryAsync(gameId, grp.Sha, rep, grp.Targets, installDir, EnsureParentDir, ReportProgress, onAntivirusBlocked, token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var partPath = Path.Combine(stagingDir, grp.Sha + ".zst.part");
                        await DownloadObjectWithResumeAsync(
                            gameId, rep, partPath, grp.ObjLen, bandwidthLimitBps,
                            d => ReportProgress(rep.Path, d),
                            token).ConfigureAwait(false);

                        try
                        {
                            if (string.Equals(rep.Compression, "zstd", StringComparison.OrdinalIgnoreCase))
                                await DecompressFileBufferedAsync(partPath, primaryTarget, token).ConfigureAwait(false);
                            else
                                File.Move(partPath, primaryTarget, overwrite: true);

                            if (!File.Exists(primaryTarget))
                            {
                                onAntivirusBlocked?.Invoke(rep.Path);
                                throw new BlockedFileException(primaryTarget, $"فایل '{rep.Path}' بلافاصله بعد از استخراج ناپدید شد (احتمالاً توسط آنتی‌ویروس حذف شده).");
                            }

                            var actualHash = await Hashing.ComputeSha256Async(primaryTarget, token).ConfigureAwait(false);
                            if (!string.Equals(actualHash, grp.Sha, StringComparison.OrdinalIgnoreCase))
                            {
                                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                                throw new IOException($"عدم تطابق هش SHA-256 پس از استخراج فایل '{rep.Path}'.");
                            }

                            // Replicate locally to any other manifest path sharing this exact SHA-256
                            for (int i = 1; i < grp.Targets.Count; i++)
                            {
                                var dupPath = PathSafety.ResolveUnderRoot(installDir, grp.Targets[i].Path);
                                EnsureParentDir(dupPath);
                                File.Copy(primaryTarget, dupPath, overwrite: true);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (IsAvBlockException(ex))
                        {
                            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                            onAntivirusBlocked?.Invoke(rep.Path);
                            throw new BlockedFileException(primaryTarget, $"دسترسی به فایل '{rep.Path}' توسط آنتی‌ویروس یا سیستم امنیتی بلاک شد.", ex);
                        }
                        catch
                        {
                            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                            throw;
                        }

                        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                    }

                    Interlocked.Add(ref filesDone, grp.Targets.Count);
                    ReportProgress(rep.Path, 0);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SyncResumeMetrics();
            SaveState(installDir, state);
            throw;
        }
        catch
        {
            SyncResumeMetrics();
            SaveState(installDir, state);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw;
        }

        // Delete obsolete files listed in manifest
        var preserveSet = new HashSet<string>(manifest.PreserveIfExists ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var del in manifest.DeletedFiles ?? [])
        {
            if (preserveSet.Contains(del)) continue;
            try
            {
                var p = PathSafety.ResolveUnderRoot(installDir, del);
                if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }

        // Clean staging dir (including any orphaned .zst.part files from older aborted runs) on full success
        try
        {
            var sp = GetStatePath(installDir);
            if (File.Exists(sp)) File.Delete(sp);
            if (Directory.Exists(stagingDir))
            {
                foreach (var orphan in Directory.GetFiles(stagingDir, "*.zst.part"))
                    try { File.Delete(orphan); } catch { }
                if (!Directory.EnumerateFileSystemEntries(stagingDir).Any())
                    Directory.Delete(stagingDir);
            }
        }
        catch { }

        progress.Report(new DownloadProgressReport
        {
            Phase = "دانلود و تأیید سلامت با موفقیت تکمیل شد.",
            BytesDownloaded = totalCompressed,
            TotalBytes = totalCompressed,
            FilesDone = totalFiles,
            TotalFiles = totalFiles
        });
    }

    private async Task DownloadSmallGroupInMemoryAsync(
        string gameId,
        string sha,
        ManifestFile rep,
        List<ManifestFile> targets,
        string installDir,
        Action<string> ensureParentDir,
        Action<string, long, bool> report,
        Action<string>? onAntivirusBlocked,
        CancellationToken ct)
    {
        var url = _api.BuildObjectUrl(gameId, rep.ObjectPath);
        const int maxRetries = 4;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await _api.Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var compBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

                byte[] rawBytes;
                if (string.Equals(rep.Compression, "zstd", StringComparison.OrdinalIgnoreCase))
                {
                    using var msIn = new MemoryStream(compBytes, writable: false);
                    using var zstd = new DecompressionStream(msIn);
                    using var msOut = new MemoryStream((int)Math.Min(Math.Max(rep.Size, 1024), 4 * 1024 * 1024));
                    await zstd.CopyToAsync(msOut, ct).ConfigureAwait(false);
                    rawBytes = msOut.ToArray();
                }
                else
                {
                    rawBytes = compBytes;
                }

                var actualHash = Convert.ToHexString(SHA256.HashData(rawBytes));
                if (!string.Equals(actualHash, sha, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"عدم تطابق هش SHA-256 برای فایل '{rep.Path}'.");

                foreach (var t in targets)
                {
                    var dst = PathSafety.ResolveUnderRoot(installDir, t.Path);
                    ensureParentDir(dst);
                    await File.WriteAllBytesAsync(dst, rawBytes, ct).ConfigureAwait(false);
                }

                report(rep.Path, compBytes.LongLength, false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsAvBlockException(ex))
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                onAntivirusBlocked?.Invoke(rep.Path);
                throw new BlockedFileException(PathSafety.ResolveUnderRoot(installDir, rep.Path), $"آنتی‌ویروس اجازه ذخیره فایل '{rep.Path}' را نداد.", ex);
            }
            catch when (attempt < maxRetries)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct).ConfigureAwait(false);
            }
        }
        throw new IOException($"دانلود فایل '{rep.Path}' پس از {maxRetries} تلاش ناموفق بود.");
    }

    private static async Task DecompressFileBufferedAsync(string compressedPath, string destPath, CancellationToken ct)
    {
        var tmp = destPath + ".extract.tmp";
        try
        {
            await using (var src = new FileStream(compressedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            await using (var zstd = new DecompressionStream(src))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                await zstd.CopyToAsync(dst, 128 * 1024, ct).ConfigureAwait(false);
            }
            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private async Task DownloadObjectWithResumeAsync(
        string gameId,
        ManifestFile mf,
        string partPath,
        long expectedLen,
        long bandwidthLimitBps,
        Action<long> onBytes,
        CancellationToken ct)
    {
        var url = _api.BuildObjectUrl(gameId, mf.ObjectPath);
        const int maxRetries = 4;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                if (existing > expectedLen)
                {
                    File.Delete(partPath);
                    existing = 0;
                }
                if (existing == expectedLen && expectedLen > 0)
                    return;

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (existing > 0)
                    req.Headers.Range = new RangeHeaderValue(existing, null);

                using var resp = await _api.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    return;
                resp.EnsureSuccessStatusCode();

                bool append = existing > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
                if (!append && existing > 0)
                {
                    onBytes(-existing);
                    existing = 0;
                }

                await using var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(partPath, append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.Read, 128 * 1024, useAsync: true);

                var buf = new byte[128 * 1024];
                int read;
                var rateTimer = DateTime.UtcNow;
                long windowBytes = 0;
                while ((read = await net.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    onBytes(read);

                    if (bandwidthLimitBps > 0)
                    {
                        windowBytes += read;
                        var expectedSec = (double)windowBytes / bandwidthLimitBps;
                        var actualSec = (DateTime.UtcNow - rateTimer).TotalSeconds;
                        if (expectedSec > actualSec)
                            await Task.Delay(TimeSpan.FromSeconds(expectedSec - actualSec), ct).ConfigureAwait(false);
                        if (actualSec > 1.0) { rateTimer = DateTime.UtcNow; windowBytes = 0; }
                    }
                }
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsAvBlockException(ex))
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                throw new BlockedFileException(partPath, $"آنتی‌ویروس اجازه ذخیره فایل موقت '{mf.Path}' را نداد.", ex);
            }
            catch when (attempt < maxRetries)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct).ConfigureAwait(false);
            }
        }
        throw new IOException($"دانلود فایل '{mf.Path}' پس از {maxRetries} تلاش ناموفق بود.");
    }

    private static void SaveState(string installDir, DownloadResumeState state)
    {
        lock (StateFileLock)
        {
            try
            {
                var p = GetStatePath(installDir);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                var tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonCompact));
                File.Move(tmp, p, overwrite: true);
            }
            catch { }
        }
    }

    public static bool IsAvBlockException(Exception ex)
    {
        if (ex is BlockedFileException or UnauthorizedAccessException) return true;
        if (ex is IOException io && (io.HResult == ErrorVirusInfected || io.HResult == ErrorVirusDeleted))
            return true;
        var msg = ex.Message;
        return msg.Contains("virus", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("unwanted software", StringComparison.OrdinalIgnoreCase);
    }
}
