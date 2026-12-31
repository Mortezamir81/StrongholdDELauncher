using System.IO;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Services;

namespace StrongholdLauncher.ViewModels;

public sealed partial class MainViewModel
{
    private readonly GraphicsPresetService _gfxService = new();
    private bool _loadingGraphicsUi;
    private GraphicsProfileSettings _editingGfx = GraphicsPresetService.BuildPreset(GraphicsPresetId.High);
    private GraphicsRecommendation _hwRecommendation = new(
        GraphicsPresetId.High,
        GraphicsPresetService.BuildPreset(GraphicsPresetId.High),
        0, 0, "نامشخص", "");

    // Preset dropdown order matches GraphicsPresetId enum values 0..7
    public string[] GraphicsPresetOptions { get; } =
    [
        "تشخیص خودکار (پیشنهادی)",
        "Ultra (فوق‌العاده — 8× SSAA)",
        "High (عالی — ریمستر کامل)",
        "Medium (متعادل — بهینه و زیبا)",
        "Low (سبک — سیستم‌های قدیمی)",
        "Compatibility (حداقل مصرف)",
        "سفارشی (Custom)",
        "گرافیک اصلی بازی (Original — بدون ریمستر)"
    ];

    public string[] GfxMultiSampleOptions { get; } = ["خاموش", "2× MSAA", "4× MSAA (پیشنهادی High)", "8× MSAA (Ultra)"];
    public string[] GfxSsModeOptions { get; } = ["خاموش", "Balanced (متعادل)", "Dramatic (سینمایی)", "Sun Only (فقط خورشید)"];
    public string[] GfxShadowResOptions { get; } = ["512 (خیلی سبک)", "1024 (سبک)", "2048 (تیز — High)", "4096 (Ultra)"];
    public string[] GfxShadowModeOptions { get; } = ["همه واحدها", "هوشمند (روی صفحه)", "فقط ساختمان + سایه پای GPU"];
    public string[] GfxHighLodOptions { get; } = ["معمولی (سبک)", "گسترده 2.7× (پیشنهادی)", "همیشه کامل"];
    public string[] GfxLodBiasOptions { get; } = ["0.00 (پیش‌فرض)", "-0.50 (تیز)", "-0.75", "-1.00 (پیشنهادی)", "-1.50", "-2.00 (بسیار تیز)"];
    public string[] GfxNextGenPresetOptions { get; } = ["خاموش", "Highland Mist", "Golden Dawn", "Crimson Dusk", "Night Siege"];
    public string[] GfxUiCacheOptions { get; } = ["256 MB", "384 MB", "512 MB", "640 MB", "768 MB", "1024 MB", "1280 MB"];
    public string[] GfxAnimRateOptions { get; } = ["1/2 (خیلی نرم)", "1/4 (پیشنهادی)", "1/6 (سبک CPU)", "1/8 (خیلی سبک)"];

    private int _settingGraphicsPresetIndex;
    private bool _showAdvancedGraphics;
    private string _graphicsPresetBadge = "High";
    private string _recommendedGraphicsLabel = "High";
    private string _graphicsReasonText = "";
    private string _graphicsPresetDescription = "";

    public int SettingGraphicsPresetIndex
    {
        get => _settingGraphicsPresetIndex;
        set
        {
            if (SetProperty(ref _settingGraphicsPresetIndex, Math.Clamp(value, 0, 7)))
            {
                if (!_loadingGraphicsUi)
                {
                    var pid = (GraphicsPresetId)_settingGraphicsPresetIndex;
                    if (pid == GraphicsPresetId.Auto)
                        LoadEditingProfile(_hwRecommendation.Profile);
                    else if (pid != GraphicsPresetId.Custom)
                        LoadEditingProfile(GraphicsPresetService.BuildPreset(pid));
                }
                UpdateGraphicsTexts();
            }
        }
    }

    public bool ShowAdvancedGraphics { get => _showAdvancedGraphics; set => SetProperty(ref _showAdvancedGraphics, value); }
    public string GraphicsPresetBadge { get => _graphicsPresetBadge; private set => SetProperty(ref _graphicsPresetBadge, value); }
    public string RecommendedGraphicsLabel { get => _recommendedGraphicsLabel; private set => SetProperty(ref _recommendedGraphicsLabel, value); }
    public string GraphicsReasonText { get => _graphicsReasonText; private set => SetProperty(ref _graphicsReasonText, value); }
    public string GraphicsPresetDescription { get => _graphicsPresetDescription; private set => SetProperty(ref _graphicsPresetDescription, value); }

    // Advanced individual controls (changing any switches preset to Custom)
    public int GfxMultiSamplesIndex
    {
        get => Math.Clamp(_editingGfx.MultiSamples, 0, 3);
        set { if (_editingGfx.MultiSamples != value) { _editingGfx.MultiSamples = Math.Clamp(value, 0, 3); if (value < 3) { _editingGfx.ForceSampleRateShading = false; _editingGfx.SsaaEnabled = false; } MarkCustomIfUserEdit(); OnPropertyChanged(); OnPropertyChanged(nameof(GfxSsaaEnabled)); } }
    }
    public bool GfxSsaaEnabled
    {
        get => _editingGfx.SsaaEnabled;
        set
        {
            if (_editingGfx.SsaaEnabled != value)
            {
                _editingGfx.SsaaEnabled = value;
                _editingGfx.ForceSampleRateShading = value;
                if (value && _editingGfx.MultiSamples < 3) { _editingGfx.MultiSamples = 3; OnPropertyChanged(nameof(GfxMultiSamplesIndex)); }
                MarkCustomIfUserEdit();
                OnPropertyChanged();
            }
        }
    }
    public int GfxSsModeIndex
    {
        get => Math.Clamp(_editingGfx.SsMode, 0, 3);
        set { if (_editingGfx.SsMode != value) { _editingGfx.SsMode = Math.Clamp(value, 0, 3); MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }
    public bool GfxSsV2
    {
        get => _editingGfx.SsV2;
        set { if (_editingGfx.SsV2 != value) { _editingGfx.SsV2 = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }
    public int GfxShadowResIndex
    {
        get => _editingGfx.ShadowResolution switch { <= 512 => 0, <= 1024 => 1, <= 2048 => 2, _ => 3 };
        set { int res = value switch { 0 => 512, 1 => 1024, 2 => 2048, _ => 4096 }; if (_editingGfx.ShadowResolution != res) { _editingGfx.ShadowResolution = res; MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }
    public int GfxShadowModeIndex
    {
        get => Math.Clamp(_editingGfx.ShadowMode - 1, 0, 2);
        set { int m = Math.Clamp(value + 1, 1, 3); if (_editingGfx.ShadowMode != m) { _editingGfx.ShadowMode = m; MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }
    public bool GfxPomV2 { get => _editingGfx.PomV2; set { if (_editingGfx.PomV2 != value) { _editingGfx.PomV2 = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxReliefP6 { get => _editingGfx.ReliefP6; set { if (_editingGfx.ReliefP6 != value) { _editingGfx.ReliefP6 = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxCastleWeather { get => _editingGfx.CastleWeather; set { if (_editingGfx.CastleWeather != value) { _editingGfx.CastleWeather = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxTerrainV2 { get => _editingGfx.TerrainV2; set { if (_editingGfx.TerrainV2 != value) { _editingGfx.TerrainV2 = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxWaterV2 { get => _editingGfx.WaterV2; set { if (_editingGfx.WaterV2 != value) { _editingGfx.WaterV2 = value; if (value) _editingGfx.WaterP4 = true; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxTreeV3 { get => _editingGfx.TreeV3; set { if (_editingGfx.TreeV3 != value) { _editingGfx.TreeV3 = value; if (value) _editingGfx.TreeV2 = true; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxTreeP3 { get => _editingGfx.TreeP3; set { if (_editingGfx.TreeP3 != value) { _editingGfx.TreeP3 = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxCliffP5 { get => _editingGfx.CliffP5; set { if (_editingGfx.CliffP5 != value) { _editingGfx.CliffP5 = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public bool GfxPostP2 { get => _editingGfx.PostP2; set { if (_editingGfx.PostP2 != value) { _editingGfx.PostP2 = value; MarkCustomIfUserEdit(); OnPropertyChanged(); } } }
    public int GfxHighLodIndex
    {
        get => Math.Clamp(_editingGfx.HighLodMode, 0, 2);
        set { if (_editingGfx.HighLodMode != value) { _editingGfx.HighLodMode = Math.Clamp(value, 0, 2); MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }
    public int GfxLodBiasIndex
    {
        get => _editingGfx.LodBias switch { > -0.25f => 0, > -0.62f => 1, > -0.87f => 2, > -1.25f => 3, > -1.75f => 4, _ => 5 };
        set { float lb = value switch { 0 => 0.00f, 1 => -0.50f, 2 => -0.75f, 3 => -1.00f, 4 => -1.50f, _ => -2.00f }; if (Math.Abs(_editingGfx.LodBias - lb) > 0.001f) { _editingGfx.LodBias = lb; MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }
    public int GfxNextGenPresetIndex
    {
        get => _editingGfx.NextGenEnabled ? Math.Clamp(_editingGfx.NextGenPreset, 1, 4) : 0;
        set
        {
            bool en = value > 0;
            int pr = en ? Math.Clamp(value, 1, 4) : 0;
            if (_editingGfx.NextGenEnabled != en || _editingGfx.NextGenPreset != pr)
            {
                _editingGfx.NextGenEnabled = en;
                _editingGfx.NextGenPreset = pr;
                MarkCustomIfUserEdit();
                OnPropertyChanged();
            }
        }
    }
    public int GfxUiCacheIndex
    {
        get => _editingGfx.UiCacheKeepMb switch { <= 256 => 0, <= 384 => 1, <= 512 => 2, <= 640 => 3, <= 768 => 4, <= 1024 => 5, _ => 6 };
        set { int mb = value switch { 0 => 256, 1 => 384, 2 => 512, 3 => 640, 4 => 768, 5 => 1024, _ => 1280 }; if (_editingGfx.UiCacheKeepMb != mb) { _editingGfx.UiCacheKeepMb = mb; MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }
    public int GfxAnimRateIndex
    {
        get => _editingGfx.AnimRate switch { <= 2 => 0, <= 4 => 1, <= 6 => 2, _ => 3 };
        set { int r = value switch { 0 => 2, 1 => 4, 2 => 6, _ => 8 }; if (_editingGfx.AnimRate != r) { _editingGfx.AnimRate = r; MarkCustomIfUserEdit(); OnPropertyChanged(); } }
    }

    public RelayCommand ToggleAdvancedGraphicsCommand { get; private set; } = null!;
    public RelayCommand ResetGraphicsAutoCommand { get; private set; } = null!;
    public RelayCommand OpenAdvancedGraphicsCommand { get; private set; } = null!;
    public RelayCommand OpenGameFolderCommand { get; private set; } = null!;
    public RelayCommand SelectQuickGraphicsPresetCommand { get; private set; } = null!;

    public bool IsPresetAutoSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto;
    public bool IsPresetUltraSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.Ultra;
    public bool IsPresetHighSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.High;
    public bool IsPresetMediumSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.Medium;
    public bool IsPresetLowSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.Low;
    public bool IsPresetPotatoSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.Potato;
    public bool IsPresetCustomSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.Custom;
    public bool IsPresetOriginalSelected => Settings.SelectedGraphicsPreset == GraphicsPresetId.Original;
    public string QuickAutoButtonLabel => $"خودکار";
    public string QuickAutoSubLabel => $"پیشنهاد: {GraphicsPresetService.GetPresetShortLabel(_hwRecommendation.Preset)}";

    private string _graphicsQuickSummary = "";
    private string _graphicsQuickDescription = "";
    public string GraphicsQuickSummary { get => _graphicsQuickSummary; private set => SetProperty(ref _graphicsQuickSummary, value); }
    public string GraphicsQuickDescription { get => _graphicsQuickDescription; private set => SetProperty(ref _graphicsQuickDescription, value); }

    // --- Display Monitor & Refresh Rate ---
    public System.Collections.ObjectModel.ObservableCollection<string> MonitorOptions { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<string> QuickMonitorOptions { get; } = [];
    private List<string> _monitorDeviceKeys = [];
    private List<string> _refreshRateOptions = [];
    public List<string> RefreshRateOptions
    {
        get => _refreshRateOptions;
        private set => SetProperty(ref _refreshRateOptions, value);
    }
    private List<int> _refreshRateValues = [];
    private int _settingMonitorIndex;
    private int _settingRefreshRateIndex;
    private string _activeDisplayBadge = "";
    private bool _loadingDisplayUi;

    public string ActiveDisplayBadge { get => _activeDisplayBadge; private set => SetProperty(ref _activeDisplayBadge, value); }
    public bool HasMultipleMonitors => Hardware.Monitors.Count > 1;

    public int QuickMonitorIndex
    {
        get => _settingMonitorIndex;
        set
        {
            if (value < 0 || _loadingDisplayUi) return;
            var clamped = Math.Clamp(value, 0, Math.Max(0, _monitorDeviceKeys.Count - 1));
            if (clamped == _settingMonitorIndex) return;
            _settingMonitorIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SettingMonitorIndex));

            var newDev = (_settingMonitorIndex >= 0 && _settingMonitorIndex < _monitorDeviceKeys.Count)
                ? _monitorDeviceKeys[_settingMonitorIndex]
                : "";
            Settings.SelectedMonitorDevice = newDev;
            Settings.SelectedRefreshRate = 0; // Reset to target monitor's native/current Hz automatically
            _loadingDisplayUi = true;
            try { RebuildRefreshRateOptionsForCurrentSelection(keepHz: 0); }
            finally { _loadingDisplayUi = false; }
            RefreshHardwareRecommendation();
            _settingsStore.Save(Settings);
            SyncDisplayConfigIfInstalled(syncResolution: true);

            var mon = ResolveActiveMonitor(newDev);
            StatusMessage = $"نمایشگر بازی روی مانیتور {mon.Index} (\u200E{mon.Width}\u200E×\u200E{mon.Height}\u200E @ \u200E{mon.RefreshHz}Hz\u200E) تنظیم شد.";
        }
    }

    public int QuickRefreshRateIndex
    {
        get => _settingRefreshRateIndex;
        set
        {
            if (value < 0 || _loadingDisplayUi) return;
            var clamped = Math.Clamp(value, 0, Math.Max(0, _refreshRateValues.Count - 1));
            if (clamped == _settingRefreshRateIndex) return;
            _settingRefreshRateIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SettingRefreshRateIndex));

            var newHz = (_settingRefreshRateIndex >= 0 && _settingRefreshRateIndex < _refreshRateValues.Count)
                ? _refreshRateValues[_settingRefreshRateIndex]
                : 0;
            Settings.SelectedRefreshRate = newHz;
            _settingsStore.Save(Settings);
            SyncDisplayConfigIfInstalled(syncResolution: false);

            var mon = ResolveActiveMonitor();
            StatusMessage = newHz == 0
                ? $"رفرش‌ریت بازی روی خودکار (\u200E{mon.RefreshHz}Hz\u200E) تنظیم شد."
                : $"رفرش‌ریت بازی روی \u200E{newHz}Hz\u200E تنظیم شد.";
        }
    }

    public int SettingMonitorIndex
    {
        get => _settingMonitorIndex;
        set
        {
            if (value < 0 || _loadingDisplayUi) return;
            if (SetProperty(ref _settingMonitorIndex, Math.Clamp(value, 0, Math.Max(0, _monitorDeviceKeys.Count - 1))))
            {
                _loadingDisplayUi = true;
                try { RebuildRefreshRateOptionsForCurrentSelection(keepHz: 0); }
                finally { _loadingDisplayUi = false; }
                RefreshHardwareRecommendation();
                OnPropertyChanged(nameof(QuickMonitorIndex));
            }
        }
    }

    public int SettingRefreshRateIndex
    {
        get => _settingRefreshRateIndex;
        set
        {
            if (value < 0 || _loadingDisplayUi) return;
            if (SetProperty(ref _settingRefreshRateIndex, Math.Clamp(value, 0, Math.Max(0, _refreshRateValues.Count - 1))))
                OnPropertyChanged(nameof(QuickRefreshRateIndex));
        }
    }

    // --- Dev-Only Hardware & Preset Simulator (DEBUG builds only!) ---
    public List<SimulatedSpecOption> SimulatedSpecs { get; } = GraphicsPresetService.GetSimulatedProfiles();
    public string[] DevSimFpsCapOptions { get; } = ["نامحدود / مانیتور", "30 FPS", "45 FPS", "60 FPS", "90 FPS", "144 FPS"];
    public string[] DevSimAffinityOptions { get; } = ["همه هسته‌های واقعی", "محدود به 4 ترد CPU", "محدود به 2 ترد CPU"];
    public string[] DevSimPresetOverrideOptions { get; } =
    [
        "مطابق تشخیص خودکار اسپک",
        "Ultra",
        "High",
        "Medium",
        "Low",
        "Compatibility"
    ];

    private int _selectedSimulatedSpecIndex;
    private int _devSimPresetOverrideIndex;
    private int _devSimFpsCapIndex;
    private int _devSimAffinityIndex;
    private bool _devSimGpuProbe;
    private bool _isDevSimActive;
    private string _devSimRecommendationText = "";
    private string _devSimDiffPreview = "";
    private string _devSimBannerText = "";
    private long _activeDevAffinityMask;

    public int SelectedSimulatedSpecIndex
    {
        get => _selectedSimulatedSpecIndex;
        set { if (SetProperty(ref _selectedSimulatedSpecIndex, Math.Clamp(value, 0, SimulatedSpecs.Count - 1))) RefreshDevSimPreview(); }
    }
    public int DevSimPresetOverrideIndex
    {
        get => _devSimPresetOverrideIndex;
        set { if (SetProperty(ref _devSimPresetOverrideIndex, Math.Clamp(value, 0, 5))) RefreshDevSimPreview(); }
    }
    public int DevSimFpsCapIndex
    {
        get => _devSimFpsCapIndex;
        set => SetProperty(ref _devSimFpsCapIndex, Math.Clamp(value, 0, DevSimFpsCapOptions.Length - 1));
    }
    public int DevSimAffinityIndex
    {
        get => _devSimAffinityIndex;
        set => SetProperty(ref _devSimAffinityIndex, Math.Clamp(value, 0, DevSimAffinityOptions.Length - 1));
    }
    public bool DevSimGpuProbe { get => _devSimGpuProbe; set => SetProperty(ref _devSimGpuProbe, value); }
    public bool IsDevSimActive { get => _isDevSimActive; private set => SetProperty(ref _isDevSimActive, value); }
    public string DevSimRecommendationText { get => _devSimRecommendationText; private set => SetProperty(ref _devSimRecommendationText, value); }
    public string DevSimDiffPreview { get => _devSimDiffPreview; private set => SetProperty(ref _devSimDiffPreview, value); }
    public string DevSimBannerText { get => _devSimBannerText; private set => SetProperty(ref _devSimBannerText, value); }

    public RelayCommand ApplyDevSimulationCommand { get; private set; } = null!;
    public RelayCommand RestoreDevSimulationCommand { get; private set; } = null!;

    private void InitializeGraphicsSubsystem()
    {
        ToggleAdvancedGraphicsCommand = new RelayCommand(() => ShowAdvancedGraphics = !ShowAdvancedGraphics);
        OpenAdvancedGraphicsCommand = new RelayCommand(() =>
        {
            LoadGameConfigIntoUi();
            RefreshGraphicsUiFromSettings();
            ShowAdvancedGraphics = true;
            SettingCpuTierIndex = (int)Settings.SelectedCpuTier;
            IsGameSettingsModalOpen = true;
        });
        OpenGameFolderCommand = new RelayCommand(OpenGameFolder);
        SelectQuickGraphicsPresetCommand = new RelayCommand(param =>
        {
            if (param is string s && Enum.TryParse<GraphicsPresetId>(s, true, out var pid))
                ApplyQuickGraphicsPreset(pid);
        });
        ResetGraphicsAutoCommand = new RelayCommand(() =>
        {
            _loadingGraphicsUi = true;
            try
            {
                SettingGraphicsPresetIndex = (int)GraphicsPresetId.Auto;
                LoadEditingProfile(_hwRecommendation.Profile);
            }
            finally { _loadingGraphicsUi = false; }
            UpdateGraphicsTexts();
        });
        ApplyDevSimulationCommand = new RelayCommand(ApplyDevSimulation);
        RestoreDevSimulationCommand = new RelayCommand(RestoreDevSimulation);

        InitDisplayOptionsFromSettings();
        RefreshHardwareRecommendation();
        EnsureBaselineGraphicsXmlOnce();
        EnsureDxvkConfigMigratedOnce();
        SyncDisplayConfigIfInstalled(syncResolution: false);
        _isDevSimActive = IsDevMode && GraphicsPresetService.HasDevBackup();
        if (_isDevSimActive)
            DevSimBannerText = "حالت شبیه‌سازی توسعه‌دهنده فعال است — تنظیمات اصلی شما در بکاپ محفوظ است.";

        AutoApplyGraphicsIfFirstTime();
        RefreshGraphicsUiFromSettings();
        RefreshDevSimPreview();
    }

    private DisplayMonitorInfo ResolveActiveMonitor(string? overrideDevice = null)
    {
        var dev = overrideDevice ?? Settings.SelectedMonitorDevice;
        if (!string.IsNullOrWhiteSpace(dev))
        {
            var match = Hardware.Monitors.FirstOrDefault(m => string.Equals(m.DeviceName, dev, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return Hardware.Monitors.FirstOrDefault(m => m.IsPrimary)
            ?? Hardware.Monitors.FirstOrDefault()
            ?? new DisplayMonitorInfo
            {
                Index = 1,
                DeviceName = "",
                IsPrimary = true,
                Width = Hardware.PrimaryMonitorWidth > 0 ? Hardware.PrimaryMonitorWidth : 1920,
                Height = Hardware.PrimaryMonitorHeight > 0 ? Hardware.PrimaryMonitorHeight : 1080,
                RefreshHz = Hardware.PrimaryMonitorRefreshHz > 0 ? Hardware.PrimaryMonitorRefreshHz : 60,
                SupportedRefreshRates = [Hardware.PrimaryMonitorRefreshHz > 0 ? Hardware.PrimaryMonitorRefreshHz : 60]
            };
    }

    private void InitDisplayOptionsFromSettings()
    {
        _loadingDisplayUi = true;
        try
        {
            MonitorOptions.Clear();
            QuickMonitorOptions.Clear();
            _monitorDeviceKeys.Clear();

            var prim = ResolveActiveMonitor("");
            MonitorOptions.Add($"خودکار (مانیتور اصلی — \u200E{prim.Width}\u200E×\u200E{prim.Height}\u200E @ \u200E{prim.RefreshHz}Hz\u200E)");
            QuickMonitorOptions.Add($"خودکار (\u200E{prim.Width}\u200E×\u200E{prim.Height}\u200E · \u200E{prim.RefreshHz}Hz\u200E)");
            _monitorDeviceKeys.Add("");
            foreach (var m in Hardware.Monitors)
            {
                MonitorOptions.Add(m.DisplayLabel);
                var primTag = m.IsPrimary ? " اصلی" : "";
                QuickMonitorOptions.Add($"مانیتور {m.Index}{primTag} (\u200E{m.Width}\u200E×\u200E{m.Height}\u200E · \u200E{m.RefreshHz}Hz\u200E)");
                _monitorDeviceKeys.Add(m.DeviceName);
            }

            int idx = 0;
            if (!string.IsNullOrWhiteSpace(Settings.SelectedMonitorDevice))
            {
                int found = _monitorDeviceKeys.FindIndex(k => string.Equals(k, Settings.SelectedMonitorDevice, StringComparison.OrdinalIgnoreCase));
                if (found >= 0) idx = found;
            }
            _settingMonitorIndex = idx;
            OnPropertyChanged(nameof(SettingMonitorIndex));
            OnPropertyChanged(nameof(QuickMonitorIndex));
            OnPropertyChanged(nameof(HasMultipleMonitors));

            RebuildRefreshRateOptionsForCurrentSelection(Settings.SelectedRefreshRate);
            UpdateActiveDisplayBadge();
        }
        finally { _loadingDisplayUi = false; }
    }

    private void RebuildRefreshRateOptionsForCurrentSelection(int keepHz)
    {
        var dev = (_settingMonitorIndex >= 0 && _settingMonitorIndex < _monitorDeviceKeys.Count)
            ? _monitorDeviceKeys[_settingMonitorIndex]
            : "";
        var mon = ResolveActiveMonitor(dev);

        var newOpts = new List<string> { $"خودکار (\u200E{mon.RefreshHz}Hz\u200E)" };
        var newVals = new List<int> { 0 };
        foreach (var hz in mon.SupportedRefreshRates.Distinct().OrderByDescending(x => x))
        {
            newOpts.Add($"{hz} Hz");
            newVals.Add(hz);
        }

        int sel = 0;
        if (keepHz > 0)
        {
            int found = newVals.IndexOf(keepHz);
            if (found >= 0) sel = found;
        }

        _refreshRateValues = newVals;
        // Replace ItemsSource list reference AND force a -1 -> sel notification so WPF ComboBox always redraws SelectionBoxItem!
        _settingRefreshRateIndex = -1;
        OnPropertyChanged(nameof(SettingRefreshRateIndex));
        OnPropertyChanged(nameof(QuickRefreshRateIndex));

        RefreshRateOptions = newOpts;

        _settingRefreshRateIndex = sel;
        OnPropertyChanged(nameof(SettingRefreshRateIndex));
        OnPropertyChanged(nameof(QuickRefreshRateIndex));
    }

    private void UpdateActiveDisplayBadge()
    {
        var mon = ResolveActiveMonitor();
        int effHz = (Settings.SelectedRefreshRate > 0 && mon.SupportedRefreshRates.Contains(Settings.SelectedRefreshRate))
            ? Settings.SelectedRefreshRate
            : mon.RefreshHz;
        ActiveDisplayBadge = $"Display {mon.Index} · {mon.Width}×{mon.Height} @ {effHz}Hz";
    }

    private void SyncDisplayConfigIfInstalled(bool syncResolution)
    {
        if (string.IsNullOrWhiteSpace(Settings.GameInstallDir) || !Directory.Exists(Settings.GameInstallDir))
            return;
        try
        {
            var mon = ResolveActiveMonitor();
            GraphicsPresetService.ApplyDisplayOnly(
                Settings.GameInstallDir,
                Settings.SelectedMonitorDevice,
                Settings.SelectedRefreshRate,
                mon,
                syncResolutionToMonitor: syncResolution);
            UpdateActiveDisplayBadge();
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "config", "display_sync_error",
                "Failed syncing display monitor/refresh settings", ex);
        }
    }

    private void SaveDisplaySettingsFromModal()
    {
        var oldMon = Settings.SelectedMonitorDevice;
        var newMon = (_settingMonitorIndex >= 0 && _settingMonitorIndex < _monitorDeviceKeys.Count)
            ? _monitorDeviceKeys[_settingMonitorIndex]
            : "";
        var newHz = (_settingRefreshRateIndex >= 0 && _settingRefreshRateIndex < _refreshRateValues.Count)
            ? _refreshRateValues[_settingRefreshRateIndex]
            : 0;

        bool monitorChanged = !string.Equals(oldMon, newMon, StringComparison.OrdinalIgnoreCase);
        Settings.SelectedMonitorDevice = newMon;
        Settings.SelectedRefreshRate = newHz;
        SyncDisplayConfigIfInstalled(syncResolution: monitorChanged);
    }

    private void RefreshHardwareRecommendation()
    {
        // Score using the active/selected monitor's resolution so 1080p vs 1440p vs 4K picks accurately!
        var activeMon = ResolveActiveMonitor(
            (_settingMonitorIndex >= 0 && _settingMonitorIndex < _monitorDeviceKeys.Count)
                ? _monitorDeviceKeys[_settingMonitorIndex]
                : Settings.SelectedMonitorDevice);
        var prevW = Hardware.PrimaryMonitorWidth;
        var prevH = Hardware.PrimaryMonitorHeight;
        var prevHz = Hardware.PrimaryMonitorRefreshHz;
        Hardware.PrimaryMonitorWidth = activeMon.Width;
        Hardware.PrimaryMonitorHeight = activeMon.Height;
        Hardware.PrimaryMonitorRefreshHz = activeMon.RefreshHz;
        try
        {
            _hwRecommendation = GraphicsPresetService.Recommend(Hardware, Settings.CachedGraphicsRules);
        }
        finally
        {
            Hardware.PrimaryMonitorWidth = prevW;
            Hardware.PrimaryMonitorHeight = prevH;
            Hardware.PrimaryMonitorRefreshHz = prevHz;
        }
        RecommendedGraphicsLabel = GraphicsPresetService.GetPresetShortLabel(_hwRecommendation.Preset);
        GraphicsReasonText = _hwRecommendation.ReasonFa;
        UpdateActiveDisplayBadge();
        UpdateGraphicsBadge();
    }

    private void EnsureBaselineGraphicsXmlOnce()
    {
        if (Settings.GraphicsXmlDefaultsVersion >= GraphicsPresetService.CurrentGraphicsXmlDefaultsVersion)
            return;
        if (GraphicsPresetService.HasDevBackup())
            return;

        var mon = ResolveActiveMonitor();
        if (GraphicsPresetService.ApplyBaselineGraphicsXmlDefaults(
                monitorFallback: Hardware,
                targetMonitor: mon,
                refreshRateHz: Settings.SelectedRefreshRate))
        {
            Settings.GraphicsXmlDefaultsVersion = GraphicsPresetService.CurrentGraphicsXmlDefaultsVersion;
            try { _settingsStore.Save(Settings); } catch { }
        }
    }

    private void EnsureDxvkConfigMigratedOnce()
    {
        if (Settings.DxvkConfigMigrationVersion >= GraphicsPresetService.CurrentDxvkConfigMigrationVersion)
            return;
        if (GraphicsPresetService.HasDevBackup())
            return;
        if (string.IsNullOrWhiteSpace(Settings.GameInstallDir) || !Directory.Exists(Settings.GameInstallDir))
            return;

        if (!GraphicsPresetService.MigrateDisableForceSampleRateShading(Settings.GameInstallDir))
            return;

        // Refresh Auto users once so existing installs also pick up the updated preset profile & tiers.
        if (!Settings.GraphicsUserModified && Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto)
        {
            try
            {
                var mon = ResolveActiveMonitor();
                _gfxService.ApplyToGameFiles(
                    Settings.GameInstallDir,
                    _hwRecommendation.Profile,
                    monitorFallback: Hardware,
                    monitorDevice: Settings.SelectedMonitorDevice,
                    refreshRateHz: Settings.SelectedRefreshRate,
                    targetMonitor: mon);
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "config", "dxvk_migration_apply_error",
                    "Failed refreshing Auto graphics profile during dxvk.conf migration", ex);
            }
        }

        Settings.DxvkConfigMigrationVersion = GraphicsPresetService.CurrentDxvkConfigMigrationVersion;
        try { _settingsStore.Save(Settings); } catch { }
    }

    private void AutoApplyGraphicsIfFirstTime()
    {
        if (Settings.GraphicsUserModified || Settings.GraphicsAutoAppliedOnce || GraphicsPresetService.HasDevBackup())
            return;
        if (string.IsNullOrWhiteSpace(Settings.GameInstallDir) || !Directory.Exists(Settings.GameInstallDir))
            return;

        try
        {
            var mon = ResolveActiveMonitor();
            _gfxService.ApplyToGameFiles(
                Settings.GameInstallDir,
                _hwRecommendation.Profile,
                showDxvkHud: false,
                monitorFallback: Hardware,
                monitorDevice: Settings.SelectedMonitorDevice,
                refreshRateHz: Settings.SelectedRefreshRate,
                targetMonitor: mon,
                syncResolutionToMonitor: true);
            Settings.SelectedGraphicsPreset = GraphicsPresetId.Auto;
            Settings.GraphicsAutoAppliedOnce = true;
            _settingsStore.Save(Settings);
            UpdateGraphicsBadge();
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "config", "gfx_auto_apply_error",
                "Failed auto-applying initial graphics preset", ex);
        }
    }

    private void ApplyRemoteGraphicsRules(GraphicsRulesDto? rules)
    {
        if (rules == null) return;
        Settings.CachedGraphicsRules = rules;
        _settingsStore.Save(Settings);
        RefreshHardwareRecommendation();

        // Only update game files automatically if user never manually customized and isn't in Dev Sim mode
        if (!Settings.GraphicsUserModified && Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto &&
            !GraphicsPresetService.HasDevBackup() &&
            !string.IsNullOrWhiteSpace(Settings.GameInstallDir) && Directory.Exists(Settings.GameInstallDir))
        {
            try
            {
                var mon = ResolveActiveMonitor();
                _gfxService.ApplyToGameFiles(
                    Settings.GameInstallDir,
                    _hwRecommendation.Profile,
                    monitorFallback: Hardware,
                    monitorDevice: Settings.SelectedMonitorDevice,
                    refreshRateHz: Settings.SelectedRefreshRate,
                    targetMonitor: mon);
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "config", "gfx_remote_rule_apply_error",
                    "Failed re-applying remote graphics rules", ex);
            }
        }
    }

    private void RefreshGraphicsUiFromSettings()
    {
        _loadingGraphicsUi = true;
        try
        {
            _settingGraphicsPresetIndex = (int)Settings.SelectedGraphicsPreset;
            OnPropertyChanged(nameof(SettingGraphicsPresetIndex));

            GraphicsProfileSettings prof = Settings.SelectedGraphicsPreset switch
            {
                GraphicsPresetId.Auto => _hwRecommendation.Profile,
                GraphicsPresetId.Custom => Settings.CustomGraphicsProfile ??
                    (Directory.Exists(Settings.GameInstallDir)
                        ? _gfxService.ReadFromGameFiles(Settings.GameInstallDir, _hwRecommendation.Profile)
                        : _hwRecommendation.Profile),
                _ => GraphicsPresetService.BuildPreset(Settings.SelectedGraphicsPreset)
            };
            LoadEditingProfile(prof);
        }
        finally { _loadingGraphicsUi = false; }
        UpdateGraphicsTexts();
        UpdateGraphicsBadge();
    }

    private void SaveGraphicsSettingsFromModal()
    {
        var chosen = (GraphicsPresetId)Math.Clamp(_settingGraphicsPresetIndex, 0, 7);
        Settings.SelectedGraphicsPreset = chosen;
        if (chosen == GraphicsPresetId.Auto)
        {
            Settings.GraphicsUserModified = false;
            Settings.CustomGraphicsProfile = null;
        }
        else if (chosen == GraphicsPresetId.Custom)
        {
            Settings.GraphicsUserModified = true;
            Settings.CustomGraphicsProfile = _editingGfx.Clone();
        }
        else
        {
            Settings.GraphicsUserModified = true;
            Settings.CustomGraphicsProfile = null;
        }
        Settings.GraphicsAutoAppliedOnce = true;

        var profileToWrite = chosen == GraphicsPresetId.Auto ? _hwRecommendation.Profile : _editingGfx;
        if (!string.IsNullOrWhiteSpace(Settings.GameInstallDir) && Directory.Exists(Settings.GameInstallDir))
        {
            var mon = ResolveActiveMonitor();
            _gfxService.ApplyToGameFiles(
                Settings.GameInstallDir,
                profileToWrite,
                showDxvkHud: SettingDxvkHud,
                monitorFallback: Hardware,
                monitorDevice: Settings.SelectedMonitorDevice,
                refreshRateHz: Settings.SelectedRefreshRate,
                targetMonitor: mon);
        }
        UpdateGraphicsBadge();
    }

    private void LoadEditingProfile(GraphicsProfileSettings p)
    {
        _editingGfx = p.Clone();
        OnPropertyChanged(nameof(GfxMultiSamplesIndex));
        OnPropertyChanged(nameof(GfxSsaaEnabled));
        OnPropertyChanged(nameof(GfxSsModeIndex));
        OnPropertyChanged(nameof(GfxSsV2));
        OnPropertyChanged(nameof(GfxShadowResIndex));
        OnPropertyChanged(nameof(GfxShadowModeIndex));
        OnPropertyChanged(nameof(GfxPomV2));
        OnPropertyChanged(nameof(GfxReliefP6));
        OnPropertyChanged(nameof(GfxCastleWeather));
        OnPropertyChanged(nameof(GfxTerrainV2));
        OnPropertyChanged(nameof(GfxWaterV2));
        OnPropertyChanged(nameof(GfxTreeV3));
        OnPropertyChanged(nameof(GfxTreeP3));
        OnPropertyChanged(nameof(GfxCliffP5));
        OnPropertyChanged(nameof(GfxPostP2));
        OnPropertyChanged(nameof(GfxHighLodIndex));
        OnPropertyChanged(nameof(GfxLodBiasIndex));
        OnPropertyChanged(nameof(GfxNextGenPresetIndex));
        OnPropertyChanged(nameof(GfxUiCacheIndex));
        OnPropertyChanged(nameof(GfxAnimRateIndex));
    }

    private void MarkCustomIfUserEdit()
    {
        if (_loadingGraphicsUi) return;
        if (_settingGraphicsPresetIndex != (int)GraphicsPresetId.Custom)
        {
            _settingGraphicsPresetIndex = (int)GraphicsPresetId.Custom;
            OnPropertyChanged(nameof(SettingGraphicsPresetIndex));
            UpdateGraphicsTexts();
        }
    }

    private void UpdateGraphicsTexts()
    {
        var pid = (GraphicsPresetId)Math.Clamp(_settingGraphicsPresetIndex, 0, 7);
        GraphicsPresetDescription = pid == GraphicsPresetId.Auto
            ? $"تشخیص برای سیستم شما: {GraphicsPresetService.GetPresetShortLabel(_hwRecommendation.Preset)} — {GraphicsPresetService.GetPresetDescriptionFa(_hwRecommendation.Preset)}"
            : GraphicsPresetService.GetPresetDescriptionFa(pid);
    }

    private void OpenGameFolder()
    {
        try
        {
            var dir = Settings.GameInstallDir?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                StatusMessage = "پوشه بازی یافت نشد.";
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"خطا در باز کردن پوشه بازی: {ex.Message}";
        }
    }

    private void ApplyQuickGraphicsPreset(GraphicsPresetId pid)
    {
        var profile = pid == GraphicsPresetId.Auto
            ? _hwRecommendation.Profile
            : GraphicsPresetService.BuildPreset(pid);

        Settings.SelectedGraphicsPreset = pid;
        Settings.GraphicsUserModified = pid != GraphicsPresetId.Auto;
        Settings.CustomGraphicsProfile = null;
        Settings.GraphicsAutoAppliedOnce = true;

        try
        {
            if (!string.IsNullOrWhiteSpace(Settings.GameInstallDir) && Directory.Exists(Settings.GameInstallDir))
            {
                var mon = ResolveActiveMonitor();
                _gfxService.ApplyToGameFiles(
                    Settings.GameInstallDir,
                    profile,
                    monitorFallback: Hardware,
                    monitorDevice: Settings.SelectedMonitorDevice,
                    refreshRateHz: Settings.SelectedRefreshRate,
                    targetMonitor: mon);
            }
            _settingsStore.Save(Settings);
            RefreshGraphicsUiFromSettings();
            var label = pid == GraphicsPresetId.Auto
                ? $"خودکار ({GraphicsPresetService.GetPresetShortLabel(_hwRecommendation.Preset)})"
                : GraphicsPresetService.GetPresetShortLabel(pid);
            StatusMessage = IsDevSimActive
                ? $"کیفیت گرافیک روی {label} اعمال شد (حالت تست توسعه‌دهنده هنوز فعال است)."
                : $"کیفیت گرافیک روی {label} تنظیم و ذخیره شد.";
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "config", "quick_gfx_apply_error", "error", $"Failed applying quick preset {pid}");
            StatusMessage = $"خطا در اعمال تنظیمات گرافیک: {ex.Message}";
        }
    }

    private void UpdateGraphicsBadge()
    {
        var effectivePreset = Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto
            ? _hwRecommendation.Preset
            : Settings.SelectedGraphicsPreset;
        var effectiveProf = Settings.SelectedGraphicsPreset switch
        {
            GraphicsPresetId.Auto => _hwRecommendation.Profile,
            GraphicsPresetId.Custom => Settings.CustomGraphicsProfile ?? _editingGfx,
            _ => GraphicsPresetService.BuildPreset(Settings.SelectedGraphicsPreset)
        };

        GraphicsPresetBadge = Settings.SelectedGraphicsPreset switch
        {
            GraphicsPresetId.Auto => $"Auto ({GraphicsPresetService.GetPresetShortLabel(_hwRecommendation.Preset)})",
            _ => GraphicsPresetService.GetPresetShortLabel(Settings.SelectedGraphicsPreset)
        };

        string aaTxt = effectiveProf.MultiSamples switch
        {
            3 => effectiveProf.SsaaEnabled ? "8× SSAA" : "8× MSAA",
            2 => effectiveProf.SsaaEnabled ? "4× MSAA (SSAA)" : "4× MSAA",
            1 => "2× MSAA",
            _ => "No AA"
        };
        string aoTxt = effectiveProf.SsMode switch
        {
            0 => "GTAO Off",
            1 => effectiveProf.SsV2 ? "GTAO v2" : "GTAO v1",
            2 => effectiveProf.SsV2 ? "GTAO v2" : "GTAO v1",
            _ => "Sun Only"
        };
        GraphicsQuickSummary = effectiveProf.StartOriginal
            ? "Original Textures  •  Classic Shaders  •  No AA  •  LOD Bias 0.00"
            : $"{aaTxt}  •  Shadow {effectiveProf.ShadowResolution}  •  {aoTxt}  •  LOD Bias {effectiveProf.LodBias:0.00}";
        GraphicsQuickDescription = Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto
            ? $"پیشنهاد هوشمند برای سیستم شما ({GraphicsPresetService.GetPresetShortLabel(_hwRecommendation.Preset)}): {GraphicsPresetService.GetPresetDescriptionFa(_hwRecommendation.Preset)}"
            : GraphicsPresetService.GetPresetDescriptionFa(effectivePreset);

        OnPropertyChanged(nameof(IsPresetAutoSelected));
        OnPropertyChanged(nameof(IsPresetUltraSelected));
        OnPropertyChanged(nameof(IsPresetHighSelected));
        OnPropertyChanged(nameof(IsPresetMediumSelected));
        OnPropertyChanged(nameof(IsPresetLowSelected));
        OnPropertyChanged(nameof(IsPresetPotatoSelected));
        OnPropertyChanged(nameof(IsPresetCustomSelected));
        OnPropertyChanged(nameof(IsPresetOriginalSelected));
        OnPropertyChanged(nameof(QuickAutoButtonLabel));
        OnPropertyChanged(nameof(QuickAutoSubLabel));
    }

    private (GraphicsPresetId preset, GraphicsProfileSettings profile, GraphicsRecommendation rec) ResolveDevSimSelection()
    {
        var spec = SimulatedSpecs[Math.Clamp(_selectedSimulatedSpecIndex, 0, SimulatedSpecs.Count - 1)];
        var targetHw = spec.Profile ?? Hardware;
        var rec = GraphicsPresetService.Recommend(targetHw, Settings.CachedGraphicsRules);
        if (_devSimPresetOverrideIndex == 0)
            return (rec.Preset, rec.Profile, rec);

        var forced = (GraphicsPresetId)_devSimPresetOverrideIndex; // 1..5 maps to Ultra..Potato
        return (forced, GraphicsPresetService.BuildPreset(forced), rec);
    }

    private void RefreshDevSimPreview()
    {
        var (preset, prof, rec) = ResolveDevSimSelection();
        var spec = SimulatedSpecs[Math.Clamp(_selectedSimulatedSpecIndex, 0, SimulatedSpecs.Count - 1)];
        var targetHw = spec.Profile ?? Hardware;
        DevSimRecommendationText = $"الگوریتم تشخیص خودکار برای «{spec.DisplayName}» ← {GraphicsPresetService.GetPresetShortLabel(rec.Preset)}  ({rec.ReasonFa}) | خروجی فعلی: {GraphicsPresetService.GetPresetShortLabel(preset)} | {targetHw.PrimaryMonitorWidth}×{targetHw.PrimaryMonitorHeight}";
        DevSimDiffPreview = GraphicsPresetService.BuildDiffSummary(preset, prof);
    }

    private void ApplyDevSimulation()
    {
        if (!IsDevMode) return;
        if (string.IsNullOrWhiteSpace(Settings.GameInstallDir) || !Directory.Exists(Settings.GameInstallDir))
        {
            StatusMessage = "پوشه بازی یافت نشد.";
            return;
        }
        var spec = SimulatedSpecs[Math.Clamp(_selectedSimulatedSpecIndex, 0, SimulatedSpecs.Count - 1)];
        var (preset, prof, _) = ResolveDevSimSelection();
        int fpsCap = _devSimFpsCapIndex switch { 1 => 30, 2 => 45, 3 => 60, 4 => 90, 5 => 144, _ => -1 };
        _activeDevAffinityMask = _devSimAffinityIndex switch
        {
            1 => 0b1111L, // 4 logical threads
            2 => 0b0011L, // 2 logical threads
            _ => 0L
        };

        try
        {
            GraphicsPresetService.EnsureDevBackup(Settings.GameInstallDir);
            _gfxService.ApplyToGameFiles(
                Settings.GameInstallDir,
                prof,
                showDxvkHud: true,
                devFpsCapOverride: fpsCap,
                devGpuProbeOverride: _devSimGpuProbe,
                monitorFallback: spec.Profile ?? Hardware);
            IsDevSimActive = true;
            var capTxt = fpsCap > 0 ? $" | FPS Cap: {fpsCap}" : "";
            var affTxt = _devSimAffinityIndex switch { 1 => " | Affinity: 4T", 2 => " | Affinity: 2T", _ => "" };
            DevSimBannerText = $"حالت تست توسعه‌دهنده فعال: {spec.DisplayName} ({GraphicsPresetService.GetPresetShortLabel(preset)}){capTxt}{affTxt} — بکاپ اصلی محفوظ است.";
            StatusMessage = $"شبیه‌سازی {GraphicsPresetService.GetPresetShortLabel(preset)} به‌صورت موقت اعمال شد. بازی را اجرا کنید.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"خطا در اعمال شبیه‌سازی: {ex.Message}";
        }
    }

    private void RestoreDevSimulation()
    {
        if (!IsDevMode) return;
        try
        {
            GraphicsPresetService.RestoreDevBackup(Settings.GameInstallDir);
            _activeDevAffinityMask = 0L;
            IsDevSimActive = false;
            DevSimBannerText = "";
            LoadGameConfigIntoUi();
            RefreshGraphicsUiFromSettings();
            StatusMessage = "تنظیمات واقعی سیستم شما با موفقیت بازگردانده شد.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"خطا در بازگردانی بکاپ: {ex.Message}";
        }
    }
}
