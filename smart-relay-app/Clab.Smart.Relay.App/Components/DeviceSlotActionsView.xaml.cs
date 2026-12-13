namespace Clab.Smart.Relay.App
{
    public partial class DeviceSlotActionsView : ContentView
    {
        private TaskCompletionSource<string> _selection;

        public DeviceSlotActionsView()
        {
            InitializeComponent();
        }

        internal Task<string> ShowAsync(string title, params string[] actions)
        {
            Heading.Text = title;
            ActionButtons.Children.Clear();
            foreach (var action in actions)
            {
                var button = new Button { Text = action };
                button.Clicked += (_, _) => Complete(action);
                ActionButtons.Children.Add(button);
            }

            var selection = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _selection = selection;
            IsVisible = true;
            Dispatcher.Dispatch(() =>
            {
                if (_selection == selection)
                    CloseButton.Focus();
            });
            return selection.Task;
        }

        internal bool Dismiss()
        {
            if (_selection == null)
                return false;

            Complete(null);
            return true;
        }

        protected override void OnSizeAllocated(double width, double height)
        {
            base.OnSizeAllocated(width, height);
            if (width > 0)
                Dialog.WidthRequest = Math.Min(360, Math.Max(0, width - 32));
        }

        private void OnCloseClicked(object sender, EventArgs e) => Dismiss();

        private void Complete(string action)
        {
            var selection = _selection;
            _selection = null;
            IsVisible = false;
            selection?.TrySetResult(action);
        }
    }
}
