namespace StalkerPlayer.Core;

/// <summary>
/// Süre biçimlendirme yardımcıları (VM + tam ekran OSD ortak).
/// FormatClock: 1 saat altı `mm:ss`, üstü `h:mm:ss`.
/// FormatPosition: 1 saat üstü `hh:mm:ss` (resume gösteriminde iki haneli saat).
/// </summary>
public static class TimeFormat
{
    public static string FormatClock(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    public static string FormatPosition(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }
}
