using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using StrongholdLauncher.Core.Compression;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Core.Security;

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
    public double Percent => TotalBytes > 0 ? Math.Clamp(BytesDownloaded * 100.0 / TotalBytes, 0, 100) : 0;
}

public sealed class BlockedFileException : Exception
{
    public string FilePath { get; }
    public BlockedFileException(string filePath, string message, Exception? inner = null)
        : base(message, inner) => FilePath = filePath;
}

/// <summary>
/// Parallel, resumable (HTTP Range + .part files + persistent download-state.json),
/// Zstd-compressed, SHA-256 verified game downloader and delta updater.
/// Detects antivirus-blocked/missing files without modifying any antivirus settings.
/// </summary>
public sealed class DownloadEngine
{
    private const int ErrorVirusInfected = unchecked((int)0x800700E1);
    private const int ErrorVirusDeleted = unchecked((int)0x800700E2);

    private readonly ApiClient _api;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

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
        var missing = new List<ManifestFile>();
        var preserveSet = new HashSet<string>(manifest.PreserveIfExists ?? [], StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < manifest.Files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var mf = manifest.Files[i];
            var targetPath = PathSafety.ResolveUnderRoot(installDir, mf.Path);

            progress?.Report(new DownloadProgressReport
            {
                Phase = "در حال بررسی سلامت فایل‌ها...",
                CurrentFile = mf.Path,
                FilesDone = i,
                TotalFiles = manifest.Files.Count,
                BytesDownloaded = i,
                TotalBytes = Math.Max(1, manifest.Files.Count)
            });

            if (preserveSet.Contains(mf.Path) && File.Exists(targetPath))
                continue;

            try
            {
                if (!File.Exists(targetPath))
                {
                    missing.Add(mf);
                    continue;
                }
                var fi = new FileInfo(targetPath);
                if (fi.Length != mf.Size)
                {
                    missing.Add(mf);
                    continue;
                }
                var hash = await Hashing.ComputeSha256Async(targetPath, ct).ConfigureAwait(false);
                if (!string.Equals(hash, mf.Sha256, StringComparison.OrdinalIgnoreCase))
                    missing.Add(mf);
            }
            catch (Exception ex) when (IsAvBlockException(ex))
            {
                throw new BlockedFileException(targetPath, $"فایل '{mf.Path}' توسط آنتی‌ویروس یا سیستم امنیتی بلاک شده است.", ex);
            }
        }
        return missing;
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

        var totalCompressed = toDownload.Sum(f => f.CompressedSize > 0 ? f.CompressedSize : f.Size);
        long bytesDownloaded = 0;
        int filesDone = 0;
        var stateLock = new object();
        var startTick = DateTime.UtcNow;
        double emaSpeed = 0;
        var lastReport = DateTime.UtcNow;

        // Account for already-downloaded .part bytes for accurate resume progress
        foreach (var mf in toDownload)
        {
            var partPath = Path.Combine(stagingDir, mf.Sha256.ToLowerInvariant() + ".zst.part");
            if (File.Exists(partPath))
            {
                var len = new FileInfo(partPath).Length;
                bytesDownloaded += Math.Min(len, mf.CompressedSize > 0 ? mf.CompressedSize : mf.Size);
                state.PartialBytes[mf.Path] = len;
            }
        }
        SaveState(installDir, state);

        using var sem = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 8));
        var tasks = toDownload.Select(async mf =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var targetPath = PathSafety.ResolveUnderRoot(installDir, mf.Path);
                var partPath = Path.Combine(stagingDir, mf.Sha256.ToLowerInvariant() + ".zst.part");
                var expectedObjLen = mf.CompressedSize > 0 ? mf.CompressedSize : mf.Size;

                await DownloadObjectWithResumeAsync(
                    gameId, mf, partPath, expectedObjLen, bandwidthLimitBps,
                    delta =>
                    {
                        var totalNow = Interlocked.Add(ref bytesDownloaded, delta);
                        var now = DateTime.UtcNow;
                        DownloadProgressReport? report = null;
                        lock (stateLock)
                        {
                            if ((now - lastReport).TotalMilliseconds >= 120)
                            {
                                lastReport = now;
                                var elapsed = Math.Max(0.2, (now - startTick).TotalSeconds);
                                var inst = totalNow / elapsed;
                                emaSpeed = emaSpeed <= 0 ? inst : emaSpeed * 0.75 + inst * 0.25;
                                var rem = Math.Max(0, totalCompressed - totalNow);
                                TimeSpan? eta = emaSpeed > 1024 ? TimeSpan.FromSeconds(rem / emaSpeed) : null;
                                report = new DownloadProgressReport
                                {
                                    Phase = "در حال دانلود فایل‌های بازی...",
                                    CurrentFile = mf.Path,
                                    BytesDownloaded = Math.Min(totalNow, totalCompressed),
                                    TotalBytes = totalCompressed,
                                    BytesPerSecond = emaSpeed,
                                    Eta = eta,
                                    FilesDone = filesDone,
                                    TotalFiles = toDownload.Count
                                };
                            }
                        }
                        if (report != null) progress.Report(report);
                    },
                    ct).ConfigureAwait(false);

                // Decompress & verify final SHA-256 before atomic replacement
                try
                {
                    if (string.Equals(mf.Compression, "zstd", StringComparison.OrdinalIgnoreCase))
                        await ZstdHelper.DecompressFileAsync(partPath, targetPath, ct).ConfigureAwait(false);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                        File.Move(partPath, targetPath, overwrite: true);
                    }

                    if (!File.Exists(targetPath))
                    {
                        onAntivirusBlocked?.Invoke(mf.Path);
                        throw new BlockedFileException(targetPath, $"فایل '{mf.Path}' بلافاصله بعد از استخراج ناپدید شد (احتمالاً توسط آنتی‌ویروس حذف شده).");
                    }

                    var actualHash = await Hashing.ComputeSha256Async(targetPath, ct).ConfigureAwait(false);
                    if (!string.Equals(actualHash, mf.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                        throw new IOException($"عدم تطابق هش SHA-256 پس از استخراج فایل '{mf.Path}'.");
                    }
                }
                catch (Exception ex) when (IsAvBlockException(ex))
                {
                    onAntivirusBlocked?.Invoke(mf.Path);
                    throw new BlockedFileException(targetPath, $"دسترسی به فایل '{mf.Path}' توسط آنتی‌ویروس یا سیستم امنیتی بلاک شد.", ex);
                }
                catch
                {
                    // Remove corrupt partial archive so the next retry downloads cleanly from byte 0
                    try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                    throw;
                }

                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }

                var doneNow = Interlocked.Increment(ref filesDone);
                lock (stateLock)
                {
                    state.PartialBytes.Remove(mf.Path);
                    state.CompletedPaths.Add(mf.Path);
                    state.UpdatedUtc = DateTime.UtcNow.ToString("O");
                    if (doneNow % 10 == 0 || doneNow == toDownload.Count)
                        SaveState(installDir, state);
                }
            }
            finally
            {
                sem.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Persist partial progress on pause/cancel/error so user can resume even after closing launcher!
            SaveState(installDir, state);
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

        // Clean staging dir on full success
        try
        {
            var sp = GetStatePath(installDir);
            if (File.Exists(sp)) File.Delete(sp);
            if (Directory.Exists(stagingDir) && !Directory.EnumerateFileSystemEntries(stagingDir).Any())
                Directory.Delete(stagingDir);
        }
        catch { }

        progress.Report(new DownloadProgressReport
        {
            Phase = "دانلود و تأیید سلامت با موفقیت تکمیل شد.",
            BytesDownloaded = totalCompressed,
            TotalBytes = totalCompressed,
            FilesDone = toDownload.Count,
            TotalFiles = toDownload.Count
        });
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
        if (!PathSafety.IsSafeSha256Hex(mf.Sha256))
            throw new InvalidOperationException($"هش نامعتبر در مانیفست برای '{mf.Path}'.");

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
                    // Server ignored Range header; reset delta cleanly
                    onBytes(-existing);
                    existing = 0;
                }

                await using var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(partPath, append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);

                var buf = new byte[64 * 1024];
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
                throw new BlockedFileException(partPath, $"آنتی‌ویروس اجازه ذخیره فایل موقت '{mf.Path}' را نداد.", ex);
            }
            catch when (attempt < maxRetries)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct).ConfigureAwait(false);
            }
        }
        throw new IOException($"دانلود فایل '{mf.Path}' پس از {maxRetries} تلاش ناموفق بود.");
    }

    private static void SaveState(string installDir, DownloadResumeState state)
    {
        try
        {
            var p = GetStatePath(installDir);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            var tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts));
            File.Move(tmp, p, overwrite: true);
        }
        catch { }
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
