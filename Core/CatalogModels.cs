namespace StalkerPlayer.Core;

public enum StalkerContentType
{
    Live,
    Vod,
    Series,
}

public static class StalkerContentTypeExtensions
{
    /// <summary>Protokoldeki `type` parametresi.</summary>
    public static string ToProtocol(this StalkerContentType type) => type switch
    {
        StalkerContentType.Live => "itv",
        StalkerContentType.Vod => "vod",
        StalkerContentType.Series => "series",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}

public sealed record StalkerCategory(string Id, string Title);

/// <summary>
/// Canlı kanal / film / dizi öğesi için ortak model. Paneller alan adlarında tutarsız
/// olduğundan (logo/screenshot/poster, tv_genre_id/category_id) parse toleranslıdır.
/// </summary>
public sealed record CatalogItem
{
    /// <summary>Bu öğenin ait olduğu bölüm (create_link için gerekli; favorilerde de korunur).</summary>
    public StalkerContentType ContentType { get; init; } = StalkerContentType.Live;

    /// <summary>Kaldığın yer (resume) gösterimi, örn. "12:34"; yoksa boş.</summary>
    public string ResumeText { get; init; } = string.Empty;

    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>create_link'e verilecek ham `cmd` (önekli olabilir).</summary>
    public string Cmd { get; init; } = string.Empty;

    public string CategoryId { get; init; } = string.Empty;

    /// <summary>Mutlak poster/logo URL'si (yoksa boş).</summary>
    public string ImageUrl { get; init; } = string.Empty;

    public string Year { get; init; } = string.Empty;
    public string Rating { get; init; } = string.Empty;
    public string Duration { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Number { get; init; } = string.Empty;
}

public sealed record CatalogPage(IReadOnlyList<CatalogItem> Items, int TotalItems, int Page, bool HasKnownTotal = true);
