using System.Diagnostics;
using StalkerPlayer.Core;
using StalkerPlayer.Storage;

namespace StalkerPlayer.Stalker;

/// <summary>Katalog senkron ilerlemesi (VM durum satırına taşınır).</summary>
public sealed record CatalogSyncProgress(StalkerContentType Type, int Loaded, int Total, bool Completed);

/// <summary>
/// Tam katalog taraması: tür başına sayfaları tek tek çeker, her sayfayı + konumu
/// transaction ile diske yazar, yarıda kesilirse kaldığı sayfadan devam eder.
/// Paralel sayfalama MAC'in rate-limit/ban yemesine yol açabildiğinden bilinçli
/// olarak tek isteklidir; istekler arası bekleme son sayfanın süresine uyar
/// (200–900 ms + jitter). Auth hatası taramayı durdurur (oturum bir kez yeniler).
/// Canlıda önce `get_all_channels` denenir, kullanılamazsa sayfa taramasına düşülür.
/// </summary>
public static class CatalogSyncService
{
    private const int MaxItemsPerType = 60_000;

    public static async Task SyncTypeAsync(
        StalkerSession session,
        WatchStore store,
        string portalKey,
        StalkerContentType type,
        bool restart = false,
        IProgress<CatalogSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        var state = restart ? null : store.GetCatalogSyncState(portalKey, type);
        var startPage = state is { Completed: false } ? Math.Max(1, state.Value.NextPage) : 1;
        var loaded = startPage > 1 ? store.CatalogCount(portalKey, type) : 0;

        if (type == StalkerContentType.Live && startPage == 1)
        {
            IReadOnlyList<CatalogItem> all = [];
            try
            {
                all = await session.GetAllChannelsAsync(ct);
            }
            catch (StalkerAuthException)
            {
                throw; // oturum yenilemesi zaten denendi; tarama dursun
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Desteklemeyen panel: sayfa taramasına düş.
            }

            if (all.Count > 0)
            {
                var head = all.Take(MaxItemsPerType).ToList();
                store.SaveCatalogPage(portalKey, type, head, nextPage: 2, totalItems: head.Count, completed: true);
                progress?.Report(new(type, head.Count, head.Count, true));
                return;
            }
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        // Devam durumunda tekrar sayfası gelirse "yeni yok" durağını doğru kurmak için
        // mevcut id'ler bilinmiyor; ilk sayfanın katkısı sayılır, tekrar penceresi sonraki sayfalarda işler.
        var total = state?.TotalItems ?? 0;
        var page = startPage;

        while (loaded < MaxItemsPerType)
        {
            ct.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var result = await FetchPageWithRetryAsync(session, type, page, ct);
            watch.Stop();

            var fresh = result.Items.Where(item => item.Id.Length == 0 || seenIds.Add(item.Id)).ToList();
            total = result.HasKnownTotal ? result.TotalItems : total;
            loaded += fresh.Count;

            var exhausted = result.Items.Count == 0 ||
                            (result.HasKnownTotal && total > 0 && loaded >= total) ||
                            (page > startPage && fresh.Count == 0);
            store.SaveCatalogPage(portalKey, type, fresh, nextPage: page + 1, totalItems: total, completed: exhausted);
            progress?.Report(new(type, loaded, total, exhausted));
            if (exhausted)
                return;

            page++;
            // Uyumlu hız: son sayfa ne kadar sürdüyse o kadar bekle (200–900 ms) + jitter.
            var pauseMs = (int)Math.Clamp(watch.ElapsedMilliseconds, 200, 900) + Random.Shared.Next(0, 100);
            await Task.Delay(pauseMs, ct);
        }

        // Üst sınıra ulaşıldı: taramayı tamamlanmış say (kısmi kopya yine de aranabilir).
        store.SaveCatalogPage(portalKey, type, [], nextPage: page, totalItems: total, completed: true);
        progress?.Report(new(type, loaded, total, true));
    }

    private static async Task<CatalogPage> FetchPageWithRetryAsync(
        StalkerSession session, StalkerContentType type, int page, CancellationToken ct)
    {
        try
        {
            return await session.GetOrderedListPageAsync(type, categoryId: null, page, ct);
        }
        catch (StalkerAuthException)
        {
            throw; // oturum yenilemesi zaten denendi; tarama dursun
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Sayfa başına tek retry (IPTVnator crawl deseni).
            await Task.Delay(400, ct);
            return await session.GetOrderedListPageAsync(type, categoryId: null, page, ct);
        }
    }
}
