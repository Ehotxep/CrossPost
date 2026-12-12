using CrossPost.Core;
using Microsoft.Playwright;

internal static class PaidBrowserChecks
{
    // Same isolated form as the Python publisher tests, with an explicit signed-in account.
    private const string Form = """
        <!doctype html><html><body><header><span data-username="fixture">fixture</span></header>
        <button id=upload onclick="document.getElementById('art').click()">Upload Art</button><input type=file id=art accept="image/*" hidden>
        <div id=preview></div><label>Title<input name=title></label>
        <label>Description<textarea name=description></textarea></label>
        <label>Tags<input id=tags></label><div class=tags id=chips></div>
        <label><input type=checkbox checked id=ai>Created using AI tools</label>
        <label><input type=checkbox checked id=noai>NoAI</label>
        <label><input type=checkbox id=mature>Mature content</label>
        <label><input type=checkbox id=nudity>Nudity</label>
        <label><input type=checkbox checked>Allow comments</label>
        <label><input type=checkbox checked id=free>Allow free download</label>
        <section id=premium><label><input type=checkbox id=paid>Sell as Premium Download</label>
        <div id=paidfields hidden><input type=file accept="image/*" id=original hidden><button onclick="document.getElementById('original').click()">Upload File</button>
        <div id=filename></div><label>Price<input name=price inputmode=decimal></label><span>USD</span></div></section>
        <section id=subscribers><h3>Submit to your subscribers</h3><button aria-haspopup=listbox id=choose onclick="document.getElementById('tiers').hidden=!document.getElementById('tiers').hidden">Choose Tier</button>
        <div id=tiers role=listbox hidden><label><input type=checkbox>Tip Jar</label><label><input type=checkbox>Big Tip Jar</label><label><input type=checkbox>Other Tier</label></div></section>
        <label><input type=checkbox id=exclusive>Sell as Exclusive</label><label><input type=checkbox>Sell as T-shirt</label>
        <select aria-label="Choose Gallery"><option value="">Choose Gallery</option></select>
        <button id=submit onclick="window.submits++;history.pushState({},'', '/fixture/art/Published-123456')">Submit Now</button>
        <script>
        window.submits=window.uploads=0;
        paid.onchange=()=>{paidfields.hidden=!paid.checked;};
        art.onchange=e=>{window.uploads++;const img=new Image();img.src=URL.createObjectURL(e.target.files[0]);preview.append(img);};
        original.onchange=e=>{filename.textContent=e.target.files[0].name;};
        tags.onkeydown=e=>{if(e.key===','){e.preventDefault();const tag=document.createElement('span');tag.textContent=tags.value;chips.append(tag);tags.value='';}};
        </script></body></html>
        """;

    public static async Task RunAsync(IBrowser browser, string preview, string original)
    {
        await using var context = await browser.NewContextAsync(new() { ServiceWorkers = ServiceWorkerPolicy.Block });
        await context.RouteAsync("**/*", r => r.FulfillAsync(new() { Body = Form, ContentType = "text/html; charset=utf-8" }));
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(3000);
        async Task Scenario(string price, string tiers, string? before = null, string? change = null)
        {
            await page.GotoAsync(DeviantArtPaid.Submit);
            if (before != null) await page.EvaluateAsync(before);
            var access = DeviantArtAccess.Create(Guid.NewGuid().ToString("N"), "fixture", price, tiers);
            var options = new AppOptions(Platform: "deviantart", DeviantArtAccess: access);
            var accepted = false;
            var grants = 0;
            try
            {
                var post = await DeviantArtPaid.PostAsync(page, options, new("Work", "Description #wolf", original),
                    "Work", preview, original, async () =>
                    {
                        grants++;
                        if (change != null) await page.EvaluateAsync(change);
                    }, CancellationToken.None);
                accepted = post.Id == "123456";
            }
            catch (BrowserFormException) when (before != null || change != null) { }
            if (accepted != (before == null && change == null) || grants != (before == null ? 1 : 0) ||
                await page.EvaluateAsync<int>("submits") != (accepted ? 1 : 0) ||
                await page.EvaluateAsync<int>("uploads") != (before == null ? 1 : 0))
                throw new InvalidOperationException($"DA admission: {price} {tiers} {before} {change}");
        }
        await Scenario("3,50", "Tip Jar");
        await Scenario("", "Big Tip Jar");
        await Scenario("2", "");
        await Scenario("2", "", "document.querySelector('header span').dataset.username='other'");
        await Scenario("2", "", "document.querySelector('[name=title]').value='restored'");
        await Scenario("2", "", "paid.checked=true");
        await Scenario("2", "", change: "document.querySelector('[name=price]').value='1'");
        await Scenario("2", "", change: "free.checked=true");
        await Scenario("2", "Tip Jar", change: "tiers.lastElementChild.firstElementChild.checked=true");
        Console.WriteLine("PASS DeviantArt paid and tiered submissions reject restored forms and changed access");
    }
}
