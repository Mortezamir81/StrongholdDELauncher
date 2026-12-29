using System.Text;
using System.Text.Json;
using StrongholdLauncher.Core.Compression;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Core.Security;

namespace StrongholdLauncher.Publisher;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonPretty = new() { WriteIndented = true };

    private static readonly HashSet<string> ExcludedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", "frametimes.csv", "freeze_report.log", "gpu_frames.csv", "installscript.vdf",
        "perf_summary.json", "perf_summary.json.tmp",
        "profile_report.txt", "replay_play.txt", "replay_runtime.json", "resources.log", "sh2perf.log", "sh2perf_p2.log",
        "Stronghold Legends V1.3 Trainer +5 MrAntiFun.EXE", "STRONGHOLD2_REMASTER_BLUEPRINT.md",
        "StrongholdLegends.exe.before_refresh", "StrongholdLegends_d3d9.log",
        "unins000.dat", "unins000.exe"
    };

    private static readonly HashSet<string> ExcludedTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".launcher_staging", ".replay_outbox", "_backup_original", "_hud_remaster_lab", "_launcher",
        "_remaster_cache", "_remaster_tools", "_upscayl_bridge", "extras",
        "growcastle_sin_bot", "modelcache", "Replays", "uicache"
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        var opts = ParseArgs(args.Skip(1).ToArray());

        return cmd switch
        {
            "keygen" => CmdKeygen(opts),
            "publish" => await CmdPublishAsync(opts),
            "pack-launcher" => CmdPackLauncher(opts),
            _ => Error($"Unknown command: {cmd}")
        };
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            StrongholdLauncher.Publisher — Phase 3 Release & Delta Patch Tool

            Commands:
              keygen --out <dir>
                  Generates Ed25519 keypair (release.private.key + release.public.key).

              publish --source <gameDir> --out <serverGameRepoDir> --version <X.Y.Z>
                      [--prev <oldManifest.json>] [--notes <notes.txt>] [--key <release.private.key>]
                      [--cache-builder <cache_builder.exe>] [--mandatory] [--min-version <X.Y.Z>]
                      [--level <1..19>] [--dry-run]
                  Compares game folder against previous manifest, compresses ONLY new/changed
                  files as content-addressed .zst objects, signs manifest with Ed25519, and
                  writes manifests/vX.Y.Z.json + latest.json + latest.sig.

              pack-launcher --source <launcherPublishDir> --out <AppUpdaterApiDir> --version <X.Y.Z>
                            [--notes <notes.txt>] [--mandatory] [--min-version <X.Y.Z>]
                  Copies self-update launcher build into AppUpdaterApi HostedUpdates and creates
                  updates/strongholdlauncher/Launcher Core/vX.Y.Z.json.
            """);
    }

    private static int CmdKeygen(Dictionary<string, string> opts)
    {
        var outDir = Require(opts, "out");
        Directory.CreateDirectory(outDir);
        var (pub, priv) = ManifestSigner.GenerateKeyPair();
        File.WriteAllText(Path.Combine(outDir, "release.public.key"), pub);
        File.WriteAllText(Path.Combine(outDir, "release.private.key"), priv);
        Console.WriteLine($"[OK] Public key  -> {Path.Combine(outDir, "release.public.key")}");
        Console.WriteLine($"[OK] Private key -> {Path.Combine(outDir, "release.private.key")} (KEEP SECRET & OFFLINE!)");
        Console.WriteLine($"Public key (Base64): {pub}");
        return 0;
    }

    private static async Task<int> CmdPublishAsync(Dictionary<string, string> opts)
    {
        var sourceDir = Path.GetFullPath(Require(opts, "source"));
        var outDir = Path.GetFullPath(Require(opts, "out"));
        var version = Require(opts, "version");
        var level = opts.TryGetValue("level", out var lvStr) && int.TryParse(lvStr, out var lv) ? Math.Clamp(lv, 1, 19) : 6;
        var dryRun = opts.ContainsKey("dry-run");
        var includeShaderCache = opts.ContainsKey("include-shadercache") || true; // only ~4.4 MB and portable!

        if (!Directory.Exists(sourceDir))
            return Error($"Source directory not found: {sourceDir}");

        GameManifest? prev = null;
        if (opts.TryGetValue("prev", out var prevPath) && File.Exists(prevPath))
            prev = JsonSerializer.Deserialize<GameManifest>(await File.ReadAllTextAsync(prevPath));
        else
        {
            var autoPrev = Path.Combine(outDir, "manifests", "latest.json");
            if (File.Exists(autoPrev))
                prev = JsonSerializer.Deserialize<GameManifest>(await File.ReadAllTextAsync(autoPrev));
        }

        var prevMap = prev?.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, ManifestFile>(StringComparer.OrdinalIgnoreCase);

        var notes = new List<string>();
        if (opts.TryGetValue("notes", out var notesPath) && File.Exists(notesPath))
            notes.AddRange((await File.ReadAllLinesAsync(notesPath)).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()));
        if (notes.Count == 0)
            notes.Add($"انتشار نسخه {version}");

        var allFiles = Directory.GetFiles(sourceDir, "*.*", SearchOption.AllDirectories)
            .Select(full => (Full: full, Rel: Path.GetRelativePath(sourceDir, full).Replace('\\', '/')))
            .Where(x => !ShouldExclude(x.Rel, includeShaderCache))
            .OrderBy(x => x.Rel, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Console.WriteLine($"Scanning {allFiles.Count} shippable files from {sourceDir}...");

        var objectsDir = Path.Combine(outDir, "objects");
        var manifestFiles = new List<ManifestFile>(allFiles.Count);
        int added = 0, changed = 0, unchanged = 0;
        long totalRaw = 0, totalComp = 0, patchComp = 0;
        bool cacheAffected = false;

        int idx = 0;
        foreach (var (full, rel) in allFiles)
        {
            idx++;
            if (idx % 1000 == 0 || idx == allFiles.Count)
                Console.WriteLine($"  [{idx}/{allFiles.Count}] {rel}");

            FileInfo fi;
            string sha;
            try
            {
                fi = new FileInfo(full);
                sha = await Hashing.ComputeSha256Async(full);
            }
            catch (Exception ex)
            {
                return Error($"Cannot read '{rel}': {ex.Message}");
            }
            var prefix = sha[..2];
            var objRel = $"{prefix}/{sha}.zst";
            var objFull = Path.Combine(objectsDir, prefix, $"{sha}.zst");

            bool isNew = !prevMap.TryGetValue(rel, out var old);
            bool isChanged = !isNew && !string.Equals(old!.Sha256, sha, StringComparison.OrdinalIgnoreCase);
            if (isNew) { added++; if (TouchesCache(rel)) cacheAffected = true; }
            else if (isChanged) { changed++; if (TouchesCache(rel)) cacheAffected = true; }
            else unchanged++;

            long compSize;
            if (File.Exists(objFull))
            {
                compSize = new FileInfo(objFull).Length;
            }
            else if (!dryRun)
            {
                try
                {
                    await ZstdHelper.CompressFileAsync(full, objFull, level);
                }
                catch (Exception ex)
                {
                    return Error($"Cannot compress '{rel}': {ex.Message}");
                }
                compSize = new FileInfo(objFull).Length;
            }
            else
            {
                compSize = fi.Length;
            }

            if (isNew || isChanged) patchComp += compSize;
            totalRaw += fi.Length;
            totalComp += compSize;

            manifestFiles.Add(new ManifestFile
            {
                Path = rel,
                Size = fi.Length,
                Sha256 = sha,
                CompressedSize = compSize,
                ObjectPath = objRel,
                Compression = "zstd"
            });
        }

        // Also check --cache-builder or _remaster/tools/cache_builder.exe to bundle if not already in game root
        var newSet = new HashSet<string>(manifestFiles.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        var cbSrc = opts.TryGetValue("cache-builder", out var cbOpt) && !string.IsNullOrWhiteSpace(cbOpt)
            ? Path.GetFullPath(cbOpt)
            : Path.Combine(sourceDir, "_remaster", "tools", "cache_builder.exe");
        if (File.Exists(cbSrc) && !newSet.Contains("cache_builder.exe"))
        {
            var fi = new FileInfo(cbSrc);
            var sha = await Hashing.ComputeSha256Async(cbSrc);
            var objRel = $"{sha[..2]}/{sha}.zst";
            var objFull = Path.Combine(objectsDir, sha[..2], $"{sha}.zst");
            bool isNew = !prevMap.TryGetValue("cache_builder.exe", out var oldCb);
            bool isChanged = !isNew && !string.Equals(oldCb!.Sha256, sha, StringComparison.OrdinalIgnoreCase);
            if (isNew) { added++; cacheAffected = true; }
            else if (isChanged) { changed++; cacheAffected = true; }
            else unchanged++;
            long compSize = File.Exists(objFull) ? new FileInfo(objFull).Length : fi.Length;
            if (!File.Exists(objFull) && !dryRun)
            {
                await ZstdHelper.CompressFileAsync(cbSrc, objFull, level);
                compSize = new FileInfo(objFull).Length;
            }
            if (isNew || isChanged) patchComp += compSize;
            manifestFiles.Add(new ManifestFile { Path = "cache_builder.exe", Size = fi.Length, Sha256 = sha, CompressedSize = compSize, ObjectPath = objRel, Compression = "zstd" });
            newSet.Add("cache_builder.exe");
            totalRaw += fi.Length;
            totalComp += compSize;
            Console.WriteLine($"  [+] Bundled cache_builder.exe from {cbSrc}");
        }

        // Auto-bundle CPU SIMD variants under _remaster/cpu/*.bin (NOT root *.asi, which Mss32.dll auto-loads all at once!)
        var variantPairs = new (string SrcRel, string DstRel)[]
        {
            (Path.Combine("_remaster", "sh2perf", "variants", "sh2perf_sse2.asi"), "_remaster/cpu/sh2perf_sse2.bin"),
            (Path.Combine("_remaster", "sh2perf", "variants", "sh2perf_avx2.asi"), "_remaster/cpu/sh2perf_avx2.bin"),
            (Path.Combine("_remaster", "sh2perf", "sh2perf.asi"), "_remaster/cpu/sh2perf_avx512.bin"),
        };
        foreach (var (srcRel, dstRel) in variantPairs)
        {
            var vSrc = Path.Combine(sourceDir, srcRel);
            if (!File.Exists(vSrc) || newSet.Contains(dstRel)) continue;
            var fi = new FileInfo(vSrc);
            var sha = await Hashing.ComputeSha256Async(vSrc);
            var objRel = $"{sha[..2]}/{sha}.zst";
            var objFull = Path.Combine(objectsDir, sha[..2], $"{sha}.zst");
            long compSize = File.Exists(objFull) ? new FileInfo(objFull).Length : fi.Length;
            if (!File.Exists(objFull) && !dryRun)
            {
                await ZstdHelper.CompressFileAsync(vSrc, objFull, level);
                compSize = new FileInfo(objFull).Length;
            }
            manifestFiles.Add(new ManifestFile { Path = dstRel, Size = fi.Length, Sha256 = sha, CompressedSize = compSize, ObjectPath = objRel, Compression = "zstd" });
            newSet.Add(dstRel);
            totalRaw += fi.Length;
            totalComp += compSize;
        }

        var deleted = prevMap.Keys.Where(k => !newSet.Contains(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

        Console.WriteLine($"Diff vs previous ({prev?.Version ?? "none"}): +{added} added, ~{changed} changed, ={unchanged} unchanged, -{deleted.Count} deleted");
        Console.WriteLine($"Total raw: {totalRaw / 1048576.0:0.0} MB | Total compressed: {totalComp / 1048576.0:0.0} MB | New patch upload: {patchComp / 1048576.0:0.0} MB");

        if (dryRun)
        {
            Console.WriteLine("[DRY-RUN] No manifest written.");
            return 0;
        }

        var isMandatory = opts.ContainsKey("mandatory");
        opts.TryGetValue("min-version", out var minVersion);

        var manifest = new GameManifest
        {
            SchemaVersion = 1,
            GameId = "strongholdlegends",
            Version = version,
            CreatedUtc = DateTime.UtcNow.ToString("O"),
            ReleaseNotes = notes,
            TotalRawBytes = totalRaw,
            TotalCompressedBytes = totalComp,
            Files = manifestFiles,
            DeletedFiles = deleted,
            PreserveIfExists = ["sh2perf.ini", "dxvk.conf", "sh2perf.asi", "d3d9.dll"],
            RequiresCacheRebuild = prev is null || cacheAffected,
            IsMandatory = isMandatory,
            MinSupportedVersion = string.IsNullOrWhiteSpace(minVersion) ? null : minVersion.Trim()
        };
        Console.WriteLine($"Update policy: {(isMandatory ? "MANDATORY" : "OPTIONAL")}" +
                          (string.IsNullOrWhiteSpace(minVersion) ? "" : $" (minSupportedVersion={minVersion.Trim()})"));

        var manifestsDir = Path.Combine(outDir, "manifests");
        Directory.CreateDirectory(manifestsDir);
        var json = JsonSerializer.Serialize(manifest, JsonPretty);
        await File.WriteAllTextAsync(Path.Combine(manifestsDir, $"v{version}.json"), json, new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(manifestsDir, "latest.json"), json, new UTF8Encoding(false));

        if (opts.TryGetValue("key", out var keyPath) && File.Exists(keyPath))
        {
            var priv = (await File.ReadAllTextAsync(keyPath)).Trim();
            var sig = ManifestSigner.SignUtf8(json, priv);
            await File.WriteAllTextAsync(Path.Combine(manifestsDir, $"v{version}.sig"), sig);
            await File.WriteAllTextAsync(Path.Combine(manifestsDir, "latest.sig"), sig);
            Console.WriteLine($"[OK] Signed manifest with Ed25519 -> manifests/latest.sig");
        }
        else
        {
            Console.WriteLine("[WARN] No --key provided; manifest is unsigned!");
        }

        Console.WriteLine($"[OK] Published v{version} to {outDir}");
        return 0;
    }

    private static int CmdPackLauncher(Dictionary<string, string> opts)
    {
        var sourceDir = Path.GetFullPath(Require(opts, "source"));
        var apiDir = Path.GetFullPath(Require(opts, "out"));
        var version = Require(opts, "version");

        if (!Directory.Exists(sourceDir))
            return Error($"Source launcher directory not found: {sourceDir}");

        var hostedDir = Path.Combine(apiDir, "HostedUpdates", "strongholdlauncher", "Launcher Core");
        if (Directory.Exists(hostedDir)) Directory.Delete(hostedDir, true);
        Directory.CreateDirectory(hostedDir);

        int count = 0;
        foreach (var file in Directory.GetFiles(sourceDir, "*.*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var dst = Path.Combine(hostedDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
            count++;
        }

        var notes = new List<string>();
        if (opts.TryGetValue("notes", out var np) && File.Exists(np))
            notes.AddRange(File.ReadAllLines(np).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()));
        if (notes.Count == 0) notes.Add($"به‌روزرسانی لانچر به نسخه {version}");

        var isMandatory = opts.ContainsKey("mandatory");
        opts.TryGetValue("min-version", out var minVersion);

        var defDir = Path.Combine(apiDir, "updates", "strongholdlauncher", "Launcher Core");
        Directory.CreateDirectory(defDir);
        var defObj = new
        {
            DisplayName = "Stronghold Legends Launcher",
            LatestVersion = version,
            ReleaseNotes = notes,
            DownloadUrl = "",
            IgnorePatterns = new[] { ".log", ".tmp", "settings.json" },
            IsMandatory = isMandatory,
            MinSupportedVersion = string.IsNullOrWhiteSpace(minVersion) ? "" : minVersion.Trim()
        };
        File.WriteAllText(Path.Combine(defDir, $"v{version}.json"), JsonSerializer.Serialize(defObj, JsonPretty), new UTF8Encoding(false));
        Console.WriteLine($"[OK] Packed {count} launcher files as v{version} ({(isMandatory ? "MANDATORY" : "OPTIONAL")}) into {apiDir}");
        return 0;
    }

    private static bool TouchesCache(string rel)
        => rel.StartsWith("interface/", StringComparison.OrdinalIgnoreCase) ||
           rel.StartsWith("help/", StringComparison.OrdinalIgnoreCase) ||
           rel.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) ||
           rel.Equals("cache_builder.exe", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldExclude(string rel, bool includeShaderCache)
    {
        var parts = rel.Split('/');
        var top = parts[0];

        if (parts.Length == 1)
        {
            if (ExcludedRootFiles.Contains(top)) return true;
            if (top.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)) return true;
            if (top.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        if (top.Equals("_remaster", StringComparison.OrdinalIgnoreCase))
            return parts.Length < 2 ||
                   (!parts[1].Equals("originals", StringComparison.OrdinalIgnoreCase) &&
                    !parts[1].Equals("cpu", StringComparison.OrdinalIgnoreCase) &&
                    !parts[1].Equals("dxvk", StringComparison.OrdinalIgnoreCase));

        if (top.Equals("shadercache", StringComparison.OrdinalIgnoreCase))
            return !includeShaderCache;

        if (ExcludedTopDirs.Contains(top)) return true;
        if (rel.StartsWith("resources/directx/", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("resources/redist/", StringComparison.OrdinalIgnoreCase))
            return true;
        if (rel.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ||
            rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            rel.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
            rel.EndsWith(".before_refresh", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) continue;
            var key = args[i][2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                map[key] = args[++i];
            else
                map[key] = "true";
        }
        return map;
    }

    private static string Require(Dictionary<string, string> opts, string key)
    {
        if (!opts.TryGetValue(key, out var val) || string.IsNullOrWhiteSpace(val))
            throw new ArgumentException($"Missing required option --{key}");
        return val;
    }

    private static int Error(string msg)
    {
        Console.Error.WriteLine($"[ERR] {msg}");
        return 1;
    }
}
