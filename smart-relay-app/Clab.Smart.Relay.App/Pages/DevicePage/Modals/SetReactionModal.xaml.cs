namespace Clab.Smart.Relay.App
{
    public partial class SetReactionModal : ContentPage
    {
        private readonly AppState      _appState;
        private readonly Device        _device;
        private readonly ReactionLimits _limits;
        private readonly DeviceTags     _slot;
        private readonly string         _original;
        private readonly ReactionAction _storedAction;
        private readonly InputOption[]  _inputs;
        private readonly List<LevelRow>  _levels = [];

        private CancellationTokenSource _commandScan;
        private CancellationTokenSource _save;
        private bool _isVisible;

        private sealed record InputOption(DeviceTags Tag, string Name);
        private sealed record TriggerOption(char Operator, string Name);
        private sealed record LevelOption(char Level, string Name);
        private sealed record TargetOption(Device Device, ReactionAction StoredAction, string Name);
        private sealed record CommandOption(DeviceTags Slot, string Value, string Name);
        private sealed record LevelRow(Border View, Label Title, Picker Input, Picker Test);

        private static readonly TriggerOption[] Transitions = [new('^', "Rising"), new('v', "Falling")];
        private static readonly LevelOption[] Levels = [new('1', "Is on"), new('0', "Is off")];

        public string DeviceUID    => _device.DeviceUID;
        public string ModelName    { get; }
        public string ReactionName => $"Reaction {_slot - DeviceTags.REACT0 + 1}";

        internal SetReactionModal(AppState appState, Device device, ReactionLimits limits, DeviceTags slot,
                string original, ReactionDefinition definition)
        {
            _appState = appState;
            _device = device;
            _limits = limits;
            _slot = slot;
            _original = original;
            _storedAction = definition?.Action;
            ModelName = device.GetSnapshot().ModelName;

            var liveInputs = GetDigitalInputs(device);
            _inputs = liveInputs.Concat(definition?.Conditions.Select(condition => condition.Input) ?? []).Distinct()
                    .OrderBy(input => input).Select(input => new InputOption(input,
                            $"DIN{input - DeviceTags.DIGITAL_INPUT1 + 1}{(liveInputs.Contains(input) ? "" : " (unavailable)")}"))
                    .ToArray();

            InitializeComponent();
            BindingContext = this;
            InputPicker.ItemDisplayBinding = new Binding(nameof(InputOption.Name));
            InputPicker.ItemsSource = _inputs;
            EdgePicker.ItemDisplayBinding = new Binding(nameof(TriggerOption.Name));
            EdgePicker.ItemsSource = Transitions;
            TargetPicker.ItemDisplayBinding = new Binding(nameof(TargetOption.Name));
            CommandPicker.ItemDisplayBinding = new Binding(nameof(CommandOption.Name));
            ActionSection.IsVisible = _limits.SupportsCommands;
            ConditionSection.IsVisible = _limits.ConditionCount > 1;

            var edge = definition?.Conditions.Single(condition => condition.IsEdge);
            InputPicker.SelectedItem = _inputs.FirstOrDefault(input => input.Tag == edge?.Input);
            EdgePicker.SelectedItem = Transitions.FirstOrDefault(transition => transition.Operator == edge?.Operator);
            foreach (var condition in definition?.Conditions.Where(condition => !condition.IsEdge) ?? [])
                AddLevelCondition(condition);
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _isVisible = true;
            _appState.MqttConnectionChanged += OnConnectionChanged;
            UpdateTargets();
            UpdateAvailability();
        }

        protected override void OnDisappearing()
        {
            _isVisible = false;
            _appState.MqttConnectionChanged -= OnConnectionChanged;
            _commandScan?.Cancel();
            _save?.Cancel();
            base.OnDisappearing();
        }

        private void OnConnectionChanged(object sender, EventArgs e) =>
                MainThread.BeginInvokeOnMainThread(UpdateAvailability);

        private static DeviceTags[] GetDigitalInputs(Device device) => device.GetChannels()?.Inputs
                .Where(input => input is >= DeviceTags.DIGITAL_INPUT1 and <= DeviceTags.DIGITAL_INPUT32).ToArray() ?? [];

        private bool SourceAvailable() => _appState.CanOpenDevice(_device) && _device.GetReactionLimits() == _limits;

        private void UpdateAvailability()
        {
            if (!_isVisible)
                return;

            var available = SourceAvailable();
            if (!available)
            {
                _commandScan?.Cancel();
                _save?.Cancel();
                ShowStatus("The source relay is unavailable. Reopen this editor after reconnecting.");
            }

            InputPicker.IsEnabled = EdgePicker.IsEnabled = ConditionSection.IsEnabled =
                    ActionSection.IsEnabled = available && _save == null;
            ConditionHeading.CanAdd = _levels.Count + 1 < _limits.ConditionCount;
            CancelBtn.IsEnabled = _save == null;
            SaveBtn.IsEnabled = available && _save == null && _commandScan == null;
        }

        private void OnAddConditionClicked(object sender, EventArgs e)
        {
            if (_levels.Count + 1 < _limits.ConditionCount)
                AddLevelCondition(null);
            UpdateAvailability();
        }

        private void AddLevelCondition(ReactionCondition condition)
        {
            var input = new Picker { Title = "Digital input", ItemsSource = _inputs, ItemDisplayBinding = new Binding(nameof(InputOption.Name)) };
            input.SelectedItem = _inputs.FirstOrDefault(option => option.Tag == condition?.Input);
            var test = new Picker { Title = "Level test", ItemsSource = Levels, ItemDisplayBinding = new Binding(nameof(LevelOption.Name)) };
            if (condition != null)
                test.SelectedItem = Levels.First(option => option.Level == (condition.RequiresHigh ? '1' : '0'));
            var title = new Label { Text = $"Condition {_levels.Count + 1}", FontAttributes = FontAttributes.Bold };
            var inputSummary = new Label();
            var testSummary = new Label();
            var details = new VerticalStackLayout { Spacing = 4, Children = { title, inputSummary, testSummary } };
            var editor = new VerticalStackLayout { Spacing = 8, IsVisible = condition == null, Children = { input, test } };
            var edit = (ImageButton)((DataTemplate)Resources["ConditionEditTemplate"]).CreateContent();
            var done = (ImageButton)((DataTemplate)Resources["ConditionDoneTemplate"]).CreateContent();
            var remove = new ImageButton();
            remove.SetDynamicResource(StyleProperty, "RemoveConditionButton");
            SemanticProperties.SetDescription(remove, "Remove condition");
            var actions = new HorizontalStackLayout { Spacing = 6, VerticalOptions = LayoutOptions.Center, Children = { edit, done, remove } };
            var header = new Grid
            {
                ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) },
                ColumnSpacing = 10
            };
            header.Add(details, 0, 0);
            header.Add(actions, 1, 0);
            var view = new Border
            {
                Padding = 10,
                Content = new VerticalStackLayout { Spacing = 8, Children = { header, editor } }
            };
            var row = new LevelRow(view, title, input, test);

            void RefreshCard()
            {
                inputSummary.Text = (input.SelectedItem as InputOption)?.Name;
                testSummary.Text = (test.SelectedItem as LevelOption)?.Name;
                inputSummary.IsVisible = testSummary.IsVisible = !editor.IsVisible;
                edit.IsVisible = !editor.IsVisible;
                done.IsVisible = editor.IsVisible;
                done.IsEnabled = input.SelectedItem != null && test.SelectedItem != null;
            }

            void ToggleEditor(object sender, EventArgs e)
            {
                editor.IsVisible = !editor.IsVisible;
                RefreshCard();
            }

            edit.Clicked += ToggleEditor;
            done.Clicked += ToggleEditor;
            input.SelectedIndexChanged += (_, _) => RefreshCard();
            test.SelectedIndexChanged += (_, _) => RefreshCard();
            remove.Clicked += (_, _) =>
            {
                _levels.Remove(row);
                ConditionRows.Children.Remove(row.View);
                for (int k = 0; k < _levels.Count; k++)
                    _levels[k].Title.Text = $"Condition {k + 1}";
                UpdateAvailability();
            };
            RefreshCard();
            _levels.Add(row);
            ConditionRows.Children.Add(view);
        }

        private void UpdateTargets()
        {
            if (!_limits.SupportsCommands)
                return;

            var previous = TargetPicker.SelectedItem as TargetOption;
            var targets = new List<TargetOption>();
            if (_storedAction != null)
                targets.Add(new TargetOption(null, _storedAction, $"Keep saved action · {_storedAction.Description}"));
            targets.Add(new TargetOption(null, null, "Log only"));
            targets.Add(new TargetOption(_device, null, $"This relay · {DeviceUID}"));
            targets.AddRange(_appState.GetDeviceListSnapshot().Devices
                    .Where(device => device != _device && ReactionAction.IsRelayUID(device.DeviceUID) && _appState.CanOpenDevice(device))
                    .OrderBy(device => device.DeviceUID, StringComparer.Ordinal)
                    .Select(device => new TargetOption(device, null, device.DeviceUID)));
            ChannelPicker.UpdateOptions(TargetPicker, targets.ToArray(), previous ??
                    targets.FirstOrDefault(option => option.StoredAction != null));
        }

        private async void OnTargetChanged(object sender, EventArgs e) => await LoadCommandsAsync();

        private async void OnRefreshCommandsClicked(object sender, EventArgs e)
        {
            var target = TargetPicker.SelectedItem;
            UpdateTargets();
            if (Equals(target, TargetPicker.SelectedItem))
                await LoadCommandsAsync();
        }

        private async Task LoadCommandsAsync()
        {
            _commandScan?.Cancel();
            _commandScan = null;
            CommandPicker.ItemsSource = null;
            CommandPicker.IsVisible = false;
            CommandStatus.IsVisible = false;
            var target = (TargetPicker.SelectedItem as TargetOption)?.Device;
            if (!_isVisible || target == null || !SourceAvailable())
            {
                UpdateAvailability();
                return;
            }

            using var scan = new CancellationTokenSource();
            _commandScan = scan;
            UpdateAvailability();
            try
            {
                CommandStatus.Text = "Checking configured commands…";
                CommandStatus.IsVisible = true;
                var limits = await QueryCommandLimitsAsync(target, scan.Token);
                var commands = limits == null ? Array.Empty<CommandOption>() : await Task.WhenAll(
                        Enumerable.Range(0, limits.SlotCount)
                                .Select(index => QueryCommandAsync(target, DeviceTags.CUSTOM0 + index, limits, scan.Token)));
                if (!_isVisible || scan.IsCancellationRequested)
                    return;

                var verified = commands.OfType<CommandOption>().ToArray();
                CommandPicker.ItemsSource = verified;
                CommandPicker.IsVisible = verified.Length != 0;
                CommandStatus.IsVisible = verified.Length == 0;
                CommandStatus.Text = "No configured commands could be verified on this relay.";
            }
            finally
            {
                if (_commandScan == scan)
                {
                    _commandScan = null;
                    UpdateAvailability();
                }
            }
        }

        private async Task<TimedCommandLimits> QueryCommandLimitsAsync(Device target, CancellationToken cancellationToken)
        {
            if (!_appState.CanOpenDevice(target) ||
                    await target.QueryPropertyAsync(DeviceTags.CUSTOM_LIMITS, cancellationToken) != PropertyQueryResult.VALUE ||
                    cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(target))
                return null;

            return target.GetTimedCommandLimits();
        }

        private async Task<CommandOption> QueryCommandAsync(Device target, DeviceTags slot, TimedCommandLimits limits,
                CancellationToken cancellationToken)
        {
            if (!limits.Supports(slot) ||
                    await target.QueryPropertyAsync(slot, cancellationToken) != PropertyQueryResult.VALUE ||
                    cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(target))
                return null;

            var value = target.GetSnapshot().Properties.FirstOrDefault(property => property.Tag == slot)?.Value;
            var definition = TimedCommandDefinition.Parse(value, limits);
            if (definition == null || target.GetChannels()?.Outputs.Contains(definition.Output) != true)
                return null;

            var output = Common.HumanInteractions.ConvertTagToHuman(definition.Output);
            var name = Common.HumanInteractions.ConvertTagToHuman(slot);
            return new CommandOption(slot, value, $"{name} · {output} · {definition.Duration} ms");
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            if (_save == null)
                await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (!_isVisible || _save != null || _commandScan != null || !SourceAvailable())
                return;

            var digitalInputs = GetDigitalInputs(_device);
            if (InputPicker.SelectedItem is not InputOption input || !digitalInputs.Contains(input.Tag) ||
                    EdgePicker.SelectedItem is not TriggerOption edge)
            {
                ShowStatus("Select an available digital input and a transition.");
                return;
            }

            var conditions = new List<ReactionCondition> { new(input.Tag, edge.Operator) };
            foreach (var row in _levels)
            {
                if (row.Input.SelectedItem is not InputOption levelInput || !digitalInputs.Contains(levelInput.Tag) ||
                        row.Test.SelectedItem is not LevelOption level)
                {
                    ShowStatus("Complete or remove each level condition.");
                    return;
                }
                conditions.Add(new ReactionCondition(levelInput.Tag, '=', level.Level));
            }

            var target = TargetPicker.SelectedItem as TargetOption;
            var command = CommandPicker.SelectedItem as CommandOption;
            if (_limits.SupportsCommands && (target == null || (target.Device != null && command == null)))
            {
                ShowStatus("Select an action and, for a relay destination, a verified command.");
                return;
            }

            var action = target?.StoredAction;
            if (target?.Device is { } destination)
                action = new ReactionAction(command.Slot, destination == _device ? null : destination.DeviceUID);
            var encoded = new ReactionDefinition(conditions.ToArray(), action).Encode(_limits);
            if (encoded == null)
            {
                ShowStatus("The Reaction is too large. Remove a condition and try again.");
                return;
            }

            using var cancellation = new CancellationTokenSource();
            _save = cancellation;
            UpdateAvailability();
            ShowStatus("Waiting for relay confirmation…");
            try
            {
                if (target?.Device is { } selected)
                {
                    var limits = await QueryCommandLimitsAsync(selected, cancellation.Token);
                    var verified = limits == null ? null : await QueryCommandAsync(selected, command.Slot, limits, cancellation.Token);
                    if (!_isVisible || cancellation.IsCancellationRequested)
                        return;
                    if (verified?.Value != command.Value)
                    {
                        CommandPicker.SelectedItem = null;
                        ShowStatus("The selected command changed or is unavailable. Refresh commands and select it again.");
                        return;
                    }
                }
                var capability = await _device.QueryPropertyAsync(DeviceTags.REACTION_LIMITS, cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;
                if (capability != PropertyQueryResult.VALUE || !SourceAvailable())
                {
                    ShowStatus("The relay did not confirm Reaction support. Close and reopen the editor.");
                    return;
                }

                var result = await _appState.SaveIndexedPropertyAsync(_device, _slot, _original, encoded, cancellation.Token);
                if (!_isVisible || cancellation.IsCancellationRequested)
                    return;
                if (result == IndexedSaveResult.SAVED)
                    await Navigation.PopModalAsync();
                else
                    ShowStatus(result == IndexedSaveResult.SLOT_CHANGED
                            ? "This Reaction slot changed on the relay. Close and reopen the editor."
                            : "The relay did not confirm the Reaction. Check the connection and try again.");
            }
            finally
            {
                _save = null;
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
