using System.Buffers;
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
    private const long SmallFileThresholdBytes = 512 * 1024; // <= 512 KB: in-memory fast path for loose files
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(45);

    private sealed record ObjectGroup(string Sha, ManifestFile Representative, List<ManifestFile> Targets, long ObjLen);
    private sealed record PackJob(PackFileDescriptor Pack, List<(ObjectGroup Group, PackEntryLocation Loc)> Items, long NeededBytes);
    private sealed record TransferTask(long SortSize, PackJob? Pack, ObjectGroup? LooseLarge);
    private sealed record TransferMeta(int StatusCode, string HttpVersion, string XCache, string ServerTiming, int Attempts, long NetBytes);

    private readonly ApiClient _api;
    private long _lastVerifyMs;
    private int _lastVerifyFiles;
    private static readonly JsonSerializerOptions JsonCompact = new() { WriteIndented = false };
    private static readonly object StateFileLock = new();

    public DownloadEngine(ApiClient api) => _api = api;

    public static string GetStatePath(string installDir)
        => Path.Combine(installDir, ".launcher_staging", "download-state.json");

    public static void ClearResumeState(string installDir)
    {
        lock (StateFileLock)
        {
            try
            {
                var p = GetStatePath(installDir);
                if (File.Exists(p)) File.Delete(p);
                var tmp = p + ".tmp";
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { }
        }
    }

    public static DownloadResumeState? LoadResumeState(string installDir)
    {
        try
        {
            var p = GetStatePath(installDir);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<DownloadResumeState>(File.ReadAllText(p));
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "download", "resume_state_corrupt", $"Failed to parse download-state.json in '{installDir}'", ex);
            return null;
        }
    }

    public async Task<List<ManifestFile>> VerifyAndGetMissingFilesAsync(
        string installDir,
        GameManifest manifest,
        IProgress<DownloadProgressReport>? progress,
        CancellationToken ct)
    {
        var verifySw = System.Diagnostics.Stopwatch.StartNew();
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

        verifySw.Stop();
        _lastVerifyMs = verifySw.ElapsedMilliseconds;
        _lastVerifyFiles = total;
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
        if (OfflineMode.Enabled)
            throw new IOException(OfflineMode.BlockedMessage); // fully offline: never download from the server
        Directory.CreateDirectory(installDir);
        var stagingDir = Path.Combine(installDir, ".launcher_staging");
        Directory.CreateDirectory(stagingDir);

        using var log = new DownloadTelemetryLog();
        int totalRetries = 0;
        int totalPackOk = 0;
        int totalPackFail = 0;
        int totalPackEntryFallbacks = 0;
        long totalExtractMs = 0;
        long totalLargeLooseNetBytes = 0;
        long totalLargeLooseMs = 0;
        long totalPhase2NetBytes = 0;
        int totalSlowLooseLogs = 0;
        string activePhase = "init";
        double minWinMBps = double.MaxValue;
        double maxWinMBps = 0;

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
            .Select(g =>
            {
                var rep = g.First();
                var len = rep.CompressedSize > 0 ? rep.CompressedSize : rep.Size;
                return new ObjectGroup(g.Key, rep, g.ToList(), len);
            })
            .OrderByDescending(g => g.ObjLen)
            .ToList();

        log.Write("SESSION_START",
            $"launcher=v{LauncherUpdater.CurrentVersion} baseUrl={_api.BaseUrl} installDir=\"{installDir}\" " +
            $"manifest=v{manifest.Version} files={toDownload.Count}/{manifest.Files.Count} uniqueObjs={groups.Count} " +
            $"verifyMs={_lastVerifyMs} verifyFiles={_lastVerifyFiles} maxConc={maxConcurrency} bwLimitBps={bandwidthLimitBps}");

        // Best-effort: fetch static small-file pack index when downloading enough objects (eliminates ~10,000 HTTP round-trips!)
        GamePackIndex? packIndex = null;
        if (groups.Count >= 8)
        {
            packIndex = await _api.TryGetPackIndexAsync(gameId, ct, msg => log.Write("PACK_INDEX", msg)).ConfigureAwait(false);
        }
        else
        {
            log.Write("PACK_INDEX", $"skipped groups={groups.Count}");
        }

        var packJobs = new List<PackJob>();
        var looseGroups = new List<ObjectGroup>();
        if (packIndex != null)
        {
            var packMap = packIndex.Packs.ToDictionary(p => p.File, StringComparer.OrdinalIgnoreCase);
            var matchedByPack = new Dictionary<string, List<(ObjectGroup Group, PackEntryLocation Loc)>>(StringComparer.OrdinalIgnoreCase);

            foreach (var grp in groups)
            {
                if (PathSafety.IsSafeSha256Hex(grp.Sha) &&
                    packIndex.EntriesBySha.TryGetValue(grp.Sha, out var loc) &&
                    packMap.ContainsKey(loc.PackFile) &&
                    (loc.Length == grp.ObjLen || grp.Representative.CompressedSize <= 0))
                {
                    if (!matchedByPack.TryGetValue(loc.PackFile, out var list))
                    {
                        list = [];
                        matchedByPack[loc.PackFile] = list;
                    }
                    list.Add((grp, loc));
                }
                else
                {
                    looseGroups.Add(grp);
                }
            }

            foreach (var (packFile, items) in matchedByPack)
            {
                var pack = packMap[packFile];
                long neededBytes = items.Sum(x => x.Group.ObjLen);
                var packPartPath = Path.Combine(stagingDir, pack.File + ".part");
                bool packReadyLocally = pack.Size > 0 && File.Exists(packPartPath) && new FileInfo(packPartPath).Length == pack.Size;

                bool usePack = packReadyLocally || (pack.Size > 0 && (
                    neededBytes >= pack.Size * 0.40 ||
                    (items.Count >= 64 && neededBytes >= pack.Size * 0.15) ||
                    items.Count >= 250));

                if (usePack)
                {
                    items.Sort((a, b) => a.Loc.Offset.CompareTo(b.Loc.Offset));
                    packJobs.Add(new PackJob(pack, items, neededBytes));
                }
                else
                {
                    foreach (var (grp, _) in items)
                        looseGroups.Add(grp);
                }
            }
        }
        else
        {
            looseGroups.AddRange(groups);
        }

        var largeLoose = new List<ObjectGroup>();
        var smallLoose = new List<ObjectGroup>();
        foreach (var grp in looseGroups)
        {
            if (grp.ObjLen > 0 && grp.ObjLen <= SmallFileThresholdBytes && bandwidthLimitBps <= 0)
                smallLoose.Add(grp);
            else
                largeLoose.Add(grp);
        }

        var remainingCompressed = groups.Sum(g => g.ObjLen);
        var totalCompressed = Math.Max(allUniqueBytes, remainingCompressed);
        var alreadyDoneBytes = Math.Max(0, totalCompressed - remainingCompressed);
        var totalFiles = manifest.Files.Count;
        int filesDone = Math.Max(0, totalFiles - toDownload.Count);
        long bytesDownloaded = alreadyDoneBytes;

        // Account for already-downloaded .part bytes (packs + large loose files) for accurate resume progress
        var packInitialState = new Dictionary<string, (long RawBytes, long ScaledBytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var pj in packJobs)
        {
            var partPath = Path.Combine(stagingDir, pj.Pack.File + ".part");
            if (File.Exists(partPath))
            {
                var len = new FileInfo(partPath).Length;
                if (len > 0 && len <= pj.Pack.Size)
                {
                    var scaled = pj.Pack.Size > 0
                        ? (long)Math.Round(len * (double)pj.NeededBytes / pj.Pack.Size)
                        : 0;
                    packInitialState[pj.Pack.File] = (len, scaled);
                    bytesDownloaded += scaled;
                }
            }
        }

        foreach (var grp in largeLoose)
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
        var lastLogTick = Environment.TickCount64;
        var lastLogBytes = bytesDownloaded;
        var sessionStartBytes = bytesDownloaded;
        double emaSpeed = 0;

        void ReportProgress(string currentFile, long delta, bool force = false)
        {
            var totalNow = delta != 0 ? Interlocked.Add(ref bytesDownloaded, delta) : Interlocked.Read(ref bytesDownloaded);
            var nowTick = Environment.TickCount64;
            DownloadProgressReport? report = null;
            bool shouldSaveState = false;
            string? tickLog = null;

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

                var logDtMs = nowTick - lastLogTick;
                if (logDtMs >= 5000)
                {
                    var winMBps = Math.Max(0, totalNow - lastLogBytes) / 1048576.0 / (logDtMs / 1000.0);
                    var avgMBps = Math.Max(0, totalNow - sessionStartBytes) / 1048576.0 / Math.Max(0.1, log.ElapsedSeconds);
                    if (winMBps < minWinMBps) minWinMBps = winMBps;
                    if (winMBps > maxWinMBps) maxWinMBps = winMBps;
                    var pct = totalCompressed > 0 ? Math.Clamp(totalNow * 100.0 / totalCompressed, 0, 100) : 0;
                    tickLog = $"phase={Volatile.Read(ref activePhase)} bytes={totalNow / 1048576.0:0.0}/{totalCompressed / 1048576.0:0.0}MB ({pct:0.0}%) " +
                              $"files={Volatile.Read(ref filesDone)}/{totalFiles} winMBps={winMBps:0.00} avgMBps={avgMBps:0.00} file={currentFile}";
                    lastLogTick = nowTick;
                    lastLogBytes = totalNow;
                }
            }

            if (tickLog != null) log.Write("TICK", tickLog);
            if (report != null && !ct.IsCancellationRequested) progress.Report(report);
            if (shouldSaveState && !ct.IsCancellationRequested)
            {
                SyncResumeMetrics();
                SaveState(installDir, state);
            }
        }

        // Push initial resumed progress immediately before workers start transferring
        var initialLabel = packJobs.Count > 0
            ? packJobs[0].Pack.File
            : (groups.FirstOrDefault()?.Representative.Path ?? string.Empty);
        ReportProgress(initialLabel, 0, force: true);

        // Clamp concurrency cleanly (1..16); default 8 saturates keep-alive / HTTP/2 without thrashing
        var workers = Math.Clamp(maxConcurrency, 1, 16);
        var fallbackGroups = new ConcurrentBag<ObjectGroup>();
        var bwLimiter = new SharedBandwidthLimiter(bandwidthLimitBps);

        long packedUniqueCount = packJobs.Sum(p => p.Items.Count);
        long packedBytes = packJobs.Sum(p => p.NeededBytes);
        long largeLooseBytes = largeLoose.Sum(g => g.ObjLen);
        long smallLooseBytes = smallLoose.Sum(g => g.ObjLen);
        log.Write("PLAN",
            $"totalMB={totalCompressed / 1048576.0:0.0} remainingMB={remainingCompressed / 1048576.0:0.0} " +
            $"resumedPartMB={(bytesDownloaded - alreadyDoneBytes) / 1048576.0:0.0} " +
            $"packs={packJobs.Count} (objs={packedUniqueCount}, {packedBytes / 1048576.0:0.0}MB) " +
            $"largeLoose={largeLoose.Count} ({largeLooseBytes / 1048576.0:0.0}MB) " +
            $"smallLoose={smallLoose.Count} ({smallLooseBytes / 1048576.0:0.0}MB) workers={workers}");

        // Phase 1: Download large loose files and static small-file packs together (largest first -> full pipe utilization!)
        var phase1Tasks = new List<TransferTask>(packJobs.Count + largeLoose.Count);
        foreach (var pj in packJobs)
            phase1Tasks.Add(new TransferTask(pj.Pack.Size, pj, null));
        foreach (var grp in largeLoose)
            phase1Tasks.Add(new TransferTask(grp.ObjLen, null, grp));
        phase1Tasks.Sort((a, b) => b.SortSize.CompareTo(a.SortSize));

        try
        {
            if (phase1Tasks.Count > 0)
            {
                Volatile.Write(ref activePhase, "phase1");
                var p1Sw = System.Diagnostics.Stopwatch.StartNew();
                await Parallel.ForEachAsync(
                    phase1Tasks,
                    new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
                    async (task, token) =>
                    {
                        if (task.Pack != null)
                        {
                            var pj = task.Pack;
                            var partPath = Path.Combine(stagingDir, pj.Pack.File + ".part");
                            packInitialState.TryGetValue(pj.Pack.File, out var init);
                            long rawPackBytes = init.RawBytes;
                            long reportedPackBytes = init.ScaledBytes;
                            var packLabel = pj.Items[0].Group.Representative.Path;

                            void OnPackRawBytes(long rawDelta)
                            {
                                rawPackBytes = Math.Clamp(rawPackBytes + rawDelta, 0, pj.Pack.Size);
                                var targetScaled = pj.Pack.Size > 0
                                    ? (long)Math.Round(rawPackBytes * (double)pj.NeededBytes / pj.Pack.Size)
                                    : 0;
                                var scaledDelta = targetScaled - reportedPackBytes;
                                if (scaledDelta != 0)
                                {
                                    reportedPackBytes = targetScaled;
                                    ReportProgress(packLabel, scaledDelta);
                                }
                            }

                            var dlSw = System.Diagnostics.Stopwatch.StartNew();
                            TransferMeta meta;
                            try
                            {
                                var url = _api.BuildPackUrl(gameId, pj.Pack.File);
                                meta = await DownloadFileWithResumeAsync(
                                    url, pj.Pack.File, partPath, pj.Pack.Size, bwLimiter,
                                    OnPackRawBytes, log, () => Interlocked.Increment(ref totalRetries), token).ConfigureAwait(false);
                                dlSw.Stop();
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (BlockedFileException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsAvBlockException(ex))
                            {
                                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                                throw new BlockedFileException(partPath, $"آنتی‌ویروس اجازه ذخیره بسته '{pj.Pack.File}' را نداد.", ex);
                            }
                            catch (Exception ex)
                            {
                                dlSw.Stop();
                                Interlocked.Increment(ref totalPackFail);
                                log.Write("PACK_FAIL",
                                    $"file={pj.Pack.File} sizeMB={pj.Pack.Size / 1048576.0:0.00} resumedMB={init.RawBytes / 1048576.0:0.00} " +
                                    $"dlMs={dlSw.ElapsedMilliseconds} fallbackObjs={pj.Items.Count} err=\"{ex.GetType().Name}: {ex.Message}\"");

                                // Pack unavailable (e.g., 404 after server rebuild) or transfer failed: fall back gracefully to loose objects
                                if (reportedPackBytes != 0)
                                    ReportProgress(packLabel, -reportedPackBytes);
                                if (ex is HttpRequestException hre && hre.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                                {
                                    try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                                }
                                foreach (var (grp, _) in pj.Items)
                                    fallbackGroups.Add(grp);
                                return;
                            }

                            var extSw = System.Diagnostics.Stopwatch.StartNew();
                            var entryFailReasons = new List<string>();
                            await ExtractPackEntriesAsync(
                                pj, partPath, installDir, EnsureParentDir,
                                (path, delta) => ReportProgress(path, delta),
                                n => Interlocked.Add(ref filesDone, n),
                                onAntivirusBlocked, fallbackGroups,
                                reason =>
                                {
                                    Interlocked.Increment(ref totalPackEntryFallbacks);
                                    if (entryFailReasons.Count < 3) entryFailReasons.Add(reason);
                                }, token).ConfigureAwait(false);
                            extSw.Stop();
                            Interlocked.Add(ref totalExtractMs, extSw.ElapsedMilliseconds);
                            Interlocked.Increment(ref totalPackOk);

                            var dlMBps = dlSw.Elapsed.TotalSeconds > 0.01
                                ? (meta.NetBytes / 1048576.0) / dlSw.Elapsed.TotalSeconds
                                : 0;
                            log.Write("PACK_DONE",
                                $"file={pj.Pack.File} http={meta.HttpVersion} status={meta.StatusCode} cache={meta.XCache} timing={meta.ServerTiming} " +
                                $"attempts={meta.Attempts} netMB={meta.NetBytes / 1048576.0:0.00} resumedMB={init.RawBytes / 1048576.0:0.00} " +
                                $"dlMs={dlSw.ElapsedMilliseconds} dlMBps={dlMBps:0.00} extractMs={extSw.ElapsedMilliseconds} objs={pj.Items.Count}" +
                                (entryFailReasons.Count > 0 ? $" entryFallbacks={string.Join(" | ", entryFailReasons)}" : ""));
                            return;
                        }

                        var largeGrp = task.LooseLarge!;
                        var largeSw = System.Diagnostics.Stopwatch.StartNew();
                        var lMeta = await DownloadAndExtractLargeGroupAsync(
                            gameId, stagingDir, installDir, largeGrp, bwLimiter,
                            EnsureParentDir, d => ReportProgress(largeGrp.Representative.Path, d),
                            onAntivirusBlocked, log, () => Interlocked.Increment(ref totalRetries), token).ConfigureAwait(false);
                        largeSw.Stop();
                        Interlocked.Add(ref totalLargeLooseNetBytes, lMeta.NetBytes);
                        Interlocked.Add(ref totalLargeLooseMs, largeSw.ElapsedMilliseconds);

                        if (lMeta.Attempts > 1 || largeSw.ElapsedMilliseconds >= 10000)
                        {
                            if (Interlocked.Increment(ref totalSlowLooseLogs) <= 40)
                            {
                                var mbps = largeSw.Elapsed.TotalSeconds > 0.01 ? (lMeta.NetBytes / 1048576.0) / largeSw.Elapsed.TotalSeconds : 0;
                                log.Write("LARGE_NOTE",
                                    $"file={largeGrp.Representative.Path} sizeMB={largeGrp.ObjLen / 1048576.0:0.00} http={lMeta.HttpVersion} " +
                                    $"status={lMeta.StatusCode} cache={lMeta.XCache} attempts={lMeta.Attempts} ms={largeSw.ElapsedMilliseconds} mbps={mbps:0.00}");
                            }
                        }

                        Interlocked.Add(ref filesDone, largeGrp.Targets.Count);
                        ReportProgress(largeGrp.Representative.Path, 0);
                    }).ConfigureAwait(false);
                p1Sw.Stop();
                var p1MBps = p1Sw.Elapsed.TotalSeconds > 0.01 ? ((packedBytes + totalLargeLooseNetBytes) / 1048576.0) / p1Sw.Elapsed.TotalSeconds : 0;
                log.Write("PHASE1_DONE",
                    $"ms={p1Sw.ElapsedMilliseconds} packsOk={totalPackOk} packsFail={totalPackFail} " +
                    $"entryFallbacks={totalPackEntryFallbacks} largeLoose={largeLoose.Count} largeNetMB={totalLargeLooseNetBytes / 1048576.0:0.0} " +
                    $"sumExtractMs={totalExtractMs} approxMBps={p1MBps:0.00} retries={Volatile.Read(ref totalRetries)} {log.FormatHttpSummary()}");
            }

            // Phase 2: Loose small files (e.g., tiny delta updates or when server packs aren't present) + any pack fallbacks
            var phase2 = new List<ObjectGroup>(smallLoose.Count + fallbackGroups.Count);
            phase2.AddRange(smallLoose);
            while (fallbackGroups.TryTake(out var fb))
                phase2.Add(fb);

            if (phase2.Count > 0)
            {
                Volatile.Write(ref activePhase, "phase2");
                var p2Sw = System.Diagnostics.Stopwatch.StartNew();
                var phase2Small = new List<ObjectGroup>();
                var phase2Large = new List<ObjectGroup>();
                foreach (var grp in phase2)
                {
                    if (grp.ObjLen > 0 && grp.ObjLen <= SmallFileThresholdBytes && bandwidthLimitBps <= 0)
                        phase2Small.Add(grp);
                    else
                        phase2Large.Add(grp);
                }

                int smallWorkers = bandwidthLimitBps > 0
                    ? workers
                    : (maxConcurrency <= 2 ? maxConcurrency : Math.Clamp(maxConcurrency * 3, 12, 24));
                log.Write("PHASE2_START", $"small={phase2Small.Count} large={phase2Large.Count} smallWorkers={smallWorkers}");

                if (phase2Large.Count > 0)
                {
                    await Parallel.ForEachAsync(
                        phase2Large,
                        new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
                        async (grp, token) =>
                        {
                            var lMeta = await DownloadAndExtractLargeGroupAsync(
                                gameId, stagingDir, installDir, grp, bwLimiter,
                                EnsureParentDir, d => ReportProgress(grp.Representative.Path, d),
                                onAntivirusBlocked, log, () => Interlocked.Increment(ref totalRetries), token).ConfigureAwait(false);
                            Interlocked.Add(ref totalPhase2NetBytes, lMeta.NetBytes);

                            Interlocked.Add(ref filesDone, grp.Targets.Count);
                            ReportProgress(grp.Representative.Path, 0);
                        }).ConfigureAwait(false);
                }

                if (phase2Small.Count > 0)
                {
                    await Parallel.ForEachAsync(
                        phase2Small,
                        new ParallelOptions { MaxDegreeOfParallelism = smallWorkers, CancellationToken = ct },
                        async (grp, token) =>
                        {
                            var rep = grp.Representative;
                            if (!PathSafety.IsSafeSha256Hex(grp.Sha))
                                throw new InvalidOperationException($"هش نامعتبر در مانیفست برای '{rep.Path}'.");

                            var primaryTarget = PathSafety.ResolveUnderRoot(installDir, rep.Path);
                            EnsureParentDir(primaryTarget);

                            var sSw = System.Diagnostics.Stopwatch.StartNew();
                            var sMeta = await DownloadSmallGroupInMemoryAsync(
                                gameId, grp.Sha, rep, grp.Targets, installDir, EnsureParentDir,
                                ReportProgress, onAntivirusBlocked, log, () => Interlocked.Increment(ref totalRetries), token).ConfigureAwait(false);
                            sSw.Stop();
                            Interlocked.Add(ref totalPhase2NetBytes, sMeta.NetBytes);

                            if (sMeta.Attempts > 1 || sSw.ElapsedMilliseconds >= 5000)
                            {
                                if (Interlocked.Increment(ref totalSlowLooseLogs) <= 60)
                                    log.Write("SMALL_NOTE", $"file={rep.Path} size={grp.ObjLen} http={sMeta.HttpVersion} cache={sMeta.XCache} attempts={sMeta.Attempts} ms={sSw.ElapsedMilliseconds}");
                            }

                            Interlocked.Add(ref filesDone, grp.Targets.Count);
                            ReportProgress(rep.Path, 0);
                        }).ConfigureAwait(false);
                }

                p2Sw.Stop();
                var p2MBps = p2Sw.Elapsed.TotalSeconds > 0.01 ? (totalPhase2NetBytes / 1048576.0) / p2Sw.Elapsed.TotalSeconds : 0;
                log.Write("PHASE2_DONE", $"ms={p2Sw.ElapsedMilliseconds} small={phase2Small.Count} large={phase2Large.Count} netMB={totalPhase2NetBytes / 1048576.0:0.00} mbps={p2MBps:0.00} retries={Volatile.Read(ref totalRetries)}");
            }
        }
        catch (OperationCanceledException)
        {
            log.Write("SESSION_CANCELLED",
                $"bytes={Interlocked.Read(ref bytesDownloaded) / 1048576.0:0.0}/{totalCompressed / 1048576.0:0.0}MB " +
                $"files={Volatile.Read(ref filesDone)}/{totalFiles} retries={Volatile.Read(ref totalRetries)} {log.FormatHttpSummary()}");
            SyncResumeMetrics();
            SaveState(installDir, state);
            throw;
        }
        catch (Exception ex)
        {
            log.Write("SESSION_ERROR",
                $"err=\"{ex.GetType().Name}: {ex.Message}\" bytes={Interlocked.Read(ref bytesDownloaded) / 1048576.0:0.0}/{totalCompressed / 1048576.0:0.0}MB " +
                $"files={Volatile.Read(ref filesDone)}/{totalFiles} retries={Volatile.Read(ref totalRetries)} {log.FormatHttpSummary()}");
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

        // Clean staging dir (including any orphaned .part files from older aborted runs) on full success
        try
        {
            var sp = GetStatePath(installDir);
            if (File.Exists(sp)) File.Delete(sp);
            if (Directory.Exists(stagingDir))
            {
                foreach (var orphan in Directory.GetFiles(stagingDir, "*.zst.part"))
                    try { File.Delete(orphan); } catch { }
                foreach (var orphanPack in Directory.GetFiles(stagingDir, "pack-*.bin.part"))
                    try { File.Delete(orphanPack); } catch { }
                if (!Directory.EnumerateFileSystemEntries(stagingDir).Any())
                    Directory.Delete(stagingDir);
            }
        }
        catch { }

        var finalAvgMBps = Math.Max(0, totalCompressed - sessionStartBytes) / 1048576.0 / Math.Max(0.1, log.ElapsedSeconds);
        log.Write("SESSION_DONE",
            $"totalSec={log.ElapsedSeconds:0.00} totalMB={totalCompressed / 1048576.0:0.0} sessionMB={Math.Max(0, totalCompressed - sessionStartBytes) / 1048576.0:0.0} " +
            $"avgMBps={finalAvgMBps:0.00} minWinMBps={(minWinMBps < double.MaxValue ? minWinMBps : 0):0.00} maxWinMBps={maxWinMBps:0.00} " +
            $"packsOk={totalPackOk} packsFail={totalPackFail} entryFallbacks={totalPackEntryFallbacks} retries={totalRetries} " +
            $"sumExtractMs={totalExtractMs} {log.FormatHttpSummary()}");

        progress.Report(new DownloadProgressReport
        {
            Phase = "دانلود و تأیید سلامت با موفقیت تکمیل شد.",
            BytesDownloaded = totalCompressed,
            TotalBytes = totalCompressed,
            FilesDone = totalFiles,
            TotalFiles = totalFiles
        });
    }

    private async Task<TransferMeta> DownloadAndExtractLargeGroupAsync(
        string gameId,
        string stagingDir,
        string installDir,
        ObjectGroup grp,
        SharedBandwidthLimiter bwLimiter,
        Action<string> ensureParentDir,
        Action<long> onBytes,
        Action<string>? onAntivirusBlocked,
        DownloadTelemetryLog log,
        Action onRetry,
        CancellationToken ct)
    {
        var rep = grp.Representative;
        if (!PathSafety.IsSafeSha256Hex(grp.Sha))
            throw new InvalidOperationException($"هش نامعتبر در مانیفست برای '{rep.Path}'.");

        var primaryTarget = PathSafety.ResolveUnderRoot(installDir, rep.Path);
        ensureParentDir(primaryTarget);
        var partPath = Path.Combine(stagingDir, grp.Sha + ".zst.part");
        var tmpPath = primaryTarget + ".extract.tmp";
        var url = _api.BuildObjectUrl(gameId, rep.ObjectPath);

        var meta = await DownloadFileWithResumeAsync(
            url, rep.Path, partPath, grp.ObjLen, bwLimiter, onBytes, log, onRetry, ct).ConfigureAwait(false);

        try
        {
            // LNCH-03: Decompress/copy into a staging temp file and verify SHA-256 BEFORE overwriting primaryTarget
            // so a corrupt/truncated download can never permanently corrupt preserveIfExists files (sh2perf.asi/ini).
            if (string.Equals(rep.Compression, "zstd", StringComparison.OrdinalIgnoreCase))
                await DecompressFileBufferedAsync(partPath, tmpPath, ct).ConfigureAwait(false);
            else
                File.Copy(partPath, tmpPath, overwrite: true);

            if (!File.Exists(tmpPath))
            {
                onAntivirusBlocked?.Invoke(rep.Path);
                throw new BlockedFileException(primaryTarget, $"فایل '{rep.Path}' بلافاصله بعد از استخراج ناپدید شد (احتمالاً توسط آنتی‌ویروس حذف شده).");
            }

            if (!await VerifyAndCommitExtractedAsync(tmpPath, primaryTarget, grp.Sha, ct).ConfigureAwait(false))
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                throw new IOException($"عدم تطابق هش SHA-256 پس از استخراج فایل '{rep.Path}'.");
            }

            if (!string.Equals(rep.Compression, "zstd", StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            }

            if (!File.Exists(primaryTarget))
            {
                onAntivirusBlocked?.Invoke(rep.Path);
                throw new BlockedFileException(primaryTarget, $"فایل '{rep.Path}' بلافاصله بعد از استخراج ناپدید شد (احتمالاً توسط آنتی‌ویروس حذف شده).");
            }

            // Replicate locally to any other manifest path sharing this exact SHA-256 (atomic replace)
            for (int i = 1; i < grp.Targets.Count; i++)
            {
                var dupPath = PathSafety.ResolveUnderRoot(installDir, grp.Targets[i].Path);
                ensureParentDir(dupPath);
                var dupTmp = dupPath + ".extract.tmp";
                File.Copy(primaryTarget, dupTmp, overwrite: true);
                File.Move(dupTmp, dupPath, overwrite: true);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (BlockedFileException)
        {
            throw;
        }
        catch (Exception ex) when (IsAvBlockException(ex))
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            onAntivirusBlocked?.Invoke(rep.Path);
            throw new BlockedFileException(primaryTarget, $"دسترسی به فایل '{rep.Path}' توسط آنتی‌ویروس یا سیستم امنیتی بلاک شد.", ex);
        }
        catch
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }

        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
        return meta;
    }

    private static async Task ExtractPackEntriesAsync(
        PackJob pj,
        string packPartPath,
        string installDir,
        Action<string> ensureParentDir,
        Action<string, long> report,
        Action<int> addFilesDone,
        Action<string>? onAntivirusBlocked,
        ConcurrentBag<ObjectGroup> fallbackGroups,
        Action<string> onEntryFallback,
        CancellationToken ct)
    {
        FileStream? packFs = null;
        try
        {
            packFs = new FileStream(packPartPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            var actualPackLen = packFs.Length;
            var msOut = new MemoryStream(64 * 1024);

            try
            {
                foreach (var (grp, loc) in pj.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    var rep = grp.Representative;
                    if (!PathSafety.IsSafeSha256Hex(grp.Sha))
                        throw new InvalidOperationException($"هش نامعتبر در مانیفست برای '{rep.Path}'.");

                    if (loc.Offset < 0 || loc.Length < 0 || loc.Offset > actualPackLen - loc.Length)
                    {
                        onEntryFallback($"bounds:{rep.Path}");
                        report(rep.Path, -grp.ObjLen);
                        fallbackGroups.Add(grp);
                        continue;
                    }

                    byte[]? rented = null;
                    byte[] rawBuf;
                    int rawOffset = 0;
                    int rawLen;

                    try
                    {
                        rented = loc.Length > 0 ? ArrayPool<byte>.Shared.Rent(loc.Length) : [];
                        if (loc.Length > 0)
                        {
                            if (packFs.Position != loc.Offset)
                                packFs.Seek(loc.Offset, SeekOrigin.Begin);
                            await packFs.ReadExactlyAsync(rented.AsMemory(0, loc.Length), ct).ConfigureAwait(false);
                        }

                        if (string.Equals(rep.Compression, "zstd", StringComparison.OrdinalIgnoreCase))
                        {
                            if (msOut.Capacity > 4 * 1024 * 1024)
                            {
                                msOut.Dispose();
                                msOut = new MemoryStream(64 * 1024);
                            }
                            else
                            {
                                msOut.SetLength(0);
                            }

                            using var msIn = new MemoryStream(rented, 0, loc.Length, writable: false);
                            using var zstd = new DecompressionStream(msIn);
                            await zstd.CopyToAsync(msOut, ct).ConfigureAwait(false);

                            if (msOut.TryGetBuffer(out var seg))
                            {
                                rawBuf = seg.Array!;
                                rawOffset = seg.Offset;
                                rawLen = seg.Count;
                            }
                            else
                            {
                                rawBuf = msOut.ToArray();
                                rawLen = rawBuf.Length;
                            }
                        }
                        else
                        {
                            rawBuf = rented;
                            rawLen = loc.Length;
                        }

                        var actualHash = Convert.ToHexString(SHA256.HashData(rawBuf.AsSpan(rawOffset, rawLen)));
                        if (!string.Equals(actualHash, grp.Sha, StringComparison.OrdinalIgnoreCase))
                        {
                            onEntryFallback($"sha:{rep.Path}");
                            report(rep.Path, -grp.ObjLen);
                            fallbackGroups.Add(grp);
                            continue;
                        }

                        foreach (var t in grp.Targets)
                        {
                            var dst = PathSafety.ResolveUnderRoot(installDir, t.Path);
                            ensureParentDir(dst);
                            try
                            {
                                await WriteBytesAtomicallyAsync(dst, rawBuf.AsMemory(rawOffset, rawLen), ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsAvBlockException(ex))
                            {
                                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                                onAntivirusBlocked?.Invoke(t.Path);
                                throw new BlockedFileException(dst, $"آنتی‌ویروس اجازه ذخیره فایل '{t.Path}' را نداد.", ex);
                            }

                            if (!File.Exists(dst))
                            {
                                onAntivirusBlocked?.Invoke(t.Path);
                                throw new BlockedFileException(dst, $"فایل '{t.Path}' بلافاصله بعد از استخراج ناپدید شد (احتمالاً توسط آنتی‌ویروس حذف شده).");
                            }
                        }

                        addFilesDone(grp.Targets.Count);
                        report(rep.Path, 0);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (BlockedFileException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                        onEntryFallback($"{ex.GetType().Name}:{rep.Path}");
                        report(rep.Path, -grp.ObjLen);
                        fallbackGroups.Add(grp);
                    }
                    finally
                    {
                        if (rented != null && rented.Length > 0)
                            ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }
            finally
            {
                msOut.Dispose();
            }
        }
        finally
        {
            if (packFs != null)
                await packFs.DisposeAsync().ConfigureAwait(false);
        }

        // Remove completed pack .part file only after every entry is extracted or queued for fallback
        try { if (File.Exists(packPartPath)) File.Delete(packPartPath); } catch { }
    }

    private async Task<TransferMeta> DownloadSmallGroupInMemoryAsync(
        string gameId,
        string sha,
        ManifestFile rep,
        List<ManifestFile> targets,
        string installDir,
        Action<string> ensureParentDir,
        Action<string, long, bool> report,
        Action<string>? onAntivirusBlocked,
        DownloadTelemetryLog log,
        Action onRetry,
        CancellationToken ct)
    {
        var url = _api.BuildObjectUrl(gameId, rep.ObjectPath);
        const int maxRetries = 6;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stallCts.CancelAfter(ReadStallTimeout);

                using var resp = await _api.Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, stallCts.Token).ConfigureAwait(false);
                var httpVer = resp.Version.ToString();
                var xCache = resp.Headers.TryGetValues("X-Cache", out var xc) ? string.Join(",", xc) : "-";
                var srvTiming = resp.Headers.TryGetValues("Server-Timing", out var st) ? string.Join(",", st) : "-";
                log.RecordHttpMeta(httpVer, xCache);
                resp.EnsureSuccessStatusCode();
                var compBytes = await resp.Content.ReadAsByteArrayAsync(stallCts.Token).ConfigureAwait(false);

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
                    await WriteBytesAtomicallyAsync(dst, rawBytes, ct).ConfigureAwait(false);
                }

                report(rep.Path, compBytes.LongLength, false);
                return new TransferMeta((int)resp.StatusCode, httpVer, xCache, srvTiming, attempt, compBytes.LongLength);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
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
                onRetry();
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

    private async Task<TransferMeta> DownloadFileWithResumeAsync(
        string url,
        string displayName,
        string partPath,
        long expectedLen,
        SharedBandwidthLimiter bwLimiter,
        Action<long> onBytes,
        DownloadTelemetryLog log,
        Action onRetry,
        CancellationToken ct)
    {
        const int maxRetries = 4;
        long totalNetBytes = 0;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                if (existing > expectedLen && expectedLen > 0)
                {
                    File.Delete(partPath);
                    onBytes(-existing);
                    existing = 0;
                }
                if (existing == expectedLen && expectedLen > 0)
                    return new TransferMeta(0, "local", "LOCAL", "-", attempt, totalNetBytes);

                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stallCts.CancelAfter(ReadStallTimeout);

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (existing > 0)
                    req.Headers.Range = new RangeHeaderValue(existing, null);

                using var resp = await _api.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stallCts.Token).ConfigureAwait(false);
                var httpVer = resp.Version.ToString();
                var xCache = resp.Headers.TryGetValues("X-Cache", out var xc) ? string.Join(",", xc) : "-";
                var srvTiming = resp.Headers.TryGetValues("Server-Timing", out var st) ? string.Join(",", st) : "-";
                log.RecordHttpMeta(httpVer, xCache);

                if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode} for '{displayName}'", null, resp.StatusCode);
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    if (existing >= expectedLen && expectedLen > 0)
                        return new TransferMeta(416, httpVer, xCache, srvTiming, attempt, totalNetBytes);
                    if (File.Exists(partPath)) File.Delete(partPath);
                    if (existing > 0) onBytes(-existing);
                    throw new IOException($"بازه نامعتبر برای فایل '{displayName}'.");
                }
                resp.EnsureSuccessStatusCode();

                var range = resp.Content.Headers.ContentRange;
                if (resp.StatusCode == HttpStatusCode.PartialContent &&
                    (range?.From != existing || range.Unit != "bytes" ||
                     (expectedLen > 0 && range.Length.HasValue && range.Length != expectedLen)))
                    throw new IOException($"Invalid Content-Range {range} at offset {existing}.");

                bool append = existing > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
                if (!append && existing > 0)
                {
                    onBytes(-existing);
                    existing = 0;
                }

                long totalWritten = existing;
                await using var net = await resp.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false);
                await using var fs = new FileStream(partPath, append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.Read, 128 * 1024, useAsync: true);

                var buf = new byte[128 * 1024];
                int read;
                while (true)
                {
                    stallCts.CancelAfter(ReadStallTimeout);
                    read = await net.ReadAsync(buf.AsMemory(0, buf.Length), stallCts.Token).ConfigureAwait(false);
                    stallCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read <= 0) break;

                    await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    totalWritten += read;
                    totalNetBytes += read;
                    onBytes(read);

                    var wait = bwLimiter.ReserveDelay(read);
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
                if (expectedLen > 0 && totalWritten != expectedLen)
                    throw new IOException($"دانلود فایل '{displayName}' ناقص ماند ({totalWritten}/{expectedLen}).");

                return new TransferMeta((int)resp.StatusCode, httpVer, xCache, srvTiming, attempt, totalNetBytes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                throw;
            }
            catch (Exception ex) when (IsAvBlockException(ex))
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                throw new BlockedFileException(partPath, $"آنتی‌ویروس اجازه ذخیره فایل موقت '{displayName}' را نداد.", ex);
            }
            catch when (attempt < maxRetries)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                onRetry();
                var delayMs = Math.Min(4000, 500 * attempt * attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
            }
        }
        throw new IOException($"دانلود فایل '{displayName}' پس از {maxRetries} تلاش ناموفق بود.");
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

    internal static async Task<bool> VerifyAndCommitExtractedAsync(
        string tmpPath,
        string finalPath,
        string expectedSha256,
        CancellationToken ct)
    {
        var actualHash = await Hashing.ComputeSha256Async(tmpPath, ct).ConfigureAwait(false);
        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return false;
        }
        File.Move(tmpPath, finalPath, overwrite: true);
        return true;
    }

    internal static async Task WriteBytesAtomicallyAsync(
        string finalPath,
        ReadOnlyMemory<byte> data,
        CancellationToken ct)
    {
        var tmpPath = finalPath + ".tmp";
        try
        {
            await using (var outFs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                if (!data.IsEmpty)
                    await outFs.WriteAsync(data, ct).ConfigureAwait(false);
                await outFs.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tmpPath, finalPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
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

/// <summary>
/// Thread-safe global bandwidth pacer shared across all concurrent download workers
/// so total throughput respects the configured cap instead of multiplying by worker count.
/// </summary>
internal sealed class SharedBandwidthLimiter
{
    private readonly long _bytesPerSec;
    private readonly Func<long> _clockTicks;
    private readonly long _tickFreq;
    private readonly object _lock = new();
    private long _nextAllowedTicks;

    public SharedBandwidthLimiter(long bytesPerSec, Func<long>? clockTicks = null, long? tickFrequency = null)
    {
        _bytesPerSec = bytesPerSec;
        _clockTicks = clockTicks ?? System.Diagnostics.Stopwatch.GetTimestamp;
        _tickFreq = tickFrequency ?? System.Diagnostics.Stopwatch.Frequency;
    }

    public TimeSpan ReserveDelay(int bytes)
    {
        if (_bytesPerSec <= 0 || bytes <= 0 || _tickFreq <= 0)
            return TimeSpan.Zero;

        long waitTicks;
        lock (_lock)
        {
            long now = _clockTicks();
            long start = now > _nextAllowedTicks ? now : _nextAllowedTicks;
            long deltaTicks = (long)Math.Ceiling((double)bytes * _tickFreq / _bytesPerSec);
            _nextAllowedTicks = start + deltaTicks;
            waitTicks = start - now;
        }
        return waitTicks <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks((long)((double)waitTicks * TimeSpan.TicksPerSecond / _tickFreq));
    }
}
