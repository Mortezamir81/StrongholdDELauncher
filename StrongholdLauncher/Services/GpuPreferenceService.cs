using System.IO;
using Microsoft.Win32;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

/// <summary>
/// Best-effort safeguard that registers StrongholdLegends.exe under Windows 10 (1803+)/11
/// Graphics Settings as "High performance" (GpuPreference=2;) on hybrid/multi-GPU systems.
/// Preserves any existing DirectX user flags and leaves explicit Power Saving (1) intact.
/// </summary>
public static class GpuPreferenceService
{
    private const string DirectXUserGpuPrefsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const int MinWindowsBuild = 17134; // Windows 10 1803

    public static bool EnsureHighPerformancePreference(string exePath, IReadOnlyList<GpuInfo> gpus)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(exePath)) return false;
            if (!IsSupportedOsVersion(Environment.OSVersion.Version)) return false;
            if (!ShouldApplyHighPerformance(gpus)) return false;

            var fullExePath = Path.GetFullPath(exePath.Trim());
            using var key = Registry.CurrentUser.CreateSubKey(DirectXUserGpuPrefsKey, writable: true);
            if (key == null) return false;

            var existing = key.GetValue(fullExePath) as string;
            var updated = MergeHighPerformanceValue(existing);
            if (updated == null) return false;

            key.SetValue(fullExePath, updated, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly(
                "warning", "launcher", "gpu_pref_error",
                "Failed to write Windows DirectX UserGpuPreferences", ex);
            return false;
        }
    }

    internal static bool IsSupportedOsVersion(Version osVersion)
        => osVersion.Major > 10 || (osVersion.Major == 10 && osVersion.Build >= MinWindowsBuild);

    internal static bool ShouldApplyHighPerformance(IReadOnlyList<GpuInfo> gpus)
        => gpus.Count > 1 && gpus.Any(g => !g.IsIntegrated);

    /// <summary>
    /// Returns the new registry value string to write, or null if no change is needed
    /// (already GpuPreference=2 or explicitly set to GpuPreference=1).
    /// </summary>
    internal static string? MergeHighPerformanceValue(string? existingValue)
    {
        if (string.IsNullOrWhiteSpace(existingValue))
            return "GpuPreference=2;";

        var parts = existingValue
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        int gpuPrefIdx = -1;
        string? gpuPrefVal = null;
        for (int i = 0; i < parts.Count; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq > 0 && parts[i][..eq].Trim().Equals("GpuPreference", StringComparison.OrdinalIgnoreCase))
            {
                gpuPrefIdx = i;
                gpuPrefVal = parts[i][(eq + 1)..].Trim();
                break;
            }
        }

        if (gpuPrefVal == "2" || gpuPrefVal == "1")
            return null;

        if (gpuPrefIdx >= 0)
            parts[gpuPrefIdx] = "GpuPreference=2";
        else
            parts.Add("GpuPreference=2");

        return string.Join(";", parts) + ";";
    }
}
