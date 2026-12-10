using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class SetPropertyModal : ContentPage
    {
        private readonly AppState   _appState;
        private readonly Device     _device;
        private readonly DeviceTags _tag;

        private CancellationTokenSource _writeCancellation;
        private bool _isVisible;

        public string DeviceUID    => _device.DeviceUID;
        public string ModelName    { get; }
        public string PropertyName => HumanInteractions.ConvertTagToHuman(_tag);

        public SetPropertyModal(AppState appState, Device device, DeviceTags tag)
        {
            _appState = appState;
            _device = device;
            _tag = tag;

            var snapshot = device.GetSnapshot();
            ModelName = snapshot.ModelName;
            var property = snapshot.Properties.FirstOrDefault(property => property.Tag == tag);
            var values = HumanInteractions.ConvertPropertyToHuman(tag, property?.Value)?.ToArray();

            InitializeComponent();
            BindingContext = this;

            var isPulseFilter = tag.IsPulseFilter();
            PrimaryLabel.Text = isPulseFilter ? "Filter delay (ms)" : "Start delay (s)";
            StopDelayFields.IsVisible = !isPulseFilter;
            PrimaryEntry.Text = values?.FirstOrDefault();
            StopDelayEntry.Text = values?.Skip(1).FirstOrDefault();
            if (values == null)
                ShowStatus("No current value reported.");
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _isVisible = true;
        }

        protected override void OnDisappearing()
        {
            _isVisible = false;
            _writeCancellation?.Cancel();
            base.OnDisappearing();
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            if (_writeCancellation == null)
                await Navigation.PopModalAsync();
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            if (!_isVisible || _writeCancellation != null)
                return;

            var isPulseFilter = _tag.IsPulseFilter();
            var fields = isPulseFilter ? new[] { PrimaryEntry.Text } : new[] { PrimaryEntry.Text, StopDelayEntry.Text };
            var desired = HumanInteractions.ConvertPropertyFromHuman(_tag, fields);
            if (desired == null)
            {
                ShowStatus(isPulseFilter ? "Enter a whole number from 0 to 65535 ms." :
                        "Enter both delays as whole numbers from 0 to 255 s.");
                return;
            }

            if (!_appState.CanOpenDevice(_device) || !_device.CanEditTimingProperty(_tag) ||
                    !_device.Properties.TryGetValue(_tag, out var property))
            {
                ShowStatus("The property is currently unavailable. Check the connection and try again.");
                return;
            }

            using var cancellation = new CancellationTokenSource();
            _writeCancellation = cancellation;
            SetPending(true);
            ShowStatus("Waiting for device confirmation…");
            try
            {
                var confirmed = await property.TrySetAsync(desired, cancellation.Token);
                if (!_isVisible)
                    return;

                if (confirmed)
                    await Navigation.PopModalAsync();
                else
                    ShowStatus("The device did not confirm the value. Check the connection and try again.");
            }
            finally
            {
                _writeCancellation = null;
                if (_isVisible)
                    SetPending(false);
            }
        }

        private void SetPending(bool pending)
        {
            PrimaryEntry.IsEnabled   = !pending;
            StopDelayEntry.IsEnabled = !pending;
            SaveBtn.IsEnabled        = !pending;
            CancelBtn.IsEnabled      = !pending;
        }

        private void ShowStatus(string message)
        {
            StatusLabel.Text = message;
            StatusLabel.IsVisible = true;
        }
    }
}
