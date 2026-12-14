namespace Clab.Smart.Relay.App
{
    public partial class AppShell : Shell
    {
        internal const string ScanRoute    = "//Scan/ScanPage";
        internal const string DevicesRoute = "//Devices/DevicesPage";
        internal const string DeviceRoute  = nameof(DevicePage);

        private readonly AppState _appState;

        static AppShell()
        {
            Routing.RegisterRoute(DeviceRoute, typeof(DevicePage));
        }

        public AppShell(AppState appState)
        {
            _appState = appState;
            InitializeComponent();
            UpdateDevicesMenu();
        }

        protected override void OnHandlerChanging(HandlerChangingEventArgs args)
        {
            if (args.OldHandler != null)
                _appState.MqttConnectionChanged -= OnConnectionChanged;
            base.OnHandlerChanging(args);
        }

        protected override void OnHandlerChanged()
        {
            base.OnHandlerChanged();
            if (Handler == null)
                return;

            _appState.MqttConnectionChanged += OnConnectionChanged;
            UpdateDevicesMenu();
        }

        private void OnConnectionChanged(object sender, EventArgs e) =>
                MainThread.BeginInvokeOnMainThread(UpdateDevicesMenu);

        private void UpdateDevicesMenu()
        {
            var connected = _appState.MqttConnection.State == MqttConnectionState.CONNECTED;
            DevicesMenuItem.Title = connected ? "Devices" : "Devices (no broker)";
            DevicesMenuItem.IsEnabled = connected;
        }
    }
}
