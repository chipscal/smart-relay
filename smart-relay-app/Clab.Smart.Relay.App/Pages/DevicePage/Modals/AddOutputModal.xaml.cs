namespace Clab.Smart.Relay.App
{
    public partial class AddOutputModal : ContentPage
    {
        private readonly AppState _appState;
        private readonly TaskCompletionSource<DeviceTags> _completion;
        private DeviceTags? _selectedOutput;
        private bool _isVisible;

        public string DeviceUID { get; init; }
        internal IReadOnlyCollection<DeviceTags> ExcludedOutputs { get; init; } = [];

        public AddOutputModal(AppState appState, TaskCompletionSource<DeviceTags> completion)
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
            if (_selectedOutput is DeviceTags output)
                _completion.TrySetResult(output);
            else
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

            var channels = _appState.GetLiveDeviceChannels(DeviceUID);
            var options = channels?.Outputs.Where(output => !ExcludedOutputs.Contains(output)).ToArray() ?? [];
            ChannelPicker.UpdateOptions(OutputPicker, options, OutputPicker.SelectedItem);
            OutputPicker.IsEnabled = OutputPicker.Items.Count > 0;
            ChannelStatus.Text = channels == null ? "Waiting for device telemetry." : "No additional outputs are available.";
            ChannelStatus.IsVisible = !OutputPicker.IsEnabled;
            OnOutputChanged(this, EventArgs.Empty);
        }

        private void OnOutputChanged(object sender, EventArgs e)
        {
            if (_isVisible)
                SaveBtn.IsEnabled = OutputPicker.SelectedItem is DeviceTags;
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (_selectedOutput.HasValue)
                return;

            if (OutputPicker.SelectedItem is not DeviceTags output ||
                    ExcludedOutputs.Contains(output) || _appState.GetLiveDeviceChannels(DeviceUID)?.Outputs.Contains(output) != true)
            {
                RefreshChannels();
                return;
            }

            _selectedOutput = output;
            await Navigation.PopModalAsync();
        }
    }
}
