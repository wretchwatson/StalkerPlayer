using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using StalkerPlayer.Core;

namespace StalkerPlayer.Storage;

/// <summary>
/// SQLite kalıcılığı (portal listesiyle AYNI taşınabilir dosyada): favoriler, kaldığın
/// yerden devam (resume) kayıtları, katalog önbelleği/senkron durumu, ebeveyn kilitleri.
/// Dosya %AppData%\StalkerPlayer\stalkerplayer.db — kopyalamak her şeyi taşır;
/// portal anahtarı endpoint+MAC'in hash'idir (düz MAC bu tablolara yazılmaz).
/// </summary>
public sealed class WatchStore
{
    private readonly string _dbPath;

    public WatchStore(string? dbPath = null)
    {
        _dbPath = dbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "StalkerPlayer", "stalkerplayer.db");
        EnsureSchema();
    }

    /// <summary>Portal başına anahtar: endpoint + MAC'in SHA-256 özeti.</summary>
    public static string PortalKeyFor(PortalConfig config)
    {
        var raw = Encoding.UTF8.GetBytes(config.EndpointUri + "|" + config.MacAddress);
        return Convert.ToHexString(SHA256.HashData(raw))[..32].ToLowerInvariant();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void EnsureSchema()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS favorites (
                portal_key TEXT NOT NULL,
                content_type TEXT NOT NULL,
                item_id TEXT NOT NULL,
                name TEXT NOT NULL,
                cmd TEXT NOT NULL,
                image_url TEXT NOT NULL DEFAULT '',
                year TEXT NOT NULL DEFAULT '',
                rating TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                PRIMARY KEY (portal_key, content_type, item_id)
            );
            CREATE TABLE IF NOT EXISTS resume (
                portal_key TEXT NOT NULL,
                content_type TEXT NOT NULL,
                item_key TEXT NOT NULL,
                title TEXT NOT NULL,
                position_sec REAL NOT NULL,
                duration_sec REAL NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (portal_key, content_type, item_key)
            );
            CREATE TABLE IF NOT EXISTS catalog_cache (
                portal_key TEXT NOT NULL,
                content_type TEXT NOT NULL,
                item_id TEXT NOT NULL,
                name TEXT NOT NULL,
                cmd TEXT NOT NULL DEFAULT '',
                image_url TEXT NOT NULL DEFAULT '',
                year TEXT NOT NULL DEFAULT '',
                rating TEXT NOT NULL DEFAULT '',
                number TEXT NOT NULL DEFAULT '',
                category_id TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL,
                PRIMARY KEY (portal_key, content_type, item_id)
            );
            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS parental_locks (
                portal_key TEXT NOT NULL,
                content_type TEXT NOT NULL,
                category_id TEXT NOT NULL,
                PRIMARY KEY (portal_key, content_type, category_id)
            );
            CREATE TABLE IF NOT EXISTS catalog_sync (
                portal_key TEXT NOT NULL,
                content_type TEXT NOT NULL,
                next_page INTEGER NOT NULL DEFAULT 1,
                total_items INTEGER NOT NULL DEFAULT 0,
                completed_at TEXT,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (portal_key, content_type)
            );
            """;
        command.ExecuteNonQuery();

        // Eski veritabanları: favorites.category_id yoksa ekle (kilit filtresi için).
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA table_info(favorites)";
        var hasCategory = false;
        using (var reader = pragma.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader.GetString(1) == "category_id")
                    hasCategory = true;
            }
        }
        if (!hasCategory)
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE favorites ADD COLUMN category_id TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
    }

    // ---- Favoriler -----------------------------------------------------------

    public bool IsFavorite(string portalKey, StalkerContentType type, string itemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM favorites WHERE portal_key=$k AND content_type=$t AND item_id=$id";
        command.Parameters.AddWithValue("$k", portalKey);
        command.Parameters.AddWithValue("$t", type.ToProtocol());
        command.Parameters.AddWithValue("$id", itemId);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    /// <summary>Favoriyi ekler/çıkarır; yeni durumu döner (true = favoride).</summary>
    public bool ToggleFavorite(string portalKey, StalkerContentType type, CatalogItem item)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();

        using var check = connection.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT COUNT(1) FROM favorites WHERE portal_key=$k AND content_type=$t AND item_id=$id";
        check.Parameters.AddWithValue("$k", portalKey);
        check.Parameters.AddWithValue("$t", type.ToProtocol());
        check.Parameters.AddWithValue("$id", item.Id);
        var exists = Convert.ToInt64(check.ExecuteScalar()) > 0;

        if (exists)
        {
            using var del = connection.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM favorites WHERE portal_key=$k AND content_type=$t AND item_id=$id";
            del.Parameters.AddWithValue("$k", portalKey);
            del.Parameters.AddWithValue("$t", type.ToProtocol());
            del.Parameters.AddWithValue("$id", item.Id);
            del.ExecuteNonQuery();
            tx.Commit();
            return false;
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO favorites (portal_key, content_type, item_id, name, cmd, image_url, year, rating, category_id, created_at)
            VALUES ($k, $t, $id, $name, $cmd, $img, $year, $rating, $cat, $now)
            """;
        insert.Parameters.AddWithValue("$k", portalKey);
        insert.Parameters.AddWithValue("$t", type.ToProtocol());
        insert.Parameters.AddWithValue("$id", item.Id);
        insert.Parameters.AddWithValue("$name", item.Name);
        insert.Parameters.AddWithValue("$cmd", item.Cmd);
        insert.Parameters.AddWithValue("$img", item.ImageUrl);
        insert.Parameters.AddWithValue("$year", item.Year);
        insert.Parameters.AddWithValue("$rating", item.Rating);
        insert.Parameters.AddWithValue("$cat", item.CategoryId);
        insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        insert.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public IReadOnlyList<CatalogItem> GetFavorites(string portalKey)
    {
        var result = new List<CatalogItem>();
        using var connection = Open();
        connection.CreateFunction<string?, string>("ulower", NormalizeForSearch);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT content_type, item_id, name, cmd, image_url, year, rating, category_id
            FROM favorites WHERE portal_key=$k ORDER BY created_at DESC
            """;
        command.Parameters.AddWithValue("$k", portalKey);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new CatalogItem
            {
                ContentType = ParseType(reader.GetString(0)),
                Id = reader.GetString(1),
                Name = reader.GetString(2),
                Cmd = reader.GetString(3),
                ImageUrl = reader.GetString(4),
                Year = reader.GetString(5),
                Rating = reader.GetString(6),
                CategoryId = reader.GetString(7),
            });
        }
        return result;
    }

    // ---- Resume (kaldığın yerden devam) ----------------------------------------

    public void UpsertResume(string portalKey, StalkerContentType type, string itemKey,
        string title, double positionSec, double durationSec)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO resume (portal_key, content_type, item_key, title, position_sec, duration_sec, updated_at)
            VALUES ($k, $t, $key, $title, $pos, $dur, $now)
            ON CONFLICT (portal_key, content_type, item_key) DO UPDATE SET
                title=excluded.title, position_sec=excluded.position_sec,
                duration_sec=excluded.duration_sec, updated_at=excluded.updated_at
            """;
        command.Parameters.AddWithValue("$k", portalKey);
        command.Parameters.AddWithValue("$t", type.ToProtocol());
        command.Parameters.AddWithValue("$key", itemKey);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$pos", positionSec);
        command.Parameters.AddWithValue("$dur", durationSec);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    /// <returns>(pozisyon sn, süre sn) veya kayıt yoksa null.</returns>
    public (double Position, double Duration)? GetResume(string portalKey, StalkerContentType type, string itemKey)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT position_sec, duration_sec FROM resume
            WHERE portal_key=$k AND content_type=$t AND item_key=$key
            """;
        command.Parameters.AddWithValue("$k", portalKey);
        command.Parameters.AddWithValue("$t", type.ToProtocol());
        command.Parameters.AddWithValue("$key", itemKey);

        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetDouble(0), reader.GetDouble(1)) : null;
    }

    // ---- Katalog önbelleği (görüntülenen öğeler) --------------------------------

    public void UpsertCatalogItems(string portalKey, StalkerContentType type, IEnumerable<CatalogItem> items)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        UpsertCatalogItemsTx(connection, tx, portalKey, type, items);
        tx.Commit();
    }

    private static void UpsertCatalogItemsTx(
        SqliteConnection connection, SqliteTransaction tx, string portalKey,
        StalkerContentType type, IEnumerable<CatalogItem> items)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO catalog_cache (portal_key, content_type, item_id, name, cmd, image_url, year, rating, number, category_id, updated_at)
            VALUES ($k, $t, $id, $name, $cmd, $img, $year, $rating, $num, $cat, $now)
            ON CONFLICT (portal_key, content_type, item_id) DO UPDATE SET
                name=excluded.name, cmd=excluded.cmd, image_url=excluded.image_url,
                year=excluded.year, rating=excluded.rating, number=excluded.number,
                category_id=excluded.category_id, updated_at=excluded.updated_at
            """;
        var now = DateTime.UtcNow.ToString("O");
        command.Parameters.AddWithValue("$k", portalKey);
        command.Parameters.AddWithValue("$t", type.ToProtocol());
        command.Parameters.AddWithValue("$now", now);
        var idParam = command.CreateParameter(); idParam.ParameterName = "$id"; command.Parameters.Add(idParam);
        var nameParam = command.CreateParameter(); nameParam.ParameterName = "$name"; command.Parameters.Add(nameParam);
        var cmdParam = command.CreateParameter(); cmdParam.ParameterName = "$cmd"; command.Parameters.Add(cmdParam);
        var imgParam = command.CreateParameter(); imgParam.ParameterName = "$img"; command.Parameters.Add(imgParam);
        var yearParam = command.CreateParameter(); yearParam.ParameterName = "$year"; command.Parameters.Add(yearParam);
        var ratingParam = command.CreateParameter(); ratingParam.ParameterName = "$rating"; command.Parameters.Add(ratingParam);
        var numParam = command.CreateParameter(); numParam.ParameterName = "$num"; command.Parameters.Add(numParam);
        var catParam = command.CreateParameter(); catParam.ParameterName = "$cat"; command.Parameters.Add(catParam);

        foreach (var item in items)
        {
            idParam.Value = item.Id;
            nameParam.Value = item.Name;
            cmdParam.Value = item.Cmd;
            imgParam.Value = item.ImageUrl;
            yearParam.Value = item.Year;
            ratingParam.Value = item.Rating;
            numParam.Value = item.Number;
            catParam.Value = item.CategoryId;
            command.ExecuteNonQuery();
        }
    }

    // ---- Uygulama ayarları (app_settings) --------------------------------------

    public string? GetSetting(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM app_settings WHERE key=$k";
        command.Parameters.AddWithValue("$k", key);
        return command.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string? value)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        if (value is null)
        {
            command.CommandText = "DELETE FROM app_settings WHERE key=$k";
        }
        else
        {
            command.CommandText = """
                INSERT INTO app_settings (key, value) VALUES ($k, $v)
                ON CONFLICT (key) DO UPDATE SET value=excluded.value
                """;
            command.Parameters.AddWithValue("$v", value);
        }
        command.Parameters.AddWithValue("$k", key);
        command.ExecuteNonQuery();
    }

    public bool GetBoolSetting(string key, bool defaultValue) =>
        GetSetting(key) is { } v ? v == "1" : defaultValue;

    public void SetBoolSetting(string key, bool value) => SetSetting(key, value ? "1" : "0");

    // ---- Ebeveyn kilidi --------------------------------------------------------

    private const string ParentalEnabledKey = "parental_enabled";
    private const string ParentalPinHashKey = "parental_pin_hash";

    public bool IsParentalLockEnabled => GetBoolSetting(ParentalEnabledKey, false);

    public void SetParentalLockEnabled(bool enabled) => SetBoolSetting(ParentalEnabledKey, enabled);

    public string? GetPinHash() => GetSetting(ParentalPinHashKey);

    public void SetPinHash(string? hash) => SetSetting(ParentalPinHashKey, hash);

    /// <returns>Girilen PIN kayıtlı özetle eşleşiyor mu? Özet yoksa false.</returns>
    public bool VerifyPin(string pin)
    {
        var hash = GetPinHash();
        return hash is not null && ParentalPin.Verify(pin, hash);
    }

    public void SetCategoryLocked(string portalKey, StalkerContentType type, string categoryId, bool locked)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = locked
            ? "INSERT OR IGNORE INTO parental_locks (portal_key, content_type, category_id) VALUES ($k, $t, $c)"
            : "DELETE FROM parental_locks WHERE portal_key=$k AND content_type=$t AND category_id=$c";
        command.Parameters.AddWithValue("$k", portalKey);
        command.Parameters.AddWithValue("$t", type.ToProtocol());
        command.Parameters.AddWithValue("$c", categoryId);
        command.ExecuteNonQuery();
    }

    public IReadOnlySet<(StalkerContentType Type, string CategoryId)> GetLockedCategories(string portalKey)
    {
        var result = new HashSet<(StalkerContentType, string)>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT content_type, category_id FROM parental_locks WHERE portal_key=$k";
        command.Parameters.AddWithValue("$k", portalKey);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add((ParseType(reader.GetString(0)), reader.GetString(1)));
        return result;
    }

    // ---- Katalog senkron durumu + yerel arama -----------------------------------

    /// <returns>(sonraki sayfa, toplam, tamamlandı mı) veya durum yoksa null.</returns>
    public (int NextPage, int TotalItems, bool Completed)? GetCatalogSyncState(
        string portalKey, StalkerContentType type)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT next_page, total_items, completed_at FROM catalog_sync
            WHERE portal_key=$k AND content_type=$t
            """;
        command.Parameters.AddWithValue("$k", portalKey);
        command.Parameters.AddWithValue("$t", type.ToProtocol());
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (reader.GetInt32(0), reader.GetInt32(1), !reader.IsDBNull(2))
            : null;
    }

    /// <summary>Sayfa öğeleri + senkron konumu tek transaction'da yazar (yarı sayfa kalmaz).</summary>
    public void SaveCatalogPage(
        string portalKey, StalkerContentType type, IReadOnlyList<CatalogItem> items,
        int nextPage, int totalItems, bool completed)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        UpsertCatalogItemsTx(connection, tx, portalKey, type, items);

        using var state = connection.CreateCommand();
        state.Transaction = tx;
        state.CommandText = """
            INSERT INTO catalog_sync (portal_key, content_type, next_page, total_items, completed_at, updated_at)
            VALUES ($k, $t, $next, $total, $completed, $now)
            ON CONFLICT (portal_key, content_type) DO UPDATE SET
                next_page=excluded.next_page, total_items=excluded.total_items,
                completed_at=excluded.completed_at, updated_at=excluded.updated_at
            """;
        var now = DateTime.UtcNow.ToString("O");
        state.Parameters.AddWithValue("$k", portalKey);
        state.Parameters.AddWithValue("$t", type.ToProtocol());
        state.Parameters.AddWithValue("$next", nextPage);
        state.Parameters.AddWithValue("$total", totalItems);
        state.Parameters.AddWithValue("$completed", completed ? now : (object)DBNull.Value);
        state.Parameters.AddWithValue("$now", now);
        state.ExecuteNonQuery();
        tx.Commit();
    }

    public int CatalogCount(string portalKey, StalkerContentType type)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM catalog_cache WHERE portal_key=$k AND content_type=$t";
        command.Parameters.AddWithValue("$k", portalKey);
        command.Parameters.AddWithValue("$t", type.ToProtocol());
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>
    /// Yerel katalog araması: terimin her sözcüğü adda (büyük/küçük duyarsız) geçmeli;
    /// noktalama sözcük ayırıcıdır. `excludeLocked` ise kilitli kategori satırları SQL'de elenir.
    /// </summary>
    public IReadOnlyList<CatalogItem> SearchCatalog(
        string portalKey, StalkerContentType? type, string term, string? categoryId,
        bool excludeLocked, int limit = 500)
    {
        var words = term.Split(
                new[] { ' ', '\t', '.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}', '\'', '"', '-', '_', '/' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeForSearch)
            .Where(w => w.Length > 0)
            .Distinct()
            .ToList();
        if (words.Count == 0)
            return [];

        var sql = new System.Text.StringBuilder("""
            SELECT content_type, item_id, name, cmd, image_url, year, rating, number, category_id
            FROM catalog_cache WHERE portal_key=$k
            """);
        if (type is not null)
            sql.Append(" AND content_type=$t");
        if (!string.IsNullOrEmpty(categoryId))
            sql.Append(" AND category_id=$cat");
        for (var i = 0; i < words.Count; i++)
            sql.Append($" AND instr(ulower(name), $w{i}) > 0");
        if (excludeLocked)
        {
            sql.Append("""
                 AND NOT EXISTS (
                     SELECT 1 FROM parental_locks pl
                     WHERE pl.portal_key = catalog_cache.portal_key
                       AND pl.content_type = catalog_cache.content_type
                       AND pl.category_id = catalog_cache.category_id)
                """);
        }
        sql.Append(" ORDER BY name LIMIT $limit");
        var sqlText = sql.ToString();

        var result = new List<CatalogItem>();
        using var connection = Open();
        connection.CreateFunction<string?, string>("ulower", NormalizeForSearch);
        using var command = connection.CreateCommand();
        command.CommandText = sqlText;
        command.Parameters.AddWithValue("$k", portalKey);
        if (type is not null)
            command.Parameters.AddWithValue("$t", type.Value.ToProtocol());
        if (!string.IsNullOrEmpty(categoryId))
            command.Parameters.AddWithValue("$cat", categoryId);
        for (var i = 0; i < words.Count; i++)
            command.Parameters.AddWithValue($"$w{i}", words[i]);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new CatalogItem
            {
                ContentType = ParseType(reader.GetString(0)),
                Id = reader.GetString(1),
                Name = reader.GetString(2),
                Cmd = reader.GetString(3),
                ImageUrl = reader.GetString(4),
                Year = reader.GetString(5),
                Rating = reader.GetString(6),
                Number = reader.GetString(7),
                CategoryId = reader.GetString(8),
            });
        }
        return result;
    }

    /// <summary>
    /// Portal anahtarını taşır: keşif endpoint'i değiştirirse (örn. portal.php →
    /// server/load.php) yeni anahtar kullanıldığından eski anahtardaki favori/resume/
    /// katalog/kilit/senkron satırları yeni anahtara kopyalanır (çakışmada mevcut kazanır),
    /// sonra eski satırlar silinir. Böylece veri yetim kalmaz.
    /// </summary>
    public void RemapPortalKey(string oldKey, string newKey)
    {
        if (string.IsNullOrEmpty(oldKey) || string.IsNullOrEmpty(newKey) ||
            string.Equals(oldKey, newKey, StringComparison.Ordinal))
            return;

        using var connection = Open();
        using var tx = connection.BeginTransaction();

        void RemapTable(string columns, string table)
        {
            // portal_key ilk kolondur: INSERT listesi tam, SELECT ilk kolonu $new parametresidir.
            var rest = string.Join(",", columns.Split(',').Select(c => c.Trim()).Skip(1));
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = $"INSERT OR IGNORE INTO {table} ({columns}) SELECT $new, {rest} FROM {table} WHERE portal_key=$old";
                insert.Parameters.AddWithValue("$old", oldKey);
                insert.Parameters.AddWithValue("$new", newKey);
                insert.ExecuteNonQuery();
            }

            using var delete = connection.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = $"DELETE FROM {table} WHERE portal_key=$old";
            delete.Parameters.AddWithValue("$old", oldKey);
            delete.ExecuteNonQuery();
        }

        RemapTable("portal_key, content_type, item_id, name, cmd, image_url, year, rating, category_id, created_at", "favorites");
        RemapTable("portal_key, content_type, item_key, title, position_sec, duration_sec, updated_at", "resume");
        RemapTable("portal_key, content_type, item_id, name, cmd, image_url, year, rating, number, category_id, updated_at", "catalog_cache");
        RemapTable("portal_key, content_type, next_page, total_items, completed_at, updated_at", "catalog_sync");
        RemapTable("portal_key, content_type, category_id", "parental_locks");

        tx.Commit();
    }

    /// <summary>Unicode + Türkçe uyumlu arama normalleştirmesi (SQLite lower() yalnız ASCII'dir).</summary>
    private static string NormalizeForSearch(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.ToLowerInvariant().Replace("\u0307", string.Empty).Replace('ı', 'i');

    private static StalkerContentType ParseType(string protocol) => protocol switch
    {
        "vod" => StalkerContentType.Vod,
        "series" => StalkerContentType.Series,
        _ => StalkerContentType.Live,
    };
}
