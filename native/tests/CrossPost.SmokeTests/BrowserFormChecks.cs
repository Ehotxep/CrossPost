using CrossPost.Core;
using Microsoft.Playwright;

internal static class BrowserFormChecks
{
    private const string Upload = """
        <script>
        window.submits=0;
        document.querySelector('input[type=file]').onchange=e=>{
            for(const file of e.target.files){
                const img=new Image(); img.src=URL.createObjectURL(file); previews.append(img);
            }
        };
        </script>
        """;
    private const string X = """
        <div role="dialog">
        <div data-testid="tweetTextarea_0" role="textbox" contenteditable="true"></div>
        <input type="file" data-testid="fileInput" accept="image/*" multiple>
        <div data-testid="attachments" id="previews"></div>
        <button data-testid="tweetButton" onclick="window.submits++; notice.innerHTML='Your post was sent &lt;a href=/fixture/status/12345&gt;View&lt;/a&gt;'">Post</button>
        </div>
        <div data-testid="toast" id="notice"></div>
        <div data-testid="tweetTextarea_0" contenteditable="true">Background</div>
        """ + Upload;
    private const string Reddit = """
        <button role="tab">Images &amp; Video</button>
        <textarea name="title"></textarea><textarea name="body"></textarea>
        <button onclick="document.querySelector('dialog').showModal()">Add flair and tags</button>
        <dialog id="labels">
        <label><input type="radio" name="flair" id="art">Art</label>
        <label><input type="checkbox" id="mature">NSFW</label>
        <button onclick="document.querySelector('dialog').close()">Apply</button></dialog>
        <input type="file" accept="image/*" multiple><div data-testid="media-preview" id="previews"></div>
        <button onclick="window.submits++; if(art.checked && mature.checked) history.pushState({},'','/r/Art/comments/abc123/title/')">Post</button>
        """ + Upload;
    private const string InlineReddit = """
        <textarea name=title></textarea><div contenteditable=true role=textbox class=ProseMirror id=previews></div>
        <button aria-label="Insert image" onclick="document.querySelector('input').click()">Image</button>
        <input type=file accept="image/*" hidden>
        <button onclick="window.submits++; history.pushState({},'','/r/art/comments/abcd/')">Post</button>
        """ + Upload;
    private const string Joy = """
        <form><textarea name=text></textarea><input name=tags>
        <input type=file accept="image/*"><div class=post_content id=previews></div>
        <button type=button onclick="window.submits++;history.pushState({},'','/post/12345')">Опубликовать</button></form>
        """ + Upload;

    public static async Task RunAsync()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Headless = true, ExecutablePath = Environment.GetEnvironmentVariable("PLAYWRIGHT_CHROMIUM_EXECUTABLE")
        });
        var folder = Directory.CreateTempSubdirectory("crosspost-browser-");
        try
        {
            var path = Path.Combine(folder.FullName, "sample.png");
            await File.WriteAllBytesAsync(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            var second = Path.Combine(folder.FullName, "second.png");
            File.Copy(path, second);
            await PaidBrowserChecks.RunAsync(browser, path, second);
            await VkBrowserChecks.RunAsync(browser, path, second);
            async Task Scenario(string name, string platform, string html, string? expected, int grants, int submits,
                Func<IPage, Task>? onGrant = null, string? restored = null)
            {
                await using var context = await browser.NewContextAsync(new() { ServiceWorkers = ServiceWorkerPolicy.Block });
                await context.RouteAsync("**/*", route => route.FulfillAsync(new() { Body = html, ContentType = "text/html; charset=utf-8" }));
                var page = await context.NewPageAsync();
                page.SetDefaultTimeout(2500);
                var target = BrowserDestination.Target(platform, "Art");
                var request = new BrowserRequest("publish", platform, target, "Название", "Текст",
                    html == InlineReddit ? [path, second] : [path], html == InlineReddit ? "" : "Art",
                    platform == "reddit" && html != InlineReddit, ["tag one", "tag two"]);
                await page.GotoAsync(NativeBrowser.Address(platform, target));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var composer = new BrowserComposer(page, request, timeout.Token);
                await composer.WaitForSignInAsync();
                var granted = 0;
                BrowserReply? reply = null;
                try
                {
                    reply = await composer.PublishAsync(async () =>
                    {
                        if (await page.EvaluateAsync<int>("window.submits") != 0) throw new Exception("Clicked before checkpoint");
                        granted++;
                        if (onGrant is not null) await onGrant(page);
                    }, TimeSpan.FromMilliseconds(600));
                }
                catch (BrowserFormException) when (expected is null) { }
                catch (OperationCanceledException) when (name == "cancel") { }
                if (granted != grants || await page.EvaluateAsync<int>("window.submits") != submits ||
                    (expected switch { null => reply is not null, "" => reply?.State != "unknown", _ => reply?.State != "sent" || reply.Link != expected }))
                    throw new Exception($"Unexpected browser outcome for {name}: {reply?.State} {reply?.Link}, grants={granted}");
                if (restored is not null && await page.Locator("textarea[name=text]").InputValueAsync() != restored)
                    throw new Exception("Restored draft was replaced");
                if (platform == "joyreactor" && submits == 1 && await page.Locator("input[name=tags]").InputValueAsync() != "tag one, tag two")
                    throw new Exception("JoyReactor tags lost");
                Console.WriteLine("PASS native browser " + name);
            }

            await Scenario("X dialog", "x", X, "https://x.com/fixture/status/12345", 1, 1);
            await Scenario("Reddit flair and NSFW", "reddit", Reddit, "https://www.reddit.com/r/Art/comments/abc123/title/", 1, 1);
            await Scenario("inline gallery", "reddit", InlineReddit, "https://www.reddit.com/r/art/comments/abcd/", 1, 1);
            await Scenario("JoyReactor tags", "joyreactor", Joy, "https://joyreactor.cc/post/12345", 1, 1);
            await Scenario("existing draft", "joyreactor", Joy.Replace("name=text>", "name=text>Private"), null, 0, 0, restored: "Private");
            await Scenario("cancel", "x", X, null, 1, 0, _ => throw new OperationCanceledException());
            await Scenario("community changed", "reddit", Reddit, null, 1, 0,
                page => page.EvaluateAsync("history.pushState({},'', '/r/other/submit/')"));
            await Scenario("changed text", "joyreactor", Joy, null, 1, 0, page => page.Locator("textarea").FillAsync("Changed"));
            await Scenario("old toast", "x", X.Replace("id=\"notice\"></div>",
                "id=\"notice\">Your post was sent <a href='/fixture/status/12345?old'>View</a></div>"), "", 1, 1);
            await Scenario("ambiguous result", "x", X.Replace("View&lt;/a&gt;", "View&lt;/a&gt;&lt;a href=/other/status/888&gt;Other&lt;/a&gt;"), "", 1, 1);
            await Scenario("unrelated feed link", "joyreactor", Joy.Replace("history.pushState({},'','/post/12345')",
                "document.body.insertAdjacentHTML('beforeend','&lt;a href=/post/12345&gt;Feed&lt;/a&gt;')"), "", 1, 1);
        }
        finally { folder.Delete(true); }
    }
}
