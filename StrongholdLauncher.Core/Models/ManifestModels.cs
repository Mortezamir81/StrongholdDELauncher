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

    /// <summary>Optional remote GPU/preset classification rules so tiers can be tuned without updating the launcher.</summary>
    [JsonPropertyName("graphicsRules")]
    public GraphicsRulesDto? GraphicsRules { get; set; }
}

public sealed class GraphicsRulesDto
{
    [JsonPropertyName("gpuOverrides")]
    public List<GpuRuleEntry> GpuOverrides { get; set; } = [];

    [JsonPropertyName("ultraMinScore")]
    public int UltraMinScore { get; set; } = 72;

    [JsonPropertyName("highMinScore")]
    public int HighMinScore { get; set; } = 52;

    [JsonPropertyName("mediumMinScore")]
    public int MediumMinScore { get; set; } = 36;

    [JsonPropertyName("lowMinScore")]
    public int LowMinScore { get; set; } = 20;
}

public sealed class GpuRuleEntry
{
    [JsonPropertyName("nameContains")]
    public string? NameContains { get; set; }

    [JsonPropertyName("vendorId")]
    public uint? VendorId { get; set; }

    [JsonPropertyName("deviceId")]
    public uint? DeviceId { get; set; }

    /// <summary>One of: Ultra, High, Medium, Low, Potato.</summary>
    [JsonPropertyName("preset")]
    public string Preset { get; set; } = "High";
}

public enum GraphicsPresetId
{
    Auto = 0,
    Ultra = 1,
    High = 2,
    Medium = 3,
    Low = 4,
    Potato = 5,
    Custom = 6,
    Original = 7
}

public sealed class GraphicsProfileSettings
{
    // Anti-aliasing & resolution scaling
    public int MultiSamples { get; set; } = 2;              // 0=Off, 1=2x, 2=4x, 3=8x
    public bool ForceSampleRateShading { get; set; } = false;
    public bool SsaaEnabled { get; set; } = false;
    public float SsaaTrees { get; set; } = 0.50f;
    public float SsaaTerrain { get; set; } = 0.50f;
    public float SsaaObjects { get; set; } = 0.50f;
    public float SsaaWater { get; set; } = 0.00f;
    public float SsaaFfp { get; set; } = 0.00f;

    // Shadows & GTAO
    public int SsMode { get; set; } = 1;                    // 0=Off, 1=Balanced, 2=Dramatic, 3=SunOnly, 4=Debug
    public bool SsV2 { get; set; } = true;
    public int ShadowResolution { get; set; } = 2048;       // 512, 1024, 2048, 4096
    public int ShadowMode { get; set; } = 2;                // 1=All, 2=OnScreen+Buildings, 3=Buildings+FootShadows
    public bool RtShadows { get; set; } = true;

    // Shaders & material overhauls
    public bool LightP1 { get; set; } = true;
    public bool LightV2 { get; set; } = true;
    public bool PostP2 { get; set; } = true;
    public int BloomMode { get; set; } = 3;                 // 0..3
    public bool TreeV2 { get; set; } = true;
    public bool TreeP3 { get; set; } = true;
    public bool TreeV3 { get; set; } = true;
    public bool TreeNatural { get; set; } = true;
    public bool WaterP4 { get; set; } = true;
    public bool WaterV2 { get; set; } = true;
    public bool CliffP5 { get; set; } = true;
    public bool TerrainV2 { get; set; } = true;
    public bool BldgNormalsV2 { get; set; } = true;
    public int NormalMode { get; set; } = 1;                // 0..2
    public bool ReliefP6 { get; set; } = true;
    public bool PomV2 { get; set; } = true;
    public bool CastleWeather { get; set; } = true;
    public int HighLodMode { get; set; } = 1;               // 0=Orig, 1=Smart 2.7x, 2=Always Full
    public float LodBias { get; set; } = -1.00f;            // -2.0..0.0
    public bool StartOriginal { get; set; } = false;        // [textureswap] startoriginal=1 (classic 2006 visuals)

    // Optional Next-Gen Atmosphere
    public bool NextGenEnabled { get; set; } = false;
    public int NextGenPreset { get; set; } = 1;             // 0..4

    // CPU & memory scaling
    public int UiCacheKeepMb { get; set; } = 1024;          // 128..1536
    public int UiMaxDim { get; set; } = 0;                  // 0=auto (full on >3.2GB RAM, 2048 on low RAM), or 512..4096
    public int AnimRate { get; set; } = 4;                  // 1..8 (adaptive)
    public int SkinningThreads { get; set; } = 0;           // 0=auto
    public int MaxAvailableMemoryMb { get; set; } = 4096;   // dxvk.conf

    public GraphicsProfileSettings Clone() => (GraphicsProfileSettings)MemberwiseClone();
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
    public long SharedSystemMemoryBytes { get; set; }
    public string DriverVersion { get; set; } = string.Empty;
    public uint VendorId { get; set; }
    public uint DeviceId { get; set; }
    public bool IsPrimary { get; set; }
    public bool IsIntegrated
    {
        get
        {
            var n = Name ?? "";
            if (DedicatedVramBytes > 0 && DedicatedVramBytes < 512L * 1024 * 1024) return true;
            if (VendorId == 0x8086 &&
                (n.Contains("UHD", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("HD Graphics", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("Iris", StringComparison.OrdinalIgnoreCase)) &&
                !n.Contains("Arc", StringComparison.OrdinalIgnoreCase))
                return true;
            if (VendorId == 0x1002 &&
                DedicatedVramBytes <= 1024L * 1024 * 1024 &&
                SharedSystemMemoryBytes >= 2L * 1024 * 1024 * 1024 &&
                !n.Contains("RX ", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }
    }
    public string VramDisplay => DedicatedVramBytes > 0
        ? $"{DedicatedVramBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB"
        : "نامشخص";
}

public sealed class DisplayMonitorInfo
{
    public int Index { get; set; } = 1;
    public string DeviceName { get; set; } = string.Empty; // e.g. \\.\DISPLAY1
    public string FriendlyName { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int RefreshHz { get; set; } = 60;
    public int BoundsX { get; set; }
    public int BoundsY { get; set; }
    public List<int> SupportedRefreshRates { get; set; } = [];

    public string DisplayLabel
    {
        get
        {
            var prim = IsPrimary ? " (اصلی)" : "";
            var fname = !string.IsNullOrWhiteSpace(FriendlyName) ? $" · {FriendlyName}" : "";
            return $"مانیتور {Index}{prim}{fname} — \u200E{Width}\u200E×\u200E{Height}\u200E @ \u200E{RefreshHz}Hz\u200E";
        }
    }

    public override string ToString() => DisplayLabel;
}

public enum DxvkTier
{
    None = 0,
    V2_4 = 1,
    V3_1 = 2
}

public sealed class VulkanDeviceReport
{
    public string Name { get; set; } = string.Empty;
    public uint VendorId { get; set; }
    public uint DeviceId { get; set; }
    public string DeviceType { get; set; } = "Other"; // Discrete, Integrated, Virtual, Cpu, Other
    public uint ApiVersionRaw { get; set; }
    public string ApiVersionText { get; set; } = string.Empty;
    public uint DriverVersionRaw { get; set; }
    public bool SupportsVulkan13 { get; set; }
    public bool HasLoadStoreOpNone { get; set; }
    public bool HasMaintenance5 { get; set; }
    public bool IsHardware => !string.Equals(DeviceType, "Cpu", StringComparison.OrdinalIgnoreCase);
    public bool IsDxvk24Compatible => IsHardware && SupportsVulkan13;
    public bool IsDxvkCompatible => IsHardware && SupportsVulkan13 && HasLoadStoreOpNone && HasMaintenance5;
}

public sealed class VulkanCompatibilityReport
{
    public bool HasLoader64 { get; set; }
    public bool HasLoader32 { get; set; }
    public string LoaderVersionText { get; set; } = string.Empty;
    public bool IsCompatible { get; set; }
    public bool IsDxvk24Compatible { get; set; }
    public DxvkTier BestAvailableTier { get; set; } = DxvkTier.None;
    public bool HasOnlyOutdatedDriverIssue { get; set; }
    public string StatusBadgeText { get; set; } = "Vulkan ✕";
    public string? PreferredDeviceName { get; set; }
    public string? PreferredDeviceApiVersion { get; set; }
    public string? FallbackDeviceName { get; set; }
    public string? FallbackDeviceApiVersion { get; set; }
    public string? UserMessageFa { get; set; }
    public string? ProbeError { get; set; }
    public List<VulkanDeviceReport> Devices { get; set; } = [];
}

public sealed class HardwareProfile
{
    public string CpuName { get; set; } = "نامشخص";
    public int PhysicalCores { get; set; }
    public int LogicalCores { get; set; }
    public int PrimaryMonitorWidth { get; set; } = 1920;
    public int PrimaryMonitorHeight { get; set; } = 1080;
    public int PrimaryMonitorRefreshHz { get; set; } = 60;
    public List<DisplayMonitorInfo> Monitors { get; set; } = [];
    public bool IsSimulated { get; set; }
    public string? SimulatedLabel { get; set; }
    public bool SupportsSse2 { get; set; }
    public bool SupportsAvx { get; set; }
    public bool SupportsAvx2 { get; set; }
    public bool SupportsAvx512 { get; set; }
    public CpuTier DetectedBestCpuTier { get; set; } = CpuTier.Sse2;
    public long TotalRamBytes { get; set; }
    public string OsDescription { get; set; } = string.Empty;
    public bool VulkanAvailable { get; set; }
    public bool HasVulkan32Loader { get; set; }
    public bool HasVulkan64Loader { get; set; }
    public VulkanCompatibilityReport? VulkanReport { get; set; }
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

    /// <summary>
    /// When true (default), the launcher runs fully offline: no HTTP/DNS communication with any
    /// server. Game content must already be present in GameInstallDir. Set to false to re-enable
    /// online mode (server sync, downloads and updates).
    /// </summary>
    public bool OfflineMode { get; set; } = true;
    public string GameInstallDir { get; set; } = string.Empty;
    public string InstalledGameVersion { get; set; } = string.Empty;
    /// <summary>True after the user changes GameInstallDir until files in the new folder are verified.</summary>
    public bool NeedsGameVerify { get; set; } = false;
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

    /// <summary>Selected graphics preset (Auto detects based on hardware; user choice is never overwritten).</summary>
    public GraphicsPresetId SelectedGraphicsPreset { get; set; } = GraphicsPresetId.Auto;
    public bool GraphicsUserModified { get; set; } = false;
    public bool GraphicsAutoAppliedOnce { get; set; } = false;
    public GraphicsProfileSettings? CustomGraphicsProfile { get; set; }
    public GraphicsRulesDto? CachedGraphicsRules { get; set; }
    /// <summary>Version of the one-time baseline StrongholdLegends.GraphicsSettings.xml defaults applied by the launcher.</summary>
    public int GraphicsXmlDefaultsVersion { get; set; } = 0;
    /// <summary>Version of the one-time dxvk.conf migration applied by the launcher (e.g. disabling forceSampleRateShading).</summary>
    public int DxvkConfigMigrationVersion { get; set; } = 0;

    /// <summary>Display monitor device name (e.g. \\.\DISPLAY1). Empty = Windows primary monitor.</summary>
    public string SelectedMonitorDevice { get; set; } = string.Empty;
    /// <summary>Target refresh rate in Hz. 0 = auto match the selected monitor's desktop refresh rate.</summary>
    public int SelectedRefreshRate { get; set; } = 0;
    /// <summary>When true, disables DXVK and launches using Windows native Direct3D 9 for non-Vulkan GPUs.</summary>
    public bool UseNativeD3d9Fallback { get; set; } = false;
    /// <summary>When true (set automatically after an amdvlk32 RESZ crash), forces [graphics] ss_mode=0 on launch.</summary>
    public bool ForceSafeShadowsOff { get; set; } = false;

    /// <summary>IDs of server announcements already read by this user (drives the unread badge).</summary>
    public List<long> ReadAnnouncementIds { get; set; } = [];
}

// --- Announcements / News DTOs ---

public sealed class AnnouncementItemDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = "news";

    [JsonPropertyName("isPinned")]
    public bool IsPinned { get; set; }

    [JsonPropertyName("isActive")]
    public bool IsActive { get; set; } = true;

    [JsonPropertyName("publishedUtc")]
    public string PublishedUtc { get; set; } = string.Empty;

    [JsonPropertyName("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;

    [JsonPropertyName("updatedUtc")]
    public string UpdatedUtc { get; set; } = string.Empty;
}

public sealed class AnnouncementsResponseDto
{
    [JsonPropertyName("items")]
    public List<AnnouncementItemDto> Items { get; set; } = [];

    [JsonPropertyName("serverUtc")]
    public string ServerUtc { get; set; } = string.Empty;
}

public sealed class ServerPulseDto
{
    [JsonPropertyName("serverUtc")]
    public string ServerUtc { get; set; } = string.Empty;

    [JsonPropertyName("launcherVersion")]
    public string LauncherVersion { get; set; } = string.Empty;

    [JsonPropertyName("launcherMandatory")]
    public bool LauncherMandatory { get; set; }

    [JsonPropertyName("launcherStamp")]
    public string LauncherStamp { get; set; } = string.Empty;

    [JsonPropertyName("gameVersion")]
    public string GameVersion { get; set; } = string.Empty;

    [JsonPropertyName("gameManifestStamp")]
    public string GameManifestStamp { get; set; } = string.Empty;

    [JsonPropertyName("contentStamp")]
    public string ContentStamp { get; set; } = string.Empty;

    [JsonPropertyName("announcementsActive")]
    public int AnnouncementsActive { get; set; }

    [JsonPropertyName("announcementsMaxId")]
    public long AnnouncementsMaxId { get; set; }

    [JsonPropertyName("announcementsPinned")]
    public int AnnouncementsPinned { get; set; }

    [JsonPropertyName("announcementsUpdatedUtc")]
    public string AnnouncementsUpdatedUtc { get; set; } = string.Empty;

    [JsonPropertyName("announcementsStamp")]
    public string AnnouncementsStamp { get; set; } = string.Empty;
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
