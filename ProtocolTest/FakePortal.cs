using System.Net;
using System.Text;
using System.Web;

namespace StalkerPlayer.ProtocolTest;

/// <summary>
/// Sentetik Stalker paneli: gerçek portal/MAC/token içermez (example.test + sahte MAC).
/// İstekleri action'a göre canned JSON ile yanıtlar; başlık/query gözlemleri test içindir.
/// </summary>
internal sealed class FakePortal : HttpMessageHandler
{
    public bool FailFirstGenres { get; init; }
    public bool RequireDoAuth { get; init; }
    public bool VodSeriesMode { get; init; }
    public bool OmitTotalItems { get; init; }
    /// <summary>`/portal.php` tüm isteklerde 404 (keşif server/load.php'ye geçmeli).</summary>
    public bool PortalPhpAbsent { get; init; }
    /// <summary>`/server/load.php` token'sız get_genres'e düz metin auth-failure döner.</summary>
    public bool ServerLoadPhpRequiresAuth { get; init; }
    /// <summary>`/portal.php` get_genres'e "Access denied" içeren uzun HTML döner (WAF/proxy).</summary>
    public bool WafOnPortalPhp { get; init; }
    /// <summary>Toplu EPG yalnız gelecek programları içerir (kısa EPG birleşimi tetiklenir).</summary>
    public bool BulkEpgFutureOnly { get; init; }

    public string? LastCreateLinkType;
    public string? LastCreateLinkSeries;
    public string? LastSearchTerm;
    public List<string> WatchdogInits { get; } = [];

    public int GenresCalls;
    public int HandshakeCalls;
    public bool DoAuthSeen;
    public string? LastPrehash;
    public string? HandshakePrehash;
    public string? LastCookie;
    public string? LastUserAgent;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var action = query["action"] ?? string.Empty;
        var type = query["type"] ?? string.Empty;

        LastCookie = request.Headers.TryGetValues("Cookie", out var cookies)
            ? string.Join("; ", cookies) : null;
        LastUserAgent = request.Headers.TryGetValues("User-Agent", out var agents)
            ? string.Join(" ", agents) : null;
        LastPrehash = query["prehash"];
        if (action == "handshake")
            HandshakePrehash = query["prehash"];
        if (action == "create_link")
        {
            LastCreateLinkType = query["type"];
            LastCreateLinkSeries = query["series"];
        }

        var path = request.RequestUri!.AbsolutePath;
        if (PortalPhpAbsent && path.EndsWith("/portal.php", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("Not Found", Encoding.UTF8, "text/plain"),
            });
        }
        if (WafOnPortalPhp && path.EndsWith("/portal.php", StringComparison.OrdinalIgnoreCase) && action == "get_genres")
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "<html><head><title>Blocked</title></head><body>Access denied by proxy policy for this destination.</body></html>",
                    Encoding.UTF8, "text/html"),
            });
        }
        if (ServerLoadPhpRequiresAuth && path.EndsWith("/server/load.php", StringComparison.OrdinalIgnoreCase) &&
            action == "get_genres" && request.Headers.Authorization is null)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("Authorization failed.", Encoding.UTF8, "text/plain"),
            });
        }

        if (action == "get_events")
            WatchdogInits.Add(query["init"] ?? string.Empty);
        // Yalnız arama istekleri kaydeder: watchdog ping'i gibi eşzamanlı istekler ezmesin.
        if (query["search"] is not null)
            LastSearchTerm = query["search"];

        var body = action switch
        {
            "handshake" => Handshake(),
            "get_profile" => Profile(query["auth_second_step"]),
            "do_auth" => DoAuth(),
            "get_genres" => Genres(),
            "get_categories" => """{"js":[{"id":"11","title":"Aksiyon"},{"id":"12","title":"Komedi"}]}""",
            "get_ordered_list" => OrderedList(type, query["p"], query["movie_id"], query["season_id"], query["search"]),
            "create_link" => CreateLink(query["cmd"]),
            "get_short_epg" => """{"js":[{"time":"20:00","name":"Ana Haber"},{"time":"21:00","name":"Dizi Saati"}]}""",
            "get_epg_info" => BulkEpg(),
            "get_all_channels" => """{"js":{"data":[{"id":"1","name":"Kanal Bir","cmd":"ffrt http://stream.example.test/live/1.ts","tv_genre_id":"5","logo":"/logos/kanal1.png"},{"id":"1","name":"Kanal Bir","cmd":"ffrt http://stream.example.test/live/1.ts","tv_genre_id":"5"},{"id":"2","name":"Kanal İki","cmd":"ffrt3 http://stream.example.test/live/2.m3u8","tv_genre_id":"5"},{"id":"3","name":"Kanal Üç","cmd":"ffrt http://stream.example.test/live/3.ts","tv_genre_id":"9"}]}}""",
            "get_events" => """{"js":{"events":[]}}""",
            _ => """{"js":{}}""",
        };

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    }

    private string Handshake()
    {
        HandshakeCalls++;
        return """{"js":{"token":"test-token-123","random":"abc123random","not_valid":0}}""";
    }

    private string Profile(string? authSecondStep)
    {
        if (RequireDoAuth && authSecondStep != "1")
            return """{"js":{"status":2}}""";
        return """{"js":{"status":0,"name":"Sahte Profil","watchdog_timeout":60,"timeslot":5}}""";
    }

    private string DoAuth()
    {
        DoAuthSeen = true;
        return """{"js":true}""";
    }

    private string Genres()
    {
        GenresCalls++;
        if (FailFirstGenres && GenresCalls == 1)
            return "Invalid token"; // HTTP 200 + metin gövde (gerçek panellerin hâli)
        return """{"js":[{"id":"5","title":"Haber"},{"id":9,"name":"Spor"}]}""";
    }

    private string BulkEpg()
    {
        var now = DateTimeOffset.UtcNow;
        var t1 = BulkEpgFutureOnly ? now.AddHours(2) : now.AddHours(-1);
        var t2 = BulkEpgFutureOnly ? now.AddHours(3) : now.AddHours(1);
        static string Fmt(DateTimeOffset t) => t.ToString("yyyy-MM-dd HH:mm:ss");
        var payload = new
        {
            js = new
            {
                data = new Dictionary<string, object[]>
                {
                    ["1"] =
                    [
                        new
                        {
                            id = "1", ch_id = "1", name = "Toplu Bir", descr = "Toplu açıklama",
                            time = Fmt(t1), time_to = Fmt(t2),
                            start_timestamp = t1.ToUnixTimeSeconds().ToString(),
                            stop_timestamp = t2.ToUnixTimeSeconds().ToString(),
                        },
                        new
                        {
                            id = "2", ch_id = "1", name = "Toplu İki", descr = "",
                            time = Fmt(t2), time_to = Fmt(t2.AddHours(1)),
                            start_timestamp = t2.ToUnixTimeSeconds().ToString(),
                            stop_timestamp = (t2.ToUnixTimeSeconds() + 3600).ToString(),
                        },
                    ],
                },
            },
        };
        return System.Text.Json.JsonSerializer.Serialize(payload);
    }

    private string OrderedList(string type, string? page, string? movieId, string? seasonId, string? search = null)
    {
        if (search is not null)
        {
            var s = search.ToLowerInvariant();
            return type switch
            {
                "vod" => s.Contains("arama")
                    ? """{"js":{"total_items":1,"data":[{"id":"201","name":"Arama Filmi","cmd":"ffmpeg /media/arama.mp4","category_id":"11"}]}}"""
                    : """{"js":{"total_items":0,"data":[]}}""",
                "itv" => s.Contains("bir")
                    ? """{"js":{"total_items":1,"data":[{"id":"1","name":"Kanal Bir","cmd":"ffrt http://stream.example.test/live/1.ts","tv_genre_id":"5"}]}}"""
                    : """{"js":{"total_items":0,"data":[]}}""",
                _ => """{"js":{"total_items":0,"data":[]}}""",
            };
        }

        // VOD-dizisi bölümleri: movie_id=video_id + season_id
        if (seasonId is not null)
        {
            return """{"js":{"total_items":3,"data":[{"id":"701","name":"Pilot Bölüm","cmd":"ffmpeg /media/ep1.mp4","episode_num":1,"is_episode":true},{"id":"702","name":"İkinci Bölüm","cmd":"ffmpeg /media/ep2.mp4","episode_num":2,"is_episode":true},{"id":"999","name":"Fragman","cmd":"ffmpeg /media/trailer.mp4","is_episode":false}]}}""";
        }

        if (type == "series")
        {
            if (movieId is not null)
            {
                // Normal dizi sezonları (VOD-dizisi modunda boş = fallback tetiklenir)
                return VodSeriesMode
                    ? """{"js":{"total_items":0,"data":[]}}"""
                    : """{"js":{"total_items":2,"data":[{"id":"55","name":"Sezon 1","cmd":"ffmpeg /media/series_8697.mp4","series":[1,2,3]},{"id":"56","name":"Sezon 2","cmd":"ffmpeg /media/series_8697.mp4","series":[1,2]}]}}""";
            }

            return page == "1"
                ? """{"js":{"total_items":2,"data":[{"id":"8697:8697","name":"Sahte Dizi","cmd":"ffmpeg /media/series_8697.mp4","category_id":"21","screenshot_uri":"/posters/dizi1.jpg","year":"2023"},{"id":"123","name":"Sahte Dizi İki","cmd":"ffmpeg /media/series_123.mp4","category_id":"21"}]}}"""
                : """{"js":{"total_items":2,"data":[]}}""";
        }

        if (type == "vod")
        {
            if (movieId is not null)
            {
                // VOD-dizisi sezonları (is_season filtreli)
                return """{"js":{"total_items":2,"data":[{"id":"70","video_id":"700","name":"Sezon 1","is_season":true},{"id":"71","video_id":"700","name":"Fragmanlar","is_season":false}]}}""";
            }

            if (page == "1")
            {
                const string items = """{"id":"101","name":"Sahte Film","cmd":"ffmpeg /media/film_1.mp4","category_id":"11","screenshot_uri":"/posters/film1.jpg","year":"2024-05-17"},{"id":"102","name":"Sahte Film İki","cmd":"ffmpeg /media/film_2.mp4","category_id":"11","screenshot_uri":"http://cdn.example.test/posters/film2.jpg","year":"N/A","rating":"N/A","description":"N/A"}""";
                return OmitTotalItems
                    ? "{\"js\":{\"data\":[" + items + "]}}"
                    : "{\"js\":{\"total_items\":2,\"max_page_items\":10,\"data\":[" + items + "]}}";
            }

            return OmitTotalItems
                ? """{"js":{"data":[]}}"""
                : """{"js":{"total_items":2,"data":[]}}""";
        }

        return page == "1"
            ? """{"js":{"total_items":3,"max_page_items":2,"data":[{"id":"1","name":"Kanal Bir","cmd":"ffrt http://stream.example.test/live/1.ts","tv_genre_id":"5","logo":"/logos/kanal1.png"},{"id":"2","name":"Kanal İki","cmd":"ffrt3 http://stream.example.test/live/2.m3u8","tv_genre_id":"5","logo":"http://cdn.example.test/logos/kanal2.png"}]}}"""
            : """{"js":{"total_items":3,"max_page_items":2,"data":[{"id":"3","name":"Kanal Üç","cmd":"ffrt http://stream.example.test/live/3.ts","tv_genre_id":"9"}]}}""";
    }

    private string CreateLink(string? cmd)
    {
        if ((cmd ?? string.Empty).Contains("pseudo", StringComparison.Ordinal))
            return """{"js":{"cmd":"ffrt4://ch/live/10001/index.m3u8"}}""";
        if ((cmd ?? string.Empty).Contains("/media/", StringComparison.Ordinal))
            return """{"js":{"cmd":"ffmpeg /media/film_1.mp4"}}""";
        return """{"js":{"cmd":"ffrt http://stream.example.test/live/1.ts?token=sahte"}}""";
    }
}
