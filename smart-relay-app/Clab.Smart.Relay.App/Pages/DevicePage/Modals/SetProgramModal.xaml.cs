using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using Clab.Smart.Relay.App.Common;
using Microsoft.Maui.Controls;

namespace Clab.Smart.Relay.App;


public partial class SetProgramModal : ContentPage, INotifyPropertyChanged
{

    private readonly AppState _appState;
    private bool _isVisible;

    private string _deviceUID;
    public string DeviceUID
    {
        get => _deviceUID;
        set
        {
            _deviceUID = value;
            OnPropertyChanged();
        }
    }

    private DateTime _minDate = DateTime.UnixEpoch;
    public DateTime MinDate
    {
        get => _minDate;
        set
        {
            _minDate = value;
            OnPropertyChanged();
        }
    }

    private DateTime _maxDate = DateTime.MaxValue;
    public DateTime MaxDate
    {
        get => _maxDate;
        set
        {
            _maxDate = value;
            OnPropertyChanged();
        }
    }

    private DateTime _startDate = DateTime.Today;
    public DateTime StartDate
    {
        get => _startDate;
        set
        {
            _startDate = value;
            OnPropertyChanged();
        }
    }

    private DateTime _endDate = DateTime.Today;
    public DateTime EndDate
    {
        get => _endDate;
        set
        {
            _endDate = value;
            OnPropertyChanged();
        }
    }

    private TimeSpan _startTime = DateTime.Today.TimeOfDay;
    public TimeSpan StartTime
    {
        get => _startTime;
        set
        {
            _startTime = value;
            OnPropertyChanged();
        }
    }


    private uint? _duration;
    public uint? Duration
    {
        get => _duration;
        set
        {
            _duration = value;
            OnPropertyChanged();
        }
    }

    private uint? _idle;
    public uint? Idle
    {
        get => _idle;
        set
        {
            _idle = value;
            OnPropertyChanged();
        }
    }

    public static readonly BindableProperty ActiveOutputsProperty =
        BindableProperty.Create(
            nameof(ActiveOutputs),
            typeof(ObservableCollection<DeviceTags>),
            typeof(SetProgramModal),
            default(ObservableCollection<DeviceTags>),
            propertyChanged: OnDeviceStatusChanged);

    public ObservableCollection<DeviceTags> ActiveOutputs
    {
        get => (ObservableCollection<DeviceTags>)GetValue(ActiveOutputsProperty);
        set => SetValue(ActiveOutputsProperty, value);
    }

    private static void OnDeviceStatusChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is SetProgramModal control && newValue is ObservableCollection<DeviceTags> newCollection)
        {
            control.ActiveOutputsCollection.ItemsSource = newCollection;
        }
    }

    
    private DeviceTags? _selectedOutput;
    public DeviceTags? SelectedOutput
    {
        get => _selectedOutput;
        set
        {
            _selectedOutput = value;
            OnPropertyChanged();
        }
    }


    public SetProgramModal(AppState appState)
    {
        _appState = appState;
        InitializeComponent();
        ActiveOutputs = new ObservableCollection<DeviceTags>();
        BindingContext = this;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _isVisible = true;
        _appState.DevicesChanged += OnDevicesChanged;
        _appState.MqttConnectionChanged += OnDevicesChanged;
        RefreshChannels();
    }

    protected override void OnDisappearing()
    {
        _isVisible = false;
        _appState.DevicesChanged -= OnDevicesChanged;
        _appState.MqttConnectionChanged -= OnDevicesChanged;
        base.OnDisappearing();
    }

    private void OnDevicesChanged(object sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(RefreshChannels);
    }

    private void RefreshChannels()
    {
        if (_isVisible)
            UpdateSaveState();
    }

    private bool UpdateSaveState()
    {
        var channels = _appState.GetDeviceChannels(DeviceUID);
        ChannelStatus.Text = channels switch
        {
            null => "Waiting for device telemetry.",
            _ when channels.Outputs.Length == 0 => "This device reports no outputs.",
            _ when ActiveOutputs.Any(output => !channels.Outputs.Contains(output)) =>
                    "Remove unavailable outputs before saving.",
            _ => string.Empty
        };
        ChannelStatus.IsVisible = ChannelStatus.Text.Length > 0;
        SaveBtn.IsEnabled = ChannelStatus.Text.Length == 0 && ActiveOutputs.Count > 0;
        return SaveBtn.IsEnabled;
    }

    private async void OnAddOutputClicked(object sender, EventArgs e)
    {
        var completion = new TaskCompletionSource<DeviceTags>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Navigation.PushModalAsync(new AddOutputModal(_appState, completion)
        {
            DeviceUID = DeviceUID
        });

        try
        {
            var result = await completion.Task;
            if (_appState.GetDeviceChannels(DeviceUID)?.Outputs.Contains(result) == true && !ActiveOutputs.Contains(result))
            {
                ActiveOutputs.Add(result);
                ReorderActiveOutputs();
            }

            RefreshChannels();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ReorderActiveOutputs()
    {
        var temp = ActiveOutputs.OrderDescending().ToList();
        ActiveOutputs.Clear();
        foreach (var output in temp)
            ActiveOutputs.Add(output);
    }

    private void OnDeleteOutputClicked(object sender, EventArgs e)
    {
        if (SelectedOutput != null)
        {
            ActiveOutputs.Remove(SelectedOutput.Value);
            SelectedOutput = null;
            RefreshChannels();
        }
	}

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }
    
    private void OnSaveClicked(object sender, EventArgs e)
    {
        if (!UpdateSaveState())
            return;
    }

}
