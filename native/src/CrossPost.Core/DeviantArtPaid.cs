using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CrossPost.Core;

public sealed record DeviantArtAccess(string Profile, string Username, string Price, string Tiers)
{
    public string[] Names => Tiers.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public static DeviantArtAccess Create(string profile, string username, string price, string tiers)
    {
        price = price.Trim().Replace(',', '.');
        if (price.Length > 0)
        {
            if (!Regex.IsMatch(price, @"^[0-9]{1,7}(\.[0-9]{1,2})?$") ||
                !decimal.TryParse(price, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value <= 0)
                throw new InvalidOperationException("Укажите положительную цену в USD, до двух знаков после запятой.");
            price = value.ToString("0.00", CultureInfo.InvariantCulture);
        }
        var names = tiers.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        if (names.Length > 50 || names.Any(n => n.Length > 100) || names.Length == 0 && price.Length == 0)
            throw new InvalidOperationException("Для ограниченного доступа укажите цену или названия уровней подписки.");
        if (!Guid.TryParseExact(profile, "N", out _) || !Regex.IsMatch(username, @"^[A-Za-z0-9_-]+$"))
            throw new InvalidOperationException("Войдите в аккаунт DeviantArt через отдельный браузер.");
        return new(profile, username, price, string.Join("\n", names));
    }

    public void Validate()
    {
        if (this != Create(Profile, Username, Price, Tiers)) throw new InvalidOperationException("Проверьте настройки доступа DeviantArt.");
    }
}

public sealed class DeviantArtPaid(string data, AppOptions options,
    Func<string[], string, string, CancellationToken, Task<string[]>> prepare) : IPublisher
{
    internal const string Submit = "https://www.deviantart.com/submit/deviation";
    private const string Title = "input[name=title], textarea[name=title]";
    private const string Premium = "Sell as Premium Download";
    private const string Subscribers = "Submit to your subscribers";
    private static string Folder(string data, string profile) => Path.Combine(BrowserPublisher.Profile(data, profile), "browser_profiles", "deviantart");
    public static bool Available(string data, string profile) => Guid.TryParseExact(profile, "N", out _) && Directory.Exists(Folder(data, profile));

    internal static async Task<bool> AccountAsync(IPage page, string name)
    {
        if (page.Url.TrimEnd('/') != Submit) return false;
        var accounts = await page.Locator("[data-username][data-hook=user-menu], header [data-username], [data-testid=current-user][data-username]")
            .Filter(new() { Visible = true }).EvaluateAllAsync<string[]>("els => els.map(e => e.dataset.username)");
        return accounts.Length > 0 && accounts.All(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) && page.Url.TrimEnd('/') == Submit;
    }

    public static async Task SignInAsync(string data, string profile, string user, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            using var playwright = await Playwright.CreateAsync();
            await using var context = await NativeBrowser.OpenAsync(playwright, Folder(data, profile), deadline.Token);
            using var registration = deadline.Token.Register(() => _ = NativeBrowser.CloseAsync(context));
            var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            await page.GotoAsync(Submit, new() { WaitUntil = WaitUntilState.Commit });
            while (!page.IsClosed)
            {
                if (await AccountAsync(page, user) && await page.GetByText(Premium, new() { Exact = true }).CountAsync() == 1) return;
                await Task.Delay(500, deadline.Token);
            }
        }
        catch (PlaywrightException) { }
        throw new InvalidOperationException("Вход в редактор DeviantArt не подтверждён. Проверьте аккаунт и доступ к продажам.");
    }

    public Task<string> CheckAsync(CancellationToken ct) => Task.FromResult("DeviantArt · ограниченный доступ");
    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Редактирование работ DeviantArt недоступно."));

    public async Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        var access = options.DeviantArtAccess ?? throw new InvalidOperationException("Не настроены условия доступа.");
        access.Validate();
        draft = draft.ForPlatform("deviantart");
        DestinationRouting.ValidateDraft(options, draft);
        if (options.Demo || options.Chat != chat || !Available(data, access.Profile))
            throw new InvalidOperationException("Не подтверждён профиль DeviantArt.");
        var delivery = new Delivery(DeliveryState.Sending, chat, Kind: "deviantart");
        var confirmed = new List<PublishedItem>();
        var armed = false;
        var temp = Directory.CreateTempSubdirectory("crosspost-da-");
        try
        {
            var previews = access.Price.Length == 0 ? draft.Images : await prepare(draft.Images, "deviantart", temp.FullName, ct);
            using var playwright = await Playwright.CreateAsync();
            await using var context = await NativeBrowser.OpenAsync(playwright, Folder(data, access.Profile), ct);
            using var registration = ct.Register(() => _ = NativeBrowser.CloseAsync(context));
            var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            page.SetDefaultTimeout(15000);
            for (var i = 0; i < draft.Images.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                await page.GotoAsync(Submit, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                var title = DeviantArtClient.WorkTitle(draft.Title, i, draft.Images.Length);
                var item = await PostAsync(page, options, draft, title, previews[i], draft.Images[i], async () =>
                {
                    if (checkpoint != null) await checkpoint(delivery with { State = DeliveryState.Sending, Progress = "Проверены настройки доступа DeviantArt." });
                    armed = true;
                }, ct);
                if (confirmed.Any(c => c.Id == item.Id)) throw new InvalidDataException();
                confirmed.Add(item);
                delivery = delivery with { State = confirmed.Count == draft.Images.Length ? DeliveryState.Sent : DeliveryState.Partial,
                    Link = confirmed[0].Link, RemoteMessageId = confirmed[0].Id, PublishedItems = confirmed.ToArray() };
                if (checkpoint != null) await checkpoint(delivery);
                armed = false;
            }
            return delivery;
        }
        catch (Exception)
        {
            if (delivery.State == DeliveryState.Sent) return delivery;
            return delivery with { State = armed ? DeliveryState.Unknown : confirmed.Count > 0 ? DeliveryState.Partial : DeliveryState.Refused,
                Error = armed ? "Проверьте галерею DeviantArt перед повтором." :
                    "Отправка остановлена до нажатия кнопки. Проверьте аккаунт, черновик, цену, оригинал и уровни подписки DeviantArt." };
        }
        finally { try { temp.Delete(true); } catch (IOException) { } }
    }

    private static void Require(bool ok)
    {
        if (!ok) throw new BrowserFormException("DeviantArt не подтвердил содержимое или доступ к работе.");
    }

    internal static async Task<PublishedItem> PostAsync(IPage page, AppOptions options, Draft draft, string title, string preview,
        string original, Func<Task> beforePublish, CancellationToken ct)
    {
        var access = options.DeviantArtAccess!;
        access.Validate();
        var paid = access.Price.Length != 0;
        var field = page.Locator(Title);
        await field.WaitForAsync();
        Require(await AccountAsync(page, access.Username));
        var body = page.Locator("textarea[name=description], [contenteditable=true][role=textbox]");
        var tags = page.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex("^(Tags|Теги)$", RegexOptions.IgnoreCase) });
        var card = page.Locator("section,fieldset,[role=group]").Filter(new() { Has = page.GetByText(Premium, new() { Exact = true }) });
        var tiers = page.Locator("section,fieldset,[role=group]").Filter(new() { Has = page.GetByText(Subscribers, new() { Exact = true }) });
        Require(await card.CountAsync() == 1 && await tiers.CountAsync() == 1 &&
            await card.GetByText(Subscribers, new() { Exact = true }).CountAsync() == 0);
        var art = page.Locator("input[type=file]").And(page.Locator("input:not(section input,fieldset input,[role=group] input)"));
        var previewImages = page.Locator("#preview img, [data-testid=art-preview] img, [data-hook=art-preview] img");
        Require(await field.InputValueAsync() == "" && await body.EvaluateAsync<string>("e => e.value ?? e.innerText") == "" &&
            await tags.InputValueAsync() == "" && await previewImages.CountAsync() == 0 &&
            await page.Locator("input[type=file]").EvaluateAllAsync<bool>("els=>els.every(e=>!e.files.length)") &&
            await page.Locator("#chips > *, [data-testid=tag-chip]").CountAsync() == 0);
        var controls = new List<(ILocator Field, bool Value)>();
        async Task Set(string pattern, bool on, bool optional = false)
        {
            var regex = new Regex(pattern, RegexOptions.IgnoreCase);
            var item = page.GetByRole(AriaRole.Checkbox, new() { NameRegex = regex })
                .Or(page.GetByRole(AriaRole.Switch, new() { NameRegex = regex }));
            if (optional && await item.CountAsync() == 0) return;
            Require(await item.CountAsync() == 1);
            if (await item.IsCheckedAsync() != on) await item.ClickAsync();
            Require(await item.IsCheckedAsync() == on);
            controls.Add((item, on));
        }
        Require(await card.Locator("input:checked,[aria-checked=true]").CountAsync() == 0 &&
            await tiers.Locator("input:checked,[aria-checked=true],[aria-selected=true],option:checked:not([value=''])").CountAsync() == 0);
        await Set("^Sell as Premium Download$", paid);
        await Set("^(Allow (free )?downloads?|Free download)$", false, true);
        var chooser = tiers.Locator("[aria-haspopup], [role=combobox], select");
        var choices = tiers.Locator("input[type=checkbox],[role=checkbox],[role=option]");
        var native = await tiers.Locator("select").CountAsync() == 1;
        if (native)
        {
            await chooser.SelectOptionAsync(access.Names.Select(n => new SelectOptionValue { Label = n }));
        }
        else
        {
            if (await choices.Filter(new() { Visible = true }).CountAsync() == 0) await chooser.ClickAsync();
            await choices.First.WaitForAsync();
            foreach (var item in await choices.AllAsync())
            {
                var label = await TierName(item);
                Require(label.Length > 0);
                if (await Selected(item) != access.Names.Contains(label)) await item.ClickAsync();
            }
        }
        static Task<string> TierName(ILocator item) => item.EvaluateAsync<string>("e=>(e.labels?.[0]?.innerText || e.getAttribute('aria-label') || e.innerText || '').trim()");
        static Task<bool> Selected(ILocator item) => item.EvaluateAsync<bool>("e=>e.checked ?? (e.getAttribute('aria-selected')==='true'||e.getAttribute('aria-checked')==='true')");
        async Task VerifyTiers()
        {
            var active = new List<string>();
            if (native) active.AddRange(await tiers.Locator("option:checked").AllTextContentsAsync());
            else
            {
                Require(await choices.CountAsync() > 0);
                foreach (var item in await choices.AllAsync()) if (await Selected(item)) active.Add(await TierName(item));
            }
            Require(active.Order().SequenceEqual(access.Names.Order()));
        }
        await VerifyTiers();
        Require(await AccountAsync(page, access.Username));
        await art.SetInputFilesAsync(preview);
        await previewImages.WaitForAsync();
        var initial = await field.InputValueAsync();
        Require(initial == "" || initial == "Untitled" || initial == Path.GetFileName(preview) || initial == Path.GetFileNameWithoutExtension(preview));
        await field.FillAsync(title);
        await body.FillAsync(draft.Text);
        var words = Regex.Matches(draft.Text, @"(?<![\w#])#([\p{L}\p{N}_-]+)").Select(m => m.Groups[1].Value.Replace('-', '_')).Distinct().Take(30).ToArray();
        foreach (var tag in words) { await tags.FillAsync(tag); await tags.PressAsync(","); }
        await Set("AI.?generated|Created (using|with) AI|Made with AI", options.DeviantArtAiGenerated);
        await Set("NoAI|Do not.*(AI|training)", options.DeviantArtNoAi);
        await Set("^Mature( content)?$", draft.ContentLabel == "erotic");
        if (draft.ContentLabel == "erotic") await Set("^Nudity$", true);
        var price = card.Locator("input[type=number],input[inputmode=decimal],input[name*=price]");
        if (paid)
        {
            Require(await AccountAsync(page, access.Username));
            await card.Locator("input[type=file]").SetInputFilesAsync(original);
            await price.FillAsync(access.Price);
            await price.PressAsync("Tab");
        }
        async Task Verify()
        {
            ct.ThrowIfCancellationRequested();
            Require(await AccountAsync(page, access.Username) && await field.InputValueAsync() == title &&
                (await body.EvaluateAsync<string>("e=>e.value ?? e.innerText")).ReplaceLineEndings() == draft.Text.ReplaceLineEndings());
            Require(await previewImages.EvaluateAsync<bool>("e=>e.complete && e.naturalWidth>0") &&
                await page.Locator("[role=progressbar]:visible,[aria-busy=true]:visible").CountAsync() == 0);
            foreach (var (control, expected) in controls) Require(await control.IsCheckedAsync() == expected);
            Require((await page.Locator("#chips > *, [data-testid=tag-chip]").AllTextContentsAsync()).Order().SequenceEqual(words.Order()));
            Require(await art.EvaluateAsync<bool>("(e,n)=>e.files.length===1 && e.files[0].name===n", Path.GetFileName(preview)));
            await VerifyTiers();
            if (paid)
            {
                Require(await card.Locator("input[type=file]").EvaluateAsync<bool>("(e,n)=>e.files.length===1 && e.files[0].name===n", Path.GetFileName(original)) &&
                    await card.GetByText("USD", new() { Exact = true }).IsVisibleAsync() &&
                    await card.GetByText(Path.GetFileName(original), new() { Exact = true }).IsVisibleAsync() &&
                    decimal.TryParse((await price.InputValueAsync()).Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) &&
                    value == decimal.Parse(access.Price, CultureInfo.InvariantCulture));
            }
            foreach (var mode in await page.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex("^Sell as (Exclusive|T-shirt)$") })
                         .Or(page.GetByRole(AriaRole.Switch, new() { NameRegex = new Regex("^Sell as (Exclusive|T-shirt)$") })).AllAsync())
                Require(!await mode.IsCheckedAsync());
            var gallery = page.GetByRole(AriaRole.Combobox, new() { Name = "Choose Gallery" });
            if (await gallery.CountAsync() > 0) Require(await gallery.EvaluateAsync<bool>("e => (e.value ?? e.innerText.trim()) === '' || e.innerText.trim()==='Choose Gallery' && e.tagName!=='SELECT'"));
        }
        var send = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^(Submit|Publish)( now)?$", RegexOptions.IgnoreCase) });
        await send.ClickAsync(new() { Trial = true });
        await Verify();
        var button = await send.ElementHandleAsync();
        await beforePublish();
        await Verify();
        Require(await send.EvaluateAsync<bool>("(e,b)=>e===b", button));
        ct.ThrowIfCancellationRequested();
        await button.ClickAsync();
        var link = new Regex(@"^https://www\.deviantart\.com/" + Regex.Escape(access.Username) + @"/art/[^/?#]+-([0-9]+)(?:[?#].*)?$", RegexOptions.IgnoreCase);
        await page.WaitForURLAsync(link, new() { Timeout = 60000 });
        var match = link.Match(page.Url);
        Require(match.Success);
        return new(match.Groups[1].Value, new Uri(page.Url).GetLeftPart(UriPartial.Path));
    }
}
