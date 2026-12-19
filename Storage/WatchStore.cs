using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using StalkerPlayer.Core;

namespace StalkerPlayer.Storage;

/// <summary>
/// SQLite kalıcılığı: favoriler, kaldığın yerden devam (resume) kayıtları ve
/// görüntülenen katalog öğelerinin önbelleği. Veritabanı %AppData%\StalkerPlayer'da;
/// portal anahtarı MAC'in hash'idir (düz MAC veritabanına yazılmaz).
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
        return connection;
    }

    private void EnsureSchema()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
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
            """;
        command.ExecuteNonQuery();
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
            INSERT INTO favorites (portal_key, content_type, item_id, name, cmd, image_url, year, rating, created_at)
            VALUES ($k, $t, $id, $name, $cmd, $img, $year, $rating, $now)
            """;
        insert.Parameters.AddWithValue("$k", portalKey);
        insert.Parameters.AddWithValue("$t", type.ToProtocol());
        insert.Parameters.AddWithValue("$id", item.Id);
        insert.Parameters.AddWithValue("$name", item.Name);
        insert.Parameters.AddWithValue("$cmd", item.Cmd);
        insert.Parameters.AddWithValue("$img", item.ImageUrl);
        insert.Parameters.AddWithValue("$year", item.Year);
        insert.Parameters.AddWithValue("$rating", item.Rating);
        insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        insert.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public IReadOnlyList<CatalogItem> GetFavorites(string portalKey)
    {
        var result = new List<CatalogItem>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT content_type, item_id, name, cmd, image_url, year, rating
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
        tx.Commit();
    }

    private static StalkerContentType ParseType(string protocol) => protocol switch
    {
        "vod" => StalkerContentType.Vod,
        "series" => StalkerContentType.Series,
        _ => StalkerContentType.Live,
    };
}
