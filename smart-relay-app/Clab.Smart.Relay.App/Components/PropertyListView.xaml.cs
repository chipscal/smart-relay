using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Input;
using Clab.Smart.Relay.App.Common;

namespace Clab.Smart.Relay.App;

public partial class PropertyListView : ContentView
{

    public ICommand EditPropertyCommand { get; }
    
    public PropertyListView()
    {
        InitializeComponent();

        EditPropertyCommand = new Command<DevicePropertyInfo>(EditProperty);
        BindingContext = this;

        DeviceProperties = new ObservableCollection<DevicePropertyInfo>();
    }

    public static readonly BindableProperty DevicePropertiesProperty =
        BindableProperty.Create(
            nameof(DeviceProperties),
            typeof(ObservableCollection<DevicePropertyInfo>),
            typeof(PropertyListView),
            default(ObservableCollection<DevicePropertyInfo>),
            propertyChanged: OnDevicePropertyChanged);

    public ObservableCollection<DevicePropertyInfo> DeviceProperties
    {
        get => (ObservableCollection<DevicePropertyInfo>)GetValue(DevicePropertiesProperty);
        set => SetValue(DevicePropertiesProperty, value);
    }

    private static void OnDevicePropertyChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is PropertyListView control && newValue is ObservableCollection<DevicePropertyInfo> newCollection)
        {
            control.DevicePropertiesListInstance.ItemsSource = newCollection;
        }
    }

    public static readonly BindableProperty OnAddPropertyClickedProperty =
        BindableProperty.Create(
            nameof(OnAddPropertyClicked),
            typeof(Func<Task>),
            typeof(PropertyListView),
            default(Func<Task>));

    public Func<Task> OnAddPropertyClicked
    {
        get => (Func<Task>)GetValue(OnAddPropertyClickedProperty);
        set => SetValue(OnAddPropertyClickedProperty, value);
    }

    private async void AddPropClicked(object sender, EventArgs e)
    {
        if (OnAddPropertyClicked != null)
            await OnAddPropertyClicked.Invoke();
    }

    private async void EditProperty(DevicePropertyInfo info)
    {
        Debug.WriteLine($"I'm here: {info.DeviceProperty.Tag}");

        var taskCompletionSource = new TaskCompletionSource<string>();

        // await Navigation.PushModalAsync(new SetPropertyModal(taskCompletionSource)
        // {
        //     DeviceUID = info.DeviceUID,
        //     Name = info.Name,
        //     PlaceHolder = info.PlaceHolder,
        //     Value = info.Value
        // });

        // try
        // {
        //     var result = await taskCompletionSource.Task;
        //     if (result != null) //always good
        //     {
        //         // do something
        //     }
        // }
        // catch
        // {
        //     //operation cancelled!
        // }
    } 

}
