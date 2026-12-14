namespace Clab.Smart.Relay.App
{
    public sealed partial class WifiSetupPage
    {
        private readonly Picker _brokerRole = new() { Title = "Local role", ItemsSource = new[] { "Client", "Broker" } };
        private readonly Picker _brokerAuth = new() { Title = "Remote authentication",
                ItemsSource = new[] { "Username and password", "Client certificate" }, SelectedIndex = 0 };
        private readonly Entry  _brokerHost = new() { Placeholder = "Remote broker hostname or IP address",
                Keyboard = Keyboard.Url, IsTextPredictionEnabled = false };
        private readonly Entry  _brokerPort = new() { Placeholder = "TLS port", Text = "8883", Keyboard = Keyboard.Numeric };
        private readonly Entry  _brokerUser = new() { Placeholder = "MQTT username", IsTextPredictionEnabled = false };
        private readonly Entry  _brokerPassword = new() { Placeholder = "MQTT password", IsPassword = true };
        private readonly Label  _brokerState    = new() { LineBreakMode = LineBreakMode.WordWrap };
        private readonly Label  _brokerMessage  = new() { LineBreakMode = LineBreakMode.WordWrap };
        private readonly Label  _remoteMessage  = new() { LineBreakMode = LineBreakMode.WordWrap };
        private readonly Button _readBroker     = new() { Text = "Read MQTT settings" };
        private readonly Button _saveRole       = new() { Text = "Save local role" };
        private readonly Button _pickBrokerFile = new() { Text = "Select public CA certificate" };
        private readonly Button _saveRemote     = new() { Text = "Save remote profile" };
        private readonly Button _disableRemote  = new() { Text = "Disable remote profile" };
        private readonly Button _restartRelay   = new() { Text = "Restart relay" };

        private VerticalStackLayout _brokerSettings;
        private FileResult _brokerFile;

        private View CreateBrokerSettings()
        {
            _readBroker.Clicked += async (_, _) => await ChangeBrokerSetupAsync();
            _brokerRole.SelectedIndexChanged += (_, _) => UpdateControls();
            _saveRole.Clicked += async (_, _) => await ChangeBrokerSetupAsync(
                    _brokerRole.SelectedIndex == 1 ? BrokerSetupOperation.LOCAL_BROKER : BrokerSetupOperation.LOCAL_CLIENT);
            _brokerAuth.SelectedIndexChanged += (_, _) =>
            {
                ClearBrokerCredentials();
                UpdateControls();
            };
            _pickBrokerFile.Clicked += async (_, _) =>
            {
                await RunAsync(string.Empty, TimeSpan.FromMinutes(3), async cancellationToken =>
                {
                    var selection = await FilePicker.Default.PickAsync(new PickOptions
                    {
                        PickerTitle = _brokerAuth.SelectedIndex == 1 ? "Select the device certificate ZIP" : "Select the public CA certificate"
                    });
                    cancellationToken.ThrowIfCancellationRequested();
                    if (selection != null)
                        _brokerFile = selection;
                }, _remoteMessage);
            };
            _saveRemote.Clicked += async (_, _) => await ChangeBrokerSetupAsync(
                    _brokerAuth.SelectedIndex == 1 ? BrokerSetupOperation.REMOTE_CERTIFICATE : BrokerSetupOperation.REMOTE_LOGIN);
            _disableRemote.Clicked += async (_, _) => await ChangeBrokerSetupAsync(BrokerSetupOperation.DISABLE_REMOTE);
            _restartRelay.Clicked += async (_, _) => await ChangeBrokerSetupAsync(BrokerSetupOperation.RESTART_RELAY);

            _brokerSettings = new VerticalStackLayout
            {
                Spacing = 16,
                Children =
                {
                    new SettingsCard("MQTT setup", _readBroker, _brokerState, _brokerRole, _saveRole, _restartRelay, _brokerMessage),
                    new SettingsCard("Remote TLS profile", _brokerAuth, _brokerHost, _brokerPort, _brokerUser,
                            _brokerPassword, _pickBrokerFile, _saveRemote, _disableRemote, _remoteMessage)
                }
            };
            return _brokerSettings;
        }

        private async Task ChangeBrokerSetupAsync(BrokerSetupOperation? operation = null)
        {
            if (_devices.SelectedItem is not NearbyRelay relay)
                return;

            var status = operation is BrokerSetupOperation.REMOTE_LOGIN or BrokerSetupOperation.REMOTE_CERTIFICATE or
                    BrokerSetupOperation.DISABLE_REMOTE ? _remoteMessage : _brokerMessage;
            await RunAsync("Connecting via Bluetooth…", TimeSpan.FromMinutes(3), async cancellationToken =>
            {
                if (operation == BrokerSetupOperation.DISABLE_REMOTE &&
                        !await DisplayAlertAsync("Disable remote profile?",
                                "This clears the saved remote endpoint and credentials on the relay. The local role stays the same.",
                                "Disable", "Cancel"))
                {
                    status.Text = "MQTT setup cancelled.";
                    return;
                }
                if (operation == BrokerSetupOperation.RESTART_RELAY &&
                        !await DisplayAlertAsync("Restart relay?",
                                "The relay will disconnect briefly and apply its saved local role on startup.",
                                "Restart", "Cancel"))
                {
                    status.Text = "Restart cancelled.";
                    return;
                }

                byte[] frame = null;
                if (operation is BrokerSetupOperation.REMOTE_LOGIN or BrokerSetupOperation.REMOTE_CERTIFICATE)
                {
                    if (!ushort.TryParse(_brokerPort.Text, out var port) || port == 0)
                        throw new ArgumentException("Enter a TLS port from 1 to 65535.");
                    frame = await BrokerSetupFrame.EncodeProfileAsync(_brokerHost.Text, port, _brokerUser.Text,
                            _brokerPassword.Text, _brokerFile, operation == BrokerSetupOperation.REMOTE_CERTIFICATE, cancellationToken);
                }
                else if (operation.HasValue)
                {
                    frame = BrokerSetupFrame.EncodeCommand(operation.Value);
                }

                var result = await _provisioning.ConfigureBrokerAsync(relay,
                        (configured, pin) => RequestPinAsync(configured, pin, status), frame,
                        () => status.Text = operation == BrokerSetupOperation.RESTART_RELAY
                                ? "Waiting for the relay to confirm the restart…"
                                : "Sending MQTT settings and waiting for the relay to confirm…",
                        cancellationToken);
                if (result == null)
                {
                    status.Text = "MQTT setup cancelled.";
                    return;
                }
                if (result.Result == BrokerSetupResult.RESTARTING)
                {
                    _devices.ItemsSource = null;
                    _status.Text = "Restart confirmed. Wait a few seconds, then scan for the relay again.";
                    return;
                }

                _brokerRole.SelectedIndex = result.SavedBroker ? 1 : 0;
                var bootRole = result.BootBroker ? "Broker" : "Client";
                var savedRole = result.SavedBroker ? "Broker" : "Client";
                var remote = result.RemoteMode switch
                {
                    BrokerSetupOperation.REMOTE_LOGIN       => "Username and password",
                    BrokerSetupOperation.REMOTE_CERTIFICATE => "Client certificate",
                    _                                      => "Disabled"
                };
                _brokerState.Text = $"Active role: {bootRole}\nSaved role: {savedRole}\nSaved remote profile: {remote}";
                if (result.BootBroker != result.SavedBroker)
                    _brokerState.Text += "\nUse Restart relay to apply the saved role.";

                status.Text = operation == null ? "MQTT settings read." : result.Result switch
                {
                    BrokerSetupResult.SAVED          => "MQTT settings saved.",
                    BrokerSetupResult.INVALID        => "The relay rejected the profile. Check the CA, credentials, and certificate key pair.",
                    BrokerSetupResult.STORAGE_FAILED => operation == BrokerSetupOperation.RESTART_RELAY
                            ? "The relay could not schedule the restart." : "The relay could not save the MQTT settings.",
                    _                               => "The relay did not confirm the MQTT settings."
                };
                if (result.Result == BrokerSetupResult.SAVED && operation is (BrokerSetupOperation.REMOTE_LOGIN or
                        BrokerSetupOperation.REMOTE_CERTIFICATE))
                    ClearBrokerCredentials();
            }, status);
        }

        private void ClearBrokerCredentials()
        {
            _brokerPassword.Text = string.Empty;
            _brokerFile = null;
        }

        private void ResetBrokerSettings()
        {
            ClearBrokerCredentials();
            _brokerHost.Text = string.Empty;
            _brokerPort.Text = "8883";
            _brokerUser.Text = string.Empty;
            _brokerRole.SelectedIndex = -1;
            _brokerState.Text = string.Empty;
            _brokerMessage.Text = string.Empty;
            _remoteMessage.Text = string.Empty;
        }

        private void UpdateBrokerControls(bool isIdle, bool hasRelay)
        {
            _brokerSettings.IsVisible = hasRelay;
            _brokerSettings.IsEnabled = isIdle;
            _saveRole.IsEnabled = _brokerRole.SelectedIndex >= 0;
            var useCertificate = _brokerAuth.SelectedIndex == 1;
            _brokerUser.IsVisible = _brokerPassword.IsVisible = !useCertificate;
            _pickBrokerFile.Text = _brokerFile?.FileName ??
                    (useCertificate ? "Select device certificate ZIP" : "Select public CA certificate");
        }
    }
}
