using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using StalkerPlayer.Core;

namespace StalkerPlayer.UI.Converters;

/// <summary>Portal sağlık durumunu nokta rengine çevirir: yeşil/kırmızı/gri.</summary>
public sealed class HealthBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush OnlineBrush = Frozen(46, 204, 113);
    private static readonly SolidColorBrush OfflineBrush = Frozen(231, 76, 60);
    private static readonly SolidColorBrush UnknownBrush = Frozen(154, 163, 178);

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is PortalHealth.Online ? OnlineBrush :
        value is PortalHealth.Offline ? OfflineBrush :
        UnknownBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
