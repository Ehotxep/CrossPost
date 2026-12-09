using System.Windows;

namespace CrossPost.Desktop;

public sealed record DestinationPreviewRow(string Heading, string Status, string Text, string Summary, string Media, string Problem);

public partial class PublicationPreviewWindow : Window
{
    public PublicationPreviewWindow(IReadOnlyList<DestinationPreviewRow> rows)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindowTheme.Apply(this);
        Destinations.ItemsSource = rows;
    }
}
