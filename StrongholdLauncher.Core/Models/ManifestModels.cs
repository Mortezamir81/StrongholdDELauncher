using System.Text.Json.Serialization;

namespace StrongholdLauncher.Core.Models;

public sealed class SignedManifestEnvelope
{
    [JsonPropertyName("manifestJson")]
    public string ManifestJson { get; set; } = string.Empty;

    [JsonPropertyName("signatureBase64")]
    public string SignatureBase64 { get; set; } = string.Empty;
}

public sealed class GameManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("gameId")]
    public string GameId { get; set; } = "strongholdlegends";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;

    [JsonPropertyName("releaseNotes")]
    public List<string> ReleaseNotes { get; set; } = [];

    [JsonPropertyName("totalRawBytes")]
    public long TotalRawBytes { get; set; }

    [JsonPropertyName("totalCompressedBytes")]
    public long TotalCompressedBytes { get; set; }

    [JsonPropertyName("files")]
    public List<ManifestFile> Files { get; set; } = [];

    [JsonPropertyName("deletedFiles")]
    public List<string> DeletedFiles { get; set; } = [];

    /// <summary>Files preserved on update if they already exist (user preferences like language, peer_ip, difficulty).</summary>
    [JsonPropertyName("preserveIfExists")]
    public List<string> PreserveIfExists { get; set; } = ["sh2perf.ini"];

    /// <summary>True when cache_builder.exe should run locally after update to regenerate ui/shader caches.</summary>
    [JsonPropertyName("requiresCacheRebuild")]
    public bool RequiresCacheRebuild { get; set; } = true;

    /// <summary>When true, players must install this update before launching the game.</summary>
    [JsonPropertyName("isMandatory")]
    public bool IsMandatory { get; set; } = false;

    /// <summary>Optional minimum supported game version; clients below this version are forced to update.</summary>
    [JsonPropertyName("minSupportedVersion")]
    public string? MinSupportedVersion { get; set; }
}

public sealed class ManifestFile
{
    /// <summary>Game-relative path using forward slashes (e.g. "interface/images.png").</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("compressedSize")]
    public long CompressedSize { get; set; }

    /// <summary>Relative URL under the objects endpoint (e.g. "ab/abcdef....zst").</summary>
    [JsonPropertyName("objectPath")]
    public string ObjectPath { get; set; } = string.Empty;

    [JsonPropertyName("compression")]
    public string Compression { get; set; } = "zstd";
}

public sealed class GameContentDto
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = "Stronghold Legends: Definitive Remaster";

    [JsonPropertyName("subtitle")]
    public string Subtitle { get; set; } = "نسخه بازسازی‌شده و بومی‌سازی‌شده فارسی";

    [JsonPropertyName("heroImageUrl")]
    public string? HeroImageUrl { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("features")]
    public List<FeatureItem> Features { get; set; } = [];

    [JsonPropertyName("requirements")]
    public SystemRequirementsDto Requirements { get; set; } = new();

    [JsonPropertyName("gallery")]
    public List<GalleryItem> Gallery { get; set; } = [];

    [JsonPropertyName("comparisons")]
    public List<ComparePair> Comparisons { get; set; } = [];

    [JsonPropertyName("changelog")]
    public List<ChangelogEntry> Changelog { get; set; } = [];

    /// <summary>Optional live relay configuration pushed dynamically to all launchers without requiring a game update.</summary>
    [JsonPropertyName("multiplayer")]
    public MultiplayerConfigDto? Multiplayer { get; set; }
}

public sealed class MultiplayerConfigDto
{
    [JsonPropertyName("relayServer")]
    public string RelayServer { get; set; } = string.Empty;

    [JsonPropertyName("relayProto")]
    public string RelayProto { get; set; } = "auto";

    [JsonPropertyName("relayTcpPort")]
    public int RelayTcpPort { get; set; } = 0;

    [JsonPropertyName("relayRoom")]
    public string RelayRoom { get; set; } = string.Empty;

    [JsonPropertyName("relayKey")]
    public string RelayKey { get; set; } = string.Empty;
}

public sealed class FeatureItem
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;
}

public sealed class SystemRequirementsDto
{
    [JsonPropertyName("minimum")]
    public List<string> Minimum { get; set; } = [];

    [JsonPropertyName("recommended")]
    public List<string> Recommended { get; set; } = [];
}

public sealed class GalleryItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("caption")]
    public string Caption { get; set; } = string.Empty;

    [JsonPropertyName("imageUrl")]
    public string ImageUrl { get; set; } = string.Empty;

    [JsonPropertyName("thumbUrl")]
    public string? ThumbUrl { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;
}

public sealed class ComparePair
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("beforeUrl")]
    public string BeforeUrl { get; set; } = string.Empty;

    [JsonPropertyName("afterUrl")]
    public string AfterUrl { get; set; } = string.Empty;

    [JsonPropertyName("beforeLabel")]
    public string BeforeLabel { get; set; } = "نسخه اصلی";

    [JsonPropertyName("afterLabel")]
    public string AfterLabel { get; set; } = "بازسازی‌شده";
}

public sealed class ChangelogEntry
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("notes")]
    public List<string> Notes { get; set; } = [];
}

public enum CpuTier
{
    Auto = 0,
    Sse2 = 1,
    Avx2 = 2,
    Avx512 = 3
}

public sealed class GpuInfo
{
    public string Name { get; set; } = "نامشخص";
    public string Vendor { get; set; } = string.Empty;
    public long DedicatedVramBytes { get; set; }
    public string DriverVersion { get; set; } = string.Empty;
    public uint VendorId { get; set; }
    public uint DeviceId { get; set; }
    public bool IsPrimary { get; set; }
    public string VramDisplay => DedicatedVramBytes > 0
        ? $"{DedicatedVramBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB"
        : "نامشخص";
}

public sealed class HardwareProfile
{
    public string CpuName { get; set; } = "نامشخص";
    public int LogicalCores { get; set; }
    public bool SupportsSse2 { get; set; }
    public bool SupportsAvx { get; set; }
    public bool SupportsAvx2 { get; set; }
    public bool SupportsAvx512 { get; set; }
    public CpuTier DetectedBestCpuTier { get; set; } = CpuTier.Sse2;
    public long TotalRamBytes { get; set; }
    public string OsDescription { get; set; } = string.Empty;
    public bool VulkanAvailable { get; set; }
    public bool HasVc2010X86 { get; set; }
    public bool HasD3dx9_41 { get; set; }
    public bool HasD3dx9_43 { get; set; }
    public List<GpuInfo> Gpus { get; set; } = [];
}

public sealed class LauncherSettings
{
    public string ServerBaseUrl { get; set; } = "https://updater.alcatrack.ir";
    public bool UseLocalServerInDebug { get; set; } = false;
    public string LocalServerBaseUrl { get; set; } = "http://localhost:10507";
    public string GameInstallDir { get; set; } = string.Empty;
    public string InstalledGameVersion { get; set; } = string.Empty;
    public int MaxConcurrentDownloads { get; set; } = 8;
    public long BandwidthLimitBytesPerSec { get; set; } = 0; // 0 = unlimited
    public CpuTier SelectedCpuTier { get; set; } = CpuTier.Auto;
    public bool AutoBuildCachesAfterUpdate { get; set; } = true;
    public bool AllowInsecureLocalhostDev { get; set; } = false;
    public bool RequireManifestSignature { get; set; } = true;
    public string ManifestPublicKeyBase64 { get; set; } = "7puNcV0hVMi/LRbr5+J1QBT6IQsRJyOmrjJ6q3hGFgk=";
    /// <summary>When false (default), the launcher automatically keeps relay settings synced from the server's content.json.</summary>
    public bool UseCustomRelayOverride { get; set; } = false;
    public MultiplayerConfigDto? CachedRemoteRelay { get; set; }
    /// <summary>When true, local host matches are automatically recorded into &lt;gameDir&gt;\Replays\ for testing.</summary>
    public bool RecordLocalForTest { get; set; } = false;
}

public sealed class DownloadResumeState
{
    public string TargetVersion { get; set; } = string.Empty;
    public string InstallDir { get; set; } = string.Empty;
    public List<string> CompletedPaths { get; set; } = [];
    public Dictionary<string, long> PartialBytes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long SavedDownloadedBytes { get; set; }
    public long SavedTotalBytes { get; set; }
    public int SavedFilesDone { get; set; }
    public int SavedTotalFiles { get; set; }
    public double SavedPercent { get; set; }
    public string UpdatedUtc { get; set; } = string.Empty;
}

// --- Auth & Ticket DTOs ---

public sealed class AuthRequestDto
{
    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string? Email { get; set; }
}

public sealed class AuthResponseDto
{
    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("expiresUtc")]
    public string ExpiresUtc { get; set; } = string.Empty;
}

public sealed class TicketSummaryDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "open";

    [JsonPropertyName("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;

    [JsonPropertyName("updatedUtc")]
    public string UpdatedUtc { get; set; } = string.Empty;

    [JsonPropertyName("messageCount")]
    public int MessageCount { get; set; }
}

public sealed class TicketDetailDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "open";

    [JsonPropertyName("systemInfo")]
    public string? SystemInfo { get; set; }

    [JsonPropertyName("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;

    [JsonPropertyName("updatedUtc")]
    public string UpdatedUtc { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<TicketMessageDto> Messages { get; set; } = [];
}

public sealed class TicketMessageDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("senderRole")]
    public string SenderRole { get; set; } = "user"; // user | admin

    [JsonPropertyName("senderName")]
    public string SenderName { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;

    [JsonPropertyName("attachmentUrl")]
    public string? AttachmentUrl { get; set; }

    [JsonPropertyName("attachmentName")]
    public string? AttachmentName { get; set; }

    [JsonPropertyName("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;
}

// --- Match Replay DTOs ---

public sealed class ReplaySummaryDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("matchUid")]
    public string MatchUid { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }

    [JsonPropertyName("roomName")]
    public string? RoomName { get; set; }

    [JsonPropertyName("players")]
    public List<string> Players { get; set; } = [];

    [JsonPropertyName("hostUser")]
    public string? HostUser { get; set; }

    [JsonPropertyName("gameVersion")]
    public string? GameVersion { get; set; }

    [JsonPropertyName("durationSec")]
    public int DurationSec { get; set; }

    [JsonPropertyName("choreCount")]
    public int ChoreCount { get; set; }

    [JsonPropertyName("snapshotCount")]
    public int SnapshotCount { get; set; }

    [JsonPropertyName("fileSize")]
    public long FileSize { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "complete";

    [JsonPropertyName("isPinned")]
    public bool IsPinned { get; set; }

    [JsonPropertyName("isPublic")]
    public bool IsPublic { get; set; }

    [JsonPropertyName("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;
}

public sealed class ReplayListResponseDto
{
    [JsonPropertyName("items")]
    public List<ReplaySummaryDto> Items { get; set; } = [];

    [JsonPropertyName("total")]
    public long Total { get; set; }
}
