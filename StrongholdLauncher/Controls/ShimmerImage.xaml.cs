using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StrongholdLauncher.Controls;

public partial class ShimmerImage : UserControl
{
    private int _loadSeq;

    public static readonly DependencyProperty SourceUrlProperty =
        DependencyProperty.Register(nameof(SourceUrl), typeof(string), typeof(ShimmerImage),
            new PropertyMetadata(null, (d, _) => ((ShimmerImage)d).Reload()));

    public static readonly DependencyProperty StretchModeProperty =
        DependencyProperty.Register(nameof(StretchMode), typeof(Stretch), typeof(ShimmerImage),
            new PropertyMetadata(Stretch.Uniform, (d, e) => ((ShimmerImage)d).Img.Stretch = (Stretch)e.NewValue));

    public static readonly DependencyProperty LoadingTextProperty =
        DependencyProperty.Register(nameof(LoadingText), typeof(string), typeof(ShimmerImage),
            new PropertyMetadata("در حال بارگذاری تصویر...", (d, e) => ((ShimmerImage)d).Shimmer.LoadingText = e.NewValue as string ?? ""));

    public string? SourceUrl { get => (string?)GetValue(SourceUrlProperty); set => SetValue(SourceUrlProperty, value); }
    public Stretch StretchMode { get => (Stretch)GetValue(StretchModeProperty); set => SetValue(StretchModeProperty, value); }
    public string LoadingText { get => (string)GetValue(LoadingTextProperty); set => SetValue(LoadingTextProperty, value); }

    public ShimmerImage()
    {
        InitializeComponent();
    }

    private void Reload()
    {
        int seq = ++_loadSeq;
        ErrorTxt.Visibility = Visibility.Collapsed;
        Img.Source = null;

        var url = SourceUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            Shimmer.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.UriSource = new Uri(url, UriKind.RelativeOrAbsolute);
            bmp.DownloadCompleted += (_, _) =>
            {
                if (seq != _loadSeq) return;
                Dispatcher.Invoke(() => Shimmer.Visibility = Visibility.Collapsed);
            };
            bmp.DownloadFailed += (_, _) =>
            {
                if (seq != _loadSeq) return;
                Dispatcher.Invoke(() =>
                {
                    Shimmer.Visibility = Visibility.Collapsed;
                    ErrorTxt.Visibility = Visibility.Visible;
                });
            };
            bmp.DecodeFailed += (_, _) =>
            {
                if (seq != _loadSeq) return;
                Dispatcher.Invoke(() =>
                {
                    Shimmer.Visibility = Visibility.Collapsed;
                    ErrorTxt.Visibility = Visibility.Visible;
                });
            };
            bmp.EndInit();

            Img.Source = bmp;
            // Show skeleton shimmer only while genuinely downloading (cached/local images appear instantly!)
            Shimmer.Visibility = bmp.IsDownloading ? Visibility.Visible : Visibility.Collapsed;
        }
        catch
        {
            Shimmer.Visibility = Visibility.Collapsed;
            ErrorTxt.Visibility = Visibility.Visible;
        }
    }
}
