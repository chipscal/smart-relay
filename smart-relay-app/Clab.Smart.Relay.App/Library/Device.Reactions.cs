using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    internal sealed record ReactionLimits(int Version, int SlotCount, int ConditionCount)
    {
        internal bool SupportsCommands => Version == 2;
        internal bool Supports(DeviceTags slot) => slot >= DeviceTags.REACT0 && slot < DeviceTags.REACT0 + SlotCount;
    }

    internal sealed record ReactionCondition(DeviceTags Input, char Operator, char? Level = null)
    {
        internal bool IsEdge => Operator is '^' or 'v';
        internal bool RequiresHigh => (Level == '1') != (Operator == '!');
        internal string Description => Operator switch
        {
            '^' => $"DIN{Input - DeviceTags.DIGITAL_INPUT1 + 1} rising",
            'v' => $"DIN{Input - DeviceTags.DIGITAL_INPUT1 + 1} falling",
            _   => $"DIN{Input - DeviceTags.DIGITAL_INPUT1 + 1} is {(RequiresHigh ? "on" : "off")}"
        };

        internal string Encode() =>
                FormattableString.Invariant($"d[{Input - DeviceTags.DIGITAL_INPUT1}]{Operator}{Level}");
    }

    internal sealed record ReactionAction(DeviceTags Command, string TargetUID)
    {
        internal static bool IsRelayUID(string value) =>
                value != null && Regex.IsMatch(value, @"\AR1[0-9A-F]{12}\z");

        internal string Description => $"{HumanInteractions.ConvertTagToHuman(Command)} · {TargetUID ?? "This relay"}";
        internal string Encode() => TargetUID == null ? Command.ToAlias() : $"{Command.ToAlias()},{TargetUID}";
    }

    internal sealed record ReactionDefinition(ReactionCondition[] Conditions, ReactionAction Action)
    {
        private const int MaxBodyLength = 256;
        private static readonly Regex ConditionPattern = new(@"\Ad\[([0-9]+)\](?:([\^v])|([=!])([0-9.+eE-]+))\z");

        internal static ReactionDefinition Parse(string encoded, ReactionLimits limits)
        {
            Span<byte> bytes = stackalloc byte[MaxBodyLength];
            if (string.IsNullOrEmpty(encoded) || !Convert.TryFromBase64String(encoded, bytes, out var length) ||
                    length < 3 || bytes[0] != '{')
                return null;

            var body = Encoding.ASCII.GetString(bytes[..length]);
            var close = body.IndexOf('}');
            if (close < 0)
                return null;
            var fields = body[1..close].Split(';');
            if (fields.Length != limits.ConditionCount)
                return null;

            var conditions = new List<ReactionCondition>();
            foreach (var field in fields)
            {
                if (field.Length == 0)
                    continue;
                var match = ConditionPattern.Match(field);
                if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var index) || index >= 32)
                    return null;

                var input = DeviceTags.DIGITAL_INPUT1 + index;
                if (match.Groups[2].Success)
                    conditions.Add(new ReactionCondition(input, match.Groups[2].Value[0]));
                else if (float.TryParse(match.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var level) &&
                        level is 0 or 1)
                    conditions.Add(new ReactionCondition(input, match.Groups[3].Value[0], level == 0 ? '0' : '1'));
                else
                    return null;
            }
            if (conditions.Count(condition => condition.IsEdge) != 1)
                return null;

            ReactionAction action = null;
            if (close < body.Length - 1)
            {
                var parts = body[(close + 1)..].Split(',');
                if (!limits.SupportsCommands || parts.Length > 2 || parts[0].Length != 7 ||
                        !parts[0].StartsWith("custom", StringComparison.Ordinal) || parts[0][6] is < '0' or > '7' ||
                        (parts.Length == 2 && !ReactionAction.IsRelayUID(parts[1])))
                    return null;
                action = new ReactionAction(DeviceTags.CUSTOM0 + (parts[0][6] - '0'), parts.Length == 2 ? parts[1] : null);
            }
            return new ReactionDefinition(conditions.ToArray(), action);
        }

        internal string Encode(ReactionLimits limits)
        {
            var fields = new string[limits.ConditionCount];
            for (int k = 0; k < Conditions.Length; k++)
                fields[k] = Conditions[k].Encode();

            var body = $"{{{string.Join(';', fields)}}}{Action?.Encode()}";
            return body.Length <= MaxBodyLength ? Convert.ToBase64String(Encoding.ASCII.GetBytes(body)) : null;
        }
    }

    public partial class Device
    {
        private bool? GetReactionEnabled(DeviceTags slot)
        {
            lock (_stateLock)
            {
                Span<byte> bytes = stackalloc byte[8];
                if (!Properties.TryGetValue(DeviceTags.REACTION_STATE, out var property) || property.Value == null ||
                        !Convert.TryFromBase64String(property.Value, bytes, out var length) || length != bytes.Length)
                    return null;

                var occupied = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                var paused = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
                return (paused & ~occupied) == 0 ? GetEnabled(occupied, paused, slot - DeviceTags.REACT0) : null;
            }
        }

        internal ReactionLimits GetReactionLimits()
        {
            lock (_stateLock)
            {
                Span<byte> bytes = stackalloc byte[3];
                if (!Properties.TryGetValue(DeviceTags.REACTION_LIMITS, out var property) || property.Value == null ||
                        !Convert.TryFromBase64String(property.Value, bytes, out var length) || length != bytes.Length ||
                        bytes[0] is not (1 or 2) || bytes[1] is < 1 or > 32 || bytes[2] is < 1 or > 32)
                    return null;

                return new ReactionLimits(bytes[0], bytes[1], bytes[2]);
            }
        }

        private void ForgetMissingReaction(string alias)
        {
            if (alias is not ("react_limits" or "react_state") && (!alias.StartsWith("react", StringComparison.Ordinal) ||
                    !int.TryParse(alias.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var slot) ||
                    slot is < 0 or > 31))
                return;

            var tag = DevicePropertyUtils.FromAlias(alias);
            bool removed;
            lock (_stateLock)
                removed = Properties.TryRemove(tag, out _);
            if (removed)
                OnPropertyChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
