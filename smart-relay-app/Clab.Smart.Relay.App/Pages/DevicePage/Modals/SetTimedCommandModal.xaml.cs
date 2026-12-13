using System.Globalization;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetTimedCommandModal : ContentPage
    {
        private const string UnavailableMessage = "The relay is unavailable. Reconnect before changing this command.";

        private readonly AppState   _appState;
        private readonly Device     _device;
        private readonly DeviceTags _slot;
        private readonly string     _original;
        private readonly bool       _deleteReported;

        private CancellationTokenSource _operation;
        private bool _isVisible;

        private sealed record OutputOption(DeviceTags Tag, string Name);

        public string DeviceUID   => _device.DeviceUID;
        public string ModelName   { get; }
        public string CommandName => $"Command {_slot - DeviceTags.CUSTOM0 + 1}";

        internal SetTimedCommandModal(AppState appState, Device device, DeviceTags slot, string original,
                TimedCommandDefinition definition, bool deleteReported = false)
        {
            _appState = appState;
            _device = device;
            _slot = slot;
            _original = original;
            _deleteReported = deleteReported;
            ModelName = device.GetSnapshot().ModelName;

            InitializeComponent();
            BindingContext = this;
            OutputPicker.ItemDisplayBinding = new Binding(nameof(OutputOption.Name));
            UpdateOutputs(definition?.Output);
            DurationEntry.Text = definition?.Duration.ToString(CultureInfo.CurrentCulture);
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _isVisible = true;
            _appState.DevicesChanged += OnConnectionChanged;
            _appState.MqttConnectionChanged += OnConnectionChanged;
            UpdateAvailability();
        }

        protected override void OnDisappearing()
        {
            _isVisible = false;
            _appState.DevicesChanged -= OnConnectionChanged;
            _appState.MqttConnectionChanged -= OnConnectionChanged;
            _operation?.Cancel();
            base.OnDisappearing();
        }

        private void OnConnectionChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(UpdateAvailability);
        }

        private void UpdateAvailability()
        {
            if (!_isVisible)
                return;

            var available = _appState.CanOpenDevice(_device) && _device.GetTimedCommandLimits()?.Supports(_slot) == true;
            if (!available)
            {
                _operation?.Cancel();
                ShowStatus(UnavailableMessage);
            }
            else if (_operation == null)
            {
                UpdateOutputs((OutputPicker.SelectedItem as OutputOption)?.Tag);
                if (StatusLabel.Text == UnavailableMessage)
                    StatusLabel.IsVisible = false;
            }

            OutputPicker.IsEnabled = SaveBtn.IsEnabled = available && _operation == null && OutputPicker.Items.Count != 0;
            DurationEntry.IsEnabled = OutputPicker.IsEnabled;
            CancelBtn.IsEnabled = _operation == null;
            DeleteBtn.IsVisible = _original != null && _deleteReported && _device.CanDeleteTimedCommand(_slot);
            DeleteBtn.IsEnabled = available && _operation == null;
        }

        private void UpdateOutputs(DeviceTags? selected)
        {
            var outputs = _device.GetChannels()?.Outputs.Select(output =>
                    new OutputOption(output, HumanInteractions.ConvertTagToHuman(output))).ToArray() ?? [];
            ChannelPicker.UpdateOptions(OutputPicker, outputs, outputs.FirstOrDefault(output => output.Tag == selected));

            var limits = _device.GetTimedCommandLimits();
            LimitsLabel.Text = limits == null ? string.Empty : $"Allowed duration {limits.MinimumDuration}–{limits.MaximumDuration} ms";
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            if (_operation == null)
                await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (!_isVisible || _operation != null)
                return;

            var limits = _device.GetTimedCommandLimits();
            if (!_appState.CanOpenDevice(_device) || limits?.Supports(_slot) != true)
            {
                UpdateAvailability();
                return;
            }
            if (OutputPicker.SelectedItem is not OutputOption option || _device.GetChannels()?.Outputs.Contains(option.Tag) != true)
            {
                ShowStatus("Select an output available on this relay.");
                return;
            }
            if (!uint.TryParse(DurationEntry.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var duration) ||
                    !limits.Supports(duration))
            {
                ShowStatus($"Enter a whole number from {limits.MinimumDuration} to {limits.MaximumDuration} ms.");
                return;
            }

            using var cancellation = new CancellationTokenSource();
            _operation = cancellation;
            UpdateAvailability();
            ShowStatus("Waiting for relay confirmation…");
            try
            {
                var definition = new TimedCommandDefinition(option.Tag, duration);
                var result = await _appState.SaveIndexedPropertyAsync(_device, _slot, _original, definition.Encode(), cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;

                if (result == IndexedSaveResult.SAVED)
                    await Navigation.PopModalAsync();
                else
                    ShowStatus(result == IndexedSaveResult.SLOT_CHANGED
                            ? "This command slot changed on the relay. Close and reopen the editor."
                            : "The relay did not confirm the command definition. Check the connection and try again.");
            }
            finally
            {
                _operation = null;
                UpdateAvailability();
            }
        }

        private async void OnDeleteClicked(object sender, EventArgs e)
        {
            if (!_isVisible || _operation != null || _original == null || !_deleteReported ||
                    !_appState.CanOpenDevice(_device) || !_device.CanDeleteTimedCommand(_slot))
                return;

            using var cancellation = new CancellationTokenSource();
            _operation = cancellation;
            UpdateAvailability();
            try
            {
                if (!await DisplayAlertAsync($"Delete {CommandName.ToLowerInvariant()}?",
                        "This removes the command from the relay and frees its slot.", "Delete", "Cancel") ||
                        cancellation.IsCancellationRequested || !_appState.CanOpenDevice(_device))
                    return;

                ShowStatus("Waiting for relay confirmation…");
                var result = await _device.DeleteTimedCommandAsync(_slot, _original, cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;
                if (result?.Applied == true)
                {
                    await Navigation.PopModalAsync();
                    return;
                }

                var current = await _device.QueryPropertyAsync(_slot, cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;

                ShowStatus(result?.Status switch
                {
                    "conflict" => "This command slot changed on the relay. Close and reopen the editor.",
                    "rejected" => "The relay rejected the deletion.",
                    _          => current == PropertyQueryResult.NOT_FOUND
                            ? "The relay reports this slot is empty. Close the editor to refresh the list."
                            : "The relay did not confirm the deletion. Check the command before retrying."
                });
            }
            finally
            {
                _operation = null;
                UpdateAvailability();
            }
        }

        private void ShowStatus(string message)
        {
            StatusLabel.Text = message;
            StatusLabel.IsVisible = true;
        }
    }
}
