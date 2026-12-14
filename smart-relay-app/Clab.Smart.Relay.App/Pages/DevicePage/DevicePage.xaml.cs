using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    [QueryProperty(nameof(DeviceUID), "deviceUID")]
    public partial class DevicePage : ContentPage
    {
        private readonly AppState _appState;

        private string                  _deviceUID;
        private Device                  _device;
        private CancellationTokenSource _deviceWork;
        private EventHandler            _deviceChangedHandler;
        private bool                    _isVisible;
        private bool                    _isConnected;
        private bool                    _isScanning;
        private bool                    _useWideLayout;
        private bool                    _isEditingProperty;
        private bool                    _isOpeningEditor;
        private bool                    _isChangingAutomation;

        private DeviceHeaderView _deviceHeader;
        private Label            _refreshStatus;
        private DeviceStatusView _deviceStatus;
        private PropertyListView _propertyList;
        private RuleListView     _ruleList;
        private ProgramListView  _programList;

        public string DeviceUID
        {
            get => _deviceUID;
            set => MainThread.BeginInvokeOnMainThread(() =>
            {
                _deviceUID = value;
                BindDevice();
            });
        }

        public DevicePage(AppState appState)
        {
            _appState = appState;
            InitializeComponent();
            _useWideLayout = ResponsiveCollectionView.FitsThreeColumns(Width);
            PrepareAndBuild();
            BindingContext = this;
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _isVisible = true;
            _appState.DevicesChanged += OnSessionChanged;
            _appState.MqttConnectionChanged += OnSessionChanged;
            BindDevice();
        }

        protected override void OnDisappearing()
        {
            _isVisible = false;
            _appState.DevicesChanged -= OnSessionChanged;
            _appState.MqttConnectionChanged -= OnSessionChanged;
            StopDeviceWork();
            base.OnDisappearing();
        }

        protected override bool OnBackButtonPressed() => SlotActions.Dismiss() || base.OnBackButtonPressed();

        private void OnSessionChanged(object sender, EventArgs e)
        {
            MainThread.BeginInvokeOnMainThread(BindDevice);
        }

        private Device FindCurrentDevice()
        {
            return _deviceUID != null && _appState.KnownDevices.TryGetValue(_deviceUID, out var device) ? device : null;
        }

        private void BindDevice()
        {
            if (!_isVisible)
                return;

            var device = FindCurrentDevice();
            var isConnected = device != null && _appState.CanOpenDevice(device);
            if (_device == device && _isConnected == isConnected)
            {
                if (device == null)
                    RenderDevice();

                return;
            }

            StopDeviceWork();
            _device = device;
            _isConnected = isConnected;
            _isScanning = isConnected;

            if (device != null)
            {
                var work = new CancellationTokenSource();
                _deviceWork = work;
                var refreshQueued = 0;
                _deviceChangedHandler = (_, _) =>
                {
                    if (Interlocked.Exchange(ref refreshQueued, 1) != 0)
                        return;

                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        Interlocked.Exchange(ref refreshQueued, 0);
                        if (_isVisible && _deviceWork == work && FindCurrentDevice() == device)
                            RenderDevice();
                    });
                };
                device.OnTelemetryUpdate += _deviceChangedHandler;
                device.OnPropertyChanged += _deviceChangedHandler;

                if (isConnected)
                {
                    _ = ScanAllPropertiesAsync(device, work);
                    _ = ScanTimedCommandsAsync(device, work);
                    _ = ScanReactionsAsync(device, work);
                }
            }

            RenderDevice();
        }

        private void StopDeviceWork()
        {
            SlotActions.Dismiss();
            if (_device != null)
            {
                _device.OnTelemetryUpdate -= _deviceChangedHandler;
                _device.OnPropertyChanged -= _deviceChangedHandler;
            }

            var work = _deviceWork;
            _deviceWork = null;
            _deviceChangedHandler = null;
            _device = null;
            _isConnected = false;
            _isScanning = false;
            ResetTimedCommands();
            ResetReactions();
            work?.Cancel();
            work?.Dispose();
        }

        private void RenderDevice()
        {
            var device = _device;
            var snapshot = device?.GetSnapshot();
            _deviceHeader.Title = device?.DeviceUID ?? string.Empty;
            _deviceHeader.Model = snapshot?.ModelName ?? string.Empty;
            _deviceHeader.UpdateTelemetryDetails(snapshot?.HardwareRev, snapshot?.SoftwareRev,
                    snapshot?.RelayOutputCount ?? 0, snapshot?.LatchOutputCount ?? 0);

            _deviceStatus.DeviceStatus = BuildPropertyRows(device?.DeviceUID, snapshot?.Telemetry ?? []);
            _deviceStatus.IsVisible = _deviceStatus.DeviceStatus.Count != 0;
            _propertyList.IsVisible = _ruleList.IsVisible = _programList.IsVisible = _isConnected;
            var properties = snapshot?.Properties ?? [];
            _propertyList.DeviceProperties = BuildPropertyRows(device?.DeviceUID,
                    properties.Where(property => _isConnected && !property.Tag.IsControlProperty() &&
                            (!(property.Tag.IsPulseFilter() || property.Tag.IsOutputDelay()) || device.CanEditTimingProperty(property.Tag))));
            _ruleList.DeviceRules = new ObservableCollection<DeviceRuleInfo>(_isConnected ? BuildRuleRows(device, properties) : []);
            _programList.DevicePrograms = new ObservableCollection<DeviceProgramInfo>(
                    _isConnected ? BuildProgramRows(device, properties) : []);
            RenderTimedCommands(device, properties);
            RenderReactions(properties);
            UpdateRefreshStatus();
            UpdateMaintenance();
        }

        private static IEnumerable<DeviceProgramInfo> BuildProgramRows(Device device, IEnumerable<DevicePropertySnapshot> properties)
        {
            var endSlot = DeviceTags.PROG1 + device.GetProgramSlotCount();
            foreach (var property in properties.Where(property => property.Tag >= DeviceTags.PROG1 &&
                    property.Tag < endSlot).OrderBy(property => property.Tag))
            {
                var program = DeviceProgram.ParseEncoded(property.Value);
                if (program != null)
                {
                    yield return new DeviceProgramInfo
                    {
                        Slot        = property.Tag,
                        Program     = program,
                        StoredValue = property.Value,
                        Enabled     = device.GetAutomationEnabled(property.Tag)
                    };
                }
            }
        }

        private static ObservableCollection<DevicePropertyInfo> BuildPropertyRows(string deviceUID,
                IEnumerable<DevicePropertySnapshot> properties)
        {
            return new ObservableCollection<DevicePropertyInfo>(properties.OrderBy(property => property.Tag)
                    .Select(property => new DevicePropertyInfo { DeviceUID = deviceUID, DeviceProperty = property }));
        }

        private static IEnumerable<DeviceRuleInfo> BuildRuleRows(Device device, IEnumerable<DevicePropertySnapshot> properties)
        {
            var (slots, conditions) = device.GetRuleLimits();
            foreach (var property in properties.Where(property => property.Tag >= DeviceTags.RULE1 &&
                    property.Tag < DeviceTags.RULE1 + slots).OrderBy(property => property.Tag))
            {
                if (string.IsNullOrWhiteSpace(property.Value))
                    continue;

                var rule = new DeviceRule();
                try
                {
                    if (!rule.ParseFrom(Encoding.UTF8.GetString(Convert.FromBase64String(property.Value)), conditions))
                        continue;
                }
                catch (FormatException)
                {
                    continue;
                }

                yield return new DeviceRuleInfo
                {
                    Slot       = property.Tag,
                    Rule       = rule,
                    StoredValue = property.Value,
                    Enabled     = device.GetAutomationEnabled(property.Tag),
                    Index       = property.Tag - DeviceTags.RULE1 + 1,
                    Action      = HumanInteractions.ConvertTagToHuman(rule.Action.Value),
                    UnaryRules  = rule.Rules.Where(condition => condition.Port.HasValue)
                            .Select(condition => condition.FormatForDisplay()).ToArray()
                };
            }
        }

        private void UpdateRefreshStatus()
        {
            _refreshStatus.Text = (_device, _deviceUID, _isConnected, _isScanning) switch
            {
                (null, null, _, _) => "Select a device from Devices.",
                (null, _, _, _)    => "Device unavailable.",
                (_, _, false, _) when _device.LastSeen is { } lastSeen => $"Last known status from {lastSeen.LocalDateTime:g}",
                (_, _, false, _) when _appState.CanViewDevice(_device) => "Waiting for telemetry.",
                (_, _, false, _)   => "Waiting for broker connection.",
                (_, _, _, true)    => "Loading device properties…",
                _                  => string.Empty
            };
            _refreshStatus.IsVisible = _refreshStatus.Text.Length > 0;
            _ruleList.UpdateEmptyState(_isScanning);
            _programList.UpdateEmptyState(_isScanning);
        }

        private async Task ScanAllPropertiesAsync(Device device, CancellationTokenSource work)
        {
            var cancellationToken = work.Token;
            try
            {
                if (!_appState.CanOpenDevice(device))
                    return;

                await Task.WhenAll(device.TryQueryProperty(DeviceTags.RULE_LIMITS, cancellationToken),
                        device.TryQueryProperty(DeviceTags.PROGRAM_LIMITS, cancellationToken),
                        device.RequestAutomationStateAsync(cancellationToken));
                var (ruleSlots, _) = device.GetRuleLimits();
                var programSlots = device.GetProgramSlotCount();
                var knownTags = device.Properties.Keys.ToHashSet();
                var endRule = DeviceTags.RULE1 + ruleSlots;
                var endProgram = DeviceTags.PROG1 + programSlots;
                var tags = new List<DeviceTags>(knownTags.Where(tag =>
                        tag is not (DeviceTags.RULE_LIMITS or DeviceTags.PROGRAM_LIMITS or DeviceTags.CUSTOM_LIMITS or
                                DeviceTags.CUSTOM_DELETE or DeviceTags.REACTION_LIMITS or DeviceTags.REACTION_STATE) &&
                        (tag < DeviceTags.CUSTOM0 || tag > DeviceTags.CUSTOM7) &&
                        (tag < DeviceTags.REACT0 || tag > DeviceTags.REACT31) &&
                        (tag < endRule || tag > DeviceTags.RULE32) &&
                        (tag < endProgram || tag > DeviceTags.PROG32)));
                for (int k = 0; k < Math.Max(programSlots, ruleSlots); k++)
                {
                    var program = DeviceTags.PROG1 + k;
                    if (k < programSlots && !knownTags.Contains(program))
                        tags.Add(program);

                    var rule = DeviceTags.RULE1 + k;
                    if (k < ruleSlots && !knownTags.Contains(rule))
                        tags.Add(rule);
                }

                foreach (var tag in tags)
                {
                    if (cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device))
                        return;

                    await device.TryQueryProperty(tag, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Device property scan failed with {exception.GetType().Name}.");
            }
            finally
            {
                if (_deviceWork == work)
                {
                    _isScanning = false;
                    UpdateRefreshStatus();
                }
            }
        }

        private void OnPageSizeChanged(object sender, EventArgs e)
        {
            var useWideLayout = ResponsiveCollectionView.FitsThreeColumns(Width);
            if (_deviceHeader == null || _useWideLayout == useWideLayout)
                return;

            _useWideLayout = useWideLayout;
            PrepareAndBuild();
            if (_isVisible)
                RenderDevice();
        }

        private void PrepareAndBuild()
        {
            _deviceHeader = new DeviceHeaderView();
            _refreshStatus = new Label { Margin = new Thickness(20, 0, 20, 10), IsVisible = false };
            _deviceStatus = new DeviceStatusView();
            _propertyList = new PropertyListView { OnEditPropertyAsync = EditPropertyAsync };
            _ruleList = new RuleListView();
            _programList = new ProgramListView();
            BuildTimedCommands();
            BuildReactions();

            _ruleList.OnAddRuleClicked = () => OpenRuleEditorAsync(null);
            _ruleList.OnEditRuleClicked = rule => OpenAutomationActionsAsync($"Rule {rule.Index}", rule.Slot, rule.StoredValue,
                    [rule.Rule.Action.Value], () => OpenRuleEditorAsync(rule));
            _programList.OnAddProgramClicked = () => OpenProgramEditorAsync(null);
            _programList.OnEditProgramClicked = program => OpenAutomationActionsAsync($"Program {program.Index}",
                    program.Slot, program.StoredValue, program.Program.Outputs, () => OpenProgramEditorAsync(program));

            if (_useWideLayout)
                BuildDesktop();
            else
                BuildMobile();
        }

        private async Task OpenAutomationActionsAsync(string title, DeviceTags slot, string storedValue,
                IEnumerable<DeviceTags> outputs, Func<Task> openEditorAsync)
        {
            var device = _device;
            if (_isChangingAutomation || _isOpeningEditor || _isEditingProperty ||
                    !_isVisible || device == null || !_appState.CanOpenDevice(device))
                return;

            var isReaction = slot is >= DeviceTags.REACT0 and <= DeviceTags.REACT31;
            var enabled = device.GetAutomationEnabled(slot);
            if (!enabled.HasValue)
            {
                await openEditorAsync();
                return;
            }

            var cancellationToken = _deviceWork.Token;
            _isChangingAutomation = true;
            try
            {
                var toggle = enabled.Value ? "Pause" : "Resume";
                var action = await ShowSlotActionsAsync(title, "Edit", toggle, "Delete");
                if (cancellationToken.IsCancellationRequested)
                    return;

                if (action == "Edit")
                {
                    _isChangingAutomation = false;
                    await openEditorAsync();
                    return;
                }

                if (action != toggle && action != "Delete")
                    return;

                var deleting = action == "Delete";
                if (deleting && !await DisplayAlertAsync($"Delete {title.ToLowerInvariant()}?",
                        "This removes the automation from the relay and frees its slot.", "Delete", "Cancel"))
                    return;
                if (cancellationToken.IsCancellationRequested)
                    return;

                var result = await device.ChangeAutomationAsync(slot, storedValue,
                        deleting ? null : !enabled.Value, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return;

                if (isReaction)
                    await device.QueryPropertyAsync(DeviceTags.REACTION_STATE, cancellationToken);

                if (result?.Applied != true)
                {
                    var message = result?.Status switch
                    {
                        "conflict" => "The automation changed on the relay. Review the current entry and try again.",
                        "rejected" => "The relay rejected the change.",
                        _          => "The relay did not confirm the change. Check the current state before retrying."
                    };
                    if (!isReaction)
                        await device.RequestAutomationStateAsync(cancellationToken);
                    await device.TryQueryProperty(slot, cancellationToken);
                    if (!cancellationToken.IsCancellationRequested)
                        await DisplayAlertAsync(title, message, "Close");
                }
                else if (deleting || enabled.Value)
                {
                    var requested = outputs.Where(result.IsRequested).Distinct().Select(HumanInteractions.ConvertTagToHuman).ToArray();
                    if (requested.Length > 0)
                    {
                        var outputNames = string.Join(", ", requested);
                        await DisplayAlertAsync(title,
                                $"Another automation or an override is still requesting: {outputNames}.", "Close");
                    }
                }
            }
            catch (Exception exception)
            {
                if (exception is not OperationCanceledException)
                    Debug.WriteLine($"Automation action failed with {exception.GetType().Name}.");
            }
            finally
            {
                _isChangingAutomation = false;
            }
        }

        private async Task<string> ShowSlotActionsAsync(string title, params string[] actions)
        {
            DeviceBody.IsEnabled = false;
            try
            {
                return await SlotActions.ShowAsync(title, actions);
            }
            finally
            {
                DeviceBody.IsEnabled = true;
            }
        }

        private Task OpenRuleEditorAsync(DeviceRuleInfo existing)
        {
            return OpenScheduleEditorAsync(DeviceTags.RULE1, existing?.Slot,
                    (device, slot) => new SetRuleModal(_appState, device, slot, existing));
        }

        private Task OpenProgramEditorAsync(DeviceProgramInfo existing)
        {
            return OpenScheduleEditorAsync(DeviceTags.PROG1, existing?.Slot,
                    (device, slot) => new SetProgramModal(_appState, device, slot, existing));
        }

        private async Task OpenScheduleEditorAsync(DeviceTags firstSlot, DeviceTags? selected,
                Func<Device, DeviceTags, ContentPage> createEditor)
        {
            var device = _device;
            if (_isOpeningEditor || _isEditingProperty || _isChangingAutomation ||
                    !_isVisible || device == null || !_appState.CanOpenDevice(device))
                return;

            var isProgram = firstSlot == DeviceTags.PROG1;
            var title = isProgram ? "Programs" : "Rules";
            var limitsTag = isProgram ? DeviceTags.PROGRAM_LIMITS : DeviceTags.RULE_LIMITS;
            var cancellationToken = _deviceWork.Token;
            _isOpeningEditor = true;
            try
            {
                if (!GetReportedSlotCount().HasValue)
                    await device.TryQueryProperty(limitsTag, cancellationToken);

                if (cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device))
                    return;

                var slotCount = GetReportedSlotCount();
                if (!slotCount.HasValue)
                {
                    await DisplayAlertAsync(title, "The relay must report its slot limits before changes can be saved.", "Close");
                    return;
                }

                if (selected is DeviceTags existingSlot)
                {
                    if (existingSlot < firstSlot || existingSlot >= firstSlot + slotCount.Value)
                        return;

                    await Navigation.PushModalAsync(createEditor(device, existingSlot));
                    return;
                }

                for (int k = 0; k < slotCount.Value; k++)
                {
                    var slot = firstSlot + k;
                    var result = await device.QueryPropertyAsync(slot, cancellationToken);
                    if (cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device))
                        return;

                    if (result == PropertyQueryResult.NOT_FOUND)
                    {
                        await Navigation.PushModalAsync(createEditor(device, slot));
                        return;
                    }

                    if (result == PropertyQueryResult.UNCONFIRMED)
                    {
                        await DisplayAlertAsync(title, "The relay did not confirm an available slot. Try again.", "Close");
                        return;
                    }
                }

                var message = slotCount.Value == 0 ? "This relay reports no program slots." : "All slots are in use.";
                await DisplayAlertAsync(title, message, "Close");
            }
            finally
            {
                _isOpeningEditor = false;
            }

            int? GetReportedSlotCount()
            {
                if (isProgram)
                    return device.GetReportedProgramSlotCount();

                var (slots, conditions) = device.GetRuleLimits();
                return conditions.HasValue ? slots : null;
            }
        }

        private async Task EditPropertyAsync(DevicePropertyInfo property)
        {
            var device = _device;
            var tag = property.DeviceProperty.Tag;
            if (_isEditingProperty || _isOpeningEditor || !_isVisible || device == null || device != FindCurrentDevice() ||
                    !_appState.CanOpenDevice(device) ||
                    device.DeviceUID != property.DeviceUID || (tag != DeviceTags.OVERRIDE && !device.CanEditTimingProperty(tag)))
                return;

            _isEditingProperty = true;
            try
            {
                ContentPage editor = tag == DeviceTags.OVERRIDE
                        ? new SetOverrideModal(_appState, device)
                        : new SetPropertyModal(_appState, device, tag);
                await Navigation.PushModalAsync(editor);
            }
            finally
            {
                _isEditingProperty = false;
            }
        }

        private void BuildMobile()
        {
            DeviceBody.Content = new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Padding = new Thickness(10, 0, 10, 12),
                    Spacing = 10,
                    Children = { BuildDeviceHeading(), _deviceStatus, _propertyList, _commandSection, _reactionSection, _ruleList, _programList }
                }
            };
        }

        private void BuildDesktop()
        {
            var mainGrid = new Grid
            {
                RowDefinitions = { new RowDefinition { Height = GridLength.Star } },
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Star },
                    new ColumnDefinition { Width = GridLength.Star }
                },
                Margin = 10,
                RowSpacing = 10,
                ColumnSpacing = 10
            };

            mainGrid.AddWithSpan(new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Children = { BuildDeviceHeading(), _deviceStatus, _propertyList },
                    Spacing = 10,
                    Margin = 10
                }
            }, 0, 0);
            mainGrid.AddWithSpan(new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Children = { _commandSection, _reactionSection, _ruleList, _programList },
                    Spacing = 10,
                    Margin = 10
                }
            }, 0, 1);
            DeviceBody.Content = mainGrid;
        }
    }
}
