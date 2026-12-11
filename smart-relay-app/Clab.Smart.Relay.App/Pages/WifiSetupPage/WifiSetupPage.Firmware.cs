namespace Clab.Smart.Relay.App
{
    public sealed partial class WifiSetupPage
    {
        private readonly Button      _selectFirmware = new() { Text = "Select firmware file" };
        private readonly Button      _updateFirmware = new() { Text = "Update firmware" };
        private readonly Button      _cancelFirmware = new() { Text = "Cancel upload", IsVisible = false };
        private readonly Label       _firmwareFile   = new() { LineBreakMode = LineBreakMode.WordWrap, IsVisible = false };
        private readonly Label       _firmwareStatus = new() { LineBreakMode = LineBreakMode.WordWrap, IsVisible = false };
        private readonly ProgressBar _firmwareProgress = new() { IsVisible = false };

        private RelayFirmwareImage _firmwareImage;
        private bool _canCancelFirmware;

        private View CreateFirmwareSettings()
        {
            _selectFirmware.Clicked += OnSelectFirmwareClicked;
            _updateFirmware.Clicked += OnUpdateFirmwareClicked;
            _cancelFirmware.Clicked += (_, _) =>
            {
                _work?.Cancel();
                _cancelFirmware.IsEnabled = false;
                _firmwareStatus.Text = "Cancelling firmware upload…";
            };

            var title = new Label { Text = "Firmware update", FontAttributes = FontAttributes.Bold };
            SemanticProperties.SetHeadingLevel(title, SemanticHeadingLevel.Level2);
            SemanticProperties.SetDescription(_firmwareProgress, "Firmware upload progress");
            return new VerticalStackLayout
            {
                Spacing = 8,
                Children =
                {
                    title, _selectFirmware, _firmwareFile, _updateFirmware, _cancelFirmware, _firmwareProgress, _firmwareStatus
                }
            };
        }

        private void UpdateFirmwareControls(bool isIdle, bool hasRelay)
        {
            _selectFirmware.IsEnabled = isIdle && hasRelay;
            _updateFirmware.IsEnabled = isIdle && hasRelay && _firmwareImage != null;
            _cancelFirmware.IsVisible = _canCancelFirmware;
            _cancelFirmware.IsEnabled = _canCancelFirmware && _work?.IsCancellationRequested == false;
        }

        private void ResetFirmwareStatus()
        {
            _firmwareStatus.Text = string.Empty;
            _firmwareStatus.IsVisible = false;
            _firmwareProgress.IsVisible = false;
        }

        private async void OnSelectFirmwareClicked(object sender, EventArgs e)
        {
            ResetFirmwareStatus();
            await RunAsync(string.Empty, TimeSpan.FromMinutes(3), async cancellationToken =>
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Select a Smart Relay application .bin file" });
                if (file == null)
                    return;

                _firmwareImage = null;
                _firmwareFile.IsVisible = false;
                _firmwareImage = await RelayFirmwareImage.ReadAsync(file, cancellationToken);
                _firmwareFile.Text = file.FileName;
                _firmwareFile.IsVisible = true;
            }, _firmwareStatus);
            _firmwareStatus.IsVisible = !string.IsNullOrEmpty(_firmwareStatus.Text);
        }

        private async void OnUpdateFirmwareClicked(object sender, EventArgs e)
        {
            if (_devices.SelectedItem is not NearbyRelay relay || _firmwareImage is not { } image)
                return;

            ResetFirmwareStatus();
            _firmwareStatus.IsVisible = true;
            await RunAsync(string.Empty, TimeSpan.FromMinutes(20), async cancellationToken =>
            {
                if (!await DisplayAlertAsync("Update relay firmware",
                        $"Install {_firmwareFile.Text} on relay {relay.DeviceUID}? Keep the relay powered and nearby until it restarts.",
                        "Update", "Cancel"))
                    return;

                _firmwareStatus.Text = $"Connecting to {relay.DeviceUID}…";
                _firmwareProgress.Progress = 0;
                _firmwareProgress.IsVisible = true;
                _canCancelFirmware = true;
                UpdateFirmwareControls(false, true);
                try
                {
                    var result = await _provisioning.UpdateFirmwareAsync(relay, image,
                            (configured, pin) => RequestPinAsync(configured, pin, _firmwareStatus),
                            progress =>
                            {
                                _firmwareProgress.Progress = progress / 100.0;
                                _firmwareStatus.Text = $"Sending firmware to {relay.DeviceUID}… {progress}%";
                            },
                            () =>
                            {
                                _canCancelFirmware = false;
                                UpdateFirmwareControls(false, true);
                                _firmwareStatus.Text = "The relay is validating the image…";
                            },
                            () => _firmwareStatus.Text = $"Waiting for {relay.DeviceUID} to restart and confirm the update…",
                            cancellationToken);

                    _firmwareStatus.Text = result switch
                    {
                        FirmwareUpdateResult.CONFIRMED   => $"Relay {relay.DeviceUID} confirmed the new firmware.",
                        FirmwareUpdateResult.ROLLED_BACK => $"Relay {relay.DeviceUID} rolled back to its previous firmware.",
                        FirmwareUpdateResult.UNCONFIRMED => $"Could not confirm the update on {relay.DeviceUID}. Check the relay before retrying.",
                        _                                => "Firmware update cancelled."
                    };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    _firmwareStatus.Text = "Firmware upload cancelled or timed out before finalization.";
                }
                finally
                {
                    _canCancelFirmware = false;
                    _firmwareProgress.IsVisible = false;
                }
            }, _firmwareStatus);
            _firmwareStatus.IsVisible = !string.IsNullOrEmpty(_firmwareStatus.Text);
        }
    }
}
