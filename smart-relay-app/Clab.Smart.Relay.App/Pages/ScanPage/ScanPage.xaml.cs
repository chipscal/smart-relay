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
        private int _profileLoad;
        private ManualBrokerProfile _remoteProfile;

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
            _ = LoadRemoteBrokerAsync();
        }

        protected override void OnDisappearing()
        {
            _timer.Stop();
            _profileLoad++;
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

                var selectedBroker = BrokerCollectionView.CurrentSelection as BrokerInfo;
                Items.Clear();
                foreach (var broker in brokers.OrderBy(broker => broker.Name))
                    Items.Add(broker);

                if (selectedBroker != null)
                    BrokerCollectionView.CurrentSelection = Items.FirstOrDefault(broker =>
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
                MqttConnectionState.CONNECTING   => $"Connecting to {broker.ConnectionDisplay}…",
                MqttConnectionState.CONNECTED    => $"Connected to {broker.ConnectionDisplay}",
                MqttConnectionState.RECONNECTING => $"Reconnecting to {broker.ConnectionDisplay}…",
                MqttConnectionState.FAILED       => $"Could not connect to {broker.ConnectionDisplay}. Try again.",
                _                                => string.Empty
            };
            ConnectionStatus.IsVisible = ConnectionStatus.Text.Length > 0;
        }

        private async void OnConnectClicked(object sender, EventArgs e)
        {
            if (BrokerCollectionView.CurrentSelection is BrokerInfo broker)
                await ConnectAsync(broker, UsernameEntry.Text, PasswordEntry.Text);
        }

        private async Task LoadRemoteBrokerAsync()
        {
            var load = ++_profileLoad;
            SetRemoteBroker(null);
            try
            {
                var profile = await ManualBrokerProfile.LoadLastRemoteAsync();
                if (_profileLoad == load)
                    SetRemoteBroker(profile);
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Saved broker could not be read ({exception.GetType().Name}).");
            }
        }

        private void SetRemoteBroker(ManualBrokerProfile profile)
        {
            _remoteProfile = profile;
            RemoteBrokerEndpoint.Text = profile?.CreateBroker().Endpoint;
            RemoteBrokerCard.IsVisible = profile != null;
        }

        private async void OnConnectRemoteClicked(object sender, EventArgs e)
        {
            if (_remoteProfile is { } profile)
                await ConnectAsync(profile.CreateBroker(), profile.Username, profile.Password);
        }

        private async void OnForgetRemoteClicked(object sender, EventArgs e)
        {
            if (_isConnecting)
                return;

            try
            {
                ManualBrokerProfile.ForgetLastRemote();
                SetRemoteBroker(null);
            }
            catch (Exception)
            {
                await DisplayAlertAsync("Remote broker", "Could not remove the saved broker.", "Close");
            }
        }

        private async Task ConnectAsync(BrokerInfo broker, string username, string password)
        {
            if (_isConnecting)
                return;

            _isConnecting = true;
            ConnectBtn.IsEnabled = ConnectRemoteBtn.IsEnabled = ForgetRemoteBtn.IsEnabled =
                    BrokerCollectionView.IsEnabled = false;
            try
            {
                var connected = await _appState.MqttConnectAsync(broker, username, password);
                if (connected && Shell.Current.CurrentPage == this)
                    await Shell.Current.GoToAsync(AppShell.DevicesRoute);
            }
            finally
            {
                _isConnecting = false;
                ConnectBtn.IsEnabled = ConnectRemoteBtn.IsEnabled = ForgetRemoteBtn.IsEnabled =
                        BrokerCollectionView.IsEnabled = true;
                UpdateConnectionStatus();
            }
        }
    }
}
