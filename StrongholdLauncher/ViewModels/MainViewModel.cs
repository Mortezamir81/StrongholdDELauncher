using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Services;

namespace StrongholdLauncher.ViewModels;

public sealed class GalleryVm : ObservableObject
{
    private bool _isSelected;
    public string Title { get; init; } = "";
    public string Caption { get; init; } = "";
    public string Category { get; init; } = "";
    public string ImageUrl { get; init; } = "";
    public string ThumbUrl { get; init; } = "";
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
}

public sealed class TicketSummaryVm : ObservableObject
{
    private bool _isSelected;
    public long Id { get; init; }
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string Status { get; init; } = "open";
    public string StatusLabel { get; init; } = "باز";
    public string UpdatedShamsi { get; init; } = "";
    public int MessageCount { get; init; }
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    public static TicketSummaryVm FromDto(TicketSummaryDto dto)
    {
        var norm = PersianDateHelper.NormalizeStatus(dto.Status);
        return new TicketSummaryVm
        {
            Id = dto.Id,
            Title = dto.Title,
            Category = dto.Category,
            Status = norm,
            StatusLabel = PersianDateHelper.TranslateTicketStatus(norm),
            UpdatedShamsi = PersianDateHelper.FormatUtcToLocalShamsi(
                string.IsNullOrWhiteSpace(dto.UpdatedUtc) ? dto.CreatedUtc : dto.UpdatedUtc, includeTime: true),
            MessageCount = dto.MessageCount
        };
    }
}

public sealed class TicketMessageVm
{
    public long Id { get; init; }
    public bool IsAdmin { get; init; }
    public bool IsUser => !IsAdmin;
    public string SenderName { get; init; } = "";
    public string SenderBadge { get; init; } = "";
    public string Body { get; init; } = "";
    public string CreatedShamsi { get; init; } = "";
    public string? AttachmentName { get; init; }
    public bool HasAttachment => !string.IsNullOrWhiteSpace(AttachmentName);

    public static TicketMessageVm FromDto(TicketMessageDto dto)
    {
        var isAdmin = string.Equals(dto.SenderRole, "admin", StringComparison.OrdinalIgnoreCase);
        return new TicketMessageVm
        {
            Id = dto.Id,
            IsAdmin = isAdmin,
            SenderName = dto.SenderName,
            SenderBadge = isAdmin ? "پشتیبانی" : "شما",
            Body = dto.Body,
            CreatedShamsi = PersianDateHelper.FormatUtcToLocalShamsi(dto.CreatedUtc, includeTime: true),
            AttachmentName = dto.AttachmentName
        };
    }
}

public sealed class TicketDetailVm
{
    public long Id { get; init; }
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string Status { get; init; } = "open";
    public string StatusLabel { get; init; } = "باز";
    public string UpdatedShamsi { get; init; } = "";
    public ObservableCollection<TicketMessageVm> Messages { get; } = [];

    public static TicketDetailVm FromDto(TicketDetailDto dto)
    {
        var norm = PersianDateHelper.NormalizeStatus(dto.Status);
        var vm = new TicketDetailVm
        {
            Id = dto.Id,
            Title = dto.Title,
            Category = dto.Category,
            Status = norm,
            StatusLabel = PersianDateHelper.TranslateTicketStatus(norm),
            UpdatedShamsi = PersianDateHelper.FormatUtcToLocalShamsi(
                string.IsNullOrWhiteSpace(dto.UpdatedUtc) ? dto.CreatedUtc : dto.UpdatedUtc, includeTime: true)
        };
        foreach (var m in dto.Messages)
            vm.Messages.Add(TicketMessageVm.FromDto(m));
        return vm;
    }
}

public sealed class CompareVm : ObservableObject
{
    private bool _isSelected;
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string Description { get; init; } = "";
    public string BeforeUrl { get; init; } = "";
    public string AfterUrl { get; init; } = "";
    public string BeforeLabel { get; init; } = "نسخه اصلی";
    public string AfterLabel { get; init; } = "بازسازی‌شده";
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
}

public sealed class ServerReplayVm : ObservableObject
{
    private bool _isDownloaded;
    private bool _isDownloading;

    public long Id { get; init; }
    public string MatchUid { get; init; } = "";
    public string Title { get; init; } = "";
    public string PlayersSummary { get; init; } = "";
    public string DurationLabel { get; init; } = "";
    public string SizeLabel { get; init; } = "";
    public string DateShamsi { get; init; } = "";
    public bool IsPinned { get; init; }
    public bool IsPublic { get; init; }
    public string BadgeText => IsPinned ? "پین‌شده" : (IsPublic ? "عمومی" : "خصوصی");
    public bool IsDownloaded
    {
        get => _isDownloaded;
        set
        {
            if (SetProperty(ref _isDownloaded, value))
                OnPropertyChanged(nameof(ActionLabel));
        }
    }
    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            if (SetProperty(ref _isDownloading, value))
            {
                OnPropertyChanged(nameof(ActionLabel));
                OnPropertyChanged(nameof(CanClick));
            }
        }
    }
    public bool CanClick => !IsDownloading;
    public string ActionLabel => IsDownloading ? "در حال دانلود..." : (IsDownloaded ? "پخش در بازی" : "دانلود و پخش");

    public static ServerReplayVm FromDto(ReplaySummaryDto d, bool isDownloaded = false)
    {
        var dur = Math.Max(0, d.DurationSec);
        var m = dur / 60;
        var s = dur % 60;
        var sizeStr = d.FileSize < 1024 ? $"{d.FileSize} B"
            : d.FileSize < 1048576 ? $"{d.FileSize / 1024.0:0.0} KB"
            : $"{d.FileSize / 1048576.0:0.00} MB";
        return new ServerReplayVm
        {
            Id = d.Id,
            MatchUid = d.MatchUid,
            Title = d.Title,
            PlayersSummary = d.Players.Count > 0 ? string.Join(" vs ", d.Players) : "—",
            DurationLabel = $"{m:00}:{s:00}",
            SizeLabel = sizeStr,
            DateShamsi = PersianDateHelper.FormatUtcToLocalShamsi(d.CreatedUtc, includeTime: true),
            IsPinned = d.IsPinned,
            IsPublic = d.IsPublic,
            _isDownloaded = isDownloaded
        };
    }
}

public sealed partial class MainViewModel : ObservableObject
{
    private const string GameId = "strongholdlegends";
    private const string DefaultHeroPackUri = "pack://application:,,,/Resources/hero_bg.jpg";
    private const long LocalUiCacheEstimateBytes = 6_900_000_000L; // ~6.4 GB uicache + small shader headroom
    private const long DefaultRawEstimateBytes = 4_720_000_000L;   // ~4.4 GB raw game files
    private const long DefaultCompressedEstimateBytes = 3_100_000_000L;
    private const long SafetyHeadroomBytes = 500_000_000L;

    private readonly LocalSettingsStore _settingsStore = new();
    private readonly SessionStore _sessionStore = new();
    private readonly HardwareService _hwService = new();
    private readonly GameConfigService _gameCfgService = new();
    private readonly CacheService _cacheService = new();
    private readonly ApiClient _api;
    private readonly DownloadEngine _downloader;
    private readonly LauncherUpdater _launcherUpdater;
    private readonly GameCrashMonitorService _gameCrashMonitor = new();

    private CancellationTokenSource? _downloadCts;
    private GameManifest? _remoteManifest;
    private StoredSession? _session;

    // Navigation & overlays
    private int _selectedTabIndex;
    private bool _isAuthOverlayOpen;
    private bool _isRegisterMode;
    private bool _isServerOnline;
    private string _statusMessage = "در حال بررسی وضعیت سرور و فایل‌های بازی...";
    private string _bannerText = "";
    private bool _hasLauncherUpdate;
    private bool _isLauncherUpdateMandatory;
    private bool _launcherBannerDismissed;
    private bool _isApplyingLauncherUpdate;
    private string _launcherUpdateError = "";
    private string _launcherUpdateVersion = "";
    private string _launcherUpdateStageText = "";
    private double _launcherUpdateProgressPercent;
    private bool _launcherUpdateIsIndeterminate;
    private string _launcherUpdateBytesText = "";
    private string _launcherUpdateSpeedText = "";
    private LauncherUpdateInfo? _pendingLauncherUpdate;
    public ObservableCollection<string> LauncherUpdateNotes { get; } = [];

    // Auth fields
    private static readonly Regex UsernameRx = new(@"^[a-zA-Z0-9_.-]{3,32}$", RegexOptions.Compiled);
    private static readonly Regex EmailRx = new(@"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$", RegexOptions.Compiled);
    private static readonly Regex PhoneTailRx = new(@"^[0-9]{9}$", RegexOptions.Compiled);

    private string _authUsername = "";
    private string _authEmail = "";
    private string _authPhoneTail = "";
    private string _authPassword = "";
    private string _authConfirmPassword = "";
    private string _authError = "";
    private string _loggedInUser = "کاربر مهمان";
    private bool _isAuthenticated;
    private bool _authTouched;

#if DEBUG
    public bool IsDevMode => true;
#else
    public bool IsDevMode => false;
#endif

    // Hardware
    public HardwareProfile Hardware { get; }
    public string PrimaryGpuName { get; }
    public string PrimaryGpuVram { get; }
    public string CpuDisplay { get; }
    private string _cpuTierBadge = "SSE2";
    public string CpuTierBadge { get => _cpuTierBadge; private set => SetProperty(ref _cpuTierBadge, value); }
    public string DetectedCpuTierLabel { get; }
    private string _prereqBadgeText = "همه پیش‌نیازها آماده";
    public string PrereqBadgeText { get => _prereqBadgeText; private set => SetProperty(ref _prereqBadgeText, value); }
    private string _prereqDetailText = "";
    public string PrereqDetailText { get => _prereqDetailText; private set => SetProperty(ref _prereqDetailText, value); }
    private bool _prereqsAllOk;
    public bool PrereqsAllOk { get => _prereqsAllOk; private set => SetProperty(ref _prereqsAllOk, value); }
    public string LauncherVersionText => $"v{LauncherUpdater.CurrentVersion}";

    // Game state & progress
    private string _primaryActionLabel = "دانلود و نصب بازی";
    private bool _isBusy;
    private bool _isBuildingCaches;
    private bool _isPausing;
    private bool _isPaused;
    private bool _hasResumableDownload;
    private bool _isGameInstalled;
    private bool _hasGameUpdate;
    private bool _hasMandatoryGameUpdate;
    private string _gameUpdateNotice = "";

    // Release Notes Modal (for both Game and Launcher updates before installing)
    private bool _isReleaseNotesModalOpen;
    private bool _releaseNotesForLauncher;
    private string _releaseNotesModalTitle = "";
    private string _releaseNotesModalVersion = "";
    private bool _releaseNotesModalIsMandatory;
    private bool _releaseNotesModalNeedsCache;
    public ObservableCollection<string> ReleaseNotesModalItems { get; } = [];
    private double _progressPercent;
    private string _progressSpeedText = "";
    private string _progressEtaText = "";
    private string _progressBytesText = "";
    private string _progressDetailText = "";
    private string _heroImagePath = DefaultHeroPackUri;
    private string _installedVersionText = "نصب نشده";
    private string _latestVersionText = "نامشخص";

    // Install Location & Disk Space Modal
    private bool _isInstallModalOpen;
    private string _installModalPath = "";
    private bool _installModalBuildCache = true;
    private string _installModalDriveLabel = "";
    private string _installModalDownloadSize = "";
    private string _installModalRequiredSpace = "";
    private string _installModalFreeSpace = "";
    private double _installModalSpacePercent;
    private bool _installModalHasEnoughSpace = true;
    private string _installModalMessage = "";

    // AV Alert Modal
    private bool _isAvAlertOpen;
    private string _avAlertDetails = "";

    // GPU / Vulkan Driver Alert Modal
    private bool _isGpuDriverAlertOpen;
    private string _gpuDriverAlertTitle = "⚠ درایور کارت گرافیک قدیمی یا ناسازگار است";
    private string _gpuDriverAlertDetails = "";
    private string? _nativeFallbackGameDir;

    // Game Settings Modal (opened directly from Home action bar)
    private bool _isGameSettingsModalOpen;

    // Content (About, Gallery, Compare, Changelog)
    private string _gameTitle = "Stronghold Legends: Definitive Remaster";
    private string _gameSubtitle = "نسخه بازسازی‌شده با فارسی‌سازی کامل، سایه‌های 4K و مالتی‌پلیر بهینه";
    private string _gameDescription = "نسخه بازسازی‌شده Stronghold Legends با تکسچرهای باکیفیت، نورپردازی مدرن ACES v2، سایه‌های ۴۰۹۶، پشتیبانی کامل از زبان فارسی با فونت Vazirmatn، هوش مصنوعی ۵ سطحی و نت‌کد بهینه Direct-UDP.";
    public ObservableCollection<FeatureItem> Features { get; } = [];
    public ObservableCollection<string> MinRequirements { get; } = [];
    public ObservableCollection<string> RecRequirements { get; } = [];
    public ObservableCollection<ChangelogEntry> Changelog { get; } = [];
    public ObservableCollection<GalleryVm> Gallery { get; } = [];
    public ObservableCollection<CompareVm> Comparisons { get; } = [];

    private CompareVm? _selectedComparison;
    private bool _isCompareFullscreen;
    private GalleryVm? _selectedGalleryItem;
    private int _lightboxIndex = -1;
    private bool _isLightboxOpen;
    private GalleryVm? _lightboxItem;

    // Tickets
    public event Action? ScrollChatToBottomRequested;
    public ObservableCollection<TicketSummaryVm> Tickets { get; } = [];
    public string[] TicketCategories { get; } = ["باگ / کرش", "آپدیت و دانلود", "مالتی‌پلیر", "ترجمه فارسی", "پیشنهاد", "سایر"];
    public bool NoTickets => Tickets.Count == 0;
    private bool _isTicketsLoading;
    private bool _isTicketDetailLoading;
    private bool _isTicketSending;
    private bool _isNewTicketMode = true;
    private TicketDetailVm? _selectedTicket;
    private string _newTicketTitle = "";
    private string _newTicketCategory = "باگ / کرش";
    private string _newTicketBody = "";
    private string _newTicketAttachment = "";
    private bool _attachSystemLog = true;
    private string _replyBody = "";
    private string _ticketFeedback = "";
    private bool _ticketFeedbackIsError;

    // Settings bound to UI
    public LauncherSettings Settings { get; }
    private string _settingServerUrl;
    private bool _settingUseLocalServer;
    private string _settingLocalServerUrl;
    private bool _settingOfflineMode;
    private string _settingInstallDir;
    private int _settingConcurrency;
    private int _settingBandwidthMbps;
    private int _settingCpuTierIndex;
    private bool _settingAutoCache;
    private bool _settingRequireSig;
    private string _settingPublicKey;
    private bool _settingPersianLang = true;
    private bool _settingDxvkHud;
    private string _settingDifficulty = "Normal";
    private string _settingMpMode = "direct";
    private string _settingPeerIp = "";
    private int _settingPort = 27055;
    private bool _settingUseCustomRelayOverride;
    private string _settingRelayServer = "";
    private string _settingRelayProto = "auto";
    private int _settingRelayTcpPort = 0;
    private string _settingRelayRoom = "";
    private string _settingRelayKey = "";
    private string _settingsSavedToast = "";
    private bool _isSendingDiagnostics;
    private bool _isDiagModalOpen;
    private string _diagModalTitle = "";
    private string _diagModalStatusText = "";
    private string _diagModalDetailText = "";
    private string _diagModalOutcome = "idle";
    private string _diagModalReceiptText = "";
    private string _diagModalSizeText = "";
    private string _diagModalZipPath = "";
    public bool IsSendingDiagnostics
    {
        get => _isSendingDiagnostics;
        set
        {
            if (SetProperty(ref _isSendingDiagnostics, value))
            {
                OnPropertyChanged(nameof(DiagSidebarSubtitle));
                OnPropertyChanged(nameof(IsDiagModalSending));
                OnPropertyChanged(nameof(CanCloseDiagModal));
                SendDiagnosticsCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public bool IsDiagModalOpen { get => _isDiagModalOpen; set => SetProperty(ref _isDiagModalOpen, value); }
    public string DiagModalTitle { get => _diagModalTitle; set => SetProperty(ref _diagModalTitle, value); }
    public string DiagModalStatusText { get => _diagModalStatusText; set => SetProperty(ref _diagModalStatusText, value); }
    public string DiagModalDetailText { get => _diagModalDetailText; set => SetProperty(ref _diagModalDetailText, value); }
    public string DiagModalOutcome
    {
        get => _diagModalOutcome;
        set
        {
            if (SetProperty(ref _diagModalOutcome, value))
            {
                OnPropertyChanged(nameof(IsDiagModalSending));
                OnPropertyChanged(nameof(CanRetryDiagModal));
                OnPropertyChanged(nameof(CanCloseDiagModal));
            }
        }
    }
    public string DiagModalReceiptText { get => _diagModalReceiptText; set => SetProperty(ref _diagModalReceiptText, value); }
    public string DiagModalSizeText { get => _diagModalSizeText; set => SetProperty(ref _diagModalSizeText, value); }
    public string DiagModalZipPath
    {
        get => _diagModalZipPath;
        set { if (SetProperty(ref _diagModalZipPath, value)) OnPropertyChanged(nameof(HasDiagModalZipPath)); }
    }
    public bool HasDiagModalZipPath => !string.IsNullOrWhiteSpace(_diagModalZipPath);
    public bool IsDiagModalSending => _isSendingDiagnostics || _diagModalOutcome == "sending";
    public bool CanRetryDiagModal => !_isSendingDiagnostics && _diagModalOutcome is "failed" or "partial";
    public bool CanCloseDiagModal => !_isSendingDiagnostics;
    public string DiagSidebarSubtitle => _isSendingDiagnostics ? "در حال فشرده‌سازی و ارسال..." : "بنچمارک، لاگ و تنظیمات";
    public string[] Difficulties { get; } = ["Easy", "Normal", "Hard", "Brutal", "Nightmare"];
    public string[] MpModes { get; } = ["direct", "steam_boost", "off"];
    public string[] RelayProtos { get; } = ["auto", "udp", "tcp"];

    // Commands
    public AsyncRelayCommand PrimaryActionCommand { get; }
    public AsyncRelayCommand PlayWithoutUpdateCommand { get; }
    public RelayCommand PauseDownloadCommand { get; }
    public AsyncRelayCommand VerifyRepairCommand { get; }
    public AsyncRelayCommand RebuildCachesCommand { get; }
    public RelayCommand OpenDirectXDownloadCommand { get; }
    public AsyncRelayCommand SendDiagnosticsCommand { get; }
    public RelayCommand CloseDiagModalCommand { get; }
    public RelayCommand OpenDiagZipFolderCommand { get; }
    public AsyncRelayCommand ApplyLauncherUpdateCommand { get; }
    public RelayCommand DismissLauncherBannerCommand { get; }
    public RelayCommand ShowLauncherReleaseNotesCommand { get; }
    public RelayCommand ShowGameReleaseNotesCommand { get; }
    public RelayCommand CloseReleaseNotesModalCommand { get; }
    public AsyncRelayCommand InstallFromReleaseNotesCommand { get; }
    public RelayCommand ExitAppCommand { get; }
    public RelayCommand DismissAvAlertCommand { get; }
    public RelayCommand DismissGpuDriverAlertCommand { get; }
    public RelayCommand RecheckGpuDriverCommand { get; }
    public AsyncRelayCommand LaunchNativeD3d9Command { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand OpenGameSettingsModalCommand { get; }
    public RelayCommand CloseGameSettingsModalCommand { get; }
    public RelayCommand SaveGameSettingsModalCommand { get; }
    public RelayCommand BrowseInstallDirCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand ToggleAuthModeCommand { get; }
    public RelayCommand SkipAuthOfflineCommand { get; }
    public RelayCommand OpenAuthCommand { get; }
    public AsyncRelayCommand LogoutCommand { get; }
    public RelayCommand OpenLightboxCommand { get; }
    public RelayCommand CloseLightboxCommand { get; }
    public RelayCommand LightboxPrevCommand { get; }
    public RelayCommand LightboxNextCommand { get; }
    public RelayCommand SelectGalleryCommand { get; }
    public RelayCommand PrevGalleryCommand { get; }
    public RelayCommand NextGalleryCommand { get; }
    public RelayCommand SelectComparisonCommand { get; }
    public RelayCommand PrevComparisonCommand { get; }
    public RelayCommand NextComparisonCommand { get; }
    public RelayCommand OpenCompareFullscreenCommand { get; }
    public RelayCommand CloseCompareFullscreenCommand { get; }
    public AsyncRelayCommand LoadTicketsCommand { get; }
    public AsyncRelayCommand SubmitTicketCommand { get; }
    public AsyncRelayCommand SendReplyCommand { get; }
    public RelayCommand PickAttachmentCommand { get; }
    public RelayCommand ClearAttachmentCommand { get; }
    public RelayCommand NewTicketModeCommand { get; }
    public AsyncRelayCommand SelectTicketCommand { get; }

    // Install Modal commands
    public RelayCommand BrowseInstallModalDirCommand { get; }
    public RelayCommand CancelInstallModalCommand { get; }
    public AsyncRelayCommand ConfirmInstallModalCommand { get; }

    // Replay Browser commands & state
    private bool _isReplaysModalOpen;
    private int _replayTabIndex;
    private bool _isServerReplaysLoading;
    private bool _recordLocalForTest;
    private string _replayStatusText = "";
    public ObservableCollection<LocalReplayInfo> LocalReplays { get; } = [];
    public ObservableCollection<ServerReplayVm> ServerReplays { get; } = [];
    public bool IsReplaysModalOpen { get => _isReplaysModalOpen; set => SetProperty(ref _isReplaysModalOpen, value); }
    public int ReplayTabIndex
    {
        get => _replayTabIndex;
        set
        {
            if (SetProperty(ref _replayTabIndex, value))
            {
                OnPropertyChanged(nameof(ShowLocalReplaysTab));
                OnPropertyChanged(nameof(ShowServerReplaysTab));
            }
        }
    }
    public bool ShowLocalReplaysTab => _replayTabIndex == 0;
    public bool ShowServerReplaysTab => _replayTabIndex == 1;
    public bool IsServerReplaysLoading { get => _isServerReplaysLoading; set => SetProperty(ref _isServerReplaysLoading, value); }
    public string ReplayStatusText { get => _replayStatusText; set => SetProperty(ref _replayStatusText, value); }
    public bool IsAdmin => string.Equals(_session?.Role, "admin", StringComparison.OrdinalIgnoreCase);
    public string ServerReplaysHeader => IsAdmin ? "مسابقات سرور (همه — پنل مدیر):" : "مسابقات منتشرشده:";
    public string EmptyLocalReplaysText => IsAdmin
        ? "هنوز بازپخش محلی ذخیره نشده است. گزینه «ضبط تستی» را بزنید یا در بازی Ctrl+Shift+R را فشار دهید."
        : "هنوز فایل بازپخشی روی سیستم شما ذخیره نشده است.";
    public bool HasLocalReplays => LocalReplays.Count > 0;
    public bool NoLocalReplays => LocalReplays.Count == 0;
    public bool HasServerReplays => ServerReplays.Count > 0;
    public bool NoServerReplays => !IsServerReplaysLoading && ServerReplays.Count == 0;
    public bool RecordLocalForTest
    {
        get => IsAdmin && _recordLocalForTest;
        set
        {
            if (!IsAdmin) return;
            if (SetProperty(ref _recordLocalForTest, value))
            {
                Settings.RecordLocalForTest = value;
                try { _settingsStore.Save(Settings); } catch { }
                SyncReplayRuntimeConfig();
                ReplayStatusText = value
                    ? "ضبط تستی فعال شد: بازی بعدی روی همین سیستم (Host) ضبط می‌شود."
                    : "ضبط تستی خاموش شد (فقط قوانین سرور یا Ctrl+Shift+R اعمال می‌شود).";
            }
        }
    }
    public RelayCommand OpenReplaysModalCommand { get; }
    public RelayCommand CloseReplaysModalCommand { get; }
    public AsyncRelayCommand RefreshReplaysCommand { get; }
    public RelayCommand PickReplayFileCommand { get; }
    public RelayCommand OpenReplaysFolderCommand { get; }
    public AsyncRelayCommand PlayLocalReplayCommand { get; }
    public RelayCommand DeleteLocalReplayCommand { get; }
    public AsyncRelayCommand DownloadAndPlayReplayCommand { get; }

    public MainViewModel(bool skipOnlineInit = false)
    {
        Settings = _settingsStore.Load();
        // Apply the persisted offline switch before any API call can be made so the whole
        // launcher runs with zero server communication.
        OfflineMode.Enabled = Settings.OfflineMode;
        _session = _sessionStore.Load();
        _isAuthenticated = _session != null;
        if (_session != null) _loggedInUser = _session.Username;
        _isAuthOverlayOpen = !skipOnlineInit && _session == null && !OfflineMode.Enabled;

        _api = new ApiClient(Settings, _session?.Token);
        _downloader = new DownloadEngine(_api);
        _launcherUpdater = new LauncherUpdater(_api);

        Hardware = _hwService.Detect();
        TelemetryService.Instance.Configure(
            _api,
            getUsername: () => _session?.Username,
            getGameVersion: () => string.IsNullOrWhiteSpace(Settings.InstalledGameVersion) ? (_isGameInstalled ? "installed_unknown" : "not_installed") : Settings.InstalledGameVersion,
            getSystemInfo: () => _hwService.BuildDiagnosticReport(Hardware, string.Empty, Settings.InstalledGameVersion, LauncherUpdater.CurrentVersion),
            shouldPauseUploads: GameCrashMonitorService.IsGameRunning);
        var primaryGpu = GraphicsPresetService.SelectBestGpu(Hardware);
        PrimaryGpuName = primaryGpu?.Name ?? "نامشخص";
        PrimaryGpuVram = primaryGpu != null ? $"{primaryGpu.VramDisplay} VRAM" : "نامشخص";
        CpuDisplay = Hardware.CpuName;
        DetectedCpuTierLabel = Hardware.DetectedBestCpuTier switch
        {
            CpuTier.Avx512 => "AVX-512",
            CpuTier.Avx2 => "AVX2",
            _ => "SSE2"
        };
        var effTier = _hwService.ResolveEffectiveTier(Settings.SelectedCpuTier, Hardware);
        _cpuTierBadge = effTier switch
        {
            CpuTier.Avx512 => "AVX-512",
            CpuTier.Avx2 => "AVX2",
            _ => "SSE2"
        };
        UpdatePrereqDisplay();
        _gameCrashMonitor.NativeRendererFallbackSuggested += OnNativeRendererFallbackSuggested;
        _gameCrashMonitor.SafeModeFallbackSuggested += OnSafeModeFallbackSuggested;

        // Populate settings bindings
        _settingServerUrl = Settings.ServerBaseUrl;
        _settingUseLocalServer = Settings.UseLocalServerInDebug;
        _settingLocalServerUrl = string.IsNullOrWhiteSpace(Settings.LocalServerBaseUrl) ? "http://localhost:10507" : Settings.LocalServerBaseUrl;
        _settingOfflineMode = Settings.OfflineMode;
        _settingInstallDir = Settings.GameInstallDir;
        _installModalPath = Settings.GameInstallDir;
        _installModalBuildCache = Settings.AutoBuildCachesAfterUpdate;
        _settingConcurrency = Settings.MaxConcurrentDownloads;
        _settingBandwidthMbps = (int)(Settings.BandwidthLimitBytesPerSec / (1024 * 1024));
        _settingCpuTierIndex = (int)Settings.SelectedCpuTier;
        _settingAutoCache = Settings.AutoBuildCachesAfterUpdate;
        _settingRequireSig = Settings.RequireManifestSignature;
        _settingPublicKey = Settings.ManifestPublicKeyBase64;

        Tickets.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(NoTickets));
            OnPropertyChanged(nameof(ShowEmptyTickets));
            OnPropertyChanged(nameof(ShowTicketListContent));
            OnPropertyChanged(nameof(TicketsCountText));
        };
        SeedDefaultAboutContent();
        InitializeGraphicsSubsystem();
        InitializeAnnouncementsSubsystem(skipOnlineInit);
        InitializeLiveSyncSubsystem(skipOnlineInit);
        LoadGameConfigIntoUi();
        RefreshLocalGameState();

        // Proactively exclude the dedicated launcher folder and already-installed game folder
        // from Windows Defender at startup so real-time scanning doesn't stall updates or gameplay.
        var startupExclusions = new List<string>(2);
        var launcherDir = AppContext.BaseDirectory;
        if (DefenderExclusionService.IsSafeDedicatedExclusionDir(launcherDir))
            startupExclusions.Add(launcherDir);
        else
            TelemetryService.Instance.LogLocalOnly("info", "launcher", "defender_exclusion_skipped",
                $"Skipped Defender exclusion for non-dedicated launcher dir '{launcherDir}'");
        if (Directory.Exists(Settings.GameInstallDir))
            startupExclusions.Add(Settings.GameInstallDir);
        if (startupExclusions.Count > 0)
            _ = DefenderExclusionService.TryAddExclusionsAsync(startupExclusions.ToArray());

        // Wire commands
        PrimaryActionCommand = new AsyncRelayCommand(OnPrimaryActionAsync);
        PlayWithoutUpdateCommand = new AsyncRelayCommand(async () => { await LaunchGameAsync(); }, () => !_isBusy && _isGameInstalled && !_hasMandatoryGameUpdate && !Settings.NeedsGameVerify && !ShowMandatoryLauncherModal);
        PauseDownloadCommand = new RelayCommand(PauseDownload, () => _isBusy);
        VerifyRepairCommand = new AsyncRelayCommand(VerifyAndRepairAsync, () => !_isBusy);
        RebuildCachesCommand = new AsyncRelayCommand(RebuildCachesAsync, () => !_isBusy && _isGameInstalled);
        OpenDirectXDownloadCommand = new RelayCommand(OpenDirectXDownload);
        SendDiagnosticsCommand = new AsyncRelayCommand(SendDiagnosticsAsync, () => !_isSendingDiagnostics);
        CloseDiagModalCommand = new RelayCommand(() => { if (!_isSendingDiagnostics) IsDiagModalOpen = false; }, () => !_isSendingDiagnostics);
        OpenDiagZipFolderCommand = new RelayCommand(OpenDiagZipFolder);
        ApplyLauncherUpdateCommand = new AsyncRelayCommand(ApplyLauncherUpdateAsync, () => !_isApplyingLauncherUpdate);
        DismissLauncherBannerCommand = new RelayCommand(() => { _launcherBannerDismissed = true; OnPropertyChanged(nameof(ShowOptionalLauncherBanner)); }, () => !_isApplyingLauncherUpdate);
        ShowLauncherReleaseNotesCommand = new RelayCommand(OpenLauncherReleaseNotes);
        ShowGameReleaseNotesCommand = new RelayCommand(OpenGameReleaseNotes);
        CloseReleaseNotesModalCommand = new RelayCommand(() => IsReleaseNotesModalOpen = false);
        InstallFromReleaseNotesCommand = new AsyncRelayCommand(InstallFromReleaseNotesAsync);
        ExitAppCommand = new RelayCommand(() => Application.Current.Shutdown());
        DismissAvAlertCommand = new RelayCommand(() => IsAvAlertOpen = false);
        DismissGpuDriverAlertCommand = new RelayCommand(() => IsGpuDriverAlertOpen = false);
        RecheckGpuDriverCommand = new RelayCommand(RecheckGpuAndVulkan);
        LaunchNativeD3d9Command = new AsyncRelayCommand(async () =>
        {
            IsGpuDriverAlertOpen = false;
            await LaunchGameAsync();
        });
        RefreshCommand = new AsyncRelayCommand(InitializeOnlineAsync);
        OpenGameSettingsModalCommand = new RelayCommand(OpenGameSettingsModal);
        CloseGameSettingsModalCommand = new RelayCommand(() => IsGameSettingsModalOpen = false);
        SaveGameSettingsModalCommand = new RelayCommand(SaveGameSettingsModal);
        BrowseInstallDirCommand = new RelayCommand(BrowseInstallDir);
        SaveSettingsCommand = new RelayCommand(SaveSettings);
        ToggleAuthModeCommand = new RelayCommand(() => { IsRegisterMode = !IsRegisterMode; AuthError = ""; });
        SkipAuthOfflineCommand = new RelayCommand(() => IsAuthOverlayOpen = false);
        OpenAuthCommand = new RelayCommand(() => { AuthError = ""; IsAuthOverlayOpen = true; });
        LogoutCommand = new AsyncRelayCommand(LogoutAsync);
        OpenLightboxCommand = new RelayCommand(o => OpenLightbox((o as GalleryVm) ?? SelectedGalleryItem));
        CloseLightboxCommand = new RelayCommand(() => IsLightboxOpen = false);
        LightboxPrevCommand = new RelayCommand(() => StepLightbox(-1));
        LightboxNextCommand = new RelayCommand(() => StepLightbox(1));
        SelectGalleryCommand = new RelayCommand(o => { if (o is GalleryVm g) SelectedGalleryItem = g; });
        PrevGalleryCommand = new RelayCommand(() => StepGallery(-1));
        NextGalleryCommand = new RelayCommand(() => StepGallery(1));
        SelectComparisonCommand = new RelayCommand(o => { if (o is CompareVm c) SelectedComparison = c; });
        PrevComparisonCommand = new RelayCommand(() => StepComparison(-1));
        NextComparisonCommand = new RelayCommand(() => StepComparison(1));
        OpenCompareFullscreenCommand = new RelayCommand(() => { if (SelectedComparison != null) IsCompareFullscreen = true; });
        CloseCompareFullscreenCommand = new RelayCommand(() => IsCompareFullscreen = false);
        LoadTicketsCommand = new AsyncRelayCommand(LoadTicketsAsync, () => !_isTicketsLoading);
        SubmitTicketCommand = new AsyncRelayCommand(SubmitTicketAsync, () => !_isTicketSending);
        SendReplyCommand = new AsyncRelayCommand(SendReplyAsync, () => !_isTicketSending);
        PickAttachmentCommand = new RelayCommand(PickAttachment);
        ClearAttachmentCommand = new RelayCommand(() => NewTicketAttachment = "");
        NewTicketModeCommand = new RelayCommand(OpenNewTicketMode);
        SelectTicketCommand = new AsyncRelayCommand(async o =>
        {
            if (o is TicketSummaryVm s) await OpenTicketAsync(s.Id);
        });

        BrowseInstallModalDirCommand = new RelayCommand(BrowseInstallModalDir);
        CancelInstallModalCommand = new RelayCommand(() => IsInstallModalOpen = false);
        ConfirmInstallModalCommand = new AsyncRelayCommand(ConfirmInstallModalAsync);

        _recordLocalForTest = Settings.RecordLocalForTest;
        OpenReplaysModalCommand = new RelayCommand(OpenReplaysModal);
        CloseReplaysModalCommand = new RelayCommand(() => IsReplaysModalOpen = false);
        RefreshReplaysCommand = new AsyncRelayCommand(RefreshReplaysAsync);
        PickReplayFileCommand = new RelayCommand(PickAndPlayReplayFile);
        OpenReplaysFolderCommand = new RelayCommand(OpenReplaysFolder);
        PlayLocalReplayCommand = new AsyncRelayCommand(async o =>
        {
            if (o is LocalReplayInfo info) await LaunchReplayAsync(info.FullPath);
        });
        DeleteLocalReplayCommand = new RelayCommand(o =>
        {
            if (o is LocalReplayInfo info) DeleteLocalReplay(info);
        });
        DownloadAndPlayReplayCommand = new AsyncRelayCommand(async o =>
        {
            if (o is ServerReplayVm vm) await DownloadAndPlayServerReplayAsync(vm);
        });
        LocalReplays.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasLocalReplays));
            OnPropertyChanged(nameof(NoLocalReplays));
        };
        ServerReplays.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasServerReplays));
            OnPropertyChanged(nameof(NoServerReplays));
        };

        UpdateInstallDiskSpace();

        if (!skipOnlineInit)
        {
            _ = _gameCrashMonitor.ScanUnreportedGameCrashesAsync(Settings.GameInstallDir, Settings.InstalledGameVersion);
            _ = InitializeOnlineAsync();
        }
        else
            StatusMessage = "آماده دانلود نسخه بازسازی‌شده بازی.";
    }

    private void SeedDefaultAboutContent()
    {
        if (Features.Count == 0)
        {
            Features.Add(new FeatureItem { Title = "بازسازی گرافیکی و سایه‌های مدرن", Detail = "نورپردازی ACES v2، سایه‌های HW-PCF با رزولوشن 4096×4096 و درختان طبیعی ضدسوسو (ATOC)." });
            Features.Add(new FeatureItem { Title = "فارسی‌سازی کامل با RTL واقعی", Detail = "رندر متن با DirectWrite و فونت Vazirmatn، ترجمه منوها، راهنما و بریفینگ‌ها با سوییچ زنده." });
            Features.Add(new FeatureItem { Title = "هوش مصنوعی ۵ سطحی و سقف نیروی بالاتر", Detail = "سطوح Easy تا Nightmare، دکمه‌های تنظیمات لابی و همگام‌سازی خودکار مالتی‌پلیر." });
            Features.Add(new FeatureItem { Title = "نت‌کد بهینه Direct-UDP / LAN", Detail = "پشتیبانی از UPnP/STUN، فشرده‌سازی LZ4، تصحیح خطای FEC و ذخیره خودکار همگام." });
        }
        if (MinRequirements.Count == 0)
        {
            MinRequirements.Add("سیستم‌عامل: ویندوز ۷ سرویس‌پک ۱ / ۱۰ / ۱۱ (۶۴ بیتی)");
            MinRequirements.Add("پردازنده: پشتیبانی از SSE2");
            MinRequirements.Add("رم: ۴ گیگابایت | گرافیک: DirectX 9 / Vulkan");
            MinRequirements.Add("فضای خالی: ۱۵ گیگابایت");
        }
        if (RecRequirements.Count == 0)
        {
            RecRequirements.Add("سیستم‌عامل: ویندوز ۱۰ / ۱۱ (۶۴ بیتی)");
            RecRequirements.Add("پردازنده: پشتیبانی از AVX2 یا AVX-512");
            RecRequirements.Add("رم: ۸ گیگابایت | گرافیک: ۴ GB VRAM با Vulkan 1.3");
            RecRequirements.Add("ذخیره‌سازی: SSD");
        }
        if (Changelog.Count == 0)
        {
            Changelog.Add(new ChangelogEntry
            {
                Version = "1.0.0",
                Date = "2026-12-22",
                Notes = ["انتشار اولیه پکیج Definitive Remaster", "کش آفلاین قابل‌حمل شیدر و رابط کاربری", "فارسی‌سازی کامل و لانچر اختصاصی"]
            });
        }
    }

    // --- Properties ---
    public int SelectedTabIndex { get => _selectedTabIndex; set { if (SetProperty(ref _selectedTabIndex, value) && value == 3 && _session != null) _ = LoadTicketsAsync(); } }
    public bool IsAuthOverlayOpen { get => _isAuthOverlayOpen; set => SetProperty(ref _isAuthOverlayOpen, value); }
    public bool IsLoginMode { get => !_isRegisterMode; set { if (value == _isRegisterMode) IsRegisterMode = !value; } }
    public bool IsRegisterMode
    {
        get => _isRegisterMode;
        set
        {
            if (SetProperty(ref _isRegisterMode, value))
            {
                _authTouched = false;
                AuthError = "";
                OnPropertyChanged(nameof(IsLoginMode));
                OnPropertyChanged(nameof(AuthActionLabel));
                OnPropertyChanged(nameof(UsernameFieldLabel));
                OnPropertyChanged(nameof(ShowUsernameValidBadge));
                OnPropertyChanged(nameof(ShowPasswordValidBadge));
                OnPropertyChanged(nameof(UsernameHint));
                OnPropertyChanged(nameof(EmailHint));
                OnPropertyChanged(nameof(PhoneHint));
                OnPropertyChanged(nameof(PasswordHint));
                OnPropertyChanged(nameof(ConfirmPasswordHint));
                NotifyAuthValidation();
            }
        }
    }
    public string AuthActionLabel => IsRegisterMode ? "ساخت حساب و ورود" : "ورود به حساب";
    public string AuthUsername { get => _authUsername; set { if (SetProperty(ref _authUsername, value)) NotifyAuthValidation(); } }
    public string AuthEmail { get => _authEmail; set { if (SetProperty(ref _authEmail, value)) NotifyAuthValidation(); } }
    public string AuthPhoneTail
    {
        get => _authPhoneTail;
        set
        {
            var digits = new string((value ?? "").Where(char.IsDigit).Take(9).ToArray());
            if (SetProperty(ref _authPhoneTail, digits)) NotifyAuthValidation();
        }
    }
    public string AuthPassword { get => _authPassword; set { if (SetProperty(ref _authPassword, value)) NotifyAuthValidation(); } }
    public string AuthConfirmPassword { get => _authConfirmPassword; set { if (SetProperty(ref _authConfirmPassword, value)) NotifyAuthValidation(); } }
    public string AuthError { get => _authError; set => SetProperty(ref _authError, value); }

    public bool IsUsernameValid => IsRegisterMode ? UsernameRx.IsMatch(AuthUsername.Trim()) : !string.IsNullOrWhiteSpace(AuthUsername);
    public bool IsEmailValid => EmailRx.IsMatch(AuthEmail.Trim());
    public bool IsPhoneValid => PhoneTailRx.IsMatch(AuthPhoneTail);
    public bool IsPasswordValid => IsRegisterMode ? AuthPassword.Length >= 8 : AuthPassword.Length >= 1;
    public bool IsConfirmPasswordValid => !string.IsNullOrEmpty(AuthConfirmPassword) && AuthConfirmPassword == AuthPassword;
    public int PasswordStrengthScore => ComputePasswordStrength(AuthPassword);
    public double PasswordStrengthPercent => PasswordStrengthScore * 25.0;
    public string PasswordStrengthLabel => PasswordStrengthScore switch
    {
        0 => "",
        1 => "ضعیف",
        2 => "متوسط",
        3 => "قوی",
        _ => "بسیار قوی"
    };

    public string UsernameFieldLabel => IsRegisterMode ? "نام کاربری" : "نام کاربری، ایمیل یا موبایل";
    public bool ShowUsernameValidBadge => IsRegisterMode && IsUsernameValid;
    public bool ShowPasswordValidBadge => IsRegisterMode && IsPasswordValid;
    public bool ShowUsernameError => (_authTouched || AuthUsername.Length > 0) && !IsUsernameValid;
    public bool ShowEmailError => IsRegisterMode && (_authTouched || AuthEmail.Length > 0) && !IsEmailValid;
    public bool ShowPhoneError => IsRegisterMode && (_authTouched || AuthPhoneTail.Length > 0) && !IsPhoneValid;
    public bool ShowPasswordError => IsRegisterMode && (_authTouched || AuthPassword.Length > 0) && !IsPasswordValid;
    public bool ShowConfirmError => IsRegisterMode && (_authTouched || AuthConfirmPassword.Length > 0) && !IsConfirmPasswordValid;

    public string UsernameHint => IsRegisterMode ? "۳ تا ۳۲ کاراکتر انگلیسی، عدد یا . _ -" : "نام کاربری، ایمیل یا شماره موبایل";
    public string EmailHint => "ایمیل معتبر وارد کنید (مثال: name@example.com)";
    public string PhoneHint => "دقیقاً ۹ رقم بعد از 09 وارد کنید";
    public string PasswordHint => "رمز عبور باید حداقل ۸ کاراکتر باشد";
    public string ConfirmPasswordHint => "رمز عبور و تکرار آن یکسان نیستند";
    public bool CanSubmitAuth => !IsRegisterMode || (IsUsernameValid && IsEmailValid && IsPhoneValid && IsPasswordValid && IsConfirmPasswordValid);

    private void NotifyAuthValidation()
    {
        OnPropertyChanged(nameof(IsUsernameValid));
        OnPropertyChanged(nameof(ShowUsernameValidBadge));
        OnPropertyChanged(nameof(ShowPasswordValidBadge));
        OnPropertyChanged(nameof(IsEmailValid));
        OnPropertyChanged(nameof(IsPhoneValid));
        OnPropertyChanged(nameof(IsPasswordValid));
        OnPropertyChanged(nameof(IsConfirmPasswordValid));
        OnPropertyChanged(nameof(PasswordStrengthScore));
        OnPropertyChanged(nameof(PasswordStrengthPercent));
        OnPropertyChanged(nameof(PasswordStrengthLabel));
        OnPropertyChanged(nameof(ShowUsernameError));
        OnPropertyChanged(nameof(ShowEmailError));
        OnPropertyChanged(nameof(ShowPhoneError));
        OnPropertyChanged(nameof(ShowPasswordError));
        OnPropertyChanged(nameof(ShowConfirmError));
        OnPropertyChanged(nameof(CanSubmitAuth));
    }

    private static int ComputePasswordStrength(string p)
    {
        if (string.IsNullOrEmpty(p)) return 0;
        int score = 0;
        if (p.Length >= 8) score++;
        if (p.Length >= 12) score++;
        if (p.Any(char.IsDigit) && p.Any(char.IsLetter)) score++;
        if (p.Any(c => !char.IsLetterOrDigit(c))) score++;
        return Math.Clamp(score, 1, 4);
    }
    public string LoggedInUser { get => _loggedInUser; set => SetProperty(ref _loggedInUser, value); }
    public bool IsAuthenticated { get => _isAuthenticated; set { if (SetProperty(ref _isAuthenticated, value)) { OnPropertyChanged(nameof(UserStatusLabel)); OnPropertyChanged(nameof(IsGuest)); } } }
    public bool IsGuest => !IsAuthenticated;
    public string UserStatusLabel => IsAuthenticated ? "حساب فعال" : "حالت آفلاین";
    public bool IsServerOnline { get => _isServerOnline; set { if (SetProperty(ref _isServerOnline, value)) OnPropertyChanged(nameof(ServerStatusLabel)); } }
    public string ServerStatusLabel
    {
        get
        {
            var baseLabel = IsServerOnline ? "متصل" : "آفلاین";
#if DEBUG
            if (Settings.UseLocalServerInDebug)
                return $"{baseLabel} (لوکال)";
#endif
            return baseLabel;
        }
    }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public string BannerText { get => _bannerText; set => SetProperty(ref _bannerText, value); }
    public bool HasLauncherUpdate
    {
        get => _hasLauncherUpdate;
        set
        {
            if (SetProperty(ref _hasLauncherUpdate, value))
            {
                OnPropertyChanged(nameof(ShowOptionalLauncherBanner));
                OnPropertyChanged(nameof(ShowMandatoryLauncherModal));
            }
        }
    }
    public bool IsLauncherUpdateMandatory
    {
        get => _isLauncherUpdateMandatory;
        set
        {
            if (SetProperty(ref _isLauncherUpdateMandatory, value))
            {
                OnPropertyChanged(nameof(ShowOptionalLauncherBanner));
                OnPropertyChanged(nameof(ShowMandatoryLauncherModal));
            }
        }
    }
    public bool ShowOptionalLauncherBanner => HasLauncherUpdate && !IsLauncherUpdateMandatory && !_launcherBannerDismissed;
    public bool ShowMandatoryLauncherModal => HasLauncherUpdate && IsLauncherUpdateMandatory;
    public bool IsApplyingLauncherUpdate
    {
        get => _isApplyingLauncherUpdate;
        set
        {
            if (SetProperty(ref _isApplyingLauncherUpdate, value))
            {
                OnPropertyChanged(nameof(LauncherUpdateButtonLabel));
                ApplyLauncherUpdateCommand.RaiseCanExecuteChanged();
                DismissLauncherBannerCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public string LauncherUpdateButtonLabel => IsApplyingLauncherUpdate ? "در حال دانلود و نصب..." : "دانلود و نصب آپدیت";
    public string LauncherUpdateError { get => _launcherUpdateError; set => SetProperty(ref _launcherUpdateError, value); }
    public string LauncherUpdateVersion { get => _launcherUpdateVersion; set => SetProperty(ref _launcherUpdateVersion, value); }
    public string LauncherUpdateStageText { get => _launcherUpdateStageText; set => SetProperty(ref _launcherUpdateStageText, value); }
    public double LauncherUpdateProgressPercent
    {
        get => _launcherUpdateProgressPercent;
        set
        {
            if (SetProperty(ref _launcherUpdateProgressPercent, value))
                OnPropertyChanged(nameof(LauncherUpdatePercentText));
        }
    }
    public string LauncherUpdatePercentText => LauncherUpdateIsIndeterminate ? "" : $"{LauncherUpdateProgressPercent:0.0}%";
    public bool LauncherUpdateIsIndeterminate
    {
        get => _launcherUpdateIsIndeterminate;
        set
        {
            if (SetProperty(ref _launcherUpdateIsIndeterminate, value))
                OnPropertyChanged(nameof(LauncherUpdatePercentText));
        }
    }
    public string LauncherUpdateBytesText { get => _launcherUpdateBytesText; set => SetProperty(ref _launcherUpdateBytesText, value); }
    public string LauncherUpdateSpeedText { get => _launcherUpdateSpeedText; set => SetProperty(ref _launcherUpdateSpeedText, value); }
    public bool HasOptionalGameUpdate => _hasGameUpdate && !_hasMandatoryGameUpdate && !_isBusy && !_hasResumableDownload;
    public bool HasMandatoryGameUpdate
    {
        get => _hasMandatoryGameUpdate;
        set
        {
            if (SetProperty(ref _hasMandatoryGameUpdate, value))
            {
                OnPropertyChanged(nameof(HasOptionalGameUpdate));
                OnPropertyChanged(nameof(HasAnyGameUpdateNotice));
            }
        }
    }
    public bool HasAnyGameUpdateNotice => _hasGameUpdate && !_isBusy && !_hasResumableDownload;
    public string GameUpdateNotice { get => _gameUpdateNotice; set => SetProperty(ref _gameUpdateNotice, value); }
    public bool IsReleaseNotesModalOpen { get => _isReleaseNotesModalOpen; set => SetProperty(ref _isReleaseNotesModalOpen, value); }
    public string ReleaseNotesModalTitle { get => _releaseNotesModalTitle; set => SetProperty(ref _releaseNotesModalTitle, value); }
    public string ReleaseNotesModalVersion { get => _releaseNotesModalVersion; set => SetProperty(ref _releaseNotesModalVersion, value); }
    public bool ReleaseNotesModalIsMandatory
    {
        get => _releaseNotesModalIsMandatory;
        set
        {
            if (SetProperty(ref _releaseNotesModalIsMandatory, value))
                OnPropertyChanged(nameof(ReleaseNotesPolicyLabel));
        }
    }
    public string ReleaseNotesPolicyLabel => ReleaseNotesModalIsMandatory ? "اجباری" : "اختیاری";
    public bool ReleaseNotesModalNeedsCache { get => _releaseNotesModalNeedsCache; set => SetProperty(ref _releaseNotesModalNeedsCache, value); }
    public string ReleaseNotesInstallButtonLabel => _releaseNotesForLauncher ? "نصب آپدیت لانچر" : "دانلود و نصب آپدیت بازی";

    private void OpenLauncherReleaseNotes()
    {
        if (_pendingLauncherUpdate is null) return;
        _releaseNotesForLauncher = true;
        ReleaseNotesModalTitle = "تغییرات نسخه جدید لانچر";
        ReleaseNotesModalVersion = $"v{_pendingLauncherUpdate.LatestVersion}";
        ReleaseNotesModalIsMandatory = _pendingLauncherUpdate.IsMandatory;
        ReleaseNotesModalNeedsCache = false;
        ReleaseNotesModalItems.Clear();
        if (_pendingLauncherUpdate.ReleaseNotes.Count > 0)
            foreach (var n in _pendingLauncherUpdate.ReleaseNotes) ReleaseNotesModalItems.Add(n);
        else
            ReleaseNotesModalItems.Add("بهبود پایداری و رفع اشکالات جزئی.");
        OnPropertyChanged(nameof(ReleaseNotesInstallButtonLabel));
        IsReleaseNotesModalOpen = true;
    }

    private void OpenGameReleaseNotes()
    {
        if (_remoteManifest is null) return;
        _releaseNotesForLauncher = false;
        ReleaseNotesModalTitle = "تغییرات نسخه جدید بازی";
        ReleaseNotesModalVersion = $"v{_remoteManifest.Version}";
        ReleaseNotesModalIsMandatory = HasMandatoryGameUpdate;
        ReleaseNotesModalNeedsCache = _remoteManifest.RequiresCacheRebuild;
        ReleaseNotesModalItems.Clear();
        if (_remoteManifest.ReleaseNotes.Count > 0)
            foreach (var n in _remoteManifest.ReleaseNotes) ReleaseNotesModalItems.Add(n);
        else
            ReleaseNotesModalItems.Add("بهبود عملکرد و رفع اشکالات جزئی.");
        OnPropertyChanged(nameof(ReleaseNotesInstallButtonLabel));
        IsReleaseNotesModalOpen = true;
    }

    private async Task InstallFromReleaseNotesAsync()
    {
        IsReleaseNotesModalOpen = false;
        if (_releaseNotesForLauncher) await ApplyLauncherUpdateAsync();
        else await StartDownloadOrUpdateAsync(forceVerifyAll: false);
    }
    public string PrimaryActionLabel { get => _primaryActionLabel; set => SetProperty(ref _primaryActionLabel, value); }
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(ShowProgressBar));
                OnPropertyChanged(nameof(ShowPauseDownloadButton));
                OnPropertyChanged(nameof(CanPauseDownload));
            }
        }
    }
    public bool IsBuildingCaches
    {
        get => _isBuildingCaches;
        set
        {
            if (SetProperty(ref _isBuildingCaches, value))
            {
                OnPropertyChanged(nameof(ShowProgressBar));
                OnPropertyChanged(nameof(ShowPauseDownloadButton));
                OnPropertyChanged(nameof(CanPauseDownload));
            }
        }
    }
    public bool IsPausing
    {
        get => _isPausing;
        set
        {
            if (SetProperty(ref _isPausing, value))
            {
                OnPropertyChanged(nameof(CanPauseDownload));
                OnPropertyChanged(nameof(PauseButtonLabel));
            }
        }
    }
    public bool ShowPauseDownloadButton => IsBusy && !IsBuildingCaches;
    public bool CanPauseDownload => IsBusy && !IsBuildingCaches && !IsPausing;
    public string PauseButtonLabel => IsPausing ? "در حال توقف..." : "توقف دانلود";
    public bool IsPaused { get => _isPaused; set { if (SetProperty(ref _isPaused, value)) OnPropertyChanged(nameof(ShowProgressBar)); } }
    public bool ShowProgressBar => IsBusy || IsBuildingCaches || IsPaused || (_hasResumableDownload && ProgressPercent > 0);
    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            if (SetProperty(ref _progressPercent, value))
            {
                OnPropertyChanged(nameof(ProgressPercentText));
                OnPropertyChanged(nameof(ShowProgressBar));
            }
        }
    }
    public string ProgressPercentText => $"{ProgressPercent:0.0}%";
    public string ProgressBytesText { get => _progressBytesText; set => SetProperty(ref _progressBytesText, value); }
    public string ProgressSpeedText { get => _progressSpeedText; set => SetProperty(ref _progressSpeedText, value); }
    public string ProgressEtaText { get => _progressEtaText; set => SetProperty(ref _progressEtaText, value); }
    public string ProgressDetailText { get => _progressDetailText; set => SetProperty(ref _progressDetailText, value); }
    public string HeroImagePath { get => _heroImagePath; set => SetProperty(ref _heroImagePath, value); }
    public string InstalledVersionText { get => _installedVersionText; set => SetProperty(ref _installedVersionText, value); }
    public string LatestVersionText { get => _latestVersionText; set => SetProperty(ref _latestVersionText, value); }

    // Install Modal properties
    public bool IsInstallModalOpen { get => _isInstallModalOpen; set => SetProperty(ref _isInstallModalOpen, value); }
    public string InstallModalPath { get => _installModalPath; set { if (SetProperty(ref _installModalPath, value)) UpdateInstallDiskSpace(); } }
    public bool InstallModalBuildCache { get => _installModalBuildCache; set { if (SetProperty(ref _installModalBuildCache, value)) UpdateInstallDiskSpace(); } }
    public string InstallModalDriveLabel { get => _installModalDriveLabel; set => SetProperty(ref _installModalDriveLabel, value); }
    public string InstallModalDownloadSize { get => _installModalDownloadSize; set => SetProperty(ref _installModalDownloadSize, value); }
    public string InstallModalRequiredSpace { get => _installModalRequiredSpace; set => SetProperty(ref _installModalRequiredSpace, value); }
    public string InstallModalFreeSpace { get => _installModalFreeSpace; set => SetProperty(ref _installModalFreeSpace, value); }
    public double InstallModalSpacePercent { get => _installModalSpacePercent; set => SetProperty(ref _installModalSpacePercent, value); }
    public bool InstallModalHasEnoughSpace { get => _installModalHasEnoughSpace; set => SetProperty(ref _installModalHasEnoughSpace, value); }
    public string InstallModalMessage { get => _installModalMessage; set => SetProperty(ref _installModalMessage, value); }

    public bool IsAvAlertOpen { get => _isAvAlertOpen; set => SetProperty(ref _isAvAlertOpen, value); }
    public string AvAlertDetails { get => _avAlertDetails; set => SetProperty(ref _avAlertDetails, value); }
    public bool IsGpuDriverAlertOpen { get => _isGpuDriverAlertOpen; set => SetProperty(ref _isGpuDriverAlertOpen, value); }
    public string GpuDriverAlertTitle { get => _gpuDriverAlertTitle; set => SetProperty(ref _gpuDriverAlertTitle, value); }
    public string GpuDriverAlertDetails { get => _gpuDriverAlertDetails; set => SetProperty(ref _gpuDriverAlertDetails, value); }
    public bool IsGameInstalled => _isGameInstalled;
    public bool IsGameSettingsModalOpen { get => _isGameSettingsModalOpen; set => SetProperty(ref _isGameSettingsModalOpen, value); }
    public string GameTitle { get => _gameTitle; set => SetProperty(ref _gameTitle, value); }
    public string GameSubtitle { get => _gameSubtitle; set => SetProperty(ref _gameSubtitle, value); }
    public string GameDescription { get => _gameDescription; set => SetProperty(ref _gameDescription, value); }
    public CompareVm? SelectedComparison
    {
        get => _selectedComparison;
        set
        {
            if (SetProperty(ref _selectedComparison, value))
            {
                foreach (var c in Comparisons) c.IsSelected = ReferenceEquals(c, value);
                OnPropertyChanged(nameof(ComparisonCounterText));
            }
        }
    }
    public string ComparisonCounterText
    {
        get
        {
            if (Comparisons.Count == 0 || SelectedComparison == null) return "0 / 0";
            var idx = Comparisons.IndexOf(SelectedComparison);
            return $"{idx + 1} / {Comparisons.Count}";
        }
    }
    private void StepComparison(int delta)
    {
        if (Comparisons.Count == 0) return;
        var idx = SelectedComparison == null ? 0 : Comparisons.IndexOf(SelectedComparison);
        SelectedComparison = Comparisons[(idx + delta + Comparisons.Count) % Comparisons.Count];
    }
    public bool IsCompareFullscreen { get => _isCompareFullscreen; set => SetProperty(ref _isCompareFullscreen, value); }
    public GalleryVm? SelectedGalleryItem
    {
        get => _selectedGalleryItem;
        set
        {
            if (SetProperty(ref _selectedGalleryItem, value))
            {
                foreach (var g in Gallery) g.IsSelected = ReferenceEquals(g, value);
                OnPropertyChanged(nameof(GalleryCounterText));
            }
        }
    }
    public string GalleryCounterText
    {
        get
        {
            if (Gallery.Count == 0 || SelectedGalleryItem == null) return "0 / 0";
            var idx = Gallery.IndexOf(SelectedGalleryItem);
            return $"{idx + 1} / {Gallery.Count}";
        }
    }
    private void StepGallery(int delta)
    {
        if (Gallery.Count == 0) return;
        var idx = SelectedGalleryItem == null ? 0 : Gallery.IndexOf(SelectedGalleryItem);
        SelectedGalleryItem = Gallery[(idx + delta + Gallery.Count) % Gallery.Count];
    }
    public bool IsLightboxOpen { get => _isLightboxOpen; set => SetProperty(ref _isLightboxOpen, value); }
    public GalleryVm? LightboxItem { get => _lightboxItem; set => SetProperty(ref _lightboxItem, value); }
    public bool IsTicketsLoading
    {
        get => _isTicketsLoading;
        set
        {
            if (SetProperty(ref _isTicketsLoading, value))
            {
                OnPropertyChanged(nameof(ShowEmptyTickets));
                OnPropertyChanged(nameof(ShowTicketListContent));
                LoadTicketsCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public bool IsTicketDetailLoading
    {
        get => _isTicketDetailLoading;
        set
        {
            if (SetProperty(ref _isTicketDetailLoading, value))
                OnPropertyChanged(nameof(ShowTicketChatPanel));
        }
    }
    public bool IsTicketSending
    {
        get => _isTicketSending;
        set
        {
            if (SetProperty(ref _isTicketSending, value))
            {
                SubmitTicketCommand.RaiseCanExecuteChanged();
                SendReplyCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public bool IsNewTicketMode
    {
        get => _isNewTicketMode;
        set
        {
            if (SetProperty(ref _isNewTicketMode, value))
            {
                OnPropertyChanged(nameof(ShowNewTicketForm));
                OnPropertyChanged(nameof(ShowTicketChatPanel));
            }
        }
    }
    public bool ShowEmptyTickets => !IsTicketsLoading && Tickets.Count == 0;
    public bool ShowTicketListContent => !IsTicketsLoading && Tickets.Count > 0;
    public bool ShowNewTicketForm => IsNewTicketMode || (SelectedTicket == null && !IsTicketDetailLoading);
    public bool ShowTicketChatPanel => !IsNewTicketMode && SelectedTicket != null && !IsTicketDetailLoading;
    public string TicketsCountText => Tickets.Count > 0 ? $"{Tickets.Count}" : "0";
    public TicketDetailVm? SelectedTicket
    {
        get => _selectedTicket;
        set
        {
            if (SetProperty(ref _selectedTicket, value))
            {
                SyncSelectedTicketHighlight();
                OnPropertyChanged(nameof(ShowNewTicketForm));
                OnPropertyChanged(nameof(ShowTicketChatPanel));
            }
        }
    }
    public string NewTicketTitle { get => _newTicketTitle; set => SetProperty(ref _newTicketTitle, value); }
    public string NewTicketCategory { get => _newTicketCategory; set => SetProperty(ref _newTicketCategory, value); }
    public string NewTicketBody { get => _newTicketBody; set => SetProperty(ref _newTicketBody, value); }
    public string NewTicketAttachment { get => _newTicketAttachment; set => SetProperty(ref _newTicketAttachment, value); }
    public bool AttachSystemLog { get => _attachSystemLog; set => SetProperty(ref _attachSystemLog, value); }
    public string ReplyBody { get => _replyBody; set => SetProperty(ref _replyBody, value); }
    public string TicketFeedback { get => _ticketFeedback; set => SetProperty(ref _ticketFeedback, value); }
    public bool TicketFeedbackIsError { get => _ticketFeedbackIsError; set => SetProperty(ref _ticketFeedbackIsError, value); }
    private void SyncSelectedTicketHighlight()
    {
        var activeId = !IsNewTicketMode ? SelectedTicket?.Id : null;
        foreach (var t in Tickets) t.IsSelected = activeId.HasValue && t.Id == activeId.Value;
    }
    private void OpenNewTicketMode()
    {
        TicketFeedback = "";
        TicketFeedbackIsError = false;
        IsNewTicketMode = true;
        SyncSelectedTicketHighlight();
    }

    // Settings properties
    public string SettingServerUrl { get => _settingServerUrl; set => SetProperty(ref _settingServerUrl, value); }
    public bool SettingUseLocalServer { get => _settingUseLocalServer; set => SetProperty(ref _settingUseLocalServer, value); }
    public string SettingLocalServerUrl { get => _settingLocalServerUrl; set => SetProperty(ref _settingLocalServerUrl, value); }
    public bool SettingOfflineMode
    {
        get => _settingOfflineMode;
        set
        {
            if (SetProperty(ref _settingOfflineMode, value))
            {
                // Apply immediately so the launcher stops/starts all server communication on the fly.
                OfflineMode.Enabled = value;
            }
        }
    }
    public string SettingInstallDir { get => _settingInstallDir; set => SetProperty(ref _settingInstallDir, value); }
    public int SettingConcurrency { get => _settingConcurrency; set => SetProperty(ref _settingConcurrency, value); }
    public int SettingBandwidthMbps { get => _settingBandwidthMbps; set => SetProperty(ref _settingBandwidthMbps, value); }
    public int SettingCpuTierIndex { get => _settingCpuTierIndex; set => SetProperty(ref _settingCpuTierIndex, value); }
    public bool SettingAutoCache { get => _settingAutoCache; set => SetProperty(ref _settingAutoCache, value); }
    public bool SettingRequireSig { get => _settingRequireSig; set => SetProperty(ref _settingRequireSig, value); }
    public string SettingPublicKey { get => _settingPublicKey; set => SetProperty(ref _settingPublicKey, value); }
    public bool SettingPersianLang
    {
        get => _settingPersianLang;
        set
        {
            if (SetProperty(ref _settingPersianLang, value))
                OnPropertyChanged(nameof(SettingLanguageIndex));
        }
    }
    public int SettingLanguageIndex
    {
        get => _settingPersianLang ? 0 : 1;
        set
        {
            var isFa = value == 0;
            if (_settingPersianLang != isFa)
            {
                _settingPersianLang = isFa;
                OnPropertyChanged(nameof(SettingPersianLang));
                OnPropertyChanged();
            }
        }
    }
    public bool SettingDxvkHud { get => _settingDxvkHud; set => SetProperty(ref _settingDxvkHud, value); }
    public string SettingDifficulty { get => _settingDifficulty; set => SetProperty(ref _settingDifficulty, value); }
    public string SettingMpMode { get => _settingMpMode; set => SetProperty(ref _settingMpMode, value); }
    public string SettingPeerIp { get => _settingPeerIp; set => SetProperty(ref _settingPeerIp, value); }
    public int SettingPort { get => _settingPort; set => SetProperty(ref _settingPort, value); }
    public bool SettingUseCustomRelayOverride
    {
        get => _settingUseCustomRelayOverride;
        set
        {
            if (SetProperty(ref _settingUseCustomRelayOverride, value))
                OnPropertyChanged(nameof(IsRemoteRelayAutoManaged));
        }
    }
    public bool IsRemoteRelayAutoManaged => !SettingUseCustomRelayOverride;
    public string SettingRelayServer { get => _settingRelayServer; set => SetProperty(ref _settingRelayServer, value); }
    public string SettingRelayProto { get => _settingRelayProto; set => SetProperty(ref _settingRelayProto, value); }
    public int SettingRelayTcpPort { get => _settingRelayTcpPort; set => SetProperty(ref _settingRelayTcpPort, value); }
    public string SettingRelayRoom { get => _settingRelayRoom; set => SetProperty(ref _settingRelayRoom, value); }
    public string SettingRelayKey { get => _settingRelayKey; set => SetProperty(ref _settingRelayKey, value); }
    public string SettingsSavedToast { get => _settingsSavedToast; set => SetProperty(ref _settingsSavedToast, value); }

    // --- Install Modal Logic ---
    public void OpenInstallModal()
    {
        InstallModalPath = Settings.GameInstallDir;
        InstallModalBuildCache = Settings.AutoBuildCachesAfterUpdate;
        UpdateInstallDiskSpace();
        IsInstallModalOpen = true;
    }

    private void BrowseInstallModalDir()
    {
        var dlg = new OpenFolderDialog { Title = "انتخاب پوشه نصب Stronghold Legends" };
        if (dlg.ShowDialog() == true)
        {
            var chosen = dlg.FolderName;
            // Suggest clean subfolder when picking a drive root directly
            if (Path.GetPathRoot(chosen)?.TrimEnd('\\').Equals(chosen.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) == true)
                chosen = Path.Combine(chosen, "Stronghold Legends Definitive Edition");
            InstallModalPath = chosen;
        }
    }

    private void UpdateInstallDiskSpace()
    {
        var rawBytes = _remoteManifest?.TotalRawBytes > 0 ? _remoteManifest.TotalRawBytes : DefaultRawEstimateBytes;
        var compBytes = _remoteManifest?.TotalCompressedBytes > 0 ? _remoteManifest.TotalCompressedBytes : DefaultCompressedEstimateBytes;
        var reqBytes = rawBytes + LocalUiCacheEstimateBytes + SafetyHeadroomBytes;

        InstallModalDownloadSize = $"{compBytes / 1073741824.0:0.0} GB";
        InstallModalRequiredSpace = $"{reqBytes / 1073741824.0:0.0} GB";

        try
        {
            var path = string.IsNullOrWhiteSpace(InstallModalPath) ? Settings.GameInstallDir : InstallModalPath.Trim();
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
                throw new ArgumentException("مسیر نامعتبر است.");

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                throw new IOException("درایو در دسترس نیست.");

            var free = drive.AvailableFreeSpace;
            InstallModalDriveLabel = drive.Name.TrimEnd('\\');
            InstallModalFreeSpace = $"{free / 1073741824.0:0.0} GB";
            InstallModalSpacePercent = Math.Clamp(reqBytes * 100.0 / Math.Max(1, free), 0, 100);
            InstallModalHasEnoughSpace = free >= reqBytes;
            InstallModalMessage = InstallModalHasEnoughSpace
                ? $"فضای خالی درایو {InstallModalDriveLabel} برای نصب کامل کافی است."
                : $"فضای خالی درایو {InstallModalDriveLabel} کافی نیست — حداقل {reqBytes / 1073741824.0:0.0} GB فضا لازم است.";
        }
        catch
        {
            InstallModalDriveLabel = "—";
            InstallModalFreeSpace = "نامشخص";
            InstallModalSpacePercent = 0;
            InstallModalHasEnoughSpace = false;
            InstallModalMessage = "مسیر نصب معتبر نیست. لطفاً یک پوشه معتبر انتخاب کنید.";
        }
    }

    private async Task ConfirmInstallModalAsync()
    {
        UpdateInstallDiskSpace();
        if (!InstallModalHasEnoughSpace) return;

        var newInstallDir = InstallModalPath.Trim();
        var installDirChanged = DidInstallDirChange(Settings.GameInstallDir, newInstallDir);
        Settings.GameInstallDir = newInstallDir;
        if (installDirChanged)
        {
            Settings.InstalledGameVersion = string.Empty;
            Settings.NeedsGameVerify = true;
            _hasGameUpdate = false;
            HasMandatoryGameUpdate = false;
            GameUpdateNotice = "";
            _hasResumableDownload = false;
        }
        Settings.AutoBuildCachesAfterUpdate = true;
        SettingInstallDir = Settings.GameInstallDir;
        SettingAutoCache = true;
        _settingsStore.Save(Settings);

        IsInstallModalOpen = false;
        await StartDownloadOrUpdateAsync(forceVerifyAll: installDirChanged);
    }

    // --- Auth actions ---
    public async Task SubmitAuthAsync(string password, string confirmPassword = "")
    {
        AuthError = "";
        _authTouched = true;
        AuthPassword = password ?? "";
        if (IsRegisterMode) AuthConfirmPassword = confirmPassword ?? "";
        NotifyAuthValidation();

        if (IsRegisterMode)
        {
            if (!CanSubmitAuth)
            {
                AuthError = "لطفاً همه فیلدهای الزامی را به‌درستی تکمیل کنید.";
                return;
            }
            var fullPhone = "09" + AuthPhoneTail;
            var res = await _api.RegisterAsync(AuthUsername.Trim(), AuthEmail.Trim(), fullPhone, AuthPassword);
            HandleAuthResult(res);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(AuthUsername) || string.IsNullOrEmpty(AuthPassword))
            {
                AuthError = "شناسه کاربری و رمز عبور الزامی است.";
                return;
            }
            var res = await _api.LoginAsync(AuthUsername.Trim(), AuthPassword);
            HandleAuthResult(res);
        }
    }

    private void HandleAuthResult((bool Ok, string? Error, StoredSession? Session) res)
    {
        if (!res.Ok || res.Session is null)
        {
            AuthError = CleanNetworkError(res.Error ?? "عملیات ناموفق بود.");
            return;
        }
        _session = res.Session;
        _sessionStore.Save(_session);
        _api.SetToken(_session.Token);
        LoggedInUser = _session.Username;
        IsAuthenticated = true;
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(RecordLocalForTest));
        OnPropertyChanged(nameof(ServerReplaysHeader));
        OnPropertyChanged(nameof(EmptyLocalReplaysText));
        IsAuthOverlayOpen = false;
        TelemetryService.Instance.TriggerFlush(delayNow: false);
        _ = LoadTicketsAsync();
    }

    private async Task LogoutAsync()
    {
        await _api.LogoutAsync();
        _sessionStore.Clear();
        _session = null;
        _api.SetToken(null);
        LoggedInUser = "کاربر مهمان";
        IsAuthenticated = false;
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(RecordLocalForTest));
        OnPropertyChanged(nameof(ServerReplaysHeader));
        OnPropertyChanged(nameof(EmptyLocalReplaysText));
        Tickets.Clear();
        SelectedTicket = null;
        IsAuthOverlayOpen = true;
    }

    // --- Local & Online Sync ---
    private void LoadGameConfigIntoUi()
    {
        if (!Directory.Exists(Settings.GameInstallDir)) return;
        GameConfigValues cfg;
        try
        {
            cfg = _gameCfgService.Read(Settings.GameInstallDir);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "config", "game_config_read_error", "error", $"Failed reading game config from '{Settings.GameInstallDir}'");
            return;
        }
        _settingPersianLang = cfg.Language != "en";
        _settingDxvkHud = cfg.ShowDxvkHud;
        _settingDifficulty = cfg.Difficulty;
        _settingMpMode = cfg.MultiplayerMode;
        _settingPeerIp = cfg.PeerIp;
        _settingPort = cfg.Port;
        _settingUseCustomRelayOverride = Settings.UseCustomRelayOverride;
        _settingRelayServer = cfg.RelayServer;
        _settingRelayProto = cfg.RelayProto;
        _settingRelayTcpPort = cfg.RelayTcpPort;
        _settingRelayRoom = cfg.RelayRoom;
        _settingRelayKey = cfg.RelayKey;
        OnPropertyChanged(nameof(SettingPersianLang));
        OnPropertyChanged(nameof(SettingLanguageIndex));
        OnPropertyChanged(nameof(SettingDxvkHud));
        OnPropertyChanged(nameof(SettingDifficulty));
        OnPropertyChanged(nameof(SettingMpMode));
        OnPropertyChanged(nameof(SettingPeerIp));
        OnPropertyChanged(nameof(SettingPort));
        OnPropertyChanged(nameof(SettingUseCustomRelayOverride));
        OnPropertyChanged(nameof(IsRemoteRelayAutoManaged));
        OnPropertyChanged(nameof(SettingRelayServer));
        OnPropertyChanged(nameof(SettingRelayProto));
        OnPropertyChanged(nameof(SettingRelayTcpPort));
        OnPropertyChanged(nameof(SettingRelayRoom));
        OnPropertyChanged(nameof(SettingRelayKey));
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / 1073741824.0:0.00} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / 1048576.0:0.0} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }

    private void RefreshLocalGameState()
    {
        var exePath = Path.Combine(Settings.GameInstallDir, "StrongholdLegends.exe");
        _isGameInstalled = File.Exists(exePath);
        OnPropertyChanged(nameof(IsGameInstalled));
        var resumeState = DownloadEngine.LoadResumeState(Settings.GameInstallDir);
        _hasResumableDownload = resumeState != null;
        if (resumeState != null && !_isBusy && !_isBuildingCaches)
        {
            if (resumeState.SavedTotalBytes > 0 && resumeState.SavedPercent > 0)
            {
                ProgressPercent = resumeState.SavedPercent;
                ProgressBytesText = $"{FormatSize(resumeState.SavedDownloadedBytes)} / {FormatSize(resumeState.SavedTotalBytes)}";
                ProgressDetailText = resumeState.SavedTotalFiles > 0
                    ? $"{resumeState.SavedFilesDone}/{resumeState.SavedTotalFiles} فایل آماده است"
                    : "آماده ادامه دانلود";
            }
            else
            {
                ProgressPercent = 0;
                ProgressBytesText = "";
                ProgressDetailText = "برای ادامه دانلود روی «ادامه دانلود» بزنید.";
            }
        }
        else if (!_hasResumableDownload && !_isBusy && !_isBuildingCaches)
        {
            ProgressBytesText = "";
        }
        OnPropertyChanged(nameof(ShowProgressBar));
        InstalledVersionText = ResolveInstalledVersionText(_isGameInstalled, Settings.NeedsGameVerify, Settings.InstalledGameVersion);

        // Always use the launcher's embedded hero image (or remote content.json URL if configured)
        // so the launcher never locks files inside the game folder or blocks deletion/updates.
        if (string.IsNullOrWhiteSpace(HeroImagePath) || !IsPackOrHttpUri(HeroImagePath))
            HeroImagePath = DefaultHeroPackUri;

        UpdatePrimaryButtonLabel();
        UpdatePrereqDisplay();
    }

    private static bool IsPackOrHttpUri(string value)
        => value.StartsWith("pack://", StringComparison.OrdinalIgnoreCase) ||
           value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
           value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeInstallDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var trimmed = path.Trim();
        try { trimmed = Path.GetFullPath(trimmed); } catch { }
        return trimmed.TrimEnd('\\', '/');
    }

    internal static bool DidInstallDirChange(string? oldDir, string? newDir)
        => !string.Equals(NormalizeInstallDir(oldDir), NormalizeInstallDir(newDir), StringComparison.OrdinalIgnoreCase);

    internal static bool CanDirectLaunch(bool isGameInstalled, bool hasGameUpdate, bool hasResumableDownload, bool needsGameVerify)
        => isGameInstalled && !hasGameUpdate && !hasResumableDownload && !needsGameVerify;

    internal static string ResolveInstalledVersionText(bool isGameInstalled, bool needsGameVerify, string? installedGameVersion)
    {
        if (!isGameInstalled) return "نصب نشده";
        if (needsGameVerify) return "نیاز به بررسی";
        return string.IsNullOrWhiteSpace(installedGameVersion) ? "نصب‌شده" : $"v{installedGameVersion}";
    }

    internal static string ResolvePrimaryActionLabel(
        bool isBusy,
        bool hasResumableDownload,
        bool isGameInstalled,
        bool needsGameVerify,
        bool hasMandatoryGameUpdate,
        bool hasGameUpdate)
    {
        if (isBusy) return "در حال انجام...";
        if (hasResumableDownload) return "ادامه دانلود";
        if (!isGameInstalled) return "دانلود و نصب بازی";
        if (needsGameVerify) return "بررسی فایل‌های بازی";
        if (hasMandatoryGameUpdate) return "آپدیت اجباری بازی";
        if (hasGameUpdate) return "به‌روزرسانی بازی";
        return "شروع بازی";
    }

    internal static void ResetUpdateAndVerifyState(
        LauncherSettings settings,
        out bool hasGameUpdate,
        out bool hasMandatoryGameUpdate,
        out string gameUpdateNotice,
        out bool hasResumableDownload)
    {
        settings.NeedsGameVerify = false;
        hasGameUpdate = false;
        hasMandatoryGameUpdate = false;
        gameUpdateNotice = "";
        hasResumableDownload = false;
    }

    private void UpdatePrimaryButtonLabel()
    {
        PrimaryActionLabel = ResolvePrimaryActionLabel(
            _isBusy, _hasResumableDownload, _isGameInstalled, Settings.NeedsGameVerify, _hasMandatoryGameUpdate, _hasGameUpdate);
        OnPropertyChanged(nameof(HasOptionalGameUpdate));
        OnPropertyChanged(nameof(HasAnyGameUpdateNotice));
    }

    private static string CleanNetworkError(string msg)
    {
        if (msg.Contains("actively refused", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("HttpRequestException", StringComparison.OrdinalIgnoreCase))
            return "عدم دسترسی به سرور — اتصال اینترنت یا آدرس سرور را بررسی کنید.";
        return msg;
    }

    private string OfflineStatusText()
        => _isGameInstalled
            ? (Settings.NeedsGameVerify
                ? "حالت آفلاین — برای اجرای مسیر جدید، بررسی فایل‌ها لازم است."
                : "حالت آفلاین — بازی آماده اجراست.")
            : "حالت آفلاین فعال است — سرور در دسترس نیست.";

    public async Task InitializeOnlineAsync()
    {
        RefreshLocalGameState();
        if (OfflineMode.Enabled)
        {
            // Fully offline: skip every server call (update check, content, announcements,
            // pulse, signed manifest) and continue on the local install only.
            IsServerOnline = false;
            StatusMessage = OfflineStatusText();
            UpdatePrimaryButtonLabel();
            UpdatePrereqDisplay();
            return;
        }
        StatusMessage = "در حال اتصال به سرور...";
        try
        {
            var updTask = _launcherUpdater.CheckAsync();
            var contentTask = _api.GetContentAsync(GameId);
            var annTask = _api.GetAnnouncementsAsync(30);
            var pulseTask = _api.GetPulseAsync(GameId, null);
            Task<(GameManifest, bool)>? manTask = null;
            try { manTask = _api.GetSignedManifestAsync(GameId); }
            catch (Exception ex)
            {
                TelemetryService.Instance.ReportException(ex, "launcher", "manifest_init_error", "warning", "Failed to initiate manifest request", skipIfTransientOffline: true);
            }

            await Task.WhenAll(updTask, contentTask, annTask, pulseTask);
            var upd = await updTask;
            var content = await contentTask;
            var annItems = await annTask;
            var initialPulse = await pulseTask;
            if (annItems != null)
            {
                _announcementsLoadedOnce = true;
                ApplyAnnouncements(annItems);
            }

            IsServerOnline = content != null || upd != null;
            ApplyLauncherUpdateInfo(upd);

            if (content != null) ApplyContent(content);

            if (manTask != null)
            {
                try
                {
                    var (manifest, _) = await manTask;
                    ApplyGameManifest(manifest);
                }
                catch (Exception ex)
                {
                    TelemetryService.Instance.ReportException(
                        ex, "launcher",
                        ex is InvalidDataException ? "manifest_signature_or_data_error" : "manifest_fetch_error",
                        ex is InvalidDataException ? "error" : "warning",
                        "Failed to fetch or verify game manifest on startup",
                        skipIfTransientOffline: true);
                    StatusMessage = _isGameInstalled
                        ? (Settings.NeedsGameVerify ? "حالت آفلاین — برای اجرای مسیر جدید، بررسی فایل‌ها لازم است." : "حالت آفلاین — بازی آماده اجراست.")
                        : CleanNetworkError(ex.Message);
                }
            }
            else if (!IsServerOnline)
            {
                StatusMessage = _isGameInstalled
                    ? (Settings.NeedsGameVerify ? "حالت آفلاین — برای اجرای مسیر جدید، بررسی فایل‌ها لازم است." : "حالت آفلاین — بازی آماده اجراست.")
                    : "سرور در دسترس نیست (حالت آفلاین).";
            }
            if (IsServerOnline) ResetLivePulseBaseline(initialPulse);
            if (!IsDevSimActive && Directory.Exists(Settings.GameInstallDir))
            {
                var startupPreset = Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto
                    ? _hwRecommendation.Preset
                    : Settings.SelectedGraphicsPreset;
                var startupTier = _hwService.ResolveEffectiveTier(Settings.SelectedCpuTier, Hardware);
                PowerModeService.RestorePreviousMode(onlyIfGameNotRunning: true);
                DiagSessionService.CleanupStaleOnStartup(Settings.GameInstallDir);
                _ = DiagSessionService.TryRecoverPendingOnStartupAsync(
                    _api, Settings.GameInstallDir, Hardware, Settings.InstalledGameVersion,
                    _session?.Username, TelemetryService.Instance.DeviceId);
                DesyncUploadService.TryUploadPendingOnStartup(
                    _api, Settings.GameInstallDir, Hardware, Settings.InstalledGameVersion,
                    _session?.Username, TelemetryService.Instance.DeviceId);
                PerfTelemetryService.TryUploadPendingOnStartup(
                    _api, Settings.GameInstallDir, Hardware, startupTier,
                    Settings.SelectedGraphicsPreset, startupPreset, _hwRecommendation,
                    Settings.GraphicsUserModified, Settings.GraphicsAutoAppliedOnce,
                    Settings.SelectedMonitorDevice, Settings.SelectedRefreshRate,
                    Settings.InstalledGameVersion, _session?.Username);
            }
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "launcher", "init_online_error", "warning", "InitializeOnlineAsync failed", skipIfTransientOffline: true);
            IsServerOnline = false;
            StatusMessage = _isGameInstalled
                ? (Settings.NeedsGameVerify ? "حالت آفلاین — برای اجرای مسیر جدید، بررسی فایل‌ها لازم است." : "حالت آفلاین — بازی آماده اجراست.")
                : CleanNetworkError(ex.Message);
        }
        UpdatePrimaryButtonLabel();
        UpdatePrereqDisplay();
    }

    private void ApplyLauncherUpdateInfo(LauncherUpdateInfo? upd)
    {
        if (upd is { HasUpdate: true })
        {
            if (!string.Equals(_launcherUpdateVersion, $"v{upd.LatestVersion}", StringComparison.OrdinalIgnoreCase))
                _launcherBannerDismissed = false;
            _pendingLauncherUpdate = upd;
            LauncherUpdateVersion = $"v{upd.LatestVersion}";
            LauncherUpdateError = "";
            LauncherUpdateNotes.Clear();
            foreach (var n in upd.ReleaseNotes) LauncherUpdateNotes.Add(n);
            IsLauncherUpdateMandatory = upd.IsMandatory;
            HasLauncherUpdate = true;
            BannerText = upd.IsMandatory
                ? $"آپدیت اجباری لانچر (v{upd.LatestVersion}) الزامی است!"
                : $"نسخه جدید لانچر (v{upd.LatestVersion}) آماده است! (اختیاری)";
            OnPropertyChanged(nameof(ShowOptionalLauncherBanner));
            OnPropertyChanged(nameof(ShowMandatoryLauncherModal));
        }
        else
        {
            _pendingLauncherUpdate = null;
            IsLauncherUpdateMandatory = false;
            HasLauncherUpdate = false;
            OnPropertyChanged(nameof(ShowOptionalLauncherBanner));
            OnPropertyChanged(nameof(ShowMandatoryLauncherModal));
        }
    }

    private void ApplyGameManifest(GameManifest manifest)
    {
        _remoteManifest = manifest;
        LatestVersionText = $"v{manifest.Version}";
        _hasGameUpdate = _isGameInstalled && !Settings.NeedsGameVerify && manifest.Version != Settings.InstalledGameVersion;
        bool isForcedGame = false;
        if (_hasGameUpdate)
        {
            isForcedGame = manifest.IsMandatory;
            if (!isForcedGame && !string.IsNullOrWhiteSpace(manifest.MinSupportedVersion) &&
                Version.TryParse(manifest.MinSupportedVersion, out var minVer) &&
                Version.TryParse(Settings.InstalledGameVersion, out var curVer) && curVer < minVer)
            {
                isForcedGame = true;
            }
        }
        HasMandatoryGameUpdate = isForcedGame;
        GameUpdateNotice = !_hasGameUpdate
            ? ""
            : (isForcedGame
                ? $"آپدیت اجباری v{manifest.Version} — برای ادامه بازی باید این نسخه نصب شود."
                : $"آپدیت اختیاری v{manifest.Version} در دسترس است — می‌توانید آپدیت کنید یا مستقیم بازی را اجرا نمایید.");
        IsServerOnline = true;
        StatusMessage = Settings.NeedsGameVerify && _isGameInstalled
            ? "مسیر بازی تغییر کرده — برای اجرا ابتدا فایل‌ها بررسی می‌شوند."
            : (_hasGameUpdate
                ? (isForcedGame ? $"آپدیت اجباری v{manifest.Version} لازم است!" : $"آپدیت اختیاری v{manifest.Version} در دسترس است.")
                : (_isGameInstalled ? "بازی آماده اجراست." : $"نسخه v{manifest.Version} آماده دانلود و نصب است."));
    }

    private void ApplyContent(GameContentDto c)
    {
        GameTitle = c.Title;
        GameSubtitle = c.Subtitle;
        if (!string.IsNullOrWhiteSpace(c.Description)) GameDescription = c.Description;
        if (!string.IsNullOrWhiteSpace(c.HeroImageUrl)) HeroImagePath = _api.ResolveMediaUrl(c.HeroImageUrl);

        if (c.Features.Count > 0) { Features.Clear(); foreach (var f in c.Features) Features.Add(f); }
        if (c.Requirements.Minimum.Count > 0) { MinRequirements.Clear(); foreach (var r in c.Requirements.Minimum) MinRequirements.Add(r); }
        if (c.Requirements.Recommended.Count > 0) { RecRequirements.Clear(); foreach (var r in c.Requirements.Recommended) RecRequirements.Add(r); }
        if (c.Changelog.Count > 0) { Changelog.Clear(); foreach (var ch in c.Changelog) Changelog.Add(ch); }

        Gallery.Clear();
        foreach (var g in c.Gallery)
        {
            var full = _api.ResolveMediaUrl(g.ImageUrl);
            var thumb = string.IsNullOrWhiteSpace(g.ThumbUrl) ? full : _api.ResolveMediaUrl(g.ThumbUrl);
            Gallery.Add(new GalleryVm { Title = g.Title, Caption = g.Caption, Category = g.Category, ImageUrl = full, ThumbUrl = thumb });
        }
        SelectedGalleryItem = Gallery.FirstOrDefault();

        Comparisons.Clear();
        foreach (var cp in c.Comparisons)
            Comparisons.Add(new CompareVm
            {
                Title = cp.Title,
                Category = cp.Category,
                Description = cp.Description,
                BeforeUrl = _api.ResolveMediaUrl(cp.BeforeUrl),
                AfterUrl = _api.ResolveMediaUrl(cp.AfterUrl),
                BeforeLabel = cp.BeforeLabel,
                AfterLabel = cp.AfterLabel
            });
        SelectedComparison = Comparisons.FirstOrDefault();

        if (c.Multiplayer != null && !string.IsNullOrWhiteSpace(c.Multiplayer.RelayServer))
        {
            Settings.CachedRemoteRelay = c.Multiplayer;
            _settingsStore.Save(Settings);
            SyncRemoteRelayIfAuto();
        }
        if (c.GraphicsRules != null)
            ApplyRemoteGraphicsRules(c.GraphicsRules);
    }

    private void SyncRemoteRelayIfAuto()
    {
        if (Settings.UseCustomRelayOverride || Settings.CachedRemoteRelay is null) return;
        if (string.IsNullOrWhiteSpace(Settings.CachedRemoteRelay.RelayServer)) return;
        try
        {
            if (GameConfigService.ApplyRemoteRelay(Settings.GameInstallDir, Settings.CachedRemoteRelay))
            {
                _settingRelayServer = Settings.CachedRemoteRelay.RelayServer.Trim();
                _settingRelayProto = Settings.CachedRemoteRelay.RelayProto;
                _settingRelayTcpPort = Settings.CachedRemoteRelay.RelayTcpPort;
                _settingRelayRoom = Settings.CachedRemoteRelay.RelayRoom ?? "";
                _settingRelayKey = Settings.CachedRemoteRelay.RelayKey ?? "";
                OnPropertyChanged(nameof(SettingRelayServer));
                OnPropertyChanged(nameof(SettingRelayProto));
                OnPropertyChanged(nameof(SettingRelayTcpPort));
                OnPropertyChanged(nameof(SettingRelayRoom));
                OnPropertyChanged(nameof(SettingRelayKey));
            }
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "config", "relay_sync_error", "warning", "Failed to apply remote relay config to sh2perf.ini");
        }
    }

    // --- Game Launch / Download / Update / Verify ---
    private async Task OnPrimaryActionAsync()
    {
        if (ShowMandatoryLauncherModal) return;
        if (CanDirectLaunch(_isGameInstalled, _hasGameUpdate, _hasResumableDownload, Settings.NeedsGameVerify))
        {
            await LaunchGameAsync();
            return;
        }
        if (!_isGameInstalled && !_hasResumableDownload)
        {
            OpenInstallModal();
            return;
        }
        await StartDownloadOrUpdateAsync(forceVerifyAll: Settings.NeedsGameVerify);
    }

    private async Task<bool> LaunchGameAsync()
    {
        if (ShowMandatoryLauncherModal) return false;
        if (_hasMandatoryGameUpdate)
        {
            StatusMessage = "برای اجرای بازی ابتدا باید آپدیت اجباری را نصب کنید.";
            return false;
        }
        if (Settings.NeedsGameVerify && !OfflineMode.Enabled)
        {
            StatusMessage = "مسیر بازی تغییر کرده است — ابتدا فایل‌های بازی را بررسی کنید.";
            return false;
        }
        var exePath = Path.Combine(Settings.GameInstallDir, "StrongholdLegends.exe");
        var asiPath = Path.Combine(Settings.GameInstallDir, "sh2perf.asi");
        if (!File.Exists(exePath) || !File.Exists(asiPath))
        {
            var missing = !File.Exists(exePath) ? "StrongholdLegends.exe" : "sh2perf.asi";
            TelemetryService.Instance.ReportEvent(
                "launcher", "error", "av_blocked", "MISSING_GAME_FILE",
                $"Cannot launch game: missing '{missing}' in '{Settings.GameInstallDir}'.");
            ShowAvBlockedAlert(missing);
            return false;
        }
        var missingDirectX = HardwareService.GetMissingLegacyDirectX(Settings.GameInstallDir);
        if (missingDirectX.Length > 0)
        {
            StatusMessage = $"پیش‌نیاز DirectX نصب نیست. از تنظیمات لانچر گزینهٔ «دریافت DirectX» را بزنید. ({string.Join(", ", missingDirectX)})";
            UpdatePrereqDisplay();
            TelemetryService.Instance.ReportEvent("launcher", "warning", "prerequisite", "DIRECTX9_RUNTIME_MISSING",
                $"Game launch blocked: missing x86 DirectX runtime files: {string.Join(", ", missingDirectX)}");
            return false;
        }
        var effectiveDxvkTier = ResolveRendererForInstall(Settings.GameInstallDir);
        // Best-effort Windows Graphics Settings safeguard: force High performance GPU on hybrid/multi-GPU laptops.
        GpuPreferenceService.EnsureHighPerformancePreference(exePath, Hardware.Gpus);
        // Ensure Defender exclusions are in place before the game exe runs (no-op if already done).
        await DefenderExclusionService.TryAddExclusionsAsync(Settings.GameInstallDir);
        try
        {
            GameConfigService.EnsureCompleteSh2PerfIni(Settings.GameInstallDir);
            if (Settings.ForceSafeShadowsOff)
                GameConfigService.SetSafeShadowsOff(Settings.GameInstallDir);

            var effTier = _hwService.ResolveEffectiveTier(Settings.SelectedCpuTier, Hardware);
            effectiveDxvkTier = ApplyEffectiveRendererRuntime(Settings.GameInstallDir, effTier, effectiveDxvkTier);
            SyncDisplayConfigIfInstalled(syncResolution: false);
            SyncRemoteRelayIfAuto();
            SyncReplayRuntimeConfig();
            var launchUtc = DateTime.UtcNow;
            var isSim = IsDevMode && IsDevSimActive;
            DiagSessionContext diagCtx = new();
            if (!isSim)
            {
                PerfTelemetryService.ClearStaleBeforeLaunch(Settings.GameInstallDir);
                diagCtx = await DiagSessionService.PrepareBeforeLaunchAsync(
                    _api, Settings.GameInstallDir, _session?.Username, TelemetryService.Instance.DeviceId);
                if (diagCtx.Armed)
                {
                    TelemetryService.Instance.LogLocalOnly("info", "game", "forensic_armed",
                        $"Forensic session armed: id='{diagCtx.SessionId}' bisect='{diagCtx.BisectMode}' reason='{diagCtx.Reason}'");
                }
            }
            PowerModeService.ActivatePerformanceMode();
            Process? proc = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Settings.GameInstallDir,
                    UseShellExecute = false
                };
                psi.Environment["SHL_LAUNCHED_BY_LAUNCHER"] = "1";
                proc = Process.Start(psi);
            }
            catch (System.ComponentModel.Win32Exception wex) when (wex.NativeErrorCode == 740)
            {
                TelemetryService.Instance.LogLocalOnly("info", "game", "launch_elevate_fallback",
                    "Falling back to UseShellExecute=true due to ERROR_ELEVATION_REQUIRED");
                try
                {
                    var remasterDir = Path.Combine(Settings.GameInstallDir, "_remaster");
                    Directory.CreateDirectory(remasterDir);
                    var tokenPath = Path.Combine(remasterDir, ".launcher_launch");
                    File.WriteAllText(tokenPath, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                }
                catch { }
                proc = Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Settings.GameInstallDir,
                    UseShellExecute = true
                });
            }
            if (proc != null)
            {
                if (isSim && _activeDevAffinityMask != 0)
                {
                    try { proc.ProcessorAffinity = (IntPtr)_activeDevAffinityMask; } catch { }
                }
                _gameCrashMonitor.MonitorGameProcess(
                    proc, Settings.GameInstallDir, Settings.InstalledGameVersion, launchUtc, Hardware,
                    fetchPolicy: ct => _api.GetDiagnosticsPolicyAsync(_session?.Username, TelemetryService.Instance.DeviceId, ct),
                    username: _session?.Username,
                    api: _api,
                    diagCtx: diagCtx);
                DesyncUploadService.StartWatchingForProcess(
                    proc, _api, Settings.GameInstallDir, Hardware, Settings.InstalledGameVersion,
                    _session?.Username, TelemetryService.Instance.DeviceId);
                if (!isSim)
                {
                    var effPreset = Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto
                        ? _hwRecommendation.Preset
                        : Settings.SelectedGraphicsPreset;
                    PerfTelemetryService.MonitorAndUploadAsync(
                        proc, _api, Settings.GameInstallDir, Hardware, effTier,
                        Settings.SelectedGraphicsPreset, effPreset, _hwRecommendation,
                        Settings.GraphicsUserModified, Settings.GraphicsAutoAppliedOnce,
                        Settings.SelectedMonitorDevice, Settings.SelectedRefreshRate,
                        Settings.InstalledGameVersion, launchUtc, _session?.Username);
                }
            }
            else
            {
                TelemetryService.Instance.LogLocalOnly("warning", "game", "launch_proc_null",
                    $"Process.Start returned null for '{exePath}'; using name-based exit monitor fallback (diagArmed={diagCtx.Armed})");
                _gameCrashMonitor.MonitorGameByNameFallback(
                    Settings.GameInstallDir, Settings.InstalledGameVersion, launchUtc, Hardware,
                    fetchPolicy: ct => _api.GetDiagnosticsPolicyAsync(_session?.Username, TelemetryService.Instance.DeviceId, ct),
                    username: _session?.Username,
                    api: _api,
                    diagCtx: diagCtx);
            }
            StatusMessage = effectiveDxvkTier switch
            {
                DxvkTier.None => "بازی با Direct3D 9 اجرا شد.",
                DxvkTier.V2_4 => "بازی با DXVK 2.4.1 در حالت سازگاری اجرا شد.",
                _ => "بازی اجرا شد. از بازی لذت ببرید!"
            };
            return true;
        }
        catch (IOException ex) when (ex.Message.Contains("sh2perf.asi", StringComparison.OrdinalIgnoreCase) ||
                                     ex.Message.Contains("d3d9.dll", StringComparison.OrdinalIgnoreCase))
        {
            PowerModeService.RestorePreviousMode(onlyIfGameNotRunning: true);
            TelemetryService.Instance.LogLocalOnly("warning", "launcher", "launch_file_busy",
                "sh2perf.asi or d3d9.dll was locked during launch (likely previous game process still open/closing)", ex);
            StatusMessage = "بازی قبلی هنوز باز است یا کامل بسته نشده؛ چند لحظه صبر کنید و دوباره اجرا را بزنید.";
            return false;
        }
        catch (Exception ex) when (DownloadEngine.IsAvBlockException(ex))
        {
            PowerModeService.RestorePreviousMode(onlyIfGameNotRunning: true);
            TelemetryService.Instance.ReportException(
                ex, "launcher", "av_blocked", "error",
                "Windows/AV blocked StrongholdLegends.exe launch",
                extraContext: $"GameDir: {Settings.GameInstallDir}");
            ShowAvBlockedAlert("StrongholdLegends.exe");
            return false;
        }
        catch (Exception ex)
        {
            PowerModeService.RestorePreviousMode(onlyIfGameNotRunning: true);
            TelemetryService.Instance.ReportException(
                ex, "launcher", "launch_error", "error",
                "Failed to launch StrongholdLegends.exe",
                extraContext: $"GameDir: {Settings.GameInstallDir}");
            StatusMessage = $"خطا در اجرای بازی: {ex.Message}";
            return false;
        }
    }

    private void PauseDownload()
    {
        if (!IsBusy || IsBuildingCaches || IsPausing) return;
        IsPausing = true;
        ProgressSpeedText = "";
        ProgressEtaText = "";
        StatusMessage = "در حال توقف ایمن و ذخیره پیشرفت...";
        _downloadCts?.Cancel();
    }

    private async Task VerifyAndRepairAsync() => await StartDownloadOrUpdateAsync(forceVerifyAll: true);

    private async Task StartDownloadOrUpdateAsync(bool forceVerifyAll)
    {
        if (_isBusy) return;
        if (OfflineMode.Enabled)
        {
            // In offline mode downloads/updates/verify-against-server are impossible by design.
            StatusMessage = OfflineMode.BlockedMessage +
                            (_isGameInstalled ? " بازی نصب‌شده را مستقیم می‌توانید اجرا کنید." : "");
            return;
        }
        IsBusy = true;
        IsPausing = false;
        IsPaused = false;
        UpdatePrimaryButtonLabel();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        var wasResuming = _hasResumableDownload;
        var progress = new Progress<DownloadProgressReport>(r =>
        {
            if (ct.IsCancellationRequested || IsPausing) return;
            if (r.IsByteProgress)
            {
                wasResuming = false;
                ProgressPercent = r.Percent;
                ProgressBytesText = r.TotalBytes > 0 ? $"{FormatSize(r.BytesDownloaded)} / {FormatSize(r.TotalBytes)}" : "";
                StatusMessage = r.Phase;
                ProgressDetailText = r.TotalFiles > 0 ? $"{r.FilesDone}/{r.TotalFiles} فایل  •  {r.CurrentFile}" : "";
                ProgressSpeedText = r.BytesPerSecond > 0 ? $"{r.BytesPerSecond / 1048576.0:0.0} MB/s" : "";
                ProgressEtaText = r.Eta.HasValue ? $"زمان باقی‌مانده: {r.Eta.Value:mm\\:ss}" : "";
            }
            else
            {
                // During verify phase before resuming, preserve the saved progress bar percentage!
                if (!wasResuming || ProgressPercent <= 0)
                    ProgressPercent = r.Percent;
                StatusMessage = wasResuming ? "در حال بررسی فایل‌های دانلودشده برای ادامه..." : r.Phase;
                ProgressDetailText = r.TotalFiles > 0 ? $"{r.FilesDone}/{r.TotalFiles} فایل  •  {r.CurrentFile}" : "";
                ProgressSpeedText = "";
                ProgressEtaText = "";
            }
        });

        try
        {
            if (_remoteManifest is null || forceVerifyAll)
            {
                StatusMessage = "در حال دریافت مانیفست امضاشده از سرور...";
                (_remoteManifest, _) = await _api.GetSignedManifestAsync(GameId, ct);
                LatestVersionText = $"v{_remoteManifest.Version}";
            }

            var installDir = Settings.GameInstallDir;
            var manifest = _remoteManifest;
            var maxConc = Settings.MaxConcurrentDownloads;
            var bwLimit = Settings.BandwidthLimitBytesPerSec;

            // Exclude the chosen install folder and the temporary staging download folder from
            // Windows Defender so real-time scanning can't block or slow down game files.
            // Best-effort and non-blocking; requires the launcher's admin elevation.
            await DefenderExclusionService.TryAddExclusionsAsync(
                installDir, Path.Combine(installDir, ".launcher_staging"));

            // Run completely off the WPF UI thread so Start/Pause NEVER freeze the window!
            var missing = await Task.Run(
                () => _downloader.VerifyAndGetMissingFilesAsync(installDir, manifest, progress, ct), ct);

            if (missing.Count == 0)
            {
                Settings.InstalledGameVersion = manifest.Version;
                ResetUpdateAndVerifyState(Settings, out _hasGameUpdate, out var clearedMandatory, out var clearedNotice, out _hasResumableDownload);
                HasMandatoryGameUpdate = clearedMandatory;
                GameUpdateNotice = clearedNotice;
                _settingsStore.Save(Settings);
                DownloadEngine.ClearResumeState(installDir);
                OnPropertyChanged(nameof(ShowProgressBar));
                var effTierOk = _hwService.ResolveEffectiveTier(Settings.SelectedCpuTier, Hardware);
                ApplyEffectiveRendererRuntime(installDir, effTierOk, ResolveRendererForInstall(installDir));
                UpdatePrereqDisplay();
                ProgressPercent = 100;
                StatusMessage = "تمام فایل‌های بازی سالم و به‌روز هستند!";
                var needsUiCache = !File.Exists(Path.Combine(installDir, "uicache", "fastindex.dat"));
                if (manifest.RequiresCacheRebuild || needsUiCache)
                    await RebuildCachesAsync();
                RefreshLocalGameState();
                return;
            }

            var blockedFiles = new List<string>();
            await Task.Run(
                () => _downloader.DownloadAndApplyAsync(
                    GameId, installDir, manifest, missing,
                    maxConc, bwLimit,
                    progress, path => { lock (blockedFiles) blockedFiles.Add(path); }, ct), ct);

            Settings.InstalledGameVersion = manifest.Version;
            ResetUpdateAndVerifyState(Settings, out _hasGameUpdate, out var clearedMandatoryAfter, out var clearedNoticeAfter, out _hasResumableDownload);
            HasMandatoryGameUpdate = clearedMandatoryAfter;
            GameUpdateNotice = clearedNoticeAfter;
            _settingsStore.Save(Settings);
            OnPropertyChanged(nameof(ShowProgressBar));

            // Immediately activate the CPU-optimal sh2perf.asi variant (SSE2 / AVX2 / AVX-512) and best DXVK / Native D3D9 variant after install/update
            var effTierAfter = _hwService.ResolveEffectiveTier(Settings.SelectedCpuTier, Hardware);
            ApplyEffectiveRendererRuntime(installDir, effTierAfter, ResolveRendererForInstall(installDir));
            UpdatePrereqDisplay();
            AutoApplyGraphicsIfFirstTime();
            EnsureDxvkConfigMigratedOnce();

            var needsUiCacheAfter = !File.Exists(Path.Combine(installDir, "uicache", "fastindex.dat"));
            if (manifest.RequiresCacheRebuild || needsUiCacheAfter)
                await RebuildCachesAsync();

            if (blockedFiles.Count > 0)
            {
                var filesJoined = string.Join("، ", blockedFiles.Distinct());
                TelemetryService.Instance.ReportEvent(
                    "download", "warning", "av_blocked", "AV_BLOCKED_FILES",
                    $"Antivirus blocked {blockedFiles.Distinct().Count()} file(s) during install/update: {filesJoined}",
                    logBundle: TelemetryService.BuildLauncherLogBundle(includeDownloadLog: true));
                ShowAvBlockedAlert(filesJoined);
            }
            else
                StatusMessage = $"نسخه v{manifest.Version} با موفقیت نصب/به‌روزرسانی شد!";

            LoadGameConfigIntoUi();
            RefreshLocalGameState();
        }
        catch (OperationCanceledException)
        {
            _hasResumableDownload = true;
            IsPaused = true;
            OnPropertyChanged(nameof(ShowProgressBar));
            StatusMessage = "دانلود متوقف شد — پیشرفت شما ذخیره شده است.";
        }
        catch (BlockedFileException bfe)
        {
            TelemetryService.Instance.ReportException(
                bfe, "download", "av_blocked", "error",
                $"Blocked file during download/verify: {bfe.FilePath}",
                logBundle: TelemetryService.BuildLauncherLogBundle(includeDownloadLog: true));
            ShowAvBlockedAlert(bfe.FilePath);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(
                ex, "download", "download_error", "error",
                $"Download/update failed (forceVerify={forceVerifyAll}, target={_remoteManifest?.Version ?? "?"})",
                extraContext: $"InstallDir: {Settings.GameInstallDir}\nConcurrency: {Settings.MaxConcurrentDownloads}",
                logBundle: TelemetryService.BuildLauncherLogBundle(includeDownloadLog: true));
            _hasResumableDownload = Directory.Exists(Path.Combine(Settings.GameInstallDir, ".launcher_staging"));
            OnPropertyChanged(nameof(ShowProgressBar));
            StatusMessage = CleanNetworkError(ex.Message);
        }
        finally
        {
            IsPausing = false;
            IsBusy = false;
            ProgressSpeedText = "";
            ProgressEtaText = "";
            _downloadCts?.Dispose();
            _downloadCts = null;
            UpdatePrimaryButtonLabel();
        }
    }

    private static readonly Regex UiProgressRx = new(@"^\[UI \]\s*\((\d+)/(\d+)\)", RegexOptions.Compiled);
    private static readonly Regex UiFoundRx = new(@"^\[UI \]\s*Found\s+(\d+)\s+image", RegexOptions.Compiled);

    private async Task RebuildCachesAsync()
    {
        var ownsBusy = !IsBusy;
        if (ownsBusy)
        {
            IsBusy = true;
            UpdatePrimaryButtonLabel();
        }
        IsBuildingCaches = true;
        ProgressPercent = 2;
        ProgressBytesText = "";
        ProgressSpeedText = "";
        ProgressEtaText = "لطفاً منتظر بمانید — این مرحله در پس‌زمینه انجام می‌شود";
        StatusMessage = "در حال ساخت کش‌های شیدر و رابط کاربری...";
        ProgressDetailText = "آماده‌سازی ابزار ساخت کش...";

        int shaderCount = 0;
        int uiTotal = 0;
        try
        {
            var ok = await _cacheService.BuildCachesAsync(Settings.GameInstallDir, line =>
            {
                Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (line.StartsWith("[SHADERS]", StringComparison.Ordinal))
                    {
                        if (line.Contains("Done", StringComparison.OrdinalIgnoreCase))
                        {
                            ProgressPercent = Math.Max(ProgressPercent, 16);
                            ProgressDetailText = "ساخت کش شیدرها تکمیل شد.";
                        }
                        else
                        {
                            ProgressPercent = Math.Max(ProgressPercent, 5);
                            ProgressDetailText = "در حال کامپایل کش شیدرها...";
                        }
                    }
                    else if (line.StartsWith("[FX ]", StringComparison.Ordinal))
                    {
                        shaderCount++;
                        ProgressPercent = Math.Max(ProgressPercent, Math.Min(15, 5 + shaderCount * 0.12));
                        ProgressDetailText = $"در حال کامپایل کش شیدرها ({shaderCount})...";
                    }
                    else if (UiFoundRx.Match(line) is { Success: true } fm && int.TryParse(fm.Groups[1].Value, out var tot))
                    {
                        uiTotal = tot;
                        ProgressPercent = Math.Max(ProgressPercent, 18);
                        ProgressDetailText = $"در حال بررسی {uiTotal} تصویر رابط کاربری...";
                    }
                    else if (UiProgressRx.Match(line) is { Success: true } pm &&
                             int.TryParse(pm.Groups[1].Value, out var cur) &&
                             int.TryParse(pm.Groups[2].Value, out var total) && total > 0)
                    {
                        ProgressPercent = Math.Clamp(18.0 + cur * 80.0 / total, 18, 98);
                        ProgressDetailText = $"در حال ساخت کش رابط کاربری ({cur} از {total})...";
                    }
                    else if (line.Contains("fastindex.dat", StringComparison.OrdinalIgnoreCase))
                    {
                        ProgressPercent = 99;
                        ProgressDetailText = "در حال نهایی‌سازی فهرست کش...";
                    }
                    else if (line.StartsWith("[UI ] Done", StringComparison.Ordinal))
                    {
                        ProgressPercent = 100;
                        ProgressDetailText = "ساخت کش رابط کاربری تکمیل شد.";
                    }
                    else if (line.Contains("یافت نشد", StringComparison.Ordinal))
                    {
                        ProgressDetailText = line;
                    }
                });
            }, CancellationToken.None);

            if (!ok)
            {
                TelemetryService.Instance.ReportEvent(
                    "cache", "warning", "cache_error",
                    _cacheService.LastFailureCode ?? $"EXIT_{_cacheService.LastExitCode.GetValueOrDefault()}",
                    $"cache_builder failed (exitCode={_cacheService.LastExitCode?.ToString() ?? "null"}) for '{Settings.GameInstallDir}'",
                    logBundle: _cacheService.LastOutputLog);
            }
            ProgressPercent = ok ? 100 : ProgressPercent;
            StatusMessage = ok ? "کش‌های UI و شیدر با موفقیت ساخته شدند!"
                : _cacheService.LastFailureMessage ?? "ساخت کش کامل نشد (بازی موقع اجرا می‌سازد).";
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(
                ex, "cache", "cache_error", "error",
                "RebuildCachesAsync threw an exception",
                extraContext: $"GameDir: {Settings.GameInstallDir}",
                logBundle: _cacheService.LastOutputLog);
            StatusMessage = "خطا در اجرای ابزار ساخت کش (بازی هنگام اجرا می‌سازد).";
        }
        finally
        {
            IsBuildingCaches = false;
            ProgressEtaText = "";
            if (ownsBusy)
            {
                IsBusy = false;
                UpdatePrimaryButtonLabel();
            }
        }
    }

    private static string FormatPreciseSize(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / 1073741824.0:0.00} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / 1048576.0:0.00} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }

    private void ApplyLauncherProgress(LauncherUpdateProgress p)
    {
        LauncherUpdateStageText = p.StageText;
        LauncherUpdateIsIndeterminate = p.IsIndeterminate;
        LauncherUpdateProgressPercent = p.Percent;
        if (p.TotalBytes.HasValue && p.TotalBytes.Value > 0)
            LauncherUpdateBytesText = $"{FormatPreciseSize(p.BytesDownloaded)} / {FormatPreciseSize(p.TotalBytes.Value)}";
        else if (p.BytesDownloaded > 0)
            LauncherUpdateBytesText = FormatPreciseSize(p.BytesDownloaded);
        else
            LauncherUpdateBytesText = "";
        LauncherUpdateSpeedText = p.BytesPerSecond > 1024
            ? $"{FormatSize((long)p.BytesPerSecond)}/s"
            : "";
    }

#if DEBUG
    public void SetSimulatedLauncherUpdateState(bool mandatory, string stage, long downloaded, long total, double bytesPerSec)
    {
        _launcherBannerDismissed = false;
        LauncherUpdateVersion = "v1.0.2";
        BannerText = "نسخه جدید لانچر (v1.0.2) آماده دانلود و نصب است!";
        LauncherUpdateNotes.Clear();
        LauncherUpdateNotes.Add("دریافت و اعمال خودکار آدرس سرور آنلاین بازی بدون نیاز به تنظیم دستی");
        LauncherUpdateNotes.Add("نمایش حجم کل، مقدار دانلودشده، درصد و سرعت هنگام آپدیت لانچر");
        IsLauncherUpdateMandatory = mandatory;
        HasLauncherUpdate = true;
        LauncherUpdateError = "";
        IsApplyingLauncherUpdate = true;
        ApplyLauncherProgress(new LauncherUpdateProgress(
            stage, downloaded, total, bytesPerSec,
            total > 0 ? Math.Clamp(downloaded * 100.0 / total, 0, 100) : 0,
            total <= 0));
    }
#endif

    private async Task ApplyLauncherUpdateAsync()
    {
        if (_pendingLauncherUpdate is null || _isApplyingLauncherUpdate) return;
        IsApplyingLauncherUpdate = true;
        LauncherUpdateError = "";
        LauncherUpdateStageText = "در حال آماده‌سازی آپدیت لانچر...";
        LauncherUpdateIsIndeterminate = true;
        LauncherUpdateProgressPercent = 0;
        LauncherUpdateBytesText = "";
        LauncherUpdateSpeedText = "";
        StatusMessage = "در حال دانلود و نصب آپدیت لانچر...";
        try
        {
            var progress = new Progress<LauncherUpdateProgress>(ApplyLauncherProgress);
            var started = await _launcherUpdater.DownloadAndApplyAsync(progress);
            if (started) Application.Current.Shutdown();
            else
            {
                IsLauncherUpdateMandatory = false;
                HasLauncherUpdate = false;
                StatusMessage = "لانچر در آخرین نسخه است.";
            }
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(
                ex, "updater", "launcher_update_error", "error",
                $"Launcher self-update failed (current=v{LauncherUpdater.CurrentVersion}, target=v{_pendingLauncherUpdate?.LatestVersion ?? "?"})",
                logBundle: TelemetryService.BuildLauncherLogBundle(includeDownloadLog: false));
            var clean = CleanNetworkError(ex.Message);
            LauncherUpdateError = clean;
            StatusMessage = clean;
        }
        finally
        {
            IsApplyingLauncherUpdate = false;
            LauncherUpdateIsIndeterminate = false;
            LauncherUpdateStageText = "";
            LauncherUpdateBytesText = "";
            LauncherUpdateSpeedText = "";
        }
    }

    private void ShowAvBlockedAlert(string filesText)
    {
        AvAlertDetails = $"فایل(های) زیر در دسترس نیستند یا توسط آنتی‌ویروس/Windows Security مسدود یا حذف شده‌اند:\n\n{filesText}\n\n" +
                         $"لطفاً تاریخچه محافظت (Protection History) آنتی‌ویروس خود را بررسی کنید و اگر به فایل‌ها اطمینان دارید، مسیر پوشه بازی را به‌صورت دستی در آنتی‌ویروس خود استثنا کنید، سپس دکمه «بررسی و تعمیر» را بزنید.";
        IsAvAlertOpen = true;
    }

    private bool IsLowVramOrCompatibilityNative()
    {
        var best = GraphicsPresetService.SelectBestGpu(Hardware);
        if (best != null && best.DedicatedVramBytes > 0 && best.DedicatedVramBytes <= 1050L * 1024L * 1024L)
            return true;
        return _hwRecommendation.Preset == GraphicsPresetId.Potato;
    }

    private DxvkTier ApplyEffectiveRendererRuntime(string gameDir, CpuTier effTier, DxvkTier targetDxvk)
    {
        GameConfigService.ApplyCpuVariantIfPresent(gameDir, effTier);
        if (targetDxvk != DxvkTier.None && !GameConfigService.ApplyDxvkVariantIfPresent(gameDir, targetDxvk))
        {
            // Older installs can still have the primary DXVK DLL without a separate v3 bundle.
            if (targetDxvk == DxvkTier.V3_1)
                GameConfigService.SetNativeD3d9Mode(gameDir, enableNative: false);
            else
                targetDxvk = DxvkTier.None;
        }

        if (targetDxvk == DxvkTier.None)
            GameConfigService.SetNativeD3d9Mode(gameDir, enableNative: true);

        if (!File.Exists(Path.Combine(gameDir, "d3d9.dll")))
        {
            GraphicsPresetService.ApplySafeFallbackOverrides(gameDir, isNativeD3d9: true,
                isLegacyAmd: IsAmdOnlySystem(), isLowVram: IsLowVramOrCompatibilityNative());
            return DxvkTier.None;
        }

        if (targetDxvk == DxvkTier.V2_4 && IsAmdOnlySystem())
            GraphicsPresetService.ApplySafeFallbackOverrides(gameDir, isNativeD3d9: false, isLegacyAmd: true);
        return targetDxvk;
    }

    private DxvkTier ResolveRendererForInstall(string gameDir) =>
        _nativeFallbackGameDir != null && string.Equals(_nativeFallbackGameDir, gameDir, StringComparison.OrdinalIgnoreCase)
            ? DxvkTier.None
            : ResolveEffectiveDxvkTier(Hardware.VulkanReport, gameDir);

    internal static DxvkTier ResolveEffectiveDxvkTier(VulkanCompatibilityReport? report, string gameDir)
    {
        if (report == null) return DxvkTier.V3_1;

        // Crash reports #215–#222 show VK_ERROR_DEVICE_LOST on the GTX 750 Ti with DXVK 3.1.1.
        if (report.IsCompatible && !VulkanProbeService.IsGtx750TiPreferred(report)) return DxvkTier.V3_1;
        if (report.IsDxvk24Compatible && GameConfigService.HasDxvkFallbackBundle(gameDir))
            return DxvkTier.V2_4;
        return DxvkTier.None;
    }

    private bool IsAmdOnlySystem()
    {
        if (Hardware.Gpus.Count == 0) return false;
        return Hardware.Gpus.Any(g => g.VendorId == 0x1002) && !Hardware.Gpus.Any(g => g.VendorId == 0x10DE);
    }

    private void OnSafeModeFallbackSuggested(string reasonCode, string detail)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (!Settings.ForceSafeShadowsOff)
            {
                Settings.ForceSafeShadowsOff = true;
                _settingsStore.Save(Settings);
            }
            try { GameConfigService.SetSafeShadowsOff(Settings.GameInstallDir); } catch { }
            StatusMessage = "برای جلوگیری از کرش درایور AMD، سایه‌های پیشرفته برای اجرای بعدی خودکار خاموش شدند.";
            TelemetryService.Instance.LogLocalOnly("warning", "game", "safe_mode_fallback", $"{reasonCode}: {detail}");
        });
    }

    private void OpenDirectXDownload()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.microsoft.com/en-us/download/details.aspx?id=8109")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = "باز کردن صفحهٔ دریافت DirectX ممکن نشد.";
            TelemetryService.Instance.LogLocalOnly("warning", "launcher", "directx_download_open_failed",
                "Could not open the Microsoft DirectX download page.", ex);
        }
    }

    private void UpdatePrereqDisplay()
    {
        var effDxvk = ResolveRendererForInstall(Settings.GameInstallDir);
        var directXReady = HardwareService.GetMissingLegacyDirectX(Settings.GameInstallDir).Length == 0;
        PrereqsAllOk = Hardware.HasVc2010X86 && directXReady;
        PrereqBadgeText = !PrereqsAllOk ? "نیازمند بررسی"
            : effDxvk == DxvkTier.None ? "آماده (Direct3D 9)" : "همه پیش‌نیازها آماده";
        var vkLabel = effDxvk switch
        {
            DxvkTier.V2_4 => "Vulkan 1.3 (Compat) ✓",
            DxvkTier.V3_1 => Hardware.VulkanReport?.StatusBadgeText ?? "Vulkan ✓",
            _ => "Direct3D 9 Native ✓"
        };
        PrereqDetailText = string.Join("  •  ", new[]
        {
            Hardware.HasVc2010X86 ? "VC++ ✓" : "VC++ ✕",
            directXReady ? "DX9 ✓" : "DX9 ✕",
            vkLabel
        });
    }

    private void RecheckGpuAndVulkan()
    {
        var fresh = _hwService.Detect();
        Hardware.Gpus = fresh.Gpus;
        Hardware.VulkanReport = fresh.VulkanReport;
        Hardware.HasVulkan64Loader = fresh.HasVulkan64Loader;
        Hardware.HasVulkan32Loader = fresh.HasVulkan32Loader;
        Hardware.VulkanAvailable = fresh.VulkanAvailable;
        Hardware.HasVc2010X86 = fresh.HasVc2010X86;
        Hardware.HasD3dx9_41 = fresh.HasD3dx9_41;
        Hardware.HasD3dx9_43 = fresh.HasD3dx9_43;
        _nativeFallbackGameDir = null;
        UpdatePrereqDisplay();
        IsGpuDriverAlertOpen = false;
        StatusMessage = ResolveRendererForInstall(Settings.GameInstallDir) == DxvkTier.None
            ? "بازی با Direct3D 9 اجرا خواهد شد."
            : "بررسی مجدد موفق بود. Vulkan برای اجرای بازی آماده است.";
    }

    private void OnNativeRendererFallbackSuggested(string gameDir, bool deviceLost, string detail)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (!string.Equals(Settings.GameInstallDir, gameDir, StringComparison.OrdinalIgnoreCase)) return;

            _nativeFallbackGameDir = gameDir;
            UpdatePrereqDisplay();
            GpuDriverAlertTitle = "اجرای بازی با Direct3D 9";
            var reason = deviceLost ? "DXVK ارتباط با کارت گرافیک GTX 750 Ti را از دست داد."
                : "DXVK کارت گرافیک سازگار پیدا نکرد.";
            GpuDriverAlertDetails = reason + " اجرای بعدی با Direct3D 9 انجام می‌شود."
                + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $"\n\nجزئیات: {detail}");
            IsGpuDriverAlertOpen = true;
            StatusMessage = "حالت سازگاری Direct3D 9 برای اجرای بعدی آماده است.";
        });
    }

    // --- Gallery / Compare ---
    private void OpenLightbox(GalleryVm? item)
    {
        if (item == null || Gallery.Count == 0) return;
        _lightboxIndex = Gallery.IndexOf(item);
        if (_lightboxIndex < 0) _lightboxIndex = 0;
        SelectedGalleryItem = item;
        LightboxItem = item;
        IsLightboxOpen = true;
    }

    private void StepLightbox(int delta)
    {
        if (Gallery.Count == 0 || _lightboxIndex < 0) return;
        _lightboxIndex = (_lightboxIndex + delta + Gallery.Count) % Gallery.Count;
        SelectedGalleryItem = Gallery[_lightboxIndex];
        LightboxItem = Gallery[_lightboxIndex];
    }

    // --- Tickets ---
    private async Task LoadTicketsAsync()
    {
        if (_session == null) return;
        IsTicketsLoading = true;
        try
        {
            var list = await _api.GetMyTicketsAsync();
            Tickets.Clear();
            foreach (var t in list) Tickets.Add(TicketSummaryVm.FromDto(t));
            SyncSelectedTicketHighlight();
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "ticket", "ticket_list_error", "warning", "Failed to load user tickets", skipIfTransientOffline: true);
            TicketFeedbackIsError = true;
            TicketFeedback = CleanNetworkError(ex.Message);
        }
        finally
        {
            IsTicketsLoading = false;
        }
    }

    private async Task OpenTicketAsync(long id)
    {
        TicketFeedback = "";
        TicketFeedbackIsError = false;
        IsNewTicketMode = false;
        IsTicketDetailLoading = true;
        foreach (var t in Tickets) t.IsSelected = t.Id == id;
        try
        {
            var dto = await _api.GetTicketDetailAsync(id);
            SelectedTicket = dto != null ? TicketDetailVm.FromDto(dto) : null;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "ticket", "ticket_detail_error", "warning", $"Failed to open ticket #{id}", skipIfTransientOffline: true);
            TicketFeedbackIsError = true;
            TicketFeedback = CleanNetworkError(ex.Message);
        }
        finally
        {
            IsTicketDetailLoading = false;
            ScrollChatToBottomRequested?.Invoke();
        }
    }

    private void PickAttachment()
    {
        var dlg = new OpenFileDialog { Filter = "Images (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp" };
        if (dlg.ShowDialog() == true) NewTicketAttachment = dlg.FileName;
    }

    private async Task SubmitTicketAsync()
    {
        TicketFeedback = "";
        TicketFeedbackIsError = false;
        if (_session == null) { IsAuthOverlayOpen = true; return; }
        if (NewTicketTitle.Trim().Length < 3 || NewTicketBody.Trim().Length < 5)
        {
            TicketFeedbackIsError = true;
            TicketFeedback = "لطفاً عنوان و متن کامل تیکت را وارد کنید.";
            return;
        }
        IsTicketSending = true;
        try
        {
            string? sysInfo = AttachSystemLog
                ? _hwService.BuildDiagnosticReport(Hardware, Settings.GameInstallDir, InstalledVersionText, LauncherUpdater.CurrentVersion)
                : null;
            var res = await _api.CreateTicketAsync(NewTicketTitle.Trim(), NewTicketCategory, NewTicketBody.Trim(), sysInfo, NewTicketAttachment);
            if (!res.Ok)
            {
                TicketFeedbackIsError = true;
                TicketFeedback = CleanNetworkError(res.Error ?? "خطا در ثبت تیکت.");
                return;
            }
            TicketFeedbackIsError = false;
            TicketFeedback = $"تیکت #{res.Id} با موفقیت ثبت شد.";
            NewTicketTitle = ""; NewTicketBody = ""; NewTicketAttachment = "";
            await LoadTicketsAsync();
            await OpenTicketAsync(res.Id);
        }
        finally
        {
            IsTicketSending = false;
        }
    }

    private async Task SendReplyAsync()
    {
        if (SelectedTicket == null || string.IsNullOrWhiteSpace(ReplyBody)) return;
        IsTicketSending = true;
        TicketFeedback = "";
        TicketFeedbackIsError = false;
        try
        {
            var res = await _api.ReplyTicketAsync(SelectedTicket.Id, ReplyBody.Trim(), null);
            if (!res.Ok)
            {
                TicketFeedbackIsError = true;
                TicketFeedback = CleanNetworkError(res.Error ?? "خطا در ارسال پاسخ.");
                return;
            }
            ReplyBody = "";
            var ticketId = SelectedTicket.Id;
            await OpenTicketAsync(ticketId);
            await LoadTicketsAsync();
        }
        finally
        {
            IsTicketSending = false;
        }
    }

    // --- Settings ---
    private void BrowseInstallDir()
    {
        var dlg = new OpenFolderDialog { Title = "انتخاب پوشه نصب بازی Stronghold Legends" };
        if (dlg.ShowDialog() == true)
            SettingInstallDir = dlg.FolderName;
    }

    private void OpenGameSettingsModal()
    {
        LoadGameConfigIntoUi();
        InitDisplayOptionsFromSettings();
        RefreshGraphicsUiFromSettings();
        SettingCpuTierIndex = (int)Settings.SelectedCpuTier;
        IsGameSettingsModalOpen = true;
    }

    private void SaveGameSettingsModal()
    {
        Settings.SelectedCpuTier = (CpuTier)Math.Clamp(SettingCpuTierIndex, 0, 3);
        Settings.UseCustomRelayOverride = SettingUseCustomRelayOverride;
        SaveDisplaySettingsFromModal();
        RefreshHardwareRecommendation();
        SaveGraphicsSettingsFromModal();
        _settingsStore.Save(Settings);

        var effTier = _hwService.ResolveEffectiveTier(Settings.SelectedCpuTier, Hardware);
        CpuTierBadge = effTier switch
        {
            CpuTier.Avx512 => "AVX-512",
            CpuTier.Avx2 => "AVX2",
            _ => "SSE2"
        };

        if (!string.IsNullOrWhiteSpace(Settings.GameInstallDir) && Directory.Exists(Settings.GameInstallDir))
        {
            var useRemote = !Settings.UseCustomRelayOverride && Settings.CachedRemoteRelay != null &&
                            !string.IsNullOrWhiteSpace(Settings.CachedRemoteRelay.RelayServer);
            try
            {
                _gameCfgService.Write(Settings.GameInstallDir, new GameConfigValues
                {
                    Language = SettingPersianLang ? "fa" : "en",
                    ShowDxvkHud = SettingDxvkHud,
                    Difficulty = SettingDifficulty,
                    MultiplayerMode = SettingMpMode,
                    PeerIp = SettingPeerIp,
                    Port = SettingPort,
                    RelayServer = useRemote ? Settings.CachedRemoteRelay!.RelayServer : SettingRelayServer,
                    RelayProto = useRemote ? Settings.CachedRemoteRelay!.RelayProto : SettingRelayProto,
                    RelayTcpPort = useRemote ? Settings.CachedRemoteRelay!.RelayTcpPort : SettingRelayTcpPort,
                    RelayRoom = useRemote ? (Settings.CachedRemoteRelay!.RelayRoom ?? "") : SettingRelayRoom,
                    RelayKey = useRemote ? (Settings.CachedRemoteRelay!.RelayKey ?? "") : SettingRelayKey,
                    ConfiguredCpuTier = Settings.SelectedCpuTier
                }, effTier);
            }
            catch (Exception ex)
            {
                TelemetryService.Instance.ReportException(ex, "config", "game_config_write_error", "error", $"Failed writing game config to '{Settings.GameInstallDir}'");
                IsGameSettingsModalOpen = false;
                StatusMessage = $"خطا در ذخیره تنظیمات بازی: {ex.Message}";
                return;
            }
        }

        IsGameSettingsModalOpen = false;
        StatusMessage = "تنظیمات بازی با موفقیت ذخیره و اعمال شد.";
    }

    private void SaveSettings()
    {
        var oldEffectiveUrl = _api.BaseUrl;
        Settings.ServerBaseUrl = SettingServerUrl.Trim().TrimEnd('/');
        Settings.OfflineMode = SettingOfflineMode;
        OfflineMode.Enabled = Settings.OfflineMode;
#if DEBUG
        Settings.UseLocalServerInDebug = SettingUseLocalServer;
        Settings.LocalServerBaseUrl = string.IsNullOrWhiteSpace(SettingLocalServerUrl)
            ? "http://localhost:10507"
            : SettingLocalServerUrl.Trim().TrimEnd('/');
#endif
        var newInstallDir = SettingInstallDir.Trim();
        var installDirChanged = DidInstallDirChange(Settings.GameInstallDir, newInstallDir);
        Settings.GameInstallDir = newInstallDir;
        if (installDirChanged)
        {
            Settings.InstalledGameVersion = string.Empty;
            Settings.NeedsGameVerify = true;
            _hasGameUpdate = false;
            HasMandatoryGameUpdate = false;
            GameUpdateNotice = "";
            _hasResumableDownload = false;
        }
        Settings.MaxConcurrentDownloads = Math.Clamp(SettingConcurrency, 1, 16);
        Settings.BandwidthLimitBytesPerSec = Math.Max(0, SettingBandwidthMbps) * 1024L * 1024L;
        Settings.AutoBuildCachesAfterUpdate = true;
        Settings.RequireManifestSignature = true;
        Settings.ManifestPublicKeyBase64 = ApiClient.EmbeddedManifestPublicKey;
        try
        {
            _settingsStore.Save(Settings);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "config", "settings_save_error", "error", "Failed to save launcher settings.json");
            SettingsSavedToast = $"خطا در ذخیره تنظیمات: {ex.Message}";
            return;
        }
        _api.UpdateConfig(Settings, _session?.Token);
        OnPropertyChanged(nameof(ServerStatusLabel));
        TelemetryService.Instance.TriggerFlush(delayNow: false);

        RefreshLocalGameState();
        var serverChanged = !string.Equals(oldEffectiveUrl, _api.BaseUrl, StringComparison.OrdinalIgnoreCase);
        SettingsSavedToast = installDirChanged
            ? "مسیر بازی تغییر کرد — پیش از اجرا، فایل‌های بازی بررسی می‌شوند."
            : (serverChanged
                ? $"تنظیمات ذخیره شد — در حال اتصال به {_api.BaseUrl}..."
                : "تنظیمات لانچر با موفقیت ذخیره شد.");
        if (serverChanged)
            _ = InitializeOnlineAsync();
    }

    private void OpenDiagZipFolder()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(DiagModalZipPath) && File.Exists(DiagModalZipPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{DiagModalZipPath}\"") { UseShellExecute = true });
                return;
            }
            if (Directory.Exists(ManualDiagnosticsService.LocalExportsDir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ManualDiagnosticsService.LocalExportsDir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private async Task SendDiagnosticsAsync()
    {
        if (_isSendingDiagnostics) return;
        IsSendingDiagnostics = true;
        IsDiagModalOpen = true;
        DiagModalOutcome = "sending";
        DiagModalTitle = "در حال ارسال گزارش کامل عیب‌یابی";
        DiagModalStatusText = "در حال آماده‌سازی فایل‌ها...";
        DiagModalDetailText = "تمام بنچمارک‌ها، فایل‌های خلاصه، لاگ‌های بازی و لانچر، تنظیمات پاک‌سازی‌شده و رویدادهای سیستم جمع‌آوری و فشرده می‌شوند.";
        DiagModalReceiptText = "";
        DiagModalSizeText = "";
        DiagModalZipPath = "";
        SettingsSavedToast = "در حال جمع‌آوری و ارسال بسته کامل عیب‌یابی...";

        try
        {
            var effPreset = Settings.SelectedGraphicsPreset == GraphicsPresetId.Auto
                ? _hwRecommendation.Preset
                : Settings.SelectedGraphicsPreset;
            var effTier = _hwService.ResolveEffectiveTier(Settings.SelectedCpuTier, Hardware);
            var statusProg = new Progress<string>(msg => DiagModalStatusText = msg);

            var res = await ManualDiagnosticsService.CollectAndUploadAsync(
                api: _api,
                gameDir: Settings.GameInstallDir,
                hw: Hardware,
                settings: Settings,
                cpuTier: effTier,
                effectivePreset: effPreset,
                recommendation: _hwRecommendation,
                gameVersion: Settings.InstalledGameVersion,
                username: _session?.Username,
                deviceId: TelemetryService.Instance.DeviceId,
                statusProgress: statusProg);

            DiagModalZipPath = res.LocalZipPath ?? "";
            DiagModalSizeText = res.CompressedZipBytes > 0
                ? $"حجم خام: {ManualDiagnosticsService.FormatBytesCompact(res.RawBytes)}  •  فشرده (ZIP): {ManualDiagnosticsService.FormatBytesCompact(res.CompressedZipBytes)}"
                : $"حجم خام: {ManualDiagnosticsService.FormatBytesCompact(res.RawBytes)}";

            var countsText = $"بنچمارک: {res.BenchmarkCount} (در صف: {res.PendingBenchmarkCount})  •  خلاصه: {res.SummaryCount}  •  دیسینک: {res.DesyncCount}";

            if (res.Outcome == ManualDiagOutcome.Success)
            {
                DiagModalOutcome = "success";
                DiagModalTitle = "گزارش عیب‌یابی با موفقیت ارسال شد";
                DiagModalStatusText = $"سرور دریافت بسته را تایید کرد (شناسه #{res.CaptureId}).";
                DiagModalReceiptText = $"شناسه سرور: #{res.CaptureId}  •  {res.SavedFiles} از {res.ExpectedFiles} فایل ثبت شد";
                DiagModalDetailText = countsText + "\nیک نسخه فشرده (ZIP) هم برای دسترسی شما روی سیستم ذخیره شده است.";
                SettingsSavedToast = $"گزارش عیب‌یابی روی سرور ثبت شد (#{res.CaptureId} — {res.SavedFiles} فایل).";
            }
            else if (res.Outcome == ManualDiagOutcome.Partial)
            {
                DiagModalOutcome = "partial";
                DiagModalTitle = "ارسال ناقص انجام شد";
                DiagModalStatusText = res.ErrorMessage ?? $"فقط {res.SavedFiles} از {res.ExpectedFiles} فایل ثبت شد.";
                DiagModalReceiptText = $"شناسه سرور: #{res.CaptureId}  •  {res.SavedFiles} از {res.ExpectedFiles} فایل ثبت شد";
                DiagModalDetailText = countsText + "\nتمام فایل‌ها در نسخه ZIP محلی کامل هستند؛ می‌توانید دوباره تلاش کنید یا فایل ZIP را دستی ارسال کنید.";
                SettingsSavedToast = $"ارسال ناقص: فقط {res.SavedFiles}/{res.ExpectedFiles} فایل ثبت شد (#{res.CaptureId}).";
            }
            else
            {
                DiagModalOutcome = "failed";
                DiagModalTitle = "ارسال عیب‌یابی ناموفق بود!";
                DiagModalStatusText = res.ErrorMessage ?? "ارتباط با سرور برقرار نشد و فایلی روی سرور ثبت نگردید.";
                DiagModalReceiptText = $"وضعیت سرور: ثبت نشد (0 از {res.ExpectedFiles} فایل)";
                DiagModalDetailText = countsText + (string.IsNullOrEmpty(res.LocalZipPath)
                    ? "\nلطفاً اینترنت را بررسی کنید و دوباره تلاش کنید."
                    : "\nنگران نباشید؛ نسخه کامل فشرده (ZIP) روی سیستم ذخیره شد. می‌توانید «تلاش مجدد» را بزنید یا فایل ZIP را دستی بفرستید.");
                SettingsSavedToast = $"ارسال عیب‌یابی ناموفق بود: {DiagModalStatusText}";
            }
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "launcher", "manual_diag_error", "Failed manual diagnostic upload", ex);
            DiagModalOutcome = "failed";
            DiagModalTitle = "ارسال عیب‌یابی ناموفق بود!";
            DiagModalStatusText = $"خطای غیرمنتظره: {ex.Message}";
            DiagModalReceiptText = "وضعیت سرور: ثبت نشد";
            DiagModalDetailText = "هیچ تاییدیه‌ای از سرور دریافت نشد. لطفاً دوباره تلاش کنید.";
            SettingsSavedToast = $"خطا در ارسال عیب‌یابی: {ex.Message}";
        }
        finally
        {
            IsSendingDiagnostics = false;
        }
    }

    private void SyncReplayRuntimeConfig()
    {
        try
        {
            ReplayFileService.WriteRuntimeConfig(
                Settings.GameInstallDir,
                _api.BaseUrl,
                _session?.Username,
                IsAdmin && Settings.RecordLocalForTest,
                Settings.InstalledGameVersion);
        }
        catch { }
    }

    private void OpenReplaysModal()
    {
        ReplayStatusText = "";
        ReplayTabIndex = 0;
        IsReplaysModalOpen = true;
        _ = RefreshReplaysAsync();
    }

    private async Task RefreshReplaysAsync()
    {
        LocalReplays.Clear();
        foreach (var item in ReplayFileService.ScanLocalReplays(Settings.GameInstallDir))
            LocalReplays.Add(item);

        IsServerReplaysLoading = true;
        OnPropertyChanged(nameof(NoServerReplays));
        ServerReplays.Clear();
        try
        {
            var isAdmin = string.Equals(_session?.Role, "admin", StringComparison.OrdinalIgnoreCase);
            var (ok, err, items) = await _api.GetServerReplaysAsync(isAdmin);
            var dir = ReplayFileService.GetReplaysDir(Settings.GameInstallDir);
            if (ok)
            {
                foreach (var dto in items)
                {
                    var safeName = string.Join("_", dto.MatchUid.Split(Path.GetInvalidFileNameChars())) + ".shlr";
                    var localPath = Path.Combine(dir, safeName);
                    var downloaded = File.Exists(localPath) && new FileInfo(localPath).Length > 0;
                    ServerReplays.Add(ServerReplayVm.FromDto(dto, downloaded));
                }
            }
            else if (!string.IsNullOrWhiteSpace(err))
            {
                ReplayStatusText = $"لیست سرور در دسترس نیست ({err}) — فایل‌های محلی آماده پخش هستند.";
            }
        }
        finally
        {
            IsServerReplaysLoading = false;
            OnPropertyChanged(nameof(NoServerReplays));
        }
    }

    private void OpenReplaysFolder()
    {
        try
        {
            var dir = ReplayFileService.GetReplaysDir(Settings.GameInstallDir);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ReplayStatusText = $"خطا در باز کردن پوشه: {ex.Message}";
        }
    }

    private void DeleteLocalReplay(LocalReplayInfo info)
    {
        try
        {
            if (File.Exists(info.FullPath)) File.Delete(info.FullPath);
            LocalReplays.Remove(info);
            ReplayStatusText = $"فایل {info.FileName} حذف شد.";
        }
        catch (Exception ex)
        {
            ReplayStatusText = $"خطا در حذف فایل: {ex.Message}";
        }
    }

    private void PickAndPlayReplayFile()
    {
        var dir = ReplayFileService.GetReplaysDir(Settings.GameInstallDir);
        var dlg = new OpenFileDialog
        {
            Title = "انتخاب فایل بازپخش Stronghold Legends",
            Filter = "Stronghold Legends Replay (*.shlr)|*.shlr|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(dir) ? dir : Settings.GameInstallDir
        };
        if (dlg.ShowDialog() == true)
            _ = LaunchReplayAsync(dlg.FileName);
    }

    private async Task DownloadAndPlayServerReplayAsync(ServerReplayVm vm)
    {
        if (vm.IsDownloading) return;
        try
        {
            var dir = ReplayFileService.GetReplaysDir(Settings.GameInstallDir);
            Directory.CreateDirectory(dir);
            var safeName = string.Join("_", vm.MatchUid.Split(Path.GetInvalidFileNameChars())) + ".shlr";
            var dest = Path.Combine(dir, safeName);
            if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
            {
                vm.IsDownloading = true;
                ReplayStatusText = $"در حال دانلود {vm.Title}...";
                var isAdmin = string.Equals(_session?.Role, "admin", StringComparison.OrdinalIgnoreCase);
                var (ok, err) = await _api.DownloadReplayAsync(vm.Id, isAdmin, dest);
                if (!ok)
                {
                    ReplayStatusText = $"خطا در دانلود بازپخش: {err}";
                    return;
                }
                vm.IsDownloaded = true;
                LocalReplays.Clear();
                foreach (var item in ReplayFileService.ScanLocalReplays(Settings.GameInstallDir))
                    LocalReplays.Add(item);
            }
            else
            {
                vm.IsDownloaded = true;
            }
            await LaunchReplayAsync(dest);
        }
        catch (Exception ex)
        {
            ReplayStatusText = $"خطا در دانلود/اجرا: {ex.Message}";
        }
        finally
        {
            vm.IsDownloading = false;
        }
    }

    private async Task LaunchReplayAsync(string shlrPath)
    {
        if (!File.Exists(shlrPath))
        {
            ReplayStatusText = "فایل بازپخش یافت نشد.";
            return;
        }
        var exePath = Path.Combine(Settings.GameInstallDir, "StrongholdLegends.exe");
        if (!File.Exists(exePath))
        {
            ReplayStatusText = "فایل StrongholdLegends.exe در پوشه بازی یافت نشد.";
            return;
        }
        try
        {
            ReplayFileService.WritePlaybackRequest(Settings.GameInstallDir, shlrPath);
            ReplayStatusText = "در حال اجرای بازپخش در بازی...";
            var launched = await LaunchGameAsync();
            if (!launched)
            {
                ReplayStatusText = StatusMessage;
                return;
            }
            IsReplaysModalOpen = false;
            StatusMessage = $"در حال پخش بازپخش: {Path.GetFileName(shlrPath)} (Space: توقف | 1-5: سرعت | R: از ابتدا | H: مخفی‌کردن نوار)";
        }
        catch (Exception ex)
        {
            ReplayStatusText = $"خطا در شروع پخش: {ex.Message}";
        }
    }
}
