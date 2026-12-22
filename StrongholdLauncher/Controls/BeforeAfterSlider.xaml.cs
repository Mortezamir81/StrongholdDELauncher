using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace StrongholdLauncher.Controls;

public partial class BeforeAfterSlider : UserControl
{
    private double _ratio = 0.5;
    private double _zoom = 1.0;
    private bool _draggingSplit;
    private bool _panning;
    private Point _panStart;
    private double _panOriginX, _panOriginY;
    private int _loadSeq;
    private int _pendingDownloads;

    public static readonly DependencyProperty BeforeSourceProperty =
        DependencyProperty.Register(nameof(BeforeSource), typeof(string), typeof(BeforeAfterSlider),
            new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty AfterSourceProperty =
        DependencyProperty.Register(nameof(AfterSource), typeof(string), typeof(BeforeAfterSlider),
            new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty BeforeLabelTextProperty =
        DependencyProperty.Register(nameof(BeforeLabelText), typeof(string), typeof(BeforeAfterSlider),
            new PropertyMetadata("نسخه اصلی", (d, e) => ((BeforeAfterSlider)d).BeforeLbl.Text = e.NewValue as string ?? ""));

    public static readonly DependencyProperty AfterLabelTextProperty =
        DependencyProperty.Register(nameof(AfterLabelText), typeof(string), typeof(BeforeAfterSlider),
            new PropertyMetadata("بازسازی‌شده", (d, e) => ((BeforeAfterSlider)d).AfterLbl.Text = e.NewValue as string ?? ""));

    public string? BeforeSource { get => (string?)GetValue(BeforeSourceProperty); set => SetValue(BeforeSourceProperty, value); }
    public string? AfterSource { get => (string?)GetValue(AfterSourceProperty); set => SetValue(AfterSourceProperty, value); }
    public string BeforeLabelText { get => (string)GetValue(BeforeLabelTextProperty); set => SetValue(BeforeLabelTextProperty, value); }
    public string AfterLabelText { get => (string)GetValue(AfterLabelTextProperty); set => SetValue(AfterLabelTextProperty, value); }

    public BeforeAfterSlider()
    {
        InitializeComponent();
    }

    public void SetSplitRatio(double ratio)
    {
        _ratio = Math.Clamp(ratio, 0.02, 0.98);
        UpdateSplit();
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((BeforeAfterSlider)d).LoadImages();
    }

    private void LoadImages()
    {
        int seq = ++_loadSeq;
        _pendingDownloads = 0;
        ResetZoom();

        var bBmp = TryLoadBitmap(BeforeSource, seq);
        var aBmp = TryLoadBitmap(AfterSource, seq);
        BeforeImg.Source = bBmp;
        AfterImg.Source = aBmp;

        bool hasAny = bBmp != null || aBmp != null;
        PlaceholderTxt.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
        Shimmer.Visibility = _pendingDownloads > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSplit();
        Dispatcher.InvokeAsync(UpdateSplit, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private BitmapImage? TryLoadBitmap(string? url, int seq)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.UriSource = new Uri(url, UriKind.RelativeOrAbsolute);
            bmp.DownloadCompleted += (_, _) => OnOneDone(seq);
            bmp.DownloadFailed += (_, _) => OnOneDone(seq);
            bmp.DecodeFailed += (_, _) => OnOneDone(seq);
            bmp.EndInit();
            if (bmp.IsDownloading) _pendingDownloads++;
            return bmp;
        }
        catch { return null; }
    }

    private void OnOneDone(int seq)
    {
        if (seq != _loadSeq) return;
        Dispatcher.Invoke(() =>
        {
            _pendingDownloads = Math.Max(0, _pendingDownloads - 1);
            if (_pendingDownloads == 0)
            {
                Shimmer.Visibility = Visibility.Collapsed;
                UpdateSplit();
                Dispatcher.InvokeAsync(UpdateSplit, System.Windows.Threading.DispatcherPriority.Loaded);
            }
        });
    }

    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e) => UpdateSplit();

    private void UpdateSplit()
    {
        double w = HostGrid.ActualWidth;
        double h = HostGrid.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double splitViewportX = w * _ratio;
        HandleHost.Margin = new Thickness(splitViewportX - 18, 0, 0, 0);

        // Compute the exact clip line in ZoomLayer space, then convert to BeforeImg's own centered local space!
        double centerX = w / 2.0;
        double splitInZoomLayerX = centerX + (splitViewportX - centerX - PanTx.X) / Math.Max(0.01, _zoom);

        // Compute the exact rendered Stretch=Uniform image bounds from PixelWidth/PixelHeight
        // (100% immune to stale ActualWidth during async download or switching 16:9 <-> 2.22:1 HUD images!)
        double imgW = w;
        double imgH = h;
        if (BeforeImg.Source is BitmapSource bs && !(bs is BitmapImage bi && bi.IsDownloading) && bs.PixelWidth > 0 && bs.PixelHeight > 0)
        {
            double fitScale = Math.Min(w / bs.PixelWidth, h / bs.PixelHeight);
            imgW = bs.PixelWidth * fitScale;
            imgH = bs.PixelHeight * fitScale;
        }
        else if (BeforeImg.ActualWidth > 0 && BeforeImg.ActualHeight > 0)
        {
            imgW = BeforeImg.ActualWidth;
            imgH = BeforeImg.ActualHeight;
        }

        double imgLeftInZoomLayer = (w - imgW) / 2.0;
        double clipWidthInImg = Math.Clamp(splitInZoomLayerX - imgLeftInZoomLayer, 0, imgW);
        BeforeClipRect.Rect = new Rect(0, 0, clipWidthInImg, imgH);
    }

    private void ApplyZoom(double newZoom)
    {
        _zoom = Math.Clamp(newZoom, 1.0, 4.0);
        ZoomScale.ScaleX = _zoom;
        ZoomScale.ScaleY = _zoom;
        ClampPan();
        ZoomBadge.Text = $"{Math.Round(_zoom * 100)}%";
        UpdateSplit();
    }

    private void ClampPan()
    {
        double w = HostGrid.ActualWidth;
        double h = HostGrid.ActualHeight;
        double maxX = Math.Max(0, (w * _zoom - w) / 2.0);
        double maxY = Math.Max(0, (h * _zoom - h) / 2.0);
        PanTx.X = Math.Clamp(PanTx.X, -maxX, maxX);
        PanTx.Y = Math.Clamp(PanTx.Y, -maxY, maxY);
    }

    public void ResetZoom()
    {
        _zoom = 1.0;
        ZoomScale.ScaleX = 1.0;
        ZoomScale.ScaleY = 1.0;
        PanTx.X = 0;
        PanTx.Y = 0;
        ZoomBadge.Text = "100%";
        UpdateSplit();
    }

    private void SetFromPoint(Point p)
    {
        if (HostGrid.ActualWidth <= 0) return;
        _ratio = Math.Clamp(p.X / HostGrid.ActualWidth, 0.02, 0.98);
        UpdateSplit();
    }

    private void OnToolbarSwallow(object sender, MouseButtonEventArgs e) => e.Handled = true;
    private void OnZoomInClick(object sender, RoutedEventArgs e) => ApplyZoom(_zoom + 0.5);
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => ApplyZoom(_zoom - 0.5);
    private void OnResetZoomClick(object sender, RoutedEventArgs e) => ResetZoom();

    private void OnMouseWheelZoom(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        ApplyZoom(_zoom + (e.Delta > 0 ? 0.35 : -0.35));
    }

    private void OnPointerDown(object sender, MouseButtonEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _zoom > 1.0)
        {
            StartPan(e.GetPosition(HostGrid));
            return;
        }
        _draggingSplit = true;
        CaptureMouse();
        SetFromPoint(e.GetPosition(HostGrid));
    }

    private void OnPanDown(object sender, MouseButtonEventArgs e)
    {
        if (_zoom <= 1.0) return;
        e.Handled = true;
        StartPan(e.GetPosition(HostGrid));
    }

    private void StartPan(Point p)
    {
        _panning = true;
        _panStart = p;
        _panOriginX = PanTx.X;
        _panOriginY = PanTx.Y;
        Cursor = Cursors.Hand;
        CaptureMouse();
    }

    private void OnPointerMove(object sender, MouseEventArgs e)
    {
        if (_panning)
        {
            var cur = e.GetPosition(HostGrid);
            PanTx.X = _panOriginX + (cur.X - _panStart.X);
            PanTx.Y = _panOriginY + (cur.Y - _panStart.Y);
            ClampPan();
            UpdateSplit();
        }
        else if (_draggingSplit)
        {
            SetFromPoint(e.GetPosition(HostGrid));
        }
    }

    private void OnPointerUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingSplit || _panning)
        {
            _draggingSplit = false;
            _panning = false;
            Cursor = Cursors.SizeWE;
            ReleaseMouseCapture();
        }
    }

    private void OnPanUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning)
        {
            _panning = false;
            Cursor = Cursors.SizeWE;
            ReleaseMouseCapture();
        }
    }
}
