using System.IO;
using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class QueueTextEditWindow : Window
{
    private readonly ScheduledPost _job;
    internal QueuedText? Result { get; private set; }

    internal QueueTextEditWindow(ScheduledPost job)
    {
        _job = job;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindowTheme.Apply(this);
        DestinationLabel.Text = $"{new QueueRow(job).Destination} · {Draft.LanguageName(job.Options.TextLanguage)}";
        TitleInput.Text = job.Draft.Title;
        BodyInput.Text = job.Draft.Text;
    }

    private void SaveText(object sender, RoutedEventArgs e)
    {
        var text = new QueuedText(TitleInput.Text, BodyInput.Text);
        try { text.ApplyTo(_job); }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ValidationError.Text = error.Message;
            ValidationError.Visibility = Visibility.Visible;
            return;
        }
        Result = text;
        DialogResult = true;
    }
}
