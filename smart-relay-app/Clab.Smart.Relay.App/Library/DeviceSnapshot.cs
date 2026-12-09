namespace Clab.Smart.Relay.App
{
    public sealed record DevicePropertySnapshot(DeviceTags Tag, string Value);

    internal sealed record DeviceSnapshot(
            string ModelName, Version HardwareRev, Version SoftwareRev, int RelayOutputCount, int LatchOutputCount,
            DevicePropertySnapshot[] Telemetry, DevicePropertySnapshot[] Properties);
}
