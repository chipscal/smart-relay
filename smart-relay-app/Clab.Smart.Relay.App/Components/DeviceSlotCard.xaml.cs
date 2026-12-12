namespace Clab.Smart.Relay.App
{
    public partial class DeviceSlotCard : ContentView
    {
        public static readonly BindableProperty IndexProperty =
                BindableProperty.Create(nameof(Index), typeof(int), typeof(DeviceSlotCard));
        public static readonly BindableProperty DetailsProperty =
                BindableProperty.Create(nameof(Details), typeof(View), typeof(DeviceSlotCard));
        public static readonly BindableProperty ActionsProperty =
                BindableProperty.Create(nameof(Actions), typeof(View), typeof(DeviceSlotCard));

        public int Index
        {
            get => (int)GetValue(IndexProperty);
            set => SetValue(IndexProperty, value);
        }

        public View Details
        {
            get => (View)GetValue(DetailsProperty);
            set => SetValue(DetailsProperty, value);
        }

        public View Actions
        {
            get => (View)GetValue(ActionsProperty);
            set => SetValue(ActionsProperty, value);
        }

        public DeviceSlotCard()
        {
            InitializeComponent();
        }
    }
}
