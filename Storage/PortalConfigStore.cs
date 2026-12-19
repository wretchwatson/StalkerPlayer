using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// Birden fazla Stalker portal listesini Windows DPAPI (CurrentUser) ile şifreli saklar:
/// %AppData%\StalkerPlayer\portals.dat — eski tekil portal.dat varsa otomatik taşınır.
/// </summary>
public static class PortalConfigStore
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StalkerPlayer");

    private static string LegacyFilePath => Path.Combine(DirectoryPath, "portal.dat");
    private static string MultiFilePath => Path.Combine(DirectoryPath, "portals.dat");

    private sealed record StoredPortal(
        string? Id,
        string? Name,
        string PortalUrl,
        string MacAddress,
        string? Username,
        string? Password,
        string? SerialNumber,
        string TimeZone);

    private sealed record StoredPortalCollection(List<StoredPortal> Portals, string? ActivePortalId);

    public static string DefaultNameFor(PortalConfig config)
    {
        var host = config.EndpointUri.Host;
        return string.IsNullOrWhiteSpace(host) ? "Stalker Portal" : host;
    }

    public static void SaveAll(IEnumerable<PortalProfile> portals, string? activePortalId, string? filePath = null)
    {
        var path = filePath ?? MultiFilePath;
        var list = portals.Select(p => new StoredPortal(
            p.Id,
            p.Name,
            p.Config.PortalUrl,
            p.Config.MacAddress,
            p.Config.Username,
            p.Config.Password,
            p.Config.SerialNumber,
            p.Config.TimeZone)).ToList();

        var snapshot = new StoredPortalCollection(list, activePortalId);
        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        var encrypted = ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmpPath = path + ".tmp";
        File.WriteAllBytes(tmpPath, encrypted);
        File.Move(tmpPath, path, overwrite: true);
    }

    public static PortalStoreSnapshot LoadAll(string? filePath = null)
    {
        var path = filePath ?? MultiFilePath;
        try
        {
            if (File.Exists(path))
            {
                var encrypted = File.ReadAllBytes(path);
                var json = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                var stored = JsonSerializer.Deserialize<StoredPortalCollection>(Encoding.UTF8.GetString(json));
                // Çoklu dosya varsa (boş listeyle bile) eski portal.dat'a DÜŞME:
                // son portal silindiğinde legacy kayıt onu diriltir.
                if (stored is not null)
                {
                    var profiles = new List<PortalProfile>();
                    foreach (var s in stored.Portals ?? [])
                    {
                        try
                        {
                            var cfg = PortalConfig.Create(
                                s.PortalUrl, s.MacAddress, s.Username,
                                s.Password, s.SerialNumber, s.TimeZone);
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

                    return new PortalStoreSnapshot(profiles, stored.ActivePortalId);
                }
            }

            // Eski tekil portal.dat varsa otomatik olarak çoklu listeye taşı.
            if (filePath is null)
            {
                var legacy = LoadLegacySingle();
                if (legacy is not null)
                {
                    var migrated = new PortalProfile
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = DefaultNameFor(legacy),
                        Config = legacy,
                    };
                    SaveAll([migrated], migrated.Id);
                    try { File.Delete(LegacyFilePath); } catch { /* taşıma tamam, eski dosya kalsa da çoklu dosya öncelikli */ }
                    return new PortalStoreSnapshot([migrated], migrated.Id);
                }
            }
        }
        catch
        {
            // Bozuk/başka kullanıcıya ait dosya uygulamayı kilitlemesin.
        }

        return new PortalStoreSnapshot([], null);
    }

    /// <summary>Geriye dönük uyumluluk için aktif portalı döner.</summary>
    public static PortalConfig? Load()
    {
        var snapshot = LoadAll();
        if (snapshot.Portals.Count == 0)
            return null;
        return snapshot.Portals.FirstOrDefault(p => p.Id == snapshot.ActivePortalId)?.Config
               ?? snapshot.Portals[0].Config;
    }

    private static PortalConfig? LoadLegacySingle()
    {
        try
        {
            if (!File.Exists(LegacyFilePath))
                return null;

            var encrypted = File.ReadAllBytes(LegacyFilePath);
            var json = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            var stored = JsonSerializer.Deserialize<StoredPortal>(Encoding.UTF8.GetString(json));
            if (stored is null)
                return null;

            return PortalConfig.Create(
                stored.PortalUrl, stored.MacAddress, stored.Username,
                stored.Password, stored.SerialNumber, stored.TimeZone);
        }
        catch
        {
            return null;
        }
    }
}
