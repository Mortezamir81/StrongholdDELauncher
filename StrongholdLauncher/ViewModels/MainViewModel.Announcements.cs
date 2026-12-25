using System.Collections.ObjectModel;
using System.Windows.Threading;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Services;

namespace StrongholdLauncher.ViewModels;

public sealed class AnnouncementVm : ObservableObject
{
    private bool _isUnread;

    public long Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public string Category { get; init; } = "news";
    public string CategoryLabel { get; init; } = "خبر";
    public string CategoryBg { get; init; } = "#2A2212";
    public string CategoryBorder { get; init; } = "#D4A54A";
    public string CategoryFg { get; init; } = "#F3D98B";
    public bool IsPinned { get; init; }
    public string PublishedShamsi { get; init; } = string.Empty;

    public bool IsUnread
    {
        get => _isUnread;
        set => SetProperty(ref _isUnread, value);
    }

    public static AnnouncementVm FromDto(AnnouncementItemDto dto, bool isUnread)
    {
        var cat = (dto.Category ?? "news").Trim().ToLowerInvariant();
        var (label, bg, border, fg) = cat switch
        {
            "update" => ("آپدیت", "#10243F", "#3B82F6", "#93C5FD"),
            "event" => ("رویداد", "#231538", "#8B5CF6", "#D8B4FE"),
            "warning" => ("هشدار", "#33210B", "#F59E0B", "#FDE68A"),
            "maintenance" => ("تعمیرات", "#321316", "#EF4444", "#FCA5A5"),
            _ => ("خبر", "#2A2212", "#D4A54A", "#F3D98B")
        };

        var ts = !string.IsNullOrWhiteSpace(dto.PublishedUtc) ? dto.PublishedUtc : dto.CreatedUtc;
        return new AnnouncementVm
        {
            Id = dto.Id,
            Title = dto.Title,
            Body = dto.Body,
            Category = cat,
            CategoryLabel = label,
            CategoryBg = bg,
            CategoryBorder = border,
            CategoryFg = fg,
            IsPinned = dto.IsPinned,
            IsUnread = isUnread,
            PublishedShamsi = PersianDateHelper.FormatUtcToLocalShamsi(ts, includeTime: true)
        };
    }
}

public sealed partial class MainViewModel
{
    private DispatcherTimer? _announcementsTimer;
    private bool _isAnnouncementsModalOpen;
    private bool _isAnnouncementsLoading;
    private int _unreadAnnouncementsCount;
    private string _announcementsStatusText = string.Empty;
    private bool _announcementsLoadedOnce;
    private long _dismissedCalloutId;

    public ObservableCollection<AnnouncementVm> Announcements { get; } = [];

    public bool IsAnnouncementsModalOpen
    {
        get => _isAnnouncementsModalOpen;
        set
        {
            if (SetProperty(ref _isAnnouncementsModalOpen, value))
                NotifyAnnouncementCalloutChanged();
        }
    }

    public bool IsAnnouncementsLoading
    {
        get => _isAnnouncementsLoading;
        set
        {
            if (SetProperty(ref _isAnnouncementsLoading, value))
                OnPropertyChanged(nameof(HasNoAnnouncements));
        }
    }

    public int UnreadAnnouncementsCount
    {
        get => _unreadAnnouncementsCount;
        private set
        {
            if (SetProperty(ref _unreadAnnouncementsCount, value))
            {
                OnPropertyChanged(nameof(HasUnreadAnnouncements));
                OnPropertyChanged(nameof(UnreadBadgeText));
                OnPropertyChanged(nameof(AnnouncementsHeaderSubtitle));
            }
        }
    }

    public bool HasUnreadAnnouncements => _unreadAnnouncementsCount > 0;
    public string UnreadBadgeText => _unreadAnnouncementsCount > 99 ? "99+" : _unreadAnnouncementsCount.ToString();
    public bool HasNoAnnouncements => !_isAnnouncementsLoading && Announcements.Count == 0;

    public string AnnouncementsHeaderSubtitle => _unreadAnnouncementsCount > 0
        ? $"{_unreadAnnouncementsCount} اعلان خوانده‌نشده از تیم توسعه"
        : "تمام اخبار و اطلاعیه‌ها را خوانده‌اید";

    public string AnnouncementsStatusText
    {
        get => _announcementsStatusText;
        set => SetProperty(ref _announcementsStatusText, value);
    }

    public AnnouncementVm? LatestUnreadOrPinnedAnnouncement
        => Announcements.FirstOrDefault(a => a.IsUnread) ?? Announcements.FirstOrDefault(a => a.IsPinned);

    public AnnouncementVm? LatestUnreadAnnouncement
        => Announcements.FirstOrDefault(a => a.IsUnread);

    public bool ShowAnnouncementCallout
        => HasUnreadAnnouncements
           && !IsAnnouncementsModalOpen
           && LatestUnreadAnnouncement is { } latest
           && latest.Id != _dismissedCalloutId;

    public string AnnouncementCalloutHeading => _unreadAnnouncementsCount <= 1
        ? "اعلان جدید داری!"
        : $"{_unreadAnnouncementsCount} اعلان جدید داری!";

    public string AnnouncementCalloutTitle => LatestUnreadAnnouncement?.Title ?? string.Empty;
    public string AnnouncementCalloutCategory => LatestUnreadAnnouncement?.CategoryLabel ?? string.Empty;
    public string AnnouncementCalloutCatBg => LatestUnreadAnnouncement?.CategoryBg ?? "#2A2212";
    public string AnnouncementCalloutCatBorder => LatestUnreadAnnouncement?.CategoryBorder ?? "#D4A54A";
    public string AnnouncementCalloutCatFg => LatestUnreadAnnouncement?.CategoryFg ?? "#F3D98B";

    public bool HasAnnouncementTeaser => LatestUnreadOrPinnedAnnouncement != null;
    public string AnnouncementTeaserTitle => LatestUnreadOrPinnedAnnouncement?.Title ?? string.Empty;
    public string AnnouncementTeaserCategory => LatestUnreadOrPinnedAnnouncement?.CategoryLabel ?? string.Empty;

    public RelayCommand OpenAnnouncementsCommand { get; private set; } = null!;
    public RelayCommand CloseAnnouncementsCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshAnnouncementsCommand { get; private set; } = null!;
    public RelayCommand MarkAllAnnouncementsReadCommand { get; private set; } = null!;
    public RelayCommand MarkAnnouncementReadCommand { get; private set; } = null!;
    public RelayCommand DismissAnnouncementCalloutCommand { get; private set; } = null!;

    private void NotifyAnnouncementCalloutChanged()
    {
        OnPropertyChanged(nameof(LatestUnreadOrPinnedAnnouncement));
        OnPropertyChanged(nameof(LatestUnreadAnnouncement));
        OnPropertyChanged(nameof(ShowAnnouncementCallout));
        OnPropertyChanged(nameof(AnnouncementCalloutHeading));
        OnPropertyChanged(nameof(AnnouncementCalloutTitle));
        OnPropertyChanged(nameof(AnnouncementCalloutCategory));
        OnPropertyChanged(nameof(AnnouncementCalloutCatBg));
        OnPropertyChanged(nameof(AnnouncementCalloutCatBorder));
        OnPropertyChanged(nameof(AnnouncementCalloutCatFg));
        OnPropertyChanged(nameof(HasAnnouncementTeaser));
        OnPropertyChanged(nameof(AnnouncementTeaserTitle));
        OnPropertyChanged(nameof(AnnouncementTeaserCategory));
    }

    private void InitializeAnnouncementsSubsystem(bool skipOnlineInit)
    {
        Settings.ReadAnnouncementIds ??= [];

        OpenAnnouncementsCommand = new RelayCommand(OpenAnnouncementsModal);
        CloseAnnouncementsCommand = new RelayCommand(() => IsAnnouncementsModalOpen = false);
        RefreshAnnouncementsCommand = new AsyncRelayCommand(RefreshAnnouncementsAsync);
        MarkAllAnnouncementsReadCommand = new RelayCommand(MarkAllAnnouncementsRead, () => _unreadAnnouncementsCount > 0);
        MarkAnnouncementReadCommand = new RelayCommand(o =>
        {
            if (o is AnnouncementVm vm) MarkAnnouncementRead(vm);
        });
        DismissAnnouncementCalloutCommand = new RelayCommand(() =>
        {
            if (LatestUnreadAnnouncement is { } latest)
                _dismissedCalloutId = latest.Id;
            NotifyAnnouncementCalloutChanged();
        });

        Announcements.CollectionChanged += (_, _) => NotifyAnnouncementCalloutChanged();

        if (!skipOnlineInit)
        {
            _announcementsTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(5)
            };
            _announcementsTimer.Tick += async (_, _) =>
            {
                if (!IsAnnouncementsLoading)
                    await RefreshAnnouncementsAsync();
            };
            _announcementsTimer.Start();
        }
        else
        {
            SeedPreviewAnnouncements();
        }
    }

    private void OpenAnnouncementsModal()
    {
        IsAnnouncementsModalOpen = true;
        if (!_announcementsLoadedOnce)
            _ = RefreshAnnouncementsAsync();
    }

    private async Task RefreshAnnouncementsAsync()
    {
        if (IsAnnouncementsLoading) return;
        IsAnnouncementsLoading = true;
        AnnouncementsStatusText = string.Empty;
        try
        {
            var items = await _api.GetAnnouncementsAsync(30);
            if (items == null)
            {
                if (Announcements.Count == 0)
                    AnnouncementsStatusText = "در حال حاضر امکان دریافت اعلانات از سرور وجود ندارد.";
                return;
            }

            _announcementsLoadedOnce = true;
            ApplyAnnouncements(items);
        }
        finally
        {
            IsAnnouncementsLoading = false;
        }
    }

    private void ApplyAnnouncements(List<AnnouncementItemDto> items)
    {
        var readSet = new HashSet<long>(Settings.ReadAnnouncementIds ?? []);
        Announcements.Clear();
        int unread = 0;

        foreach (var dto in items.Where(x => x.IsActive))
        {
            bool isUnread = !readSet.Contains(dto.Id);
            if (isUnread) unread++;
            Announcements.Add(AnnouncementVm.FromDto(dto, isUnread));
        }

        UnreadAnnouncementsCount = unread;
        MarkAllAnnouncementsReadCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasNoAnnouncements));
        NotifyAnnouncementCalloutChanged();
    }

    private void MarkAnnouncementRead(AnnouncementVm vm)
    {
        if (!vm.IsUnread) return;
        vm.IsUnread = false;
        Settings.ReadAnnouncementIds ??= [];
        if (!Settings.ReadAnnouncementIds.Contains(vm.Id))
        {
            Settings.ReadAnnouncementIds.Add(vm.Id);
            if (Settings.ReadAnnouncementIds.Count > 300)
                Settings.ReadAnnouncementIds = Settings.ReadAnnouncementIds.TakeLast(300).ToList();
            try { _settingsStore.Save(Settings); } catch { }
        }
        UnreadAnnouncementsCount = Announcements.Count(a => a.IsUnread);
        MarkAllAnnouncementsReadCommand.RaiseCanExecuteChanged();
        NotifyAnnouncementCalloutChanged();
    }

    private void MarkAllAnnouncementsRead()
    {
        if (Announcements.Count == 0) return;
        Settings.ReadAnnouncementIds ??= [];
        var set = new HashSet<long>(Settings.ReadAnnouncementIds);
        bool changed = false;

        foreach (var a in Announcements)
        {
            if (a.IsUnread) { a.IsUnread = false; changed = true; }
            if (set.Add(a.Id)) changed = true;
        }

        if (changed)
        {
            Settings.ReadAnnouncementIds = set.OrderBy(x => x).TakeLast(300).ToList();
            try { _settingsStore.Save(Settings); } catch { }
        }

        UnreadAnnouncementsCount = 0;
        MarkAllAnnouncementsReadCommand.RaiseCanExecuteChanged();
        NotifyAnnouncementCalloutChanged();
    }

    private void SeedPreviewAnnouncements()
    {
        ApplyAnnouncements([
            new AnnouncementItemDto
            {
                Id = 9001,
                Title = "آپدیت گرافیکی و چندمانیتوره v1.0.10 در راه است!",
                Body = "دوستان عزیز، نسخه جدید شامل تنظیم هوشمند کیفیت گرافیک بر اساس سخت‌افزار و پشتیبانی کامل از مانیتورهای متعدد با PerMonitorV2 به‌زودی منتشر می‌شود. آماده باشید!",
                Category = "update",
                IsPinned = true,
                IsActive = true,
                PublishedUtc = DateTime.UtcNow.AddHours(-2).ToString("O")
            },
            new AnnouncementItemDto
            {
                Id = 9002,
                Title = "زمان‌بندی مسابقات آخر هفته",
                Body = "تورنمنت دوستانه ۲v۲ این هفته جمعه ساعت ۲۱:۰۰ برگزار می‌شود. حتماً لانچر خود را قبل از شروع به‌روز نگه دارید.",
                Category = "event",
                IsPinned = false,
                IsActive = true,
                PublishedUtc = DateTime.UtcNow.AddDays(-1).ToString("O")
            }
        ]);
    }
}
