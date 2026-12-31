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
    public string RelayServer { get; set; } = string.Empty;
    public string RelayProto { get; set; } = "auto";
    public int RelayTcpPort { get; set; } = 0;
    public string RelayRoom { get; set; } = string.Empty;
    public string RelayKey { get; set; } = string.Empty;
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
            v.RelayServer = GetIniValue(text, "multiplayer", "relay") ?? string.Empty;
            var rp = (GetIniValue(text, "multiplayer", "relay_proto") ?? "auto").ToLowerInvariant();
            v.RelayProto = rp is "udp" or "tcp" ? rp : "auto";
            if (int.TryParse(GetIniValue(text, "multiplayer", "relay_tcp_port"), out var tp) && tp >= 0 && tp < 65536) v.RelayTcpPort = tp;
            v.RelayRoom = GetIniValue(text, "multiplayer", "relay_room") ?? string.Empty;
            v.RelayKey = GetIniValue(text, "multiplayer", "relay_key") ?? string.Empty;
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
        var normProto = values.RelayProto?.Trim().ToLowerInvariant() switch
        {
            "udp" => "udp",
            "tcp" => "tcp",
            _ => "auto"
        };
        text = SetIniValue(text, "multiplayer", "relay", (values.RelayServer ?? string.Empty).Trim());
        text = SetIniValue(text, "multiplayer", "relay_proto", normProto);
        text = SetIniValue(text, "multiplayer", "relay_tcp_port", Math.Clamp(values.RelayTcpPort, 0, 65535).ToString());
        text = SetIniValue(text, "multiplayer", "relay_room", (values.RelayRoom ?? string.Empty).Trim());
        text = SetIniValue(text, "multiplayer", "relay_key", (values.RelayKey ?? string.Empty).Trim());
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

    public static bool ApplyRemoteRelay(string gameDir, MultiplayerConfigDto remote)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return false;
        if (string.IsNullOrWhiteSpace(remote.RelayServer)) return false;

        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        if (!File.Exists(iniPath)) return false;

        var text = File.ReadAllText(iniPath);
        var normProto = remote.RelayProto?.Trim().ToLowerInvariant() switch
        {
            "udp" => "udp",
            "tcp" => "tcp",
            _ => "auto"
        };
        var curMode = GetIniValue(text, "multiplayer", "mode");
        var updated = text;
        if (string.IsNullOrWhiteSpace(curMode))
            updated = SetIniValue(updated, "multiplayer", "mode", "direct");
        updated = SetIniValue(updated, "multiplayer", "relay", remote.RelayServer.Trim());
        updated = SetIniValue(updated, "multiplayer", "relay_proto", normProto);
        updated = SetIniValue(updated, "multiplayer", "relay_tcp_port", Math.Clamp(remote.RelayTcpPort, 0, 65535).ToString());
        updated = SetIniValue(updated, "multiplayer", "relay_room", (remote.RelayRoom ?? string.Empty).Trim());
        updated = SetIniValue(updated, "multiplayer", "relay_key", (remote.RelayKey ?? string.Empty).Trim());

        if (updated == text) return false;
        File.WriteAllText(iniPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return true;
    }

    public static bool HasDxvkFallbackBundle(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return false;
        return File.Exists(Path.Combine(gameDir, "_remaster", "dxvk", "d3d9_v2.bin"));
    }

    public static bool ApplyDxvkVariantIfPresent(string gameDir, DxvkTier tier)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || tier == DxvkTier.None) return false;
        var variantName = tier == DxvkTier.V2_4 ? "d3d9_v2.bin" : "d3d9_v3.bin";
        var src = Path.Combine(gameDir, "_remaster", "dxvk", variantName);
        if (!File.Exists(src)) return false;

        var dst = Path.Combine(gameDir, "d3d9.dll");
        if (!File.Exists(dst) || !FilesEqualShared(src, dst))
            File.Copy(src, dst, overwrite: true);

        UpdateDxvkConfForTier(Path.Combine(gameDir, "dxvk.conf"), tier);
        return true;
    }

    internal static void UpdateDxvkConfForTier(string dxvkConfPath, DxvkTier tier)
    {
        if (!File.Exists(dxvkConfPath) || tier == DxvkTier.None) return;
        var content = File.ReadAllText(dxvkConfPath);
        var eol = content.Contains("\r\n") ? "\r\n" : "\n";
        var targetKey = tier == DxvkTier.V2_4 ? "d3d9.cachedDynamicBuffers" : "d3d9.cachedWriteOnlyBuffers";
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        bool trailingEmpty = lines.Count > 0 && lines[^1].Length == 0;
        if (trailingEmpty) lines.RemoveAt(lines.Count - 1);

        var rxActiveCache = new Regex(@"^([ \t]*)d3d9\.(?:cachedWriteOnlyBuffers|cachedDynamicBuffers)[ \t]*=.*$", RegexOptions.IgnoreCase);
        var rxMaxAvailMem = new Regex(@"^([ \t]*)(d3d9\.maxAvailableMemory[ \t]*=[ \t]*)(\d+)(.*)$", RegexOptions.IgnoreCase);
        var rxV3ActiveKey = new Regex(@"^([ \t]*)(dxvk\.(?:enableMemoryDefrag|latencySleep)[ \t]*=.*)$", RegexOptions.IgnoreCase);
        var rxV3TaggedKey = new Regex(@"^([ \t]*)#[ \t]*\[v3-only\][ \t]*(dxvk\.(?:enableMemoryDefrag|latencySleep)[ \t]*=.*)$", RegexOptions.IgnoreCase);
        bool inserted = false;
        bool hasMaxMem = false;
        var outLines = new List<string>(lines.Count + 2);
        foreach (var line in lines)
        {
            var m = rxActiveCache.Match(line);
            if (m.Success)
            {
                if (!inserted)
                {
                    outLines.Add($"{m.Groups[1].Value}{targetKey} = True");
                    inserted = true;
                }
                // Drop any additional/duplicate active cached*Buffers lines.
                continue;
            }
            if (tier == DxvkTier.V2_4)
            {
                var mm = rxMaxAvailMem.Match(line);
                if (mm.Success && int.TryParse(mm.Groups[3].Value, out var memMb))
                {
                    hasMaxMem = true;
                    // 32-bit DXVK 2.4.1 on older drivers / Intel iGPUs exhausts VA if allowed to report 3-4 GB.
                    var capped = Math.Clamp(memMb, 1024, 2048);
                    outLines.Add($"{mm.Groups[1].Value}{mm.Groups[2].Value}{capped}{mm.Groups[4].Value}");
                    continue;
                }
                var mv3 = rxV3ActiveKey.Match(line);
                if (mv3.Success)
                {
                    outLines.Add($"{mv3.Groups[1].Value}# [v3-only] {mv3.Groups[2].Value}");
                    continue;
                }
            }
            else
            {
                var mtag = rxV3TaggedKey.Match(line);
                if (mtag.Success)
                {
                    outLines.Add($"{mtag.Groups[1].Value}{mtag.Groups[2].Value}");
                    continue;
                }
            }
            outLines.Add(line);
        }
        if (!inserted)
            outLines.Add($"{targetKey} = True");
        if (tier == DxvkTier.V2_4 && !hasMaxMem)
            outLines.Add("d3d9.maxAvailableMemory = 2048");

        var updated = string.Join(eol, outLines) + (trailingEmpty ? eol : string.Empty);
        if (!string.Equals(updated, content, StringComparison.Ordinal))
            File.WriteAllText(dxvkConfPath, updated, new UTF8Encoding(false));
    }

    public static bool EnsureCompleteSh2PerfIni(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return false;
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        var orig = File.Exists(iniPath) ? File.ReadAllText(iniPath) : string.Empty;
        var updated = orig;

        static string EnsureKey(string text, string sec, string key, string defaultVal)
            => GetIniValue(text, sec, key) == null ? SetIniValue(text, sec, key, defaultVal) : text;

        static string ForceKey(string text, string sec, string key, string val)
            => string.Equals(GetIniValue(text, sec, key), val, StringComparison.Ordinal) ? text : SetIniValue(text, sec, key, val);

        updated = EnsureKey(updated, "modelcache", "enabled", "0");
        updated = EnsureKey(updated, "lazytextures", "enabled", "0");
        updated = EnsureKey(updated, "diagnostics", "resources", "0");
        updated = EnsureKey(updated, "diagnostics", "freezewatch", "0");
        updated = EnsureKey(updated, "diagnostics", "slowtextures", "0");
        updated = EnsureKey(updated, "preload", "textures", "1");
        updated = EnsureKey(updated, "preload", "audio", "1");
        updated = EnsureKey(updated, "uicache", "enabled", "1");
        updated = EnsureKey(updated, "uicache", "preload", "1");
        updated = EnsureKey(updated, "uicache", "maxdim", "0");
        updated = EnsureKey(updated, "uiscale", "enabled", "1");
        updated = EnsureKey(updated, "uitext", "vcenterfix", "1");
        updated = EnsureKey(updated, "engine", "decouple", "1");
        updated = EnsureKey(updated, "engine", "fastpost", "1");
        // Multiplayer lockstep determinism: enforce identical simulation flags on every client.
        updated = ForceKey(updated, "engine", "simfast", "1");
        updated = ForceKey(updated, "engine", "sim_parallel", "1");
        updated = ForceKey(updated, "engine", "sim_reimpl", "1");
        updated = ForceKey(updated, "engine", "sim_reimpl_e_mask", "127");
        updated = EnsureKey(updated, "textureswap", "enabled", "1");
        updated = EnsureKey(updated, "hotreload", "enabled", "1");
        updated = EnsureKey(updated, "shortcuts", "enabled", "1");
        updated = EnsureKey(updated, "shadercache", "enabled", "1");

        if (string.Equals(updated, orig, StringComparison.Ordinal)) return false;
        var tmp = iniPath + ".tmp";
        File.WriteAllText(tmp, updated, new UTF8Encoding(false));
        File.Move(tmp, iniPath, overwrite: true);
        return true;
    }

    public static bool SetSafeShadowsOff(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return false;
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        var orig = File.Exists(iniPath) ? File.ReadAllText(iniPath) : string.Empty;
        var updated = SetIniValue(orig, "graphics", "ss_mode", "0");
        if (string.Equals(updated, orig, StringComparison.Ordinal)) return false;
        var tmp = iniPath + ".tmp";
        File.WriteAllText(tmp, updated, new UTF8Encoding(false));
        File.Move(tmp, iniPath, overwrite: true);
        return true;
    }

    public static bool SetNativeD3d9Mode(string gameDir, bool enableNative)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return false;
        var d3d9Path = Path.Combine(gameDir, "d3d9.dll");
        var backupDir = Path.Combine(gameDir, "_remaster", "dxvk");
        var backupPath = Path.Combine(backupDir, "d3d9_active_backup.bin");
        if (enableNative)
        {
            if (!File.Exists(d3d9Path)) return true;
            Directory.CreateDirectory(backupDir);
            File.Copy(d3d9Path, backupPath, overwrite: true);
            File.Delete(d3d9Path);
            return true;
        }
        else
        {
            if (File.Exists(d3d9Path)) return true;
            if (!File.Exists(backupPath)) return false;
            File.Copy(backupPath, d3d9Path, overwrite: true);
            return true;
        }
    }

    public static void DisableCustomVendorIdSpoof(string dxvkConfPath)
    {
        if (!File.Exists(dxvkConfPath)) return;
        var content = File.ReadAllText(dxvkConfPath);
        var rx = new Regex(@"^([ \t]*)d3d9\.customVendorId[ \t]*=[ \t]*1002[ \t]*(\r?)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!rx.IsMatch(content)) return;
        var updated = rx.Replace(content, "$1# d3d9.customVendorId = 1002$2");
        if (!string.Equals(updated, content, StringComparison.Ordinal))
            File.WriteAllText(dxvkConfPath, updated, new UTF8Encoding(false));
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
        // Skip overwriting if sh2perf.asi is already identical (avoids IOException when a game instance is closing/running).
        if (File.Exists(dst) && FilesEqualShared(src, dst))
            return true;
        File.Copy(src, dst, overwrite: true);
        return true;
    }

    private static bool FilesEqualShared(string pathA, string pathB)
    {
        try
        {
            const FileShare share = FileShare.ReadWrite | FileShare.Delete;
            using var fa = new FileStream(pathA, FileMode.Open, FileAccess.Read, share);
            using var fb = new FileStream(pathB, FileMode.Open, FileAccess.Read, share);
            if (fa.Length != fb.Length) return false;
            var bufA = new byte[65536];
            var bufB = new byte[65536];
            while (true)
            {
                int readA = fa.Read(bufA, 0, bufA.Length);
                if (readA == 0) return true;
                int filledB = 0;
                while (filledB < readA)
                {
                    int r = fb.Read(bufB, filledB, readA - filledB);
                    if (r == 0) return false;
                    filledB += r;
                }
                if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readA)))
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    internal static string? GetIniValue(string content, string section, string key)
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

    internal static string SetIniValue(string content, string section, string key, string value)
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
