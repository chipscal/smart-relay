namespace Clab.Smart.Relay.App
{
    public partial class AddOutputModal : ContentPage
    {
        private readonly AppState _appState;
        private readonly TaskCompletionSource<DeviceTags> _completion;
        private bool _isVisible;

        public string DeviceUID { get; init; }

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

            var channels = _appState.GetDeviceChannels(DeviceUID);
            ChannelPicker.UpdateOptions(OutputPicker, channels?.Outputs ?? [], OutputPicker.SelectedItem);
            OutputPicker.IsEnabled = OutputPicker.Items.Count > 0;
            ChannelStatus.Text = channels == null ? "Waiting for device telemetry." : "This device reports no outputs.";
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
            _completion.TrySetCanceled();
            await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (OutputPicker.SelectedItem is not DeviceTags output ||
                    _appState.GetDeviceChannels(DeviceUID)?.Outputs.Contains(output) != true)
            {
                RefreshChannels();
                return;
            }

            if (_completion.TrySetResult(output))
                await Navigation.PopModalAsync();
        }
    }
}
