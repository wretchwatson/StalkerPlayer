using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StalkerPlayer.Core;
using StalkerPlayer.Player;
using StalkerPlayer.Stalker;
using StalkerPlayer.Storage;
using StalkerPlayer.UI.Theming;

namespace StalkerPlayer.UI.ViewModels;

public enum PlayerSection
{
    Live,
    Movies,
    Series,
    Favorites,
}

/// <summary>
/// Ana pencere modeli: portal bağlantısı, Canlı TV / Filmler / Diziler / Favoriler,
/// sayfalı öğe listesi, create_link ile oynatma, EPG ve resume takibi.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly MpvController _player;
    private HttpClient? _http;
    private StalkerSession? _session;
    private int _currentPage;
    private int _totalItems;
    private CatalogItem? _loadedSeriesItem;
    private CancellationTokenSource? _itemsLoadCts;
    private bool _suppressPortalSelectionConnect;

    private readonly WatchStore _store = new();
    private string? _portalKey;
    private string _epgText = string.Empty;

    // Resume (kaldığın yerden devam) bağlamı: şu an oynayan film/bölüm
    private StalkerContentType _resumeType;
    private string? _resumeKey;
    private string _resumeTitle = string.Empty;
    private double _lastPosition;
    private double _resumeDuration;
    private DateTime _lastResumeSaveUtc = DateTime.MinValue;

    public MainWindowViewModel(MpvController player)
    {
        _player = player;
        _player.VolumeChanged += volume =>
        {
            if (Math.Abs(Volume - volume) > 0.01)
            {
                _syncingVolume = true;
                Volume = volume;
                _syncingVolume = false;
            }
        };
        _player.MutedChanged += muted =>
        {
            if (IsMuted != muted)
            {
                _syncingMute = true;
                IsMuted = muted;
                _syncingMute = false;
            }
        };
        _player.LivePlaybackInterrupted += OnLivePlaybackInterrupted;
        ItemsView = CollectionViewSource.GetDefaultView(Items);
        // Görünüm filtresi yalnız Favorilerde uygulanır; diğer bölümlerde Items zaten
        // portal/yerel aramayla süzülmüş gelir (bkz. .Catalog OnItemFilterChanged).
        ItemsView.Filter = item =>
            ActiveSection != PlayerSection.Favorites ||
            (item is CatalogItem ci &&
             (string.IsNullOrWhiteSpace(ItemFilter) ||
              ci.Name.Contains(ItemFilter, StringComparison.OrdinalIgnoreCase)));

        var snapshot = PortalConfigStore.LoadAll();
        foreach (var p in snapshot.Portals)
            Portals.Add(p);

        if (Portals.Count > 0)
        {
            var active = Portals.FirstOrDefault(p => p.Id == snapshot.ActivePortalId) ?? Portals[0];
            _suppressPortalSelectionConnect = true;
            SelectedPortal = active;
            ApplyPortalToFields(active);
            _suppressPortalSelectionConnect = false;
            Status = $"{Portals.Count} kayıtlı liste yüklendi — '{active.Name}' seçili. Bağlan'a bas veya başka liste seç.";
        }
        else
        {
            Status = "Liste adı, portal adresi ve MAC girip Bağlan'a bas.";
        }

        RefreshParentalState();
        _ = CheckAllPortalsHealthAsync();
    }


    public ObservableCollection<PortalProfile> Portals { get; } = [];
    public ObservableCollection<StalkerCategory> Categories { get; } = [];
    public ObservableCollection<CatalogItem> Items { get; } = [];
    public ObservableCollection<SeriesSeason> Seasons { get; } = [];
    public ObservableCollection<SeriesEpisode> Episodes { get; } = [];
    public ICollectionView ItemsView { get; }

    private StalkerContentType CurrentType => ActiveSection switch
    {
        PlayerSection.Live => StalkerContentType.Live,
        PlayerSection.Movies => StalkerContentType.Vod,
        PlayerSection.Series => StalkerContentType.Series,
        // Favorilerde tür öğenin kendisinden gelir (karışık liste).
        PlayerSection.Favorites => SelectedItem?.ContentType ?? StalkerContentType.Live,
        _ => StalkerContentType.Live,
    };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeletePortalCommand))]
    private PortalProfile? _selectedPortal;

    [ObservableProperty]
    private string _portalName = string.Empty;

    [ObservableProperty]
    private string _portalUrl = string.Empty;

    [ObservableProperty]
    private string _macAddress = string.Empty;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeletePortalCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = string.Empty;

    // Görünüm açılır menüsü etiketleri (enum sırası: System, Dark, Light)
    public IReadOnlyList<string> ThemeLabels { get; } = ["Sistem", "Koyu", "Açık"];

    [ObservableProperty]
    private int _themeModeIndex = (int)ThemeService.Mode;

    partial void OnThemeModeIndexChanged(int value) =>
        ThemeService.SetMode((AppThemeMode)Math.Clamp(value, 0, 2));

    [ObservableProperty]
    private string _itemFilter = string.Empty;

    [ObservableProperty]
    private PlayerSection _activeSection = PlayerSection.Live;

    [ObservableProperty]
    private string _sectionTitle = "Canlı TV Kategorileri";

    [ObservableProperty]
    private string _searchHint = "Kanal ara (yerel katalog • portal):";

    [ObservableProperty]
    private StalkerCategory? _selectedCategory;

    [ObservableProperty]
    private CatalogItem? _selectedItem;

    [ObservableProperty]
    private SeriesSeason? _selectedSeason;

    [ObservableProperty]
    private SeriesEpisode? _selectedEpisode;

    [ObservableProperty]
    private bool _isSeriesSection;

    [ObservableProperty]
    private string _selectedItemDetails = string.Empty;

    [ObservableProperty]
    private string _nowPlaying = string.Empty;

    [ObservableProperty]
    private string _timeText = "00:00:00";

    // Alt bar kontrolleri: seek çubuğu + ses (tam ekran OSD ile aynı kaynak: mpv)
    [ObservableProperty]
    private double _seekMaximum;

    [ObservableProperty]
    private double _seekPosition;

    [ObservableProperty]
    private string _elapsedText = "00:00";

    [ObservableProperty]
    private string _remainingText = "--:--";

    [ObservableProperty]
    private double _volume = 100;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteGlyph))]
    private bool _isMuted;

    public string MuteGlyph => IsMuted ? "🔇" : "🔊";
    public bool CanSeek => !IsCurrentPlaybackLive;
    public bool IsSeeking { get; set; }

    private bool _syncingVolume;
    private bool _syncingMute;









    /// <summary>Log satırını UI thread'inde status alanına taşır (sırlar client'ta maskeli).</summary>
    public void LogFromClient(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.InvokeAsync(() => Status = message);
        else
            Status = message;
    }


    private int _busyCount;

    private void BeginBusy()
    {
        _busyCount++;
        IsBusy = true;
    }

    private void EndBusy()
    {
        if (_busyCount > 0)
            _busyCount--;
        IsBusy = _busyCount > 0;
    }



    public void Dispose()
    {
        _idleCts?.Cancel();
        _idleCts?.Dispose();
        _searchCts?.Cancel();
        _syncCts?.Cancel();
        _session?.Dispose();
        SaveResumeNow();
        _itemsLoadCts?.Cancel();
        _itemsLoadCts?.Dispose();
        _itemsLoadCts = null;
        _http?.Dispose();
        _http = null;
    }
}
