using System.Collections.ObjectModel;

namespace Clab.Smart.Relay.App
{
    public partial class DevicesPage : ContentPage
    {
        public class DeviceInfo
        {
            public string Name          { get; set; }
            public string ModelName     { get; set; }
            public string ModelInitials { get; set; }
            public Color  IsActive      { get; set; }
        }

        private readonly AppState _appState;
        private bool _isDisconnecting;

        public ObservableCollection<DeviceInfo> Items { get; } = new();

        public DevicesPage(AppState appState)
        {
            InitializeComponent();
            _appState = appState;
            BindingContext = this;
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _appState.OnNewDeviceFound += OnDevicesChanged;
            _appState.MqttConnectionChanged += OnDevicesChanged;
            RefreshDevices();
        }

        protected override void OnDisappearing()
        {
            _appState.OnNewDeviceFound -= OnDevicesChanged;
            _appState.MqttConnectionChanged -= OnDevicesChanged;
            base.OnDisappearing();
        }

        private void OnDevicesChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(RefreshDevices);
        }

        private void RefreshDevices()
        {
            var (broker, state) = _appState.MqttConnection;
            var connected = state == MqttConnectionState.CONNECTED;
            BrokerStatus.Text = state switch
            {
                MqttConnectionState.CONNECTED    => $"Connected to {broker.Name} ({broker.Host}:{broker.Port})",
                MqttConnectionState.RECONNECTING => $"Reconnecting to {broker.Name} ({broker.Host}:{broker.Port})…",
                _                                => "No broker connected"
            };
            ConnectBtn.IsEnabled = connected && !_isDisconnecting;

            var selectedUID = (DeviceCollectionView.SelectedItem as DeviceInfo)?.Name;
            Items.Clear();
            foreach (var device in _appState.KnownDevices)
            {
                Items.Add(new DeviceInfo
                {
                    Name          = device.Key,
                    IsActive      = connected ? Colors.Green : Colors.Gray,
                    ModelName     = device.Value.ModelName,
                    ModelInitials = Utils.GetInitials(device.Value.ModelName)
                });
            }

            if (selectedUID != null)
                DeviceCollectionView.SelectedItem = Items.FirstOrDefault(device => device.Name == selectedUID);
        }

        private async void OnConnectClicked(object sender, EventArgs e)
        {
            if (_isDisconnecting || _appState.MqttConnection.State != MqttConnectionState.CONNECTED ||
                    DeviceCollectionView.SelectedItem is not DeviceInfo device || !_appState.KnownDevices.ContainsKey(device.Name))
                return;

            await Shell.Current.GoToAsync($"//DevicePage?deviceUID={device.Name}");
        }

        private async void OnChangeBrokerClicked(object sender, EventArgs e)
        {
            if (_isDisconnecting)
                return;

            _isDisconnecting = true;
            ChangeBrokerBtn.IsEnabled = false;
            ConnectBtn.IsEnabled = false;
            try
            {
                await _appState.MqttDisconnectAsync();
                if (Shell.Current.CurrentPage == this)
                    await Shell.Current.GoToAsync("//ScanPage");
            }
            finally
            {
                _isDisconnecting = false;
                ChangeBrokerBtn.IsEnabled = true;
                RefreshDevices();
            }
        }
    }
}
