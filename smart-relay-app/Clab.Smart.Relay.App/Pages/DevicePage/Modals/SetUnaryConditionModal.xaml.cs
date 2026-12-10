using System.Globalization;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetUnaryConditionModal : ContentPage
    {
        private readonly AppState _appState;
        private readonly TaskCompletionSource<DeviceUnaryConditionInfo> _completion;
        private readonly int _index;
        private readonly DeviceUnaryConditionInfo _existing;

        private string      _target;
        private DeviceTags? _port;
        private DeviceUnaryConditionInfo _result;
        private bool        _isVisible;
        private bool        _refreshingChannels;

        public DeviceUnaryOperator[] AllOperatorTags { get; } = Enum.GetValues<DeviceUnaryOperator>()
                .Where(operation => operation != DeviceUnaryOperator.NOPE).ToArray();

        internal SetUnaryConditionModal(AppState appState, TaskCompletionSource<DeviceUnaryConditionInfo> completion,
                string deviceUID, int index, DeviceUnaryConditionInfo existing)
        {
            _appState = appState;
            _completion = completion;
            _index = index;
            _existing = existing;
            _target = existing?.Target ?? deviceUID;
            _port = existing?.Port;
            InitializeComponent();
            BindingContext = this;
            OperatorPicker.SelectedItem = existing?.Operator ?? DeviceUnaryOperator.EQ;
            ValueEntry.Text = existing?.GetDisplayValue().ToString(CultureInfo.CurrentCulture) ?? "0";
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
            if (_result == null)
                _completion.TrySetCanceled();
            else
                _completion.TrySetResult(_result);
            base.OnDisappearing();
        }

        private void OnDevicesChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(RefreshChannels);
        }

        private void RefreshChannels()
        {
            if (!_isVisible)
                return;

            _refreshingChannels = true;
            try
            {
                var sources = _appState.KnownDevices.Keys.ToHashSet();
                if (_target != null)
                    sources.Add(_target);

                ChannelPicker.UpdateOptions(SourcePicker, sources.Order().ToArray(), _target);
                var channels = _appState.GetLiveDeviceChannels(_target);
                var previousPort = _port;
                ChannelPicker.UpdateOptions(InputPicker, channels?.Inputs ?? [], _port);
                if (channels != null)
                    _port = InputPicker.SelectedItem as DeviceTags?;

                InputPicker.IsEnabled = InputPicker.Items.Count > 0;
                SaveBtn.IsEnabled = InputPicker.SelectedItem is DeviceTags;

                InputStatus.Text = channels switch
                {
                    null when _target == null => "Select the source device.",
                    null when !_appState.KnownDevices.ContainsKey(_target) => "Source device unknown in this broker session.",
                    null => "Waiting for source device telemetry.",
                    _ when !InputPicker.IsEnabled => "The source device reports no inputs.",
                    _ when previousPort.HasValue && !_port.HasValue => "The saved input is unavailable. Select another input.",
                    _ => string.Empty
                };
                InputStatus.IsVisible = InputStatus.Text.Length > 0;
                UpdateValueLabel();
            }
            finally
            {
                _refreshingChannels = false;
            }
        }

        private void OnSourceChanged(object sender, EventArgs e)
        {
            if (!_isVisible || _refreshingChannels)
                return;

            _target = SourcePicker.SelectedItem as string;
            _port = null;
            RefreshChannels();
        }

        private void OnInputChanged(object sender, EventArgs e)
        {
            if (!_isVisible || _refreshingChannels)
                return;

            _port = InputPicker.SelectedItem as DeviceTags?;
            SaveBtn.IsEnabled = _port.HasValue;
            if (_port.HasValue)
                InputStatus.IsVisible = false;
            UpdateValueLabel();
        }

        private void OnOperatorChanged(object sender, EventArgs e)
        {
            if (_isVisible)
                UpdateValueLabel();
        }

        private void UpdateValueLabel()
        {
            ValueLabel.Text = (DeviceUnaryCondition.IsTemperature(_port), OperatorPicker.SelectedItem) switch
            {
                (true, DeviceUnaryOperator.CHANGE) => "Temperature change (°C)",
                (true, _)                          => "Temperature (°C)",
                _                                  => "Value"
            };
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (_result != null)
                return;

            if (_port is not DeviceTags port || _appState.GetLiveDeviceChannels(_target)?.Inputs.Contains(port) != true)
            {
                RefreshChannels();
                return;
            }

            var valueText = ValueEntry.Text;
            if (OperatorPicker.SelectedItem is not DeviceUnaryOperator operation ||
                    (!double.TryParse(valueText, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) &&
                     !double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out value)))
            {
                ValueStatus.Text = "Select an operator and enter a valid number.";
                ValueStatus.IsVisible = true;
                return;
            }

            var wireValue = _existing != null && _existing.Port == port && _existing.Operator == operation &&
                    _existing.GetDisplayValue() == value
                    ? _existing.Value
                    : DeviceUnaryCondition.ToWireValue(port, operation, value);
            if (!float.IsFinite((float)wireValue))
            {
                ValueStatus.Text = "Enter a valid number within the relay's supported range.";
                ValueStatus.IsVisible = true;
                return;
            }

            _result = new DeviceUnaryConditionInfo
            {
                Index    = _index,
                Operator = operation,
                Port     = port,
                Target   = _target,
                Value    = wireValue
            };
            await Navigation.PopModalAsync();
        }
    }
}
