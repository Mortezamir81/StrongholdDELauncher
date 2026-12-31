using System.Diagnostics;
using System.IO;
using System.Text;

namespace StrongholdLauncher.Services;

public sealed class CacheService
{
    public string LastOutputLog { get; private set; } = string.Empty;
    public int? LastExitCode { get; private set; }
    public string? LastFailureCode { get; private set; }
    public string? LastFailureMessage { get; private set; }

    public static string? FindCacheBuilder(string gameDir)
    {
        var candidates = new[]
        {
            Path.Combine(gameDir, "cache_builder.exe"),
            Path.Combine(gameDir, "_remaster", "tools", "cache_builder.exe"),
            Path.Combine(AppContext.BaseDirectory, "cache_builder.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<bool> BuildCachesAsync(string gameDir, Action<string> onLogLine, CancellationToken ct)
    {
        LastOutputLog = string.Empty;
        LastExitCode = null;
        LastFailureCode = null;
        LastFailureMessage = null;
        var exe = FindCacheBuilder(gameDir);
        if (exe is null)
        {
            LastOutputLog = $"cache_builder.exe not found under '{gameDir}' or '{AppContext.BaseDirectory}'.";
            LastFailureCode = "CACHE_BUILDER_MISSING";
            LastFailureMessage = "ابزار ساخت کش پیدا نشد. فایل‌های بازی را با گزینهٔ بررسی فایل‌ها ترمیم کنید.";
            onLogLine(LastFailureMessage);
            return false;
        }

        var missingDirectX = HardwareService.GetMissingLegacyDirectX(gameDir, Path.GetDirectoryName(exe));
        if (missingDirectX.Length > 0)
        {
            LastFailureCode = "DIRECTX9_RUNTIME_MISSING";
            LastFailureMessage = $"ساخت کش به DirectX قدیمی نیاز دارد. گزینهٔ «دریافت DirectX» را از تنظیمات بزنید. ({string.Join(", ", missingDirectX)})";
            LastOutputLog = $"Missing x86 DirectX runtime files: {string.Join(", ", missingDirectX)}";
            onLogLine(LastFailureMessage);
            return false;
        }

        var tailLines = new Queue<string>(80);
        var tailLock = new object();
        void AppendTail(string line)
        {
            lock (tailLock)
            {
                if (tailLines.Count >= 80) tailLines.Dequeue();
                tailLines.Enqueue(line);
            }
            onLogLine(line);
        }

        var cleanDir = Path.GetFullPath(gameDir);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = cleanDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(cleanDir);
        psi.ArgumentList.Add("--all");
        psi.ArgumentList.Add("--prune");

        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendTail(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendTail("[ERR] " + e.Data); };

        if (!proc.Start())
        {
            LastOutputLog = $"Failed to start {exe}";
            LastFailureCode = "CACHE_BUILDER_START_FAILED";
            return false;
        }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        LastExitCode = proc.ExitCode;
        lock (tailLock)
        {
            LastOutputLog = string.Join(Environment.NewLine, tailLines);
        }
        return proc.ExitCode == 0;
    }
}
