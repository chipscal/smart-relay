using System.Collections.ObjectModel;
using System.Text;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetRuleModal : ContentPage
    {
        private readonly AppState   _appState;
        private readonly Device     _device;
        private readonly DeviceTags _slot;
        private readonly string     _originalValue;

        private CancellationTokenSource _saveCancellation;
        private DeviceTags?              _action;
        private bool                     _isVisible;
        private bool                     _refreshingChannels;
        private bool                     _isEditingCondition;

        public string DeviceUID  => _device.DeviceUID;
        public string EditorTitle => $"Rule {_slot - DeviceTags.RULE1 + 1}";
        public ObservableCollection<DeviceUnaryConditionInfo> Conditions { get; } = new();

        internal SetRuleModal(AppState appState, Device device, DeviceTags slot, DeviceRuleInfo existing)
        {
            _appState = appState;
            _device = device;
            _slot = slot;
            _originalValue = existing?.StoredValue;
            _action = existing?.Rule.Action;

            if (existing != null)
            {
                var index = 0;
                foreach (var condition in existing.Rule.Rules)
                {
                    if (condition.Port.HasValue)
                    {
                        Conditions.Add(new DeviceUnaryConditionInfo
                        {
                            Index    = index,
                            Port     = condition.Port,
                            Operator = condition.Operator,
                            Target   = condition.Target,
                            Value    = condition.Value
                        });
                    }

                    index++;
                }
            }

            InitializeComponent();
            BindingContext = this;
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

            _refreshingChannels = true;
            try
            {
                var channels = _appState.CanOpenDevice(_device) ? _device.GetChannels() : null;
                ChannelPicker.UpdateOptions(ActionPicker, channels?.Outputs ?? [], _action);
                UpdateSaveState(channels);
            }
            finally
            {
                _refreshingChannels = false;
            }
        }

        private bool UpdateSaveState(DeviceChannels channels)
        {
            var (slotCount, conditionLimit) = _device.GetRuleLimits();
            var idle = _saveCancellation == null;
            var slotAvailable = conditionLimit.HasValue && _slot >= DeviceTags.RULE1 &&
                    _slot < DeviceTags.RULE1 + slotCount;
            ActionPicker.IsEnabled = idle && ActionPicker.Items.Count > 0;
            AddConditionBtn.IsEnabled = idle && !_isEditingCondition && channels != null && slotAvailable &&
                    Conditions.Count < conditionLimit.Value;
            ConditionsList.IsEnabled = idle && !_isEditingCondition;
            CancelBtn.IsEnabled = idle && !_isEditingCondition;
            EmptyConditionsLabel.IsVisible = Conditions.Count == 0;
            ChannelStatus.Text = channels switch
            {
                null => "Waiting for device telemetry.",
                _ when !slotAvailable => "The relay no longer reports this rule slot.",
                _ when Conditions.Any(condition => condition.Index >= conditionLimit.Value) =>
                        $"This device supports up to {conditionLimit} conditions per rule.",
                _ when channels.Outputs.Length == 0 => "This device reports no outputs.",
                _ when _action is DeviceTags action && !channels.Outputs.Contains(action) =>
                        "The saved action is unavailable. Select another output.",
                _ when Conditions.Any(condition => !IsAvailableCondition(condition)) =>
                        "A condition uses an unavailable source or input. Edit the condition or wait for source telemetry.",
                _ => string.Empty
            };
            ChannelStatus.IsVisible = ChannelStatus.Text.Length > 0;
            SaveBtn.IsEnabled = idle && !_isEditingCondition && !ChannelStatus.IsVisible &&
                    ActionPicker.SelectedItem is DeviceTags selected && channels?.Outputs.Contains(selected) == true;
            return SaveBtn.IsEnabled;
        }

        private bool IsAvailableCondition(DeviceUnaryConditionInfo condition)
        {
            return condition.Target is { Length: > 0 and <= 14 } &&
                    condition.Target.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') &&
                    condition.Port is DeviceTags port &&
                    condition.Operator != DeviceUnaryOperator.NOPE && Enum.IsDefined(condition.Operator) &&
                    float.IsFinite((float)condition.Value) &&
                    _appState.GetLiveDeviceChannels(condition.Target)?.Inputs.Contains(port) == true;
        }

        private void OnActionChanged(object sender, EventArgs e)
        {
            if (!_isVisible || _refreshingChannels)
                return;

            _action = ActionPicker.SelectedItem as DeviceTags?;
            RefreshChannels();
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            if (_saveCancellation == null && !_isEditingCondition)
                await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (!_isVisible || !_appState.CanOpenDevice(_device) || !UpdateSaveState(_device.GetChannels()))
                return;

            var conditions = Enumerable.Range(0, _device.GetRuleLimits().Conditions.Value)
                    .Select(_ => new DeviceUnaryCondition()).ToArray();
            foreach (var condition in Conditions)
                conditions[condition.Index] = condition;

            var rule = new DeviceRule { Action = _action, Rules = conditions };
            var bytes = Encoding.UTF8.GetBytes(rule.Serialize());
            if (bytes.Length > DeviceRule.MaxPayloadSize)
            {
                ShowSaveStatus("The rule is too large for the relay. Remove a condition and try again.");
                return;
            }

            var desired = Convert.ToBase64String(bytes);
            using var cancellation = new CancellationTokenSource();
            _saveCancellation = cancellation;
            RefreshChannels();
            ShowSaveStatus("Checking the rule slot…");
            try
            {
                var result = await _device.QueryPropertyAsync(_slot, cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;
                if (result == PropertyQueryResult.UNCONFIRMED || !_appState.CanOpenDevice(_device))
                {
                    ShowSaveStatus("The relay did not confirm the rule slot. Try again.");
                    return;
                }

                var current = result == PropertyQueryResult.VALUE
                        ? _device.GetSnapshot().Properties.FirstOrDefault(property => property.Tag == _slot)?.Value
                        : null;
                if (current == desired)
                {
                    await Navigation.PopModalAsync();
                    return;
                }

                var slotMatches = _originalValue == null ? result == PropertyQueryResult.NOT_FOUND : current == _originalValue;
                if (!slotMatches)
                {
                    ShowSaveStatus("This rule slot changed. Cancel and reopen it to see the current rule.");
                    return;
                }

                ShowSaveStatus("Waiting for device confirmation…");
                var confirmed = await _device.TrySetPropertyAsync(_slot, desired, cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;

                if (confirmed)
                    await Navigation.PopModalAsync();
                else
                    ShowSaveStatus("The relay did not confirm the save. Check the connection and try again.");
            }
            finally
            {
                _saveCancellation = null;
                RefreshChannels();
            }
        }

        private async void OnAddConditionClicked(object sender, EventArgs e)
        {
            if (!AddConditionBtn.IsEnabled)
                return;

            var occupied = Conditions.Select(condition => condition.Index).ToHashSet();
            var limit = _device.GetRuleLimits().Conditions ?? 0;
            var index = Enumerable.Range(0, limit).FirstOrDefault(index => !occupied.Contains(index), -1);
            if (index >= 0)
                await EditConditionAsync(index, null);
        }

        private async void OnEditConditionClicked(object sender, EventArgs e)
        {
            if (sender is Button { CommandParameter: DeviceUnaryConditionInfo condition })
                await EditConditionAsync(condition.Index, condition);
        }

        private async Task EditConditionAsync(int index, DeviceUnaryConditionInfo existing)
        {
            if (!_isVisible || _saveCancellation != null || _isEditingCondition)
                return;

            _isEditingCondition = true;
            RefreshChannels();
            var completion = new TaskCompletionSource<DeviceUnaryConditionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await Navigation.PushModalAsync(new SetUnaryConditionModal(_appState, completion, DeviceUID, index, existing));
                var condition = await completion.Task;
                if (existing != null)
                {
                    var position = Conditions.IndexOf(existing);
                    if (position >= 0)
                        Conditions[position] = condition;
                }
                else
                {
                    var position = Conditions.TakeWhile(entry => entry.Index < index).Count();
                    Conditions.Insert(position, condition);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _isEditingCondition = false;
                RefreshChannels();
            }
        }

        private void OnDeleteConditionClicked(object sender, EventArgs e)
        {
            if (_saveCancellation == null && !_isEditingCondition &&
                    sender is ImageButton { CommandParameter: DeviceUnaryConditionInfo condition })
            {
                Conditions.Remove(condition);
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
