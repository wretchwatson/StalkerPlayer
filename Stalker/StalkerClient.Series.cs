using System.Text.Json;
using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

public sealed partial class StalkerClient
{
    /// <summary>
    /// Dizinin sezonlarını getirir. Önce normal dizi yolu denenir
    /// (get_ordered_list type=series, movie_id=...; sezonların `series` alanı bölüm id'lerini taşır).
    /// Boş dönerse VOD-dizisi yoluna düşülür (type=vod, is_season filtreli).
    /// NOT: Bölüm oynatma her iki yolda da create_link(type=vod, cmd, series=&lt;bölüm&gt;) ile olur.
    /// </summary>
    public async Task<IReadOnlyList<SeriesSeason>> GetSeasonsAsync(CatalogItem seriesItem, CancellationToken ct = default)
    {
        foreach (var candidateId in MovieIdCandidates(seriesItem.Id))
        {
            var regular = await GetRegularSeasonsAsync(candidateId, ct);
            if (regular.Count > 0)
            {
                Log($"dizi {seriesItem.Name}: {regular.Count} sezon (normal yol)");
                return regular;
            }
        }

        foreach (var candidateId in MovieIdCandidates(seriesItem.Id))
        {
            var vodSeasons = await GetVodSeasonsAsync(candidateId, ct);
            if (vodSeasons.Count > 0)
            {
                Log($"dizi {seriesItem.Name}: {vodSeasons.Count} sezon (vod-dizisi yolu)");
                return vodSeasons;
            }
        }

        Log($"dizi {seriesItem.Name}: sezon bulunamadı");
        return [];
    }

    /// <summary>Sezonun bölümleri. Normal dizide ekstra istek gerekmez (id'ler sezonda hazır);
    /// VOD-dizisinde movie_id=video_id + season_id ile çekilir.</summary>
    public async Task<IReadOnlyList<SeriesEpisode>> GetEpisodesAsync(SeriesSeason season, CancellationToken ct = default)
    {
        if (season.VideoId is null)
        {
            var episodes = new List<SeriesEpisode>();
            for (var i = 0; i < season.EpisodeIds.Count; i++)
            {
                var episodeId = season.EpisodeIds[i];
                episodes.Add(new SeriesEpisode(
                    Id: episodeId,
                    Name: $"Bölüm {i + 1}",
                    Cmd: season.Cmd,
                    SeriesParam: episodeId,
                    Number: (i + 1).ToString()));
            }
            return episodes;
        }

        var raw = await GetPagedRawAsync("vod", new Dictionary<string, string>
        {
            ["movie_id"] = season.VideoId,
            ["season_id"] = season.Id,
        }, ct);

        var filtered = raw.Where(el => Truthy(el, "is_episode")).ToList();
        var source = filtered.Count > 0 ? filtered : raw;

        return source.Select(el =>
        {
            var number = GetString(el, "episode_num", "series_number", "number") ?? string.Empty;
            var name = Clean(GetString(el, "name", "title"));
            return new SeriesEpisode(
                Id: GetString(el, "id") ?? string.Empty,
                Name: string.IsNullOrEmpty(name)
                    ? (string.IsNullOrEmpty(number) ? "Bölüm" : $"Bölüm {number}")
                    : name,
                Cmd: GetString(el, "cmd") ?? string.Empty,
                SeriesParam: Clean(GetString(el, "episode_num", "series_number")) is { Length: > 0 } epNum
                    ? epNum
                    : (GetString(el, "id") ?? string.Empty),
                Number: number);
        }).ToList();
    }

    private async Task<IReadOnlyList<SeriesSeason>> GetRegularSeasonsAsync(string movieId, CancellationToken ct)
    {
        var raw = await GetPagedRawAsync("series", new Dictionary<string, string>
        {
            ["movie_id"] = movieId,
        }, ct);

        var seasons = new List<SeriesSeason>();
        foreach (var el in raw)
        {
            if (el.ValueKind != JsonValueKind.Object ||
                !el.TryGetProperty("series", out var seriesArray) ||
                seriesArray.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var episodeIds = seriesArray.EnumerateArray()
                .Where(e => e.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim())
                .ToList();

            seasons.Add(new SeriesSeason(
                Id: GetString(el, "id") ?? string.Empty,
                Name: Clean(GetString(el, "name", "title")) is { Length: > 0 } n ? n : "Sezon",
                Cmd: GetString(el, "cmd") ?? string.Empty,
                EpisodeIds: episodeIds));
        }
        return seasons;
    }

    private async Task<IReadOnlyList<SeriesSeason>> GetVodSeasonsAsync(string movieId, CancellationToken ct)
    {
        var raw = await GetPagedRawAsync("vod", new Dictionary<string, string>
        {
            ["movie_id"] = movieId,
        }, ct);

        return raw
            .Where(el => Truthy(el, "is_season"))
            .Select(el => new SeriesSeason(
                Id: GetString(el, "id") ?? string.Empty,
                Name: Clean(GetString(el, "name", "title")) is { Length: > 0 } n
                    ? n
                    : (Clean(GetString(el, "season_number")) is { Length: > 0 } num ? $"Sezon {num}" : "Sezon"),
                Cmd: string.Empty,
                EpisodeIds: [],
                VideoId: GetString(el, "video_id") ?? movieId))
            .ToList();
    }

    /// <summary>get_ordered_list'in sayfalarını ham JSON öğeleri olarak dolaşır.</summary>
    private async Task<IReadOnlyList<JsonElement>> GetPagedRawAsync(
        string type, Dictionary<string, string> extraParameters, CancellationToken ct, int maxPages = 100)
    {
        var all = new List<JsonElement>();
        for (var page = 1; page <= maxPages; page++)
        {
            var p = new Dictionary<string, string>(extraParameters)
            {
                ["type"] = type,
                ["action"] = "get_ordered_list",
                ["p"] = page.ToString(),
            };

            var js = await SendAsync(p, ct);
            var data = ExtractArray(js);
            if (data.Count == 0)
                break;

            all.AddRange(data);
            var total = GetInt(js, "total_items");
            if (total is not null && all.Count >= total.Value)
                break;
        }
        return all;
    }

    /// <summary>Bazı paneller dizi id'sini "8697:8697" biçiminde gönderir; ilk parçayı da dene.</summary>
    private static IEnumerable<string> MovieIdCandidates(string rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            yield break;

        yield return rawId.Trim();
        var colon = rawId.IndexOf(':');
        if (colon > 0)
        {
            var head = rawId[..colon].Trim();
            if (head.Length > 0 && head != rawId.Trim())
                yield return head;
        }
    }

    private static bool Truthy(JsonElement el, string property)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(property, out var v))
            return false;

        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetInt32(out var i) && i != 0,
            JsonValueKind.String => v.GetString() is { } s &&
                (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1"),
            _ => false,
        };
    }
}
