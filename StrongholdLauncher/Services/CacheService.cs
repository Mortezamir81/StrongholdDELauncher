using System.Diagnostics;
using System.IO;

namespace StrongholdLauncher.Services;

public sealed class CacheService
{
    public static string? FindCacheBuilder(string gameDir)
    {
        var candidates = new[]
        {
            Path.Combine(gameDir, "cache_builder.exe"),
            Path.Combine(AppContext.BaseDirectory, "cache_builder.exe"),
            Path.Combine(gameDir, "_remaster", "tools", "cache_builder.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<bool> BuildCachesAsync(string gameDir, Action<string> onLogLine, CancellationToken ct)
    {
        var exe = FindCacheBuilder(gameDir);
        if (exe is null)
        {
            onLogLine("ابزار cache_builder.exe یافت نشد؛ بازی کش را هنگام اولین اجرا می‌سازد.");
            return false;
        }

        var cleanDir = gameDir.TrimEnd('\\', '/');
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"\"{cleanDir}\" --all --prune",
            WorkingDirectory = cleanDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) onLogLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) onLogLine(e.Data); };

        if (!proc.Start()) return false;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return proc.ExitCode == 0;
    }
}
