namespace Clab.Smart.Relay.App
{
    internal sealed class DeviceChannels(int currents, int voltages, int pulses, int temperatures, int digitalInputs,
            int relays, int latches)
    {
        internal DeviceTags[] Inputs { get; } =
        [
            .. Channels(DeviceTags.DIGITAL_INPUT1, DeviceTags.DIGITAL_INPUT32, digitalInputs),
            .. Channels(DeviceTags.PULSE_INPUT1, DeviceTags.PULSE_INPUT32, pulses),
            .. Channels(DeviceTags.A_CURRENT_INPUT1, DeviceTags.A_CURRENT_INPUT32, currents),
            .. Channels(DeviceTags.A_VOLTAGE_INPUT1, DeviceTags.A_VOLTAGE_INPUT32, voltages),
            .. Channels(DeviceTags.TEMPERATURE_INPUT1, DeviceTags.TEMPERATURE_INPUT32, temperatures)
        ];

        internal DeviceTags[] Outputs { get; } =
        [
            .. Channels(DeviceTags.RELAY1, DeviceTags.RELAY32, relays),
            .. Channels(DeviceTags.LATCH1, DeviceTags.LATCH32, latches)
        ];

        private static IEnumerable<DeviceTags> Channels(DeviceTags first, DeviceTags last, int count)
        {
            return Enumerable.Range(0, Math.Clamp(count, 0, last - first + 1)).Select(index => first + index);
        }
    }
}
