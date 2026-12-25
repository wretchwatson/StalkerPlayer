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

/// <summary>Ana pencere modeli (partial): çekirdek durum bu dosyada, alanlara göre bölünmüş
/// kısımlar .Portals / .Catalog / .Playback / .ParentalLock partial dosyalarındadır.</summary>
public sealed partial class MainWindowViewModel
{
    // Canlı kesinti sonrası taze linkle yeniden bağlanma bağlamı
    private CatalogItem? _liveItem;
    private int _liveReconnectAttempts;
    private bool _liveReconnectInFlight;
    private DateTime _liveLoadedAtUtc = DateTime.MinValue;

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
            // Tam rehber: toplu get_epg_info (oturumda bir kez) + gerekirse kısa EPG birleşimi.
            var programs = await _session.GetChannelEpgAsync(channel.Id);
            if (SelectedItem != channel)
                return; // kullanıcı başka öğeye geçti

            _epgText = FormatEpgGuide(programs);
            UpdateDetails();
        }
        catch
        {
            // EPG opsiyonel; hata detayı kirletmesin.
        }
    }

    /// <summary>Programları gün başlıklarıyla listeler (en fazla 60 satır).</summary>
    private static string FormatEpgGuide(IReadOnlyList<EpgProgram> programs)
    {
        if (programs.Count == 0)
            return string.Empty;

        var lines = new List<string>();
        string? currentDay = null;
        foreach (var program in programs)
        {
            if (lines.Count >= 60)
            {
                lines.Add("…");
                break;
            }
            if (program.DayText.Length > 0 && program.DayText != currentDay)
            {
                currentDay = program.DayText;
                lines.Add($"— {currentDay} —");
            }
            lines.Add(program.FormatLine());
        }
        return string.Join("\n", lines);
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
            Status = $"Kaldığın yerden devam: {TimeFormat.FormatPosition(r.Position)}";
        }
    }

    /// <summary>MpvController zaman olayı (UI thread'inde). 10 sn'de bir diske yazar.</summary>
    public void OnPositionChanged(double seconds)
    {
        TouchActivity(); // oynatım etkileşim sayılır; kilit film yarıdayken devreye girmez
        // Yeniden bağlanılan canlı yayın 30 sn sorunsuz aktıysa deneme sayacını sıfırla.
        if (_liveReconnectAttempts > 0 && _liveItem is not null &&
            DateTime.UtcNow - _liveLoadedAtUtc >= TimeSpan.FromSeconds(30))
            _liveReconnectAttempts = 0;
        _lastPosition = seconds;
        if (!IsSeeking)
            SeekPosition = seconds;
        ElapsedText = TimeFormat.FormatClock(seconds);
        UpdateRemaining();
        if (_resumeKey is not null && DateTime.UtcNow - _lastResumeSaveUtc >= TimeSpan.FromSeconds(10))
            SaveResumeNow();
    }

    private void UpdateRemaining()
    {
        RemainingText = IsCurrentPlaybackLive
            ? string.Empty
            : _resumeDuration > 0
                ? "-" + TimeFormat.FormatClock(Math.Max(0, _resumeDuration - _lastPosition))
                : "--:--";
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
            _liveItem = type == StalkerContentType.Live ? SelectedItem : null;
            _liveReconnectAttempts = 0;
            _liveLoadedAtUtc = DateTime.UtcNow;
            _player.Load(link.Url, isLive: type == StalkerContentType.Live);
        }
        catch (Exception ex)
        {
            Status = $"Oynatma hatası ({ex.GetType().Name}): {ex.Message}";
        }
    }

    private SeriesSeason? _loadedSeason;

    private async Task LoadSeasonsAsync(CatalogItem seriesItem)
    {
        if (_session is null)
            return;

        _loadedSeriesItem = seriesItem;
        _loadedSeason = null;
        try
        {
            var seasons = await _session.GetSeasonsAsync(seriesItem);
            if (_loadedSeriesItem != seriesItem)
                return; // kullanıcı başka diziye geçti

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
            if (_loadedSeriesItem != seriesItem)
                return;
            Status = $"Sezon hatası ({ex.GetType().Name}): {ex.Message}";
        }
    }

    private async Task LoadEpisodesAsync(SeriesSeason season)
    {
        if (_session is null)
            return;

        _loadedSeason = season;
        try
        {
            var episodes = await _session.GetEpisodesAsync(season);
            if (_loadedSeason != season)
                return; // kullanıcı başka sezona geçti

            Episodes.Clear();
            SelectedEpisode = null;
            foreach (var episode in episodes)
                Episodes.Add(episode);

            Status = $"{season.Name}: {episodes.Count} bölüm.";
        }
        catch (Exception ex)
        {
            if (_loadedSeason != season)
                return;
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
            _liveItem = null;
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

    /// <summary>
    /// Canlı kesintisi (EOF/donma): taze create_link ile yeniden bağlanmayı dener.
    /// Aynı linkin play_token'ı genelde ikinci bağlantıda reddedildiği için link
    /// her denemede yenilenir; en fazla 6 deneme, artan beklemeyle. Kullanıcı
    /// durdurur/başka kanal açarsa yarış koruması döngüyü sessizce bırakır.
    /// </summary>
    private async void OnLivePlaybackInterrupted()
    {
        var item = _liveItem;
        var session = _session;
        if (item is null || session is null || _liveReconnectInFlight)
            return;
        if (_liveReconnectAttempts >= 6)
        {
            Status = $"'{item.Name}' için yeniden bağlanma denemeleri tükendi.";
            return;
        }

        _liveReconnectInFlight = true;
        try
        {
            while (_liveReconnectAttempts < 6)
            {
                var attempt = ++_liveReconnectAttempts;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt, 5)));
                if (!ReferenceEquals(_liveItem, item) || !ReferenceEquals(_session, session) || !IsCurrentPlaybackLive)
                    return;

                try
                {
                    Status = $"Bağlantı koptu — taze linkle yeniden bağlanılıyor ({attempt}/6)…";
                    var link = await session.CreateLinkAsync(StalkerContentType.Live, item.Cmd);
                    if (!ReferenceEquals(_liveItem, item) || !ReferenceEquals(_session, session))
                        return;
                    if (!link.IsDirectlyPlayable)
                    {
                        Status = $"'{item.Name}' için yeniden oynatılabilir link üretilemedi ({attempt}/6).";
                        continue;
                    }

                    _player.SetStreamHeaders(
                        StalkerClient.MagUserAgent,
                        session.Client.BuildPlaybackHeaders());
                    _liveLoadedAtUtc = DateTime.UtcNow;
                    _player.Load(link.Url, isLive: true);
                    return; // yeni Load() başarılı; olası sonraki kesinti olayı yeniden tetikler
                }
                catch (Exception ex)
                {
                    if (!ReferenceEquals(_liveItem, item) || !ReferenceEquals(_session, session))
                        return;
                    Status = $"Yeniden bağlanma hatası ({attempt}/6, {ex.GetType().Name}): {ex.Message}";
                }
            }

            if (ReferenceEquals(_liveItem, item) && ReferenceEquals(_session, session))
                Status = $"'{item.Name}' için yeniden bağlanma denemeleri tükendi.";
        }
        finally
        {
            _liveReconnectInFlight = false;
        }
    }

    [RelayCommand]
    private void Stop()
    {
        _liveItem = null;
        _liveReconnectAttempts = 0;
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
}
