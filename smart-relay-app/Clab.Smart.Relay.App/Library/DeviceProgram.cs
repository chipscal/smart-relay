using System.Globalization;
using System.Text;

namespace Clab.Smart.Relay.App
{
    internal sealed record DeviceProgram(uint Start, uint End, uint Duration, uint Idle, DeviceTags[] Outputs)
    {
        internal DateTimeOffset LocalStart => DateTimeOffset.FromUnixTimeSeconds(Start).ToLocalTime();
        internal DateTimeOffset LocalEnd   => DateTimeOffset.FromUnixTimeSeconds(End).ToLocalTime();

        internal static DeviceProgram ParseEncoded(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string text;
            try
            {
                text = Encoding.UTF8.GetString(Convert.FromBase64String(value)).TrimEnd('\0');
            }
            catch (FormatException)
            {
                return null;
            }

            if (text.Length < 4 || text.Length > 320 || text[0] != '{' || text[^1] != ']')
                return null;

            var close = text.IndexOf('}');
            if (close < 1 || close + 2 >= text.Length || text[close + 1] != '[')
                return null;

            var fields = text[1..close].Split(',');
            if (fields.Length != 4 ||
                    !uint.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                    !uint.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end) ||
                    !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var duration) ||
                    !uint.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var idle))
                return null;

            var outputs = new HashSet<DeviceTags>();
            var aliases = text[(close + 2)..^1];
            if (aliases.Length > 0)
            {
                foreach (var alias in aliases.Split(','))
                {
                    if (alias.Length < 2 || alias[0] is not ('r' or 'l') ||
                            !DeviceRule.TryParsePort(alias[0], alias.AsSpan(1), out var output))
                        return null;

                    outputs.Add(output);
                }
            }

            return new DeviceProgram(start, end, duration, idle, outputs.Order().ToArray());
        }

        internal string Encode()
        {
            var schedule = FormattableString.Invariant($"{{{Start},{End},{Duration},{Idle}}}");
            var outputs = string.Join(',', Outputs.Select(output => output.ToAlias()));
            return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{schedule}[{outputs}]"));
        }

        internal static bool TryGetTimestamp(DateTime date, TimeSpan time, DateTimeOffset? original, out uint timestamp)
        {
            var local = DateTime.SpecifyKind(date.Date + time, DateTimeKind.Unspecified);
            var zone = TimeZoneInfo.Local;
            long seconds;
            if (original is { } saved && date.Date == saved.Date &&
                    (int)time.TotalMinutes == (int)saved.TimeOfDay.TotalMinutes &&
                    (local.Second == 0 || local.Second == saved.Second))
            {
                // Native time pickers can truncate the seconds of an existing schedule.
                seconds = saved.ToUnixTimeSeconds();
            }
            else
            {
                if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
                {
                    timestamp = 0;
                    return false;
                }

                var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
                seconds = new DateTimeOffset(utc).ToUnixTimeSeconds();
            }

            timestamp = 0;
            if (seconds is < 0 or > uint.MaxValue)
                return false;

            timestamp = (uint)seconds;
            return true;
        }
    }
}
