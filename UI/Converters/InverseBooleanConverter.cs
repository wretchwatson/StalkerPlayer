using System.Globalization;
using System.Windows.Data;

namespace StalkerPlayer.UI.Converters;

/// <summary>bool'u tersine çevirir (senkron sürerken "Senkronize Et" butonunu kapatmak için).</summary>
public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        !(value is true);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        !(value is true);
}
