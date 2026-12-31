using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using StrongholdLauncher.Core.Models;

namespace StrongholdLauncher.Services;

public sealed record GraphicsRecommendation(
    GraphicsPresetId Preset,
    GraphicsProfileSettings Profile,
    int GpuScore,
    int CpuScore,
    string GpuLabel,
    string ReasonFa);

public sealed record SimulatedSpecOption(
    string Id,
    string DisplayName,
    string Detail,
    HardwareProfile? Profile)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Manages principled hardware-based graphics preset selection, atomic writes across
/// sh2perf.ini, dxvk.conf, and StrongholdLegends.GraphicsSettings.xml, plus dev-mode
/// simulation backup/restore. Never touches gameplay/multiplayer-synced keys (unitlimit,
/// gamespeed, siegecampanywhere, difficulty).
/// </summary>
public sealed class GraphicsPresetService
{
    public const int CurrentGraphicsXmlDefaultsVersion = 2;
    public const int CurrentDxvkConfigMigrationVersion = 2;

    /// <summary>
    /// One-time migration for existing installs where dxvk.conf was preserved across game updates:
    /// flips d3d9.forceSampleRateShading from True to False so Vulkan honors vk_ssaa.cpp selective
    /// shading rates, disables dxvk.enableMemoryDefrag (prevents 30-70ms mid-game hitches), and caps
    /// dxvk.numCompilerThreads = 2 when set to 0 (prevents background compiler thread contention),
    /// without disturbing any other dxvk.conf option (e.g. dxvk.hud, maxAvailableMemory).
    /// Returns false only when the game directory is missing or writing failed (so caller retries later).
    /// </summary>
    public static bool MigrateDisableForceSampleRateShading(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return false;

        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (!File.Exists(dxvkPath))
            return true;

        try
        {
            var orig = File.ReadAllText(dxvkPath);
            var eol = orig.Contains("\r\n") ? "\r\n" : "\n";
            var lines = orig.Replace("\r\n", "\n").Split('\n');
            bool changed = false;
            for (int i = 0; i < lines.Length; i++)
            {
                var trim = lines[i].Trim();
                if (trim.StartsWith('#'))
                    continue;
                if (Regex.IsMatch(trim, @"^d3d9\.forceSampleRateShading\s*=\s*true\b", RegexOptions.IgnoreCase))
                {
                    lines[i] = "d3d9.forceSampleRateShading = False";
                    changed = true;
                }
                else if (Regex.IsMatch(trim, @"^dxvk\.enableMemoryDefrag\s*=\s*true\b", RegexOptions.IgnoreCase))
                {
                    lines[i] = "dxvk.enableMemoryDefrag = False";
                    changed = true;
                }
                else if (Regex.IsMatch(trim, @"^dxvk\.numCompilerThreads\s*=\s*0\b", RegexOptions.IgnoreCase))
                {
                    lines[i] = "dxvk.numCompilerThreads = 2";
                    changed = true;
                }
            }
            if (changed)
                WriteFileAtomic(dxvkPath, string.Join(eol, lines));
            return true;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "config", "dxvk_srs_migration_error",
                $"Failed migrating dxvk.conf at '{dxvkPath}'", ex);
            return false;
        }
    }

    private static readonly (string Element, string Attr, string Value)[] BaselineGraphicsXmlElements =
    [
        ("Ansiotropy", "value", "4"),
        ("drawDistance", "value", "1.000000"),
        ("nPatchLevel", "value", "0.000000"),
        ("levelOfDetail", "value", "1.000000"),
        ("modelDetail", "value", "2"),
        ("textureDetail", "value", "1"),
        ("drawGroundShadows", "enabled", "true"),
        ("bloomEnabled", "enabled", "true"),
        ("drawRealTimeShadows", "enabled", "true"),
        ("drawReflections", "enabled", "true"),
        ("drawArrowTrails", "enabled", "false"),
        ("drawParticles", "enabled", "true"),
        ("drawGrass", "enabled", "false"),
        ("earlyCulling", "enabled", "false"),
        ("enhancedWater", "enabled", "true"),
        ("normalMaps", "enabled", "true"),
        ("multipassShaders", "enabled", "false"),
        ("settingsDialog", "enabled", "false"),
        ("shaderVersion", "value", "3.0"),
        ("gfxLevel", "value", "5"),
        ("cloudShadow", "enabled", "false"),
        ("particleLevel", "value", "2"),
        ("snow", "enabled", "true"),
        ("waterSetting", "value", "2"),
        ("windowed", "enabled", "false"),
    ];

    public static bool ApplyBaselineGraphicsXmlDefaults(
        string? xmlPathOverride = null,
        HardwareProfile? monitorFallback = null,
        DisplayMonitorInfo? targetMonitor = null,
        int? refreshRateHz = null)
    {
        var xmlPath = xmlPathOverride ?? DefaultGraphicsXmlPath;
        try
        {
            var dir = Path.GetDirectoryName(xmlPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            int monW = targetMonitor?.Width ?? (monitorFallback?.PrimaryMonitorWidth > 0 ? monitorFallback.PrimaryMonitorWidth : 1920);
            int monH = targetMonitor?.Height ?? (monitorFallback?.PrimaryMonitorHeight > 0 ? monitorFallback.PrimaryMonitorHeight : 1080);
            int monHz = targetMonitor?.RefreshHz ?? (monitorFallback?.PrimaryMonitorRefreshHz > 0 ? monitorFallback.PrimaryMonitorRefreshHz : 60);
            int effectiveHz = (refreshRateHz.HasValue && refreshRateHz.Value >= 30) ? refreshRateHz.Value : monHz;

            XDocument doc;
            if (File.Exists(xmlPath))
            {
                var backup = xmlPath + ".launcher_orig";
                if (!File.Exists(backup))
                    File.Copy(xmlPath, backup, overwrite: false);
                doc = XDocument.Load(xmlPath);
            }
            else
            {
                doc = CreateBaselineGraphicsXmlDocument(monW, monH, effectiveHz, multiSamples: 2);
            }

            var root = doc.Root;
            if (root == null) return false;

            var resEl = root.Element("resolution");
            if (resEl == null)
            {
                root.AddFirst(new XElement("resolution",
                    new XAttribute("width", monW),
                    new XAttribute("height", monH),
                    new XAttribute("format", "X8R8G8B8"),
                    new XAttribute("refreshRate", effectiveHz)));
            }
            else
            {
                resEl.SetAttributeValue("format", "X8R8G8B8");
            }

            if (root.Element("multiSamples") == null)
                root.Add(new XElement("multiSamples", new XAttribute("value", 2)));

            foreach (var (elName, attrName, attrVal) in BaselineGraphicsXmlElements)
            {
                var el = root.Element(elName);
                if (el == null)
                    root.Add(new XElement(elName, new XAttribute(attrName, attrVal)));
                else
                    el.SetAttributeValue(attrName, attrVal);
            }

            var tmp = xmlPath + ".tmp";
            doc.Save(tmp);
            File.Move(tmp, xmlPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "config", "graphics_xml_baseline_error",
                $"Failed applying baseline GraphicsSettings.xml defaults at '{xmlPath}'", ex);
            return false;
        }
    }

    private static XDocument CreateBaselineGraphicsXmlDocument(int width, int height, int refreshHz, int multiSamples)
    {
        var root = new XElement("graphicssettings",
            new XElement("resolution",
                new XAttribute("width", width),
                new XAttribute("height", height),
                new XAttribute("format", "X8R8G8B8"),
                new XAttribute("refreshRate", refreshHz)),
            new XElement("multiSamples", new XAttribute("value", Math.Clamp(multiSamples, 0, 3))));

        foreach (var (elName, attrName, attrVal) in BaselineGraphicsXmlElements)
            root.Add(new XElement(elName, new XAttribute(attrName, attrVal)));

        return new XDocument(root);
    }

    public static readonly string DefaultGraphicsXmlPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Stronghold Legends",
        "StrongholdLegends.GraphicsSettings.xml");

    private static readonly string DevBackupDir = Path.Combine(
        LocalSettingsStore.AppDataDir,
        "dev_sim_backup");

    private static readonly string DevBackupMarker = Path.Combine(DevBackupDir, "active.flag");

    public static string GetPresetLabelFa(GraphicsPresetId preset) => preset switch
    {
        GraphicsPresetId.Auto => "تشخیص خودکار (پیشنهادی)",
        GraphicsPresetId.Ultra => "Ultra (فوق‌العاده — 8× SSAA)",
        GraphicsPresetId.High => "High (عالی — ریمستر کامل)",
        GraphicsPresetId.Medium => "Medium (متعادل — بهینه و زیبا)",
        GraphicsPresetId.Low => "Low (سبک — سیستم‌های قدیمی)",
        GraphicsPresetId.Potato => "Compatibility (حداقل مصرف)",
        GraphicsPresetId.Custom => "سفارشی (Custom)",
        GraphicsPresetId.Original => "گرافیک اصلی بازی (Original — بدون ریمستر)",
        _ => "High"
    };

    public static string GetPresetShortLabel(GraphicsPresetId preset) => preset switch
    {
        GraphicsPresetId.Auto => "Auto",
        GraphicsPresetId.Ultra => "Ultra",
        GraphicsPresetId.High => "High",
        GraphicsPresetId.Medium => "Medium",
        GraphicsPresetId.Low => "Low",
        GraphicsPresetId.Potato => "Compatibility",
        GraphicsPresetId.Custom => "Custom",
        GraphicsPresetId.Original => "Original",
        _ => "High"
    };

    public static string GetPresetDescriptionFa(GraphicsPresetId preset) => preset switch
    {
        GraphicsPresetId.Ultra => "بالاترین کیفیت تصویر: شفافیت کامل، سایه‌های 4K، نورپردازی و سایه‌های سینمایی و تمام افکت‌های نسل جدید.",
        GraphicsPresetId.High => "بهترین انتخاب برای اکثر سیستم‌ها: تمام افکت‌های شاخص ریمستر و سایه 4K روشن‌اند با حدود ۲۴٪ مصرف کمتر گرافیک.",
        GraphicsPresetId.Medium => "تعادل عالی برای سیستم‌های میان‌رده: تصویر شارپ و زیبا با نورپردازی ACES، زمین و آب پیشرفته و سایه 2K.",
        GraphicsPresetId.Low => "مناسب سیستم‌های قدیمی‌تر: حفظ شفافیت درختان و بافت‌ها، نورپردازی ACES و سایه‌های سبک‌تر.",
        GraphicsPresetId.Potato => "حداکثر سازگاری برای سیستم‌های خیلی ضعیف یا گرافیک مجتمع، با حفظ بافت‌های ریمستر و نورپردازی سبک.",
        GraphicsPresetId.Custom => "تنظیمات دستی شما ذخیره شده و لانچر آن را بازنویسی نمی‌کند.",
        GraphicsPresetId.Original => "اجرای بازی با بافت‌ها، رنگ‌بندی و نورپردازی اصلی نسخه کلاسیک (بدون ریمستر) — روی Native D3D9 هم بدون مصرف رم اضافی فعال می‌شود.",
        _ => "انتخاب خودکار بهترین کیفیت بر اساس کارت گرافیک، پردازنده، رم و رزولوشن مانیتور."
    };

    public static GraphicsProfileSettings BuildPreset(GraphicsPresetId preset) => preset switch
    {
        GraphicsPresetId.Ultra => new GraphicsProfileSettings
        {
            MultiSamples = 3,
            ForceSampleRateShading = false, // Leave False so Vulkan honors vk_ssaa.cpp selective rates (True forces global 8x!)
            SsaaEnabled = true,
            SsaaTrees = 0.25f,
            SsaaTerrain = 0.25f,
            SsaaObjects = 0.25f,
            SsaaWater = 0.00f,
            SsaaFfp = 0.00f,
            SsMode = 2,
            SsV2 = true,
            ShadowResolution = 4096,
            ShadowMode = 2,
            RtShadows = true,
            LightP1 = true,
            LightV2 = true,
            PostP2 = true,
            BloomMode = 3,
            TreeV2 = true,
            TreeP3 = true,
            TreeV3 = true,
            TreeNatural = true,
            WaterP4 = true,
            WaterV2 = true,
            CliffP5 = true,
            TerrainV2 = true,
            BldgNormalsV2 = true,
            NormalMode = 1,
            ReliefP6 = true,
            PomV2 = true,
            CastleWeather = true,
            HighLodMode = 1,
            LodBias = -1.00f,
            NextGenEnabled = false,
            NextGenPreset = 1,
            UiCacheKeepMb = 1280,
            UiMaxDim = 0,
            AnimRate = 4,
            SkinningThreads = 0,
            MaxAvailableMemoryMb = 4096
        },
        // High: data-proven sweet spot (~24% lighter than Ultra, zero shimmer via 2 samples/px on terrain & trees!)
        GraphicsPresetId.High => new GraphicsProfileSettings
        {
            MultiSamples = 2, // 4x MSAA
            ForceSampleRateShading = false, // Leave False so Vulkan honors vk_ssaa.cpp selective rates (True forces global 8x!)
            SsaaEnabled = true,
            SsaaTrees = 0.50f,   // 4x * 0.50 = 2 samples/px (matches Ultra, zero shimmer & no OpDecorate Sample!)
            SsaaTerrain = 0.50f, // 4x * 0.50 = 2 samples/px (matches Ultra, zero ground noise!)
            SsaaObjects = 0.00f,
            SsaaWater = 0.00f,
            SsaaFfp = 0.00f,
            SsMode = 2,          // Dramatic v2 Cinema (measured only ~0.49 ms total on 4x MSAA!)
            SsV2 = true,
            ShadowResolution = 4096, // Measured only 0.13 ms total (+0.05 ms vs 2048)
            ShadowMode = 2,
            RtShadows = true,
            LightP1 = true,
            LightV2 = true,
            PostP2 = true,       // Measured only ~0.14 ms total
            BloomMode = 3,
            TreeV2 = true,
            TreeP3 = true,
            TreeV3 = true,
            TreeNatural = true,
            WaterP4 = true,
            WaterV2 = true,
            CliffP5 = true,
            TerrainV2 = true,
            BldgNormalsV2 = true,
            NormalMode = 1,
            ReliefP6 = true,
            PomV2 = true,
            CastleWeather = true,
            HighLodMode = 1,
            LodBias = -1.00f,
            NextGenEnabled = false,
            NextGenPreset = 1,
            UiCacheKeepMb = 1024,
            UiMaxDim = 0,
            AnimRate = 4,
            SkinningThreads = 0,
            MaxAvailableMemoryMb = 4096
        },
        // Medium: measured ~2.16x faster than Ultra (1.94 ms vs 4.18 ms) while keeping crisp Remastered look
        GraphicsPresetId.Medium => new GraphicsProfileSettings
        {
            MultiSamples = 1, // 2x MSAA (preserves tree ATOC & clean edges)
            ForceSampleRateShading = false,
            SsaaEnabled = false,
            SsMode = 1,       // Balanced GTAO v2
            SsV2 = true,
            ShadowResolution = 2048,
            ShadowMode = 2,
            RtShadows = true,
            LightP1 = true,
            LightV2 = true,
            PostP2 = true,
            BloomMode = 3,
            TreeV2 = true,
            TreeP3 = true,
            TreeV3 = false,   // Keeps Tree v2 + wind sway + natural look
            TreeNatural = true,
            WaterP4 = true,
            WaterV2 = true,
            CliffP5 = true,
            TerrainV2 = true,
            BldgNormalsV2 = true,
            NormalMode = 1,
            ReliefP6 = true,  // Keeps 3D stone relief without expensive ray-marched POM
            PomV2 = false,
            CastleWeather = true,
            HighLodMode = 0,
            LodBias = -0.50f,
            NextGenEnabled = false,
            NextGenPreset = 1,
            UiCacheKeepMb = 640,
            UiMaxDim = 0,
            AnimRate = 6,
            SkinningThreads = 0,
            MaxAvailableMemoryMb = 3072
        },
        // Low: keeps 2x MSAA + lodbias=-0.50 so trees/textures never look watercolor; disables INTZ/GTAO & reduces shadow CPU/VRAM
        GraphicsPresetId.Low => new GraphicsProfileSettings
        {
            MultiSamples = 1, // Keeps tree edges & ATOC sharp instead of muddy watercolor
            ForceSampleRateShading = false,
            SsaaEnabled = false,
            SsMode = 0,       // Saves INTZ resolve + 5 fullscreen passes & VRAM
            SsV2 = false,
            ShadowResolution = 1024,
            ShadowMode = 3,   // Buildings/trees + 0.005ms GPU foot shadows under soldiers
            RtShadows = true,
            LightP1 = true,
            LightV2 = true,
            PostP2 = true,    // ACES + Bloom + CAS is only ~0.14 ms!
            BloomMode = 3,
            TreeV2 = true,
            TreeP3 = false,
            TreeV3 = false,
            TreeNatural = true,
            WaterP4 = true,
            WaterV2 = true, // EvaluateWater165Hz uses only 4 texture taps (faster & sharper than legacy fallback)
            CliffP5 = true,
            TerrainV2 = true,
            BldgNormalsV2 = true,
            NormalMode = 1,
            ReliefP6 = true,
            PomV2 = false,
            CastleWeather = false,
            HighLodMode = 0,
            LodBias = -0.50f,
            NextGenEnabled = false,
            NextGenPreset = 1,
            UiCacheKeepMb = 384,
            UiMaxDim = 2048,
            AnimRate = 6,
            SkinningThreads = 0,
            MaxAvailableMemoryMb = 2048
        },
        GraphicsPresetId.Potato => new GraphicsProfileSettings
        {
            MultiSamples = 0,
            ForceSampleRateShading = false,
            SsaaEnabled = false,
            SsMode = 0,
            SsV2 = false,
            ShadowResolution = 1024,
            ShadowMode = 3,
            RtShadows = true,
            LightP1 = true,
            LightV2 = true,
            PostP2 = true,    // Keeps ACES + CAS (~0.10 ms)
            BloomMode = 3,    // Index 3 = Vibrant & Natural (No Haze); index 0 is actually Heavy Bloom & Grade!
            TreeV2 = false,
            TreeP3 = true,
            TreeV3 = false,
            TreeNatural = false,
            WaterP4 = true,
            WaterV2 = true, // EvaluateWater165Hz uses only 4 texture taps (faster & sharper than legacy fallback)
            CliffP5 = true,
            TerrainV2 = false,
            BldgNormalsV2 = true,
            NormalMode = 1,
            ReliefP6 = true,
            PomV2 = false,
            CastleWeather = false,
            HighLodMode = 0,
            LodBias = 0.00f,
            NextGenEnabled = false,
            NextGenPreset = 0,
            UiCacheKeepMb = 128,
            UiMaxDim = 2048,
            AnimRate = 8,
            SkinningThreads = 0,
            MaxAvailableMemoryMb = 1536
        },
        GraphicsPresetId.Original => new GraphicsProfileSettings
        {
            MultiSamples = 0,
            ForceSampleRateShading = false,
            SsaaEnabled = false,
            SsMode = 0,
            SsV2 = false,
            ShadowResolution = 1024,
            ShadowMode = 1,
            RtShadows = false,
            LightP1 = false,
            LightV2 = false,
            PostP2 = false,
            BloomMode = 0,
            TreeV2 = false,
            TreeP3 = false,
            TreeV3 = false,
            TreeNatural = false,
            WaterP4 = false,
            WaterV2 = false,
            CliffP5 = false,
            TerrainV2 = false,
            BldgNormalsV2 = false,
            NormalMode = 0,
            ReliefP6 = false,
            PomV2 = false,
            CastleWeather = false,
            HighLodMode = 0,
            LodBias = 0.00f,
            StartOriginal = true,
            NextGenEnabled = false,
            NextGenPreset = 0,
            UiCacheKeepMb = 768,
            UiMaxDim = 0,
            AnimRate = 4,
            SkinningThreads = 0,
            MaxAvailableMemoryMb = 2048
        },
        _ => BuildPreset(GraphicsPresetId.High)
    };

    public static GpuInfo? SelectBestGpu(HardwareProfile hw)
    {
        if (hw.Gpus.Count == 0) return null;
        return hw.Gpus
            .OrderBy(g => g.IsIntegrated ? 1 : 0)
            .ThenByDescending(g => g.DedicatedVramBytes)
            .First();
    }

    public static GraphicsRecommendation Recommend(HardwareProfile hw, GraphicsRulesDto? rules = null)
    {
        rules ??= new GraphicsRulesDto();
        var gpu = SelectBestGpu(hw);
        var gpuName = gpu?.Name ?? "Unknown GPU";
        var vramMb = gpu != null ? gpu.DedicatedVramBytes / (1024.0 * 1024.0) : 0.0;
        var ramGb = hw.TotalRamBytes / (1024.0 * 1024.0 * 1024.0);
        var physCores = hw.PhysicalCores > 0 ? hw.PhysicalCores : Math.Max(1, hw.LogicalCores / 2);

        int gpuScore = ComputeGpuScore(gpu, hw.PrimaryMonitorWidth, hw.PrimaryMonitorHeight);
        int cpuScore = ComputeCpuScore(physCores, hw.LogicalCores, ramGb, hw.DetectedBestCpuTier);

        GraphicsPresetId chosen;
        string reason;

        // 1) Remote override table (updatable from content.json without shipping a new launcher)
        var overrideMatch = FindRemoteOverride(gpu, rules);
        if (overrideMatch != null)
        {
            chosen = overrideMatch.Value;
            reason = $"تطبیق مستقیم با قانون سرور برای {gpuName}";
        }
        else
        {
            chosen = gpuScore >= rules.UltraMinScore ? GraphicsPresetId.Ultra
                : gpuScore >= rules.HighMinScore ? GraphicsPresetId.High
                : gpuScore >= rules.MediumMinScore ? GraphicsPresetId.Medium
                : gpuScore >= rules.LowMinScore ? GraphicsPresetId.Low
                : GraphicsPresetId.Potato;
            reason = $"امتیاز GPU: {gpuScore} ({hw.PrimaryMonitorWidth}×{hw.PrimaryMonitorHeight}) • CPU: {physCores}C/{hw.LogicalCores}T";
        }

        // 2) Safety clamps for weak CPUs / tight RAM (avoids stutter & 32-bit VA exhaustion)
        var profile = BuildPreset(chosen);

        if (physCores <= 2 && chosen < GraphicsPresetId.Low)
        {
            chosen = GraphicsPresetId.Low;
            profile = BuildPreset(chosen);
            reason += " • محدودشده به‌دلیل CPU دوهسته‌ای";
        }
        else if (physCores <= 4)
        {
            profile.AnimRate = Math.Max(profile.AnimRate, 6);
            if (chosen == GraphicsPresetId.Ultra)
            {
                profile.ShadowMode = 3;
            }
        }

        if (ramGb > 0 && ramGb <= 3.5)
        {
            chosen = GraphicsPresetId.Potato;
            profile = BuildPreset(chosen);
            profile.UiCacheKeepMb = Math.Min(profile.UiCacheKeepMb, 128);
            profile.UiMaxDim = 2048;
            reason += " • بهینه‌شده برای رم پایین (≤۳GB)";
        }
        else if (ramGb > 0 && ramGb <= 6.5)
        {
            profile.UiCacheKeepMb = Math.Min(profile.UiCacheKeepMb, 256);
            if (chosen < GraphicsPresetId.Low)
            {
                chosen = GraphicsPresetId.Low;
                profile = BuildPreset(chosen);
                profile.UiCacheKeepMb = 256;
                reason += " • محدودشده به‌دلیل رم پایین";
            }
        }
        else if (ramGb > 0 && ramGb <= 10.5)
        {
            profile.UiCacheKeepMb = Math.Min(profile.UiCacheKeepMb, 512);
        }
        else if (ramGb > 0 && ramGb <= 14.0)
        {
            profile.UiCacheKeepMb = Math.Min(profile.UiCacheKeepMb, 768);
        }

        if (vramMb > 0)
        {
            if (vramMb <= 768 && chosen < GraphicsPresetId.Potato)
            {
                chosen = GraphicsPresetId.Potato;
                profile = BuildPreset(chosen);
                reason += " • محدودشده به‌دلیل حافظه گرافیکی ۵۱۲MB";
            }
            if (vramMb <= 1050)
                profile.UiCacheKeepMb = Math.Min(profile.UiCacheKeepMb, 128);
            if (vramMb <= 2100)
                profile.MaxAvailableMemoryMb = 1536;
            else if (vramMb <= 3200)
                profile.MaxAvailableMemoryMb = 2560;
            else if (vramMb <= 4200)
                profile.MaxAvailableMemoryMb = 3072;
            else
                profile.MaxAvailableMemoryMb = 4096;
        }

        profile.SkinningThreads = 0; // Always auto-size inside sh2perf.asi
        return new GraphicsRecommendation(chosen, profile, gpuScore, cpuScore, gpuName, reason);
    }

    private static GraphicsPresetId? FindRemoteOverride(GpuInfo? gpu, GraphicsRulesDto rules)
    {
        if (gpu == null || rules.GpuOverrides.Count == 0) return null;
        foreach (var entry in rules.GpuOverrides)
        {
            bool match = false;
            if (entry.VendorId.HasValue && entry.DeviceId.HasValue &&
                gpu.VendorId == entry.VendorId.Value && gpu.DeviceId == entry.DeviceId.Value)
                match = true;
            else if (!string.IsNullOrWhiteSpace(entry.NameContains) &&
                     gpu.Name.Contains(entry.NameContains, StringComparison.OrdinalIgnoreCase))
                match = true;

            if (match && TryParseTier(entry.Preset, out var preset))
                return preset;
        }
        return null;
    }

    private static bool TryParseTier(string s, out GraphicsPresetId preset)
    {
        switch ((s ?? "").Trim().ToLowerInvariant())
        {
            case "ultra": preset = GraphicsPresetId.Ultra; return true;
            case "high": preset = GraphicsPresetId.High; return true;
            case "medium": case "med": preset = GraphicsPresetId.Medium; return true;
            case "low": preset = GraphicsPresetId.Low; return true;
            case "potato": case "compatibility": case "compat": preset = GraphicsPresetId.Potato; return true;
            default: preset = GraphicsPresetId.High; return false;
        }
    }

    private static int ComputeCpuScore(int physCores, int logicalCores, double ramGb, CpuTier simd)
    {
        int score = physCores * 10 + Math.Min(logicalCores, 16) * 2;
        if (simd == CpuTier.Avx512) score += 16;
        else if (simd == CpuTier.Avx2) score += 8;
        if (ramGb >= 16) score += 10;
        else if (ramGb >= 8) score += 4;
        return Math.Clamp(score, 0, 120);
    }

    private static int ComputeGpuScore(GpuInfo? gpu, int monW, int monH)
    {
        if (gpu == null) return 35;
        var name = (gpu.Name ?? string.Empty).ToUpperInvariant();
        double vramGb = gpu.DedicatedVramBytes / (1024.0 * 1024.0 * 1024.0);
        bool isLaptop = name.Contains("LAPTOP") || name.Contains("MOBILE") || name.Contains("MAX-Q");

        int score;
        if (gpu.IsIntegrated)
        {
            if (name.Contains("IRIS XE") || name.Contains("780M") || name.Contains("760M") || name.Contains("680M"))
                score = 27;
            else if (name.Contains("UHD 7") || name.Contains("UHD GRAPHICS 7") || name.Contains("IRIS") || name.Contains("VEGA 8") || name.Contains("VEGA 11"))
                score = 22;
            else if (name.Contains("UHD 6") || name.Contains("UHD GRAPHICS 6") || name.Contains("VEGA"))
                score = 18;
            else
                score = 14;
        }
        else if (gpu.VendorId == 0x10DE || name.Contains("NVIDIA") || name.Contains("GEFORCE") || name.Contains("RTX") || name.Contains("GTX"))
        {
            score = ScoreNvidia(name, vramGb);
        }
        else if (gpu.VendorId == 0x1002 || name.Contains("AMD") || name.Contains("RADEON"))
        {
            score = ScoreAmd(name, vramGb);
        }
        else if (gpu.VendorId == 0x8086 || name.Contains("ARC"))
        {
            if (name.Contains("B580") || name.Contains("A770") || name.Contains("A750")) score = 74;
            else if (name.Contains("A580") || name.Contains("B570")) score = 62;
            else if (name.Contains("A380")) score = 38;
            else score = 32;
        }
        else
        {
            // Unknown future GPU: derive cleanly from VRAM
            score = vramGb >= 11 ? 82 : vramGb >= 7.5 ? 66 : vramGb >= 5.5 ? 54 : vramGb >= 3.5 ? 40 : 24;
        }

        if (isLaptop) score -= 8;

        // Monitor pixel load adjustment
        long pixels = (long)Math.Max(640, monW) * Math.Max(480, monH);
        if (pixels >= 3840L * 2160L) score -= 14;       // 4K
        else if (pixels >= 2560L * 1440L) score -= 5;   // 1440p
        else if (pixels <= 1366L * 768L) score += 4;    // 720p / 768p

        return Math.Clamp(score, 0, 120);
    }

    private static int ScoreNvidia(string name, double vramGb)
    {
        var m = Regex.Match(name, @"\b(RTX|GTX|GT)\s*(\d{3,4})\s*(TI|SUPER)?\b");
        if (m.Success)
        {
            var fam = m.Groups[1].Value;
            int model = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var suffix = m.Groups[3].Value;
            int bonus = suffix == "SUPER" ? 5 : suffix == "TI" ? 7 : 0;

            if (fam == "RTX")
            {
                if (model >= 5070) return 112;
                if (model >= 5060) return 90 + bonus;
                if (model >= 4080) return 112;
                if (model == 4070) return 100 + bonus;
                if (model == 4060) return 78 + bonus;
                if (model >= 3080) return 98 + bonus;
                if (model == 3070) return 90 + bonus;
                if (model == 3060) return 72 + bonus;
                if (model == 3050) return 58 + bonus;
                if (model >= 2080) return 88 + bonus;
                if (model == 2070) return 80 + bonus;
                if (model == 2060) return 66 + bonus;
                return 68 + bonus;
            }
            if (fam == "GTX")
            {
                if (model == 1660) return 56 + bonus;
                if (model == 1650) return 48 + bonus;
                if (model == 1080) return 78 + bonus;
                if (model == 1070) return 68 + bonus;
                if (model == 1060) return vramGb >= 5.0 ? 54 : 46;
                if (model == 1050) return suffix == "TI" ? 39 : 30;
                if (model == 980) return 58 + bonus;
                if (model == 970) return 50;
                if (model == 960) return 38;
                if (model == 950) return 32;
                if (model == 780) return 44;
                if (model == 770) return 36;
                if (model == 750) return 28;
                return vramGb >= 3.5 ? 36 : 24;
            }
            if (fam == "GT")
            {
                if (model >= 1030) return 24;
                return 16;
            }
        }
        return vramGb >= 11 ? 88 : vramGb >= 7.5 ? 70 : vramGb >= 5.5 ? 56 : vramGb >= 3.5 ? 40 : 24;
    }

    private static int ScoreAmd(string name, double vramGb)
    {
        var m = Regex.Match(name, @"\bRX\s*(\d{3,4})\s*(XTX|XT|GRE)?\b");
        if (m.Success)
        {
            int model = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var suffix = m.Groups[2].Value;
            int bonus = suffix is "XTX" ? 10 : suffix is "XT" or "GRE" ? 6 : 0;

            if (model >= 9070) return 106;
            if (model >= 7800) return 102 + bonus;
            if (model >= 7600) return 78 + bonus;
            if (model >= 6800) return 96 + bonus;
            if (model >= 6600) return 72 + bonus;
            if (model >= 6500) return 44;
            if (model >= 6400) return 34;
            if (model >= 5700) return 76 + bonus;
            if (model >= 5500) return 54 + bonus;
            if (model >= 590) return 56;
            if (model >= 580) return 52;
            if (model >= 570) return 46;
            if (model >= 560) return 34;
            if (model >= 480) return 48;
            if (model >= 470) return 42;
            if (model >= 460) return 30;
        }
        var hd = Regex.Match(name, @"\bHD\s*(\d{4})\b");
        if (hd.Success)
        {
            int model = int.Parse(hd.Groups[1].Value, CultureInfo.InvariantCulture);
            if (model < 7000) return (model % 1000 <= 550) ? 10 : 14; // HD 2000-6000 (e.g. HD 5450 = Terascale)
            if (model < 7700) return 18;
            return 28;
        }
        if (name.Contains("RADEON R5")) return 12;
        if (name.Contains("RADEON R7 240") || name.Contains("RADEON R7 250")) return 16;
        return vramGb >= 11 ? 86 : vramGb >= 7.5 ? 68 : vramGb >= 5.5 ? 54 : vramGb >= 3.5 ? 38 : vramGb >= 1.5 ? 22 : 12;
    }

    public static List<SimulatedSpecOption> GetSimulatedProfiles()
    {
        static HardwareProfile Make(string label, string cpu, int phys, int logi, int ramGb, string gpu, uint vid, uint did, long vramMb, int w, int h, int hz, CpuTier tier) => new()
        {
            IsSimulated = true,
            SimulatedLabel = label,
            CpuName = cpu,
            PhysicalCores = phys,
            LogicalCores = logi,
            TotalRamBytes = (long)ramGb * 1024L * 1024L * 1024L,
            DetectedBestCpuTier = tier,
            SupportsSse2 = true,
            SupportsAvx = tier >= CpuTier.Avx2,
            SupportsAvx2 = tier >= CpuTier.Avx2,
            SupportsAvx512 = tier == CpuTier.Avx512,
            PrimaryMonitorWidth = w,
            PrimaryMonitorHeight = h,
            PrimaryMonitorRefreshHz = hz,
            VulkanAvailable = true,
            HasVc2010X86 = true,
            HasD3dx9_41 = true,
            HasD3dx9_43 = true,
            Gpus =
            [
                new GpuInfo
                {
                    Name = gpu,
                    Vendor = vid == 0x10DE ? "NVIDIA" : vid == 0x1002 ? "AMD" : "Intel",
                    VendorId = vid,
                    DeviceId = did,
                    DedicatedVramBytes = vramMb * 1024L * 1024L,
                    SharedSystemMemoryBytes = 4L * 1024L * 1024L * 1024L,
                    IsPrimary = true
                }
            ]
        };

        return
        [
            new("real", "سخت‌افزار واقعی سیستم من", "بدون شبیه‌سازی", null),
            new("ultra_4070s", "Ultra — RTX 4070 Super / R5 9600X", "12GB • 6C/12T • 32GB • 1440p",
                Make("RTX 4070S (1440p)", "AMD Ryzen 5 9600X", 6, 12, 32, "NVIDIA GeForce RTX 4070 SUPER", 0x10DE, 0x2783, 12288, 2560, 1440, 165, CpuTier.Avx512)),
            new("high_3060", "High — RTX 3060 / i5-12400", "12GB • 6C/12T • 16GB • 1440p",
                Make("RTX 3060 (1440p)", "Intel Core i5-12400F", 6, 12, 16, "NVIDIA GeForce RTX 3060", 0x10DE, 0x2504, 12288, 2560, 1440, 144, CpuTier.Avx2)),
            new("high_2060", "High — RTX 2060 / R5 5600", "6GB • 6C/12T • 16GB • 1080p",
                Make("RTX 2060 (1080p)", "AMD Ryzen 5 5600", 6, 12, 16, "NVIDIA GeForce RTX 2060", 0x10DE, 0x1F08, 6144, 1920, 1080, 144, CpuTier.Avx2)),
            new("med_1650", "Medium — GTX 1650 / i3-10100F", "4GB • 4C/8T • 8GB • 1080p",
                Make("GTX 1650 (1080p)", "Intel Core i3-10100F", 4, 8, 8, "NVIDIA GeForce GTX 1650", 0x10DE, 0x1F82, 4096, 1920, 1080, 60, CpuTier.Avx2)),
            new("med_rx580", "Medium — RX 580 / R5 2600", "8GB • 6C/12T • 16GB • 1080p",
                Make("RX 580 (1080p)", "AMD Ryzen 5 2600", 6, 12, 16, "AMD Radeon RX 580 Series", 0x1002, 0x67DF, 8192, 1920, 1080, 60, CpuTier.Avx2)),
            new("low_1050ti", "Low — GTX 1050 Ti / i5-4590", "4GB • 4C/4T • 8GB • 1080p",
                Make("GTX 1050 Ti (1080p)", "Intel Core i5-4590", 4, 4, 8, "NVIDIA GeForce GTX 1050 Ti", 0x10DE, 0x1C82, 4096, 1920, 1080, 60, CpuTier.Avx2)),
            new("low_gt750", "Low — GTX 750 Ti / i3-4170", "2GB • 2C/4T • 8GB • 1080p",
                Make("GTX 750 Ti (1080p)", "Intel Core i3-4170", 2, 4, 8, "NVIDIA GeForce GTX 750 Ti", 0x10DE, 0x1380, 2048, 1920, 1080, 60, CpuTier.Avx2)),
            new("potato_uhd", "Compatibility — Intel UHD 620", "iGPU • 4C/4T • 8GB • 1080p",
                Make("Intel UHD 620 (1080p)", "Intel Core i5-8250U", 4, 4, 8, "Intel(R) UHD Graphics 620", 0x8086, 0x5917, 128, 1920, 1080, 60, CpuTier.Avx2)),
            new("potato_hd", "Compatibility — Intel HD 4600", "iGPU • 2C/4T • 6GB • 720p",
                Make("Intel HD 4600 (720p)", "Intel Core i3-4005U", 2, 4, 6, "Intel(R) HD Graphics 4600", 0x8086, 0x0416, 128, 1280, 720, 60, CpuTier.Avx2)),
            new("potato_hd5450", "Compatibility — ATI Radeon HD 5450 (512MB)", "512MB DDR3 • 2C/2T • 4GB • 1080p",
                Make("HD 5450 (1080p)", "Intel Core 2 Duo E7500", 2, 2, 4, "ATI Radeon HD 5450", 0x1002, 0x68F9, 512, 1920, 1080, 60, CpuTier.Sse2)),
        ];
    }

    public GraphicsProfileSettings ReadFromGameFiles(string gameDir, GraphicsProfileSettings fallback)
    {
        var p = fallback.Clone();
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        if (File.Exists(iniPath))
        {
            var text = File.ReadAllText(iniPath);
            p.SsMode = ReadInt(text, "graphics", "ss_mode", p.SsMode, 0, 4);
            p.SsV2 = ReadBool(text, "graphics", "ss_v2", p.SsV2);
            p.BloomMode = ReadInt(text, "graphics", "bloom_mode", p.BloomMode, 0, 3);
            p.LightP1 = ReadBool(text, "graphics", "light_p1", p.LightP1);
            p.LightV2 = ReadBool(text, "graphics", "light_v2", p.LightV2);
            p.RtShadows = ReadBool(text, "graphics", "rt_shadows", p.RtShadows);
            p.PostP2 = ReadBool(text, "graphics", "post_p2", p.PostP2);
            p.TreeV2 = ReadBool(text, "graphics", "tree_v2", p.TreeV2);
            p.TreeP3 = ReadBool(text, "graphics", "tree_p3", p.TreeP3);
            p.TreeV3 = ReadBool(text, "graphics", "tree_v3", p.TreeV3);
            p.TreeNatural = ReadBool(text, "graphics", "tree_natural", p.TreeNatural);
            p.WaterP4 = ReadBool(text, "graphics", "water_p4", p.WaterP4);
            p.WaterV2 = ReadBool(text, "graphics", "water_v2", p.WaterV2);
            p.CliffP5 = ReadBool(text, "graphics", "cliff_p5", p.CliffP5);
            p.TerrainV2 = ReadBool(text, "graphics", "terrain_v2", p.TerrainV2);
            p.BldgNormalsV2 = ReadBool(text, "graphics", "bldg_normals_v2", p.BldgNormalsV2);
            p.NormalMode = ReadInt(text, "graphics", "normal_mode", p.NormalMode, 0, 2);
            p.ReliefP6 = ReadBool(text, "graphics", "relief_p6", p.ReliefP6);
            p.PomV2 = ReadBool(text, "graphics", "pom_v2", p.PomV2);
            p.CastleWeather = ReadBool(text, "graphics", "castle_weather", p.CastleWeather);
            p.HighLodMode = ReadInt(text, "graphics", "high_lod_mode", p.HighLodMode, 0, 2);

            p.SsaaEnabled = ReadBool(text, "ssaa", "enabled", p.SsaaEnabled);
            p.SsaaTrees = ReadFloat(text, "ssaa", "trees", p.SsaaTrees, 0f, 1f);
            p.SsaaTerrain = ReadFloat(text, "ssaa", "terrain", p.SsaaTerrain, 0f, 1f);
            p.SsaaObjects = ReadFloat(text, "ssaa", "objects", p.SsaaObjects, 0f, 1f);
            p.SsaaWater = ReadFloat(text, "ssaa", "water", p.SsaaWater, 0f, 1f);
            p.SsaaFfp = ReadFloat(text, "ssaa", "ffp", p.SsaaFfp, 0f, 1f);

            p.ShadowResolution = NormalizeShadowRes(ReadInt(text, "shadows", "resolution", p.ShadowResolution, 512, 4096));
            p.ShadowMode = ReadInt(text, "shadows", "mode", p.ShadowMode, 1, 3);
            p.LodBias = ReadFloat(text, "textures", "lodbias", p.LodBias, -3f, 0f);
            p.StartOriginal = ReadBool(text, "textureswap", "startoriginal", p.StartOriginal);
            p.NextGenEnabled = ReadBool(text, "nextgen", "enabled", p.NextGenEnabled);
            p.NextGenPreset = ReadInt(text, "nextgen", "preset", p.NextGenPreset, 0, 4);
            p.UiCacheKeepMb = ReadInt(text, "uicache", "keepmb", p.UiCacheKeepMb, 128, 1536);
            p.UiMaxDim = ReadInt(text, "uicache", "maxdim", p.UiMaxDim, 0, 4096);
            p.AnimRate = ReadInt(text, "animation", "rate", p.AnimRate, 1, 8);
            p.SkinningThreads = ReadInt(text, "skinning", "threads", p.SkinningThreads, 0, 8);
        }

        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (File.Exists(dxvkPath))
        {
            var dx = File.ReadAllText(dxvkPath);
            var mSrs = Regex.Match(dx, @"(?im)^\s*d3d9\.forceSampleRateShading\s*=\s*(true|false)");
            if (mSrs.Success) p.ForceSampleRateShading = mSrs.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            var mMem = Regex.Match(dx, @"(?im)^\s*d3d9\.maxAvailableMemory\s*=\s*(\d+)");
            if (mMem.Success && int.TryParse(mMem.Groups[1].Value, out var mem)) p.MaxAvailableMemoryMb = Math.Clamp(mem, 1024, 4096);
        }

        if (File.Exists(DefaultGraphicsXmlPath))
        {
            try
            {
                var doc = XDocument.Load(DefaultGraphicsXmlPath);
                var ms = doc.Root?.Element("multiSamples")?.Attribute("value")?.Value;
                if (int.TryParse(ms, out var msVal)) p.MultiSamples = Math.Clamp(msVal, 0, 3);
            }
            catch { }
        }
        return p;
    }

    public void ApplyToGameFiles(
        string gameDir,
        GraphicsProfileSettings p,
        bool? showDxvkHud = null,
        int? devFpsCapOverride = null,
        bool? devGpuProbeOverride = null,
        HardwareProfile? monitorFallback = null,
        string? xmlPathOverride = null,
        string? monitorDevice = null,
        int? refreshRateHz = null,
        DisplayMonitorInfo? targetMonitor = null,
        bool syncResolutionToMonitor = false)
    {
        Directory.CreateDirectory(gameDir);
        GameConfigService.EnsureCompleteSh2PerfIni(gameDir);

        // 1) sh2perf.ini
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        var text = File.Exists(iniPath) ? File.ReadAllText(iniPath) : string.Empty;
        var origIni = text;

        text = GameConfigService.SetIniValue(text, "graphics", "ss_mode", Math.Clamp(p.SsMode, 0, 4).ToString());
        text = GameConfigService.SetIniValue(text, "graphics", "ss_v2", p.SsV2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "bloom_mode", Math.Clamp(p.BloomMode, 0, 3).ToString());
        text = GameConfigService.SetIniValue(text, "graphics", "light_p1", p.LightP1 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "light_v2", p.LightV2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "rt_shadows", p.RtShadows ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "post_p2", p.PostP2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "tree_v2", p.TreeV2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "tree_p3", p.TreeP3 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "tree_v3", p.TreeV3 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "tree_natural", p.TreeNatural ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "water_p4", p.WaterP4 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "water_v2", p.WaterV2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "cliff_p5", p.CliffP5 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "terrain_v2", p.TerrainV2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "bldg_normals_v2", p.BldgNormalsV2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "normal_mode", Math.Clamp(p.NormalMode, 0, 2).ToString());
        text = GameConfigService.SetIniValue(text, "graphics", "relief_p6", p.ReliefP6 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "pom_v2", p.PomV2 ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "castle_weather", p.CastleWeather ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "graphics", "high_lod_mode", Math.Clamp(p.HighLodMode, 0, 2).ToString());

        text = GameConfigService.SetIniValue(text, "ssaa", "enabled", p.SsaaEnabled ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "ssaa", "trees", p.SsaaTrees.ToString("0.00", CultureInfo.InvariantCulture));
        text = GameConfigService.SetIniValue(text, "ssaa", "terrain", p.SsaaTerrain.ToString("0.00", CultureInfo.InvariantCulture));
        text = GameConfigService.SetIniValue(text, "ssaa", "objects", p.SsaaObjects.ToString("0.00", CultureInfo.InvariantCulture));
        text = GameConfigService.SetIniValue(text, "ssaa", "water", p.SsaaWater.ToString("0.00", CultureInfo.InvariantCulture));
        text = GameConfigService.SetIniValue(text, "ssaa", "ffp", p.SsaaFfp.ToString("0.00", CultureInfo.InvariantCulture));

        text = GameConfigService.SetIniValue(text, "shadows", "resolution", NormalizeShadowRes(p.ShadowResolution).ToString());
        text = GameConfigService.SetIniValue(text, "shadows", "mode", Math.Clamp(p.ShadowMode, 1, 3).ToString());
        text = GameConfigService.SetIniValue(text, "textures", "lodbias", Math.Clamp(p.LodBias, -3f, 0f).ToString("0.00", CultureInfo.InvariantCulture));
        if (p.StartOriginal)
            text = GameConfigService.SetIniValue(text, "textureswap", "enabled", "1");
        text = GameConfigService.SetIniValue(text, "textureswap", "startoriginal", p.StartOriginal ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "textureswap", "orig_direct", p.StartOriginal ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "nextgen", "enabled", p.NextGenEnabled ? "1" : "0");
        text = GameConfigService.SetIniValue(text, "nextgen", "preset", Math.Clamp(p.NextGenPreset, 0, 4).ToString());
        text = GameConfigService.SetIniValue(text, "uicache", "keepmb", Math.Clamp(p.UiCacheKeepMb, 128, 1536).ToString());
        text = GameConfigService.SetIniValue(text, "uicache", "maxdim", p.UiMaxDim <= 0 ? "0" : Math.Clamp(p.UiMaxDim, 512, 4096).ToString());
        text = GameConfigService.SetIniValue(text, "animation", "rate", Math.Clamp(p.AnimRate, 1, 8).ToString());
        text = GameConfigService.SetIniValue(text, "skinning", "threads", Math.Clamp(p.SkinningThreads, 0, 8).ToString());

        if (devGpuProbeOverride.HasValue)
            text = GameConfigService.SetIniValue(text, "diagnostics", "gpuprobe", devGpuProbeOverride.Value ? "1" : "0");

        if (monitorDevice != null)
            text = GameConfigService.SetIniValue(text, "display", "monitor_device", monitorDevice.Trim());
        if (refreshRateHz.HasValue)
            text = GameConfigService.SetIniValue(text, "display", "refresh_rate", Math.Max(0, refreshRateHz.Value).ToString());

        if (text != origIni)
            WriteFileAtomic(iniPath, text);

        // 2) dxvk.conf
        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (File.Exists(dxvkPath))
        {
            var dx = File.ReadAllText(dxvkPath);
            var origDx = dx;
            bool effectiveSrs = p.ForceSampleRateShading && p.SsaaEnabled && p.MultiSamples >= 2;
            dx = SetDxvkOption(dx, "d3d9.forceSampleRateShading", effectiveSrs ? "True" : "False");
            dx = SetDxvkOption(dx, "d3d9.maxAvailableMemory", Math.Clamp(p.MaxAvailableMemoryMb, 1024, 4096).ToString());
            dx = SetDxvkOption(dx, "d3d9.dpiAware", "False");
            if (devFpsCapOverride.HasValue)
                dx = SetDxvkOption(dx, "d3d9.maxFrameRate", devFpsCapOverride.Value > 0 ? devFpsCapOverride.Value.ToString() : "-1");
            if (showDxvkHud.HasValue)
                dx = SetDxvkHud(dx, showDxvkHud.Value);

            if (dx != origDx)
                WriteFileAtomic(dxvkPath, dx);
        }

        // 3) Documents\Stronghold Legends\StrongholdLegends.GraphicsSettings.xml
        var xmlPath = xmlPathOverride ?? DefaultGraphicsXmlPath;
        ApplyGraphicsXml(xmlPath, p, monitorFallback, targetMonitor, refreshRateHz, syncResolutionToMonitor);
    }

    public static void ApplySafeFallbackOverrides(string gameDir, bool isNativeD3d9, bool isLegacyAmd, string? xmlPathOverride = null, bool isLowVram = false)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;
        if (!isNativeD3d9 && !isLegacyAmd) return;

        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        var origIni = File.Exists(iniPath) ? File.ReadAllText(iniPath) : string.Empty;
        var nextIni = GameConfigService.SetIniValue(origIni, "graphics", "ss_mode", "0");
        if (isNativeD3d9)
        {
            nextIni = GameConfigService.SetIniValue(nextIni, "ssaa", "enabled", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "uicache", "keepmb", isLowVram ? "128" : "256");
            nextIni = GameConfigService.SetIniValue(nextIni, "uicache", "maxdim", isLowVram ? "1024" : "2048");
            nextIni = GameConfigService.SetIniValue(nextIni, "uicache", "preload", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "preload", "textures", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "shadows", "resolution", "1024");
            nextIni = GameConfigService.SetIniValue(nextIni, "textures", "lodbias", "0.00");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "tree_v2", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "tree_natural", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "tree_v3", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "terrain_v2", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "pom_v2", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "castle_weather", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "water_p4", "1");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "water_v2", "1");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "high_lod_mode", "0");
            nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "normal_mode", "1");
            if (isLowVram)
            {
                nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "bloom_mode", "3");
                nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "light_v2", "1");
                nextIni = GameConfigService.SetIniValue(nextIni, "graphics", "relief_p6", "1");
                nextIni = GameConfigService.SetIniValue(nextIni, "native", "low_vram", "1");
            }
        }
        if (!string.Equals(nextIni, origIni, StringComparison.Ordinal))
            WriteFileAtomic(iniPath, nextIni);

        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (File.Exists(dxvkPath))
        {
            if (isLegacyAmd)
                GameConfigService.DisableCustomVendorIdSpoof(dxvkPath);
            if (isNativeD3d9)
            {
                var dx = File.ReadAllText(dxvkPath);
                var nextDx = SetDxvkOption(dx, "d3d9.forceSampleRateShading", "False");
                if (!string.Equals(nextDx, dx, StringComparison.Ordinal))
                    WriteFileAtomic(dxvkPath, nextDx);
            }
        }

        if (isNativeD3d9)
        {
            var xmlPath = xmlPathOverride ?? DefaultGraphicsXmlPath;
            if (File.Exists(xmlPath))
            {
                try
                {
                    var doc = XDocument.Load(xmlPath);
                    var root = doc.Root;
                    if (root != null)
                    {
                        var ms = root.Element("multiSamples");
                        if (ms == null) root.Add(new XElement("multiSamples", new XAttribute("value", 0)));
                        else ms.SetAttributeValue("value", 0);
                        var tmp = xmlPath + ".tmp";
                        doc.Save(tmp);
                        File.Move(tmp, xmlPath, overwrite: true);
                    }
                }
                catch { }
            }
        }
    }

    public static void ApplyDisplayOnly(
        string gameDir,
        string monitorDevice,
        int refreshRateHz,
        DisplayMonitorInfo targetMonitor,
        bool syncResolutionToMonitor = false,
        string? xmlPathOverride = null)
    {
        Directory.CreateDirectory(gameDir);
        var iniPath = Path.Combine(gameDir, "sh2perf.ini");
        var text = File.Exists(iniPath) ? File.ReadAllText(iniPath) : string.Empty;
        var origIni = text;
        text = GameConfigService.SetIniValue(text, "display", "monitor_device", (monitorDevice ?? string.Empty).Trim());
        text = GameConfigService.SetIniValue(text, "display", "refresh_rate", Math.Max(0, refreshRateHz).ToString());
        if (text != origIni)
            WriteFileAtomic(iniPath, text);

        var dxvkPath = Path.Combine(gameDir, "dxvk.conf");
        if (File.Exists(dxvkPath))
        {
            var dx = File.ReadAllText(dxvkPath);
            var nextDx = SetDxvkOption(dx, "d3d9.dpiAware", "False");
            if (nextDx != dx)
                WriteFileAtomic(dxvkPath, nextDx);
        }

        var xmlPath = xmlPathOverride ?? DefaultGraphicsXmlPath;
        ApplyGraphicsXml(xmlPath, new GraphicsProfileSettings(), null, targetMonitor, refreshRateHz, syncResolutionToMonitor, updateMultiSamples: false);
    }

    private static void ApplyGraphicsXml(
        string xmlPath,
        GraphicsProfileSettings p,
        HardwareProfile? monitor,
        DisplayMonitorInfo? targetMonitor = null,
        int? refreshRateHz = null,
        bool syncResolutionToMonitor = false,
        bool updateMultiSamples = true)
    {
        try
        {
            var dir = Path.GetDirectoryName(xmlPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            int monW = targetMonitor?.Width ?? (monitor?.PrimaryMonitorWidth > 0 ? monitor.PrimaryMonitorWidth : 1920);
            int monH = targetMonitor?.Height ?? (monitor?.PrimaryMonitorHeight > 0 ? monitor.PrimaryMonitorHeight : 1080);
            int monHz = targetMonitor?.RefreshHz ?? (monitor?.PrimaryMonitorRefreshHz > 0 ? monitor.PrimaryMonitorRefreshHz : 60);
            int effectiveHz = (refreshRateHz.HasValue && refreshRateHz.Value >= 30) ? refreshRateHz.Value : monHz;
            if (targetMonitor != null && targetMonitor.SupportedRefreshRates.Count > 0 && !targetMonitor.SupportedRefreshRates.Contains(effectiveHz))
            {
                effectiveHz = targetMonitor.SupportedRefreshRates.OrderBy(r => Math.Abs(r - effectiveHz)).First();
            }

            XDocument doc;
            if (File.Exists(xmlPath))
            {
                var backup = xmlPath + ".launcher_orig";
                if (!File.Exists(backup))
                    File.Copy(xmlPath, backup, overwrite: false);
                doc = XDocument.Load(xmlPath);
            }
            else
            {
                doc = CreateBaselineGraphicsXmlDocument(monW, monH, effectiveHz, p.MultiSamples);
            }

            var root = doc.Root;
            if (root == null) return;

            var resEl = root.Element("resolution");
            bool hasRealMonitor = targetMonitor != null || monitor != null;
            if (resEl == null)
            {
                root.AddFirst(new XElement("resolution",
                    new XAttribute("width", monW),
                    new XAttribute("height", monH),
                    new XAttribute("format", "X8R8G8B8"),
                    new XAttribute("refreshRate", effectiveHz)));
            }
            else if (hasRealMonitor || syncResolutionToMonitor || refreshRateHz.HasValue)
            {
                int curW = int.TryParse(resEl.Attribute("width")?.Value, out var cw) ? cw : monW;
                int curH = int.TryParse(resEl.Attribute("height")?.Value, out var ch) ? ch : monH;
                int curHz = int.TryParse(resEl.Attribute("refreshRate")?.Value, out var chz) ? chz : 0;

                if (syncResolutionToMonitor || (hasRealMonitor && (curW > monW || curH > monH)) || curW < 640 || curH < 480)
                {
                    resEl.SetAttributeValue("width", monW);
                    resEl.SetAttributeValue("height", monH);
                }

                // Always keep refreshRate matched to the selected monitor (never leave a hardcoded/stale 165 Hz!)
                if (refreshRateHz.HasValue || curHz <= 0 ||
                    (targetMonitor != null && targetMonitor.SupportedRefreshRates.Count > 0 && !targetMonitor.SupportedRefreshRates.Contains(curHz)) ||
                    (hasRealMonitor && curHz != monHz && (refreshRateHz ?? 0) == 0))
                {
                    resEl.SetAttributeValue("refreshRate", effectiveHz);
                }
            }

            if (updateMultiSamples)
            {
                var msEl = root.Element("multiSamples");
                if (msEl == null)
                    root.Add(new XElement("multiSamples", new XAttribute("value", Math.Clamp(p.MultiSamples, 0, 3))));
                else
                    msEl.SetAttributeValue("value", Math.Clamp(p.MultiSamples, 0, 3));
            }

            var tmp = xmlPath + ".tmp";
            doc.Save(tmp);
            File.Move(tmp, xmlPath, overwrite: true);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "config", "graphics_xml_write_error",
                $"Failed updating GraphicsSettings.xml at '{xmlPath}'", ex);
        }
    }

    public static bool HasDevBackup() => File.Exists(DevBackupMarker);

    public static void EnsureDevBackup(string gameDir)
    {
        if (HasDevBackup()) return;
        Directory.CreateDirectory(DevBackupDir);
        CopyIfExists(Path.Combine(gameDir, "sh2perf.ini"), Path.Combine(DevBackupDir, "sh2perf.ini"));
        CopyIfExists(Path.Combine(gameDir, "dxvk.conf"), Path.Combine(DevBackupDir, "dxvk.conf"));
        CopyIfExists(DefaultGraphicsXmlPath, Path.Combine(DevBackupDir, "StrongholdLegends.GraphicsSettings.xml"));
        File.WriteAllText(DevBackupMarker, DateTime.UtcNow.ToString("O"), new UTF8Encoding(false));
    }

    public static void RestoreDevBackup(string gameDir)
    {
        if (!HasDevBackup()) return;
        CopyIfExists(Path.Combine(DevBackupDir, "sh2perf.ini"), Path.Combine(gameDir, "sh2perf.ini"));
        CopyIfExists(Path.Combine(DevBackupDir, "dxvk.conf"), Path.Combine(gameDir, "dxvk.conf"));
        CopyIfExists(Path.Combine(DevBackupDir, "StrongholdLegends.GraphicsSettings.xml"), DefaultGraphicsXmlPath);
        try { Directory.Delete(DevBackupDir, recursive: true); } catch { }
    }

    public static string BuildDiffSummary(GraphicsPresetId preset, GraphicsProfileSettings p)
    {
        if (p.StartOriginal)
            return $"Preset: {GetPresetShortLabel(preset)} | Textures: Original (Classic 2006) | Shaders: Classic (Remaster OFF) | AA: Off | lodbias: 0.00";
        string aa = p.MultiSamples switch
        {
            3 => p.SsaaEnabled ? $"8× MSAA + SSAA ({p.SsaaTerrain:0.00}/{p.SsaaTrees:0.00}/{p.SsaaObjects:0.00})" : "8× MSAA",
            2 => p.SsaaEnabled ? $"4× MSAA + SSAA ({p.SsaaTerrain:0.00}/{p.SsaaTrees:0.00}/{p.SsaaObjects:0.00})" : "4× MSAA",
            1 => "2× MSAA",
            _ => "خاموش"
        };
        string ss = p.SsMode switch
        {
            0 => "خاموش",
            1 => p.SsV2 ? "Balanced v2 Cinema" : "Balanced v1 Classic",
            2 => p.SsV2 ? "Dramatic v2 Cinema" : "Dramatic v1 Classic",
            3 => "Sun Only",
            _ => $"Mode {p.SsMode}"
        };
        var flags = new List<string>();
        if (p.PomV2) flags.Add("POM v2");
        if (p.ReliefP6) flags.Add("Relief");
        if (p.CastleWeather) flags.Add("Weathering");
        if (p.TerrainV2) flags.Add("Terrain v2");
        if (p.WaterV2) flags.Add("Water v2");
        else if (p.WaterP4) flags.Add("Water P4");
        if (p.TreeV3) flags.Add("Trees v3");
        else if (p.TreeV2) flags.Add("Trees v2");
        if (p.PostP2) flags.Add("ACES+Bloom");
        if (p.CliffP5) flags.Add("Cliffs");
        if (p.NextGenEnabled) flags.Add($"Atmo#{p.NextGenPreset}");

        return $"Preset: {GetPresetShortLabel(preset)} | AA: {aa} | GTAO: {ss} | Shadow: {p.ShadowResolution} (mode={p.ShadowMode}) | " +
               $"LOD: {p.HighLodMode} | lodbias: {p.LodBias:0.00} | uicache: {p.UiCacheKeepMb}MB (maxDim={(p.UiMaxDim > 0 ? p.UiMaxDim.ToString() : "auto")}) | animRate: 1/{p.AnimRate}\n" +
               $"Shaders: {(flags.Count > 0 ? string.Join(", ", flags) : "Minimal")}";
    }

    private static string SetDxvkOption(string content, string key, string value)
    {
        var eol = content.Contains("\r\n") ? "\r\n" : "\n";
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        var rx = new Regex($@"^\s*{Regex.Escape(key)}\s*=", RegexOptions.IgnoreCase);
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (!t.StartsWith('#') && rx.IsMatch(lines[i]))
            {
                lines[i] = $"{key} = {value}";
                return string.Join(eol, lines);
            }
        }
        lines.Add($"{key} = {value}");
        return string.Join(eol, lines);
    }

    private static string SetDxvkHud(string content, bool enabled)
    {
        var eol = content.Contains("\r\n") ? "\r\n" : "\n";
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        bool found = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (Regex.IsMatch(t, @"^#?\s*dxvk\.hud\s*=", RegexOptions.IgnoreCase))
            {
                lines[i] = enabled
                    ? "dxvk.hud = fps,frametimes,gpuload,compiler"
                    : "# dxvk.hud = fps,frametimes,gpuload,compiler";
                found = true;
                break;
            }
        }
        if (!found && enabled)
            lines.Add("dxvk.hud = fps,frametimes,gpuload,compiler");
        return string.Join(eol, lines);
    }

    private static void WriteFileAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void CopyIfExists(string src, string dst)
    {
        if (!File.Exists(src)) return;
        var dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Copy(src, dst, overwrite: true);
    }

    private static int NormalizeShadowRes(int res) => res switch
    {
        <= 512 => 512,
        <= 1024 => 1024,
        <= 2048 => 2048,
        _ => 4096
    };

    private static bool ReadBool(string text, string section, string key, bool def)
    {
        var v = GameConfigService.GetIniValue(text, section, key);
        if (v == null) return def;
        return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static int ReadInt(string text, string section, string key, int def, int min, int max)
    {
        var v = GameConfigService.GetIniValue(text, section, key);
        return int.TryParse(v, out var n) ? Math.Clamp(n, min, max) : def;
    }

    private static float ReadFloat(string text, string section, string key, float def, float min, float max)
    {
        var v = GameConfigService.GetIniValue(text, section, key);
        return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)
            ? Math.Clamp(f, min, max)
            : def;
    }
}
