using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Clab.Smart.Relay.App.Common;

public class DeviceProgramInfo
{
    internal DeviceTags    Slot        { get; init; }
    internal DeviceProgram Program     { get; init; }
    internal string        StoredValue { get; init; }
    internal bool?         Enabled     { get; init; }

    public int    Index    => Slot - DeviceTags.PROG1 + 1;
    public string Start    => $"Start: {Program.LocalStart:G}";
    public string End      => $"End: {Program.LocalEnd:G}";
    public string Schedule => $"{Start} · {End}";
    public string Timing   => Program.Idle == 0 ? $"Run once for {Program.Duration} s" :
            $"Active {Program.Duration} s · Idle {Program.Idle} s";
    public string Outputs  => string.Join(", ", Program.Outputs.Select(HumanInteractions.ConvertTagToHuman));
    public bool   IsPaused => Enabled == false;
    public string ActionButtonText => Enabled.HasValue ? "Actions" : "Edit";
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
    internal bool? Enabled { get; init; }
    public int Index { get; set; }
    public IEnumerable<string> UnaryRules { get; set; }
    public string Action { get; set; }

    public string CombinedRule => UnaryRules.Any() ? string.Join("\n", UnaryRules) : "No conditions";
    public bool IsPaused => Enabled == false;
    public string ActionButtonText => Enabled.HasValue ? "Actions" : "Edit";
}

public class DeviceUnaryConditionInfo : DeviceUnaryCondition
{
    public int Index { get; init; }
    public int Position => Index + 1;
}
