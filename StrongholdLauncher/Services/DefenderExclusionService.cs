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

    /// <summary>
    /// Ensures we only pass a dedicated launcher folder to Windows Defender exclusions,
    /// never a drive root or shared user/system folder (e.g. Downloads, Desktop, Program Files, Temp).
    /// </summary>
    internal static bool IsSafeDedicatedExclusionDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string norm;
        try { norm = NormalizePath(path); }
        catch { return false; }

        // Reject drive roots (e.g. "C:\").
        var root = Path.GetPathRoot(norm);
        if (!string.IsNullOrEmpty(root) && string.Equals(norm, root, StringComparison.OrdinalIgnoreCase))
            return false;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var forbiddenExactOrAncestor = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddForbidden(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try { forbiddenExactOrAncestor.Add(NormalizePath(p)); } catch { }
        }

        AddForbidden(userProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            AddForbidden(Path.Combine(userProfile, "Downloads"));
            AddForbidden(Path.Combine(userProfile, "OneDrive"));
        }
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        AddForbidden(localAppData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            AddForbidden(Path.Combine(localAppData, "Programs"));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        AddForbidden(programFiles);
        AddForbidden(programFilesX86);
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.System));
        AddForbidden(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86));
        AddForbidden(Path.GetTempPath());

        foreach (var f in forbiddenExactOrAncestor)
        {
            if (string.Equals(norm, f, StringComparison.OrdinalIgnoreCase))
                return false;
            // Reject ancestors of forbidden roots (e.g. "C:\Users" or "C:\Program Files").
            if (f.StartsWith(norm + "\\", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path.Trim()).TrimEnd('\\');
        // Keep drive roots ("C:") valid as "C:\"
        if (full.EndsWith(':')) full += '\\';
        return full;
    }
}