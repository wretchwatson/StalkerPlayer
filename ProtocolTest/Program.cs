using System.Collections;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using StalkerPlayer.Core;
using StalkerPlayer.Stalker;
using StalkerPlayer.Storage;
using StalkerPlayer.UI.Converters;

namespace StalkerPlayer.ProtocolTest;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length >= 2 && !args[0].StartsWith("--", StringComparison.Ordinal))
            return await RunLiveAsync(args[0], args[1]);

        Console.WriteLine("== StalkerPlayer protokol fixture testleri (sahte portal) ==");
        await RunFixturesAsync();
        Console.WriteLine($"Sonuç: {_passed} PASS, {_failed} FAIL");
        return _failed == 0 ? 0 : 2;
    }

    // ---- Canlı test: Program <portalUrl> <MAC>  (kimlik env ile: STALKER_USER / STALKER_PASS)
    private static async Task<int> RunLiveAsync(string portalUrl, string mac)
    {
        var config = PortalConfig.Create(
            portalUrl, mac,
            username: Environment.GetEnvironmentVariable("STALKER_USER"),
            password: Environment.GetEnvironmentVariable("STALKER_PASS"));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var client = new StalkerClient(http, config, Console.WriteLine);
        var session = new StalkerSession(client);

        try
        {
            await session.EnsureAuthenticatedAsync();
            Console.WriteLine("Kimlik doğrulama OK");

            foreach (var type in new[] { StalkerContentType.Live, StalkerContentType.Vod, StalkerContentType.Series })
            {
                var categories = await session.GetCategoriesAsync(type);
                Console.WriteLine($"{type}: {categories.Count} kategori → {string.Join(", ", categories.Take(8).Select(c => c.Title))}");

                var firstCategory = categories.FirstOrDefault()?.Id;
                var page = await session.GetOrderedListPageAsync(type, firstCategory, 1);
                Console.WriteLine($"  ilk sayfa: {page.Items.Count}/{page.TotalItems} öğe");
                foreach (var item in page.Items.Take(3))
                    Console.WriteLine($"    - [{item.Id}] {item.Name}");

                if (page.Items.Count > 0 && type != StalkerContentType.Series)
                {
                    var link = await session.CreateLinkAsync(type, page.Items[0].Cmd);
                    Console.WriteLine($"  create_link: playable={link.IsDirectlyPlayable} url={SanitizeUrl(link.Url)}");
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"HATA ({ex.GetType().Name}): {client.Redact(ex.Message)}");
            return 2;
        }
    }

    private static string SanitizeUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}?(...)";
        return url.Length <= 80 ? url : url[..80] + "…";
    }

    // ---- Fixture testleri -------------------------------------------------------

    private static async Task RunFixturesAsync()
    {
        // MAC normalizasyonu + endpoint çözümleme
        var config = PortalConfig.Create("http://portal.example.test/c", "00-1a-79-00-00-01");
        Check(config.MacAddress == "00:1A:79:00:00:01", "MAC normalize (tireli → kanonik)");
        Check(config.EndpointUri.ToString() == "http://portal.example.test/c/portal.php", "endpoint: /c → /c/portal.php");
        Check(config.BasePath == "/c", "BasePath = /c");
        CheckThrows(() => PortalConfig.Create("http://portal.example.test/", "xyz"), "geçersiz MAC reddedilir");

        // prehash: SHA1(büyük harf, iki noktalı MAC)
        var expectedPrehash = Convert.ToHexString(
            SHA1.HashData(Encoding.UTF8.GetBytes("00:1A:79:00:00:01"))).ToLowerInvariant();
        Check(StalkerClient.GeneratePrehash("00:1a:79:00:00:01") == expectedPrehash, "prehash = SHA1(MAC)");

        // cmd normalleştirme birim kontrolleri
        Check(StalkerPlaybackCommand.Normalize("ffmpeg HTTPS://CDN.example.test/A.ts") == "HTTPS://CDN.example.test/A.ts",
            "ffmpeg öneki + büyük harf şema");
        Check(StalkerPlaybackCommand.Normalize("sadece-bosluk yok") == "sadece-bosluk yok", "URL olmayan cmd aynen kalır");
        Check(config.ResolvePlaybackRelative("?token=x", "ffrt http://cdn.example.test/m.mp4")
              == "http://cdn.example.test/m.mp4?token=x", "göreli ?token= orijinal URL'ye eklenir");

        // Temel akış: handshake → profil → kategoriler → sayfalar → create_link
        var portal = new FakePortal();
        using var http = new HttpClient(portal);
        var session = new StalkerSession(new StalkerClient(http, config));

        var categories = await session.GetCategoriesAsync(StalkerContentType.Live);
        Check(categories.Count == 2, "canlı kategoriler: 2 öğe");
        Check(categories[1].Id == "9" && categories[1].Title == "Spor", "sayısal id + name alanı toleransı");
        Check(portal.LastCookie?.Contains("mac=00:1A:79:00:00:01") == true, "Cookie'de MAC");
        Check(portal.LastUserAgent?.Contains("MAG250") == true, "MAG250 User-Agent");
        Check(portal.HandshakePrehash == expectedPrehash, "handshake isteğinde prehash");

        var allLive = await session.GetAllItemsAsync(StalkerContentType.Live, "5");
        Check(allLive.Count == 3, "sayfalama: 2 sayfa → 3 kanal");
        Check(allLive[0].ImageUrl == "http://portal.example.test/logos/kanal1.png", "göreli logo portal kökünden çözülür");
        Check(allLive[1].ImageUrl == "http://cdn.example.test/logos/kanal2.png", "mutlak logo korunur");

        var liveLink = await session.CreateLinkAsync(StalkerContentType.Live, allLive[0].Cmd);
        Check(liveLink.IsDirectlyPlayable && liveLink.Url == "http://stream.example.test/live/1.ts?token=sahte",
            "canlı create_link (ffrt öneki temizlenir)");

        var vodPage = await session.GetOrderedListPageAsync(StalkerContentType.Vod, "11", 1);
        var vodLink = await session.CreateLinkAsync(StalkerContentType.Vod, vodPage.Items[0].Cmd);
        Check(vodLink.Url == "http://portal.example.test/c/media/film_1.mp4", "film create_link göreli yol çözülür");
        Check(vodPage.Items[0].ImageUrl == "http://portal.example.test/posters/film1.jpg" &&
              vodPage.Items[0].Year == "2024",
            "screenshot_uri kökten çözülür, tam tarih yıldan kısaltılır");
        Check(vodPage.Items[1].Year == string.Empty && vodPage.Items[1].Description == string.Empty &&
              vodPage.Items[1].ImageUrl == "http://cdn.example.test/posters/film2.jpg",
            "\"N/A\" yer tutucuları boş sayılır, mutlak poster korunur");

        var pseudo = await session.CreateLinkAsync(StalkerContentType.Live, "ffrt4://ch/pseudo/1");
        Check(!pseudo.IsDirectlyPlayable, "ffrt4:// sahte URL doğrudan oynatılabilir değil");

        var headers = session.Client.BuildPlaybackHeaders();
        Check(headers.Any(h => h.Contains("MAG250")) &&
              headers.Any(h => h.Contains("mac=00:1A:79:00:00:01")),
            "playback header'ları MAG kimliği + MAC cookie içerir");

        // Dizi (normal yol): liste → sezonlar → bölümler → bölüm create_link (type=vod, series=no)
        var seriesPage = await session.GetOrderedListPageAsync(StalkerContentType.Series, "21", 1);
        Check(seriesPage.Items.Count == 2 && seriesPage.Items[0].Id == "8697:8697", "dizi listesi (iki noktalı id)");

        var seasons = await session.GetSeasonsAsync(seriesPage.Items[0]);
        Check(seasons.Count == 2 && seasons[0].EpisodeIds.Count == 3, "normal yol: 2 sezon, bölüm id'leri sezonda");

        var episodes = await session.GetEpisodesAsync(seasons[0]);
        Check(episodes.Count == 3 && episodes[1].SeriesParam == "2" && episodes[1].Cmd == seasons[0].Cmd,
            "normal yol: bölümler sezondan üretilir");

        var episodeLink = await session.CreateLinkAsync(StalkerContentType.Vod, episodes[1].Cmd, episodes[1].SeriesParam);
        Check(episodeLink.IsDirectlyPlayable &&
              portal.LastCreateLinkType == "vod" && portal.LastCreateLinkSeries == "2",
            "bölüm create_link type=vod + series parametresi");

        // Dizi (VOD-dizisi yolu): normal yol boş → is_season/is_episode filtreli vod akışı
        var portal4 = new FakePortal { VodSeriesMode = true };
        using var http4 = new HttpClient(portal4);
        var session4 = new StalkerSession(new StalkerClient(http4, config));
        var vodSeriesItem = new CatalogItem { Id = "555", Name = "Vod Dizisi" };
        var vodSeasons = await session4.GetSeasonsAsync(vodSeriesItem);
        Check(vodSeasons.Count == 1 && vodSeasons[0].VideoId == "700", "vod-dizisi yolu: is_season filtreli sezonlar");

        var vodEpisodes = await session4.GetEpisodesAsync(vodSeasons[0]);
        Check(vodEpisodes.Count == 2 && vodEpisodes[0].SeriesParam == "1" && vodEpisodes[0].Name == "Pilot Bölüm",
            "vod-dizisi yolu: is_episode filtreli bölümler");

        // Auth retry: ilk get_genres "Invalid token" (HTTP 200 metin) → re-handshake → başarılı
        var portal2 = new FakePortal { FailFirstGenres = true };
        using var http2 = new HttpClient(portal2);
        var session2 = new StalkerSession(new StalkerClient(http2, config));
        var retryCats = await session2.GetCategoriesAsync(StalkerContentType.Live);
        Check(retryCats.Count == 2 && portal2.GenresCalls == 2, "token hatasında re-auth + retry");
        Check(portal2.HandshakeCalls >= 2, "retry öncesi ikinci handshake");

        // do_auth: get_profile status:2 → login → get_profile(auth_second_step=1)
        var portal3 = new FakePortal { RequireDoAuth = true };
        using var http3 = new HttpClient(portal3);
        var config3 = PortalConfig.Create("http://portal.example.test/", config.MacAddress,
            username: "sahte-user", password: "sahte-pass");
        var session3 = new StalkerSession(new StalkerClient(http3, config3));
        await session3.EnsureAuthenticatedAsync();
        Check(portal3.DoAuthSeen, "status:2 sonrası do_auth çağrıldı");
        Check(session3.Client.IsAuthenticated, "do_auth sonrası oturum açık");

        // EPG
        var epg = await session.GetShortEpgAsync("1");
        Check(epg.Count == 2 && epg[0].Name == "Ana Haber", "get_short_epg ayrıştırma");

        // WatchStore (geçici veritabanı): favori döngüsü + resume kaydı
        var dbPath = Path.Combine(Path.GetTempPath(), $"stalker-test-{Guid.NewGuid():N}.db");
        try
        {
            var store = new WatchStore(dbPath);
            var favItem = new CatalogItem
            {
                ContentType = StalkerContentType.Vod, Id = "101", Name = "Sahte Film",
                Cmd = "ffmpeg /media/film_1.mp4", ImageUrl = "http://cdn.example.test/p.jpg", Year = "2024",
            };

            Check(store.ToggleFavorite("test-key", StalkerContentType.Vod, favItem) &&
                  store.IsFavorite("test-key", StalkerContentType.Vod, "101"),
                "favori ekleme");

            var favorites = store.GetFavorites("test-key");
            Check(favorites.Count == 1 && favorites[0].Cmd == favItem.Cmd &&
                  favorites[0].ContentType == StalkerContentType.Vod,
                "favoriler listesi içeriği korur");

            store.UpsertResume("test-key", StalkerContentType.Vod, "101", "Sahte Film", 754, 5400);
            var resume = store.GetResume("test-key", StalkerContentType.Vod, "101");
            Check(resume is { Position: 754, Duration: 5400 }, "resume kaydı yaz/oku");

            Check(!store.ToggleFavorite("test-key", StalkerContentType.Vod, favItem) &&
                  !store.IsFavorite("test-key", StalkerContentType.Vod, "101"),
                "favori çıkarma");
        }
        finally
        {
            try { File.Delete(dbPath); } catch { /* test temizliği */ }
        }

        var portalsPath = Path.Combine(Path.GetTempPath(), $"stalker-portals-{Guid.NewGuid():N}.dat");
        try
        {
            var p1 = new PortalProfile
            {
                Id = "p1",
                Name = "Ev Listesi",
                Config = PortalConfig.Create("http://portal1.example.test/c", "00:1A:79:11:22:33"),
            };
            var p2 = new PortalProfile
            {
                Id = "p2",
                Name = "Yedek Liste",
                Config = PortalConfig.Create("http://portal2.example.test/c", "00:1A:79:44:55:66"),
            };
            PortalConfigStore.SaveAll([p1, p2], "p2", portalsPath);
            var loaded = PortalConfigStore.LoadAll(portalsPath);
            Check(loaded.Portals.Count == 2 &&
                  loaded.Portals[0].Name == "Ev Listesi" &&
                  loaded.Portals[1].Config.MacAddress == "00:1A:79:44:55:66" &&
                  loaded.ActivePortalId == "p2",
                "çoklu portal listesi DPAPI ile kaydedilip okunur");

            // Boşaltılmış çoklu liste, boş snapshot olarak dönmeli (legacy'e düşüp dirilmemeli).
            PortalConfigStore.SaveAll([], null, portalsPath);
            var emptied = PortalConfigStore.LoadAll(portalsPath);
            Check(emptied.Portals.Count == 0 && emptied.ActivePortalId is null,
                "boş çoklu liste legacy'e düşmeden boş döner");
        }
        finally
        {
            try { File.Delete(portalsPath); } catch { /* test temizliği */ }
        }

        // Portal sağlık yoklaması: sahte portal çevrimiçi, hata fırlatan çevrimdışı
        using (var onlineHttp = new HttpClient(new FakePortal()))
        {
            var health = await PortalHealthChecker.CheckAsync(config, onlineHttp);
            Check(health == PortalHealth.Online, "sağlık yoklaması: handshake başarılı = Online");
        }
        using (var offlineHttp = new HttpClient(new ThrowingHandler()))
        {
            var health = await PortalHealthChecker.CheckAsync(config, offlineHttp);
            Check(health == PortalHealth.Offline, "sağlık yoklaması: hata = Offline");
        }

        // HasKnownTotal: panel total_items göndermezse bilinmiyor işaretlenmeli,
        // GetAllItems boş sayfada durmalı (sonsuz döngü yok).
        var portal5 = new FakePortal { OmitTotalItems = true };
        using (var http5 = new HttpClient(portal5))
        {
            var client5 = new StalkerClient(http5, config);
            var unknownPage = await client5.GetOrderedListPageAsync(StalkerContentType.Vod, "11", 1);
            Check(!unknownPage.HasKnownTotal && unknownPage.TotalItems == 2,
                "total_items yoksa HasKnownTotal=false");
            var allUnknown = await client5.GetAllItemsAsync(StalkerContentType.Vod, "11");
            Check(allUnknown.Count == 2, "bilinmeyen toplamda GetAllItems boş sayfada durur");
        }

        // Görsel önbelleği LRU sınırına (500) saygı duyar
        var converter = new ImageUrlConverter();
        for (var i = 0; i < 505; i++)
            converter.Convert($"http://cdn.example.test/posters/{i}.jpg", typeof(object), string.Empty, CultureInfo.InvariantCulture);
        var cache = (IDictionary)typeof(ImageUrlConverter)
            .GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        Check(cache.Count == 500, $"görsel önbelleği LRU sınırı 500 (şu an {cache.Count})");
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("sahte ag hatasi");
    }

    private static void Check(bool condition, string name)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  FAIL  {name}");
        }
    }

    private static void CheckThrows(Action action, string name)
    {
        try
        {
            action();
            Check(false, name);
        }
        catch (ArgumentException)
        {
            Check(true, name);
        }
    }
}
