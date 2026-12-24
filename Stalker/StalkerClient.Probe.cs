using System.Net.Http;
using System.Text.Json;
using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

/// <summary>Keşif probunun sınıflandırması (bkz. PortalDiscoveryService).</summary>
public enum PortalProbeOutcome
{
    /// <summary>Token'sız get_genres veri döndürdü → simple portal kanıtı.</summary>
    HasData,

    /// <summary>Token zorunlu (düz metin auth-failure veya HTTP 401/403) → handshake ile doğrulanır.</summary>
    AuthRequired,

    /// <summary>Çözülebilir HTTP hatası (örn. 404): endpoint yok sayılır, sıradaki aday denenir.</summary>
    Absent,

    /// <summary>JSON katalog yanıtı değil (HTML portal sayfası vb.).</summary>
    NotAPortal,

    /// <summary>Bağlantı düzeyinde hata (reddedildi/çözümlenemedi/zaman aşımı).</summary>
    Unreachable,
}

public sealed record PortalProbeResult(PortalProbeOutcome Outcome, Uri? FinalUri, int? HttpStatus);

public sealed partial class StalkerClient
{
    /// <summary>
    /// Token'sız `itv/get_genres` probu. Bu istemci taze olmalı (Token null);
    /// panel veri dönerse simple, çıpalanmış auth-failure dönerse full adayıdır.
    /// Hiçbir durumda fırlatmaz (iptal hariç) — keşif adaylar arasında ilerler.
    /// </summary>
    public async Task<PortalProbeResult> ProbeGenresAsync(CancellationToken ct = default)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = "itv",
            ["action"] = "get_genres",
        };

        try
        {
            var (status, text, finalUri) = await SendRawTextAsync(p, ct);
            if (status is 401 or 403)
                return new(PortalProbeOutcome.AuthRequired, finalUri, status);
            if (status is < 200 or > 299)
                return new(PortalProbeOutcome.Absent, finalUri, status);

            var trimmed = text.Trim();
            if (IsWholeBodyAuthFailure(trimmed))
                return new(PortalProbeOutcome.AuthRequired, finalUri, status);

            if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    var js = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("js", out var j)
                        ? j
                        : root;

                    // {js:{error|msg:"..."}} zarfı da auth-failure sayılır (IPTVnator ile aynı).
                    if (js.ValueKind == JsonValueKind.Object)
                    {
                        var structured = GetString(js, "error", "msg");
                        if (structured is not null &&
                            AuthFailurePhrases.Any(ph => structured.Contains(ph, StringComparison.OrdinalIgnoreCase)))
                            return new(PortalProbeOutcome.AuthRequired, finalUri, status);
                    }

                    var count = js.ValueKind == JsonValueKind.Array
                        ? js.GetArrayLength()
                        : js.ValueKind == JsonValueKind.Object &&
                          js.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                            ? data.GetArrayLength()
                            : 0;
                    return count > 0
                        ? new(PortalProbeOutcome.HasData, finalUri, status)
                        : new(PortalProbeOutcome.NotAPortal, finalUri, status);
                }
                catch (JsonException)
                {
                    return new(PortalProbeOutcome.NotAPortal, finalUri, status);
                }
            }

            return new(PortalProbeOutcome.NotAPortal, finalUri, status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            Log("prob: bağlantı kurulamadı (" + ex.GetType().Name + ")");
            return new(PortalProbeOutcome.Unreachable, null, null);
        }
    }

    /// <summary>
    /// Watchdog ping'i: `type=watchdog&action=get_events&event_active_id=0&cur_play_type=0&init=…`.
    /// Gövde serbest sayılıp yalnızca çıpalanmış auth-failure (ve 401/403) hata fırlatır;
    /// periyodik ping hataları ölümcül değildir (oturum döngüsü loglar).
    /// </summary>
    public async Task PingWatchdogAsync(bool init, CancellationToken ct = default)
    {
        if (IsSimplePortal)
            return;

        var p = new Dictionary<string, string>
        {
            ["type"] = "watchdog",
            ["action"] = "get_events",
            ["event_active_id"] = "0",
            ["cur_play_type"] = "0",
            ["init"] = init ? "1" : "0",
        };

        var (status, text, _) = await SendRawTextAsync(p, ct);
        if (status is 401 or 403)
            throw new StalkerAuthException($"watchdog HTTP {status}");
        if (status is >= 200 and <= 299 && IsWholeBodyAuthFailure(text))
            throw new StalkerAuthException("watchdog auth-failure gövdesi");
        if (status is < 200 or > 299)
            throw new StalkerPortalException($"watchdog HTTP {status}");
    }
}
