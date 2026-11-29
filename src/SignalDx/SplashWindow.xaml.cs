using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SignalDx;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
        VersionText.Text = $"v{AppInfo.Version}";
        CreatorText.Text = $"By {AppInfo.CreatorCall}";
        BarTrack.SizeChanged += (_, _) => StartBarSweep();
    }

    private bool _sweepStarted;

    private void StartBarSweep()
    {
        var track = BarTrack.ActualWidth;
        if (_sweepStarted || track <= 0) return;
        _sweepStarted = true;

        var segment = track * 0.35;
        BarSweep.Width = segment;

        var sweep = new DoubleAnimation(-segment * 1.2, segment * 3.4, TimeSpan.FromSeconds(1.1))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        BarSweepOffset.BeginAnimation(TranslateTransform.XProperty, sweep);
    }
}
