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

    private string _deviceUID = null;
    public string DeviceUID 
    {
        get => _deviceUID; 
        set
        {
            if (value == _deviceUID)
                return;

            if (_deviceUID != null && AppState.KnownDevices.TryGetValue(_deviceUID, out Device oldDevice))
            {
                oldDevice.OnTelemetryUpdate -= BeginRefreshDeviceStatusAndProperties;
                oldDevice.OnPropertyChanged -= BeginRefreshDeviceStatusAndProperties;
            }

            _deviceUID = value;
            

            MainThread.BeginInvokeOnMainThread(() =>
            {
                UpdateDeviceStatusAndProperties(); 

                if (AppState.KnownDevices.TryGetValue(_deviceUID, out Device device))
                {
                    device.OnTelemetryUpdate += BeginRefreshDeviceStatusAndProperties;
                    device.OnPropertyChanged += BeginRefreshDeviceStatusAndProperties;
                }

                MainThread.InvokeOnMainThreadAsync(ScanAllProperties);
            });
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

    private void BeginRefreshDeviceStatusAndProperties(object sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            UpdateDeviceStatusAndProperties(); 
        });
    }

    private void UpdateDeviceStatusAndProperties()
    {
        if (AppState.KnownDevices.TryGetValue(DeviceUID, out Device device))
        {
            DeviceHeader.Title = DeviceUID;
            DeviceHeader.Model = device.ModelName;

            DeviceStatus.DeviceStatus.Clear();
            foreach (var info in device.Telemetry.Values
                    .OrderBy(t => t.Tag)
                    .Select(t => new DevicePropertyInfo { DeviceUID = DeviceUID, Tag = t.Tag, Name = ConvertTagToHuman(t.Tag), Value = ConvertPropertyToHuman(t.Tag, t.Value) }))
            {
                DeviceStatus.DeviceStatus.Add(info);
            }

            PropertyList.DeviceProperties.Clear();
            foreach (var prop in device.Properties.Values
                    .Where(p => !p.Tag.IsControlProperty())
                    .OrderBy(p => p.Tag)
                    .Select(p => new DevicePropertyInfo { DeviceUID = DeviceUID, PlaceHolder = "Enter value...", Tag = p.Tag, Name = ConvertTagToHuman(p.Tag), Value = ConvertPropertyToHuman(p.Tag, p.Value)}))
            {
                PropertyList.DeviceProperties.Add(prop);
            }

            RuleList.DeviceRules.Clear();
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

    private async Task ScanAllProperties()
    {
        if (AppState.KnownDevices.TryGetValue(DeviceUID, out Device device))
        {
            foreach (var prop in device.Properties.Values)
            {
                await prop.QueryAsync();
            }

            for (int k = 0; k < 32; k++)
            {
                var tag = DeviceTags.PROG1 + k;
                if (!device.Properties.ContainsKey(tag))
                {
                    await device.TryQueryProperty(tag);
                }
                
                tag = DeviceTags.RULE1 + k;
                if (!device.Properties.ContainsKey(tag))
                {
                    await device.TryQueryProperty(tag);
                }
            }
        }
    }

    private string ConvertTagToHuman(DeviceTags tag)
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

    /// <summary>
    /// Converts base64 property to human readable string
    /// </summary>
    /// <param name="tag">of the property</param>
    /// <param name="value">to convert</param>
    /// <returns>human readable string according to tag and value</returns>
    /// <remarks>For localization AppState can be accessed here!</remarks>
    private string ConvertPropertyToHuman(DeviceTags tag, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {

            if (tag >= DeviceTags.A_VOLTAGE_INPUT1 && tag <= DeviceTags.A_VOLTAGE_INPUT32)
            {
                return $"{value} V";
            }
            else if (tag >= DeviceTags.A_CURRENT_INPUT1 && tag <= DeviceTags.A_CURRENT_INPUT32)
            {
                return $"{value} mA";
            }
            else if (tag >= DeviceTags.TEMPERATURE_INPUT1 && tag <= DeviceTags.TEMPERATURE_INPUT32)
            {
                if (double.TryParse(value, out double dValue))
                {
                    return $"{(dValue - 273.15).ToString("0.00")} °C";
                }
                else
                {
                    return "N/A";
                }
            }
            else if (tag >= DeviceTags.DIGITAL_INPUT1 && tag <= DeviceTags.DIGITAL_INPUT32)
            {
                return value;
            }
            else if (tag >= DeviceTags.PULSE_INPUT1 && tag <= DeviceTags.PULSE_INPUT32)
            {
                return value;
            }
            else if (tag >= DeviceTags.LATCH1 && tag <= DeviceTags.LATCH32)
            {
                return value;
            }
            else if (tag >= DeviceTags.RELAY1 && tag <= DeviceTags.RELAY32)
            {
                return value;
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

                        return $"{millis} ms";
                    }
                }

                if (tag >= DeviceTags.RELAY_DELAYS1 && tag <= DeviceTags.RELAY_DELAYS32)
                {
                    if (decodedBuffer.Length == sizeof(UInt16))
                    {
                        int start = decodedBuffer[0];
                        int stop = decodedBuffer[1];

                        return $"<start: {start} s, stop: {stop} s>";
                    }
                }

                if (tag >= DeviceTags.LATCH_DELAYS1 && tag <= DeviceTags.LATCH_DELAYS32)
                {
                    if (decodedBuffer.Length == sizeof(UInt16))
                    {
                        int start = decodedBuffer[0];
                        int stop = decodedBuffer[1];

                        return $"<start: {start} s, stop: {stop} s>";
                    }
                }

                if (tag == DeviceTags.OVERRIDE)
                {
                    var status = new DevicePortStatus();
                    status.ParseFrom(decodedBuffer);

                    var allActives = status.ActiveLatch.Concat(status.ActiveRelay);
                    
                    if (allActives.Any())
                        return allActives.Select(t => t.ToAlias()).Aggregate((s1, s2) => s1 + ", " + s2);
                    else
                        return "";
                }

                return Encoding.UTF8.GetString(decodedBuffer);
            }

        }

        return null;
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
