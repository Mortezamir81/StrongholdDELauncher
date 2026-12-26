using System.Diagnostics;
using System.IO;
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

        if (_failed == 0)
        {
            Console.WriteLine($"[PASS] StrongholdLauncher.Tests: all {_run} assertions passed!");
            return 0;
        }
        Console.Error.WriteLine($"[FAIL] StrongholdLauncher.Tests: {_failed}/{_run} assertions failed!");
        return 1;
    }
}
