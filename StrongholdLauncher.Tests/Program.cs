using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Core.Security;
using StrongholdLauncher.Services;
using StrongholdLauncher.ViewModels;

namespace StrongholdLauncher.Tests;

internal static class Program
{
    private static int _run;
    private static int _failed;

    private static void Expect(bool cond, string msg)
    {
        _run++;
        if (!cond)
        {
            _failed++;
            Console.Error.WriteLine($"[FAIL] {msg}");
        }
    }

    private static void TestLnch04ClearStateAndResumeFile()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "shl_lnch04_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var statePath = DownloadEngine.GetStatePath(tmp);
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            File.WriteAllText(statePath, "{}");
            File.WriteAllText(statePath + ".tmp", "{}");
            Expect(File.Exists(statePath), "LNCH-04 setup state exists");

            DownloadEngine.ClearResumeState(tmp);
            Expect(!File.Exists(statePath), "LNCH-04 state file deleted");
            Expect(!File.Exists(statePath + ".tmp"), "LNCH-04 tmp state file deleted");
            DownloadEngine.ClearResumeState(tmp); // idempotent

            var settings = new LauncherSettings { NeedsGameVerify = true };
            MainViewModel.ResetUpdateAndVerifyState(
                settings,
                out var hasGameUpdate,
                out var hasMandatory,
                out var notice,
                out var hasResumable);
            Expect(!settings.NeedsGameVerify, "LNCH-04 NeedsGameVerify cleared");
            Expect(!hasGameUpdate, "LNCH-04 hasGameUpdate cleared");
            Expect(!hasMandatory, "LNCH-04 hasMandatory cleared");
            Expect(notice == string.Empty, "LNCH-04 notice cleared");
            Expect(!hasResumable, "LNCH-04 hasResumable cleared");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
        Console.WriteLine("[LNCH-04] ClearResumeState & ResetUpdateAndVerifyState OK");
    }

    private static void TestLnch05LiveSyncStamps()
    {
        var cur = new MainViewModel.LivePulseStamps("etag-1", "L1", "G1", "C1", "A1");
        var inc = new MainViewModel.LivePulseStamps("etag-2", "L2", "G2", "C2", "A2");

        // Game refresh skipped because _isBusy=true: G and ETag MUST stay at old values
        var m1 = MainViewModel.MergePulseStamps(cur, inc, launcherHandled: true, gameHandled: false, contentHandled: true, annHandled: true);
        Expect(m1.ETag == "etag-1", $"LNCH-05 ETag must hold when game skipped, got {m1.ETag}");
        Expect(m1.GameManifest == "G1", $"LNCH-05 GameManifest must hold, got {m1.GameManifest}");
        Expect(m1.Launcher == "L2" && m1.Content == "C2" && m1.Announcements == "A2", "LNCH-05 handled stamps advance");

        // Launcher refresh skipped because _isApplyingLauncherUpdate=true: L and ETag hold
        var m2 = MainViewModel.MergePulseStamps(cur, inc, launcherHandled: false, gameHandled: true, contentHandled: true, annHandled: true);
        Expect(m2.ETag == "etag-1" && m2.Launcher == "L1" && m2.GameManifest == "G2", "LNCH-05 Launcher hold when skipped");

        // Once all handled, all stamps and ETag advance
        var m3 = MainViewModel.MergePulseStamps(m1, inc, launcherHandled: true, gameHandled: true, contentHandled: true, annHandled: true);
        Expect(m3.ETag == "etag-2" && m3.GameManifest == "G2", "LNCH-05 ETag & GameManifest advance after retry succeeds");

        Console.WriteLine("[LNCH-05] LivePulseStamps merge checks OK");
    }

    private static void TestLnch08ClassifyBatchFailure()
    {
        Expect(TelemetryService.ClassifyBatchFailure(400, 1) == TelemetryService.TelemetryBatchFailureAction.DropSingle,
            "LNCH-08 HTTP 400 single report must DropSingle");
        Expect(TelemetryService.ClassifyBatchFailure(400, 3) == TelemetryService.TelemetryBatchFailureAction.IsolateBatch,
            "LNCH-08 HTTP 400 multi report must IsolateBatch");
        Expect(TelemetryService.ClassifyBatchFailure(500, 1) == TelemetryService.TelemetryBatchFailureAction.Backoff,
            "LNCH-08 HTTP 500 must Backoff");
        Expect(TelemetryService.ClassifyBatchFailure(429, 2) == TelemetryService.TelemetryBatchFailureAction.Backoff,
            "LNCH-08 HTTP 429 must Backoff");
        Expect(TelemetryService.ClassifyBatchFailure(0, 1) == TelemetryService.TelemetryBatchFailureAction.Backoff,
            "LNCH-08 network error (0) must Backoff");

        Console.WriteLine("[LNCH-08] ClassifyBatchFailure checks OK");
    }

    private static void TestLnch10SharedBandwidthLimiter()
    {
        long fakeNow = 0;
        const long freq = 1_000_000; // 1 tick = 1 us
        const long capBps = 1_048_576; // 1 MiB/s
        const int chunk = 262_144; // 256 KiB -> 0.25s per chunk

        var limiter = new SharedBandwidthLimiter(capBps, () => Interlocked.Read(ref fakeNow), freq);
        var delays = new TimeSpan[8];
        for (int i = 0; i < 8; i++)
            delays[i] = limiter.ReserveDelay(chunk);

        Expect(delays[0] == TimeSpan.Zero, $"LNCH-10 first chunk immediate, got {delays[0]}");
        Expect(Math.Abs(delays[1].TotalSeconds - 0.25) < 0.005, $"LNCH-10 2nd chunk ~0.25s, got {delays[1].TotalSeconds}");
        Expect(Math.Abs(delays[7].TotalSeconds - 1.75) < 0.005, $"LNCH-10 8th chunk ~1.75s, got {delays[7].TotalSeconds}");
        var ninth = limiter.ReserveDelay(chunk);
        Expect(Math.Abs(ninth.TotalSeconds - 2.00) < 0.005, $"LNCH-10 9th chunk (after 2 MiB) ~2.00s, got {ninth.TotalSeconds}");

        // After idle gap beyond reserved time, no burst debt remains
        Interlocked.Exchange(ref fakeNow, 10_000_000); // t=10s
        Expect(limiter.ReserveDelay(chunk) == TimeSpan.Zero, "LNCH-10 idle reset returns zero delay");

        // Unlimited limiter always returns zero
        var unlimited = new SharedBandwidthLimiter(0, () => 0, freq);
        Expect(unlimited.ReserveDelay(chunk) == TimeSpan.Zero, "LNCH-10 unlimited returns zero delay");

        // Concurrent reservations stay strictly monotonic/non-negative
        var par = new SharedBandwidthLimiter(capBps, () => 0, freq);
        var parDelays = new TimeSpan[8];
        Parallel.For(0, 8, i => parDelays[i] = par.ReserveDelay(chunk));
        Expect(parDelays.All(d => d >= TimeSpan.Zero), "LNCH-10 parallel delays non-negative");
        Expect(Math.Abs(parDelays.Max().TotalSeconds - 1.75) < 0.005, $"LNCH-10 parallel max ~1.75s, got {parDelays.Max().TotalSeconds}");

        Console.WriteLine("[LNCH-10] SharedBandwidthLimiter checks OK");
    }

    private static void TestLnch12ApplyToGameFilesPreservesMonitor()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "shl_lnch12_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            var xmlPath = Path.Combine(tmp, "settings.xml");
            var svc = new GraphicsPresetService();
            var profile = GraphicsPresetService.BuildPreset(GraphicsPresetId.High);
            var mon = new DisplayMonitorInfo
            {
                Index = 2,
                DeviceName = @"\\.\DISPLAY2",
                Width = 2560,
                Height = 1440,
                RefreshHz = 144
            };

            svc.ApplyToGameFiles(
                tmp,
                profile,
                xmlPathOverride: xmlPath,
                monitorDevice: @"\\.\DISPLAY2",
                refreshRateHz: 144,
                targetMonitor: mon);

            var ini = File.ReadAllText(Path.Combine(tmp, "sh2perf.ini"));
            Expect(ini.Contains("monitor=\\\\.\\DISPLAY2", StringComparison.OrdinalIgnoreCase)
                   || ini.Contains("adapter", StringComparison.OrdinalIgnoreCase)
                   || ini.Contains("DISPLAY2", StringComparison.OrdinalIgnoreCase),
                $"LNCH-12 expected selected monitor persisted in sh2perf.ini, got:\n{ini}");
            Expect(ini.Contains("144", StringComparison.Ordinal),
                $"LNCH-12 expected refresh rate 144 persisted in sh2perf.ini, got:\n{ini}");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
        Console.WriteLine("[LNCH-12] GraphicsPresetService monitor/refresh persistence OK");
    }

    private static void TestLnch16SanitizeJsonSecrets()
    {
        var j1 = TelemetryService.Sanitize("{\"relay_key\":\"my-secret-123\",\"ok\":1}");
        Expect(!j1.Contains("my-secret-123", StringComparison.Ordinal), $"LNCH-16 relay_key leaked: {j1}");
        Expect(j1.Contains("\"ok\":1", StringComparison.Ordinal), $"LNCH-16 broke non-secret field: {j1}");

        var j2 = TelemetryService.Sanitize("{\"token\":\"abc.def.ghi\",\"user\":\"ali\"}");
        Expect(!j2.Contains("abc.def.ghi", StringComparison.Ordinal), $"LNCH-16 token leaked: {j2}");
        Expect(j2.Contains("\"user\":\"ali\"", StringComparison.Ordinal), $"LNCH-16 broke user field: {j2}");

        var j3 = TelemetryService.Sanitize("{\"password\":\"a\\\"b secret\"}");
        Expect(!j3.Contains("secret", StringComparison.Ordinal), $"LNCH-16 escaped password leaked: {j3}");

        var j4 = TelemetryService.Sanitize("{\"pwd\":unquoted123}");
        Expect(!j4.Contains("unquoted123", StringComparison.Ordinal) && j4.EndsWith('}'), $"LNCH-16 unquoted json pwd: {j4}");

        var j5 = TelemetryService.Sanitize("'secret':'s3cr3t'");
        Expect(!j5.Contains("s3cr3t", StringComparison.Ordinal), $"LNCH-16 single-quoted secret leaked: {j5}");

        var j6 = TelemetryService.Sanitize("{\"version\":\"1.0.14\",\"ok\":true}");
        Expect(j6 == "{\"version\":\"1.0.14\",\"ok\":true}", $"LNCH-16 altered clean json: {j6}");

        var j7 = TelemetryService.Sanitize("Authorization: Bearer abcdefgh123456 password=pwval");
        Expect(!j7.Contains("abcdefgh123456", StringComparison.Ordinal) && !j7.Contains("pwval", StringComparison.Ordinal),
            $"LNCH-16 regression on header/kv: {j7}");

        Console.WriteLine("[LNCH-16] TelemetryService.Sanitize checks complete");
    }

    private static void TestLnch20InstallDirChangeRequiresVerify()
    {
        Expect(!MainViewModel.DidInstallDirChange(@"C:\Games\SHL", @"c:\games\shl\"),
            "LNCH-20 trailing slash/case should not count as dir change");
        Expect(MainViewModel.DidInstallDirChange(@"C:\Games\SHL", @"D:\Games\SHL_New"),
            "LNCH-20 different folder must count as dir change");
        Expect(MainViewModel.DidInstallDirChange(@"C:\Games\SHL", @"D:\Games\SHL_New\"),
            "LNCH-20 different folder with slash must count as dir change");

        Expect(!MainViewModel.CanDirectLaunch(isGameInstalled: true, hasGameUpdate: false, hasResumableDownload: false, needsGameVerify: true),
            "LNCH-20 direct launch must be blocked when NeedsGameVerify is true");
        Expect(MainViewModel.CanDirectLaunch(isGameInstalled: true, hasGameUpdate: false, hasResumableDownload: false, needsGameVerify: false),
            "LNCH-20 direct launch allowed after verification");
        Expect(MainViewModel.ResolvePrimaryActionLabel(false, false, true, true, false, false) == "بررسی فایل‌های بازی",
            "LNCH-20 button label must prompt file verification");
        Expect(MainViewModel.ResolvePrimaryActionLabel(false, false, true, false, false, false) == "شروع بازی",
            "LNCH-20 button label returns to Play after verification");
        Expect(MainViewModel.ResolveInstalledVersionText(true, true, "1.0.9") == "نیاز به بررسی",
            "LNCH-20 version label shows needs verify");
        Expect(MainViewModel.ResolveInstalledVersionText(true, false, "1.0.9") == "v1.0.9",
            "LNCH-20 version label shows installed version after verify");

        Console.WriteLine("[LNCH-20] Install dir change verification gate OK");
    }

    private static void TestLnch01UpdateSecurityChecks()
    {
        LauncherUpdater.EnsureSecureUpdateUrl("https://updater.alcatrack.ir/api/updates/strongholdlauncher/download-diff", false);
        LauncherUpdater.EnsureSecureUpdateUrl("http://localhost:10507/api/updates/strongholdlauncher/download-diff", true);
        LauncherUpdater.EnsureSecureUpdateUrl("http://127.0.0.1:10507/api/updates/strongholdlauncher/download-diff", true);

        bool threwHttp = false;
        try { LauncherUpdater.EnsureSecureUpdateUrl("http://evil.example/api/updates/x", false); }
        catch (InvalidOperationException) { threwHttp = true; }
        Expect(threwHttp, "LNCH-01 must block non-HTTPS update URL");

        bool threwLocal = false;
        try { LauncherUpdater.EnsureSecureUpdateUrl("http://localhost:10507/api/updates/x", false); }
        catch (InvalidOperationException) { threwLocal = true; }
        Expect(threwLocal, "LNCH-01 must block localhost HTTP when allowInsecureLocalhost=false");

        LauncherUpdater.ValidateDownloadedSize(100, 100);
        bool threwTrunc = false;
        try { LauncherUpdater.ValidateDownloadedSize(50, 100); }
        catch (IOException) { threwTrunc = true; }
        Expect(threwTrunc, "LNCH-01 must reject truncated Content-Length download");

        bool threwEmpty = false;
        try { LauncherUpdater.ValidateDownloadedSize(0, null); }
        catch (IOException) { threwEmpty = true; }
        Expect(threwEmpty, "LNCH-01 must reject empty download");

        // Ed25519 manifest signature hook verification with real keypair
        var tmp = Path.Combine(Path.GetTempPath(), "shl_lnch01_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            var fileA = Path.Combine(tmp, "a.dll");
            File.WriteAllText(fileA, "good-binary");
            var shaA = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fileA))).ToLowerInvariant();
            var (pub, priv) = ManifestSigner.GenerateKeyPair();
            var manifestJson = $"{{\"files\":{{\"a.dll\":\"{shaA}\"}}}}";
            var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
            var sig = ManifestSigner.SignUtf8(manifestJson, priv);

            LauncherUpdater.VerifyExtractedFilesIfSigned(tmp, manifestBytes, sig, pub);

            bool threwBadSig = false;
            var (otherPub, _) = ManifestSigner.GenerateKeyPair();
            try { LauncherUpdater.VerifyExtractedFilesIfSigned(tmp, manifestBytes, sig, otherPub); }
            catch (InvalidDataException) { threwBadSig = true; }
            Expect(threwBadSig, "LNCH-01 must reject invalid Ed25519 signature");

            File.WriteAllText(fileA, "tampered");
            bool threwTampered = false;
            try { LauncherUpdater.VerifyExtractedFilesIfSigned(tmp, manifestBytes, sig, pub); }
            catch (InvalidDataException) { threwTampered = true; }
            Expect(threwTampered, "LNCH-01 must reject tampered file hash");

            File.WriteAllText(fileA, "good-binary");
            File.WriteAllText(Path.Combine(tmp, "extra.dll"), "rogue");
            bool threwExtra = false;
            try { LauncherUpdater.VerifyExtractedFilesIfSigned(tmp, manifestBytes, sig, pub); }
            catch (InvalidDataException) { threwExtra = true; }
            Expect(threwExtra, "LNCH-01 must reject unsigned extra file");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
        Console.WriteLine("[LNCH-01] Update HTTPS, Content-Length & Ed25519 manifest checks OK");
    }

    private static void TestLnch02ApplyUpdateScriptRetryAndRollback()
    {
        var root = Path.Combine(Path.GetTempPath(), "shl lnch02 " + Guid.NewGuid().ToString("N"));
        try
        {
            // Case A: Clean update succeeds, untouched file kept, stage files removed
            var appA = Path.Combine(root, "appA");
            var stageA = Path.Combine(root, "stageA");
            var extA = Path.Combine(stageA, "files");
            Directory.CreateDirectory(appA);
            Directory.CreateDirectory(extA);
            File.WriteAllText(Path.Combine(appA, "a.dll"), "v1");
            File.WriteAllText(Path.Combine(appA, "keep.txt"), "keep");
            File.WriteAllText(Path.Combine(extA, "a.dll"), "v2");
            File.WriteAllText(Path.Combine(extA, "new.dll"), "new");
            File.WriteAllText(Path.Combine(stageA, "patch.zip"), "zip");
            var cmdA = Path.Combine(stageA, "apply_update.cmd");
            File.WriteAllText(cmdA, LauncherUpdater.BuildApplyUpdateScript(999999, extA, appA, Path.Combine(appA, "x.exe"), stageA, maxRetries: 2, relaunch: false), new UTF8Encoding(false));
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{cmdA}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                p.WaitForExit(15000);
                Expect(p.ExitCode == 0, $"LNCH-02 Case A exit 0, got {p.ExitCode}");
            }
            Expect(File.ReadAllText(Path.Combine(appA, "a.dll")) == "v2", "LNCH-02 Case A updated a.dll");
            Expect(File.ReadAllText(Path.Combine(appA, "new.dll")) == "new", "LNCH-02 Case A added new.dll");
            Expect(File.ReadAllText(Path.Combine(appA, "keep.txt")) == "keep", "LNCH-02 Case A preserved keep.txt");
            Expect(!Directory.Exists(extA) && !File.Exists(Path.Combine(stageA, "patch.zip")), "LNCH-02 Case A cleaned staging artifacts");

            // Case B: Locked b.dll forces failure -> a.dll MUST roll back to v1!
            var appB = Path.Combine(root, "appB");
            var stageB = Path.Combine(root, "stageB");
            var extB = Path.Combine(stageB, "files");
            Directory.CreateDirectory(appB);
            Directory.CreateDirectory(extB);
            File.WriteAllText(Path.Combine(appB, "a.dll"), "v1");
            File.WriteAllText(Path.Combine(appB, "b.dll"), "b-v1");
            File.WriteAllText(Path.Combine(extB, "a.dll"), "v2");
            File.WriteAllText(Path.Combine(extB, "b.dll"), "b-v2");
            var cmdB = Path.Combine(stageB, "apply_update.cmd");
            File.WriteAllText(cmdB, LauncherUpdater.BuildApplyUpdateScript(999999, extB, appB, Path.Combine(appB, "x.exe"), stageB, maxRetries: 2, relaunch: false), new UTF8Encoding(false));
            using (var lockStream = new FileStream(Path.Combine(appB, "b.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{cmdB}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                p.WaitForExit(15000);
                Expect(p.ExitCode == 1, $"LNCH-02 Case B exit 1 on lock, got {p.ExitCode}");
            }
            Expect(File.ReadAllText(Path.Combine(appB, "a.dll")) == "v1", $"LNCH-02 Case B rolled back a.dll, got '{File.ReadAllText(Path.Combine(appB, "a.dll"))}'");
            Expect(File.ReadAllText(Path.Combine(appB, "b.dll")) == "b-v1", "LNCH-02 Case B preserved locked b.dll");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
        Console.WriteLine("[LNCH-02] apply_update.cmd retry, rollback & cleanup OK");
    }

    private static void TestLnch03AtomicVerifyAndCommit()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "shl_lnch03_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            var target = Path.Combine(tmp, "sh2perf.asi");
            var tmpExtract = target + ".extract.tmp";
            File.WriteAllText(target, "ORIGINAL-GOOD");
            var goodBytes = Encoding.UTF8.GetBytes("NEW-GOOD");
            var goodSha = Convert.ToHexString(SHA256.HashData(goodBytes)).ToLowerInvariant();

            // Bad hash must NOT overwrite target and MUST delete tmp
            File.WriteAllText(tmpExtract, "CORRUPT");
            bool okBad = DownloadEngine.VerifyAndCommitExtractedAsync(tmpExtract, target, goodSha, CancellationToken.None).GetAwaiter().GetResult();
            Expect(!okBad, "LNCH-03 corrupt extract must fail verification");
            Expect(File.ReadAllText(target) == "ORIGINAL-GOOD", "LNCH-03 existing sh2perf.asi must remain intact on bad hash");
            Expect(!File.Exists(tmpExtract), "LNCH-03 corrupt tmp file must be deleted");

            // Good hash commits atomically and removes tmp
            File.WriteAllBytes(tmpExtract, goodBytes);
            bool okGood = DownloadEngine.VerifyAndCommitExtractedAsync(tmpExtract, target, goodSha, CancellationToken.None).GetAwaiter().GetResult();
            Expect(okGood, "LNCH-03 valid extract must pass verification");
            Expect(File.ReadAllText(target) == "NEW-GOOD", "LNCH-03 valid extract must replace target");
            Expect(!File.Exists(tmpExtract), "LNCH-03 committed tmp file must be gone");

            // WriteBytesAtomicallyAsync leaves no .tmp behind
            var iniPath = Path.Combine(tmp, "sh2perf.ini");
            DownloadEngine.WriteBytesAtomicallyAsync(iniPath, Encoding.UTF8.GetBytes("ok=1"), CancellationToken.None).GetAwaiter().GetResult();
            Expect(File.ReadAllText(iniPath) == "ok=1" && !File.Exists(iniPath + ".tmp"), "LNCH-03 atomic write clean");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
        Console.WriteLine("[LNCH-03] Atomic extract verify & commit OK");
    }

    private static void TestVulkanProbeAndDxvkDiagnostics()
    {
        const uint vk12 = (1u << 22) | (2u << 12);
        const uint vk13 = (1u << 22) | (3u << 12);
        const uint vk14 = (1u << 22) | (4u << 12);

        var arianghDxgi = new List<GpuInfo>
        {
            new() { Name = "Intel(R) UHD Graphics", Vendor = "Intel", VendorId = 0x8086, DeviceId = 0x9BC4, DedicatedVramBytes = 128L * 1024 * 1024, DriverVersion = "26.20.100.7985" },
            new() { Name = "NVIDIA GeForce RTX 2070 Super", Vendor = "NVIDIA", VendorId = 0x10DE, DeviceId = 0x1E91, DedicatedVramBytes = 8L * 1024 * 1024 * 1024, DriverVersion = "30.0.15.1278" }
        };

        // Case 1: Ariangh's exact laptop (RTX 2070 Super missing load_store_op_none & maintenance5, Intel UHD < 1.3)
        var rtxOld = VulkanProbeService.CreateDeviceReport("NVIDIA GeForce RTX 2070 Super", 0x10DE, 0x1E91, 2, vk13, 0, new HashSet<string>());
        var uhdOld = VulkanProbeService.CreateDeviceReport("Intel(R) UHD Graphics", 0x8086, 0x9BC4, 1, vk12, 0, new HashSet<string>());
        var repOld = VulkanProbeService.Evaluate(true, true, [rtxOld, uhdOld], arianghDxgi);
        Expect(!repOld.IsCompatible, "VK-01 Ariangh outdated drivers must be incompatible with v3.1");
        Expect(repOld.IsDxvk24Compatible && repOld.BestAvailableTier == DxvkTier.V2_4 && repOld.FallbackDeviceName == "NVIDIA GeForce RTX 2070 Super",
            $"VK-01 Ariangh must be v2.4 fallback compatible, got v24={repOld.IsDxvk24Compatible} tier={repOld.BestAvailableTier} dev={repOld.FallbackDeviceName}");
        Expect(repOld.HasOnlyOutdatedDriverIssue, "VK-01 flagged as outdated driver");
        Expect(repOld.UserMessageFa != null &&
               repOld.UserMessageFa.Contains("RTX 2070 Super", StringComparison.Ordinal) &&
               repOld.UserMessageFa.Contains("30.0.15.1278", StringComparison.Ordinal) &&
               repOld.UserMessageFa.Contains("VK_KHR_load_store_op_none", StringComparison.Ordinal) &&
               repOld.UserMessageFa.Contains("VK_KHR_maintenance5", StringComparison.Ordinal) &&
               repOld.UserMessageFa.Contains("Vulkan 1.3", StringComparison.Ordinal) &&
               repOld.UserMessageFa.Contains("NVIDIA", StringComparison.Ordinal),
            $"VK-01 expected clear Persian message with GPU/driver/extensions, got:\n{repOld.UserMessageFa}");

        // Case 2: Missing 32-bit SysWOW64 vulkan-1.dll must fail even if 64-bit device is Vulkan 1.4
        var rtx14 = VulkanProbeService.CreateDeviceReport("NVIDIA GeForce RTX 4070 SUPER", 0x10DE, 0x2783, 2, vk14, 0, new HashSet<string>());
        var repNo32 = VulkanProbeService.Evaluate(true, false, [rtx14], arianghDxgi);
        Expect(!repNo32.IsCompatible && !repNo32.IsDxvk24Compatible && repNo32.BestAvailableTier == DxvkTier.None &&
               (repNo32.UserMessageFa?.Contains("SysWOW64", StringComparison.Ordinal) == true),
            "VK-02 missing 32-bit Vulkan loader must fail both tiers");

        // Case 3: Healthy hybrid laptop (old Intel UHD + Vulkan 1.4 RTX) must pass and pick discrete GPU
        var repHybridOk = VulkanProbeService.Evaluate(true, true, [uhdOld, rtx14], arianghDxgi);
        Expect(repHybridOk.IsCompatible && repHybridOk.BestAvailableTier == DxvkTier.V3_1 &&
               repHybridOk.PreferredDeviceName == "NVIDIA GeForce RTX 4070 SUPER" && repHybridOk.StatusBadgeText == "Vulkan 1.4 ✓",
            $"VK-03 healthy hybrid should pass with RTX 4070 SUPER, got ok={repHybridOk.IsCompatible} dev={repHybridOk.PreferredDeviceName} badge={repHybridOk.StatusBadgeText}");

        // Case 4: Vulkan 1.3 with only VK_KHR_load_store_op_none (missing VK_KHR_maintenance5) must fail v3.1 but qualify for v2.4
        var rtxNoM5 = VulkanProbeService.CreateDeviceReport("GPU-NoM5", 0x10DE, 0x1, 2, vk13, 0, new HashSet<string> { "VK_KHR_load_store_op_none" });
        var repNoM5 = VulkanProbeService.Evaluate(true, true, [rtxNoM5], []);
        Expect(!repNoM5.IsCompatible && repNoM5.IsDxvk24Compatible && repNoM5.BestAvailableTier == DxvkTier.V2_4 &&
               (repNoM5.UserMessageFa?.Contains("VK_KHR_maintenance5", StringComparison.Ordinal) == true),
            "VK-04 missing VK_KHR_maintenance5 must fail v3.1 and allow v2.4 fallback");

        // Case 4b: Integrated-only Vulkan 1.2 device fails both v3.1 and v2.4
        var repUhdOnly = VulkanProbeService.Evaluate(true, true, [uhdOld], [arianghDxgi[0]]);
        Expect(!repUhdOnly.IsCompatible && !repUhdOnly.IsDxvk24Compatible && repUhdOnly.BestAvailableTier == DxvkTier.None,
            "VK-04b Vulkan 1.2-only GPU must fail both v3.1 and v2.4");

        // Case 5: CPU software rasterizer alone must not count as compatible hardware
        var cpuSw = VulkanProbeService.CreateDeviceReport("llvmpipe", 0x10005, 0, 4, vk14, 0, new HashSet<string>());
        var repCpu = VulkanProbeService.Evaluate(true, true, [cpuSw], []);
        Expect(!repCpu.IsCompatible && !repCpu.IsDxvk24Compatible && repCpu.BestAvailableTier == DxvkTier.None,
            "VK-05 CPU rasterizer must not satisfy hardware Vulkan check");

        var gtx750Ti = VulkanProbeService.CreateDeviceReport("NVIDIA GeForce GTX 750 Ti", 0x10DE, 0x1380, 2, vk13, 0,
            new HashSet<string> { "VK_KHR_load_store_op_none", "VK_KHR_maintenance5" });
        var rep750Ti = VulkanProbeService.Evaluate(true, true, [gtx750Ti], []);
        var repMixed = VulkanProbeService.Evaluate(true, true, [gtx750Ti, rtx14], []);
        Expect(rep750Ti.IsCompatible, "GTX 750 Ti reproduces the capability report from the affected machine");

        // Dual-DXVK selection, DLL swap and dxvk.conf toggle
        var tmpGame = Path.Combine(Path.GetTempPath(), "shl_dxvk_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpGame);
            File.WriteAllText(Path.Combine(tmpGame, "d3d9.dll"), "ORIG");
            File.WriteAllText(Path.Combine(tmpGame, "dxvk.conf"), "d3d9.presentInterval = 1\nd3d9.cachedWriteOnlyBuffers = True\n");

            // Without the compatibility bundle, the launcher uses native Direct3D 9.
            Expect(MainViewModel.ResolveEffectiveDxvkTier(rep750Ti, tmpGame) == DxvkTier.None,
                "GTX 750 Ti falls back to native without DXVK 2.4.1");
            Expect(MainViewModel.ResolveEffectiveDxvkTier(repOld, tmpGame) == DxvkTier.None, "DXVK-01 no fallback bundle -> None");
            Expect(!GameConfigService.ApplyDxvkVariantIfPresent(tmpGame, DxvkTier.V2_4), "DXVK-02 missing bundle returns false");
            Expect(File.ReadAllText(Path.Combine(tmpGame, "d3d9.dll")) == "ORIG", "DXVK-02 preserves d3d9.dll when bundle missing");

            // With _remaster\dxvk\d3d9_v2.bin & d3d9_v3.bin: Ariangh -> V2_4, RTX 4070 -> V3_1, UHD-only -> None
            var dxvkBundle = Path.Combine(tmpGame, "_remaster", "dxvk");
            Directory.CreateDirectory(dxvkBundle);
            File.WriteAllText(Path.Combine(dxvkBundle, "d3d9_v2.bin"), "DXVK241");
            File.WriteAllText(Path.Combine(dxvkBundle, "d3d9_v3.bin"), "DXVK311");
            Expect(MainViewModel.ResolveEffectiveDxvkTier(repOld, tmpGame) == DxvkTier.V2_4, "DXVK-03 Ariangh with bundle -> V2_4");
            Expect(MainViewModel.ResolveEffectiveDxvkTier(repHybridOk, tmpGame) == DxvkTier.V3_1, "DXVK-04 modern GPU -> V3_1");
            Expect(MainViewModel.ResolveEffectiveDxvkTier(repUhdOnly, tmpGame) == DxvkTier.None, "DXVK-05 Vulkan 1.2-only -> None");

            Expect(MainViewModel.ResolveEffectiveDxvkTier(rep750Ti, tmpGame) == DxvkTier.V2_4,
                "GTX 750 Ti prefers DXVK 2.4.1 despite passing the v3 probe");
            Expect(MainViewModel.ResolveEffectiveDxvkTier(repMixed, tmpGame) == DxvkTier.V3_1,
                "A preferred modern GPU keeps DXVK 3.1.1 even when a GTX 750 Ti is also present");

            // Swap to V2_4
            Expect(GameConfigService.ApplyDxvkVariantIfPresent(tmpGame, DxvkTier.V2_4), "DXVK-06 apply V2_4 succeeds");
            Expect(File.ReadAllText(Path.Combine(tmpGame, "d3d9.dll")) == "DXVK241", "DXVK-06 d3d9.dll switched to v2.4.1");
            var confV2 = File.ReadAllText(Path.Combine(tmpGame, "dxvk.conf"));
            Expect(confV2.Contains("d3d9.cachedDynamicBuffers = True", StringComparison.Ordinal) &&
                   !confV2.Contains("d3d9.cachedWriteOnlyBuffers", StringComparison.Ordinal),
                $"DXVK-06 dxvk.conf switched to cachedDynamicBuffers, got:\n{confV2}");

            // Swap back to V3_1
            Expect(GameConfigService.ApplyDxvkVariantIfPresent(tmpGame, DxvkTier.V3_1), "DXVK-07 apply V3_1 succeeds");
            Expect(File.ReadAllText(Path.Combine(tmpGame, "d3d9.dll")) == "DXVK311", "DXVK-07 d3d9.dll switched back to v3.1.1");
            var confV3 = File.ReadAllText(Path.Combine(tmpGame, "dxvk.conf"));
            Expect(confV3.Contains("d3d9.cachedWriteOnlyBuffers = True", StringComparison.Ordinal) &&
                   !confV3.Contains("d3d9.cachedDynamicBuffers", StringComparison.Ordinal),
                $"DXVK-07 dxvk.conf switched back to cachedWriteOnlyBuffers, got:\n{confV3}");

            // Missing key edge case appends cleanly
            var confNoKey = Path.Combine(tmpGame, "dxvk_nokey.conf");
            File.WriteAllText(confNoKey, "d3d9.presentInterval = 1");
            GameConfigService.UpdateDxvkConfForTier(confNoKey, DxvkTier.V2_4);
            Expect(File.ReadAllText(confNoKey).Contains("d3d9.cachedDynamicBuffers = True", StringComparison.Ordinal),
                "DXVK-08 missing key appends cachedDynamicBuffers");

            // CRLF (\r\n) dxvk.conf must replace cachedWriteOnlyBuffers cleanly without keeping both keys
            // and comment out v3-only keys (enableMemoryDefrag / latencySleep) for DXVK v2.4.1.
            var confCrlf = Path.Combine(tmpGame, "dxvk_crlf.conf");
            File.WriteAllText(confCrlf, "d3d9.presentInterval = 1\r\nd3d9.maxAvailableMemory = 4096\r\ndxvk.enableMemoryDefrag = True\r\nd3d9.cachedWriteOnlyBuffers = True\r\ndxvk.latencySleep = False\r\nd3d9.dpiAware = False\r\n");
            GameConfigService.UpdateDxvkConfForTier(confCrlf, DxvkTier.V2_4);
            var crlfV2 = File.ReadAllText(confCrlf);
            Expect(crlfV2.Contains("d3d9.cachedDynamicBuffers = True", StringComparison.Ordinal) &&
                   crlfV2.Contains("d3d9.maxAvailableMemory = 2048", StringComparison.Ordinal) &&
                   !crlfV2.Contains("d3d9.cachedWriteOnlyBuffers", StringComparison.Ordinal) &&
                   !System.Text.RegularExpressions.Regex.IsMatch(crlfV2, @"(?im)^[ \t]*dxvk\.(?:enableMemoryDefrag|latencySleep)[ \t]*="),
                $"DXVK-09 CRLF switch to V2_4 left duplicate, uncapped memory, or v3-only key:\n{crlfV2}");
            GameConfigService.UpdateDxvkConfForTier(confCrlf, DxvkTier.V3_1);
            var crlfV3 = File.ReadAllText(confCrlf);
            Expect(crlfV3.Contains("d3d9.cachedWriteOnlyBuffers = True", StringComparison.Ordinal) &&
                   !crlfV3.Contains("d3d9.cachedDynamicBuffers", StringComparison.Ordinal) &&
                   System.Text.RegularExpressions.Regex.IsMatch(crlfV3, @"(?im)^dxvk\.enableMemoryDefrag = True") &&
                   System.Text.RegularExpressions.Regex.IsMatch(crlfV3, @"(?im)^dxvk\.latencySleep = False"),
                $"DXVK-10 CRLF switch back to V3_1 left duplicate key or failed to restore v3-only keys:\n{crlfV3}");

            // Benchmark VRAM must prefer the 64-bit launcher reading over 32-bit DXGI's 3072 MB cap.
            Expect(PerfTelemetryService.ResolveBenchmarkVramMb(3072, 12579766272L) == 11997,
                "VRAM-01 prefers 64-bit launcher 12GB VRAM over 32-bit DXGI 3072MB cap");
            Expect(PerfTelemetryService.ResolveBenchmarkVramMb(3072, 6L * 1024 * 1024 * 1024) == 6144,
                "VRAM-02 prefers 64-bit launcher 6GB VRAM over 32-bit DXGI 3072MB cap");
            Expect(PerfTelemetryService.ResolveBenchmarkVramMb(3072, 0) == 3072,
                "VRAM-03 falls back to benchmark VRAM when launcher VRAM is unavailable");
        }
        finally
        {
            try { Directory.Delete(tmpGame, recursive: true); } catch { }
        }

        // Case 6: Live native probe on the current dev machine (sanity check P/Invoke struct layout)
        var live = VulkanProbeService.Probe([]);
        Console.WriteLine($"[VK-LIVE] Compatible={live.IsCompatible} Loader={live.LoaderVersionText} L64={live.HasLoader64} L32={live.HasLoader32} Err={live.ProbeError ?? "none"} Devices={live.Devices.Count}");
        foreach (var d in live.Devices)
            Console.WriteLine($"[VK-LIVE]   {d.Name} ({d.DeviceType}, API={d.ApiVersionText}, LoadStoreOpNone={d.HasLoadStoreOpNone}, Maintenance5={d.HasMaintenance5}, Ok={d.IsDxvkCompatible})");
        Expect(live.HasLoader64 && live.ProbeError == null, $"VK-06 live Vulkan probe failed: {live.ProbeError}");

        // Case 7: GameCrashMonitorService.AnalyzeDxvkLogText on error-23.txt snippet
        const string err23Log = """
            info:  Game: StrongholdLegends.exe
            info:  DXVK: v3.1.1
            info:  Found device: NVIDIA GeForce RTX 2070 Super (NVIDIA 512.78.0)
            info:    Skipping: Device does not support required feature 'khrLoadStoreOpNone' (extension: VK_KHR_load_store_op_none)
            info:  Found device: Intel(R) UHD Graphics ( 0.401.3889)
            info:    Skipping: Device does not support Vulkan 1.3
            warn:  DXVK: No adapters found. Please check your device filter settings
            warn:  and Vulkan drivers. A Vulkan 1.3 capable setup is required.
            """;
        var aErr23 = GameCrashMonitorService.AnalyzeDxvkLogText(err23Log);
        Expect(aErr23.HasError && aErr23.NoAdapter &&
               (aErr23.Detail?.Contains("RTX 2070 Super", StringComparison.Ordinal) == true) &&
               (aErr23.Detail?.Contains("khrLoadStoreOpNone", StringComparison.Ordinal) == true) &&
               (aErr23.Detail?.Contains("Intel(R) UHD Graphics", StringComparison.Ordinal) == true),
            $"VK-07 AnalyzeDxvkLogText failed on error-23 log: err={aErr23.HasError} noAdapter={aErr23.NoAdapter} detail={aErr23.Detail}");

        // Case 8: Healthy hybrid laptop log (Intel skipped, RTX succeeds) must NOT be flagged
        const string healthyHybridLog = """
            info:  Game: StrongholdLegends.exe
            info:  DXVK: v3.1.1
            info:  Found device: Intel(R) UHD Graphics ( 0.401.3889)
            info:    Skipping: Device does not support Vulkan 1.3
            info:  Found device: NVIDIA GeForce RTX 4070 SUPER (NVIDIA 616.92.0)
            info:  D3D9: VK_FORMAT_D16_UNORM_S8_UINT -> VK_FORMAT_D24_UNORM_S8_UINT
            """;
        var aHealthy = GameCrashMonitorService.AnalyzeDxvkLogText(healthyHybridLog);
        Expect(!aHealthy.HasError && !aHealthy.NoAdapter,
            $"VK-08 healthy hybrid log falsely flagged: err={aHealthy.HasError} noAdapter={aHealthy.NoAdapter} detail={aHealthy.Detail}");

        // Case 9: Standard DXVK err: line still sets HasError=true and NoAdapter=false
        var aStdErr = GameCrashMonitorService.AnalyzeDxvkLogText("err:   DxvkDevice: WaitForIdle failed");
        Expect(aStdErr.HasError && !aStdErr.NoAdapter && !aStdErr.DeviceLost, "VK-09 standard err: must set HasError only");
        var aDeviceLost = GameCrashMonitorService.AnalyzeDxvkLogText(
            "err:   DxvkSubmissionQueue: Command submission failed: VK_ERROR_DEVICE_LOST");
        Expect(aDeviceLost.HasError && aDeviceLost.DeviceLost && !aDeviceLost.NoAdapter,
            "A lost Vulkan device can trigger fallback independently of no-adapter detection");

        // Case 10: GpuPreferenceService merge & eligibility rules
        Expect(!GpuPreferenceService.ShouldApplyHighPerformance([arianghDxgi[1]]), "GPU-01 single GPU skipped");
        Expect(!GpuPreferenceService.ShouldApplyHighPerformance([arianghDxgi[0]]), "GPU-02 integrated-only skipped");
        Expect(GpuPreferenceService.ShouldApplyHighPerformance(arianghDxgi), "GPU-03 hybrid laptop enabled");
        Expect(GpuPreferenceService.MergeHighPerformanceValue(null) == "GpuPreference=2;", "GPU-04 null -> 2");
        Expect(GpuPreferenceService.MergeHighPerformanceValue("GpuPreference=0;") == "GpuPreference=2;", "GPU-05 0 -> 2");
        Expect(GpuPreferenceService.MergeHighPerformanceValue("SwapEffectUpgradeEnable=1;GpuPreference=0;") == "SwapEffectUpgradeEnable=1;GpuPreference=2;", "GPU-06 preserves other flags");
        Expect(GpuPreferenceService.MergeHighPerformanceValue("AutoHDREnable=0;") == "AutoHDREnable=0;GpuPreference=2;", "GPU-07 appends when absent");
        Expect(GpuPreferenceService.MergeHighPerformanceValue("GpuPreference=2;") == null, "GPU-08 already 2 -> null");
        Expect(GpuPreferenceService.MergeHighPerformanceValue("GpuPreference=1;") == null, "GPU-09 preserves explicit 1");

        Console.WriteLine("[VK/GPU] VulkanProbeService, DXVK log analysis & GpuPreferenceService checks OK");
    }

    private static void TestGameDiagnosticsService()
    {
        // Case 1: Clean healthy session log -> 0 anomalies, parsed display + uiScale atlases
        const string goodSh2 = """
            display: PerMonitorV2 DPI set=1 (err=0, awareness=2 [0=unaware,1=system,2=permon])
            dxrenderer.dll texture loads: hooked, ui cache on
            ui scale: on (UI pictures bigger than their originals keep their layout)
            persian: init ok (lang=fa)
            display: primary adapter=0 device=\\.\DISPLAY1 bounds=(0,0 1920x1080) windowed=0 mode=1920x1080 reqHz=144 -> finalHz=144
            dxvk lock bypass: verified DXVK v2.4.1 [device+0x430]=4
            ui scale: interface\images.png 4x (4096 x 4096, original 1024 x 1024)
            ui scale: first rectangle scaled 4x
            ui scale: interface\avatars.png 2x (2048 x 1024, original 1024 x 512)
            fastpost: 1x post/HUD target 1920x1080 (ds fmt=75, msaa=0)
            """;
        const string goodD3d9 = """
            info:  DXVK: v2.4.1
            info:    d3d9.cachedDynamicBuffers = True
            info:  Device : NVIDIA GeForce RTX 2070 Super
            info:  Driver : NVIDIA 621.47.0
            """;
        var repGood = GameDiagnosticsService.AnalyzeLogTexts(goodSh2, goodD3d9, @"C:\Games\Stronghold Legends");
        Expect(repGood.Anomalies.Count == 0 && repGood.DxrendererHooked && repGood.UiScaleOn && repGood.UiScaleFirstRectScaled &&
               repGood.UiScaleAtlases.Count == 2 && repGood.ParsedResW == 1920 && repGood.ParsedResH == 1080 &&
               repGood.ParsedRefreshHz == 144 && repGood.DxvkVersion == "v2.4.1" && repGood.DxvkLockBypass == "v2.4.1",
            $"DIAG-01 healthy session parse failed: anomalies={repGood.AnomalySignature} res={repGood.ParsedResW}x{repGood.ParsedResH}@{repGood.ParsedRefreshHz}");

        // Case 2: Non-ASCII path + missing uiScale atlases + duplicate DXVK cache flags
        const string badSh2 = """
            dxrenderer.dll texture loads: hooked, ui cache on
            ui scale: on (UI pictures bigger than their originals keep their layout)
            persian: init ok (lang=fa)
            """;
        const string badD3d9 = """
            info:  DXVK: v2.4.1
            info:    d3d9.cachedWriteOnlyBuffers = True
            info:    d3d9.cachedDynamicBuffers = True
            """;
        var repBad = GameDiagnosticsService.AnalyzeLogTexts(badSh2, badD3d9, @"C:\Users\آرین\Games\Stronghold Legends");
        Expect(repBad.HasNonAsciiPath &&
               repBad.Anomalies.Contains("NON_ASCII_PATH") &&
               repBad.Anomalies.Contains("UISCALE_NO_ATLAS_SCALED") &&
               repBad.Anomalies.Contains("DXVK_DUAL_CACHE_FLAGS"),
            $"DIAG-02 anomalies mismatch: {repBad.AnomalySignature}");

        // Case 3: Path redaction hides Windows username and tags non-ASCII
        var redacted = GameDiagnosticsService.RedactPath(@"C:\Users\آرین\Games\Stronghold Legends");
        Expect(!redacted.Contains("آرین", StringComparison.Ordinal) && redacted.Contains("<user>", StringComparison.Ordinal) &&
               redacted.Contains("[NON_ASCII]", StringComparison.Ordinal),
            $"DIAG-03 RedactPath failed: {redacted}");

        // Case 4: Dashboard diagnostics policy gating
        var polOff = new ApiClient.DiagnosticsPolicyDto { CollectAll = false, AutoAnomalies = false };
        var polAuto = new ApiClient.DiagnosticsPolicyDto { CollectAll = false, AutoAnomalies = true };
        var polAll = new ApiClient.DiagnosticsPolicyDto { CollectAll = true, AutoAnomalies = false };
        var polUser = new ApiClient.DiagnosticsPolicyDto { CollectAll = false, AutoAnomalies = false, CollectUsers = ["Ariangh"] };
        var polDev = new ApiClient.DiagnosticsPolicyDto { CollectAll = false, AutoAnomalies = false, CollectDevices = ["dev123"] };

        Expect(!GameCrashMonitorService.EvaluatePolicyUpload(polOff, "Ariangh", "dev123", repBad).Upload, "DIAG-04 off skips even anomalies");
        Expect(!GameCrashMonitorService.EvaluatePolicyUpload(polAuto, "other", "other", repGood).Upload, "DIAG-05 auto skips clean session");
        Expect(GameCrashMonitorService.EvaluatePolicyUpload(polAuto, "other", "other", repBad) is { Upload: true, TargetedByPolicy: false }, "DIAG-06 auto uploads anomaly");
        Expect(GameCrashMonitorService.EvaluatePolicyUpload(polAll, "other", "other", repGood) is { Upload: true, TargetedByPolicy: true }, "DIAG-07 collectAll uploads clean session");
        Expect(GameCrashMonitorService.EvaluatePolicyUpload(polUser, "ariangh", "other", repGood) is { Upload: true, TargetedByPolicy: true }, "DIAG-08 target user case-insensitive");
        Expect(GameCrashMonitorService.EvaluatePolicyUpload(polDev, "other", "DEV123", repGood) is { Upload: true, TargetedByPolicy: true }, "DIAG-09 target device case-insensitive");
        Expect(GameCrashMonitorService.EvaluatePolicyUpload(null, "other", "other", repGood) is { Upload: false }, "DIAG-10 null policy skips clean session");
        Expect(GameCrashMonitorService.EvaluatePolicyUpload(null, "other", "other", repBad) is { Upload: true, TargetedByPolicy: false }, "DIAG-11 null policy defaults autoAnomalies=true");

        // Case 5: DXVK v3.1.1 log format ("Found device:" + multi-space "Driver   :")
        const string v3D3d9 = """
            info:  DXVK: v3.1.1
            info:  Found device: NVIDIA GeForce RTX 4070 SUPER (NVIDIA 616.92.0)
            info:    Driver   : NVIDIA 616.92.0
            info:    d3d9.cachedWriteOnlyBuffers = True
            """;
        var repV3 = GameDiagnosticsService.AnalyzeLogTexts(goodSh2, v3D3d9, @"C:\Games\Stronghold Legends");
        Expect(repV3.DxvkAdapter.Contains("RTX 4070 SUPER", StringComparison.Ordinal) &&
               repV3.DxvkDriver == "NVIDIA 616.92.0",
            $"DIAG-12 DXVK v3.1.1 adapter/driver parse failed: adapter='{repV3.DxvkAdapter}' driver='{repV3.DxvkDriver}'");

        Console.WriteLine("[DIAG] GameDiagnosticsService checks OK");
    }

    private static void TestBaselineGraphicsXmlDefaults()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "shl_xml_base_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Case 1: Fresh install creates full 26-tag baseline XML
            var freshXml = Path.Combine(tmpDir, "fresh.xml");
            Expect(GraphicsPresetService.ApplyBaselineGraphicsXmlDefaults(freshXml), "XML-01 fresh baseline write succeeds");
            var freshDoc = System.Xml.Linq.XDocument.Load(freshXml);
            Expect(freshDoc.Root?.Element("drawGrass")?.Attribute("enabled")?.Value == "false" &&
                   freshDoc.Root?.Element("cloudShadow")?.Attribute("enabled")?.Value == "false" &&
                   freshDoc.Root?.Element("drawArrowTrails")?.Attribute("enabled")?.Value == "false" &&
                   freshDoc.Root?.Element("bloomEnabled")?.Attribute("enabled")?.Value == "true" &&
                   freshDoc.Root?.Element("enhancedWater")?.Attribute("enabled")?.Value == "true" &&
                   freshDoc.Root?.Element("waterSetting")?.Attribute("value")?.Value == "2" &&
                   freshDoc.Root?.Element("particleLevel")?.Attribute("value")?.Value == "2" &&
                   freshDoc.Root?.Element("snow")?.Attribute("enabled")?.Value == "true" &&
                   freshDoc.Root?.Element("gfxLevel")?.Attribute("value")?.Value == "5" &&
                   freshDoc.Root?.Element("settingsDialog")?.Attribute("enabled")?.Value == "false" &&
                   freshDoc.Root?.Element("resolution")?.Attribute("format")?.Value == "X8R8G8B8" &&
                   freshDoc.Root?.Elements().Count() == 27,
                $"XML-01 fresh XML mismatch (count={freshDoc.Root?.Elements().Count()})");

            // Case 2: Existing Ariangh-style XML gets baseline flags + X8R8G8B8 while keeping resolution/refresh/multiSamples
            var existXml = Path.Combine(tmpDir, "existing.xml");
            File.WriteAllText(existXml, """
                <graphicssettings>
                  <resolution width="1920" height="1080" format="R5G6B5" refreshRate="144" />
                  <multiSamples value="3" />
                  <drawGrass enabled="true" />
                  <cloudShadow enabled="true" />
                  <settingsDialog enabled="true" />
                  <gfxLevel value="4" />
                </graphicssettings>
                """);
            Expect(GraphicsPresetService.ApplyBaselineGraphicsXmlDefaults(existXml), "XML-02 migration succeeds");
            var migDoc = System.Xml.Linq.XDocument.Load(existXml);
            var res = migDoc.Root?.Element("resolution");
            Expect(res?.Attribute("width")?.Value == "1920" &&
                   res?.Attribute("height")?.Value == "1080" &&
                   res?.Attribute("refreshRate")?.Value == "144" &&
                   res?.Attribute("format")?.Value == "X8R8G8B8" &&
                   migDoc.Root?.Element("multiSamples")?.Attribute("value")?.Value == "3" &&
                   migDoc.Root?.Element("drawGrass")?.Attribute("enabled")?.Value == "false" &&
                   migDoc.Root?.Element("cloudShadow")?.Attribute("enabled")?.Value == "false" &&
                   migDoc.Root?.Element("settingsDialog")?.Attribute("enabled")?.Value == "false" &&
                   migDoc.Root?.Element("gfxLevel")?.Attribute("value")?.Value == "5" &&
                   migDoc.Root?.Element("snow")?.Attribute("enabled")?.Value == "true",
                "XML-02 existing XML migration failed");
            Expect(File.Exists(existXml + ".launcher_orig"), "XML-02 original backup preserved");

            Console.WriteLine("[XML] Baseline GraphicsSettings.xml defaults & migration OK");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestRemasterStabilityFixes()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "shl_stab_fixes_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1) UpdateDxvkConfForTier deduplicates multiple active cached*Buffers lines
            var confPath = Path.Combine(tmpDir, "dxvk.conf");
            File.WriteAllText(confPath, """
                # d3d9.cachedDynamicBuffers = False
                d3d9.cachedDynamicBuffers = True
                d3d9.cachedWriteOnlyBuffers = True
                d3d9.cachedDynamicBuffers = True
                d3d9.customVendorId = 1002
                d3d9.forceSampleRateShading = True
                """);
            GameConfigService.UpdateDxvkConfForTier(confPath, DxvkTier.V2_4);
            var confAfter = File.ReadAllText(confPath);
            int dynCount = System.Text.RegularExpressions.Regex.Matches(confAfter, @"(?im)^d3d9\.cachedDynamicBuffers\s*=").Count;
            int woCount = System.Text.RegularExpressions.Regex.Matches(confAfter, @"(?im)^d3d9\.cachedWriteOnlyBuffers\s*=").Count;
            Expect(dynCount == 1 && woCount == 0 && confAfter.Contains("# d3d9.cachedDynamicBuffers = False"),
                $"FIX-01 UpdateDxvkConfForTier dedup failed (dyn={dynCount}, wo={woCount}):\n{confAfter}");

            // 2) EnsureCompleteSh2PerfIni adds safe defaults without clobbering existing keys
            //    and forces lockstep-critical simulation flags to identical values across all clients.
            var iniPath = Path.Combine(tmpDir, "sh2perf.ini");
            File.WriteAllText(iniPath, """
                [graphics]
                ss_mode=2
                [modelcache]
                enabled=1
                [engine]
                sim_reimpl=0
                sim_parallel=0
                """);
            Expect(GameConfigService.EnsureCompleteSh2PerfIni(tmpDir), "FIX-02 EnsureCompleteSh2PerfIni reports modified");
            var iniAfter = File.ReadAllText(iniPath);
            Expect(GameConfigService.GetIniValue(iniAfter, "modelcache", "enabled") == "1" &&
                   GameConfigService.GetIniValue(iniAfter, "lazytextures", "enabled") == "0" &&
                   GameConfigService.GetIniValue(iniAfter, "diagnostics", "resources") == "0" &&
                   GameConfigService.GetIniValue(iniAfter, "diagnostics", "freezewatch") == "0" &&
                   GameConfigService.GetIniValue(iniAfter, "uiscale", "enabled") == "1" &&
                   GameConfigService.GetIniValue(iniAfter, "engine", "fastpost") == "1" &&
                   GameConfigService.GetIniValue(iniAfter, "engine", "simfast") == "1" &&
                   GameConfigService.GetIniValue(iniAfter, "engine", "sim_parallel") == "1" &&
                   GameConfigService.GetIniValue(iniAfter, "engine", "sim_reimpl") == "1" &&
                   GameConfigService.GetIniValue(iniAfter, "engine", "sim_reimpl_e_mask") == "127",
                $"FIX-02 EnsureCompleteSh2PerfIni values wrong:\n{iniAfter}");
            Expect(!GameConfigService.EnsureCompleteSh2PerfIni(tmpDir), "FIX-02 EnsureCompleteSh2PerfIni is idempotent");

            // 3) Diagnostics: deduped driver string, SSAA_VK_HOOK_MISSED, INI_MISSING_CORE_SECTIONS, DXVK_DUPLICATE_CACHE_KEY, native mode
            Expect(GameDiagnosticsService.FormatAdapterWithDriver("NVIDIA GeForce RTX 4070 SUPER (NVIDIA 616.92.0)", "NVIDIA 616.92.0")
                   == "NVIDIA GeForce RTX 4070 SUPER (NVIDIA 616.92.0)",
                "FIX-03 FormatAdapterWithDriver must not duplicate driver suffix");
            Expect(GameDiagnosticsService.FormatAdapterWithDriver("NVIDIA GeForce RTX 2070 Super", "NVIDIA 621.47.0")
                   == "NVIDIA GeForce RTX 2070 Super (NVIDIA 621.47.0)",
                "FIX-03 FormatAdapterWithDriver appends missing driver suffix");

            const string arianghSh2 = """
                d3d9 mode: native (0 bytes)
                ssaa: Vulkan selective sample-shading hook installed (iat=1 vkInst=0 vkDev=0 | trees=0.50 terrain=0.50 water=0.00 ffp=0.00 objects=0.00)
                ssaa: WARNING - Vulkan hooks saw 0 calls
                dxrenderer.dll texture loads: hooked, ui cache on
                ui scale: on
                """;
            var repMiss = GameDiagnosticsService.AnalyzeLogTexts(arianghSh2, null, @"C:\Games\SHL");
            GameDiagnosticsService.AnalyzeConfigTexts(repMiss, "[graphics]\nss_mode=2\n",
                "d3d9.cachedDynamicBuffers = True\nd3d9.cachedDynamicBuffers = True\nd3d9.forceSampleRateShading = True\n");
            Expect(repMiss.D3d9Mode == "native" &&
                   repMiss.Anomalies.Contains("SSAA_VK_HOOK_MISSED") &&
                   repMiss.Anomalies.Contains("INI_MISSING_CORE_SECTIONS") &&
                   repMiss.Anomalies.Contains("DXVK_DUPLICATE_CACHE_KEY"),
                $"FIX-04 new diagnostics mismatch: mode={repMiss.D3d9Mode} anomalies={repMiss.AnomalySignature}");

            // 4) AMDVLK crash detection + Win7 exit code
            Expect(GameCrashMonitorService.DescribeExitCode(unchecked((int)0xC0000139)) == "ENTRYPOINT_NOT_FOUND",
                "FIX-05 0xC0000139 must map to ENTRYPOINT_NOT_FOUND");
            Expect(GameCrashMonitorService.DetectAmdVlkShadowCrash(
                "Faulting module name: amdvlk32.dll, version: 31.0.12027.9001",
                "ssshadow: first active frame! ds=1920x1080 fmt=75 msaa=2",
                out _), "FIX-06 DetectAmdVlkShadowCrash detects arshin signature");
            Expect(!GameCrashMonitorService.DetectAmdVlkShadowCrash(
                "Faulting module name: nvoglv32.dll",
                "ssshadow: first active frame! ds=1920x1080 fmt=75 msaa=2",
                out _), "FIX-06 DetectAmdVlkShadowCrash ignores NVIDIA crashes");

            // 5) SetNativeD3d9Mode toggle & restore + ApplySafeFallbackOverrides
            var d3d9Path = Path.Combine(tmpDir, "d3d9.dll");
            var xmlPath = Path.Combine(tmpDir, "gfx.xml");
            File.WriteAllText(d3d9Path, "fake-dxvk");
            File.WriteAllText(xmlPath, "<graphicssettings><multiSamples value=\"3\" /></graphicssettings>");
            Expect(GameConfigService.SetNativeD3d9Mode(tmpDir, true) && !File.Exists(d3d9Path) &&
                   File.Exists(Path.Combine(tmpDir, "_remaster", "dxvk", "d3d9_active_backup.bin")),
                "FIX-07 SetNativeD3d9Mode enable backs up and removes d3d9.dll");
            GraphicsPresetService.ApplySafeFallbackOverrides(tmpDir, isNativeD3d9: true, isLegacyAmd: true, xmlPathOverride: xmlPath);
            var safeIni = File.ReadAllText(iniPath);
            var safeConf = File.ReadAllText(confPath);
            var safeXml = System.Xml.Linq.XDocument.Load(xmlPath);
            Expect(GameConfigService.GetIniValue(safeIni, "graphics", "ss_mode") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "ssaa", "enabled") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "uicache", "keepmb") == "256" &&
                   GameConfigService.GetIniValue(safeIni, "textures", "lodbias") == "0.00" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "tree_v2") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "tree_natural") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "tree_v3") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "terrain_v2") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "pom_v2") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "castle_weather") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "water_p4") == "1" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "water_v2") == "1" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "high_lod_mode") == "0" &&
                   GameConfigService.GetIniValue(safeIni, "graphics", "normal_mode") == "1" &&
                   safeConf.Contains("# d3d9.customVendorId = 1002") &&
                   safeConf.Contains("d3d9.forceSampleRateShading = False") &&
                   safeXml.Root?.Element("multiSamples")?.Attribute("value")?.Value == "0",
                "FIX-08 ApplySafeFallbackOverrides applies native/AMD safe settings");
            Expect(GameConfigService.SetNativeD3d9Mode(tmpDir, false) && File.Exists(d3d9Path),
                "FIX-07 SetNativeD3d9Mode disable restores d3d9.dll");

            // 6) DNS DoH IPv4 validation & parser
            Expect(ApiClient.IsPublicIpv4(System.Net.IPAddress.Parse("185.143.234.10")), "FIX-09 public IPv4 accepted");
            Expect(!ApiClient.IsPublicIpv4(System.Net.IPAddress.Parse("127.0.0.1")) &&
                   !ApiClient.IsPublicIpv4(System.Net.IPAddress.Parse("10.0.0.5")) &&
                   !ApiClient.IsPublicIpv4(System.Net.IPAddress.Parse("192.168.1.1")) &&
                   !ApiClient.IsPublicIpv4(System.Net.IPAddress.Parse("100.64.0.1")),
                "FIX-09 private/loopback/CGNAT IPv4 rejected");
            const string dohJson = """
                {"Status":0,"Answer":[
                  {"name":"updater.alcatrack.ir.","type":5,"data":"edge.example."},
                  {"name":"edge.example.","type":1,"data":"127.0.0.1"},
                  {"name":"edge.example.","type":1,"data":"185.143.234.10"}
                ]}
                """;
            var parsedIps = ApiClient.ParseDohIpv4Response(dohJson);
            Expect(parsedIps.Length == 1 && parsedIps[0].ToString() == "185.143.234.10",
                "FIX-10 ParseDohIpv4Response filters to public A records only");

            // 7) Missing Vulkan and hardware with incompatible Vulkan both use the native renderer.
            var noVk = new VulkanCompatibilityReport { HasLoader32 = false, IsCompatible = false, IsDxvk24Compatible = false };
            var hasVk = new VulkanCompatibilityReport
            {
                HasLoader32 = true,
                IsCompatible = false,
                IsDxvk24Compatible = false,
                Devices = [new VulkanDeviceReport { Name = "RX 580", DeviceType = "Discrete" }]
            };
            Expect(MainViewModel.ResolveEffectiveDxvkTier(noVk, tmpDir) == DxvkTier.None &&
                   MainViewModel.ResolveEffectiveDxvkTier(hasVk, tmpDir) == DxvkTier.None,
                "FIX-11 Native renderer is available even when Vulkan enumerates incompatible hardware");

            // 8) Radeon HD 5450 (512MB) recommendation & Low-VRAM Native fallback overrides
            var hd5450Profile = GraphicsPresetService.GetSimulatedProfiles().First(p => p.Id == "potato_hd5450").Profile!;
            var hd5450Rec = GraphicsPresetService.Recommend(hd5450Profile);
            Expect(hd5450Rec.Preset == GraphicsPresetId.Potato && hd5450Rec.Profile.BloomMode == 3 &&
                   hd5450Rec.Profile.LightV2 && hd5450Rec.Profile.ReliefP6 && hd5450Rec.Profile.ShadowResolution == 1024 &&
                   !hd5450Rec.Profile.TreeNatural && hd5450Rec.Profile.LodBias == 0.00f && hd5450Rec.Profile.UiCacheKeepMb == 128,
                "FIX-12 HD 5450 recommends Compatibility (Potato) preset with low-VRAM shimmer-free defaults");
            GraphicsPresetService.ApplySafeFallbackOverrides(tmpDir, isNativeD3d9: true, isLegacyAmd: true, xmlPathOverride: xmlPath, isLowVram: true);
            var lowVramIni = File.ReadAllText(iniPath);
            Expect(GameConfigService.GetIniValue(lowVramIni, "graphics", "bloom_mode") == "3" &&
                   GameConfigService.GetIniValue(lowVramIni, "graphics", "light_v2") == "1" &&
                   GameConfigService.GetIniValue(lowVramIni, "graphics", "relief_p6") == "1" &&
                   GameConfigService.GetIniValue(lowVramIni, "shadows", "resolution") == "1024" &&
                   GameConfigService.GetIniValue(lowVramIni, "uicache", "keepmb") == "128" &&
                   GameConfigService.GetIniValue(lowVramIni, "native", "low_vram") == "1",
                "FIX-12b ApplySafeFallbackOverrides applies low-VRAM settings cleanly");

            // 8b) Original / Classic preset writes startoriginal=1 and switching back clears it to 0
            var origSvc = new GraphicsPresetService();
            var origPreset = GraphicsPresetService.BuildPreset(GraphicsPresetId.Original);
            origSvc.ApplyToGameFiles(tmpDir, origPreset, xmlPathOverride: xmlPath);
            var origModeIni = File.ReadAllText(iniPath);
            Expect(origPreset.StartOriginal &&
                   GameConfigService.GetIniValue(origModeIni, "textureswap", "enabled") == "1" &&
                   GameConfigService.GetIniValue(origModeIni, "textureswap", "startoriginal") == "1" &&
                   GameConfigService.GetIniValue(origModeIni, "textureswap", "orig_direct") == "1" &&
                   GameConfigService.GetIniValue(origModeIni, "graphics", "light_v2") == "0" &&
                   GameConfigService.GetIniValue(origModeIni, "graphics", "ss_mode") == "0",
                "ORIG-01 Original preset writes startoriginal=1, orig_direct=1 and disables remaster flags");
            GraphicsPresetService.ApplySafeFallbackOverrides(tmpDir, isNativeD3d9: true, isLegacyAmd: false, xmlPathOverride: xmlPath, isLowVram: true);
            var origNativeIni = File.ReadAllText(iniPath);
            Expect(GameConfigService.GetIniValue(origNativeIni, "textureswap", "startoriginal") == "1" &&
                   GameConfigService.GetIniValue(origNativeIni, "textureswap", "orig_direct") == "1",
                "ORIG-02 ApplySafeFallbackOverrides preserves startoriginal=1 and orig_direct=1 for Native D3D9");
            origSvc.ApplyToGameFiles(tmpDir, GraphicsPresetService.BuildPreset(GraphicsPresetId.High), xmlPathOverride: xmlPath);
            var highBackIni = File.ReadAllText(iniPath);
            Expect(GameConfigService.GetIniValue(highBackIni, "textureswap", "startoriginal") == "0" &&
                   GameConfigService.GetIniValue(highBackIni, "textureswap", "orig_direct") == "0",
                "ORIG-03 Switching back to High resets startoriginal=0 and orig_direct=0");

            // 9) RendererBackend detection in diagnostics (DXVK 3.1.1 / DXVK 2.4.1 / Native D3D9)
            var diagDir = Path.Combine(tmpDir, "diag_renderer");
            Directory.CreateDirectory(Path.Combine(diagDir, "_remaster", "dxvk"));
            var v3Bytes = new byte[] { 0x4D, 0x5A, 0x03, 0x01 };
            var v2Bytes = new byte[] { 0x4D, 0x5A, 0x02, 0x04 };
            File.WriteAllBytes(Path.Combine(diagDir, "_remaster", "dxvk", "d3d9_v3.bin"), v3Bytes);
            File.WriteAllBytes(Path.Combine(diagDir, "_remaster", "dxvk", "d3d9_v2.bin"), v2Bytes);
            File.WriteAllBytes(Path.Combine(diagDir, "d3d9.dll"), v3Bytes);
            var repV3 = GameDiagnosticsService.AnalyzeGameDir(diagDir, checkSessionLogs: false);
            Expect(repV3.RendererBackend == "dxvk_3.1.1" && repV3.D3d9Mode == "dxvk_v3",
                $"FIX-13a d3d9_v3.bin detection failed: {repV3.RendererBackend}/{repV3.D3d9Mode}");
            File.WriteAllBytes(Path.Combine(diagDir, "d3d9.dll"), v2Bytes);
            var repV2 = GameDiagnosticsService.AnalyzeGameDir(diagDir, checkSessionLogs: false);
            Expect(repV2.RendererBackend == "dxvk_2.4.1" && repV2.D3d9Mode == "dxvk_v2",
                $"FIX-13b d3d9_v2.bin detection failed: {repV2.RendererBackend}/{repV2.D3d9Mode}");
            File.Delete(Path.Combine(diagDir, "d3d9.dll"));
            File.WriteAllText(Path.Combine(diagDir, "sh2perf.log"),
                "d3d9 mode: native (1550976 bytes, C:\\WINDOWS\\SYSTEM32\\d3d9.dll)\n" +
                "d3d_diag adapter[0]: dll=\"C:\\WINDOWS\\SYSTEM32\\d3d9.dll\" desc=\"ATI Radeon HD 5450\" drv=\"aticfx32.dll\" dev=\"\\\\.\\DISPLAY1\" vid=0x1002 did=0x68f9 ver=8.17.10.1404\n");
            var repNat = GameDiagnosticsService.AnalyzeGameDir(diagDir, checkSessionLogs: true);
            var bundleNat = GameDiagnosticsService.BuildFullBundle(diagDir, null, "1.0.22", "1.0.22", "test", repNat);
            Expect(repNat.RendererBackend == "native_d3d9" && repNat.D3d9Mode == "native" &&
                   repNat.DxvkAdapter == "ATI Radeon HD 5450" && repNat.DxvkDriver == "aticfx32.dll 8.17.10.1404" &&
                   bundleNat.Contains("Renderer: native_d3d9", StringComparison.Ordinal),
                $"FIX-13c native_d3d9 diagnostics failed: {repNat.RendererBackend}/{repNat.DxvkAdapter}/{repNat.DxvkDriver}");

            Console.WriteLine("[FIX] Remaster stability & fallback unit tests OK");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestForensicDiagnostics()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "shl_forensic_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1) Backward-compatible DiagnosticsPolicyDto deserialization (old server payload without new fields)
            var oldJson = """{"collectAll":false,"collectUsers":["ali"],"collectDevices":["dev1"],"autoAnomalies":true}""";
            var oldDto = System.Text.Json.JsonSerializer.Deserialize<ApiClient.DiagnosticsPolicyDto>(
                oldJson, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Expect(oldDto != null && oldDto.CollectUsers.Contains("ali") && oldDto.BisectMode == null && oldDto.ForceD3dDiag == null,
                "FOR-01 old DiagnosticsPolicyDto JSON deserializes cleanly");

            // 2) Targeted policy writes diag_session.json + temporary compat dxvk.conf backup/restore
            var confPath = Path.Combine(tmpDir, "dxvk.conf");
            var origConf = "d3d9.customVendorId = 1002\r\nd3d9.forceSampleRateShading = True\r\ndxvk.useRawSsbo = True\r\n";
            File.WriteAllText(confPath, origConf);
            var targeted = new ApiClient.DiagnosticsPolicyDto
            {
                CollectUsers = ["morteza"],
                DiagSessionId = "sess_01",
                Reason = "snow_flicker",
                BisectMode = "compat_dxvk",
                ForceD3dDiag = true,
                CaptureScreenshots = true,
                AutoBisect = true
            };
            var untargetedCtx = DiagSessionService.PrepareFromPolicy(tmpDir, targeted, "other", "dev999");
            Expect(!untargetedCtx.Armed && !File.Exists(Path.Combine(tmpDir, DiagSessionService.SessionFileName)),
                "FOR-02 non-targeted user leaves zero diag_session.json (zero overhead)");

            var ctx = DiagSessionService.PrepareFromPolicy(tmpDir, targeted, "Morteza", "dev999");
            Expect(ctx.Armed && ctx.AppliedCompatDxvkConf &&
                   File.Exists(Path.Combine(tmpDir, DiagSessionService.SessionFileName)) &&
                   File.Exists(Path.Combine(tmpDir, DiagSessionService.DxvkBackupName)),
                "FOR-03 targeted user arms diag_session.json and backs up dxvk.conf");
            var compatConf = File.ReadAllText(confPath);
            Expect(compatConf.Contains("# [diag compat] d3d9.customVendorId = 1002") &&
                   compatConf.Contains("d3d9.forceSampleRateShading = False") &&
                   compatConf.Contains("dxvk.useRawSsbo = False"),
                "FOR-04 compat_dxvk disables vendor spoof, forceSRS, and rawSSBO");

            DiagSessionService.CleanupStaleOnStartup(tmpDir);
            Expect(!File.Exists(Path.Combine(tmpDir, DiagSessionService.SessionFileName)) &&
                   !File.Exists(Path.Combine(tmpDir, DiagSessionService.DxvkBackupName)) &&
                   File.ReadAllText(confPath) == origConf,
                "FOR-05 cleanup restores exact original dxvk.conf and removes diag_session.json");

            // 3) Forensic anomaly extraction (black screen, flicker, DPI fail, click mismatch, cross-thread lock bypass, TDR 4101)
            var sampleJson = """
                {
                  "env": { "dpi_set_ok": false, "dxvk_conf_mismatch": "v2.4.1 with v3-only keys" },
                  "counters": { "cross_thread_while_bypass": 3, "nan_vsconst": 1, "hr_errors": 2 },
                  "ui": { "fallback_matches": 4, "table_full": true, "clicks": [ { "raw": [100, 100], "client": [125, 100] } ] },
                  "events": [ { "tag": "ss_mask_fallback_savedrt", "detail": "x" }, { "tag": "fastpost_quad_fallback", "detail": "y" } ],
                  "black_screens": [ { "frame": 120 } ],
                  "glitches": [ { "frame": 420 } ]
                }
                """;
            var fakeTdr = new List<DiagSessionService.SystemHealthEvent>
            {
                new(DateTime.UtcNow, "Display", 4101, "Warning", "Driver nvlddmkm stopped responding"),
                new(DateTime.UtcNow, "Microsoft-Windows-WHEA-Logger", 18, "Error", "Hardware error")
            };
            var anom = DiagSessionService.ExtractForensicAnomalies(sampleJson, fakeTdr);
            foreach (var expected in new[]
            {
                "GPU_TDR_4101_RECENT", "WHEA_HARDWARE_ERROR", "BLACK_SCREEN_DETECTED", "VISUAL_FLICKER_DETECTED",
                "DPI_AWARENESS_FAILED", "DXVK_CONF_V2_MISMATCH", "CROSS_THREAD_WITH_LOCK_BYPASS",
                "NAN_VSCONST_DETECTED", "D3D_HRESULT_ERRORS", "UI_FALLBACK_MATCH_USED",
                "UI_SCALE_TABLE_FULL", "UI_CLICK_MISMATCH", "SS_MASK_SAVEDRT_FALLBACK", "FASTPOST_FAILED"
            })
            {
                Expect(anom.Contains(expected), $"FOR-06 missing expected anomaly tag '{expected}'");
            }

            // 4) Diff heatmap highlights changed pixels vividly and dims unchanged pixels
            int w = 4, h = 4, stride = 12;
            var a = new byte[stride * h];
            var b = new byte[stride * h];
            a[0] = 100; a[1] = 100; a[2] = 100; // unchanged
            b[0] = 100; b[1] = 100; b[2] = 100;
            a[3] = 0;   a[4] = 0;   a[5] = 0;   // changed strongly
            b[3] = 200; b[4] = 200; b[5] = 200;
            var heat = DiagSessionService.BuildDiffHeatmapBgr24(a, b, w, h, stride);
            Expect(heat[5] > 180 && heat[4] == 0 && heat[2] < 40,
                "FOR-07 diff heatmap highlights flickering pixel and dims static background");

            // 5) Startup cleanup preserves pending diag_session.json when forensic_report.json exists
            var recDir = Path.Combine(tmpDir, "recovery");
            Directory.CreateDirectory(Path.Combine(recDir, DiagSessionService.CaptureDirName));
            File.WriteAllText(Path.Combine(recDir, DiagSessionService.SessionFileName),
                """{"session_id":"rec_01","reason":"missed_exit","bisect_mode":"safe_ui"}""");
            File.WriteAllText(Path.Combine(recDir, DiagSessionService.CaptureDirName, DiagSessionService.ReportFileName),
                """{"session_id":"rec_01","glitches":[]}""");
            DiagSessionService.CleanupStaleOnStartup(recDir);
            Expect(File.Exists(Path.Combine(recDir, DiagSessionService.SessionFileName)),
                "FOR-08 CleanupStaleOnStartup preserves diag_session.json when forensic_report.json is pending");
            var loadedCtx = DiagSessionService.LoadPendingContext(recDir);
            Expect(loadedCtx.Armed && loadedCtx.SessionId == "rec_01" && loadedCtx.Reason == "missed_exit" && loadedCtx.BisectMode == "safe_ui",
                "FOR-09 LoadPendingContext restores session metadata from pending diag_session.json");

            Console.WriteLine("[FOR] Forensic diagnostics & auto-bisect unit tests OK");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestPowerModeService()
    {
        var balanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var p1 = PowerModeService.ComputeActivationPlan(balanced, Guid.Empty);
        Expect(p1.SetHighPerfScheme && p1.SetMaxPerfOverlay,
            "PWR-01 Balanced scheme + default overlay requests both High Performance and Best Performance overlay");

        var p2 = PowerModeService.ComputeActivationPlan(PowerModeService.HighPerformanceSchemeGuid, PowerModeService.MaxPerformanceOverlayGuid);
        Expect(!p2.SetHighPerfScheme && !p2.SetMaxPerfOverlay,
            "PWR-02 Already on High Performance + Best Performance makes no change");

        var p3 = PowerModeService.ComputeActivationPlan(PowerModeService.UltimatePerformanceSchemeGuid, null);
        Expect(!p3.SetHighPerfScheme && !p3.SetMaxPerfOverlay,
            "PWR-03 Ultimate Performance is never downgraded");

        var tmp = Path.Combine(Path.GetTempPath(), "shl_pwr_test_" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            var saved = new PowerModeService.SavedPowerState
            {
                OriginalSchemeGuid = balanced.ToString("D"),
                OriginalOverlayGuid = Guid.Empty.ToString("D"),
                AppliedScheme = true,
                AppliedOverlay = true,
                SavedUtc = DateTime.UtcNow
            };
            PowerModeService.SaveState(tmp, saved);
            var loaded = PowerModeService.LoadState(tmp);
            Expect(loaded != null && loaded.OriginalSchemeGuid == balanced.ToString("D") && loaded.AppliedScheme && loaded.AppliedOverlay,
                "PWR-04 power_restore.json round-trips cleanly");
            PowerModeService.DeleteState(tmp);
            Expect(!File.Exists(tmp), "PWR-05 DeleteState removes recovery file");
        }
        finally
        {
            PowerModeService.DeleteState(tmp);
        }
        Console.WriteLine("[PWR] PowerModeService unit tests OK");
    }

    private static void TestDxvkForceSrsMigration()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), "shl_dxvk_missing_" + Guid.NewGuid().ToString("N"));
        Expect(!GraphicsPresetService.MigrateDisableForceSampleRateShading(missingDir),
            "DXVK-MIG missing game dir returns false so caller retries later");

        var tmp = Path.Combine(Path.GetTempPath(), "shl_dxvk_mig_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            // Missing dxvk.conf -> succeeds as no-op
            Expect(GraphicsPresetService.MigrateDisableForceSampleRateShading(tmp),
                "DXVK-MIG absent dxvk.conf returns true");
            Expect(!File.Exists(Path.Combine(tmp, "dxvk.conf")),
                "DXVK-MIG must not fabricate dxvk.conf when absent");

            var dxvkPath = Path.Combine(tmp, "dxvk.conf");
            File.WriteAllText(dxvkPath,
                "d3d9.presentInterval = 1\r\n" +
                "# d3d9.forceSampleRateShading = True\r\n" +
                "d3d9.forceSampleRateShading = True\r\n" +
                "dxvk.hud = fps,frametimes\r\n" +
                "d3d9.maxAvailableMemory = 3072\r\n" +
                "# dxvk.enableMemoryDefrag = True\r\n" +
                "dxvk.enableMemoryDefrag = True\r\n" +
                "dxvk.numCompilerThreads = 0\r\n" +
                "d3d9.forceSampleRateShading = true\r\n",
                new UTF8Encoding(false));

            Expect(GraphicsPresetService.MigrateDisableForceSampleRateShading(tmp),
                "DXVK-MIG migrates stale True entries");
            var migrated = File.ReadAllText(dxvkPath);
            Expect(migrated.Contains("# d3d9.forceSampleRateShading = True"),
                "DXVK-MIG preserves commented line");
            Expect(migrated.Contains("# dxvk.enableMemoryDefrag = True"),
                "DXVK-MIG preserves commented enableMemoryDefrag line");
            Expect(System.Text.RegularExpressions.Regex.IsMatch(migrated, @"(?im)^\s*dxvk\.enableMemoryDefrag\s*=\s*False\b"),
                "DXVK-MIG flipped active enableMemoryDefrag=True to False");
            Expect(System.Text.RegularExpressions.Regex.IsMatch(migrated, @"(?im)^\s*dxvk\.numCompilerThreads\s*=\s*2\b"),
                "DXVK-MIG changed active numCompilerThreads=0 to 2");
            Expect(!System.Text.RegularExpressions.Regex.IsMatch(migrated, @"(?im)^\s*d3d9\.forceSampleRateShading\s*=\s*true\b"),
                "DXVK-MIG no active forceSampleRateShading=True left");
            Expect(System.Text.RegularExpressions.Regex.Matches(migrated, @"(?im)^\s*d3d9\.forceSampleRateShading\s*=\s*False\b").Count == 2,
                "DXVK-MIG flipped both active True entries to False");
            Expect(migrated.Contains("dxvk.hud = fps,frametimes") &&
                   migrated.Contains("d3d9.maxAvailableMemory = 3072") &&
                   migrated.Contains("d3d9.presentInterval = 1"),
                "DXVK-MIG preserves unrelated user dxvk.conf options");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
        Console.WriteLine("[DXVK-MIG] MigrateDisableForceSampleRateShading unit tests OK");
    }

    private static void TestDiagPerfFlags()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "shl_diag_perf_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            File.WriteAllText(Path.Combine(tmp, "gpu_frames.csv"), "stale");
            File.WriteAllText(Path.Combine(tmp, "profile_report.txt"), "stale");
            File.WriteAllText(Path.Combine(tmp, "frametimes.csv"), "keep-me");
            File.WriteAllText(Path.Combine(tmp, "freeze_report.log"), "stale");

            var policy = new ApiClient.DiagnosticsPolicyDto
            {
                CollectUsers = ["behnamshaker"],
                DiagSessionId = "hd5450_perf",
                EnableGpuProbe = true,
                EnableFunctionTimes = true,
                EnableDeepProfile = true,
                EnableFrametimes = false,
                EnableFreezeWatch = true
            };

            var ctx = DiagSessionService.PrepareFromPolicy(tmp, policy, "behnamshaker", "dev1");
            Expect(ctx.Armed && ctx.EnableGpuProbe && ctx.EnableFunctionTimes && ctx.EnableDeepProfile && !ctx.EnableFrametimes && ctx.EnableFreezeWatch,
                "DIAG-PERF PrepareFromPolicy sets exact perf flags");
            Expect(!File.Exists(Path.Combine(tmp, "gpu_frames.csv")), "DIAG-PERF deletes stale gpu_frames.csv when armed");
            Expect(!File.Exists(Path.Combine(tmp, "profile_report.txt")), "DIAG-PERF deletes stale profile_report.txt when armed");
            Expect(!File.Exists(Path.Combine(tmp, "freeze_report.log")), "DIAG-PERF deletes stale freeze_report.log when armed");
            Expect(File.Exists(Path.Combine(tmp, "frametimes.csv")), "DIAG-PERF keeps non-armed frametimes.csv");

            var json = File.ReadAllText(Path.Combine(tmp, DiagSessionService.SessionFileName));
            Expect(json.Contains("\"enable_gpuprobe\": true") &&
                   json.Contains("\"enable_functiontimes\": true") &&
                   json.Contains("\"enable_deepprofile\": true") &&
                   json.Contains("\"enable_frametimes\": false") &&
                   json.Contains("\"enable_freezewatch\": true"),
                "DIAG-PERF writes all 5 snake_case flags into diag_session.json");

            var rec = DiagSessionService.LoadPendingContext(tmp);
            Expect(rec.EnableGpuProbe && rec.EnableFunctionTimes && rec.EnableDeepProfile && !rec.EnableFrametimes && rec.EnableFreezeWatch,
                "DIAG-PERF LoadPendingContext round-trips all 5 flags");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
        Console.WriteLine("[DIAG-PERF] Remote deep profiling policy unit tests OK");
    }

    private static void TestDesyncUploadService()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "shl_desync_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var sampleReport = """
                {
                  "schema": 1,
                  "correlationId": "desync_112233445566_t1420",
                  "trigger": "hash mismatch",
                  "engineTick": 1420,
                  "firstDivergence": {
                    "detected": true,
                    "tick": 1380,
                    "primaryStage": "actors",
                    "diffFields": "actors,rng_iter0,fpu_cw,asi_build"
                  },
                  "identity": { "peerId": 2, "isHost": false, "name": "ali" },
                  "build": { "arch": "AVX2", "asi": "deadbeef01020304", "exe": "cafebabe05060708", "dragonfly": "1122334455667788", "d3d9": "9988776655443322" },
                  "cpu": { "brand": "Intel Core i5-12400F" },
                  "config": { "mpMode": "direct", "simParActive": true },
                  "save": { "name": "MP_Auto_1.shl", "hash": "abcdef0123456789", "postLoadTick": 1200 },
                  "loadSnapshot": { "file": "MP_Auto_1.shl" }
                }
                """;

            var parsed = DesyncUploadService.ParseDesyncSummary(
                sampleReport, "fallback_stem", tmpDir, null, "1.0.34", "ali", "dev-01");

            Expect(parsed.SessionId == "desync_112233445566_t1420",
                "DESYNC-01 preserves shared correlationId for multi-peer matching");
            Expect(parsed.Reason == "mp_desync:hash_mismatch:actors",
                "DESYNC-02 builds concise trigger:stage reason");
            Expect(parsed.ErrorType == "DESYNC_ACTORS",
                "DESYNC-03 builds searchable errorType");
            foreach (var tag in new[] { "MP_DESYNC", "STAGE_ACTORS", "ACTORS_DIVERGENCE", "FPU_CW_MISMATCH", "ASI_BUILD_MISMATCH", "SIM_PARALLEL_ACTIVE", "POST_LOAD_DESYNC" })
            {
                Expect(parsed.Anomalies.Contains(tag), $"DESYNC-04 missing anomaly tag '{tag}'");
            }
            Expect(parsed.MetaJson.Contains("\"save\": \"abcdef0123456789\"") &&
                   parsed.MetaJson.Contains("\"sh2perf.asi\": \"deadbeef01020304\""),
                "DESYNC-05 embeds build and save hashes in diag-capture meta");

            var rawIni = "[multiplayer]\nrelay=1.2.3.4:27055\nrelay_key=SUPER_SECRET_KEY\npassword = hunter2\ngamespeed=60\n";
            var cleanIni = DesyncUploadService.SanitizeIniText(rawIni);
            Expect(!cleanIni.Contains("SUPER_SECRET_KEY") && !cleanIni.Contains("hunter2") &&
                   cleanIni.Contains("relay_key=<redacted>") && cleanIni.Contains("gamespeed=60"),
                "DESYNC-06 scrubs secrets from attached sh2perf_ini.txt");

            Console.WriteLine("[DESYNC] DesyncUploadService parsing, anomaly tagging & INI scrubbing OK");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestBenchmarkBundleUpload()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "shl_bench_bundle_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var pendDir = Path.Combine(tmpDir, PerfTelemetryService.BenchmarksDirName, PerfTelemetryService.BenchmarksPendingSubdir);
            Directory.CreateDirectory(pendDir);

            const string runId = "20261230030000_abcdef";
            var rawJson = $$"""
            {
              "schema_version": 3,
              "run_id": "{{runId}}",
              "timestamp_utc": "2026-12-30T03:00:00Z",
              "scenario_id": "legends_siege_v7",
              "scenario_version": 7,
              "active_players": 4,
              "buildings_placed": 22,
              "max_zoom": 132000,
              "present_interval": 1,
              "map_name": "arthur_chapter1.slm",
              "integrity": "verified",
              "score": 4200,
              "grade": "A",
              "bottleneck": "cpu",
              "vsync_capped": 1,
              "gpu_vram_mb": 3072,
              "asi_arch": "AVX2",
              "gameplay_sec": 35.5,
              "sample_frames": 2100,
              "fps_avg": 60.0,
              "uncapped_est_fps": 120.5,
              "uncapped_cpu_fps": 120.5,
              "uncapped_gpu_fps": 180.0,
              "gpu_avg_ms": 5.55,
              "gpu_p50_ms": 5.4,
              "gpu_p95_ms": 6.1,
              "gpu_p99_ms": 6.3,
              "gpu_max_ms": 9.8,
              "renderer_backend": "DXVK",
              "timeline": [{"t":0.5,"fps":60.0,"ms":16.6,"p99":18.0,"w":8.1,"g":5.5,"u":1200}]
            }
            """;
            var jsonPath = Path.Combine(pendDir, $"bench_{runId}.json");
            var rawBytes = Encoding.UTF8.GetBytes(rawJson);
            File.WriteAllBytes(jsonPath, rawBytes);
            var benchUtc = File.GetLastWriteTimeUtc(jsonPath);

            var latestSummaryPath = Path.Combine(tmpDir, PerfTelemetryService.BenchmarksDirName, "latest_summary.txt");
            var matchedSummary = $"=== Stronghold Legends Benchmark Report ===\nRun ID       : {runId}\nmaxLock=0.175 (sh2perf.asi+0x13411b)\n";
            File.WriteAllText(latestSummaryPath, matchedSummary);

            Expect(PerfTelemetryService.TryExtractSummaryRunId(matchedSummary) == runId, "BENCH-01 extracts Run ID from summary");
            Expect(PerfTelemetryService.TrySnapshotSummaryForJson(tmpDir, jsonPath), "BENCH-02 snapshots matching latest_summary.txt");

            // Overwrite latest_summary.txt with a second run — staged summary for run 1 MUST still win!
            File.WriteAllText(latestSummaryPath, "=== Report ===\nRun ID       : 20261230030500_other1\n");
            var resolvedSum = PerfTelemetryService.FindMatchingSummaryPath(tmpDir, runId);
            Expect(resolvedSum != null && resolvedSum.EndsWith($"{runId}.summary.txt", StringComparison.OrdinalIgnoreCase),
                $"BENCH-03 prefers staged summary after latest overwrite, got '{resolvedSum}'");
            Expect(PerfTelemetryService.FindMatchingSummaryPath(tmpDir, "20261230039999_miss00") == null,
                "BENCH-04 rejects mismatched latest_summary.txt");

            File.WriteAllText(Path.Combine(tmpDir, "sh2perf.ini"), "[graphics]\nss_mode=2\n[multiplayer]\nrelay_key=top-secret-xyz\n[shadercache]\nenabled=1\n");
            File.WriteAllText(Path.Combine(tmpDir, "dxvk.conf"), "d3d9.presentInterval = 1\n");
            var xmlPath = Path.Combine(tmpDir, "settings.xml");
            File.WriteAllText(xmlPath, "<settings><display resW=\"1680\" resH=\"1050\"/></settings>");
            File.WriteAllText(Path.Combine(tmpDir, "sh2perf.log"), "sh2perf init ok\n");
            File.WriteAllText(Path.Combine(tmpDir, "StrongholdLegends_d3d9.log"), "info: DXVK v2.4\n");
            File.WriteAllText(Path.Combine(tmpDir, "gpu_frames.csv"), "frame,gpu_ms\n1,5.4\n");
            var staleCsv = Path.Combine(tmpDir, "frametimes.csv");
            File.WriteAllText(staleCsv, "frame,ms\n1,16.6\n");
            File.SetLastWriteTimeUtc(staleCsv, benchUtc.AddDays(-2));

            // Head+tail truncation check
            var bigLog = Path.Combine(tmpDir, "big.log");
            File.WriteAllText(bigLog, "HEAD_START_" + new string('x', 500) + "_TAIL_END");
            var ht = Encoding.UTF8.GetString(PerfTelemetryService.ReadHeadTailBytesAsync(bigLog, 200, 40).GetAwaiter().GetResult());
            Expect(ht.StartsWith("HEAD_START_", StringComparison.Ordinal) && ht.EndsWith("_TAIL_END", StringComparison.Ordinal) &&
                   ht.Contains("TRUNCATED MIDDLE", StringComparison.Ordinal),
                "BENCH-05 ReadHeadTailBytesAsync preserves head, marker, and tail");

            using var doc = System.Text.Json.JsonDocument.Parse(rawBytes);
            var hw = new HardwareProfile
            {
                CpuName = "Test CPU",
                PhysicalCores = 4,
                LogicalCores = 4,
                TotalRamBytes = 16L * 1024 * 1024 * 1024,
                OsDescription = "Windows 10"
            };
            var rec = new GraphicsRecommendation(GraphicsPresetId.High, GraphicsPresetService.BuildPreset(GraphicsPresetId.High), 60, 60, "test", "test");
            var diag = new SessionDiagnosticReport { RendererBackend = "DXVK", DxvkVersion = "v2.4", WindowsDpiScalePct = 100 };

            var (metaJson, bundleFiles) = PerfTelemetryService.BuildBenchmarkBundleAsync(
                tmpDir, PerfTelemetryService.BuildBenchmarkCaptureSessionId(runId), runId, rawBytes, doc.RootElement,
                resolvedSum, benchUtc, hw, CpuTier.Avx2,
                GraphicsPresetId.Custom, GraphicsPresetId.Custom, rec, true, true,
                "", 60, "borderless", null, diag, [], "1.0.35", "shayan4774", "dev1234",
                3072, 5966, xmlPathOverride: xmlPath).GetAwaiter().GetResult();

            var names = bundleFiles.Select(f => f.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var expected in new[]
            {
                $"bench_{runId}.json", $"summary_{runId}.txt", "sh2perf_ini.txt", "dxvk.conf",
                "graphics_settings_xml.txt", "sh2perf.log", "StrongholdLegends_d3d9.log",
                "gpu_frames.csv", "perf_diagnostics.json"
            })
            {
                Expect(names.Contains(expected), $"BENCH-06 bundle missing '{expected}'");
            }
            Expect(!names.Contains("frametimes.csv"), "BENCH-07 bundle must skip stale 2-day-old frametimes.csv");

            var iniFile = bundleFiles.First(f => f.FileName == "sh2perf_ini.txt");
            var iniTxt = Encoding.UTF8.GetString(iniFile.Bytes);
            Expect(!iniTxt.Contains("top-secret-xyz", StringComparison.Ordinal) && iniTxt.Contains("[shadercache]", StringComparison.Ordinal),
                "BENCH-08 sh2perf_ini.txt keeps all sections and scrubs secrets");

            using var metaDoc = System.Text.Json.JsonDocument.Parse(metaJson);
            var mr = metaDoc.RootElement;
            Expect(mr.GetProperty("sessionId").GetString() == $"bench_{runId}", "BENCH-09 meta sessionId matches");
            Expect(mr.GetProperty("bisectMode").GetString() == "benchmark", "BENCH-10 meta bisectMode is benchmark");
            var tags = mr.GetProperty("anomalies").EnumerateArray().Select(e => e.GetString()).ToList();
            Expect(tags.Contains("BENCHMARK_BUNDLE") && tags.Contains("VSYNC_CAPPED") && tags.Contains("SUMMARY_MATCHED") && tags.Contains("BOTTLENECK_CPU"),
                "BENCH-11 meta anomalies include expected tags");

            Console.WriteLine("[BENCH] Full benchmark bundle staging, scrubbing, truncation & meta checks OK");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestLauncherHashFilteringAndCache()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "shl_hashcache_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tmpDir);
            Directory.CreateDirectory(Path.Combine(tmpDir, "uicache"));
            Directory.CreateDirectory(Path.Combine(tmpDir, "benchmarks"));
            Directory.CreateDirectory(Path.Combine(tmpDir, "sub_ok"));
            Directory.CreateDirectory(Path.Combine(tmpDir, "other_game"));

            File.WriteAllText(Path.Combine(tmpDir, "StrongholdLegendsLauncher.dll"), "app-v1");
            File.WriteAllText(Path.Combine(tmpDir, "System.Runtime.dll"), "runtime-bytes");
            File.WriteAllText(Path.Combine(tmpDir, "settings.json"), "{}");
            File.WriteAllText(Path.Combine(tmpDir, "unins000.exe"), "unins");
            File.WriteAllText(Path.Combine(tmpDir, "huge.zip"), "zip");
            File.WriteAllText(Path.Combine(tmpDir, "uicache", "big.dll"), "should-skip");
            File.WriteAllText(Path.Combine(tmpDir, "benchmarks", "extra.json"), "{}");
            File.WriteAllText(Path.Combine(tmpDir, "sub_ok", "helper.dll"), "ok");
            File.WriteAllText(Path.Combine(tmpDir, "other_game", "StrongholdLegends.exe"), "exe");
            File.WriteAllText(Path.Combine(tmpDir, "other_game", "game.dll"), "should-skip");

            var cachePath = Path.Combine(tmpDir, "cache", "launcher_hash_cache.json");
            var (h1, s1) = LauncherUpdater.ComputeLauncherFileHashesAsync(tmpDir, cachePathOverride: cachePath).GetAwaiter().GetResult();
            Expect(h1.ContainsKey("StrongholdLegendsLauncher.dll") && h1.ContainsKey("System.Runtime.dll") && h1.ContainsKey(Path.Combine("sub_ok", "helper.dll")),
                "HASH-01 includes valid launcher files");
            Expect(!h1.ContainsKey("settings.json") && !h1.ContainsKey("unins000.exe") && !h1.ContainsKey("huge.zip"),
                "HASH-02 skips excluded root files and non-launcher extensions");
            Expect(!h1.Keys.Any(k => k.StartsWith("uicache", StringComparison.OrdinalIgnoreCase) ||
                                     k.StartsWith("benchmarks", StringComparison.OrdinalIgnoreCase) ||
                                     k.StartsWith("other_game", StringComparison.OrdinalIgnoreCase)),
                "HASH-03 skips game/data/nested-game directories");
            Expect(s1.CacheHits == 0 && s1.HashedFiles == 3, $"HASH-04 cold run hashed 3 files, got hits={s1.CacheHits} hashed={s1.HashedFiles}");

            // Warm run: runtime DLL + sub_ok/helper.dll come from cache, app DLL always re-hashes
            var (h2, s2) = LauncherUpdater.ComputeLauncherFileHashesAsync(tmpDir, cachePathOverride: cachePath).GetAwaiter().GetResult();
            Expect(s2.CacheHits == 2 && s2.HashedFiles == 1, $"HASH-05 warm run hits=2 hashed=1, got hits={s2.CacheHits} hashed={s2.HashedFiles}");
            Expect(h2["System.Runtime.dll"] == h1["System.Runtime.dll"], "HASH-06 cached SHA-256 matches original");

            // Modifying launcher root to look like a game directory skips subdirectories & known game DLLs
            File.WriteAllText(Path.Combine(tmpDir, "StrongholdLegends.exe"), "exe");
            File.WriteAllText(Path.Combine(tmpDir, "d3d9.dll"), "dxvk");
            var gameRootCandidates = LauncherUpdater.EnumerateLauncherCandidateFiles(tmpDir).Select(c => c.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Expect(gameRootCandidates.Contains("StrongholdLegendsLauncher.dll") && gameRootCandidates.Contains("System.Runtime.dll"),
                "HASH-07 keeps launcher files even when placed in game root");
            Expect(!gameRootCandidates.Contains("StrongholdLegends.exe") && !gameRootCandidates.Contains("d3d9.dll") &&
                   !gameRootCandidates.Contains(Path.Combine("sub_ok", "helper.dll")),
                "HASH-08 skips game binaries and subdirectories when placed in game root");

            Console.WriteLine("[HASH] Launcher update filtering, parallel hashing & cache checks OK");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestDefenderExclusionSafety()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var downloads = Path.Combine(userProfile, "Downloads");

        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(@"C:\"), "DEF-01 rejects drive root");
        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(userProfile), "DEF-02 rejects user profile");
        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(downloads), "DEF-03 rejects Downloads");
        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(desktop), "DEF-04 rejects Desktop");
        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(localAppData), "DEF-05 rejects LocalAppData");
        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(Path.Combine(localAppData, "Programs")), "DEF-06 rejects Programs root");
        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(Path.GetTempPath()), "DEF-07 rejects Temp root");
        Expect(!DefenderExclusionService.IsSafeDedicatedExclusionDir(@"C:\Users"), "DEF-08 rejects ancestor of user profile");

        Expect(DefenderExclusionService.IsSafeDedicatedExclusionDir(Path.Combine(localAppData, "Programs", "StrongholdLegendsLauncher")),
            "DEF-09 allows default dedicated launcher install dir");
        Expect(DefenderExclusionService.IsSafeDedicatedExclusionDir(@"D:\Games\StrongholdLegendsLauncher"),
            "DEF-10 allows dedicated custom launcher dir");

        Console.WriteLine("[DEF] DefenderExclusionService safety guard checks OK");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private static void TestManualDiagnosticsBundleAndAck()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "shl_manual_diag_" + Guid.NewGuid().ToString("N")[..8]);
        string? createdZip = null;
        try
        {
            var benchRoot = Path.Combine(tmpDir, "benchmarks");
            var pendDir = Path.Combine(benchRoot, "pending");
            var upDir = Path.Combine(benchRoot, "uploaded");
            var logsDir = Path.Combine(tmpDir, "launcher_logs");
            var desyncPend = DesyncUploadService.GetPendingDir(tmpDir);
            Directory.CreateDirectory(pendDir);
            Directory.CreateDirectory(upDir);
            Directory.CreateDirectory(logsDir);
            Directory.CreateDirectory(desyncPend);

            File.WriteAllText(Path.Combine(pendDir, "bench_1.json"), "{\"run_id\":\"r1\",\"scenario_id\":\"legends_10p_mega_v2\",\"score\":420}");
            File.WriteAllText(Path.Combine(pendDir, "bench_1.summary.txt"), "Run ID : r1\nsummary-1");
            File.WriteAllText(Path.Combine(pendDir, "bench_bad.json.invalid"), "{}");
            File.WriteAllText(Path.Combine(pendDir, ".perf_sent_r1"), "2026-12-30");
            File.WriteAllText(Path.Combine(benchRoot, "latest.json"), "{\"run_id\":\"r2\",\"scenario_id\":\"legends_siege_v7\",\"score\":3050}");
            File.WriteAllText(Path.Combine(benchRoot, "latest_summary.txt"), "Run ID : r2\nsummary-2");
            File.WriteAllText(Path.Combine(upDir, "bench_2.json"), "{\"run_id\":\"r2\",\"scenario_id\":\"legends_siege_v7\",\"score\":3050}");
            File.WriteAllText(Path.Combine(desyncPend, "desync_1.json"), "{\"correlationId\":\"d1\"}");
            File.WriteAllText(Path.Combine(tmpDir, "sh2perf.ini"), "[graphics]\nss_mode=2\n[multiplayer]\nrelay_key=supersecret99\n");
            File.WriteAllText(Path.Combine(tmpDir, "dxvk.conf"), "d3d9.presentInterval = 1\n");
            File.WriteAllText(Path.Combine(tmpDir, "sh2perf.log"), "sh2perf init\n");
            File.WriteAllText(Path.Combine(tmpDir, "StrongholdLegends_d3d9.log"), "info: DXVK\n");
            File.WriteAllText(Path.Combine(tmpDir, "gpu_frames.csv"), "f,ms\n1,5\n");
            File.WriteAllText(Path.Combine(tmpDir, "frametimes.csv"), "f,ms\n1,16\n");
            File.WriteAllText(Path.Combine(tmpDir, "profile_report.txt"), "profile ok\n");
            File.WriteAllText(Path.Combine(logsDir, "errors.log"), "tok={\"token\":\"secret-tok-123\"}\n");
            var dlLog = Path.Combine(logsDir, "download.log");
            File.WriteAllText(dlLog, "dl ok\n");
            var xmlPath = Path.Combine(tmpDir, "settings.xml");
            File.WriteAllText(xmlPath, "<settings/>");

            var bundle = ManualDiagnosticsService.BuildBundleAsync(
                tmpDir, null, new LauncherSettings { InstalledGameVersion = "1.0.35" },
                CpuTier.Avx2, GraphicsPresetId.High, null, "1.0.35", "shayan4774", "dev1234",
                "https://updater.alcatrack.ir", xmlPathOverride: xmlPath,
                launcherLogsDirOverride: logsDir, downloadLogPathOverride: dlLog,
                includeSystemEventLogs: false).GetAwaiter().GetResult();

            var allowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".json", ".jpg", ".jpeg", ".txt", ".log", ".conf", ".csv" };
            Expect(bundle.Files.Count <= 24, $"MDIAG-01 file count <= 24, got {bundle.Files.Count}");
            Expect(bundle.RawBytes <= 11_000_000, $"MDIAG-02 total raw bytes <= 11MB, got {bundle.RawBytes}");
            Expect(bundle.Files.All(f => f.Bytes.Length <= 1_850_000 && allowedExts.Contains(Path.GetExtension(f.FileName))),
                "MDIAG-03 all files respect server size cap and allowed extensions");
            Expect(bundle.PendingBenchmarkCount == 1 && bundle.BenchmarkCount == 2 && bundle.SummaryCount == 2 && bundle.DesyncCount == 1,
                $"MDIAG-04 counts expected (p=1,b=2,s=2,d=1), got p={bundle.PendingBenchmarkCount} b={bundle.BenchmarkCount} s={bundle.SummaryCount} d={bundle.DesyncCount}");

            var names = bundle.Files.Select(f => f.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var exp in new[]
            {
                "benchmarks_pending.json", "benchmarks_archive_1.json", "benchmarks_summaries.txt",
                "sh2perf_ini.txt", "dxvk.conf", "graphics_settings_xml.txt", "launcher_logs.txt",
                "sh2perf.log", "StrongholdLegends_d3d9.log", "gpu_frames.csv", "frametimes.csv",
                "profile_report.txt", "desync_reports.json", "full_diagnostics.json"
            })
            {
                Expect(names.Contains(exp), $"MDIAG-05 missing expected file '{exp}'");
            }

            var iniTxt = Encoding.UTF8.GetString(bundle.Files.First(f => f.FileName == "sh2perf_ini.txt").Bytes);
            Expect(!iniTxt.Contains("supersecret99", StringComparison.Ordinal), "MDIAG-06 scrubs sh2perf.ini secret");
            var logTxt = Encoding.UTF8.GetString(bundle.Files.First(f => f.FileName == "launcher_logs.txt").Bytes);
            Expect(!logTxt.Contains("secret-tok-123", StringComparison.Ordinal), "MDIAG-07 scrubs launcher log token");
            var diagTxt = Encoding.UTF8.GetString(bundle.Files.First(f => f.FileName == "full_diagnostics.json").Bytes);
            Expect(diagTxt.Contains(".perf_sent_r1", StringComparison.Ordinal) && diagTxt.Contains("bench_bad.json.invalid", StringComparison.Ordinal),
                "MDIAG-08 full_diagnostics.json exposes markers and invalid benchmark files");

            var (zipPath, zipBytes) = ManualDiagnosticsService.SaveLocalCompressedZip(bundle, "shayan4774");
            createdZip = zipPath;
            Expect(!string.IsNullOrEmpty(zipPath) && File.Exists(zipPath) && zipBytes > 0, "MDIAG-09 creates local compressed ZIP");
            using (var zr = System.IO.Compression.ZipFile.OpenRead(zipPath!))
            {
                Expect(zr.Entries.Count == bundle.Files.Count + 1, "MDIAG-10 ZIP holds meta.json + every bundle file");
            }

            // Honest receipt verification tests on ApiClient.SendDiagCaptureDetailedAsync
            var settings = new LauncherSettings { ServerBaseUrl = "https://example.test" };
            using var api = new ApiClient(settings, null);
            var dummyFiles = new List<(string, string, byte[])> { ("a.txt", "text/plain", Encoding.UTF8.GetBytes("hi")), ("b.txt", "text/plain", Encoding.UTF8.GetBytes("yo")) };

            void SwapHttp(Func<HttpRequestMessage, HttpResponseMessage> fn)
            {
                var prop = typeof(ApiClient).GetProperty("Http")!;
                prop.SetValue(api, new HttpClient(new StubHttpHandler(fn)));
            }

            SwapHttp(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"id\":77,\"files\":2}", Encoding.UTF8, "application/json")
            });
            var okRes = api.SendDiagCaptureDetailedAsync("{}", dummyFiles).GetAwaiter().GetResult();
            Expect(okRes.Ok && okRes.CaptureId == 77 && okRes.SavedFiles == 2 && okRes.ExpectedFiles == 2,
                "MDIAG-11 confirms real 200 ok+id+files receipt");

            SwapHttp(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"id\":78,\"files\":0}", Encoding.UTF8, "application/json")
            });
            var zeroRes = api.SendDiagCaptureDetailedAsync("{}", dummyFiles).GetAwaiter().GetResult();
            Expect(!zeroRes.Ok && zeroRes.SavedFiles == 0, "MDIAG-12 rejects HTTP 200 when 0 files were saved");

            SwapHttp(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("<html>bad gateway</html>", Encoding.UTF8, "text/html")
            });
            var htmlRes = api.SendDiagCaptureDetailedAsync("{}", dummyFiles).GetAwaiter().GetResult();
            Expect(!htmlRes.Ok, "MDIAG-13 rejects non-JSON HTTP 200 body");

            SwapHttp(_ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{\"message\":\"disk full\"}", Encoding.UTF8, "application/json")
            });
            var errRes = api.SendDiagCaptureDetailedAsync("{}", dummyFiles).GetAwaiter().GetResult();
            Expect(!errRes.Ok && errRes.StatusCode == 500 && (errRes.ErrorMessage?.Contains("disk full", StringComparison.Ordinal) == true),
                "MDIAG-14 reports exact HTTP 500 message");

            Console.WriteLine("[MDIAG] Manual full diagnostics bundle, ZIP archive & honest server ACK checks OK");
        }
        finally
        {
            try { if (createdZip != null && File.Exists(createdZip)) File.Delete(createdZip); } catch { }
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static int Main()
    {
        TestLnch01UpdateSecurityChecks();
        TestLnch02ApplyUpdateScriptRetryAndRollback();
        TestLnch03AtomicVerifyAndCommit();
        TestLnch04ClearStateAndResumeFile();
        TestLnch05LiveSyncStamps();
        TestLnch08ClassifyBatchFailure();
        TestLnch10SharedBandwidthLimiter();
        TestLnch12ApplyToGameFilesPreservesMonitor();
        TestLnch16SanitizeJsonSecrets();
        TestLnch20InstallDirChangeRequiresVerify();
        TestVulkanProbeAndDxvkDiagnostics();
        TestGameDiagnosticsService();
        TestBaselineGraphicsXmlDefaults();
        TestRemasterStabilityFixes();
        TestForensicDiagnostics();
        TestPowerModeService();
        TestDxvkForceSrsMigration();
        TestDiagPerfFlags();
        TestDesyncUploadService();
        TestBenchmarkBundleUpload();
        TestLauncherHashFilteringAndCache();
        TestDefenderExclusionSafety();
        TestManualDiagnosticsBundleAndAck();

        if (_failed == 0)
        {
            Console.WriteLine($"[PASS] StrongholdLauncher.Tests: all {_run} assertions passed!");
            return 0;
        }
        Console.Error.WriteLine($"[FAIL] StrongholdLauncher.Tests: {_failed}/{_run} assertions failed!");
        return 1;
    }
}
