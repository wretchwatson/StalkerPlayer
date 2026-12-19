using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

/// <summary>
/// Stalker (Ministra) portal istemcisi: handshake → get_profile → katalog → create_link.
/// Kimlik: MAG250 taklidi User-Agent (hem `User-Agent` hem `X-User-Agent`) + MAC cookie'si;
/// token olduktan sonra `Authorization: Bearer`.
/// </summary>
public sealed partial class StalkerClient
{
    public const string MagUserAgent =
        "Mozilla/5.0 (QtEmbedded; U; Linux; C) AppleWebKit/533.3 (KHTML, like Gecko) MAG250";

    private static readonly string[] AuthFailurePhrases =
    [
        "invalid token", "token is invalid", "auth failed", "authorization failed",
        "unauthorized", "not authorized", "access denied", "invalid session",
    ];

    private readonly HttpClient _http;
    private readonly PortalConfig _config;
    private readonly Action<string>? _log;

    public StalkerClient(HttpClient http, PortalConfig config, Action<string>? log = null)
    {
        _http = http;
        _config = config;
        _log = log;
    }

    public PortalConfig Config => _config;
    public string? Token { get; private set; }
    public bool IsAuthenticated => !string.IsNullOrEmpty(Token);

    internal void Log(string message) => _log?.Invoke(Redact(message));

    /// <summary>Log'a MAC/token/sorgu sırları asla girmez.</summary>
    public string Redact(string text)
    {
        var result = text ?? string.Empty;
        if (!string.IsNullOrEmpty(_config.MacAddress))
            result = result.Replace(_config.MacAddress, "***", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(Token))
            result = result.Replace(Token, "***");
        return result;
    }

    /// <summary>SHA1(MAC) — MAC büyük harf ve iki noktalı haliyle (çoğu panel bunu bekler).</summary>
    public static string GeneratePrehash(string macAddress)
    {
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(macAddress.ToUpperInvariant()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string GenerateRandom(int length = 40)
    {
        const string chars = "abcdef0123456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        return new string(bytes.Select(b => chars[b % chars.Length]).ToArray());
    }

    // ---- Auth ---------------------------------------------------------------

    public async Task HandshakeAsync(CancellationToken ct = default)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = "stb",
            ["action"] = "handshake",
            ["token"] = Token ?? string.Empty,
            ["prehash"] = GeneratePrehash(_config.MacAddress),
        };
        var js = await SendAsync(p, ct);
        var token = GetString(js, "token");
        if (string.IsNullOrEmpty(token))
            throw new StalkerAuthException("Handshake yanıtında token yok.");

        Token = token;
        HandshakeRandom = GetString(js, "random") ?? GenerateRandom();
        Log($"handshake OK (not_valid={GetString(js, "not_valid") ?? "?"})");
    }

    private string HandshakeRandom { get; set; } = GenerateRandom();

    public async Task GetProfileAsync(bool authSecondStep = false, CancellationToken ct = default)
    {
        var metrics = new Dictionary<string, string>
        {
            ["mac"] = _config.MacAddress,
            ["model"] = "MAG250",
            ["type"] = "STB",
            ["random"] = HandshakeRandom,
        };
        if (!string.IsNullOrEmpty(_config.SerialNumber))
            metrics["sn"] = _config.SerialNumber;

        var p = new Dictionary<string, string>(StbProfileParams)
        {
            ["type"] = "stb",
            ["action"] = "get_profile",
            ["not_valid_token"] = "0",
            ["auth_second_step"] = authSecondStep ? "1" : "0",
            ["metrics"] = JsonSerializer.Serialize(metrics),
            ["prehash"] = GeneratePrehash(_config.MacAddress),
        };
        if (!string.IsNullOrEmpty(_config.SerialNumber))
            p["sn"] = _config.SerialNumber;

        var js = await SendAsync(p, ct);

        // status: 1 = bloklu, 2 = login gerekli, yoksa/0 = OK (paneller tutarsız)
        var status = GetInt(js, "status");
        if (status == 1)
            throw new StalkerPortalException("Hesap bloklu: " + Redact(GetString(js, "msg", "block_msg") ?? "portal mesajı yok"));
        if (status == 2)
        {
            if (authSecondStep)
                throw new StalkerAuthException("do_auth sonrası portal hâlâ status:2 döndürüyor.");
            if (string.IsNullOrEmpty(_config.Username))
                throw new StalkerCredentialsRequiredException(
                    "Portal kullanıcı adı/şifre istiyor (get_profile status:2) ama config'de yok.");

            Log("get_profile status:2 → do_auth deneniyor");
            var ok = await DoAuthAsync(ct);
            if (!ok)
                throw new StalkerAuthException("do_auth reddedildi (kullanıcı adı/şifre yanlış olabilir).");
            await GetProfileAsync(authSecondStep: true, ct);
        }

        Log("get_profile OK");
    }

    private async Task<bool> DoAuthAsync(CancellationToken ct)
    {
        var p = new Dictionary<string, string>
        {
            ["type"] = "stb",
            ["action"] = "do_auth",
            ["login"] = _config.Username ?? string.Empty,
            ["password"] = _config.Password ?? string.Empty,
        };
        var js = await SendRawAsync(p, ct); // { js: true } döner; unwrap'a uygun değil
        return GetRawBool(js);
    }

    /// <summary>handshake + get_profile (gerekirse do_auth dahil).</summary>
    public async Task AuthenticateAsync(CancellationToken ct = default)
    {
        Token = null;
        try
        {
            await HandshakeAsync(ct);
            await GetProfileAsync(ct: ct);
        }
        catch
        {
            Token = null;
            throw;
        }
    }

    // MAG250 profil parametreleri (tutarlı bir cihaz taklidi için sabitler)
    private static readonly Dictionary<string, string> StbProfileParams = new()
    {
        ["ver"] = "ImageDescription: 0.2.18-r14-pub-250; ImageDate: Fri Jan 15 15:20:44 EET 2016; PORTAL version: 5.6.0; API Version: JS API version: 328; STB API version: 134; Player Engine version: 0x566",
        ["stb_type"] = "MAG250",
        ["hw_version"] = "1.7-BD-00",
        ["image_version"] = "218",
        ["client_type"] = "STB",
        ["num_banks"] = "2",
        ["video_out"] = "hdmi",
        ["hd"] = "1",
    };

    // ---- Transport ------------------------------------------------------------

    /// <summary>Ham yanıt belgesi; `do_auth` gibi js:true dönen uçlar için.</summary>
    internal async Task<JsonElement> SendRawAsync(Dictionary<string, string> parameters, CancellationToken ct)
    {
        var text = await SendTextAsync(parameters, ct);
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new StalkerPortalException($"Geçersiz JSON yanıtı ({ex.Message}): " + Redact(Truncate(text, 200)));
        }
    }

    /// <summary>
    /// İsteği gönderir, `{"js": {...}}` sarmalını açar ve gövde elemanını döner.
    /// Metin gövdeli auth-failure yanıtlarını <see cref="StalkerAuthException"/>'a çevirir.
    /// </summary>
    internal async Task<JsonElement> SendAsync(Dictionary<string, string> parameters, CancellationToken ct)
    {
        var text = await SendTextAsync(parameters, ct);
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(text);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new StalkerPortalException($"Geçersiz JSON yanıtı ({ex.Message}): " + Redact(Truncate(text, 200)));
        }

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("js", out var js))
        {
            if (js.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                return js;

            if (js.ValueKind == JsonValueKind.String)
            {
                var jsText = js.GetString() ?? string.Empty;
                var lower = jsText.ToLowerInvariant();
                if (AuthFailurePhrases.Any(ph => lower.Contains(ph, StringComparison.Ordinal)))
                    throw new StalkerAuthException("Portal auth hatası döndürdü: " + Redact(Truncate(jsText, 120)));
            }
        }
        return root;
    }

    private async Task<string> SendTextAsync(Dictionary<string, string> parameters, CancellationToken ct)
    {
        var query = BuildQuery(parameters);
        var separator = _config.EndpointUri.Query.Length > 0 ? "&" : "?";
        using var request = new HttpRequestMessage(HttpMethod.Get, _config.EndpointUri + separator + query);

        request.Headers.TryAddWithoutValidation("Cookie",
            $"mac={_config.MacAddress}; stb_lang=en_US@rg=dezzzz; timezone={_config.TimeZone}");
        request.Headers.TryAddWithoutValidation("User-Agent", MagUserAgent);
        request.Headers.TryAddWithoutValidation("X-User-Agent", MagUserAgent);
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        if (!string.IsNullOrEmpty(Token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        if (!string.IsNullOrEmpty(_config.SerialNumber))
            request.Headers.TryAddWithoutValidation("SN", _config.SerialNumber);

        Log($"→ {parameters.GetValueOrDefault("type")}?action={parameters.GetValueOrDefault("action")}");

        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode is 401 or 403)
                throw new StalkerAuthException($"HTTP {(int)response.StatusCode} (kimlik doğrulama gerekli/reddedildi).");
            throw new StalkerPortalException($"HTTP {(int)response.StatusCode}: {Redact(Truncate(text, 200))}");
        }

        var trimmed = text.Trim();
        var looksJson = trimmed.StartsWith('{') ||
                        trimmed.StartsWith('[') ||
                        trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Equals("false", StringComparison.OrdinalIgnoreCase);
        if (!looksJson)
        {
            var lower = trimmed.ToLowerInvariant();
            if (AuthFailurePhrases.Any(ph => lower.Contains(ph, StringComparison.Ordinal)) || trimmed.Length == 0)
                throw new StalkerAuthException("Portal metin gövde döndürdü (auth failure): " + Redact(Truncate(trimmed, 120)));
            throw new StalkerPortalException("Beklenmeyen metin yanıtı: " + Redact(Truncate(trimmed, 200)));
        }

        return text;
    }

    private static string BuildQuery(Dictionary<string, string> parameters)
    {
        var parts = parameters.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}");
        var query = string.Join("&", parts);
        return query + "&JsHttpRequest=1-xml";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static bool GetRawBool(JsonElement root) =>
        root.ValueKind == JsonValueKind.True ||
        (root.ValueKind == JsonValueKind.Object &&
         root.TryGetProperty("js", out var js) && js.ValueKind == JsonValueKind.True);

    // ---- JSON yardımcıları (toleranslı alan okuma) -----------------------------

    internal static string? GetString(JsonElement el, params string[] names)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var name in names)
        {
            if (!el.TryGetProperty(name, out var v))
                continue;
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
        }
        return null;
    }

    internal static int? GetInt(JsonElement el, params string[] names)
    {
        var s = GetString(el, names);
        return int.TryParse(s, out var i) ? i : null;
    }
}
