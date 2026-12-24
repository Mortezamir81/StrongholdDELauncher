using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

public sealed class LocalSettingsStore
{
    public static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StrongholdLegendsLauncher");

    private static readonly string SettingsPath = Path.Combine(AppDataDir, "settings.json");

    public LauncherSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var s = JsonSerializer.Deserialize<LauncherSettings>(json);
                if (s != null) return s;
            }
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "config", "settings_load_error", "Failed to load settings.json; using defaults", ex);
        }

        return new LauncherSettings
        {
            GameInstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games", "Stronghold Legends Definitive Edition")
        };
    }

    public void Save(LauncherSettings settings)
    {
        Directory.CreateDirectory(AppDataDir);
        var tmp = SettingsPath + ".tmp";
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, SettingsPath, overwrite: true);
    }
}

public sealed record StoredSession(string Token, string Username, string Role, DateTime ExpiresUtc);

/// <summary>
/// Encrypts the user's session token using Windows DPAPI (crypt32.dll) — zero extra NuGet packages,
/// works identically on Windows 7 SP1 through Windows 11.
/// </summary>
public sealed class SessionStore
{
    private static readonly string SessionPath = Path.Combine(LocalSettingsStore.AppDataDir, "session.dat");

    public StoredSession? Load()
    {
        try
        {
            if (!File.Exists(SessionPath)) return null;
            var encrypted = File.ReadAllBytes(SessionPath);
            var raw = Unprotect(encrypted);
            if (raw is null) return null;
            var s = JsonSerializer.Deserialize<StoredSession>(Encoding.UTF8.GetString(raw));
            if (s is null || string.IsNullOrWhiteSpace(s.Token) || s.ExpiresUtc <= DateTime.UtcNow)
                return null;
            return s;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "auth", "session_load_error", "Failed to decrypt or deserialize session.dat", ex);
            return null;
        }
    }

    public void Save(StoredSession session)
    {
        Directory.CreateDirectory(LocalSettingsStore.AppDataDir);
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(session));
        var enc = Protect(plain);
        var tmp = SessionPath + ".tmp";
        File.WriteAllBytes(tmp, enc);
        File.Move(tmp, SessionPath, overwrite: true);
    }

    public void Clear()
    {
        try { if (File.Exists(SessionPath)) File.Delete(SessionPath); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] Protect(byte[] data)
    {
        var inBlob = new DATA_BLOB();
        var outBlob = new DATA_BLOB();
        var buf = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buf, data.Length);
            inBlob.cbData = data.Length;
            inBlob.pbData = buf;
            if (!CryptProtectData(ref inBlob, "SHLLauncher", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x01 /*UI_FORBIDDEN*/, ref outBlob))
                throw new InvalidOperationException($"CryptProtectData failed: {Marshal.GetLastWin32Error()}");
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[]? Unprotect(byte[] data)
    {
        var inBlob = new DATA_BLOB();
        var outBlob = new DATA_BLOB();
        var buf = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buf, data.Length);
            inBlob.cbData = data.Length;
            inBlob.pbData = buf;
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x01 /*UI_FORBIDDEN*/, ref outBlob))
                return null;
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}
