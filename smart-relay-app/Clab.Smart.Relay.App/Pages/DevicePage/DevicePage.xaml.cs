using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using Clab.Smart.Relay.App.Common;
using Microsoft.Maui.Controls;

namespace Clab.Smart.Relay.App;


[QueryProperty(nameof(DeviceUID), "deviceUID")]
public partial class DevicePage : ContentPage
{

    private string _deviceUID;
    private Device _device;

    public string DeviceUID 
    {
        get => _deviceUID; 
        set
        {
            _deviceUID = value;
            MainThread.BeginInvokeOnMainThread(BindDevice);
        }
    }

    private DeviceHeaderView DeviceHeader;
    private DeviceStatusView DeviceStatus;
    private PropertyListView PropertyList;
    private RuleListView     RuleList;
    private ProgramListView  ProgramList;

	private AppState		AppState { get; }

    private double? _lastWidth = null;

    public DevicePage(AppState appState)
    {
        InitializeComponent();

        AppState = appState;

        PrepareAndBuild();

        BindingContext = this;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        BindDevice();
    }

    private Device FindCurrentDevice()
    {
        return DeviceUID != null && AppState.KnownDevices.TryGetValue(DeviceUID, out var device) ? device : null;
    }

    private void BindDevice()
    {
        var device = FindCurrentDevice();
        if (_device == device)
            return;

        if (_device != null)
        {
            _device.OnTelemetryUpdate -= BeginRefreshDeviceStatusAndProperties;
            _device.OnPropertyChanged -= BeginRefreshDeviceStatusAndProperties;
        }

        _device = device;
        UpdateDeviceStatusAndProperties();
        if (device == null)
            return;

        device.OnTelemetryUpdate += BeginRefreshDeviceStatusAndProperties;
        device.OnPropertyChanged += BeginRefreshDeviceStatusAndProperties;
        _ = ScanAllPropertiesAsync(device);
    }

    private void BeginRefreshDeviceStatusAndProperties(object sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (ReferenceEquals(sender, FindCurrentDevice()))
                UpdateDeviceStatusAndProperties();
        });
    }

    private void UpdateDeviceStatusAndProperties()
    {
        var device = FindCurrentDevice();
        DeviceHeader.Title = device?.DeviceUID ?? string.Empty;
        DeviceHeader.Model = device?.ModelName ?? string.Empty;
        DeviceHeader.UpdateTelemetryDetails(device?.HardwareRev, device?.SoftwareRev,
                device?.RelayOutputCount ?? 0, device?.LatchOutputCount ?? 0);
        DeviceStatus.DeviceStatus.Clear();
        PropertyList.DeviceProperties.Clear();
        RuleList.DeviceRules.Clear();

        if (device != null)
        {
            foreach (var info in device.Telemetry.Values
                    .OrderBy(t => t.Tag)
                    .Select(t => new DevicePropertyInfo { DeviceUID = DeviceUID, DeviceProperty = t }))
            {
                DeviceStatus.DeviceStatus.Add(info);
            }

            foreach (var prop in device.Properties.Values
                    .Where(p => !p.Tag.IsControlProperty())
                    .OrderBy(p => p.Tag)
                    .Select(p => new DevicePropertyInfo { DeviceUID = DeviceUID, DeviceProperty = p}))
            {
                PropertyList.DeviceProperties.Add(prop);
            }

            foreach (var prop in device.Properties.Values
                    .Where(p => p.Tag >= DeviceTags.RULE1 && p.Tag <= DeviceTags.RULE32)
                    .OrderBy(p => p.Tag)
                    .Select(p =>
                    {

                        var deviceRule = new DeviceRule();
                        deviceRule.ParseFrom(Encoding.UTF8.GetString(Convert.FromBase64String(p.Value)));

                        return new DeviceRuleInfo
                        {
                            Index = p.Tag - DeviceTags.RULE1 + 1,
                            Action = deviceRule.Action.ToString(),
                            UnaryRules = deviceRule.Rules.Select(r => r.Serialize())
                        };
                    }))
            {
                RuleList.DeviceRules.Add(prop);
            }

        }
    }

    private async Task ScanAllPropertiesAsync(Device device)
    {
        foreach (var prop in device.Properties.Values)
        {
            if (device != FindCurrentDevice())
                return;

            await prop.QueryAsync();
        }

        for (int k = 0; k < 32; k++)
        {
            if (device != FindCurrentDevice())
                return;

            var tag = DeviceTags.PROG1 + k;
            if (!device.Properties.ContainsKey(tag))
                await device.TryQueryProperty(tag);

            if (device != FindCurrentDevice())
                return;

            tag = DeviceTags.RULE1 + k;
            if (!device.Properties.ContainsKey(tag))
                await device.TryQueryProperty(tag);
        }
    }

    

    

    private void OnPageSizeChanged(object sender, EventArgs e)
    {

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_lastWidth == null || 
            (_lastWidth >= 600 && Width < 600) ||
            (_lastWidth < 600 && Width >= 600))
            {
                _lastWidth = Width;

                PrepareAndBuild();

                UpdateDeviceStatusAndProperties(); 

            }

        });
    }

    private void PrepareAndBuild()
    {
        DeviceHeader = new DeviceHeaderView();
        DeviceStatus = new DeviceStatusView();
        PropertyList = new PropertyListView();
        
        RuleList = new RuleListView();
        RuleList.OnAddRuleClicked = async () =>
        {
            await Navigation.PushModalAsync(new SetRuleModal
            {
                DeviceUID = DeviceUID,
                Conditions = new ObservableCollection<DeviceUnaryConditionInfo>()
            });
        };
        
        ProgramList = new ProgramListView();
        ProgramList.OnAddProgramClicked = async () =>
        {
            await Navigation.PushModalAsync(new SetProgramModal
            {
                ActiveOutputs = new ObservableCollection<DeviceTags>()
            });
        };

        if (DeviceInfo.Current.Idiom == DeviceIdiom.Phone)
            BuildMobile();
        else if (Width < 600)
            BuildMobile();
        else
            BuildDesktop();
    }

    private void BuildMobile()
    {
        var stack = new VerticalStackLayout();

        stack.Children.Add(DeviceHeader);
        stack.Children.Add(DeviceStatus);
        stack.Children.Add(PropertyList);
        stack.Children.Add(RuleList);
        stack.Children.Add(ProgramList);


        this.Content = new ScrollView { Content = stack };        
    }

    private void BuildDesktop()
    {
        var mainGrid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) },
            },
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            },
            Margin = 10,
            RowSpacing = 10,
            ColumnSpacing = 10
        };


        PropertyList.Margin = 5;

        var left = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Children =
                {
                    DeviceHeader,
                    DeviceStatus,
                    PropertyList,

                },
                Margin = 10
            }
        };

        mainGrid.AddWithSpan(left, 0, 0);

        var right = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Children =
                {
                    RuleList,
                    ProgramList,    
                },
                Margin = 10
            }
        };

        mainGrid.AddWithSpan(right, 0, 1);

        this.Content = mainGrid;
    }

}
