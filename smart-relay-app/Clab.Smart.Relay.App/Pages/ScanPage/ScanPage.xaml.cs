using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Sockets;

namespace Clab.Smart.Relay.App
{
    public partial class ScanPage : ContentPage
    {
        private readonly AppState         _appState;
        private readonly IDispatcherTimer _timer;

        private bool _isConnecting;
        private bool _isScanning;

        public ObservableCollection<BrokerInfo> Items { get; } = new();

        public ScanPage(AppState appState)
        {
            InitializeComponent();

            _appState = appState;
            _timer = Dispatcher.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(15);
            _timer.Tick += async (_, _) => await ScanBrokersAsync();

            BindingContext = this;
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();

            _appState.MqttConnectionChanged += OnConnectionChanged;
            UpdateConnectionStatus();
            _timer.Start();
            _ = ScanBrokersAsync();
        }

        protected override void OnDisappearing()
        {
            _timer.Stop();
            _appState.MqttConnectionChanged -= OnConnectionChanged;

            base.OnDisappearing();
        }

        private async Task ScanBrokersAsync()
        {
            if (_isScanning || _isConnecting)
                return;

            _isScanning = true;
            try
            {
                using var discoveryClient = new DiscoveryServiceClient();
                var brokers = await discoveryClient.FindBrokers(600, CancellationToken.None);
                if (_isConnecting || !_timer.IsRunning)
                    return;

                var selectedBroker = BrokerCollectionView.SelectedItem as BrokerInfo;
                Items.Clear();
                foreach (var broker in brokers.OrderBy(broker => broker.Name))
                    Items.Add(broker);

                if (selectedBroker != null)
                    BrokerCollectionView.SelectedItem = Items.FirstOrDefault(broker =>
                            Equals(broker.Host, selectedBroker.Host) && broker.Port == selectedBroker.Port);
            }
            catch (SocketException exception)
            {
                Debug.WriteLine($"Broker discovery failed with socket error {exception.SocketErrorCode}.");
            }
            finally
            {
                _isScanning = false;
            }
        }

        private void OnConnectionChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(UpdateConnectionStatus);
        }

        private void UpdateConnectionStatus()
        {
            var (broker, state) = _appState.MqttConnection;
            ConnectionStatus.Text = state switch
            {
                MqttConnectionState.CONNECTING   => $"Connecting to {broker.Name} ({broker.Host}:{broker.Port})…",
                MqttConnectionState.CONNECTED    => $"Connected to {broker.Name} ({broker.Host}:{broker.Port})",
                MqttConnectionState.RECONNECTING => $"Reconnecting to {broker.Name} ({broker.Host}:{broker.Port})…",
                MqttConnectionState.FAILED       => $"Could not connect to {broker.Name} ({broker.Host}:{broker.Port}). Try again.",
                _                                => string.Empty
            };
            ConnectionStatus.IsVisible = ConnectionStatus.Text.Length > 0;
        }

        private async void OnConnectClicked(object sender, EventArgs e)
        {
            if (_isConnecting || BrokerCollectionView.SelectedItem is not BrokerInfo broker)
                return;

            _isConnecting = true;
            ConnectBtn.IsEnabled = false;
            BrokerCollectionView.IsEnabled = false;
            try
            {
                var connected = await _appState.MqttConnectAsync(broker, UsernameEntry.Text, PasswordEntry.Text);
                if (connected && Shell.Current.CurrentPage == this)
                    await Shell.Current.GoToAsync("//DevicesPage");
            }
            finally
            {
                _isConnecting = false;
                ConnectBtn.IsEnabled = true;
                BrokerCollectionView.IsEnabled = true;
                UpdateConnectionStatus();
            }
        }
    }
}
