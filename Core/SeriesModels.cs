namespace StalkerPlayer.Core;

/// <summary>
/// Dizi sezonu. İki panel varyantını tek modelde birleştirir:
/// - Normal dizi: sezonun `series` alanı bölüm numaralarını/id'lerini taşır, VideoId boştur.
/// - VOD-dizisi (is_series): bölümler ayrı istekle gelir; VideoId + sezon Id kullanılır.
/// </summary>
public sealed record SeriesSeason(
    string Id,
    string Name,
    string Cmd,
    IReadOnlyList<string> EpisodeIds,
    string? VideoId = null);

/// <summary>Dizi bölümü. SeriesParam, create_link'te `series` parametresine gider.</summary>
public sealed record SeriesEpisode(
    string Id,
    string Name,
    string Cmd,
    string SeriesParam,
    string Number = "");
