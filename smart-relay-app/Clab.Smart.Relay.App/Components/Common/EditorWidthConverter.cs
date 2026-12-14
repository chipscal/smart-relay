using System.Globalization;

namespace Clab.Smart.Relay.App.Common
{
    public sealed class EditorWidthConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is double width && ResponsiveCollectionView.FitsThreeColumns(width);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return BindableProperty.UnsetValue;
        }
    }
}
