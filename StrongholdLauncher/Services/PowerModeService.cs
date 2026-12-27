using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace StrongholdLauncher.Services;

/// <summary>
/// Switches Windows into High/Best Performance power mode when the game launches from the launcher
/// and automatically restores the user's exact previous power scheme and Windows 10/11 power overlay
/// once StrongholdLegends.exe exits (or on next launcher startup if the launcher was closed mid-game).
/// Handles both classic desktops (High Performance scheme) and Modern Standby laptops (Best Performance overlay).
/// </summary>
public static class PowerModeService
{
    public static readonly Guid HighPerformanceSchemeGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid UltimatePerformanceSchemeGuid = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
    public static readonly Guid MaxPerformanceOverlayGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private static readonly object StateLock = new();
    private static readonly string DefaultStatePath = Path.Combine(TelemetryService.LogsDir, "power_restore.json");

    internal sealed class SavedPowerState
    {
        public string? OriginalSchemeGuid { get; set; }
        public string? OriginalOverlayGuid { get; set; }
        public bool AppliedScheme { get; set; }
        public bool AppliedOverlay { get; set; }
        public DateTime SavedUtc { get; set; }
    }

    internal readonly record struct PowerActivationPlan(bool SetHighPerfScheme, bool SetMaxPerfOverlay);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(ref Guid overlaySchemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    internal static PowerActivationPlan ComputeActivationPlan(Guid? currentScheme, Guid? currentOverlay)
    {
        bool needScheme = currentScheme.HasValue &&
                          currentScheme.Value != HighPerformanceSchemeGuid &&
                          currentScheme.Value != UltimatePerformanceSchemeGuid;
        bool needOverlay = currentOverlay.HasValue &&
                           currentOverlay.Value != MaxPerformanceOverlayGuid;
        return new PowerActivationPlan(needScheme, needOverlay);
    }

    public static bool ActivatePerformanceMode()
    {
        lock (StateLock)
        {
            try
            {
                // Preserve the user's true original mode if a previous session already recorded it.
                var existing = LoadState(DefaultStatePath);
                var origScheme = TryGetActiveScheme();
                var origOverlay = TryGetActualOverlayScheme();
                var plan = ComputeActivationPlan(origScheme, origOverlay);

                bool appliedScheme = existing?.AppliedScheme == true;
                bool appliedOverlay = existing?.AppliedOverlay == true;

                if (plan.SetHighPerfScheme && TrySetActiveScheme(HighPerformanceSchemeGuid))
                    appliedScheme = true;

                if (plan.SetMaxPerfOverlay && TrySetActiveOverlayScheme(MaxPerformanceOverlayGuid))
                    appliedOverlay = true;

                if (existing == null && (appliedScheme || appliedOverlay))
                {
                    var state = new SavedPowerState
                    {
                        OriginalSchemeGuid = origScheme?.ToString("D"),
                        OriginalOverlayGuid = origOverlay?.ToString("D"),
                        AppliedScheme = appliedScheme,
                        AppliedOverlay = appliedOverlay,
                        SavedUtc = DateTime.UtcNow
                    };
                    SaveState(DefaultStatePath, state);
                }

                if (appliedScheme || appliedOverlay)
                {
                    TelemetryService.Instance.LogLocalOnly("info", "launcher", "power_mode_on",
                        $"Windows Performance Mode active (schemeSet={appliedScheme} overlaySet={appliedOverlay} origScheme={existing?.OriginalSchemeGuid ?? origScheme?.ToString("D") ?? "-"} origOverlay={existing?.OriginalOverlayGuid ?? origOverlay?.ToString("D") ?? "-"})");
                }
                return appliedScheme || appliedOverlay;
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "launcher", "power_mode_error",
                    "Failed to activate Windows Performance Mode", ex);
                return false;
            }
        }
    }

    public static void RestorePreviousMode(bool onlyIfGameNotRunning = true)
    {
        lock (StateLock)
        {
            try
            {
                if (onlyIfGameNotRunning && IsGameRunning()) return;
                var state = LoadState(DefaultStatePath);
                if (state == null) return;

                bool restoredScheme = false;
                bool restoredOverlay = false;

                if (state.AppliedScheme && Guid.TryParse(state.OriginalSchemeGuid, out var origScheme))
                    restoredScheme = TrySetActiveScheme(origScheme);

                // Restore overlay AFTER classic scheme so Windows reapplies the original slider under Balanced.
                if (state.AppliedOverlay && Guid.TryParse(state.OriginalOverlayGuid, out var origOverlay))
                    restoredOverlay = TrySetActiveOverlayScheme(origOverlay);

                DeleteState(DefaultStatePath);
                TelemetryService.Instance.LogLocalOnly("info", "launcher", "power_mode_restored",
                    $"Restored Windows power mode (schemeRestored={restoredScheme} overlayRestored={restoredOverlay})");
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "launcher", "power_mode_restore_error",
                    "Failed to restore previous Windows power mode", ex);
            }
        }
    }

    internal static void SaveState(string path, SavedPowerState state)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    internal static SavedPowerState? LoadState(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<SavedPowerState>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    internal static void DeleteState(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static bool IsGameRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("StrongholdLegends");
            bool running = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return running;
        }
        catch { return false; }
    }

    private static Guid? TryGetActiveScheme()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out var ptr) != 0 || ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStructure<Guid>(ptr); }
            finally { LocalFree(ptr); }
        }
        catch { return null; }
    }

    private static bool TrySetActiveScheme(Guid scheme)
    {
        try { return PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0; }
        catch { return false; }
    }

    private static Guid? TryGetActualOverlayScheme()
    {
        try { return PowerGetActualOverlayScheme(out var g) == 0 ? g : null; }
        catch (EntryPointNotFoundException) { return null; }
        catch { return null; }
    }

    private static bool TrySetActiveOverlayScheme(Guid overlay)
    {
        try { return PowerSetActiveOverlayScheme(ref overlay) == 0; }
        catch (EntryPointNotFoundException) { return false; }
        catch { return false; }
    }
}
