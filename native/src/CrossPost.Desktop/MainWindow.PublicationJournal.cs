using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private int _journalOffset;
    private bool _loadingJournal;

    private async Task LoadPublicationJournalAsync(int offset)
    {
        if (_loadingJournal) return;
        _loadingJournal = true;
        JournalPrevious.IsEnabled = JournalNext.IsEnabled = false;
        JournalProblemsOnly.IsEnabled = false;
        try
        {
            var selected = (JournalList.SelectedItem as HistoryRow)?.Record.Id;
            var problemsOnly = JournalProblemsOnly.IsChecked == true;
            var page = await _store.PublicationJournalAsync(problemsOnly, offset);
            if (page.Items.Length == 0 && offset > 0)
            {
                offset = 0;
                page = await _store.PublicationJournalAsync(problemsOnly);
            }
            _journalOffset = offset;
            var rows = page.Items.Select(item => new HistoryRow(item)).ToArray();
            JournalList.ItemsSource = rows;
            JournalList.SelectedItem = rows.FirstOrDefault(row => row.Record.Id == selected) ?? rows.FirstOrDefault();
            JournalPrevious.IsEnabled = _journalOffset > 0;
            JournalNext.IsEnabled = page.HasMore;
        }
        finally
        {
            JournalProblemsOnly.IsEnabled = true;
            _loadingJournal = false;
        }
    }

    private async void RefreshPublicationJournal(object sender, RoutedEventArgs e) =>
        await Guard(() => LoadPublicationJournalAsync(_journalOffset));

    private async void FilterPublicationJournal(object sender, RoutedEventArgs e) =>
        await Guard(() => LoadPublicationJournalAsync(0));

    private async void PreviousJournalPage(object sender, RoutedEventArgs e) =>
        await Guard(() => LoadPublicationJournalAsync(Math.Max(0, _journalOffset - Store.PublicationJournalPageSize)));

    private async void NextJournalPage(object sender, RoutedEventArgs e) =>
        await Guard(() => LoadPublicationJournalAsync(_journalOffset + Store.PublicationJournalPageSize));

    private async void PublicationJournalSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = JournalList.SelectedItem as HistoryRow;
        OpenJournalHistoryButton.IsEnabled = row is not null;
        JournalSteps.Text = "";
        JournalResult.Text = row is null ? "Нет записей на этой странице." :
            $"{row.Mode} · {row.Record.Delivery.ChatId} · {row.Status}\n{row.Record.Delivery.Error}".TrimEnd();
        if (row is null) return;
        await Guard(async () =>
        {
            var events = await _store.PublicationEventsAsync(row.Record.Id);
            if (ReferenceEquals(JournalList.SelectedItem, row))
                JournalSteps.Text = events.Count == 0 ? "У этой отправки нет записанных этапов."
                    : string.Join("\n", events.Select(item => $"{item.At.ToLocalTime():dd.MM.yyyy HH:mm:ss} · {item.Message}"));
        });
    }

    private async void OpenJournalHistory(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (JournalList.SelectedItem is not HistoryRow row) return;
        await LoadHistoryAsync();
        SwitchView(HistoryView);
        HistoryList.SelectedItem = History.FirstOrDefault(item => item.Record.Id == row.Record.Id);
    });
}
