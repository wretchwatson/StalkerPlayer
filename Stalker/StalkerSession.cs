using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

/// <summary>
/// Oturum yöneticisi: kimlik doğrulamasını tek seferlik yapar, token geçersizleşirse
/// (HTTP 200 + auth-failure metni dahil) bir kez re-handshake yapıp isteği tekrarlar.
/// Full portallarda watchdog keep-alive döngüsünü de burada yürütür; simple
/// portallarda auth/watchdog tamamen atlanır. UI ve test harness bunun üzerinden konuşur.
/// </summary>
public sealed class StalkerSession : IDisposable
{
    private readonly StalkerClient _client;
    private readonly SemaphoreSlim _authGate = new(1, 1);

    private readonly SemaphoreSlim _bulkEpgGate = new(1, 1);
    private IReadOnlyDictionary<string, IReadOnlyList<EpgProgram>>? _bulkEpgCache;

    private readonly object _watchdogGate = new();
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private volatile bool _disposed;

    public StalkerSession(StalkerClient client) => _client = client;

    public StalkerClient Client => _client;
    public PortalConfig Config => _client.Config;

    public async Task EnsureAuthenticatedAsync(CancellationToken ct = default)
    {
        if (_client.IsSimplePortal || _client.IsAuthenticated)
            return;

        await _authGate.WaitAsync(ct);
        try
        {
            if (!_client.IsAuthenticated)
                await _client.AuthenticateAsync(ct);
        }
        finally
        {
            _authGate.Release();
        }

        StartWatchdog();
    }

    /// <summary>Token'ı zorla yeniler (watchdog auth hatası sonrası kurtarma).</summary>
    private async Task RefreshAuthenticationAsync(CancellationToken ct)
    {
        await _authGate.WaitAsync(ct);
        try
        {
            await _client.AuthenticateAsync(ct);
        }
        finally
        {
            _authGate.Release();
        }
    }

    // ---- Watchdog ------------------------------------------------------------

    /// <summary>
    /// Watchdog döngüsünü başlatır (full portalda, idempotent). Hemen `init=1` ping'i,
    /// sonra ilk gecikme `timeslot` (yoksa periyot), ardından `watchdog_timeout`
    /// temposunda `init=0` pingleri. Ping hataları ölümcül değildir: loglanır,
    /// auth hatasında oturum bir kez yenilenir. Simple portallarda no-op.
    /// </summary>
    public void StartWatchdog()
    {
        if (_client.IsSimplePortal)
            return;

        lock (_watchdogGate)
        {
            if (_disposed || _watchdogTask is { IsCompleted: false })
                return;
            _watchdogCts?.Dispose();
            _watchdogCts = new CancellationTokenSource();
            var token = _watchdogCts.Token;
            _watchdogTask = Task.Run(() => WatchdogLoopAsync(token));
        }
    }

    private bool StopWatchdog()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_watchdogGate)
        {
            cts = _watchdogCts;
            task = _watchdogTask;
            _watchdogCts = null;
            _watchdogTask = null;
        }

        cts?.Cancel();

        var completed = true;
        if (task is not null)
        {
            try { completed = task.Wait(TimeSpan.FromSeconds(2)); }
            catch { completed = true; }
        }

        cts?.Dispose();
        return completed;
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        try
        {
            await SafePingAsync(init: true, ct);
            var firstDelay = _client.WatchdogTimeslotSeconds > 0
                ? Math.Min(_client.WatchdogTimeslotSeconds, _client.WatchdogTimeoutSeconds)
                : _client.WatchdogTimeoutSeconds;
            await Task.Delay(TimeSpan.FromSeconds(firstDelay), ct);

            while (!ct.IsCancellationRequested)
            {
                await SafePingAsync(init: false, ct);
                await Task.Delay(TimeSpan.FromSeconds(_client.WatchdogTimeoutSeconds), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Oturum kapanıyor; sessizce bitir.
        }
    }

    private async Task SafePingAsync(bool init, CancellationToken ct)
    {
        try
        {
            await _client.PingWatchdogAsync(init, ct);
        }
        catch (StalkerAuthException)
        {
            _client.Log("watchdog: auth hatası → oturum yenileniyor");
            try
            {
                await RefreshAuthenticationAsync(ct);
                await _client.PingWatchdogAsync(init: true, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _client.Log("watchdog ping kurtarılamadı (yoksayıldı): " + ex.GetType().Name);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _client.Log($"watchdog ping hatası ({ex.GetType().Name}, yoksayıldı)");
        }
    }

    // ---- İstek yolu (auth retry ile) ------------------------------------------

    /// <summary>Auth hatasında bir kez yeniden doğrulayıp işlemi tekrarlar.
    /// Simple portallarda auth döngüsü yoktur; istek doğrudan çalışır.</summary>
    private async Task<T> WithAuthRetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await EnsureAuthenticatedAsync(ct);
        if (_client.IsSimplePortal)
            return await action();

        var usedToken = _client.Token;
        try
        {
            return await action();
        }
        catch (StalkerAuthException)
        {
            _client.Log("auth hatası → re-auth deneniyor");
            await _authGate.WaitAsync(ct);
            try
            {
                if (_client.Token is null || _client.Token == usedToken)
                    await _client.AuthenticateAsync(ct);
            }
            finally
            {
                _authGate.Release();
            }
            return await action();
        }
    }

    public Task<IReadOnlyList<StalkerCategory>> GetCategoriesAsync(
        StalkerContentType type, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetCategoriesAsync(type, ct), ct);

    public Task<CatalogPage> GetOrderedListPageAsync(
        StalkerContentType type, string? categoryId, int page, CancellationToken ct = default, string? search = null) =>
        WithAuthRetryAsync(() => _client.GetOrderedListPageAsync(type, categoryId, page, ct, search), ct);

    public Task<IReadOnlyList<CatalogItem>> GetAllChannelsAsync(CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetAllChannelsAsync(ct), ct);

    public Task<PlaybackLink> CreateLinkAsync(
        StalkerContentType type, string cmd, string? seriesId = null, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.CreateLinkAsync(type, cmd, seriesId, ct), ct);

    public Task<IReadOnlyList<SeriesSeason>> GetSeasonsAsync(
        CatalogItem seriesItem, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetSeasonsAsync(seriesItem, ct), ct);

    public Task<IReadOnlyList<SeriesEpisode>> GetEpisodesAsync(
        SeriesSeason season, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetEpisodesAsync(season, ct), ct);

    public Task<IReadOnlyList<EpgProgram>> GetShortEpgAsync(
        string channelId, int size = 10, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetShortEpgAsync(channelId, size, ct), ct);

    /// <summary>
    /// Toplu EPG (`get_epg_info`, 7 günlük pencere) — oturum başına bir kez çekilir ve
    /// kanal değişimlerinde bellekten servis edilir (IPTVnator davranışı).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<EpgProgram>>> GetBulkEpgAsync(
        CancellationToken ct = default)
    {
        if (_bulkEpgCache is not null)
            return _bulkEpgCache;

        await _bulkEpgGate.WaitAsync(ct);
        try
        {
            return _bulkEpgCache ??= await WithAuthRetryAsync(
                () => _client.GetBulkEpgAsync(periodHours: 168, ct), ct);
        }
        finally
        {
            _bulkEpgGate.Release();
        }
    }

    /// <summary>
    /// Kanal rehberi: toplu kaynaktan; "şu an oynayan" program yoksa (liste boş veya
    /// yalnız gelecek programları) kısa EPG ile birleştirilir (toplu kayıt çakışmada kazanır).
    /// Zaman damgası olmayan programlarda toplu veri kullanılabilir sayılır.
    /// </summary>
    public async Task<IReadOnlyList<EpgProgram>> GetChannelEpgAsync(
        string channelId, CancellationToken ct = default)
    {
        var bulk = await GetBulkEpgAsync(ct);
        var programs = bulk.TryGetValue(channelId, out var list) ? list : [];

        var now = DateTimeOffset.UtcNow;
        var hasCurrent = programs.Count > 0 &&
                         (programs.Any(p => p.IsAiringAt(now)) || programs.Any(p => p.StartTimestamp == 0));
        if (hasCurrent)
            return programs;

        var shortEpg = await GetShortEpgAsync(channelId, size: 10, ct);
        if (shortEpg.Count == 0)
            return programs;

        var merged = new Dictionary<string, EpgProgram>(StringComparer.Ordinal);
        foreach (var program in shortEpg)
            merged[$"{program.StartTimestamp}|{program.StartText}|{program.Title}"] = program;
        foreach (var program in programs)
            merged[$"{program.StartTimestamp}|{program.StartText}|{program.Title}"] = program;

        return merged.Values
            .OrderBy(p => p.StartTimestamp)
            .ThenBy(p => p.StartText, StringComparer.Ordinal)
            .ToList();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (StopWatchdog())
        {
            _authGate.Dispose();
            _bulkEpgGate.Dispose();
        }
    }
}
