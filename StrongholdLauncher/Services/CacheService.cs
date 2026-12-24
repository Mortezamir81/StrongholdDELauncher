using System.Diagnostics;
using System.IO;
using System.Text;

namespace StrongholdLauncher.Services;

public sealed class CacheService
{
    public string LastOutputLog { get; private set; } = string.Empty;
    public int? LastExitCode { get; private set; }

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
        LastOutputLog = string.Empty;
        LastExitCode = null;
        var exe = FindCacheBuilder(gameDir);
        if (exe is null)
        {
            LastOutputLog = $"cache_builder.exe not found under '{gameDir}' or '{AppContext.BaseDirectory}'.";
            onLogLine("ابزار cache_builder.exe یافت نشد؛ بازی کش را هنگام اولین اجرا می‌سازد.");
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
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendTail(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendTail("[ERR] " + e.Data); };

        if (!proc.Start())
        {
            LastOutputLog = $"Failed to start {exe}";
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
