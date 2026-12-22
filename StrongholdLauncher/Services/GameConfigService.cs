using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

public sealed class GameConfigValues
{
    public string Language { get; set; } = "fa";
    public string Difficulty { get; set; } = "Normal";
    public string MultiplayerMode { get; set; } = "direct";
    public string PeerIp { get; set; } = string.Empty;
    public int Port { get; set; } = 27055;
    public bool ShowDxvkHud { get; set; } = false;
    public CpuTier ConfiguredCpuTier { get; set; } = CpuTier.Auto;
}

public sealed class GameConfigService
{
    public GameConfigValues Read(string gameDir)
    {
        var v = new GameConfigValues();
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        if (File.Exists(iniPath))
        {
            var text = File.ReadAllText(iniPath);
            v.Language = GetIniValue(text, "persian", "language") ?? "fa";
            v.Difficulty = GetIniValue(text, "ai", "difficulty") ?? "Normal";
            v.MultiplayerMode = GetIniValue(text, "multiplayer", "mode") ?? "direct";
            v.PeerIp = GetIniValue(text, "multiplayer", "peer_ip") ?? string.Empty;
            if (int.TryParse(GetIniValue(text, "multiplayer", "port"), out var p) && p > 0 && p < 65536) v.Port = p;
            var tier = GetIniValue(text, "launcher", "cpu_tier");
            if (Enum.TryParse<CpuTier>(tier, true, out var ct)) v.ConfiguredCpuTier = ct;
        }

        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (File.Exists(dxvkPath))
        {
            foreach (var line in File.ReadAllLines(dxvkPath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("dxvk.hud", StringComparison.OrdinalIgnoreCase) && !trimmed.StartsWith('#'))
                {
                    v.ShowDxvkHud = true;
                    break;
                }
            }
        }
        return v;
    }

    public void Write(string gameDir, GameConfigValues values, CpuTier effectiveCpuTier)
    {
        Directory.CreateDirectory(gameDir);
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        var text = File.Exists(iniPath) ? File.ReadAllText(iniPath) : string.Empty;

        text = SetIniValue(text, "persian", "language", values.Language == "en" ? "en" : "fa");
        text = SetIniValue(text, "ai", "difficulty", values.Difficulty);
        text = SetIniValue(text, "multiplayer", "mode", values.MultiplayerMode);
        text = SetIniValue(text, "multiplayer", "peer_ip", values.PeerIp.Trim());
        text = SetIniValue(text, "multiplayer", "port", values.Port.ToString());
        text = SetIniValue(text, "launcher", "cpu_tier", values.ConfiguredCpuTier.ToString());
        text = SetIniValue(text, "launcher", "cpu_tier_effective", effectiveCpuTier.ToString());
        File.WriteAllText(iniPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // If tier-specific sh2perf_*.asi variants exist in the game folder, activate the selected build.
        ApplyCpuVariantIfPresent(gameDir, effectiveCpuTier);

        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (File.Exists(dxvkPath))
        {
            var lines = File.ReadAllLines(dxvkPath).ToList();
            bool found = false;
            for (int i = 0; i < lines.Count; i++)
            {
                var t = lines[i].Trim();
                if (Regex.IsMatch(t, @"^#?\s*dxvk\.hud\s*=", RegexOptions.IgnoreCase))
                {
                    lines[i] = values.ShowDxvkHud
                        ? "dxvk.hud = fps,frametimes,gpuload,compiler"
                        : "# dxvk.hud = fps,frametimes,gpuload,compiler";
                    found = true;
                    break;
                }
            }
            if (!found && values.ShowDxvkHud)
                lines.Add("dxvk.hud = fps,frametimes,gpuload,compiler");
            File.WriteAllLines(dxvkPath, lines, new UTF8Encoding(false));
        }
    }

    public static bool ApplyCpuVariantIfPresent(string gameDir, CpuTier effectiveTier)
    {
        // Stored under _remaster\cpu\*.bin (NOT root *.asi) so Miles Sound System (Mss32.dll) never loads all 3 at once!
        var variantName = effectiveTier switch
        {
            CpuTier.Avx512 => "sh2perf_avx512.bin",
            CpuTier.Avx2 => "sh2perf_avx2.bin",
            _ => "sh2perf_sse2.bin"
        };
        var src = Path.Combine(gameDir, "_remaster", "cpu", variantName);
        if (!File.Exists(src)) return false;
        var dst = Path.Combine(gameDir, "sh2perf.asi");
        File.Copy(src, dst, overwrite: true);
        return true;
    }

    private static string? GetIniValue(string content, string section, string key)
    {
        string cur = "";
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
                cur = line[1..^1].Trim();
            else if (cur.Equals(section, StringComparison.OrdinalIgnoreCase) && !line.StartsWith(';'))
            {
                var eq = line.IndexOf('=');
                if (eq > 0 && line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    return line[(eq + 1)..].Trim();
            }
        }
        return null;
    }

    private static string SetIniValue(string content, string section, string key, string value)
    {
        var eol = content.Contains("\r\n") ? "\r\n" : "\n";
        var lines = content.Length == 0 ? new List<string>() : content.Replace("\r\n", "\n").Split('\n').ToList();
        int secStart = -1, secEnd = lines.Count;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.StartsWith('[') && t.EndsWith(']'))
            {
                var name = t[1..^1].Trim();
                if (secStart >= 0) { secEnd = i; break; }
                if (name.Equals(section, StringComparison.OrdinalIgnoreCase)) secStart = i;
            }
        }
        if (secStart < 0)
        {
            if (lines.Count > 0 && lines[^1].Length > 0) lines.Add("");
            lines.Add($"[{section}]");
            lines.Add($"{key}={value}");
            return string.Join(eol, lines);
        }
        for (int i = secStart + 1; i < secEnd; i++)
        {
            var t = lines[i].Trim();
            if (t.StartsWith(';')) continue;
            var eq = t.IndexOf('=');
            if (eq > 0 && t[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{key}={value}";
                return string.Join(eol, lines);
            }
        }
        lines.Insert(secEnd, $"{key}={value}");
        return string.Join(eol, lines);
    }
}
