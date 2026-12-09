using System.Net;
using System.Text.Json;
using CrossPost.Core;

internal static class TranslationChecks
{
    private static HttpResponseMessage Translated(string json, string finish = "stop") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = finish, message = new { content = json } } } }))
    };

    public static async Task RunAsync(Func<string, Func<Task>, Task> run, Action<bool, string> check)
    {
        await run("translation sends only draft text to a normalized OpenAI endpoint and checks links and formatting", async () =>
        {
            var handler = new ScriptedHandler(async (request, ct) =>
            {
                check(request.Method == HttpMethod.Post && request.RequestUri!.AbsoluteUri == "https://api.openai.com/v1/chat/completions"
                    && request.Headers.Authorization?.ToString() == "Bearer sample-key", "Wrong translation endpoint or authorization");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var root = body.RootElement;
                check(root.GetProperty("model").GetString() == "translator" && root.TryGetProperty("max_completion_tokens", out _)
                    && !root.TryGetProperty("max_tokens", out _) && !root.TryGetProperty("thinking", out _), "Wrong options for OpenAI");
                var messages = root.GetProperty("messages");
                check(messages[0].GetProperty("content").GetString()!.Contains("from Russian to English"), "Wrong translation direction");
                using var text = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
                check(text.RootElement.GetProperty("title").GetString() == "Лиса" && text.RootElement.EnumerateObject().Count() == 2
                    && text.RootElement.GetProperty("text").GetString() == "[Линк](https://example.test/a)\n#лиса @artist 🎨", "Wrong source payload");
                return Translated("""
                    ```json
                    {"title":"Fox","text":"[Link](https://example.test/a)\n#лиса @artist 🎨"}
                    ```
                    """);
            });
            using var http = new HttpClient(handler);
            var result = await new TranslationClient(http).TranslateAsync(new("https://api.openai.com/v1/chat/completions/", "translator"),
                "sample-key", new("Лиса", "[Линк](https://example.test/a)\r\n#лиса @artist 🎨"), true, CancellationToken.None);
            check(result.Text.Title == "Fox" && result.Text.Body.Contains("🎨") && result.Warnings.Count == 0 && handler.Calls == 1,
                "A valid translation was lost or incorrectly reported changed tokens");
        });

        await run("local translation falls back to basic chat completion fields and warns on changed tokens", async () =>
        {
            var handler = new ScriptedHandler(
                (request, _) =>
                {
                    check(request.RequestUri!.IdnHost == "::1" && request.Headers.Authorization is null, "Wrong local route or unexpected key");
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity));
                },
                async (request, ct) =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    check(!body.RootElement.TryGetProperty("temperature", out _) && !body.RootElement.TryGetProperty("response_format", out _)
                        && body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!.Contains("from English to Russian"),
                        "Compatibility retry kept unsupported settings or changed language");
                    return Translated("""{"title":"Unwanted title","text":"Ссылка https://example.test/long #tagger @artist2"}""");
                });
            using var http = new HttpClient(handler);
            var result = await new TranslationClient(http).TranslateAsync(new("http://[::1]:1234/v1", "local"), "",
                new("", "Link https://example.test/lo\n#tag @artist"), false, CancellationToken.None);
            check(result.Text.Title.Length == 0 && result.Warnings.Count == 4 && handler.Calls == 2,
                "Translation added a missing title or missed changed URLs, hashtags, mentions or line breaks");
        });

        await run("invalid or incomplete translation responses cannot supply text or expose service errors", async () =>
        {
            static Task<TranslationResult> Send(TranslationClient client) =>
                client.TranslateAsync(new("https://api.example.test", "test"), "sample-key", new("Исходный", ""), true, CancellationToken.None);

            var handler = new ScriptedHandler(
                (_, _) => Task.FromResult(Translated("{}", "length")),
                (_, _) => Task.FromResult(Translated("""{"title":[],"text":""}""")),
                (_, _) => Task.FromResult(Translated("""{"title":"","text":""}""")),
                (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("sample-key") }),
                (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new("https://other.example.test/") } }));
            using var http = new HttpClient(handler);
            var client = new TranslationClient(http);
            foreach (var expected in new[] { "оборвался", "формате", "пустой", "отклонил ключ", "302" })
            {
                var error = await ExpectFailureAsync(() => Send(client));
                check(error.Contains(expected) && !error.Contains("sample-key"), "Malformed, incomplete or redirected response was accepted or exposed service details");
            }
            var before = handler.Calls;
            foreach (var options in new[] { new TranslationOptions("http://api.example.test"), new("https://user@api.example.test"), new("https://api.example.test/?key=x") })
                await ExpectFailureAsync(() => client.TranslateAsync(options, "sample-key", new("Test", ""), true, CancellationToken.None));
            await ExpectFailureAsync(() => client.TranslateAsync(new(), "", new("Test", ""), true, CancellationToken.None));
            await ExpectFailureAsync(() => client.TranslateAsync(new(), "sample-key", new(new string('x', 8001), ""), true, CancellationToken.None));
            check(before == handler.Calls, "Invalid settings or text started a request");
        });

        await run("translation follows cancellation without retrying", async () =>
        {
            using var cancel = new CancellationTokenSource();
            var handler = new ScriptedHandler((_, token) =>
            {
                cancel.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(token);
            });
            using var http = new HttpClient(handler);
            var canceled = false;
            try { await new TranslationClient(http).TranslateAsync(new(), "sample-key", new("Лиса", ""), true, cancel.Token); }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && handler.Calls == 1, "Cancellation was swallowed or the request was retried");
        });
    }

    private static async Task<string> ExpectFailureAsync(Func<Task<TranslationResult>> action)
    {
        try { await action(); }
        catch (InvalidOperationException error) { return error.Message; }
        throw new Exception("Translation unexpectedly succeeded");
    }
}
