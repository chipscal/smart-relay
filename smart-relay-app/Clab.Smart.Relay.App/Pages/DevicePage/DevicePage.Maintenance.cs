using System.Diagnostics;

namespace Clab.Smart.Relay.App
{
    public partial class DevicePage
    {
        private const string RestartRelay = "Restart relay";
        private const string RefreshLatchOutputs = "Refresh latch outputs";

        private ImageButton _maintenanceButton;
        private Label  _maintenanceStatus;
        private Device _maintenanceDevice;
        private string _maintenanceMessage;
        private bool   _maintenanceInProgress;

        private View BuildDeviceHeading()
        {
            var template = (DataTemplate)Resources["MaintenanceButtonTemplate"];
            var menuButton = (ImageButton)template.CreateContent();
            _maintenanceButton = menuButton;
#if IOS || MACCATALYST
            menuButton.HandlerChanged += (_, _) => UpdateAppleMenu();
#else
            menuButton.Clicked += (_, _) => OpenMaintenanceMenu(menuButton);
#endif

            var header = new Grid
            {
                ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
                Children = { _deviceHeader }
            };
            header.Add(menuButton, column: 1);
            _maintenanceStatus = new Label
            {
                Margin = new Thickness(20, 0, 20, 10),
                IsVisible = false,
                LineBreakMode = LineBreakMode.WordWrap
            };
            return new VerticalStackLayout
            {
                Children = { header, _refreshStatus, _maintenanceStatus }
            };
        }

        private void UpdateMaintenance()
        {
            _maintenanceButton.IsVisible = _isConnected;
            _maintenanceButton.IsEnabled = !_maintenanceInProgress;
            _maintenanceStatus.Text = _maintenanceDevice == _device ? _maintenanceMessage : string.Empty;
            _maintenanceStatus.IsVisible = !string.IsNullOrEmpty(_maintenanceStatus.Text);
#if IOS || MACCATALYST
            UpdateAppleMenu();
#endif
        }

#if IOS || MACCATALYST
        private void UpdateAppleMenu()
        {
            if (_maintenanceButton.Handler?.PlatformView is not UIKit.UIButton anchor)
                return;

            var hasLatchOutputs = _device?.LatchOutputCount > 0;
            if (anchor.Menu?.Children.Length == (hasLatchOutputs ? 2 : 1))
                return;

            var actions = new List<UIKit.UIMenuElement>
            {
                UIKit.UIAction.Create(RestartRelay, null, null, async _ => await RunMaintenanceAsync(_device, RestartRelay))
            };
            if (hasLatchOutputs)
                actions.Add(UIKit.UIAction.Create(RefreshLatchOutputs, null, null,
                        async _ => await RunMaintenanceAsync(_device, RefreshLatchOutputs)));
            anchor.Menu = UIKit.UIMenu.Create(actions.ToArray());
            anchor.ShowsMenuAsPrimaryAction = true;
        }
#else
        private void OpenMaintenanceMenu(ImageButton button)
        {
            var device = _device;
            if (_maintenanceInProgress || !_isVisible || device == null || !_appState.CanOpenDevice(device))
                return;

            var work = _deviceWork;
            var actions = device.LatchOutputCount > 0 ? new[] { RestartRelay, RefreshLatchOutputs } : [RestartRelay];

            async Task RunSelectedActionAsync(string action)
            {
                await Task.Yield();
                if (button == _maintenanceButton && _deviceWork == work)
                    await RunMaintenanceAsync(device, action);
            }

#if WINDOWS
            if (button.Handler?.PlatformView is not Microsoft.UI.Xaml.FrameworkElement anchor)
                return;

            var menu = new Microsoft.UI.Xaml.Controls.MenuFlyout
            {
                Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
            };
            foreach (var action in actions)
            {
                var item = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = action };
                item.Click += async (_, _) => await RunSelectedActionAsync(action);
                menu.Items.Add(item);
            }
            menu.ShowAt(anchor);
#elif ANDROID
            if (button.Handler?.PlatformView is not Android.Views.View anchor)
                return;

            var menu = new Android.Widget.PopupMenu(anchor.Context, anchor, Android.Views.GravityFlags.End);
            for (int k = 0; k < actions.Length; k++)
            {
                using var title = new Java.Lang.String(actions[k]);
                menu.Menu.Add(0, k, k, title);
            }
            menu.MenuItemClick += async (_, args) =>
            {
                args.Handled = true;
                await RunSelectedActionAsync(actions[args.Item.ItemId]);
            };
            menu.DismissEvent += (_, _) => button.Dispatcher.Dispatch(menu.Dispose);
            menu.Show();
#endif
        }
#endif

        private async Task RunMaintenanceAsync(Device device, string action)
        {
            if (_maintenanceInProgress || !_isVisible || device == null || device != _device || !_appState.CanOpenDevice(device))
                return;

            var cancellationToken = _deviceWork.Token;
            _maintenanceInProgress = true;
            UpdateMaintenance();
            try
            {
                var confirmation = action switch
                {
                    RestartRelay => "The relay will disconnect during restart. If it hosts the local broker, the app will try to reconnect.",
                    RefreshLatchOutputs => "The relay will reapply the current state to its latch outputs.",
                    _ => null
                };
                if (confirmation == null || cancellationToken.IsCancellationRequested)
                    return;
                var button = action == RestartRelay ? "Restart" : "Refresh";
                if (!await DisplayAlertAsync($"{action}?", confirmation, button, "Cancel") ||
                        cancellationToken.IsCancellationRequested || !_appState.CanOpenDevice(device) ||
                        (action == RefreshLatchOutputs && device.LatchOutputCount == 0))
                    return;

                _maintenanceDevice = device;
                _maintenanceMessage = action == RestartRelay ? "Sending restart request…" : "Waiting for latch refresh confirmation…";
                UpdateMaintenance();

                if (action == RestartRelay)
                {
                    _maintenanceMessage = await device.TryRestartAsync(cancellationToken)
                            ? "Restart request sent. Wait for telemetry. Use Scan if the broker stays disconnected."
                            : "The broker is disconnected. Reconnect before sending a restart request.";
                }
                else
                {
                    var result = await device.RequestLatchRefreshAsync(cancellationToken);
                    _maintenanceMessage = result switch
                    {
                        DeviceCommandResult.ACKNOWLEDGED => "Latch refresh confirmed.",
                        DeviceCommandResult.REJECTED     => "The relay rejected the latch refresh.",
                        _                                => "Latch refresh confirmation timed out or the broker disconnected."
                    };
                }
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Device maintenance ended with {exception.GetType().Name}.");
                if (_isVisible && FindCurrentDevice() == device)
                {
                    _maintenanceDevice = device;
                    _maintenanceMessage = "The relay's response is unknown. Check the device before retrying.";
                }
            }
            finally
            {
                _maintenanceInProgress = false;
                if (_isVisible)
                    UpdateMaintenance();
            }
        }
    }
}
