namespace Clab.Smart.Relay.App
{
    public partial class App : Application
    {
        private readonly AppState _appState;

        public App(AppState appState)
        {
            _appState = appState;
            InitializeComponent();
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            return new Window(new AppShell(_appState));
        }
    }
}
