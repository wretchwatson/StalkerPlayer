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

/// <summary>EPG programı (get_epg_info toplu ve get_short_epg kısa biçimlerinden ortak).</summary>
public sealed record EpgProgram(
    string Title,
    string Description,
    string StartText,
    string EndText,
    long StartTimestamp,
    long StopTimestamp)
{
    public bool IsAiringAt(DateTimeOffset now) =>
        StartTimestamp > 0 && StopTimestamp > 0 &&
        now.ToUnixTimeSeconds() >= StartTimestamp && now.ToUnixTimeSeconds() < StopTimestamp;

    /// <summary>"20:00–21:30 Başlık" tek satırı (saat StartText'ten; bozuksa ham metin).</summary>
    public string FormatLine()
    {
        static string Clock(string text) =>
            text.Length >= 16 && text[10] == ' ' ? text[11..16] : text;
        var range = string.IsNullOrEmpty(EndText) ? Clock(StartText) : $"{Clock(StartText)}–{Clock(EndText)}";
        return string.IsNullOrEmpty(range) ? Title : $"{range}  {Title}";
    }

    /// <summary>Tarih gruplama başlığı için gün (yyyy-MM-dd); bilinmiyorsa boş.</summary>
    public string DayText => StartText.Length >= 10 ? StartText[..10] : string.Empty;
}
