using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using StalkerPlayer.Core;

namespace StalkerPlayer.Storage;

public sealed class PortalProfile : INotifyPropertyChanged
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required PortalConfig Config { get; set; }

    private PortalHealth _health = PortalHealth.Unknown;

    /// <summary>Çalışma zamanı sağlık durumu (IPTVnator'daki yeşil/kırmızı nokta).</summary>
    public PortalHealth Health
    {
        get => _health;
        set
        {
            if (_health == value)
                return;
            _health = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Health)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOffline)));
        }
    }

    public bool IsOffline => Health == PortalHealth.Offline;

    public string DisplayLabel => $"{Name} ({Config.MacAddress})";

    public override string ToString() => DisplayLabel;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record PortalStoreSnapshot(IReadOnlyList<PortalProfile> Portals, string? ActivePortalId);

/// <summary>
/// Portal listesi kalıcılığı — taşınabilir tek veritabanı (%AppData%\StalkerPlayer\stalkerplayer.db,
/// WatchStore ile aynı dosya; `portals` + `portal_meta` tabloları).
///
/// Tarihçe/gerekçe: liste önceden DPAPI (CurrentUser) şifreli ayrı bir `portals.dat` dosyasında
/// duruyordu; o şifreleme başka Windows kullanıcısında/makinede çözülemediği için liste
/// taşınamıyordu. Kullanıcı tercihiyle (IPTVnator modeli) tek DB'ye geçildi: dosyayı kopyalamak
/// listeyi + favorileri + resume'u + senkron kataloğu birlikte taşır.
///
/// ÖNEMLİ ÖDÜN: kimlik bilgileri (portal URL, MAC, kullanıcı adı/şifre, seri no) artık bu
/// SQLite dosyasında DÜZ durur — dosyayı kopyalayan kişi kimlikleri de kopyalamış olur.
/// (PIN özeti PBKDF2 ile hash'li kalmaya devam eder.) Eski `portals.dat`/`portal.dat`
/// dosyaları ilk açılışta bir kez içe aktarılır ve `.migrated` olarak yeniden adlandırılır.
/// </summary>
public static class PortalConfigStore
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StalkerPlayer");

    /// <summary>Liste + bağlı verilerin birlikte yaşadığı taşınabilir veritabanı.</summary>
    public static string DefaultDbPath => Path.Combine(DirectoryPath, "stalkerplayer.db");

    private static SqliteConnection OpenDb(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA busy_timeout=5000;
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS portals (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                portal_url TEXT NOT NULL,
                mac_address TEXT NOT NULL,
                username TEXT,
                password TEXT,
                serial_number TEXT,
                time_zone TEXT NOT NULL,
                mode TEXT NOT NULL,
                endpoint TEXT NOT NULL,
                position INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS portal_meta (
                key TEXT PRIMARY KEY,
                value TEXT
            );
            """;
        command.ExecuteNonQuery();
        return connection;
    }

    public static string DefaultNameFor(PortalConfig config)
    {
        var host = config.EndpointUri.Host;
        return string.IsNullOrWhiteSpace(host) ? "Stalker Portal" : host;
    }

    public static void SaveAll(
        IEnumerable<PortalProfile> portals, string? activePortalId, string? filePath = null)
    {
        var path = filePath ?? DefaultDbPath;
        var list = portals.ToList();

        using var connection = OpenDb(path);
        using var tx = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM portals";
            delete.ExecuteNonQuery();
        }

        var now = DateTime.UtcNow.ToString("O");
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO portals (id, name, portal_url, mac_address, username, password,
                    serial_number, time_zone, mode, endpoint, position, updated_at)
                VALUES ($id, $name, $url, $mac, $user, $pass, $serial, $tz, $mode, $endpoint, $pos, $now)
                """;
            insert.Parameters.AddWithValue("$now", now);
            var parameters = new Dictionary<string, SqliteParameter>();
            foreach (var name in new[] { "id", "name", "url", "mac", "user", "pass", "serial", "tz", "mode", "endpoint", "pos" })
            {
                var parameter = insert.CreateParameter();
                parameter.ParameterName = "$" + name;
                parameters[name] = parameter;
                insert.Parameters.Add(parameter);
            }

            for (var i = 0; i < list.Count; i++)
            {
                var config = list[i].Config;
                parameters["id"].Value = list[i].Id;
                parameters["name"].Value = list[i].Name;
                parameters["url"].Value = config.PortalUrl;
                parameters["mac"].Value = config.MacAddress;
                parameters["user"].Value = (object?)config.Username ?? DBNull.Value;
                parameters["pass"].Value = (object?)config.Password ?? DBNull.Value;
                parameters["serial"].Value = (object?)config.SerialNumber ?? DBNull.Value;
                parameters["tz"].Value = config.TimeZone;
                parameters["mode"].Value = config.Mode.ToString();
                parameters["endpoint"].Value = config.EndpointUri.ToString();
                parameters["pos"].Value = i;
                insert.ExecuteNonQuery();
            }
        }

        using (var meta = connection.CreateCommand())
        {
            meta.Transaction = tx;
            meta.CommandText = activePortalId is null
                ? "DELETE FROM portal_meta WHERE key='active_portal_id'"
                : """
                    INSERT INTO portal_meta (key, value) VALUES ('active_portal_id', $v)
                    ON CONFLICT (key) DO UPDATE SET value=excluded.value
                    """;
            if (activePortalId is not null)
                meta.Parameters.AddWithValue("$v", activePortalId);
            meta.ExecuteNonQuery();
        }

        tx.Commit();

        // Taşınabilirlik: ana .db dosyasını tek başına kopyalamak yeterli olsun diye
        // WAL içeriğini ana dosyaya geri yaz (uygulama kapalıyken zaten checkpoint olur).
        try
        {
            using var checkpoint = connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            checkpoint.ExecuteNonQuery();
        }
        catch
        {
            // Checkpoint başarısızsa da kayıt geçerli; kapanışta birleşir.
        }
    }

    public static PortalStoreSnapshot LoadAll(string? filePath = null)
    {
        var path = filePath ?? DefaultDbPath;
        var snapshot = LoadFromDb(path);

        // İlk açılış göçü: DB'de liste yoksa eski DPAPI dosyalarından bir kez içe aktar.
        // Önce uygulama verisi klasörü, bulunamazsa exe klasörü (.dat oraya kopyalanmışsa).
        if (snapshot.Portals.Count == 0 && filePath is null)
        {
            try
            {
                var imported = ImportLegacyDatFiles(DefaultDbPath, DirectoryPath);
                if (!imported &&
                    !string.Equals(AppContext.BaseDirectory.TrimEnd('\\'), DirectoryPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    imported = ImportLegacyDatFiles(DefaultDbPath, AppContext.BaseDirectory);
                }
                if (imported)
                    snapshot = LoadFromDb(DefaultDbPath);
            }
            catch
            {
                // Göç hatası açılışı kilitlemesin (ayrıntı migration.log'da).
            }
        }

        return snapshot;
    }

    private static PortalStoreSnapshot LoadFromDb(string path)
    {
        try
        {
            using var connection = OpenDb(path);
            var profiles = new List<PortalProfile>();

            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT id, name, portal_url, mac_address, username, password,
                           serial_number, time_zone, mode, endpoint
                    FROM portals ORDER BY position
                    """;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    try
                    {
                        var mode = Enum.TryParse<PortalMode>(reader.GetString(8), ignoreCase: true, out var parsed)
                            ? parsed
                            : PortalMode.Unknown;
                        var endpointText = reader.GetString(9);
                        var portalUrl = reader.GetString(2);
                        var mac = reader.GetString(3);

                        PortalConfig cfg;
                        if (Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint))
                        {
                            cfg = PortalConfig.CreateWithEndpoint(
                                endpoint, portalUrl, mac,
                                reader.IsDBNull(4) ? null : reader.GetString(4),
                                reader.IsDBNull(5) ? null : reader.GetString(5),
                                reader.IsDBNull(6) ? null : reader.GetString(6),
                                reader.GetString(7), mode);
                        }
                        else
                        {
                            cfg = PortalConfig.Create(
                                portalUrl, mac,
                                reader.IsDBNull(4) ? null : reader.GetString(4),
                                reader.IsDBNull(5) ? null : reader.GetString(5),
                                reader.IsDBNull(6) ? null : reader.GetString(6),
                                reader.GetString(7));
                        }

                        profiles.Add(new PortalProfile
                        {
                            Id = string.IsNullOrWhiteSpace(reader.GetString(0))
                                ? Guid.NewGuid().ToString("N")
                                : reader.GetString(0),
                            Name = string.IsNullOrWhiteSpace(reader.GetString(1))
                                ? DefaultNameFor(cfg)
                                : reader.GetString(1).Trim(),
                            Config = cfg,
                        });
                    }
                    catch
                    {
                        // Bozuk tekil kayıt diğer listeleri engellemesin.
                    }
                }
            }

            string? activeId = null;
            using (var meta = connection.CreateCommand())
            {
                meta.CommandText = "SELECT value FROM portal_meta WHERE key='active_portal_id'";
                activeId = meta.ExecuteScalar() as string;
            }

            return new PortalStoreSnapshot(profiles, activeId);
        }
        catch
        {
            // Bozuk veritabanı uygulamayı kilitlemesin.
            return new PortalStoreSnapshot([], null);
        }
    }

    // ---- Eski DPAPI dosyalarından tek seferlik göç --------------------------------

    private sealed record LegacyStoredPortal(
        string? Id,
        string? Name,
        string PortalUrl,
        string MacAddress,
        string? Username,
        string? Password,
        string? SerialNumber,
        string? TimeZone,
        string? Mode = null,
        string? Endpoint = null);

    private sealed record LegacyCollection(List<LegacyStoredPortal>? Portals, string? ActivePortalId);

    /// <summary>
    /// Eski `portals.dat` (çoklu) veya `portal.dat` (tekil) DPAPI dosyasını okur;
    /// veritabanı boşsa listeyi SQLite'a içe aktarır ve kaynak dosyayı `.migrated`
    /// adıyla bırakır (tekrar içe aktarılıp silinen listeleri diriltmesin diye).
    /// </summary>
    /// <summary>
    /// Göç tanılama günlüğü (sır içermez: yalnız sayaçlar/dosya adları).
    /// Diğer bilgisayarda "liste boş" durumunda sorunun yerini göstermek için.
    /// </summary>
    private static void AppendMigrationLog(string dbPath, string message)
    {
        try
        {
            var dir = Path.GetDirectoryName(dbPath);
            if (string.IsNullOrEmpty(dir))
                return;
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "migration.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // Günlük yazılamazsa göç yine de sürsün.
        }
    }

    public static bool ImportLegacyDatFiles(string dbPath, string legacyDir)
    {
        var legacy = TryReadLegacyProfiles(legacyDir, out var migrationNote);
        AppendMigrationLog(dbPath, migrationNote);
        if (legacy is null || legacy.Value.Profiles.Count == 0)
            return false;
        if (LoadFromDb(dbPath).Portals.Count > 0)
        {
            AppendMigrationLog(dbPath, "import skipped: db already has portals");
            return false;
        }

        SaveAll(legacy.Value.Profiles, legacy.Value.ActiveId, dbPath);
        AppendMigrationLog(dbPath, $"imported={legacy.Value.Profiles.Count}");
        foreach (var file in new[] { "portals.dat", "portal.dat" })
        {
            try
            {
                var source = Path.Combine(legacyDir, file);
                if (File.Exists(source))
                    File.Move(source, source + ".migrated", overwrite: true);
            }
            catch
            {
                // Taşıma (yeniden adlandırma) başarısızsa içe aktarım yine de geçerli;
                // sonraki açılışta DB dolu olduğu için tekrar içe aktarılmaz.
            }
        }
        return true;
    }

    private static (List<PortalProfile> Profiles, string? ActiveId)? TryReadLegacyProfiles(
        string legacyDir, out string note)
    {
        note = $"checked {legacyDir}";
        try
        {
            var multiPath = Path.Combine(legacyDir, "portals.dat");
            if (File.Exists(multiPath))
            {
                note = $"found portals.dat ({new FileInfo(multiPath).Length} bytes) in {legacyDir}";
                var json = ProtectedData.Unprotect(
                    File.ReadAllBytes(multiPath), null, DataProtectionScope.CurrentUser);
                note += "; dpapi decrypt OK";
                var stored = JsonSerializer.Deserialize<LegacyCollection>(
                    Encoding.UTF8.GetString(json),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (stored?.Portals is not null)
                {
                    var profiles = MapLegacy(stored.Portals);
                    note += $"; parsed={stored.Portals.Count}, usable={profiles.Count}";
                    return (profiles, stored.ActivePortalId);
                }
                note += "; deserialize returned no portals";
                return null;
            }

            var singlePath = Path.Combine(legacyDir, "portal.dat");
            if (File.Exists(singlePath))
            {
                note = $"found portal.dat in {legacyDir}";
                var json = ProtectedData.Unprotect(
                    File.ReadAllBytes(singlePath), null, DataProtectionScope.CurrentUser);
                note += "; dpapi decrypt OK";
                var stored = JsonSerializer.Deserialize<LegacyStoredPortal>(
                    Encoding.UTF8.GetString(json),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (stored is not null)
                {
                    var profiles = MapLegacy([stored]);
                    note += $"; usable={profiles.Count}";
                    return (profiles, profiles.FirstOrDefault()?.Id);
                }
                note += "; deserialize returned null";
                return null;
            }

            note = $"no legacy .dat file in {legacyDir}";
        }
        catch (Exception ex)
        {
            note += $"; FAILED {ex.GetType().Name}: {ex.Message}";
            // Bozuk/başka kullanıcıya ait eski dosya açılışı kilitlemesin.
        }
        return null;
    }

    private static List<PortalProfile> MapLegacy(IEnumerable<LegacyStoredPortal> storedPortals)
    {
        var profiles = new List<PortalProfile>();
        foreach (var s in storedPortals)
        {
            try
            {
                var mode = Enum.TryParse<PortalMode>(s.Mode, ignoreCase: true, out var m)
                    ? m
                    : PortalMode.Unknown;
                var timeZone = string.IsNullOrWhiteSpace(s.TimeZone) ? "Europe/Istanbul" : s.TimeZone;
                var cfg = s.Endpoint is not null &&
                          Uri.TryCreate(s.Endpoint, UriKind.Absolute, out var endpoint)
                    ? PortalConfig.CreateWithEndpoint(
                        endpoint, s.PortalUrl, s.MacAddress, s.Username, s.Password,
                        s.SerialNumber, timeZone, mode)
                    : PortalConfig.Create(
                        s.PortalUrl, s.MacAddress, s.Username, s.Password, s.SerialNumber, timeZone);
                profiles.Add(new PortalProfile
                {
                    Id = string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N") : s.Id,
                    Name = string.IsNullOrWhiteSpace(s.Name) ? DefaultNameFor(cfg) : s.Name.Trim(),
                    Config = cfg,
                });
            }
            catch
            {
                // Bozuk tekil kayıt diğer listeleri engellemesin.
            }
        }
        return profiles;
    }
}
