namespace Clab.Smart.Relay.App
{
    public sealed class ResponsiveCollectionView : CollectionView
    {
        public static readonly BindableProperty CurrentSelectionProperty = BindableProperty.Create(
                nameof(CurrentSelection), typeof(object), typeof(ResponsiveCollectionView),
                propertyChanged: (view, _, _) => ((ResponsiveCollectionView)view).RaiseCurrentSelectionChanged());

        private const double MinimumColumnWidth = 340;
        private const int MaximumColumns = 3;

        private readonly GridItemsLayout _gridLayout = new(1, ItemsLayoutOrientation.Vertical)
        {
            HorizontalItemSpacing = 10,
            VerticalItemSpacing = 10
        };

        public static Thickness PagePadding { get; } = new(24);

        public object CurrentSelection
        {
            get => GetValue(CurrentSelectionProperty);
            set => SetValue(CurrentSelectionProperty, value);
        }

        public event EventHandler CurrentSelectionChanged;

        internal static bool FitsThreeColumns(double pageWidth) =>
                pageWidth - PagePadding.HorizontalThickness >= MinimumColumnWidth * MaximumColumns;

        public ResponsiveCollectionView()
        {
            ItemsLayout = _gridLayout;
        }

        private void RaiseCurrentSelectionChanged() => CurrentSelectionChanged?.Invoke(this, EventArgs.Empty);

        protected override void OnSizeAllocated(double width, double height)
        {
            base.OnSizeAllocated(width, height);
            if (width <= 0)
                return;

            var columns = Math.Clamp((int)(width / MinimumColumnWidth), 1, MaximumColumns);
            if (_gridLayout.Span != columns)
                _gridLayout.Span = columns;
        }
    }
}
