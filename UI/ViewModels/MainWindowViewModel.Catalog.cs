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

/// <summary>Bölümler, kategoriler, sayfalı/yöresel/yerel arama ve katalog senkronu.</summary>
public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _searchCts;
    private bool _isPortalSearch;
    private bool _isLocalSearch;
    private bool _suppressFilterSearch;
    private CancellationTokenSource? _syncCts;

    [ObservableProperty]
    private string _syncStatusText = string.Empty;

    [ObservableProperty]
    private bool _isSyncingCatalog;

    partial void OnActiveSectionChanged(PlayerSection value)
    {
        (SectionTitle, SearchHint) = value switch
        {
            PlayerSection.Live => ("Canlı TV Kategorileri", "Kanal ara (yerel katalog • portal):"),
            PlayerSection.Movies => ("Film Kategorileri", "Film ara (yerel katalog • portal):"),
            PlayerSection.Series => ("Dizi Kategorileri", "Dizi ara (yerel katalog • portal):"),
            PlayerSection.Favorites => ("Favorilerim", "Favorilerde ara:"),
            _ => ("Canlı TV Kategorileri", "Kanal ara (yerel katalog • portal):"),
        };
        IsSeriesSection = value == PlayerSection.Series;
        _isPortalSearch = false;
        _isLocalSearch = false;
        ClearItemFilterSilently();
        ItemsView.Refresh();
        if (_session is not null)
            _ = SwitchSectionAsync(value);
    }

    private void ClearItemFilterSilently()
    {
        if (string.IsNullOrEmpty(ItemFilter))
            return;
        _suppressFilterSearch = true;
        try { ItemFilter = string.Empty; }
        finally { _suppressFilterSearch = false; }
    }

    partial void OnSelectedCategoryChanged(StalkerCategory? value)
    {
        UpdateCategoryLockText();
        if (value is null)
            return;
        if (value.Id == LockedCategoryId)
        {
            HandleLockedCategorySelected();
            return;
        }
        if (_session is not null)
            _ = LoadItemsPageAsync(reset: true);
    }

    partial void OnItemFilterChanged(string value)
    {
        if (_suppressFilterSearch)
        {
            ItemsView.Refresh();
            return;
        }
        if (ActiveSection == PlayerSection.Favorites)
        {
            ItemsView.Refresh();
            return;
        }
        if (_session is null)
            return;

        // Yazarken debounce: 350 ms durunca ara (yerel kopya varsa oradan, yoksa portaldan).
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token);
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null)
                    await dispatcher.InvokeAsync(() => _ = LoadItemsPageAsync(reset: true));
                else
                    _ = LoadItemsPageAsync(reset: true);
            }
            catch (OperationCanceledException)
            {
                // Yeni tuş vuruşu.
            }
        });
    }

    private bool CanLoadMore() =>
        _session is not null && !IsBusy && !_isLocalSearch && Items.Count < _totalItems;

    /// <summary>Kayıtlı resume varsa öğeye "Kaldığın" metnini iliştirir.</summary>
    private CatalogItem WithResumeText(CatalogItem item)
    {
        if (_portalKey is null || item.ContentType == StalkerContentType.Live)
            return item;

        var saved = _store.GetResume(_portalKey, item.ContentType, item.Id);
        return saved is { Position: > 15 } r ? item with { ResumeText = TimeFormat.FormatPosition(r.Position) } : item;
    }

    private bool IsLocalCatalogReady(StalkerContentType type) =>
        _portalKey is not null &&
        _store.GetCatalogSyncState(_portalKey, type) is { Completed: true } &&
        _store.CatalogCount(_portalKey, type) > 0;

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
                var visible = _portalKey is null
                    ? 0
                    : _store.GetFavorites(_portalKey)
                        .Count(f => !IsCategoryLockedActive(f.ContentType, f.CategoryId));
                Status = $"Favorilerim: {visible} öğe.";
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

            ReloadLockedCategories();
            Categories.Clear();
            Categories.Add(new StalkerCategory(string.Empty, allTitle));
            foreach (var category in categories)
            {
                if (!IsCategoryLockedActive(type, category.Id))
                    Categories.Add(category);
            }

            var lockedCount = LockedCategoryCount(type);
            if (lockedCount > 0)
                Categories.Add(new StalkerCategory(LockedCategoryId, $"{lockedCount} kategori kilitli — PIN gir"));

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
                {
                    if (!IsCategoryLockedActive(favorite.ContentType, favorite.CategoryId))
                        Items.Add(WithResumeText(favorite));
                }
                _currentPage = 1;
                _totalItems = Items.Count;
                Status = $"Favorilerim: {Items.Count} öğe.";
                return;
            }

            var term = ItemFilter.Trim();
            if (term.Length > 0)
            {
                if (IsLocalCatalogReady(CurrentType))
                {
                    _isLocalSearch = true;
                    _isPortalSearch = false;
                    var hits = _store.SearchCatalog(
                        _portalKey!, CurrentType, term,
                        string.IsNullOrEmpty(SelectedCategory.Id) ? null : SelectedCategory.Id,
                        excludeLocked: IsParentalLockActive);
                    Items.Clear();
                    foreach (var hit in hits)
                        Items.Add(WithResumeText(hit));
                    _currentPage = 1;
                    _totalItems = hits.Count;
                    Status = $"Yerel katalog: '{term}' için {hits.Count} sonuç.";
                    return;
                }

                _isPortalSearch = true;
                _isLocalSearch = false;
            }
            else
            {
                _isPortalSearch = false;
                _isLocalSearch = false;
            }
            var effectiveSearch = _isPortalSearch ? term : null;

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
            var fetched = reset ? 0 : Items.Count;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var result = await _session.GetOrderedListPageAsync(
                    CurrentType, SelectedCategory.Id, page, ct, effectiveSearch);
                pagesThisCall++;
                fetched += result.Items.Count;

                if (reset && page == 1)
                    Items.Clear();

                _currentPage = page;
                _totalItems = result.TotalItems;

                foreach (var item in result.Items)
                {
                    if (!IsCategoryLockedActive(CurrentType, item.CategoryId))
                        Items.Add(WithResumeText(item));
                }

                // Görüntülenen öğeleri önbelleğe al (yerel katalog + arama kaynağı).
                if (_portalKey is not null)
                {
                    try { _store.UpsertCatalogItems(_portalKey, CurrentType, result.Items); }
                    catch { /* önbellek hatası akışı kesmesin */ }
                }

                var done = result.Items.Count == 0 ||
                           fetched >= _totalItems ||
                           !loadAll ||
                           pagesThisCall >= maxAutoPages ||
                           fetched >= maxAutoItems;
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
            Status = effectiveSearch is not null
                ? $"Arama '{effectiveSearch}': {Items.Count} {noun}."
                : $"{SelectedCategory.Title}: {Items.Count}/{_totalItems} {noun} yüklendi";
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

    // ---- Tam katalog senkronu -----------------------------------------------------

    /// <summary>Geçerli bölümün tam kataloğunu arka planda diske çeker (kaldığı yerden devam eder).</summary>
    [RelayCommand]
    private async Task SyncCatalogAsync()
    {
        if (_session is null || _portalKey is null || IsSyncingCatalog)
            return;
        if (ActiveSection == PlayerSection.Favorites)
        {
            Status = "Önce Canlı TV / Filmler / Diziler bölümünü aç.";
            return;
        }

        var type = CurrentType;
        var typeLabel = type switch
        {
            StalkerContentType.Live => "Canlı TV",
            StalkerContentType.Vod => "Filmler",
            _ => "Diziler",
        };

        _syncCts?.Cancel();
        _syncCts = new CancellationTokenSource();
        var ct = _syncCts.Token;
        IsSyncingCatalog = true;
        BeginBusy();
        var progress = new Progress<CatalogSyncProgress>(p =>
        {
            SyncStatusText = p.Completed
                ? $"{typeLabel} katalog senkronu tamam: {p.Loaded} öğe."
                : $"{typeLabel} senkronize ediliyor: {p.Loaded}/{p.Total}...";
            Status = SyncStatusText;
        });

        try
        {
            await CatalogSyncService.SyncTypeAsync(_session, _store, _portalKey, type, restart: false, progress, ct);
            SyncStatusText = $"{typeLabel} katalog senkronu tamam: {_store.CatalogCount(_portalKey, type)} öğe.";
            Status = SyncStatusText;
            if (!string.IsNullOrWhiteSpace(ItemFilter))
                _ = LoadItemsPageAsync(reset: true); // yerel arama artık devrede
        }
        catch (OperationCanceledException)
        {
            SyncStatusText = "Senkron durduruldu — tekrar basınca kaldığı yerden devam eder.";
            Status = SyncStatusText;
        }
        catch (Exception ex)
        {
            SyncStatusText = $"Senkron hatası ({ex.GetType().Name}): {ex.Message}";
            Status = SyncStatusText;
        }
        finally
        {
            IsSyncingCatalog = false;
            EndBusy();
            LoadMoreCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void StopCatalogSync() => _syncCts?.Cancel();
}
