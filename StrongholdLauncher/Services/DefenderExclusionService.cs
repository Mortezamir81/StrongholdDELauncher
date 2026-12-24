using System.Diagnostics;
using System.IO;

namespace StrongholdLauncher.Services;

/// <summary>
/// Best-effort Windows Defender path exclusions via Add-MpPreference.
/// Requires an elevated process (the launcher runs as requireAdministrator).
/// Silently no-ops when Defender is disabled or a third-party AV manages the system.
/// </summary>
public static class DefenderExclusionService
{
    // Paths successfully excluded in this session — skip re-running PowerShell for them.
    private static readonly HashSet<string> ExcludedThisSession = new(StringComparer.OrdinalIgnoreCase);

    public static async Task TryAddExclusionsAsync(params string[] paths)
    {
        try
        {
            string[] fullPaths;
            lock (ExcludedThisSession)
            {
                fullPaths = paths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(NormalizePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(p => !ExcludedThisSession.Contains(p))
                    .ToArray();
            }
            if (fullPaths.Length == 0) return;

            var quoted = string.Join(",", fullPaths.Select(p => "'" + p.Replace("'", "''") + "'"));
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"try {{ Add-MpPreference -ExclusionPath {quoted} -ErrorAction Stop }} catch {{ exit 1 }}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var proc = Process.Start(psi);
            if (proc is null) return;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
                if (proc.ExitCode == 0)
                {
                    lock (ExcludedThisSession)
                        foreach (var p in fullPaths) ExcludedThisSession.Add(p);
                }
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            // Best-effort: never block or fail the install because of AV configuration.
            TelemetryService.Instance.LogLocalOnly("warning", "launcher", "defender_exclusion_error", "Add-MpPreference invocation failed", ex);
        }
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path.Trim()).TrimEnd('\\');
        // Keep drive roots ("C:") valid as "C:\"
        if (full.EndsWith(':')) full += '\\';
        return full;
    }
}