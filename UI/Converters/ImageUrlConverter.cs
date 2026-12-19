using System.Globalization;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace StalkerPlayer.UI.Converters;

/// <summary>
/// Poster/logo URL'sini küçük decode edilmiş BitmapImage'e çevirir.
/// DecodePixelWidth sayesinde tam boy posterler RAM'i şişirmez; sonuçlar cache'lenir.
/// </summary>
public sealed class ImageUrlConverter : IValueConverter
{
    private const int MaxCacheEntries = 500;
    private static readonly Dictionary<string, (BitmapImage Image, LinkedListNode<string> Node)> Cache = new();
    private static readonly LinkedList<string> Lru = new();
    private static readonly object Gate = new();

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string url || string.IsNullOrWhiteSpace(url))
            return null;

        lock (Gate)
        {
            if (Cache.TryGetValue(url, out var cached))
            {
                Lru.Remove(cached.Node);
                Lru.AddLast(cached.Node);
                return cached.Image;
            }

            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(url, UriKind.Absolute);
                image.DecodePixelWidth = 120;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                // NOT: Freeze() yapma — indirilen görsel donunca DownloadCompleted
                // değişimi Image'a yansımaz; ikon ilk girişte boş, kategori değiştirince görünür.
                if (Cache.Count >= MaxCacheEntries && Lru.First is { } oldest)
                {
                    Lru.RemoveFirst();
                    Cache.Remove(oldest.Value);
                }
                var node = Lru.AddLast(url);
                Cache[url] = (image, node);
                return image;
            }
            catch
            {
                return null; // Bozuk/erişilemeyen poster uygulamayı düşürmesin.
            }
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
