using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void SearchHistory(object sender, RoutedEventArgs e) => ApplyHistoryFilters();

    private void HistoryQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyHistoryFilters();
    }

    private void ApplyHistoryFilters()
    {
        var from = HistoryFrom.SelectedDate is { } start ? DateOnly.FromDateTime(start) : (DateOnly?)null;
        var to = HistoryTo.SelectedDate is { } end ? DateOnly.FromDateTime(end) : (DateOnly?)null;
        if (from > to)
        {
            StatusLabel.Text = "Начальная дата должна быть раньше конечной или совпадать с ней.";
            return;
        }

        var platform = (HistoryPlatform.SelectedItem as ComboBoxItem)?.Tag as string;
        var stateName = (HistoryResult.SelectedItem as ComboBoxItem)?.Tag as string;
        var state = Enum.TryParse<DeliveryState>(stateName, out var result) ? result : (DeliveryState?)null;
        var filter = new PublicationHistoryFilter(HistoryQuery.Text, platform, state, from, to);
        var zone = TimeZoneInfo.Local;
        CollectionViewSource.GetDefaultView(History).Filter = item => item is HistoryRow row && filter.Matches(row.Record, zone);
        StatusLabel.Text = $"Найдено записей: {HistoryList.Items.Count}.";
    }

    private void ResetHistoryFilters(object sender, RoutedEventArgs e)
    {
        ClearHistoryFilters();
        StatusLabel.Text = $"Показаны записи истории: {HistoryList.Items.Count}.";
    }

    private void ClearHistoryFilters()
    {
        HistoryQuery.Clear();
        HistoryPlatform.SelectedIndex = HistoryResult.SelectedIndex = 0;
        HistoryFrom.SelectedDate = HistoryTo.SelectedDate = null;
        CollectionViewSource.GetDefaultView(History).Filter = null;
    }

    private async Task<bool> OpenHistoryRecordAsync(Guid id)
    {
        await LoadHistoryAsync();
        SwitchView(HistoryView);
        var row = History.FirstOrDefault(item => item.Record.Id == id);
        if (row is null)
        {
            HistoryList.SelectedItem = null;
            return false;
        }
        if (!HistoryList.Items.Contains(row)) ClearHistoryFilters();
        HistoryList.SelectedItem = row;
        HistoryList.ScrollIntoView(row);
        return true;
    }
}
