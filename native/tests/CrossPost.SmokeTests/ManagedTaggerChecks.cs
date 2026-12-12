using System.Net;
using CrossPost.Core;

internal static class ManagedTaggerChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Managed JTP publishes the pinned source only after all modules download and reuses it", async () =>
        {
            var root = Directory.CreateTempSubdirectory("crosspost-jtp-sources-");
            try
            {
                var source = Path.Combine(root.FullName, "source");
                using (var interrupted = new HttpClient(new ScriptedHandler(
                    (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fixture") }),
                    (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))))
                {
                    try
                    {
                        await ManagedTagger.PrepareSourceAsync(interrupted, source, CancellationToken.None);
                        throw new InvalidOperationException("An incomplete download was accepted");
                    }
                    catch (HttpRequestException) { }
                }
                Check(!Directory.Exists(source) && root.GetDirectories().Length == 0, "A partial download became visible as an installed source");
                var handler = new ScriptedHandler(Enumerable.Repeat<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>((request, _) =>
                {
                    Check(request.RequestUri?.Host == "raw.githubusercontent.com" &&
                        request.RequestUri.AbsolutePath.StartsWith("/Ehotxep/CrossPost/9a3c1702c5139baad0edd5f0dba4c639ac32f1b3/", StringComparison.Ordinal),
                        "Managed JTP downloaded unpinned code");
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fixture") });
                }, 6).ToArray());
                using var http = new HttpClient(handler);
                await ManagedTagger.PrepareSourceAsync(http, source, CancellationToken.None);
                await ManagedTagger.PrepareSourceAsync(http, source, CancellationToken.None);
                Check(handler.Calls == 6 && File.Exists(Path.Combine(source, "app", "tagger", "jtp.py")) &&
                    await File.ReadAllTextAsync(Path.Combine(source, "app", "__init__.py")) == "", "Managed sources were not reused or application startup leaked into JTP");
            }
            finally { root.Delete(true); }
        });
    }

    public static async Task RunModelAsync(string basePython)
    {
        var folder = Directory.CreateTempSubdirectory("crosspost-managed-jtp-");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            var (settings, device) = await ManagedTagger.InstallAsync(http, basePython, folder.FullName, true,
                new ConsoleProgress(), CancellationToken.None);
            var photo = Path.Combine(folder.FullName, "probe image.png");
            await LocalMediaTool.RunAsync(settings.Python,
                ["-I", "-c", "from PIL import Image; import sys; Image.new('RGB',(48,32),'navy').save(sys.argv[1])", photo], CancellationToken.None);
            var tags = await Tagger.SuggestAsync(settings, photo, 0, CancellationToken.None);
            Check(tags.Length > 0 && tags.Length <= 40, "JTP returned no labels from the real model");
            await LocalMediaTool.RunAsync(settings.Python, ["-I", "tests/tagger/reference.py", settings.Data], CancellationToken.None,
                onOutput: line => Console.WriteLine(line));
            Console.WriteLine($"PASS installed JTP PILOT² in isolated Python and inferred {tags.Length} tags on {device}");
        }
        finally { folder.Delete(true); }
    }

    private sealed class ConsoleProgress : IProgress<string>
    {
        private string _last = "";
        public void Report(string value)
        {
            if (value == _last) return;
            Console.WriteLine(value);
            _last = value;
        }
    }
}
