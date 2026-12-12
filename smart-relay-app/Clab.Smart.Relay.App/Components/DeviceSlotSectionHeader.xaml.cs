namespace Clab.Smart.Relay.App
{
    public partial class DeviceSlotSectionHeader : ContentView
    {
        public static readonly BindableProperty TitleProperty =
                BindableProperty.Create(nameof(Title), typeof(string), typeof(DeviceSlotSectionHeader));
        public static readonly BindableProperty AddDescriptionProperty =
                BindableProperty.Create(nameof(AddDescription), typeof(string), typeof(DeviceSlotSectionHeader));

        public string Title
        {
            get => (string)GetValue(TitleProperty);
            set => SetValue(TitleProperty, value);
        }

        public string AddDescription
        {
            get => (string)GetValue(AddDescriptionProperty);
            set => SetValue(AddDescriptionProperty, value);
        }

        internal bool CanAdd
        {
            set => AddButton.IsEnabled = value;
        }

        public event EventHandler AddClicked;

        public DeviceSlotSectionHeader()
        {
            InitializeComponent();
        }

        private void OnAddClicked(object sender, EventArgs e)
        {
            AddClicked?.Invoke(this, e);
        }
    }
}
