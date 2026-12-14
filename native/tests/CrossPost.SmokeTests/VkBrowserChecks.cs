using CrossPost.Core;
using Microsoft.Playwright;

internal static class VkBrowserChecks
{
    private const string Trigger = "<button id=start>Создать</button>";
    private const string Menu = """
        <div role=menu id=menu hidden>
          <button onclick="wrong++">Пост в канал</button><button role=menuitem id=post>Пост</button><button>Клип</button>
        </div>
        """;
    private const string Send = "history.pushState({},'', '/wall-42_10')";
    private const string Input = "<input type=file multiple accept='image/*'>";
    private const string Wall = """
        <main data-owner-id="-42">
        <section data-testid=comment><button onclick="wrong++">Создать</button>
          <div contenteditable=true id=comment>Comment draft</div></section>
        <article data-owner-id="-99"><span>Пост</span></article>
        """ + Trigger + Menu + """
        <div role=dialog id=composer hidden>
          <div contenteditable=true role=textbox id=editor></div>
        """ + Input + """
          <div id=previews></div>
          <button id=send>Опубликовать</button>
        </div></main>
        <div role=status id=notice></div>
        <script>
        window.submits=window.wrong=window.opens=0;
        start.onclick=()=>{opens++;menu.hidden=false};
        post.onclick=()=>{menu.hidden=true;composer.hidden=false};
        document.querySelector('input').onchange=e=>{
          window.files=Array.from(e.target.files,f=>f.name);
          for(const file of e.target.files){
            if(file.name.endsWith('.mp4')) previews.innerHTML='<video></video>';
            else if(file.name.endsWith('.gif')) previews.innerHTML='<span class="doc">GIF</span>';
            else { const img=new Image();img.src=URL.createObjectURL(file);previews.append(img); }
          }
        };
        send.onclick=()=>{submits++;
        """ + Send + "};</script>";
    private const string Link = "https://vk.com/wall-42_10";

    private static async Task SignInChecksAsync(IBrowser browser)
    {
        await using var context = await browser.NewContextAsync(new() { ServiceWorkers = ServiceWorkerPolicy.Block });
        const string login = """<button onclick="window.open('https://id.vk.com/auth')">Войти</button>""";
        await context.RouteAsync("**/*", route => route.FulfillAsync(new()
        {
            Body = route.Request.Url.EndsWith("/club42") ? login : Wall.Replace("id=composer hidden", "id=composer"),
            ContentType = "text/html; charset=utf-8"
        }));
        var page = await context.NewPageAsync();
        var request = new BrowserRequest("login", "vk-browser", "42", "", "", [], "", false, []);
        await page.GotoAsync(NativeBrowser.Address(request.Platform, request.Target));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        // Reproduce one interrupted DOM read during an in-tab redirect without contacting VK.
        await page.EvaluateAsync("""
            () => {
                const wall = document.createElement("main");
                wall.textContent = "Community";
                wall.dataset.ownerId = "-42";
                Object.defineProperty(wall, "dataset", { get() {
                    location.replace("https://id.vk.com/auth");
                    throw new Error("Execution context was destroyed, most likely because of a navigation.");
                }});
                document.body.append(wall);
            }
            """);
        var redirect = new BrowserComposer(page, request, timeout.Token).WaitForSignInAsync();
        await page.WaitForURLAsync("https://id.vk.com/auth", new() { Timeout = 4000 });
        await page.GotoAsync("https://vk.ru/public42");
        await redirect;
        Console.WriteLine("PASS native browser VK login retries an interrupted read across same-tab redirects");

        await page.GotoAsync(NativeBrowser.Address(request.Platform, request.Target));
        var wait = new BrowserComposer(page, request, timeout.Token).WaitForSignInAsync();
        var popup = await page.RunAndWaitForPopupAsync(() => page.GetByText("Войти").ClickAsync());
        await page.CloseAsync();
        await popup.GotoAsync("https://vk.com/public43");
        await Task.Delay(900, timeout.Token);
        if (wait.IsCompletedSuccessfully) throw new Exception("VK login accepted the wrong community or login origin");
        await popup.GotoAsync("https://vk.com.example.org/public42");
        await Task.Delay(600, timeout.Token);
        if (wait.IsCompletedSuccessfully) throw new Exception("VK login accepted a foreign editor");
        await popup.GotoAsync("https://vk.ru/public42");
        await wait;
        if (await popup.EvaluateAsync<int>("submits+opens+wrong") != 0) throw new Exception("VK login clicked a publishing control");
        Console.WriteLine("PASS native browser VK login follows a replacement tab and verifies the requested community");

        await popup.GotoAsync("https://vk.com/club42");
        using var cancel = new CancellationTokenSource();
        var interrupted = new BrowserComposer(popup, request, cancel.Token).WaitForSignInAsync();
        await Task.Delay(600, timeout.Token);
        cancel.Cancel();
        try { await interrupted; throw new Exception("VK login succeeded without an editor"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Console.WriteLine("PASS native browser VK cancellation while waiting for the editor");

        await popup.GotoAsync("https://vk.com/login");
        var closed = new BrowserComposer(popup, request, timeout.Token).WaitForSignInAsync();
        await popup.CloseAsync();
        try { await closed.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Closing VK was accepted as sign-in"); }
        catch (BrowserFormException) { }
        Console.WriteLine("PASS native browser VK closing the final login window stops waiting");
    }

    internal static async Task RunAsync(IBrowser browser, string first, string second)
    {
        await SignInChecksAsync(browser);
        async Task Scenario(string name, string html, string[] files, string? expected, int grants, int submits,
            Func<IPage, Task>? checkpoint = null, string? url = null, string restored = "", bool login = false)
        {
            await using var context = await browser.NewContextAsync(new() { ServiceWorkers = ServiceWorkerPolicy.Block });
            await context.RouteAsync("**/*", route => route.FulfillAsync(new() { Body = html, ContentType = "text/html; charset=utf-8" }));
            var page = await context.NewPageAsync();
            page.SetDefaultTimeout(3000);
            await page.GotoAsync(url ?? NativeBrowser.Address("vk-browser", "42"));
            var request = new BrowserRequest("publish", "vk-browser", "42", "Title", "Текст", files, "", false, []);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var composer = new BrowserComposer(page, request, timeout.Token);
            if (login)
            {
                await page.EvaluateAsync("composer.hidden=false");
                await composer.WaitForSignInAsync();
                await page.EvaluateAsync("composer.hidden=true");
            }
            var granted = 0;
            BrowserReply? result = null;
            try
            {
                result = await composer.PublishAsync(async () =>
                {
                    if (await page.EvaluateAsync<int>("submits") != 0 ||
                        !(await page.EvaluateAsync<string[]>("window.files || []")).SequenceEqual(files.Select(Path.GetFileName)) ||
                        !(await page.EvaluateAsync<string[]>("Array.from(editor.childNodes,n=>n.textContent)"))
                            .SequenceEqual(["Title", "", "Текст"]))
                        throw new Exception("Incorrect VK form at checkpoint: " + name);
                    granted++;
                    if (checkpoint is not null) await checkpoint(page);
                }, TimeSpan.FromMilliseconds(400));
            }
            catch (BrowserFormException) when (expected is null) { }
            catch (OperationCanceledException) when (name == "cancel" && granted == 1) { }
            if (granted != grants || await page.EvaluateAsync<int>("submits") != submits ||
                await page.EvaluateAsync<int>("wrong") != 0 || await page.Locator("#comment").InnerTextAsync() != "Comment draft" ||
                (grants == 0 && await page.Locator("#editor").TextContentAsync() != restored) ||
                (expected switch { null => result is not null, "" => result?.State != "unknown", _ => result?.State != "sent" || result.Link != expected }))
                throw new Exception($"VK {name} failed: {result}, grants={granted}");
            Console.WriteLine("PASS native browser VK " + name);
        }

        var gif = Path.ChangeExtension(first, ".gif");
        var mp4 = Path.ChangeExtension(first, ".mp4");
        // File chooser and preview fixtures, no codecs or external network.
        await File.WriteAllTextAsync(gif, "GIF89a");
        await File.WriteAllTextAsync(mp4, "ftypmp42");
        await Scenario("menu, login and original photos", Wall, [first, second], Link, 1, 1, login: true);
        var direct = Wall.Replace(Trigger, "<div tabindex=0 id=start><span>＋</span><span>Новый пост</span></div>")
            .Replace("opens++;menu.hidden=false", "opens++;composer.hidden=false");
        await Scenario("short name and direct editor", direct, [], "https://vk.ru/wall-42_10", 1, 1, url: "https://vk.ru/community");
        await Scenario("plain popup", Wall.Replace(Menu, """
            <div id=menu hidden><div id=post tabindex=0><span>Пост</span></div>
              <div onclick="wrong++">Пост в канал</div><div>История</div><div>Клип</div></div>
            """), [], Link, 1, 1);
        await Scenario("GIF file chooser", direct.Replace(Input,
            "<button onclick=\"document.querySelector('input').click()\">Документ</button><input type=file hidden><input type=file accept='image/*,.gif' onchange='wrong++'>"), [gif], Link, 1, 1);
        await Scenario("video and Next", direct.Replace(Input, "<input type=file accept='video/*'>")
            .Replace("<button id=send>", "<button onclick='this.remove();send.hidden=false'>Далее</button><button id=send hidden>"),
            [mp4], Link, 1, 1);
        await Scenario("review without editor", direct.Replace("<button id=send>",
            "<button onclick='this.remove();editor.hidden=true;send.hidden=false'>Next</button><button id=send hidden>"),
            [], Link, 1, 1);
        await Scenario("cancel", direct, [], null, 1, 0, _ => throw new OperationCanceledException());
        await Scenario("existing draft", direct.Replace("id=editor>", "id=editor>Private"), [], null, 0, 0, restored: "Private");
        await Scenario("existing attachment", direct.Replace("id=previews>", "id=previews><img>"), [], null, 0, 0);
        await Scenario("ambiguous create", Wall + "<button onclick='wrong++'>Создать</button>", [], null, 0, 0);
        await Scenario("different community", Wall, [], null, 0, 0, url: "https://vk.com/public43");
        await Scenario("foreign host", Wall, [], null, 0, 0, url: "https://vk.com.example.org/club42");
        await Scenario("different owner", Wall.Replace("-42", "-43"), [], null, 0, 0);
        await Scenario("changed community", direct, [], null, 1, 0, p => p.EvaluateAsync("history.pushState({},'', '/club43')"));
        await Scenario("changed text", direct, [], null, 1, 0, p => p.Locator("#editor").FillAsync("Changed"));
        await Scenario("replaced dialog", direct, [], null, 1, 0,
            p => p.EvaluateAsync("composer.replaceWith(composer.cloneNode(true))"));
        await Scenario("ambiguous menu", Wall.Replace("Пост в канал", "Пост").Replace("role=menuitem", ""), [], null, 0, 0);
        await Scenario("removed photo", direct, [first], null, 1, 0, p => p.EvaluateAsync("previews.innerHTML=''"));
        await Scenario("unrelated feed", direct.Replace(Send, "document.body.insertAdjacentHTML('beforeend','<a href=/wall-42_10>feed</a>')"), [], "", 1, 1);
        await Scenario("old link", direct + "<a href='https://vk.ru/wall-42_10/?old'>View</a>", [], "", 1, 1);
        var toast = direct.Replace(Send, "notice.innerHTML='Запись опубликована <a href=/wall-42_10>View</a>'");
        await Scenario("notice before click", toast, [], "", 1, 1,
            p => p.EvaluateAsync("notice.innerHTML='Запись опубликована <a href=/wall-42_10>View</a>'"));
        await Scenario("notice", toast, [], Link, 1, 1);
        await Scenario("ambiguous notice", toast.Replace("View</a>", "View</a><a href=/wall-42_11>Other</a>"), [], "", 1, 1);
    }
}
