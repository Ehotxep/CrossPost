using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task ApplyPublicationTemplateAsync(PublicationTemplate template)
    {
        await SwitchEditorDraftAsync(template.Apply(ReadEditorDraft()), _activeSavedDraft);
        var removed = template.Destinations.Except(_extraSelected).Count();
        StatusLabel.Text = $"Применён шаблон «{template.Name}»."
            + (template.ImportedFromPython ? " Выберите назначения и проверьте параметры перед отправкой." : "")
            + (removed > 0 ? $" Удалённых назначений: {removed}." : "");
    }

    private async void ShowPublicationTemplates(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        if (!_loaded) return;
        MainContent.IsEnabled = false;
        var window = new PublicationTemplatesWindow(CurrentDraft, await _store.PublicationTemplatesAsync()) { Owner = this };
        if (window.ShowDialog() != true) return;
        switch (window.Action)
        {
            case PublicationTemplateAction.Save:
                var saved = await _store.SavePublicationTemplateAsync(window.TemplateName, ReadEditorDraft());
                StatusLabel.Text = $"Шаблон «{saved.Name}» сохранён.";
                break;
            case PublicationTemplateAction.Apply when window.SelectedTemplate is { } applying:
                await ApplyPublicationTemplateAsync(applying);
                break;
            case PublicationTemplateAction.Delete when window.SelectedTemplate is { } deleting:
                await _store.DeletePublicationTemplateAsync(deleting.Id);
                StatusLabel.Text = $"Шаблон «{deleting.Name}» удалён.";
                break;
        }
    });
}
