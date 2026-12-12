using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CrossPost.Core;

internal sealed partial class BrowserComposer(IPage page, BrowserRequest request, CancellationToken ct)
{
    private const string XEditor = "[data-testid=tweetTextarea_0][contenteditable=true]";
    private const string XImages = "[data-testid=attachments] img, [data-testid=tweetPhoto] img";
    private const string RedditImages = "[data-testid=media-preview] img, [data-testid=image-preview], shreddit-media-editor img";
    private const string InlineImages = "[contenteditable=true] img";
    private const string JoyImages = ".uploaded_image img, .post_content img, " + InlineImages;
    private const string Tags = "input[name=tags], textarea[name=tags], #post_tags";
    private const string Frame = "iframe.tox-edit-area__iframe";
    private const string RichText = "[contenteditable=true][role=textbox], [contenteditable=true].ProseMirror";
    private const string Body = "textarea[name=body], textarea[name=text], #post_text, " + RichText;
    private const string Title = "textarea[name=title], input[name=title]";
    private static readonly Regex SendLabel = new("^(Post|Publish|Опубликовать|Отправить)$", RegexOptions.IgnoreCase);
    private static readonly Regex ImageTab = new(@"^(Images(?:\s*(?:&|and)\s*Video)?|Изображения(?:\s*и\s*видео)?)$", RegexOptions.IgnoreCase);
    private static readonly Regex Success = new(@"Your (post|Tweet) was sent|Пост отправлен|Твит отправлен|Ваш[а-я ]* (пост|твит).*отправлен", RegexOptions.IgnoreCase);
    private static readonly Regex AddImage = new(@"^(?:(?:add|insert|upload) (?:an? )?(?:image|photo)s?|image|photo|(?:добавить|вставить|загрузить) изображение)$", RegexOptions.IgnoreCase);
    private static ILocator Visible(ILocator fields) => fields.Filter(new() { Visible = true });
    private static ILocator Button(ILocator scope, Regex name) => Visible(scope.GetByRole(AriaRole.Button, new() { NameRegex = name }));
    private ILocator PageBody => page.Locator("body");
    private string Combined => string.Join("\n\n", new[] { request.Title, request.Text }.Where(s => s.Length > 0));
    private readonly List<(ILocator Field, string Text)> _filled = [];

    private void CheckAddress()
    {
        ct.ThrowIfCancellationRequested();
        if (!NativeBrowser.IsEditor(page.Url, request))
            throw new BrowserFormException("Адрес редактора изменился. Проверьте вход и выбранное сообщество.");
    }

    private async Task<ILocator> UniqueAsync(ILocator fields)
    {
        ct.ThrowIfCancellationRequested();
        var visible = Visible(fields);
        await visible.WaitForAsync(new() { State = WaitForSelectorState.Visible });
        return visible;
    }

    private ILocator RedditTitle => PageBody.Locator(Title).Or(PageBody.GetByRole(AriaRole.Textbox,
        new() { NameRegex = new Regex(@"^(Title|Заголовок)\*?$", RegexOptions.IgnoreCase) }));
    private ILocator JoyForm => page.Locator("form").Filter(new() { Has = page.Locator(Tags) });
    private ILocator XDialogs => Visible(page.GetByRole(AriaRole.Dialog).Filter(new() { Has = page.Locator(XEditor) }));

    internal async Task WaitForSignInAsync()
    {
        if (request.Platform == "vk-browser") { await WaitForVkSignInAsync(); return; }
        while (!page.IsClosed)
        {
            ct.ThrowIfCancellationRequested();
            if (NativeBrowser.IsEditor(page.Url, request))
            {
                var field = request.Platform switch
                {
                    "reddit" => RedditTitle,
                    "joyreactor" => JoyForm,
                    "x" => await XDialogs.CountAsync() == 1 ? XDialogs.Locator(XEditor) : page.Locator(XEditor),
                    _ => throw new BrowserFormException("Неизвестная форма входа.")
                };
                if (await Visible(field).CountAsync() == 1 && NativeBrowser.IsEditor(page.Url, request)) return;
            }
            await Task.Delay(400, ct);
        }
        throw new BrowserFormException("Вход не завершён. Откройте форму нового поста.");
    }

    private static async Task<string> ValueAsync(ILocator field) =>
        (await field.EvaluateAsync<string>("""
            el => {
              if (typeof el.value === 'string') return el.value;
              const selection = el.ownerDocument.getSelection(), ranges = [];
              for (let i=0; i<selection.rangeCount; i++) ranges.push(selection.getRangeAt(i).cloneRange());
              const range = el.ownerDocument.createRange();
              range.selectNodeContents(el);
              try { selection.removeAllRanges(); selection.addRange(range); return selection.toString(); }
              finally { selection.removeAllRanges(); for (const r of ranges) selection.addRange(r); }
            }
            """)).ReplaceLineEndings("\n");

    private static void RestoredDraft() => throw new BrowserFormException(
        "В форме уже есть черновик или вложения. Сохраните или очистите их вручную.");
    private static async Task CheckEmptyAsync(ILocator scope, string images)
    {
        if (await scope.Locator(images).CountAsync() > 0 ||
            await scope.Locator("input[type=file]").EvaluateAllAsync<bool>("els => els.some(el => el.files?.length)") ||
            await Visible(scope.Locator($"{Title}, {Body}, {Tags}, {XEditor}"))
                .EvaluateAllAsync<bool>("els => els.some(el => String(el.value ?? el.innerText ?? '').trim())"))
            RestoredDraft();
        if (await scope.Locator(Frame).CountAsync() > 0)
        {
            var body = scope.FrameLocator(Frame).Locator("body[contenteditable=true]");
            if ((await body.InnerTextAsync()).Trim().Length > 0 || await body.Locator("img").CountAsync() > 0) RestoredDraft();
        }
    }

    private async Task FillAsync(ILocator field, string text)
    {
        CheckAddress();
        var editor = await UniqueAsync(field);
        if (!string.IsNullOrWhiteSpace(await ValueAsync(editor))) RestoredDraft();
        var normalized = text.ReplaceLineEndings("\n");
        await editor.FillAsync(normalized);
        _filled.Add((editor, normalized));
    }

    private async Task LabelsAsync(ILocator scope)
    {
        if (request.Flair.Length == 0 && !request.Mature) return;
        await Button(scope, new Regex(@"^(Add flair(?: and tags)?|Добавить фл[еэ]йр.*)\*?$", RegexOptions.IgnoreCase)).ClickAsync();
        var dialog = await UniqueAsync(page.GetByRole(AriaRole.Dialog));
        var label = request.Flair.Length > 0 ? request.Flair : "No flair";
        var radio = Visible(dialog.GetByRole(AriaRole.Radio, new() { Name = label, Exact = true }));
        if (await radio.CountAsync() == 0) radio = Visible(dialog.GetByText(label, new() { Exact = true }));
        await radio.ClickAsync();
        if (request.Mature)
        {
            var check = dialog.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex(@"NSFW|Mature|18\+", RegexOptions.IgnoreCase) });
            if (!await check.IsCheckedAsync()) await check.CheckAsync();
            if (!await check.IsCheckedAsync()) throw new BrowserFormException("Reddit не подтвердил отметку NSFW.");
        }
        await Button(dialog, new Regex("^(Apply|Save|Применить|Сохранить)$", RegexOptions.IgnoreCase)).ClickAsync();
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
    }

    private static async Task<bool> UploadedAsync(ILocator images, int count) =>
        await images.EvaluateAllAsync<bool>("(els,n) => els.length === n && els.every(i => i.complete && i.naturalWidth>0)", count);

    private async Task WaitImagesAsync(ILocator images, int count)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromMinutes(3))
        {
            CheckAddress();
            if (await UploadedAsync(images, count)) return;
            await Task.Delay(250, ct);
        }
        throw new BrowserFormException("Сайт не подтвердил загрузку всех изображений за три минуты.");
    }

    private async Task<(ILocator Button, ILocator Images)> PrepareAsync()
    {
        CheckAddress();
        var scope = PageBody;
        var inline = false;
        var x = request.Platform == "x";
        if (x)
        {
            await page.Locator(XEditor).First.WaitForAsync(new() { State = WaitForSelectorState.Attached });
            if (await XDialogs.CountAsync() > 0) scope = await UniqueAsync(XDialogs);
            await CheckEmptyAsync(scope, XImages);
            await FillAsync(scope.Locator(XEditor), Combined);
        }
        else
        {
            if (request.Platform == "reddit")
            {
                await UniqueAsync(RedditTitle);
                await CheckEmptyAsync(scope, RedditImages + ", " + InlineImages);
                var tab = Visible(scope.GetByRole(AriaRole.Tab, new() { NameRegex = ImageTab })
                    .Or(scope.GetByRole(AriaRole.Link, new() { NameRegex = ImageTab })).Or(Button(scope, ImageTab)));
                inline = await tab.CountAsync() == 0;
                if (!inline) await tab.ClickAsync();
                await CheckEmptyAsync(scope, RedditImages + ", " + InlineImages);
                await FillAsync(RedditTitle, request.Title);
            }
            else
            {
                scope = await UniqueAsync(JoyForm);
                await CheckEmptyAsync(scope, JoyImages);
            }

            var text = request.Platform == "reddit" ? request.Text : Combined;
            if (text.Length > 0)
            {
                var editor = await scope.Locator(Frame).CountAsync() == 1
                    ? scope.FrameLocator(Frame).Locator("body[contenteditable=true]") : scope.Locator(Body);
                await FillAsync(editor, text);
            }
            if (request.Platform == "reddit") await LabelsAsync(scope);
            else await FillAsync(scope.Locator(Tags), string.Join(", ", request.Tags));
        }

        CheckAddress();
        var images = request.Platform switch
        {
            "x" => scope.Locator(XImages),
            "reddit" => scope.Locator(inline ? InlineImages : RedditImages),
            _ => await scope.Locator(Frame).CountAsync() == 1
                ? scope.FrameLocator(Frame).Locator("body img") : scope.Locator(JoyImages)
        };
        if (await images.CountAsync() != 0) RestoredDraft();
        if (inline)
        {
            var add = Button(scope, AddImage);
            for (var i = 0; i < request.Files.Length; i++)
            {
                CheckAddress();
                var chooser = await page.RunAndWaitForFileChooserAsync(() => add.ClickAsync());
                await chooser.SetFilesAsync(request.Files[i]);
                await WaitImagesAsync(images, i + 1);
            }
        }
        else
        {
            var picker = scope.Locator(x ? "input[data-testid=fileInput][type=file]" : "input[type=file][accept*=image], input[type=file]:not([accept])");
            if (await picker.CountAsync() != 1 || await picker.EvaluateAsync<bool>("el => !!el.files?.length"))
                throw new BrowserFormException("Не найдено единственное свободное поле для загрузки изображений.");
            await picker.SetInputFilesAsync(request.Files);
            await WaitImagesAsync(images, request.Files.Length);
        }
        var button = x ? scope.Locator("[data-testid=tweetButton], [data-testid=tweetButtonInline]") : Button(scope, SendLabel);
        return (await UniqueAsync(button), images);
    }

    private async Task<HashSet<string>> LinksAsync()
    {
        if (!NativeBrowser.IsEditor(page.Url, request))
        {
            var direct = BrowserDestination.ConfirmedLink(request.Platform, request.Target, page.Url);
            return direct is null ? [] : [direct];
        }
        var notices = request.Platform == "x"
            ? page.Locator("[data-testid=toast]").Filter(new() { HasTextRegex = Success })
            : page.Locator("[data-testid=post-success], .post_success");
        var urls = await notices.Locator("a[href]").EvaluateAllAsync<string[]>("els => els.map(a => a.href)");
        return urls.Append(page.Url).Select(u => BrowserDestination.ConfirmedLink(request.Platform, request.Target, u))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    private async Task VerifyAsync(ILocator button, ILocator images)
    {
        CheckAddress();
        foreach (var (field, expected) in _filled)
            if ((await ValueAsync(field)).TrimEnd() != expected.TrimEnd())
                throw new BrowserFormException("Перед отправкой изменился текст в редакторе. Проверьте его на сайте.");
        if (!await UploadedAsync(images, request.Files.Length) || !await button.IsEnabledAsync())
            throw new BrowserFormException("Проверьте вложения и доступность кнопки публикации на сайте.");
        CheckAddress();
    }

    internal async Task<BrowserReply> PublishAsync(Func<Task> beforePublish, TimeSpan? confirmationTimeout = null)
    {
        if (request.Platform == "vk-browser") return await PublishVkAsync(beforePublish, confirmationTimeout);
        var (button, images) = await PrepareAsync();
        await VerifyAsync(button, images);
        var previous = await LinksAsync();
        await beforePublish();
        previous.UnionWith(await LinksAsync());
        await VerifyAsync(button, images);
        // One click only. A lost response or ambiguous URL is never a reason to submit again.
        var submit = await button.ElementHandleAsync();
        CheckAddress();
        await submit.ClickAsync();
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < (confirmationTimeout ?? TimeSpan.FromSeconds(60)))
        {
            ct.ThrowIfCancellationRequested();
            var links = await LinksAsync();
            links.ExceptWith(previous);
            if (links.Count == 1) return new("sent", links.Single());
            if (links.Count > 1) break;
            await Task.Delay(200, ct);
        }
        return new("unknown");
    }
}
