using StalkerPlayer.Core;

namespace StalkerPlayer.Stalker;

/// <summary>
/// Oturum yöneticisi: kimlik doğrulamasını tek seferlik yapar, token geçersizleşirse
/// (HTTP 200 + auth-failure metni dahil) bir kez re-handshake yapıp isteği tekrarlar.
/// UI ve test harness bunun üzerinden konuşur.
/// </summary>
public sealed class StalkerSession : IDisposable
{
    private readonly StalkerClient _client;
    private readonly SemaphoreSlim _authGate = new(1, 1);

    public StalkerSession(StalkerClient client) => _client = client;

    public StalkerClient Client => _client;
    public PortalConfig Config => _client.Config;

    public async Task EnsureAuthenticatedAsync(CancellationToken ct = default)
    {
        if (_client.IsAuthenticated)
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
    }

    /// <summary>Auth hatasında bir kez yeniden doğrulayıp işlemi tekrarlar.</summary>
    private async Task<T> WithAuthRetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await EnsureAuthenticatedAsync(ct);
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
        StalkerContentType type, string? categoryId, int page, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetOrderedListPageAsync(type, categoryId, page, ct), ct);

    public Task<IReadOnlyList<CatalogItem>> GetAllItemsAsync(
        StalkerContentType type, string? categoryId, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetAllItemsAsync(type, categoryId, ct), ct);

    public Task<PlaybackLink> CreateLinkAsync(
        StalkerContentType type, string cmd, string? seriesId = null, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.CreateLinkAsync(type, cmd, seriesId, ct), ct);

    public Task<IReadOnlyList<SeriesSeason>> GetSeasonsAsync(
        CatalogItem seriesItem, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetSeasonsAsync(seriesItem, ct), ct);

    public Task<IReadOnlyList<SeriesEpisode>> GetEpisodesAsync(
        SeriesSeason season, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetEpisodesAsync(season, ct), ct);

    public Task<IReadOnlyList<(string Time, string Name)>> GetShortEpgAsync(
        string channelId, CancellationToken ct = default) =>
        WithAuthRetryAsync(() => _client.GetShortEpgAsync(channelId, ct), ct);

    public void Dispose() => _authGate.Dispose();
}
