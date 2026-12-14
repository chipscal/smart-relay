using Clab.Smart.Relay.App.Common;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Layouts;

namespace Clab.Smart.Relay.App
{
    public partial class DevicePage
    {
        private readonly HashSet<DeviceTags> _checkedReactionSlots = [];
        private ReactionLimits          _reactionLimits;
        private VerticalStackLayout     _reactionSection;
        private VerticalStackLayout     _reactionCards;
        private DeviceSlotSectionHeader _reactionHeading;
        private Label                   _reactionStatus;
        private ReactionRow[]           _renderedReactions = [];
        private bool                    _scanningReactions;
        private bool                    _reactionStateConfirmed;

        private sealed record ReactionRow(DeviceTags Slot, string Value, bool? Enabled);

        private void BuildReactions()
        {
            _reactionHeading = new DeviceSlotSectionHeader { Title = "Reactions", AddDescription = "Add Reaction" };
            _reactionHeading.AddClicked += async (_, _) => await OpenReactionEditorAsync(null);
            _reactionCards = new VerticalStackLayout { Spacing = 8, Margin = 5 };
            _reactionStatus = new Label { IsVisible = false };
            _reactionStatus.SetDynamicResource(StyleProperty, "DeviceSectionStatus");
            _reactionSection = new VerticalStackLayout
            {
                IsVisible = false, Children = { _reactionHeading, _reactionStatus, _reactionCards }
            };
            _renderedReactions = [];
        }

        private void ResetReactions()
        {
            _reactionLimits = null;
            _scanningReactions = false;
            _reactionStateConfirmed = false;
            _checkedReactionSlots.Clear();
            _renderedReactions = [];
            _reactionCards.Children.Clear();
            _reactionSection.IsVisible = false;
        }

        private async Task ScanReactionsAsync(Device device, CancellationTokenSource work)
        {
            var cancellationToken = work.Token;
            _scanningReactions = true;
            try
            {
                if (await device.QueryPropertyAsync(DeviceTags.REACTION_LIMITS, cancellationToken) != PropertyQueryResult.VALUE ||
                        _deviceWork != work || cancellationToken.IsCancellationRequested)
                    return;

                _reactionLimits = device.GetReactionLimits();
                if (_reactionLimits == null)
                    return;

                RenderReactions(device.GetSnapshot().Properties);
                var state = await device.QueryPropertyAsync(DeviceTags.REACTION_STATE, cancellationToken);
                if (_deviceWork != work || cancellationToken.IsCancellationRequested)
                    return;
                _reactionStateConfirmed = state == PropertyQueryResult.VALUE;

                for (int k = 0; k < _reactionLimits.SlotCount; k++)
                {
                    if (!_appState.CanOpenDevice(device))
                        return;
                    var slot = DeviceTags.REACT0 + k;
                    var result = await device.QueryPropertyAsync(slot, cancellationToken);
                    if (_deviceWork != work || cancellationToken.IsCancellationRequested)
                        return;
                    if (result != PropertyQueryResult.UNCONFIRMED)
                        _checkedReactionSlots.Add(slot);
                    RenderReactions(device.GetSnapshot().Properties);
                }
            }
            finally
            {
                if (_deviceWork == work)
                {
                    _scanningReactions = false;
                    RenderReactions(device.GetSnapshot().Properties);
                }
            }
        }

        private void RenderReactions(IEnumerable<DevicePropertySnapshot> properties)
        {
            var limits = _reactionLimits;
            _reactionSection.IsVisible = _isConnected && limits != null;
            if (!_reactionSection.IsVisible)
                return;

            var rows = properties.Where(property => limits.Supports(property.Tag) && _checkedReactionSlots.Contains(property.Tag))
                    .OrderBy(property => property.Tag)
                    .Select(property => new ReactionRow(property.Tag, property.Value,
                            _reactionStateConfirmed ? _device.GetAutomationEnabled(property.Tag) : null))
                    .ToArray();
            _reactionHeading.CanAdd = !_scanningReactions && _device.GetChannels()?.Inputs.Any(IsReactionInput) == true &&
                    (_checkedReactionSlots.Count > rows.Length || _checkedReactionSlots.Count < limits.SlotCount);
            _reactionStatus.Text = _scanningReactions ? "Loading Reactions…" :
                    _checkedReactionSlots.Count < limits.SlotCount ? "Some Reaction slots could not be confirmed." :
                    rows.Length == 0 ? "No reactions found." : null;
            _reactionStatus.IsVisible = _reactionStatus.Text != null;
            if (_renderedReactions.SequenceEqual(rows))
                return;

            _renderedReactions = rows;
            _reactionCards.Children.Clear();
            foreach (var row in rows)
                _reactionCards.Children.Add(BuildReactionCard(row, limits));
        }

        private static bool IsReactionInput(DeviceTags tag) =>
                tag is >= DeviceTags.DIGITAL_INPUT1 and <= DeviceTags.DIGITAL_INPUT32;

        private View BuildReactionCard(ReactionRow row, ReactionLimits limits)
        {
            var definition = ReactionDefinition.Parse(row.Value, limits);
            var details = new VerticalStackLayout { Spacing = 4 };
            var edge = definition?.Conditions.Single(condition => condition.IsEdge);
            var trigger = new Label { Text = edge == null ? "Unsupported Reaction definition" :
                    HumanInteractions.ConvertTagToHuman(edge.Input) };
            trigger.SetDynamicResource(StyleProperty, "DeviceSlotPrimaryText");
            if (definition != null)
            {
                trigger.Margin = new Thickness(0, 0, 8, 0);
                var transition = new Border
                {
                    StrokeShape = new RoundRectangle { CornerRadius = 12 },
                    Content = new Label { Text = edge.Operator == '^' ? "Rising" : "Falling", FontSize = 12,
                            FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.NoWrap }
                };
                transition.SetDynamicResource(StyleProperty, "DeviceValueChip");
                details.Children.Add(new FlexLayout
                {
                    Wrap = FlexWrap.Wrap, AlignItems = FlexAlignItems.Center, Children = { trigger, transition }
                });
                foreach (var condition in definition.Conditions.Where(condition => !condition.IsEdge))
                    details.Children.Add(new Label { Text = condition.Description });
                details.Children.Add(new Label { Text = definition.Action?.Description ?? "Log only" });
            }
            else
                details.Children.Add(trigger);
            if (row.Enabled == false)
                details.Children.Add(new Label { Text = "Paused", FontAttributes = FontAttributes.Bold });

            var edit = new Button { Text = row.Enabled.HasValue ? "Actions" : "Edit", IsEnabled = definition != null };
            edit.SetDynamicResource(WidthRequestProperty, "DeviceCardActionWidth");
            var index = row.Slot - DeviceTags.REACT0 + 1;
            SemanticProperties.SetDescription(edit, row.Enabled.HasValue ? $"Actions for Reaction {index}" : $"Edit Reaction {index}");
            edit.Clicked += async (_, _) =>
            {
                if (row.Enabled.HasValue)
                    await OpenAutomationActionsAsync($"Reaction {index}", row.Slot, row.Value, [], () => OpenReactionEditorAsync(row));
                else
                    await OpenReactionEditorAsync(row);
            };
            return new DeviceSlotCard { Index = index, Details = details, Actions = edit };
        }

        private async Task OpenReactionEditorAsync(ReactionRow row)
        {
            var device = _device;
            var limits = _reactionLimits;
            if (_isOpeningEditor || _isEditingProperty || _isChangingAutomation || !_isVisible ||
                    device == null || limits == null || !_appState.CanOpenDevice(device))
                return;

            var cancellationToken = _deviceWork.Token;
            _isOpeningEditor = true;
            try
            {
                if (row != null)
                {
                    var definition = ReactionDefinition.Parse(row.Value, limits);
                    if (definition != null)
                        await Navigation.PushModalAsync(new SetReactionModal(_appState, device, limits, row.Slot, row.Value, definition));
                    return;
                }

                var unconfirmed = false;
                for (int k = 0; k < limits.SlotCount; k++)
                {
                    var slot = DeviceTags.REACT0 + k;
                    var result = await device.QueryPropertyAsync(slot, cancellationToken);
                    if (cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device))
                        return;
                    if (result == PropertyQueryResult.NOT_FOUND)
                    {
                        await Navigation.PushModalAsync(new SetReactionModal(_appState, device, limits, slot, null, null));
                        return;
                    }
                    unconfirmed |= result == PropertyQueryResult.UNCONFIRMED;
                }

                await DisplayAlertAsync("Reactions", unconfirmed ? "The relay did not confirm an available slot. Try again."
                        : "All Reaction slots are in use.", "Close");
            }
            finally
            {
                _isOpeningEditor = false;
            }
        }
    }
}
