using Microsoft.Maui.Controls.Shapes;

namespace Clab.Smart.Relay.App
{
    [ContentProperty(nameof(CardContent))]
    public sealed class SelectableDeviceCard : ContentView
    {
        public static readonly BindableProperty CardContentProperty = BindableProperty.Create(
                nameof(CardContent), typeof(View), typeof(SelectableDeviceCard),
                propertyChanged: (card, _, content) => ((SelectableDeviceCard)card)._surface.Content = (View)content);

        public static readonly BindableProperty CollectionProperty = BindableProperty.Create(
                nameof(Collection), typeof(ResponsiveCollectionView), typeof(SelectableDeviceCard),
                propertyChanged: (card, _, collection) => ((SelectableDeviceCard)card).BindSelection((ResponsiveCollectionView)collection));

        public static readonly BindableProperty ItemNameProperty = BindableProperty.Create(
                nameof(ItemName), typeof(string), typeof(SelectableDeviceCard),
                propertyChanged: (card, _, _) => ((SelectableDeviceCard)card).UpdateAppearance());

        private static readonly BindableProperty CurrentSelectionProperty = BindableProperty.Create(
                "CurrentSelection", typeof(object), typeof(SelectableDeviceCard),
                propertyChanged: (card, _, _) => ((SelectableDeviceCard)card).UpdateAppearance());

        private readonly Border _surface;
        private readonly Button _activate;

        public View CardContent
        {
            get => (View)GetValue(CardContentProperty);
            set => SetValue(CardContentProperty, value);
        }

        public ResponsiveCollectionView Collection
        {
            get => (ResponsiveCollectionView)GetValue(CollectionProperty);
            set => SetValue(CollectionProperty, value);
        }

        public string ItemName
        {
            get => (string)GetValue(ItemNameProperty);
            set => SetValue(ItemNameProperty, value);
        }

        public SelectableDeviceCard()
        {
            _surface = new Border { StrokeShape = new RoundRectangle { CornerRadius = 16 } };
            _surface.SetDynamicResource(StyleProperty, "SelectableDeviceCardSurface");
            _activate = new Button { BackgroundColor = Colors.Transparent, BorderWidth = 0, Padding = 0 };
            _activate.Clicked += (_, _) =>
            {
                if (Collection is { } collection && BindingContext != null)
                    collection.CurrentSelection = BindingContext;
            };
            _activate.Focused += (_, _) => UpdateAppearance();
            _activate.Unfocused += (_, _) => UpdateAppearance();
            Content = new Grid { Children = { _surface, _activate } };
            Loaded += OnCardLoaded;
        }

        protected override void OnBindingContextChanged()
        {
            base.OnBindingContextChanged();
            UpdateAppearance();
        }

        private void BindSelection(ResponsiveCollectionView collection)
        {
            if (collection == null)
            {
                RemoveBinding(CurrentSelectionProperty);
                ClearValue(CurrentSelectionProperty);
            }
            else
                SetBinding(CurrentSelectionProperty, new Binding(nameof(ResponsiveCollectionView.CurrentSelection), source: collection));
        }

        private void UpdateAppearance()
        {
            var selected = BindingContext != null && ReferenceEquals(GetValue(CurrentSelectionProperty), BindingContext);
            VisualStateManager.GoToState(_surface, selected ? "Selected" : _activate.IsFocused ? "CardFocused" : "Unselected");
            SemanticProperties.SetDescription(_activate, selected ? $"{ItemName}, selected" : $"Select {ItemName}");
        }

        private void OnCardLoaded(object sender, EventArgs e)
        {
#if WINDOWS
            if (_activate.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.Button nativeButton)
                nativeButton.UseSystemFocusVisuals = false;

            var parent = Handler?.PlatformView as Microsoft.UI.Xaml.DependencyObject;
            while (parent != null && parent is not Microsoft.UI.Xaml.Controls.ItemContainer)
                parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent);
            if (parent is Microsoft.UI.Xaml.Controls.ItemContainer container)
            {
                // Keyboard users focus the card's button, whose focus is drawn by the card.
                container.IsTabStop = false;
                container.UseSystemFocusVisuals = false;
            }
#endif
            UpdateAppearance();
        }
    }
}
