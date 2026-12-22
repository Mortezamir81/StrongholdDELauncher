using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StrongholdLauncher.Controls;

public partial class LoadingSpinner : UserControl
{
    public static readonly DependencyProperty SpinnerSizeProperty =
        DependencyProperty.Register(nameof(SpinnerSize), typeof(double), typeof(LoadingSpinner), new PropertyMetadata(32.0));

    public double SpinnerSize
    {
        get => (double)GetValue(SpinnerSizeProperty);
        set => SetValue(SpinnerSizeProperty, value);
    }

    private readonly DoubleAnimation _spinAnim = new(0, 360, TimeSpan.FromMilliseconds(950))
    {
        RepeatBehavior = RepeatBehavior.Forever
    };

    public LoadingSpinner()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateAnim();
        Unloaded += (_, _) => SpinTx.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private void OnVisChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateAnim();

    private void UpdateAnim()
    {
        if (IsVisible && IsLoaded)
            SpinTx.BeginAnimation(RotateTransform.AngleProperty, _spinAnim);
        else
            SpinTx.BeginAnimation(RotateTransform.AngleProperty, null);
    }
}
