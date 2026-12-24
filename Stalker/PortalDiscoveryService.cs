using System.Net.Http;
using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

/// <summary>Keşif sonucu: kanıtlanmış (veya yedek) endpoint + mod.</summary>
public sealed record PortalDiscoveryResult(PortalConfig Config, bool UsedFallback, string? Warning);

/// <summary>Kanonik portal adresi doğrulanamadığında bağlantı kurulamaz (yedek kayıt yok).</summary>
public sealed class PortalDiscoveryException(string message) : Exception(message)
{
}

/// <summary>
/// IPTVnator'daki `StalkerPortalDiscoveryService` deseninin Windows karşılığı:
/// aday endpoint'leri sırayla yoklar — token'sız get_genres veri dönerse simple,
/// çıpalanmış auth-failure dönerse gerçek handshake+profil ile doğrulayıp full kaydeder.
/// Hiçbiri yanıt vermezse panel biçimli adresler `portal.php` simple yedeğine düşer
/// (geçici çevrimdışı panel yine eklenebilsin); kanonik (`server/load.php` /
/// `stalker_portal`) adresler hata fırlatır. HTTP hatası (4xx/5xx) sıradaki adaya geçer;
/// bağlantı düzeyi hata, yönlendirme sayfasından aday öğrenilmediyse keşfi durdurur.
/// </summary>
public static class PortalDiscoveryService
{
    public static async Task<PortalDiscoveryResult> DiscoverAsync(
        HttpClient http,
        string portalUrl,
        string macAddress,
        string? username = null,
        string? password = null,
        string? serialNumber = null,
        string timeZone = "Europe/Istanbul",
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var queue = new List<Uri>(PortalConfig.EndpointCandidates(portalUrl));
        var initialCount = queue.Count;
        var tried = new HashSet<string>(StringComparer.Ordinal);
        var stopEarly = false;
        var learned = false;

        PortalConfig ConfigFor(Uri endpoint) => PortalConfig.CreateWithEndpoint(
            endpoint, portalUrl, macAddress, username, password, serialNumber, timeZone, PortalMode.Unknown);

        for (var i = 0; i < queue.Count && !stopEarly; i++)
        {
            var endpoint = queue[i];
            if (!tried.Add(endpoint.ToString()))
                continue;

            var client = new StalkerClient(http, ConfigFor(endpoint), log);
            log?.Invoke($"keşif: {endpoint.AbsolutePath} yoklanıyor...");
            var probe = await client.ProbeGenresAsync(ct);

            switch (probe.Outcome)
            {
                case PortalProbeOutcome.HasData:
                    log?.Invoke($"keşif: simple portal ({endpoint.AbsolutePath})");
                    return new(ConfigFor(endpoint).WithEndpointAndMode(endpoint, PortalMode.Simple), false, null);

                case PortalProbeOutcome.AuthRequired:
                    try
                    {
                        await client.AuthenticateAsync(ct);
                        log?.Invoke($"keşif: full portal doğrulandı ({endpoint.AbsolutePath})");
                        return new(ConfigFor(endpoint).WithEndpointAndMode(endpoint, PortalMode.Full), false, null);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Doğrulanamayan auth adayı sıradakiyle devam etmez gibi davranma:
                        // aynı uç broken olabilir, diğer adaylar yine de denenir.
                        log?.Invoke($"keşif: {endpoint.AbsolutePath} auth doğrulanamadı ({ex.GetType().Name})");
                    }
                    break;

                case PortalProbeOutcome.NotAPortal:
                    if (!learned && probe.FinalUri is { } final && IsPortalPage(final))
                    {
                        learned = true;
                        foreach (var candidate in PortalPageCandidates(final))
                        {
                            if (tried.Add(candidate.ToString()))
                                queue.Add(candidate);
                        }
                        log?.Invoke($"keşif: portal sayfasından adaylar öğrenildi ({final.AbsolutePath})");
                    }
                    break;

                case PortalProbeOutcome.Unreachable:
                    // Bağlantı düzeyi hata: yönlendirme sayfası adayları öğrenildiyse
                    // onlarla devam edilir, öğrenilmediyse keşif burada durur (IPTVnator kuralı).
                    stopEarly = !learned && queue.Count <= initialCount;
                    log?.Invoke($"keşif: {endpoint.AbsolutePath} ulaşılamıyor");
                    break;

                case PortalProbeOutcome.Absent:
                    break;
            }
        }

        var firstCandidate = queue[0];
        if (PortalConfig.IsCanonicalEndpoint(firstCandidate))
            throw new PortalDiscoveryException(
                $"Portal doğrulanamadı: {firstCandidate} yanıt vermiyor. Adresi ve ağı kontrol edip tekrar dene.");

        log?.Invoke("keşif: hiçbir aday doğrulanamadı; varsayılan adres (simple) ile kaydedilecek");
        return new(
            ConfigFor(firstCandidate).WithEndpointAndMode(firstCandidate, PortalMode.Simple),
            true,
            "Portal doğrulanamadı; varsayılan adresle kaydedildi (portal açılınca onarım denenir).");
    }

    private static bool IsPortalPage(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.EndsWith("/c", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith("/c/index.html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>HTML portal sayfasından (`…/c`) öğrenilen adaylar: önce kardeş `server/load.php`.</summary>
    private static IReadOnlyList<Uri> PortalPageCandidates(Uri pageUri)
    {
        var path = pageUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/c/index.html", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/index.html".Length];
        var basePath = path[..^2]; // son "/c" atılır
        var origin = pageUri.GetLeftPart(UriPartial.Authority);
        return
        [
            new Uri(origin + basePath + "/server/load.php"),
            new Uri(origin + basePath + "/portal.php"),
            new Uri(origin + basePath + "/stalker_portal/server/load.php"),
        ];
    }
}
