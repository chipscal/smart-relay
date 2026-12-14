using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;

namespace Clab.Smart.Relay.App
{
    public partial class DevicesPage : ContentPage
    {
        public class DeviceInfo(Device device) : INotifyPropertyChanged
        {
            internal Device Device { get; } = device;

            public string Name          => Device.DeviceUID;
            public string ModelName     { get; private set; }
            public string ModelInitials { get; private set; }
            public string Status       { get; private set; }
            public Color  StatusColor  { get; private set; } = Colors.Gray;

            public event PropertyChangedEventHandler PropertyChanged;

            internal void Refresh(string status, bool active)
            {
                var modelName = Device.ModelName;
                if (ModelName != modelName)
                {
                    ModelName = modelName;
                    ModelInitials = Utils.GetInitials(modelName);
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ModelName)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ModelInitials)));
                }

                if (Status != status)
                {
                    Status = status;
                    StatusColor = active ? Colors.Green : Colors.Gray;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusColor)));
                }
            }
        }

        // Allow two default 60-second telemetry intervals and a margin for delivery.
        private static readonly TimeSpan TelemetryFreshness = TimeSpan.FromSeconds(150);

        private readonly AppState         _appState;
        private readonly IDispatcherTimer _availabilityTimer;

        private bool _isVisible;
        private bool _isOpening;
        private bool _isDisconnecting;

        public ObservableCollection<DeviceInfo> Items { get; } = new();

        public DevicesPage(AppState appState)
        {
            InitializeComponent();
            _appState = appState;
            _availabilityTimer = Dispatcher.CreateTimer();
            _availabilityTimer.Interval = TimeSpan.FromSeconds(5);
            _availabilityTimer.Tick += (_, _) => RefreshDevices();

            BindingContext = this;
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _isVisible = true;
            _appState.DevicesChanged += OnDevicesChanged;
            _appState.MqttConnectionChanged += OnDevicesChanged;
            RefreshDevices();
            _availabilityTimer.Start();
        }

        protected override void OnDisappearing()
        {
            _isVisible = false;
            _availabilityTimer.Stop();
            _appState.DevicesChanged -= OnDevicesChanged;
            _appState.MqttConnectionChanged -= OnDevicesChanged;
            base.OnDisappearing();
        }

        private void OnDevicesChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(RefreshDevices);
        }

        private void RefreshDevices()
        {
            if (!_isVisible)
                return;

            var (broker, state, connectedAt, devices) = _appState.GetDeviceListSnapshot();
            var connected = state == MqttConnectionState.CONNECTED;
            BrokerStatus.Text = state switch
            {
                MqttConnectionState.CONNECTED    => $"Connected to {broker.ConnectionDisplay}",
                MqttConnectionState.RECONNECTING => $"Reconnecting to {broker.ConnectionDisplay}…",
                _                                => "No broker connected"
            };
            var currentDevices = devices.ToHashSet();
            for (int k = Items.Count - 1; k >= 0; k--)
            {
                if (currentDevices.Contains(Items[k].Device))
                    continue;

                if (ReferenceEquals(DeviceCollectionView.CurrentSelection, Items[k]))
                    DeviceCollectionView.CurrentSelection = null;

                Items.RemoveAt(k);
            }

            var rows = Items.ToDictionary(row => row.Device);
            var now = Stopwatch.GetTimestamp();
            foreach (var device in devices)
            {
                var lastTelemetry = device.LastTelemetryTimestamp;
                var hasCurrentTelemetry = connected && lastTelemetry != 0 && lastTelemetry >= connectedAt;
                var active = hasCurrentTelemetry && Stopwatch.GetElapsedTime(lastTelemetry, now) < TelemetryFreshness;
                var status = (connected, hasCurrentTelemetry, active) switch
                {
                    (false, _, _)  => "Waiting for connection",
                    (_, false, _) when device.LastSeen is { } lastSeen => $"Last seen {lastSeen.LocalDateTime:g}",
                    (_, false, _)  => "Waiting for telemetry",
                    (_, _, false)  => "No recent telemetry",
                    _              => "Active"
                };

                if (rows.TryGetValue(device, out var row))
                    row.Refresh(status, active);
                else
                {
                    row = new DeviceInfo(device);
                    row.Refresh(status, active);
                    Items.Add(row);
                }
            }

            UpdateSelection();
        }

        private void OnDeviceSelectionChanged(object sender, EventArgs e)
        {
            if (_isVisible)
                UpdateSelection();
        }

        private bool CanOpenSelection(DeviceInfo row)
        {
            return _isVisible && !_isOpening && !_isDisconnecting && row != null &&
                    Items.Contains(row) && _appState.CanViewDevice(row.Device);
        }

        private void UpdateSelection()
        {
            var row = DeviceCollectionView.CurrentSelection as DeviceInfo;
            ConnectBtn.IsEnabled = CanOpenSelection(row);
            ConnectBtn.Text = row != null && !_appState.CanOpenDevice(row.Device) ? "View last known state" : "Connect";
            ChangeBrokerBtn.IsEnabled = !_isOpening && !_isDisconnecting;
        }

        private async void OnConnectClicked(object sender, EventArgs e)
        {
            var row = DeviceCollectionView.CurrentSelection as DeviceInfo;
            if (!CanOpenSelection(row))
                return;

            _isOpening = true;
            UpdateSelection();
            try
            {
                await Shell.Current.GoToAsync($"{AppShell.DeviceRoute}?deviceUID={Uri.EscapeDataString(row.Name)}");
            }
            finally
            {
                _isOpening = false;
                UpdateSelection();
            }
        }

        private async void OnChangeBrokerClicked(object sender, EventArgs e)
        {
            if (_isOpening || _isDisconnecting)
                return;

            _isDisconnecting = true;
            UpdateSelection();
            try
            {
                await _appState.MqttDisconnectAsync();
                if (Shell.Current.CurrentPage == this)
                    await Shell.Current.GoToAsync(AppShell.ScanRoute);
            }
            finally
            {
                _isDisconnecting = false;
                UpdateSelection();
                RefreshDevices();
            }
        }
    }
}
