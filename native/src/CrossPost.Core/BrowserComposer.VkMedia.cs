using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace CrossPost.Core;

internal sealed partial class BrowserComposer
{
    private const string VkPhotos = "img:not([class*='avatar' i], [class*='avatar' i] *, [class*='icon' i], [class*='icon' i] *, [role=button] img, button img, [class*='video' i] img, [class*='doc' i] img)";
    private const string VkVideo = "video, [class*='video' i] img";
    private const string VkDoc = "[data-testid*='attach_doc' i]:not(button,[role=button]), [class*='doc' i]:not(button,[role=button],.ms_item_doc)";
    private const string VkAttachments = VkPhotos + ", " + VkVideo + ", " + VkDoc;
    private const string VkRemove = "[aria-label*='Удалить'], [aria-label*='Убрать'], [aria-label*='Remove' i], [aria-label*='Delete' i], " +
        "[data-testid*='remove' i], [data-testid*='delete' i], button[class*='remove' i], button[class*='delete' i]";
    private const string VkBusy = "[role=progressbar], [aria-busy=true], [class*='progress' i], [class*='spinner' i], [class*='loading' i]";
    private static readonly Regex VkUpload = new(
        "^(Загрузить (фото|видео|файл|новый файл|документ|с компьютера)|Выбрать файл|Upload (photo|video|file|new file|from computer)|Choose file)$",
        RegexOptions.IgnoreCase);
    private static readonly Regex VkMore = new("^(Ещё|Еще|More)$", RegexOptions.IgnoreCase);

    private async Task<bool> VkUploadedAsync(ILocator dialog)
    {
        if (await Visible(dialog.Locator(VkBusy)).CountAsync() != 0) return false;
        var photos = dialog.Locator(VkPhotos);
        var docs = await dialog.Locator(VkDoc).CountAsync();
        var videos = await dialog.Locator(VkVideo).CountAsync();
        if (request.Files.Length == 0) return docs + videos + await photos.CountAsync() == 0;
        if (Draft.IsGif(request.Files[0])) return docs > 0 && videos == 0 && await photos.CountAsync() == 0;
        if (Draft.IsMp4(request.Files[0])) return videos > 0 && docs == 0 && await photos.CountAsync() == 0;
        return docs + videos == 0 && await UploadedAsync(photos, request.Files.Length);
    }

    private async Task VkAttachAsync(ILocator dialog)
    {
        var (accept, label, selector, seconds) = Draft.IsGif(request.Files[0])
            ? ("[accept*='.gif' i], [accept*='image/gif' i]", "Документ|Файл|Document|File", "[data-testid*='attach_doc'], .ms_item_doc", 300)
            : Draft.IsMp4(request.Files[0])
                ? ("[accept*='video' i], [accept*='.mp4' i]", "Видео|Видеозапись|Video|Фото/Видео|Фото и видео", "[data-testid*='attach_video'], .ms_item_video", 1200)
                : ("[accept*='image/' i], [accept*='.jpg' i], [accept*='.jpeg' i], [accept*='.png' i]", "Фото|Фотография|Photo|Фото/Видео|Фото и видео", "[data-testid*='attach_photo'], .ms_item_photo", 180);
        // GIF must be attached as a document, even if a generic photo picker lists .gif.
        var picker = $"input[type=file]:is({accept})";
        if (Draft.IsGif(request.Files[0])) picker += ":not([accept*='image/*' i])";
        if (request.Files.Length > 1) picker += "[multiple]";
        var input = dialog.Locator(picker);
        await RequireVkWallAsync();
        if (await input.CountAsync() == 1)
            await input.SetInputFilesAsync(request.Files);
        else
            await VkChooseFilesAsync(dialog, new Regex($"^({label})$", RegexOptions.IgnoreCase), selector);

        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            await RequireVkWallAsync();
            if (await dialog.CountAsync() == 1 && await VkUploadedAsync(dialog))
            {
                // Local previews can appear just before VK starts showing upload progress.
                await Task.Delay(800, ct);
                if (await VkUploadedAsync(dialog)) return;
            }
            await Task.Delay(300, ct);
        }
        throw new BrowserFormException("ВКонтакте не подтвердил загрузку всех вложений.");
    }

    private async Task VkChooseFilesAsync(ILocator dialog, Regex label, string selector)
    {
        ILocator Control(ILocator scope) => VkSafe(Button(scope, label).Or(scope.Locator(selector))
            .Or(scope.GetByRole(AriaRole.Menuitem, new() { NameRegex = label })));
        var control = Control(dialog);
        if (await control.CountAsync() == 0)
        {
            var more = VkSafe(Button(dialog, VkMore));
            if (await more.CountAsync() != 1) throw new BrowserFormException("В редакторе ВКонтакте нет подходящего способа загрузки.");
            await more.ClickAsync();
            control = Control(page.Locator(VkMenu + ", " + VkDialog));
        }
        var chosen = new TaskCompletionSource<IFileChooser>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Capture(object? sender, IFileChooser chooser) => chosen.TrySetResult(chooser);
        page.FileChooser += Capture;
        try
        {
            await RequireVkWallAsync();
            await control.ClickAsync();
            var upload = VkSafe(page.Locator(VkMenu + ", " + VkDialog).GetByText(VkUpload));
            var clickedUpload = false;
            var timer = Stopwatch.StartNew();
            while (!chosen.Task.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (!clickedUpload && await upload.CountAsync() == 1)
                {
                    await RequireVkWallAsync();
                    await upload.ClickAsync();
                    clickedUpload = true;
                }
                await Task.Delay(100, ct);
            }
            if (!chosen.Task.IsCompleted) throw new BrowserFormException("ВКонтакте не открыл выбор файла.");
            var chooser = await chosen.Task;
            if (request.Files.Length > 1 && !chooser.IsMultiple)
                throw new BrowserFormException("ВКонтакте разрешил выбрать только один файл.");
            await RequireVkWallAsync();
            await chooser.SetFilesAsync(request.Files);
        }
        finally { page.FileChooser -= Capture; }
    }
}
