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
        _isPortalSearch = false;
        _isLocalSearch = false;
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

    /// <summary>
    /// Alanlardaki kimlik, seçili profildekiyle aynı VE mod/endpoint keşifle biliniyorsa
    /// kayıtlı config aynen kullanılır (keşif tekrarlanmaz; seri no gibi alanlar korunur).
    /// Değilse adres keşfi çalışır: adaylar yoklanır, mod gözlemle belirlenir.
    /// </summary>
    private bool TryReuseStoredConfig(out PortalConfig config)
    {
        config = null!;
        var profile = SelectedPortal;
        if (profile is null || profile.Config.Mode == PortalMode.Unknown)
            return false;

        var stored = profile.Config;
        var matches =
            string.Equals(stored.PortalUrl.Trim(), PortalUrl.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(stored.MacAddress, MacAddress.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(stored.Username ?? string.Empty, Username.Trim(), StringComparison.Ordinal) &&
            string.Equals(stored.Password ?? string.Empty, Password, StringComparison.Ordinal);
        if (!matches)
            return false;

        config = stored;
        return true;
    }

    /// <summary>Seri no yalnız aynı portal/MAC düzenleniyorsa taşınır (başka porta sızdırma).</summary>
    private string? StoredSerialIfSameEndpoint()
    {
        var stored = SelectedPortal?.Config;
        if (stored is null)
            return null;
        return string.Equals(stored.PortalUrl.Trim(), PortalUrl.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(stored.MacAddress, MacAddress.Trim(), StringComparison.OrdinalIgnoreCase)
            ? stored.SerialNumber
            : null;
    }

    private async Task<PortalConfig> DiscoverConfigAsync()
    {
        var result = await PortalDiscoveryService.DiscoverAsync(
            _http!,
            PortalUrl, MacAddress,
            string.IsNullOrWhiteSpace(Username) ? null : Username,
            string.IsNullOrEmpty(Password) ? null : Password,
            StoredSerialIfSameEndpoint(),
            log: LogFromClient);
        if (result.UsedFallback && result.Warning is not null)
            Status = result.Warning;
        return result.Config;
    }

    private async Task OpenSessionAsync(PortalConfig config)
    {
        UpsertActivePortal(config);
        _portalKey = WatchStore.PortalKeyFor(config);
        RefreshParentalState();
        ClearCatalogView();

        _session?.Dispose();
        var client = new StalkerClient(_http!, config, LogFromClient);
        _session = new StalkerSession(client);

        await _session.EnsureAuthenticatedAsync();
        Status = "Bağlandı — kategoriler yükleniyor...";
        await SwitchSectionAsync(ActiveSection);
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (IsBusy)
            return; // doğrudan çağrılarda da (profil değişimi/silme sonrası) yarış koru

        PortalConfig template;
        try
        {
            template = PortalConfig.Create(PortalUrl, MacAddress); // biçim doğrulaması (hata mesajı için)
        }
        catch (Exception ex)
        {
            Status = "Ayar hatası: " + ex.Message;
            return;
        }

        // Aynı URL+MAC için kayıtlı eski config: keşif endpoint'i değiştirirse
        // portal anahtarı değişir; eski verinin yetim kalmaması için remap notu tutulur.
        var previousConfig = Portals
            .Select(p => p.Config)
            .FirstOrDefault(c =>
                string.Equals(c.MacAddress, template.MacAddress, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.PortalUrl.Trim(), PortalUrl.Trim(), StringComparison.OrdinalIgnoreCase));

        void RemapIfEndpointChanged(PortalConfig resolved)
        {
            var newKey = WatchStore.PortalKeyFor(resolved);
            // Aday eski anahtarlar: kayıtlı profilin anahtarı VE elle girilen adresin
            // varsayılan (portal.php türetimi) anahtarı — liste elle yeniden girilse de
            // eski veritabanı verisi (favori/resume/katalog) yeni anahtara taşınır.
            var candidates = new[]
            {
                previousConfig is null ? null : WatchStore.PortalKeyFor(previousConfig),
                WatchStore.PortalKeyFor(template),
            };
            foreach (var oldKey in candidates.Distinct())
            {
                if (oldKey is null || string.Equals(oldKey, newKey, StringComparison.Ordinal))
                    continue;
                try { _store.RemapPortalKey(oldKey, newKey); }
                catch { /* veri taşıma hatası bağlantıyı kesmesin */ }
            }
        }

        BeginBusy();
        var discovered = false;
        try
        {
            _session?.Dispose();
            _http?.Dispose();
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

            PortalConfig config;
            if (TryReuseStoredConfig(out var stored))
            {
                config = stored;
            }
            else
            {
                config = await DiscoverConfigAsync();
                discovered = true;
            }

            RemapIfEndpointChanged(config);
            await OpenSessionAsync(config);
        }
        catch (StalkerAuthException) when (!discovered)
        {
            // Tembel onarım: saklı/açık mod yanlış olabilir — bir kez keşfedip yeniden bağlan.
            try
            {
                Status = "Bağlantı kimlik hatası — portal yeniden keşfediliyor...";
                var repaired = await DiscoverConfigAsync();
                RemapIfEndpointChanged(repaired);
                _session?.Dispose();
                await OpenSessionAsync(repaired);
            }
            catch (Exception ex)
            {
                Status = $"Bağlantı hatası ({ex.GetType().Name}): {ex.Message}";
            }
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
        _session?.Dispose(); // watchdog döngüsünü de durdurur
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
            _session?.Dispose();
            _session = null;
            _portalKey = null;
            ClearCatalogView();
            NewPortal();
            Status = $"'{removed.Name}' silindi.";
        }
    }

    private bool CanDeletePortal() => !IsBusy && SelectedPortal is not null;
}
