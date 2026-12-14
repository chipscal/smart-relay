using System.Diagnostics;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class DevicePage
    {
        private readonly HashSet<DeviceTags>           _checkedCommandSlots = [];
        private readonly HashSet<DeviceTags>           _pendingCommands = [];
        private readonly Dictionary<DeviceTags, string> _commandMessages = [];

        private VerticalStackLayout _commandSection;
        private VerticalStackLayout _commandCards;
        private DeviceSlotSectionHeader _commandHeading;
        private Label               _commandStatus;
        private TimedCommandLimits  _commandLimits;
        private TimedCommandRow[]   _renderedCommands = [];
        private bool               _scanningCommands;
        private bool               _commandDeleteReported;

        private sealed record TimedCommandRow(DeviceTags Slot, TimedCommandDefinition Definition,
                string StoredValue, bool Pending, string Message)
        {
            public int Index => Slot - DeviceTags.CUSTOM0 + 1;
        }

        private void BuildTimedCommands()
        {
            _commandHeading = new DeviceSlotSectionHeader { Title = "Commands", AddDescription = "Add timed command" };
            _commandHeading.AddClicked += async (_, _) => await OpenTimedCommandEditorAsync(null);
            _commandCards = new VerticalStackLayout { Spacing = 8, Margin = 5 };
            _commandStatus = new Label { IsVisible = false };
            _commandStatus.SetDynamicResource(StyleProperty, "DeviceSectionStatus");
            _commandSection = new VerticalStackLayout
            {
                IsVisible = false, Children = { _commandHeading, _commandStatus, _commandCards }
            };
            _renderedCommands = [];
        }

        private void ResetTimedCommands()
        {
            _commandLimits = null;
            _scanningCommands = false;
            _commandDeleteReported = false;
            _checkedCommandSlots.Clear();
            _pendingCommands.Clear();
            _commandMessages.Clear();
            _renderedCommands = [];
            _commandCards.Children.Clear();
            _commandSection.IsVisible = false;
        }

        private async Task ScanTimedCommandsAsync(Device device, CancellationTokenSource work)
        {
            var cancellationToken = work.Token;
            _scanningCommands = true;
            try
            {
                var result = await device.QueryPropertyAsync(DeviceTags.CUSTOM_LIMITS, cancellationToken);
                if (_deviceWork != work || cancellationToken.IsCancellationRequested || result != PropertyQueryResult.VALUE)
                    return;

                _commandLimits = device.GetTimedCommandLimits();
                if (_commandLimits == null)
                    return;

                RenderTimedCommands(device, device.GetSnapshot().Properties);
                var deletion = await device.QueryPropertyAsync(DeviceTags.CUSTOM_DELETE, cancellationToken);
                if (_deviceWork != work || cancellationToken.IsCancellationRequested)
                    return;
                _commandDeleteReported = deletion == PropertyQueryResult.VALUE;

                for (int k = 0; k < _commandLimits.SlotCount; k++)
                {
                    if (cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device))
                        return;
                    var slot = DeviceTags.CUSTOM0 + k;
                    var slotResult = await device.QueryPropertyAsync(slot, cancellationToken);
                    if (_deviceWork != work || cancellationToken.IsCancellationRequested)
                        return;
                    if (slotResult != PropertyQueryResult.UNCONFIRMED)
                        _checkedCommandSlots.Add(slot);
                    RenderTimedCommands(device, device.GetSnapshot().Properties);
                }
            }
            catch (Exception exception)
            {
                if (exception is not OperationCanceledException)
                    Debug.WriteLine($"Timed command scan failed with {exception.GetType().Name}.");
            }
            finally
            {
                if (_deviceWork == work)
                {
                    _scanningCommands = false;
                    RenderTimedCommands(device, device.GetSnapshot().Properties);
                }
            }
        }

        private void RenderTimedCommands(Device device, IEnumerable<DevicePropertySnapshot> properties)
        {
            var limits = _commandLimits;
            _commandSection.IsVisible = _isConnected && limits != null;
            if (!_commandSection.IsVisible)
                return;

            var outputs = device.GetChannels()?.Outputs.ToHashSet() ?? [];
            var rows = properties.Where(property => limits.Supports(property.Tag) && _checkedCommandSlots.Contains(property.Tag))
                    .OrderBy(property => property.Tag)
                    .Select(property => new TimedCommandRow(property.Tag, TimedCommandDefinition.Parse(property.Value, limits),
                            property.Value, _pendingCommands.Contains(property.Tag), _commandMessages.GetValueOrDefault(property.Tag)))
                    .Where(row => row.Definition != null && outputs.Contains(row.Definition.Output))
                    .ToArray();
            _commandHeading.CanAdd = !_scanningCommands && rows.Length < limits.SlotCount && outputs.Count != 0;
            _commandStatus.Text = _scanningCommands ? "Loading commands…" :
                    _checkedCommandSlots.Count < limits.SlotCount ? "Some command slots could not be confirmed." :
                    rows.Length == 0 ? "No commands found." : null;
            _commandStatus.IsVisible = _commandStatus.Text != null;
            if (_renderedCommands.SequenceEqual(rows))
                return;

            _renderedCommands = rows;
            _commandCards.Children.Clear();
            foreach (var row in rows)
                _commandCards.Children.Add(BuildTimedCommandCard(device, row));
        }

        private View BuildTimedCommandCard(Device device, TimedCommandRow row)
        {
            var duration = new Label { Text = $"{row.Definition.Duration} ms" };
            duration.SetDynamicResource(StyleProperty, "DeviceSlotPrimaryText");
            var description = new VerticalStackLayout { Spacing = 4, Children = { duration } };
            if (row.Message != null)
                description.Children.Add(new Label { Text = row.Message });

            var menu = new Button { Text = "Actions", IsEnabled = !row.Pending };
            menu.SetDynamicResource(WidthRequestProperty, "DeviceCardActionWidth");
            SemanticProperties.SetDescription(menu, $"Actions for command {row.Index}");
            menu.Clicked += async (_, _) => await OpenTimedCommandActionsAsync(device, row);

            if (row.Pending)
                description.Children.Add(new Label { Text = "Sending…" });

            var output = new Label
            {
                Text = HumanInteractions.ConvertTagToHuman(row.Definition.Output),
                FontAttributes = FontAttributes.Bold,
                HorizontalTextAlignment = TextAlignment.Center
            };
            var actions = new VerticalStackLayout { Spacing = 6, Children = { output, menu } };
            return new DeviceSlotCard { Index = row.Index, Details = description, Actions = actions };
        }

        private async Task OpenTimedCommandActionsAsync(Device device, TimedCommandRow row)
        {
            if (_isChangingAutomation || _isOpeningEditor || _isEditingProperty || !_isVisible ||
                    _device != device || !_appState.CanOpenDevice(device) || _pendingCommands.Contains(row.Slot))
                return;

            var cancellationToken = _deviceWork.Token;
            var title = HumanInteractions.ConvertTagToHuman(row.Slot);
            var canDelete = _commandDeleteReported && device.CanDeleteTimedCommand(row.Slot);
            _isChangingAutomation = true;
            string action;
            try
            {
                action = await ShowSlotActionsAsync(title, canDelete ? ["Execute", "Edit", "Delete"] : ["Execute", "Edit"]);
                if (action == "Delete" && !cancellationToken.IsCancellationRequested)
                    await DeleteTimedCommandAsync(device, row, title, cancellationToken);
            }
            finally
            {
                _isChangingAutomation = false;
            }

            if (cancellationToken.IsCancellationRequested)
                return;
            if (action == "Edit")
                await OpenTimedCommandEditorAsync(row);
            else if (action == "Execute")
                await ExecuteTimedCommandAsync(device, row);
        }

        private async Task DeleteTimedCommandAsync(Device device, TimedCommandRow row, string title,
                CancellationToken cancellationToken)
        {
            if (!await DisplayAlertAsync($"Delete {title}?",
                    "This removes the command from the relay and frees its slot.", "Delete", "Cancel") ||
                    cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device))
                return;

            var result = await device.DeleteTimedCommandAsync(row.Slot, row.StoredValue, cancellationToken);
            if (result?.Applied == true || cancellationToken.IsCancellationRequested)
                return;

            var current = await device.QueryPropertyAsync(row.Slot, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return;

            var message = result?.Status switch
            {
                "conflict" => "This command slot changed on the relay. Review the current command and try again.",
                "rejected" => "The relay rejected the deletion.",
                _          => current == PropertyQueryResult.NOT_FOUND
                        ? "The relay reports this slot is empty."
                        : "The relay did not confirm the deletion. Check the command before retrying."
            };
            await DisplayAlertAsync(title, message, "Close");
        }

        private async Task OpenTimedCommandEditorAsync(TimedCommandRow row)
        {
            var device = _device;
            var limits = _commandLimits;
            if (_isOpeningEditor || _isEditingProperty || _isChangingAutomation || !_isVisible ||
                    device == null || limits == null || !_appState.CanOpenDevice(device) ||
                    (row != null && _pendingCommands.Contains(row.Slot)))
                return;

            var cancellationToken = _deviceWork.Token;
            _isOpeningEditor = true;
            try
            {
                if (row != null)
                {
                    await Navigation.PushModalAsync(new SetTimedCommandModal(_appState, device, row.Slot,
                            row.StoredValue, row.Definition));
                    return;
                }

                for (int k = 0; k < limits.SlotCount; k++)
                {
                    var slot = DeviceTags.CUSTOM0 + k;
                    var result = await device.QueryPropertyAsync(slot, cancellationToken);
                    if (cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device))
                        return;

                    if (result == PropertyQueryResult.NOT_FOUND)
                    {
                        await Navigation.PushModalAsync(new SetTimedCommandModal(_appState, device, slot, null, null));
                        return;
                    }
                    if (result == PropertyQueryResult.UNCONFIRMED)
                    {
                        await DisplayAlertAsync("Commands", "The relay did not confirm an available slot. Try again.", "Close");
                        return;
                    }
                }

                await DisplayAlertAsync("Commands", "All command slots are in use.", "Close");
            }
            finally
            {
                _isOpeningEditor = false;
            }
        }

        private async Task ExecuteTimedCommandAsync(Device device, TimedCommandRow row)
        {
            if (!_isVisible || _device != device || !_isConnected || !_appState.CanOpenDevice(device) ||
                    _commandLimits?.Supports(row.Slot) != true ||
                    device.GetSnapshot().Properties.FirstOrDefault(property => property.Tag == row.Slot)?.Value != row.StoredValue ||
                    !_pendingCommands.Add(row.Slot))
                return;

            var work = _deviceWork;
            _commandMessages.Remove(row.Slot);
            RenderTimedCommands(device, device.GetSnapshot().Properties);
            try
            {
                var result = await device.ExecuteTimedCommandAsync(row.Slot, work.Token);
                if (_deviceWork == work)
                    _commandMessages[row.Slot] = result switch
                    {
                        TimedCommandResult.ACCEPTED => "Request accepted.",
                        TimedCommandResult.BUSY     => "Rejected: output busy or unavailable.",
                        TimedCommandResult.REJECTED => "The relay rejected the request.",
                        _                           => "Execution unconfirmed. Check the output before retrying."
                    };
            }
            finally
            {
                if (_deviceWork == work)
                {
                    _pendingCommands.Remove(row.Slot);
                    RenderTimedCommands(device, device.GetSnapshot().Properties);
                }
            }
        }
    }
}
