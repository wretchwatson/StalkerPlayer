using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StalkerPlayer.Player;
using StalkerPlayer.UI.Theming;
using StalkerPlayer.UI.ViewModels;

namespace StalkerPlayer.UI.Views;

public partial class MainWindow : Window
{
    private readonly MpvController _mpv = new();
    private readonly MainWindowViewModel _viewModel;
    private bool _syncingPassword;
    private bool _seekedOnDown;

    private bool _isFullscreen;
    private FullscreenOsdWindow? _osdWindow;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private GridLength _savedCategoryWidth;
    private GridLength _savedSplitterWidth;
    private GridLength _savedVideoSplitterHeight;
    private GridLength _savedSeriesHeight;
    private GridLength _savedCatalogHeight;

    // Spike regresyon testi için:  StalkerPlayer.exe --autoplay=<url>
    private readonly string? _autoPlayUrl = Environment.GetCommandLineArgs()
        .FirstOrDefault(a => a.StartsWith("--autoplay=", StringComparison.OrdinalIgnoreCase))?["--autoplay=".Length..];

    public MainWindow()
    {
        InitializeComponent();
        ThemeService.Initialize(this);

        _viewModel = new MainWindowViewModel(_mpv);
        DataContext = _viewModel;
        _viewModel.PinPromptRequested = (title, prompt) =>
        {
            var dialog = new PinDialog(title, prompt) { Owner = this };
            return dialog.ShowDialog() == true ? dialog.Pin : null;
        };
        SyncPasswordBox();
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.Password))
                SyncPasswordBox();

            // Dizi bolumune geciste / dizi seciminde seri satiri 0'a inmis olamaz.
            if ((args.PropertyName == nameof(MainWindowViewModel.IsSeriesSection) ||
                 args.PropertyName == nameof(MainWindowViewModel.SelectedItem)) &&
                _viewModel.IsSeriesSection)
                EnsureSeriesRowVisible();
        };

        _mpv.StatusChanged += text => _viewModel.Status = text;
        _mpv.TimePositionChanged += seconds =>
        {
            _viewModel.TimeText = TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");
            _viewModel.OnPositionChanged(seconds); // resume kaydı (10 sn throttle VM'de)
        };
        _mpv.DurationChanged += seconds => _viewModel.OnDurationChanged(seconds);
        _mpv.PausedChanged += paused => { if (paused) _viewModel.SaveResumeNow(); };

        // Slider'ın sınıf işleyicisi PreviewMouseLeftButtonDown'ı Handled işaretler;
        // XAML instance işleyicisi atlanır. handledEventsToo ile koddan kaydetmek şart.
        NormalSeekSlider.AddHandler(
            System.Windows.UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(SeekSlider_PreviewMouseLeftButtonDown),
            handledEventsToo: true);

        VideoHost.DoubleClicked += ToggleFullscreen;
        VideoHost.Clicked += () =>
        {
            if (_mpv.IsInitialized && _mpv.HasFile)
                _mpv.TogglePause();
        };

        VideoHost.HwndCreated += hwnd =>
        {
            try
            {
                _mpv.Initialize(hwnd);
                if (!string.IsNullOrWhiteSpace(_autoPlayUrl))
                    _mpv.Load(_autoPlayUrl);
            }
            catch (Exception ex)
            {
                _viewModel.Status = "MPV başlatılamadı: " + ex.Message;
            }
        };
    }

    private void SyncPasswordBox()
    {
        if (PasswordBox.Password == _viewModel.Password)
            return;
        _syncingPassword = true;
        PasswordBox.Password = _viewModel.Password;
        _syncingPassword = false;
    }

    private void PasswordBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword)
            _viewModel.Password = PasswordBox.Password;
    }

    private void EpisodeList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsClickOnListItem<System.Windows.Controls.ListBoxItem>(e.OriginalSource))
            return;
        if (_viewModel.PlayEpisodeCommand.CanExecute(null))
            _viewModel.PlayEpisodeCommand.Execute(null);
    }

    private void ItemList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsClickOnListItem<System.Windows.Controls.ListViewItem>(e.OriginalSource))
            return;
        if (_viewModel.PlaySelectedCommand.CanExecute(null))
            _viewModel.PlaySelectedCommand.Execute(null);
    }

    private static bool IsClickOnListItem<TItem>(object originalSource) where TItem : DependencyObject
    {
        var current = originalSource as DependencyObject;
        while (current is not null)
        {
            if (current is TItem)
                return true;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _isFullscreen)
        {
            ExitFullscreen();
            e.Handled = true;
            return;
        }

        // Metin kutularında yazarken F/Space yakalanmasın.
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox or System.Windows.Controls.PasswordBox
            or System.Windows.Controls.ComboBox or System.Windows.Controls.Slider
            or System.Windows.Controls.ListBox or System.Windows.Controls.ListView)
            return;

        if (e.Key == Key.F)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        // Normal mod kısayolları (tam ekranda OSD penceresi kendi PreviewKeyDown'ında işler).
        if (_isFullscreen)
            return;

        // Odak bir butondaysa Boşluk o butonu çalıştırsın (tarayıcı davranışı).
        if (e.Key == Key.Space && Keyboard.FocusedElement is System.Windows.Controls.Button)
            return;

        switch (e.Key)
        {
            case Key.Space:
            case Key.K:
                if (_mpv.IsInitialized && _mpv.HasFile)
                {
                    _mpv.TogglePause();
                    e.Handled = true;
                }
                break;
            case Key.Left:
                _viewModel.SeekBackCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Right:
                _viewModel.SeekForwardCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up:
                _viewModel.Volume = Math.Min(100, _viewModel.Volume + 5);
                e.Handled = true;
                break;
            case Key.Down:
                _viewModel.Volume = Math.Max(0, _viewModel.Volume - 5);
                e.Handled = true;
                break;
            case Key.M:
                _viewModel.ToggleMuteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _viewModel.IsSeeking = true;
        _seekedOnDown = false;

        // Track'e tıklama varsayılan şablonda yalnızca ±LargeChange adım atar;
        // tıklanan noktaya doğrudan gitmek için konumu kendimiz hesaplıyoruz.
        // Thumb'a tıklanırsa normal sürükleme akışına bırak (seek MouseUp'ta).
        if (sender is not System.Windows.Controls.Slider slider ||
            e.OriginalSource is System.Windows.Controls.Primitives.Thumb)
            return;

        if (TryGetSeekValueFromClick(slider, e, out var value))
        {
            slider.Value = value;
            _viewModel.SeekToPoint(value);
            _viewModel.IsSeeking = false;
            _seekedOnDown = true; // MouseUp'ta aynı noktaya ikinci seek'i engelle
            e.Handled = true; // RepeatButton'ın LargeChange adımını engelle
        }
    }

    /// <summary>Slider track'ine yapılan tıklamayı değere çevirir (thumb yarıçapı düzeltmeli).</summary>
    private static bool TryGetSeekValueFromClick(
        System.Windows.Controls.Slider slider, MouseButtonEventArgs e, out double value)
    {
        value = 0;
        if (slider.Template.FindName("PART_Track", slider) is not System.Windows.Controls.Primitives.Track track)
            return false;

        var pos = e.GetPosition(track);
        var thumbWidth = track.Thumb?.ActualWidth ?? 0;
        var usable = track.ActualWidth - thumbWidth;
        if (usable <= 0)
            return false;

        var fraction = Math.Clamp((pos.X - thumbWidth / 2) / usable, 0d, 1d);
        value = slider.Minimum + fraction * (slider.Maximum - slider.Minimum);
        return true;
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _viewModel.IsSeeking = false;
        if (_seekedOnDown)
        {
            _seekedOnDown = false;
            return;
        }
        if (sender is System.Windows.Controls.Slider slider)
            _viewModel.SeekToPoint(slider.Value);
    }

    private void SeekSlider_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        // Çubuk odaklıyken ok tuşlarıyla ilerletme de seek'e dönüşsün.
        if ((e.Key is Key.Left or Key.Right) && sender is System.Windows.Controls.Slider slider)
            _viewModel.SeekToPoint(slider.Value);
    }

    private void ToggleFullscreen()
    {
        if (_isFullscreen)
            ExitFullscreen();
        else
            EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        if (_isFullscreen)
            return;

        _isFullscreen = true;

        _savedWindowStyle = WindowStyle;
        _savedWindowState = WindowState;
        _savedResizeMode = ResizeMode;
        _savedCategoryWidth = CategoryColumn.Width;
        _savedSplitterWidth = MainSplitterColumn.Width;
        _savedVideoSplitterHeight = VideoSplitterRow.Height;
        _savedSeriesHeight = SeriesRow.Height;
        _savedCatalogHeight = CatalogRow.Height;

        SettingsBar.Visibility = Visibility.Collapsed;
        SectionTabs.Visibility = Visibility.Collapsed;
        StatusBar.Visibility = Visibility.Collapsed;
        BottomControls.Visibility = Visibility.Collapsed;
        CategoryPanel.Visibility = Visibility.Collapsed;
        MainSplitter.Visibility = Visibility.Collapsed;
        VideoSplitter.Visibility = Visibility.Collapsed;
        // SeriesPanel.Visibility set edilmez: görünürlüğü IsSeriesSection binding'ine bağlı;
        // satır yüksekliği 0 zaten paneli gizler.
        CatalogPanel.Visibility = Visibility.Collapsed;

        CategoryColumn.Width = new GridLength(0);
        MainSplitterColumn.Width = new GridLength(0);
        VideoSplitterRow.Height = new GridLength(0);
        SeriesRow.Height = new GridLength(0);
        CatalogRow.Height = new GridLength(0);

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;
        WindowState = WindowState.Maximized;

        _osdWindow = new FullscreenOsdWindow(
            _mpv,
            ExitFullscreen,
            () => _viewModel.StopCommand.Execute(null))
        {
            Owner = this
        };
        SyncOsdBounds();
        _osdWindow.SetMediaInfo(
            string.IsNullOrWhiteSpace(_viewModel.CurrentPrimaryTitle) ? _viewModel.NowPlaying : _viewModel.CurrentPrimaryTitle,
            _viewModel.CurrentSecondaryTitle,
            _viewModel.IsCurrentPlaybackLive);
        _osdWindow.UpdateProgress(_viewModel.CurrentPositionSeconds, _viewModel.CurrentDurationSeconds);
        _osdWindow.Show();
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen)
            return;

        _isFullscreen = false;

        _osdWindow?.Close();
        _osdWindow = null;

        WindowStyle = _savedWindowStyle;
        ResizeMode = _savedResizeMode;
        WindowState = _savedWindowState;

        SettingsBar.Visibility = Visibility.Visible;
        SectionTabs.Visibility = Visibility.Visible;
        StatusBar.Visibility = Visibility.Visible;
        BottomControls.Visibility = Visibility.Visible;
        CategoryPanel.Visibility = Visibility.Visible;
        MainSplitter.Visibility = Visibility.Visible;
        VideoSplitter.Visibility = Visibility.Visible;
        // SeriesPanel.Visibility binding'e bırakılır (bkz. EnterFullscreen).
        CatalogPanel.Visibility = Visibility.Visible;

        CategoryColumn.Width = _savedCategoryWidth;
        MainSplitterColumn.Width = _savedSplitterWidth;
        VideoSplitterRow.Height = _savedVideoSplitterHeight;
        // Kaydedilmis seri satiri 0 ise (yarim kalmis tam ekran / splitter) Auto'ya don.
        SeriesRow.Height = _savedSeriesHeight.IsAbsolute && _savedSeriesHeight.Value <= 0
            ? GridLength.Auto
            : _savedSeriesHeight;
        CatalogRow.Height = _savedCatalogHeight;
    }

    /// <summary>Seri satırı splitter/tam-ekran ile 0'a inmişse Auto'ya geri al.</summary>
    private void EnsureSeriesRowVisible()
    {
        if (SeriesRow.Height.IsAbsolute && SeriesRow.Height.Value <= 0)
            SeriesRow.Height = GridLength.Auto;
    }

    private void Window_BoundsChanged(object? sender, EventArgs e)
    {
        if (_isFullscreen)
            SyncOsdBounds();
    }

    private void SyncOsdBounds()
    {
        if (_osdWindow is null)
            return;

        if (WindowState == WindowState.Maximized)
        {
            var topLeft = PointToScreen(new Point(0, 0));
            var source = PresentationSource.FromVisual(this);
            var dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            var dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            _osdWindow.Left = topLeft.X / dpiX;
            _osdWindow.Top = topLeft.Y / dpiY;
            _osdWindow.Width = ActualWidth;
            _osdWindow.Height = ActualHeight;
        }
        else
        {
            _osdWindow.Left = Left;
            _osdWindow.Top = Top;
            _osdWindow.Width = ActualWidth;
            _osdWindow.Height = ActualHeight;
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        // Sıra kritik: önce OSD + mpv kapanır, sonra HwndHost child pencereyi yok eder.
        _osdWindow?.Close();
        _osdWindow = null;
        _viewModel.Dispose();
        _mpv.Dispose();
        ThemeService.Shutdown();
    }
}
