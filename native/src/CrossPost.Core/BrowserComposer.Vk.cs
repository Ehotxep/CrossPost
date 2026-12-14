using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CrossPost.Core;

internal sealed partial class BrowserComposer
{
    private const string VkExcluded = "article, .post, .wall_item, [data-post-id], [data-testid=post], " +
        "[data-testid*='comment' i], [class*='comment' i], [id*='comment' i], [data-testid*='reply' i], [class*='reply' i]";
    private const string VkDialog = "[role=dialog], [aria-modal=true]";
    private const string VkMenu = "[role=menu], [role=listbox], [data-testid*='dropdown' i]";
    private static readonly Regex VkCreate = new(
        @"^[+＋]?\s*(?:Создать(?: публикацию| запись| пост)?|Написать (?:пост|запись)|Нов(?:ый пост|ая запись)|Create(?: post| publication)?|New post|(?:Напишите что-нибудь|Что у вас нового|Write something|What's new)[?.…]*)$",
        RegexOptions.IgnoreCase);
    private static readonly Regex VkPost = new("^(Пост|Запись|Новый пост|Новая запись|Post)$", RegexOptions.IgnoreCase);
    private static readonly Regex VkPublish = new("^(Опубликовать( сейчас)?|Publish( now)?)$", RegexOptions.IgnoreCase);
    private static readonly Regex VkLegacyPublish = new("^(Опубликовать|Отправить|Publish|Send)$", RegexOptions.IgnoreCase);
    private static readonly Regex VkNext = new("^(Далее|Next)$", RegexOptions.IgnoreCase);
    private static readonly Regex VkPublished = new(@"Запись опубликована|Пост опубликован|Post (was )?published", RegexOptions.IgnoreCase);

    private ILocator VkSafe(ILocator controls) =>
        Visible(controls.And(page.Locator($":not(:is({VkExcluded}), :is({VkExcluded}) *)")));
    private ILocator VkDialogs => VkSafe(page.Locator(VkDialog));
    private ILocator VkEditor(ILocator dialog) => VkSafe(dialog.Locator("[contenteditable=true]"));
    private ILocator VkSubmit(ILocator dialog) =>
        VkSafe(Button(dialog, VkPublish).Or(dialog.Locator("#send_post").Filter(new() { HasTextRegex = VkLegacyPublish })));
    private ILocator VkStart => VkSafe(Button(PageBody, VkCreate)
        .Or(page.GetByRole(AriaRole.Link, new() { NameRegex = VkCreate }))
        .Or(page.GetByRole(AriaRole.Textbox, new() { NameRegex = VkCreate }))
        .Or(page.Locator("[tabindex='0'], .submit_post_field, .post_field_wrap").Filter(new() { HasTextRegex = VkCreate }))
        .Or(page.Locator("[data-testid=group_publish_create_button], #post_field")));

    private static bool VkOrigin(Uri uri) => uri.Scheme == "https" && uri.Port == 443 &&
        uri.UserInfo.Length == 0 && uri.Host is ("vk.com" or "vk.ru");

    private async Task<bool> VkWallAsync()
    {
        ct.ThrowIfCancellationRequested();
        var address = page.Url;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !VkOrigin(uri)) return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        var numeric = Regex.Match(path, @"^/(?:club|public|event)([0-9]+)$", RegexOptions.IgnoreCase);
        if (numeric.Success && numeric.Groups[1].Value != request.Target) return false;
        if (!numeric.Success && (!Regex.IsMatch(path, @"^/[a-zA-Z0-9_.]+$") ||
            Regex.IsMatch(path, @"^/(feed|login|im|id[0-9]+|wall.*|video.*|photo.*)$", RegexOptions.IgnoreCase))) return false;
        // A short name alone cannot identify a community. Ignore owners of embedded posts.
        var owners = await VkSafe(page.Locator("main[data-owner-id], main [data-owner-id], [role=main][data-owner-id]"))
            .EvaluateAllAsync<string[]>("els => els.map(e => e.dataset.ownerId)");
        return page.Url == address && (numeric.Success || owners.Length > 0) && owners.All(id => id == "-" + request.Target);
    }

    private async Task RequireVkWallAsync()
    {
        if (!await VkWallAsync()) throw new BrowserFormException("ВКонтакте не подтвердил стену выбранного сообщества.");
    }

    private async Task WaitForVkSignInAsync()
    {
        // VK ID can replace the original tab. Only inspect pages in this isolated login profile.
        var context = page.Context;
        var empty = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var tabs = context.Pages.Where(tab => !tab.IsClosed).ToArray();
            // A popup may be reported one event after its opener has gone away.
            if (context.IsClosed || (empty && tabs.Length == 0))
                throw new BrowserFormException("Браузер закрыт до подтверждения входа. Войдите снова и откройте «Создать → Пост» в выбранном сообществе ВКонтакте.");
            empty = tabs.Length == 0;

            foreach (var tab in tabs)
            {
                var probe = tab == page ? this : new BrowserComposer(tab, request, ct);
                if (await probe.VkSignInReadyAsync()) return;
            }
            await Task.Delay(400, ct);
        }
    }

    private async Task<bool> VkSignInReadyAsync()
    {
        var address = page.Url;
        try
        {
            // Navigation can occur between any two reads. Revalidate the wall after checking the dialog.
            return await VkWallAsync() && await VkHasEditorAsync() && page.Url == address &&
                await VkWallAsync() && !page.IsClosed;
        }
        catch (Exception error) when (error is TimeoutException || error is PlaywrightException &&
            (page.IsClosed || page.Url != address ||
            error.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("Cannot find context", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("Frame was detached", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("Frame has been detached", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("Target page, context or browser has been closed", StringComparison.OrdinalIgnoreCase)))
        {
            // Retry only read-only sign-in checks. Publication must never be retried here.
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private async Task<bool> VkHasEditorAsync() => await VkDialogs.CountAsync() == 1 &&
        await VkEditor(VkDialogs).CountAsync() == 1 &&
        await VkSubmit(VkDialogs).Or(VkSafe(Button(VkDialogs, VkNext))).CountAsync() == 1;

    private async Task<ILocator?> VkPostItemAsync()
    {
        var items = VkSafe(page.GetByRole(AriaRole.Menuitem, new() { NameRegex = VkPost })
            .Or(page.GetByRole(AriaRole.Option, new() { NameRegex = VkPost })));
        if (await items.CountAsync() == 0) items = VkSafe(page.Locator(VkMenu).GetByText(VkPost));
        var count = await items.CountAsync();
        if (count > 1) throw new BrowserFormException("В меню ВКонтакте несколько пунктов создания записи.");
        if (count == 1) return items;

        // VK also renders a popup without ARIA roles. Never select a standalone "Пост" in the feed.
        var plain = VkSafe(page.GetByText(VkPost));
        count = await plain.CountAsync();
        if (count > 1) throw new BrowserFormException("Не удалось однозначно выбрать пункт «Пост» ВКонтакте.");
        if (count == 0) return null;
        return await plain.EvaluateAsync<bool>("""
            el => {
              let p = el.parentElement;
              for (let depth=0; p && depth<6; depth++, p=p.parentElement) {
                if (p.matches('html,body,main,header,article,[data-testid=group_publish_create_button]') ||
                    p.querySelectorAll('*').length > 150) return false;
                const labels = p.innerText.split(/\n/).map(t=>t.trim());
                if (new Set(labels.filter(t=>/^(Пост в канал|История|Клип|Трансляция|Статья|Story|Clip|Live|Article)$/i.test(t))).size>=2)
                  return true;
              }
              return false;
            }
            """) ? plain : null;
    }

    private async Task OpenVkAsync()
    {
        var timer = Stopwatch.StartNew();
        var attempts = 0;
        var selected = false;
        var retryAt = TimeSpan.Zero;
        while (timer.Elapsed < TimeSpan.FromSeconds(30))
        {
            ct.ThrowIfCancellationRequested();
            if (await VkHasEditorAsync()) { await RequireVkWallAsync(); return; }
            if (await VkDialogs.CountAsync() > 1) throw new BrowserFormException("Открыто несколько окон ВКонтакте.");
            if (!selected && attempts > 0 && await VkPostItemAsync() is { } item)
            {
                await RequireVkWallAsync();
                await item.ClickAsync();
                selected = true;
            }
            else if (!selected && attempts < 2 && timer.Elapsed >= retryAt && await VkDialogs.CountAsync() == 0 &&
                await Visible(page.Locator(VkMenu)).CountAsync() == 0 && await VkStart.CountAsync() > 0)
            {
                if (await VkStart.CountAsync() != 1) throw new BrowserFormException("Не удалось однозначно выбрать кнопку создания записи ВКонтакте.");
                await RequireVkWallAsync();
                await VkStart.ClickAsync();
                retryAt = timer.Elapsed + TimeSpan.FromSeconds(2);
                attempts++;
            }
            await Task.Delay(200, ct);
        }
        throw new BrowserFormException("Не найден редактор новой записи ВКонтакте. Проверьте вход и права в сообществе.");
    }

    private async Task<Dictionary<string, string>> VkLinksAsync(bool baseline)
    {
        var links = new Dictionary<string, string>();
        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var uri) || !VkOrigin(uri)) return links;
        var scope = baseline ? PageBody : VkSafe(page.Locator("[role=status], [data-testid=post-success], [data-testid=snackbar]")
            .Filter(new() { HasTextRegex = VkPublished }));
        var hrefs = await scope.Locator("a[href]").EvaluateAllAsync<string[]>("els => els.map(el => el.href)");
        foreach (var href in hrefs.Append(page.Url))
            if (BrowserDestination.ConfirmedLink(request.Platform, request.Target, href) is { } link)
                links[new Uri(link).AbsolutePath.TrimEnd('/')] = link.TrimEnd('/');
        return links;
    }

    private async Task<BrowserReply> PublishVkAsync(Func<Task> beforePublish, TimeSpan? confirmationTimeout)
    {
        await OpenVkAsync();
        var dialog = VkDialogs;
        var original = await dialog.ElementHandleAsync() ?? throw new BrowserFormException("Редактор ВКонтакте закрыт.");
        var editor = VkEditor(dialog);
        await CheckEmptyAsync(dialog, VkAttachments);
        if (!string.IsNullOrWhiteSpace(await ValueAsync(editor)) || await Visible(dialog.Locator(VkRemove)).CountAsync() > 0)
            RestoredDraft();
        var text = Combined.ReplaceLineEndings("\n");
        await RequireVkWallAsync();
        if (text.Length > 0) await editor.FillAsync(text);
        if (request.Files.Length > 0) await VkAttachAsync(dialog);

        // Keep the same dialog across "Next" and the queue checkpoint. A newly opened dialog is not permission to send.
        var next = VkSafe(Button(dialog, VkNext));
        var twoSteps = await next.CountAsync() == 1;
        if (twoSteps && await VkSubmit(dialog).CountAsync() != 0)
            throw new BrowserFormException("Не удалось определить шаг публикации ВКонтакте.");
        async Task Verify(bool review)
        {
            await RequireVkWallAsync();
            if (await dialog.CountAsync() != 1 || !await dialog.EvaluateAsync<bool>("(el,first) => el === first", original) ||
                await Visible(dialog.Locator(VkBusy)).CountAsync() > 0)
                throw new BrowserFormException("Окно записи ВКонтакте изменилось или загрузка ещё идёт.");
            if (review && await editor.CountAsync() == 0) return;
            if (await editor.CountAsync() != 1 || await ValueAsync(editor) != text || !await VkUploadedAsync(dialog))
                throw new BrowserFormException("Текст или вложения ВКонтакте изменились перед отправкой.");
        }
        await Verify(false);
        var submit = VkSubmit(dialog);
        if (twoSteps)
        {
            await next.ClickAsync();
            await submit.WaitForAsync();
            await Verify(true);
        }
        var button = await submit.ElementHandleAsync() ?? throw new BrowserFormException("Не найдена кнопка публикации ВКонтакте.");
        await button.ClickAsync(new() { Trial = true });
        var old = (await VkLinksAsync(true)).Keys.ToHashSet();
        await beforePublish();
        old.UnionWith((await VkLinksAsync(true)).Keys);
        await Verify(twoSteps);
        if (await submit.CountAsync() != 1 || !await submit.EvaluateAsync<bool>("(el,first) => el === first", button))
            throw new BrowserFormException("Кнопка публикации ВКонтакте изменилась.");
        await RequireVkWallAsync();
        await button.ClickAsync();
        var elapsed = Stopwatch.StartNew();
        do
        {
            ct.ThrowIfCancellationRequested();
            var links = await VkLinksAsync(false);
            var fresh = links.Where(pair => !old.Contains(pair.Key)).ToArray();
            if (fresh.Length == 1) return new("sent", fresh[0].Value);
            if (fresh.Length > 1) break;
            await Task.Delay(250, ct);
        } while (elapsed.Elapsed < (confirmationTimeout ?? TimeSpan.FromSeconds(60)));
        return new("unknown");
    }
}
