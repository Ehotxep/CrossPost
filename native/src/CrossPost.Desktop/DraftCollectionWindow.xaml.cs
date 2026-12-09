using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

internal enum DraftCollectionAction { Save, Copy, Open, Delete }

public partial class DraftCollectionWindow : Window
{
    private readonly SavedDraft[] _drafts;
    private readonly SavedDraft? _active;

    private sealed record Row(SavedDraft Draft, string Details);

    internal DraftCollectionAction Action { get; private set; }
    internal SavedDraft? SelectedDraft { get; private set; }
    internal string DraftName { get; private set; } = "";
    internal bool DraftReady => DraftStatusInput.SelectedIndex == 1;

    internal DraftCollectionWindow(Draft draft, SavedDraft? active, SavedDraft[] drafts)
    {
        _active = active; _drafts = drafts;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindowTheme.Apply(this);
        DraftNameInput.Text = active?.Name ?? SavedDraft.DefaultName(draft);
        DraftNameInput.MaxLength = SavedDraft.NameLimit;
        DraftStatusInput.SelectedIndex = active?.Ready == true ? 1 : 0;
        SaveCurrentButton.Content = active is null ? "Сохранить в коллекцию" : "Сохранить";
        CopyCurrentButton.Visibility = active is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateRows();
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (EmptyDrafts is not null) UpdateRows();
    }

    private void UpdateRows()
    {
        var query = DraftSearch.Text.Trim();
        var filter = DraftFilter.SelectedIndex;
        var selected = (DraftList.SelectedItem as Row)?.Draft.Id;
        var rows = _drafts.Where(draft => (filter <= 0 || draft.Ready == (filter == 2))
                && (query.Length == 0 || draft.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
            .Select(draft => new Row(draft, $"{(draft.Ready ? "Готов" : "В работе")} · {draft.Updated.ToLocalTime():g}"
                + (draft.Id == _active?.Id ? " · открыт в редакторе" : ""))).ToArray();
        DraftList.ItemsSource = rows;
        DraftList.SelectedItem = rows.FirstOrDefault(row => row.Draft.Id == selected);
        EmptyDrafts.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DraftSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (DeleteDraftButton is null) return;
        var selected = (DraftList.SelectedItem as Row)?.Draft;
        OpenDraftButton.IsEnabled = selected is not null && selected.Id != _active?.Id;
        DeleteDraftButton.IsEnabled = selected is not null;
    }

    private void SaveCurrent(object sender, RoutedEventArgs e) => FinishSave(DraftCollectionAction.Save);
    private void CopyCurrent(object sender, RoutedEventArgs e) => FinishSave(DraftCollectionAction.Copy);

    private void FinishSave(DraftCollectionAction action)
    {
        var name = DraftNameInput.Text.Trim();
        if (name.Length == 0)
        {
            NameError.Text = "Введите название черновика.";
            NameError.Visibility = Visibility.Visible;
            DraftNameInput.Focus();
            return;
        }
        if (action == DraftCollectionAction.Copy && name == _active?.Name)
            name = SavedDraft.LimitName("Копия: " + name);
        DraftName = name;
        Action = action;
        DialogResult = true;
    }

    private void OpenDraft(object sender, RoutedEventArgs e)
    {
        if (DraftList.SelectedItem is not Row row || row.Draft.Id == _active?.Id) return;
        Select(DraftCollectionAction.Open, row.Draft);
    }

    private void DeleteDraft(object sender, RoutedEventArgs e)
    {
        if (DraftList.SelectedItem is not Row row) return;
        var prompt = $"Удалить черновик «{row.Draft.Name}» из коллекции?";
        if (row.Draft.Id == _active?.Id) prompt += " Редактор будет очищен.";
        if (MessageBox.Show(this, prompt, "Удаление черновика", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes)
            Select(DraftCollectionAction.Delete, row.Draft);
    }

    private void Select(DraftCollectionAction action, SavedDraft draft)
    {
        SelectedDraft = draft;
        Action = action;
        DialogResult = true;
    }
}
