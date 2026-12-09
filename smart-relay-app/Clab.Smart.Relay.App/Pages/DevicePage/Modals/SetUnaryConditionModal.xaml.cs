using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetUnaryConditionModal : ContentPage
    {
        private readonly AppState _appState;
        private readonly TaskCompletionSource<DeviceUnaryConditionInfo> _completion;

        private string      _target;
        private DeviceTags? _port;
        private bool        _isVisible;
        private bool        _refreshingChannels;

        public int?                Index    { get; init; }
        public DeviceUnaryOperator Operator { get; set; }
        public double              Value    { get; set; }

        public string Target
        {
            get => _target;
            init => _target = value;
        }

        public DeviceTags? Port
        {
            get => _port;
            init => _port = value;
        }

        public DeviceUnaryOperator[] AllOperatorTags { get; } = Enum.GetValues<DeviceUnaryOperator>();

        public SetUnaryConditionModal(AppState appState, TaskCompletionSource<DeviceUnaryConditionInfo> completion)
        {
            _appState = appState;
            _completion = completion;
            InitializeComponent();
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            BindingContext = this;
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
            _completion.TrySetCanceled();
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
                var channels = _appState.GetDeviceChannels(_target);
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
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            _completion.TrySetCanceled();
            await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (_port is not DeviceTags port || _appState.GetDeviceChannels(_target)?.Inputs.Contains(port) != true)
            {
                RefreshChannels();
                return;
            }

            if (_completion.TrySetResult(new DeviceUnaryConditionInfo
            {
                Index    = Index,
                Operator = Operator,
                Port     = port,
                Target   = _target,
                Value    = Value
            }))
            {
                await Navigation.PopModalAsync();
            }
        }
    }
}
