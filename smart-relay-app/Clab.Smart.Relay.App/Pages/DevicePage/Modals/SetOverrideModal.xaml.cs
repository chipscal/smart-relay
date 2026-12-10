using System.Collections.ObjectModel;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetOverrideModal : ContentPage
    {
        public sealed class Output(DeviceTags tag, bool? applied) : BindableObject
        {
            public DeviceTags Tag       { get; } = tag;
            public bool?      Applied   { get; } = applied;
            public bool       Requested { get; set; } = applied == true;

            public string Name => HumanInteractions.ConvertTagToHuman(Tag);
            public string AppliedText => Applied switch
            {
                true  => "Override applied",
                false => "Override released",
                null  => "Applied override unknown"
            };

            public string ReportedState { get; private set; }

            internal void UpdateReportedState(string value)
            {
                var text = value switch
                {
                    "on"  => "Reported output on",
                    "off" => "Reported output off",
                    _     => "Reported output unknown"
                };
                if (ReportedState == text)
                    return;

                ReportedState = text;
                OnPropertyChanged(nameof(ReportedState));
            }
        }

        private readonly AppState _appState;
        private readonly Device   _device;

        private CancellationTokenSource _lifetime;
        private string                  _appliedValue;
        private string                  _notice;
        private bool                    _hasReadOverride;
        private bool                    _isReading;
        private bool                    _isSaving;

        public string DeviceUID { get; }
        public string ModelName { get; }
        public ObservableCollection<Output> Outputs { get; } = new();

        public SetOverrideModal(AppState appState, Device device)
        {
            _appState = appState;
            _device = device;
            DeviceUID = device.DeviceUID;
            ModelName = device.GetSnapshot().ModelName;

            InitializeComponent();
            BindingContext = this;
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _lifetime = new CancellationTokenSource();
            _device.OnTelemetryUpdate += OnDeviceChanged;
            _device.OnPropertyChanged += OnDeviceChanged;
            _appState.MqttConnectionChanged += OnDeviceChanged;
            _ = ReadOverrideAsync(_lifetime);
        }

        protected override void OnDisappearing()
        {
            _device.OnTelemetryUpdate -= OnDeviceChanged;
            _device.OnPropertyChanged -= OnDeviceChanged;
            _appState.MqttConnectionChanged -= OnDeviceChanged;

            var lifetime = _lifetime;
            _lifetime = null;
            _isReading = false;
            _isSaving = false;
            _hasReadOverride = false;
            lifetime?.Cancel();
            lifetime?.Dispose();
            base.OnDisappearing();
        }

        private void OnDeviceChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(Refresh);
        }

        private void Refresh()
        {
            if (_lifetime == null)
                return;

            var snapshot = _device.GetSnapshot();
            var channels = _device.GetChannels()?.Outputs ?? [];
            var applied = DevicePortStatus.FromEncodedOverride(GetOverrideValue(snapshot));
            var appliedValue = applied == null ? null : Convert.ToBase64String(applied.Serialize());
            if (_appliedValue != appliedValue || !Outputs.Select(output => output.Tag).SequenceEqual(channels))
            {
                if (!_isSaving && Outputs.Any(output => output.Requested != (output.Applied == true)))
                    _notice = "The applied override or available outputs changed. Review the selections.";

                _appliedValue = appliedValue;
                var active = applied?.ActiveLatch.Concat(applied.ActiveRelay).ToHashSet();
                Outputs.Clear();
                foreach (var tag in channels)
                    Outputs.Add(new Output(tag, active?.Contains(tag)));
            }

            foreach (var output in Outputs)
                output.UpdateReportedState(snapshot.Telemetry.FirstOrDefault(property => property.Tag == output.Tag)?.Value);

            UpdateControls();
        }

        private void UpdateControls()
        {
            var connected = _appState.CanOpenDevice(_device);
            if (!connected)
                _hasReadOverride = false;

            var editing = connected && !_isReading && !_isSaving && _hasReadOverride && _appliedValue != null && Outputs.Count > 0;
            OutputsList.IsEnabled = editing;
            SaveBtn.IsEnabled = editing;
            CancelBtn.IsEnabled = !_isSaving;
            ReadBtn.IsVisible = connected && !_isReading && !_isSaving && (!_hasReadOverride || _appliedValue == null);
            StatusLabel.Text = !connected ? "Device connection unavailable." :
                    _isSaving ? "Waiting for device confirmation…" :
                    _isReading ? "Reading the applied override…" :
                    _notice ?? (Outputs.Count == 0 ? "No outputs reported." :
                            !_hasReadOverride || _appliedValue == null ? "Read the applied override before saving." : string.Empty);
            StatusLabel.IsVisible = StatusLabel.Text.Length > 0;
        }

        private static string GetOverrideValue(DeviceSnapshot snapshot)
        {
            return snapshot.Properties.FirstOrDefault(property => property.Tag == DeviceTags.OVERRIDE)?.Value;
        }

        private async Task ReadOverrideAsync(CancellationTokenSource lifetime)
        {
            if (_isReading || _isSaving)
                return;

            _isReading = true;
            _hasReadOverride = false;
            _notice = null;
            Refresh();

            var received = _appState.CanOpenDevice(_device) &&
                    await _device.TryQueryProperty(DeviceTags.OVERRIDE, lifetime.Token);
            if (_lifetime != lifetime)
                return;

            _isReading = false;
            _hasReadOverride = received && DevicePortStatus.FromEncodedOverride(GetOverrideValue(_device.GetSnapshot())) != null;
            if (!_hasReadOverride)
                _notice = "Could not read the applied override. Try reading it again.";

            Refresh();
        }

        private async void OnReadClicked(object sender, EventArgs e)
        {
            if (_lifetime != null)
                await ReadOverrideAsync(_lifetime);
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            if (!_isSaving)
                await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            var lifetime = _lifetime;
            if (lifetime == null || _isReading || _isSaving || !_hasReadOverride)
                return;

            var channels = _device.GetChannels()?.Outputs ?? [];
            var current = DevicePortStatus.FromEncodedOverride(GetOverrideValue(_device.GetSnapshot()));
            if (!_appState.CanOpenDevice(_device) || current == null || Convert.ToBase64String(current.Serialize()) != _appliedValue ||
                    channels.Length == 0 || !Outputs.Select(output => output.Tag).SequenceEqual(channels) ||
                    !_device.Properties.TryGetValue(DeviceTags.OVERRIDE, out var property))
            {
                Refresh();
                return;
            }

            var selected = Outputs.Where(output => output.Requested).Select(output => output.Tag).ToArray();
            var desired = new DevicePortStatus
            {
                ActiveLatch = selected.Where(tag => tag >= DeviceTags.LATCH1 && tag <= DeviceTags.LATCH32),
                ActiveRelay = selected.Where(tag => tag >= DeviceTags.RELAY1 && tag <= DeviceTags.RELAY32)
            };

            _isSaving = true;
            _notice = null;
            UpdateControls();
            var confirmed = await property.TrySetAsync(Convert.ToBase64String(desired.Serialize()), lifetime.Token);
            if (_lifetime != lifetime)
                return;

            if (confirmed)
                await Navigation.PopModalAsync();
            else
            {
                _isSaving = false;
                _notice = "The device did not confirm the override. Check the connection and try again.";
                Refresh();
            }
        }
    }
}
