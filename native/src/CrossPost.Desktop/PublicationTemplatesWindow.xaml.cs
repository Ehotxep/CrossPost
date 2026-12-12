using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

internal enum PublicationTemplateAction { Save, Apply, Delete }

public partial class PublicationTemplatesWindow : Window
{
    internal PublicationTemplateAction Action { get; private set; }
    internal string TemplateName { get; private set; } = "";
    internal PublicationTemplate? SelectedTemplate => TemplateList.SelectedItem as PublicationTemplate;

    internal PublicationTemplatesWindow(Draft draft, PublicationTemplate[] templates)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindowTheme.Apply(this);
        TemplateNameInput.MaxLength = PublicationTemplate.NameLimit;
        TemplateNameInput.Text = SavedDraft.DefaultName(draft, PublicationTemplate.NameLimit);
        TemplateList.ItemsSource = templates;
        EmptyTemplates.Visibility = templates.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TemplateSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (DeleteTemplateButton is not null)
            ApplyTemplateButton.IsEnabled = DeleteTemplateButton.IsEnabled = SelectedTemplate is not null;
    }

    private void SaveTemplate(object sender, RoutedEventArgs e)
    {
        var name = TemplateNameInput.Text.Trim();
        if (name.Length == 0)
        {
            NameError.Text = "Введите название шаблона.";
            NameError.Visibility = Visibility.Visible;
            TemplateNameInput.Focus();
            return;
        }
        TemplateName = name;
        Action = PublicationTemplateAction.Save;
        DialogResult = true;
    }

    private void ApplyTemplate(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate is not { } template) return;
        Confirm(PublicationTemplateAction.Apply, "Применение шаблона",
            $"Заменить текст, параметры и назначения текущего черновика шаблоном «{template.Name}»? Файлы, ALT и теги вложений сохранятся."
            + (template.ImportWarnings is { Length: > 0 } warnings ? "\n\n" + string.Join("\n", warnings) : ""));
    }

    private void DeleteTemplate(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplate is not { } template) return;
        Confirm(PublicationTemplateAction.Delete, "Удаление шаблона", $"Удалить шаблон «{template.Name}»?");
    }

    private void Confirm(PublicationTemplateAction action, string title, string prompt)
    {
        if (MessageBox.Show(this, prompt, title, MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Action = action;
        DialogResult = true;
    }
}
