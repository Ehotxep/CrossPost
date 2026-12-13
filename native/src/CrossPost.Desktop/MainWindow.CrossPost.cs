using System.IO;
using System.Windows;
using CrossPost.Core;
namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void TargetSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        if (sender is System.Windows.Controls.CheckBox { IsChecked: true } choice)
            PlatformPicker.SelectedIndex = choice == TargetDiscord ? 1 : choice == TargetBluesky ? 2 : 0;
        RenderTargetSummary(); _draftTimer.Stop(); _draftTimer.Start();
    }
    private void RenderTargetSummary()
    {
        if (SelectedDestinationCount is null) return;
        UpdateDestinationRows();
        UpdateBooruImageTagInput();
    }
    private string[] SelectedPlatformNames() => new[] { (TargetTelegram.IsChecked == true,"telegram"), (TargetDiscord.IsChecked == true,"discord"), (TargetBluesky.IsChecked == true,"bluesky") }
        .Where(value => value.Item1).Select(value => value.Item2).ToArray();
    private sealed record DestinationCandidate(AppOptions Options, bool Enabled, Func<string> Credential)
    {
        public bool Matches(Draft draft) => Enabled && DestinationRouting.Accepts(Options, draft.ContentLabel);
        public PublishTarget Resolve() => new(Options, Options.Demo ? "demo" : Credential());
    }

    private IEnumerable<DestinationCandidate> SelectedDestinationCandidates(bool all = false) =>
        AllCandidates(all).Where(c => PlatformOn(c.Options.Platform) && (all || App.SmokeTest || !c.Options.Demo))
            .OrderBy(c => Rank(c.Options.Platform));

    private IEnumerable<DestinationCandidate> AllCandidates(bool all)
    {
        if (all || TargetTelegram.IsChecked == true)
            yield return new(_options, !_options.Disabled, () => TelegramClient.BotId(SecretVault.Load()));
        if (all || TargetDiscord.IsChecked == true)
            yield return new(_discord.PublishOptions, !_discord.Disabled, () => DiscordEndpoint.Parse(SecretVault.Load("discord")).Id);
        if (all || TargetBluesky.IsChecked == true)
            yield return new(_bluesky.PublishOptions with { ContentLabel = SelectedBlueskyLabel }, true, () =>
            {
                if (string.IsNullOrWhiteSpace(SecretVault.Load("bluesky")))
                    throw new InvalidOperationException("Укажите пароль приложения Bluesky.");
                return _bluesky.Did;
            });
        foreach (var profile in _destinations.Where(profile => all || _extraSelected.Contains(profile.Id)))
            yield return new(profile.Options with { DestinationId = profile.Id, DestinationName = profile.Name }, profile.Enabled,
                () =>
                {
                    if (profile.Options.Platform == "telegram" && TelegramClient.BotId(SecretVault.Load()) != profile.CredentialId)
                        throw new InvalidOperationException("Бот Telegram изменился. Проверьте права и сохраните каналы заново в настройках Telegram.");
                    if (profile.Options.Platform == "discord" && DiscordEndpoint.Parse(SecretVault.LoadDestination(profile.Id)).Id != profile.CredentialId)
                        throw new InvalidOperationException("Webhook Discord изменился. Сохраните назначение заново.");
                    return profile.CredentialId;
                });
    }

    private PublishTarget[] SelectedTargets()
    {
        var draft = CurrentDraft;
        return SelectedDestinationCandidates().Where(candidate => candidate.Matches(draft))
            .Select(candidate => candidate.Resolve()).ToArray();
    }

    private static string DestinationHeading(AppOptions options)
    {
        if (options.Demo && !App.SmokeTest) return PublishLimits.Name(options.Platform) + " • Требуется настройка";
        var name = options.DestinationName.Length > 0 ? $" • {options.DestinationName}" : "";
        return $"{PublishLimits.Name(options.Platform)}{name} • {DestinationRouting.Address(options)}";
    }

    private IReadOnlyList<DestinationPreviewRow> ReviewDestinations(Draft draft)
    {
        var candidates = SelectedDestinationCandidates().ToArray();
        var duplicates = candidates.Where(candidate => candidate.Matches(draft))
            .GroupBy(candidate => DestinationRouting.Key(candidate.Options))
            .Where(group => group.Count() > 1).SelectMany(group => group).ToHashSet();
        var rows = new List<DestinationPreviewRow>();
        foreach (var candidate in candidates)
        {
            var heading = DestinationHeading(candidate.Options);
            if (!candidate.Matches(draft))
            {
                var reason = candidate.Enabled ? "Рейтинг поста не подходит этому назначению." : "Назначение выключено.";
                rows.Add(new(heading, "Будет пропущено", "", "", "", reason));
                continue;
            }

            var preview = PublicationPreview.Build(draft, candidate.Options);
            var problems = new List<string>();
            if (Reviews(draft).Any(r => r.Site == candidate.Options.Platform && !r.Approved))
                problems.Add("Подтвердите теги каждого файла на вкладке «Разметка».");
            if (preview.Error is { } previewError) problems.Add(previewError);
            if (duplicates.Contains(candidate)) problems.Add("Это назначение выбрано несколько раз.");
            try { candidate.Resolve().ValidateConnection(); }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            { problems.Add(error is InvalidOperationException ? error.Message : "Не удалось прочитать настройки подключения."); }
            var summary = $"{preview.Language} • {preview.TextCount} / {preview.TextLimit} символов • Файлы: {preview.ImageCount}";
            if (TagSites.Contains(candidate.Options.Platform))
                foreach (var i in Enumerable.Range(0, draft.Images.Length))
                    summary += $"\n#{i+1} · " + string.Join(" ", BooruClient.FileTags(candidate.Options.Platform, candidate.Options.BooruTags, draft, i));
            rows.Add(new(heading, problems.Count > 0 ? "Требуется исправление" : "Локальная проверка пройдена",
                preview.Text, summary, preview.Media, string.Join("\n", problems)));
        }
        return rows;
    }

    private async void ShowPublicationPreview(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        var rows = ReviewDestinations(CurrentDraft);
        if (rows.Count == 0) StatusLabel.Text = "Выберите хотя бы одно назначение для предпросмотра.";
        else new PublicationPreviewWindow(rows) { Owner = this }.ShowDialog();
        return Task.CompletedTask;
    });

    private async Task EnqueueTargetsAsync(DateTimeOffset due, bool immediate) => await RunOperation(async ct =>
    {
        if (!Feature("crosspost") || !immediate && !Feature("schedule"))
            throw new InvalidOperationException("Включите отправку в настройках площадок и функций.");
        var draft = CurrentDraft;
        if (Reviews(draft).Any(r => !r.Approved))
        {
            OpenTags(SendButton, new());
            return;
        }
        var targets = SelectedTargets();
        if (targets.Length == 0) throw new InvalidOperationException("Нет выбранных назначений, подходящих рейтингу поста.");
        if (targets.Any(t => t.Options.Platform == "telegram")) ValidateDimensions(draft, true);
        foreach (var target in targets)
        {
            DestinationRouting.ValidateDraft(target.Options, draft);
            target.ValidateConnection();
        }
        var details = string.Join("\n", targets.Select(target =>
        {
            var options = target.Options;
            var originals = options.SendTelegramPngOriginals &&
                draft.Images.Any(path => Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
                ? (options.TelegramPngInDiscussion ? " • PNG в обсуждении" : " • PNG-оригиналы ответом") : "";
            return DestinationHeading(options) + originals;
        }));
        var uncertain = (await _store.HistoryAsync()).Where(post => post.Delivery.State is DeliveryState.Sending or DeliveryState.Unknown or DeliveryState.Partial)
            .Any(post => targets.Any(target => post.Draft.PlainText == draft.ForPlatform(target.Options.Platform).PlainText && target.Options.Demo == post.Demo &&
                DestinationRouting.Key(target.Options) == DestinationRouting.Key(post.Options ?? new(Chat: post.Delivery.ChatId, Platform: post.Platform))));
        if (uncertain && MessageBox.Show("Есть неподтверждённая отправка этого текста. Проверьте историю и площадки. Повторить с риском дубликата?", "Проверка перед отправкой", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (targets.Any(target => target.Options is { Platform: "deviantart", Demo: false }))
            details += "\n\nПодтверждая эту отправку, вы принимаете условия DeviantArt для публикации этих работ (deviantart.com/about/policy/).";
        if (targets.Any(target => !target.Options.Demo) && MessageBox.Show((immediate ? "Опубликовать сейчас?" : $"Запланировать на {due.ToLocalTime():dd.MM.yyyy HH:mm}?") + "\n\n" + details,
            "Публикация", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await SaveDraftAsync(); await WorkerProcess.EnsureStartedAsync();
        var jobs = await new QueuePlanner(_store).AddBatchAsync(draft, targets, due, ct);
        SwitchView(QueueView);
        await ShowNewJobsAsync(jobs);
        StatusLabel.Text = $"Сохранено назначений: {jobs.Length}. Результат каждого появится в очереди и истории; отправки связаны в одну работу.";
    });
}
