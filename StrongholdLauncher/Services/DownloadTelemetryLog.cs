using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace StrongholdLauncher.Services;

/// <summary>
/// Lightweight, thread-safe download diagnostics logger written to
/// %LocalAppData%\StrongholdLegendsLauncher\download.log.
/// Never throws — logging failures must never interrupt a download.
/// </summary>
public sealed class DownloadTelemetryLog : IDisposable
{
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private readonly object _lock = new();
    private readonly StreamWriter? _writer;
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
    private readonly ConcurrentDictionary<string, int> _httpVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _cacheHeaders = new(StringComparer.OrdinalIgnoreCase);

    public static string LogPath => Path.Combine(LocalSettingsStore.AppDataDir, "download.log");
    public double ElapsedSeconds => _sw.Elapsed.TotalSeconds;

    public DownloadTelemetryLog()
    {
        try
        {
            Directory.CreateDirectory(LocalSettingsStore.AppDataDir);
            var path = LogPath;
            if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
            {
                var prev = Path.Combine(LocalSettingsStore.AppDataDir, "download.prev.log");
                File.Move(path, prev, overwrite: true);
            }
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16 * 1024);
            _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch
        {
            _writer = null;
        }
    }

    public void RecordHttpMeta(string? httpVersion, string? xCache)
    {
        if (!string.IsNullOrWhiteSpace(httpVersion))
            _httpVersions.AddOrUpdate(httpVersion, 1, (_, c) => c + 1);
        if (!string.IsNullOrWhiteSpace(xCache))
            _cacheHeaders.AddOrUpdate(xCache.Trim().ToUpperInvariant(), 1, (_, c) => c + 1);
    }

    public string FormatHttpSummary()
    {
        var http = _httpVersions.Count == 0
            ? "none"
            : string.Join(",", _httpVersions.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value}"));
        var cache = _cacheHeaders.Count == 0
            ? "none"
            : string.Join(",", _cacheHeaders.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value}"));
        return $"http=[{http}] cache=[{cache}]";
    }

    public void Write(string tag, string message)
    {
        if (_writer is null) return;
        try
        {
            var line = $"{DateTime.UtcNow:O} +{ElapsedSeconds,7:0.00}s [{tag}] {message}";
            lock (_lock)
            {
                _writer.WriteLine(line);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _writer?.Dispose(); } catch { }
        }
    }
}
