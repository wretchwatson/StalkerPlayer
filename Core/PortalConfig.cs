using System.Text.RegularExpressions;

namespace StalkerPlayer.Core;

/// <summary>
/// Kullanıcının girdiği portal bağlantı bilgisi. MAC kanonik (büyük harf, iki noktalı)
/// forma çevrilir; endpoint (portal.php) URL'si ve göreli stream yollarını çözmek için
/// gereken taban yolu buradan türetilir.
/// </summary>
public sealed class PortalConfig
{
    public required string PortalUrl { get; init; }

    /// <summary>Kanonik MAC: "AA:BB:CC:DD:EE:FF"</summary>
    public required string MacAddress { get; init; }

    /// <summary>Yalnızca get_profile status:2 (do_auth) isteyen paneller için; opsiyonel.</summary>
    public string? Username { get; init; }
    public string? Password { get; init; }

    public string? SerialNumber { get; init; }
    public string TimeZone { get; init; } = "Europe/Istanbul";

    public Uri EndpointUri { get; private init; } = null!;

    /// <summary>Örn. kurulum "/c" altında ise "/c"; kökte ise "".</summary>
    public string BasePath { get; private init; } = string.Empty;

    public string Origin { get; private init; } = string.Empty;

    public static PortalConfig Create(
        string portalUrl,
        string macAddress,
        string? username = null,
        string? password = null,
        string? serialNumber = null,
        string timeZone = "Europe/Istanbul")
    {
        var mac = NormalizeMac(macAddress);
        var endpoint = ResolveEndpoint(portalUrl);
        var basePath = Regex.Replace(endpoint.AbsolutePath, @"/[^/]*\.php$", string.Empty, RegexOptions.IgnoreCase);

        return new PortalConfig
        {
            PortalUrl = portalUrl.Trim(),
            MacAddress = mac,
            Username = string.IsNullOrWhiteSpace(username) ? null : username.Trim(),
            Password = string.IsNullOrEmpty(password) ? null : password,
            SerialNumber = string.IsNullOrWhiteSpace(serialNumber) ? null : serialNumber.Trim(),
            TimeZone = string.IsNullOrWhiteSpace(timeZone) ? "Europe/Istanbul" : timeZone.Trim(),
            EndpointUri = endpoint,
            BasePath = basePath,
            Origin = endpoint.GetLeftPart(UriPartial.Authority),
        };
    }

    /// <summary>Kullanıcı girdisini portal.php tam URL'sine çevirir.
    /// "host/c" → "host/c/portal.php"; "host/portal.php" olduğu gibi kalır.</summary>
    public static Uri ResolveEndpoint(string portalUrl)
    {
        var uri = new Uri(portalUrl.Trim(), UriKind.Absolute);
        if (uri.AbsolutePath.EndsWith(".php", StringComparison.OrdinalIgnoreCase))
            return uri;

        var withSlash = uri.AbsolutePath.EndsWith('/')
            ? uri
            : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
        return new Uri(withSlash, "portal.php");
    }

    public static string NormalizeMac(string mac)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12)
            throw new ArgumentException($"Geçersiz MAC adresi (12 hex haneli olmalı): '{mac}'", nameof(mac));

        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>
    /// Poster/logo gibi artwork yollarını mutlak URL'ye çevirir. Artwork panele göre
    /// portal KÖKünden çözülür (örn. /stalker_portal/...); BasePath'e göre değil.
    /// (Playback cmd'sinin kökü farklıdır, bkz. ResolvePlaybackRelative.)
    /// </summary>
    public string ResolvePortalUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var v = value.Trim();
        if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return v;
        if (v.StartsWith("//"))
            return EndpointUri.Scheme + ":" + v;
        return v.StartsWith('/') ? Origin + v : Origin + "/" + v;
    }

    /// <summary>/media/... veya ?token=... gibi göreli bir playback cmd'sini mutlak URL'ye çevirir.
    /// http ile başlıyorsa olduğu gibi döner.</summary>
    public string ResolvePlaybackRelative(string normalizedCmd, string? originalCmd)
    {
        if (normalizedCmd.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            normalizedCmd.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return normalizedCmd;

        if (normalizedCmd.StartsWith('/'))
            return Origin + BasePath + normalizedCmd;

        if (normalizedCmd.StartsWith('?'))
        {
            var orig = originalCmd?.Trim() ?? string.Empty;
            var origNormalized = StalkerPlaybackCommand.Normalize(orig);
            if (origNormalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                origNormalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return origNormalized + normalizedCmd;
            var sep = origNormalized.Length == 0 || origNormalized.StartsWith('/') ? string.Empty : "/";
            return Origin + BasePath + sep + origNormalized + normalizedCmd;
        }

        return normalizedCmd;
    }
}
