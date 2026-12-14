using System.Collections.ObjectModel;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App;


public partial class DeviceStatusView : ContentView
{

    public static readonly BindableProperty DeviceStatusProperty =
        BindableProperty.Create(
            nameof(DeviceStatus),
            typeof(ObservableCollection<DevicePropertyInfo>),
            typeof(DeviceStatusView),
            default(ObservableCollection<DevicePropertyInfo>));

    public ObservableCollection<DevicePropertyInfo> DeviceStatus
    {
        get => (ObservableCollection<DevicePropertyInfo>)GetValue(DeviceStatusProperty);
        set => SetValue(DeviceStatusProperty, value);
    }

    public DeviceStatusView()
    {
        InitializeComponent();

        BindingContext = this;

        DeviceStatus = new ObservableCollection<DevicePropertyInfo>();
    }

}
