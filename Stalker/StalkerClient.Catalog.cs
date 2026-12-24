using System.Text.Json;
using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

public sealed partial class StalkerClient
{
    /// <summary>Canlıda get_genres, film/dizide get_categories.</summary>
    public async Task<IReadOnlyList<StalkerCategory>> GetCategoriesAsync(
        StalkerContentType type, CancellationToken ct = default)
    {
        var action = type == StalkerContentType.Live ? "get_genres" : "get_categories";
        var p = new Dictionary<string, string>
        {
            ["type"] = type.ToProtocol(),
            ["action"] = action,
        };

        var js = await SendAsync(p, ct);
        var items = ExtractArray(js);

        var result = new List<StalkerCategory>();
        foreach (var el in items)
        {
            var id = GetString(el, "id", "tv_genre_id", "category_id");
            var title = GetString(el, "title", "name");
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(title))
                result.Add(new StalkerCategory(id, title));
        }

        Log($"{type}: {result.Count} kategori");
        return result;
    }

    /// <summary>Tek sayfa içerik listesi (`p` 1'den başlar).
    /// `search` verilirse panelin kendi araması çalışır (IPTVnator da aynı parametreyi kullanır).</summary>
    public async Task<CatalogPage> GetOrderedListPageAsync(
        StalkerContentType type, string? categoryId, int page, CancellationToken ct = default, string? search = null)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = type.ToProtocol(),
            ["action"] = "get_ordered_list",
            ["sortby"] = "title",
            ["p"] = page.ToString(),
        };
        if (!string.IsNullOrWhiteSpace(search))
            p["search"] = search.Trim();
        // Canlıda parametre adı `genre`, film/dizide `category`; boş = hepsi.
        p[type == StalkerContentType.Live ? "genre" : "category"] = categoryId ?? string.Empty;

        var js = await SendAsync(p, ct);
        var data = ExtractArray(js);
        var totalOpt = GetInt(js, "total_items");
        var total = totalOpt ?? data.Count;

        var items = data.Select(el => MapItem(type, el)).ToList();
        Log($"{type} sayfa {page}: {items.Count}/{total} öğe");
        return new CatalogPage(items, total, page, totalOpt.HasValue);
    }

    /// <summary>
    /// Oynatma linki üretir. URL'ler kısa ömürlüdür; oynatma anında çağır, saklama.
    /// Dizi bölümü için `seriesId` (ana dizi öğesinin id'si) bazı panellerde zorunludur.
    /// </summary>
    public async Task<PlaybackLink> CreateLinkAsync(
        StalkerContentType type, string cmd, string? seriesId = null, CancellationToken ct = default)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = type.ToProtocol(),
            ["action"] = "create_link",
            ["cmd"] = cmd ?? string.Empty,
            ["series"] = seriesId ?? string.Empty,
        };

        var js = await SendAsync(p, ct);
        var rawCmd = GetString(js, "cmd") ?? string.Empty;
        var normalized = StalkerPlaybackCommand.Normalize(rawCmd);

        var playable = StalkerPlaybackCommand.IsPlayableHttpUrl(normalized) ||
                       normalized.StartsWith('/') ||
                       normalized.StartsWith('?');
        var url = playable ? _config.ResolvePlaybackRelative(normalized, cmd) : normalized;

        return new PlaybackLink(rawCmd, url, playable && !StalkerPlaybackCommand.IsPortalPseudoUrl(normalized));
    }

    /// <summary>Oynatıcıya (mpv) stream isteğiyle gönderilecek header'lar:
    /// portalın istediği MAG kimliği + cookie + referer.</summary>
    public IReadOnlyList<string> BuildPlaybackHeaders() =>
    [
        $"Cookie: mac={_config.MacAddress}; stb_lang=en_US@rg=dezzzz; timezone={_config.TimeZone}",
        $"X-User-Agent: {MagUserAgent}",
        $"Referer: {_config.Origin}/",
    ];

    /// <summary>
    /// Ministra'nın tek yanıtlık tam kanal listesi (`type=itv&action=get_all_channels`).
    /// Desteklemeyen panellerde boş/hata döner; çağıran sayfalama taramasına düşer.
    /// </summary>
    public async Task<IReadOnlyList<CatalogItem>> GetAllChannelsAsync(CancellationToken ct = default)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = "itv",
            ["action"] = "get_all_channels",
        };

        var js = await SendAsync(p, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CatalogItem>();
        foreach (var el in ExtractArray(js))
        {
            var item = MapItem(StalkerContentType.Live, el);
            if (item.Id.Length > 0 && seen.Add(item.Id))
                result.Add(item);
        }
        Log($"get_all_channels: {result.Count} kanal");
        return result;
    }

    private static EpgProgram MapEpg(JsonElement el)
    {
        var startTs = long.TryParse(GetString(el, "start_timestamp"), out var s) ? s : 0;
        var stopTs = long.TryParse(GetString(el, "stop_timestamp"), out var e) ? e : 0;
        if (stopTs == 0 && startTs > 0 && long.TryParse(GetString(el, "duration"), out var dur) && dur > 0)
            stopTs = startTs + dur;

        return new EpgProgram(
            Title: Clean(GetString(el, "name", "title")),
            Description: Clean(GetString(el, "descr", "description")),
            StartText: GetString(el, "time", "start") ?? string.Empty,
            EndText: GetString(el, "time_to", "end", "stop") ?? string.Empty,
            StartTimestamp: startTs,
            StopTimestamp: stopTs);
    }

    /// <summary>
    /// Toplu EPG: `get_epg_info&period=168` — `js.data` kanal id → program listesi.
    /// Dizi biçiminde yanıt veren zayıf panellerde boş sözlük döner (kısa EPG'ye düşülür).
    /// Hatalar yutulur (EPG opsiyonel); auth hatası oturum yenilemesi için fırlatılır.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<EpgProgram>>> GetBulkEpgAsync(
        int periodHours = 168, CancellationToken ct = default)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = "itv",
            ["action"] = "get_epg_info",
            ["period"] = periodHours.ToString(),
        };

        try
        {
            var js = await SendAsync(p, ct);
            var result = new Dictionary<string, IReadOnlyList<EpgProgram>>(StringComparer.Ordinal);
            if (js.ValueKind != JsonValueKind.Object ||
                !js.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var channel in data.EnumerateObject())
            {
                if (channel.Value.ValueKind != JsonValueKind.Array)
                    continue;
                var programs = channel.Value.EnumerateArray()
                    .Select(MapEpg)
                    .Where(pr => pr.Title.Length > 0)
                    .OrderBy(pr => pr.StartTimestamp)
                    .ThenBy(pr => pr.StartText, StringComparer.Ordinal)
                    .ToList();
                if (programs.Count > 0)
                    result[channel.Name] = programs;
            }
            Log($"get_epg_info: {result.Count} kanalın rehberi");
            return result;
        }
        catch (Exception ex) when (ex is not StalkerAuthException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            Log("get_epg_info hata (yoksayıldı): " + ex.Message);
            return new Dictionary<string, IReadOnlyList<EpgProgram>>();
        }
    }

    /// <summary>Kanal için kısa EPG (şimdi/sonraki, `size` program).</summary>
    public async Task<IReadOnlyList<EpgProgram>> GetShortEpgAsync(
        string channelId, int size = 10, CancellationToken ct = default)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = "itv",
            ["action"] = "get_short_epg",
            ["ch_id"] = channelId,
            ["size"] = size.ToString(),
        };

        // Bazı paneller bu ucu sevmez; hata durumunda boş liste dön (EPG opsiyonel).
        try
        {
            var js = await SendAsync(p, ct);
            return ExtractArray(js)
                .Select(MapEpg)
                .Where(pr => pr.Title.Length > 0)
                .ToList();
        }
        catch (Exception ex) when (ex is not StalkerAuthException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            Log("get_short_epg hata (yoksayıldı): " + ex.Message);
            return [];
        }
    }

    /// <summary>`{"js": {"data": [...]}}`, `{"js": [...]}` ve düz dizi biçimlerini açar.</summary>
    private static IReadOnlyList<JsonElement> ExtractArray(JsonElement js)
    {
        if (js.ValueKind == JsonValueKind.Array)
            return js.EnumerateArray().ToList();
        if (js.ValueKind == JsonValueKind.Object &&
            js.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Array)
        {
            return data.EnumerateArray().ToList();
        }
        return [];
    }

    private CatalogItem MapItem(StalkerContentType type, JsonElement el)
    {
        // Poster/logo alan adı panele göre değişir. Gerçek panellerde asıl alan
        // `screenshot_uri` (cover ondan türetilir); hepsini sırayla dene.
        var imageRaw =
            Clean(GetString(el, "screenshot_uri", "cover", "poster_url", "logo", "screenshot", "poster", "picture"));
        if (string.IsNullOrEmpty(imageRaw) &&
            el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty("info", out var info) &&
            info.ValueKind == JsonValueKind.Object)
        {
            imageRaw = Clean(GetString(info, "movie_image", "poster"));
        }
        var image = _config.ResolvePortalUrl(imageRaw ?? string.Empty);

        return new CatalogItem
        {
            ContentType = type,
            Id = GetString(el, "id", "ch_id", "vod_id", "series_id") ?? string.Empty,
            Name = Clean(GetString(el, "name", "title")) is { Length: > 0 } name ? name : "(isimsiz)",
            Cmd = GetString(el, "cmd") ?? string.Empty,
            CategoryId = type == StalkerContentType.Live
                ? GetString(el, "tv_genre_id", "genre_id") ?? string.Empty
                : GetString(el, "category_id", "cat_id") ?? string.Empty,
            ImageUrl = image,
            Year = CleanYear(GetString(el, "year")),
            Rating = Clean(GetString(el, "rating")),
            Duration = Clean(GetString(el, "duration", "time")),
            Description = Clean(GetString(el, "description", "o_description")),
            Number = Clean(GetString(el, "number", "num")),
        };
    }

    /// <summary>Panel `year` alanına bazen tam tarih gönderir (2022-12-28); sadece yılı al.</summary>
    private static string CleanYear(string? value)
    {
        var v = Clean(value);
        if (v.Length >= 4 && v.AsSpan(0, 4).ToString().All(char.IsDigit) &&
            (v.Length == 4 || v[4] == '-'))
        {
            return v[..4];
        }
        return v;
    }

    /// <summary>Paneller eksik alanlarda "N/A"/"null"/"-" gibi yer tutucular gönderir; boş say.</summary>
    private static string Clean(string? value)
    {
        var v = (value ?? string.Empty).Trim();
        if (v.Length == 0 ||
            v.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("undefined", StringComparison.OrdinalIgnoreCase) ||
            v == "-")
        {
            return string.Empty;
        }
        return v;
    }
}
