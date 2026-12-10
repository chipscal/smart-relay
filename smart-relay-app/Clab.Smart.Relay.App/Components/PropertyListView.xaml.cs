using System.Collections.ObjectModel;
using System.Windows.Input;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App
{
    public partial class PropertyListView : ContentView
    {
        public static readonly BindableProperty DevicePropertiesProperty = BindableProperty.Create(
                nameof(DeviceProperties), typeof(ObservableCollection<DevicePropertyInfo>), typeof(PropertyListView));

        public ObservableCollection<DevicePropertyInfo> DeviceProperties
        {
            get => (ObservableCollection<DevicePropertyInfo>)GetValue(DevicePropertiesProperty);
            set => SetValue(DevicePropertiesProperty, value);
        }

        public ICommand EditPropertyCommand { get; }
        public Func<DevicePropertyInfo, Task> OnEditPropertyAsync { get; set; }

        public PropertyListView()
        {
            EditPropertyCommand = new Command<DevicePropertyInfo>(async property => await EditPropertyAsync(property));
            InitializeComponent();
            DeviceProperties = new ObservableCollection<DevicePropertyInfo>();
            BindingContext = this;
        }

        private async Task EditPropertyAsync(DevicePropertyInfo property)
        {
            if (property?.CanEdit == true && OnEditPropertyAsync != null)
                await OnEditPropertyAsync(property);
        }
    }
}
