using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using Clab.Smart.Relay.App.Common;
using Microsoft.Maui.Controls;

namespace Clab.Smart.Relay.App;


public partial class SetPropertyModal : ContentPage, INotifyPropertyChanged
{

    private string _deviceUID;
    public string DeviceUID
    {
        get => _deviceUID;
        set
        {
            _deviceUID = value;
            OnPropertyChanged();
        }
    }

    private string _name;
    public string Name
    {
        get => _name;
        set
        {
            _name = value;
            OnPropertyChanged();
        }
    }


    private string _value;
    public string Value
    {
        get => _value;
        set
        {
            _value = value;
            OnPropertyChanged();
        }
    }

    private string _placeHolder;
    public string PlaceHolder
    {
        get => _placeHolder;
        set
        {
            _placeHolder = value;
            OnPropertyChanged();
        }
    }

    public ObservableCollection<DeviceTags> AllTags { get; } = new ObservableCollection<DeviceTags>(
            Enum.GetValues<DeviceTags>().Where(t => t.IsSettableProperty()));

    private readonly TaskCompletionSource<string> _taskCompletionSource;
    

    public SetPropertyModal(TaskCompletionSource<string> taskCompletionSource)
    {
        InitializeComponent();

        _taskCompletionSource = taskCompletionSource;
        BindingContext = this;
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        _taskCompletionSource.TrySetCanceled();
        await Navigation.PopModalAsync();
    }
    
    private async void OnSaveClicked(object? sender, EventArgs e)
	{
        _taskCompletionSource.TrySetResult(Value);
		await Navigation.PopModalAsync();
	}

}
