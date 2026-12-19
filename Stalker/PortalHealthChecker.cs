using System.Net.Http;
using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

/// <summary>
/// Hafif portal yoklaması: yalnızca handshake dener.
/// Token alınıyorsa portal çevrimiçi sayılır; zaman aşımı/hata = çevrimdışı.
/// </summary>
public static class PortalHealthChecker
{
    public static async Task<PortalHealth> CheckAsync(PortalConfig config, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        return await CheckAsync(config, http, ct);
    }

    public static async Task<PortalHealth> CheckAsync(
        PortalConfig config, HttpClient http, CancellationToken ct = default)
    {
        try
        {
            var client = new StalkerClient(http, config);
            await client.HandshakeAsync(ct);
            return PortalHealth.Online;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return PortalHealth.Offline;
        }
    }
}
