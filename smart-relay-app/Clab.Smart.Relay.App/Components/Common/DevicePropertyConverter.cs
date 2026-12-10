using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;

namespace Clab.Smart.Relay.App.Common;


public class DeviceTagToHumanStringConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is DeviceTags tag)
        {
            if (targetType.IsAssignableFrom(typeof(string)))
            {
                return HumanInteractions.ConvertTagToHuman(tag);
            }
        }

        return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return null;
    }
}

public class DevicePropertyToHumanConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values != null && values.Length == 2)
        {
            if (values[0] is DeviceTags tag)
            {
                var humanValues = HumanInteractions.ConvertPropertyToHuman(tag, values[1] as string);
                if (humanValues == null)
                    return new[] { "Not reported" };

                var humanPrefixes = HumanInteractions.ConvertTagToHumanPrefix(tag);
                var humanUnitMeasures = HumanInteractions.ConvertTagToHumanUnitMeasure(tag);


                return humanPrefixes.Zip(humanValues, humanUnitMeasures)
                        .Select((entry) => 
                        {
                            var space = string.IsNullOrWhiteSpace(entry.Third) ? "" : " ";
                            return $"{entry.First}{entry.Second}{space}{entry.Third}";
                        });
                
            }
        }
       
        return null;
    }


    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        return null;
    }
}

public class DeviceStatusToHumanConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values != null && values.Length == 2)
        {
            if (values[0] is DeviceTags tag && values[1] is string value)
            {
                var humanPrefixes = HumanInteractions.ConvertTagToHumanPrefix(tag);
                var humanValues = HumanInteractions.ConvertPropertyToHuman(tag, value);
                var humanUnitMeasures = HumanInteractions.ConvertTagToHumanUnitMeasure(tag);


                return humanPrefixes.Zip(humanValues, humanUnitMeasures)
                        .Select((entry) => 
                        {
                            var space = string.IsNullOrWhiteSpace(entry.Third) ? "" : " ";
                            return $"{entry.First}{entry.Second}{space}{entry.Third}";
                        })
                        .Aggregate((s1, s2) => s1 + " " + s2);
                
            }
        }
       
        return null;
    }


    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        return null;
    }
}
