using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer _catalogTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private readonly Dictionary<string, CancellationTokenSource> _downloads = [];
    private readonly Dictionary<string, string> _catalogMessages = [];
    private readonly Dictionary<string, DateTimeOffset> _retryAfter = [];
    private static readonly int[] Intervals = [0,1,3,7,14,30];

    private void InitCatalogs()
    {
        AddPeriods(DefaultPeriod, _prefs.Days);
        SkipMetered.IsChecked = _prefs.SkipMetered;
        if (App.SmokeTest || App.UpdateLaunch) return;
        _catalogTimer.Tick += async (_, _) => await Guard(CheckCatalogsAsync);
        _catalogTimer.Start();
        Closed += (_, _) =>
        {
            _catalogTimer.Stop();
            foreach (var download in _downloads.Values.ToArray()) download.Cancel();
        };
        Dispatcher.InvokeAsync(() => Guard(CheckCatalogsAsync), DispatcherPriority.ApplicationIdle);
    }

    private static void AddPeriods(ComboBox box, int days)
    {
        box.SelectedValuePath = "Tag";
        if (box.Name != "DefaultPeriod") box.Items.Add(new ComboBoxItem { Content = "Как в общих настройках", Tag = -1 });
        foreach (var d in Intervals)
            box.Items.Add(new ComboBoxItem { Content = d switch
            {
                0 => "Только вручную", 1 => "Ежедневно", 3 => "Раз в 3 дня", 7 => "Раз в неделю", _ => $"Раз в {d} дней"
            }, Tag = d });
        box.SelectedValue = days;
    }

    private void ChangePeriod(object sender, RoutedEventArgs e)
    {
        if (!_loaded || DefaultPeriod.SelectedValue is not int days) return;
        _prefs.Days = days;
        _prefs.SkipMetered = SkipMetered.IsChecked == true;
        SavePreferencesSoon();
        RenderCatalogSettings();
    }

    private void RenderCatalogSettings()
    {
        CatalogRows.Children.Clear();
        foreach (var site in TagSites)
        {
            var panel = new StackPanel { Margin = new(0,12,0,4) };
            panel.Children.Add(new TextBlock { Text = PublishLimits.Name(site), Style = (Style)FindResource("SectionTitleStyle") });
            string status;
            try
            {
                var catalog = Catalog(site);
                var meta = catalog.State();
                status = meta.Updated is { } whenUpdated
                    ? $"Обновлено {whenUpdated.ToLocalTime():dd.MM.yy HH:mm} · {catalog.Bytes / 1048576d:N1} МБ · Проверено {meta.Checked?.ToLocalTime():dd.MM.yy HH:mm}"
                    : "Словарь ещё не загружен";
            }
            catch (Exception) { status = "Не удалось прочитать словарь"; }
            if (!PlatformOn(site)) status += " · Площадка отключена";
            if (_catalogMessages.TryGetValue(site, out var message)) status += "\n" + message;
            panel.Children.Add(new TextBlock { Text = status, Margin = new(0,5,0,8), TextWrapping = TextWrapping.Wrap,
                Style = (Style)FindResource("MutedTextStyle") });
            var actions = new WrapPanel();
            var period = new ComboBox { Width = 250, Margin = new(0,0,10,8) };
            AddPeriods(period, _prefs.Intervals.GetValueOrDefault(site, -1));
            period.SelectionChanged += (_, _) =>
            {
                if (period.SelectedValue is not int days) return;
                if (days >= 0) _prefs.Intervals[site] = days;
                else _prefs.Intervals.Remove(site);
                SavePreferencesSoon();
            };
            actions.Children.Add(period);
            var active = _downloads.ContainsKey(site);
            var button = new Button { Content = active ? "Отменить" : "Обновить", Margin = new(0,0,0,8),
                IsEnabled = active || PlatformOn(site) };
            button.Click += async (_, _) =>
            {
                if (_downloads.TryGetValue(site, out var token)) token.Cancel();
                else await RefreshCatalogAsync(site);
            };
            actions.Children.Add(button);
            panel.Children.Add(actions);
            CatalogRows.Children.Add(panel);
        }
    }

    private async Task CheckCatalogsAsync()
    {
        foreach (var site in TagSites)
        {
            var days = _prefs.Intervals.GetValueOrDefault(site, _prefs.Days);
            if (!_loaded || _closing || days <= 0 || !PlatformOn(site) || _downloads.ContainsKey(site) ||
                DateTimeOffset.UtcNow < _retryAfter.GetValueOrDefault(site)) continue;
            var catalog = Catalog(site);
            if (catalog.Bytes == 0) continue;
            CatalogState state;
            try { state = catalog.State(); }
            catch (Exception) { continue; }
            if (state.Updated == null || !state.Due(days, DateTimeOffset.UtcNow)) continue;
            if (_prefs.SkipMetered && !Unmetered()) return;
            await RefreshCatalogAsync(site);
        }
    }

    private async Task RefreshCatalogAsync(string site)
    {
        if (App.SmokeTest || !PlatformOn(site) || _downloads.ContainsKey(site)) return;
        using var token = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        _downloads.Add(site, token);
        _catalogMessages[site] = "Проверяем версии и загружаем изменения…";
        if (CatalogPanel.IsVisible) RenderCatalogSettings();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CrossPostNative/1.0 (+https://github.com/Ehotxep/CrossPost)");
            var catalog = Catalog(site);
            var changed = await Task.Run(() => catalog.RefreshAsync(client, DateTimeOffset.UtcNow, token.Token));
            _catalogMessages[site] = changed ? "Словарь обновлён" : "Изменений нет";
            _retryAfter.Remove(site);
            if (changed && TagsView.IsVisible && Site == site) RenderTags();
        }
        catch (Exception error)
        {
            _retryAfter[site] = DateTimeOffset.UtcNow.AddHours(6);
            _catalogMessages[site] = token.IsCancellationRequested ? "Обновление прервано" : "Не удалось обновить. " + error.Message;
        }
        finally
        {
            _downloads.Remove(site);
            if (!_closing && CatalogPanel.IsVisible) RenderCatalogSettings();
        }
    }

    [ComImport, Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkCostManager
    {
        void GetCost(out uint cost, IntPtr destination);
    }

    private static bool Unmetered()
    {
        try
        {
            var manager = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"))!;
            var service = (INetworkCostManager)Activator.CreateInstance(manager)!;
            try { service.GetCost(out var cost, IntPtr.Zero); return cost == 1; }
            finally { Marshal.ReleaseComObject(service); }
        }
        catch (Exception) { return false; } // Unknown cost: wait until the next check.
    }
}
