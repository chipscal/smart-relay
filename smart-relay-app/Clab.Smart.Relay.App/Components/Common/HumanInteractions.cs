using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace Clab.Smart.Relay.App.Common;


public class HumanInteractions
{
    public static string ConvertTagToHuman(DeviceTags tag)
    {
        if (tag >= DeviceTags.A_VOLTAGE_INPUT1 && tag <= DeviceTags.A_VOLTAGE_INPUT32)
        {
            return $"AIN{tag - DeviceTags.A_VOLTAGE_INPUT1 + 1}";
        }
        else if (tag >= DeviceTags.A_CURRENT_INPUT1 && tag <= DeviceTags.A_CURRENT_INPUT32)
        {
            return $"CIN{tag - DeviceTags.A_CURRENT_INPUT1 + 1}";
        }
        else if (tag >= DeviceTags.TEMPERATURE_INPUT1 && tag <= DeviceTags.TEMPERATURE_INPUT32)
        {
            return $"TIN{tag - DeviceTags.TEMPERATURE_INPUT1 + 1}";
        }
        else if (tag >= DeviceTags.DIGITAL_INPUT1 && tag <= DeviceTags.DIGITAL_INPUT32)
        {
            return $"DIN{tag - DeviceTags.DIGITAL_INPUT1 + 1}";
        }
        else if (tag >= DeviceTags.PULSE_INPUT1 && tag <= DeviceTags.PULSE_INPUT32)
        {
            return $"PIN{tag - DeviceTags.PULSE_INPUT1 + 1}";
        }
        else if (tag >= DeviceTags.LATCH1 && tag <= DeviceTags.LATCH32)
        {
            return $"L{tag - DeviceTags.LATCH1 + 1}";
        }
        else if (tag >= DeviceTags.RELAY1 && tag <= DeviceTags.RELAY32)
        {
            return $"R{tag - DeviceTags.RELAY1 + 1}";
        }
        else if (tag >= DeviceTags.PULSE_FILTER1 && tag <= DeviceTags.PULSE_FILTER32)
        {
            return $"PIN{tag - DeviceTags.PULSE_FILTER1 + 1}[filter]";
        }
        else if (tag >= DeviceTags.LATCH_DELAYS1 && tag <= DeviceTags.LATCH_DELAYS32)
        {
            return $"L{tag - DeviceTags.LATCH_DELAYS1 + 1}[delay]";
        }
        else if (tag >= DeviceTags.RELAY_DELAYS1 && tag <= DeviceTags.RELAY_DELAYS32)
        {
            return $"R{tag - DeviceTags.RELAY_DELAYS1 + 1}[delay]";
        }
        else if (tag == DeviceTags.OVERRIDE)
        {
            return "Override";
        }

        return "N/A";
    }

    public static IEnumerable<string> ConvertTagToHumanUnitMeasure(DeviceTags tag)
    {
        if (tag >= DeviceTags.A_VOLTAGE_INPUT1 && tag <= DeviceTags.A_VOLTAGE_INPUT32)
        {
            return ["V"];
        }
        else if (tag >= DeviceTags.A_CURRENT_INPUT1 && tag <= DeviceTags.A_CURRENT_INPUT32)
        {
            return ["mA"];
        }
        else if (tag >= DeviceTags.TEMPERATURE_INPUT1 && tag <= DeviceTags.TEMPERATURE_INPUT32)
        {
            return ["°C"];
        }
        else if (tag >= DeviceTags.DIGITAL_INPUT1 && tag <= DeviceTags.DIGITAL_INPUT32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.PULSE_INPUT1 && tag <= DeviceTags.PULSE_INPUT32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.LATCH1 && tag <= DeviceTags.LATCH32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.RELAY1 && tag <= DeviceTags.RELAY32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.PULSE_FILTER1 && tag <= DeviceTags.PULSE_FILTER32)
        {
            return ["ms"];
        }
        else if (tag >= DeviceTags.LATCH_DELAYS1 && tag <= DeviceTags.LATCH_DELAYS32)
        {
            return ["s", "s"];
        }
        else if (tag >= DeviceTags.RELAY_DELAYS1 && tag <= DeviceTags.RELAY_DELAYS32)
        {
            return ["s", "s"];
        }
        else if (tag == DeviceTags.OVERRIDE)
        {
            return [""];
        }

        return ["N/A"];
    }

    public static IEnumerable<string> ConvertTagToHumanPrefix(DeviceTags tag)
    {
        if (tag >= DeviceTags.A_VOLTAGE_INPUT1 && tag <= DeviceTags.A_VOLTAGE_INPUT32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.A_CURRENT_INPUT1 && tag <= DeviceTags.A_CURRENT_INPUT32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.TEMPERATURE_INPUT1 && tag <= DeviceTags.TEMPERATURE_INPUT32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.DIGITAL_INPUT1 && tag <= DeviceTags.DIGITAL_INPUT32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.PULSE_INPUT1 && tag <= DeviceTags.PULSE_INPUT32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.LATCH1 && tag <= DeviceTags.LATCH32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.RELAY1 && tag <= DeviceTags.RELAY32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.PULSE_FILTER1 && tag <= DeviceTags.PULSE_FILTER32)
        {
            return [""];
        }
        else if (tag >= DeviceTags.LATCH_DELAYS1 && tag <= DeviceTags.LATCH_DELAYS32)
        {
            return ["init: ", "stop: "];
        }
        else if (tag >= DeviceTags.RELAY_DELAYS1 && tag <= DeviceTags.RELAY_DELAYS32)
        {
            return ["init: ", "stop: "];
        }
        else if (tag == DeviceTags.OVERRIDE)
        {
            return [""];
        }

        return [""];
    }

    /// <summary>
    /// Converts property to human readable string
    /// </summary>
    /// <param name="tag">of the property</param>
    /// <param name="value">to convert</param>
    /// <returns>human readable string according to tag and value</returns>
    public static IEnumerable<string> ConvertPropertyToHuman(DeviceTags tag, string value, bool prefix = false, bool unitMeasure = true)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (tag >= DeviceTags.A_VOLTAGE_INPUT1 && tag <= DeviceTags.A_VOLTAGE_INPUT32)
            {
                return [value];
            }
            else if (tag >= DeviceTags.A_CURRENT_INPUT1 && tag <= DeviceTags.A_CURRENT_INPUT32)
            {
                return [value];
            }
            else if (tag >= DeviceTags.TEMPERATURE_INPUT1 && tag <= DeviceTags.TEMPERATURE_INPUT32)
            {
                if (double.TryParse(value, out double dValue))
                {
                    return [$"{(dValue - 273.15).ToString("0.00")}"];
                }
                else
                {
                    return ["N/A"];
                }
            }
            else if (tag >= DeviceTags.DIGITAL_INPUT1 && tag <= DeviceTags.DIGITAL_INPUT32)
            {
                return [value];
            }
            else if (tag >= DeviceTags.PULSE_INPUT1 && tag <= DeviceTags.PULSE_INPUT32)
            {
                return [value];
            }
            else if (tag >= DeviceTags.LATCH1 && tag <= DeviceTags.LATCH32)
            {
                return [value];
            }
            else if (tag >= DeviceTags.RELAY1 && tag <= DeviceTags.RELAY32)
            {
                return [value];
            }
            else
            {
                var decodedBuffer = Convert.FromBase64String(value);

                if (tag >= DeviceTags.PULSE_FILTER1 && tag <= DeviceTags.PULSE_FILTER32)
                {
                    if (decodedBuffer.Length == sizeof(UInt16))
                    {

                        if (!BitConverter.IsLittleEndian)
                            Array.Reverse(decodedBuffer, 0, sizeof(UInt16));

                        var millis = BitConverter.ToUInt16(decodedBuffer, 0);

                        return [$"{millis}"];
                    }
                }

                if (tag >= DeviceTags.RELAY_DELAYS1 && tag <= DeviceTags.RELAY_DELAYS32)
                {
                    if (decodedBuffer.Length == sizeof(UInt16))
                    {
                        int start = decodedBuffer[0];
                        int stop = decodedBuffer[1];

                        return [$"{start}", $"{stop}"];
                    }
                }

                if (tag >= DeviceTags.LATCH_DELAYS1 && tag <= DeviceTags.LATCH_DELAYS32)
                {
                    if (decodedBuffer.Length == sizeof(UInt16))
                    {
                        int start = decodedBuffer[0];
                        int stop = decodedBuffer[1];

                        return [$"{start}", $"{stop}"];
                    }
                }

                if (tag == DeviceTags.OVERRIDE)
                {
                    var status = new DevicePortStatus();
                    status.ParseFrom(decodedBuffer);

                    var allActives = status.ActiveLatch.Concat(status.ActiveRelay);
                    
                    if (allActives.Any())
                        return allActives.Select(t => ConvertTagToHuman(t));
                    else
                        return ["none"];
                }

                return [Encoding.UTF8.GetString(decodedBuffer)];
            }
        }

        return null;
    }

    public static string ConvertPropertyFromHuman(DeviceTags tag, IEnumerable<string> values)
    {
        if (tag >= DeviceTags.PULSE_FILTER1 && tag <= DeviceTags.PULSE_FILTER32)
        {
            if (values != null && values.Count() == 1)
            {
                if (UInt16.TryParse(values.First(), out UInt16 uValue))
                {
                    var encodedBuffer = BitConverter.GetBytes(uValue);

                    if (!BitConverter.IsLittleEndian)
                        Array.Reverse(encodedBuffer, 0, sizeof(UInt16));

                    return Convert.ToBase64String(encodedBuffer);
                }
            }
        }

        if (tag >= DeviceTags.RELAY_DELAYS1 && tag <= DeviceTags.RELAY_DELAYS32)
        {
            if (values != null && values.Count() == 2)
            {
                var encodedBuffer = new byte[2 * sizeof(byte)];

                if (byte.TryParse(values.First(), out byte uStart) && byte.TryParse(values.Last(), out byte uStop))
                {
                    encodedBuffer[0] = uStart;
                    encodedBuffer[1] = uStop;

                    return Convert.ToBase64String(encodedBuffer);
                }
            }
        }

        if (tag >= DeviceTags.LATCH_DELAYS1 && tag <= DeviceTags.LATCH_DELAYS32)
        {
            if (values != null && values.Count() == 2)
            {
                var encodedBuffer = new byte[2 * sizeof(byte)];

                if (byte.TryParse(values.First(), out byte uStart) && byte.TryParse(values.Last(), out byte uStop))
                {
                    encodedBuffer[0] = uStart;
                    encodedBuffer[1] = uStop;

                    return Convert.ToBase64String(encodedBuffer);
                }
            }
        }

        if (tag == DeviceTags.OVERRIDE)
        {
            // var status = new DevicePortStatus();
            // status.ParseFrom(decodedBuffer);

            // var allActives = status.ActiveLatch.Concat(status.ActiveRelay);
            
            // if (allActives.Any())
            //     return allActives.Select(t => ConvertTagToHuman(t));
            // else
            //     return ["none"];
        }

        return null;
    }

}