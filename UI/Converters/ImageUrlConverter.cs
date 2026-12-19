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
    private static readonly Dictionary<string, BitmapImage> Cache = new();
    private static readonly object Gate = new();

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string url || string.IsNullOrWhiteSpace(url))
            return null;

        lock (Gate)
        {
            if (Cache.TryGetValue(url, out var cached))
                return cached;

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
                Cache[url] = image;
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
