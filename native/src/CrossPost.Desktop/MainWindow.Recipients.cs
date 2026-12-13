using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private sealed record RecipientCardText(string Code, string Color, string Title, string Status);

    private static (string Code, string Color) PlatformBadge(string site) => site switch
    {
        "telegram" => ("TG", "#2181B5"), "discord" => ("DS", "#5865CA"),
        "bluesky" => ("BS", "#1672C8"), "vk" or "vk-browser" => ("VK", "#2872BE"),
        "deviantart" => ("DA", "#14775D"), "reddit" => ("R", "#C94B21"),
        "joyreactor" => ("JR", "#AD6322"), "x" => ("X", "#333741"),
        "blep.art" => ("BA", "#207A85"), "e621" => ("E6", "#375789"), _ => ("FG", "#7457AD")
    };

    private void JumpToRecipients(object sender, RoutedEventArgs e)
    {
        if (ExtraDestinationHeading.IsVisible) { ShowDestinations(sender, e); return; }
        if (DockedRecipients.Child != null) DestinationScroll.ScrollToTop();
        else ComposeView.ScrollToVerticalOffset(RecipientCard.TranslatePoint(new Point(), ComposeView).Y + ComposeView.VerticalOffset);
    }

    private void RebuildRecipientCards()
    {
        // Keep the three existing controls that store the original draft's platform selections.
        var cards = new List<(string Site, CheckBox Toggle)>
        {
            ("telegram", TargetTelegram), ("discord", TargetDiscord), ("bluesky", TargetBluesky)
        };
        foreach (var profile in _destinations.Where(p => PlatformOn(p.Options.Platform) && (App.SmokeTest || !p.Options.Demo)))
        {
            var toggle = new CheckBox
            {
                Style = (Style)FindResource("DestinationToggleStyle"),
                Tag = profile, IsChecked = _extraSelected.Contains(profile.Id)
            };
            toggle.Click += ExtraDestinationChanged;
            cards.Add((profile.Options.Platform, toggle));
        }
        MainTargets.Children.Clear();
        foreach (var (_, toggle) in cards.OrderBy(c => Rank(c.Site))) MainTargets.Children.Add(toggle);
        UpdateRecipientCards();
    }

    private void UpdateRecipientCards()
    {
        var visible = 0;
        var numbering = new Dictionary<string, int>();
        foreach (CheckBox toggle in MainTargets.Children)
        {
            var profile = toggle.Tag as DestinationProfile;
            var options = profile?.Options ?? (toggle == TargetTelegram ? _options :
                toggle == TargetDiscord ? _discord.PublishOptions : _bluesky.PublishOptions);
            var site = options.Platform;
            toggle.Visibility = Visible(PlatformOn(site) && (App.SmokeTest || !options.Demo));
            if (toggle.Visibility != Visibility.Visible) continue;
            visible++;
            var number = numbering[site] = numbering.GetValueOrDefault(site) + 1;
            var name = profile?.Name ?? options.DestinationName;
            var platform = PublishLimits.Name(site);
            if (string.IsNullOrWhiteSpace(name) || name == platform || name == options.Chat || long.TryParse(name, out _))
                name = number == 1 ? platform : $"{platform} · {number}";

            var selected = toggle.IsChecked == true;
            var enabled = profile?.Enabled ?? !options.Disabled;
            var eligible = DestinationRouting.Accepts(options, SelectedBlueskyLabel);
            // A selected channel excluded by a rating change can still be deselected.
            toggle.IsEnabled = selected || enabled && eligible;
            var status = !enabled ? "Отключено" : !eligible ? "Пропуск" : selected ? "Выбрано" : "Готово";
            var (code, color) = PlatformBadge(site);
            var text = new RecipientCardText(code, color, name, status);
            if (!text.Equals(toggle.Content)) toggle.Content = text;
            var details = profile?.ToString() ?? DestinationHeading(options);
            toggle.ToolTip = !enabled ? details + "\nОтключено в настройках площадки" :
                !eligible ? details + "\nНе подходит рейтингу поста" : details;
            AutomationProperties.SetName(toggle, $"{platform} · {name} · {status}");
        }
        ExtraDestinationHeading.Visibility = Visible(visible == 0);
    }
}
