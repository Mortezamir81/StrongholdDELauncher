using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StrongholdLauncher.Controls;

public partial class ShimmerOverlay : UserControl
{
    private bool _animRunning;

    public static readonly DependencyProperty LoadingTextProperty =
        DependencyProperty.Register(nameof(LoadingText), typeof(string), typeof(ShimmerOverlay),
            new PropertyMetadata("در حال بارگذاری تصویر...", (d, e) =>
            {
                var ctrl = (ShimmerOverlay)d;
                var txt = e.NewValue as string ?? "";
                ctrl.CaptionTxt.Text = txt;
                ctrl.CaptionTxt.Visibility = string.IsNullOrWhiteSpace(txt) ? Visibility.Collapsed : Visibility.Visible;
            }));

    public string LoadingText
    {
        get => (string)GetValue(LoadingTextProperty);
        set => SetValue(LoadingTextProperty, value);
    }

    public ShimmerOverlay()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            if (IsVisible) StartSweep();
        };
    }

    private void OnVisChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) StartSweep();
        else StopSweep();
    }

    private void StartSweep()
    {
        double w = ActualWidth > 0 ? ActualWidth : 600;
        var anim = new DoubleAnimation(-w * 1.1, w * 1.1, TimeSpan.FromSeconds(1.35))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        SweepTx.BeginAnimation(TranslateTransform.XProperty, anim);
        _animRunning = true;
    }

    private void StopSweep()
    {
        if (!_animRunning) return;
        SweepTx.BeginAnimation(TranslateTransform.XProperty, null);
        _animRunning = false;
    }
}
