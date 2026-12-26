using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace StrongholdLauncher.Services;

public sealed class LocalReplayInfo
{
    public string FullPath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string MatchUid { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string RoomName { get; init; } = string.Empty;
    public string PlayersSummary { get; init; } = string.Empty;
    public long FileSize { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public string SizeLabel => FileSize < 1024 ? $"{FileSize} B"
        : FileSize < 1048576 ? $"{FileSize / 1024.0:0.0} KB"
        : $"{FileSize / 1048576.0:0.00} MB";
    public string DateShamsi => PersianDateHelper.FormatUtcToLocalShamsi(LastWriteUtc.ToString("O"), includeTime: true);
}

public static class ReplayFileService
{
    private const uint ShlrMagic = 0x524C4853u; // "SHLR"

    public static string GetReplaysDir(string gameDir) => Path.Combine(gameDir, "Replays");

    public static void WriteRuntimeConfig(string gameDir, string serverUrl, string? username, bool recordLocal, string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;
        var path = Path.Combine(gameDir, "replay_runtime.json");
        var obj = new
        {
            serverUrl = (serverUrl ?? string.Empty).Trim().TrimEnd('/'),
            username = (username ?? string.Empty).Trim(),
            recordLocal,
            keepLocal = true,
            autoUpload = true,
            gameVersion = string.IsNullOrWhiteSpace(gameVersion) ? "1.0.5" : gameVersion.Trim()
        };
        var json = JsonSerializer.Serialize(obj, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    public static void WritePlaybackRequest(string gameDir, string shlrFullPath)
    {
        var reqPath = Path.Combine(gameDir, "replay_play.txt");
        File.WriteAllText(reqPath, Path.GetFullPath(shlrFullPath), new UTF8Encoding(false));
    }

    public static List<LocalReplayInfo> ScanLocalReplays(string gameDir)
    {
        var result = new List<LocalReplayInfo>();
        var dir = GetReplaysDir(gameDir);
        if (!Directory.Exists(dir)) return result;

        foreach (var file in Directory.GetFiles(dir, "*.shlr").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                var info = ParseHeader(file);
                if (info != null) result.Add(info);
            }
            catch { }
        }
        return result;
    }

    public static LocalReplayInfo? ParseHeader(string fullPath)
    {
        if (!File.Exists(fullPath)) return null;
        var fi = new FileInfo(fullPath);
        if (fi.Length < 12) return null;

        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs);
        var magic = br.ReadUInt32();
        var ver = br.ReadUInt16();
        _ = br.ReadUInt16(); // flags
        var metaLen = br.ReadUInt32();
        if (magic != ShlrMagic || ver != 1 || metaLen > 65536 || 12 + metaLen > fi.Length)
            return null;

        var metaBytes = br.ReadBytes((int)metaLen);
        var metaJson = Encoding.UTF8.GetString(metaBytes);
        string matchUid = Path.GetFileNameWithoutExtension(fullPath);
        string roomName = string.Empty;
        DateTime matchUtc = fi.LastWriteTimeUtc;
        bool hasStartedUtc = false;
        var players = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(metaJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("matchUid", out var mu) && mu.ValueKind == JsonValueKind.String)
                matchUid = mu.GetString() ?? matchUid;
            if (root.TryGetProperty("roomName", out var rm) && rm.ValueKind == JsonValueKind.String)
                roomName = rm.GetString() ?? string.Empty;
            if (root.TryGetProperty("startedUtc", out var su) && su.ValueKind == JsonValueKind.String)
            {
                if (DateTime.TryParse(su.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var dt))
                {
                    matchUtc = dt;
                    hasStartedUtc = true;
                }
            }
            if (root.TryGetProperty("players", out var pl) && pl.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pl.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.String)
                    {
                        var s = p.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) players.Add(s);
                    }
                }
            }
        }
        catch { }

        if (!hasStartedUtc && matchUid.Length >= 15 &&
            DateTime.TryParseExact(matchUid[..15], "yyyyMMdd-HHmmss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var uidDt))
        {
            matchUtc = uidDt;
        }

        var playersSummary = players.Count > 0 ? string.Join(" vs ", players) : "—";
        var title = !string.IsNullOrWhiteSpace(roomName) ? roomName : (players.Count > 0 ? playersSummary : matchUid);
        return new LocalReplayInfo
        {
            FullPath = fullPath,
            FileName = fi.Name,
            MatchUid = matchUid,
            Title = title,
            RoomName = roomName,
            PlayersSummary = playersSummary,
            FileSize = fi.Length,
            LastWriteUtc = matchUtc
        };
    }
}
