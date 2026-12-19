using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using StalkerPlayer.Player;

namespace StalkerPlayer.UI.Views;

/// <summary>
/// IPTVnator'dan uyarlanmış tam ekran OSD penceresi:
/// üst/alt scrim, medya başlığı, LIVE rozeti, seek çubuğu, ses kontrolü ve 3 saniyede otomatik gizleme.
/// </summary>
public partial class FullscreenOsdWindow : Window
{
    private readonly MpvController _mpv;
    private readonly Action _exitFullscreen;
    private readonly Action _stopPlayback;
    private readonly DispatcherTimer _hideTimer;

    private readonly bool _isInitializing = true;
    private bool _isLive;
    private double _duration;
    private double _position;
    private bool _isDraggingSeek;
    private bool _suppressSeekValueChanged;
    private bool _suppressVolumeChanged;
    private bool _isMuted;
    private bool _osdVisible = true;

    public FullscreenOsdWindow(MpvController mpv, Action exitFullscreen, Action stopPlayback)
    {
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _hideTimer.Tick += (_, _) => HideOsd();

        InitializeComponent();
        _isInitializing = false;

        _mpv = mpv;
        _exitFullscreen = exitFullscreen;
        _stopPlayback = stopPlayback;

        _suppressVolumeChanged = true;
        VolumeSlider.Value = _mpv.Volume;
        _suppressVolumeChanged = false;
        _isMuted = _mpv.IsMuted;
        MuteButton.Content = _isMuted ? "🔇" : "🔊";
        UpdatePlayPauseGlyph(_mpv.IsPaused);

        // Slider sınıf işleyicisi olayı Handled işaretler; XAML işleyicisi atlanır.
        SeekSlider.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(SeekSlider_PreviewMouseLeftButtonDown),
            handledEventsToo: true);

        _mpv.TimePositionChanged += OnTimePositionChanged;
        _mpv.DurationChanged += OnDurationChanged;
        _mpv.PausedChanged += OnPausedChanged;

        Loaded += (_, _) =>
        {
            ShowOsd();
            Focus();
        };
        Closed += (_, _) =>
        {
            _hideTimer.Stop();
            _mpv.TimePositionChanged -= OnTimePositionChanged;
            _mpv.DurationChanged -= OnDurationChanged;
            _mpv.PausedChanged -= OnPausedChanged;
        };
    }

    public void SetMediaInfo(string primaryTitle, string? secondaryTitle, bool isLive)
    {
        _isLive = isLive;
        TitlePrimaryText.Text = primaryTitle;
        TitleSecondaryText.Text = secondaryTitle ?? string.Empty;
        TitleSecondaryText.Visibility = string.IsNullOrWhiteSpace(secondaryTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;

        LiveBadgeTop.Visibility = isLive ? Visibility.Visible : Visibility.Collapsed;
        LiveBadgeTimeline.Visibility = isLive ? Visibility.Visible : Visibility.Collapsed;
        RemainingText.Visibility = isLive ? Visibility.Collapsed : Visibility.Visible;

        SeekSlider.IsEnabled = !isLive;
        SeekSlider.Opacity = isLive ? 0.35 : 1.0;
        RewindButton.IsEnabled = !isLive;
        ForwardButton.IsEnabled = !isLive;

        // Canlıda da çubuk normal bardaki gibi konum/süre oranını göstersin
        // (sabit %100 yerine tampon dolumu hareketi görünür).
        RefreshTimeUi();
        ShowOsd();
    }

    public void UpdateProgress(double position, double duration)
    {
        _position = position;
        _duration = duration;
        RefreshTimeUi();
    }

    private void OnTimePositionChanged(double seconds)
    {
        _position = seconds;
        RefreshTimeUi();
    }

    private void OnDurationChanged(double seconds)
    {
        _duration = seconds;
        RefreshTimeUi();
    }

    private void OnPausedChanged(bool paused)
    {
        UpdatePlayPauseGlyph(paused);
        if (paused)
            ShowOsd(keepOpen: true);
        else
            ShowOsd();
    }

    private void UpdatePlayPauseGlyph(bool paused) =>
        PlayPauseButton.Content = paused ? "▶" : "⏸";

    private void RefreshTimeUi()
    {
        ElapsedText.Text = FormatClock(_position);

        if (!_isLive)
        {
            RemainingText.Text = _duration > 0
                ? "-" + FormatClock(Math.Max(0, _duration - _position))
                : "--:--";
        }

        if (_isDraggingSeek)
            return;

        _suppressSeekValueChanged = true;
        if (_duration > 0)
        {
            // Süre biliniyor (VOD veya süreli canlı): bar konum/süre oranını gösterir.
            SeekSlider.Maximum = _duration;
            SeekSlider.Value = Math.Clamp(_position, 0, _duration);
        }
        else
        {
            // Süre bilinmiyor (canlı TS): bar canlı kenarda durur, genişlik konumla büyür.
            SeekSlider.Maximum = Math.Max(_position, 1);
            SeekSlider.Value = _position;
        }
        _suppressSeekValueChanged = false;
    }

    private static string FormatClock(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    private void ShowOsd(bool keepOpen = false)
    {
        _hideTimer.Stop();
        Cursor = Cursors.Arrow;
        OsdRoot.IsHitTestVisible = true;

        if (!_osdVisible)
        {
            _osdVisible = true;
            AnimateOpacity(1.0, 150);
        }

        if (!keepOpen && !_mpv.IsPaused)
            _hideTimer.Start();
    }

    private void HideOsd()
    {
        _hideTimer.Stop();
        if (_isDraggingSeek || _mpv.IsPaused)
            return;

        _osdVisible = false;
        OsdRoot.IsHitTestVisible = false;
        Cursor = Cursors.None;
        AnimateOpacity(0.0, 220);
    }

    private void AnimateOpacity(double to, int ms)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
        OsdRoot.BeginAnimation(OpacityProperty, anim);
    }

    private void Window_MouseMove(object sender, MouseEventArgs e) => ShowOsd();

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Kontrollerin üstündeki tıklama kendi işini yapsın; video alanına tek tık = duraklat/devam.
        if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveControl(dep))
        {
            ShowOsd();
            return;
        }

        if (_mpv.IsInitialized && _mpv.HasFile)
            _mpv.TogglePause();
        ShowOsd();
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Kontrol butonlarının/slider'ın üstünde değilse tam ekrandan çık
        if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveControl(dep))
            return;
        _exitFullscreen();
    }

    private static bool IsInsideInteractiveControl(DependencyObject source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is Button or Slider)
                return true;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        ShowOsd();
        switch (e.Key)
        {
            case Key.Escape:
            case Key.F11:
            case Key.F:
                _exitFullscreen();
                e.Handled = true;
                break;
            case Key.Space:
            case Key.K:
                _mpv.TogglePause();
                e.Handled = true;
                break;
            case Key.Left when !_isLive:
                _mpv.SeekRelative(-10);
                e.Handled = true;
                break;
            case Key.Right when !_isLive:
                _mpv.SeekRelative(10);
                e.Handled = true;
                break;
            case Key.Up:
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 5);
                e.Handled = true;
                break;
            case Key.Down:
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 5);
                e.Handled = true;
                break;
            case Key.M:
                ToggleMute();
                e.Handled = true;
                break;
        }
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSeek = true;
        _hideTimer.Stop();

        // Track'e tıklamada noktaya doğrudan git (varsayılan şablon yalnızca adım atar).
        if (_isLive || sender is not Slider slider ||
            e.OriginalSource is System.Windows.Controls.Primitives.Thumb)
            return;

        if (slider.Template.FindName("PART_Track", slider) is System.Windows.Controls.Primitives.Track track)
        {
            var pos = e.GetPosition(track);
            var thumbWidth = track.Thumb?.ActualWidth ?? 0;
            var usable = track.ActualWidth - thumbWidth;
            if (usable > 0)
            {
                var fraction = Math.Clamp((pos.X - thumbWidth / 2) / usable, 0d, 1d);
                var value = slider.Minimum + fraction * (slider.Maximum - slider.Minimum);
                slider.Value = value;
                _mpv.SeekTo(value);
                _isDraggingSeek = false;
                ShowOsd();
                e.Handled = true;
            }
        }
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSeek)
            return;
        _isDraggingSeek = false;
        if (!_isLive)
            _mpv.SeekTo(SeekSlider.Value);
        ShowOsd();
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || _suppressSeekValueChanged || _isLive)
            return;
        // Tıklama (IsMoveToPointEnabled) drag bitmeden ValueChanged tetikler;
        // sürükleme yoksa anında seek yap.
        if (!_isDraggingSeek)
            _mpv.SeekTo(e.NewValue);
        ShowOsd();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || _suppressVolumeChanged)
            return;
        _mpv.SetVolume(e.NewValue);
        if (e.NewValue > 0 && _isMuted)
        {
            _isMuted = false;
            _mpv.SetMuted(false);
            MuteButton.Content = "🔊";
        }
        ShowOsd();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleMute();
        ShowOsd();
    }

    private void ToggleMute()
    {
        _isMuted = !_isMuted;
        _mpv.SetMuted(_isMuted);
        MuteButton.Content = _isMuted ? "🔇" : "🔊";
    }

    private void RewindButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLive) _mpv.SeekRelative(-10);
        ShowOsd();
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        _mpv.TogglePause();
        ShowOsd();
    }

    private void ForwardButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLive) _mpv.SeekRelative(10);
        ShowOsd();
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _stopPlayback();
        _exitFullscreen();
    }

    private void ExitFullscreenButton_Click(object sender, RoutedEventArgs e) => _exitFullscreen();
}
