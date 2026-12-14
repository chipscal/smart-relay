namespace Clab.Smart.Relay.App
{
    public sealed class ResponsiveCollectionView : CollectionView
    {
        private const double MinimumColumnWidth = 340;
        private const int MaximumColumns = 3;

        private readonly GridItemsLayout _gridLayout = new(1, ItemsLayoutOrientation.Vertical);

        public static Thickness PagePadding { get; } = new(24);

        internal static bool FitsThreeColumns(double pageWidth) =>
                pageWidth - PagePadding.HorizontalThickness >= MinimumColumnWidth * MaximumColumns;

        public ResponsiveCollectionView()
        {
            ItemsLayout = _gridLayout;
        }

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
