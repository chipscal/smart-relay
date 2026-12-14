using Microsoft.Maui.Controls.Shapes;

namespace Clab.Smart.Relay.App
{
    internal sealed class SettingsCard : Border
    {
        internal SettingsCard(string title, params View[] controls)
        {
            SetDynamicResource(StyleProperty, "DeviceCardSurface");
            StrokeShape = new RoundRectangle { CornerRadius = 16 };

            var heading = new Label { Text = title, FontSize = 20, FontAttributes = FontAttributes.Bold };
            SemanticProperties.SetHeadingLevel(heading, SemanticHeadingLevel.Level2);
            var content = new VerticalStackLayout { Spacing = 12, Children = { heading } };
            foreach (var control in controls)
                content.Children.Add(control);
            Content = content;
        }
    }
}
