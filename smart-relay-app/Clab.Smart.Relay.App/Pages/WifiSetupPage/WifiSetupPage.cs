using System.Security.Cryptography;

namespace Clab.Smart.Relay.App
{
    public sealed partial class WifiSetupPage : ContentPage
    {
        private readonly WifiProvisioning _provisioning = new();
        private readonly Picker  _devices  = new() { Title = "Select a nearby relay" };
        private readonly Entry   _network  = new() { Placeholder = "Network name (SSID)", IsTextPredictionEnabled = false };
        private readonly Entry   _password = new() { Placeholder = "Wi-Fi password", IsPassword = true };
        private readonly Button  _scan     = new() { Text = "Scan nearby relays" };
        private readonly Button  _apply    = new() { Text = "Save Wi-Fi settings" };
        private readonly Button  _time    = new() { Text = "Set fallback time server" };
        private readonly Button  _pin      = new() { Text = "Show saved Bluetooth PIN" };
        private readonly Label   _status   = new() { LineBreakMode = LineBreakMode.WordWrap };
        private readonly Label   _timeStatus = new() { LineBreakMode = LineBreakMode.WordWrap };
        private CancellationTokenSource _work;

        public WifiSetupPage()
        {
            _devices.ItemDisplayBinding = new Binding(nameof(NearbyRelay.DeviceUID));
            _devices.SelectedIndexChanged += (_, _) =>
            {
                ResetBrokerSettings();
                ResetFirmwareStatus();
                UpdateControls();
            };
            _scan.Clicked += OnScanClicked;
            _apply.Clicked += OnApplyClicked;
            _time.Clicked += OnSetTimeServerClicked;
            _pin.Clicked += OnShowPinClicked;

            var form = new VerticalStackLayout
            {
                Padding = new Thickness(24),
                Spacing = 16,
                MaximumWidthRequest = 520,
                Children =
                {
                    new SettingsCard("Wi-Fi and Bluetooth", _scan, _devices, _network, _password, _apply, _pin, _status),
                    new SettingsCard("Time server", _time, _timeStatus),
                    CreateBrokerSettings(),
                    CreateFirmwareSettings()
                }
            };
            Content = new ScrollView { Content = form };
            UpdateControls();
        }

        protected override void OnDisappearing()
        {
            _work?.Cancel();
            _password.Text = string.Empty;
            ClearBrokerCredentials();
            base.OnDisappearing();
        }

        private async void OnScanClicked(object sender, EventArgs e)
        {
            await RunAsync("Scanning for nearby relays…", TimeSpan.FromSeconds(15), async cancellationToken =>
            {
                _devices.ItemsSource = null;
                var devices = await _provisioning.ScanAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _devices.ItemsSource = devices;
                if (devices.Length == 1)
                    _devices.SelectedIndex = 0;

                _status.Text = devices.Length == 0 ? "No relays found. Move closer and scan again." : "Select a relay and enter its Wi-Fi settings.";
            });
        }

        private async void OnApplyClicked(object sender, EventArgs e)
        {
            if (_devices.SelectedItem is not NearbyRelay relay)
                return;

            await RunAsync("Connecting via Bluetooth…", TimeSpan.FromMinutes(3), async cancellationToken =>
            {
                var (network, password) = WifiProvisioning.EncodeCredentials(_network.Text, _password.Text);
                var awaitingResult = false;
                try
                {
                    var result = await _provisioning.ApplyAsync(relay, network, password, RequestPinAsync, () =>
                    {
                        awaitingResult = true;
                        _status.Text = "Testing the Wi-Fi connection…";
                    }, cancellationToken);

                    _status.Text = result switch
                    {
                        WifiSetupResult.SAVED          => "Wi-Fi settings saved. The relay is restarting. Scan again before making another change.",
                        WifiSetupResult.NETWORK_FAILED => "The relay could not join the network. The previous settings were kept.",
                        WifiSetupResult.STORAGE_FAILED => "The relay could not save the settings. The previous settings were kept.",
                        _                              => "Wi-Fi setup cancelled."
                    };
                    if (result == WifiSetupResult.SAVED)
                    {
                        _password.Text = string.Empty;
                        _devices.ItemsSource = null;
                    }
                }
                catch (Exception exception) when (awaitingResult)
                {
                    System.Diagnostics.Debug.WriteLine($"Wi-Fi setup confirmation failed with {exception.GetType().Name}.");
                    _status.Text = "The relay did not confirm the result. Scan again and check its Wi-Fi connection before retrying.";
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(password);
                }
            });
        }

        private async void OnShowPinClicked(object sender, EventArgs e)
        {
            if (_devices.SelectedItem is not NearbyRelay relay)
                return;

            await RunAsync(string.Empty, TimeSpan.FromSeconds(30), async _ =>
            {
                var pin = await _provisioning.GetStoredPinAsync(relay.DeviceUID);
                if (pin == null)
                    _status.Text = "This installation has no saved PIN for the selected relay.";
                else
                    await DisplayAlertAsync("Saved Bluetooth PIN", pin, "Close");
            });
        }

        private async void OnSetTimeServerClicked(object sender, EventArgs e)
        {
            if (_devices.SelectedItem is not NearbyRelay relay)
                return;

            await RunAsync("Connecting via Bluetooth…", TimeSpan.FromMinutes(3), async cancellationToken =>
            {
                var result = await _provisioning.ApplyAsync(relay, null, null,
                        (configured, pin) => RequestPinAsync(configured, pin, _timeStatus),
                        () => _timeStatus.Text = "Waiting for the relay to save the time server…", cancellationToken,
                        currentServer => DisplayPromptAsync("Fallback time server",
                                "Enter a hostname or IPv4 address. Leave it empty to restore the default.",
                                accept: "Save", cancel: "Cancel", maxLength: 253, keyboard: Keyboard.Url,
                                initialValue: currentServer));
                _timeStatus.Text = result switch
                {
                    WifiSetupResult.SAVED          => "Time server saved. The relay is restarting.",
                    WifiSetupResult.STORAGE_FAILED => "The relay could not save the time server.",
                    _                              => "Time server setup cancelled."
                };
                if (result == WifiSetupResult.SAVED)
                    _devices.ItemsSource = null;
            }, _timeStatus);
        }

        private Task<string> RequestPinAsync(bool configured, string knownPin) => RequestPinAsync(configured, knownPin, _status);

        private async Task<string> RequestPinAsync(bool configured, string knownPin, Label statusLabel)
        {
            if (knownPin == null)
            {
                knownPin = await DisplayPromptAsync("Bluetooth PIN", "Enter the six-digit PIN saved by the app that configured this relay.",
                        accept: "Continue", cancel: "Cancel", maxLength: 6, keyboard: Keyboard.Numeric);
                if (knownPin == null)
                    return null;
            }

#if WINDOWS
            statusLabel.Text = "Authenticating the Bluetooth connection…";
            return knownPin;
#else
            var description = configured ? "Use the saved PIN if Bluetooth asks you to pair." :
                    "Use the initial PIN when Bluetooth asks you to pair.";
            statusLabel.Text = statusLabel == _status ? $"Bluetooth PIN: {knownPin}" : "Authenticating the Bluetooth connection…";
            return await DisplayAlertAsync("Bluetooth pairing", $"{description}\n\n{knownPin}", "Continue", "Cancel")
                    ? knownPin : null;
#endif
        }

        private async Task RunAsync(string status, TimeSpan timeout, Func<CancellationToken, Task> action, Label statusLabel = null)
        {
            if (_work != null)
                return;

            using var work = new CancellationTokenSource(timeout);
            _work = work;
            statusLabel ??= _status;
            statusLabel.Text = status;
            UpdateControls();
            try
            {
                await action(work.Token);
            }
            catch (OperationCanceledException)
            {
                statusLabel.Text = "Bluetooth setup was cancelled or timed out.";
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Bluetooth setup failed with {exception.GetType().Name}.");
                statusLabel.Text = exception is ArgumentException or InvalidOperationException
                        ? exception.Message : "Bluetooth setup failed. Check that the relay is nearby and try again.";
            }
            finally
            {
                _work = null;
                UpdateControls();
            }
        }

        private void UpdateControls()
        {
            var isIdle = _work == null;
            var hasRelay = _devices.SelectedIndex >= 0;
            _scan.IsEnabled = _devices.IsEnabled = _network.IsEnabled = _password.IsEnabled = isIdle;
            _pin.IsEnabled = _apply.IsEnabled = _time.IsEnabled = isIdle && hasRelay;
            UpdateBrokerControls(isIdle, hasRelay);
            UpdateFirmwareControls(isIdle, hasRelay);
        }
    }
}
