using System.Text.RegularExpressions;

namespace StalkerPlayer.Core;

/// <summary>
/// Stalker `cmd` alanının normalleştirilmesi. Paneller öneki tutarsız gönderir:
/// "ffmpeg http://...", "ffrt http://...", "ffrt3 http://...", "ffmpeg /media/..."
/// İlk boşluktan sonrası HTTP URL / kök göreli yol / sorgu ise önek atılır.
/// "ffrt4://..." gibi şemalı değerler portal-içi sahte URL'dir, aynen bırakılır
/// ve oynatılabilir sayılmaz (bkz. PlaybackLink.IsDirectlyPlayable).
/// </summary>
public static partial class StalkerPlaybackCommand
{
    [GeneratedRegex(@"^https?://[^/]", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlWithAuthority();

    public static bool IsPlayableHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) && HttpUrlWithAuthority().IsMatch(value.Trim());

    public static string Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;

        var splitAt = trimmed.IndexOf(' ');
        if (splitAt > 0)
        {
            var candidate = trimmed[(splitAt + 1)..].Trim();
            if (HttpUrlWithAuthority().IsMatch(candidate) ||
                candidate.StartsWith('/') ||
                candidate.StartsWith('?'))
            {
                return candidate;
            }
        }

        return trimmed;
    }

    public static bool IsPortalPseudoUrl(string normalized) =>
        normalized.Contains("://", StringComparison.Ordinal) &&
        !normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
        !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}

/// <summary>create_link yanıtının işlenmiş hali.</summary>
public sealed record PlaybackLink(string RawCmd, string Url, bool IsDirectlyPlayable);
