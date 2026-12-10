using System.Globalization;
using System.Text.RegularExpressions;

namespace Clab.Smart.Relay.App
{
    public enum DeviceUnaryOperator
    {
        NOPE        = 0x0,
        EQ          = '=',
        NEQ         = '!',
        GT          = '>',
        GTE         = 'g',
        LT          = '<',
        LTE         = 'l',
        CHANGE      = '?'
    }

    public class DeviceUnaryCondition
    {
        private const double KelvinOffset = 273.15;

        private static readonly Regex ConditionPattern = new(
                @"\A(?<port>[rlcvpdt])\[(?<index>[0-9]+)\](?<op>[=!>g<l?])(?<value>[0-9.eE+\-]+),(?<target>[A-Za-z0-9_]+)\z");

        public DeviceTags?          Port     { get; set; }
        public DeviceUnaryOperator  Operator { get; set; }
        public double               Value    { get; set; }
        public string               Target   { get; set; }

        internal double GetDisplayValue()
        {
            return IsTemperature(Port) && Operator != DeviceUnaryOperator.CHANGE
                    ? Math.Round(Value - KelvinOffset, 9) : Value;
        }

        internal static bool IsTemperature(DeviceTags? port)
        {
            return port is >= DeviceTags.TEMPERATURE_INPUT1 and <= DeviceTags.TEMPERATURE_INPUT32;
        }

        internal static double ToWireValue(DeviceTags port, DeviceUnaryOperator operation, double displayValue)
        {
            return IsTemperature(port) && operation != DeviceUnaryOperator.CHANGE
                    ? Math.Round(displayValue + KelvinOffset, 9) : displayValue;
        }

        public string DisplayValue => GetDisplayValue().ToString(CultureInfo.CurrentCulture) + (IsTemperature(Port) ? " °C" : "");

        /// <summary>
        /// Reads an inactive slot or a condition whose threshold uses the invariant wire format.
        /// </summary>
        public bool ParseFrom(string input)
        {
            if (input == string.Empty)
            {
                Port = null;
                Operator = DeviceUnaryOperator.NOPE;
                Value = 0;
                Target = null;
                return true;
            }

            var match = ConditionPattern.Match(input ?? string.Empty);
            if (!match.Success ||
                    !DeviceRule.TryParsePort(match.Groups["port"].Value[0], match.Groups["index"].Value, out var port) ||
                    !Utils.TryParseCharEnum<DeviceUnaryOperator>(match.Groups["op"].Value[0], out var operation) ||
                    !double.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold) ||
                    !double.IsFinite(threshold) || !float.IsFinite((float)threshold))
                return false;

            Port = port;
            Operator = operation;
            Value = threshold;
            Target = match.Groups["target"].Value;
            return true;
        }

        public string Serialize()
        {
            if (Port == null || Operator == DeviceUnaryOperator.NOPE)
                return string.Empty;

            var alias = Port.Value.ToAlias();
            return $"{alias[0]}[{alias[1..]}]{(char)Operator}{Value.ToString(CultureInfo.InvariantCulture)},{Target}";
        }

        internal string FormatForDisplay()
        {
            var alias = Port.Value.ToAlias();
            return $"{alias[0]}[{alias[1..]}] {(char)Operator} {DisplayValue} · {Target}";
        }
    }

    public class DeviceRule
    {
        internal const int MaxSlots = 32;
        internal const int MaxConditions = 32;
        internal const int MaxPayloadSize = 256;

        public IEnumerable<DeviceUnaryCondition> Rules  { get; set; } = [];
        public DeviceTags?                       Action { get; set; }

        internal static bool TryParsePort(char portType, ReadOnlySpan<char> index, out DeviceTags port)
        {
            DeviceTags? first = portType switch
            {
                'r' => DeviceTags.RELAY1,
                'l' => DeviceTags.LATCH1,
                'c' => DeviceTags.A_CURRENT_INPUT1,
                'v' => DeviceTags.A_VOLTAGE_INPUT1,
                'p' => DeviceTags.PULSE_INPUT1,
                'd' => DeviceTags.DIGITAL_INPUT1,
                't' => DeviceTags.TEMPERATURE_INPUT1,
                _   => null
            };

            port = default;
            if (!first.HasValue || !int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var portIndex) ||
                    portIndex is < 0 or >= 32)
                return false;

            port = first.Value + portIndex;
            return true;
        }

        /// <summary>
        /// Reads the firmware rule, preserving empty condition positions for serialization.
        /// </summary>
        public bool ParseFrom(string input, int? expectedConditionCount = null)
        {
            input = input?.TrimEnd('\0');
            if (string.IsNullOrEmpty(input) || input[0] != '{')
                return false;

            var close = input.IndexOf('}');
            if (close < 1 || close + 2 >= input.Length ||
                    input[close + 1] is not ('r' or 'l') ||
                    !TryParsePort(input[close + 1], input.AsSpan(close + 2), out var action))
                return false;

            var entries = input[1..close].Split(';');
            if (entries.Length > MaxConditions || (expectedConditionCount.HasValue && entries.Length != expectedConditionCount))
                return false;

            var conditions = new DeviceUnaryCondition[entries.Length];
            for (int k = 0; k < entries.Length; k++)
            {
                var condition = new DeviceUnaryCondition();
                if (!condition.ParseFrom(entries[k]))
                    return false;

                conditions[k] = condition;
            }

            Rules = conditions;
            Action = action;
            return true;
        }

        /// <summary>
        /// Writes a rule using firmware aliases and preserving the inactive condition slots.
        /// </summary>
        public string Serialize()
        {
            return $"{{{string.Join(';', Rules.Select(condition => condition.Serialize()))}}}{Action?.ToAlias()}";
        }
    }
}
