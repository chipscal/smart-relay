using System.Globalization;

namespace Clab.Smart.Relay.App
{
    public partial class MainPage : ContentPage
    {
        private readonly AppState _appState;
        private bool _isConnecting;

        public MainPage(AppState appState)
        {
            _appState = appState;
            InitializeComponent();
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            if (_isConnecting)
                return;

            var (broker, state) = _appState.MqttConnection;
            SetStatus(state == MqttConnectionState.CONNECTED && broker?.IsManual == true
                    ? $"Connected to {broker.Endpoint}" : string.Empty);
        }

        private void OnTlsToggled(object sender, ToggledEventArgs e)
        {
            if (PortEntry == null || PrivateCaRow == null || SaveRemoteRow == null)
                return;

            var previousDefault = e.Value ? "1883" : "8883";
            if (string.IsNullOrWhiteSpace(PortEntry.Text) || PortEntry.Text.Trim() == previousDefault)
                PortEntry.Text = e.Value ? "8883" : "1883";
            PrivateCaRow.IsVisible = e.Value;
            SaveRemoteRow.IsVisible = e.Value;
        }

        private async void OnConnectClicked(object sender, EventArgs e)
        {
            if (_isConnecting)
                return;

            if (!ManualBrokerProfile.TryNormalizeHost(HostEntry.Text, out var host))
            {
                SetStatus("Enter a broker hostname or IP address.");
                HostEntry.Focus();
                return;
            }

            if (!int.TryParse(PortEntry.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                    port is < 1 or > 65535)
            {
                SetStatus("Enter a port from 1 to 65535.");
                PortEntry.Focus();
                return;
            }

            var username = UsernameEntry.Text;
            var password = PasswordEntry.Text;
            if (string.IsNullOrEmpty(username) != string.IsNullOrEmpty(password))
            {
                SetStatus("Enter both username and password, or leave both empty.");
                return;
            }

            var useTls = TlsSwitch.IsToggled;
            _isConnecting = true;
            SetFormEnabled(false);
            try
            {
                string trustedCa = null;
                if (useTls && PrivateCaSwitch.IsToggled)
                {
                    trustedCa = await BrokerCertificateAuthority.GetTrustedCertificateAsync();
                    if (trustedCa == null)
                    {
                        SetStatus("Create the private CA or import its public certificate in Admin first.");
                        return;
                    }
                }

                var profile = new ManualBrokerProfile(host, port, username, password, useTls, trustedCa);
                var broker = profile.CreateBroker();
                SetStatus($"Connecting to {broker.Endpoint}…");
                if (!await _appState.MqttConnectAsync(broker, profile.Username, profile.Password))
                {
                    SetStatus($"Could not connect to {broker.Endpoint}. Check the endpoint, credentials and TLS settings.");
                    return;
                }

                SetStatus($"Connected to {broker.Endpoint}");
                PasswordEntry.Text = string.Empty;
                if (useTls && SaveRemoteSwitch.IsToggled)
                {
                    try
                    {
                        await profile.SaveLastRemoteAsync();
                    }
                    catch (Exception)
                    {
                        if (Shell.Current.CurrentPage == this)
                            await DisplayAlertAsync("Remote broker", "Connected, but the broker could not be saved in secure storage.", "Close");
                    }
                }

                if (Shell.Current.CurrentPage == this)
                    await Shell.Current.GoToAsync(AppShell.DevicesRoute);
            }
            catch (Exception)
            {
                SetStatus("Could not complete the broker connection.");
            }
            finally
            {
                _isConnecting = false;
                SetFormEnabled(true);
            }
        }

        private void SetFormEnabled(bool enabled)
        {
            ScanBtn.IsEnabled = ConnectBtn.IsEnabled = HostEntry.IsEnabled = PortEntry.IsEnabled =
                    TlsSwitch.IsEnabled = PrivateCaSwitch.IsEnabled = UsernameEntry.IsEnabled = PasswordEntry.IsEnabled = enabled;
            SaveRemoteSwitch.IsEnabled = enabled;
        }

        private void SetStatus(string message)
        {
            ConnectionStatus.Text = message;
            ConnectionStatus.IsVisible = message.Length > 0;
        }

        private async void OnScanClicked(object sender, EventArgs e)
        {
            await Shell.Current.GoToAsync(AppShell.ScanRoute);
        }
    }
}
