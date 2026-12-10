using System.Collections.ObjectModel;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetRuleModal : ContentPage
    {
        private readonly AppState _appState;
        private ObservableCollection<DeviceUnaryConditionInfo> _conditions = new();
        private DeviceTags? _action;
        private bool _isVisible;
        private bool _refreshingChannels;

        public string DeviceUID { get; init; }
        public ObservableCollection<DeviceUnaryConditionInfo> Conditions
        {
            get => _conditions;
            init
            {
                _conditions = value ?? new();
                OnPropertyChanged();
            }
        }

        public DeviceTags? Action
        {
            get => _action;
            init => _action = value;
        }

        public SetRuleModal(AppState appState)
        {
            _appState = appState;
            InitializeComponent();
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            BindingContext = this;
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
            base.OnDisappearing();
        }

        private void OnDevicesChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(RefreshChannels);
        }

        private void RefreshChannels()
        {
            if (!_isVisible)
                return;

            _refreshingChannels = true;
            try
            {
                var channels = _appState.GetDeviceChannels(DeviceUID);
                ChannelPicker.UpdateOptions(ActionPicker, channels?.Outputs ?? [], _action);
                ActionPicker.IsEnabled = ActionPicker.Items.Count > 0;
                UpdateSaveState(channels);
            }
            finally
            {
                _refreshingChannels = false;
            }
        }

        private bool UpdateSaveState(DeviceChannels channels)
        {
            var conditionLimit = _appState.GetRuleConditionLimit(DeviceUID);
            AddConditionBtn.IsEnabled = channels != null && Conditions.Count < conditionLimit;
            ChannelStatus.Text = channels switch
            {
                null => "Waiting for device telemetry.",
                _ when Conditions.Count > conditionLimit => $"This device supports up to {conditionLimit} conditions per rule.",
                _ when channels.Outputs.Length == 0 => "This device reports no outputs.",
                _ when _action is DeviceTags action && !channels.Outputs.Contains(action) =>
                        "The saved action is unavailable. Select another output.",
                _ when Conditions.Any(condition => condition.Port is not DeviceTags port ||
                        _appState.GetDeviceChannels(condition.Target)?.Inputs.Contains(port) != true) =>
                        "A condition uses an input that is unavailable. Check its source device.",
                _ => string.Empty
            };
            ChannelStatus.IsVisible = ChannelStatus.Text.Length > 0;
            SaveBtn.IsEnabled = ChannelStatus.Text.Length == 0 && ActionPicker.SelectedItem is DeviceTags selected &&
                    channels?.Outputs.Contains(selected) == true;
            return SaveBtn.IsEnabled;
        }

        private void OnActionChanged(object sender, EventArgs e)
        {
            if (!_isVisible || _refreshingChannels)
                return;

            _action = ActionPicker.SelectedItem as DeviceTags?;
            UpdateSaveState(_appState.GetDeviceChannels(DeviceUID));
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            await Navigation.PopModalAsync();
        }

        private void OnSaveClicked(object sender, EventArgs e)
        {
            if (!UpdateSaveState(_appState.GetDeviceChannels(DeviceUID)))
                return;
        }

        private async void OnAddConditionClicked(object sender, EventArgs e)
        {
            if (Conditions.Count >= _appState.GetRuleConditionLimit(DeviceUID))
                return;

            var completion = new TaskCompletionSource<DeviceUnaryConditionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Navigation.PushModalAsync(new SetUnaryConditionModal(_appState, completion) { Target = DeviceUID });
            try
            {
                var condition = await completion.Task;
                if (Conditions.Count < _appState.GetRuleConditionLimit(DeviceUID) && condition.Port is DeviceTags port &&
                        _appState.GetDeviceChannels(condition.Target)?.Inputs.Contains(port) == true)
                    Conditions.Add(condition);

                RefreshChannels();
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void OnDeleteConditionClicked(object sender, EventArgs e)
        {
            if (sender is ImageButton { CommandParameter: DeviceUnaryConditionInfo condition })
            {
                Conditions.Remove(condition);
                RefreshChannels();
            }
        }
    }
}
