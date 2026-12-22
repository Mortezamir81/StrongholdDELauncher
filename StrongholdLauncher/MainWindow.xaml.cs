using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
        DataContext = _vm;

        if (App.PreviewOutputDir != null)
            Loaded += async (_, _) => await RenderPreviewsAndExitAsync(App.PreviewOutputDir);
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

            _vm.Gallery.Clear();
            _vm.Gallery.Add(new GalleryVm
            {
                Title = "دیوارهای قلعه و سپاهیان",
                Category = "گرافیک",
                Caption = "بازسازی کامل دیوارهای سنگی، درختان ضدسوسو (ATOC) و آبشارها",
                ImageUrl = Path.Combine(mediaDir, "cmp3_wall_after.jpg"),
                ThumbUrl = Path.Combine(mediaDir, "thumb_cmp3_wall.jpg")
            });
            for (int i = 2; i <= 8; i++)
                _vm.Gallery.Add(new GalleryVm { Title = $"عکس {i}", Category = "تست", ImageUrl = Path.Combine(mediaDir, "cmp3_wall_after.jpg") });
            _vm.SelectedGalleryItem = _vm.Gallery[0];
            _vm.SelectedTabIndex = 2;
            await Snap("gallery.png");

            _vm.OpenLightboxCommand.Execute(_vm.Gallery[0]);
            await Snap("lightbox.png");
            _vm.IsLightboxOpen = false;
        }

        _vm.OpenInstallModal();
        await Snap("install_modal.png");
        _vm.IsInstallModalOpen = false;

        _vm.SelectedTabIndex = 3;
        await Snap("about.png");

        _vm.SelectedTabIndex = 4;
        await Snap("tickets.png");

        _vm.SelectedTabIndex = 5;
        await Snap("settings.png");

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
            if (_vm.IsLightboxOpen) { OnLightboxResetClick(sender, e); _vm.IsLightboxOpen = false; e.Handled = true; }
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
}
