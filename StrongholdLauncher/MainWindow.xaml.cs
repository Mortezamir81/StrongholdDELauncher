using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StrongholdLauncher.ViewModels;

namespace StrongholdLauncher;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(skipOnlineInit: App.PreviewOutputDir != null);
        _vm.ScrollChatToBottomRequested += () =>
            Dispatcher.InvokeAsync(() => ChatScrollViewer?.ScrollToEnd(), DispatcherPriority.Loaded);
        DataContext = _vm;

        if (App.PreviewOutputDir != null)
            Loaded += async (_, _) => await RenderPreviewsAndExitAsync(App.PreviewOutputDir);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowProc);
        };
        StateChanged += (_, _) =>
        {
            RootFrame.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
            _vm.OnWindowPresenceChanged(IsActive, WindowState == WindowState.Minimized);
        };
        Activated += (_, _) => _vm.OnWindowPresenceChanged(true, WindowState == WindowState.Minimized);
        Deactivated += (_, _) => _vm.OnWindowPresenceChanged(false, WindowState == WindowState.Minimized);
    }

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int left; public int top; public int right; public int bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint ptReserved;
        public NativePoint ptMaxSize;
        public NativePoint ptMaxPosition;
        public NativePoint ptMinTrackSize;
        public NativePoint ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref mi))
                {
                    var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                    var rcWork = mi.rcWork;
                    var rcMon = mi.rcMonitor;
                    mmi.ptMaxPosition.x = Math.Abs(rcWork.left - rcMon.left);
                    mmi.ptMaxPosition.y = Math.Abs(rcWork.top - rcMon.top);
                    mmi.ptMaxSize.x = Math.Abs(rcWork.right - rcWork.left);
                    mmi.ptMaxSize.y = Math.Abs(rcWork.bottom - rcWork.top);
                    Marshal.StructureToPtr(mmi, lParam, fDeleteOld: true);
                    handled = true;
                }
            }
        }
        return IntPtr.Zero;
    }

    private async Task RenderPreviewsAndExitAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        await Task.Delay(150);

        async Task Snap(string name)
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Task.Delay(100);
            var w = (int)Math.Ceiling(RootFrame.ActualWidth > 0 ? RootFrame.ActualWidth : Width);
            var h = (int)Math.Ceiling(RootFrame.ActualHeight > 0 ? RootFrame.ActualHeight : Height);
            // RenderTargetBitmap mirrors visually when parent Window has FlowDirection=RightToLeft;
            // un-mirror via DrawingVisual so the PNG matches the real on-screen pixels 1:1.
            var raw = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            raw.Render(RootFrame);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                if (FlowDirection == FlowDirection.RightToLeft)
                {
                    dc.PushTransform(new ScaleTransform(-1, 1, w / 2.0, h / 2.0));
                    dc.DrawImage(raw, new Rect(0, 0, w, h));
                    dc.Pop();
                }
                else
                {
                    dc.DrawImage(raw, new Rect(0, 0, w, h));
                }
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(outDir, name));
            enc.Save(fs);
        }

        _vm.SelectedTabIndex = 0;
        _vm.IsAuthOverlayOpen = false;
        _vm.IsInstallModalOpen = false;
        await Snap("home.png");

        _vm.IsAnnouncementsModalOpen = true;
        await Snap("announcements.png");
        _vm.IsAnnouncementsModalOpen = false;

        var mediaDir = @"H:\Projects\AppUpdaterApi\AppUpdaterApi\GameRepo\strongholdlegends\media";
        if (Directory.Exists(mediaDir))
        {
            _vm.Comparisons.Clear();
            // First load 2.22:1 HUD card, then immediately switch to 16:9 keep WITHOUT moving the handle -> proves pixel-exact split!
            _vm.Comparisons.Add(new CompareVm
            {
                Title = "HUD پایین صفحه",
                Category = "HUD",
                BeforeUrl = Path.Combine(mediaDir, "hud_bottom_before.jpg"),
                AfterUrl = Path.Combine(mediaDir, "hud_bottom_after.jpg")
            });
            _vm.Comparisons.Add(new CompareVm
            {
                Title = "برجک و ساختمان‌های نزدیک",
                Category = "معماری و قلعه",
                Description = "تست تعویض خودکار جداکننده وسط پس از تغییر نسبت تصویر (2.22:1 به 16:9).",
                BeforeUrl = Path.Combine(mediaDir, "cmp2_keep_before.jpg"),
                AfterUrl = Path.Combine(mediaDir, "cmp2_keep_after.jpg")
            });
            _vm.SelectedComparison = _vm.Comparisons[0];
            _vm.SelectedTabIndex = 1;
            CompareSlider.SetSplitRatio(0.50);
            await Snap("compare_hud.png");
            _vm.SelectedComparison = _vm.Comparisons[1];
            await Snap("compare_after_switch.png");
        }

        _vm.OpenInstallModal();
        await Snap("install_modal.png");
        _vm.IsInstallModalOpen = false;

        _vm.SelectedTabIndex = 2;
        await Snap("about.png");

        _vm.SelectedTabIndex = 3;
        _vm.Tickets.Clear();
        _vm.IsTicketsLoading = true;
        _vm.IsTicketDetailLoading = true;
        await Snap("tickets_loading.png");

        _vm.IsTicketsLoading = false;
        _vm.IsTicketDetailLoading = false;
        _vm.Tickets.Add(StrongholdLauncher.ViewModels.TicketSummaryVm.FromDto(new StrongholdLauncher.Core.Models.TicketSummaryDto
        {
            Id = 12, Title = "تیکت تستی", Category = "پیشنهاد", Status = "answered",
            CreatedUtc = "2026-12-22T05:38:44.2017023Z", UpdatedUtc = "2026-12-22T05:39:10.2427778Z", MessageCount = 3
        }));
        _vm.Tickets.Add(StrongholdLauncher.ViewModels.TicketSummaryVm.FromDto(new StrongholdLauncher.Core.Models.TicketSummaryDto
        {
            Id = 11, Title = "مشکل صدا در مرحله ۳ کمپین", Category = "باگ / کرش", Status = "in_progress",
            CreatedUtc = "2026-12-21T16:12:00Z", UpdatedUtc = "2026-12-21T19:45:00Z", MessageCount = 2
        }));
        _vm.Tickets.Add(StrongholdLauncher.ViewModels.TicketSummaryVm.FromDto(new StrongholdLauncher.Core.Models.TicketSummaryDto
        {
            Id = 10, Title = "سوال درباره مالتی‌پلیر LAN", Category = "مالتی‌پلیر", Status = "open",
            CreatedUtc = "2026-12-20T11:20:00Z", UpdatedUtc = "2026-12-20T11:20:00Z", MessageCount = 1
        }));
        _vm.Tickets.Add(StrongholdLauncher.ViewModels.TicketSummaryVm.FromDto(new StrongholdLauncher.Core.Models.TicketSummaryDto
        {
            Id = 9, Title = "پیشنهاد برای فونت منو", Category = "ترجمه فارسی", Status = "closed",
            CreatedUtc = "2026-12-18T08:00:00Z", UpdatedUtc = "2026-12-19T14:30:00Z", MessageCount = 4
        }));
        _vm.IsNewTicketMode = true;
        await Snap("tickets_new.png");

        _vm.IsNewTicketMode = false;
        _vm.SelectedTicket = StrongholdLauncher.ViewModels.TicketDetailVm.FromDto(new StrongholdLauncher.Core.Models.TicketDetailDto
        {
            Id = 12, Title = "تیکت تستی", Category = "پیشنهاد", Status = "answered",
            CreatedUtc = "2026-12-22T05:38:44.2017023Z", UpdatedUtc = "2026-12-22T05:39:10.2427778Z",
            Messages =
            [
                new() { Id = 1, SenderRole = "user", SenderName = "morteza.m", Body = "سلام، توضیحات تستی درباره بهبود رابط کاربری و تجربه چت داخل لانچر.", CreatedUtc = "2026-12-22T05:38:44.2017023Z" },
                new() { Id = 2, SenderRole = "admin", SenderName = "adminUser", Body = "سلام! حتما بررسی خواهد شد و در آپدیت بعدی لانچر اعمال می‌کنیم.", CreatedUtc = "2026-12-22T05:39:10.2427778Z" },
                new() { Id = 3, SenderRole = "user", SenderName = "morteza.m", Body = "ممنون از پیگیری سریع شما.", CreatedUtc = "2026-12-22T05:45:00Z", AttachmentName = "screenshot_hud.png" }
            ]
        });
        await Snap("tickets.png");

        _vm.SelectedTabIndex = 4;
        await Snap("settings.png");

        _vm.SelectedTabIndex = 0;
        _vm.IsGameSettingsModalOpen = true;
        await Snap("game_settings_modal.png");
        _vm.IsGameSettingsModalOpen = false;

#if DEBUG
        _vm.SelectedTabIndex = 0;
        _vm.SetSimulatedLauncherUpdateState(
            mandatory: false,
            stage: "در حال دانلود آپدیت لانچر...",
            downloaded: 1_488_978,
            total: 2_977_956,
            bytesPerSec: 1_363_148);
        await Snap("launcher_update_banner.png");

        _vm.SetSimulatedLauncherUpdateState(
            mandatory: true,
            stage: "در حال دانلود آپدیت لانچر...",
            downloaded: 2_285_895,
            total: 2_977_956,
            bytesPerSec: 1_572_864);
        await Snap("launcher_update_modal.png");
        _vm.IsApplyingLauncherUpdate = false;
        _vm.HasLauncherUpdate = false;
        _vm.IsLauncherUpdateMandatory = false;
#endif

        _vm.SelectedTabIndex = 0;
        _vm.IsRegisterMode = false;
        _vm.IsAuthOverlayOpen = true;
        await Snap("auth_login.png");

        _vm.IsRegisterMode = true;
        _vm.AuthUsername = "morteza";
        _vm.AuthEmail = "morteza@example.com";
        _vm.AuthPhoneTail = "1234567";
        _vm.AuthPassword = "Strong!Password1";
        _vm.AuthConfirmPassword = "Strong!Password1";
        AuthPwdBox.Password = "Strong!Password1";
        AuthConfirmPwdBox.Password = "Strong!Password1";
        await Snap("auth_register_invalid.png");

        _vm.AuthPhoneTail = "123456789";
        await Snap("auth_register.png");

        Application.Current.Shutdown();
    }

    private void OnMinClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaxClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag && int.TryParse(tag, out var idx) && _vm != null)
            _vm.SelectedTabIndex = idx;
    }

    private async void OnAuthSubmitClick(object sender, RoutedEventArgs e)
    {
        await _vm.SubmitAuthAsync(AuthPwdBox.Password, AuthConfirmPwdBox.Password);
    }

    private void OnAuthPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.AuthPassword = AuthPwdBox.Password;
    }

    private void OnAuthConfirmPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.AuthConfirmPassword = AuthConfirmPwdBox.Password;
    }

    private void OnPhoneDigitsOnly(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(c => !char.IsDigit(c));
    }

    private void OnPhonePaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetDataPresent(DataFormats.Text) && e.DataObject.GetData(DataFormats.Text) is string raw)
        {
            e.CancelCommand();
            var digits = new string(raw.Where(char.IsDigit).ToArray());
            if (digits.StartsWith("989") && digits.Length >= 12) digits = digits[3..];
            else if (digits.StartsWith("09") && digits.Length >= 11) digits = digits[2..];
            else if (digits.StartsWith("9") && digits.Length == 10) digits = digits[1..];
            _vm.AuthPhoneTail = digits.Length > 9 ? digits[..9] : digits;
            PhoneTailBox.CaretIndex = PhoneTailBox.Text.Length;
        }
        else
        {
            e.CancelCommand();
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_vm.IsAnnouncementsModalOpen) { _vm.IsAnnouncementsModalOpen = false; e.Handled = true; }
            else if (_vm.IsGameSettingsModalOpen) { _vm.IsGameSettingsModalOpen = false; e.Handled = true; }
            else if (_vm.IsReleaseNotesModalOpen) { _vm.IsReleaseNotesModalOpen = false; e.Handled = true; }
            else if (_vm.IsLightboxOpen) { OnLightboxResetClick(sender, e); _vm.IsLightboxOpen = false; e.Handled = true; }
            else if (_vm.IsCompareFullscreen) { _vm.IsCompareFullscreen = false; e.Handled = true; }
        }
        else if (_vm.IsLightboxOpen)
        {
            if (e.Key == Key.Right) { OnLightboxResetClick(sender, e); _vm.LightboxNextCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Key.Left) { OnLightboxResetClick(sender, e); _vm.LightboxPrevCommand.Execute(null); e.Handled = true; }
        }
        else if (_vm.IsCompareFullscreen)
        {
            if (e.Key == Key.Right) { _vm.NextComparisonCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Key.Left) { _vm.PrevComparisonCommand.Execute(null); e.Handled = true; }
        }
    }

    private void OnCloseAvThenRepair(object sender, RoutedEventArgs e)
    {
        _vm.IsAvAlertOpen = false;
    }

    private void OnReplyKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            if (_vm.SendReplyCommand.CanExecute(null))
                _vm.SendReplyCommand.Execute(null);
        }
    }

    // --- Lightbox Zoom & Pan (1x..4x) ---
    private double _lbZoom = 1.0;
    private bool _lbPanning;
    private Point _lbPanStart;
    private double _lbPanOx, _lbPanOy;

    private void ApplyLightboxZoom(double z)
    {
        _lbZoom = Math.Clamp(z, 1.0, 4.0);
        LightboxScale.ScaleX = _lbZoom;
        LightboxScale.ScaleY = _lbZoom;
        ClampLightboxPan();
        LightboxZoomBadge.Text = $"{Math.Round(_lbZoom * 100)}%";
        LightboxViewport.Cursor = _lbZoom > 1.0 ? Cursors.Hand : Cursors.Arrow;
    }

    private void ClampLightboxPan()
    {
        double w = LightboxViewport.ActualWidth;
        double h = LightboxViewport.ActualHeight;
        double maxX = Math.Max(0, (w * _lbZoom - w) / 2.0);
        double maxY = Math.Max(0, (h * _lbZoom - h) / 2.0);
        LightboxPan.X = Math.Clamp(LightboxPan.X, -maxX, maxX);
        LightboxPan.Y = Math.Clamp(LightboxPan.Y, -maxY, maxY);
    }

    private void OnLightboxResetClick(object sender, RoutedEventArgs e)
    {
        _lbZoom = 1.0;
        LightboxScale.ScaleX = 1.0;
        LightboxScale.ScaleY = 1.0;
        LightboxPan.X = 0;
        LightboxPan.Y = 0;
        LightboxZoomBadge.Text = "100%";
        LightboxViewport.Cursor = Cursors.Arrow;
    }

    private void OnLightboxZoomIn(object sender, RoutedEventArgs e) => ApplyLightboxZoom(_lbZoom + 0.5);
    private void OnLightboxZoomOut(object sender, RoutedEventArgs e) => ApplyLightboxZoom(_lbZoom - 0.5);

    private void OnLightboxWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        ApplyLightboxZoom(_lbZoom + (e.Delta > 0 ? 0.35 : -0.35));
    }

    private void OnLightboxPanDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ApplyLightboxZoom(_lbZoom > 1.2 ? 1.0 : 2.2);
            return;
        }
        if (_lbZoom <= 1.0) return;
        _lbPanning = true;
        _lbPanStart = e.GetPosition(LightboxViewport);
        _lbPanOx = LightboxPan.X;
        _lbPanOy = LightboxPan.Y;
        LightboxViewport.CaptureMouse();
    }

    private void OnLightboxPanMove(object sender, MouseEventArgs e)
    {
        if (!_lbPanning) return;
        var cur = e.GetPosition(LightboxViewport);
        LightboxPan.X = _lbPanOx + (cur.X - _lbPanStart.X);
        LightboxPan.Y = _lbPanOy + (cur.Y - _lbPanStart.Y);
        ClampLightboxPan();
    }

    private void OnLightboxPanUp(object sender, MouseButtonEventArgs e)
    {
        if (!_lbPanning) return;
        _lbPanning = false;
        LightboxViewport.ReleaseMouseCapture();
    }

    private void OnAnnouncementCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AnnouncementVm vm })
            _vm.MarkAnnouncementReadCommand.Execute(vm);
    }

    private void OnAnnouncementsBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
            _vm.IsAnnouncementsModalOpen = false;
    }

    private void OnAnnouncementCalloutClick(object sender, MouseButtonEventArgs e)
    {
        _vm.OpenAnnouncementsCommand.Execute(null);
    }

    private void OnDismissCalloutClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _vm.DismissAnnouncementCalloutCommand.Execute(null);
    }
}
