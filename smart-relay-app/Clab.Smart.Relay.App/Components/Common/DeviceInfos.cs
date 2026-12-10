using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Clab.Smart.Relay.App.Common;

public class DeviceProgramInfo
{
    public int Index { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public TimeSpan Duration { get; set; }
    public TimeSpan Idle { get; set; }

}

public class DevicePropertyInfo
{
    public string                 DeviceUID       { get; set; }
    public DevicePropertySnapshot DeviceProperty { get; set; }

    public bool CanEdit => DeviceProperty != null && (DeviceProperty.Tag == DeviceTags.OVERRIDE ||
            DeviceProperty.Tag.IsPulseFilter() || DeviceProperty.Tag.IsOutputDelay());
}

public class DeviceRuleInfo
{
    internal DeviceTags Slot { get; init; }
    internal DeviceRule Rule { get; init; }
    internal string StoredValue { get; init; }
    public int Index { get; set; }
    public IEnumerable<string> UnaryRules { get; set; }
    public string Action { get; set; }

    public string CombinedRule => UnaryRules.Any() ? string.Join("\n", UnaryRules) : "No conditions";
}

public class DeviceUnaryConditionInfo : DeviceUnaryCondition
{
    public int Index { get; init; }
    public int Position => Index + 1;
}
