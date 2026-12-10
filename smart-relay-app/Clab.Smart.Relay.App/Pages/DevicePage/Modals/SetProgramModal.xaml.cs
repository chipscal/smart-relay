using System.Collections.ObjectModel;
using System.Globalization;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetProgramModal : ContentPage
    {
        private readonly AppState          _appState;
        private readonly Device            _device;
        private readonly DeviceTags        _slot;
        private readonly DeviceProgramInfo _existing;

        private CancellationTokenSource _saveCancellation;
        private bool                    _isVisible;
        private bool                    _isPickingOutput;

        public string DeviceUID => _device.DeviceUID;
        public string EditorTitle => $"Program {_slot - DeviceTags.PROG1 + 1}";
        public ObservableCollection<DeviceTags> ActiveOutputs { get; }

        internal SetProgramModal(AppState appState, Device device, DeviceTags slot, DeviceProgramInfo existing)
        {
            _appState = appState;
            _device = device;
            _slot = slot;
            _existing = existing;
            ActiveOutputs = new ObservableCollection<DeviceTags>(existing?.Program.Outputs ?? []);

            InitializeComponent();
            BindingContext = this;

            var now = DateTime.Now;
            var nextMinute = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute)).AddMinutes(2);
            var start = existing?.Program.LocalStart.DateTime ?? nextMinute;
            var end = existing?.Program.LocalEnd.DateTime ?? nextMinute.AddHours(1);
            var minDate = DateTimeOffset.UnixEpoch.ToLocalTime().Date;
            var maxDate = DateTimeOffset.FromUnixTimeSeconds(uint.MaxValue).ToLocalTime().Date;

            StartDatePicker.MinimumDate = EndDatePicker.MinimumDate = minDate;
            StartDatePicker.MaximumDate = EndDatePicker.MaximumDate = maxDate;
            StartDatePicker.Date = start.Date;
            StartTimePicker.Time = start.TimeOfDay;
            EndDatePicker.Date = end.Date;
            EndTimePicker.Time = end.TimeOfDay;
            DurationEntry.Text = existing?.Program.Duration.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
            IdleEntry.Text = (existing?.Program.Idle ?? 0).ToString(CultureInfo.CurrentCulture);
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _isVisible = true;
            _appState.DevicesChanged += OnDevicesChanged;
            _appState.MqttConnectionChanged += OnDevicesChanged;
            RefreshChannels();
        }

        protected override void OnDisappearing()
        {
            _isVisible = false;
            _appState.DevicesChanged -= OnDevicesChanged;
            _appState.MqttConnectionChanged -= OnDevicesChanged;
            _saveCancellation?.Cancel();
            base.OnDisappearing();
        }

        protected override bool OnBackButtonPressed()
        {
            return _saveCancellation != null || base.OnBackButtonPressed();
        }

        private void OnDevicesChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(RefreshChannels);
        }

        private void RefreshChannels()
        {
            if (!_isVisible)
                return;

            var channels = _appState.CanOpenDevice(_device) ? _device.GetChannels() : null;
            var slots = _device.GetReportedProgramSlotCount();
            var idle = _saveCancellation == null && !_isPickingOutput;
            ClockLabel.Text = _device.TelemetryClock is { } clock
                    ? $"Relay time at last telemetry: {clock.ToLocalTime():G}"
                    : channels != null ? "Waiting for the relay clock to synchronize." : string.Empty;
            ClockLabel.IsVisible = ClockLabel.Text.Length > 0;
            ChannelStatus.Text = channels switch
            {
                null => "Waiting for device telemetry.",
                _ when slots == null || _slot < DeviceTags.PROG1 || _slot >= DeviceTags.PROG1 + slots.Value =>
                        "The relay no longer reports this program slot.",
                _ when channels.Outputs.Length == 0 => "This device reports no outputs.",
                _ when ActiveOutputs.Any(output => !channels.Outputs.Contains(output)) =>
                        "Remove unavailable outputs before saving.",
                _ => string.Empty
            };
            ChannelStatus.IsVisible = ChannelStatus.Text.Length > 0;
            ScheduleForm.IsEnabled = OutputList.IsEnabled = CancelBtn.IsEnabled = idle;
            AddOutputBtn.IsEnabled = idle && channels?.Outputs.Any(output => !ActiveOutputs.Contains(output)) == true;
            SaveBtn.IsEnabled = idle && !ChannelStatus.IsVisible && ActiveOutputs.Count > 0;
        }

        private async void OnAddOutputClicked(object sender, EventArgs e)
        {
            if (!AddOutputBtn.IsEnabled)
                return;

            _isPickingOutput = true;
            RefreshChannels();
            var completion = new TaskCompletionSource<DeviceTags>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await Navigation.PushModalAsync(new AddOutputModal(_appState, completion)
                {
                    DeviceUID = DeviceUID,
                    ExcludedOutputs = ActiveOutputs.ToArray()
                });

                var output = await completion.Task;
                if (_appState.GetLiveDeviceChannels(DeviceUID)?.Outputs.Contains(output) == true && !ActiveOutputs.Contains(output))
                    ActiveOutputs.Add(output);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _isPickingOutput = false;
                RefreshChannels();
            }
        }

        private void OnDeleteOutputClicked(object sender, EventArgs e)
        {
            if (_saveCancellation == null && sender is ImageButton { CommandParameter: DeviceTags output })
            {
                ActiveOutputs.Remove(output);
                RefreshChannels();
            }
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            if (_saveCancellation == null && !_isPickingOutput)
                await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            RefreshChannels();
            if (!_isVisible || !SaveBtn.IsEnabled)
                return;

            if (StartDatePicker.Date is not DateTime startDate || StartTimePicker.Time is not TimeSpan startTime ||
                    EndDatePicker.Date is not DateTime endDate || EndTimePicker.Time is not TimeSpan endTime ||
                    !DeviceProgram.TryGetTimestamp(startDate, startTime, _existing?.Program.LocalStart, out var start) ||
                    !DeviceProgram.TryGetTimestamp(endDate, endTime, _existing?.Program.LocalEnd, out var end))
            {
                ShowSaveStatus("Select valid local times outside ambiguous or skipped clock changes.");
                return;
            }

            if (end <= start)
            {
                ShowSaveStatus("End must be after start.");
                return;
            }

            if (!uint.TryParse(DurationEntry.Text, NumberStyles.None, CultureInfo.CurrentCulture, out var duration) ||
                    duration == 0 || !uint.TryParse(IdleEntry.Text, NumberStyles.None, CultureInfo.CurrentCulture, out var idle))
            {
                ShowSaveStatus("Use a positive active duration and a nonnegative idle duration in whole seconds.");
                return;
            }

            var program = new DeviceProgram(start, end, duration, idle, ActiveOutputs.Order().ToArray());
            using var cancellation = new CancellationTokenSource();
            _saveCancellation = cancellation;
            RefreshChannels();
            ShowSaveStatus("Checking the slot and waiting for device confirmation…");
            try
            {
                var result = await _appState.SaveIndexedPropertyAsync(_device, _slot, _existing?.StoredValue,
                        program.Encode(), cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;

                if (result == IndexedSaveResult.SAVED)
                    await Navigation.PopModalAsync();
                else
                    ShowSaveStatus(result switch
                    {
                        IndexedSaveResult.SLOT_CHANGED => "This program slot changed. Cancel and reopen it to see the current program.",
                        IndexedSaveResult.SLOT_UNCONFIRMED => "The relay did not confirm the program slot. Try again.",
                        _ => "The relay did not confirm the save. Check the connection and try again."
                    });
            }
            finally
            {
                _saveCancellation = null;
                RefreshChannels();
            }
        }

        private void ShowSaveStatus(string message)
        {
            SaveStatus.Text = message;
            SaveStatus.IsVisible = true;
        }
    }
}
