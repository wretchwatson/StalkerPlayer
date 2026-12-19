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
        ItemsView = CollectionViewSource.GetDefaultView(Items);
        ItemsView.Filter = item =>
            item is CatalogItem ci &&
            (string.IsNullOrWhiteSpace(ItemFilter) ||
             ci.Name.Contains(ItemFilter, StringComparison.OrdinalIgnoreCase));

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

        _ = CheckAllPortalsHealthAsync();
    }

    private async Task CheckPortalHealthAsync(PortalProfile profile)
    {
        var health = await PortalHealthChecker.CheckAsync(profile.Config);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            await dispatcher.InvokeAsync(() => profile.Health = health);
        else
            profile.Health = health;
    }

    private async Task CheckAllPortalsHealthAsync()
    {
        var tasks = Portals.Select(CheckPortalHealthAsync).ToList();
        if (tasks.Count > 0)
            await Task.WhenAll(tasks);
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
    private string _searchHint = "Kanal ara (yüklü olanlarda):";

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

    partial void OnVolumeChanged(double value)
    {
        if (_syncingVolume)
            return;

        if (_player.IsInitialized)
            _player.SetVolume(value);

        if (value > 0 && IsMuted)
        {
            _syncingMute = true;
            IsMuted = false;
            _syncingMute = false;
            if (_player.IsInitialized)
                _player.SetMuted(false);
        }
    }

    partial void OnIsMutedChanged(bool value)
    {
        if (!_syncingMute && _player.IsInitialized)
            _player.SetMuted(value);
    }

    [RelayCommand]
    private void ToggleMute()
    {
        if (_player.IsInitialized)
            IsMuted = !IsMuted; // OnIsMutedChanged mpv'ye iletir
    }

    [RelayCommand]
    private void SeekBack()
    {
        if (!IsCurrentPlaybackLive && _player.IsInitialized && _player.HasFile)
            _player.SeekRelative(-10);
    }

    [RelayCommand]
    private void SeekForward()
    {
        if (!IsCurrentPlaybackLive && _player.IsInitialized && _player.HasFile)
            _player.SeekRelative(10);
    }

    /// <summary>Alt bardaki seek çubuğu bırakıldığında (veya tıklanınca) çağrılır.</summary>
    public void SeekToPoint(double seconds)
    {
        if (!IsCurrentPlaybackLive && _player.IsInitialized && _player.HasFile)
            _player.SeekTo(seconds);
    }

    [ObservableProperty]
    private string _favoriteButtonText = "☆ Favoriye Ekle";

    partial void OnItemFilterChanged(string value) => ItemsView.Refresh();

    partial void OnSelectedPortalChanged(PortalProfile? value)
    {
        if (_suppressPortalSelectionConnect || value is null)
            return;

        ApplyPortalToFields(value);
        PortalConfigStore.SaveAll(Portals, value.Id);
        ClearCatalogView();

        // Bağlantı sürerken ikinci bağlantıyı doğrudan başlatma (yarış durumu);
        // alanlar yeni portala geçti, kullanıcı bitince Bağlan'a basar.
        if (IsBusy)
        {
            Status = "Bağlantı sürüyor — bitince Bağlan'a bas.";
            return;
        }

        _ = ConnectAsync();
    }

    private void ApplyPortalToFields(PortalProfile profile)
    {
        PortalName = profile.Name;
        PortalUrl = profile.Config.PortalUrl;
        MacAddress = profile.Config.MacAddress;
        Username = profile.Config.Username ?? string.Empty;
        Password = profile.Config.Password ?? string.Empty;
    }

    private void ClearCatalogView()
    {
        _itemsLoadCts?.Cancel();
        Categories.Clear();
        Items.Clear();
        Seasons.Clear();
        Episodes.Clear();
        SelectedCategory = null;
        SelectedItem = null;
        SelectedSeason = null;
        SelectedEpisode = null;
        SelectedItemDetails = string.Empty;
    }

    partial void OnActiveSectionChanged(PlayerSection value)
    {
        (SectionTitle, SearchHint) = value switch
        {
            PlayerSection.Live => ("Canlı TV Kategorileri", "Kanal ara (yüklü olanlarda):"),
            PlayerSection.Movies => ("Film Kategorileri", "Film ara (yüklü olanlarda):"),
            PlayerSection.Series => ("Dizi Kategorileri", "Dizi ara (yüklü olanlarda):"),
            PlayerSection.Favorites => ("Favorilerim", "Favorilerde ara:"),
            _ => ("Canlı TV Kategorileri", "Kanal ara (yüklü olanlarda):"),
        };
        IsSeriesSection = value == PlayerSection.Series;
        if (_session is not null)
            _ = SwitchSectionAsync(value);
    }

    partial void OnSelectedCategoryChanged(StalkerCategory? value)
    {
        if (value is not null && _session is not null)
            _ = LoadItemsPageAsync(reset: true);
    }

    partial void OnSelectedItemChanged(CatalogItem? value)
    {
        _epgText = string.Empty;
        if (value is null)
        {
            SelectedItemDetails = string.Empty;
            FavoriteButtonText = "☆ Favoriye Ekle";
            return;
        }

        UpdateDetails();
        UpdateFavoriteText();
        IsSeriesSection = CurrentType == StalkerContentType.Series;

        if (CurrentType == StalkerContentType.Series && _session is not null)
            _ = LoadSeasonsAsync(value);
        else if (value.ContentType == StalkerContentType.Live && _session is not null)
            _ = LoadEpgAsync(value);
    }

    private void UpdateDetails()
    {
        if (SelectedItem is null)
        {
            SelectedItemDetails = string.Empty;
            return;
        }

        var meta = string.Join("  •  ", new[] { SelectedItem.Year, SelectedItem.Rating, SelectedItem.Duration }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        var head = string.IsNullOrWhiteSpace(SelectedItem.Description)
            ? meta
            : (string.IsNullOrEmpty(meta) ? SelectedItem.Description : meta + "\n" + SelectedItem.Description);

        SelectedItemDetails = string.IsNullOrEmpty(_epgText)
            ? head
            : (string.IsNullOrEmpty(head) ? _epgText : head + "\n— EPG —\n" + _epgText);
    }

    private void UpdateFavoriteText()
    {
        FavoriteButtonText = _portalKey is not null && SelectedItem is not null &&
                             _store.IsFavorite(_portalKey, SelectedItem.ContentType, SelectedItem.Id)
            ? "★ Favoriden Çıkar"
            : "☆ Favoriye Ekle";
    }

    private async Task LoadEpgAsync(CatalogItem channel)
    {
        if (_session is null)
            return;

        try
        {
            var rows = await _session.GetShortEpgAsync(channel.Id);
            if (SelectedItem != channel)
                return; // kullanıcı başka öğeye geçti

            _epgText = string.Join("\n", rows.Take(4).Select(r => $"{r.Time}  {r.Name}"));
            UpdateDetails();
        }
        catch
        {
            // EPG opsiyonel; hata detayı kirletmesin.
        }
    }

    // ---- Resume (kaldığın yerden devam) -------------------------------------

    private void SetupResumeContext(StalkerContentType type, string key, string title)
    {
        SeekMaximum = 0;
        SeekPosition = 0;
        ElapsedText = "00:00";
        RemainingText = IsCurrentPlaybackLive ? string.Empty : "--:--";

        _resumeActive = type is StalkerContentType.Vod or StalkerContentType.Series;
        _resumeType = type;
        _resumeKey = _resumeActive ? key : null;
        _resumeTitle = title;
        _resumeDuration = 0;
        _lastPosition = 0;
        _lastResumeSaveUtc = DateTime.MinValue;
    }

    private bool _resumeActive;

    private void ApplyResumeIfAny(StalkerContentType type, string key)
    {
        if (_portalKey is null || !_resumeActive)
            return;

        var saved = _store.GetResume(_portalKey, type, key);
        if (saved is { Position: > 15 } r && (r.Duration <= 0 || r.Position < r.Duration - 30))
        {
            _lastPosition = r.Position;
            _player.SeekAfterLoad(r.Position);
            Status = $"Kaldığın yerden devam: {FormatPosition(r.Position)}";
        }
    }

    /// <summary>MpvController zaman olayı (UI thread'inde). 10 sn'de bir diske yazar.</summary>
    public void OnPositionChanged(double seconds)
    {
        _lastPosition = seconds;
        if (!IsSeeking)
            SeekPosition = seconds;
        ElapsedText = FormatClock(seconds);
        UpdateRemaining();
        if (_resumeKey is not null && DateTime.UtcNow - _lastResumeSaveUtc >= TimeSpan.FromSeconds(10))
            SaveResumeNow();
    }

    private void UpdateRemaining()
    {
        RemainingText = IsCurrentPlaybackLive
            ? string.Empty
            : _resumeDuration > 0
                ? "-" + FormatClock(Math.Max(0, _resumeDuration - _lastPosition))
                : "--:--";
    }

    private static string FormatClock(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSeek))]
    private bool _isCurrentPlaybackLive;

    public string CurrentPrimaryTitle { get; private set; } = string.Empty;
    public string? CurrentSecondaryTitle { get; private set; }
    public double CurrentPositionSeconds => _lastPosition;
    public double CurrentDurationSeconds => _resumeDuration;

    public void OnDurationChanged(double seconds)
    {
        _resumeDuration = seconds;
        SeekMaximum = seconds;
        UpdateRemaining();
    }

    public void SaveResumeNow()
    {
        if (_portalKey is null || _resumeKey is null || _lastPosition < 10)
            return;

        try
        {
            _store.UpsertResume(_portalKey, _resumeType, _resumeKey, _resumeTitle, _lastPosition, _resumeDuration);
            _lastResumeSaveUtc = DateTime.UtcNow;
        }
        catch
        {
            // Kayıt hatası oynatmayı kesmesin.
        }
    }

    public static string FormatPosition(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    [RelayCommand]
    private void ToggleFavorite()
    {
        if (_portalKey is null || SelectedItem is null)
        {
            Status = "Önce portal'a bağlan.";
            return;
        }

        var nowFavorite = _store.ToggleFavorite(_portalKey, SelectedItem.ContentType, SelectedItem);
        if (!nowFavorite && ActiveSection == PlayerSection.Favorites)
        {
            Items.Remove(SelectedItem);
            _totalItems = Items.Count;
        }

        UpdateFavoriteText();
        Status = nowFavorite
            ? $"'{SelectedItem.Name}' favorilere eklendi."
            : $"'{SelectedItem.Name}' favorilerden çıkarıldı.";
    }

    partial void OnSelectedSeasonChanged(SeriesSeason? value)
    {
        if (value is not null && _session is not null)
            _ = LoadEpisodesAsync(value);
    }

    private bool CanLoadMore() => _session is not null && !IsBusy && Items.Count < _totalItems;

    /// <summary>Kayıtlı resume varsa öğeye "Kaldığın" metnini iliştirir.</summary>
    private CatalogItem WithResumeText(CatalogItem item)
    {
        if (_portalKey is null || item.ContentType == StalkerContentType.Live)
            return item;

        var saved = _store.GetResume(_portalKey, item.ContentType, item.Id);
        return saved is { Position: > 15 } r ? item with { ResumeText = FormatPosition(r.Position) } : item;
    }

    /// <summary>Log satırını UI thread'inde status alanına taşır (sırlar client'ta maskeli).</summary>
    public void LogFromClient(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.InvokeAsync(() => Status = message);
        else
            Status = message;
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (IsBusy)
            return; // doğrudan çağrılarda da (profil değişimi/silme sonrası) yarış koru

        PortalConfig config;
        try
        {
            config = PortalConfig.Create(
                PortalUrl, MacAddress,
                string.IsNullOrWhiteSpace(Username) ? null : Username,
                string.IsNullOrEmpty(Password) ? null : Password);
        }
        catch (Exception ex)
        {
            Status = "Ayar hatası: " + ex.Message;
            return;
        }

        BeginBusy();
        try
        {
            UpsertActivePortal(config);
            _portalKey = WatchStore.PortalKeyFor(config);
            ClearCatalogView();

            _session?.Dispose();
            _http?.Dispose();
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var client = new StalkerClient(_http, config, LogFromClient);
            _session = new StalkerSession(client);

            await _session.EnsureAuthenticatedAsync();
            Status = "Bağlandı — kategoriler yükleniyor...";
            await SwitchSectionAsync(ActiveSection);
        }
        catch (Exception ex)
        {
            Status = $"Bağlantı hatası ({ex.GetType().Name}): {ex.Message}";
        }
        finally
        {
            EndBusy();
            LoadMoreCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanConnect() => !IsBusy;

    private void UpsertActivePortal(PortalConfig config)
    {
        var name = string.IsNullOrWhiteSpace(PortalName)
            ? PortalConfigStore.DefaultNameFor(config)
            : PortalName.Trim();
        PortalName = name;

        PortalProfile? target = SelectedPortal;
        if (target is null)
        {
            var key = WatchStore.PortalKeyFor(config);
            target = Portals.FirstOrDefault(p => WatchStore.PortalKeyFor(p.Config) == key);
        }

        PortalProfile? checkedProfile = null;

        _suppressPortalSelectionConnect = true;
        try
        {
            if (target is not null)
            {
                var updated = new PortalProfile { Id = target.Id, Name = name, Config = config };
                var idx = Portals.IndexOf(target);
                if (idx >= 0)
                    Portals[idx] = updated;
                SelectedPortal = updated;
                checkedProfile = updated;
            }
            else
            {
                var created = new PortalProfile { Id = Guid.NewGuid().ToString("N"), Name = name, Config = config };
                Portals.Add(created);
                SelectedPortal = created;
                checkedProfile = created;
            }
        }
        finally
        {
            _suppressPortalSelectionConnect = false;
        }

        PortalConfigStore.SaveAll(Portals, SelectedPortal?.Id);

        if (checkedProfile is not null)
            _ = CheckPortalHealthAsync(checkedProfile);
    }

    [RelayCommand]
    private void NewPortal()
    {
        if (IsBusy)
        {
            Status = "Bağlantı sürerken yeni liste açılamaz.";
            return;
        }

        _suppressPortalSelectionConnect = true;
        SelectedPortal = null;
        _suppressPortalSelectionConnect = false;

        // Eski portalın oturumu/kataloğu geride kalmasın (favoriler de eski anahtara yazılmasın).
        _session = null;
        _portalKey = null;
        _totalItems = 0;
        _currentPage = 0;
        ClearCatalogView();

        PortalName = string.Empty;
        PortalUrl = string.Empty;
        MacAddress = string.Empty;
        Username = string.Empty;
        Password = string.Empty;
        Status = "Yeni Stalker listesi bilgilerini girip Bağlan'a bas.";
    }

    [RelayCommand(CanExecute = nameof(CanDeletePortal))]
    private void DeletePortal()
    {
        if (SelectedPortal is null)
            return;

        var removed = SelectedPortal;
        var idx = Portals.IndexOf(removed);

        _suppressPortalSelectionConnect = true;
        Portals.Remove(removed);
        var next = Portals.Count > 0 ? Portals[Math.Min(idx, Portals.Count - 1)] : null;
        SelectedPortal = next;
        _suppressPortalSelectionConnect = false;

        PortalConfigStore.SaveAll(Portals, next?.Id);

        if (next is not null)
        {
            ApplyPortalToFields(next);
            ClearCatalogView();
            _ = ConnectAsync();
        }
        else
        {
            _session = null;
            _portalKey = null;
            ClearCatalogView();
            NewPortal();
            Status = $"'{removed.Name}' silindi.";
        }
    }

    private bool CanDeletePortal() => !IsBusy && SelectedPortal is not null;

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

    private async Task SwitchSectionAsync(PlayerSection section)
    {
        if (_session is null)
            return;

        BeginBusy();
        try
        {
            if (section == PlayerSection.Favorites)
            {
                Categories.Clear();
                Categories.Add(new StalkerCategory("fav", "Favorilerim"));
                var count = _portalKey is null ? 0 : _store.GetFavorites(_portalKey).Count;
                Status = $"Favorilerim: {count} öğe.";
                SelectedCategory = Categories[0]; // → favoriler yüklenir
                return;
            }

            var type = section switch
            {
                PlayerSection.Live => StalkerContentType.Live,
                PlayerSection.Movies => StalkerContentType.Vod,
                PlayerSection.Series => StalkerContentType.Series,
                _ => StalkerContentType.Live,
            };
            var categories = await _session.GetCategoriesAsync(type);

            var (allTitle, label) = type switch
            {
                StalkerContentType.Live => ("Tüm Kanallar", "Canlı TV"),
                StalkerContentType.Vod => ("Tüm Filmler", "Filmler"),
                _ => ("Tüm Diziler", "Diziler"),
            };

            Categories.Clear();
            Categories.Add(new StalkerCategory(string.Empty, allTitle));
            foreach (var category in categories)
                Categories.Add(category);

            Status = $"{label}: {categories.Count} kategori.";
            SelectedCategory = Categories[0]; // → ilk sayfa yüklenir
        }
        catch (Exception ex)
        {
            Status = $"Kategori hatası ({ex.GetType().Name}): {ex.Message}";
        }
        finally
        {
            EndBusy();
            LoadMoreCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private async Task LoadMoreAsync() => await LoadItemsPageAsync(reset: false);

    private async Task LoadItemsPageAsync(bool reset)
    {
        if (_session is null || SelectedCategory is null)
            return;

        // Yeni kategori/bölüm seçilirse önceki yüklemeyi iptal et (Favoriler dahil eski liste karışmasın).
        // Dispose etme: önceki yükleme token'ı hâlâ kullanıyor olabilir (yarış); CTS'i GC toplar.
        _itemsLoadCts?.Cancel();
        _itemsLoadCts = new CancellationTokenSource();
        var ct = _itemsLoadCts.Token;

        BeginBusy();
        try
        {
            if (ActiveSection == PlayerSection.Favorites)
            {
                var favorites = _portalKey is null ? [] : _store.GetFavorites(_portalKey);
                Items.Clear();
                foreach (var favorite in favorites)
                    Items.Add(WithResumeText(favorite));
                _currentPage = 1;
                _totalItems = favorites.Count;
                Status = $"Favorilerim: {favorites.Count} öğe.";
                return;
            }

            // Belirli bir kategoride TÜM öğeler çekilir (örn. 70 öğe = 5 sayfa);
            // "Tüm ..."/panelin "All" kategorisi devasa olduğundan tek sayfayla yetinilir.
            // Güvenlik tavanı: kategori başına en fazla 700 öğe / 50 sayfa otomatik çekilir.
            const int maxAutoItems = 700;
            const int maxAutoPages = 50;
            var loadAll = reset &&
                          !string.IsNullOrEmpty(SelectedCategory.Id) &&
                          !SelectedCategory.Title.Equals("All", StringComparison.OrdinalIgnoreCase);

            var page = reset ? 1 : _currentPage + 1;
            var pagesThisCall = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var result = await _session.GetOrderedListPageAsync(CurrentType, SelectedCategory.Id, page, ct);
                pagesThisCall++;

                if (reset && page == 1)
                    Items.Clear();

                _currentPage = page;
                _totalItems = result.TotalItems;

                foreach (var item in result.Items)
                    Items.Add(WithResumeText(item));

                // Görüntülenen öğeleri önbelleğe al (ileride çevrimdışı listeleme için).
                if (_portalKey is not null)
                {
                    try { _store.UpsertCatalogItems(_portalKey, CurrentType, result.Items); }
                    catch { /* önbellek hatası akışı kesmesin */ }
                }

                var done = result.Items.Count == 0 ||
                           Items.Count >= _totalItems ||
                           !loadAll ||
                           pagesThisCall >= maxAutoPages ||
                           Items.Count >= maxAutoItems;
                if (done)
                    break;

                Status = $"{SelectedCategory.Title}: yükleniyor {Items.Count}/{_totalItems}...";
                page++;
            }
            var noun = CurrentType switch
            {
                StalkerContentType.Live => "kanal",
                StalkerContentType.Vod => "film",
                _ => "dizi",
            };
            Status = $"{SelectedCategory.Title}: {Items.Count}/{_totalItems} {noun} yüklendi";
        }
        catch (OperationCanceledException)
        {
            // Yeni kategori seçildi; sessizce vazgeç.
        }
        catch (Exception ex)
        {
            Status = $"Liste hatası ({ex.GetType().Name}): {ex.Message}";
        }
        finally
        {
            EndBusy();
            LoadMoreCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private async Task PlaySelectedAsync()
    {
        if (_session is null || SelectedItem is null)
            return;

        // Dizilerde çift tık doğrudan oynatmaz; sezonları yükler (bölüm ayrıca seçilir).
        if (SelectedItem.ContentType == StalkerContentType.Series)
        {
            await LoadSeasonsAsync(SelectedItem);
            return;
        }

        try
        {
            var type = SelectedItem.ContentType;
            var link = await _session.CreateLinkAsync(type, SelectedItem.Cmd);
            if (!link.IsDirectlyPlayable)
            {
                Status = $"'{SelectedItem.Name}' için doğrudan oynatılabilir link üretilemedi.";
                return;
            }

            _player.SetStreamHeaders(
                StalkerClient.MagUserAgent,
                _session.Client.BuildPlaybackHeaders());

            NowPlaying = type == StalkerContentType.Live || string.IsNullOrWhiteSpace(SelectedItem.Year)
                ? SelectedItem.Name
                : $"{SelectedItem.Name} ({SelectedItem.Year})";

            IsCurrentPlaybackLive = type == StalkerContentType.Live;
            CurrentPrimaryTitle = SelectedItem.Name;
            CurrentSecondaryTitle = type == StalkerContentType.Live
                ? SelectedCategory?.Title
                : string.Join(" • ", new[] { SelectedItem.Year, SelectedItem.Rating, SelectedItem.Duration }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));

            SaveResumeNow(); // önceki içerikten çıkıyorsak konumunu kaydet
            SetupResumeContext(type, SelectedItem.Id, NowPlaying);
            ApplyResumeIfAny(type, SelectedItem.Id);
            _player.Load(link.Url);
        }
        catch (Exception ex)
        {
            Status = $"Oynatma hatası ({ex.GetType().Name}): {ex.Message}";
        }
    }

    private async Task LoadSeasonsAsync(CatalogItem seriesItem)
    {
        if (_session is null)
            return;

        _loadedSeriesItem = seriesItem;
        try
        {
            var seasons = await _session.GetSeasonsAsync(seriesItem);
            Seasons.Clear();
            Episodes.Clear();
            SelectedSeason = null;
            SelectedEpisode = null;

            foreach (var season in seasons)
                Seasons.Add(season);

            Status = seasons.Count > 0
                ? $"{seriesItem.Name}: {seasons.Count} sezon."
                : $"'{seriesItem.Name}' için sezon bulunamadı.";

            if (Seasons.Count > 0)
                SelectedSeason = Seasons[0]; // → bölümler yüklenir
        }
        catch (Exception ex)
        {
            Status = $"Sezon hatası ({ex.GetType().Name}): {ex.Message}";
        }
    }

    private async Task LoadEpisodesAsync(SeriesSeason season)
    {
        if (_session is null)
            return;

        try
        {
            var episodes = await _session.GetEpisodesAsync(season);
            Episodes.Clear();
            SelectedEpisode = null;
            foreach (var episode in episodes)
                Episodes.Add(episode);

            Status = $"{season.Name}: {episodes.Count} bölüm.";
        }
        catch (Exception ex)
        {
            Status = $"Bölüm listesi hatası ({ex.GetType().Name}): {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PlayEpisodeAsync()
    {
        if (_session is null || SelectedEpisode is null || SelectedSeason is null)
            return;

        try
        {
            // Bölüm oynatma: create_link, type=vod + series=<bölüm> (her iki varyantta da böyle).
            var link = await _session.CreateLinkAsync(
                StalkerContentType.Vod, SelectedEpisode.Cmd, SelectedEpisode.SeriesParam);
            if (!link.IsDirectlyPlayable)
            {
                Status = $"'{SelectedEpisode.Name}' için doğrudan oynatılabilir link üretilemedi.";
                return;
            }

            _player.SetStreamHeaders(
                StalkerClient.MagUserAgent,
                _session.Client.BuildPlaybackHeaders());

            NowPlaying = $"{_loadedSeriesItem?.Name} • {SelectedSeason.Name} • {SelectedEpisode.Name}";
            IsCurrentPlaybackLive = false;
            CurrentPrimaryTitle = _loadedSeriesItem?.Name ?? SelectedEpisode.Name;
            CurrentSecondaryTitle = $"{SelectedSeason.Name} • {SelectedEpisode.Name}";
            var resumeKey = $"{_loadedSeriesItem?.Id}|{SelectedSeason.Id}|{SelectedEpisode.SeriesParam}";
            SaveResumeNow();
            SetupResumeContext(StalkerContentType.Vod, resumeKey, NowPlaying);
            ApplyResumeIfAny(StalkerContentType.Vod, resumeKey);
            _player.Load(link.Url);
        }
        catch (Exception ex)
        {
            Status = $"Bölüm oynatma hatası ({ex.GetType().Name}): {ex.Message}";
        }
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (_player.IsInitialized)
            _player.TogglePause();
    }

    [RelayCommand]
    private void Stop()
    {
        if (_player.IsInitialized)
        {
            SaveResumeNow();
            _resumeKey = null;
            _player.Stop();
            NowPlaying = string.Empty;
            CurrentPrimaryTitle = string.Empty;
            CurrentSecondaryTitle = null;
            IsCurrentPlaybackLive = false;
            SeekPosition = 0;
            SeekMaximum = 0;
            ElapsedText = "00:00";
            RemainingText = "--:--";
        }
    }

    public void Dispose()
    {
        SaveResumeNow();
        _itemsLoadCts?.Cancel();
        _itemsLoadCts?.Dispose();
        _itemsLoadCts = null;
        _http?.Dispose();
        _http = null;
    }
}
