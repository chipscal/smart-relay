namespace Clab.Smart.Relay.App
{
    internal static class ChannelPicker
    {
        internal static void UpdateOptions<T>(Picker picker, T[] options, object selectedItem)
        {
            if (picker.ItemsSource is not IEnumerable<T> currentOptions || !currentOptions.SequenceEqual(options))
                picker.ItemsSource = options;

            var selection = selectedItem is T item && options.Contains(item) ? selectedItem : null;
            if (!Equals(picker.SelectedItem, selection))
                picker.SelectedItem = selection;
        }
    }
}
