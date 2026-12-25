using System.Collections;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using StalkerPlayer.Core;
using StalkerPlayer.Player;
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

        var allLive = await GetAllViaPagesAsync(p => session.GetOrderedListPageAsync(StalkerContentType.Live, "5", p));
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
        Check(epg.Count == 2 && epg[0].Title == "Ana Haber", "get_short_epg ayrıştırma");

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
                "çoklu portal listesi veritabanına kaydedilip okunur");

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
            var allUnknown = await GetAllViaPagesAsync(p => client5.GetOrderedListPageAsync(StalkerContentType.Vod, "11", p));
            Check(allUnknown.Count == 2, "bilinmeyen toplamda sayfalama boş sayfada durur");
        }

        // ---- Portal keşfi: adaylar, simple/full sınıflandırma, yedekler ----------------
        var candidates = PortalConfig.EndpointCandidates("http://portal.example.test/c");
        Check(candidates.Count == 3 &&
              candidates[0].ToString() == "http://portal.example.test/c/portal.php" &&
              candidates[1].ToString() == "http://portal.example.test/c/server/load.php" &&
              candidates[2].ToString() == "http://portal.example.test/c/stalker_portal/server/load.php",
            "keşif adayları: portal.php → server/load.php → stalker_portal/server/load.php");
        Check(PortalConfig.EndpointCandidates("http://portal.example.test/x/custom.php").Count == 1,
            "keşif: .php adresi tek adaydır");
        Check(PortalConfig.IsCanonicalEndpoint(new Uri("http://portal.example.test/server/load.php")),
            "kanonik endpoint tanınır");

        var simplePortal = new FakePortal();
        using (var httpS = new HttpClient(simplePortal))
        {
            var result = await PortalDiscoveryService.DiscoverAsync(
                httpS, "http://portal.example.test/c", config.MacAddress);
            Check(result.Config.Mode == PortalMode.Simple &&
                  result.Config.EndpointUri.AbsolutePath.EndsWith("/portal.php") && !result.UsedFallback,
                "keşif: token'sız veri = simple (portal.php)");
            Check(simplePortal.HandshakeCalls == 0, "simple keşfinde handshake yapılmaz");
        }

        var fullPortal = new FakePortal { PortalPhpAbsent = true, ServerLoadPhpRequiresAuth = true };
        using (var httpF = new HttpClient(fullPortal))
        {
            var result = await PortalDiscoveryService.DiscoverAsync(
                httpF, "http://portal.example.test/c", config.MacAddress);
            Check(result.Config.Mode == PortalMode.Full &&
                  result.Config.EndpointUri.AbsolutePath.EndsWith("/server/load.php"),
                "keşif: portal.php 404 + server/load.php auth = full");
            Check(fullPortal.HandshakeCalls >= 1, "full keşfi handshake ile doğrulanır");
        }

        var wafPortal = new FakePortal { WafOnPortalPhp = true };
        using (var httpW = new HttpClient(wafPortal))
        {
            var result = await PortalDiscoveryService.DiscoverAsync(
                httpW, "http://portal.example.test/c", config.MacAddress);
            Check(result.Config.Mode == PortalMode.Simple &&
                  result.Config.EndpointUri.AbsolutePath.EndsWith("/server/load.php") &&
                  wafPortal.HandshakeCalls == 0,
                "keşif: WAF sayfasındaki 'Access denied' alt-dizgisi auth sanılmaz, sıradaki aday kazanır");
        }

        using (var httpX = new HttpClient(new ThrowingHandler()))
        {
            var fallback = await PortalDiscoveryService.DiscoverAsync(
                httpX, "http://portal.example.test/c", config.MacAddress);
            Check(fallback.UsedFallback && fallback.Config.Mode == PortalMode.Simple &&
                  fallback.Config.EndpointUri.AbsolutePath.EndsWith("/portal.php"),
                "keşif: çevrimdışı panel adresi simple yedeğiyle kaydedilir");
            await CheckThrowsAsync(
                () => PortalDiscoveryService.DiscoverAsync(
                    httpX, "http://portal.example.test/server/load.php", config.MacAddress),
                "keşif: kanonik adres çevrimdışıyken reddedilir");
        }

        // Simple oturum: handshake/token/watchdog yok
        var simpleSessionPortal = new FakePortal();
        using (var httpSS = new HttpClient(simpleSessionPortal))
        {
            var simpleCfg = PortalConfig.CreateWithEndpoint(
                new Uri("http://portal.example.test/c/portal.php"), "http://portal.example.test/c",
                config.MacAddress, mode: PortalMode.Simple);
            using var simpleSession = new StalkerSession(new StalkerClient(httpSS, simpleCfg));
            var cats = await simpleSession.GetCategoriesAsync(StalkerContentType.Live);
            Check(cats.Count == 2 && simpleSessionPortal.HandshakeCalls == 0 &&
                  !simpleSession.Client.IsAuthenticated,
                "simple oturum: handshake olmadan katalog çalışır");
            await Task.Delay(150);
            Check(simpleSessionPortal.WatchdogInits.Count == 0, "simple oturumda watchdog ping'i yok");
        }

        // Watchdog: profil temposu yakalanır, init=1 ping'i hemen gider
        var watchdogPortal = new FakePortal();
        using (var httpWD = new HttpClient(watchdogPortal))
        {
            using var wdSession = new StalkerSession(new StalkerClient(httpWD, config));
            await wdSession.EnsureAuthenticatedAsync();
            Check(wdSession.Client.WatchdogTimeoutSeconds == 60, "watchdog_timeout profilden okunur (60 sn)");
            await Task.Delay(400);
            Check(watchdogPortal.WatchdogInits.Count >= 1 && watchdogPortal.WatchdogInits[0] == "1",
                "watchdog ilk ping init=1 gider");
        }

        // Toplu EPG + kısa EPG birleşimi
        var bulkPortal = new FakePortal();
        using (var httpB = new HttpClient(bulkPortal))
        {
            var bulkSession = new StalkerSession(new StalkerClient(httpB, config));
            var bulk = await bulkSession.GetBulkEpgAsync();
            Check(bulk.TryGetValue("1", out var bulkList) && bulkList.Count == 2 &&
                  bulkList[0].Title == "Toplu Bir" && bulkList[0].Description == "Toplu açıklama",
                "get_epg_info toplu ayrıştırma (kanal → programlar)");
        }
        var futurePortal = new FakePortal { BulkEpgFutureOnly = true };
        using (var httpFU = new HttpClient(futurePortal))
        {
            var futureSession = new StalkerSession(new StalkerClient(httpFU, config));
            var merged = await futureSession.GetChannelEpgAsync("1");
            Check(merged.Any(p => p.Title == "Ana Haber") && merged.Any(p => p.Title == "Toplu Bir"),
                "EPG: toplu yalnız gelecekse kısa EPG ile birleşir");
        }

        // get_all_channels (tekrar id ile dedupe)
        var allPortal = new FakePortal();
        using (var httpAC = new HttpClient(allPortal))
        {
            var acSession = new StalkerSession(new StalkerClient(httpAC, config));
            var channels = await acSession.GetAllChannelsAsync();
            Check(channels.Count == 3 && channels[0].Name == "Kanal Bir",
                "get_all_channels: tek yanıt + id dedupe");
        }

        // Portal-side arama parametresi
        var searchPortal = new FakePortal();
        using (var httpP = new HttpClient(searchPortal))
        {
            var searchSession = new StalkerSession(new StalkerClient(httpP, config));
            var hits = await searchSession.GetOrderedListPageAsync(
                StalkerContentType.Vod, "11", 1, default, "arama");
            Check(hits.Items.Count == 1 && hits.Items[0].Name == "Arama Filmi" &&
                  searchPortal.LastSearchTerm == "arama",
                "portal-side arama: search parametresi + filtreli sonuç");
            var miss = await searchSession.GetOrderedListPageAsync(
                StalkerContentType.Vod, "11", 1, default, "yokboyle");
            Check(miss.Items.Count == 0, "portal-side arama: eşleşmesiz boş döner");
        }

        // Yerel katalog: senkron durumu, sözcüklü arama, kilit dışlaması
        var localDbPath = Path.Combine(Path.GetTempPath(), $"stalker-local-{Guid.NewGuid():N}.db");
        try
        {
            var localStore = new WatchStore(localDbPath);
            CatalogItem LocalItem(string id, string name, string cat) => new()
            {
                ContentType = StalkerContentType.Live, Id = id, Name = name, CategoryId = cat,
            };
            localStore.SaveCatalogPage("yerel-key", StalkerContentType.Live,
                [LocalItem("1", "Kanal Bir", "5"), LocalItem("2", "Kanal İki", "5"), LocalItem("3", "Spor TV", "9")],
                nextPage: 3, totalItems: 3, completed: true);

            Check(localStore.GetCatalogSyncState("yerel-key", StalkerContentType.Live) is { Completed: true, NextPage: 3 } &&
                  localStore.CatalogCount("yerel-key", StalkerContentType.Live) == 3,
                "katalog senkron durumu + sayac");
            Check(localStore.SearchCatalog("yerel-key", StalkerContentType.Live, "kanal bir", null, false).Count == 1 &&
                  localStore.SearchCatalog("yerel-key", StalkerContentType.Live, "KANAL", null, false).Count == 2,
                "yerel arama: her sözcük geçmeli, büyük/küçük duyarsız");

            localStore.SetCategoryLocked("yerel-key", StalkerContentType.Live, "5", true);
            Check(localStore.SearchCatalog("yerel-key", StalkerContentType.Live, "kanal", null, excludeLocked: true).Count == 0 &&
                  localStore.SearchCatalog("yerel-key", StalkerContentType.Live, "kanal", null, excludeLocked: false).Count == 2 &&
                  localStore.GetLockedCategories("yerel-key").Contains((StalkerContentType.Live, "5")),
                "yerel arama kilitli kategoriyi dışlar");

            // PIN + ayarlar
            Check(!ParentalPin.IsValidPin("123") && !ParentalPin.IsValidPin("123456789") &&
                  ParentalPin.IsValidPin("12345678"),
                "PIN biçimi 4–8 rakam");
            var pinHash = ParentalPin.Hash("1234");
            Check(pinHash != "1234" && ParentalPin.Verify("1234", pinHash) && !ParentalPin.Verify("9999", pinHash),
                "PIN PBKDF2 özeti doğrular/yanlışı reddeder");
            localStore.SetPinHash(pinHash);
            localStore.SetParentalLockEnabled(true);
            Check(localStore.VerifyPin("1234") && !localStore.VerifyPin("0000") &&
                  localStore.IsParentalLockEnabled,
                "PIN özeti + kilit anahtarı depoda kalıcı");

            // Favoride kategori kimliği korunur (kilit filtresi için)
            var catFav = new CatalogItem
            {
                ContentType = StalkerContentType.Live, Id = "77", Name = "Kilitli Kanal", CategoryId = "5",
            };
            localStore.ToggleFavorite("yerel-key", StalkerContentType.Live, catFav);
            Check(localStore.GetFavorites("yerel-key")[0].CategoryId == "5",
                "favori kategori kimliği saklanır");
        }
        finally
        {
            try { File.Delete(localDbPath); } catch { /* test temizliği */ }
        }

        // CatalogSyncService uçtan uca (sahte portal)
        var syncDbPath = Path.Combine(Path.GetTempPath(), $"stalker-sync-{Guid.NewGuid():N}.db");
        try
        {
            var syncStore = new WatchStore(syncDbPath);
            var syncPortal = new FakePortal();
            using var httpSync = new HttpClient(syncPortal);
            using var syncSession = new StalkerSession(new StalkerClient(httpSync, config));
            await CatalogSyncService.SyncTypeAsync(
                syncSession, syncStore, "sync-key", StalkerContentType.Vod, restart: true);
            Check(syncStore.GetCatalogSyncState("sync-key", StalkerContentType.Vod) is { Completed: true } &&
                  syncStore.CatalogCount("sync-key", StalkerContentType.Vod) == 2 &&
                  syncStore.SearchCatalog("sync-key", StalkerContentType.Vod, "sahte film", null, false).Count == 2,
                "katalog senkronu: sayfalar diske iner, arama çalışır");
        }
        finally
        {
            try { File.Delete(syncDbPath); } catch { /* test temizliği */ }
        }

        // Mod + endpoint kalıcılığı (DPAPI dosyasında)
        var modePath = Path.Combine(Path.GetTempPath(), $"stalker-mode-{Guid.NewGuid():N}.dat");
        try
        {
            var modeProfile = new PortalProfile
            {
                Id = "m1",
                Name = "Full Liste",
                Config = PortalConfig.CreateWithEndpoint(
                    new Uri("http://portal.example.test/c/server/load.php"), "http://portal.example.test/c",
                    "00:1A:79:22:33:44", mode: PortalMode.Full),
            };
            PortalConfigStore.SaveAll([modeProfile], "m1", modePath);
            var modeLoaded = PortalConfigStore.LoadAll(modePath);
            Check(modeLoaded.Portals.Count == 1 &&
                  modeLoaded.Portals[0].Config.Mode == PortalMode.Full &&
                  modeLoaded.Portals[0].Config.EndpointUri.AbsolutePath.EndsWith("/server/load.php"),
                "mod + çözülmüş endpoint DPAPI kaydında saklanır");
        }
        finally
        {
            try { File.Delete(modePath); } catch { /* test temizliği */ }
        }

        // RemapPortalKey: keşif endpoint değiştirirse eski anahtarın verisi yeni anahtara taşınır
        var remapDbPath = Path.Combine(Path.GetTempPath(), $"stalker-remap-{Guid.NewGuid():N}.db");
        try
        {
            var remapStore = new WatchStore(remapDbPath);
            var remapItem = new CatalogItem
            {
                ContentType = StalkerContentType.Vod, Id = "101", Name = "Remap Film",
                Cmd = "ffmpeg /media/r.mp4", CategoryId = "11",
            };
            remapStore.ToggleFavorite("eski-anahtar", StalkerContentType.Vod, remapItem);
            remapStore.UpsertResume("eski-anahtar", StalkerContentType.Vod, "101", "Remap Film", 120, 900);
            // Yeni anahtarda aynı öğe zaten varsa remap onu ezmez (mevcut kazanır).
            remapStore.ToggleFavorite("yeni-anahtar", StalkerContentType.Vod, remapItem);
            remapStore.RemapPortalKey("eski-anahtar", "yeni-anahtar");
            Check(remapStore.GetFavorites("yeni-anahtar").Count == 1 &&
                  remapStore.GetFavorites("eski-anahtar").Count == 0 &&
                  remapStore.GetResume("yeni-anahtar", StalkerContentType.Vod, "101") is { Position: 120 } &&
                  remapStore.GetResume("eski-anahtar", StalkerContentType.Vod, "101") is null,
                "portal anahtarı remap: favori/resume yeni anahtara taşınır, eski boşalır");
        }
        finally
        {
            try { File.Delete(remapDbPath); } catch { /* test temizliği */ }
        }

        // Taşınabilirlik: tek .db dosyasını kopyalamak listeyi + bağlı veriyi taşır
        var portableSrc = Path.Combine(Path.GetTempPath(), $"stalker-portable-src-{Guid.NewGuid():N}.db");
        var portableDst = Path.Combine(Path.GetTempPath(), $"stalker-portable-dst-{Guid.NewGuid():N}.db");
        try
        {
            var portableCfg = PortalConfig.CreateWithEndpoint(
                new Uri("http://portal.example.test/c/server/load.php"), "http://portal.example.test/c",
                "00:1A:79:AA:BB:CC", mode: PortalMode.Full);
            var portableProfile = new PortalProfile { Id = "p9", Name = "Taşınabilir Liste", Config = portableCfg };
            PortalConfigStore.SaveAll([portableProfile], "p9", portableSrc);

            var srcStore = new WatchStore(portableSrc);
            var pkey = WatchStore.PortalKeyFor(portableCfg);
            srcStore.ToggleFavorite(pkey, StalkerContentType.Vod, new CatalogItem
            {
                ContentType = StalkerContentType.Vod, Id = "101", Name = "Taşınabilir Film",
                Cmd = "ffmpeg /media/x.mp4", CategoryId = "11",
            });
            srcStore.UpsertResume(pkey, StalkerContentType.Vod, "101", "Taşınabilir Film", 300, 3600);

            // Uygulama kapanışındaki checkpoint'i taklit et (WAL ana dosyaya işlensin).
            using (var checkpoint = new SqliteConnection($"Data Source={portableSrc}"))
            {
                checkpoint.Open();
                using var cmd = checkpoint.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                cmd.ExecuteNonQuery();
            }

            // Diğer bilgisayar: yalnız ana .db dosyası geldi.
            File.Copy(portableSrc, portableDst);
            var dstPortals = PortalConfigStore.LoadAll(portableDst);
            var dstStore = new WatchStore(portableDst);
            Check(dstPortals.Portals.Count == 1 &&
                  dstPortals.Portals[0].Id == "p9" &&
                  dstPortals.Portals[0].Config.Mode == PortalMode.Full &&
                  dstPortals.Portals[0].Config.MacAddress == "00:1A:79:AA:BB:CC" &&
                  dstPortals.Portals[0].Config.EndpointUri.AbsolutePath.EndsWith("/server/load.php") &&
                  dstStore.GetFavorites(pkey).Count == 1 &&
                  dstStore.GetResume(pkey, StalkerContentType.Vod, "101") is { Position: 300 },
                "tek .db kopyası: liste + favori + resume diğer bilgisayarda aynen açılır");
        }
        finally
        {
            try { File.Delete(portableSrc); } catch { /* test temizliği */ }
            try { File.Delete(portableDst); } catch { /* test temizliği */ }
        }

        // Eski DPAPI portals.dat → SQLite göçü (bir kez, dosya .migrated olur)
        var legacyDir = Path.Combine(Path.GetTempPath(), $"stalker-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(legacyDir);
        var legacyDb = Path.Combine(Path.GetTempPath(), $"stalker-legacy-{Guid.NewGuid():N}.db");
        try
        {
            var legacyJson = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Portals = new[]
                {
                    new
                    {
                        Id = "legacy1", Name = "Eski Liste",
                        PortalUrl = "http://eski.example.test/c", MacAddress = "00:1A:79:11:11:11",
                        Username = (string?)null, Password = (string?)null, SerialNumber = (string?)null,
                        TimeZone = "Europe/Istanbul", Mode = "Simple",
                        Endpoint = "http://eski.example.test/c/portal.php",
                    },
                },
                ActivePortalId = "legacy1",
            });
            var legacyDatPath = Path.Combine(legacyDir, "portals.dat");
            File.WriteAllBytes(legacyDatPath,
                ProtectedData.Protect(legacyJson, null, DataProtectionScope.CurrentUser));

            Check(PortalConfigStore.ImportLegacyDatFiles(legacyDb, legacyDir),
                "eski DPAPI listesi veritabanına içe aktarılır");
            var migrated = PortalConfigStore.LoadAll(legacyDb);
            Check(migrated.Portals.Count == 1 &&
                  migrated.Portals[0].Name == "Eski Liste" &&
                  migrated.Portals[0].Config.Mode == PortalMode.Simple &&
                  migrated.ActivePortalId == "legacy1" &&
                  !File.Exists(legacyDatPath) && File.Exists(legacyDatPath + ".migrated"),
                "göç: liste + mod + aktif id taşınır, eski dosya .migrated olur");
            Check(!PortalConfigStore.ImportLegacyDatFiles(legacyDb, legacyDir),
                "göç tekrar çalışmaz (DB dolu)");
        }
        finally
        {
            try { File.Delete(legacyDb); } catch { /* test temizliği */ }
            try { Directory.Delete(legacyDir, recursive: true); } catch { /* test temizliği */ }
        }

        // Canlı MPEG-TS algılama (IPTVnator #2749 kuralı: extension=ts / .ts yolu; extension=m3u8 ezer)
        Check(MpvController.IsLiveMpegTsUrl("http://cdn.example.test/live/ch1.ts"),
            "TS algılama: .ts yol");
        Check(MpvController.IsLiveMpegTsUrl("http://cdn.example.test/play/live.php?id=5&extension=ts"),
            "TS algılama: extension=ts sorgusu (uzantısız yol)");
        Check(MpvController.IsLiveMpegTsUrl("http://cdn.example.test/live/CH1.TS?token=x"),
            "TS algılama: büyük harf .TS + token sorgusu");
        Check(!MpvController.IsLiveMpegTsUrl("http://cdn.example.test/live/ch1.ts?extension=m3u8"),
            "TS algılama: extension=m3u8, .ts yolunu ezer (HLS sayılır)");
        Check(!MpvController.IsLiveMpegTsUrl("http://cdn.example.test/live/ch1.m3u8"),
            "TS algılama: .m3u8 değil");
        Check(!MpvController.IsLiveMpegTsUrl("http://cdn.example.test/movie.mp4?extension=mp4") &&
              !MpvController.IsLiveMpegTsUrl("") && !MpvController.IsLiveMpegTsUrl("göreli/yol.ts") &&
              !MpvController.IsLiveMpegTsUrl(null),
            "TS algılama: mp4/boş/göreli reddedilir");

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

    /// <summary>Sayfaları dolaşır: boş sayfa veya bilinen toplam dolunca durur (kaldırılan GetAllItemsAsync'in test karşılığı).</summary>
    private static async Task<IReadOnlyList<CatalogItem>> GetAllViaPagesAsync(Func<int, Task<CatalogPage>> fetchPage)
    {
        var all = new List<CatalogItem>();
        for (var page = 1; page <= 500; page++)
        {
            var result = await fetchPage(page);
            all.AddRange(result.Items);
            if (result.Items.Count == 0 || (result.HasKnownTotal && all.Count >= result.TotalItems))
                break;
        }
        return all;
    }

    private static async Task CheckThrowsAsync(Func<Task> action, string name)
    {
        try
        {
            await action();
            Check(false, name);
        }
        catch (Exception)
        {
            Check(true, name);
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
